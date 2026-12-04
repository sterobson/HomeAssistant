import { describe, expect, it } from 'vitest'
import {
  cheapBandsWithDispatches,
  dispatchPriceAtMinute,
  dispatchRunsForDay,
  importLineWithDispatches,
  normaliseDispatchPrices,
  plannedDispatchBands,
  withDispatchPrices
} from './dispatchPrices.js'
import { predictionWhyLines } from './autoPlan.js'

// 2 December 2026, in winter: London is UTC. Intelligent Octopus Go: 7.6p from 23:30 to 05:30, 35.6p between.
const NOW = new Date('2026-12-02T12:10:00Z')
const IOG = [
  { timeMinutes: 0, importPrice: 7.6, exportPrice: 12 },
  { timeMinutes: 330, importPrice: 35.6, exportPrice: 12 },
  { timeMinutes: 1410, importPrice: 7.6, exportPrice: 12 }
]

const stretch = (start, end, importPence = 7.6) => ({ start: new Date(start), end: new Date(end), importPence })
const EVENING = stretch('2026-12-02T19:00:00Z', '2026-12-02T21:00:00Z')

describe('normaliseDispatchPrices', () => {
  it('reads the stretches the app sends, oldest first', () => {
    const out = normaliseDispatchPrices({
      dispatchPrices: [
        { start: '2026-12-03T10:30:00Z', end: '2026-12-03T11:00:00Z', importPence: 7.6 },
        { start: '2026-12-02T19:00:00Z', end: '2026-12-02T21:00:00Z', importPence: 7.6 }
      ]
    })
    expect(out.map(d => d.start.toISOString())).toEqual(['2026-12-02T19:00:00.000Z', '2026-12-03T10:30:00.000Z'])
    expect(out[0].importPence).toBe(7.6)
  })

  it('draws nothing from an older app that sends none, or from junk', () => {
    expect(normaliseDispatchPrices({})).toEqual([])
    expect(normaliseDispatchPrices(null)).toEqual([])
    expect(normaliseDispatchPrices({ dispatchPrices: 'x' })).toEqual([])
  })

  it('drops a stretch with no times, one that ends before it starts, and one with no price', () => {
    expect(normaliseDispatchPrices({
      dispatchPrices: [
        null,
        { start: 'nonsense', end: '2026-12-02T21:00:00Z', importPence: 7.6 },
        { start: '2026-12-02T21:00:00Z', end: '2026-12-02T19:00:00Z', importPence: 7.6 },
        { start: '2026-12-02T19:00:00Z', end: '2026-12-02T21:00:00Z' }
      ]
    })).toEqual([])
  })
})

