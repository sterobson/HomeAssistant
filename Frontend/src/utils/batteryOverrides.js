// Battery boosts (owner, 2026-12-02: "these should be merged with the boosts"): one list, saved in the device settings as
// `battery.usageBoosts`, holding every kind of boost:
//
//   { id, kind?: 'usage' | 'charge' | 'hold' | 'discharge' | 'noExport', start: ISO instant, end: ISO instant,
//     kwh (usage only), targetPercent? (charge, discharge), created?: ISO instant }
//
// A missing kind is a usage boost, so boosts saved before there were kinds keep working. The usage boost (utils/usageBoosts.js)
// is extra use the planner allows for; the others, which this file calls *action boosts* (the code's first name for them was
// "overrides"), take over the battery between the two times. The NetDaemon app follows an action boost over the zones, the Auto
// plan and a VPP export event, and re-plans at once. Usage boosts may overlap anything and add up. Of the action boosts, charge,
// hold and discharge are alternatives (only one can be in force at a time); "don't export" goes with charge and hold but not
// with discharge. Where two action boosts conflict the newer one wins: the app picks by `created`, and the page, when you add one,
// trims or replaces the older one and says so (addOverride), so the list never holds two that disagree.
//
// Everything on the page is on the house's wall clock in Europe/London, never the browser's own zone.

import { HOUSE_TIME_ZONE, parseInstant, vppBandsForDay, wallClock } from './vppEvents.js'
import { localDayWindow } from './batteryDecisions.js'
import { lastProjectionDay } from './projection.js'
import {
  boostEnergyText,
  instantToWallFields,
  normaliseUsageBoosts,
  remainingKwh,
  usageBoostsForSave,
  validateBoost,
  wallTimeToInstant
} from './usageBoosts.js'

/** What the page calls these, apart from the heating page's boosts: "battery boost". */
export const BATTERY_BOOST_WORD = 'battery boost'
export const BATTERY_BOOST_WORD_PLURAL = 'battery boosts'

/** The action kinds: the ones that take over the battery. */
export const OVERRIDE_KINDS = ['charge', 'hold', 'discharge', 'noExport']

/** Every kind in the one list, the usage boost first. */
export const BOOST_KINDS = ['usage', ...OVERRIDE_KINDS]

export const isActionKind = (kind) => OVERRIDE_KINDS.includes(kind)

/** What the kinds are called on buttons and in the list. */
export const KIND_LABELS = {
  usage: 'Usage boost',
  charge: 'Charge now',
  hold: 'Hold',
  discharge: 'Discharge now',
  noExport: `Don't export`
}

/** One line on what each kind does, for the editor. */
export const KIND_HELP = {
  usage: 'Extra electricity you will use, such as cooking, spread evenly over the time. The plan allows for it. It can overlap anything.',
  charge: 'Force the battery to charge, from solar first and then the grid, up to the level you choose.',
  hold: 'Stop the battery: it neither charges nor discharges, so the house runs from solar and the grid.',
  discharge: 'Force the battery to discharge to the house and the grid, down to the level you choose.',
  noExport: 'The battery sends nothing to the grid and does not put solar to the grid first. Everything else carries on.'
}

const MINUTE_MS = 60000
const HOUR_MS = 3600000

let counter = 0
export const newOverrideId = () => {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') return crypto.randomUUID()
  counter += 1
  return `override-${Date.now().toString(36)}-${counter}-${Math.random().toString(36).slice(2, 8)}`
}

const finiteOrNull = (value) => {
  if (value === '' || value == null) return null
  const n = Number(value)
  return Number.isFinite(n) ? n : null
}

const takesTarget = (kind) => kind === 'charge' || kind === 'discharge'

/**
 * The overrides as the settings hold them, made safe: anything unreadable (an unknown kind, a time that is not a time, an
 * end not after the start, a target outside 0-100) is dropped, and they are in start order.
 * @returns {Array<{ id: string, kind: string, start: Date, end: Date, targetPercent: number|null, created: Date }>}
 */
