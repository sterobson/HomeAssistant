import { describe, expect, it } from 'vitest'
import { drawAutoCaption, drawAutoZoneArea, drawAutoZoneCeiling, drawAutoZoneFloor } from './batteryZonesCanvas.js'
import { layoutChartCaptions } from './chartCaptionLayout.js'

// A stand-in 2D context that records every call and assignment, so the drawing code can run without a browser.
function stubContext() {
  const calls = []
  const state = {}
  const target = {
    measureText: text => ({ width: String(text).length * 5 })
  }
  const ctx = new Proxy(target, {
    get(obj, key) {
      if (key in obj) return obj[key]
      if (key in state) return state[key]
      return (...args) => { calls.push([key, ...args]) }
    },
    set(obj, key, value) {
      state[key] = value
      calls.push(['set', key, value])
      return true
    }
  })
  return { ctx, calls }
}

const chartArea = { left: 40, right: 1480, top: 20, bottom: 420 }
const colours = { colour: 'indigo', labelBackground: 'white', labelText: 'black' }
const balanced = calls => calls.filter(c => c[0] === 'save').length === calls.filter(c => c[0] === 'restore').length

describe('drawAutoZoneArea', () => {
  it('washes the zone above the floor and more strongly below it', () => {
    const { ctx, calls } = stubContext()
    drawAutoZoneArea(ctx, chartArea, { startPx: 100, endPx: 500, floorY: 340 }, 'indigo')
    const fills = calls.filter(c => c[0] === 'fillRect')
    expect(fills).toEqual([['fillRect', 100, 20, 400, 320], ['fillRect', 100, 340, 400, 80]])
    expect(calls).toContainEqual(['set', 'fillStyle', 'indigo'])
    expect(balanced(calls)).toBe(true)
  })

  it('outlines a pending zone, and draws nothing for an empty one', () => {
    const { ctx, calls } = stubContext()
    drawAutoZoneArea(ctx, chartArea, { startPx: 100, endPx: 500, floorY: 340 }, 'indigo', { pending: true, dashOffset: 4 })
    expect(calls.filter(c => c[0] === 'strokeRect').length).toBe(1)

    const empty = stubContext()
    drawAutoZoneArea(empty.ctx, chartArea, { startPx: 100, endPx: 100, floorY: 340 }, 'indigo')
    expect(empty.calls).toEqual([])
  })
})

// What BatteryChart does for one Auto segment: lay the captions out, then draw the lines and the captions that were placed
function drawZone(ctx, seg, { captions = null, aim = null } = {}) {
  const placed = layoutChartCaptions({
    area: chartArea, canvasArea: chartArea, measure: text => String(text).length * 5,
    autos: [{ key: 'a', startPx: seg.startPx, endPx: seg.endPx, targetY: seg.floorY, ceilingY: seg.ceilingY, targetTexts: captions, aimText: aim }]
  })
  drawAutoZoneFloor(ctx, chartArea, { startPx: seg.startPx, endPx: seg.endPx, floorY: seg.floorY }, colours)
  if (seg.ceilingY != null) drawAutoZoneCeiling(ctx, chartArea, { startPx: seg.startPx, endPx: seg.endPx, ceilingY: seg.ceilingY }, colours)
  drawAutoCaption(ctx, placed.get('target:a'), colours)
  drawAutoCaption(ctx, placed.get('aim:a'), colours)
}

