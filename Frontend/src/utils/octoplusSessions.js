// Octoplus sessions (Power Downs, Power Ups, booked Happy Hours) as the battery plan carries them in `sessions`: where
// they fall on the charts and what they are called. They are drawn as pink bands (owner, 2026-12-08), solid where the
// house is in them and pale where a Power Down is only offered.

import { HOUSE_TIME_ZONE, parseInstant, vppBandsForDay, wallClock } from './vppEvents.js'

const NAMES = { powerDown: 'Power Down', powerUp: 'Power Up', happyHour: 'Happy Hour' }

export function sessionName(kind) {
  return NAMES[kind] || 'Session'
}

/** The plan response's `sessions`, readable ones only, from the earliest. An older app or server sends none. */
export function normaliseSessions(raw) {
  const list = raw && Array.isArray(raw.sessions) ? raw.sessions : []
  return list
    .map(s => {
      if (!s || !NAMES[s.kind]) return null
      const start = parseInstant(s.start)
      const end = parseInstant(s.end)
      if (!start || !end || end <= start) return null
      const points = s.pointsPerKwh == null ? null : Number(s.pointsPerKwh)
      return { kind: s.kind, start, end, pointsPerKwh: Number.isFinite(points) ? points : null, joined: s.joined === true }
    })
    .filter(Boolean)
    .sort((a, b) => a.start - b.start)
}

/**
 * "Power Down 17:00–18:00, 144 points/kWh", with " (not joined)" for one that is only offered, and "free import" for a
 * Happy Hour.
 * @param {(time24: string) => string} formatTime - turns "HH:mm" into the user's time format
 */
export function sessionLabel(session, formatTime = t => t, timeZone = HOUSE_TIME_ZONE) {
  const clock = instant => {
    const w = wallClock(instant, timeZone)
    return formatTime(`${String(w.hour).padStart(2, '0')}:${String(w.minute).padStart(2, '0')}`)
  }
  let label = `${sessionName(session.kind)} ${clock(session.start)}–${clock(session.end)}`
  if (session.kind === 'powerDown' && session.pointsPerKwh != null) label += `, ${session.pointsPerKwh} points/kWh`
  if (session.kind === 'happyHour') label += ', free import'
  if (!session.joined) label += ' (not joined)'
  return label
}

/**
 * The part of each session on one local day, as minutes of that day for the chart's x axis (as vppBandsForDay).
 * Each band carries its session's `kind`, `joined` and `pointsPerKwh`.
 */
export function sessionBandsForDay(sessions, dateKey, timeZone = HOUSE_TIME_ZONE) {
  if (!Array.isArray(sessions)) return []
  const bands = []
  for (const session of sessions) {
    const [band] = vppBandsForDay([session], dateKey, timeZone)
    if (!band) continue
    bands.push({
      startMinutes: band.startMinutes,
      endMinutes: band.endMinutes,
      kind: session.kind,
      joined: session.joined,
      pointsPerKwh: session.pointsPerKwh,
      start: session.start,
      end: session.end
    })
  }
  return bands
}

/** The sessions that fall within [startMs, endMs), cut to it: the "Next 7 days" overview's bands. */
export function sessionBandsBetween(sessions, startMs, endMs) {
  if (!Array.isArray(sessions)) return []
  const bands = []
  for (const session of sessions) {
    const from = Math.max(session.start.getTime(), startMs)
    const to = Math.min(session.end.getTime(), endMs)
    if (to > from) bands.push({ startMs: from, endMs: to, kind: session.kind, joined: session.joined, session })
  }
  return bands
}

/**
 * Where to draw the labels above the plot: each pill centred on its band and kept inside the chart. One that would cover
 * the pill before it slides right, as long as it still reaches back over the middle of its own band; otherwise it is
 * left out (the full text is in the list above the chart).
 *
 * @param {Array<{ left: number, right: number, width: number }>} pills - the band's pixels and the pill's width
 * @returns {Array<number|null>} each pill's centre, or null to leave it out
 */
export function placePills(pills, areaLeft, areaRight, gap = 4) {
  let used = -Infinity
  return pills.map(p => {
    const middle = (p.left + p.right) / 2
    let centre = Math.max(areaLeft + p.width / 2, Math.min(areaRight - p.width / 2, middle))
    const clear = used + gap + p.width / 2
    if (centre < clear) {
      if (clear - p.width / 2 > middle || clear + p.width / 2 > areaRight) return null
      centre = clear
    }
    used = centre + p.width / 2
    return centre
  })
}
