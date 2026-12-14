import { describe, expect, it } from 'vitest'
import {
  decisionSegmentsForDay,
  decisionStateLabel,
  decisionTooltipLines,
  decisionsQueryRange,
  isBoostDecision,
  isVppDecision,
  localDayWindow,
  normaliseBatteryPlan,
  normaliseDecisions,
  planLinesForDay,
  segmentAtMinute
} from './batteryDecisions.js'

const decision = (at, state, cause = 'zone', extra = {}) => ({
  at, state, cause, reason: '', zoneRuleId: null, vppEventStart: null, batteryPercent: null, ...extra
})
const decisions = (...raw) => normaliseDecisions(raw)
const span = (segments) => segments.map(s => [s.startMinutes, s.endMinutes, s.state])

describe('normaliseDecisions', () => {
  it('reads .NET instants, sorts oldest first and drops unreadable ones', () => {
    const result = normaliseDecisions([
      decision('2026-12-02T17:00:00.0000000Z', 'ForceDischarging', 'vpp', { vppEventStart: '2026-12-02T17:00:00Z', batteryPercent: '61.5' }),
      decision('not a date', 'Stopped'),
      decision('2026-12-02T09:00:00Z', 'NormalTOU', 'default'),
      null
    ])
    expect(result.map(d => d.at.toISOString())).toEqual(['2026-12-02T09:00:00.000Z', '2026-12-02T17:00:00.000Z'])
    expect(result[1].vppEventStart.toISOString()).toBe('2026-12-02T17:00:00.000Z')
    expect(result[1].batteryPercent).toBe(61.5)
    expect(result[0].vppEventStart).toBeNull()
  })

  it('returns nothing for a missing list', () => {
    expect(normaliseDecisions(undefined)).toEqual([])
  })
})

describe('localDayWindow / decisionsQueryRange', () => {
  it('is UTC midnight to midnight in winter', () => {
    expect(decisionsQueryRange('2026-12-02')).toEqual({
      from: '2026-12-02T00:00:00.000Z',
      to: '2026-12-03T00:00:00.000Z'
    })
  })

  it('starts an hour earlier in summer', () => {
    expect(decisionsQueryRange('2026-07-02')).toEqual({
      from: '2026-07-01T23:00:00.000Z',
      to: '2026-07-02T23:00:00.000Z'
    })
  })

  it('is 23 hours on the day the clocks go forward and 25 on the day they go back', () => {
    const spring = localDayWindow('2026-03-29')
    expect(spring.start.toISOString()).toBe('2026-03-29T00:00:00.000Z')
    expect(spring.end.toISOString()).toBe('2026-03-29T23:00:00.000Z')

    const autumn = localDayWindow('2026-10-25')
    expect(autumn.start.toISOString()).toBe('2026-10-24T23:00:00.000Z')
    expect(autumn.end.toISOString()).toBe('2026-10-26T00:00:00.000Z')
  })

  it('is null for no date', () => {
    expect(decisionsQueryRange('')).toBeNull()
    expect(decisionsQueryRange('rubbish')).toBeNull()
  })
})