export function normaliseOverrides(raw) {
  if (!Array.isArray(raw)) return []
  return raw
    .map(o => {
      if (!o || typeof o !== 'object' || !OVERRIDE_KINDS.includes(o.kind)) return null
      const start = parseInstant(o.start)
      const end = parseInstant(o.end)
      if (!start || !end || end <= start) return null
      let targetPercent = null
      if (takesTarget(o.kind) && o.targetPercent != null && o.targetPercent !== '') {
        targetPercent = finiteOrNull(o.targetPercent)
        if (targetPercent === null || targetPercent < 0 || targetPercent > 100) return null
      }
      return {
        id: typeof o.id === 'string' && o.id ? o.id : newOverrideId(),
        kind: o.kind,
        start,
        end,
        targetPercent,
        created: parseInstant(o.created) || start
      }
    })
    .filter(Boolean)
    .sort((a, b) => a.start - b.start || a.end - b.end)
}

/**
 * Every boost in the settings' one list, usage and action kinds together, made safe and in start order. A usage boost has
 * `kind: 'usage'` and `kwh`; an action boost its kind and `targetPercent`.
 */
export function normaliseBoosts(raw) {
  if (!Array.isArray(raw)) return []
  const usage = normaliseUsageBoosts(raw).map(b => ({ ...b, kind: 'usage', targetPercent: null, created: b.start }))
  return [...usage, ...normaliseOverrides(raw)].sort((a, b) => a.start - b.start || a.end - b.end)
}

/**
 * What to save: the boosts of every kind that have not ended, in the shape the API takes, as the one list. A finished boost is not
 * kept, no history; the Functions app drops ended ones of any kind from what it stores too.
 */
export function boostsForSave(boosts, now = new Date()) {
  const list = Array.isArray(boosts) ? boosts : []
  return [
    ...usageBoostsForSave(list.filter(b => b.kind === 'usage'), now).map(b => ({ kind: 'usage', ...b })),
    ...overridesForSave(list.filter(b => isActionKind(b.kind)), now)
  ]
}

/** The overrides that have not ended at `now`. */
export const currentOverrides = (overrides, now = new Date()) =>
  (Array.isArray(overrides) ? overrides : []).filter(o => o.end > now)

/**
 * What to save: the overrides that have not ended, in the shape the API takes. A finished one is not kept, no history (owner,
 * 2026-12-02); the Functions app drops ended ones from what it stores too.
 */
export function overridesForSave(overrides, now = new Date()) {
  return currentOverrides(overrides, now)
    .filter(o => o && isActionKind(o.kind) && o.end instanceof Date && o.start instanceof Date)
    .sort((a, b) => a.start - b.start || a.end - b.end)
    .map(o => {
      const saved = { id: o.id, kind: o.kind, start: o.start.toISOString(), end: o.end.toISOString(), created: (o.created || o.start).toISOString() }
      if (takesTarget(o.kind) && o.targetPercent != null) saved.targetPercent = Math.round(o.targetPercent * 10) / 10
      return saved
    })
}

/** The overrides without the one with this id: cancelling it, whether or not it has started. */
export const withoutOverride = (overrides, id) => (Array.isArray(overrides) ? overrides : []).filter(o => o.id !== id)

/** 'upcoming' before it starts, 'underway' while it runs, 'ended' after. */
export function overrideStatus(o, now = new Date()) {
  if (o.end <= now) return 'ended'
  return o.start > now ? 'upcoming' : 'underway'
}

// ----- Which one is in force: the same rule as the app's BatteryOverrides.At -----

const newest = (list) => [...list].sort((a, b) => b.created - a.created || (a.id < b.id ? -1 : 1))[0] || null

/**
 * What is in force at `at`: { mode, noExport }. The newest of charge, hold and discharge is the mode, the newest "don't export"
 * is the other; where a discharge and a "don't export" meet, the newer wins.
 */
export function effectAt(overrides, at = new Date()) {
  const active = (Array.isArray(overrides) ? overrides : []).filter(o => isActionKind(o.kind) && o.start <= at && at < o.end)
  let noExport = newest(active.filter(o => o.kind === 'noExport'))
  const modes = [...active.filter(o => o.kind !== 'noExport')].sort((a, b) => b.created - a.created || (a.id < b.id ? -1 : 1))
  let mode = modes[0] || null
  if (mode && mode.kind === 'discharge' && noExport) {
    if (mode.created >= noExport.created) noExport = null
    else mode = modes.find(m => m.kind !== 'discharge') || null
  }
  return { mode, noExport }
}

// ----- Conflicts: the newest wins, and the page says which it replaced -----

