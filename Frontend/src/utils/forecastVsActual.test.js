import { describe, expect, it } from 'vitest'
import {
  CAVEATS,
  compareForecast,
  costLabel,
  normaliseSnapshot,
  percentDifference,
  predictedHours,
  recapBars,
  varianceLabel,
  wallHoursInDay
} from './forecastVsActual.js'

const HOUR = 3600000
const iso = ms => new Date(ms).toISOString().replace('.000Z', '.0000000Z')

// A raw snapshot point as the API sends it
const point = (atMs, extra = {}) => ({
  at: iso(atMs), socPercent: 50, solarKwh: 0, loadKwh: 0, importKwh: 0, exportKwh: 0, clippedKwh: 0, costPence: 0,
  action: 'selfUse', reason: '', vpp: false, ...extra
})

// `count` hourly points from `fromMs`, each made by `make(i, wallHourGuess)`
const run = (fromMs, count, make = () => ({})) => Array.from({ length: count }, (_, i) => point(fromMs + i * HOUR, make(i)))

const snapshotOf = (points, madeAt, date = '2026-12-03') => normaliseSnapshot({ date, madeAt, points })

// A real hourly history point as the API sends it
const real = (hour, extra = {}) => ({
  hour, solarKwh: 0, houseKwh: 0, gridKwh: 0, batteryKwh: 0, importCostPence: 0, exportCostPence: 0, vppEarningsPence: 0, ...extra
})

// Thu 3 Dec 2026 is a GMT day: wall hour = UTC hour. Its prediction was made at 22:05 the evening before.
const DEC3 = Date.parse('2026-12-03T00:00:00Z')
const MADE = '2026-12-02T22:05:00.0000000Z'

// The worked example: solar predicted 1.0 kWh for six midday hours (actual 0.7), house 0.5 (actual 0.6) every hour,
// 1 kWh imported for the five cheap night hours at 10p (actual 11p).
const dayPrediction = () => snapshotOf(run(DEC3, 24, h => ({
  solarKwh: h >= 9 && h <= 14 ? 1 : 0,
  loadKwh: 0.5,
  importKwh: h <= 4 ? 1 : 0,
  costPence: h <= 4 ? 10 : 0
})), MADE)

const dayActual = () => Array.from({ length: 24 }, (_, h) => real(h, {
  solarKwh: h >= 9 && h <= 14 ? 0.7 : 0,
  houseKwh: 0.6,
  gridKwh: h <= 4 ? 1 : 0,
  importCostPence: h <= 4 ? 11 : 0
}))

describe('normaliseSnapshot', () => {
  it('reads the hours and when the prediction was made', () => {
    const snapshot = snapshotOf(run(DEC3, 3, i => ({ solarKwh: i })), MADE)

    expect(snapshot.date).toBe('2026-12-03')
    expect(snapshot.madeAt.toISOString()).toBe('2026-12-02T22:05:00.000Z')
    expect(snapshot.slots.map(s => s.solarKwh)).toEqual([0, 1, 2])
  })

  it('drops an hour that began before the prediction was made', () => {
    const snapshot = snapshotOf(run(Date.parse('2026-12-02T22:00:00Z'), 5), MADE)

    expect(snapshot.slots).toHaveLength(4)
    expect(snapshot.slots[0].start.toISOString()).toBe('2026-12-02T23:00:00.000Z')
  })

  it('keeps an hour that began exactly when it was made', () => {
    const snapshot = snapshotOf(run(Date.parse('2026-12-02T22:00:00Z'), 2), '2026-12-02T22:00:00Z')

    expect(snapshot.slots).toHaveLength(2)
  })

  it('is null for nothing, or nothing readable', () => {
    expect(normaliseSnapshot(null)).toBeNull()
    expect(normaliseSnapshot({ date: '2026-12-03', madeAt: MADE, points: [] })).toBeNull()
    expect(normaliseSnapshot({ date: '2026-12-03', madeAt: MADE, points: [{ at: 'x' }] })).toBeNull()
    expect(normaliseSnapshot({ date: '2026-12-03' })).toBeNull()
  })
})

