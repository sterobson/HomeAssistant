import { describe, expect, it } from 'vitest'
import { normaliseBatteryPlan, planLinesForDay } from './batteryDecisions.js'
import { normaliseAutoPlanSlots } from './autoPlan.js'
import {
  AUTO_MARKER_LABEL,
  EVENT_NEEDS_LABEL,
  RESERVE_CAPPED_LABEL,
  RESERVE_LABEL,
  autoEventMarker,
  planForZones,
  planLegendLabels,
  planNote,
  plannedPercentAt,
  withMarkerOnLine
} from './vppReserve.js'

// December: the house's wall clock is GMT, so UTC times are the wall times.
const at = (hour, minute = 0) => `2026-12-02T${String(hour).padStart(2, '0')}:${String(minute).padStart(2, '0')}:00Z`
const zone = (action, startMinutes, endMinutes, targetPercent = 20) => ({ ruleId: `${action}-${startMinutes}`, action, startMinutes, endMinutes, targetPercent })
const allDayAuto = zone('auto', 0, 1440)
const eveningExport = zone('export', 1020, 1200, 30)

// Kevin's shape: a 19:30 event, reserve points every 15 minutes from 07:00
function plan({ capped = (h) => h < 14.5, eventStart = at(19, 30), points, extra = {} } = {}) {
  const list = points || []
  if (!points) {
    for (let minutes = 7 * 60; minutes < 19 * 60 + 30; minutes += 15) {
      const hours = minutes / 60
      list.push({
        at: at(Math.floor(minutes / 60), minutes % 60),
        reservePercent: capped(hours) ? 100 : 66 + (19.5 - hours) * 6.7,
        holdPercent: 66,
        reserveCapped: capped(hours)
      })
    }
    list.push({ at: eventStart, reservePercent: 66, holdPercent: 66 })
  }
  return normaliseBatteryPlan({
    generatedAt: at(7),
    event: { start: eventStart, end: at(20, 30), direction: 'export', optedOut: false },
    points: list,
    ...extra
  })
}

describe('normaliseBatteryPlan, with the reserve capped and no points', () => {
  it('reads the capped flag and whether the event exceeds the battery', () => {
    const result = plan({ extra: { eventExceedsBattery: true } })
    expect(result.points[0].reserveCapped).toBe(true)
    expect(result.points[result.points.length - 1].reserveCapped).toBe(false)
    expect(result.eventExceedsBattery).toBe(true)
  })

  it('treats a missing capped flag (an older app) as not capped', () => {
    const result = normaliseBatteryPlan({
      event: { start: at(17) },
      points: [{ at: at(12), reservePercent: 40, holdPercent: 30 }]
    })
    expect(result.points[0].reserveCapped).toBe(false)
    expect(result.eventExceedsBattery).toBe(false)
  })

  it('keeps a plan with an event and no points, which is what the app sends for an event in an Auto zone', () => {
    const result = normaliseBatteryPlan({ event: { start: at(19, 30), end: at(20, 30), direction: 'export' }, points: [] })
    expect(result.points).toEqual([])
    expect(result.eventStart.toISOString()).toBe('2026-12-02T19:30:00.000Z')
    expect(result.eventDirection).toBe('export')
    expect(planLinesForDay(result, '2026-12-02')).toBeNull()
  })

  it('is still null with neither points nor a readable event', () => {
    expect(normaliseBatteryPlan({ event: null, points: [] })).toBeNull()
    expect(normaliseBatteryPlan({ event: { start: 'nonsense' }, points: [] })).toBeNull()
  })
})