describe('dispatchRunsForDay', () => {
  it('puts a planned evening charge on the day as minutes, where the stored line has none', () => {
    expect(dispatchRunsForDay([EVENING], IOG, '2026-12-02', NOW)).toEqual([{ startMinutes: 1140, endMinutes: 1260, importPence: 7.6 }])
  })

  it('draws nothing where the stored prices already hold the dip (the live rate has flipped)', () => {
    const flipped = [
      { timeMinutes: 0, importPrice: 7.6, exportPrice: 12 },
      { timeMinutes: 330, importPrice: 35.6, exportPrice: 12 },
      { timeMinutes: 1140, importPrice: 7.6, exportPrice: 12 },
      { timeMinutes: 1260, importPrice: 35.6, exportPrice: 12 },
      { timeMinutes: 1410, importPrice: 7.6, exportPrice: 12 }
    ]
    expect(dispatchRunsForDay([EVENING], flipped, '2026-12-02', NOW)).toEqual([])
  })

  it('draws nothing for a dispatch inside the night window, which the stored prices already have as cheap', () => {
    const night = stretch('2026-12-03T01:00:00Z', '2026-12-03T03:00:00Z')
    expect(dispatchRunsForDay([night], IOG, '2026-12-03', NOW)).toEqual([])
  })

  it('draws the whole run when the stored prices hold only part of it (the app trims at source)', () => {
    // 05:00-06:30: the night rate runs to 05:30, so the stored prices have the first half hour
    const across = stretch('2026-12-03T05:00:00Z', '2026-12-03T06:30:00Z')
    expect(dispatchRunsForDay([across], IOG, '2026-12-03', NOW)).toEqual([{ startMinutes: 300, endMinutes: 390, importPence: 7.6 }])
  })

  it('cuts a stretch at now: what has happened is what was stored', () => {
    const running = stretch('2026-12-02T11:00:00Z', '2026-12-02T13:00:00Z')
    expect(dispatchRunsForDay([running], IOG, '2026-12-02', NOW)).toEqual([
      { startMinutes: 12 * 60 + 10, endMinutes: 13 * 60, importPence: 7.6 }
    ])
  })

  it('leaves out a stretch that has ended, and one on another day', () => {
    const past = stretch('2026-12-02T08:00:00Z', '2026-12-02T09:00:00Z')
    expect(dispatchRunsForDay([past], IOG, '2026-12-02', NOW)).toEqual([])
    expect(dispatchRunsForDay([EVENING], IOG, '2026-12-03', NOW)).toEqual([])
    expect(dispatchRunsForDay([EVENING], IOG, '2026-12-01', NOW)).toEqual([])
  })

  it('clips a stretch across midnight to the day, the rest belonging to the next', () => {
    const late = stretch('2026-12-02T22:30:00Z', '2026-12-03T00:30:00Z', 7.6)
    // 22:30-23:30 is at 35.6p stored; from 23:30 the stored night rate has it. The first day shows 22:30 to midnight.
    expect(dispatchRunsForDay([late], IOG, '2026-12-02', NOW)).toEqual([{ startMinutes: 1350, endMinutes: 1440, importPence: 7.6 }])
    expect(dispatchRunsForDay([late], IOG, '2026-12-03', NOW)).toEqual([])
  })

  it('keeps each run apart and in order', () => {
    const second = stretch('2026-12-02T16:00:00Z', '2026-12-02T16:30:00Z')
    const runs = dispatchRunsForDay([second, EVENING], IOG, '2026-12-02', NOW)
    expect(runs.map(r => r.startMinutes)).toEqual([960, 1140])
  })

  it('handles a day the clocks go forward: minutes are the wall clock, never beyond the day', () => {
    // 29 March 2026: 01:00 UTC is 02:00 BST. 20:00-21:00 UTC is 21:00-22:00 BST.
    const stored = [
      { timeMinutes: 0, importPrice: 7.6, exportPrice: 12 },
      { timeMinutes: 330, importPrice: 35.6, exportPrice: 12 }
    ]
    const bst = stretch('2026-03-29T20:00:00Z', '2026-03-29T21:00:00Z')
    expect(dispatchRunsForDay([bst], stored, '2026-03-29', new Date('2026-03-29T08:00:00Z'))).toEqual([
      { startMinutes: 21 * 60, endMinutes: 22 * 60, importPence: 7.6 }
    ])
  })

  it('never runs backwards on the night the clocks go back', () => {
    // 25 October 2026: 01:00 UTC is when 02:00 BST becomes 01:00 GMT, so 01:30 occurs twice.
    const stored = [{ timeMinutes: 0, importPrice: 35.6, exportPrice: 12 }]
    const repeated = [stretch('2026-10-25T00:30:00Z', '2026-10-25T01:30:00Z'), stretch('2026-10-25T01:30:00Z', '2026-10-25T02:30:00Z')]
    const runs = dispatchRunsForDay(repeated, stored, '2026-10-25', new Date('2026-10-24T20:00:00Z'))
    for (const run of runs) expect(run.endMinutes).toBeGreaterThanOrEqual(run.startMinutes)
    for (let i = 1; i < runs.length; i++) expect(runs[i].startMinutes).toBeGreaterThanOrEqual(runs[i - 1].endMinutes)
  })

  it('draws nothing with no stored prices (nothing to compare against) or no stretches', () => {
    expect(dispatchRunsForDay([EVENING], [], '2026-12-02', NOW)).toEqual([])
    expect(dispatchRunsForDay([], IOG, '2026-12-02', NOW)).toEqual([])
    expect(dispatchRunsForDay(null, IOG, '2026-12-02', NOW)).toEqual([])
  })
})