/** Whether two overrides cannot both hold at the same time. */
export function kindsConflict(a, b) {
  // A usage boost uses energy and takes nothing over: it may overlap anything, and adds up
  if (!isActionKind(a) || !isActionKind(b)) return false
  if (a === 'noExport' && b === 'noExport') return true
  if (a === 'noExport') return b === 'discharge'
  if (b === 'noExport') return a === 'discharge'
  return true
}

const overlaps = (a, b) => a.start < b.end && b.start < a.end

/** The overrides in `list` that `incoming` would replace, trim or split: the ones that conflict with it in time. */
export const conflictingOverrides = (list, incoming) =>
  (Array.isArray(list) ? list : []).filter(o => o.id !== incoming.id && kindsConflict(o.kind, incoming.kind) && overlaps(o, incoming))

/**
 * Adds `incoming` to `list`, the newest winning: an existing override that conflicts with it in time is cut back to where
 * `incoming` starts, moved to where it ends, split around it, or dropped when it lies wholly inside. `incoming` is stamped as
 * created at `now`, so the app agrees about who wins. Says in words what happened to each ("Hold until 16:00 pauses for this, then
 * carries on"), as phrases to join into sentences.
 * @param {Function} describe turns an override into its wording (describeOverride)
 * @returns {{ list: Array, notes: string[] }}
 */
export function addOverride(list, incoming, now = new Date(), { describe = describeOverride, formatTime = t => t } = {}) {
  const result = []
  const notes = []
  const stamped = { ...incoming, created: now }
  for (const o of Array.isArray(list) ? list : []) {
    if (o.id === stamped.id) continue
    if (!kindsConflict(o.kind, stamped.kind) || !overlaps(o, stamped)) {
      result.push(o)
      continue
    }
    const before = o.start < stamped.start
    const after = o.end > stamped.end
    const label = describe(o, formatTime, now)
    if (before) result.push({ ...o, end: stamped.start })
    if (after) result.push({ ...o, id: before ? newOverrideId() : o.id, start: stamped.end })
    if (before && after) notes.push(`${label} pauses for this, then carries on`)
    else if (before) notes.push(`${label} ends when this starts`)
    else if (after) notes.push(`${label} starts again when this ends`)
    else notes.push(`${label} is replaced`)
  }
  result.push(stamped)
  return { list: result.sort((a, b) => a.start - b.start || a.end - b.end), notes }
}

// ----- Validating -----

const lastDayEnd = (now, timeZone) => localDayWindow(lastProjectionDay(now, timeZone), timeZone)?.end || null

/**
 * The days the date pickers offer: today to the last day the 7-day prediction covers (today + 7).
 * @returns {{ min: string, max: string }} 'YYYY-MM-DD'
 */
export const overrideDateRange = (now = new Date(), timeZone = HOUSE_TIME_ZONE) => ({
  min: wallClock(now, timeZone).date,
  max: lastProjectionDay(now, timeZone)
})

/**
 * What is wrong with an override, in sentence case, or '' when it is fine.
 * @param {{ kind: string, start: Date|null, end: Date|null, targetPercent: number|null }} o
 */
export function validateOverride(o, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  if (!o || !BOOST_KINDS.includes(o.kind)) return 'Choose what the boost should do.'
  if (o.kind === 'usage') return validateBoost(o, now, timeZone)
  const { start, end } = o
  if (!(start instanceof Date) || isNaN(start) || !(end instanceof Date) || isNaN(end)) return 'Choose a start and an end.'
  if (end <= start) return 'The end must be after the start.'
  if (end <= now) return 'The end must be in the future.'
  const limit = lastDayEnd(now, timeZone)
  if (limit && start >= limit) return `The start can't be after the last day the prediction covers.`
  if (limit && end > limit) return 'It can end at most 7 days ahead, at the end of the last day the prediction covers.'
  if (takesTarget(o.kind) && o.targetPercent != null && o.targetPercent !== '') {
    const target = finiteOrNull(o.targetPercent)
    if (target === null || target < 0 || target > 100) return 'The level must be between 0 and 100%.'
  }
  return ''
}

// ----- The quick actions -----

/** The next local midnight: the end of today on the house's clock. */
export function endOfToday(now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  return localDayWindow(wallClock(now, timeZone).date, timeZone).end
}

