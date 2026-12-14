// The 7-day projection (GET battery-plan → `projection`): the NetDaemon app's prediction of what the battery will do
// from now to the end of the seventh day after today. It runs the Auto planner over forecast solar (Open-Meteo, learnt
// from the house's own panels), average use, the prices, Octopus's planned car charging, Axle VPP export events and the
// battery rules, so it shows Auto's behaviour where there is an Auto zone and what the manual rules will do where there
// is not. It does not forecast the car on its own: the car is in it only where Octopus has planned a charge, one is
// running, or the owner has set "Expected car charging" windows (utils/expectedCarCharging.js), and then `carKwh` says how
// much of an hour's use is the car.
//
// Each point is one UTC hour: { at (ISO UTC, the hour's start), socPercent (charge at the END of the hour), solarKwh,
// loadKwh (includes carKwh and boostKwh), carKwh (the owner's expected car charging; 0 or missing when none), boostKwh
// (the owner's planned usage, utils/usageBoosts.js; 0 or missing when none), importKwh, exportKwh,
// clippedKwh, costPence (net of what a VPP event pays; negative is income), action
// (selfUse|charge|hold|export|feedIn, for most of the hour), reason, vpp }. The first hour, already part gone, holds
// only what is left of it.
//
// The shape of a point matches an Auto plan slot of one hour, so the page draws the projection with the same functions
// as the Auto plan (utils/autoPlan.js): `slots` below is the points. What is new here is what the 7 days need: how far
// ahead the page may go, the hour-by-hour cost, and the data for the "Next 7 days" overview.
//
// Like the other battery utils, everything is on the house's wall clock in Europe/London explicitly, never the
// browser's zone.

import { HOUSE_TIME_ZONE, parseInstant, vppBandsForDay, wallClock } from './vppEvents.js'
import { sessionBandsBetween, sessionLabel } from './octoplusSessions.js'
import { localDayWindow } from './batteryDecisions.js'
import { plannedActionLabel, slotBatteryKwh } from './autoPlan.js'
import { PLANNED_USAGE_LABEL, PLANNED_USAGE_WORD } from './boostWord.js'

/** How many days after today the projection reaches. */
export const PROJECTION_DAYS = 7

const HOUR_MS = 3600000

function finiteOrNull(value) {
  if (value == null || value === '') return null
  const n = Number(value)
  return Number.isFinite(n) ? n : null
}

/** 'YYYY-MM-DD' plus (or minus) whole days, on the calendar and so unaffected by the clocks changing. */
export function dateKeyPlus(dateKey, days) {
  const [year, month, day] = String(dateKey).split('-').map(Number)
  const d = new Date(Date.UTC(year, month - 1, day + days))
  return `${d.getUTCFullYear()}-${String(d.getUTCMonth() + 1).padStart(2, '0')}-${String(d.getUTCDate()).padStart(2, '0')}`
}

/** The last local day the page can show a prediction for: today plus 7. */
export function lastProjectionDay(now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  return dateKeyPlus(wallClock(now, timeZone).date, PROJECTION_DAYS)
}

// [{ action, reason }, { action, reason }] for the two halves of an hour's point, or null unless both are known and differ.
function halvesOf(p) {
  if (!p || !p.actionFirstHalf || !p.actionSecondHalf) return null
  const first = { action: String(p.actionFirstHalf), reason: p.reasonFirstHalf ? String(p.reasonFirstHalf) : '' }
  const second = { action: String(p.actionSecondHalf), reason: p.reasonSecondHalf ? String(p.reasonSecondHalf) : '' }
  return first.action === second.action && first.reason === second.reason ? null : [first, second]
}

/**
 * The projection from GET battery-plan, or null when it has none (an older app, or not made yet).
 * @returns {{ generatedAt: Date|null, slots: Array<{ start: Date, end: Date, action, reason, socPercent: number|null,
 *   solarKwh, loadKwh, importKwh, exportKwh, clippedKwh, costPence, vpp: boolean }> } | null} oldest first, energies
 *   and cost as numbers (0 when missing)
 */
