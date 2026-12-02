// Chart.js onto the app's one tooltip (composables/useTooltip.js).
//
// A chart opts in by putting `sharedTooltip` in its tooltip options, next to the callbacks it already has:
//
//     plugins: { tooltip: { ...sharedTooltip, displayColors: true, callbacks: { ... } } }
//
// That turns off Chart.js's own canvas tooltip (it cannot hold a close button, wrap text or avoid another tooltip) and
// hands the title and lines the callbacks produce to the shared one, drawn in HTML by TooltipHost.vue. The plugin
// below is registered once for every chart and adds the tap and click behaviour: `external` is told only that the
// active points changed, not by what.
//
//   mouse   hover shows it (no close button); a click pins it; leaving the chart hides a hovering one
//   touch   a tap pins it; tapping another point moves it; nothing shows on touch-down alone (that may be a scroll)
//
// Another tooltip on the same chart (BatteryChart's decision strip) goes through `bridgeStripTooltip`.

import { Chart as ChartJS } from 'chart.js'
import { contentFromLines, tooltips } from '../composables/useTooltip.js'

const TOUCH_MEMORY_MS = 1500
const POINT_SIZE = 12

let lastTouchAt = -Infinity
if (typeof window !== 'undefined') {
  window.addEventListener('touchstart', () => { lastTouchAt = Date.now() }, { capture: true, passive: true })
}

function noHover() {
  return typeof window !== 'undefined' && typeof window.matchMedia === 'function' && window.matchMedia('(hover: none)').matches
}

/**
 * What a chart event means for the tooltip: 'hover', 'pin', 'leave', or null for events to ignore. Pure but for `touch`.
 * @param {string} type - Chart.js's event type, after it maps touch events to mouse ones
 * @param {boolean} touch - whether it came from a finger: a touch event, or a mouse event the browser made from one
 */
export function eventIntent(type, touch) {
  if (type === 'mouseout') return 'leave'
  if (type === 'click') return 'pin'
  // A finger down or moving is a tap or a scroll that has not decided yet: wait for the click that follows a tap
  if (touch) return null
  if (type === 'mousemove') return 'hover'
  return null
}

function isTouchEvent(event) {
  const native = event && event.native
  if (native) {
    if (native.pointerType === 'touch') return true
    if (typeof native.type === 'string' && native.type.startsWith('touch')) return true
  }
  return Date.now() - lastTouchAt < TOUCH_MEMORY_MS || noHover()
}

/**
 * The shared tooltip's content from a Chart.js tooltip model: the title, then every line the callbacks gave, the first
 * line of each dataset with its colour swatch when the chart shows colours.
 */
export function chartTooltipContent(tooltip) {
  const colours = tooltip.options && tooltip.options.displayColors === false ? [] : tooltip.labelColors || []
  const rows = []
  for (const line of tooltip.beforeBody || []) rows.push({ text: line })
  ;(tooltip.body || []).forEach((item, index) => {
    const lines = [...(item.before || []), ...(item.lines || []), ...(item.after || [])]
    const swatch = colours[index] && (item.lines || []).length > 0 ? colourOf(colours[index]) : undefined
    lines.forEach((line, lineIndex) => {
      const text = String(line)
      if (text === '' || text === 'null') return
      rows.push(lineIndex === (item.before || []).length && swatch ? { text, swatch } : { text })
    })
  })
  for (const line of tooltip.afterBody || []) rows.push({ text: line })
  for (const line of tooltip.footer || []) rows.push({ text: line })
  return {
    title: (tooltip.title || []).filter(Boolean).join(' '),
    rows: rows.filter(row => String(row.text) !== '').map(row => ({ ...row, text: String(row.text) }))
  }
}

/** The alpha of a CSS colour string Chart.js gives (rgba(), #rrggbbaa, 'transparent'); 1 when it cannot tell. */
export function colourAlpha(colour) {
  if (typeof colour !== 'string') return 1
  const text = colour.trim().toLowerCase()
  if (text === 'transparent') return 0
  const rgba = /^rgba?\(([^)]+)\)$/.exec(text)
  if (rgba) {
    const parts = rgba[1].split(/[ ,/]+/).filter(Boolean)
    return parts.length >= 4 ? Number.parseFloat(parts[3]) : 1
  }
  if (/^#[0-9a-f]{8}$/.test(text)) return Number.parseInt(text.slice(7, 9), 16) / 255
  return 1
}

/** A line's fill is nearly clear, so its swatch is the line's colour; a bar's is its fill. */
export function colourOf(labelColour) {
  const usable = value => typeof value === 'string' && value !== ''
  if (usable(labelColour.backgroundColor) && colourAlpha(labelColour.backgroundColor) >= 0.5) return labelColour.backgroundColor
  if (usable(labelColour.borderColor)) return labelColour.borderColor
  return usable(labelColour.backgroundColor) ? labelColour.backgroundColor : undefined
}