describe('importLineWithDispatches', () => {
  const run = { startMinutes: 1140, endMinutes: 1260, importPence: 7.6 }
  // The stepped line's price at a minute: the last point at or before it
  const priceAt = (points, minute) => points.filter(p => p.x <= minute).pop().y

  it('is the stored line as it was with no runs', () => {
    expect(importLineWithDispatches(IOG, [])).toEqual([{ x: 0, y: 7.6 }, { x: 330, y: 35.6 }, { x: 1410, y: 7.6 }])
    expect(importLineWithDispatches(IOG, null)).toEqual([{ x: 0, y: 7.6 }, { x: 330, y: 35.6 }, { x: 1410, y: 7.6 }])
    expect(importLineWithDispatches([], [run])).toEqual([])
  })

  it('drops to the planned price for the run and comes back to the stored price after it', () => {
    const line = importLineWithDispatches(IOG, [run])
    expect(priceAt(line, 1139)).toBe(35.6)
    expect(priceAt(line, 1140)).toBe(7.6)
    expect(priceAt(line, 1259)).toBe(7.6)
    expect(priceAt(line, 1260)).toBe(35.6)
    // the stored cheap window after it is untouched
    expect(priceAt(line, 1410)).toBe(7.6)
    expect(line.some(p => p.x === 1260 && p.y === 35.6)).toBe(true)
  })

  it('is one line: no gaps, in time order, and every point has a price', () => {
    const line = importLineWithDispatches(IOG, [run])
    expect(line.every(p => Number.isFinite(p.y))).toBe(true)
    expect(line.map(p => p.x)).toEqual([...line.map(p => p.x)].sort((a, b) => a - b))
  })

  it('has a point every quarter hour inside a run, so a pointer in the middle of it finds the planned price', () => {
    const line = importLineWithDispatches(IOG, [run])
    const inside = line.filter(p => p.x >= 1140 && p.x < 1260)
    expect(inside.map(p => p.x)).toEqual([1140, 1155, 1170, 1185, 1200, 1215, 1230, 1245])
    expect(inside.every(p => p.y === 7.6)).toBe(true)
  })

  it('takes out a stored point inside the run, so its price cannot show through', () => {
    const stored = [...IOG, { timeMinutes: 1200, importPrice: 40, exportPrice: 12 }].sort((a, b) => a.timeMinutes - b.timeMinutes)
    const line = importLineWithDispatches(stored, [run])
    expect(line.filter(p => p.x > 1140 && p.x < 1260).every(p => p.y === 7.6)).toBe(true)
    // ...and returns to the price that was in force at the end of the run, which was that point's
    expect(priceAt(line, 1260)).toBe(40)
  })

  it('does not add a second point where a stored point already ends the run', () => {
    const stored = [...IOG, { timeMinutes: 1260, importPrice: 20, exportPrice: 12 }].sort((a, b) => a.timeMinutes - b.timeMinutes)
    const line = importLineWithDispatches(stored, [run])
    expect(line.filter(p => p.x === 1260)).toEqual([{ x: 1260, y: 20 }])
  })

  it('draws two runs, and two that touch, each at its own price', () => {
    const touching = [run, { startMinutes: 1260, endMinutes: 1320, importPence: 9 }]
    const line = importLineWithDispatches(IOG, touching)
    expect(priceAt(line, 1259)).toBe(7.6)
    expect(priceAt(line, 1260)).toBe(9)
    expect(priceAt(line, 1319)).toBe(9)
    expect(priceAt(line, 1320)).toBe(35.6)
    // one point where they meet, so the stepped line goes straight from one planned price to the next, never up to the stored one
    expect(line.filter(p => p.x === 1260)).toEqual([{ x: 1260, y: 9 }])
    const apart = importLineWithDispatches(IOG, [{ startMinutes: 600, endMinutes: 630, importPence: 7.6 }, run])
    expect(priceAt(apart, 599)).toBe(35.6)
    expect(priceAt(apart, 600)).toBe(7.6)
    expect(priceAt(apart, 630)).toBe(35.6)
    expect(priceAt(apart, 1150)).toBe(7.6)
  })

  it('does not put a point inside a run shorter than a quarter hour, only its two ends', () => {
    const line = importLineWithDispatches(IOG, [{ startMinutes: 1111, endMinutes: 1119, importPence: 7.6 }])
    expect(line.filter(p => p.x >= 1111 && p.x <= 1119)).toEqual([{ x: 1111, y: 7.6 }, { x: 1119, y: 35.6 }])
  })

  it('never changes the stored prices it is given (the zones and the price analysis read them)', () => {
    const stored = IOG.map(p => ({ ...p }))
    importLineWithDispatches(stored, [run])
    expect(stored).toEqual(IOG)
  })

  it('leaves the points past the end of the day (the page extends the day for the zones) off, like the chart', () => {
    const extended = [...IOG, { timeMinutes: 1440, importPrice: 7.6, exportPrice: 12 }, { timeMinutes: 1770, importPrice: 35.6, exportPrice: 12 }]
    const line = importLineWithDispatches(extended, [run])
    expect(Math.max(...line.map(p => p.x))).toBe(1440)
  })

  it('a run that reaches the end of the day ends on the bridge point', () => {
    const extended = [...IOG, { timeMinutes: 1440, importPrice: 7.6, exportPrice: 12 }]
    const line = importLineWithDispatches(extended, [{ startMinutes: 1300, endMinutes: 1440, importPence: 5 }])
    expect(priceAt(line, 1439)).toBe(5)
    expect(line[line.length - 1]).toEqual({ x: 1440, y: 7.6 })
  })
})

