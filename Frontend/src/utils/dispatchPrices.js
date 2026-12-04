// The stretches Octopus has planned a smart charge for (GET battery-plan → `dispatchPrices`), for the battery page.
//
// On Intelligent Octopus Go the whole house is billed at the night rate while the car charges. The app's plan already prices a
// planned dispatch so, but the stored prices the import line is drawn from only gain the dip once the live rate sensor flips,
// so the page lays these into the line it draws (the day chart's red import line, the overview's cheap bands) from now on, as a
// display-only copy: the stored prices are never changed. What has already happened stays as stored.
//
// A stretch is { start, end (ISO 8601 UTC), importPence }. Like the other plan utilities, instants are put on a day's minutes
// (0-1440) on the house's wall clock in Europe/London explicitly, never the browser's zone.

import { HOUSE_TIME_ZONE, parseInstant, wallClock } from './vppEvents.js'
import { localDayWindow } from './batteryDecisions.js'

// A price within this of the stored one is the same price: the stored line already has it
const SAME_PENCE = 0.05

function finiteOrNull(value) {
  if (value == null || value === '') return null
  const n = Number(value)
  return Number.isFinite(n) ? n : null
}

/**
 * The stretches from the plan response, oldest first, dropping any that cannot be read (no times, ends before it starts, no price).
 * Empty from an older app, which sends none: the page then draws nothing extra.
 * @returns {Array<{ start: Date, end: Date, importPence: number }>}
 */
export function normaliseDispatchPrices(raw) {
  if (!raw || typeof raw !== 'object' || !Array.isArray(raw.dispatchPrices)) return []
  return raw.dispatchPrices
    .map(d => {
      if (!d) return null
      const start = parseInstant(d.start)
      const end = parseInstant(d.end)
      const importPence = finiteOrNull(d.importPence)
      if (!start || !end || end <= start || importPence == null) return null
      return { start, end, importPence }
    })
    .filter(Boolean)
    .sort((a, b) => a.start - b.start)
}

// Minutes of the given day for an instant: 0 before the day, 1440 after it.
function minutesOfDay(instant, dateKey, timeZone) {
  const wall = wallClock(instant, timeZone)
  if (wall.date < dateKey) return 0
  if (wall.date > dateKey) return 1440
  return wall.minutes
}

// The stored price in force at a minute: the last point at or before it (the first, before any), or null with no points.
function storedAt(points, minute) {
  let found = null
  for (const p of points) {
    if (p.timeMinutes <= minute) found = p
    else break
  }
  return found || points[0] || null
}

function usablePoints(points) {
  return (Array.isArray(points) ? points : [])
    .filter(p => p && Number.isFinite(p.timeMinutes) && Number.isFinite(p.importPrice) && p.timeMinutes <= 1440)
    .sort((a, b) => a.timeMinutes - b.timeMinutes)
}

/**
 * The parts of the stretches still to come on one local day, as runs on that day's minutes: [{ startMinutes, endMinutes,
 * importPence }]. A stretch is cut at `now` (what has happened is what was stored) and at the day's ends, and left out where the
 * stored prices already hold it, so a dip the live sensor has put in is never drawn twice.
 * @param {Array} stretches - from normaliseDispatchPrices
 * @param {Array<{ timeMinutes, importPrice }>} storedPoints - the day's stored prices, as the page holds them
 * @param {string} dateKey - 'YYYY-MM-DD' in the house's zone
 */
export function dispatchRunsForDay(stretches, storedPoints, dateKey, now = new Date(), timeZone = HOUSE_TIME_ZONE) {
  const window = localDayWindow(dateKey, timeZone)
  if (!window || !Array.isArray(stretches)) return []
  const stored = usablePoints(storedPoints)
  if (stored.length === 0) return []
  const lowerMs = Math.max(window.start.getTime(), now instanceof Date ? now.getTime() : -Infinity)
  const runs = []
  let lastEnd = -Infinity
  for (const s of stretches) {
    const startMs = Math.max(s.start.getTime(), lowerMs)
    const endMs = Math.min(s.end.getTime(), window.end.getTime())
    if (endMs <= startMs) continue
    // On the night the clocks go back the wall clock repeats an hour; never let a run start before the one before it ended.
    const startMinutes = Math.max(lastEnd, minutesOfDay(new Date(startMs), dateKey, timeZone))
    const endMinutes = Math.max(startMinutes, minutesOfDay(new Date(endMs), dateKey, timeZone))
    if (endMinutes <= startMinutes) continue
    lastEnd = endMinutes
    // Held already: every stored price over the run is the planned one
    const inside = [storedAt(stored, startMinutes), ...stored.filter(p => p.timeMinutes > startMinutes && p.timeMinutes < endMinutes)]
    if (inside.every(p => Math.abs(p.importPrice - s.importPence) < SAME_PENCE)) continue
    runs.push({ startMinutes, endMinutes, importPence: s.importPence })
  }
  return runs
}

