import { describe, expect, it } from 'vitest'
import {
  carWindowKw,
  carWindowKwh,
  carWindowMinutes,
  carWindowsForSave,
  carWindowWraps,
  DEFAULT_CAR_KW,
  hasCarWindows,
  newCarWindow,
  normaliseCarWindows,
  summariseCarWindow,
  validateCarWindow,
  weeklyCarKwh
} from './expectedCarCharging.js'

const win = (start, end, extra = {}) => ({ id: `${start}-${end}`, days: 127, start, end, kw: null, kwh: null, ...extra })

describe('newCarWindow', () => {
  it('starts as every night in the cheap hours at the typical rate, and is valid', () => {
    const w = newCarWindow('a')
    expect(w).toEqual({ id: 'a', days: 127, start: '23:30', end: '05:30', kw: null, kwh: null })
    expect(validateCarWindow(w)).toBe('')
  })

  it('gives each new window its own id', () => {
    expect(newCarWindow().id).not.toBe(newCarWindow().id)
  })
})

describe('validateCarWindow', () => {
  it('needs a day', () => {
    expect(validateCarWindow(win('23:30', '05:30', { days: 0 }))).toBe('Choose at least one day.')
  })

  it('needs readable times that differ', () => {
    expect(validateCarWindow(win('', '05:30'))).toBe('Enter a start and an end time.')
    expect(validateCarWindow(win('24:00', '05:30'))).toBe('Enter a start and an end time.')
    expect(validateCarWindow(win('05:30', '05:30'))).toMatch(/can't be the same/)
  })

  it('accepts a rate and an energy within range, and rejects the rest', () => {
    expect(validateCarWindow(win('23:30', '05:30', { kw: 3.7, kwh: 20 }))).toBe('')
    expect(validateCarWindow(win('23:30', '05:30', { kw: 0 }))).toMatch(/charge rate/)
    expect(validateCarWindow(win('23:30', '05:30', { kw: 100 }))).toMatch(/charge rate/)
    expect(validateCarWindow(win('23:30', '05:30', { kwh: -1 }))).toMatch(/energy/)
    expect(validateCarWindow(win('23:30', '05:30', { kw: '', kwh: '' }))).toBe('')
  })
})

describe('window length and energy', () => {
  it('works out a window past midnight', () => {
    expect(carWindowWraps(win('23:30', '05:30'))).toBe(true)
    expect(carWindowMinutes(win('23:30', '05:30'))).toBe(360)
    expect(carWindowWraps(win('18:00', '22:00'))).toBe(false)
    expect(carWindowMinutes(win('18:00', '22:00'))).toBe(240)
  })

  it('is zero for a window it cannot read', () => {
    expect(carWindowMinutes(win('x', '05:30'))).toBe(0)
    expect(carWindowMinutes(win('05:30', '05:30'))).toBe(0)
  })

  it('uses the typical rate when none is given', () => {
    expect(carWindowKw(win('23:30', '05:30'))).toBe(DEFAULT_CAR_KW)
    expect(carWindowKw(win('23:30', '05:30', { kw: 3.7 }))).toBe(3.7)
  })

  it('adds the rate over the whole window, or the cap when that comes first', () => {
    expect(carWindowKwh(win('23:30', '03:30', { kw: 7 }))).toBe(28)
    expect(carWindowKwh(win('23:30', '03:30', { kw: 7, kwh: 20 }))).toBe(20)
    // A cap above what the window can deliver changes nothing
    expect(carWindowKwh(win('23:30', '03:30', { kw: 7, kwh: 50 }))).toBe(28)
  })

  it('adds up a week: each window for each day it starts on, skipping a broken one', () => {
    const windows = [
      win('23:30', '03:30', { kw: 7, kwh: 14, days: 1 | 2 | 4 }),
      win('18:00', '19:00', { kw: 7, days: 64 }),
      win('18:00', '18:00')
    ]
    expect(weeklyCarKwh(windows)).toBe(3 * 14 + 7)
    expect(weeklyCarKwh([])).toBe(0)
    expect(weeklyCarKwh(null)).toBe(0)
  })
})

describe('summariseCarWindow', () => {
  it('says every day, the hours and the rate', () => {
    expect(summariseCarWindow(win('23:30', '05:30'))).toBe('23:30–05:30 every day · 7 kW (typical)')
  })

  it('names the days, the rate and the cap', () => {
    expect(summariseCarWindow(win('18:00', '22:00', { days: 1 | 4, kw: 3.7, kwh: 20 }))).toBe('Mon, Wed 18:00–22:00 · 3.7 kW, up to 20 kWh')
  })

  it('uses the time format it is given', () => {
    expect(summariseCarWindow(win('23:30', '05:30', { kw: 7 }), (t) => `<${t}>`)).toBe('<23:30>–<05:30> every day · 7 kW')
  })

  it('says weekdays and weekends the way the heating rules do', () => {
    expect(summariseCarWindow(win('23:30', '05:30', { days: 31, kw: 7 }))).toBe('Mon–Fri 23:30–05:30 · 7 kW')
    expect(summariseCarWindow(win('23:30', '05:30', { days: 96, kw: 7 }))).toBe('Sat–Sun 23:30–05:30 · 7 kW')
  })
})

describe('normaliseCarWindows', () => {
  it('drops what is not a readable window and copes with nothing', () => {
    expect(normaliseCarWindows(undefined)).toEqual([])
    expect(normaliseCarWindows('x')).toEqual([])
    expect(normaliseCarWindows([null, 3, win('05:30', '05:30'), win('23:30', '05:30', { days: 0 }), win('23:30', '05:30', { kwh: 0 })])).toEqual([])
  })

  it('puts them in time order and cleans the numbers', () => {
    const result = normaliseCarWindows([
      win('23:30', '05:30', { kw: '', kwh: '20' }),
      win('06:00', '07:00', { kw: 3.7 }),
      win('06:00', '06:30')
    ])
    expect(result.map(w => `${w.start}-${w.end}`)).toEqual(['06:00-06:30', '06:00-07:00', '23:30-05:30'])
    expect(result[2]).toMatchObject({ kw: null, kwh: 20 })
    expect(result[1]).toMatchObject({ kw: 3.7, kwh: null })
  })

  it('gives a window with no id one', () => {
    const [w] = normaliseCarWindows([{ days: 127, start: '23:30', end: '05:30' }])
    expect(typeof w.id).toBe('string')
    expect(w.id.length).toBeGreaterThan(0)
  })
})

describe('carWindowsForSave and hasCarWindows', () => {
  it('saves only the fields the API takes', () => {
    const saved = carWindowsForSave([{ ...win('23:30', '05:30', { kw: 7 }), extra: 'x' }])
    expect(saved).toEqual([{ id: '23:30-05:30', days: 127, start: '23:30', end: '05:30', kw: 7, kwh: null }])
  })

  it('knows whether the settings have any window', () => {
    expect(hasCarWindows(null)).toBe(false)
    expect(hasCarWindows({ carCharger: { chargerCurrentSensorId: 'sensor.x' } })).toBe(false)
    expect(hasCarWindows({ carCharger: { expectedCharging: [] } })).toBe(false)
    expect(hasCarWindows({ carCharger: { expectedCharging: [win('23:30', '05:30')] } })).toBe(true)
  })
})
