// Chart.js plugin: put the canvas's pixel-ratio scale back when something has removed it, and get a chart back
// whose canvas has died.
//
// Chart.js sets `ctx.setTransform(ratio, 0, 0, ratio, 0, 0)` only when the canvas's pixel
// size or the device pixel ratio changes (`retinaScale`), and then relies on the context
// keeping it. A canvas 2D context that loses that transform comes back with an identity
// one, so on a phone with a ratio of 2.6 the whole chart is drawn into the top-left ~38%
// of its box with tiny labels. Chart.js never notices, and `chart.resize()` at an
// unchanged size repairs nothing.
//
// Observed on the owner's phone (2026-12-02, screenshot): the canvas element was full size
// and the drawing filled only its top-left ~38% by ~40%, 1 / 2.6. Probably (inferred, from what
// follows) a context that was lost and restored while the app sat in the background: a restored context's state is
// reset to an identity transform, and Chart.js does not set it again. Every repair is written to the chart size
// diagnostic with the reason it was noticed, so `repaired (noticed by contextrestored)` would prove it.
//
// A LOST context (2026-12-03): the owner saw a white box with Chrome's broken-canvas icon in its corner instead of
// the chart, and the diagnostic full of "repaired" lines every few milliseconds. That was this guard's own doing.
// It cancelled `contextlost` (preventDefault), which is how WebGL asks for its context back, but for a 2D canvas it
// does the opposite: Chromium's `DispatchContextLostEvent` sets `context_restorable_ = false` when the event is
// cancelled, and MDN says the same ("User code can prevent the context from being restored by calling
// Event.preventDefault()"). So the canvas
// stayed lost for good, `HTMLCanvasElement::Paint` filled it white and drew IDR_BROKENCANVAS, and every draw after
// that found an identity transform (the lost context's state was reset) and could not change it (`setTransform` is a
// no-op while the context is lost), so each draw "repaired" again, until the flood pushed every earlier line,
// including the `contextlost` itself, out of the 40-entry log. Now:
//
// - `contextlost` is left alone, so Chrome restores the context (4 tries, 500 ms apart), and `contextrestored`
//   redraws the chart.
// - While the context is lost nothing is drawn or repaired (`beforeDraw` returns false).
// - If it is still lost RECOVERY_WAIT_MS after it went, or a repair does not hold (MAX_REPAIRS_IN_A_ROW draws in a
//   row each needing one, or a transform that reads back wrong straight after it was set), the guard stops logging
//   repairs (it still makes them, silently), logs once, and asks for the chart to be recreated: it fires a bubbling
//   `chart-recreate` event at the canvas, and the component (useChartRecreation) remounts the chart on a NEW canvas
//   element, which has a new context. At most once a minute per chart box, so a canvas that keeps failing cannot
//   loop; a dead canvas refused for that reason is asked for again when the minute is up, so it is never left blank.
//
// Chart.js's own drawing does not fight this guard: `chart.clear()` saves, resets the
// transform to identity, clears and restores, so the transform is the one set by
// `retinaScale` again by the time `beforeDraw` runs, and everything it draws afterwards
// is wrapped in save/restore pairs. Nothing here calls render() from a draw hook, so the guard cannot cause a draw.
//
// Register once through `ChartJS.register(chartPixelRatioGuard)`.

import { recordContextEvent, recordGiveUp, recordRepair } from './chartDiagnostics.js'

const TOLERANCE = 0.001

/** Draws in a row that each needed a repair before the guard decides its repairs are not holding. */
export const MAX_REPAIRS_IN_A_ROW = 3
/** How long a lost context may stay lost before the chart is recreated. Chrome tries 4 times, 500 ms apart. */
export const RECOVERY_WAIT_MS = 3000
/** The least time between two recreations of the chart in one box. */
export const RECREATE_COOLDOWN_MS = 60_000
/** The event fired at the canvas to ask its component for a new chart. It bubbles; a handler cancels it to say done. */
export const RECREATE_EVENT = 'chart-recreate'

/**
 * True when the context's transform already scales by `ratio` on both axes.
 * A context that cannot report its transform is treated as fine.
 */
export function hasPixelRatioTransform(ctx, ratio) {
  if (!ctx || typeof ctx.getTransform !== 'function') return true
  const transform = ctx.getTransform()
  return Math.abs(transform.a - ratio) <= TOLERANCE && Math.abs(transform.d - ratio) <= TOLERANCE
}

