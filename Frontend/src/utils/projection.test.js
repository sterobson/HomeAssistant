import { describe, expect, it } from 'vitest'
import {
  dateKeyPlus,
  forecastCostByHour,
  forecastDaysOfMonth,
  lastProjectionDay,
  normaliseProjection,
  outlookModel,
  dailyProjectionTotals,
  dailyTotalsTooltipLines,
  weekStrip,
  outlookTooltipLines,
  projectionToShow
} from './projection.js'
import { forecastEnergyByHour, planReachesDay, plannedBatteryLineForDay, plannedSegmentsForDay } from './autoPlan.js'
import { normaliseVppEvents } from './vppEvents.js'

// A raw point as the API sends it (.NET writes seven fractional digits)
const point = (at, extra = {}) => ({
  at, socPercent: 50, solarKwh: 0, loadKwh: 0.5, importKwh: 0, exportKwh: 0, clippedKwh: 0, costPence: 0, action: 'selfUse', reason: '', vpp: false, ...extra
})
const iso = ms => new Date(ms).toISOString().replace('.000Z', '.0000000Z')
const HOUR = 3600000

// Hourly points from `fromMs` for `hours` hours
const run = (fromMs, hours, make = () => ({})) =>
  Array.from({ length: hours }, (_, i) => point(iso(fromMs + i * HOUR), make(i)))

const projectionOf = (raw, generatedAt = '2026-12-02T12:10:00Z') => normaliseProjection({ generatedAt, projection: raw })

// Wed 2 Dec 2026, 12:10 GMT; the projection began at 12:00
const NOW = new Date('2026-12-02T12:10:00Z')
const START = Date.parse('2026-12-02T12:00:00Z')

describe('normaliseProjection', () => {
  it('reads hourly points, works out each end, sorts them and drops unreadable ones', () => {
    const result = projectionOf([
      point('2026-12-02T14:00:00.0000000Z', { socPercent: '62.5', action: 'charge', reason: 'Cheap', costPence: '-12.5', vpp: true }),
      point('not a date'),
      null,
      { at: '2026-12-02T13:00:00Z' }
    ])

    expect(result.generatedAt.toISOString()).toBe('2026-12-02T12:10:00.000Z')
    expect(result.slots.map(s => [s.start.toISOString(), s.end.toISOString()])).toEqual([
      ['2026-12-02T13:00:00.000Z', '2026-12-02T14:00:00.000Z'],
      ['2026-12-02T14:00:00.000Z', '2026-12-02T15:00:00.000Z']
    ])
    expect(result.slots[1]).toMatchObject({ socPercent: 62.5, action: 'charge', reason: 'Cheap', costPence: -12.5, vpp: true })
    expect(result.slots[0]).toMatchObject({ socPercent: null, action: 'selfUse', loadKwh: 0, costPence: 0, vpp: false })
  })

  it('is null when there is no projection: an older app, or not made yet', () => {
    expect(normaliseProjection(null)).toBeNull()
    expect(normaliseProjection({ slots: [{ at: '2026-12-02T12:00:00Z', hours: 0.5 }] })).toBeNull()
    expect(normaliseProjection({ projection: [] })).toBeNull()
    expect(normaliseProjection({ projection: [point('nonsense')] })).toBeNull()
  })
})

describe('the last day shown', () => {
  it('is today plus 7 on the house\'s own calendar', () => {
    expect(lastProjectionDay(NOW)).toBe('2026-12-09')
    expect(dateKeyPlus('2026-12-28', 7)).toBe('2027-01-04')
    expect(dateKeyPlus('2027-03-01', -1)).toBe('2027-02-28')
  })

  it('moves on at local midnight, which in summer is an hour before UTC midnight', () => {
    expect(lastProjectionDay(new Date('2026-06-02T22:59:00Z'))).toBe('2026-06-09')
    expect(lastProjectionDay(new Date('2026-06-02T23:01:00Z'))).toBe('2026-06-10')
  })
})

