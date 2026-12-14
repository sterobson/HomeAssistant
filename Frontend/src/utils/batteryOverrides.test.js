import { describe, expect, it } from 'vitest'
import { normaliseUsageBoosts } from './usageBoosts.js'
import {
  addOverride,
  BOOST_KINDS,
  bannerText,
  boostButtonSummary,
  chargeFor,
  conflictingOverrides,
  currentOverrides,
  defaultOverrideForm,
  boostsForSave,
  normaliseBoosts,
  describeOverride,
  effectAt,
  endOfToday,
  formToOverride,
  holdUntil,
  kindText,
  kindsConflict,
  nextWholeHour,
  noExportToday,
  normaliseOverrides,
  overrideBandsForDay,
  overrideStatus,
  overrideStatusText,
  overrideToForm,
  overridesForSave,
  validateOverride,
  vppEventsInTheWay,
  vppWarningText,
  withoutOverride
} from './batteryOverrides.js'

const NOON = new Date('2026-12-02T12:10:00Z')
const at = (h, m = 0, day = 2) => new Date(Date.UTC(2026, 11, day, h, m))
const make = (id, kind, start, end, extra = {}) => ({ id, kind, start, end, targetPercent: null, created: start, ...extra })

describe('normaliseOverrides', () => {
  it('keeps readable ones in start order and drops the rest', () => {
    const result = normaliseOverrides([
      { id: 'b', kind: 'hold', start: '2026-12-02T15:00:00Z', end: '2026-12-02T16:00:00Z', created: '2026-12-02T12:00:00Z' },
      { id: 'a', kind: 'charge', start: '2026-12-02T13:00:00Z', end: '2026-12-02T14:00:00Z', targetPercent: 80 },
      { id: 'x', kind: 'explode', start: '2026-12-02T13:00:00Z', end: '2026-12-02T14:00:00Z' },
      { id: 'y', kind: 'hold', start: '2026-12-02T16:00:00Z', end: '2026-12-02T15:00:00Z' },
      { id: 'z', kind: 'charge', start: '2026-12-02T13:00:00Z', end: '2026-12-02T14:00:00Z', targetPercent: 140 },
      { id: 'w', kind: 'hold', start: 'nope', end: 'nope' },
      null
    ])
    expect(result.map(o => o.id)).toEqual(['a', 'b'])
    expect(result[0].targetPercent).toBe(80)
    // no created: the start stands in
    expect(result[0].created.toISOString()).toBe('2026-12-02T13:00:00.000Z')
  })

  it('ignores a target on a kind that takes none', () => {
    const [hold] = normaliseOverrides([{ id: 'h', kind: 'hold', start: '2026-12-02T13:00:00Z', end: '2026-12-02T14:00:00Z', targetPercent: 50 }])
    expect(hold.targetPercent).toBeNull()
  })
})

describe('what is saved', () => {
  it('leaves out finished overrides (no history) and writes the rest in the API shape', () => {
    const list = [
      make('over', 'hold', at(9), at(10)),
      make('running', 'charge', at(11), at(13), { targetPercent: 80, created: at(10, 55) }),
      make('later', 'noExport', at(20), at(23))
    ]
    const saved = overridesForSave(list, NOON)
    expect(saved.map(o => o.id)).toEqual(['running', 'later'])
    expect(saved[0]).toEqual({
      id: 'running', kind: 'charge', start: '2026-12-02T11:00:00.000Z', end: '2026-12-02T13:00:00.000Z',
      created: '2026-12-02T10:55:00.000Z', targetPercent: 80
    })
    expect('targetPercent' in saved[1]).toBe(false)
  })

  it('cancelling removes one, started or not', () => {
    const list = [make('a', 'hold', at(11), at(13)), make('b', 'hold', at(14), at(15))]
    expect(withoutOverride(list, 'a').map(o => o.id)).toEqual(['b'])
    expect(currentOverrides(list, at(13, 30)).map(o => o.id)).toEqual(['b'])
  })

  it('knows where each stands', () => {
    const o = make('a', 'hold', at(13), at(14))
    expect(overrideStatus(o, NOON)).toBe('upcoming')
    expect(overrideStatus(o, at(13, 30))).toBe('underway')
    expect(overrideStatus(o, at(14))).toBe('ended')
  })
})

