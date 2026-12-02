// "Usage boosts" (owner, 2026-12-02): tell the battery planner about extra electricity you will use at a known time, such
// as "4 kWh between 16:00 and 18:00 today" for cooking. Like a heating boost it is a one-off that ends by itself.
// Saved in the device settings as `battery.usageBoosts`, a list of
//
//   { id, kwh: number, start: ISO instant, end: ISO instant }
//
// The NetDaemon app adds each boost's energy, spread evenly over the time, to the forecast house use of the half hours
// it covers (a boost already under way counts only what is left of it), in the Auto plan and in the 7-day prediction
// alike, and counts it as house draw when it plans for a VPP event. Only Auto zones plan around it; the prediction
// includes it whatever the zones.
//
// Everything on the page is on the house's wall clock in Europe/London, never the browser's own zone.

import { HOUSE_TIME_ZONE, parseInstant, vppBandsForDay, wallClock } from './vppEvents.js'
import { localDayWindow } from './batteryDecisions.js'
import { lastProjectionDay } from './projection.js'
import { BOOST_WORD, BOOST_WORD_PLURAL } from './boostWord.js'

// What the page calls one of these lives in boostWord.js, so renaming is a one-word change.
export { BOOST_WORD, BOOST_WORD_PLURAL }

/** The most one boost may be, well past a day of cooking. */
export const MAX_BOOST_KWH = 100

/** A boost lasts at most a day: it is for a short while, not a change in habits (that is what average use is for). */
export const MAX_BOOST_HOURS = 24

const HOUR_MS = 3600000

let counter = 0
const makeId = () => {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') return crypto.randomUUID()
  counter += 1
  return `boost-${Date.now().toString(36)}-${counter}-${Math.random().toString(36).slice(2, 8)}`
}

const finiteNumberOrNull = (value) => {
  if (value === '' || value == null) return null
  const n = Number(value)
  return Number.isFinite(n) ? n : null
}

/**
 * The boosts as the settings hold them, made safe: anything unreadable (no energy, a time that is not a time, an end not
 * after the start) is dropped, and they are in start order.
 * @returns {Array<{ id: string, kwh: number, start: Date, end: Date }>}
 */
export function normaliseUsageBoosts(raw) {
  if (!Array.isArray(raw)) return []
  return raw
    .map(b => {
      if (!b || typeof b !== 'object') return null
      // The one list also holds the action boosts (utils/batteryOverrides.js): only a missing kind or 'usage' is a usage boost
      if (b.kind != null && b.kind !== '' && b.kind !== 'usage') return null
      const kwh = finiteNumberOrNull(b.kwh)
      const start = parseInstant(b.start)
      const end = parseInstant(b.end)
      if (kwh === null || kwh <= 0 || !start || !end || end <= start) return null
      return { id: typeof b.id === 'string' && b.id ? b.id : makeId(), kwh, start, end }
    })
    .filter(Boolean)
    .sort((a, b) => a.start - b.start || a.end - b.end)
}

/** The boosts that have not ended at `now`: the ones the planner is using. */
export const currentBoosts = (boosts, now = new Date()) =>
  (Array.isArray(boosts) ? boosts : []).filter(b => b.end > now)

/** True when some boost has not ended. */
export const hasBoosts = (boosts, now = new Date()) => currentBoosts(boosts, now).length > 0

/**
 * What to save: the boosts that have not ended, in the shape the API takes. A boost that has ended is not kept, no history
 * (owner, 2026-12-02); the Functions app drops ended ones from what it stores too, so one disappears even if nobody saves.
 */
export function usageBoostsForSave(boosts, now = new Date()) {
  return (Array.isArray(boosts) ? boosts : [])
    .filter(b => b && b.end instanceof Date && b.start instanceof Date && b.end > now)
    .sort((a, b) => a.start - b.start || a.end - b.end)
    .map(b => ({ id: b.id, kwh: Math.round(b.kwh * 100) / 100, start: b.start.toISOString(), end: b.end.toISOString() }))
}

/** The boosts without the one with this id: cancelling it, whether it has started or not, which takes any energy it had left out of the plan. */
export const withoutBoost = (boosts, id) => (Array.isArray(boosts) ? boosts : []).filter(b => b.id !== id)

