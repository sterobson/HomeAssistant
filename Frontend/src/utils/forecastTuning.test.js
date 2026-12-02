import { describe, it, expect } from 'vitest'
import { errorRows, factorText, normaliseTuning, signedPercent, tuningSummary } from './forecastTuning.js'

const raw = (over = {}) => ({
  tuning: {
    enabled: true,
    tuned: true,
    solarEnabled: true,
    useFactor: 1.05,
    solarSunnyFactor: 0.94,
    solarDullFactor: 1.07,
    sunnyAboveKwh: 14.2,
    useTarget: 1.0,
    solarSunnyTarget: 0.94,
    solarDullTarget: 1.07,
    days: 21,
    useDays: 20,
    solarDays: 19,
    minimumDays: 14,
    windowDays: 28,
    use: { days: 20, biasPercent: 1.4, dailyErrorKwh: 2.9, hourlyErrorKwh: 0.21, planAtOrAbovePercent: 55 },
    solar: { days: 19, biasPercent: -0.2, dailyErrorKwh: 5.0, hourlyErrorKwh: 0.37, planAtOrAbovePercent: null },
    solarSunny: { days: 9, biasPercent: -6, dailyErrorKwh: 6, hourlyErrorKwh: 0.4, planAtOrAbovePercent: 50 },
    solarDull: { days: 10, biasPercent: 7, dailyErrorKwh: 3, hourlyErrorKwh: 0.3, planAtOrAbovePercent: 52 },
    changes: [{ at: '2026-12-20T01:05:00Z', reason: 'Use factor 1.07 → 1.05: …' }],
    ...over
  }
})

describe('normaliseTuning', () => {
  it('reads the published status', () => {
    const tuning = normaliseTuning(raw())
    expect(tuning.useFactor).toBe(1.05)
    expect(tuning.solarDullFactor).toBe(1.07)
    expect(tuning.use.dailyErrorKwh).toBe(2.9)
    expect(tuning.solar.planAtOrAbovePercent).toBeNull()
    expect(tuning.changes[0].at).toBeInstanceOf(Date)
  })

  it('is null when there is nothing readable', () => {
    expect(normaliseTuning(null)).toBeNull()
    expect(normaliseTuning({})).toBeNull()
    expect(normaliseTuning({ tuning: { useFactor: 'x' } })).toBeNull()
  })

  it('treats a missing switch as on and tolerates missing parts', () => {
    const tuning = normaliseTuning({ tuning: { useFactor: 1.1 } })
    expect(tuning.enabled).toBe(true)
    expect(tuning.tuned).toBe(false)
    expect(tuning.use.days).toBe(0)
    expect(tuning.changes).toEqual([])
  })
})

describe('tuningSummary', () => {
  it('says what the planner uses and how many days it comes from', () => {
    expect(tuningSummary(normaliseTuning(raw()))).toBe(
      'Planning use at ×1.05 and solar at ×0.94 on sunny days and ×1.07 on dull ones, from the last 20 days.'
    )
  })

  it('gives one solar factor when the two are the same', () => {
    const tuning = normaliseTuning(raw({ solarSunnyFactor: 1, solarDullFactor: 1 }))
    expect(tuningSummary(tuning)).toContain('use at ×1.05 and solar at ×1.00,')
  })

  it('says it is still learning before there are enough days', () => {
    const tuning = normaliseTuning(raw({ tuned: false, useFactor: 1.1, solarSunnyFactor: 1, solarDullFactor: 1, useDays: 3, solarDays: 3 }))
    expect(tuningSummary(tuning)).toBe('Planning use at ×1.10 and solar at ×1.00 while the forecast learns: 3 of 14 days measured.')
  })

  it('says when tuning is off', () => {
    const tuning = normaliseTuning(raw({ enabled: false, tuned: false, useFactor: 1.1, solarSunnyFactor: 1, solarDullFactor: 1 }))
    expect(tuningSummary(tuning)).toBe('Forecast tuning is off. Planning use at ×1.10 and solar at ×1.00, the fixed values.')
  })

  it('says solar is planned as forecast while solar tuning is off (the default)', () => {
    const tuning = normaliseTuning(raw({ solarEnabled: false, solarSunnyFactor: 1, solarDullFactor: 1 }))
    expect(tuning.solarEnabled).toBe(false)
    expect(tuningSummary(tuning)).toBe('Planning use at ×1.05 and solar as forecast, from the last 20 days.')
    expect(normaliseTuning({ tuning: { useFactor: 1.1 } }).solarEnabled).toBe(false)
  })

  it('is empty without a status', () => {
    expect(tuningSummary(null)).toBe('')
  })
})

describe('errorRows', () => {
  it('lists how wrong the unadjusted forecast was', () => {
    const rows = errorRows(normaliseTuning(raw()))
    expect(rows.map(r => r.label)).toEqual(['House use', 'Solar', 'Solar, sunny days', 'Solar, dull days'])
    expect(rows[0]).toMatchObject({ days: 20, bias: '+1%', daily: '2.9 kWh', balance: '55%' })
    expect(rows[1].balance).toBe('–')
    expect(rows[2].bias).toBe('−6%')
  })

  it('shows dashes for a row with no days', () => {
    const rows = errorRows(normaliseTuning(raw({ use: {} })))
    expect(rows[0]).toMatchObject({ days: 0, bias: '–', daily: '–', balance: '–' })
  })
})

describe('formatting', () => {
  it('writes factors and percentages', () => {
    expect(factorText(1.1)).toBe('×1.10')
    expect(signedPercent(0.2)).toBe('0%')
    expect(signedPercent(-7.4)).toBe('−7%')
    expect(signedPercent(4.6)).toBe('+5%')
  })
})