describe('which one is in force', () => {
  it('is the newest mode, with no export beside it', () => {
    const list = [make('old', 'hold', at(12), at(16), { created: at(11) }), make('new', 'charge', at(12), at(13), { created: at(12, 5) }), make('ne', 'noExport', at(12), at(23))]
    expect(effectAt(list, at(12, 30)).mode.id).toBe('new')
    expect(effectAt(list, at(12, 30)).noExport.id).toBe('ne')
    expect(effectAt(list, at(13, 30)).mode.id).toBe('old')
  })

  it('has a discharge and a no export meet in favour of the newer', () => {
    const newerDischarge = [make('ne', 'noExport', at(12), at(23), { created: at(11) }), make('d', 'discharge', at(12), at(14), { created: at(11, 30) })]
    expect(effectAt(newerDischarge, at(13)).mode.id).toBe('d')
    expect(effectAt(newerDischarge, at(13)).noExport).toBeNull()
    const newerNoExport = [make('d', 'discharge', at(12), at(14), { created: at(11) }), make('ne', 'noExport', at(12), at(23), { created: at(11, 30) })]
    expect(effectAt(newerNoExport, at(13)).mode).toBeNull()
    expect(effectAt(newerNoExport, at(13)).noExport.id).toBe('ne')
  })

  it('is nothing outside every override, the end excluded', () => {
    const list = [make('a', 'hold', at(16), at(17))]
    expect(effectAt(list, at(15, 59))).toEqual({ mode: null, noExport: null })
    expect(effectAt(list, at(16)).mode.id).toBe('a')
    expect(effectAt(list, at(17))).toEqual({ mode: null, noExport: null })
  })
})

describe('conflicts: the newest wins and the page says which', () => {
  it('says which kinds cannot share time', () => {
    expect(kindsConflict('charge', 'hold')).toBe(true)
    expect(kindsConflict('hold', 'discharge')).toBe(true)
    expect(kindsConflict('noExport', 'noExport')).toBe(true)
    expect(kindsConflict('noExport', 'discharge')).toBe(true)
    expect(kindsConflict('noExport', 'charge')).toBe(false)
    expect(kindsConflict('hold', 'noExport')).toBe(false)
  })

  it('has a charge that starts now take over from a running hold, which carries on after it', () => {
    const hold = make('h', 'hold', at(11), at(16))
    const { list, notes } = addOverride([hold], chargeFor(NOON, 1), NOON)
    expect(list.map(o => [o.kind, o.start.toISOString(), o.end.toISOString()])).toEqual([
      ['hold', '2026-12-02T11:00:00.000Z', '2026-12-02T12:10:00.000Z'],
      ['charge', '2026-12-02T12:10:00.000Z', '2026-12-02T13:10:00.000Z'],
      ['hold', '2026-12-02T13:10:00.000Z', '2026-12-02T16:00:00.000Z']
    ])
    expect(notes).toEqual(['Hold until 16:00 pauses for this, then carries on'])
    // the part of the hold already gone has ended, so saving drops it; the part after the charge is kept
    expect(overridesForSave(list, NOON).map(o => o.kind)).toEqual(['charge', 'hold'])
  })

  it('ends a running hold early when the new one outlasts it', () => {
    const { list, notes } = addOverride([make('h', 'hold', at(11), at(13))], chargeFor(NOON, 2), NOON)
    expect(list.map(o => [o.kind, o.end.toISOString()])).toEqual([['hold', '2026-12-02T12:10:00.000Z'], ['charge', '2026-12-02T14:10:00.000Z']])
    expect(notes).toEqual(['Hold until 13:00 ends when this starts'])
  })

  it('replaces one that lies wholly inside, and stamps the new one as the newest', () => {
    const inside = make('h', 'hold', at(13), at(14), { created: at(9) })
    const incoming = make('c', 'charge', at(12), at(15))
    const { list, notes } = addOverride([inside], incoming, NOON)
    expect(list.map(o => o.id)).toEqual(['c'])
    expect(list[0].created).toEqual(NOON)
    expect(notes).toEqual(['Hold from 13:00 until 14:00 is replaced'])
  })

  it('splits one that spans the new one, and moves the start of one that begins inside it', () => {
    const wide = make('wide', 'hold', at(12), at(20))
    const split = addOverride([wide], make('c', 'charge', at(14), at(15)), NOON)
    expect(split.list.map(o => [o.kind, o.start.getUTCHours(), o.end.getUTCHours()])).toEqual([['hold', 12, 14], ['charge', 14, 15], ['hold', 15, 20]])
    expect(new Set(split.list.map(o => o.id)).size).toBe(3)
    expect(split.notes[0]).toMatch(/pauses for this, then carries on$/)

    const postponed = addOverride([make('h', 'hold', at(14), at(18))], make('c', 'charge', at(13), at(15)), NOON)
    expect(postponed.list.map(o => [o.kind, o.start.getUTCHours(), o.end.getUTCHours()])).toEqual([['charge', 13, 15], ['hold', 15, 18]])
    expect(postponed.notes[0]).toMatch(/starts again when this ends$/)
  })

  it('leaves compatible and separate ones alone', () => {
    const list = [make('ne', 'noExport', at(12), at(23)), make('later', 'hold', at(18), at(19))]
    const { list: result, notes } = addOverride(list, make('c', 'charge', at(12), at(14)), NOON)
    expect(result.map(o => o.id).sort()).toEqual(['c', 'later', 'ne'])
    expect(notes).toEqual([])
    expect(conflictingOverrides(list, make('c', 'charge', at(12), at(14)))).toEqual([])
  })

  it('treats an edit as a replacement of itself, with a fresh creation time', () => {
    const original = make('a', 'hold', at(12), at(16), { created: at(9) })
    const edited = { ...original, end: at(17) }
    const { list, notes } = addOverride([original], edited, NOON)
    expect(list).toHaveLength(1)
    expect(list[0].end).toEqual(at(17))
    expect(list[0].created).toEqual(NOON)
    expect(notes).toEqual([])
  })
})

