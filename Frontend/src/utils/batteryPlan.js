// The pure rules behind the battery page's one "Planned usage and battery actions" button and dialog (owner, 2026-12-14: planned usage
// and the battery actions belong in one button and one dialog; the old "Boost" button was confusing only because of its name). The
// list the settings hold, `battery.usageBoosts`, has both kinds in it: planned usage (`kind: 'usage'`, utils/plannedUsage.js) and the
// battery actions, a level with four tick boxes (utils/batteryOverrides.js). This file is what ties them together:
//
//   - the button's text: the first thing in force or waiting, "+N" for the rest, an orange warning when an action would replace
//     a VPP export event, and the tooltip that lists everything
//   - what a row of the dialog's one list says: its kind, its words, its status
//
// Everything is on the house's wall clock in Europe/London, as the rest of the page is.

import { HOUSE_TIME_ZONE } from './vppEvents.js'
import { localDayWindow } from './batteryDecisions.js'
import { lastProjectionDay } from './projection.js'
import { isKept } from './usageBoosts.js'
import {
  actionInForce,
  bannerText,
  currentOverrides,
  describeInstant,
  describeOverride,
  isActionKind,
  kindText,
  overrideStatusText,
  upcomingText,
  vppEventsInTheWay,
  vppWarningText
} from './batteryOverrides.js'
import {
  PLANNED_USAGE_LABEL,
  formatKwh,
  isPlannedUsage,
  plannedStatusText,
  plannedUsageHeadline,
  plannedUsageName,
  plannedWindowLine,
  plannedWindowText
} from './plannedUsage.js'

/** The dialog's title, the button's tooltip when nothing is set, and its screen-reader name. */
export const PLAN_TITLE = 'Planned usage and battery actions'

/** The short word on the button when nothing is set (desktop only: a phone shows the icon). */
export const PLAN_BUTTON_WORD = 'Plan'

/** What marks a battery action in the list: its words (with the arrows) are the row's headline, so the chip only names the kind of thing. */
export const BATTERY_ACTION_CHIP = 'Battery action'

/** The chip for an entry of the one list: "Planned usage" or "Battery action". */
export const entryChip = (entry) => (isPlannedUsage(entry) ? PLANNED_USAGE_LABEL : isBatteryAction(entry) ? BATTERY_ACTION_CHIP : '')

/** Whether an entry is one of the battery actions (as against planned usage). */
export const isBatteryAction = (entry) => !!entry && isActionKind(entry.kind)

/** The entries that have not ended, planned usage and battery actions together, in start order: what the dialog's list shows. */
export function currentPlanEntries(entries, now = new Date()) {
  return (Array.isArray(entries) ? entries : [])
    .filter(e => e && e.end > now && (isPlannedUsage(e) || isBatteryAction(e)))
    .sort((a, b) => a.start - b.start || a.end - b.end)
}

/** The words for a row of the list: "Oven: 2 kWh" for planned usage, "Hold until 16:00" for an action. */
export function entryHeadline(entry, formatTime = t => t, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  return isPlannedUsage(entry) ? plannedUsageHeadline(entry) : describeOverride(entry, formatTime, now, timeZone)
}

/** The row's second line: when planned usage runs ("Today 18:00–19:00"), or whether an action is under way or when it starts. */
export function entryWhen(entry, formatTime = t => t, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  return isPlannedUsage(entry) ? plannedWindowLine(entry, formatTime, now, timeZone) : overrideStatusText(entry, formatTime, now, timeZone)
}

/** The row's third line: how much of planned usage under way is left, '' for anything else. */
export const entryStatus = (entry, now = new Date()) => (isPlannedUsage(entry) ? plannedStatusText(entry, now) : '')

/**
 * The list the dialog shows, split (owner, 2026-12-15): `upcoming` is what is in force or still to come, in start order;
 * `past` is what ended within the last 365 days, newest first. Anything older, or not planned usage or a battery action, is in neither.
 */
export function splitPlanEntries(entries, now = new Date()) {
  const known = (Array.isArray(entries) ? entries : []).filter(e => e && (isPlannedUsage(e) || isBatteryAction(e)))
  return {
    upcoming: known.filter(e => e.end > now).sort((a, b) => a.start - b.start || a.end - b.end),
    past: known.filter(e => e.end <= now && isKept(e, now)).sort((a, b) => b.end - a.end || b.start - a.start)
  }
}