describe('projectionToShow', () => {
  it('drops the hours that have ended and keeps the one under way', () => {
    const p = projectionOf(run(START - 2 * HOUR, 6))
    const shown = projectionToShow(p, NOW)
    expect(shown.slots[0].start.toISOString()).toBe('2026-12-02T12:00:00.000Z')
    expect(shown.slots).toHaveLength(4)
  })

  it('stops at the end of the seventh day after today (GMT)', () => {
    // 8 days and a bit: up to and including 00:00 on the 10th, which is the first hour of a day too far
    const p = projectionOf(run(START, 8 * 24 - 12 + 2))
    const shown = projectionToShow(p, NOW)
    expect(shown.slots[shown.slots.length - 1].end.toISOString()).toBe('2026-12-10T00:00:00.000Z')
  })

  it('stops at local midnight in summer, an hour before UTC midnight', () => {
    const now = new Date('2026-06-02T12:10:00Z')
    const p = projectionOf(run(Date.parse('2026-06-02T12:00:00Z'), 8 * 24))
    const shown = projectionToShow(p, now)
    expect(shown.slots[shown.slots.length - 1].end.toISOString()).toBe('2026-06-09T23:00:00.000Z')
  })

  it('is null when nothing is left', () => {
    expect(projectionToShow(null, NOW)).toBeNull()
    expect(projectionToShow(projectionOf(run(START - 5 * HOUR, 3)), NOW)).toBeNull()
  })
})

describe('forecastCostByHour', () => {
  it('lists the hours of the day still to come, in order, with their cost', () => {
    const p = projectionOf(run(START, 6, i => ({ costPence: (i + 1) * 10 })))
    expect(forecastCostByHour(p, '2026-12-02', NOW)).toEqual([
      { hour: 12, costPence: 10 }, { hour: 13, costPence: 20 }, { hour: 14, costPence: 30 },
      { hour: 15, costPence: 40 }, { hour: 16, costPence: 50 }, { hour: 17, costPence: 60 }
    ])
  })

  it('splits at midnight: the hour after it belongs to the next day', () => {
    const p = projectionOf(run(Date.parse('2026-12-02T22:00:00Z'), 4, i => ({ costPence: i === 3 ? -50 : 10 })))
    const now = new Date('2026-12-02T22:30:00Z')
    expect(forecastCostByHour(p, '2026-12-02', now)).toEqual([{ hour: 22, costPence: 10 }, { hour: 23, costPence: 10 }])
    expect(forecastCostByHour(p, '2026-12-03', now)).toEqual([{ hour: 0, costPence: 10 }, { hour: 1, costPence: -50 }])
  })

  it('uses the house\'s wall clock in summer, and a net income is negative', () => {
    const now = new Date('2026-06-02T12:10:00Z')
    const p = projectionOf(run(Date.parse('2026-06-02T12:00:00Z'), 2, i => ({ costPence: -100 * (i + 1) })))
    expect(forecastCostByHour(p, '2026-06-02', now)).toEqual([{ hour: 13, costPence: -100 }, { hour: 14, costPence: -200 }])
  })

  it('is empty on a past day, a day beyond today + 7, or without a projection', () => {
    const p = projectionOf(run(START, 8 * 24))
    expect(forecastCostByHour(p, '2026-12-01', NOW)).toEqual([])
    expect(forecastCostByHour(p, '2026-12-10', NOW)).toEqual([])
    expect(forecastCostByHour(null, '2026-12-02', NOW)).toEqual([])
  })

  it('adds up both 01:00 hours on the night the clocks go back', () => {
    const now = new Date('2026-10-24T12:00:00Z')
    // 25 Oct 2026: 00:00 BST is 23:00Z on the 24th; 01:00 BST is 00:00Z and 01:00 GMT is 01:00Z
    const p = projectionOf(run(Date.parse('2026-10-24T23:00:00Z'), 4, () => ({ costPence: 10 })), '2026-10-24T12:00:00Z')
    expect(forecastCostByHour(p, '2026-10-25', now)).toEqual([{ hour: 0, costPence: 10 }, { hour: 1, costPence: 20 }, { hour: 2, costPence: 10 }])
  })
})