describe('decisionSegmentsForDay', () => {
  it('starts the decision carried in from before the day at midnight', () => {
    const list = decisions(
      decision('2026-12-01T23:30:00Z', 'ForceCharging'),
      decision('2026-12-02T05:30:00Z', 'NormalTOU', 'default')
    )
    const segments = decisionSegmentsForDay(list, '2026-12-02', new Date('2026-12-02T12:00:00Z'))
    expect(span(segments)).toEqual([[0, 330, 'ForceCharging'], [330, 720, 'NormalTOU']])
    // The tooltip still says when it really began.
    expect(segments[0].start.toISOString()).toBe('2026-12-01T23:30:00.000Z')
  })

  it('runs the last decision to now on today', () => {
    const list = decisions(decision('2026-12-02T14:00:00Z', 'Stopped', 'vpp'))
    const [segment] = decisionSegmentsForDay(list, '2026-12-02', new Date('2026-12-02T15:20:00Z'))
    expect([segment.startMinutes, segment.endMinutes]).toEqual([840, 920])
    expect(segment.running).toBe(true)
    expect(segment.end.toISOString()).toBe('2026-12-02T15:20:00.000Z')
  })

  it('draws a past day to midnight without claiming to know when its last decision ended', () => {
    const list = decisions(
      decision('2026-11-20T02:00:00Z', 'ForceCharging'),
      decision('2026-11-20T05:00:00Z', 'NormalTOU', 'default'),
      decision('2026-11-20T16:00:00Z', 'ForceDischarging')
    )
    const segments = decisionSegmentsForDay(list, '2026-11-20', new Date('2026-12-02T12:00:00Z'))
    expect(span(segments)).toEqual([[120, 300, 'ForceCharging'], [300, 960, 'NormalTOU'], [960, 1440, 'ForceDischarging']])
    expect(segments.some(s => s.running)).toBe(false)
    expect(segments[2].end).toBeNull()
    expect(segments[0].end.toISOString()).toBe('2026-11-20T05:00:00.000Z')
  })

  it('clips a decision that runs into the next day at midnight', () => {
    const list = decisions(
      decision('2026-11-20T23:30:00Z', 'ForceCharging'),
      decision('2026-11-21T05:30:00Z', 'NormalTOU')
    )
    const segments = decisionSegmentsForDay(list, '2026-11-20', new Date('2026-12-02T12:00:00Z'))
    expect(span(segments)).toEqual([[1410, 1440, 'ForceCharging']])
    expect(segments[0].end.toISOString()).toBe('2026-11-21T05:30:00.000Z')
  })

  it('maps instants to London wall-clock minutes in summer', () => {
    // 22:30 UTC on 1 July is 23:30 BST that day; 04:30 UTC on 2 July is 05:30 BST.
    const list = decisions(
      decision('2026-07-01T22:30:00Z', 'ForceCharging'),
      decision('2026-07-02T04:30:00Z', 'NormalTOU')
    )
    const segments = decisionSegmentsForDay(list, '2026-07-02', new Date('2026-07-02T06:00:00Z'))
    expect(span(segments)).toEqual([[0, 330, 'ForceCharging'], [330, 420, 'NormalTOU']])
  })

  it('handles the day the clocks go forward', () => {
    // 01:00 GMT becomes 02:00 BST at 01:00 UTC on 29 March 2026.
    const list = decisions(
      decision('2026-03-29T00:30:00Z', 'ForceCharging'),
      decision('2026-03-29T04:00:00Z', 'NormalTOU')
    )
    const segments = decisionSegmentsForDay(list, '2026-03-29', new Date('2026-03-29T10:00:00Z'))
    // 00:30 GMT → 05:00 BST, then self-use to 11:00 BST.
    expect(span(segments)).toEqual([[30, 300, 'ForceCharging'], [300, 660, 'NormalTOU']])
  })

  it('never gives a segment in the repeated hour of the clocks-back night zero width', () => {
    // 25 October 2026: 01:00-02:00 happens twice. 01:10 BST is 00:10 UTC; 01:05 GMT is 01:05 UTC.
    const list = decisions(
      decision('2026-10-25T00:10:00Z', 'Stopped', 'vpp'),
      decision('2026-10-25T00:40:00Z', 'ForceCharging'),
      decision('2026-10-25T01:05:00Z', 'NormalTOU')
    )
    const segments = decisionSegmentsForDay(list, '2026-10-25', new Date('2026-10-25T03:00:00Z'))
    for (const s of segments) expect(s.endMinutes).toBeGreaterThan(s.startMinutes)
    expect(segments[0].startMinutes).toBe(70)
    expect(segments[0].endMinutes).toBe(100)
    // 01:40 BST → 01:05 GMT: backwards on the wall clock, so it keeps its real 25 minutes.
    expect(segments[1].startMinutes).toBe(100)
    expect(segments[1].endMinutes).toBe(125)
    expect(segments[2]).toMatchObject({ startMinutes: 65, endMinutes: 180, running: true })
  })

  it('has nothing for a day after now, or with no decisions', () => {
    const list = decisions(decision('2026-12-02T14:00:00Z', 'Stopped'))
    expect(decisionSegmentsForDay(list, '2026-12-03', new Date('2026-12-02T15:00:00Z'))).toEqual([])
    expect(decisionSegmentsForDay([], '2026-12-02')).toEqual([])
  })

  it('keeps self-use segments, which still need a tooltip', () => {
    const list = decisions(decision('2026-12-01T20:00:00Z', 'NormalTOU', 'default'))
    const segments = decisionSegmentsForDay(list, '2026-12-02', new Date('2026-12-02T10:00:00Z'))
    expect(span(segments)).toEqual([[0, 600, 'NormalTOU']])
  })
})

