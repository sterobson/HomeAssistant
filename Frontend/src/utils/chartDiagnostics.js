// Chart size diagnostic. The owner sometimes sees a chart's box far smaller than it should be on the phone (an
// installed PWA), and only a reload fixes it. The cause has not been seen, so this records what every Chart.js chart
// measured when it was created and each time it resized, to be read off the phone after a bad load.
//
// A Chart.js plugin (registered by each chart component) feeds it. Entries are kept in memory and in localStorage so
// they survive the reload that hides the problem. Nothing is shown until the panel is opened (see
// ChartDiagnosticsPanel.vue and App.vue: long-press the page title, or open any page with ?chartdebug).

export const STORAGE_KEY = 'chart-size-diagnostic'
export const MAX_ENTRIES = 40

const round = value => (typeof value === 'number' && Number.isFinite(value) ? Math.round(value * 10) / 10 : null)

/** The window's state that could explain a wrong size: viewport sizes, pixel ratio, visibility, standalone mode. */
export function readEnvironment(win = window, doc = document) {
  let standalone = null
  try {
    standalone = win.matchMedia('(display-mode: standalone)').matches
  } catch {
    // matchMedia missing: leave it unknown
  }
  return {
    innerWidth: win.innerWidth,
    innerHeight: win.innerHeight,
    visualViewportHeight: win.visualViewport ? round(win.visualViewport.height) : null,
    devicePixelRatio: round(win.devicePixelRatio),
    visibility: doc.visibilityState,
    standalone
  }
}

/** A short name for a chart: its container's class, which is how the components tell them apart. */
export function chartLabel(chart) {
  const container = chart.canvas && chart.canvas.parentNode
  const name = container && typeof container.className === 'string' ? container.className.trim().split(/\s+/)[0] : ''
  return name || chart.config.type || 'chart'
}

/** The horizontal scale the canvas's 2D context is drawing with now, or null if it cannot say. */
function contextScale(chart) {
  try {
    return round(chart.ctx.getTransform().a)
  } catch {
    return null
  }
}

/** Whether the canvas's 2D context is lost (Chrome 99+), or null if the browser cannot say. */
function contextLost(chart) {
  try {
    return typeof chart.ctx.isContextLost === 'function' ? chart.ctx.isContextLost() === true : null
  } catch {
    return null
  }
}

/**
 * One entry. `event` is 'created', 'resize', 'repaired' (the pixel-ratio guard had to put the scale back),
 * 'gave up' (its repairs did not hold, or the context stayed lost, so it asked for a new chart),
 * 'contextlost' or 'contextrestored'; `sinceLoadMs` is performance.now(); `loadedAt` is the page load's wall-clock
 * time, which tells entries from different loads apart once they have been through localStorage.
 *
 * `ctxScale` is the scale of the context's transform and `chartRatio` the pixel ratio Chart.js believes it set: a
 * chart drawn at a fraction of its size shows as the first being 1 while the second is not. `extra` adds fields
 * (and wins over these): a repair gives the scale it found and the reason it looked.
 */
export function makeEntry(event, chart, env, sinceLoadMs, loadedAt, extra = {}) {
  const canvasBox = chart.canvas.getBoundingClientRect()
  const container = chart.canvas.parentNode
  return {
    loadedAt,
    t: Math.round(sinceLoadMs),
    event,
    chart: chartLabel(chart),
    canvas: { w: round(canvasBox.width), h: round(canvasBox.height) },
    chartSize: { w: round(chart.width), h: round(chart.height) },
    container: container ? { w: container.clientWidth, h: container.clientHeight } : null,
    ctxScale: contextScale(chart),
    ctxLost: contextLost(chart),
    chartRatio: round(chart.currentDevicePixelRatio),
    ...env,
    ...extra
  }
}

/** The list with the entry added, oldest dropped beyond `max`. Never changes the list it is given. */
export function appendEntry(entries, entry, max = MAX_ENTRIES) {
  const next = [...entries, entry]
  return next.length > max ? next.slice(next.length - max) : next
}

/**
 * Like appendEntry, but a repair just like the last entry (same load, chart and reason) is counted on that entry
 * (`count`, `lastT`) instead of taking a line of its own, so a run of repairs can never push the lines before it, such
 * as a `contextlost`, out of the log. That is what hid the cause on 2026-12-03: 40 lines of repairs and nothing else.
 */
export function addEntry(entries, entry, max = MAX_ENTRIES) {
  const last = entries[entries.length - 1]
  if (
    last &&
    entry.event === 'repaired' &&
    last.event === 'repaired' &&
    last.loadedAt === entry.loadedAt &&
    last.chart === entry.chart &&
    last.reason === entry.reason
  ) {
    return [...entries.slice(0, -1), { ...last, count: (last.count || 1) + 1, lastT: entry.t }]
  }
  return appendEntry(entries, entry, max)
}