describe('validateOverride', () => {
  const good = { kind: 'hold', start: NOON, end: at(16), targetPercent: null }

  it('accepts a sensible one', () => {
    expect(validateOverride(good, NOON)).toBe('')
    expect(validateOverride({ ...good, kind: 'charge', targetPercent: 80 }, NOON)).toBe('')
  })

  it('refuses what cannot work, in sentence case', () => {
    expect(validateOverride({ ...good, kind: '' }, NOON)).toBe('Choose what the boost should do.')
    expect(validateOverride({ ...good, end: null }, NOON)).toBe('Choose a start and an end.')
    expect(validateOverride({ ...good, end: NOON }, NOON)).toBe('The end must be after the start.')
    expect(validateOverride({ ...good, start: at(9), end: at(10) }, NOON)).toBe('The end must be in the future.')
    expect(validateOverride({ ...good, kind: 'charge', targetPercent: 120 }, NOON)).toBe('The level must be between 0 and 100%.')
  })

  it('allows up to the end of the last prediction day, and no further', () => {
    // From the 2nd the last day is the 9th, which ends at midnight on the 10th
    expect(validateOverride({ ...good, end: at(23, 59, 9) }, NOON)).toBe('')
    expect(validateOverride({ ...good, end: at(0, 1, 10) }, NOON)).toMatch(/at most 7 days ahead/)
    expect(validateOverride({ ...good, start: at(0, 0, 10), end: at(2, 0, 10) }, NOON)).toMatch(/after the last day/)
  })
})