/** Whether an entry starts after the last day the 7-day plan covers, so the plan cannot act on it yet ("Beyond the plan for now"). */
export function beyondThePlan(entry, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const window = localDayWindow(lastProjectionDay(now, timeZone), timeZone)
  return !!window && !!entry && entry.start instanceof Date && entry.start >= window.end
}

/** What a row says when `beyondThePlan`. */
export const BEYOND_THE_PLAN_TEXT = 'Beyond the plan for now'

const byStart = (a, b) => a.start - b.start || a.end - b.end

/**
 * What the page's single button shows (owner, 2026-12-14), so what is set is noticeable without a row of its own:
 *   detail   the text after the icon: "" when nothing is set or coming, else the first thing in force ("Hold until 16:00",
 *            "Oven until 19:00"), or with nothing in force yet the first to come ("Oven 18:00", "Hold from 16:00"), with
 *            `others` counting the rest ("+N")
 *   count    how many things are in force or still to come (a phone shows this and not the text)
 *   active   whether one is in force now (the outline is solid), as against only waiting (dashed)
 *   warning  the VPP warning of the first battery action that would replace an export event, '' if none does
 *   title    every one, a line each, then the warning, for the tooltip and a screen reader
 * Planned usage is in force while it is under way; an action is in force by the app's own rule (`actionInForce`: of two that overlap the
 * newer wins), so one that has been replaced is not listed here either. In force comes first, then what is to come, soonest first.
 * @param {Array} entries every kind, as normaliseBoosts reads them
 * @param {Array} vppEvents the Axle events as the page holds them
 */
export function planButtonSummary(entries, vppEvents = [], now = new Date(), formatTime = t => t, timeZone = HOUSE_TIME_ZONE) {
  const live = currentPlanEntries(entries, now)
  const actions = currentOverrides(live, now).filter(isBatteryAction)
  const actionsInForce = [actionInForce(actions, now)].filter(Boolean)
  const ids = new Set(actionsInForce.map(a => a.id))
  const planned = live.filter(isPlannedUsage)
  const inForce = [...planned.filter(p => p.start <= now), ...actionsInForce].sort(byStart)
  const later = [...planned.filter(p => p.start > now), ...actions.filter(a => a.start > now && !ids.has(a.id))].sort(byStart)
  const all = [...inForce, ...later]
  if (all.length === 0) {
    return { detail: '', others: 0, count: 0, active: false, warning: '', title: `${PLAN_TITLE}: tell the battery plan about extra electricity you will use, or take the battery over for a while` }
  }

  const first = all[0]
  const running = first.start <= now
  let detail
  if (isPlannedUsage(first)) {
    const short = plannedUsageName(first) || `${formatKwh(first.kwh)} kWh`
    detail = running ? `${short} until ${describeInstant(first.end, formatTime, now, timeZone)}` : `${short} ${describeInstant(first.start, formatTime, now, timeZone)}`
  } else {
    detail = running ? describeOverride(first, formatTime, now, timeZone) : `${kindText(first)} from ${describeInstant(first.start, formatTime, now, timeZone)}`
  }

  const warned = all
    .filter(isBatteryAction)
    .map(a => ({ a, text: vppWarningText(vppEventsInTheWay(a, vppEvents, now), formatTime, now, timeZone) }))
    .filter(w => w.text)
  const warning = warned.length > 0 ? `${describeOverride(warned[0].a, formatTime, now, timeZone)}: ${warned[0].text}` : ''

  const lines = all.map(e => {
    if (isPlannedUsage(e)) {
      const name = plannedUsageName(e)
      const line = `${PLANNED_USAGE_LABEL}: ${name ? `${name}, ` : ''}${formatKwh(e.kwh)} kWh, ${plannedWindowText(e, formatTime, now, timeZone)}`
      return e.start <= now ? `${line} (under way)` : line
    }
    return e.start <= now ? bannerText(e, formatTime, now, timeZone) : upcomingText(e, formatTime, now, timeZone)
  })
  return { detail, others: all.length - 1, count: all.length, active: inForce.length > 0, warning, title: [...lines, warning].filter(Boolean).join('\n') }
}