describe('cheapBandsWithDispatches (the overview)', () => {
  const H = 3600000
  const planned = [{ startMs: 10 * H, endMs: 12 * H, importPence: 7.6 }]

  it('adds a planned charge as a cheap band like any other, oldest first', () => {
    const published = [{ startMs: 20 * H, endMs: 26 * H, assumed: false }]
    const out = cheapBandsWithDispatches(published, planned)
    expect(out).toEqual([
      { startMs: 10 * H, endMs: 12 * H, assumed: false, planned: true },
      { startMs: 20 * H, endMs: 26 * H, assumed: false }
    ])
  })

  it('cuts the part of a repeated (assumed) band it covers, and keeps the rest', () => {
    const assumed = [{ startMs: 9 * H, endMs: 13 * H, assumed: true }]
    const out = cheapBandsWithDispatches(assumed, planned)
    expect(out.map(b => [b.startMs / H, b.endMs / H, b.assumed])).toEqual([[9, 10, true], [10, 12, false], [12, 13, true]])
  })

  it('leaves a published band alone and does not change what it was given', () => {
    const published = [{ startMs: 9 * H, endMs: 13 * H, assumed: false }]
    const copy = JSON.parse(JSON.stringify(published))
    cheapBandsWithDispatches(published, planned)
    expect(published).toEqual(copy)
  })

  it('is the bands as they were with nothing planned', () => {
    const published = [{ startMs: 9 * H, endMs: 13 * H, assumed: true }]
    expect(cheapBandsWithDispatches(published, [])).toBe(published)
    expect(cheapBandsWithDispatches(null, [])).toEqual([])
  })
})

