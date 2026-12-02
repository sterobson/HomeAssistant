// What the battery chart says about the next VPP export event, kept honest (2026-12-02). The NetDaemon app publishes a
// "reserve" (the event's energy plus what the house draws until it) and a "hold" (the event's energy alone) from
// VppEventPlanner, but they only shape the battery under manual zones: inside an Auto zone the Auto plan prepares for the
// event itself. A user in Auto (15 kWh battery) saw the reserve drawn flat at 100% all day and read it as the planner's
// aim, when it was only the house's draw until the event, cut to a full battery.
//
// So: (1) the lines are left out wherever an Auto zone is in force, and the page marks what Auto actually plans for the
// event instead, the charge at the event's start; (2) where the reserve is cut to full, the lines and a note say so.
//
// Pure functions of the plan (utils/batteryDecisions.js normaliseBatteryPlan), the Auto plan (utils/autoPlan.js), and the
// zones (utils/batteryZones.js), so they can be tested.

import { isAutoZone, zoneAtMinute } from './batteryZones.js'
import { HOUSE_TIME_ZONE, wallClock } from './vppEvents.js'

/** What the legend calls the reserve line: what export zones may not go below until the event. */
export const RESERVE_LABEL = 'Kept for the VPP event'

/** The same line when it has been cut to a full battery. */
export const RESERVE_CAPPED_LABEL = 'Kept for the VPP event (cut to full)'

/** What the legend calls the hold line: the event's own energy, below which the battery is stopped. */
export const EVENT_NEEDS_LABEL = 'Event needs'

/** The marker's label prefix, followed by the charge: "Planned for the event: 62%". */
export const AUTO_MARKER_LABEL = 'Planned for the event'

function minuteOfWallClock(instant, timeZone) {
  return wallClock(instant, timeZone).minutes
}

function inAutoZone(zones, instant, timeZone) {
  return isAutoZone(zoneAtMinute(zones, minuteOfWallClock(instant, timeZone)))
}

/**
 * The plan with only the points the app's overlay can act on: none when the event starts in an Auto zone (Auto plans the
 * event itself), and otherwise those before it that fall outside Auto zones. The app already leaves these out; this is
 * the guard for an older app that sends them all, and for rules edited since the plan was made.
 *
 * Zones repeat daily, so the event's day does not matter. With no zones the plan is returned as it is.
 *
 * @param {object|null} plan - from normaliseBatteryPlan
 * @param {Array} zones - the resolved zones (useBatteryRules)
 * @returns {object|null} the plan with `points` cut down, or null if the plan is null
 */
export function planForZones(plan, zones, timeZone = HOUSE_TIME_ZONE) {
  if (!plan || !Array.isArray(plan.points) || !Array.isArray(zones) || zones.length === 0) return plan || null
  if (!zones.some(isAutoZone)) return plan
  if (plan.eventStart instanceof Date && inAutoZone(zones, plan.eventStart, timeZone)) {
    return { ...plan, points: [] }
  }
  return { ...plan, points: plan.points.filter(p => !inAutoZone(zones, p.at, timeZone)) }
}

/**
 * The Auto plan's own charge at an instant (the end of the slot that ends there, or between the neighbouring slots'
 * charges when the instant falls inside one). Null when the plan does not reach it.
 * @param {Array} slots - from normaliseAutoPlanSlots (socPercent is the charge at the end of the slot)
 */
export function plannedPercentAt(slots, instant) {
  if (!Array.isArray(slots) || !(instant instanceof Date)) return null
  const at = instant.getTime()
  for (let i = 0; i < slots.length; i++) {
    const slot = slots[i]
    if (!(slot.socPercent != null)) continue
    const start = slot.start.getTime()
    const end = slot.end.getTime()
    // Within a second of a slot's end: the charge then is exactly the slot's.
    if (Math.abs(end - at) <= 1000) return slot.socPercent
    if (at > start && at < end) {
      const previous = slots[i - 1]
      const startPercent = previous && previous.socPercent != null && Math.abs(previous.end.getTime() - start) <= 1000
        ? previous.socPercent
        : null
      if (startPercent == null) return null
      return startPercent + (slot.socPercent - startPercent) * ((at - start) / (end - start))
    }
  }
  return null
}