/**
 * The days the date pickers offer: today to the last day the 7-day prediction covers (today + 7). A boost can be planned
 * that far ahead; one that runs past the end of that day is stored whole and counts only the part the prediction covers.
 * @returns {{ min: string, max: string }} 'YYYY-MM-DD'
 */
export const boostDateRange = (now = new Date(), timeZone = HOUSE_TIME_ZONE) => ({
  min: wallClock(now, timeZone).date,
  max: lastProjectionDay(now, timeZone)
})

/** A new boost's id. */
export const newBoostId = () => makeId()

/**
 * What is wrong with a boost, in sentence case, or '' when it is fine.
 * @param {{ kwh: number|null, start: Date|null, end: Date|null }} boost
 */
export function validateBoost(boost, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const kwh = finiteNumberOrNull(boost?.kwh)
  if (kwh === null || kwh <= 0) return `Enter how many kWh you'll use.`
  if (kwh > MAX_BOOST_KWH) return `The energy can be at most ${MAX_BOOST_KWH} kWh.`
  const { start, end } = boost
  if (!(start instanceof Date) || isNaN(start) || !(end instanceof Date) || isNaN(end)) return 'Choose a start and an end.'
  if (end <= start) return 'The end must be after the start.'
  if ((end - start) / HOUR_MS > MAX_BOOST_HOURS) return `A ${BOOST_WORD} can last at most ${MAX_BOOST_HOURS} hours.`
  if (end <= now) return 'The end must be in the future.'
  // It may run past the end of the last day (the part beyond is stored and counts once the prediction reaches it), but must start inside
  const last = localDayWindow(lastProjectionDay(now, timeZone), timeZone)
  if (last && start >= last.end) return `The start can't be after the last day the prediction covers.`
  return ''
}

// ----- Times: the form holds a date and a time on the house's wall clock; the settings hold instants -----

/** The instant a wall-clock date ('YYYY-MM-DD') and time ('HH:mm') are in the house's zone, or null when unreadable. */
export function wallTimeToInstant(dateKey, time, timeZone = HOUSE_TIME_ZONE) {
  const date = /^(\d{4})-(\d{2})-(\d{2})$/.exec(String(dateKey ?? ''))
  const clock = /^([01]\d|2[0-3]):([0-5]\d)$/.exec(String(time ?? ''))
  if (!date || !clock) return null
  const target = Date.UTC(Number(date[1]), Number(date[2]) - 1, Number(date[3]), Number(clock[1]), Number(clock[2]))
  let guess = target
  // The zone's offset depends on the instant, so move the guess by how far its wall clock is from the one asked for.
  for (let i = 0; i < 3; i++) {
    const wall = wallClock(new Date(guess), timeZone)
    const [y, m, d] = wall.date.split('-').map(Number)
    const seen = Date.UTC(y, m - 1, d, wall.hour, wall.minute)
    if (seen === target) break
    guess += target - seen
  }
  return new Date(guess)
}

const pad = (n) => String(n).padStart(2, '0')

/** An instant as the form holds it: { date: 'YYYY-MM-DD', time: 'HH:mm' } on the house's clock. */
export function instantToWallFields(instant, timeZone = HOUSE_TIME_ZONE) {
  const wall = wallClock(instant, timeZone)
  return { date: wall.date, time: `${pad(wall.hour)}:${pad(wall.minute)}` }
}

/** A blank boost as the form holds it, starting at the next whole hour (today, unless that is tomorrow) and lasting an hour. */
export function defaultBoostForm(now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const start = new Date((Math.floor(now.getTime() / HOUR_MS) + 1) * HOUR_MS)
  const end = new Date(start.getTime() + HOUR_MS)
  const from = instantToWallFields(start, timeZone)
  const to = instantToWallFields(end, timeZone)
  return { id: '', kwh: '2', startDate: from.date, startTime: from.time, endDate: to.date, endTime: to.time }
}

/** A boost as the form holds it. */
export function boostToForm(boost, timeZone = HOUSE_TIME_ZONE) {
  const from = instantToWallFields(boost.start, timeZone)
  const to = instantToWallFields(boost.end, timeZone)
  return { id: boost.id, kwh: String(boost.kwh), startDate: from.date, startTime: from.time, endDate: to.date, endTime: to.time }
}