/** Entries as they were saved; anything unreadable is an empty list. */
export function parseEntries(text) {
  try {
    const parsed = JSON.parse(text)
    return Array.isArray(parsed) ? parsed.filter(e => e && typeof e === 'object') : []
  } catch {
    return []
  }
}

function clock(ms) {
  return `${(ms / 1000).toFixed(2)}s`
}

function line(e) {
  const size = box => (box ? `${box.w}x${box.h}` : '?')
  const standalone = e.standalone === null || e.standalone === undefined ? '?' : e.standalone ? 'yes' : 'no'
  const scale = e.ctxScale === null || e.ctxScale === undefined ? '?' : e.ctxScale
  const reason = e.reason ? (e.event === 'gave up' ? ` (${e.reason})` : ` (noticed by ${e.reason})`) : ''
  const repeats = e.count > 1 ? ` x${e.count} until ${clock(e.lastT)}` : ''
  const outcome =
    e.event === 'gave up'
      ? [...(e.repairs > 0 ? [`after ${e.repairs} repairs in a row`] : []), `new chart: ${e.recreate ?? '?'}`]
      : []
  return [
    `${clock(e.t)} ${e.event}${reason}${repeats} ${e.chart}`,
    ...outcome,
    `canvas ${size(e.canvas)} (chart ${size(e.chartSize)})`,
    `container ${size(e.container)}`,
    `draw scale ${scale} of ${e.chartRatio ?? '?'}`,
    ...(e.ctxLost === true ? ['context lost'] : []),
    `window ${e.innerWidth}x${e.innerHeight}`,
    `visualViewport h ${e.visualViewportHeight ?? '?'}`,
    `dpr ${e.devicePixelRatio}`,
    e.visibility,
    `standalone ${standalone}`
  ].join(' | ')
}

/** Plain text for the panel and the copy button: one block per page load, newest load last. */
export function formatEntries(entries) {
  if (entries.length === 0) return 'Nothing recorded yet.'
  const blocks = []
  for (const entry of entries) {
    const last = blocks[blocks.length - 1]
    if (last && last.loadedAt === entry.loadedAt) {
      last.lines.push(line(entry))
    } else {
      blocks.push({ loadedAt: entry.loadedAt, lines: [line(entry)] })
    }
  }
  return blocks
    .map(block => [`Page load at ${new Date(block.loadedAt).toISOString()}`, ...block.lines].join('\n'))
    .join('\n\n')
}

// --- the live recorder -----------------------------------------------------------------------------------------

const loadedAt = Math.round(Date.now() - performance.now())
let entries = []
try {
  entries = parseEntries(localStorage.getItem(STORAGE_KEY))
} catch {
  // storage blocked: keep to memory
}

export function getEntries() {
  return entries
}

function record(event, chart, extra) {
  try {
    entries = addEntry(entries, makeEntry(event, chart, readEnvironment(), performance.now(), loadedAt, extra))
    localStorage.setItem(STORAGE_KEY, JSON.stringify(entries))
  } catch {
    // Diagnostics must never break a chart.
  }
}

/**
 * The pixel-ratio guard had to put a chart's scale back. `reason` is what made it look ('beforeDraw', 'contextrestored',
 * 'visible', 'pageshow'); `found` is the `{ a, d }` it found instead of the chart's ratio, which is the evidence that
 * a chart was being drawn at a fraction of its size.
 */
export function recordRepair(chart, reason, found) {
  record('repaired', chart, { reason, ctxScale: found ? round(found.a) : null, ctxScaleY: found ? round(found.d) : null })
}

/**
 * The canvas lost its context, or got it back ('contextlost', 'contextrestored'). Rare, so worth a line each. `extra`
 * gives a `reason` when the loss was noticed some other way than the event (by a draw, or the page becoming visible).
 */
export function recordContextEvent(event, chart, extra = {}) {
  record(event, chart, extra)
}

/**
 * The pixel-ratio guard stopped repairing a chart: `reason` is why ('repair did not hold', 'repaired on every draw',
 * 'context still lost', or 'still dead after the wait' when asking again after a refusal), `detail.repairs` how many repairs in a row it had made, `detail.recreate` what came of asking
 * for a new chart ('asked', 'unhandled', 'cooldown', 'no canvas').
 */
export function recordGiveUp(chart, reason, detail) {
  record('gave up', chart, { reason, repairs: detail.repairs, recreate: detail.recreate })
}

/** Chart.js plugin: one entry when a chart is created, one each time it changes size. */
export const chartSizeDiagnostics = {
  id: 'chartSizeDiagnostics',
  afterInit(chart) {
    record('created', chart)
  },
  resize(chart) {
    record('resize', chart)
  }
}