describe('the projection through the day-chart functions', () => {
  const week = () => projectionOf(run(START, 8 * 24 - 12, i => ({ socPercent: 40 + (i % 10), action: i % 2 ? 'charge' : 'export', solarKwh: 0.25, loadKwh: 0.5 })))

  it('draws today\'s predicted battery from now, not from the start of the current hour', () => {
    const shown = projectionToShow(week(), NOW)
    const line = plannedBatteryLineForDay(shown, '2026-12-02', 55, NOW)
    expect(line[0]).toEqual({ x: 12 * 60 + 10, y: 55 })
    expect(line[1].x).toBe(13 * 60)
    expect(line[line.length - 1].x).toBe(1440)
  })

  it('draws a charge that stops at half past as stopping there, from the half-way charge each hour carries', () => {
    // 2026-12-02: charging 22% to 34% in 11:00-11:30, then holding. One point at the end of 11:00-12:00 (34%) drew a straight
    // climb to 12:00, as if the charge ran half an hour longer than the plan's.
    const now = new Date('2026-12-02T11:00:00Z')
    const projection = projectionOf([
      point('2026-12-02T10:00:00.0000000Z', { socPercent: 22.4, socMidPercent: 22.4 }),
      point('2026-12-02T11:00:00.0000000Z', { socPercent: 34, socMidPercent: 34, action: 'charge' }),
      point('2026-12-02T12:00:00.0000000Z', { socPercent: 31 })
    ], '2026-12-02T11:00:00Z')

    const line = plannedBatteryLineForDay(projectionToShow(projection, now), '2026-12-02', 22.4, now)

    expect(line).toEqual([
      { x: 11 * 60, y: 22.4 }, { x: 11 * 60 + 30, y: 34 }, { x: 12 * 60, y: 34 }, { x: 13 * 60, y: 31 }
    ])
  })

  it('splits an hour whose halves differ on the strip, so a charge to 11:30 is not drawn to 12:00', () => {
    // The live plan on 2026-12-02: charge 11:00-11:30, hold 11:30-12:00. The hour as a whole ties and reads "charge".
    const now = new Date('2026-12-02T10:50:00Z')
    const projection = projectionOf([
      point('2026-12-02T10:00:00.0000000Z', { action: 'selfUse', reason: 'Self-use' }),
      point('2026-12-02T11:00:00.0000000Z', {
        action: 'charge', reason: 'Charging at 7.6p',
        actionFirstHalf: 'charge', reasonFirstHalf: 'Charging at 7.6p', actionSecondHalf: 'hold', reasonSecondHalf: 'Holding charge'
      }),
      point('2026-12-02T12:00:00.0000000Z', { action: 'selfUse', reason: 'Self-use' })
    ], '2026-12-02T10:50:00Z')

    const segments = plannedSegmentsForDay(projectionToShow(projection, now), '2026-12-02', now)

    expect(segments.map(s => [s.startMinutes, s.endMinutes, s.action])).toEqual([
      [10 * 60 + 50, 11 * 60, 'selfUse'], [11 * 60, 11 * 60 + 30, 'charge'], [11 * 60 + 30, 12 * 60, 'hold'], [12 * 60, 13 * 60, 'selfUse']
    ])
  })

  it('keeps an hour whole when both halves are the same, or the app sent none', () => {
    const now = new Date('2026-12-02T10:50:00Z')
    const projection = projectionOf([
      point('2026-12-02T11:00:00.0000000Z', { action: 'charge', reason: 'x', actionFirstHalf: 'charge', reasonFirstHalf: 'x', actionSecondHalf: 'charge', reasonSecondHalf: 'x' }),
      point('2026-12-02T12:00:00.0000000Z', { action: 'hold', reason: 'y' })
    ], '2026-12-02T10:50:00Z')

    const segments = plannedSegmentsForDay(projectionToShow(projection, now), '2026-12-02', now)

    expect(segments.map(s => [s.startMinutes, s.endMinutes, s.action])).toEqual([[11 * 60, 12 * 60, 'charge'], [12 * 60, 13 * 60, 'hold']])
  })

  it('draws the hourly line as before when the app sends no half-way charge', () => {
    const now = new Date('2026-12-02T11:00:00Z')
    const projection = projectionOf([
      point('2026-12-02T11:00:00.0000000Z', { socPercent: 34 }),
      point('2026-12-02T12:00:00.0000000Z', { socPercent: 31 })
    ], '2026-12-02T11:00:00Z')

    expect(plannedBatteryLineForDay(projectionToShow(projection, now), '2026-12-02', 22.4, now)).toEqual([
      { x: 11 * 60, y: 22.4 }, { x: 12 * 60, y: 34 }, { x: 13 * 60, y: 31 }
    ])
  })

  it('leaves out a half-way charge that is not after where the line already is (now is past it)', () => {
    const now = new Date('2026-12-02T11:40:00Z')
    const projection = projectionOf([
      point('2026-12-02T11:00:00.0000000Z', { socPercent: 34, socMidPercent: 30 })
    ], '2026-12-02T11:00:00Z')

    expect(plannedBatteryLineForDay(projectionToShow(projection, now), '2026-12-02', 31, now)).toEqual([
      { x: 11 * 60 + 40, y: 31 }, { x: 12 * 60, y: 34 }
    ])
  })

  it('draws a future day from midnight to midnight, interpolating the value at midnight', () => {
    const shown = projectionToShow(week(), NOW)
    const line = plannedBatteryLineForDay(shown, '2026-12-05', 55, NOW)
    expect(line[0].x).toBe(0)
    expect(line[line.length - 1].x).toBe(1440)
    expect(line).toHaveLength(25)
  })

  it('gives each hour of a future day its action for the strip, and its forecast solar and use', () => {
    const shown = projectionToShow(week(), NOW)
    const segments = plannedSegmentsForDay(shown, '2026-12-04', NOW)
    expect(segments).toHaveLength(24)
    expect(segments[0]).toMatchObject({ startMinutes: 0, endMinutes: 60, planned: true })
    expect(forecastEnergyByHour(shown, '2026-12-04', NOW)).toHaveLength(24)
    expect(forecastEnergyByHour(shown, '2026-12-04', NOW)[10]).toEqual({
      hour: 10, solarKwh: 0.25, loadKwh: 0.5, carKwh: 0, boostKwh: 0, importKwh: 0, exportKwh: 0, chargeKwh: 0, dischargeKwh: 0.25
    })
  })

  it('reaches each day up to today + 7 and no further', () => {
    const shown = projectionToShow(week(), NOW)
    expect(planReachesDay(shown, '2026-12-09', NOW)).toBe(true)
    expect(planReachesDay(shown, '2026-12-10', NOW)).toBe(false)
  })
})

