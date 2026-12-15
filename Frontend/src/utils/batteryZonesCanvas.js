// Canvas drawing for Auto battery zones on the Battery % chart (BatteryChart.vue's zoneRenderingPlugin). The manual
// import and export zones are drawn in the component itself; an Auto zone looks different enough (no direction, no
// arrow, a soft target rather than a destination) to have its own functions, kept here so a smoke test can run them against a
// stub context: a throw inside a Chart.js draw hook would blank the whole chart.

import { clampToArea } from './chartCaptionLayout.js'

/**
 * The zone's area: a faint wash over its whole height (the app may charge, hold or export anywhere in it), a little
 * stronger below the floor it keeps, and its edges. A pending (unsaved) zone gets a moving dashed outline.
 *
 * @param {CanvasRenderingContext2D} ctx
 * @param {{ left, right, top, bottom }} chartArea
 * @param {{ startPx: number, endPx: number, floorY: number }} seg - the segment's pixels and its floor's y
 * @param {string} colour - the Auto zone colour (--color-auto)
 * @param {{ pending?: boolean, dashOffset?: number }} [options]
 */
export function drawAutoZoneArea(ctx, chartArea, seg, colour, { pending = false, dashOffset = 0 } = {}) {
  const width = seg.endPx - seg.startPx
  if (!(width > 0)) return
  const floorY = Math.max(chartArea.top, Math.min(chartArea.bottom, seg.floorY))

  ctx.save()
  ctx.fillStyle = colour
  ctx.globalAlpha = 0.07
  ctx.fillRect(seg.startPx, chartArea.top, width, floorY - chartArea.top)
  ctx.globalAlpha = 0.16
  ctx.fillRect(seg.startPx, floorY, width, chartArea.bottom - floorY)

  ctx.globalAlpha = 0.4
  ctx.strokeStyle = colour
  ctx.lineWidth = 1.5
  if (pending) {
    ctx.setLineDash([8, 4])
    ctx.lineDashOffset = -dashOffset
  } else {
    ctx.setLineDash([])
  }
  ctx.beginPath()
  ctx.moveTo(seg.startPx, chartArea.top)
  ctx.lineTo(seg.startPx, chartArea.bottom)
  ctx.moveTo(seg.endPx, chartArea.top)
  ctx.lineTo(seg.endPx, chartArea.bottom)
  ctx.stroke()

  if (pending) {
    ctx.globalAlpha = 0.6
    ctx.lineWidth = 2
    ctx.strokeRect(seg.startPx, chartArea.top, width, chartArea.bottom - chartArea.top)
  }
  ctx.setLineDash([])
  ctx.restore()
}

/**
 * The target line (owner, 2026-12-15: drawn like the "aim no higher than" line, which the owner prefers to a solid line with a
 * pill): a faint dashed line across the zone. Its caption ("target ≥ 20%") is drawn by `drawAutoCaption` where
 * `chartCaptionLayout.js` placed it. No arrow: an Auto zone has no direction.
 *
 * @param {{ startPx: number, endPx: number, floorY: number }} seg
 * @param {{ colour: string }} colours
 */
export function drawAutoZoneFloor(ctx, chartArea, seg, colours) {
  drawDashedLine(ctx, chartArea, seg.startPx, seg.endPx, seg.floorY, colours)
}

/**
 * The "aim no higher than" level (owner, 2026-12-14): a faint dashed line across the zone, much lighter than the floor's solid
 * one because it is advisory. Not called at 100%, which is no limit. Its caption is `drawAutoCaption`'s.
 *
 * @param {{ startPx: number, endPx: number, ceilingY: number }} seg
 * @param {{ colour: string }} colours
 */
export function drawAutoZoneCeiling(ctx, chartArea, seg, colours) {
  drawDashedLine(ctx, chartArea, seg.startPx, seg.endPx, seg.ceilingY, colours)
}

function drawDashedLine(ctx, chartArea, startPx, endPx, lineY, colours) {
  if (!(endPx - startPx > 0)) return
  const y = clampToArea(chartArea, lineY)
  ctx.save()
  ctx.globalAlpha = 0.55
  ctx.strokeStyle = colours.colour
  ctx.lineWidth = 1.25
  ctx.setLineDash([5, 4])
  ctx.beginPath()
  ctx.moveTo(startPx, y)
  ctx.lineTo(endPx, y)
  ctx.stroke()
  ctx.setLineDash([])
  ctx.restore()
}

/**
 * An Auto zone's caption ("target ≥ 20%", "aim ≤ 80%") at the place `chartCaptionLayout.js` chose for it: a small 10px text above or
 * under its line, in the zone's colour.
 *
 * @param {{ text: string, x: number, y: number, baseline: 'top'|'bottom' }} placed - a candidate from the layout
 * @param {{ colour: string }} colours
 */
export function drawAutoCaption(ctx, placed, colours) {
  if (!placed || !placed.text) return
  ctx.save()
  ctx.font = '10px sans-serif'
  ctx.globalAlpha = 0.85
  ctx.fillStyle = colours.colour
  ctx.textAlign = 'left'
  ctx.textBaseline = placed.baseline
  ctx.fillText(placed.text, placed.x, placed.y)
  ctx.restore()
}