// A point this often inside a run, in line with its neighbours (nothing to see on a stepped line): the tooltip answers for the
// nearest point, so without them a pointer in the middle of a long run would land on one of its edges
const RUN_POINT_EVERY_MINUTES = 15

/**
 * The points of the day chart's import line with the planned runs in it: the stored line, except that over each run it holds the
 * planned price, and after the run it is back at the stored price in force there. A display-only copy: `storedPoints` is never
 * changed (the zones, the price analysis and the cache read it, and price-relative zones must not move). The line is stepped, a
 * point's price holding until the next point, as the stored line is, so a run is a point at its start and one at its end.
 * Stored points up to minute 1440 only, like the chart. With no runs it is the stored line as it was.
 * @param {Array<{ timeMinutes, importPrice }>} storedPoints - the day's stored prices, as the page holds them
 * @param {Array<{ startMinutes, endMinutes, importPence }>} runs - from dispatchRunsForDay
 * @returns {Array<{ x: number, y: number }>}
 */
export function importLineWithDispatches(storedPoints, runs) {
  const points = (Array.isArray(storedPoints) ? storedPoints : []).filter(p => p && p.timeMinutes <= 1440)
  if (!Array.isArray(runs) || runs.length === 0) return points.map(p => ({ x: p.timeMinutes, y: p.importPrice }))
  const stored = usablePoints(points)
  if (stored.length === 0) return []
  const sortedRuns = [...runs].sort((a, b) => a.startMinutes - b.startMinutes)
  const insideARun = minute => sortedRuns.some(r => minute >= r.startMinutes && minute < r.endMinutes)
  const out = stored.filter(p => !insideARun(p.timeMinutes)).map(p => ({ x: p.timeMinutes, y: p.importPrice }))
  for (const run of sortedRuns) {
    out.push({ x: run.startMinutes, y: run.importPence })
    for (let m = (Math.floor(run.startMinutes / RUN_POINT_EVERY_MINUTES) + 1) * RUN_POINT_EVERY_MINUTES; m < run.endMinutes; m += RUN_POINT_EVERY_MINUTES) {
      out.push({ x: m, y: run.importPence })
    }
    // Back to the stored price in force at the end of the run, unless a stored point is already there to do it, or another run
    // starts there (a point back up to the stored price and straight down again would draw a spike)
    const nextRunStartsHere = sortedRuns.some(r => r !== run && r.startMinutes === run.endMinutes)
    if (!nextRunStartsHere && !stored.some(p => p.timeMinutes === run.endMinutes)) {
      out.push({ x: run.endMinutes, y: storedAt(stored, run.endMinutes).importPrice })
    }
  }
  return out.sort((a, b) => a.x - b.x)
}

/**
 * The planned price at a minute, or null when no run covers it (half-open: a run ending at 21:00 does not cover 21:00).
 */
export function dispatchPriceAtMinute(runs, minute) {
  if (!Array.isArray(runs) || !Number.isFinite(minute)) return null
  const run = runs.find(r => minute >= r.startMinutes && minute < r.endMinutes)
  return run ? run.importPence : null
}

/**
 * The stored price points with the planned import price laid over each run, for the "why" tooltip only (never for the zones,
 * the price analysis or the cache, which must see what Octopus published).
 */