describe('recapBars', () => {
  it('gives the dashed bars for the whole day, though the day is long past', () => {
    const bars = recapBars(dayPrediction(), '2026-12-03')

    expect(bars.energy).toHaveLength(24)
    expect(bars.energy[10]).toEqual({ hour: 10, solarKwh: 1, loadKwh: 0.5 })
    expect(bars.cost).toHaveLength(24)
    expect(bars.cost[0]).toEqual({ hour: 0, costPence: 10 })
  })

  it('puts a British Summer Time day on its wall clock: the first hour is 23:00 UTC the evening before', () => {
    const summerStart = Date.parse('2026-07-10T23:00:00Z') // 00:00 on Sat 11 July in London
    const snapshot = snapshotOf(run(summerStart, 24, h => ({ costPence: h })), '2026-07-10T20:00:00Z', '2026-07-11')

    const bars = recapBars(snapshot, '2026-07-11')

    expect(bars.cost.map(c => c.hour)).toEqual(Array.from({ length: 24 }, (_, h) => h))
    expect(bars.cost[0].costPence).toBe(0)
    expect(bars.cost[23].costPence).toBe(23)
  })

  it('has nothing without a snapshot', () => {
    expect(recapBars(null, '2026-12-03')).toEqual({ energy: [], cost: [] })
  })
})

describe('wall hours and the clocks changing', () => {
  it('counts the hours a day has', () => {
    expect(wallHoursInDay('2026-12-03')).toBe(24)
    expect(wallHoursInDay('2027-03-28')).toBe(23) // the clocks go forward: no 01:00
    expect(wallHoursInDay('2026-10-25')).toBe(24) // the clocks go back: 25 hours, but 01:00 twice
  })

  it('sums the two 01:00 hours of the night the clocks go back into one wall hour', () => {
    // 25 Oct 2026 starts at 23:00 UTC on the 24th; 01:00 BST is 00:00 UTC and 01:00 GMT is 01:00 UTC.
    const start = Date.parse('2026-10-24T23:00:00Z')
    const snapshot = snapshotOf(run(start, 25, () => ({ loadKwh: 1, costPence: 2 })), '2026-10-24T20:00:00Z', '2026-10-25')

    const hours = predictedHours(snapshot, '2026-10-25')

    expect(hours).toHaveLength(24)
    expect(hours.map(h => h.hour)).toEqual(Array.from({ length: 24 }, (_, h) => h))
    expect(hours.find(h => h.hour === 1)).toMatchObject({ houseKwh: 2, costPence: 4 })
    expect(hours.find(h => h.hour === 2)).toMatchObject({ houseKwh: 1, costPence: 2 })
  })

  it('has no 01:00 on the night the clocks go forward', () => {
    const start = Date.parse('2027-03-28T00:00:00Z')
    const snapshot = snapshotOf(run(start, 23), '2027-03-27T22:00:00Z', '2027-03-28')

    const hours = predictedHours(snapshot, '2027-03-28')

    expect(hours).toHaveLength(23)
    expect(hours.some(h => h.hour === 1)).toBe(false)
    expect(hours[hours.length - 1].hour).toBe(23)
  })

  it('compares the whole of a 23-hour day as a whole day', () => {
    const start = Date.parse('2027-03-28T00:00:00Z')
    const snapshot = snapshotOf(run(start, 23, () => ({ loadKwh: 1 })), '2027-03-27T22:00:00Z', '2027-03-28')
    const history = [...Array(24).keys()].filter(h => h !== 1).map(h => real(h, { houseKwh: 1 }))

    const result = compareForecast(snapshot, history, '2027-03-28')

    expect(result.comparedHours).toBe(23)
    expect(result.partial).toBe(false)
    expect(result.notes).toEqual([])
  })
})