export function normaliseProjection(raw) {
  if (!raw || typeof raw !== 'object' || !Array.isArray(raw.projection)) return null
  const slots = raw.projection
    .map(p => {
      const start = p ? parseInstant(p.at) : null
      if (!start) return null
      return {
        start,
        end: new Date(start.getTime() + HOUR_MS),
        action: p.action ? String(p.action) : 'selfUse',
        reason: p.reason ? String(p.reason) : '',
        socPercent: finiteOrNull(p.socPercent),
        // The charge half way through the hour, when the app sent one: lets a line show a charge stopping at :30.
        midSocPercent: finiteOrNull(p.socMidPercent),
        // What the first and the second half of the hour do, when they differ: lets the strip show a charge that stops
        // at :30 as stopping there. Null when the app sent no halves, or both are the same as the hour's.
        halves: halvesOf(p),
        solarKwh: finiteOrNull(p.solarKwh) ?? 0,
        loadKwh: finiteOrNull(p.loadKwh) ?? 0,
        carKwh: Math.max(0, finiteOrNull(p.carKwh) ?? 0),
        boostKwh: Math.max(0, finiteOrNull(p.boostKwh) ?? 0),
        importKwh: finiteOrNull(p.importKwh) ?? 0,
        exportKwh: finiteOrNull(p.exportKwh) ?? 0,
        clippedKwh: finiteOrNull(p.clippedKwh) ?? 0,
        costPence: finiteOrNull(p.costPence) ?? 0,
        vpp: p.vpp === true
      }
    })
    .filter(Boolean)
    .sort((a, b) => a.start - b.start)
  if (slots.length === 0) return null
  return { generatedAt: parseInstant(raw.generatedAt), slots }
}

/**
 * The projection as the page draws it: only what is still to come at `now`, and nothing past the end of the seventh day
 * after today (a stale one, kept open past midnight, would otherwise run on past the days the page offers).
 * @returns the same shape as normaliseProjection, or null when nothing is left
 */
export function projectionToShow(projection, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  if (!projection || !Array.isArray(projection.slots)) return null
  const window = localDayWindow(lastProjectionDay(now, timeZone), timeZone)
  if (!window) return null
  const nowMs = now.getTime()
  const slots = projection.slots.filter(s => s.end.getTime() > nowMs && s.start.getTime() < window.end.getTime())
  return slots.length === 0 ? null : { generatedAt: projection.generatedAt, slots }
}

/**
 * The projection's cost summed per wall-clock hour of one local day, for the hourly cost chart:
 * [{ hour: 0-23, costPence }], in order, only hours with a point still to come. On the night the clocks go back both
 * 01:00 hours are summed into one, as the energy history does.
 */
export function forecastCostByHour(projection, dateKey, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const shown = projectionToShow(projection, now, timeZone)
  if (!shown) return []
  const byHour = new Map()
  for (const slot of shown.slots) {
    const wall = wallClock(slot.start, timeZone)
    if (wall.date !== dateKey) continue
    byHour.set(wall.hour, (byHour.get(wall.hour) || 0) + slot.costPence)
  }
  return [...byHour.entries()]
    .sort((a, b) => a[0] - b[0])
    .map(([hour, costPence]) => ({ hour, costPence: Math.round(costPence * 100) / 100 }))
}

/** The 24 local midnights from `now`'s day on, for the days after it: where the overview draws its separators. */
function dayStarts(now, timeZone) {
  const today = wallClock(now, timeZone).date
  const days = []
  for (let k = 0; k <= PROJECTION_DAYS; k++) {
    const key = dateKeyPlus(today, k)
    const window = localDayWindow(key, timeZone)
    if (window) days.push({ key, startMs: window.start.getTime(), endMs: window.end.getTime() })
  }
  return days
}

const WEEKDAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat']
const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec']

function dayLabel(dateKey) {
  const [year, month, day] = dateKey.split('-').map(Number)
  const weekday = WEEKDAYS[new Date(Date.UTC(year, month - 1, day)).getUTCDay()]
  return `${weekday} ${day}`
}

