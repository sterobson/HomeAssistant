import { describe, expect, it } from 'vitest'
import {
  DECISION_STRIP_GAP,
  DECISION_STRIP_HEIGHT,
  PLAN_CAPPED_ALPHA,
  decisionStateColour,
  decisionStripRect,
  drawDecisionStrip,
  drawEventMarker,
  drawPlanLines,
  drawPlannedStrip,
  plannedActionColour
} from './batteryDecisionsCanvas.js'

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
const xScale = { getPixelForValue: minutes => chartArea.left + minutes }
const yScale = { getPixelForValue: percent => chartArea.bottom - percent * 4 }
const colours = {
  charging: 'red', discharging: 'green', stopped: 'grey', selfUse: 'grey', vpp: 'amber',
  labelBackground: 'white', labelText: 'black'
}

describe('decisionStripRect', () => {
  it('sits just below the plot area', () => {
    expect(decisionStripRect(chartArea)).toEqual({
      left: 40,
      right: 1480,
      top: 420 + DECISION_STRIP_GAP,
      bottom: 420 + DECISION_STRIP_GAP + DECISION_STRIP_HEIGHT
    })
  })
})

describe('decisionStateColour', () => {
  it('colours each state', () => {
    expect(decisionStateColour('ForceCharging', colours)).toBe('red')
    expect(decisionStateColour('ForceDischarging', colours)).toBe('green')
    expect(decisionStateColour('Stopped', colours)).toBe('grey')
    expect(decisionStateColour('NormalTOU', colours)).toBe('grey')
  })
})

describe('drawDecisionStrip', () => {
  it('fills each segment below the plot and labels a wide VPP one', () => {
    const { ctx, calls } = stubContext()
    drawDecisionStrip(ctx, chartArea, xScale, [
      { startMinutes: 0, endMinutes: 300, state: 'ForceCharging', cause: 'zone' },
      { startMinutes: 300, endMinutes: 900, state: 'NormalTOU', cause: 'default' },
      { startMinutes: 900, endMinutes: 1020, state: 'Stopped', cause: 'vpp' }
    ], colours)

    const fills = calls.filter(c => c[0] === 'fillRect')
    expect(fills[0]).toEqual(['fillRect', 40, 423, 300, 12])
    expect(fills.every(c => c[2] > chartArea.bottom)).toBe(true)
    expect(calls).toContainEqual(['fillText', 'VPP', 40 + 960, expect.any(Number)])
    expect(calls.filter(c => c[0] === 'save').length).toBe(calls.filter(c => c[0] === 'restore').length)
  })

  it('draws nothing for no segments, or one too narrow to see', () => {
    const { ctx, calls } = stubContext()
    drawDecisionStrip(ctx, chartArea, xScale, [], colours)
    drawDecisionStrip(ctx, chartArea, xScale, [{ startMinutes: 10, endMinutes: 10.2, state: 'Stopped', cause: 'vpp' }], colours)
    expect(calls.filter(c => c[0] === 'fillRect')).toEqual([])
  })
})

describe('drawPlanLines', () => {
  it('draws a dashed reserve line and a dotted hold line through the points', () => {
    const { ctx, calls } = stubContext()
    drawPlanLines(ctx, chartArea, xScale, yScale, {
      points: [
        { minutes: 900, reservePercent: 40, holdPercent: 30 },
        { minutes: 1020, reservePercent: 45, holdPercent: 30 }
      ]
    }, 'amber')

    expect(calls.filter(c => c[0] === 'stroke').length).toBe(2)
    expect(calls).toContainEqual(['moveTo', 940, 260])
    expect(calls).toContainEqual(['lineTo', 1060, 240])
    expect(calls).toContainEqual(['moveTo', 940, 300])
    expect(calls).toContainEqual(['clip'])
  })

  it('draws nothing without a plan', () => {
    const { ctx, calls } = stubContext()
    drawPlanLines(ctx, chartArea, xScale, yScale, null, 'amber')
    expect(calls).toEqual([])
  })

  it('draws the stretch where the reserve was cut to full fainter, as one path with the rest', () => {
    const { ctx, calls } = stubContext()
    drawPlanLines(ctx, chartArea, xScale, yScale, {
      points: [
        { minutes: 600, reservePercent: 100, holdPercent: 66, reserveCapped: true },
        { minutes: 615, reservePercent: 100, holdPercent: 66, reserveCapped: true },
        { minutes: 630, reservePercent: 95, holdPercent: 66 },
        { minutes: 645, reservePercent: 90, holdPercent: 66 }
      ]
    }, 'amber')

    const alphas = calls.filter(c => c[0] === 'set' && c[1] === 'globalAlpha').map(c => c[2])
    // The reserve: faint (including the step out of the cut), then full; the hold line and the reset: full
    expect(alphas.slice(0, 2)).toEqual([PLAN_CAPPED_ALPHA, 1])
    expect(calls.filter(c => c[0] === 'stroke').length).toBe(3)
    expect(calls.filter(c => c[0] === 'save').length).toBe(calls.filter(c => c[0] === 'restore').length)
  })

  it('does not join across a gap the app left', () => {
    const { ctx, calls } = stubContext()
    drawPlanLines(ctx, chartArea, xScale, yScale, {
      points: [
        { minutes: 600, reservePercent: 50, holdPercent: 40 },
        { minutes: 615, reservePercent: 50, holdPercent: 40 },
        { minutes: 780, reservePercent: 48, holdPercent: 40, gapBefore: true },
        { minutes: 795, reservePercent: 47, holdPercent: 40 }
      ]
    }, 'amber')

    // Two paths for each of the two lines
    expect(calls.filter(c => c[0] === 'stroke').length).toBe(4)
    expect(calls).not.toContainEqual(['lineTo', 820, 260])
    expect(calls).toContainEqual(['moveTo', 820, 228])
  })
})

