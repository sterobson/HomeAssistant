// Battery actions (called "boosts" until 2026-12-14; the stored key and the code's names keep the old word): one list, saved in the
// device settings as `battery.usageBoosts`, which holds the battery actions and the planned usage too:
//
//   planned usage   { id, kind?: 'usage', kwh, start: ISO instant, end: ISO instant, name? }          (utils/usageBoosts.js)
//   battery action  { id, kind: 'level', start, end, created, chargeUp, dischargeDown, hold, noExport, targetPercent?, name? }
//   old kinds       { id, kind: 'charge' | 'hold' | 'discharge' | 'noExport', start, end, created, targetPercent? }
//
// Since 2026-12-15 every new battery action is one `level` entry: a battery level and four tick boxes (charge up to it if it is
// lower, discharge down to it if it is higher, hold it there once reached, don't export). `targetPercent` is left out when only hold
// and/or don't export are ticked. The four old kinds are still read, shown and cancelled, and are written back exactly as they were
// unless they are edited: then the form opens with the matching ticks (`actionFlags`) and saves a `level` entry. A missing kind is
// planned usage, so entries saved before there were kinds keep working.
//
// The NetDaemon app follows an action over the zones, the Auto plan and a VPP export event, and re-plans at once. Planned usage may
// overlap anything and adds up. Any two battery actions that overlap in time conflict, whatever their kinds: the newer one wins (the
// app picks by `created`, and the page, when you add one, trims or replaces the older one and says so, addOverride), so the list never
// holds two that disagree. The one dialog (BatteryPlanModal.vue) is handed the whole list to save and hands it all back, so what it
// did not touch (and the planned usage's names) passes through unchanged. Entries are kept for a year after they end (PAST_KEEP_DAYS).
//
// Everything on the page is on the house's wall clock in Europe/London, never the browser's own zone.

import { HOUSE_TIME_ZONE, parseInstant, vppBandsForDay, wallClock } from './vppEvents.js'
import { localDayWindow } from './batteryDecisions.js'
import { dateKeyPlus } from './projection.js'
import {
  boostDateRange,
  cleanName,
  instantToWallFields,
  isKept,
  normaliseUsageBoosts,
  usageBoostsForSave,
  wallTimeToInstant
} from './usageBoosts.js'

/** What the page calls these: "battery action". */
export const BATTERY_ACTION_WORD = 'battery action'

/** The one kind the page writes, and the four it still reads. */
export const LEVEL_KIND = 'level'
export const LEGACY_KINDS = ['charge', 'hold', 'discharge', 'noExport']
export const OVERRIDE_KINDS = [...LEGACY_KINDS, LEVEL_KIND]
export const ACTION_KINDS = OVERRIDE_KINDS

export const isActionKind = (kind) => OVERRIDE_KINDS.includes(kind)

/** What `validateOverride` says when no box is ticked. The form shows it only after Add is clicked, and Add is never disabled for it. */
export const CHOICE_ERROR = 'Choose at least one of the options'

const MINUTE_MS = 60000
const HOUR_MS = 3600000

// ----- What an action does: the four ticks -----

const LEGACY_FLAGS = {
  charge: { chargeUp: true },
  hold: { hold: true },
  discharge: { dischargeDown: true },
  noExport: { noExport: true }
}

/**
 * The four ticks of a battery action: { chargeUp, dischargeDown, hold, noExport } as booleans. Of an old kind they are the ticks the
 * kind stands for (charge = chargeUp, discharge = dischargeDown, hold = hold only, noExport = noExport only); of a `level` entry they
 * are its own. Takes an entry or a kind. Anything else has none ticked.
 */
export function actionFlags(entry) {
  const kind = typeof entry === 'string' ? entry : entry?.kind
  const legacy = LEGACY_FLAGS[kind]
  // Only a battery action has ticks: planned usage, or anything unreadable, has none
  const source = legacy || (kind === LEVEL_KIND && entry && typeof entry === 'object' ? entry : {})
  return {
    chargeUp: source.chargeUp === true,
    dischargeDown: source.dischargeDown === true,
    hold: source.hold === true,
    noExport: source.noExport === true
  }
}

/** Whether any of the four is ticked. */
export const anyFlag = (flags) => !!flags && (flags.chargeUp || flags.dischargeDown || flags.hold || flags.noExport)

/** Whether the ticks need a battery level: charge up to it or discharge down to it. Hold and don't export alone need none. */
export const takesLevel = (flags) => !!flags && (flags.chargeUp === true || flags.dischargeDown === true)