function longDate(dateKey) {
  const [year, month, day] = dateKey.split('-').map(Number)
  const weekday = WEEKDAYS[new Date(Date.UTC(year, month - 1, day)).getUTCDay()]
  return `${weekday} ${day} ${MONTHS[month - 1]}`
}

/**
 * Everything the "Next 7 days" overview draws, from now to the end of the seventh day after today.
 *
 * @param {object|null} projection - from normaliseProjection
 * @param {Array} vppEvents - normalised VPP events (utils/vppEvents.js)
 * @param {number|null} currentPercent - the battery's charge now, where the predicted line starts
 * @returns {null | {
 *   startMs: number, endMs: number,
 *   battery: Array<{ x: number, y: number, slot: object|null }>,
 *   solar: Array<{ x: number, y: number, slot: object }>,
 *   days: Array<{ key: string, label: string, startMs: number, middayMs: number }>,
 *   bands: Array<{ startMs, endMs, direction, optedOut }>,
 *   maxSolarKwh: number,
 *   carKwh: number  (the owner's expected car charging in the whole projection; 0 when none is included),
 *   boostKwh: number  (the owner's planned usage in the whole projection; 0 when none),
 *   boostBands: Array<{ id, startMs, endMs, kwh, name }>  (the planned usage still to come, to mark on the chart; `name` is '' for none)
 * }}
 *   `battery` starts at now (slot null) and has a point at each hour's end; `solar` has one per hour, at its middle
 *   (carrying its slot too, so the tooltip is the same whichever the pointer is nearest).
 */
export function outlookModel(projection, vppEvents = [], currentPercent = null, now = new Date(), timeZone = HOUSE_TIME_ZONE, boosts = [], sessions = []) {
  const shown = projectionToShow(projection, now, timeZone)
  if (!shown) return null
  const days = dayStarts(now, timeZone)
  if (days.length === 0) return null
  const nowMs = now.getTime()
  const startMs = nowMs
  const endMs = days[days.length - 1].endMs

  const battery = []
  if (Number.isFinite(currentPercent)) battery.push({ x: startMs, y: Math.round(currentPercent * 10) / 10, slot: null })
  const solar = []
  let maxSolarKwh = 0
  let carKwh = 0
  let boostKwh = 0
  for (const slot of shown.slots) {
    carKwh += slot.carKwh ?? 0
    boostKwh += slot.boostKwh ?? 0
    if (slot.socPercent != null) battery.push({ x: slot.end.getTime(), y: slot.socPercent, slot })
    // The first hour is part gone: its middle is the middle of what is left.
    const from = Math.max(slot.start.getTime(), startMs)
    solar.push({ x: (from + slot.end.getTime()) / 2, y: slot.solarKwh, slot })
    maxSolarKwh = Math.max(maxSolarKwh, slot.solarKwh)
  }

  const bands = []
  for (const event of Array.isArray(vppEvents) ? vppEvents : []) {
    if (!event || !(event.start instanceof Date) || !(event.end instanceof Date)) continue
    const from = Math.max(event.start.getTime(), startMs)
    const to = Math.min(event.end.getTime(), endMs)
    if (to > from) bands.push({ startMs: from, endMs: to, direction: event.direction, optedOut: event.optedOut })
  }

  // The planned usage still to come (or under way), where the planner has added its energy.
  const boostBands = []
  for (const boost of Array.isArray(boosts) ? boosts : []) {
    if (!boost || !(boost.start instanceof Date) || !(boost.end instanceof Date)) continue
    const from = Math.max(boost.start.getTime(), startMs)
    const to = Math.min(boost.end.getTime(), endMs)
    if (to > from) boostBands.push({ id: boost.id, startMs: from, endMs: to, kwh: boost.kwh, name: boost.name || '' })
  }

  // Octoplus sessions on the axis, and on each hour that touches one so its tooltip can name it.
  const sessionBands = sessionBandsBetween(sessions, startMs, endMs)
  for (const point of [...battery, ...solar]) {
    if (!point.slot) continue
    const during = sessionBands.filter(b => b.startMs < point.slot.end.getTime() && b.endMs > point.slot.start.getTime())
    if (during.length > 0) point.sessions = during.map(b => b.session)
    // The planned usage over this hour that has a name, for its tooltip (the slot itself holds only the energy)
    const named = [...new Set(boostBands.filter(b => b.name && b.startMs < point.slot.end.getTime() && b.endMs > point.slot.start.getTime()).map(b => b.name))]
    if (named.length > 0) point.plannedUsageNames = named
  }

  return {
    startMs,
    endMs,
    battery,
    solar,
    sessionBands,
    days: days.map(d => ({ key: d.key, label: dayLabel(d.key), startMs: d.startMs, middayMs: (Math.max(d.startMs, startMs) + d.endMs) / 2 })),
    bands,
    maxSolarKwh,
    carKwh: Math.round(carKwh * 100) / 100,
    boostKwh: Math.round(boostKwh * 100) / 100,
    boostBands
  }
}