const ownerOf = chart => `chart:${chart.id}`
const stripOwnerOf = chart => `strip:${chart.id}`

// Per chart: what its latest (not replayed) event meant, and which charts are alive, by owner id
const intents = new WeakMap()
const livingCharts = new Map()

function anchorFor(chart, tooltip) {
  const rect = chart.canvas.getBoundingClientRect()
  return {
    anchor: { x: rect.left + tooltip.caretX, y: rect.top + tooltip.caretY, width: POINT_SIZE, height: POINT_SIZE },
    bounds: { left: rect.left, top: rect.top, right: rect.right, bottom: rect.bottom }
  }
}

function present(chart, pinned) {
  const tooltip = chart.tooltip
  if (!tooltip || tooltip.getActiveElements().length === 0) return false
  const content = chartTooltipContent(tooltip)
  if (!content.title && content.rows.length === 0) return false
  const { anchor, bounds } = anchorFor(chart, tooltip)
  return tooltips.show({ owner: ownerOf(chart), content, anchor, bounds, pinned, ownerEl: chart.canvas })
}

/** Chart.js's `external` tooltip handler: hovering shows, nothing active hides (a pinned tooltip ignores both). */
export function externalTooltip({ chart, tooltip, replay }) {
  const owner = ownerOf(chart)
  if (tooltip.getActiveElements().length === 0) {
    tooltips.hide(owner)
    return
  }
  const state = tooltips.getState()
  if (replay) {
    // A redraw replays the last pointer position, which after a click is wherever the mouse has gone since: refresh a
    // hovering tooltip, never open something new and never move a pinned one
    if (state.open && state.owner === owner && !state.pinned) present(chart, false)
    return
  }
  if (intents.get(chart) === 'hover') present(chart, false)
}

const usesSharedTooltip = chart => !!chart.options && !!chart.options.plugins && !!chart.options.plugins.tooltip
  && chart.options.plugins.tooltip.external === externalTooltip

/** Registered once for every chart: it only acts on charts that use `sharedTooltip`. */
export const chartTooltipPlugin = {
  id: 'sharedTooltip',

  beforeEvent(chart, args) {
    if (args.replay) return
    livingCharts.set(ownerOf(chart), chart)
    intents.set(chart, eventIntent(args.event.type, isTouchEvent(args.event)))
  },

  afterEvent(chart, args) {
    if (args.replay || !usesSharedTooltip(chart)) return
    const intent = intents.get(chart)
    if (intent === 'leave') {
      tooltips.hide(ownerOf(chart))
    } else if (intent === 'pin') {
      // A click or tap pins the tooltip of the point under it, or, on nothing, closes this chart's
      if (!args.inChartArea || !present(chart, true)) tooltips.close(ownerOf(chart))
    }
  },

  afterDestroy(chart) {
    // Forget it first: releasing closes the tooltip, and a close would otherwise try to redraw the dead chart
    livingCharts.delete(ownerOf(chart))
    livingCharts.delete(stripOwnerOf(chart))
    tooltips.release(ownerOf(chart))
    tooltips.release(stripOwnerOf(chart))
  }
}

// When a tooltip closes (its button, Escape, a tap outside), clear the chart's own hover so that pointing at the same
// point again shows it again
tooltips.onClose(owner => {
  const chart = livingCharts.get(owner)
  if (chart && chart.canvas && chart.canvas.isConnected && chart.tooltip && chart.tooltip.getActiveElements().length > 0) {
    chart.tooltip.setActiveElements([], { x: 0, y: 0 })
    chart.update('none')
  }
})

let registered = false
/** Registers the plugin; every chart component calls it, once is enough. */
export function registerChartTooltip() {
  if (registered) return
  registered = true
  ChartJS.register(chartTooltipPlugin)
}

/** Put this in a chart's `plugins.tooltip` options. */
export const sharedTooltip = { enabled: false, external: externalTooltip }

/**
 * For a tooltip a chart draws itself, such as BatteryChart's decision strip: shows `strip` ({ left, top, lines } in the
 * chart container's pixels, lines[0] the title), or hides it when null. Call it from a synchronous watch.
 */
export function bridgeStripTooltip(chart, strip) {
  if (!chart || !chart.canvas) return
  const owner = stripOwnerOf(chart)
  livingCharts.set(owner, chart)
  if (!strip) {
    tooltips.hide(owner)
    return
  }
  const intent = intents.get(chart)
  if (intent !== 'hover' && intent !== 'pin') return
  const rect = chart.canvas.getBoundingClientRect()
  const x = rect.left + (strip.left - chart.canvas.offsetLeft)
  const y = rect.top + (strip.top + 6 - chart.canvas.offsetTop)
  tooltips.show({
    owner,
    content: contentFromLines(strip.lines, true),
    anchor: { x, y, width: POINT_SIZE, height: 0 },
    bounds: { left: rect.left, top: rect.top, right: rect.right, bottom: rect.bottom },
    pinned: intent === 'pin',
    ownerEl: chart.canvas
  })
}
