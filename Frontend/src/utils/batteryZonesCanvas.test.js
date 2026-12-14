import { describe, expect, it } from 'vitest'
import { drawAutoZoneArea, drawAutoZoneCeiling, drawAutoZoneFloor } from './batteryZonesCanvas.js'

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

describe('drawAutoZoneFloor', () => {
  it('draws the floor and the full label above it when it fits', () => {
    const { ctx, calls } = stubContext()
    drawAutoZoneFloor(ctx, chartArea, { startPx: 100, endPx: 500, floorY: 340 }, 'Auto, keeps at least 20%', 'Auto ≥ 20%', colours)
    expect(calls).toContainEqual(['moveTo', 100, 340])
    expect(calls).toContainEqual(['lineTo', 500, 340])
    expect(calls).toContainEqual(['fillText', 'Auto, keeps at least 20%', 300, expect.any(Number)])
    expect(calls.some(c => c[0] === 'fillText' && c[3] < 340)).toBe(true)
    expect(balanced(calls)).toBe(true)
  })

  it('falls back to the short label, then to none, as the zone narrows', () => {
    const short = stubContext()
    drawAutoZoneFloor(short.ctx, chartArea, { startPx: 100, endPx: 170, floorY: 340 }, 'Auto, keeps at least 20%', 'Auto ≥ 20%', colours)
    expect(short.calls).toContainEqual(['fillText', 'Auto ≥ 20%', expect.any(Number), expect.any(Number)])

    const none = stubContext()
    drawAutoZoneFloor(none.ctx, chartArea, { startPx: 100, endPx: 120, floorY: 340 }, 'Auto, keeps at least 20%', 'Auto ≥ 20%', colours)
    expect(none.calls.some(c => c[0] === 'fillText')).toBe(false)
  })

  it('tries a list of shorter labels widest first, so the default keeps its marker while there is room', () => {
    const labels = ['Auto (default) ≥ 20%', 'Auto ≥ 20%']
    const medium = stubContext()
    drawAutoZoneFloor(medium.ctx, chartArea, { startPx: 100, endPx: 220, floorY: 340 }, 'Auto (default), keeps at least 20%', labels, colours)
    expect(medium.calls).toContainEqual(['fillText', 'Auto (default) ≥ 20%', expect.any(Number), expect.any(Number)])

    const short = stubContext()
    drawAutoZoneFloor(short.ctx, chartArea, { startPx: 100, endPx: 170, floorY: 340 }, 'Auto (default), keeps at least 20%', labels, colours)
    expect(short.calls).toContainEqual(['fillText', 'Auto ≥ 20%', expect.any(Number), expect.any(Number)])

    const none = stubContext()
    drawAutoZoneFloor(none.ctx, chartArea, { startPx: 100, endPx: 120, floorY: 340 }, 'Auto (default), keeps at least 20%', labels, colours)
    expect(none.calls.some(c => c[0] === 'fillText')).toBe(false)
  })

  it('puts the label below a floor too near the top', () => {
    const { ctx, calls } = stubContext()
    drawAutoZoneFloor(ctx, chartArea, { startPx: 100, endPx: 500, floorY: 30 }, 'Auto, keeps at least 95%', null, colours)
    const text = calls.find(c => c[0] === 'fillText')
    expect(text[3]).toBeGreaterThan(30)
  })

  it('draws only the floor on a segment without a label', () => {
    const { ctx, calls } = stubContext()
    drawAutoZoneFloor(ctx, chartArea, { startPx: 100, endPx: 500, floorY: 340 }, null, 'Auto ≥ 20%', colours)
    expect(calls.some(c => c[0] === 'fillText')).toBe(false)
    expect(calls.filter(c => c[0] === 'stroke').length).toBe(1)
  })
})

describe('drawAutoZoneCeiling', () => {
  it('draws a faint dashed line across the zone and a caption under it, balanced', () => {
    const { ctx, calls } = stubContext()
    drawAutoZoneCeiling(ctx, chartArea, { startPx: 100, endPx: 500, ceilingY: 100 }, 'aim ≤ 80%', colours)
    expect(calls).toContainEqual(['setLineDash', [5, 4]])
    expect(calls).toContainEqual(['moveTo', 100, 100])
    expect(calls).toContainEqual(['lineTo', 500, 100])
    expect(calls).toContainEqual(['fillText', 'aim ≤ 80%', 105, 102])
    expect(balanced(calls)).toBe(true)
  })

  it('draws no caption when the segment is too narrow, or none is given, and nothing for an empty segment', () => {
    const narrow = stubContext()
    drawAutoZoneCeiling(narrow.ctx, chartArea, { startPx: 100, endPx: 120, ceilingY: 100 }, 'aim ≤ 80%', colours)
    expect(narrow.calls.some(c => c[0] === 'fillText')).toBe(false)
    expect(narrow.calls.some(c => c[0] === 'stroke')).toBe(true)

    const none = stubContext()
    drawAutoZoneCeiling(none.ctx, chartArea, { startPx: 100, endPx: 500, ceilingY: 100 }, null, colours)
    expect(none.calls.some(c => c[0] === 'fillText')).toBe(false)

    const empty = stubContext()
    drawAutoZoneCeiling(empty.ctx, chartArea, { startPx: 100, endPx: 100, ceilingY: 100 }, 'aim ≤ 80%', colours)
    expect(empty.calls).toEqual([])
  })

  it('keeps the line and its caption inside the chart, whatever the level', () => {
    const high = stubContext()
    drawAutoZoneCeiling(high.ctx, chartArea, { startPx: 100, endPx: 500, ceilingY: -50 }, 'aim ≤ 99%', colours)
    expect(high.calls).toContainEqual(['moveTo', 100, chartArea.top])
    const low = stubContext()
    drawAutoZoneCeiling(low.ctx, chartArea, { startPx: 100, endPx: 500, ceilingY: chartArea.bottom }, 'aim ≤ 0%', colours)
    expect(low.calls).toContainEqual(['fillText', 'aim ≤ 0%', 105, chartArea.bottom - 2])
  })
})