describe('segmentAtMinute', () => {
  const segments = [
    { startMinutes: 0, endMinutes: 300, state: 'ForceCharging' },
    { startMinutes: 300, endMinutes: 1440, state: 'NormalTOU' }
  ]

  it('finds the segment under a minute, the later one at a boundary', () => {
    expect(segmentAtMinute(segments, 0).state).toBe('ForceCharging')
    expect(segmentAtMinute(segments, 299.5).state).toBe('ForceCharging')
    expect(segmentAtMinute(segments, 300).state).toBe('NormalTOU')
    expect(segmentAtMinute(segments, 1440).state).toBe('NormalTOU')
  })

  it('is null off the segments', () => {
    expect(segmentAtMinute([{ startMinutes: 0, endMinutes: 60 }], 90)).toBeNull()
    expect(segmentAtMinute(segments, NaN)).toBeNull()
    expect(segmentAtMinute(null, 10)).toBeNull()
  })
})

describe('wording', () => {
  it('names each state', () => {
    expect(decisionStateLabel('ForceCharging')).toBe('Charging')
    expect(decisionStateLabel('ForceDischarging')).toBe('Discharging')
    expect(decisionStateLabel('Stopped')).toBe('Holding (battery stopped)')
    expect(decisionStateLabel('NormalTOU')).toBe('Self-use')
    expect(decisionStateLabel('SomethingNew')).toBe('SomethingNew')
  })

  it('knows a VPP decision from a zone one', () => {
    expect(isVppDecision({ cause: 'vpp' })).toBe(true)
    expect(isVppDecision({ cause: 'zone' })).toBe(false)
    expect(isVppDecision(null)).toBe(false)
  })
})

describe('decisionTooltipLines', () => {
  const now = new Date('2026-12-02T15:20:00Z')

  it('says a VPP hold was for the event, and when the event is', () => {
    const list = decisions(decision('2026-12-02T14:00:00Z', 'Stopped', 'vpp', {
      reason: 'Holding 45% for the event',
      vppEventStart: '2026-12-02T17:00:00Z',
      batteryPercent: 45.2
    }))
    const [segment] = decisionSegmentsForDay(list, '2026-12-02', now)
    expect(decisionTooltipLines(segment, '2026-12-02')).toEqual([
      'Holding (battery stopped) (VPP)',
      'Since 14:00',
      'Holding 45% for the event',
      'For the VPP event at 17:00',
      'Battery at 45% when it started'
    ])
  })

  it('gives a zone charge its time range and no VPP line', () => {
    const list = decisions(
      decision('2026-12-02T02:00:00Z', 'ForceCharging', 'zone', { reason: 'Zone: import to 95%' }),
      decision('2026-12-02T05:30:00Z', 'NormalTOU', 'default')
    )
    const [segment] = decisionSegmentsForDay(list, '2026-12-02', now)
    expect(decisionTooltipLines(segment, '2026-12-02')).toEqual(['Charging', '02:00–05:30', 'Zone: import to 95%'])
  })

  it('names the day of an event, or of a start, that is not on the day shown', () => {
    const list = decisions(
      decision('2026-12-01T23:30:00Z', 'ForceCharging', 'vpp', { vppEventStart: '2026-12-03T17:00:00Z' }),
      decision('2026-12-02T05:30:00Z', 'NormalTOU', 'default')
    )
    const [segment] = decisionSegmentsForDay(list, '2026-12-02', now)
    const lines = decisionTooltipLines(segment, '2026-12-02')
    expect(lines[1]).toBe('Tue 1 Dec, 23:30–05:30')
    expect(lines[2]).toBe('For the VPP event on Thu 3 Dec at 17:00')
  })

  it('says a past day\'s last decision went on past midnight, never "now"', () => {
    const list = decisions(decision('2026-11-20T16:00:00Z', 'ForceDischarging'))
    const [segment] = decisionSegmentsForDay(list, '2026-11-20', now)
    expect(decisionTooltipLines(segment, '2026-11-20')[1]).toBe('From 16:00, past midnight')
  })

  it('formats times through the given formatter', () => {
    const list = decisions(decision('2026-12-02T14:00:00Z', 'ForceDischarging'))
    const [segment] = decisionSegmentsForDay(list, '2026-12-02', now)
    expect(decisionTooltipLines(segment, '2026-12-02', t => `<${t}>`)[1]).toBe('Since <14:00>')
  })
})