/** "Charge for 1 hour" (or any number of hours), starting now. */
export const chargeFor = (now = new Date(), hours = 1, targetPercent = null) =>
  ({ id: newOverrideId(), kind: 'charge', start: now, end: new Date(now.getTime() + hours * HOUR_MS), targetPercent, created: now })

/** "Hold until 16:00": until that time today, or tomorrow when it has already passed. Null when `time` is not a time. */
export function holdUntil(now = new Date(), time, timeZone = HOUSE_TIME_ZONE) {
  const today = wallClock(now, timeZone).date
  let end = wallTimeToInstant(today, time, timeZone)
  if (!end) return null
  if (end <= now) {
    const tomorrow = wallClock(new Date(endOfToday(now, timeZone).getTime() + 2 * HOUR_MS), timeZone).date
    end = wallTimeToInstant(tomorrow, time, timeZone)
  }
  return end ? { id: newOverrideId(), kind: 'hold', start: now, end, targetPercent: null, created: now } : null
}

/** "No export today": from now to the end of today. */
export const noExportToday = (now = new Date(), timeZone = HOUSE_TIME_ZONE) =>
  ({ id: newOverrideId(), kind: 'noExport', start: now, end: endOfToday(now, timeZone), targetPercent: null, created: now })

/** The next whole hour after `now`, as 'HH:mm' on the house's clock: where "Hold until" starts its time picker. */
export function nextWholeHour(now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  return instantToWallFields(new Date((Math.floor(now.getTime() / HOUR_MS) + 1) * HOUR_MS), timeZone).time
}

// ----- The editor's form: dates and times on the house's clock -----

/**
 * A blank boost as the form holds it. A usage boost, the default, starts at the next whole hour and lasts an hour (as it always
 * has); an action boost starts now. Either lasts an hour.
 */
export function defaultOverrideForm(now = new Date(), timeZone = HOUSE_TIME_ZONE, kind = 'usage') {
  const startsNow = kind !== 'usage'
  const from = startsNow ? now : new Date((Math.floor(now.getTime() / HOUR_MS) + 1) * HOUR_MS)
  const start = instantToWallFields(from, timeZone)
  const end = instantToWallFields(new Date(from.getTime() + HOUR_MS), timeZone)
  return {
    id: '', kind, kwh: '2', startMode: startsNow ? 'now' : 'later', startDate: start.date, startTime: start.time,
    endMode: 'for', durationHours: '1', durationMinutes: '0', endDate: end.date, endTime: end.time, target: ''
  }
}

/** A new form's start when its kind changes: a usage boost at the next whole hour, an action boost now. Everything else is kept. */
export function formForKind(form, kind, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const fresh = defaultOverrideForm(now, timeZone, kind)
  return { ...form, kind, startMode: fresh.startMode, startDate: fresh.startDate, startTime: fresh.startTime, endDate: fresh.endDate, endTime: fresh.endTime }
}

/** An override as the form holds it (a running one keeps its own start, so "now" is not offered for it). */
export function overrideToForm(o, timeZone = HOUSE_TIME_ZONE) {
  const start = instantToWallFields(o.start, timeZone)
  const end = instantToWallFields(o.end, timeZone)
  return {
    id: o.id, kind: o.kind, kwh: o.kind === 'usage' ? String(o.kwh) : '2', startMode: 'later', startDate: start.date, startTime: start.time,
    endMode: 'until', durationHours: '1', durationMinutes: '0', endDate: end.date, endTime: end.time,
    target: o.targetPercent == null ? '' : String(o.targetPercent)
  }
}

/** The form as an override, with null for anything not filled in or not a time. */
export function formToOverride(form, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const start = form.startMode === 'now' ? now : wallTimeToInstant(form.startDate, form.startTime, timeZone)
  let end = null
  if (form.endMode === 'for') {
    const hours = finiteOrNull(form.durationHours) ?? 0
    const minutes = finiteOrNull(form.durationMinutes) ?? 0
    const length = hours * HOUR_MS + minutes * MINUTE_MS
    end = start && length > 0 ? new Date(start.getTime() + length) : null
  } else {
    end = wallTimeToInstant(form.endDate, form.endTime, timeZone)
  }
  const target = takesTarget(form.kind) ? finiteOrNull(form.target) : null
  const boost = { id: form.id || '', kind: form.kind, start, end, targetPercent: target, created: now }
  return form.kind === 'usage' ? { ...boost, kwh: finiteOrNull(form.kwh) } : boost
}