describe('planLinesForDay with capped points and gaps', () => {
  it('marks the capped points, and no others', () => {
    const lines = planLinesForDay(plan(), '2026-12-02')
    expect(lines.points[0].reserveCapped).toBe(true)
    const noon = lines.points.find(p => p.minutes === 12 * 60)
    expect(noon.reserveCapped).toBe(true)
    const evening = lines.points.find(p => p.minutes === 18 * 60)
    expect(evening.reserveCapped).toBeUndefined()
    expect(planLegendLabels(lines).capped).toBe(true)
  })

  it('does not call a point between a capped and an uncapped one capped', () => {
    const lines = planLinesForDay(plan({
      points: [
        { at: '2026-12-01T23:55:00Z', reservePercent: 100, holdPercent: 66, reserveCapped: true },
        { at: '2026-12-02T00:05:00Z', reservePercent: 90, holdPercent: 66, reserveCapped: false },
        { at: '2026-12-02T00:20:00Z', reservePercent: 88, holdPercent: 66, reserveCapped: false }
      ]
    }), '2026-12-02')
    expect(lines.points[0].minutes).toBe(0)
    expect(lines.points[0].reserveCapped).toBeUndefined()
  })

  it('starts the line afresh after a stretch the app left out', () => {
    const lines = planLinesForDay(plan({
      points: [
        { at: at(9, 30), reservePercent: 50, holdPercent: 44 },
        { at: at(9, 45), reservePercent: 50, holdPercent: 44 },
        { at: at(13), reservePercent: 48, holdPercent: 44 },
        { at: at(13, 15), reservePercent: 47, holdPercent: 44 }
      ]
    }), '2026-12-02')
    // The last values carried on to the event start at 19:30 are a deliberate join, not a gap
    expect(lines.points.map(p => p.gapBefore === true)).toEqual([false, false, true, false, false])
  })

  it('does not interpolate across a stretch the app left out at midnight', () => {
    const lines = planLinesForDay(plan({
      points: [
        { at: '2026-12-02T22:30:00Z', reservePercent: 50, holdPercent: 44 },
        { at: '2026-12-02T22:45:00Z', reservePercent: 50, holdPercent: 44 },
        { at: '2026-12-03T01:15:00Z', reservePercent: 48, holdPercent: 44 },
        { at: '2026-12-03T01:30:00Z', reservePercent: 47, holdPercent: 44 }
      ],
      eventStart: '2026-12-03T01:30:00Z'
    }), '2026-12-02')
    expect(lines.points.map(p => p.minutes)).toEqual([1350, 1365])
  })

  it('carries whether the event exceeds the battery', () => {
    expect(planLinesForDay(plan({ extra: { eventExceedsBattery: true } }), '2026-12-02').eventExceedsBattery).toBe(true)
    expect(planLinesForDay(plan(), '2026-12-02').eventExceedsBattery).toBeUndefined()
  })
})

describe('planForZones', () => {
  it('leaves the plan alone with no zones or no Auto zone', () => {
    const p = plan()
    expect(planForZones(p, [])).toBe(p)
    expect(planForZones(p, [eveningExport])).toBe(p)
    expect(planForZones(null, [allDayAuto])).toBeNull()
  })

  it('hides every point when the event starts in an Auto zone', () => {
    const result = planForZones(plan(), [allDayAuto])
    expect(result.points).toEqual([])
    expect(result.eventStart.toISOString()).toBe('2026-12-02T19:30:00.000Z')
    expect(planLinesForDay(result, '2026-12-02')).toBeNull()
  })

  it('hides them even when only the event is inside the Auto zone (the run-up is manual)', () => {
    const result = planForZones(plan(), [zone('auto', 12 * 60, 1440)])
    expect(result.points).toEqual([])
  })

  it('keeps the points where a manual zone wins over the Auto one the event is in', () => {
    // Auto all day, but a manual export zone 17:00-20:00 covers the event at 19:30: the overlay acts there
    const result = planForZones(plan(), [allDayAuto, eveningExport])
    // ...but the run-up before 17:00 is Auto's, so those points go
    expect(result.points.length).toBeGreaterThan(0)
    expect(result.points.every(p => p.at.getTime() >= Date.parse(at(17)))).toBe(true)
  })

  it('drops only the Auto stretch when the event is in a manual zone', () => {
    const result = planForZones(plan(), [zone('auto', 10 * 60, 13 * 60), eveningExport])
    const minutes = result.points.map(p => p.at.getUTCHours() * 60 + p.at.getUTCMinutes())
    expect(minutes).toContain(9 * 60 + 45)
    expect(minutes).not.toContain(10 * 60)
    expect(minutes).not.toContain(12 * 60 + 45)
    expect(minutes).toContain(13 * 60)
  })
})

describe('plannedPercentAt', () => {
  const slots = normaliseAutoPlanSlots([
    { at: at(19), hours: 0.5, action: 'hold', socPercent: 60 },
    { at: at(19, 30), hours: 0.5, action: 'export', socPercent: 55 },
    { at: at(20), hours: 0.5, action: 'export', socPercent: 40 }
  ])

  it('is the charge at the end of the slot that ends at the instant', () => {
    expect(plannedPercentAt(slots, new Date(at(19, 30)))).toBe(60)
    expect(plannedPercentAt(slots, new Date(at(20)))).toBe(55)
  })

  it('is between the neighbouring slots inside a slot', () => {
    expect(plannedPercentAt(slots, new Date(at(19, 45)))).toBeCloseTo(57.5, 5)
  })

  it('is null when the plan does not reach the instant', () => {
    expect(plannedPercentAt(slots, new Date(at(23)))).toBeNull()
    expect(plannedPercentAt([], new Date(at(19)))).toBeNull()
    expect(plannedPercentAt(slots, null)).toBeNull()
  })
})