describe('drawAutoZoneFloor', () => {
  it('draws the target as a faint dashed line, in the aim line\'s style, with the caption above it', () => {
    const { ctx, calls } = stubContext()
    drawZone(ctx, { startPx: 100, endPx: 500, floorY: 340 }, { captions: ['target ≥ 20%'] })
    expect(calls).toContainEqual(['setLineDash', [5, 4]])
    expect(calls).toContainEqual(['set', 'globalAlpha', 0.55])
    expect(calls).toContainEqual(['set', 'font', '10px sans-serif'])
    expect(calls).toContainEqual(['moveTo', 100, 340])
    expect(calls).toContainEqual(['lineTo', 500, 340])
    expect(calls).toContainEqual(['set', 'textBaseline', 'bottom'])
    expect(calls).toContainEqual(['fillText', 'target ≥ 20%', 105, 338])
    // No pill: nothing is filled or boxed
    expect(calls.some(c => c[0] === 'fill' || c[0] === 'roundRect' || c[0] === 'rect')).toBe(false)
    expect(balanced(calls)).toBe(true)
  })

  it('tries a list of captions widest first, so the default keeps its marker while there is room', () => {
    const captions = ['Auto (default) target ≥ 20%', 'target ≥ 20%']
    const wide = stubContext()
    drawZone(wide.ctx, { startPx: 100, endPx: 400, floorY: 340 }, { captions })
    expect(wide.calls).toContainEqual(['fillText', 'Auto (default) target ≥ 20%', 105, 338])

    const medium = stubContext()
    drawZone(medium.ctx, { startPx: 100, endPx: 220, floorY: 340 }, { captions })
    expect(medium.calls).toContainEqual(['fillText', 'target ≥ 20%', 105, 338])

    const none = stubContext()
    drawZone(none.ctx, { startPx: 100, endPx: 120, floorY: 340 }, { captions })
    expect(none.calls.some(c => c[0] === 'fillText')).toBe(false)
    expect(none.calls.some(c => c[0] === 'stroke')).toBe(true)
  })

  it('puts the caption below a line too near the top', () => {
    const { ctx, calls } = stubContext()
    drawZone(ctx, { startPx: 100, endPx: 500, floorY: 30 }, { captions: ['target ≥ 95%'] })
    expect(calls).toContainEqual(['set', 'textBaseline', 'top'])
    expect(calls).toContainEqual(['fillText', 'target ≥ 95%', 105, 32])
  })

  it('draws only the line on a segment without a caption, and nothing for an empty one', () => {
    const { ctx, calls } = stubContext()
    drawZone(ctx, { startPx: 100, endPx: 500, floorY: 340 })
    expect(calls.some(c => c[0] === 'fillText')).toBe(false)
    expect(calls.filter(c => c[0] === 'stroke').length).toBe(1)

    const empty = stubContext()
    drawAutoZoneFloor(empty.ctx, chartArea, { startPx: 100, endPx: 100, floorY: 340 }, colours)
    expect(empty.calls).toEqual([])
  })

  it('keeps its caption above its own line and the aim caption under the aim line, so they do not meet', () => {
    const { ctx, calls } = stubContext()
    drawZone(ctx, { startPx: 100, endPx: 500, floorY: 340, ceilingY: 60 }, { captions: ['target ≥ 20%'], aim: 'aim ≤ 90%' })
    const target = calls.find(c => c[0] === 'fillText' && c[1] === 'target ≥ 20%')
    const aim = calls.find(c => c[0] === 'fillText' && c[1] === 'aim ≤ 90%')
    expect(target[3]).toBeLessThan(340)
    expect(aim[3]).toBeGreaterThan(60)
  })

  it('writes target 95 and aim 97, three px apart, as two captions, the aim above its line and the target below its own', () => {
    const { ctx, calls } = stubContext()
    drawZone(ctx, { startPx: 100, endPx: 500, floorY: 60, ceilingY: 57 }, { captions: ['target ≥ 95%'], aim: 'aim ≤ 97%' })
    const target = calls.find(c => c[0] === 'fillText' && c[1] === 'target ≥ 95%')
    const aim = calls.find(c => c[0] === 'fillText' && c[1] === 'aim ≤ 97%')
    expect(target).toBeTruthy()
    expect(aim).toBeTruthy()
    expect(aim[3]).toBeLessThan(57)
    expect(target[3]).toBeGreaterThan(60)
  })
})

describe('drawAutoZoneCeiling', () => {
  it('draws a faint dashed line across the zone and a caption under it, balanced', () => {
    const { ctx, calls } = stubContext()
    drawZone(ctx, { startPx: 100, endPx: 500, floorY: 300, ceilingY: 100 }, { aim: 'aim ≤ 80%' })
    expect(calls).toContainEqual(['setLineDash', [5, 4]])
    expect(calls).toContainEqual(['moveTo', 100, 100])
    expect(calls).toContainEqual(['lineTo', 500, 100])
    expect(calls).toContainEqual(['fillText', 'aim ≤ 80%', 105, 102])
    expect(balanced(calls)).toBe(true)
  })

  it('draws no caption when the segment is too narrow, or none is given, and nothing for an empty segment', () => {
    const narrow = stubContext()
    drawZone(narrow.ctx, { startPx: 100, endPx: 120, floorY: 300, ceilingY: 100 }, { aim: 'aim ≤ 80%' })
    expect(narrow.calls.some(c => c[0] === 'fillText')).toBe(false)
    expect(narrow.calls.some(c => c[0] === 'stroke')).toBe(true)

    const none = stubContext()
    drawZone(none.ctx, { startPx: 100, endPx: 500, floorY: 300, ceilingY: 100 })
    expect(none.calls.some(c => c[0] === 'fillText')).toBe(false)

    const empty = stubContext()
    drawAutoZoneCeiling(empty.ctx, chartArea, { startPx: 100, endPx: 100, ceilingY: 100 }, colours)
    expect(empty.calls).toEqual([])
  })

  it('keeps the line and its caption inside the chart, whatever the level', () => {
    const high = stubContext()
    drawZone(high.ctx, { startPx: 100, endPx: 500, floorY: 300, ceilingY: -50 }, { aim: 'aim ≤ 99%' })
    expect(high.calls).toContainEqual(['moveTo', 100, chartArea.top])
    const low = stubContext()
    drawZone(low.ctx, { startPx: 100, endPx: 500, floorY: 300, ceilingY: chartArea.bottom }, { aim: 'aim ≤ 0%' })
    expect(low.calls).toContainEqual(['fillText', 'aim ≤ 0%', 105, chartArea.bottom - 2])
  })
})

describe('drawAutoCaption', () => {
  it('draws nothing for a caption that was not placed', () => {
    const { ctx, calls } = stubContext()
    drawAutoCaption(ctx, undefined, colours)
    expect(calls).toEqual([])
  })
})