describe('drawEventMarker', () => {
  const eventColours = { colour: 'amber', labelBackground: 'white', labelText: 'black' }
  const marker = { minutes: 1170, percent: 62, label: 'Planned for the event: 62%' }

  it('rings the planned charge at the event start and labels it', () => {
    const { ctx, calls } = stubContext()
    drawEventMarker(ctx, chartArea, xScale, yScale, marker, eventColours)

    expect(calls).toContainEqual(['arc', 1210, 172, 5, 0, Math.PI * 2])
    expect(calls).toContainEqual(['fillText', 'Planned for the event: 62%', expect.any(Number), expect.any(Number)])
    expect(calls.filter(c => c[0] === 'save').length).toBe(calls.filter(c => c[0] === 'restore').length)
  })

  it('keeps the label inside the plot area at both edges', () => {
    for (const minutes of [0, 1440]) {
      const { ctx, calls } = stubContext()
      drawEventMarker(ctx, chartArea, xScale, yScale, { ...marker, minutes }, eventColours)
      const text = calls.find(c => c[0] === 'fillText')
      expect(text[2]).toBeGreaterThanOrEqual(chartArea.left)
      expect(text[2] + 25 * 5).toBeLessThanOrEqual(chartArea.right)
    }
  })

  it('draws nothing without a marker or with an unreadable one', () => {
    const { ctx, calls } = stubContext()
    drawEventMarker(ctx, chartArea, xScale, yScale, null, eventColours)
    drawEventMarker(ctx, chartArea, xScale, yScale, { ...marker, percent: NaN }, eventColours)
    expect(calls).toEqual([])
  })
})

describe('drawPlannedStrip', () => {
  it('fills each planned stretch lighter, with a dashed outline, below the plot', () => {
    const { ctx, calls } = stubContext()
    drawPlannedStrip(ctx, chartArea, xScale, [
      { startMinutes: 850, endMinutes: 900, action: 'charge', planned: true },
      { startMinutes: 900, endMinutes: 1440, action: 'selfUse', planned: true }
    ], colours)

    const fills = calls.filter(c => c[0] === 'fillRect')
    expect(fills[0]).toEqual(['fillRect', 890, 423, 50, 12])
    expect(calls).toContainEqual(['set', 'fillStyle', 'red'])
    expect(calls.filter(c => c[0] === 'strokeRect').length).toBe(2)
    expect(calls.filter(c => c[0] === 'save').length).toBe(calls.filter(c => c[0] === 'restore').length)
  })

  it('draws nothing without segments', () => {
    const { ctx, calls } = stubContext()
    drawPlannedStrip(ctx, chartArea, xScale, [], colours)
    expect(calls).toEqual([])
  })
})

describe('plannedActionColour', () => {
  it('colours each planned action as the history colours its state', () => {
    expect(plannedActionColour('charge', colours)).toBe('red')
    expect(plannedActionColour('export', colours)).toBe('green')
    expect(plannedActionColour('hold', colours)).toBe('grey')
    expect(plannedActionColour('selfUse', colours)).toBe('grey')
  })
})

describe('drawDecisionStrip with an action boost', () => {
  it('outlines a boost decision in its colour and names it when there is room, even when the battery did nothing different', () => {
    const { ctx, calls } = stubContext()
    drawDecisionStrip(ctx, chartArea, xScale, [
      { startMinutes: 600, endMinutes: 900, state: 'NormalTOU', cause: 'boost' }
    ], { ...colours, boost: 'teal' })

    expect(calls).toContainEqual(['fillText', 'Action', 790, expect.any(Number)])
    expect(calls.filter(c => c[0] === 'set' && c[1] === 'strokeStyle').map(c => c[2])).toContain('teal')
    // a narrow one is outlined but not labelled
    const narrow = stubContext()
    drawDecisionStrip(narrow.ctx, chartArea, xScale, [{ startMinutes: 600, endMinutes: 620, state: 'Stopped', cause: 'boost' }], { ...colours, boost: 'teal' })
    expect(narrow.calls.some(c => c[0] === 'fillText')).toBe(false)
    expect(narrow.calls.some(c => c[0] === 'strokeRect')).toBe(true)
  })
})