describe('outlookModel', () => {
  const events = normaliseVppEvents([
    { start: '2026-12-04T17:00:00Z', end: '2026-12-04T18:00:00Z', direction: 'export' },
    { start: '2026-12-02T11:00:00Z', end: '2026-12-02T13:00:00Z', direction: 'export', optedOut: true },
    { start: '2026-12-09T23:30:00Z', end: '2026-12-10T01:30:00Z', direction: 'import' },
    { start: '2026-12-11T17:00:00Z', end: '2026-12-11T18:00:00Z', direction: 'export' }
  ])
  const full = () => projectionOf(run(START, 8 * 24 - 12 + 2, i => ({ socPercent: 30 + (i % 50), solarKwh: i % 24 === 0 ? 1.5 : 0.5 })))

  it('runs from now to the end of the seventh day after today', () => {
    const model = outlookModel(full(), events, 48.4, NOW)
    expect(model.startMs).toBe(NOW.getTime())
    expect(new Date(model.endMs).toISOString()).toBe('2026-12-10T00:00:00.000Z')
    expect(model.days).toHaveLength(8)
    expect(model.days.map(d => d.label)).toEqual(['Wed 2', 'Thu 3', 'Fri 4', 'Sat 5', 'Sun 6', 'Mon 7', 'Tue 8', 'Wed 9'])
  })

  it('starts the predicted battery line at now with the real charge, then has a point at each hour\'s end', () => {
    const model = outlookModel(full(), events, 48.4, NOW)
    expect(model.battery[0]).toEqual({ x: NOW.getTime(), y: 48.4, slot: null })
    expect(model.battery[1].x).toBe(Date.parse('2026-12-02T13:00:00Z'))
    // 8 days to the end of the 9th, less the 12 hours already gone
    expect(model.battery).toHaveLength(1 + 8 * 24 - 12)
    expect(model.battery[model.battery.length - 1].x).toBe(Date.parse('2026-12-10T00:00:00Z'))
  })

  it('has no start point when the battery\'s charge is not known', () => {
    const model = outlookModel(full(), events, null, NOW)
    expect(model.battery[0].slot).not.toBeNull()
  })

  it('puts forecast solar at the middle of each hour, the first being the middle of what is left', () => {
    const model = outlookModel(full(), events, 48.4, NOW)
    expect(model.solar[0].x).toBe((NOW.getTime() + Date.parse('2026-12-02T13:00:00Z')) / 2)
    expect(model.solar[1].x).toBe(Date.parse('2026-12-02T13:30:00Z'))
    expect(model.maxSolarKwh).toBe(1.5)
  })

  it('keeps the VPP events inside the window, clipped to it, and drops the rest', () => {
    const model = outlookModel(full(), events, 48.4, NOW)
    expect(model.bands.map(b => [new Date(b.startMs).toISOString(), new Date(b.endMs).toISOString(), b.direction, b.optedOut])).toEqual([
      ['2026-12-02T12:10:00.000Z', '2026-12-02T13:00:00.000Z', 'export', true],
      ['2026-12-04T17:00:00.000Z', '2026-12-04T18:00:00.000Z', 'export', false],
      ['2026-12-09T23:30:00.000Z', '2026-12-10T00:00:00.000Z', 'import', false]
    ])
  })

  it('puts the day separators at local midnight: an hour before UTC midnight in summer', () => {
    const now = new Date('2026-06-02T12:10:00Z')
    const p = projectionOf(run(Date.parse('2026-06-02T12:00:00Z'), 8 * 24))
    const model = outlookModel(p, [], 50, now)
    expect(new Date(model.days[1].startMs).toISOString()).toBe('2026-06-02T23:00:00.000Z')
    expect(new Date(model.endMs).toISOString()).toBe('2026-06-09T23:00:00.000Z')
  })

  it('stays 7 days when the clocks change inside it', () => {
    const now = new Date('2026-10-22T12:10:00Z')
    const p = projectionOf(run(Date.parse('2026-10-22T12:00:00Z'), 8 * 24 + 2), '2026-10-22T12:10:00Z')
    const model = outlookModel(p, [], 50, now)
    // 25 October is 25 hours long: midnight on the 30th is 00:00Z (GMT) on the 30th
    expect(new Date(model.days[3].startMs).toISOString()).toBe('2026-10-24T23:00:00.000Z')
    expect(new Date(model.days[4].startMs).toISOString()).toBe('2026-10-26T00:00:00.000Z')
    expect(new Date(model.endMs).toISOString()).toBe('2026-10-30T00:00:00.000Z')
  })

  it('is null without a projection or when it has all ended', () => {
    expect(outlookModel(null, events, 50, NOW)).toBeNull()
    expect(outlookModel(projectionOf(run(START - 6 * HOUR, 3)), events, 50, NOW)).toBeNull()
  })
})

