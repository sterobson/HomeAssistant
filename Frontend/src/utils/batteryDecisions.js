// What the battery controller decided, and why, for the battery chart: the "what the battery did" strip under the
// Battery % plot (GET battery-decisions), and the plan it is following for the next VPP export event (GET battery-plan).
//
// Like utils/vppEvents.js, everything here maps instants onto minutes of a day (0-1440) on the house's wall clock in
// Europe/London explicitly, never the browser's own zone, so it is right on GMT and BST days alike.

import { HOUSE_TIME_ZONE, parseInstant, wallClock } from './vppEvents.js'

export const DECISION_STATES = ['NormalTOU', 'ForceCharging', 'ForceDischarging', 'Stopped', 'FeedInPriority']

const STATE_LABELS = {
  NormalTOU: 'Self-use',
  ForceCharging: 'Charging',
  ForceDischarging: 'Discharging',
  Stopped: 'Holding (battery stopped)',
  FeedInPriority: 'Solar to the grid first'
}

const WEEKDAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat']
const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec']

/** "Charging", "Discharging", "Holding (battery stopped)", "Self-use"; an unknown state is shown as sent. */
export function decisionStateLabel(state) {
  return STATE_LABELS[state] || (state ? String(state) : 'Unknown')
}

/** Whether a decision (or segment) was made for an Axle VPP event. */
export function isVppDecision(decision) {
  return !!decision && decision.cause === 'vpp'
}

/** Whether a decision (or segment) was made because of one of the owner's action boosts (charge, hold, discharge, don't export; 2026-12-02). */
export function isBoostDecision(decision) {
  return !!decision && decision.cause === 'boost'
}

function finiteOrNull(value) {
  if (value == null || value === '') return null
  const n = Number(value)
  return Number.isFinite(n) ? n : null
}

/**
 * Normalise the decisions from GET battery-decisions, oldest first, dropping any whose time cannot be read.
 * @returns {Array<{ at: Date, state, cause, reason, zoneRuleId, vppEventStart: Date|null, batteryPercent: number|null }>}
 */
export function normaliseDecisions(rawDecisions) {
  if (!Array.isArray(rawDecisions)) return []
  return rawDecisions
    .map(raw => {
      if (!raw) return null
      const at = parseInstant(raw.at)
      if (!at) return null
      return {
        at,
        state: raw.state || 'NormalTOU',
        cause: raw.cause || 'default',
        reason: raw.reason ? String(raw.reason) : '',
        zoneRuleId: raw.zoneRuleId ?? null,
        vppEventStart: parseInstant(raw.vppEventStart),
        batteryPercent: finiteOrNull(raw.batteryPercent)
      }
    })
    .filter(Boolean)
    .sort((a, b) => a.at - b.at)
}

function parseDateKey(dateKey) {
  if (!dateKey) return null
  const [year, month, day] = String(dateKey).split('-').map(Number)
  if (!year || !month || !day) return null
  return { year, month, day }
}

// The zone's offset from UTC at an instant, in milliseconds (BST: +3 600 000).
function offsetMs(instantMs, timeZone) {
  const wall = wallClock(new Date(instantMs), timeZone)
  const { year, month, day } = parseDateKey(wall.date)
  const wallAsUtc = Date.UTC(year, month - 1, day, wall.hour, wall.minute)
  // wallClock drops milliseconds and the seconds do not matter here: midnight is on the minute.
  return wallAsUtc - Math.floor(instantMs / 60000) * 60000
}

function localMidnight(year, month, day, timeZone) {
  const guess = Date.UTC(year, month - 1, day)
  const first = guess - offsetMs(guess, timeZone)
  // Check with the offset at the candidate itself, in case the offset changed between the two.
  return guess - offsetMs(first, timeZone)
}

/**
 * The instants a local day starts and ends: its midnight and the next one. 23 hours on the day the clocks go forward,
 * 25 on the day they go back.
 * @param {string} dateKey - 'YYYY-MM-DD' in the house's zone
 * @returns {{ start: Date, end: Date } | null}
 */
export function localDayWindow(dateKey, timeZone = HOUSE_TIME_ZONE) {
  const parsed = parseDateKey(dateKey)
  if (!parsed) return null
  const { year, month, day } = parsed
  const next = new Date(Date.UTC(year, month - 1, day + 1))
  return {
    start: new Date(localMidnight(year, month, day, timeZone)),
    end: new Date(localMidnight(next.getUTCFullYear(), next.getUTCMonth() + 1, next.getUTCDate(), timeZone))
  }
}