describe('the quick actions', () => {
  it('charges for an hour from now', () => {
    const o = chargeFor(NOON)
    expect(o.kind).toBe('charge')
    expect(o.start).toEqual(NOON)
    expect(o.end).toEqual(new Date('2026-12-02T13:10:00Z'))
    expect(chargeFor(NOON, 2, 90)).toMatchObject({ targetPercent: 90, end: new Date('2026-12-02T14:10:00Z') })
  })

  it('holds until a time today, or tomorrow when it has passed', () => {
    expect(holdUntil(NOON, '16:00').end).toEqual(at(16))
    expect(holdUntil(NOON, '09:00').end).toEqual(at(9, 0, 3))
    expect(holdUntil(NOON, 'nonsense')).toBeNull()
  })

  it('holds until the right time in British Summer Time too', () => {
    const summer = new Date('2026-07-15T11:00:00Z') // 12:00 in London
    expect(holdUntil(summer, '16:00').end).toEqual(new Date('2026-07-15T15:00:00Z'))
  })

  it("doesn't export until the midnight that ends today, on the house's clock", () => {
    expect(noExportToday(NOON).end).toEqual(new Date('2026-12-03T00:00:00Z'))
    const summer = new Date('2026-07-15T11:00:00Z')
    expect(endOfToday(summer)).toEqual(new Date('2026-07-15T23:00:00Z'))
  })

  it('starts the hold time picker at the next whole hour', () => {
    expect(nextWholeHour(NOON)).toBe('13:00')
  })
})

describe('the editor form', () => {
  it('starts as a charge now, for an hour, and has no energy field: planned usage has its own dialog', () => {
    const charge = formToOverride(defaultOverrideForm(NOON), NOON)
    expect(charge).toMatchObject({ kind: 'charge', targetPercent: null })
    expect(charge.start).toEqual(NOON)
    expect(charge.end).toEqual(new Date('2026-12-02T13:10:00Z'))
    expect(charge).not.toHaveProperty('kwh')
    expect(defaultOverrideForm(NOON)).not.toHaveProperty('kwh')
    expect(formToOverride(defaultOverrideForm(NOON, undefined, 'hold'), NOON).kind).toBe('hold')
  })

  it('reads a later start and an until time, and a level for charge only', () => {
    const form = { ...defaultOverrideForm(NOON, undefined, 'charge'), kind: 'charge', startMode: 'later', startDate: '2026-12-02', startTime: '14:00', endMode: 'until', endDate: '2026-12-02', endTime: '16:30', target: '85' }
    const o = formToOverride(form, NOON)
    expect(o.start).toEqual(at(14))
    expect(o.end).toEqual(at(16, 30))
    expect(o.targetPercent).toBe(85)
    expect(formToOverride({ ...form, kind: 'hold' }, NOON).targetPercent).toBeNull()
  })

  it('reads a duration in hours and minutes, and nothing for a zero one', () => {
    const form = { ...defaultOverrideForm(NOON, undefined, 'charge'), durationHours: '2', durationMinutes: '30' }
    expect(formToOverride(form, NOON).end).toEqual(new Date('2026-12-02T14:40:00Z'))
    expect(formToOverride({ ...form, durationHours: '0', durationMinutes: '0' }, NOON).end).toBeNull()
  })

  it('round-trips a stored override through the form', () => {
    const o = make('a', 'discharge', at(14), at(16, 30), { targetPercent: 30 })
    const back = formToOverride(overrideToForm(o), NOON)
    expect(back.kind).toBe('discharge')
    expect(back.start).toEqual(at(14))
    expect(back.end).toEqual(at(16, 30))
    expect(back.targetPercent).toBe(30)
  })
})

