// Canvas drawing for the battery chart's "what the battery did" strip and the VPP plan lines (BatteryChart.vue's
// batteryDecisionsPlugin). Plain functions of the canvas context and the chart's scales, so a smoke test can run them
// against a stub context: a throw inside a Chart.js draw hook would blank the whole chart.

import { isBoostDecision, isVppDecision } from './batteryDecisions.js'

// The strip sits just below the plot area, in room the x axis leaves by pushing its tick labels down
// (DECISION_STRIP_SPACE), so it never covers the zones' edge icons and a click on it never reaches the zone editor.
export const DECISION_STRIP_GAP = 3
export const DECISION_STRIP_HEIGHT = 12
export const DECISION_STRIP_SPACE = DECISION_STRIP_GAP + DECISION_STRIP_HEIGHT + 4

export const PLAN_RESERVE_DASH = [6, 4]
export const PLAN_HOLD_DASH = [2, 3]

/** Where the strip is drawn, in canvas pixels. */
export function decisionStripRect(chartArea) {
  const top = chartArea.bottom + DECISION_STRIP_GAP
  return { left: chartArea.left, right: chartArea.right, top, bottom: top + DECISION_STRIP_HEIGHT }
}

/** The fill for a decision's state: charging as the import zones, discharging as the export zones, holding neutral. */
export function decisionStateColour(state, colours) {
  if (state === 'ForceCharging') return colours.charging
  if (state === 'ForceDischarging') return colours.discharging
  if (state === 'Stopped') return colours.stopped
  return colours.selfUse
}

function segmentPixels(xScale, chartArea, segment) {
  return {
    left: Math.max(chartArea.left, xScale.getPixelForValue(segment.startMinutes)),
    right: Math.min(chartArea.right, xScale.getPixelForValue(segment.endMinutes))
  }
}

/**
 * Draw the strip: one block per segment, self-use only a faint wash, a VPP decision hatched in the VPP colour with
 * "VPP" on it when there is room.
 *
 * @param {CanvasRenderingContext2D} ctx
 * @param {{ left, right, top, bottom }} chartArea
 * @param {{ getPixelForValue(minutes): number }} xScale
 * @param {Array} segments - from decisionSegmentsForDay
 * @param {{ charging, discharging, stopped, selfUse, vpp, boost, labelBackground, labelText }} colours
 */
export function drawDecisionStrip(ctx, chartArea, xScale, segments, colours) {
  if (!Array.isArray(segments) || segments.length === 0) return
  const strip = decisionStripRect(chartArea)
  const height = strip.bottom - strip.top

  ctx.save()
  for (const segment of segments) {
    const { left, right } = segmentPixels(xScale, chartArea, segment)
    const width = right - left
    if (!(width > 0.5)) continue
    const selfUse = segment.state !== 'ForceCharging' && segment.state !== 'ForceDischarging' && segment.state !== 'Stopped'

    ctx.globalAlpha = selfUse ? 0.15 : 0.85
    ctx.fillStyle = decisionStateColour(segment.state, colours)
    ctx.fillRect(left, strip.top, width, height)

    if (isVppDecision(segment)) {
      ctx.save()
      ctx.beginPath()
      ctx.rect(left, strip.top, width, height)
      ctx.clip()
      ctx.globalAlpha = 1
      ctx.strokeStyle = colours.vpp
      ctx.lineWidth = 2
      ctx.beginPath()
      for (let x = left - height; x < right; x += 6) {
        ctx.moveTo(x, strip.bottom)
        ctx.lineTo(x + height, strip.top)
      }
      ctx.stroke()
      ctx.restore()

      ctx.globalAlpha = 1
      ctx.strokeStyle = colours.vpp
      ctx.lineWidth = 1
      ctx.strokeRect(left + 0.5, strip.top + 0.5, Math.max(0, width - 1), height - 1)

      ctx.font = 'bold 9px sans-serif'
      const textWidth = ctx.measureText('VPP').width
      if (width > textWidth + 10) {
        const centerX = left + width / 2
        ctx.fillStyle = colours.labelBackground
        ctx.fillRect(centerX - textWidth / 2 - 2, strip.top + 1, textWidth + 4, height - 2)
        ctx.fillStyle = colours.labelText
        ctx.textAlign = 'center'
        ctx.textBaseline = 'middle'
        ctx.fillText('VPP', centerX, strip.top + height / 2 + 0.5)
      }
    }

    if (isBoostDecision(segment)) {
      // The owner's battery action (2026-12-02): outlined in its colour with a heavy top edge, and "Action" on it when there is room,
      // so it reads as a row of its own on the strip even when the battery did nothing different (a "don't export" over self-use).
      const colour = colours.boost || colours.vpp
      ctx.globalAlpha = 1
      ctx.strokeStyle = colour
      ctx.lineWidth = 1
      ctx.strokeRect(left + 0.5, strip.top + 0.5, Math.max(0, width - 1), height - 1)
      ctx.lineWidth = 3
      ctx.beginPath()
      ctx.moveTo(left, strip.top + 1.5)
      ctx.lineTo(right, strip.top + 1.5)
      ctx.stroke()

      ctx.font = 'bold 9px sans-serif'
      const textWidth = ctx.measureText('Action').width
      if (width > textWidth + 10) {
        const centerX = left + width / 2
        ctx.fillStyle = colours.labelBackground
        ctx.fillRect(centerX - textWidth / 2 - 2, strip.top + 3, textWidth + 4, height - 5)
        ctx.fillStyle = colours.labelText
        ctx.textAlign = 'center'
        ctx.textBaseline = 'middle'
        ctx.fillText('Action', centerX, strip.top + height / 2 + 1.5)
      }
    }
  }
  ctx.restore()
}

