// "Forecast vs actual" for a PAST day on the battery page: the prediction the NetDaemon app kept for the day (GET
// battery-forecast-snapshots) set against what really happened (the day's hourly energy history).
//
// A snapshot is the 7-day projection's hourly points for one local day, as made at `madeAt` (normally 22:00 the evening
// before, so a true day-ahead prediction; one made late, after an app restart, holds fewer hours). It is the same shape
// as the live projection (utils/projection.js), so the page draws it with the same functions: `forecastEnergyByHour` and
// `forecastCostByHour` give the dashed bars when asked "as of madeAt".
//
// Everything is on the house's wall clock in Europe/London, never the browser's zone, and a wall-clock hour is the unit
// the energy history uses: on the night the clocks go back the two 01:00 hours are one wall hour (summed), on the night
// they go forward there is no 01:00.
//
// Like for like, the comparison only ever sums wall hours present on BOTH sides, so a snapshot made late in the day, or
// a day whose real history has gaps, is judged on the hours both cover. Three things in the prediction differ from the
// real figures by design, and the summary says so instead of adjusting for them (see CAVEATS): it leaves the car out,
// it plans house use with a safety margin on top of the average (×1.1 until forecast tuning, see utils/forecastTuning.js), and it is the planner's reckoning at the house's side of the inverter.

import { HOUSE_TIME_ZONE, wallClock, netCostPence } from './vppEvents.js'
import { localDayWindow } from './batteryDecisions.js'
import { forecastCostByHour, normaliseProjection } from './projection.js'
import { forecastEnergyByHour } from './autoPlan.js'

export { forecastCostByHour, forecastEnergyByHour }

/** Shown with the summary: where the prediction and the real figures differ for reasons that are not forecast error. */
export const CAVEATS = [
  'The prediction leaves out the car, so real use, import and cost include any car charging.',
  'The prediction plans house use with a safety margin on top of the average, as the battery controller does (the factors it plans with are below).'
]

const HOUR_MS = 3600000

// A prediction (or a real figure) smaller than this many kWh is too small to give a percentage of.
const MIN_KWH_FOR_PERCENT = 0.5

// Within this many per cent counts as "close to the forecast".
const CLOSE_PERCENT = 5

/**
 * A snapshot from GET battery-forecast-snapshots, or null when it has no readable hours. Points before `madeAt` are
 * dropped (the hour that was already part gone then holds only what was left of it, which is not comparable with a whole
 * real hour); the Functions app stores the points that way already, so this only guards an odd one.
 * @returns {{ date: string, madeAt: Date|null, generatedAt: Date|null, slots: Array } | null}
 */
export function normaliseSnapshot(raw) {
  if (!raw || typeof raw !== 'object' || !Array.isArray(raw.points)) return null
  const projection = normaliseProjection({ generatedAt: raw.madeAt, projection: raw.points })
  if (!projection) return null
  const madeAt = projection.generatedAt
  const slots = madeAt ? projection.slots.filter(s => s.start.getTime() >= madeAt.getTime()) : projection.slots
  if (slots.length === 0) return null
  return { date: typeof raw.date === 'string' ? raw.date : '', madeAt, generatedAt: madeAt, slots }
}

/**
 * What the dashed prediction bars on the hourly charts need for one day, as the live forecast does:
 * `energy` = [{ hour, solarKwh, loadKwh }] and `cost` = [{ hour, costPence }], wall hours in order. The snapshot is read
 * "as of" the moment it was made, so every one of its hours counts.
 */
export function recapBars(snapshot, dateKey, timeZone = HOUSE_TIME_ZONE) {
  if (!snapshot || !snapshot.madeAt) return { energy: [], cost: [] }
  // Only solar and use: the recap compares them with the real hours, whose grid and battery flows are netted per hour
  // and do not match the planner's per-slot ones (the summary beneath compares those, netted: predictedHours).
  return {
    energy: forecastEnergyByHour(snapshot, dateKey, snapshot.madeAt, timeZone)
      .map(({ hour, solarKwh, loadKwh }) => ({ hour, solarKwh, loadKwh })),
    cost: forecastCostByHour(snapshot, dateKey, snapshot.madeAt, timeZone)
  }
}

/**
 * The snapshot's hours on one local day, summed per wall-clock hour: [{ hour, solarKwh, houseKwh, netGridKwh, costPence }]
 * in order. Import and export are netted within each hour (import − export, positive is import), the way the real hourly
 * history records the grid, so the two sides mean the same.
 */