// ----- Describing -----

const WEEKDAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat']
const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec']
const trimNumber = (n) => String(Math.round(n * 10) / 10)

/** When an instant is, as seen on the day `now` is: "12:00", "tomorrow 12:00", "midnight", "Fri 4 Dec 09:30". */
export function describeInstant(instant, formatTime = t => t, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const today = wallClock(now, timeZone).date
  const fields = instantToWallFields(instant, timeZone)
  const [y, m, d] = fields.date.split('-').map(Number)
  const [ty, tm, td] = today.split('-').map(Number)
  const days = Math.round((Date.UTC(y, m - 1, d) - Date.UTC(ty, tm - 1, td)) / 86400000)
  if (fields.time === '00:00' && days === 1) return 'midnight'
  const time = formatTime(fields.time)
  if (days === 0) return time
  if (days === 1) return `tomorrow ${time}`
  return `${WEEKDAYS[new Date(Date.UTC(y, m - 1, d)).getUTCDay()]} ${d} ${MONTHS[m - 1]} ${time}`
}

/** "Charge now", "Charge to 80%", "Hold", "Discharge to 30%", "Don't export": the kind with its level. */
export function kindText(o) {
  if (o.kind === 'usage') return `${KIND_LABELS.usage} ${boostEnergyText(o)}`
  if (o.kind === 'charge') return o.targetPercent == null ? KIND_LABELS.charge : `Charge to ${trimNumber(o.targetPercent)}%`
  if (o.kind === 'discharge') return o.targetPercent == null ? KIND_LABELS.discharge : `Discharge to ${trimNumber(o.targetPercent)}%`
  return KIND_LABELS[o.kind] || o.kind
}

/** One line for the list: "Hold until 16:00", "Charge to 80% until tomorrow 07:00", or from a later start "Hold 16:00–18:00". */
export function describeOverride(o, formatTime = t => t, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const until = describeInstant(o.end, formatTime, now, timeZone)
  // "Charge now" is only true of one that has started, so a later one drops the "now"
  if (o.start > now) return `${kindText(o).replace(/ now$/, '')} from ${describeInstant(o.start, formatTime, now, timeZone)} until ${until}`
  return `${kindText(o)} until ${until}`
}

/** "Under way" / "Starts at 16:00" for a list row. */
export function overrideStatusText(o, formatTime = t => t, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  if (o.kind === 'usage' && overrideStatus(o, now) === 'underway') return `Under way: ${Math.round(remainingKwh(o, now) * 10) / 10} kWh still to use`
  return overrideStatus(o, now) === 'underway'
    ? 'Under way'
    : `Starts ${describeInstant(o.start, formatTime, now, timeZone)}`
}

/** The banner's sentence for an override that is in force, matching the app's own words ("Holding now: your override until 16:00"). */
export function bannerText(o, formatTime = t => t, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const until = describeInstant(o.end, formatTime, now, timeZone)
  if (o.kind === 'usage') return `${KIND_LABELS.usage}: ${boostEnergyText(o)} until ${until}`
  const what = {
    charge: 'Charging now',
    hold: 'Holding now',
    discharge: 'Discharging now',
    noExport: 'No battery export'
  }[o.kind]
  const level = o.targetPercent == null ? '' : o.kind === 'charge' ? `, to ${trimNumber(o.targetPercent)}%` : `, down to ${trimNumber(o.targetPercent)}%`
  return `${what}: your ${BATTERY_BOOST_WORD} until ${until}${level}`
}

/** What is waiting to start, for a quieter line under the banner. */
export function upcomingText(o, formatTime = t => t, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  return `Later: ${describeOverride(o, formatTime, now, timeZone)}`
}

// ----- The one Boost button on the battery page -----

const lowerFirst = (text) => text.charAt(0).toLowerCase() + text.slice(1)

