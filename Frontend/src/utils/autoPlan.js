// The NetDaemon app's plan for the battery inside Auto zones (GET battery-plan → `slots`), for the battery page:
// the dashed "Planned battery %" line, the planned part of the "what the battery did" strip, and the forecast solar
// and house use on the hourly energy chart.
//
// Each slot is up to half an hour (the first, from "now", may be shorter), every half hour from now to the end of
// tomorrow: { at (ISO UTC), hours, action: selfUse|charge|hold|export, socPercent (planned charge at the END of the
// slot), solarKwh, loadKwh, importKwh, exportKwh, clippedKwh, reason }. Empty when there is no Auto zone.
//
// Like utils/batteryDecisions.js, instants are put on a day's minutes (0-1440) on the house's wall clock in
// Europe/London explicitly, never the browser's zone. Only what is still to come is drawn: slots that have ended are
// dropped, and the strip is cut at `now`, so the history (which runs up to now) always wins.

import { HOUSE_TIME_ZONE, parseInstant, wallClock } from './vppEvents.js'
import { localDayWindow, segmentAtMinute, timeOnDay } from './batteryDecisions.js'

export const PLAN_ACTIONS = ['selfUse', 'charge', 'hold', 'export', 'feedIn']

const ACTION_LABELS = {
  selfUse: 'Self-use',
  charge: 'Charging',
  hold: 'Holding (battery stopped)',
  export: 'Exporting',
  feedIn: 'Solar to the grid first'
}

/** "Charging", "Exporting", "Holding (battery stopped)", "Self-use"; an unknown action is shown as sent. */
export function plannedActionLabel(action) {
  return ACTION_LABELS[action] || (action ? String(action) : 'Unknown')
}

function finiteOrNull(value) {
  if (value == null || value === '') return null
  const n = Number(value)
  return Number.isFinite(n) ? n : null
}

/**
 * Normalise the plan's slots, oldest first, dropping any whose start or length cannot be read.
 * @returns {Array<{ start: Date, end: Date, action, socPercent: number|null, solarKwh, loadKwh, importKwh, exportKwh,
 *   clippedKwh, reason: string }>} energies as numbers (0 when missing)
 */
export function normaliseAutoPlanSlots(rawSlots) {
  if (!Array.isArray(rawSlots)) return []
  return rawSlots
    .map(raw => {
      if (!raw) return null
      const start = parseInstant(raw.at)
      const hours = finiteOrNull(raw.hours)
      if (!start || hours == null || hours <= 0) return null
      return {
        start,
        end: new Date(start.getTime() + hours * 3600000),
        action: raw.action ? String(raw.action) : 'selfUse',
        socPercent: finiteOrNull(raw.socPercent),
        solarKwh: finiteOrNull(raw.solarKwh) ?? 0,
        loadKwh: finiteOrNull(raw.loadKwh) ?? 0,
        importKwh: finiteOrNull(raw.importKwh) ?? 0,
        exportKwh: finiteOrNull(raw.exportKwh) ?? 0,
        clippedKwh: finiteOrNull(raw.clippedKwh) ?? 0,
        reason: raw.reason ? String(raw.reason) : ''
      }
    })
    .filter(Boolean)
    .sort((a, b) => a.start - b.start)
}

/**
 * The Auto plan from GET battery-plan, or null when it has no readable slots (no Auto zone, or an older app).
 * Read separately from normaliseBatteryPlan (the VPP reserve lines), so either can be there without the other.
 * @returns {{ generatedAt: Date|null, slots: Array } | null}
 */
export function normaliseAutoPlan(raw) {
  if (!raw || typeof raw !== 'object') return null
  const slots = normaliseAutoPlanSlots(raw.slots)
  if (slots.length === 0) return null
  return { generatedAt: parseInstant(raw.generatedAt), slots }
}

function slotsOf(planOrSlots) {
  if (Array.isArray(planOrSlots)) return planOrSlots
  return planOrSlots && Array.isArray(planOrSlots.slots) ? planOrSlots.slots : []
}

// The slots still to come: those that have not ended by `now`.
function upcoming(planOrSlots, now) {
  const nowMs = now instanceof Date ? now.getTime() : -Infinity
  return slotsOf(planOrSlots).filter(s => s && s.start instanceof Date && s.end instanceof Date && s.end.getTime() > nowMs)
}

/**
 * Consecutive slots with the same action and reason as one stretch. Slots must touch (within a second) to merge.
 * @returns {Array<{ start: Date, end: Date, action, reason }>}
 */