export function withDispatchPrices(storedPoints, runs) {
  const stored = Array.isArray(storedPoints) ? storedPoints : []
  if (!Array.isArray(runs) || runs.length === 0 || stored.length === 0) return stored
  const sorted = usablePoints(stored)
  const out = sorted.map(p => {
    const run = runs.find(r => p.timeMinutes >= r.startMinutes && p.timeMinutes < r.endMinutes)
    return run ? { ...p, importPrice: run.importPence } : p
  })
  for (const run of runs) {
    const at = storedAt(sorted, run.startMinutes)
    if (!out.some(p => p.timeMinutes === run.startMinutes)) out.push({ ...at, timeMinutes: run.startMinutes, importPrice: run.importPence })
    const after = storedAt(sorted, run.endMinutes)
    if (!out.some(p => p.timeMinutes === run.endMinutes)) out.push({ ...after, timeMinutes: run.endMinutes })
  }
  return out.sort((a, b) => a.timeMinutes - b.timeMinutes)
}

/**
 * The parts of the stretches still to come, as bands (start and end in ms) for the "Next 7 days" overview, minus what that
 * overview already draws as a published cheap rate (a dispatch inside the night window).
 * @param {Array} stretches - from normaliseDispatchPrices
 * @param {{ startMs: number, endMs: number }} range - the part of the axis that is drawn
 * @param {Array<{ startMs, endMs, assumed }>} cheapBands - the overview's cheap-rate bands (utils/assumedPricing.js)
 * @returns {Array<{ startMs: number, endMs: number, importPence: number }>}
 */
export function plannedDispatchBands(stretches, range, cheapBands = [], now = new Date()) {
  if (!Array.isArray(stretches) || !range) return []
  const nowMs = now instanceof Date ? now.getTime() : -Infinity
  // A repeated day's band is a guess about a day with no rates yet; it never hides a real planned charge
  const held = (Array.isArray(cheapBands) ? cheapBands : []).filter(b => !b.assumed).sort((a, b) => a.startMs - b.startMs)
  const bands = []
  for (const s of stretches) {
    let pieces = [[Math.max(s.start.getTime(), range.startMs, nowMs), Math.min(s.end.getTime(), range.endMs)]]
    for (const band of held) {
      pieces = pieces.flatMap(([from, to]) => {
        if (band.endMs <= from || band.startMs >= to) return [[from, to]]
        const left = band.startMs > from ? [[from, band.startMs]] : []
        const right = band.endMs < to ? [[band.endMs, to]] : []
        return [...left, ...right]
      })
    }
    for (const [startMs, endMs] of pieces) {
      if (endMs > startMs) bands.push({ startMs, endMs, importPence: s.importPence })
    }
  }
  return bands
}

/**
 * The overview's cheap-rate bands with the planned smart charges in them, as cheap as any other: a planned charge is a band like
 * a published cheap stretch (`assumed: false`, so it draws solid), and the part of a repeated ("assumed") band it covers is cut out
 * so the two are not drawn on top of each other. Display-only: the bands passed in are not changed.
 * @param {Array<{ startMs, endMs, assumed }>} cheapBands - from utils/assumedPricing.js priceBandsForDays
 * @param {Array<{ startMs, endMs, importPence }>} plannedBands - from plannedDispatchBands
 * @returns {Array<{ startMs, endMs, assumed }>} oldest first
 */
export function cheapBandsWithDispatches(cheapBands, plannedBands) {
  const cheap = Array.isArray(cheapBands) ? cheapBands : []
  const planned = Array.isArray(plannedBands) ? plannedBands : []
  if (planned.length === 0) return cheap
  const kept = cheap.flatMap(band => {
    if (!band.assumed) return [band]
    let pieces = [band]
    for (const p of planned) {
      pieces = pieces.flatMap(piece => {
        if (p.endMs <= piece.startMs || p.startMs >= piece.endMs) return [piece]
        const left = p.startMs > piece.startMs ? [{ ...piece, endMs: p.startMs }] : []
        const right = p.endMs < piece.endMs ? [{ ...piece, startMs: p.endMs }] : []
        return [...left, ...right]
      })
    }
    return pieces
  })
  const added = planned.map(p => ({ startMs: p.startMs, endMs: p.endMs, assumed: false, planned: true }))
  return [...kept, ...added].sort((a, b) => a.startMs - b.startMs)
}
