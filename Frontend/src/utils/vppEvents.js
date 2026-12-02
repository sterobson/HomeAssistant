// Axle Energy VPP ("virtual power plant") grid events: where they fall on the battery chart, the notice above it,
// and the estimated earnings that go into every cost figure.
//
// The battery chart's x axis is minutes of the day (0-1440) on the house's wall clock, so everything here works in
// Europe/London explicitly (never the browser's own zone), which keeps it right on GMT and BST days alike and keeps the
// tests independent of the machine they run on.

export const HOUSE_TIME_ZONE = 'Europe/London'

// Axle pays £1 for each kWh exported during an export event, on top of the export tariff. The figure on each hour of
// energy history is the NetDaemon app's estimate; Axle pays on smart meter readings.
export const VPP_ESTIMATE_NOTE = 'Estimated: £1 per kWh exported during Axle events'

const WEEKDAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat']
const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec']

const formatters = new Map()

function formatterFor(timeZone) {
  let formatter = formatters.get(timeZone)
  if (!formatter) {
    formatter = new Intl.DateTimeFormat('en-GB', {
      timeZone,
      year: 'numeric',
      month: '2-digit',
      day: '2-digit',
      hour: '2-digit',
      minute: '2-digit',
      second: '2-digit',
      hourCycle: 'h23'
    })
    formatters.set(timeZone, formatter)
  }
  return formatter
}

/**
 * Parse an ISO 8601 instant as the API sends it. .NET writes seven fractional digits
 * ("2026-12-02T17:00:00.0000000Z"), which not every browser's Date parser accepts, so they are cut to three.
 * @returns {Date|null}
 */
export function parseInstant(value) {
  if (value == null || value === '') return null
  if (value instanceof Date) return isNaN(value.getTime()) ? null : value
  const trimmed = String(value).replace(/(\.\d{3})\d+/, '$1')
  const date = new Date(trimmed)
  return isNaN(date.getTime()) ? null : date
}

/**
 * The wall-clock date and time of an instant in the given zone.
 * @returns {{ date: string, minutes: number, hour: number, minute: number }} date as 'YYYY-MM-DD', minutes since
 *   local midnight (fractional when there are seconds)
 */
export function wallClock(instant, timeZone = HOUSE_TIME_ZONE) {
  const parts = {}
  for (const part of formatterFor(timeZone).formatToParts(instant)) {
    parts[part.type] = part.value
  }
  // Some engines still say 24 for midnight even with h23.
  const hour = Number(parts.hour) % 24
  const minute = Number(parts.minute)
  const second = Number(parts.second) || 0
  return {
    date: `${parts.year}-${parts.month}-${parts.day}`,
    minutes: hour * 60 + minute + second / 60,
    hour,
    minute
  }
}

/**
 * Normalise one event from the API, or null if its times cannot be read, it ends before it starts, or it was
 * cancelled (`cancelled: true`: Axle stopped announcing it before it started, because it was called off or moved).
 * Cancelled events are neither drawn nor announced.
 */
export function normaliseVppEvent(raw) {
  if (!raw || raw.cancelled === true) return null
  const start = parseInstant(raw.start)
  const end = parseInstant(raw.end)
  if (!start || !end || end <= start) return null
  return {
    start,
    end,
    direction: raw.direction === 'import' ? 'import' : 'export',
    optedOut: raw.optedOut === true
  }
}

/** Normalise and sort a list of events from the API, dropping any that cannot be read. */
export function normaliseVppEvents(rawEvents) {
  if (!Array.isArray(rawEvents)) return []
  return rawEvents
    .map(normaliseVppEvent)
    .filter(Boolean)
    .sort((a, b) => a.start - b.start)
}

/** "VPP export" / "VPP import": the label drawn on the chart's band. */
export function vppEventLabel(direction) {
  return direction === 'import' ? 'VPP import' : 'VPP export'
}

/**
 * The part of each event that falls on one local day, as minutes of that day for the chart's x axis.
 * An event that began the day before starts at 0, one that runs past midnight ends at 1440, and one that ends
 * exactly at local midnight does not appear on the next day at all.
 *
 * The axis is wall-clock time, so on the night the clocks go back the repeated hour has nowhere of its own: an event
 * that sits inside it would come out with no width, so it is given its real length from its start instead.
 *
 * @param {Array} events - normalised events (see normaliseVppEvents)
 * @param {string} dateKey - the day as 'YYYY-MM-DD', in the house's zone
 * @returns {Array<{ startMinutes, endMinutes, direction, optedOut, start, end }>}
 */