describe('outlookTooltipLines', () => {
  const slot = () => outlookModel(projectionOf(run(Date.parse('2026-12-03T14:00:00Z'), 1, () => ({
    socPercent: 61.6, action: 'export', reason: 'VPP export event', solarKwh: 0.44, loadKwh: 0.61, importKwh: 0, exportKwh: 3.68,
    clippedKwh: 0, costPence: -380.2, vpp: true
  })), '2026-12-03T14:00:00Z'), [], 50, new Date('2026-12-03T14:10:00Z')).battery[1]

  it('gives the hour, the predicted charge, what the battery does and why, the energy and the cost', () => {
    expect(outlookTooltipLines(slot())).toEqual([
      'Thu 3 Dec, 14:00–15:00',
      'Predicted battery: 62%',
      'Exporting',
      'VPP export event',
      'Solar 0.4 kWh · use 0.6 kWh',
      'Import 0.0 kWh · export 3.7 kWh',
      'Net income £3.80',
      'In a VPP export event'
    ])
  })

  it('shows the hour on the house\'s wall clock in summer, and a cost as a cost', () => {
    const model = outlookModel(projectionOf(run(Date.parse('2026-06-03T12:00:00Z'), 1, () => ({ costPence: 25, clippedKwh: 0.8 })), '2026-06-03T12:00:00Z'),
      [], 50, new Date('2026-06-03T12:10:00Z'))
    const lines = outlookTooltipLines(model.battery[1])
    expect(lines[0]).toBe('Wed 3 Jun, 13:00–14:00')
    expect(lines).toContain('Solar lost: 0.8 kWh')
    expect(lines).toContain('Net cost £0.25')
    expect(lines).not.toContain('In a VPP export event')
  })

  it('says only what is known for the point at now', () => {
    expect(outlookTooltipLines({ x: 1, y: 48.4, slot: null })).toEqual(['Now', 'Battery: 48%'])
    expect(outlookTooltipLines(null)).toEqual([])
  })
})