/** The form as a boost, with null for anything not filled in or not a time. */
export function formToBoost(form, timeZone = HOUSE_TIME_ZONE) {
  return {
    id: form.id || '',
    kwh: finiteNumberOrNull(form.kwh),
    start: wallTimeToInstant(form.startDate, form.startTime, timeZone),
    end: wallTimeToInstant(form.endDate, form.endTime, timeZone)
  }
}

// ----- Describing -----

const WEEKDAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat']
const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec']

const dateKeyPlusOne = (dateKey) => {
  const [y, m, d] = dateKey.split('-').map(Number)
  const next = new Date(Date.UTC(y, m - 1, d + 1))
  return `${next.getUTCFullYear()}-${pad(next.getUTCMonth() + 1)}-${pad(next.getUTCDate())}`
}

/** 'today', 'tomorrow', or 'Thu 3 Dec' for a wall-clock date, as seen on the day `todayKey`. */
function dayWord(dateKey, todayKey) {
  if (dateKey === todayKey) return 'today'
  if (dateKey === dateKeyPlusOne(todayKey)) return 'tomorrow'
  const [y, m, d] = dateKey.split('-').map(Number)
  return `${WEEKDAYS[new Date(Date.UTC(y, m - 1, d)).getUTCDay()]} ${d} ${MONTHS[m - 1]}`
}

const trimNumber = (n) => String(Math.round(n * 10) / 10)

const capitalise = (text) => text.charAt(0).toUpperCase() + text.slice(1)

/**
 * The energy, as the list shows it: "4 kWh" (or "2.5 kWh").
 */
export const boostEnergyText = (boost) => `${trimNumber(boost.kwh)} kWh`

/**
 * When a boost is, e.g. "Today 16:00–18:00", "Tomorrow 07:00–07:30", "Thu 3 Dec 18:00–20:00", or across midnight
 * "Today 23:00 to tomorrow 01:00".
 * @param {Function} formatTime turns 'HH:mm' into the user's time format
 */
export function describeBoostWindow(boost, formatTime = t => t, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const today = wallClock(now, timeZone).date
  const from = instantToWallFields(boost.start, timeZone)
  const to = instantToWallFields(boost.end, timeZone)
  if (from.date === to.date) return `${capitalise(dayWord(from.date, today))} ${formatTime(from.time)}–${formatTime(to.time)}`
  return `${capitalise(dayWord(from.date, today))} ${formatTime(from.time)} to ${dayWord(to.date, today)} ${formatTime(to.time)}`
}

/** 'upcoming' before it starts, 'underway' while it runs, 'ended' after. */
export function boostStatus(boost, now = new Date()) {
  if (boost.end <= now) return 'ended'
  return boost.start > now ? 'upcoming' : 'underway'
}

/** The energy a boost still has to use at `now`: all of it before it starts, its remaining share while it runs, none after. */
export function remainingKwh(boost, now = new Date()) {
  const from = Math.max(now.getTime(), boost.start.getTime())
  const left = boost.end.getTime() - from
  if (left <= 0) return 0
  return boost.kwh * (left / (boost.end.getTime() - boost.start.getTime()))
}

// ----- On the charts -----

/**
 * The part of each boost that falls on one local day, as minutes of that day for the day chart's x axis, as the VPP
 * bands are (a boost across midnight is cut at both ends).
 * @returns {Array<{ id, kwh, startMinutes, endMinutes, start, end }>}
 */
export function boostBandsForDay(boosts, dateKey, timeZone = HOUSE_TIME_ZONE) {
  if (!Array.isArray(boosts) || !dateKey) return []
  return boosts.flatMap(b =>
    vppBandsForDay([{ start: b.start, end: b.end }], dateKey, timeZone)
      .map(band => ({ id: b.id, kwh: b.kwh, startMinutes: band.startMinutes, endMinutes: band.endMinutes, start: b.start, end: b.end }))
  )
}

/**
 * One line of the page's notice for a boost, e.g. "Usage boost: 4 kWh, today 16:00–18:00" (an upcoming or running one).
 */
export function boostNoticeText(boost, formatTime = t => t, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const when = describeBoostWindow(boost, formatTime, now, timeZone)
  const lower = /^(Today|Tomorrow)/.test(when) ? when.charAt(0).toLowerCase() + when.slice(1) : when
  return `Usage ${BOOST_WORD}: ${boostEnergyText(boost)}, ${lower}${boostStatus(boost, now) === 'underway' ? ' (under way)' : ''}`
}