/**
 * The query range for GET battery-decisions for one local day, as ISO 8601 UTC instants.
 * @returns {{ from: string, to: string } | null}
 */
export function decisionsQueryRange(dateKey, timeZone = HOUSE_TIME_ZONE) {
  const window = localDayWindow(dateKey, timeZone)
  if (!window) return null
  return { from: window.start.toISOString(), to: window.end.toISOString() }
}

// Minutes of the given day for an instant: 0 before the day, 1440 after it.
function minutesOfDay(instant, dateKey, timeZone) {
  const wall = wallClock(instant, timeZone)
  if (wall.date < dateKey) return 0
  if (wall.date > dateKey) return 1440
  return wall.minutes
}

/**
 * Cut the decisions into the stretches each was in force on one local day, as minutes of that day.
 *
 * Each decision holds until the next one; the last holds until `now`. The first may be from before the day (it is what
 * was in force at midnight), so it starts at 0. A segment is `running` when it is the last decision and the day shown
 * contains `now`; its end is then `now`. On a past day the last decision's real end is after the day and not known,
 * so it is drawn to 1440 with `end: null`. Nothing is drawn after `now`, so a day in the future has no segments.
 *
 * On the night the clocks go back the repeated hour has no room of its own on the wall-clock axis, so a segment
 * inside it is given its real length from its start (as vppBandsForDay does); no segment ever has zero width.
 *
 * @param {Array} decisions - normalised decisions (see normaliseDecisions), oldest first
 * @param {string} dateKey - 'YYYY-MM-DD' in the house's zone
 * @param {Date} now
 * @returns {Array<{ startMinutes, endMinutes, start: Date, end: Date|null, running: boolean, state, cause, reason,
 *   zoneRuleId, vppEventStart, batteryPercent }>}
 */
export function decisionSegmentsForDay(decisions, dateKey, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  if (!Array.isArray(decisions) || decisions.length === 0) return []
  const window = localDayWindow(dateKey, timeZone)
  if (!window) return []
  const dayStart = window.start.getTime()
  const dayEnd = window.end.getTime()
  const nowMs = now.getTime()

  const segments = []
  for (let i = 0; i < decisions.length; i++) {
    const decision = decisions[i]
    if (!decision || !(decision.at instanceof Date)) continue
    const next = decisions[i + 1]
    const startMs = decision.at.getTime()
    const endMs = next ? next.at.getTime() : Math.max(nowMs, startMs)

    const clipStart = Math.max(startMs, dayStart)
    const clipEnd = Math.min(endMs, dayEnd)
    if (clipEnd <= clipStart) continue

    const running = !next && endMs <= dayEnd
    const startMinutes = minutesOfDay(new Date(clipStart), dateKey, timeZone)
    let endMinutes = minutesOfDay(new Date(clipEnd), dateKey, timeZone)
    if (endMinutes <= startMinutes) {
      endMinutes = Math.min(1440, startMinutes + (clipEnd - clipStart) / 60000)
    }
    if (!(endMinutes > startMinutes)) continue

    segments.push({
      startMinutes,
      endMinutes,
      start: decision.at,
      end: next ? next.at : running ? new Date(endMs) : null,
      running,
      state: decision.state,
      cause: decision.cause,
      reason: decision.reason,
      zoneRuleId: decision.zoneRuleId,
      vppEventStart: decision.vppEventStart,
      batteryPercent: decision.batteryPercent
    })
  }
  return segments
}

/** The segment under a minute of the day, or null. Where two overlap (the clocks-back night) the later one wins. */
export function segmentAtMinute(segments, minute) {
  if (!Array.isArray(segments) || !Number.isFinite(minute)) return null
  for (let i = segments.length - 1; i >= 0; i--) {
    const s = segments[i]
    if (minute >= s.startMinutes && minute < s.endMinutes) return s
  }
  // The very end of the axis belongs to the segment that reaches it.
  if (minute === 1440) {
    for (let i = segments.length - 1; i >= 0; i--) {
      if (segments[i].endMinutes === 1440) return segments[i]
    }
  }
  return null
}

function hhmm(wall) {
  return `${String(wall.hour).padStart(2, '0')}:${String(wall.minute).padStart(2, '0')}`
}