/** True when the browser says the context is lost (Chrome 99+; older browsers cannot say, and count as not lost). */
export function isContextLost(ctx) {
  try {
    return !!ctx && typeof ctx.isContextLost === 'function' && ctx.isContextLost() === true
  } catch {
    return false
  }
}

/**
 * Re-applies the pixel-ratio scale if it is missing. Returns 'fine' when nothing was needed, 'repaired' when the scale
 * was put back, and 'failed' when it was set but reads back wrong (a dead context). `log` says whether to write the
 * repair to the diagnostic, with `reason` (what made the guard look) and the scale it found.
 */
export function restorePixelRatioTransform(chart, reason, log = true) {
  const ctx = chart.ctx
  const ratio = chart.currentDevicePixelRatio
  if (!ctx || !ratio || typeof ctx.setTransform !== 'function') return 'fine'
  if (hasPixelRatioTransform(ctx, ratio)) return 'fine'
  const found = typeof ctx.getTransform === 'function' ? ctx.getTransform() : null
  ctx.setTransform(ratio, 0, 0, ratio, 0, 0)
  if (log) recordRepair(chart, reason, found ? { a: found.a, d: found.d } : null)
  return hasPixelRatioTransform(ctx, ratio) ? 'repaired' : 'failed'
}

// When each chart box (the canvas's parent, which survives the chart being remounted) was last recreated.
const lastRecreatedByBox = new WeakMap()

/** How long, in ms, before this chart's box may be recreated again (0: now). */
export function recreateCooldownLeft(chart, now = Date.now()) {
  const canvas = chart.canvas
  if (!canvas) return 0
  const last = lastRecreatedByBox.get(canvas.parentNode || canvas)
  return last === undefined ? 0 : Math.max(0, RECREATE_COOLDOWN_MS - (now - last))
}

/**
 * Asks the chart's component for a new chart on a new canvas, unless this box had one less than
 * RECREATE_COOLDOWN_MS ago. Returns what happened: 'asked', 'unhandled' (nobody listens), 'cooldown' or 'no canvas'.
 */
export function requestRecreate(chart, now = Date.now()) {
  const canvas = chart.canvas
  if (!canvas || typeof canvas.dispatchEvent !== 'function') return 'no canvas'
  const box = canvas.parentNode || canvas
  if (recreateCooldownLeft(chart, now) > 0) return 'cooldown'
  lastRecreatedByBox.set(box, now)
  const event = new CustomEvent(RECREATE_EVENT, { bubbles: true, cancelable: true })
  const notCancelled = canvas.dispatchEvent(event)
  return notCancelled ? 'unhandled' : 'asked'
}

const stateByChart = new WeakMap()

function stateFor(chart) {
  let state = stateByChart.get(chart)
  if (!state) {
    state = {
      repairsInARow: 0,
      gaveUp: false,
      lost: false,
      repairFailed: false,
      recoveryTimer: null,
      retryTimer: null,
      listeners: null
    }
    stateByChart.set(chart, state)
  }
  return state
}

// The canvas cannot draw: its context is lost, or a repair would not take.
function isDead(chart, state) {
  return state.lost || state.repairFailed || isContextLost(chart.ctx)
}

// Stop repairing this chart and ask for a new one. Never from inside a draw: the recreation happens a task later.
function giveUp(chart, state, why) {
  if (state.gaveUp) return
  state.gaveUp = true
  setTimeout(() => {
    if (!chart.canvas) return // destroyed meanwhile
    const recreate = requestRecreate(chart)
    recordGiveUp(chart, why, { repairs: state.repairsInARow, recreate })
    if (recreate === 'cooldown') scheduleRetry(chart, state)
  }, 0)
}

// A new chart was refused because this box had one less than a minute ago (the replacement died too). A dead canvas
// would stay blank until a reload, so ask again once the minute is up, if it is still dead then. A chart that is
// drawing again (its silent repairs hold) is left alone.
function scheduleRetry(chart, state) {
  if (state.retryTimer !== null) return
  state.retryTimer = setTimeout(() => {
    state.retryTimer = null
    if (!chart.canvas || !isDead(chart, state)) return
    const recreate = requestRecreate(chart)
    if (recreate === 'cooldown') scheduleRetry(chart, state)
    else recordGiveUp(chart, 'still dead after the wait', { repairs: state.repairsInARow, recreate })
  }, recreateCooldownLeft(chart) + 1)
}