/**
 * What the page's single "Boost" button shows (owner, 2026-12-02: "a single boost button that doesn't cause any more vertical space"),
 * so a boost is noticeable without a row of its own:
 *   detail   the short text after "Boost": "" when none is set or coming, else the first in force ("hold until 16:00"), or, with
 *            nothing in force yet, the first to come ("from 16:00"), with `others` counting the rest ("+N" on the button)
 *   shortDetail  the same without "until" ("hold 16:00"), for a phone
 *   count    how many boosts are in force or still to come
 *   active   whether one is in force now (the button is filled), as against only waiting
 *   warning  the VPP-event warning of the first boost that would replace an export event, '' if none does
 *   title    the full detail for a tooltip and a screen reader: every boost, one per line, then the warning
 * In-force boosts are listed as the old banner did: the action boosts in force (the app's own rule for which), then the usage boosts
 * under way, then what is still to come, soonest first.
 */
export function boostButtonSummary(boosts, vppEvents = [], now = new Date(), formatTime = t => t, timeZone = HOUSE_TIME_ZONE) {
  const live = currentOverrides(boosts, now)
  const effect = effectAt(live, now)
  const underwayUsage = live.filter(o => o.kind === 'usage' && o.start <= now)
  const inForce = [effect.mode, effect.noExport, ...underwayUsage].filter(Boolean)
  const ids = new Set(inForce.map(o => o.id))
  const later = live.filter(o => o.start > now && !ids.has(o.id)).sort((a, b) => a.start - b.start)
  const all = [...inForce, ...later]
  if (all.length === 0) return { detail: '', shortDetail: '', others: 0, count: 0, active: false, warning: '', title: 'Battery boost: charge, hold, discharge, stop exporting or plan for extra use' }

  const first = all[0]
  const text = (o) => describeOverride(o, formatTime, now, timeZone)
  const others = all.length - 1
  const waiting = inForce.length === 0
  const detail = waiting ? `from ${describeInstant(first.start, formatTime, now, timeZone)}` : lowerFirst(text(first))
  // The same without "until", for a phone: "hold 16:00" for "hold until 16:00" (the whole of it is in the tooltip and the modal)
  const shortDetail = waiting ? detail : detail.replace(' until ', ' ').replace(' now ', ' ')

  const warned = all
    .map(o => ({ o, text: vppWarningText(vppEventsInTheWay(o, vppEvents, now), formatTime, now, timeZone) }))
    .filter(w => w.text)
  const warning = warned.length > 0 ? `${text(warned[0].o)}: ${warned[0].text}` : ''
  const lines = [
    ...inForce.map(o => bannerText(o, formatTime, now, timeZone)),
    ...later.map(o => upcomingText(o, formatTime, now, timeZone))
  ]
  return { detail, shortDetail, others, count: all.length, active: inForce.length > 0, warning, title: [...lines, warning].filter(Boolean).join('\n') }
}

// ----- A VPP event in the way -----

/**
 * The Axle export events an override would replace for part of their time, which it would stop earning for: any override but a
 * discharge, which still exports into the event. An import event or one you opted out of earns nothing, so it is not in the way.
 * @param {{ kind: string, start: Date, end: Date }} o
 * @param {Array} events normalised VPP events (utils/vppEvents.js)
 */
export function vppEventsInTheWay(o, events, now = new Date()) {
  if (!o || !isActionKind(o.kind) || o.kind === 'discharge' || !Array.isArray(events)) return []
  return events.filter(e => e && e.direction === 'export' && !e.optedOut && e.end > o.start && e.start < o.end && e.end > now)
}

/** "the VPP export event at 15:00–16:00" (the first of them, with "and N more" when there are several). */
export function vppWarningText(events, formatTime = t => t, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  if (!events || events.length === 0) return ''
  const first = events[0]
  const range = `${describeInstant(first.start, formatTime, now, timeZone)}–${describeInstant(first.end, formatTime, now, timeZone)}`
  const more = events.length > 1 ? ` and ${events.length - 1} more` : ''
  return `This replaces the VPP export event at ${range}${more}, which would earn nothing while it lasts.`
}

// ----- On the charts -----

/** The part of each override that falls on one local day, as minutes of that day for the day chart's x axis. */
export function overrideBandsForDay(overrides, dateKey, timeZone = HOUSE_TIME_ZONE) {
  if (!Array.isArray(overrides) || !dateKey) return []
  return overrides.filter(o => isActionKind(o.kind)).flatMap(o =>
    vppBandsForDay([{ start: o.start, end: o.end }], dateKey, timeZone)
      .map(band => ({ id: o.id, kind: o.kind, label: kindText(o), startMinutes: band.startMinutes, endMinutes: band.endMinutes, start: o.start, end: o.end }))
  )
}
