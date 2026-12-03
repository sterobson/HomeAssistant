import { describe, expect, it } from 'vitest'
import {
  forecastEnergyByHour,
  predictionWhyLines,
  priceAtMinute,
  mergePlannedSlots,
  normaliseAutoPlan,
  normaliseAutoPlanSlots,
  planReachesDay,
  plannedActionLabel,
  plannedBatteryLineForDay,
  plannedSegmentsForDay,
  plannedTooltipLines,
  slotBatteryKwh
} from './autoPlan.js'
import { normaliseProjection } from './projection.js'

// A raw slot as the API sends it
const slot = (at, action, socPercent, extra = {}) => ({
  at, hours: 0.5, action, socPercent, solarKwh: 0, loadKwh: 0, importKwh: 0, exportKwh: 0, clippedKwh: 0, reason: '', ...extra
})
const plan = (...raw) => normaliseAutoPlan({ generatedAt: '2026-12-01T14:10:00Z', slots: raw })
const span = (segments) => segments.map(s => [s.startMinutes, s.endMinutes, s.action])

describe('normaliseAutoPlanSlots', () => {
  it('reads .NET instants, works out each end, sorts oldest first and drops unreadable slots', () => {
    const slots = normaliseAutoPlanSlots([
      slot('2026-12-01T14:30:00.0000000Z', 'charge', '62.5', { solarKwh: '0.4', reason: 'Cheap' }),
      slot('not a date', 'hold', 50),
      { at: '2026-12-01T15:00:00Z', hours: 0, action: 'hold' },
      { at: '2026-12-01T15:00:00Z', action: 'hold' },
      { at: '2026-12-01T14:10:00Z', hours: 1 / 3 },
      null
    ])
    expect(slots.map(s => [s.start.toISOString(), s.end.toISOString(), s.action])).toEqual([
      ['2026-12-01T14:10:00.000Z', '2026-12-01T14:30:00.000Z', 'selfUse'],
      ['2026-12-01T14:30:00.000Z', '2026-12-01T15:00:00.000Z', 'charge']
    ])
    expect(slots[1].socPercent).toBe(62.5)
    expect(slots[1].solarKwh).toBe(0.4)
    expect(slots[1].reason).toBe('Cheap')
    expect(slots[0].socPercent).toBeNull()
    expect(slots[0].loadKwh).toBe(0)
  })
})

describe('normaliseAutoPlan', () => {
  it('is null without slots: no Auto zone, no plan, or an older app', () => {
    expect(normaliseAutoPlan(null)).toBeNull()
    expect(normaliseAutoPlan({ points: [{ at: '2026-12-01T14:00:00Z', reservePercent: 40, holdPercent: 30 }] })).toBeNull()
    expect(normaliseAutoPlan({ slots: [] })).toBeNull()
  })

  it('keeps the slots whatever the VPP part says, a cancelled event included', () => {
    const result = normaliseAutoPlan({
      generatedAt: '2026-12-01T14:10:00Z',
      event: { start: '2026-12-01T17:00:00Z', cancelled: true },
      points: [],
      slots: [slot('2026-12-01T14:30:00Z', 'charge', 60)]
    })
    expect(result.generatedAt.toISOString()).toBe('2026-12-01T14:10:00.000Z')
    expect(result.slots).toHaveLength(1)
  })
})

describe('plannedActionLabel', () => {
  it('names each action, and shows an unknown one as sent', () => {
    expect(plannedActionLabel('charge')).toBe('Charging')
    expect(plannedActionLabel('export')).toBe('Exporting')
    expect(plannedActionLabel('hold')).toBe('Holding (battery stopped)')
    expect(plannedActionLabel('selfUse')).toBe('Self-use')
    expect(plannedActionLabel('dance')).toBe('dance')
  })
})

describe('mergePlannedSlots', () => {
  it('merges touching slots with the same action and reason, and nothing else', () => {
    const slots = normaliseAutoPlanSlots([
      slot('2026-12-01T14:00:00Z', 'charge', 50, { reason: 'Cheap' }),
      slot('2026-12-01T14:30:00Z', 'charge', 60, { reason: 'Cheap' }),
      slot('2026-12-01T15:00:00Z', 'charge', 70, { reason: 'Before the event' }),
      slot('2026-12-01T15:30:00Z', 'export', 50, { reason: 'Peak' }),
      // A gap: the 16:00 slot is missing
      slot('2026-12-01T16:30:00Z', 'export', 40, { reason: 'Peak' })
    ])
    expect(mergePlannedSlots(slots).map(s => [s.start.toISOString().slice(11, 16), s.end.toISOString().slice(11, 16), s.action, s.reason]))
      .toEqual([
        ['14:00', '15:00', 'charge', 'Cheap'],
        ['15:00', '15:30', 'charge', 'Before the event'],
        ['15:30', '16:00', 'export', 'Peak'],
        ['16:30', '17:00', 'export', 'Peak']
      ])
  })
})