/**
 * The lines of the overview's tooltip for the hour whose end the battery point is at:
 *   "Thu 3 Dec, 14:00–15:00"
 *   "Predicted battery: 62%"
 *   "Charging" and the planner's reason
 *   "Solar 0.4 kWh · use 0.6 kWh", "Import 1.2 kWh · export 0 kWh", "Net cost £0.12" / "Net income £0.40"
 *   "In a VPP export event"
 * The point at "now" (no slot) just says so.
 */
export function outlookTooltipLines(point, formatTime = t => t, timeZone = HOUSE_TIME_ZONE) {
  if (!point) return []
  if (!point.slot) return ['Now', `Battery: ${Math.round(point.y)}%`]
  const slot = point.slot
  const wall = wallClock(slot.start, timeZone)
  const endWall = wallClock(slot.end, timeZone)
  const time = t => formatTime(t)
  const clock = w => time(`${String(w.hour).padStart(2, '0')}:${String(w.minute).padStart(2, '0')}`)
  const lines = [
    `${longDate(wall.date)}, ${clock(wall)}–${clock(endWall)}`,
    `Predicted battery: ${Math.round(slot.socPercent)}%`,
    plannedActionLabel(slot.action)
  ]
  if (slot.reason) lines.push(slot.reason)
  lines.push(`Solar ${slot.solarKwh.toFixed(1)} kWh · use ${slot.loadKwh.toFixed(1)} kWh`)
  if (slot.carKwh > 0) lines.push(`Includes the car: ${slot.carKwh.toFixed(1)} kWh`)
  if (slot.boostKwh > 0) {
    // The projection's slots carry only the energy, so the names come from the entries the model found over this hour
    const names = point.plannedUsageNames || []
    lines.push(`Includes your ${PLANNED_USAGE_WORD}: ${slot.boostKwh.toFixed(1)} kWh${names.length > 0 ? ` (${names.join(', ')})` : ''}`)
  }
  lines.push(`Import ${slot.importKwh.toFixed(1)} kWh · export ${slot.exportKwh.toFixed(1)} kWh`)
  if (slot.clippedKwh >= 0.05) lines.push(`Solar lost: ${slot.clippedKwh.toFixed(1)} kWh`)
  const pounds = Math.abs(slot.costPence) / 100
  lines.push(slot.costPence < 0 ? `Net income £${pounds.toFixed(2)}` : `Net cost £${pounds.toFixed(2)}`)
  if (slot.vpp) lines.push('In a VPP export event')
  for (const session of point.sessions || []) lines.push(sessionLabel(session, formatTime, timeZone))
  return lines
}