describe('dailyProjectionTotals', () => {
  it('adds the hours of each local day, today being only what is left of it', () => {
    // 12:00 to 23:59 today is 12 hours, then a full day tomorrow
    const p = projectionOf(run(START, 12 + 24, i => ({ solarKwh: 1, loadKwh: 0.5, importKwh: 0.25, exportKwh: 0.125, costPence: 10 })))
    const days = dailyProjectionTotals(p, NOW)
    expect(days.map(d => [d.key, d.label, d.partial, d.hours])).toEqual([
      ['2026-12-02', 'Today', true, 12],
      ['2026-12-03', 'Thu 3', false, 24]
    ])
    expect(days[0]).toMatchObject({ solarKwh: 12, houseKwh: 6, importKwh: 3, exportKwh: 1.5, costPence: 120 })
    expect(days[1]).toMatchObject({ solarKwh: 24, houseKwh: 12, importKwh: 6, exportKwh: 3, costPence: 240 })
  })

  it('gives the 7 days after today and nothing past them', () => {
    const p = projectionOf(run(START, 10 * 24))
    const days = dailyProjectionTotals(p, NOW)
    expect(days.length).toBe(8)
    expect(days[0].key).toBe('2026-12-02')
    expect(days[7].key).toBe('2026-12-09')
  })

  it('splits days at local midnight in summer, not at UTC midnight', () => {
    const now = new Date('2026-06-02T20:30:00Z')
    // 22:00Z and 23:00Z are 23:00 and 00:00 BST: the second hour is already the next local day
    const p = projectionOf(run(Date.parse('2026-06-02T22:00:00Z'), 2, i => ({ costPence: i === 0 ? 10 : 99 })), '2026-06-02T20:00:00Z')
    const days = dailyProjectionTotals(p, now)
    expect(days.map(d => [d.key, d.costPence])).toEqual([['2026-06-02', 10], ['2026-06-03', 99]])
  })

  it('has a 25-hour day when the clocks go back and a 23-hour one when they go forward', () => {
    const back = dailyProjectionTotals(projectionOf(run(Date.parse('2026-10-24T23:00:00Z'), 30), '2026-10-24T12:00:00Z'), new Date('2026-10-24T12:00:00Z'))
    expect(back.find(d => d.key === '2026-10-25').hours).toBe(25)
    const forward = dailyProjectionTotals(projectionOf(run(Date.parse('2026-03-28T00:00:00Z'), 60), '2026-03-28T00:00:00Z'), new Date('2026-03-28T00:10:00Z'))
    expect(forward.find(d => d.key === '2026-03-29').hours).toBe(23)
  })

  it('works out charge and discharge hour by hour, so a battery filled and emptied in a day shows both', () => {
    const p = projectionOf([
      point('2026-12-03T10:00:00Z', { solarKwh: 3, loadKwh: 0.5 }),
      point('2026-12-03T11:00:00Z', { solarKwh: 2, loadKwh: 0.5, importKwh: 0, exportKwh: 0.5 }),
      point('2026-12-03T18:00:00Z', { solarKwh: 0, loadKwh: 1.5 }),
      point('2026-12-03T19:00:00Z', { solarKwh: 0, loadKwh: 1, importKwh: 0.25, clippedKwh: 0 })
    ])
    const day = dailyProjectionTotals(p, new Date('2026-12-03T09:30:00Z'))[0]
    expect(day.chargeKwh).toBe(3.5)
    expect(day.dischargeKwh).toBe(2.25)
  })

  it('does not count solar that was lost as charge', () => {
    const p = projectionOf([point('2026-12-03T12:00:00Z', { solarKwh: 5, loadKwh: 1, exportKwh: 3.68, clippedKwh: 0.32 })])
    const day = dailyProjectionTotals(p, new Date('2026-12-03T11:30:00Z'))[0]
    expect(day.chargeKwh).toBe(0)
    expect(day.dischargeKwh).toBe(0)
    expect(day.lostKwh).toBe(0.32)
  })

  it('keeps the net cost, income being negative, and the part earned in VPP events', () => {
    const p = projectionOf([
      point('2026-12-03T12:00:00Z', { costPence: 30 }),
      point('2026-12-03T17:00:00Z', { costPence: -350, exportKwh: 3.68, vpp: true }),
      point('2026-12-03T18:00:00Z', { costPence: 20 })
    ])
    const day = dailyProjectionTotals(p, new Date('2026-12-03T11:30:00Z'))[0]
    expect(day.costPence).toBe(-300)
    expect(day.vppCostPence).toBe(-350)
    expect(day.vppExportKwh).toBe(3.68)
  })

  it('is empty without a projection or when it has all passed', () => {
    expect(dailyProjectionTotals(null, NOW)).toEqual([])
    expect(dailyProjectionTotals(projectionOf(run(START, 3)), new Date('2026-12-05T12:00:00Z'))).toEqual([])
  })
})