export function mergePlannedSlots(slots) {
  const merged = []
  for (const slot of slots) {
    const last = merged[merged.length - 1]
    if (last && last.action === slot.action && last.reason === slot.reason
      && Math.abs(slot.start.getTime() - last.end.getTime()) <= 1000) {
      last.end = slot.end
    } else {
      merged.push({ start: slot.start, end: slot.end, action: slot.action, reason: slot.reason })
    }
  }
  return merged
}

// Minutes of the given day for an instant: 0 before the day, 1440 after it.
function minutesOfDay(instant, dateKey, timeZone) {
  const wall = wallClock(instant, timeZone)
  if (wall.date < dateKey) return 0
  if (wall.date > dateKey) return 1440
  return wall.minutes
}

/**
 * The planned stretches on one local day, as minutes of that day, for the strip under the Battery % plot. Slots are
 * merged first (so a stretch's tooltip gives its whole length, past midnight included), then cut to the day and to
 * `now`. On the night the clocks go back a stretch inside the repeated hour gets its real length from its start, as
 * decisionSegmentsForDay does.
 *
 * @param {object|Array} plan - from normaliseAutoPlan, or its slots
 * @param {string} dateKey - 'YYYY-MM-DD' in the house's zone
 * @param {Date} [now]
 * @returns {Array<{ startMinutes, endMinutes, start: Date, end: Date, action, reason, planned: true }>}
 */
export function plannedSegmentsForDay(plan, dateKey, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  // An hour of the projection whose halves differ (halves, from normaliseProjection) is two stretches, so a charge that
  // stops at :30 is not drawn as charging to the end of the hour.
  const slots = upcoming(plan, now).flatMap(slot => {
    if (!slot.halves) return [slot]
    const midMs = slot.start.getTime() + 30 * 60000
    if (midMs >= slot.end.getTime()) return [slot]
    const mid = new Date(midMs)
    return [
      { ...slot, end: mid, action: slot.halves[0].action, reason: slot.halves[0].reason },
      { ...slot, start: mid, action: slot.halves[1].action, reason: slot.halves[1].reason }
    ]
  })
  if (slots.length === 0) return []
  const window = localDayWindow(dateKey, timeZone)
  if (!window) return []
  const dayStart = window.start.getTime()
  const dayEnd = window.end.getTime()
  const nowMs = now instanceof Date ? now.getTime() : -Infinity

  const segments = []
  for (const stretch of mergePlannedSlots(slots)) {
    const clipStart = Math.max(stretch.start.getTime(), dayStart, nowMs)
    const clipEnd = Math.min(stretch.end.getTime(), dayEnd)
    if (clipEnd <= clipStart) continue

    const startMinutes = minutesOfDay(new Date(clipStart), dateKey, timeZone)
    let endMinutes = minutesOfDay(new Date(clipEnd), dateKey, timeZone)
    if (endMinutes <= startMinutes) {
      endMinutes = Math.min(1440, startMinutes + (clipEnd - clipStart) / 60000)
    }
    if (!(endMinutes > startMinutes)) continue

    segments.push({
      startMinutes,
      endMinutes,
      start: stretch.start,
      end: stretch.end,
      action: stretch.action,
      reason: stretch.reason,
      planned: true
    })
  }
  return segments
}

/**
 * The lines of the strip's tooltip for a planned stretch:
 *   "Predicted: Charging"
 *   "02:00–05:30" ("Wed 2 Dec, 23:30–Thu 3 Dec, 05:30" style when an end is not on the day shown)
 *   the planner's reason, when it gave one
 */
export function plannedTooltipLines(segment, dateKey, formatTime = t => t, timeZone = HOUSE_TIME_ZONE) {
  if (!segment) return []
  const lines = [`Predicted: ${plannedActionLabel(segment.action)}`]
  lines.push(`${timeOnDay(segment.start, dateKey, formatTime, timeZone)}–${timeOnDay(segment.end, dateKey, formatTime, timeZone)}`)
  if (segment.reason) lines.push(segment.reason)
  return lines
}

/**
 * The planned battery % on one local day, as chart points { x: minutes, y: percent }: from the first slot's start
 * (at `startPercent`, the battery's charge now when known, else the first slot's own planned end) through each slot's
 * planned end, cut to the day with the value at midnight interpolated. Slots without a planned charge are skipped.
 * Empty when nothing of the plan falls on the day.
 *
 * @param {object|Array} plan - from normaliseAutoPlan, or its slots
 * @param {string} dateKey - 'YYYY-MM-DD' in the house's zone
 * @param {number|null} [startPercent]
 * @param {Date} [now]
 */