/** The fill for a planned action (utils/autoPlan.js): the same colours as the history's states. */
export function plannedActionColour(action, colours) {
  if (action === 'charge') return colours.charging
  if (action === 'export') return colours.discharging
  if (action === 'hold') return colours.stopped
  return colours.selfUse
}

/**
 * Draw the planned part of the strip (from plannedSegmentsForDay), after the history: the same colours, but lighter,
 * with a dashed outline along the top so it reads as "not done yet". Self-use is only the faintest wash.
 *
 * @param {Array} segments - from plannedSegmentsForDay
 * @param {{ charging, discharging, stopped, selfUse }} colours
 */
export function drawPlannedStrip(ctx, chartArea, xScale, segments, colours) {
  if (!Array.isArray(segments) || segments.length === 0) return
  const strip = decisionStripRect(chartArea)
  const height = strip.bottom - strip.top

  ctx.save()
  for (const segment of segments) {
    const { left, right } = segmentPixels(xScale, chartArea, segment)
    const width = right - left
    if (!(width > 0.5)) continue
    const colour = plannedActionColour(segment.action, colours)
    const selfUse = segment.action !== 'charge' && segment.action !== 'export' && segment.action !== 'hold'

    ctx.globalAlpha = selfUse ? 0.08 : 0.35
    ctx.fillStyle = colour
    ctx.fillRect(left, strip.top, width, height)

    ctx.globalAlpha = selfUse ? 0.35 : 0.8
    ctx.strokeStyle = colour
    ctx.lineWidth = 1
    ctx.setLineDash([3, 2])
    ctx.strokeRect(left + 0.5, strip.top + 0.5, Math.max(0, width - 1), height - 1)
    ctx.setLineDash([])
  }
  ctx.restore()
}

/** How faint the reserve line is where it has been cut to a full battery: it is not a target the battery could meet. */
export const PLAN_CAPPED_ALPHA = 0.4

/**
 * Draw the VPP plan on the battery % axis: a dashed reserve line ("Kept for the VPP event") and a dotted line for what
 * the event alone needs, kept inside the plot area. A point with `gapBefore` starts the line afresh (the app leaves out
 * the stretches inside Auto zones), and a stretch of the reserve that was cut to full is drawn fainter.
 *
 * @param {object} plan - from planLinesForDay: { points: [{ minutes, reservePercent, holdPercent, reserveCapped?, gapBefore? }] }
 * @param {{ getPixelForValue(percent): number }} yScale - the chart's yCharge scale
 */
export function drawPlanLines(ctx, chartArea, xScale, yScale, plan, colour) {
  if (!plan || !Array.isArray(plan.points) || plan.points.length < 2) return

  ctx.save()
  ctx.beginPath()
  ctx.rect(chartArea.left, chartArea.top, chartArea.right - chartArea.left, chartArea.bottom - chartArea.top)
  ctx.clip()
  ctx.strokeStyle = colour
  ctx.lineWidth = 2
  ctx.lineCap = 'butt'

  for (const [key, dash] of [['reservePercent', PLAN_RESERVE_DASH], ['holdPercent', PLAN_HOLD_DASH]]) {
    ctx.setLineDash(dash)
    // One path per run of steps that look alike and are not split by a gap, so the dashes run on along it instead of
    // starting afresh at every 15-minute point. A step touching a cut point takes the cut look.
    let previous = null
    let runAlpha = null
    const finishRun = () => {
      if (runAlpha !== null) {
        ctx.globalAlpha = runAlpha
        ctx.stroke()
        runAlpha = null
      }
    }
    for (const point of plan.points) {
      const faint = key === 'reservePercent' && point.reserveCapped === true
      const x = xScale.getPixelForValue(point.minutes)
      const y = yScale.getPixelForValue(point[key])
      if (previous && !point.gapBefore) {
        const alpha = faint || previous.faint ? PLAN_CAPPED_ALPHA : 1
        if (alpha !== runAlpha) {
          finishRun()
          ctx.beginPath()
          ctx.moveTo(previous.x, previous.y)
          runAlpha = alpha
        }
        ctx.lineTo(x, y)
      } else {
        finishRun()
      }
      previous = { x, y, faint }
    }
    finishRun()
    ctx.globalAlpha = 1
  }
  ctx.setLineDash([])
  ctx.restore()
}

