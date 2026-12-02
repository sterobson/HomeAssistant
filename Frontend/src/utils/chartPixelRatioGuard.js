// Chart.js plugin: put the canvas's pixel-ratio scale back when something has removed it.
//
// Chart.js sets `ctx.setTransform(ratio, 0, 0, ratio, 0, 0)` only when the canvas's pixel
// size or the device pixel ratio changes (`retinaScale`), and then relies on the context
// keeping it. A canvas 2D context that loses that transform comes back with an identity
// one, so on a phone with a ratio of 2.6 the whole chart is drawn into the top-left ~38%
// of its box with tiny labels. Chart.js never notices, and `chart.resize()` at an
// unchanged size repairs nothing.
//
// Observed on the owner's phone (2026-12-02, screenshot): the canvas element was full size
// and the drawing filled only its top-left ~38% by ~40%, 1 / 2.6. What takes the transform
// away is still not known (a lost and restored context while the app was backgrounded is
// the guess), so every repair is written to the chart size diagnostic with the reason it
// was noticed: the next occurrence will show what happened rather than leave it inferred.
//
// Chart.js's own drawing does not fight this guard: `chart.clear()` saves, resets the
// transform to identity, clears and restores, so the transform is the one set by
// `retinaScale` again by the time `beforeDraw` runs, and everything it draws afterwards
// is wrapped in save/restore pairs.
//
// Register once through `ChartJS.register(chartPixelRatioGuard)`.

import { recordContextEvent, recordRepair } from './chartDiagnostics.js'

const TOLERANCE = 0.001

/**
 * True when the context's transform already scales by `ratio` on both axes.
 * A context that cannot report its transform is treated as fine.
 */
export function hasPixelRatioTransform(ctx, ratio) {
  if (!ctx || typeof ctx.getTransform !== 'function') return true
  const transform = ctx.getTransform()
  return Math.abs(transform.a - ratio) <= TOLERANCE && Math.abs(transform.d - ratio) <= TOLERANCE
}

/**
 * Re-applies the pixel-ratio scale if it is missing. Returns true when it had to, after writing the repair, with
 * `reason` (what made the guard look: 'beforeDraw', 'contextrestored', 'visible', 'pageshow') and the scale it
 * found, to the diagnostic.
 */
export function restorePixelRatioTransform(chart, reason) {
  const ctx = chart.ctx
  const ratio = chart.currentDevicePixelRatio
  if (!ctx || !ratio || typeof ctx.setTransform !== 'function') return false
  if (hasPixelRatioTransform(ctx, ratio)) return false
  const found = typeof ctx.getTransform === 'function' ? ctx.getTransform() : null
  ctx.setTransform(ratio, 0, 0, ratio, 0, 0)
  recordRepair(chart, reason, found ? { a: found.a, d: found.d } : null)
  return true
}

const listenersByChart = new WeakMap()

export const chartPixelRatioGuard = {
  id: 'pixelRatioGuard',

  afterInit(chart) {
    const repaint = (reason) => {
      restorePixelRatioTransform(chart, reason)
      chart.render()
    }
    const onVisibilityChange = () => {
      if (typeof document !== 'undefined' && document.visibilityState === 'visible') repaint('visible')
    }
    const onPageShow = () => repaint('pageshow')
    const onContextRestored = () => {
      recordContextEvent('contextrestored', chart)
      repaint('contextrestored')
    }
    // A lost context is only ever restored if the page cancels the event.
    const onContextLost = (event) => {
      recordContextEvent('contextlost', chart)
      event.preventDefault()
    }

    chart.canvas.addEventListener('contextlost', onContextLost)
    chart.canvas.addEventListener('contextrestored', onContextRestored)
    if (typeof document !== 'undefined') document.addEventListener('visibilitychange', onVisibilityChange)
    if (typeof window !== 'undefined') window.addEventListener('pageshow', onPageShow)

    listenersByChart.set(chart, { canvas: chart.canvas, onContextLost, onContextRestored, onVisibilityChange, onPageShow })
  },

  beforeDraw(chart) {
    restorePixelRatioTransform(chart, 'beforeDraw')
  },

  afterDestroy(chart) {
    const listeners = listenersByChart.get(chart)
    if (!listeners) return
    listenersByChart.delete(chart)
    listeners.canvas.removeEventListener('contextlost', listeners.onContextLost)
    listeners.canvas.removeEventListener('contextrestored', listeners.onContextRestored)
    if (typeof document !== 'undefined') document.removeEventListener('visibilitychange', listeners.onVisibilityChange)
    if (typeof window !== 'undefined') window.removeEventListener('pageshow', listeners.onPageShow)
  }
}