export function plannedBatteryLineForDay(plan, dateKey, startPercent = null, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const slots = upcoming(plan, now).filter(s => s.socPercent != null)
  if (slots.length === 0) return []
  const window = localDayWindow(dateKey, timeZone)
  if (!window) return []
  const dayStart = window.start.getTime()
  const dayEnd = window.end.getTime()

  const first = Number.isFinite(startPercent) ? startPercent : slots[0].socPercent
  // From now: the first slot may have begun a while ago (a projection's first hour began on the hour), and what has
  // already happened is the real line's.
  const nowMs = now instanceof Date ? now.getTime() : -Infinity
  const series = [{ atMs: Math.max(slots[0].start.getTime(), nowMs), percent: first }]
  for (const slot of slots) {
    // A projection hour that also knows its charge half way (midSocPercent): without it a charge that stops at :30
    // is drawn as a straight climb to the end of the hour, half an hour longer than the plan charges.
    if (slot.midSocPercent != null) {
      const midMs = slot.start.getTime() + 30 * 60000
      if (midMs > series[series.length - 1].atMs && midMs < slot.end.getTime()) {
        series.push({ atMs: midMs, percent: slot.midSocPercent })
      }
    }
    series.push({ atMs: slot.end.getTime(), percent: slot.socPercent })
  }
  if (series[series.length - 1].atMs <= dayStart || series[0].atMs >= dayEnd) return []

  const at = (a, b, atMs) => {
    const span = b.atMs - a.atMs
    const f = span > 0 ? (atMs - a.atMs) / span : 0
    return { atMs, percent: a.percent + (b.percent - a.percent) * f }
  }
  const clipped = []
  for (let i = 0; i < series.length; i++) {
    const p = series[i]
    const prev = series[i - 1]
    if (prev && prev.atMs < dayStart && p.atMs > dayStart) clipped.push(at(prev, p, dayStart))
    if (p.atMs >= dayStart && p.atMs <= dayEnd) clipped.push(p)
    if (prev && prev.atMs < dayEnd && p.atMs > dayEnd) clipped.push(at(prev, p, dayEnd))
  }
  if (clipped.length < 2) return []

  // On the night the clocks go back the wall clock repeats an hour; never let the line run backwards.
  let lastX = -Infinity
  return clipped.map(p => {
    const x = Math.max(lastX, minutesOfDay(new Date(p.atMs), dateKey, timeZone))
    lastX = x
    return { x, y: Math.round(p.percent * 10) / 10 }
  })
}

/**
 * What a slot does to the battery, in kWh at the house's side of the inverter: positive is charge, negative discharge.
 * The slot carries no battery flow of its own, so it is the balance of the other figures: solar + import − use − export
 * − solar lost. The planner takes 5% each way for losses, so this can differ a little from the battery's own count.
 * The daily totals of the 7-day overview (utils/projection.js) use it too, so an hour and its day agree.
 */
export function slotBatteryKwh(slot) {
  const n = v => (Number.isFinite(Number(v)) ? Number(v) : 0)
  return n(slot && slot.solarKwh) + n(slot && slot.importKwh) - n(slot && slot.loadKwh) - n(slot && slot.exportKwh) - n(slot && slot.clippedKwh)
}

/**
 * The plan's forecast energy summed per wall-clock hour of one local day, for the hourly energy chart:
 * [{ hour: 0-23, solarKwh, loadKwh, carKwh, boostKwh, importKwh, exportKwh, chargeKwh, dischargeKwh }], hours in order, only hours with a
 * slot still to come. Import and export are the planned grid energy (each slot's own, added up: an hour that imports for
 * half of it and exports for the rest has both). Charge and discharge are the hour's battery balance (`slotBatteryKwh`
 * added up over the hour, so an hour that charges and then discharges shows the difference, as the real hourly history
 * does); the other is 0. `loadKwh` is the whole use; `carKwh` (the owner's expected car charging) and `boostKwh` (their
 * planned usage) are the parts of it the projection says are those. A slot never crosses an hour (they are on the half hour; the first runs from now to the next
 * one), so each counts in the hour it starts. On the night the clocks go back both 01:00 hours are summed into one, as
 * the energy history does. A figure the plan does not carry reads as 0.
 */
export function forecastEnergyByHour(plan, dateKey, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const byHour = new Map()
  for (const slot of upcoming(plan, now)) {
    const wall = wallClock(slot.start, timeZone)
    if (wall.date !== dateKey) continue
    const bucket = byHour.get(wall.hour) || { hour: wall.hour, solarKwh: 0, loadKwh: 0, carKwh: 0, boostKwh: 0, importKwh: 0, exportKwh: 0, batteryKwh: 0 }
    bucket.solarKwh += slot.solarKwh || 0
    bucket.loadKwh += slot.loadKwh || 0
    bucket.carKwh += slot.carKwh || 0
    bucket.boostKwh += slot.boostKwh || 0
    bucket.importKwh += slot.importKwh || 0
    bucket.exportKwh += slot.exportKwh || 0
    bucket.batteryKwh += slotBatteryKwh(slot)
    byHour.set(wall.hour, bucket)
  }
  const round = v => Math.round(v * 1000) / 1000
  return [...byHour.values()]
    .sort((a, b) => a.hour - b.hour)
    .map(b => ({
      hour: b.hour,
      solarKwh: round(b.solarKwh),
      loadKwh: round(b.loadKwh),
      carKwh: round(b.carKwh),
      boostKwh: round(b.boostKwh),
      importKwh: round(b.importKwh),
      exportKwh: round(b.exportKwh),
      chargeKwh: round(Math.max(0, b.batteryKwh)),
      dischargeKwh: round(Math.max(0, -b.batteryKwh))
    }))
}