/**
 * The projection added up per local day, for the "Next 7 days" overview's energy and cost bars: today (what is left of
 * it) and each of the 7 days after, in order, with only days that have a point still to come.
 *
 * The energies follow the day chart's meaning of each type (kWh, all positive here; the chart draws house, export and
 * charge below the axis). The projection carries no battery flow of its own, so charge and discharge are the balance
 * of the other four, hour by hour: solar + import − house − export − solar lost. A positive hour is charge, a negative
 * one discharge, and a day adds the hours of each separately (a battery filled at noon and emptied in the evening shows
 * both, not nothing). It is the energy at the house's side of the inverter, so it can differ a little from the battery's
 * own count (the planner takes 5% each way for losses); the house figure includes the planner's 10% margin on use.
 *
 * `costPence` is net, so VPP earnings are already taken off it (negative is income); `vppCostPence` is the part of it
 * earned in the hours inside a VPP event.
 *
 * `houseKwh` is the house without the car or the boosts; `carKwh` is the owner's expected car charging and `boostKwh` their
 * planned usage, both of which the planner counts as part of use, so house + car + boost is the use the projection
 * reckoned with.
 * @returns {Array<{ key: string, label: string, partial: boolean, hours: number, solarKwh, houseKwh, carKwh, boostKwh, importKwh,
 *   exportKwh, chargeKwh, dischargeKwh, lostKwh, costPence, vppCostPence, vppExportKwh }>}
 *   `partial` is true for today, which holds only the hours still to come; energies and cost rounded to 0.01
 */
export function dailyProjectionTotals(projection, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const shown = projectionToShow(projection, now, timeZone)
  if (!shown) return []
  const today = wallClock(now, timeZone).date
  const byDay = new Map()
  for (const slot of shown.slots) {
    const key = wallClock(slot.start, timeZone).date
    let day = byDay.get(key)
    if (!day) {
      day = {
        key, label: key === today ? 'Today' : dayLabel(key), partial: key === today, hours: 0,
        solarKwh: 0, houseKwh: 0, carKwh: 0, boostKwh: 0, importKwh: 0, exportKwh: 0, chargeKwh: 0, dischargeKwh: 0, lostKwh: 0,
        costPence: 0, vppCostPence: 0, vppExportKwh: 0
      }
      byDay.set(key, day)
    }
    const battery = slotBatteryKwh(slot)
    day.hours += 1
    day.solarKwh += slot.solarKwh
    // The car's energy is inside the use; the house is the rest, and the car has a bar of its own.
    const car = Math.min(slot.carKwh ?? 0, slot.loadKwh)
    // Likewise the owner's planned usage: inside the use, shown apart from the house.
    const boost = Math.min(slot.boostKwh ?? 0, slot.loadKwh - car)
    day.houseKwh += slot.loadKwh - car - boost
    day.carKwh += car
    day.boostKwh += boost
    day.importKwh += slot.importKwh
    day.exportKwh += slot.exportKwh
    day.lostKwh += slot.clippedKwh
    if (battery > 0) day.chargeKwh += battery
    else day.dischargeKwh -= battery
    day.costPence += slot.costPence
    if (slot.vpp) {
      day.vppCostPence += slot.costPence
      day.vppExportKwh += slot.exportKwh
    }
  }
  const round = v => Math.round(v * 100) / 100
  return [...byDay.values()]
    .sort((a, b) => a.key.localeCompare(b.key))
    .map(d => ({
      ...d,
      solarKwh: round(d.solarKwh), houseKwh: round(d.houseKwh), carKwh: round(d.carKwh), boostKwh: round(d.boostKwh), importKwh: round(d.importKwh), exportKwh: round(d.exportKwh),
      chargeKwh: round(d.chargeKwh), dischargeKwh: round(d.dischargeKwh), lostKwh: round(d.lostKwh),
      costPence: round(d.costPence), vppCostPence: round(d.vppCostPence), vppExportKwh: round(d.vppExportKwh)
    }))
}

/**
 * The projection's day totals for the days of one calendar month, for the "Daily" charts of that month: the same figures as
 * `dailyProjectionTotals` with the day of the month added, only for days that fall in the month and have a point still to
 * come (today, being what is left of it, and up to today + 7). `year` and `monthIndex` (0-11) are the month being shown.
 * @returns {Array<{ day: number, key: string, partial: boolean, solarKwh, houseKwh, carKwh, boostKwh, importKwh, exportKwh,
 *   chargeKwh, dischargeKwh, lostKwh, costPence }>} in day order
 */