describe('normaliseBatteryPlan', () => {
  const plan = (extra = {}) => ({
    generatedAt: '2026-12-02T12:00:00.0000000Z',
    event: { start: '2026-12-02T17:00:00Z', end: '2026-12-02T18:00:00Z', direction: 'export', optedOut: false, cancelled: false },
    points: [
      { at: '2026-12-02T12:15:00Z', reservePercent: 40, holdPercent: 30 },
      { at: '2026-12-02T12:00:00Z', reservePercent: 40, holdPercent: 28 }
    ],
    ...extra
  })

  it('reads and sorts the points', () => {
    const result = normaliseBatteryPlan(plan())
    expect(result.points.map(p => p.holdPercent)).toEqual([28, 30])
    expect(result.eventStart.toISOString()).toBe('2026-12-02T17:00:00.000Z')
  })

  it('is null with no plan, no points and no event, or a cancelled event', () => {
    expect(normaliseBatteryPlan(null)).toBeNull()
    expect(normaliseBatteryPlan(plan({ points: [], event: null }))).toBeNull()
    expect(normaliseBatteryPlan(plan({ event: { start: '2026-12-02T17:00:00Z', cancelled: true } }))).toBeNull()
  })

  it('keeps an opted-out event\'s plan', () => {
    expect(normaliseBatteryPlan(plan({ event: { start: '2026-12-02T17:00:00Z', optedOut: true } }))).not.toBeNull()
  })
})

describe('planLinesForDay', () => {
  const plan = (points, eventStart = '2026-12-02T17:00:00Z') => normaliseBatteryPlan({
    generatedAt: points[0].at,
    event: eventStart ? { start: eventStart, end: eventStart } : null,
    points
  })

  it('runs from the first point to the event start, carrying the last values on', () => {
    const lines = planLinesForDay(plan([
      { at: '2026-12-02T15:00:00Z', reservePercent: 40, holdPercent: 30 },
      { at: '2026-12-02T15:15:00Z', reservePercent: 42, holdPercent: 32 }
    ]), '2026-12-02')
    expect(lines.points).toEqual([
      { minutes: 900, reservePercent: 40, holdPercent: 30 },
      { minutes: 915, reservePercent: 42, holdPercent: 32 },
      { minutes: 1020, reservePercent: 42, holdPercent: 32 }
    ])
    expect(lines.eventStartMinutes).toBe(1020)
  })

  it('clips at midnight, interpolating the values there', () => {
    // Close together, as the app's points are (15 minutes): a step over 20 minutes is read as a stretch it left out
    const points = [
      { at: '2026-12-02T23:55:00Z', reservePercent: 20, holdPercent: 20 },
      { at: '2026-12-03T00:05:00Z', reservePercent: 40, holdPercent: 30 }
    ]
    const today = planLinesForDay(plan(points, '2026-12-03T17:00:00Z'), '2026-12-02')
    expect(today.points).toEqual([
      { minutes: 1435, reservePercent: 20, holdPercent: 20 },
      { minutes: 1440, reservePercent: 30, holdPercent: 25 }
    ])
    expect(today.eventStartMinutes).toBeNull()

    const tomorrow = planLinesForDay(plan(points, '2026-12-03T17:00:00Z'), '2026-12-03')
    expect(tomorrow.points[0]).toEqual({ minutes: 0, reservePercent: 30, holdPercent: 25 })
    expect(tomorrow.points[tomorrow.points.length - 1]).toEqual({ minutes: 1020, reservePercent: 40, holdPercent: 30 })
    expect(tomorrow.points[1]).toEqual({ minutes: 5, reservePercent: 40, holdPercent: 30 })
    expect(tomorrow.eventStartMinutes).toBe(1020)
  })

  it('is in London time in summer', () => {
    const lines = planLinesForDay(plan([
      { at: '2026-07-02T15:00:00Z', reservePercent: 40, holdPercent: 30 }
    ], '2026-07-02T16:00:00Z'), '2026-07-02')
    expect(lines.points.map(p => p.minutes)).toEqual([960, 1020])
  })

  it('is null on a day the plan does not reach', () => {
    const p = plan([{ at: '2026-12-02T15:00:00Z', reservePercent: 40, holdPercent: 30 }])
    expect(planLinesForDay(p, '2026-12-01')).toBeNull()
    expect(planLinesForDay(p, '2026-12-03')).toBeNull()
    expect(planLinesForDay(null, '2026-12-02')).toBeNull()
  })
})

describe('battery boost decisions', () => {
  it('are recognised and named in the strip tooltip', () => {
    const segments = decisionSegmentsForDay(
      decisions(decision('2026-12-02T12:00:00Z', 'Stopped', 'boost', { reason: 'Holding now: your battery boost until 16:00' })),
      '2026-12-02', new Date('2026-12-02T13:00:00Z'))
    expect(isBoostDecision(segments[0])).toBe(true)
    expect(isBoostDecision({ cause: 'zone' })).toBe(false)
    expect(decisionTooltipLines(segments[0], '2026-12-02')).toEqual([
      'Holding (battery stopped) (your battery action)',
      'Since 12:00',
      'Holding now: your battery boost until 16:00'
    ])
  })
})