/** Whether any of the plan still to come falls on the given local day (the battery page then lets you go to it). */
export function planReachesDay(plan, dateKey, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const window = localDayWindow(dateKey, timeZone)
  if (!window) return false
  const dayStart = window.start.getTime()
  const dayEnd = window.end.getTime()
  return upcoming(plan, now).some(s => s.end.getTime() > dayStart && s.start.getTime() < dayEnd)
}

// What the planner does when it gave no reason of its own
const FALLBACK_WHY = {
  selfUse: 'The battery covers the house, and solar fills it back up',
  charge: 'Buying power now to have it later',
  hold: 'Keeping the charge for later: the battery is neither charging nor discharging',
  export: 'Selling stored energy at the export rate',
  feedIn: 'Sending solar to the grid first, and only the rest to the battery'
}

/**
 * The prices (p/kWh) in force at a minute of the day: the last price point at or before it, or null with no prices.
 * @param {Array<{ timeMinutes: number, importPrice: number, exportPrice: number }>} prices - oldest first
 */
export function priceAtMinute(prices, minute) {
  if (!Array.isArray(prices) || prices.length === 0 || !Number.isFinite(minute)) return null
  let found = null
  for (const p of prices) {
    if (p.timeMinutes <= minute) found = p
    else break
  }
  return found || null
}

/**
 * "Why?" for a point on the predicted battery % line, as lines for the tooltip: what the battery does there, the
 * planner's reason (or a plain sentence for the action when it gave none), what the energy costs then compared with the
 * most expensive hour still to come that day (for charging) or the export rate (for exporting), and the hour's solar
 * and house use. Empty when no planned stretch is under the minute.
 *
 * @param {Array} segments - from plannedSegmentsForDay
 * @param {number} minute - minute of the day under the pointer
 * @param {{ prices?: Array, forecast?: Array<{ hour, solarKwh, loadKwh }>, formatTime?: Function }} [context]
 */
export function predictionWhyLines(segments, minute, context = {}) {
  const { prices = [], forecast = [], formatTime = t => t } = context
  const segment = segmentAtMinute(segments, minute)
  if (!segment) return []
  const clock = m => {
    const wrapped = ((Math.round(m) % 1440) + 1440) % 1440
    return formatTime(`${String(Math.floor(wrapped / 60)).padStart(2, '0')}:${String(wrapped % 60).padStart(2, '0')}`)
  }
  const lines = [`${plannedActionLabel(segment.action)}, ${clock(segment.startMinutes)}–${clock(segment.endMinutes)}`]
  // One line: the tooltip wraps it to its own width
  lines.push(`Why: ${segment.reason || FALLBACK_WHY[segment.action] || 'No reason given'}`)

  const price = priceAtMinute(prices, minute)
  if (price && Number.isFinite(price.importPrice)) {
    if (segment.action === 'charge') {
      const later = prices.filter(p => p.timeMinutes > minute && p.timeMinutes < 1440)
      const peak = later.reduce((best, p) => (Number.isFinite(p.importPrice) && p.importPrice > best ? p.importPrice : best), 0)
      lines.push(peak > price.importPrice * 1.2
        ? `Buying at ${price.importPrice.toFixed(1)}p/kWh; later it hits ${peak.toFixed(1)}p`
        : `Buying at ${price.importPrice.toFixed(1)}p/kWh`)
    } else if (segment.action === 'export' && Number.isFinite(price.exportPrice)) {
      lines.push(`Selling at ${price.exportPrice.toFixed(1)}p/kWh`)
    } else if (segment.action === 'selfUse' || segment.action === 'hold') {
      lines.push(`Importing would cost ${price.importPrice.toFixed(1)}p/kWh`)
    }
  }

  const hour = forecast.find(f => f.hour === Math.floor(minute / 60))
  if (hour) lines.push(`This hour: solar ${hour.solarKwh.toFixed(1)} kWh, house ${hour.loadKwh.toFixed(1)} kWh`)
  return lines
}
