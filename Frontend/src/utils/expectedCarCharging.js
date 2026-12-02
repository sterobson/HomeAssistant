// "Expected car charging" (owner, 2026-12-02): when the car is normally charged, so the battery page's 7-day prediction
// can include it. Saved in the device settings as `carCharger.expectedCharging`, a list of recurring windows:
//
//   { id, days, start: 'HH:mm', end: 'HH:mm', kw: number|null, kwh: number|null }
//
// - `days` is the Days flags enum used by schedules (Mon = 1 ... Sun = 64, 127 = every day): the day the window STARTS on.
// - `start` and `end` are on the house's wall clock; an end that is not later than the start is the next day
//   ("23:30" to "05:30" is overnight). Never converted here: the NetDaemon app lays them out against Europe/London, so
//   they stay right when the clocks change.
// - `kw` is the charge rate, or null for the charger's typical rate (DEFAULT_CAR_KW); `kwh` is the most one window
//   adds, or null for charging the whole window.
//
// Only the 7-day prediction reads this; it never changes what the battery does.

import { ALL_DAYS, DAYS, daysText } from './deviceRules.js'

/** The rate used when a window gives none: a Hypervolt Home 3 Pro is rated 7.4 kW. Keep in step with ExpectedCarCharging.DefaultKw in the app. */
export const DEFAULT_CAR_KW = 7

/** The most a window may be asked for, well past any real home charger or battery. */
export const MAX_CAR_KW = 22
export const MAX_CAR_KWH = 150

const TIME_PATTERN = /^([01]\d|2[0-3]):([0-5]\d)$/

let counter = 0
const makeId = () => {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') return crypto.randomUUID()
  counter += 1
  return `car-${Date.now().toString(36)}-${counter}-${Math.random().toString(36).slice(2, 8)}`
}

const toMinutes = (time) => {
  const match = TIME_PATTERN.exec(String(time ?? ''))
  return match ? Number(match[1]) * 60 + Number(match[2]) : null
}

const positiveNumberOrNull = (value) => {
  if (value === '' || value == null) return null
  const n = Number(value)
  return Number.isFinite(n) && n > 0 ? n : null
}

/** A new window: every night in Intelligent Octopus Go's cheap hours, at the typical rate. */
export const newCarWindow = (id = makeId()) => ({
  id, days: ALL_DAYS, start: '23:30', end: '05:30', kw: null, kwh: null
})

/**
 * What is wrong with a window, in sentence case, or '' when it is fine.
 * @param {{ days: number, start: string, end: string, kw: number|null, kwh: number|null }} window
 */
export const validateCarWindow = (window) => {
  if (!Number.isInteger(window?.days) || (window.days & ALL_DAYS) === 0) return 'Choose at least one day.'
  const start = toMinutes(window.start)
  const end = toMinutes(window.end)
  if (start === null || end === null) return 'Enter a start and an end time.'
  if (start === end) return 'The start and the end can\'t be the same time.'
  if (window.kw != null && window.kw !== '') {
    const kw = Number(window.kw)
    if (!Number.isFinite(kw) || kw <= 0 || kw > MAX_CAR_KW) return `The charge rate must be above 0 and at most ${MAX_CAR_KW} kW.`
  }
  if (window.kwh != null && window.kwh !== '') {
    const kwh = Number(window.kwh)
    if (!Number.isFinite(kwh) || kwh <= 0 || kwh > MAX_CAR_KWH) return `The energy must be above 0 and at most ${MAX_CAR_KWH} kWh.`
  }
  return ''
}

/** True when the window runs past midnight into the next day. */
export const carWindowWraps = (window) => {
  const start = toMinutes(window?.start)
  const end = toMinutes(window?.end)
  return start !== null && end !== null && end <= start
}

/** How long the window is on the wall clock, in minutes (an hour out on the two nights the clocks change); 0 when unreadable. */
export const carWindowMinutes = (window) => {
  const start = toMinutes(window?.start)
  const end = toMinutes(window?.end)
  if (start === null || end === null || start === end) return 0
  return end > start ? end - start : end + 24 * 60 - start
}

/** The rate a window charges at. */
export const carWindowKw = (window) => positiveNumberOrNull(window?.kw) ?? DEFAULT_CAR_KW

/** The energy one window adds: the rate over the whole window, or the cap if that comes first. */
export const carWindowKwh = (window) => {
  const kwh = (carWindowMinutes(window) / 60) * carWindowKw(window)
  const cap = positiveNumberOrNull(window?.kwh)
  return Math.round((cap !== null ? Math.min(kwh, cap) : kwh) * 10) / 10
}

/** The energy the windows add in a week: each window's energy for each day it starts on. */
export const weeklyCarKwh = (windows) => {
  const total = (Array.isArray(windows) ? windows : []).reduce((sum, w) => {
    if (validateCarWindow(w)) return sum
    const days = DAYS.filter(d => (w.days & d.value) !== 0).length
    return sum + days * carWindowKwh(w)
  }, 0)
  return Math.round(total * 10) / 10
}

const trimNumber = (n) => String(Math.round(n * 10) / 10)

/**
 * A one-line description, e.g. "23:30–05:30 every day · 7 kW" or "Mon, Wed 18:00–22:00 · 7 kW, up to 20 kWh".
 * @param {Function} formatTime turns 'HH:mm' into the user's time format
 */
export const summariseCarWindow = (window, formatTime = (t) => t) => {
  const range = `${formatTime(window.start)}–${formatTime(window.end)}`
  const days = daysText(window.days)
  const when = window.days === ALL_DAYS ? `${range} every day` : `${days} ${range}`
  const rate = `${trimNumber(carWindowKw(window))} kW${positiveNumberOrNull(window.kw) === null ? ' (typical)' : ''}`
  const cap = positiveNumberOrNull(window.kwh)
  return `${when} · ${rate}${cap !== null ? `, up to ${trimNumber(cap)} kWh` : ''}`
}

/**
 * The windows as the settings hold them, made safe: anything unreadable is dropped, numbers are numbers or null, and
 * they are in time order (start, then end), the order the list shows them in.
 */
export const normaliseCarWindows = (raw) => {
  if (!Array.isArray(raw)) return []
  return raw
    .filter(w => w && typeof w === 'object' && !validateCarWindow(w))
    .map(w => ({
      id: typeof w.id === 'string' && w.id ? w.id : makeId(),
      days: w.days & ALL_DAYS,
      start: w.start,
      end: w.end,
      kw: positiveNumberOrNull(w.kw),
      kwh: positiveNumberOrNull(w.kwh)
    }))
    .sort((a, b) => a.start.localeCompare(b.start) || a.end.localeCompare(b.end))
}

/** What to save: the same, in the shape the API takes. */
export const carWindowsForSave = (windows) => normaliseCarWindows(windows).map(w => ({
  id: w.id, days: w.days, start: w.start, end: w.end, kw: w.kw, kwh: w.kwh
}))

/** Whether any window is set, in the device settings as the page holds them. */
export const hasCarWindows = (settings) => normaliseCarWindows(settings?.carCharger?.expectedCharging).length > 0
