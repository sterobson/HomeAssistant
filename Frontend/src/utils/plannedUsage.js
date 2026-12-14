// The pure rules behind the battery page's "Planned usage" button and dialog (owner, 2026-12-14: the usage entries "are not boosts,
// they are planned usage"). The entries themselves (reading, saving, the 100 kWh and 24 hour limits, the bands on the day chart)
// are in utils/usageBoosts.js; this file is what the dialog adds on top:
//
//   - the form: an optional name, then either "Power for a time" (kW and how long) or "Energy over a time" (kWh and how long),
//     then a day and a time to start. Only `kwh`, `start`, `end` and `name` are stored, so how it was entered is not: an entry
//     opened for editing always comes up as "Energy over a time", with the duration worked out from its two times
//   - kW x hours to kWh, the live summary line, the labels (on the chart, the button and the list), and the button's text
//
// Everything is on the house's wall clock in Europe/London, as the rest of the page is.

import { HOUSE_TIME_ZONE, wallClock } from './vppEvents.js'
import {
  MAX_BOOST_HOURS,
  MAX_BOOST_KWH,
  MAX_NAME_LENGTH,
  PLANNED_USAGE_LABEL,
  PLANNED_USAGE_WORD,
  boostStatus,
  cleanName,
  dayWord,
  describeBoostWindow,
  instantToWallFields,
  isPlannedUsage,
  remainingKwh,
  validateBoost,
  wallTimeToInstant
} from './usageBoosts.js'
import { describeInstant } from './batteryOverrides.js'

export { isPlannedUsage, MAX_NAME_LENGTH, PLANNED_USAGE_LABEL, PLANNED_USAGE_WORD }

const MINUTE_MS = 60000
const HOUR_MS = 3600000

const finiteOrNull = (value) => {
  if (value === '' || value == null) return null
  const n = Number(value)
  return Number.isFinite(n) ? n : null
}

const round2 = (n) => Math.round(n * 100) / 100

/** Energy as the page writes it, to two decimal places and no more than it needs: "2", "0.75", "2.5". */
export const formatKwh = (kwh) => String(round2(kwh))

/** kW for a number of hours as kWh, to two decimal places (what is stored). Null when either is missing or not above 0, or it rounds to nothing. */
export function kwhFromPower(kw, hours) {
  const power = finiteOrNull(kw)
  const time = finiteOrNull(hours)
  if (power === null || time === null || power <= 0 || time <= 0) return null
  const kwh = round2(power * time)
  return kwh > 0 ? kwh : null
}

/** A length of time as "45 min", "1 h" or "1 h 30 min". */
export function durationText(totalMinutes) {
  const minutes = Math.round(totalMinutes)
  const h = Math.floor(minutes / 60)
  const m = minutes % 60
  if (h === 0) return `${m} min`
  return m === 0 ? `${h} h` : `${h} h ${m} min`
}

// ----- Names and labels -----

/** The name of an entry as it is shown, '' when it has none. */
export const plannedUsageName = (entry) => cleanName(entry?.name)

/** What an entry is called: its name, or "Planned usage". */
export const plannedUsageLabel = (entry) => plannedUsageName(entry) || PLANNED_USAGE_LABEL

/** The label on the day chart's band: "Oven 2 kWh", or "Planned usage 2 kWh" with no name. */
export const plannedUsageBandLabel = (band) => `${plannedUsageLabel(band)} ${formatKwh(band.kwh)} kWh`

/** The headline of a row in the dialog's list: "Oven: 2 kWh", "Planned usage: 2 kWh". */
export const plannedUsageHeadline = (entry) => `${plannedUsageLabel(entry)}: ${formatKwh(entry.kwh)} kWh`

// ----- The form -----

/** The two ways to enter it. */
export const PLANNED_MODES = ['power', 'energy']

/**
 * A blank form: no name, "Power for a time" with 2 kW for an hour, starting at the next whole hour today (or tomorrow late in
 * the evening). The energy field starts at 2 as well, for when the other choice is picked.
 */
export function defaultPlannedForm(now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const start = instantToWallFields(new Date((Math.floor(now.getTime() / HOUR_MS) + 1) * HOUR_MS), timeZone)
  return { id: '', name: '', mode: 'power', power: '2', energy: '2', durationHours: '1', durationMinutes: '0', date: start.date, time: start.time }
}

/**
 * An entry as the form holds it. It is always "Energy over a time", the way entries were entered before there was a choice, with
 * the duration taken from its two times (to the minute).
 */