function dayLabel(dateKey) {
  const { year, month, day } = parseDateKey(dateKey)
  const weekday = new Date(Date.UTC(year, month - 1, day)).getUTCDay()
  return `${WEEKDAYS[weekday]} ${day} ${MONTHS[month - 1]}`
}

/** "17:00", or "Wed 2 Dec, 17:00" when the instant is not on the day shown (also used by utils/autoPlan.js). */
export function timeOnDay(instant, dateKey, formatTime = t => t, timeZone = HOUSE_TIME_ZONE) {
  const wall = wallClock(instant, timeZone)
  const time = formatTime(hhmm(wall))
  return wall.date === dateKey ? time : `${dayLabel(wall.date)}, ${time}`
}

/**
 * The lines of the tooltip for one segment of the strip:
 *   "Charging (VPP)" / "Self-use" ...
 *   "14:00–15:30", "Since 14:00" (running), or "From 22:00, past midnight" (a past day's last decision)
 *   the controller's reason, when it gave one
 *   "For the VPP event at 17:00" ("… on Thu 3 Dec at 17:00" when not on the day shown), for a VPP decision
 *   "Battery at 54% when it started", when known
 *
 * @param {object} segment - from decisionSegmentsForDay
 * @param {string} dateKey - the day shown
 * @param {(time24: string) => string} formatTime - turns "HH:mm" into the user's time format
 */
export function decisionTooltipLines(segment, dateKey, formatTime = t => t, timeZone = HOUSE_TIME_ZONE) {
  if (!segment) return []
  const lines = [decisionStateLabel(segment.state) + (isVppDecision(segment) ? ' (VPP)' : isBoostDecision(segment) ? ' (your battery action)' : '')]

  const start = timeOnDay(segment.start, dateKey, formatTime, timeZone)
  if (segment.running) {
    lines.push(`Since ${start}`)
  } else if (!segment.end) {
    lines.push(`From ${start}, past midnight`)
  } else {
    lines.push(`${start}–${timeOnDay(segment.end, dateKey, formatTime, timeZone)}`)
  }

  if (segment.reason) lines.push(segment.reason)

  if (isVppDecision(segment)) {
    if (!segment.vppEventStart) {
      lines.push('For a VPP event')
    } else {
      const wall = wallClock(segment.vppEventStart, timeZone)
      const time = formatTime(hhmm(wall))
      lines.push(wall.date === dateKey
        ? `For the VPP event at ${time}`
        : `For the VPP event on ${dayLabel(wall.date)} at ${time}`)
    }
  }

  if (segment.batteryPercent != null) {
    lines.push(`Battery at ${Math.round(segment.batteryPercent)}% when it started`)
  }
  return lines
}

/**
 * Normalise GET battery-plan. Null when there is no plan, or its event was cancelled, or it has neither readable points
 * nor a readable event. An opted-out event's plan is kept: it is still what the controller says it is doing.
 *
 * A plan with an event and no points is kept too (since 2026-12-02): the app sends no reserve points when the event lies
 * in an Auto zone, but the page still marks what Auto plans for the event from its start and direction.
 *
 * `reserveCapped` on a point means the reserve was cut to a full battery (false from an older app); `eventExceedsBattery`
 * that the event alone is more than the battery holds.
 * @returns {{ generatedAt: Date|null, eventStart: Date|null, eventDirection: string|null, eventOptedOut: boolean,
 *   eventExceedsBattery: boolean, points: Array<{ at: Date, reservePercent, holdPercent, reserveCapped: boolean }> } | null}
 */
export function normaliseBatteryPlan(raw) {
  if (!raw || typeof raw !== 'object') return null
  if (raw.event && raw.event.cancelled === true) return null
  const points = (Array.isArray(raw.points) ? raw.points : [])
    .map(p => {
      if (!p) return null
      const at = parseInstant(p.at)
      const reservePercent = finiteOrNull(p.reservePercent)
      const holdPercent = finiteOrNull(p.holdPercent)
      if (!at || reservePercent == null || holdPercent == null) return null
      return { at, reservePercent, holdPercent, reserveCapped: p.reserveCapped === true }
    })
    .filter(Boolean)
    .sort((a, b) => a.at - b.at)
  const eventStart = raw.event ? parseInstant(raw.event.start) : null
  if (points.length === 0 && !eventStart) return null
  return {
    generatedAt: parseInstant(raw.generatedAt),
    eventStart,
    eventDirection: raw.event && raw.event.direction ? String(raw.event.direction) : null,
    eventOptedOut: !!(raw.event && raw.event.optedOut),
    eventExceedsBattery: raw.eventExceedsBattery === true,
    points
  }
}