describe('the words', () => {
  it('names a kind with its level', () => {
    expect(kindText(make('a', 'charge', at(13), at(14)))).toBe('Charge now')
    expect(kindText(make('a', 'charge', at(13), at(14), { targetPercent: 80 }))).toBe('Charge to 80%')
    expect(kindText(make('a', 'discharge', at(13), at(14), { targetPercent: 30 }))).toBe('Discharge to 30%')
    expect(kindText(make('a', 'noExport', at(13), at(14)))).toBe(`Don't export`)
  })

  it('describes when, for the list', () => {
    expect(describeOverride(make('a', 'hold', at(11), at(16)), t => t, NOON)).toBe('Hold until 16:00')
    expect(describeOverride(make('a', 'hold', at(14), at(16)), t => t, NOON)).toBe('Hold from 14:00 until 16:00')
    expect(describeOverride(make('a', 'charge', at(14), at(16)), t => t, NOON)).toBe('Charge from 14:00 until 16:00')
    expect(describeOverride(make('a', 'noExport', at(11), new Date('2026-12-03T00:00:00Z')), t => t, NOON)).toBe(`Don't export until midnight`)
    expect(describeOverride(make('a', 'charge', at(11), at(7, 0, 3), { targetPercent: 90 }), t => t, NOON)).toBe('Charge to 90% until tomorrow 07:00')
    expect(describeOverride(make('a', 'hold', at(11), at(9, 30, 7)), t => t, NOON)).toBe('Hold until Mon 7 Dec 09:30')
  })

  it("says what the battery is doing as the app's reason does", () => {
    expect(bannerText(make('a', 'charge', at(12), at(13)), t => t, NOON)).toBe('Charging now: your battery boost until 13:00')
    expect(bannerText(make('a', 'hold', at(12), at(16)), t => t, NOON)).toBe('Holding now: your battery boost until 16:00')
    expect(bannerText(make('a', 'discharge', at(12), at(16), { targetPercent: 30 }), t => t, NOON)).toBe('Discharging now: your battery boost until 16:00, down to 30%')
    expect(bannerText(make('a', 'noExport', at(12), new Date('2026-12-03T00:00:00Z')), t => t, NOON)).toBe('No battery export: your battery boost until midnight')
  })
})

describe('a VPP event in the way', () => {
  const event = { start: at(15), end: at(16), direction: 'export', optedOut: false }

  it('warns for every kind but discharge, and only for export events that earn', () => {
    const hold = make('a', 'hold', NOON, at(18))
    expect(vppEventsInTheWay(hold, [event], NOON)).toEqual([event])
    expect(vppEventsInTheWay(make('a', 'charge', NOON, at(18)), [event], NOON)).toEqual([event])
    expect(vppEventsInTheWay(make('a', 'noExport', NOON, at(18)), [event], NOON)).toEqual([event])
    expect(vppEventsInTheWay(make('a', 'discharge', NOON, at(18)), [event], NOON)).toEqual([])
    expect(vppEventsInTheWay(hold, [{ ...event, direction: 'import' }, { ...event, optedOut: true }], NOON)).toEqual([])
    expect(vppEventsInTheWay(make('a', 'hold', NOON, at(14)), [event], NOON)).toEqual([])
  })

  it('says so in words', () => {
    expect(vppWarningText([event], t => t, NOON)).toBe('This replaces the VPP export event at 15:00–16:00, which would earn nothing while it lasts.')
    expect(vppWarningText([event, event], t => t, NOON)).toContain('and 1 more')
    expect(vppWarningText([], t => t, NOON)).toBe('')
  })
})

describe('the one Boost button', () => {
  const event = { start: at(15), end: at(16), direction: 'export', optedOut: false }
  const summary = (boosts, events = []) => boostButtonSummary(boosts, events, NOON, t => t)

  it('is plain when nothing is set, and ignores a finished boost', () => {
    expect(summary([])).toMatchObject({ detail: '', count: 0, active: false, warning: '' })
    expect(summary([make('a', 'hold', at(8), at(10))])).toMatchObject({ detail: '', count: 0, active: false })
  })

  it('shows the boost in force, in lower case, and how many more there are', () => {
    expect(summary([make('a', 'hold', at(11), at(16))])).toMatchObject({ detail: 'hold until 16:00', shortDetail: 'hold 16:00', others: 0, count: 1, active: true })
    const two = summary([make('a', 'hold', at(11), at(16)), make('b', 'noExport', at(11, 30), new Date('2026-12-03T00:00:00Z'))])
    expect(two).toMatchObject({ detail: 'hold until 16:00', others: 1, count: 2, active: true })
    expect(two.title).toBe('Holding now: your battery boost until 16:00\nNo battery export: your battery boost until midnight')
  })

  it('shows a boost still to come as waiting, not active', () => {
    expect(summary([make('a', 'charge', at(14), at(16))])).toMatchObject({ detail: 'from 14:00', count: 1, active: false })
    // One in force wins the label over one that is later
    expect(summary([make('a', 'charge', at(14), at(16)), make('b', 'hold', at(11), at(13))]).detail).toBe('hold until 13:00')
  })

  it('leaves planned usage to its own button: it is not a boost, not counted, not named', () => {
    const usage = { id: 'u', kind: 'usage', kwh: 4, start: at(11), end: at(17), targetPercent: null, created: at(11), name: 'Oven' }
    expect(summary([usage])).toMatchObject({ detail: '', count: 0, active: false })
    const withHold = summary([usage, make('a', 'hold', at(11), at(16))])
    expect(withHold).toMatchObject({ detail: 'hold until 16:00', others: 0, count: 1 })
    expect(withHold.title).not.toMatch(/usage|oven/i)
    expect(summary([]).title).toBe('Battery boost: charge, hold, discharge or stop exporting')
  })

  it('carries the VPP warning in the summary and the tooltip', () => {
    const warned = summary([make('a', 'hold', at(11), at(18))], [event])
    expect(warned.warning).toBe('Hold until 18:00: This replaces the VPP export event at 15:00–16:00, which would earn nothing while it lasts.')
    expect(warned.title).toContain(warned.warning)
    // A discharge still exports into the event, so it is no warning
    expect(summary([make('a', 'discharge', at(11), at(18))], [event]).warning).toBe('')
    // One still to come warns too
    expect(summary([make('a', 'hold', at(14), at(18))], [event]).warning).toContain('VPP export event')
  })
})