export function plannedToForm(entry, timeZone = HOUSE_TIME_ZONE) {
  const start = instantToWallFields(entry.start, timeZone)
  const minutes = Math.max(0, Math.round((entry.end.getTime() - entry.start.getTime()) / MINUTE_MS))
  return {
    id: entry.id,
    name: plannedUsageName(entry),
    mode: 'energy',
    power: '2',
    energy: String(round2(entry.kwh)),
    durationHours: String(Math.floor(minutes / 60)),
    durationMinutes: String(minutes % 60),
    date: start.date,
    time: start.time
  }
}

/** The form's duration in minutes, or null when it is not a number or not above 0. */
export function formMinutes(form) {
  const hours = form.durationHours === '' || form.durationHours == null ? 0 : finiteOrNull(form.durationHours)
  const minutes = form.durationMinutes === '' || form.durationMinutes == null ? 0 : finiteOrNull(form.durationMinutes)
  if (hours === null || minutes === null || hours < 0 || minutes < 0) return null
  const total = hours * 60 + minutes
  return total > 0 ? total : null
}

/**
 * The form as what is stored: { id, name, kwh, start, end }, with null for anything not filled in or not a time. `kwh` is the
 * energy as entered, or the power times the hours, to two decimal places.
 */
export function formToPlanned(form, timeZone = HOUSE_TIME_ZONE) {
  const minutes = formMinutes(form)
  const start = wallTimeToInstant(form.date, form.time, timeZone)
  let kwh = null
  if (form.mode === 'power') {
    kwh = minutes === null ? null : kwhFromPower(form.power, minutes / 60)
  } else {
    const energy = finiteOrNull(form.energy)
    kwh = energy === null || round2(energy) <= 0 ? null : round2(energy)
  }
  return {
    id: form.id || '',
    name: cleanName(form.name),
    kwh,
    start,
    end: start && minutes !== null ? new Date(start.getTime() + minutes * MINUTE_MS) : null
  }
}

/**
 * What is wrong with the form, in sentence case, or '' when it is fine. `isNew` is whether it adds an entry rather than edits one:
 * a new one may not start in the past, but one already under way can still be changed.
 */
export function validatePlannedForm(form, { isNew = true, now = new Date(), timeZone = HOUSE_TIME_ZONE } = {}) {
  if (String(form.name ?? '').trim().length > MAX_NAME_LENGTH) return `The name can be at most ${MAX_NAME_LENGTH} characters.`
  const power = form.mode === 'power'
  const given = finiteOrNull(power ? form.power : form.energy)
  if (given === null || given <= 0) return power ? 'Enter the power in kW, more than 0.' : 'Enter the energy in kWh, more than 0.'
  if (!power && given > MAX_BOOST_KWH) return `The energy can be at most ${MAX_BOOST_KWH} kWh.`
  const minutes = formMinutes(form)
  if (minutes === null) return power ? 'Enter how long it runs for, more than 0.' : 'Enter how long it takes, more than 0.'
  if (minutes > MAX_BOOST_HOURS * 60) return `${PLANNED_USAGE_LABEL} can last at most ${MAX_BOOST_HOURS} hours.`
  const planned = formToPlanned(form, timeZone)
  if (planned.kwh === null) return power ? 'That works out at less than 0.01 kWh.' : 'The energy must be at least 0.01 kWh.'
  if (planned.kwh > MAX_BOOST_KWH) return `${formatKwh(planned.kwh)} kWh is too much: planned usage can be at most ${MAX_BOOST_KWH} kWh.`
  if (!planned.start) return 'Choose a day and a time to start.'
  // A start within the current minute is not "in the past": the time picker has no seconds
  if (isNew && planned.start.getTime() < Math.floor(now.getTime() / MINUTE_MS) * MINUTE_MS) return `The start can't be in the past.`
  return validateBoost(planned, now, timeZone)
}

// ----- Describing -----

/** When it runs, for a sentence: "today 18:00 to 19:00", "today 23:00 to tomorrow 01:00", "Thu 3 Dec 18:00 to 19:00". */
export function plannedWindowText(entry, formatTime = t => t, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const today = wallClock(now, timeZone).date
  const from = instantToWallFields(entry.start, timeZone)
  const to = instantToWallFields(entry.end, timeZone)
  if (from.date === to.date) return `${dayWord(from.date, today)} ${formatTime(from.time)} to ${formatTime(to.time)}`
  return `${dayWord(from.date, today)} ${formatTime(from.time)} to ${dayWord(to.date, today)} ${formatTime(to.time)}`
}

/** The sentence about what the plan does with it: only Auto zones plan around planned usage. */
export const plannedPlanNote = (hasAutoZone) =>
  hasAutoZone
    ? 'The battery plan keeps charge for it.'
    : `Only Auto zones plan around ${PLANNED_USAGE_WORD}; the prediction still includes it.`

