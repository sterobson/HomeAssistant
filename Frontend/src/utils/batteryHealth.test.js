import { describe, it, expect } from 'vitest'
import {
  monthLabel, trendSentence, healthSentence, cyclesText, warrantyBar, efficiencyView, directionSentence, niceTicks, trendChart,
  dataNote, formatThroughput
} from './batteryHealth.js'

const spread = (median, low, high) => ({ median, low, high })

function summary(overrides = {}) {
  return {
    firstDay: '2026-02-15',
    lastDay: '2026-12-02',
    dayCount: 291,
    recorderDays: 8,
    historyDays: 283,
    usableCapacityKwh: 19.69,
    usableCapacityEntered: true,
    cyclesTotal: 240.3,
    throughputKwh: 4732.5,
    throughputSource: 'stored-history',
    throughputSince: '2026-02-15',
    warrantyThroughputKwh: 63600,
    warrantyPercent: 7.4,
    capacity: {
      sampleCount: 579,
      charge: { count: 297, median: 20.9, p25: 20.0, p75: 21.8 },
      discharge: { count: 282, median: 17.7, p25: 16.1, p75: 19.6 },
      storedKwh: spread(19.25, 17.95, 20.64),
      percentOfUsable: 97.8,
      trend: [],
      change: { known: true, earlyFrom: '2026-03-01', chargeChangePercent: -0.8, dischargeChangePercent: 4.5, chargeSignificant: false, dischargeSignificant: false }
    },
    ...overrides
  }
}

describe('healthSentence', () => {
  it('says how much of the capacity there is, from how many swings, and that there is no clear change', () => {
    expect(healthSentence(summary())).toBe(
      'About 98% of the usable capacity you entered (19.7 kWh), from 579 large charge swings; no clear change since March'
    )
  })

  it('says it is too early when the samples do not span enough time', () => {
    const s = summary()
    s.capacity.change = { known: false, reason: 'too short' }
    expect(healthSentence(s)).toContain('too early to see a trend')
  })

  it('names the capacity in setup when the owner entered no usable figure', () => {
    const s = summary({ usableCapacityEntered: false, usableCapacityKwh: 15 })
    expect(healthSentence(s)).toContain('the capacity in battery setup (15.0 kWh)')
  })

  it('reports a real drop, with its direction and size', () => {
    const s = summary()
    s.capacity.change = { known: true, earlyFrom: '2026-03-01', chargeChangePercent: -4.2, chargeSignificant: true, dischargeChangePercent: 1, dischargeSignificant: false }
    expect(healthSentence(s)).toContain('charging readings down 4.2% since March')
  })

  it('does not pretend with no swings, or too few in one direction', () => {
    expect(healthSentence(summary({ capacity: { sampleCount: 0, trend: [], change: {} } }))).toContain('No large, steady charge swings yet')
    const thin = healthSentence(summary({ capacity: { sampleCount: 7, charge: { count: 7 }, discharge: null, storedKwh: null, trend: [], change: {} } }))
    expect(thin).toBe('Not enough swings for a capacity estimate yet: 7 charging and 0 discharging, and each needs at least 5.')
  })

  it('has something to say before the first night’s figures', () => {
    expect(healthSentence(null)).toMatch(/No battery health figures yet/)
  })
})

describe('trendSentence', () => {
  it('reports both directions when both moved', () => {
    const text = trendSentence({ known: true, earlyFrom: '2026-03-01', chargeChangePercent: -3, dischargeChangePercent: 2, chargeSignificant: true, dischargeSignificant: true })
    expect(text).toBe('charging readings down 3.0% and discharging readings up 2.0% since March')
  })
})

describe('warrantyBar', () => {
  it('is hidden when the house has set no warranty limit', () => {
    expect(warrantyBar(summary({ warrantyThroughputKwh: null, warrantyPercent: null }))).toBeNull()
    expect(warrantyBar(null)).toBeNull()
  })

  it('says it is a floor when it is a sum of stored days', () => {
    const bar = warrantyBar(summary())
    expect(bar.label).toBe('4.7 MWh of 63.6 MWh')
    expect(bar.percent).toBe(7.4)
    expect(bar.note).toContain('Counted from 15 Feb 2026')
    expect(bar.note).toContain('a floor')
  })

  it('credits the inverter’s counter when there is one', () => {
    expect(warrantyBar(summary({ throughputSource: 'inverter-counter', throughputSince: null })).note).toBe('From the inverter’s own lifetime counter.')
  })

  it('caps the bar at its end', () => {
    expect(warrantyBar(summary({ warrantyPercent: 140 })).percent).toBe(100)
  })
})