describe('plannedSegmentsForDay', () => {
  const now = new Date('2026-12-01T14:10:00Z')

  it('puts a GMT day\'s plan on its minutes, from now, merging alike slots', () => {
    const p = plan(
      { ...slot('2026-12-01T14:10:00Z', 'charge', 55, { reason: 'Cheap' }), hours: 1 / 3 },
      slot('2026-12-01T14:30:00Z', 'charge', 60, { reason: 'Cheap' }),
      slot('2026-12-01T15:00:00Z', 'export', 50, { reason: 'Peak' })
    )
    const segments = plannedSegmentsForDay(p, '2026-12-01', now)
    expect(span(segments)).toEqual([[850, 900, 'charge'], [900, 930, 'export']])
    expect(segments.every(s => s.planned)).toBe(true)
  })

  it('cuts a slot that began before now (a plan a few minutes old) at now, so the history wins', () => {
    const p = plan(slot('2026-12-01T14:00:00Z', 'hold', 50))
    expect(span(plannedSegmentsForDay(p, '2026-12-01', now))).toEqual([[850, 870, 'hold']])
  })

  it('drops what has already ended, so an old plan draws nothing', () => {
    const p = plan(slot('2026-12-01T10:00:00Z', 'charge', 60))
    expect(plannedSegmentsForDay(p, '2026-12-01', now)).toEqual([])
  })

  it('uses the house\'s wall clock in summer', () => {
    const p = plan(slot('2026-07-02T13:00:00Z', 'export', 40))
    expect(span(plannedSegmentsForDay(p, '2026-07-02', new Date('2026-07-02T12:00:00Z')))).toEqual([[840, 870, 'export']])
  })

  it('splits a stretch across midnight between the two days, each keeping the whole stretch for its tooltip', () => {
    const p = plan(
      slot('2026-12-01T23:00:00Z', 'hold', 50, { reason: 'Saving for the morning' }),
      slot('2026-12-01T23:30:00Z', 'hold', 50, { reason: 'Saving for the morning' }),
      slot('2026-12-02T00:00:00Z', 'hold', 50, { reason: 'Saving for the morning' }),
      slot('2026-12-02T00:30:00Z', 'hold', 50, { reason: 'Saving for the morning' })
    )
    const today = plannedSegmentsForDay(p, '2026-12-01', now)
    const tomorrow = plannedSegmentsForDay(p, '2026-12-02', now)
    expect(span(today)).toEqual([[1380, 1440, 'hold']])
    expect(span(tomorrow)).toEqual([[0, 60, 'hold']])
    expect(today[0].end.toISOString()).toBe('2026-12-02T01:00:00.000Z')
    expect(tomorrow[0].start.toISOString()).toBe('2026-12-01T23:00:00.000Z')
  })

  it('splits at the house\'s midnight, not UTC\'s, in summer', () => {
    const p = plan(
      slot('2026-07-02T22:30:00Z', 'charge', 60),
      slot('2026-07-02T23:00:00Z', 'charge', 70)
    )
    const at = new Date('2026-07-02T20:00:00Z')
    expect(span(plannedSegmentsForDay(p, '2026-07-02', at))).toEqual([[1410, 1440, 'charge']])
    expect(span(plannedSegmentsForDay(p, '2026-07-03', at))).toEqual([[0, 30, 'charge']])
  })
})

describe('plannedTooltipLines', () => {
  it('says what is planned, when and why', () => {
    const p = plan(
      { ...slot('2026-12-01T14:10:00Z', 'charge', 55, { reason: 'Import is cheap' }), hours: 1 / 3 },
      slot('2026-12-01T14:30:00Z', 'charge', 60, { reason: 'Import is cheap' })
    )
    const [segment] = plannedSegmentsForDay(p, '2026-12-01', new Date('2026-12-01T14:10:00Z'))
    expect(plannedTooltipLines(segment, '2026-12-01')).toEqual(['Predicted: Charging', '14:10–15:00', 'Import is cheap'])
  })

  it('dates an end on another day, and leaves out a missing reason', () => {
    const p = plan(slot('2026-12-01T23:30:00Z', 'export', 30), slot('2026-12-02T00:00:00Z', 'export', 20))
    const [segment] = plannedSegmentsForDay(p, '2026-12-01', new Date('2026-12-01T14:10:00Z'))
    expect(plannedTooltipLines(segment, '2026-12-01', t => `[${t}]`)).toEqual([
      'Predicted: Exporting',
      '[23:30]–Wed 2 Dec, [00:30]'
    ])
  })
})

