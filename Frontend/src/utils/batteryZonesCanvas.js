// Canvas drawing for Auto battery zones on the Battery % chart (BatteryChart.vue's zoneRenderingPlugin). The manual
// import and export zones are drawn in the component itself; an Auto zone looks different enough (no direction, no
// arrow, a floor rather than a target) to have its own functions, kept here so a smoke test can run them against a
// stub context: a throw inside a Chart.js draw hook would blank the whole chart.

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
 * The floor line across the zone and, on the zone's widest segment, its label just above the line ("Auto, keeps at
 * least 20%", or the short label when that does not fit, or nothing). No arrow: an Auto zone has no direction.
 *
 * @param {{ startPx: number, endPx: number, floorY: number }} seg
 * @param {string|null} label - the full label, or null for a segment that carries none
 * @param {string|string[]|null} shortLabel - the shorter label, or several, widest first, tried in turn
 * @param {{ colour: string, labelBackground: string, labelText: string }} colours
 */
export function drawAutoZoneFloor(ctx, chartArea, seg, label, shortLabel, colours) {
  const width = seg.endPx - seg.startPx
  if (!(width > 0)) return
  const floorY = Math.max(chartArea.top, Math.min(chartArea.bottom, seg.floorY))

  ctx.save()
  ctx.globalAlpha = 0.9
  ctx.strokeStyle = colours.colour
  ctx.lineWidth = 1.5
  ctx.setLineDash([])
  ctx.beginPath()
  ctx.moveTo(seg.startPx, floorY)
  ctx.lineTo(seg.endPx, floorY)
  ctx.stroke()

  if (label) {
    ctx.font = 'bold 11px sans-serif'
    // The full label if it fits, else the first of the shorter ones (a string, or a list widest first) that does
    let text = null
    if (width > ctx.measureText(label).width + 16) {
      text = label
    } else {
      const fallbacks = Array.isArray(shortLabel) ? shortLabel : [shortLabel]
      text = fallbacks.find(candidate => candidate && width > ctx.measureText(candidate).width + 8) || null
    }

    if (text) {
      const padX = 6
      const pillW = ctx.measureText(text).width + padX * 2
      const pillH = 20
      const minCenter = chartArea.left + pillW / 2 + 2
      const maxCenter = chartArea.right - pillW / 2 - 2
      const centerX = Math.max(minCenter, Math.min(maxCenter, seg.startPx + width / 2))
      // Above the floor line, or below it when the floor is too near the top
      const pillY = floorY - pillH - 4 >= chartArea.top ? floorY - pillH - 4 : floorY + 4

      ctx.globalAlpha = 0.92
      ctx.fillStyle = colours.labelBackground
      ctx.strokeStyle = colours.colour
      ctx.lineWidth = 1
      ctx.beginPath()
      if (ctx.roundRect) {
        ctx.roundRect(centerX - pillW / 2, pillY, pillW, pillH, 4)
      } else {
        ctx.rect(centerX - pillW / 2, pillY, pillW, pillH)
      }
      ctx.fill()
      ctx.stroke()

      ctx.globalAlpha = 1
      ctx.fillStyle = colours.labelText
      ctx.textAlign = 'center'
      ctx.textBaseline = 'middle'
      ctx.fillText(text, centerX, pillY + pillH / 2 + 0.5)
    }
  }
  ctx.restore()
}

/**
 * The "aim no higher than" level (owner, 2026-12-14): a faint dashed line across the zone, much lighter than the floor's solid
 * one because it is advisory, with a small caption under it on the zone's widest segment, if the caption fits. Not called
 * at 100%, which is no limit.
 *
 * @param {{ startPx: number, endPx: number, ceilingY: number }} seg
 * @param {string|null} caption - e.g. "aim ≤ 80%", or null for a segment that carries none
 * @param {{ colour: string }} colours
 */
export function drawAutoZoneCeiling(ctx, chartArea, seg, caption, colours) {
  const width = seg.endPx - seg.startPx
  if (!(width > 0)) return
  const y = Math.max(chartArea.top, Math.min(chartArea.bottom, seg.ceilingY))

  ctx.save()
  ctx.globalAlpha = 0.55
  ctx.strokeStyle = colours.colour
  ctx.lineWidth = 1.25
  ctx.setLineDash([5, 4])
  ctx.beginPath()
  ctx.moveTo(seg.startPx, y)
  ctx.lineTo(seg.endPx, y)
  ctx.stroke()
  ctx.setLineDash([])

  if (caption) {
    ctx.font = '10px sans-serif'
    if (width > ctx.measureText(caption).width + 12) {
      ctx.globalAlpha = 0.85
      ctx.fillStyle = colours.colour
      ctx.textAlign = 'left'
      // Under the line, or above it when the line is too near the bottom
      const below = y + 12 <= chartArea.bottom
      ctx.textBaseline = below ? 'top' : 'bottom'
      ctx.fillText(caption, seg.startPx + 5, below ? y + 2 : y - 2)
    }
  }
  ctx.restore()
}
