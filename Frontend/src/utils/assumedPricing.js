// Prices for days the rates are not published for yet (owner, 2026-12-02: "When looking ahead to future days for the battery
// usage, the plan does not seem to take into account the regular tariff changes. Certainly the graphs don't show them.").
//
// The planner was never the problem: AutoPlanService.PriceAt repeats the last published day's local pattern for every
// projected day past it. The page was: the NetDaemon app stores rates only for today and tomorrow (ElectricityRatePushService),
// so GET battery-pricing answers an empty list for day 3 onwards, and the day chart and the "Next 7 days" overview drew no prices
// there. These helpers give those days the same repeated pattern, and say it is an assumption, not a published rate.
//
// A day's prices are the API's `points`: [{ timeMinutes (local minutes from midnight), importPrice, exportPrice }], each in force
// from its time until the next one. Everything is on the house's wall clock in Europe/London, never the browser's zone.

import { HOUSE_TIME_ZONE, wallClock } from './vppEvents.js'
import { localDayWindow } from './batteryDecisions.js'
import { dateKeyPlus } from './projection.js'

/**
 * The days whose prices a day with none may repeat, best first: the latest the app stores rates for (tomorrow, which Octopus
 * publishes in the afternoon, else today). Past days have no prices to assume, and a day is never its own source.
 * @returns {string[]} 'YYYY-MM-DD' keys, possibly empty
 */
export function assumedSourceDays(dateKey, todayKey) {
  if (!dateKey || !todayKey || dateKey <= todayKey) return []
  const tomorrow = dateKeyPlus(todayKey, 1)
  return [tomorrow, todayKey].filter(key => key < dateKey)
}

/**
 * A day's prices: its own when the app has stored some, otherwise (for a day still to come) those of the latest day it has,
 * repeated, with `assumedFrom` naming that day. `assumedFrom` is null for a day's own prices.
 * @param {string} dateKey
 * @param {string} todayKey
 * @param {(key: string) => Promise<{ points?: Array }|null>} fetchDay one day's response from GET battery-pricing
 * @returns {Promise<{ points: Array, assumedFrom: string|null } | null>} null when no day has any prices
 */
export async function pricingForDay(dateKey, todayKey, fetchDay) {
  const own = await fetchDay(dateKey)
  if (own && hasUsablePrices(own.points)) return { points: own.points, assumedFrom: null }
  for (const key of assumedSourceDays(dateKey, todayKey)) {
    // What is repeated is the published pattern: a live override (a smart-charge dispatch) is a one-off, and today, which has
    // one, is the day repeated while tomorrow's rates are not out. The app stores today's published rates beside its own prices
    // while it has an override on it; with none stored (no override, or an older app) the day's own are the published ones.
    const published = await Promise.resolve(fetchDay(publishedKey(key))).catch(() => null) // an extra, never a reason to show nothing
    if (published && hasUsablePrices(published.points)) return { points: published.points, assumedFrom: key }
    const source = await fetchDay(key)
    if (source && hasUsablePrices(source.points)) return { points: source.points, assumedFrom: key }
  }
  return null
}

/**
 * Whether stored points are prices to draw. A side that is exactly 0 in every point is a rate that was not known, not a tariff:
 * on 2026-12-02 an app whose export fetch had failed stored 0p export for the day (HOME-ASSISTANT.md gotcha 48). Such a day is
 * treated as having no prices (so the page shows nothing, or a day repeated and marked as assumed, never a line at 0p). An older
 * app, which Kevin's is until his website update, can still push it. Negative prices are real (Agile) and are not zero; a single
 * zero slot is real too, and only a whole day of them is dropped.
 * @param {Array<{ importPrice: number, exportPrice: number }>|undefined|null} points
 */
export function hasUsablePrices(points) {
  if (!Array.isArray(points) || points.length === 0) return false
  const everyZero = key => points.every(point => point?.[key] === 0)
  return !everyZero('importPrice') && !everyZero('exportPrice')
}

/**
 * The date key the app stores a day's published rates under while a live override is laid over the day's own prices (the same
 * GET battery-pricing, so no API change; `BatteryPricingApiClient.PublishedKey` in the app builds the same one).
 */
export function publishedKey(dateKey) {
  return `${dateKey}-published`
}

/**
 * The stretches of one day that are the cheap rate: where the import price is in the lower half of the day's range, as long as
 * the day has a real difference (a flat tariff has no cheap window). Intelligent Octopus Go gives 00:00-05:30 and 23:30-24:00.
 * @returns {Array<{ fromMinute: number, toMinute: number }>} in order; adjacent stretches are joined
 */