/**
 * The level an action is aiming for, or null: its `targetPercent`, and for an old charge with none the 100% it always meant.
 * An old discharge with none meant the inverter's own minimum, which the page does not know, so that is null too.
 */
export function entryLevel(entry) {
  if (!entry || !takesLevel(actionFlags(entry))) return null
  if (entry.targetPercent != null) return entry.targetPercent
  return entry.kind === 'charge' ? 100 : null
}

// ----- Direction arrows -----

/**
 * Which way a battery action moves the charge (owner, 2026-12-14, and 2026-12-15 for the level form): up if it charges up to a level,
 * down if it discharges down to one, both if both; hold, don't export and planned usage have none. Takes an entry or an old kind.
 * Wherever an action is named the page puts the arrows after its level, as the plain characters the page already uses for sort direction.
 */
export const DIRECTION_ARROWS = { up: '↑', down: '↓' }
export const DIRECTION_LABELS = { up: 'raises the charge', down: 'lowers the charge' }

/** ['up'], ['down'], ['up', 'down'] or [] */
export function chargeDirections(entry) {
  const flags = actionFlags(entry)
  return [flags.chargeUp ? 'up' : null, flags.dischargeDown ? 'down' : null].filter(Boolean)
}

/** The arrows for an entry or kind ("↑", "↓", "↑↓"), or '' when it has none. */
export const chargeArrow = (entry) => chargeDirections(entry).map(d => DIRECTION_ARROWS[d]).join('')
/** The accessible label of the arrows ("raises the charge", "raises and lowers the charge"), or ''. */
export function chargeArrowLabel(entry) {
  const directions = chargeDirections(entry)
  if (directions.length === 0) return ''
  if (directions.length === 2) return 'raises or lowers the charge to the level'
  return DIRECTION_LABELS[directions[0]]
}
/** A label with the entry's arrows after it ("Battery to 80% ↑"), unchanged for one with none. */
export const withChargeArrow = (text, entry) => (chargeArrow(entry) ? `${text} ${chargeArrow(entry)}` : text)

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

const roundTenth = (n) => Math.round(n * 10) / 10

/**
 * The actions as the settings hold them, made safe: anything unreadable (an unknown kind, a time that is not a time, an end not after
 * the start, a level outside 0-100, a `level` with nothing ticked) is dropped, and they are in start order. Ended ones are kept
 * (the list shows them under Past for a year). Each has its four ticks as booleans whatever its kind.
 * @returns {Array<{ id: string, kind: string, start: Date, end: Date, targetPercent: number|null, created: Date,
 *   chargeUp: boolean, dischargeDown: boolean, hold: boolean, noExport: boolean, name: string }>}
 */
export function normaliseOverrides(raw) {
  if (!Array.isArray(raw)) return []
  return raw
    .map(o => {
      if (!o || typeof o !== 'object' || !OVERRIDE_KINDS.includes(o.kind)) return null
      const start = parseInstant(o.start)
      const end = parseInstant(o.end)
      if (!start || !end || end <= start) return null
      const flags = actionFlags(o)
      if (!anyFlag(flags)) return null
      let targetPercent = null
      if (takesLevel(flags) && o.targetPercent != null && o.targetPercent !== '') {
        targetPercent = finiteOrNull(o.targetPercent)
        if (targetPercent === null || targetPercent < 0 || targetPercent > 100) return null
      }
      return {
        id: typeof o.id === 'string' && o.id ? o.id : newOverrideId(),
        kind: o.kind,
        start,
        end,
        targetPercent,
        created: parseInstant(o.created) || start,
        ...flags,
        name: cleanName(o.name)
      }
    })
    .filter(Boolean)
    .sort((a, b) => a.start - b.start || a.end - b.end)
}

/**
 * Every entry in the settings' one list, planned usage and battery actions together, made safe and in start order. Planned usage has
 * `kind: 'usage'`, `kwh` and `name`; a battery action its kind, ticks and `targetPercent`. Ended ones are included.
 */
export function normaliseBoosts(raw) {
  if (!Array.isArray(raw)) return []
  const usage = normaliseUsageBoosts(raw).map(b => ({ ...b, kind: 'usage', targetPercent: null, created: b.start }))
  return [...usage, ...normaliseOverrides(raw)].sort((a, b) => a.start - b.start || a.end - b.end)
}