describe('compareForecast', () => {
  it('says what was predicted and what happened, with the solar variance', () => {
    const result = compareForecast(dayPrediction(), dayActual(), '2026-12-03')

    expect(result.status).toBe('ok')
    expect(result.headline).toBe('Predicted £0.50, actual £0.55; solar was 30% under forecast')
    expect(result.comparedHours).toBe(24)
    expect(result.partial).toBe(false)
    expect(result.predicted).toEqual({ solarKwh: 6, houseKwh: 12, importKwh: 5, exportKwh: 0, costPence: 50 })
    expect(result.actual).toEqual({ solarKwh: 4.2, houseKwh: 14.4, importKwh: 5, exportKwh: 0, costPence: 55 })
  })

  it('lists each figure with the prediction, the actual and the difference', () => {
    const rows = Object.fromEntries(compareForecast(dayPrediction(), dayActual(), '2026-12-03').rows.map(r => [r.key, r]))

    expect(rows.cost).toMatchObject({ predicted: '£0.50', actual: '£0.55', difference: '£0.05 more than predicted' })
    expect(rows.solar).toMatchObject({ predicted: '6.0 kWh', actual: '4.2 kWh', difference: '−30%' })
    expect(rows.use).toMatchObject({ predicted: '12.0 kWh', actual: '14.4 kWh', difference: '+20%' })
    expect(rows.import).toMatchObject({ predicted: '5.0 kWh', actual: '5.0 kWh', difference: 'close' })
  })

  it('compares only the hours both sides have, and says so, from the first of them', () => {
    // Made at 14:00 on the day itself (an app restart): 14:00 to 23:00 predicted; the day's real hours all there.
    const snapshot = snapshotOf(run(DEC3 + 14 * HOUR, 10, () => ({ loadKwh: 0.5 })), '2026-12-03T14:00:00Z')

    const result = compareForecast(snapshot, dayActual(), '2026-12-03')

    expect(result.comparedHours).toBe(10)
    expect(result.firstHour).toBe(14)
    expect(result.lastHour).toBe(23)
    expect(result.partial).toBe(true)
    expect(result.notes[0]).toContain('10 hours, 14:00 to midnight')
    expect(result.predicted.houseKwh).toBe(5)
    expect(result.actual.houseKwh).toBe(6)
  })

  it('leaves out hours that were not recorded, rather than counting them as zero', () => {
    const history = dayActual().filter(h => h.hour < 12)

    const result = compareForecast(dayPrediction(), history, '2026-12-03')

    expect(result.comparedHours).toBe(12)
    expect(result.partial).toBe(true)
    expect(result.predicted.houseKwh).toBe(6)
    expect(result.predicted.solarKwh).toBe(3)
  })

  it('nets the grid within each hour on both sides, so a hour that imports and exports is one figure', () => {
    // Predicted: import 2 and export 1.5 in the same hour (net import 0.5). Actual: net import 0.5, as the history records it.
    const snapshot = snapshotOf(run(DEC3, 1, () => ({ importKwh: 2, exportKwh: 1.5 })), MADE)

    const result = compareForecast(snapshot, [real(0, { gridKwh: 0.5 })], '2026-12-03')

    expect(result.predicted).toMatchObject({ importKwh: 0.5, exportKwh: 0 })
    expect(result.actual).toMatchObject({ importKwh: 0.5, exportKwh: 0 })
    expect(result.rows.find(r => r.key === 'import').difference).toBe('close')
  })

  it('counts a net export hour as export and never as negative import', () => {
    const snapshot = snapshotOf(run(DEC3, 2, h => (h === 0 ? { importKwh: 1 } : { exportKwh: 3 })), MADE)

    const result = compareForecast(snapshot, [real(0, { gridKwh: 1 }), real(1, { gridKwh: -2 })], '2026-12-03')

    expect(result.predicted).toMatchObject({ importKwh: 1, exportKwh: 3 })
    expect(result.actual).toMatchObject({ importKwh: 1, exportKwh: 2 })
  })

  it('shows the money difference, not a percentage, when a cost turns into income', () => {
    const snapshot = snapshotOf(run(DEC3, 1, () => ({ costPence: 30 })), MADE)

    const result = compareForecast(snapshot, [real(0, { importCostPence: 0, exportCostPence: 20 })], '2026-12-03')

    expect(result.headline).toContain('Predicted £0.30, actual £0.20 income')
    expect(result.rows[0].difference).toBe('£0.50 less than predicted')
    expect(result.rows[0].percent).toBeNull()
  })

  it('takes the VPP earnings off the real cost, as the prediction is already net of them', () => {
    const snapshot = snapshotOf(run(DEC3, 1, () => ({ costPence: -100, exportKwh: 1, vpp: true })), MADE)

    const result = compareForecast(snapshot, [real(0, { gridKwh: -1, exportCostPence: 15, vppEarningsPence: 100 })], '2026-12-03')

    expect(result.actual.costPence).toBe(-115)
    expect(result.headline).toContain('Predicted £1.00 income, actual £1.15 income')
  })

  it('gives no percentage for a prediction too small to judge, and falls back to house use for the sentence', () => {
    // December: 0.1 kWh of solar predicted, 0.3 real. House use 4.0 predicted, 3.0 real.
    const snapshot = snapshotOf(run(DEC3, 2, () => ({ solarKwh: 0.05, loadKwh: 2 })), MADE)

    const result = compareForecast(snapshot, [real(0, { solarKwh: 0.15, houseKwh: 1.5 }), real(1, { solarKwh: 0.15, houseKwh: 1.5 })], '2026-12-03')

    expect(result.rows.find(r => r.key === 'solar').difference).toBe('')
    expect(result.headline).toBe('Predicted £0.00, actual £0.00; house use was 25% under forecast')
  })

  it('says close to forecast within five per cent', () => {
    const snapshot = snapshotOf(run(DEC3, 1, () => ({ solarKwh: 4 })), MADE)

    const result = compareForecast(snapshot, [real(0, { solarKwh: 4.1 })], '2026-12-03')

    expect(result.headline).toContain('solar was close to forecast')
  })

  it('says plainly when no prediction was kept', () => {
    const result = compareForecast(null, dayActual(), '2026-12-03')

    expect(result.status).toBe('none')
    expect(result.message).toContain('No prediction was kept for this day')
    expect(result.rows).toEqual([])
  })

  it('says so when the snapshot is for another day', () => {
    const result = compareForecast(dayPrediction(), dayActual(), '2026-12-04')

    expect(result.status).toBe('none')
  })

  it('says so when the day has no recorded energy', () => {
    const result = compareForecast(dayPrediction(), [], '2026-12-03')

    expect(result.status).toBe('noActual')
    expect(result.message).toContain('no recorded energy')
  })

  it('ignores history points it cannot place', () => {
    const history = [{ solarKwh: 5 }, null, { hour: 'x' }, ...dayActual()]

    expect(compareForecast(dayPrediction(), history, '2026-12-03').comparedHours).toBe(24)
  })
})

describe('labels', () => {
  it('writes money, with income marked', () => {
    expect(costLabel(55)).toBe('£0.55')
    expect(costLabel(-250)).toBe('£2.50 income')
    expect(costLabel(0)).toBe('£0.00')
  })

  it('works out the percentage of the prediction, and gives none for a tiny one', () => {
    expect(percentDifference(10, 7)).toBe(-30)
    expect(percentDifference(10, 12.5)).toBe(25)
    expect(percentDifference(0.4, 1)).toBeNull()
    expect(percentDifference(0, 3)).toBeNull()
  })

  it('words the variance', () => {
    expect(varianceLabel(-30)).toBe('30% under forecast')
    expect(varianceLabel(12)).toBe('12% over forecast')
    expect(varianceLabel(4)).toBe('close to forecast')
    expect(varianceLabel(null)).toBeNull()
  })

  it('has caveats about the car and the safety margin', () => {
    expect(CAVEATS.join(' ')).toContain('car')
    expect(CAVEATS.join(' ')).toContain('safety margin')
  })
})