export function predictedHours(snapshot, dateKey, timeZone = HOUSE_TIME_ZONE) {
  if (!snapshot || !Array.isArray(snapshot.slots)) return []
  const byHour = new Map()
  for (const slot of snapshot.slots) {
    const wall = wallClock(slot.start, timeZone)
    if (wall.date !== dateKey) continue
    const bucket = byHour.get(wall.hour) || { hour: wall.hour, solarKwh: 0, houseKwh: 0, netGridKwh: 0, costPence: 0 }
    bucket.solarKwh += slot.solarKwh
    bucket.houseKwh += slot.loadKwh
    bucket.netGridKwh += slot.importKwh - slot.exportKwh
    bucket.costPence += slot.costPence
    byHour.set(wall.hour, bucket)
  }
  return [...byHour.values()].sort((a, b) => a.hour - b.hour)
}

/** The number of different wall-clock hours the local day has: 24, or 23 / 24 the days the clocks change. */
export function wallHoursInDay(dateKey, timeZone = HOUSE_TIME_ZONE) {
  const window = localDayWindow(dateKey, timeZone)
  if (!window) return 24
  const hours = new Set()
  for (let ms = window.start.getTime(); ms < window.end.getTime(); ms += HOUR_MS) {
    hours.add(wallClock(new Date(ms), timeZone).hour)
  }
  return hours.size
}

function numberOrZero(value) {
  const n = Number(value)
  return Number.isFinite(n) ? n : 0
}

const round = (value, places = 2) => {
  const f = 10 ** places
  return Math.round(value * f) / f
}

// Add up the hours (positive grid is import, negative export; each hour is netted, never mixed with its neighbours).
function totals(hours) {
  const sum = { solarKwh: 0, houseKwh: 0, importKwh: 0, exportKwh: 0, costPence: 0 }
  for (const h of hours) {
    sum.solarKwh += h.solarKwh
    sum.houseKwh += h.houseKwh
    if (h.netGridKwh > 0) sum.importKwh += h.netGridKwh
    else sum.exportKwh -= h.netGridKwh
    sum.costPence += h.costPence
  }
  return {
    solarKwh: round(sum.solarKwh), houseKwh: round(sum.houseKwh), importKwh: round(sum.importKwh),
    exportKwh: round(sum.exportKwh), costPence: round(sum.costPence)
  }
}

// The real hourly history as the same per-hour figures. A wall hour with several points (a repeated hour) is summed.
function actualHours(energyHistory) {
  const byHour = new Map()
  for (const p of Array.isArray(energyHistory) ? energyHistory : []) {
    if (!p || !Number.isInteger(p.hour)) continue
    const bucket = byHour.get(p.hour) || { hour: p.hour, solarKwh: 0, houseKwh: 0, netGridKwh: 0, costPence: 0 }
    bucket.solarKwh += numberOrZero(p.solarKwh)
    bucket.houseKwh += numberOrZero(p.houseKwh)
    bucket.netGridKwh += numberOrZero(p.gridKwh)
    bucket.costPence += netCostPence(p)
    byHour.set(p.hour, bucket)
  }
  return [...byHour.values()].sort((a, b) => a.hour - b.hour)
}

/**
 * The actual figure's difference from the predicted one as a percentage of the predicted, rounded to a whole number,
 * or null when the prediction is too small to give a percentage of (December solar can be 0.1 kWh).
 */
export function percentDifference(predicted, actual) {
  if (!(Math.abs(predicted) >= MIN_KWH_FOR_PERCENT) || !Number.isFinite(actual)) return null
  return Math.round(((actual - predicted) / Math.abs(predicted)) * 100)
}

const pounds = pence => `£${(Math.abs(pence) / 100).toFixed(2)}`

/** "£0.40" for a cost, "£0.40 income" for money earned (a negative cost). */
export function costLabel(pence) {
  return pence < 0 ? `${pounds(pence)} income` : pounds(pence)
}

/** "30% under forecast", "12% over forecast", or "close to forecast" within 5%; null when there is no percentage. */
export function varianceLabel(percent) {
  if (percent == null) return null
  if (Math.abs(percent) < CLOSE_PERCENT) return 'close to forecast'
  return `${Math.abs(percent)}% ${percent < 0 ? 'under' : 'over'} forecast`
}