describe('dailyTotalsTooltipLines', () => {
  const day = {
    key: '2026-12-03', partial: false, solarKwh: 3.04, houseKwh: 11.2, importKwh: 6.5, exportKwh: 0.4, chargeKwh: 7, dischargeKwh: 5.2,
    lostKwh: 0, costPence: -125, vppCostPence: -380
  }

  it('lists each energy for an energy bar', () => {
    expect(dailyTotalsTooltipLines(day, 'energy')).toEqual([
      'Thu 3 Dec',
      'Solar 3.0 kWh · house 11.2 kWh',
      'Import 6.5 kWh · export 0.4 kWh',
      'Charge 7.0 kWh · discharge 5.2 kWh'
    ])
  })

  it('gives the net result, and what a VPP event earned, for a cost bar', () => {
    expect(dailyTotalsTooltipLines(day, 'cost')).toEqual(['Thu 3 Dec', 'Predicted net income: £1.25', 'In VPP events: net income £3.80'])
  })

  it('says when it is only the rest of today, and mentions lost solar', () => {
    const lines = dailyTotalsTooltipLines({ ...day, partial: true, lostKwh: 1.26, costPence: 40, vppCostPence: 0 }, 'cost')
    expect(lines).toEqual(['Thu 3 Dec (the rest of today)', 'Predicted net cost: £0.40'])
    expect(dailyTotalsTooltipLines({ ...day, lostKwh: 1.26 }, 'energy')).toContain('Solar lost: 1.3 kWh')
  })
})

describe('weekStrip', () => {
  const day = (key, solarKwh, costPence = 10, partial = false) => ({ key, label: key, partial, solarKwh, costPence })

  it('rates each day against the best of the week', () => {
    const strip = weekStrip([day('2026-12-02', 1, 5, true), day('2026-12-03', 4), day('2026-12-04', 3), day('2026-12-05', 0.4)])
    expect(strip.map(d => d.icon)).toEqual(['cloud', 'sun', 'sun', 'cloud'])
    expect(weekStrip([day('a', 6), day('b', 2.5), day('c', 1)]).map(d => d.icon)).toEqual(['sun', 'partly', 'cloud'])
  })

  it('calls every day cloudy when there is almost no solar all week', () => {
    expect(weekStrip([day('a', 0.3), day('b', 0.1)]).map(d => d.icon)).toEqual(['cloud', 'cloud'])
  })

  it('marks the days with a VPP event, but not one the house has opted out of', () => {
    const events = normaliseVppEvents([
      { start: '2026-12-03T17:00:00Z', end: '2026-12-03T18:00:00Z', direction: 'export' },
      { start: '2026-12-04T17:00:00Z', end: '2026-12-04T18:00:00Z', direction: 'export', optedOut: true }
    ])
    const strip = weekStrip([day('2026-12-02', 1), day('2026-12-03', 1), day('2026-12-04', 1)], events)
    expect(strip.map(d => d.vpp)).toEqual([false, true, false])
  })

  it('carries the label, whether it is today, the solar and the cost, and is empty with no days', () => {
    expect(weekStrip([day('2026-12-02', 2.34, -40, true)])[0]).toMatchObject({ key: '2026-12-02', partial: true, solarKwh: 2.34, costPence: -40 })
    expect(weekStrip([])).toEqual([])
    expect(weekStrip(null)).toEqual([])
  })
})

describe('the owner\'s expected car charging in the projection', () => {
  // 3 hours at 7 kWh of car inside a 7.5 kWh use, the rest of the hours 0.5
  const raw = run(START, 12 + 24, i => (i >= 13 && i < 16 ? { loadKwh: 7.5, carKwh: 7 } : { loadKwh: 0.5 }))

  it('reads the car energy of each hour, and 0 when the app does not send it', () => {
    const p = projectionOf([point('2026-12-03T01:00:00Z', { carKwh: 7, loadKwh: 7.5 }), point('2026-12-03T02:00:00Z'), point('2026-12-03T03:00:00Z', { carKwh: -2 })])
    expect(p.slots.map(s => s.carKwh)).toEqual([7, 0, 0])
  })

  it('shows the car apart from the house in each day\'s totals, which still add up to the use', () => {
    const days = dailyProjectionTotals(projectionOf(raw), NOW)
    // The car runs in hours 13, 14 and 15 from 12:00, which is 01:00 to 04:00 tomorrow
    expect(days[0].carKwh).toBe(0)
    expect(days[0].houseKwh).toBe(6)
    expect(days[1].carKwh).toBe(21)
    expect(days[1].houseKwh).toBeCloseTo(0.5 * 24 + 3 * 0.5 - 3 * 0.5, 5)
    expect(days[1].houseKwh + days[1].carKwh).toBeCloseTo(0.5 * 21 + 3 * 7.5, 5)
  })

  it('never takes more than the use as the car, so the house is never negative', () => {
    const days = dailyProjectionTotals(projectionOf(run(START, 12, () => ({ loadKwh: 1, carKwh: 5 }))), NOW)
    expect(days[0].carKwh).toBe(12)
    expect(days[0].houseKwh).toBe(0)
  })

  it('adds up the car in the overview model, 0 without it', () => {
    expect(outlookModel(projectionOf(raw), [], 50, NOW).carKwh).toBe(21)
    expect(outlookModel(projectionOf(run(START, 12)), [], 50, NOW).carKwh).toBe(0)
  })

  it('mentions the car in a day\'s tooltip and an hour\'s, only when there is some', () => {
    const [today, tomorrow] = dailyProjectionTotals(projectionOf(raw), NOW)
    expect(dailyTotalsTooltipLines(today, 'energy').some(l => l.startsWith('Car '))).toBe(false)
    expect(dailyTotalsTooltipLines(tomorrow, 'energy')).toContain('Car 21.0 kWh (expected charging)')
    const withCar = projectionOf([point('2026-12-03T01:00:00Z', { carKwh: 7, loadKwh: 7.5 })])
    const lines = outlookTooltipLines({ slot: withCar.slots[0], x: 0, y: 50 })
    expect(lines).toContain('Includes the car: 7.0 kWh')
    expect(outlookTooltipLines({ slot: projectionOf([point('2026-12-03T01:00:00Z')]).slots[0], x: 0, y: 50 }).some(l => l.includes('car'))).toBe(false)
  })
})

