// "Planned usage" (owner, 2026-12-02 as "usage boosts"; renamed 2026-12-14: "the usage entries are not boosts, they are planned
// usage"): tell the battery planner about extra electricity you will use at a known time, such as "4 kWh between 16:00 and
// 18:00 today" for cooking. Like a heating boost it is a one-off that ends by itself.
// Saved in the device settings as `battery.usageBoosts` (the key keeps its old name), inside the one list that also holds the
// battery boosts (utils/batteryOverrides.js), as
//
//   { id, kind?: 'usage', kwh: number, start: ISO instant, end: ISO instant, name?: string }
//
// `name` (since 2026-12-14) is what the owner calls it, "Oven": trimmed, at most 20 characters, left out when there is none.
// An entry saved before names, or with no kind, is planned usage with no name. Whether it was entered as power for a time
// or as energy is not stored: only `kwh` and the two times.
//
// The NetDaemon app adds each entry's energy, spread evenly over the time, to the forecast house use of the half hours
// it covers (one already under way counts only what is left of it), in the Auto plan and in the 7-day prediction
// alike, and counts it as house draw when it plans for a VPP event. Only Auto zones plan around it; the prediction
// includes it whatever the zones.
//
// Everything on the page is on the house's wall clock in Europe/London, never the browser's own zone. The pure rules for the
// Planned usage dialog and button (the form, kW x hours, the summary, the labels) are in utils/plannedUsage.js.

import { HOUSE_TIME_ZONE, parseInstant, vppBandsForDay, wallClock } from './vppEvents.js'
import { localDayWindow } from './batteryDecisions.js'
import { dateKeyPlus } from './projection.js'
import { PLANNED_USAGE_LABEL, PLANNED_USAGE_WORD } from './boostWord.js'

// What the page calls these lives in boostWord.js, so renaming is a change in one place.
export { PLANNED_USAGE_LABEL, PLANNED_USAGE_WORD }

/** The most one entry may be, well past a day of cooking. */
export const MAX_BOOST_KWH = 100

/** An entry lasts at most a day: it is for a short while, not a change in habits (that is what average use is for). */
export const MAX_BOOST_HOURS = 24

/** How far ahead an entry may be planned (owner, 2026-12-15: up to a year). */
export const YEAR_AHEAD_DAYS = 365

/** How long an entry is kept after it ends, so it shows in the Past list and on past days' charts (owner, 2026-12-15: a year). */
export const PAST_KEEP_DAYS = 365

const DAY_MS = 86400000

/** Whether an entry is still worth keeping at `now`: it has not ended, or ended within the last PAST_KEEP_DAYS days. */
export const isKept = (entry, now = new Date()) =>
  !!entry && entry.end instanceof Date && entry.end.getTime() > now.getTime() - PAST_KEEP_DAYS * DAY_MS

/** The longest a name may be. */
export const MAX_NAME_LENGTH = 20

/** A name as it is kept: trimmed, cut to the most it may be, and '' when there is none (or it is not text). */
export const cleanName = (name) => (typeof name === 'string' ? name.trim().slice(0, MAX_NAME_LENGTH).trim() : '')

/**
 * Whether an entry of the one list is planned usage: a missing, empty or 'usage' kind. The others are the battery boosts
 * (charge, hold, discharge, don't export).
 */
export const isPlannedUsage = (entry) =>
  !!entry && typeof entry === 'object' && (entry.kind == null || entry.kind === '' || entry.kind === 'usage')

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
 * @returns {Array<{ id: string, kwh: number, start: Date, end: Date, name: string }>} `name` is '' when there is none
 */