describe('plannedBatteryLineForDay', () => {
  const now = new Date('2026-12-01T14:00:00Z')

  it('starts at the battery now and runs through each slot\'s planned end', () => {
    const p = plan(slot('2026-12-01T14:00:00Z', 'charge', 60), slot('2026-12-01T14:30:00Z', 'charge', 70))
    expect(plannedBatteryLineForDay(p, '2026-12-01', 50, now)).toEqual([
      { x: 840, y: 50 }, { x: 870, y: 60 }, { x: 900, y: 70 }
    ])
  })

  it('starts at the first slot\'s planned charge when the battery\'s is not known', () => {
    const p = plan(slot('2026-12-01T14:00:00Z', 'charge', 60), slot('2026-12-01T14:30:00Z', 'charge', 70))
    expect(plannedBatteryLineForDay(p, '2026-12-01', null, now)[0]).toEqual({ x: 840, y: 60 })
  })

  it('splits at midnight, interpolating the value there', () => {
    const p = plan(
      { ...slot('2026-12-01T23:15:00Z', 'export', 40) },
      { ...slot('2026-12-01T23:45:00Z', 'export', 30) }
    )
    expect(plannedBatteryLineForDay(p, '2026-12-01', 50, now)).toEqual([
      { x: 1395, y: 50 }, { x: 1425, y: 40 }, { x: 1440, y: 35 }
    ])
    expect(plannedBatteryLineForDay(p, '2026-12-02', 50, now)).toEqual([{ x: 0, y: 35 }, { x: 15, y: 30 }])
  })

  it('uses the house\'s wall clock in summer', () => {
    const p = plan(slot('2026-07-02T13:00:00Z', 'hold', 45), slot('2026-07-02T13:30:00Z', 'hold', 45))
    expect(plannedBatteryLineForDay(p, '2026-07-02', 45, new Date('2026-07-02T12:00:00Z'))).toEqual([
      { x: 840, y: 45 }, { x: 870, y: 45 }, { x: 900, y: 45 }
    ])
  })

  it('is empty on a past day, a day the plan does not reach, or without a plan', () => {
    const p = plan(slot('2026-12-01T14:00:00Z', 'charge', 60))
    expect(plannedBatteryLineForDay(p, '2026-11-30', 50, now)).toEqual([])
    expect(plannedBatteryLineForDay(p, '2026-12-03', 50, now)).toEqual([])
    expect(plannedBatteryLineForDay(null, '2026-12-01', 50, now)).toEqual([])
  })
})