/**
 * The live line under the form: "Oven: 2 kWh, today 18:00 to 19:00. The battery plan keeps charge for it." From power it also says
 * how the energy came about: "Oven: 3 kWh (2 kW for 1 h 30 min), today 18:00 to 19:30. ...". '' while the form cannot be made
 * into an entry.
 */
export function plannedSummaryText(form, { hasAutoZone = false, formatTime = t => t, now = new Date(), timeZone = HOUSE_TIME_ZONE } = {}) {
  const planned = formToPlanned(form, timeZone)
  if (planned.kwh === null || !planned.start || !planned.end) return ''
  const head = planned.name ? `${planned.name}: ` : ''
  const how = form.mode === 'power' ? ` (${formatKwh(Number(form.power))} kW for ${durationText(formMinutes(form))})` : ''
  return `${head}${formatKwh(planned.kwh)} kWh${how}, ${plannedWindowText(planned, formatTime, now, timeZone)}. ${plannedPlanNote(hasAutoZone)}`
}

/** The second line of a row in the dialog's list: "Today 18:00–19:00", and for one under way how much of it is left. */
export function plannedWindowLine(entry, formatTime = t => t, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  return describeBoostWindow(entry, formatTime, now, timeZone)
}

/** "Under way: 1.5 kWh still to use" for one that has started, '' otherwise. */
export function plannedStatusText(entry, now = new Date()) {
  if (boostStatus(entry, now) !== 'underway') return ''
  return `Under way: ${formatKwh(remainingKwh(entry, now))} kWh still to use`
}

// ----- Changing the one list -----

/**
 * The one list (every kind) with this entry added, or, where an entry has its id, replaced. The other kinds are untouched: the dialog
 * is handed the whole list to save and must hand it all back. Returns { list, notes } as `changeBoosts` wants.
 */
export function withPlannedUsage(list, entry, now = new Date()) {
  const kept = (Array.isArray(list) ? list : []).filter(o => o.id !== entry.id)
  const added = { id: entry.id, kind: 'usage', kwh: entry.kwh, start: entry.start, end: entry.end, name: cleanName(entry.name), targetPercent: null, created: now }
  return { list: [...kept, added].sort((a, b) => a.start - b.start || a.end - b.end), notes: [] }
}

// ----- The Planned usage button -----

/**
 * What the page's "Planned usage" button shows, as the Boost button does for the battery boosts, so it takes no row of its own:
 *   detail       the short text after the words: "" when nothing is planned, else the first, "Oven 18:00" (or "Oven until 19:00" once under
 *                way); an unnamed one is called by its energy, "2 kWh 18:00", since the word "Planned usage" is already on the button
 *   shortDetail  the same for a phone, where there is little room: "Oven 18:00", "Oven now"
 *   others       how many more there are ("+N" on the button)
 *   count        how many are under way or still to come
 *   active       whether one is under way (the button's outline is solid), as against only waiting (dashed)
 *   title        every one, a line each, for the tooltip and a screen reader
 * Entries under way come first, then those to come, soonest first; one that has ended is not counted.
 * @param {Array} entries planned usage as normaliseUsageBoosts reads it
 */
export function plannedUsageButtonSummary(entries, now = new Date(), formatTime = t => t, timeZone = HOUSE_TIME_ZONE) {
  const live = (Array.isArray(entries) ? entries : []).filter(e => e && e.end > now)
  const underway = live.filter(e => e.start <= now).sort((a, b) => a.start - b.start)
  const later = live.filter(e => e.start > now).sort((a, b) => a.start - b.start)
  const all = [...underway, ...later]
  if (all.length === 0) {
    return { detail: '', shortDetail: '', others: 0, count: 0, active: false, title: `${PLANNED_USAGE_LABEL}: tell the battery plan about extra electricity you will use` }
  }
  const first = all[0]
  const short = plannedUsageName(first) || `${formatKwh(first.kwh)} kWh`
  const running = first.start <= now
  const detail = running ? `${short} until ${describeInstant(first.end, formatTime, now, timeZone)}` : `${short} ${describeInstant(first.start, formatTime, now, timeZone)}`
  const shortDetail = running ? `${short} now` : detail
  const lines = all.map(e => {
    const line = `${plannedUsageHeadline(e)}, ${plannedWindowText(e, formatTime, now, timeZone)}`
    return e.start <= now ? `${line} (under way)` : line
  })
  return { detail, shortDetail, others: all.length - 1, count: all.length, active: underway.length > 0, title: lines.join('\n') }
}