export function normaliseUsageBoosts(raw) {
  if (!Array.isArray(raw)) return []
  return raw
    .map(b => {
      // The one list also holds the battery boosts (utils/batteryOverrides.js): only a missing kind or 'usage' is planned usage
      if (!isPlannedUsage(b)) return null
      const kwh = finiteNumberOrNull(b.kwh)
      const start = parseInstant(b.start)
      const end = parseInstant(b.end)
      if (kwh === null || kwh <= 0 || !start || !end || end <= start) return null
      return { id: typeof b.id === 'string' && b.id ? b.id : makeId(), kwh, start, end, name: cleanName(b.name) }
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
 * What to save: the boosts that have not ended or ended within the last 365 days, in the shape the API takes. Ended ones are kept
 * for a year (owner, 2026-12-15, so the dialog can list them under Past and past days' charts can show them); older ones are dropped
 * on save, and the Functions app drops them from what it stores too.
 */
export function usageBoostsForSave(boosts, now = new Date()) {
  return (Array.isArray(boosts) ? boosts : [])
    .filter(b => b && b.start instanceof Date && isKept(b, now))
    .sort((a, b) => a.start - b.start || a.end - b.end)
    .map(b => {
      const saved = { id: b.id, kwh: Math.round(b.kwh * 100) / 100, start: b.start.toISOString(), end: b.end.toISOString() }
      // Every save of the one list passes through here, the Boost dialog's too, so a name must be kept or it is wiped
      const name = cleanName(b.name)
      if (name) saved.name = name
      return saved
    })
}

/** The boosts without the one with this id: cancelling it, whether it has started or not, which takes any energy it had left out of the plan. */
export const withoutBoost = (boosts, id) => (Array.isArray(boosts) ? boosts : []).filter(b => b.id !== id)

/**
 * The days the date pickers offer: today to today + 365. One that starts after the last day the 7-day prediction covers is stored
 * and counts once the prediction reaches it (the list says "Beyond the plan for now").
 * @returns {{ min: string, max: string }} 'YYYY-MM-DD'
 */
export const boostDateRange = (now = new Date(), timeZone = HOUSE_TIME_ZONE) => {
  const today = wallClock(now, timeZone).date
  return { min: today, max: dateKeyPlus(today, YEAR_AHEAD_DAYS) }
}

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
  if ((end - start) / HOUR_MS > MAX_BOOST_HOURS) return `${PLANNED_USAGE_LABEL} can last at most ${MAX_BOOST_HOURS} hours.`
  if (end <= now) return 'The end must be in the future.'
  // It may be planned up to a year ahead; what is past the 7-day prediction is stored and counts once the prediction reaches it
  const last = localDayWindow(boostDateRange(now, timeZone).max, timeZone)
  if (last && start >= last.end) return `The start can't be more than a year ahead.`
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
export function dayWord(dateKey, todayKey) {
  if (dateKey === todayKey) return 'today'
  if (dateKey === dateKeyPlusOne(todayKey)) return 'tomorrow'
  const [y, m, d] = dateKey.split('-').map(Number)
  // A year ahead or behind needs its year, or "Fri 4 Dec" could be either
  const year = String(todayKey).slice(0, 4) === String(y) ? '' : ` ${y}`
  return `${WEEKDAYS[new Date(Date.UTC(y, m - 1, d)).getUTCDay()]} ${d} ${MONTHS[m - 1]}${year}`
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
 * @returns {Array<{ id, kwh, name, startMinutes, endMinutes, start, end }>} `name` is '' when the entry has none
 */
export function boostBandsForDay(boosts, dateKey, timeZone = HOUSE_TIME_ZONE) {
  if (!Array.isArray(boosts) || !dateKey) return []
  return boosts.flatMap(b =>
    vppBandsForDay([{ start: b.start, end: b.end }], dateKey, timeZone)
      .map(band => ({ id: b.id, kwh: b.kwh, name: b.name || '', startMinutes: band.startMinutes, endMinutes: band.endMinutes, start: b.start, end: b.end }))
  )
}

/**
 * One line for an entry, e.g. "Oven: 4 kWh, today 16:00–18:00", or "Planned usage: ..." with no name (an upcoming or running one).
 */
export function boostNoticeText(boost, formatTime = t => t, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const when = describeBoostWindow(boost, formatTime, now, timeZone)
  const lower = /^(Today|Tomorrow)/.test(when) ? when.charAt(0).toLowerCase() + when.slice(1) : when
  return `${boost.name || PLANNED_USAGE_LABEL}: ${boostEnergyText(boost)}, ${lower}${boostStatus(boost, now) === 'underway' ? ' (under way)' : ''}`
}