function clearTimers(state) {
  if (state.recoveryTimer !== null) clearTimeout(state.recoveryTimer)
  if (state.retryTimer !== null) clearTimeout(state.retryTimer)
  state.recoveryTimer = null
  state.retryTimer = null
}

// The context is gone. Give the browser RECOVERY_WAIT_MS to restore it; if it has not by then, recreate the chart.
function noteLost(chart, state, noticedBy) {
  if (!state.lost) {
    state.lost = true
    if (noticedBy !== 'contextlost') recordContextEvent('contextlost', chart, { reason: noticedBy })
  }
  if (state.recoveryTimer !== null || state.gaveUp) return
  state.recoveryTimer = setTimeout(() => {
    state.recoveryTimer = null
    if (!chart.canvas) return
    if (state.lost || isContextLost(chart.ctx)) giveUp(chart, state, 'context still lost')
  }, RECOVERY_WAIT_MS)
}

export const chartPixelRatioGuard = {
  id: 'pixelRatioGuard',

  afterInit(chart) {
    const state = stateFor(chart)
    const repaint = (reason) => {
      if (state.lost || isContextLost(chart.ctx)) {
        noteLost(chart, state, reason)
        return
      }
      if (!state.gaveUp) restorePixelRatioTransform(chart, reason)
      chart.render()
    }
    const onVisibilityChange = () => {
      if (typeof document !== 'undefined' && document.visibilityState === 'visible') repaint('visible')
    }
    const onPageShow = () => repaint('pageshow')
    const onContextRestored = () => {
      recordContextEvent('contextrestored', chart)
      state.lost = false
      state.gaveUp = false
      state.repairsInARow = 0
      state.repairFailed = false
      clearTimers(state)
      repaint('contextrestored')
    }
    // Never cancelled: for a 2D canvas, cancelling contextlost stops the browser restoring the context.
    const onContextLost = () => {
      recordContextEvent('contextlost', chart)
      noteLost(chart, state, 'contextlost')
    }

    chart.canvas.addEventListener('contextlost', onContextLost)
    chart.canvas.addEventListener('contextrestored', onContextRestored)
    if (typeof document !== 'undefined') document.addEventListener('visibilitychange', onVisibilityChange)
    if (typeof window !== 'undefined') window.addEventListener('pageshow', onPageShow)

    state.listeners = { canvas: chart.canvas, onContextLost, onContextRestored, onVisibilityChange, onPageShow }
  },

  beforeDraw(chart) {
    const state = stateFor(chart)
    if (state.lost || isContextLost(chart.ctx)) {
      // Drawing on a lost context does nothing, and every repair would fail: skip the draw.
      noteLost(chart, state, 'beforeDraw')
      return false
    }
    if (state.gaveUp) {
      // Waiting for (or refused) a new chart: keep it drawn at the right size, but say nothing more.
      restorePixelRatioTransform(chart, 'beforeDraw', false)
      return undefined
    }
    // Only the first repair of a run is logged; the give-up line says how many there were.
    const outcome = restorePixelRatioTransform(chart, 'beforeDraw', state.repairsInARow === 0)
    if (outcome === 'fine') {
      state.repairsInARow = 0
      return undefined
    }
    state.repairsInARow += 1
    if (outcome === 'failed') {
      state.repairFailed = true
      giveUp(chart, state, 'repair did not hold')
    } else if (state.repairsInARow >= MAX_REPAIRS_IN_A_ROW) giveUp(chart, state, 'repaired on every draw')
    return undefined
  },

  afterDestroy(chart) {
    const state = stateByChart.get(chart)
    if (!state) return
    stateByChart.delete(chart)
    clearTimers(state)
    const listeners = state.listeners
    if (!listeners) return
    listeners.canvas.removeEventListener('contextlost', listeners.onContextLost)
    listeners.canvas.removeEventListener('contextrestored', listeners.onContextRestored)
    if (typeof document !== 'undefined') document.removeEventListener('visibilitychange', listeners.onVisibilityChange)
    if (typeof window !== 'undefined') window.removeEventListener('pageshow', listeners.onPageShow)
  }
}