export function forecastDaysOfMonth(projection, year, monthIndex, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const prefix = `${year}-${String(monthIndex + 1).padStart(2, '0')}-`
  return dailyProjectionTotals(projection, now, timeZone)
    .filter(d => d.key.startsWith(prefix))
    .map(d => ({ ...d, day: Number(d.key.slice(prefix.length)) }))
}

/**
 * The lines of a daily bar's tooltip, for energy bars (`mode` 'energy') or cost bars ('cost'): the day and what the bar
 * is of, and the figures. Today says it is what is left.
 */
export function dailyTotalsTooltipLines(day, mode) {
  if (!day) return []
  const [year, month, d] = day.key.split('-').map(Number)
  const weekday = WEEKDAYS[new Date(Date.UTC(year, month - 1, d)).getUTCDay()]
  const lines = [`${weekday} ${d} ${MONTHS[month - 1]}${day.partial ? ' (the rest of today)' : ''}`]
  if (mode === 'cost') {
    const pounds = v => `£${(Math.abs(v) / 100).toFixed(2)}`
    lines.push(day.costPence < 0 ? `Predicted net income: ${pounds(day.costPence)}` : `Predicted net cost: ${pounds(day.costPence)}`)
    if (day.vppCostPence !== 0) {
      lines.push(`In VPP events: ${day.vppCostPence < 0 ? 'net income' : 'net cost'} ${pounds(day.vppCostPence)}`)
    }
    return lines
  }
  lines.push(`Solar ${day.solarKwh.toFixed(1)} kWh · house ${day.houseKwh.toFixed(1)} kWh`)
  if (day.carKwh > 0) lines.push(`Car ${day.carKwh.toFixed(1)} kWh (expected charging)`)
  if (day.boostKwh > 0) lines.push(`${PLANNED_USAGE_LABEL} ${day.boostKwh.toFixed(1)} kWh`)
  lines.push(`Import ${day.importKwh.toFixed(1)} kWh · export ${day.exportKwh.toFixed(1)} kWh`)
  lines.push(`Charge ${day.chargeKwh.toFixed(1)} kWh · discharge ${day.dischargeKwh.toFixed(1)} kWh`)
  if (day.lostKwh >= 0.05) lines.push(`Solar lost: ${day.lostKwh.toFixed(1)} kWh`)
  return lines
}

/**
 * The week at a glance for the landing page: one cell per day (today, being what is left of it, and the 7 days after)
 * with a sky icon, the predicted solar, the predicted net cost and whether a VPP event falls on it.
 *
 * The icon is how sunny the day is compared with the week's best, since what counts as sunny depends on the season:
 * 'sun' from two thirds of the best day, 'partly' from a third, else 'cloud'; with under 0.5 kWh of solar all week
 * every day is 'cloud'. Today, being part gone, is judged on what is left of it, so it may read dimmer than it was.
 *
 * @param {Array} days - from dailyProjectionTotals
 * @param {Array} vppEvents - normalised VPP events (utils/vppEvents.js)
 * @returns {Array<{ key, label, partial, icon: 'sun'|'partly'|'cloud', solarKwh, costPence, vpp: boolean }>}
 */
export function weekStrip(days, vppEvents = [], timeZone = HOUSE_TIME_ZONE) {
  if (!Array.isArray(days) || days.length === 0) return []
  const best = Math.max(...days.map(d => d.solarKwh))
  const icon = kwh => {
    if (best < 0.5) return 'cloud'
    const ratio = kwh / best
    return ratio >= 2 / 3 ? 'sun' : ratio >= 1 / 3 ? 'partly' : 'cloud'
  }
  return days.map(d => ({
    key: d.key,
    label: d.label,
    partial: d.partial,
    icon: icon(d.solarKwh),
    solarKwh: d.solarKwh,
    costPence: d.costPence,
    vpp: vppBandsForDay(vppEvents, d.key, timeZone).some(b => !b.optedOut)
  }))
}