describe('autoEventMarker', () => {
  const autoPlan = {
    slots: normaliseAutoPlanSlots([
      { at: at(19), hours: 0.5, action: 'hold', socPercent: 61.6 },
      { at: at(19, 30), hours: 0.5, action: 'export', socPercent: 50 }
    ])
  }
  const now = new Date(at(8))

  it('names the planned charge at the event start, on the day of the event', () => {
    const marker = autoEventMarker(plan({ points: [] }), autoPlan, [allDayAuto], '2026-12-02', now)
    expect(marker).toEqual({ minutes: 19 * 60 + 30, percent: 62, label: `${AUTO_MARKER_LABEL}: 62%` })
  })

  it('works from a plan whose points were left out, as the app sends them for an event in an Auto zone', () => {
    const empty = normaliseBatteryPlan({ event: { start: at(19, 30), end: at(20, 30), direction: 'export' }, points: [] })
    expect(autoEventMarker(empty, autoPlan, [allDayAuto], '2026-12-02', now).percent).toBe(62)
  })

  it('is null when the event is not in an Auto zone: the reserve lines describe it', () => {
    expect(autoEventMarker(plan(), autoPlan, [eveningExport], '2026-12-02', now)).toBeNull()
    expect(autoEventMarker(plan(), autoPlan, [], '2026-12-02', now)).toBeNull()
  })

  it('is null on another day, for an opted-out or past event, or with no Auto plan to read', () => {
    expect(autoEventMarker(plan(), autoPlan, [allDayAuto], '2026-12-03', now)).toBeNull()
    expect(autoEventMarker(plan({ extra: { event: { start: at(19, 30), end: at(20, 30), direction: 'export', optedOut: true } } }), autoPlan, [allDayAuto], '2026-12-02', now)).toBeNull()
    expect(autoEventMarker(plan(), autoPlan, [allDayAuto], '2026-12-02', new Date(at(21)))).toBeNull()
    expect(autoEventMarker(plan(), null, [allDayAuto], '2026-12-02', now)).toBeNull()
    expect(autoEventMarker(plan({ extra: { event: { start: at(19, 30), end: at(20, 30), direction: 'import' } } }), autoPlan, [allDayAuto], '2026-12-02', now)).toBeNull()
    expect(autoEventMarker(null, autoPlan, [allDayAuto], '2026-12-02', now)).toBeNull()
  })
})

describe('withMarkerOnLine', () => {
  const marker = { minutes: 19 * 60 + 30, percent: 62, label: 'x' }

  it('puts the marker into the line in order, so it sits on it', () => {
    const line = [{ x: 18 * 60, y: 70 }, { x: 19 * 60, y: 66 }, { x: 20 * 60, y: 50 }]
    expect(withMarkerOnLine(line, marker).map(p => [p.x, p.y])).toEqual([[1080, 70], [1140, 66], [1170, 62], [1200, 50]])
  })

  it('replaces a point already at that minute, and leaves the line alone when it is outside it or there is no marker', () => {
    const line = [{ x: 1170, y: 60 }, { x: 1200, y: 50 }]
    expect(withMarkerOnLine(line, marker)).toEqual([{ x: 1170, y: 62 }, { x: 1200, y: 50 }])
    const early = [{ x: 600, y: 70 }, { x: 700, y: 60 }]
    expect(withMarkerOnLine(early, marker)).toBe(early)
    expect(withMarkerOnLine(early, null)).toBe(early)
    expect(withMarkerOnLine([], marker)).toEqual([])
  })
})

describe('legend and note wording', () => {
  it('names the lines for what they mean, in sentence case', () => {
    const lines = planLinesForDay(plan({ capped: () => false }), '2026-12-02')
    expect(planLegendLabels(lines)).toEqual({ reserve: RESERVE_LABEL, hold: EVENT_NEEDS_LABEL, capped: false })
    expect(RESERVE_LABEL).toBe('Kept for the VPP event')
    expect(EVENT_NEEDS_LABEL).toBe('Event needs')
  })

  it('says when the reserve is cut to full', () => {
    const lines = planLinesForDay(plan(), '2026-12-02')
    expect(planLegendLabels(lines).reserve).toBe(RESERVE_CAPPED_LABEL)
    expect(planNote(lines)).toContain('cut to 100%')
    expect(planNote(lines)).toContain('event needs')
  })

  it('says when the event is more than the battery holds', () => {
    const lines = planLinesForDay(plan({ capped: () => false, extra: { eventExceedsBattery: true } }), '2026-12-02')
    expect(planNote(lines)).toContain('more than this battery holds')
  })

  it('has no note when nothing was cut', () => {
    expect(planNote(planLinesForDay(plan({ capped: () => false }), '2026-12-02'))).toBeNull()
    expect(planNote(null)).toBeNull()
  })
})