describe('the price the tooltip quotes', () => {
  const runs = [{ startMinutes: 1140, endMinutes: 1260, importPence: 7.6 }]

  it('dispatchPriceAtMinute is half-open', () => {
    expect(dispatchPriceAtMinute(runs, 1140)).toBe(7.6)
    expect(dispatchPriceAtMinute(runs, 1259)).toBe(7.6)
    expect(dispatchPriceAtMinute(runs, 1260)).toBeNull()
    expect(dispatchPriceAtMinute(runs, 600)).toBeNull()
  })

  it('withDispatchPrices lays the planned price over the run and nothing else', () => {
    const laid = withDispatchPrices(IOG, runs)
    const at = m => laid.filter(p => p.timeMinutes <= m).pop().importPrice
    expect(at(1139)).toBe(35.6)
    expect(at(1140)).toBe(7.6)
    expect(at(1259)).toBe(7.6)
    expect(at(1260)).toBe(35.6)
    expect(at(1410)).toBe(7.6)
    // the page's own points are untouched
    expect(IOG.map(p => p.importPrice)).toEqual([7.6, 35.6, 7.6])
  })

  it('makes the "why" for self-use quote the planned price inside a dispatch, not the published one', () => {
    const segments = [{ startMinutes: 1000, endMinutes: 1300, action: 'selfUse', reason: 'x' }]
    const published = predictionWhyLines(segments, 1200, { prices: IOG })
    const planned = predictionWhyLines(segments, 1200, { prices: withDispatchPrices(IOG, runs) })
    expect(published.some(l => l.includes('35.6p'))).toBe(true)
    expect(planned.some(l => l.includes('7.6p'))).toBe(true)
    expect(planned.some(l => l.includes('35.6p'))).toBe(false)
  })
})

describe('plannedDispatchBands (the overview)', () => {
  const range = { startMs: NOW.getTime(), endMs: NOW.getTime() + 8 * 24 * 3600000 }

  it('makes a band of a stretch still to come', () => {
    expect(plannedDispatchBands([EVENING], range, [], NOW)).toEqual([
      { startMs: Date.parse('2026-12-02T19:00:00Z'), endMs: Date.parse('2026-12-02T21:00:00Z'), importPence: 7.6 }
    ])
  })

  it('cuts at now and leaves out what is over', () => {
    const running = stretch('2026-12-02T11:00:00Z', '2026-12-02T13:00:00Z')
    expect(plannedDispatchBands([running], range, [], NOW)[0].startMs).toBe(NOW.getTime())
    expect(plannedDispatchBands([stretch('2026-12-02T08:00:00Z', '2026-12-02T09:00:00Z')], range, [], NOW)).toEqual([])
  })

  it('takes out the part a published cheap band already draws', () => {
    const cheap = [{ startMs: Date.parse('2026-12-02T23:30:00Z'), endMs: Date.parse('2026-12-03T05:30:00Z'), assumed: false }]
    const across = stretch('2026-12-03T05:00:00Z', '2026-12-03T06:30:00Z')
    expect(plannedDispatchBands([across], range, cheap, NOW)).toEqual([
      { startMs: Date.parse('2026-12-03T05:30:00Z'), endMs: Date.parse('2026-12-03T06:30:00Z'), importPence: 7.6 }
    ])
    expect(plannedDispatchBands([stretch('2026-12-03T01:00:00Z', '2026-12-03T03:00:00Z')], range, cheap, NOW)).toEqual([])
  })

  it('is not hidden by an assumed cheap band', () => {
    const assumed = [{ startMs: Date.parse('2026-12-02T18:00:00Z'), endMs: Date.parse('2026-12-02T22:00:00Z'), assumed: true }]
    expect(plannedDispatchBands([EVENING], range, assumed, NOW)).toHaveLength(1)
  })
})