describe('forecastEnergyByHour', () => {
  const now = new Date('2026-12-01T14:10:00Z')

  it('sums the slots of each hour still to come', () => {
    const p = plan(
      { ...slot('2026-12-01T14:10:00Z', 'selfUse', 50, { solarKwh: 0.1, loadKwh: 0.2 }), hours: 1 / 3 },
      slot('2026-12-01T14:30:00Z', 'selfUse', 50, { solarKwh: 0.3, loadKwh: 0.2 }),
      slot('2026-12-01T15:00:00Z', 'selfUse', 50, { solarKwh: 0.5, loadKwh: 0.1 }),
      slot('2026-12-02T09:00:00Z', 'selfUse', 50, { solarKwh: 1, loadKwh: 0.3 })
    )
    expect(forecastEnergyByHour(p, '2026-12-01', now)).toEqual([
      { hour: 14, solarKwh: 0.4, loadKwh: 0.4, carKwh: 0, boostKwh: 0, importKwh: 0, exportKwh: 0, chargeKwh: 0, dischargeKwh: 0 },
      { hour: 15, solarKwh: 0.5, loadKwh: 0.1, carKwh: 0, boostKwh: 0, importKwh: 0, exportKwh: 0, chargeKwh: 0.4, dischargeKwh: 0 }
    ])
    expect(forecastEnergyByHour(p, '2026-12-02', now)).toEqual([
      { hour: 9, solarKwh: 1, loadKwh: 0.3, carKwh: 0, boostKwh: 0, importKwh: 0, exportKwh: 0, chargeKwh: 0.7, dischargeKwh: 0 }
    ])
  })

  it('puts a summer slot in its local hour', () => {
    const p = plan(slot('2026-07-02T13:30:00Z', 'selfUse', 50, { solarKwh: 1.2, loadKwh: 0.4 }))
    expect(forecastEnergyByHour(p, '2026-07-02', new Date('2026-07-02T12:00:00Z'))).toEqual([
      { hour: 14, solarKwh: 1.2, loadKwh: 0.4, carKwh: 0, boostKwh: 0, importKwh: 0, exportKwh: 0, chargeKwh: 0.8, dischargeKwh: 0 }
    ])
  })

  // "Kevin's future hourly use is not showing the planned export or imports" (owner, 2026-12-03): the hourly chart was
  // given only solar and use, though every projection point carries the planned grid energy.
  it('carries the planned import and export of each hour, added up over its slots', () => {
    const p = plan(
      slot('2026-12-02T02:00:00Z', 'charge', 60, { loadKwh: 0.2, importKwh: 2.2 }),
      slot('2026-12-02T02:30:00Z', 'charge', 70, { loadKwh: 0.2, importKwh: 2.2 }),
      slot('2026-12-02T17:00:00Z', 'export', 40, { loadKwh: 0.3, exportKwh: 1.5 }),
      slot('2026-12-02T17:30:00Z', 'selfUse', 38, { loadKwh: 0.3, importKwh: 0.1 })
    )
    const hours = forecastEnergyByHour(p, '2026-12-02', now)
    expect(hours[0]).toMatchObject({ hour: 2, importKwh: 4.4, exportKwh: 0, chargeKwh: 4, dischargeKwh: 0 })
    expect(hours[1]).toMatchObject({ hour: 17, importKwh: 0.1, exportKwh: 1.5, chargeKwh: 0, dischargeKwh: 2 })
  })

  it('nets the battery over the hour: an hour that charges then discharges shows the difference', () => {
    const p = plan(
      slot('2026-12-02T12:00:00Z', 'selfUse', 50, { solarKwh: 1, loadKwh: 0.2 }),
      slot('2026-12-02T12:30:00Z', 'selfUse', 50, { solarKwh: 0, loadKwh: 0.5 })
    )
    expect(forecastEnergyByHour(p, '2026-12-02', now)[0]).toMatchObject({ hour: 12, chargeKwh: 0.3, dischargeKwh: 0 })
  })

  it('counts solar that is lost as neither charge nor discharge', () => {
    const p = plan(slot('2026-12-02T12:00:00Z', 'selfUse', 100, { solarKwh: 3, loadKwh: 0.5, exportKwh: 1, clippedKwh: 1.5 }))
    expect(forecastEnergyByHour(p, '2026-12-02', now)[0]).toMatchObject({ chargeKwh: 0, dischargeKwh: 0, exportKwh: 1 })
  })

  it('says how much of the use is the car and the usage boosts, which the projection counts inside the use', () => {
    // A projection's hourly points (an Auto plan's slots carry neither); two points in one wall hour, as a clock change makes
    const p = normaliseProjection({ projection: [
      { at: '2026-12-02T20:00:00Z', loadKwh: 3.9, carKwh: 3.5 },
      { at: '2026-12-02T20:00:00Z', loadKwh: 2.4, carKwh: 1.5, boostKwh: 0.5 }
    ] })
    expect(forecastEnergyByHour(p, '2026-12-02', now)[0]).toMatchObject({ hour: 20, loadKwh: 6.3, carKwh: 5, boostKwh: 0.5 })
  })

  it('counts only what is left of the hour in progress', () => {
    const p = plan(
      { ...slot('2026-12-01T14:10:00Z', 'charge', 50, { loadKwh: 0.1, importKwh: 1 }), hours: 1 / 3 },
      slot('2026-12-01T14:30:00Z', 'charge', 55, { loadKwh: 0.2, importKwh: 2 })
    )
    expect(forecastEnergyByHour(p, '2026-12-01', now)[0]).toMatchObject({ hour: 14, importKwh: 3, chargeKwh: 2.7 })
  })

  it('is empty without a plan', () => {
    expect(forecastEnergyByHour(null, '2026-12-01', now)).toEqual([])
  })
})