describe('on the chart', () => {
  it('maps overrides onto the minutes of the day shown, cut at midnight', () => {
    const bands = overrideBandsForDay([make('a', 'hold', at(23), at(1, 0, 3)), make('b', 'charge', at(13), at(14), { targetPercent: 80 })], '2026-12-02')
    expect(bands.map(b => [b.id, b.label, b.startMinutes, b.endMinutes])).toEqual([['a', 'Hold', 1380, 1440], ['b', 'Charge to 80%', 780, 840]])
    expect(overrideBandsForDay([make('a', 'hold', at(23), at(1, 0, 3))], '2026-12-03').map(b => [b.startMinutes, b.endMinutes])).toEqual([[0, 60]])
  })
})

describe('one list for every kind of boost', () => {
  const stored = [
    { id: 'old', kwh: 4, start: '2026-12-02T16:00:00Z', end: '2026-12-02T18:00:00Z' },
    { id: 'usage', kind: 'usage', kwh: 2.5, start: '2026-12-02T14:00:00Z', end: '2026-12-02T15:00:00Z' },
    { id: 'hold', kind: 'hold', start: '2026-12-02T13:00:00Z', end: '2026-12-02T14:00:00Z', created: '2026-12-02T12:00:00Z' },
    { id: 'charge', kind: 'charge', targetPercent: 80, start: '2026-12-02T19:00:00Z', end: '2026-12-02T20:00:00Z' },
    { id: 'strange', kind: 'explode', kwh: 3, start: '2026-12-02T19:00:00Z', end: '2026-12-02T20:00:00Z' }
  ]

  it('reads a boost saved before there were kinds as a usage boost, and the rest by their kind, in start order', () => {
    const boosts = normaliseBoosts(stored)
    expect(boosts.map(b => [b.id, b.kind])).toEqual([['hold', 'hold'], ['usage', 'usage'], ['old', 'usage'], ['charge', 'charge']])
    expect(boosts.find(b => b.id === 'old').kwh).toBe(4)
  })

  it('never reads an action boost as a usage boost, even with an energy figure on it', () => {
    expect(normaliseUsageBoosts([{ id: 'x', kind: 'hold', kwh: 5, start: '2026-12-02T16:00:00Z', end: '2026-12-02T17:00:00Z' }])).toEqual([])
    expect(normaliseUsageBoosts(stored).map(b => b.id)).toEqual(['usage', 'old'])
  })

  it('saves them back as the one list, each with its kind, leaving out what has ended', () => {
    const saved = boostsForSave(normaliseBoosts([...stored, { id: 'over', kind: 'hold', start: '2026-12-02T08:00:00Z', end: '2026-12-02T09:00:00Z' }]), NOON)
    expect(saved.map(b => [b.id, b.kind])).toEqual([['usage', 'usage'], ['old', 'usage'], ['hold', 'hold'], ['charge', 'charge']])
    expect(saved.find(b => b.id === 'old')).toMatchObject({ kwh: 4 })
    expect(saved.find(b => b.id === 'charge').targetPercent).toBe(80)
    // and what comes back reads the same
    expect(normaliseBoosts(saved).map(b => b.id)).toEqual(['hold', 'usage', 'old', 'charge'])
  })

  it('lets a usage boost overlap anything, and add up, while action boosts still replace each other', () => {
    const usage = normaliseBoosts([{ id: 'u', kind: 'usage', kwh: 4, start: '2026-12-02T16:00:00Z', end: '2026-12-02T18:00:00Z' }])
    const hold = make('h', 'hold', at(15), at(19))
    expect(kindsConflict('usage', 'hold')).toBe(false)
    expect(kindsConflict('usage', 'usage')).toBe(false)
    expect(conflictingOverrides(usage, hold)).toEqual([])
    const withHold = addOverride(usage, hold, NOON)
    expect(withHold.list.map(b => b.id).sort()).toEqual(['h', 'u'])
    expect(withHold.notes).toEqual([])
    // a second usage boost over the first is no conflict either
    expect(addOverride(withHold.list, { id: 'u2', kind: 'usage', kwh: 1, start: at(16), end: at(17), targetPercent: null }, NOON).list).toHaveLength(3)
    // a hold over the hold still replaces it, usage boost untouched
    const second = addOverride(withHold.list, make('c', 'charge', at(15), at(19)), NOON)
    expect(second.list.map(b => b.id).sort()).toEqual(['c', 'u'])
  })

  it('ignores a usage boost when working out what is in force, and in the VPP warning and the chart bands', () => {
    const usage = { id: 'u', kind: 'usage', kwh: 4, start: at(12), end: at(18), targetPercent: null, created: at(12) }
    expect(effectAt([usage], at(13))).toEqual({ mode: null, noExport: null })
    expect(vppEventsInTheWay(usage, [{ start: at(15), end: at(16), direction: 'export', optedOut: false }], NOON)).toEqual([])
    expect(overrideBandsForDay([usage], '2026-12-02')).toEqual([])
  })

  it('does not offer planned usage as a kind of boost: the Boost dialog refuses it', () => {
    expect(BOOST_KINDS).toEqual(['charge', 'hold', 'discharge', 'noExport'])
    expect(validateOverride({ kind: 'usage', kwh: 4, start: at(16), end: at(18) }, NOON)).toBe('Choose what the boost should do.')
  })

  it('carries planned usage, with its name, through a save made from the Boost dialog untouched', () => {
    // The Boost dialog is handed the whole list and hands it all back: a name must not be wiped by adding a hold
    const everything = normaliseBoosts([
      { id: 'oven', kind: 'usage', name: 'Oven', kwh: 2, start: '2026-12-02T18:00:00Z', end: '2026-12-02T19:00:00Z' },
      { id: 'old', kwh: 4, start: '2026-12-02T16:00:00Z', end: '2026-12-02T17:00:00Z' }
    ])
    const saved = boostsForSave(addOverride(everything, make('h', 'hold', at(15), at(19)), NOON).list, NOON)
    expect(saved.find(b => b.id === 'oven')).toEqual({ kind: 'usage', id: 'oven', name: 'Oven', kwh: 2, start: '2026-12-02T18:00:00.000Z', end: '2026-12-02T19:00:00.000Z' })
    // An entry saved before names has none, and none is written for it
    expect(saved.find(b => b.id === 'old')).not.toHaveProperty('name')
    expect(saved.find(b => b.id === 'old')).toMatchObject({ kind: 'usage', kwh: 4 })
    expect(saved.find(b => b.id === 'h')).toMatchObject({ kind: 'hold' })
    // and cancelling the hold leaves them too
    expect(boostsForSave(withoutOverride(normaliseBoosts(saved), 'h'), NOON).map(b => b.id).sort()).toEqual(['old', 'oven'])
  })
})