/**
 * What Auto plans for the next event: a ring on the predicted battery line at the event's start, with the planned charge
 * ("Planned for the event: 62%") beside it, kept inside the plot area. The label sits to the left of the point (right
 * of it when there is no room), above it.
 *
 * @param {{ minutes: number, percent: number, label: string }|null} marker - from autoEventMarker
 * @param {{ colour, labelBackground, labelText }} colours
 */
export function drawEventMarker(ctx, chartArea, xScale, yScale, marker, colours) {
  const box = eventMarkerBox(ctx, chartArea, xScale, yScale, marker)
  if (!box) return

  ctx.save()
  ctx.beginPath()
  ctx.rect(chartArea.left, chartArea.top, chartArea.right - chartArea.left, chartArea.bottom - chartArea.top)
  ctx.clip()

  ctx.fillStyle = colours.labelBackground
  ctx.strokeStyle = colours.colour
  ctx.lineWidth = 2
  ctx.beginPath()
  ctx.arc(box.x, box.y, 5, 0, Math.PI * 2)
  ctx.fill()
  ctx.stroke()

  ctx.font = 'bold 11px sans-serif'
  ctx.fillStyle = colours.labelBackground
  ctx.strokeStyle = colours.colour
  ctx.lineWidth = 1
  ctx.beginPath()
  if (ctx.roundRect) ctx.roundRect(box.left, box.top, box.right - box.left, box.bottom - box.top, 4)
  else ctx.rect(box.left, box.top, box.right - box.left, box.bottom - box.top)
  ctx.fill()
  ctx.stroke()
  ctx.fillStyle = colours.labelText
  ctx.textAlign = 'left'
  ctx.textBaseline = 'middle'
  ctx.fillText(marker.label, box.left + EVENT_LABEL_PAD_X, box.top + (box.bottom - box.top) / 2 + 0.5)
  ctx.restore()
}

const EVENT_LABEL_PAD_X = 5

/**
 * Where the planned-event marker's ring and label box go: the ring at (x, y) and the box, so that the chart's other captions can keep
 * clear of it. Null when the marker is missing or its time is off the plot. The same numbers `drawEventMarker` draws with.
 *
 * @returns {{ x: number, y: number, left: number, top: number, right: number, bottom: number }|null}
 */
export function eventMarkerBox(ctx, chartArea, xScale, yScale, marker) {
  if (!marker || !Number.isFinite(marker.minutes) || !Number.isFinite(marker.percent)) return null
  const x = xScale.getPixelForValue(marker.minutes)
  const y = yScale.getPixelForValue(marker.percent)
  if (!(x >= chartArea.left - 1 && x <= chartArea.right + 1)) return null

  ctx.save()
  ctx.font = 'bold 11px sans-serif'
  const textWidth = ctx.measureText(marker.label).width
  ctx.restore()
  const boxWidth = textWidth + EVENT_LABEL_PAD_X * 2
  const boxHeight = 18
  const roomLeft = x - 9 - boxWidth >= chartArea.left
  let left = roomLeft ? x - 9 - boxWidth : x + 9
  left = Math.max(chartArea.left + 2, Math.min(left, chartArea.right - boxWidth - 2))
  // Above the point unless that leaves the plot area
  let top = y - boxHeight - 6
  if (top < chartArea.top + 2) top = y + 8
  return { x, y, left, top, right: left + boxWidth, bottom: top + boxHeight }
}

/**
 * A small canvas with a line in the plan's dash, used as the legend's point style for the plan's point-less datasets
 * (Chart.js draws a point style without the dataset's dash). 12 px wide: the legend's box is the font size with point
 * styles on (12 px, or 8 on a phone), and a wider image runs into the label. Null where there is no document.
 */
export function lineSwatch(colour, dash, width = 12, height = 6) {
  if (typeof document === 'undefined') return null
  const canvas = document.createElement('canvas')
  canvas.width = width
  canvas.height = height
  const ctx = canvas.getContext && canvas.getContext('2d')
  if (!ctx) return null
  ctx.strokeStyle = colour
  ctx.lineWidth = 2
  ctx.setLineDash(dash)
  ctx.beginPath()
  ctx.moveTo(0, height / 2)
  ctx.lineTo(width, height / 2)
  ctx.stroke()
  return canvas
}