describe('numbers', () => {
  it('shows small cycle counts with a decimal and large ones whole', () => {
    expect(cyclesText(3.456)).toBe('3.5')
    expect(cyclesText(240.3)).toBe('240')
  })

  it('switches throughput to MWh above a thousand kWh', () => {
    expect(formatThroughput(800)).toBe('800 kWh')
    expect(formatThroughput(4732)).toBe('4.7 MWh')
  })

  it('labels a January with its year', () => {
    expect(monthLabel('2027-01')).toBe('Jan 2027')
    expect(monthLabel('2026-11')).toBe('Nov')
    expect(monthLabel('2026-11', true)).toBe('Nov 2026')
  })

  it('wording of efficiency mentions hourly history only when it applies', () => {
    const exact = efficiencyView({ percent: 91.2, days: 30, to: '2026-12-02', dischargedKwh: 400, chargedKwh: 440, approximateDays: 0 })
    expect(exact.percent).toBe('91.2%')
    expect(exact.approximate).toBe('')
    expect(efficiencyView({ percent: 91.2, days: 30, to: '2026-12-02', dischargedKwh: 400, chargedKwh: 440, approximateDays: 22 }).approximate).toMatch(/22 of those days/)
    expect(efficiencyView(null)).toBeNull()
  })

  it('describes one direction', () => {
    expect(directionSentence('Charging', { median: 20.93, p25: 20.03, p75: 21.75, count: 297 })).toBe(
      'Charging: 20.9 kWh per 100% (middle half 20.0 to 21.8, from 297 swings).'
    )
    expect(directionSentence('Discharging', null)).toBe('Discharging: no swings yet.')
  })

  it('says where the days come from', () => {
    expect(dataNote(summary())).toBe('291 days, 15 Feb 2026 to 2 Dec 2026: 8 from Home Assistant’s own readings and 283 from stored hourly history.')
  })
})

describe('niceTicks and trendChart', () => {
  it('gives round ticks inside the range', () => {
    expect(niceTicks(15, 23)).toEqual([16, 18, 20, 22])
    expect(niceTicks(0, 100)).toEqual([0, 20, 40, 60, 80, 100])
  })

  it('leaves gaps for months without enough samples and always includes the baseline', () => {
    const s = summary()
    s.capacity.trend = [
      { month: '2026-10', chargeCount: 26, dischargeCount: 18, charge: spread(21.2, 20.5, 21.8), discharge: spread(17.7, 16, 19), stored: spread(19.4, 18.4, 20.3) },
      { month: '2026-11', chargeCount: 2, dischargeCount: 1, charge: null, discharge: null, stored: null }
    ]
    const chart = trendChart(s)
    // A month with nothing to draw after the last one with data is left off
    expect(chart.months.map((m) => m.label)).toEqual(['Oct'])
    expect(chart.baseline).toBe(19.69)
    expect(chart.yMin).toBeLessThanOrEqual(16)
    expect(chart.yMax).toBeGreaterThanOrEqual(21.8)
  })

  it('copes with nothing to draw', () => {
    expect(trendChart(null).months).toEqual([])
    const bare = summary()
    bare.capacity.trend = [{ month: '2026-12', chargeCount: 1, dischargeCount: 0, charge: null, discharge: null, stored: null }]
    expect(trendChart(bare).months).toEqual([])
  })

  it('puts the year on the first month only when the chart crosses a year', () => {
    const s = summary()
    const full = { chargeCount: 9, dischargeCount: 9, charge: spread(21, 20, 22), discharge: spread(17, 16, 18), stored: spread(19, 18, 20) }
    s.capacity.trend = [{ month: '2026-11', ...full }, { month: '2026-12', ...full }, { month: '2027-01', ...full }]
    expect(trendChart(s).months.map((m) => m.label)).toEqual(['Nov 2026', 'Dec', 'Jan 2027'])
  })

  it('starts and ends at the first and last months with data, keeping a gap in the middle', () => {
    const s = summary()
    const full = { chargeCount: 9, dischargeCount: 9, charge: spread(21, 20, 22), discharge: spread(17, 16, 18), stored: spread(19, 18, 20) }
    const empty = { chargeCount: 1, dischargeCount: 0, charge: null, discharge: null, stored: null }
    s.capacity.trend = [{ month: '2026-02', ...empty }, { month: '2026-03', ...full }, { month: '2026-04', ...empty }, { month: '2026-05', ...full }, { month: '2026-06', ...empty }]
    expect(trendChart(s).months.map((m) => m.month)).toEqual(['2026-03', '2026-04', '2026-05'])
  })
})