describe('planReachesDay', () => {
  it('is true for the days the plan still to come touches', () => {
    const now = new Date('2026-12-01T14:10:00Z')
    const p = plan(slot('2026-12-01T14:30:00Z', 'charge', 60), slot('2026-12-02T23:30:00Z', 'hold', 60))
    expect(planReachesDay(p, '2026-12-01', now)).toBe(true)
    expect(planReachesDay(p, '2026-12-02', now)).toBe(true)
    expect(planReachesDay(p, '2026-12-03', now)).toBe(false)
    expect(planReachesDay(null, '2026-12-02', now)).toBe(false)
  })
})

describe('priceAtMinute', () => {
  const prices = [
    { timeMinutes: 0, importPrice: 7.5, exportPrice: 12 },
    { timeMinutes: 300, importPrice: 27.5, exportPrice: 12 },
    { timeMinutes: 960, importPrice: 35.6, exportPrice: 15 }
  ]

  it('is the last price at or before the minute', () => {
    expect(priceAtMinute(prices, 0).importPrice).toBe(7.5)
    expect(priceAtMinute(prices, 299).importPrice).toBe(7.5)
    expect(priceAtMinute(prices, 300).importPrice).toBe(27.5)
    expect(priceAtMinute(prices, 1200).importPrice).toBe(35.6)
  })

  it('is null with no prices or no minute', () => {
    expect(priceAtMinute([], 10)).toBeNull()
    expect(priceAtMinute(null, 10)).toBeNull()
    expect(priceAtMinute(prices, NaN)).toBeNull()
  })
})

describe('predictionWhyLines', () => {
  const prices = [
    { timeMinutes: 0, importPrice: 7.5, exportPrice: 12 },
    { timeMinutes: 300, importPrice: 27.5, exportPrice: 12 },
    { timeMinutes: 960, importPrice: 35.6, exportPrice: 15 }
  ]
  const seg = (startMinutes, endMinutes, action, reason = '') => ({ startMinutes, endMinutes, action, reason })

  it('says what is done, why, and what the energy costs against the peak later', () => {
    const lines = predictionWhyLines([seg(120, 300, 'charge', 'Cheap rate: charging for the evening')], 150, { prices })
    expect(lines).toEqual([
      'Charging, 02:00–05:00',
      'Why: Cheap rate: charging for the evening',
      'Buying at 7.5p/kWh; later it hits 35.6p'
    ])
  })

  it('falls back to a plain sentence when the planner gave no reason', () => {
    const lines = predictionWhyLines([seg(600, 660, 'hold')], 610, { prices })
    expect(lines.slice(1)).toEqual([
      'Why: Keeping the charge for later: the battery is neither charging nor discharging',
      'Importing would cost 27.5p/kWh'
    ])
  })

  it('gives the export rate for exporting, and the hour\'s solar and use when known', () => {
    const lines = predictionWhyLines([seg(1020, 1080, 'export', 'VPP export event')], 1030, {
      prices, forecast: [{ hour: 17, solarKwh: 0.04, loadKwh: 0.61 }], formatTime: t => `@${t}`
    })
    expect(lines).toEqual([
      'Exporting, @17:00–@18:00',
      'Why: VPP export event',
      'Selling at 15.0p/kWh',
      'This hour: solar 0.0 kWh, house 0.6 kWh'
    ])
  })

  it('only mentions the peak when it is clearly higher', () => {
    const flat = [{ timeMinutes: 0, importPrice: 25, exportPrice: 12 }, { timeMinutes: 600, importPrice: 26, exportPrice: 12 }]
    expect(predictionWhyLines([seg(0, 60, 'charge')], 10, { prices: flat }).pop()).toBe('Buying at 25.0p/kWh')
  })

  it('works without prices, and is empty where nothing is planned', () => {
    expect(predictionWhyLines([seg(0, 60, 'selfUse')], 10)).toEqual([
      'Self-use, 00:00–01:00',
      'Why: The battery covers the house, and solar fills it back up'
    ])
    expect(predictionWhyLines([seg(0, 60, 'selfUse')], 120)).toEqual([])
    expect(predictionWhyLines([], 10)).toEqual([])
  })
})

describe('slotBatteryKwh', () => {
  it('is solar + import − use − export − lost, and 0 for a slot with no figures', () => {
    expect(slotBatteryKwh({ solarKwh: 1, importKwh: 2, loadKwh: 0.5, exportKwh: 0.25, clippedKwh: 0.25 })).toBeCloseTo(2, 10)
    expect(slotBatteryKwh({ loadKwh: 0.5 })).toBe(-0.5)
    expect(slotBatteryKwh(null)).toBe(0)
  })
})
