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

/**
 * One entry. `event` is 'created' or 'resize'; `sinceLoadMs` is performance.now(); `loadedAt` is the page load's
 * wall-clock time, which tells entries from different loads apart once they have been through localStorage.
 */
export function makeEntry(event, chart, env, sinceLoadMs, loadedAt) {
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
    ...env
  }
}

/** The list with the entry added, oldest dropped beyond `max`. Never changes the list it is given. */
export function appendEntry(entries, entry, max = MAX_ENTRIES) {
  const next = [...entries, entry]
  return next.length > max ? next.slice(next.length - max) : next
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
  return [
    `${clock(e.t)} ${e.event} ${e.chart}`,
    `canvas ${size(e.canvas)} (chart ${size(e.chartSize)})`,
    `container ${size(e.container)}`,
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

function record(event, chart) {
  try {
    entries = appendEntry(entries, makeEntry(event, chart, readEnvironment(), performance.now(), loadedAt))
    localStorage.setItem(STORAGE_KEY, JSON.stringify(entries))
  } catch {
    // Diagnostics must never break a chart.
  }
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