// The cost line: "£0.15 more than predicted". A percentage would mislead when a cost becomes income, so it is money.
function costDifferenceLabel(predictedPence, actualPence) {
  const diff = actualPence - predictedPence
  if (Math.abs(diff) < 1) return 'about as predicted'
  return `${pounds(diff)} ${diff > 0 ? 'more' : 'less'} than predicted`
}

function kwhRow(key, label, predicted, actual) {
  const percent = percentDifference(predicted, actual)
  return {
    key,
    label,
    predicted: `${predicted.toFixed(1)} kWh`,
    actual: `${actual.toFixed(1)} kWh`,
    difference: percent == null ? '' : (Math.abs(percent) < CLOSE_PERCENT ? 'close' : `${percent > 0 ? '+' : '−'}${Math.abs(percent)}%`),
    percent
  }
}

const clock = hour => `${String(hour).padStart(2, '0')}:00`

/**
 * Everything the recap shows for one past day.
 *
 * @param {object|null} snapshot - from normaliseSnapshot, or null when none was kept for the day
 * @param {Array} energyHistory - the day's real hourly points ({ hour, solarKwh, houseKwh, gridKwh, importCostPence,
 *   exportCostPence, vppEarningsPence })
 * @param {string} dateKey - 'YYYY-MM-DD' in the house's zone
 * @returns {{ status: 'none'|'noActual'|'ok', message?: string, madeAt: Date|null, comparedHours: number,
 *   firstHour: number|null, lastHour: number|null, partial: boolean, predicted: object, actual: object,
 *   rows: Array<{ key, label, predicted, actual, difference, percent }>, headline: string, notes: string[] }}
 *   `partial` when fewer wall hours were compared than the day has; the rows hold display text
 */
export function compareForecast(snapshot, energyHistory, dateKey, timeZone = HOUSE_TIME_ZONE) {
  const base = { madeAt: null, comparedHours: 0, firstHour: null, lastHour: null, partial: false, predicted: null, actual: null, rows: [], headline: '', notes: [] }
  const predicted = predictedHours(snapshot, dateKey, timeZone)
  if (predicted.length === 0) {
    return { ...base, status: 'none', message: 'No prediction was kept for this day, so there is nothing to compare. Predictions are kept from the evening before each day.' }
  }
  base.madeAt = snapshot.madeAt

  const actualByHour = new Map(actualHours(energyHistory).map(h => [h.hour, h]))
  const both = predicted.filter(h => actualByHour.has(h.hour))
  if (both.length === 0) {
    return { ...base, status: 'noActual', message: 'There is no recorded energy for the hours that were predicted, so there is nothing to compare.' }
  }

  const predictedTotals = totals(both)
  const actualTotals = totals(both.map(h => actualByHour.get(h.hour)))
  const firstHour = both[0].hour
  const lastHour = both[both.length - 1].hour
  const partial = both.length < wallHoursInDay(dateKey, timeZone)

  const rows = [
    {
      key: 'cost',
      label: 'Net cost',
      predicted: costLabel(predictedTotals.costPence),
      actual: costLabel(actualTotals.costPence),
      difference: costDifferenceLabel(predictedTotals.costPence, actualTotals.costPence),
      percent: null
    },
    kwhRow('solar', 'Solar', predictedTotals.solarKwh, actualTotals.solarKwh),
    kwhRow('use', 'House use', predictedTotals.houseKwh, actualTotals.houseKwh),
    kwhRow('import', 'Import', predictedTotals.importKwh, actualTotals.importKwh),
    kwhRow('export', 'Export', predictedTotals.exportKwh, actualTotals.exportKwh)
  ]

  // "Predicted £0.40, actual £0.55; solar was 30% under forecast". Solar is the forecast that can be judged; where it is
  // too small to give a percentage (a dark winter day), house use stands in.
  let headline = `Predicted ${costLabel(predictedTotals.costPence)}, actual ${costLabel(actualTotals.costPence)}`
  const solar = varianceLabel(rows[1].percent)
  const use = varianceLabel(rows[2].percent)
  if (solar) headline += `; solar was ${solar}`
  else if (use) headline += `; house use was ${use}`

  const notes = []
  if (partial) {
    notes.push(`Compared over ${both.length} ${both.length === 1 ? 'hour' : 'hours'}, ${clock(firstHour)} to ${lastHour === 23 ? 'midnight' : clock(lastHour + 1)}: the prediction was made part-way through the day, or some hours were not recorded.`)
  }

  return { ...base, status: 'ok', comparedHours: both.length, firstHour, lastHour, partial, predicted: predictedTotals, actual: actualTotals, rows, headline, notes }
}
