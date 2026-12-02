import { describe, expect, it } from 'vitest'
import {
  dailyProjectionTotals,
  dailyTotalsTooltipLines,
  normaliseProjection,
  outlookModel,
  outlookTooltipLines
} from './projection.js'

// The owner's usage boosts as they come through the projection (see utils/usageBoosts.js). A raw point as the API sends it.
const point = (at, extra = {}) => ({
  at, socPercent: 50, solarKwh: 0, loadKwh: 0.5, importKwh: 0, exportKwh: 0, clippedKwh: 0, costPence: 0, action: 'selfUse', reason: '', vpp: false, ...extra
})
const iso = ms => new Date(ms).toISOString().replace('.000Z', '.0000000Z')
const HOUR = 3600000
const run = (fromMs, hours, make = () => ({})) =>
  Array.from({ length: hours }, (_, i) => point(iso(fromMs + i * HOUR), make(i)))
const projectionOf = (raw) => normaliseProjection({ generatedAt: '2026-12-02T12:10:00Z', projection: raw })

// Wed 2 Dec 2026, 12:10 GMT; the projection began at 12:00
const NOW = new Date('2026-12-02T12:10:00Z')
const START = Date.parse('2026-12-02T12:00:00Z')

describe("the owner's usage boosts in the projection", () => {
  // 2 hours at 2 kWh of boost inside a 2.5 kWh use, from 16:00 to 18:00 today; the rest of the hours 0.5
  const raw = run(START, 12, i => (i >= 4 && i < 6 ? { loadKwh: 2.5, boostKwh: 2 } : { loadKwh: 0.5 }))

  it('reads the boost energy of each hour, and 0 when the app does not send it', () => {
    const p = projectionOf([point('2026-12-02T16:00:00Z', { boostKwh: 2, loadKwh: 2.5 }), point('2026-12-02T17:00:00Z'), point('2026-12-02T18:00:00Z', { boostKwh: -1 })])
    expect(p.slots.map(s => s.boostKwh)).toEqual([2, 0, 0])
  })

  it("shows the boost apart from the house in each day's totals, which still add up to the use", () => {
    const [today] = dailyProjectionTotals(projectionOf(raw), NOW)
    expect(today.boostKwh).toBe(4)
    expect(today.houseKwh).toBeCloseTo(0.5 * 12, 5)
    expect(today.houseKwh + today.boostKwh).toBeCloseTo(0.5 * 10 + 2 * 2.5, 5)
  })

  it('takes the car and the boost out of the use in turn, never more than the use', () => {
    const [today] = dailyProjectionTotals(projectionOf(run(START, 2, () => ({ loadKwh: 3, carKwh: 2, boostKwh: 4 }))), NOW)
    expect(today.carKwh).toBe(4)
    expect(today.boostKwh).toBe(2)
    expect(today.houseKwh).toBe(0)
  })

  it('adds up the boost in the overview model, 0 without it, and marks the boosts still to come', () => {
    const boosts = [
      { id: 'a', kwh: 4, start: new Date('2026-12-02T16:00:00Z'), end: new Date('2026-12-02T18:00:00Z') },
      { id: 'old', kwh: 3, start: new Date('2026-12-02T08:00:00Z'), end: new Date('2026-12-02T10:00:00Z') },
      { id: 'partway', kwh: 6, start: new Date('2026-12-02T11:00:00Z'), end: new Date('2026-12-02T14:00:00Z') }
    ]
    const model = outlookModel(projectionOf(raw), [], 50, NOW, undefined, boosts)
    expect(model.boostKwh).toBe(4)
    expect(model.boostBands.map(b => b.id)).toEqual(['a', 'partway'])
    expect(model.boostBands[0]).toMatchObject({ startMs: Date.parse('2026-12-02T16:00:00Z'), endMs: Date.parse('2026-12-02T18:00:00Z'), kwh: 4 })
    // One that has started is drawn from now
    expect(model.boostBands[1].startMs).toBe(NOW.getTime())
    expect(outlookModel(projectionOf(run(START, 12)), [], 50, NOW).boostKwh).toBe(0)
    expect(outlookModel(projectionOf(run(START, 12)), [], 50, NOW).boostBands).toEqual([])
  })

  it("mentions the boost in a day's tooltip and an hour's, only when there is some", () => {
    const [today] = dailyProjectionTotals(projectionOf(raw), NOW)
    expect(dailyTotalsTooltipLines(today, 'energy')).toContain('Usage boost 4.0 kWh')
    const [none] = dailyProjectionTotals(projectionOf(run(START, 12)), NOW)
    expect(dailyTotalsTooltipLines(none, 'energy').some(l => l.startsWith('Usage boost'))).toBe(false)
    const withBoost = projectionOf([point('2026-12-02T16:00:00Z', { boostKwh: 2, loadKwh: 2.5 })])
    expect(outlookTooltipLines({ slot: withBoost.slots[0], x: 0, y: 50 })).toContain('Includes your usage boost: 2.0 kWh')
    expect(outlookTooltipLines({ slot: projectionOf([point('2026-12-02T16:00:00Z')]).slots[0], x: 0, y: 50 }).some(l => l.includes('boost'))).toBe(false)
  })
})