/**
 * What to save: every entry that has not ended or ended within the last 365 days, in the shape the API takes, as the one list.
 * Older ones are dropped here (and by the Functions app).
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
 * What to save: the overrides that have not ended or ended within the last 365 days, in the shape the API takes. An old kind is
 * written as it was read; a `level` entry with all four ticks, its `targetPercent` only when it charges up or discharges down.
 */
export function overridesForSave(overrides, now = new Date()) {
  return (Array.isArray(overrides) ? overrides : [])
    .filter(o => o && isActionKind(o.kind) && o.end instanceof Date && o.start instanceof Date && isKept(o, now))
    .sort((a, b) => a.start - b.start || a.end - b.end)
    .map(o => {
      const created = (o.created || o.start).toISOString()
      const saved = { id: o.id, kind: o.kind, start: o.start.toISOString(), end: o.end.toISOString(), created }
      if (o.kind === LEVEL_KIND) {
        const flags = actionFlags(o)
        Object.assign(saved, flags)
        if (takesLevel(flags) && o.targetPercent != null) saved.targetPercent = roundTenth(o.targetPercent)
        const name = cleanName(o.name)
        if (name) saved.name = name
      } else if ((o.kind === 'charge' || o.kind === 'discharge') && o.targetPercent != null) {
        saved.targetPercent = roundTenth(o.targetPercent)
      }
      return saved
    })
}

/** The overrides without the one with this id: cancelling it, whether or not it has started (or removing it from Past). */
export const withoutOverride = (overrides, id) => (Array.isArray(overrides) ? overrides : []).filter(o => o.id !== id)

/** 'upcoming' before it starts, 'underway' while it runs, 'ended' after. */
export function overrideStatus(o, now = new Date()) {
  if (o.end <= now) return 'ended'
  return o.start > now ? 'upcoming' : 'underway'
}

// ----- Which one is in force -----

/**
 * The action in force at `at`, or null. Any two battery actions that overlap conflict and the newer wins (by `created`, then id,
 * as the app does), so there is at most one. (An old charge or hold saved beside an old "don't export" used to run together; the page
 * now shows only the newer of such a pair as in force.)
 */
export function actionInForce(overrides, at = new Date()) {
  const active = (Array.isArray(overrides) ? overrides : []).filter(o => isActionKind(o.kind) && o.start <= at && at < o.end)
  return [...active].sort((a, b) => b.created - a.created || (a.id < b.id ? -1 : 1))[0] || null
}

// ----- Conflicts: the newest wins, and the page says which it replaced -----

/** Whether two actions of these kinds cannot both hold at the same time: any two battery actions conflict. */
export const kindsConflict = (a, b) => isActionKind(a) && isActionKind(b)

const overlaps = (a, b) => a.start < b.end && b.start < a.end

/**
 * The overrides in `list` that `incoming` would replace, trim or split: the ones that conflict with it in time. One that has ended
 * is history and is never touched.
 */
export const conflictingOverrides = (list, incoming, now = new Date()) =>
  (Array.isArray(list) ? list : []).filter(o => o.id !== incoming.id && o.end > now && kindsConflict(o.kind, incoming.kind) && overlaps(o, incoming))

/**
 * Adds `incoming` to `list`, the newest winning: an existing override that conflicts with it in time is cut back to where
 * `incoming` starts, moved to where it ends, split around it, or dropped when it lies wholly inside. One that has already ended is
 * left alone (it is kept history, not something to cut). `incoming` is stamped as created at `now`, so the app agrees about who wins.
 * Says in words what happened to each ("Hold until 16:00 pauses for this, then carries on"), as phrases to join into sentences.
 * @param {Function} describe turns an override into its wording (describeOverride)
 * @returns {{ list: Array, notes: string[] }}
 */