// Plan points are 15 minutes apart; a longer step means the app left the points between out (an Auto stretch), so the
// line breaks there instead of joining across it.
const PLAN_GAP_MS = 20 * 60 * 1000

function interpolate(a, b, atMs) {
  const span = b.atMs - a.atMs
  const f = span > 0 ? (atMs - a.atMs) / span : 0
  return {
    atMs,
    reservePercent: a.reservePercent + (b.reservePercent - a.reservePercent) * f,
    holdPercent: a.holdPercent + (b.holdPercent - a.holdPercent) * f,
    // A value between a cut and an uncut one is below full, so it is not itself a cut
    reserveCapped: a.reserveCapped === true && b.reserveCapped === true
  }
}

/**
 * The plan's lines on one local day: its points from the first to the event's start (the last point's values carried
 * on to the start), clipped to the day with the values at midnight interpolated, as minutes of the day.
 *
 * A point has `reserveCapped: true` where the reserve was cut to a full battery, and `gapBefore: true` where the app left
 * points out before it (inside an Auto zone), so the line starts afresh there. Both are left off when false.
 *
 * @param {object|null} plan - from normaliseBatteryPlan
 * @param {string} dateKey - 'YYYY-MM-DD' in the house's zone
 * @returns {{ points: Array<{ minutes, reservePercent, holdPercent, reserveCapped?, gapBefore? }>,
 *   eventStartMinutes: number|null, eventExceedsBattery?: true } | null}
 *   null when nothing of the plan falls on the day
 */
export function planLinesForDay(plan, dateKey, timeZone = HOUSE_TIME_ZONE) {
  if (!plan || !Array.isArray(plan.points) || plan.points.length === 0) return null
  const window = localDayWindow(dateKey, timeZone)
  if (!window) return null
  const dayStart = window.start.getTime()
  const dayEnd = window.end.getTime()

  // `gap`: the app left points out before this one, so the line must not join it to the one before
  const series = plan.points.map((p, i) => {
    const atMs = p.at.getTime()
    return {
      atMs,
      reservePercent: p.reservePercent,
      holdPercent: p.holdPercent,
      reserveCapped: p.reserveCapped === true,
      gap: i > 0 && atMs - plan.points[i - 1].at.getTime() > PLAN_GAP_MS
    }
  })
  const last = series[series.length - 1]
  const eventStartMs = plan.eventStart instanceof Date ? plan.eventStart.getTime() : null
  if (eventStartMs != null && eventStartMs > last.atMs) {
    // The last values carried on to the start: a deliberate join, not a gap
    series.push({ ...last, atMs: eventStartMs, gap: false })
  }
  if (series.length < 2) return null
  if (series[series.length - 1].atMs <= dayStart || series[0].atMs >= dayEnd) return null

  const clipped = []
  for (let i = 0; i < series.length; i++) {
    const p = series[i]
    const prev = series[i - 1]
    // Nothing to interpolate across a stretch the app left out
    const joined = prev && !p.gap
    if (joined && prev.atMs < dayStart && p.atMs > dayStart) clipped.push(interpolate(prev, p, dayStart))
    if (p.atMs >= dayStart && p.atMs <= dayEnd) clipped.push(p)
    if (joined && prev.atMs < dayEnd && p.atMs > dayEnd) clipped.push(interpolate(prev, p, dayEnd))
  }
  if (clipped.length < 2) return null

  const points = clipped.map(p => ({
    minutes: minutesOfDay(new Date(p.atMs), dateKey, timeZone),
    reservePercent: p.reservePercent,
    holdPercent: p.holdPercent,
    ...(p.reserveCapped ? { reserveCapped: true } : {}),
    ...(p.gap ? { gapBefore: true } : {})
  }))
  const eventStartMinutes = eventStartMs != null && eventStartMs >= dayStart && eventStartMs <= dayEnd
    ? minutesOfDay(new Date(eventStartMs), dateKey, timeZone)
    : null
  return { points, eventStartMinutes, ...(plan.eventExceedsBattery === true ? { eventExceedsBattery: true } : {}) }
}