export function vppBandsForDay(events, dateKey, timeZone = HOUSE_TIME_ZONE) {
  if (!Array.isArray(events) || !dateKey) return []
  const bands = []
  for (const event of events) {
    if (!event || !(event.start instanceof Date) || !(event.end instanceof Date) || event.end <= event.start) continue
    const start = wallClock(event.start, timeZone)
    const end = wallClock(event.end, timeZone)

    const startMinutes = start.date < dateKey ? 0 : start.date > dateKey ? 1440 : start.minutes
    let endMinutes = end.date < dateKey ? 0 : end.date > dateKey ? 1440 : end.minutes
    if (!(startMinutes < 1440 && endMinutes > 0)) continue

    if (endMinutes <= startMinutes) {
      const lengthMinutes = (event.end - event.start) / 60000
      endMinutes = Math.min(1440, startMinutes + lengthMinutes)
    }

    bands.push({
      startMinutes,
      endMinutes,
      direction: event.direction,
      optedOut: event.optedOut,
      start: event.start,
      end: event.end
    })
  }
  return bands
}

/** Events that have not ended yet at `now`, soonest first. */
export function unfinishedVppEvents(events, now = new Date()) {
  if (!Array.isArray(events)) return []
  return events
    .filter(e => e && e.end instanceof Date && e.end > now)
    .sort((a, b) => a.start - b.start)
}

function hhmm(wall) {
  return `${String(wall.hour).padStart(2, '0')}:${String(wall.minute).padStart(2, '0')}`
}

function dayLabel(dateKey) {
  const [year, month, day] = dateKey.split('-').map(Number)
  const weekday = new Date(Date.UTC(year, month - 1, day)).getUTCDay()
  return `${WEEKDAYS[weekday]} ${day} ${MONTHS[month - 1]}`
}

/**
 * The line shown above the battery chart for an event that has not ended:
 * "VPP export event: Wed 2 Dec, 17:00–18:00", or "VPP export event in progress until 18:00",
 * each followed by " (opted out)" when the house has opted out of it.
 *
 * @param {object} event - a normalised event
 * @param {Date} now
 * @param {(time24: string) => string} formatTime - turns "HH:mm" into the user's time format
 */
export function vppEventNotice(event, now = new Date(), formatTime = t => t, timeZone = HOUSE_TIME_ZONE) {
  if (!event) return ''
  const label = `${vppEventLabel(event.direction)} event`
  const start = wallClock(event.start, timeZone)
  const end = wallClock(event.end, timeZone)
  const optedOut = event.optedOut ? ' (opted out)' : ''

  if (event.start <= now && now < event.end) {
    return `${label} in progress until ${formatTime(hhmm(end))}${optedOut}`
  }
  return `${label}: ${dayLabel(start.date)}, ${formatTime(hhmm(start))}–${formatTime(hhmm(end))}${optedOut}`
}

function numberOrZero(value) {
  const n = Number(value)
  return Number.isFinite(n) ? n : 0
}

/** VPP earnings on an energy history point (hour, day or month), in pence. Older points have none: 0. */
export function vppEarningsPence(point) {
  return point ? numberOrZero(point.vppEarningsPence) : 0
}

/** kWh exported during VPP export events on a point. Older points have none: 0. */
export function vppExportKwh(point) {
  return point ? numberOrZero(point.vppExportKwh) : 0
}

/** Net cost of a point in pence: import cost − export earnings − VPP earnings. Negative means income. */
export function netCostPence(point) {
  if (!point) return 0
  return numberOrZero(point.importCostPence) - numberOrZero(point.exportCostPence) - vppEarningsPence(point)
}

/**
 * The query range for GET vpp-events. The API's default (31 days ago to 2 days ahead) covers the notice and any
 * recent day, so null (no from/to) is returned for those; an older day needs its own range, which still reaches
 * forward to cover the notice.
 *
 * @param {string} dateKey - the selected day, 'YYYY-MM-DD'
 * @returns {{ from: string, to: string } | null} ISO 8601 UTC instants
 */
export function vppEventsQueryRange(dateKey, now = new Date()) {
  if (!dateKey) return null
  const [year, month, day] = dateKey.split('-').map(Number)
  if (!year || !month || !day) return null
  // A day either side of the local day, so the UTC/local offset never matters.
  const from = new Date(Date.UTC(year, month - 1, day - 1))
  const defaultFrom = new Date(now.getTime() - 30 * 86_400_000)
  if (from >= defaultFrom) return null
  const to = new Date(now.getTime() + 2 * 86_400_000)
  return { from: from.toISOString(), to: to.toISOString() }
}

/**
 * The query range for GET vpp-events on the battery page: the shown day (as vppEventsQueryRange) but always reaching
 * 9 days ahead, so the events of the next 7 days (which the API's default of 2 days ahead leaves out) can be drawn on
 * a future day and on the "Next 7 days" overview.
 *
 * @returns {{ from: string, to: string }} ISO 8601 UTC instants
 */
export function vppEventsPageRange(dateKey, now = new Date()) {
  const base = vppEventsQueryRange(dateKey, now)
  const from = base ? base.from : new Date(now.getTime() - 30 * 86_400_000).toISOString()
  return { from, to: new Date(now.getTime() + 9 * 86_400_000).toISOString() }
}