export function cheapWindows(points) {
  const list = (Array.isArray(points) ? points : [])
    .filter(p => p && Number.isFinite(Number(p.timeMinutes)) && Number.isFinite(Number(p.importPrice)) && Number(p.timeMinutes) >= 0 && Number(p.timeMinutes) < 1440)
    .map(p => ({ minute: Number(p.timeMinutes), price: Number(p.importPrice) }))
    .sort((a, b) => a.minute - b.minute)
  if (list.length < 2) return []
  const min = Math.min(...list.map(p => p.price))
  const max = Math.max(...list.map(p => p.price))
  if (!(max - min >= 1) || max < min * 1.2) return []
  const threshold = (min + max) / 2
  const windows = []
  for (let i = 0; i < list.length; i++) {
    if (list[i].price > threshold) continue
    const from = list[i].minute
    const to = i + 1 < list.length ? list[i + 1].minute : 1440
    const last = windows[windows.length - 1]
    if (last && last.toMinute === from) last.toMinute = to
    else windows.push({ fromMinute: from, toMinute: to })
  }
  return windows
}

// The instant of a wall-clock minute of a local day: from the day's midnight, corrected where the clocks change inside it.
function instantOfMinute(dateKey, minute, window, timeZone) {
  if (minute >= 1440) return window.end.getTime()
  let ms = window.start.getTime() + minute * 60000
  for (let i = 0; i < 2; i++) {
    const wall = wallClock(new Date(ms), timeZone)
    if (wall.date !== dateKey) break
    const diff = minute - (wall.hour * 60 + wall.minute)
    if (diff === 0) break
    ms += diff * 60000
  }
  return ms
}

/**
 * The cheap-rate bands of each day of the "Next 7 days" overview, from the days the app has prices for; every other day repeats
 * the latest of those (the same rule as the planner), marked `assumed`.
 * @param {Array<{ key: string, startMs: number, endMs: number }>} days the overview's days (utils/projection.js → outlookModel)
 * @param {Object<string, Array>} knownByDay stored points by 'YYYY-MM-DD' (today, tomorrow)
 * @param {{ startMs: number, endMs: number }} range the part of the axis that is drawn
 * @param {string} [timeZone]
 * @param {Object<string, Array>} [publishedByDay] a day's published rates where they differ from its stored points (a live override
 *   is laid over them): an assumed day repeats these, never the override, which is a one-off. Absent for a day means its points.
 * @returns {Array<{ startMs: number, endMs: number, dayKey: string, assumed: boolean, sourceKey: string }>}
 */
export function priceBandsForDays(days, knownByDay, range, timeZone = HOUSE_TIME_ZONE, publishedByDay = {}) {
  const known = knownByDay && typeof knownByDay === 'object' ? knownByDay : {}
  const knownKeys = Object.keys(known).filter(key => Array.isArray(known[key]) && known[key].length > 0).sort()
  if (knownKeys.length === 0) return []
  const latest = knownKeys[knownKeys.length - 1]
  const bands = []
  for (const day of Array.isArray(days) ? days : []) {
    const own = knownKeys.includes(day.key)
    // A day before the days known has nothing to repeat (the overview starts today, so this is only a guard)
    if (!own && day.key < latest) continue
    const sourceKey = own ? day.key : latest
    const window = localDayWindow(day.key, timeZone)
    if (!window) continue
    const published = publishedByDay && Array.isArray(publishedByDay[sourceKey]) && publishedByDay[sourceKey].length > 0 ? publishedByDay[sourceKey] : null
    for (const w of cheapWindows(own ? known[sourceKey] : (published ?? known[sourceKey]))) {
      const startMs = Math.max(instantOfMinute(day.key, w.fromMinute, window, timeZone), range.startMs)
      const endMs = Math.min(instantOfMinute(day.key, w.toMinute, window, timeZone), range.endMs)
      if (endMs > startMs) bands.push({ startMs, endMs, dayKey: day.key, assumed: !own, sourceKey })
    }
  }
  return bands
}

const WEEKDAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat']
const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec']

/** 'Thu 3 Dec' for a 'YYYY-MM-DD' key. */
export function shortDateLabel(dateKey) {
  const [year, month, day] = String(dateKey).split('-').map(Number)
  if (!year || !month || !day) return String(dateKey)
  return `${WEEKDAYS[new Date(Date.UTC(year, month - 1, day)).getUTCDay()]} ${day} ${MONTHS[month - 1]}`
}

/** The note under the day chart for a day whose prices are a repeat, or '' for a day with its own. */
export function assumedPricingNote(dateKey, assumedFrom) {
  if (!assumedFrom) return ''
  return `Rates for ${shortDateLabel(dateKey)} are not published yet. The prices shown are the daily pattern of ${shortDateLabel(assumedFrom)}, repeated: an assumption, not a published rate.`
}