export function addOverride(list, incoming, now = new Date(), { describe = describeOverride, formatTime = t => t } = {}) {
  const result = []
  const notes = []
  const stamped = { ...incoming, created: now }
  for (const o of Array.isArray(list) ? list : []) {
    if (o.id === stamped.id) continue
    if (o.end <= now || !kindsConflict(o.kind, stamped.kind) || !overlaps(o, stamped)) {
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

/**
 * The days the date pickers offer: today to today + 365 (an entry beyond the 7-day plan is kept and counts once the plan reaches it).
 * @returns {{ min: string, max: string }} 'YYYY-MM-DD'
 */
export const overrideDateRange = boostDateRange

/**
 * What is wrong with an action, in sentence case, or '' when it is fine. With none of the four ticked it is `CHOICE_ERROR`.
 * @param {{ kind: string, start: Date|null, end: Date|null, targetPercent: number|null, chargeUp?: boolean, dischargeDown?: boolean,
 *   hold?: boolean, noExport?: boolean }} o
 */
export function validateOverride(o, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  if (!o || !isActionKind(o.kind)) return CHOICE_ERROR
  const flags = actionFlags(o)
  if (!anyFlag(flags)) return CHOICE_ERROR
  const { start, end } = o
  if (!(start instanceof Date) || isNaN(start) || !(end instanceof Date) || isNaN(end)) return 'Choose a day, a start and an end.'
  if (end <= start) return 'The end must be after the start.'
  if (end <= now) return 'The end must be in the future.'
  const lastDay = boostDateRange(now, timeZone).max
  const startLimit = localDayWindow(lastDay, timeZone)?.end || null
  if (startLimit && start >= startLimit) return `The start can't be more than a year ahead.`
  const endLimit = localDayWindow(dateKeyPlus(lastDay, 1), timeZone)?.end || null
  if (endLimit && end > endLimit) return 'It can end at most a year ahead.'
  if (takesLevel(flags)) {
    const level = finiteOrNull(o.targetPercent)
    if (level === null) return 'Enter a battery level from 0 to 100%.'
    if (level < 0 || level > 100) return 'The level must be between 0 and 100%.'
  }
  return ''
}

// ----- The editor's form: a day and two times on the house's clock -----

const FORM_FLAGS = ['chargeUp', 'dischargeDown', 'hold', 'noExport']

/**
 * A blank form: nothing ticked, a level of 80%, today from now for an hour. `date`, `from` and `until` are the Day, From and Until
 * boxes; an Until at or before From runs to the next day. `longEnd` is only for an old entry that runs further than that, which then
 * keeps its own end day in `endDate` so editing it does not shorten it.
 */
export function defaultOverrideForm(now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const start = instantToWallFields(now, timeZone)
  const end = instantToWallFields(new Date(now.getTime() + HOUR_MS), timeZone)
  return { id: '', chargeUp: false, dischargeDown: false, hold: false, noExport: false, target: '80', date: start.date, from: start.time, until: end.time, endDate: end.date, longEnd: false, name: '' }
}

/** The Until instant for a day, From and Until: the same day when Until is later than From, else the next. Null when unreadable. */
function untilInstant(date, from, until, timeZone) {
  if (!wallTimeToInstant(date, from, timeZone)) return null
  const sameDay = wallTimeToInstant(date, until, timeZone)
  if (!sameDay) return null
  if (until > from) return sameDay
  // At the same time as From is no time at all: the form then says the end must be after the start
  if (until === from) return wallTimeToInstant(date, from, timeZone)
  return wallTimeToInstant(dateKeyPlus(date, 1), until, timeZone)
}

/**
 * An action as the form holds it, with the ticks of its kind (an old charge opens as "charge up", and so on). An old charge with no
 * level opens at 100, and an old discharge with none at `dischargeDefault` (the inverter's own minimum, when the page knows it).
 */
export function overrideToForm(o, timeZone = HOUSE_TIME_ZONE, dischargeDefault = 20) {
  const flags = actionFlags(o)
  const start = instantToWallFields(o.start, timeZone)
  const end = instantToWallFields(o.end, timeZone)
  const level = entryLevel(o) ?? (takesLevel(flags) ? dischargeDefault : null)
  const derived = untilInstant(start.date, start.time, end.time, timeZone)
  const longEnd = !derived || Math.floor(derived.getTime() / MINUTE_MS) !== Math.floor(o.end.getTime() / MINUTE_MS)
  return {
    id: o.id,
    ...flags,
    target: level == null ? '' : String(level),
    date: start.date,
    from: start.time,
    until: end.time,
    endDate: end.date,
    longEnd,
    name: cleanName(o.name)
  }
}

/** The form as a `level` action, with null for anything not filled in or not a time. */
export function formToOverride(form, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const start = wallTimeToInstant(form.date, form.from, timeZone)
  const end = form.longEnd ? wallTimeToInstant(form.endDate, form.until, timeZone) : untilInstant(form.date, form.from, form.until, timeZone)
  const flags = {}
  for (const flag of FORM_FLAGS) flags[flag] = form[flag] === true
  const level = takesLevel(flags) ? finiteOrNull(form.target) : null
  const action = { id: form.id || '', kind: LEVEL_KIND, start, end, targetPercent: level, created: now, ...flags }
  const name = cleanName(form.name)
  if (name) action.name = name
  return action
}

// ----- Describing -----

const WEEKDAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat']
const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec']
const trimNumber = (n) => String(Math.round(n * 10) / 10)

/** When an instant is, as seen on the day `now` is: "12:00", "tomorrow 12:00", "midnight", "Fri 4 Dec 09:30", "Fri 4 Dec 2027 09:30". */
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
  const year = y === ty ? '' : ` ${y}`
  return `${WEEKDAYS[new Date(Date.UTC(y, m - 1, d)).getUTCDay()]} ${d} ${MONTHS[m - 1]}${year} ${time}`
}

/**
 * The words for an action, with its arrows: "Battery to 80% ↑", "Battery to 30% ↓", "Battery to 50% ↑↓, hold", "Hold", "No export",
 * "Hold, no export". An old kind reads the same way as the ticks it stands for. `arrow: false` leaves the arrows off.
 */
export function kindText(o, { arrow = true } = {}) {
  const flags = actionFlags(o)
  const extras = [flags.hold ? 'hold' : null, flags.noExport ? 'no export' : null].filter(Boolean)
  if (takesLevel(flags)) {
    const level = entryLevel(o)
    const base = level == null ? 'Battery to the inverter minimum' : `Battery to ${trimNumber(level)}%`
    const arrows = arrow ? chargeArrow(o) : ''
    return [arrows ? `${base} ${arrows}` : base, ...extras].join(', ')
  }
  if (extras.length === 0) return 'Battery action'
  const text = extras.join(', ')
  return text.charAt(0).toUpperCase() + text.slice(1)
}

/**
 * One line for the list: "Hold until 16:00", "Battery to 80% ↑ until tomorrow 07:00", from a later start "Hold from 16:00 until
 * 18:00", and for one that is over "Hold, Fri 4 Dec 16:00 to 18:00".
 */
export function describeOverride(o, formatTime = t => t, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const until = describeInstant(o.end, formatTime, now, timeZone)
  if (o.end <= now) return `${kindText(o)}, ${describeInstant(o.start, formatTime, now, timeZone)} to ${until}`
  if (o.start > now) return `${kindText(o)} from ${describeInstant(o.start, formatTime, now, timeZone)} until ${until}`
  return `${kindText(o)} until ${until}`
}

/** "Under way" / "Starts at 16:00" / "Ended 16:00" for a list row. */
export function overrideStatusText(o, formatTime = t => t, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const status = overrideStatus(o, now)
  if (status === 'underway') return 'Under way'
  if (status === 'ended') return `Ended ${describeInstant(o.end, formatTime, now, timeZone)}`
  return `Starts ${describeInstant(o.start, formatTime, now, timeZone)}`
}

/** The tooltip's sentence for an action that is in force ("Battery to 80% ↑: your battery action until 16:00"). */
export function bannerText(o, formatTime = t => t, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const until = describeInstant(o.end, formatTime, now, timeZone)
  return `${kindText(o)}: your ${BATTERY_ACTION_WORD} until ${until}`
}

/** What is waiting to start, for a quieter line under the banner. */
export function upcomingText(o, formatTime = t => t, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  return `Later: ${describeOverride(o, formatTime, now, timeZone)}`
}

// ----- A VPP event in the way -----

/**
 * The Axle export events an action would replace for part of their time, which it would stop earning for: any action except one that
 * discharges down to a level without "don't export", which still exports into the event. An import event or one you opted out of
 * earns nothing, so it is not in the way.
 * @param {{ kind: string, start: Date, end: Date }} o
 * @param {Array} events normalised VPP events (utils/vppEvents.js)
 */
export function vppEventsInTheWay(o, events, now = new Date()) {
  if (!o || !isActionKind(o.kind) || !Array.isArray(events)) return []
  const flags = actionFlags(o)
  if (!anyFlag(flags)) return []
  if (flags.dischargeDown && !flags.noExport) return []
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

/**
 * The part of each battery action that falls on one local day, as minutes of that day for the day chart's x axis. Past ones are
 * included: a past day shows what was set then.
 */
export function overrideBandsForDay(overrides, dateKey, timeZone = HOUSE_TIME_ZONE) {
  if (!Array.isArray(overrides) || !dateKey) return []
  return overrides.filter(o => isActionKind(o.kind)).flatMap(o =>
    vppBandsForDay([{ start: o.start, end: o.end }], dateKey, timeZone)
      .map(band => ({ id: o.id, kind: o.kind, label: kindText(o), startMinutes: band.startMinutes, endMinutes: band.endMinutes, start: o.start, end: o.end }))
  )
}
