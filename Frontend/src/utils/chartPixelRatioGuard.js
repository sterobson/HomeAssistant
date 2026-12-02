// Chart.js plugin: put the canvas's pixel-ratio scale back when something has removed it.
//
// Chart.js sets `ctx.setTransform(ratio, 0, 0, ratio, 0, 0)` only when the canvas's pixel
// size or the device pixel ratio changes (`retinaScale`), and then relies on the context
// keeping it. A canvas 2D context that is lost and restored (seen as the likely cause on
// Android Chrome after the app was backgrounded) comes back in its default state, with an
// identity transform, so on a phone with a ratio of 2 the whole chart is drawn into the
// top-left quarter with tiny labels. Chart.js never notices, and `chart.resize()` at an
// unchanged size repairs nothing.
//
// Chart.js's own drawing does not fight this guard: `chart.clear()` saves, resets the
// transform to identity, clears and restores, so the transform is the one set by
// `retinaScale` again by the time `beforeDraw` runs, and everything it draws afterwards
// is wrapped in save/restore pairs.
//
// Pure: no Vue. Register once through `ChartJS.register(chartPixelRatioGuard)`.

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
 * Re-applies the pixel-ratio scale if it is missing. Returns true when it had to.
 */
export function restorePixelRatioTransform(chart) {
  const ctx = chart.ctx
  const ratio = chart.currentDevicePixelRatio
  if (!ctx || !ratio || typeof ctx.setTransform !== 'function') return false
  if (hasPixelRatioTransform(ctx, ratio)) return false
  ctx.setTransform(ratio, 0, 0, ratio, 0, 0)
  return true
}

const listenersByChart = new WeakMap()

export const chartPixelRatioGuard = {
  id: 'pixelRatioGuard',

  afterInit(chart) {
    const repaint = () => {
      restorePixelRatioTransform(chart)
      chart.render()
    }
    const onVisibilityChange = () => {
      if (typeof document !== 'undefined' && document.visibilityState === 'visible') repaint()
    }
    // A lost context is only ever restored if the page cancels the event.
    const onContextLost = (event) => event.preventDefault()

    chart.canvas.addEventListener('contextlost', onContextLost)
    chart.canvas.addEventListener('contextrestored', repaint)
    if (typeof document !== 'undefined') document.addEventListener('visibilitychange', onVisibilityChange)
    if (typeof window !== 'undefined') window.addEventListener('pageshow', repaint)

    listenersByChart.set(chart, { canvas: chart.canvas, onContextLost, repaint, onVisibilityChange })
  },

  beforeDraw(chart) {
    restorePixelRatioTransform(chart)
  },

  afterDestroy(chart) {
    const listeners = listenersByChart.get(chart)
    if (!listeners) return
    listenersByChart.delete(chart)
    listeners.canvas.removeEventListener('contextlost', listeners.onContextLost)
    listeners.canvas.removeEventListener('contextrestored', listeners.repaint)
    if (typeof document !== 'undefined') document.removeEventListener('visibilitychange', listeners.onVisibilityChange)
    if (typeof window !== 'undefined') window.removeEventListener('pageshow', listeners.repaint)
  }
}