/**
 * What Auto plans for the next event: the planned charge at its start, to mark on the predicted line. Only for an upcoming
 * export event the user has not opted out of, that starts in an Auto zone (elsewhere the reserve lines describe it).
 *
 * @param {object|null} plan - from normaliseBatteryPlan: { eventStart, eventDirection, eventOptedOut }
 * @param {object|null} autoPlan - from normaliseAutoPlan
 * @param {Array} zones - the resolved zones
 * @param {string} dateKey - the day shown, 'YYYY-MM-DD'
 * @returns {{ minutes: number, percent: number, label: string } | null} null when the event is not on the day shown
 */
export function autoEventMarker(plan, autoPlan, zones, dateKey, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  if (!plan || !(plan.eventStart instanceof Date) || !autoPlan || !Array.isArray(autoPlan.slots)) return null
  if (plan.eventOptedOut || (plan.eventDirection && plan.eventDirection !== 'export')) return null
  if (plan.eventStart.getTime() <= now.getTime()) return null
  if (!inAutoZone(zones, plan.eventStart, timeZone)) return null

  const wall = wallClock(plan.eventStart, timeZone)
  if (wall.date !== dateKey) return null
  const percent = plannedPercentAt(autoPlan.slots, plan.eventStart)
  if (percent == null) return null
  const rounded = Math.round(percent)
  return { minutes: wall.minutes, percent: rounded, label: `${AUTO_MARKER_LABEL}: ${rounded}%` }
}

/**
 * The predicted battery line with the marker's point put into it, so the marker sits on the line rather than beside it
 * (the line is hourly where the event may start on the half hour). The line is returned as it is when the marker falls
 * outside it, or there is none.
 * @param {Array<{ x: number, y: number }>} line - from plannedBatteryLineForDay
 */
export function withMarkerOnLine(line, marker) {
  if (!marker || !Array.isArray(line) || line.length < 2) return line
  if (marker.minutes < line[0].x || marker.minutes > line[line.length - 1].x) return line
  const out = line.filter(p => p.x !== marker.minutes)
  out.push({ x: marker.minutes, y: marker.percent })
  return out.sort((a, b) => a.x - b.x)
}

/**
 * The legend's names for the plan's two lines. The reserve says when it has been cut to full.
 * @param {{ points: Array<{ reserveCapped?: boolean }> } | null} lines - from planLinesForDay
 */
export function planLegendLabels(lines) {
  const capped = !!lines && Array.isArray(lines.points) && lines.points.some(p => p.reserveCapped)
  return { reserve: capped ? RESERVE_CAPPED_LABEL : RESERVE_LABEL, hold: EVENT_NEEDS_LABEL, capped }
}

/**
 * The note under the chart for the reserve lines, or null when there is nothing to add: why a flat 100% is not a target,
 * and when the event alone is more than the battery holds.
 * @param {{ points: Array<{ reserveCapped?: boolean }>, eventExceedsBattery?: boolean } | null} lines - from planLinesForDay
 * @returns {string|null}
 */
export function planNote(lines) {
  if (!lines || !Array.isArray(lines.points)) return null
  const parts = []
  if (lines.points.some(p => p.reserveCapped)) {
    parts.push(
      `The dashed line is cut to 100%: the battery can't hold both the event's energy and what the house uses before it. ` +
      `Export zones won't export below it, and the battery is stopped once it falls to the dotted "${EVENT_NEEDS_LABEL.toLowerCase()}" line.`
    )
  }
  if (lines.eventExceedsBattery) {
    parts.push('The event needs more than this battery holds, so even a full battery cannot export at the limit for all of it.')
  }
  return parts.length > 0 ? parts.join(' ') : null
}