describe('the hourly forecast and the daily totals', () => {
  it('agree: a day\'s hours add up to the day\'s import, export, charge and discharge', () => {
    const p = projectionOf([
      ...run(Date.parse('2026-12-03T00:00:00Z'), 24, i => ({
        solarKwh: i >= 10 && i <= 14 ? 1 : 0,
        loadKwh: 0.4,
        importKwh: i < 5 ? 2.5 : 0,
        exportKwh: i >= 17 && i <= 18 ? 1.2 : 0
      }))
    ])
    const hours = forecastEnergyByHour(p, '2026-12-03', NOW)
    const day = dailyProjectionTotals(p, NOW).find(d => d.key === '2026-12-03')
    const total = key => Math.round(hours.reduce((s, h) => s + h[key], 0) * 100) / 100
    expect(total('importKwh')).toBe(day.importKwh)
    expect(total('exportKwh')).toBe(day.exportKwh)
    expect(total('chargeKwh')).toBe(day.chargeKwh)
    expect(total('dischargeKwh')).toBe(day.dischargeKwh)
    expect(day.importKwh).toBe(12.5)
  })
})

describe('forecastDaysOfMonth', () => {
  // The Daily chart of December: the rest of today and the days after it, each with every flow, in the month shown only
  const p = projectionOf(run(START, 24 * 8, i => ({
    solarKwh: 0.2, loadKwh: 0.5, carKwh: i % 24 === 8 ? 0.3 : 0, importKwh: 0.4, exportKwh: i % 24 === 20 ? 1 : 0, costPence: 2
  })))

  it('has a row per day still to come, numbered by the day of the month, today first and partial', () => {
    const days = forecastDaysOfMonth(p, 2026, 11, NOW)
    expect(days.map(d => d.day)).toEqual([2, 3, 4, 5, 6, 7, 8, 9])
    expect(days[0]).toMatchObject({ key: '2026-12-02', partial: true })
    expect(days[1]).toMatchObject({ day: 3, partial: false, hours: 24, solarKwh: 4.8, importKwh: 9.6, exportKwh: 1, carKwh: 0.3, costPence: 48 })
    expect(days[1].houseKwh + days[1].carKwh).toBeCloseTo(12, 5)
  })

  it('leaves out the days of other months', () => {
    expect(forecastDaysOfMonth(p, 2026, 10, NOW)).toEqual([])
    expect(forecastDaysOfMonth(p, 2027, 11, NOW)).toEqual([])
    expect(forecastDaysOfMonth(null, 2026, 11, NOW)).toEqual([])
  })

  it('splits a week that crosses the month end between the two months', () => {
    const late = new Date('2026-12-29T12:10:00Z')
    const q = projectionOf(run(Date.parse('2026-12-29T12:00:00Z'), 24 * 5), '2026-12-29T12:10:00Z')
    expect(forecastDaysOfMonth(q, 2026, 11, late).map(d => d.day)).toEqual([29, 30, 31])
    expect(forecastDaysOfMonth(q, 2027, 0, late).map(d => d.day)).toEqual([1, 2, 3])
  })
})
