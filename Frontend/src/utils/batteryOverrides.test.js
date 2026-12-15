import { describe, expect, it } from 'vitest'
import { normaliseUsageBoosts } from './usageBoosts.js'
import {
  CHOICE_ERROR,
  upcomingText,
  actionFlags,
  actionInForce,
  chargeArrow,
  chargeArrowLabel,
  chargeDirections,
  entryLevel,
  withChargeArrow,
  addOverride,
  ACTION_KINDS,
  bannerText,
  conflictingOverrides,
  currentOverrides,
  defaultOverrideForm,
  boostsForSave,
  normaliseBoosts,
  describeOverride,
  formToOverride,
  kindText,
  kindsConflict,
  normaliseOverrides,
  overrideBandsForDay,
  overrideDateRange,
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
// An entry as the page holds it: an old kind (its ticks come from the kind) or `level` with its own
const make = (id, kind, start, end, extra = {}) => ({ id, kind, start, end, targetPercent: null, created: start, name: '', ...actionFlags(kind), ...extra })
const level = (id, flags, start, end, extra = {}) =>
  make(id, 'level', start, end, { chargeUp: false, dischargeDown: false, hold: false, noExport: false, ...flags, ...extra })
const DAY_MS = 86400000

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

  it('keeps ended ones: the list shows them under Past', () => {
    const result = normaliseOverrides([{ id: 'old', kind: 'hold', start: '2026-01-02T13:00:00Z', end: '2026-01-02T14:00:00Z' }])
    expect(result.map(o => o.id)).toEqual(['old'])
  })

  it('reads a level entry with its four ticks, and drops one with nothing ticked or a level out of range', () => {
    const result = normaliseOverrides([
      { id: 'l', kind: 'level', start: '2026-12-02T13:00:00Z', end: '2026-12-02T14:00:00Z', chargeUp: true, hold: true, targetPercent: 80, name: 'Night top-up' },
      { id: 'none', kind: 'level', start: '2026-12-02T13:00:00Z', end: '2026-12-02T14:00:00Z' },
      { id: 'bad', kind: 'level', start: '2026-12-02T13:00:00Z', end: '2026-12-02T14:00:00Z', chargeUp: true, targetPercent: 120 },
      { id: 'holdOnly', kind: 'level', start: '2026-12-02T13:00:00Z', end: '2026-12-02T14:00:00Z', hold: true, targetPercent: 60 }
    ])
    expect(result.map(o => o.id).sort()).toEqual(['holdOnly', 'l'])
    expect(result.find(o => o.id === 'l')).toMatchObject({ chargeUp: true, dischargeDown: false, hold: true, noExport: false, targetPercent: 80, name: 'Night top-up' })
    // no level is meant when only hold and/or don't export are ticked
    expect(result.find(o => o.id === 'holdOnly').targetPercent).toBeNull()
  })
})

describe('the four ticks of an old kind', () => {
  it('maps charge to charge up, discharge to discharge down, hold to hold only and noExport to no export only', () => {
    expect(actionFlags('charge')).toEqual({ chargeUp: true, dischargeDown: false, hold: false, noExport: false })
    expect(actionFlags('discharge')).toEqual({ chargeUp: false, dischargeDown: true, hold: false, noExport: false })
    expect(actionFlags('hold')).toEqual({ chargeUp: false, dischargeDown: false, hold: true, noExport: false })
    expect(actionFlags('noExport')).toEqual({ chargeUp: false, dischargeDown: false, hold: false, noExport: true })
    expect(actionFlags({ kind: 'usage', chargeUp: true })).toEqual({ chargeUp: false, dischargeDown: false, hold: false, noExport: false })
    expect(normaliseOverrides([{ id: 'c', kind: 'charge', start: '2026-12-02T13:00:00Z', end: '2026-12-02T14:00:00Z' }])[0]).toMatchObject(actionFlags('charge'))
  })

  it('reads an old charge with no level as 100% and an old discharge with none as unknown', () => {
    expect(entryLevel(make('a', 'charge', at(13), at(14)))).toBe(100)
    expect(entryLevel(make('a', 'charge', at(13), at(14), { targetPercent: 80 }))).toBe(80)
    expect(entryLevel(make('a', 'discharge', at(13), at(14)))).toBeNull()
    expect(entryLevel(make('a', 'hold', at(13), at(14)))).toBeNull()
  })
})

describe('what is saved', () => {
  it('leaves out overrides that ended more than a year ago and writes the rest in the API shape', () => {
    const list = [
      make('ancient', 'hold', new Date(NOON.getTime() - 400 * DAY_MS), new Date(NOON.getTime() - 399 * DAY_MS)),
      make('over', 'hold', at(9), at(10)),
      make('running', 'charge', at(11), at(13), { targetPercent: 80, created: at(10, 55) }),
      make('later', 'noExport', at(20), at(23))
    ]
    const saved = overridesForSave(list, NOON)
    expect(saved.map(o => o.id)).toEqual(['over', 'running', 'later'])
    // an old kind is written exactly as it was, with no ticks added
    expect(saved[1]).toEqual({
      id: 'running', kind: 'charge', start: '2026-12-02T11:00:00.000Z', end: '2026-12-02T13:00:00.000Z',
      created: '2026-12-02T10:55:00.000Z', targetPercent: 80
    })
    expect('targetPercent' in saved[2]).toBe(false)
  })

  it('keeps one for 365 days after it ends, not 366', () => {
    const endedDaysAgo = (days) => make('x', 'hold', new Date(NOON.getTime() - (days + 1) * DAY_MS), new Date(NOON.getTime() - days * DAY_MS))
    expect(overridesForSave([endedDaysAgo(364)], NOON)).toHaveLength(1)
    expect(overridesForSave([endedDaysAgo(366)], NOON)).toHaveLength(0)
  })

  it('writes a level entry with all four ticks, and the level only when it charges up or discharges down', () => {
    const saved = overridesForSave([
      level('a', { chargeUp: true, hold: true }, at(13), at(14), { targetPercent: 80.04, created: at(12) }),
      level('b', { hold: true, noExport: true }, at(15), at(16), { targetPercent: 55 }),
      level('c', { dischargeDown: true }, at(17), at(18), { targetPercent: 30, name: 'Evening' })
    ], NOON)
    expect(saved[0]).toEqual({
      id: 'a', kind: 'level', start: '2026-12-02T13:00:00.000Z', end: '2026-12-02T14:00:00.000Z', created: '2026-12-02T12:00:00.000Z',
      chargeUp: true, dischargeDown: false, hold: true, noExport: false, targetPercent: 80
    })
    expect(saved[1]).not.toHaveProperty('targetPercent')
    expect(saved[1]).toMatchObject({ chargeUp: false, dischargeDown: false, hold: true, noExport: true })
    expect(saved[2]).toMatchObject({ dischargeDown: true, targetPercent: 30, name: 'Evening' })
  })

  it('cancelling removes one, started or not, ended or not', () => {
    const list = [make('a', 'hold', at(11), at(13)), make('b', 'hold', at(14), at(15))]
    expect(withoutOverride(list, 'a').map(o => o.id)).toEqual(['b'])
    expect(currentOverrides(list, at(13, 30)).map(o => o.id)).toEqual(['b'])
  })

  it('knows where each stands', () => {
    const o = make('a', 'hold', at(13), at(14))
    expect(overrideStatus(o, NOON)).toBe('upcoming')
    expect(overrideStatus(o, at(13, 30))).toBe('underway')
    expect(overrideStatus(o, at(14))).toBe('ended')
    expect(overrideStatusText(o, t => t, at(15))).toBe('Ended 14:00')
  })
})

describe('which one is in force', () => {
  it('is the newest of the actions that overlap, whatever their kinds', () => {
    const list = [make('old', 'hold', at(12), at(16), { created: at(11) }), level('new', { chargeUp: true }, at(12), at(13), { created: at(12, 5), targetPercent: 80 }), make('ne', 'noExport', at(12), at(23), { created: at(11, 30) })]
    expect(actionInForce(list, at(12, 30)).id).toBe('new')
    expect(actionInForce(list, at(13, 30)).id).toBe('ne')
  })

  it('is nothing outside every action, the end excluded', () => {
    const list = [make('a', 'hold', at(16), at(17))]
    expect(actionInForce(list, at(15, 59))).toBeNull()
    expect(actionInForce(list, at(16)).id).toBe('a')
    expect(actionInForce(list, at(17))).toBeNull()
  })
})

describe('conflicts: the newest wins and the page says which', () => {
  it('has any two battery actions conflict, old kinds and level alike, and planned usage conflict with nothing', () => {
    for (const a of ACTION_KINDS) for (const b of ACTION_KINDS) expect(kindsConflict(a, b)).toBe(true)
    expect(kindsConflict('noExport', 'charge')).toBe(true)
    expect(kindsConflict('hold', 'noExport')).toBe(true)
    expect(kindsConflict('usage', 'hold')).toBe(false)
    expect(kindsConflict('usage', 'usage')).toBe(false)
  })

  it('has a level that starts now take over from a running old hold, which carries on after it', () => {
    const hold = make('h', 'hold', at(11), at(16))
    const incoming = level('l', { chargeUp: true }, NOON, new Date('2026-12-02T13:10:00Z'), { targetPercent: 80 })
    const { list, notes } = addOverride([hold], incoming, NOON)
    expect(list.map(o => [o.kind, o.start.toISOString(), o.end.toISOString()])).toEqual([
      ['hold', '2026-12-02T11:00:00.000Z', '2026-12-02T12:10:00.000Z'],
      ['level', '2026-12-02T12:10:00.000Z', '2026-12-02T13:10:00.000Z'],
      ['hold', '2026-12-02T13:10:00.000Z', '2026-12-02T16:00:00.000Z']
    ])
    expect(notes).toEqual(['Hold until 16:00 pauses for this, then carries on'])
    // the part of the hold already gone is kept as history for a year; the part after the level is kept too
    expect(overridesForSave(list, NOON).map(o => o.kind)).toEqual(['hold', 'level', 'hold'])
  })

  it('ends a running hold early when the new one outlasts it', () => {
    const { list, notes } = addOverride([make('h', 'hold', at(11), at(13))], level('l', { chargeUp: true }, NOON, at(14, 10), { targetPercent: 90 }), NOON)
    expect(list.map(o => [o.kind, o.end.toISOString()])).toEqual([['hold', '2026-12-02T12:10:00.000Z'], ['level', '2026-12-02T14:10:00.000Z']])
    expect(notes).toEqual(['Hold until 13:00 ends when this starts'])
  })

  it('replaces one that lies wholly inside, and stamps the new one as the newest', () => {
    const inside = make('h', 'hold', at(13), at(14), { created: at(9) })
    const incoming = level('c', { chargeUp: true }, at(12), at(15), { targetPercent: 70 })
    const { list, notes } = addOverride([inside], incoming, NOON)
    expect(list.map(o => o.id)).toEqual(['c'])
    expect(list[0].created).toEqual(NOON)
    expect(notes).toEqual(['Hold from 13:00 until 14:00 is replaced'])
  })

  it('splits one that spans the new one, and moves the start of one that begins inside it', () => {
    const wide = make('wide', 'hold', at(12), at(20))
    const split = addOverride([wide], level('c', { chargeUp: true }, at(14), at(15), { targetPercent: 70 }), NOON)
    expect(split.list.map(o => [o.kind, o.start.getUTCHours(), o.end.getUTCHours()])).toEqual([['hold', 12, 14], ['level', 14, 15], ['hold', 15, 20]])
    expect(new Set(split.list.map(o => o.id)).size).toBe(3)
    expect(split.notes[0]).toMatch(/pauses for this, then carries on$/)

    const postponed = addOverride([make('h', 'hold', at(14), at(18))], level('c', { chargeUp: true }, at(13), at(15), { targetPercent: 70 }), NOON)
    expect(postponed.list.map(o => [o.kind, o.start.getUTCHours(), o.end.getUTCHours()])).toEqual([['level', 13, 15], ['hold', 15, 18]])
    expect(postponed.notes[0]).toMatch(/starts again when this ends$/)
  })

  it('treats an old noExport beside a new level as a conflict: it is trimmed, though the old rule let them share time', () => {
    const ne = make('ne', 'noExport', at(12), at(23))
    const incoming = level('c', { chargeUp: true }, at(14), at(15), { targetPercent: 70 })
    expect(conflictingOverrides([ne], incoming, NOON).map(o => o.id)).toEqual(['ne'])
    const { list, notes } = addOverride([ne], incoming, NOON)
    expect(list.map(o => [o.kind, o.start.getUTCHours(), o.end.getUTCHours()])).toEqual([['noExport', 12, 14], ['level', 14, 15], ['noExport', 15, 23]])
    expect(notes[0]).toMatch(/pauses for this, then carries on$/)
  })

  it('leaves separate ones, and ones that have ended, alone', () => {
    const later = make('later', 'hold', at(18), at(19))
    const over = make('over', 'hold', at(8), at(11))
    const incoming = level('c', { chargeUp: true }, at(8), at(14), { targetPercent: 70 })
    const { list, notes } = addOverride([later, over], incoming, NOON)
    expect(list.map(o => o.id).sort()).toEqual(['c', 'later', 'over'])
    expect(list.find(o => o.id === 'over')).toMatchObject({ start: at(8), end: at(11) })
    expect(notes).toEqual([])
    expect(conflictingOverrides([later, over], incoming, NOON)).toEqual([])
  })

  it('treats an edit as a replacement of itself, with a fresh creation time', () => {
    const original = level('a', { hold: true }, at(12), at(16), { created: at(9) })
    const edited = { ...original, end: at(17) }
    const { list, notes } = addOverride([original], edited, NOON)
    expect(list).toHaveLength(1)
    expect(list[0].end).toEqual(at(17))
    expect(list[0].created).toEqual(NOON)
    expect(notes).toEqual([])
  })
})

describe('validateOverride', () => {
  const good = level('a', { hold: true }, NOON, at(16))

  it('accepts a sensible one', () => {
    expect(validateOverride(good, NOON)).toBe('')
    expect(validateOverride({ ...good, chargeUp: true, targetPercent: 80 }, NOON)).toBe('')
    expect(validateOverride(make('a', 'charge', NOON, at(16), { targetPercent: 80 }), NOON)).toBe('')
  })

  it('asks for a choice first when none of the four is ticked, and only then for the rest', () => {
    expect(validateOverride({ ...good, hold: false }, NOON)).toBe(CHOICE_ERROR)
    expect(CHOICE_ERROR).toBe('Choose at least one of the options')
    expect(validateOverride({ kind: 'usage', kwh: 4, start: at(16), end: at(18) }, NOON)).toBe(CHOICE_ERROR)
    expect(validateOverride(null, NOON)).toBe(CHOICE_ERROR)
  })

  it('refuses what cannot work, in sentence case', () => {
    expect(validateOverride({ ...good, end: null }, NOON)).toBe('Choose a day, a start and an end.')
    expect(validateOverride({ ...good, end: NOON }, NOON)).toBe('The end must be after the start.')
    expect(validateOverride({ ...good, start: at(9), end: at(10) }, NOON)).toBe('The end must be in the future.')
    expect(validateOverride({ ...good, chargeUp: true, targetPercent: 120 }, NOON)).toBe('The level must be between 0 and 100%.')
    expect(validateOverride({ ...good, dischargeDown: true, targetPercent: null }, NOON)).toBe('Enter a battery level from 0 to 100%.')
  })

  it('needs a level only when charging up or discharging down', () => {
    expect(validateOverride({ ...good, hold: true, noExport: true, targetPercent: null }, NOON)).toBe('')
    expect(validateOverride({ ...good, chargeUp: true, targetPercent: null }, NOON)).toBe('Enter a battery level from 0 to 100%.')
  })

  it('allows an entry up to a year ahead, and no further', () => {
    // From 2 December 2026 the last day is 2 December 2027, which ends at midnight on the 3rd
    expect(overrideDateRange(NOON)).toEqual({ min: '2026-12-02', max: '2027-12-02' })
    const lastStart = new Date('2027-12-02T10:00:00Z')
    expect(validateOverride({ ...good, start: lastStart, end: new Date('2027-12-02T12:00:00Z') }, NOON)).toBe('')
    expect(validateOverride({ ...good, start: new Date('2027-12-03T00:00:00Z'), end: new Date('2027-12-03T02:00:00Z') }, NOON)).toMatch(/more than a year ahead/)
    expect(validateOverride({ ...good, start: lastStart, end: new Date('2027-12-04T00:01:00Z') }, NOON)).toMatch(/end at most a year ahead/)
    // a week or two ahead was refused before and is fine now
    expect(validateOverride({ ...good, start: new Date('2026-12-20T10:00:00Z'), end: new Date('2026-12-20T12:00:00Z') }, NOON)).toBe('')
  })
})

describe('the editor form', () => {
  it('starts with nothing ticked, a level of 80%, today from now for an hour', () => {
    const form = defaultOverrideForm(NOON)
    expect(form).toMatchObject({ chargeUp: false, dischargeDown: false, hold: false, noExport: false, target: '80', date: '2026-12-02', from: '12:10', until: '13:10' })
    expect(form).not.toHaveProperty('kwh')
    expect(validateOverride(formToOverride(form, NOON), NOON)).toBe(CHOICE_ERROR)
  })

  it('reads a day, From and Until as a level entry, with the level for charge up and discharge down only', () => {
    const form = { ...defaultOverrideForm(NOON), chargeUp: true, date: '2026-12-02', from: '14:00', until: '16:30', target: '85' }
    const o = formToOverride(form, NOON)
    expect(o.kind).toBe('level')
    expect(o.start).toEqual(at(14))
    expect(o.end).toEqual(at(16, 30))
    expect(o.targetPercent).toBe(85)
    expect(o).toMatchObject({ chargeUp: true, dischargeDown: false, hold: false, noExport: false })
    // with only hold ticked the level in the box means nothing
    expect(formToOverride({ ...form, chargeUp: false, hold: true }, NOON).targetPercent).toBeNull()
  })

  it('runs an Until at or before From into the next day, and refuses the same time', () => {
    const form = { ...defaultOverrideForm(NOON), hold: true, date: '2026-12-02', from: '22:00', until: '06:30' }
    expect(formToOverride(form, NOON).end).toEqual(at(6, 30, 3))
    const same = formToOverride({ ...form, until: '22:00' }, NOON)
    expect(validateOverride(same, NOON)).toBe('The end must be after the start.')
  })

  it('opens an old charge with charge up ticked and its level, and saves it as a level entry', () => {
    const o = make('a', 'charge', at(14), at(16, 30), { targetPercent: 80 })
    const form = overrideToForm(o)
    expect(form).toMatchObject({ chargeUp: true, dischargeDown: false, hold: false, noExport: false, target: '80', from: '14:00', until: '16:30' })
    const back = formToOverride(form, NOON)
    expect(back).toMatchObject({ id: 'a', kind: 'level', chargeUp: true, targetPercent: 80 })
    expect(back.start).toEqual(at(14))
    expect(back.end).toEqual(at(16, 30))
  })

  it('opens the other old kinds with the matching ticks: discharge, hold only and no export only', () => {
    expect(overrideToForm(make('a', 'discharge', at(14), at(16), { targetPercent: 30 }))).toMatchObject({ dischargeDown: true, chargeUp: false, hold: false, noExport: false, target: '30' })
    expect(overrideToForm(make('a', 'hold', at(14), at(16)))).toMatchObject({ hold: true, chargeUp: false, dischargeDown: false, noExport: false })
    expect(overrideToForm(make('a', 'noExport', at(14), at(16)))).toMatchObject({ noExport: true, chargeUp: false, dischargeDown: false, hold: false })
    const back = formToOverride(overrideToForm(make('a', 'hold', at(14), at(16))), NOON)
    expect(back).toMatchObject({ kind: 'level', hold: true, targetPercent: null })
  })

  it('opens an old charge with no level at 100 and an old discharge with none at the default the page gives', () => {
    expect(overrideToForm(make('a', 'charge', at(14), at(16))).target).toBe('100')
    expect(overrideToForm(make('a', 'discharge', at(14), at(16)), undefined, 15).target).toBe('15')
    expect(overrideToForm(make('a', 'hold', at(14), at(16))).target).toBe('')
  })

  it('keeps the end day of an entry that runs longer than Day, From and Until can say, so editing it does not shorten it', () => {
    const long = make('a', 'hold', at(14), at(9, 0, 6))
    const form = overrideToForm(long)
    expect(form.longEnd).toBe(true)
    expect(formToOverride(form, NOON).end).toEqual(at(9, 0, 6))
    // an ordinary one, and one across midnight, are not long
    expect(overrideToForm(make('a', 'hold', at(14), at(16))).longEnd).toBe(false)
    const overnight = overrideToForm(make('a', 'hold', at(22), at(6, 0, 3)))
    expect(overnight.longEnd).toBe(false)
    expect(formToOverride(overnight, NOON).end).toEqual(at(6, 0, 3))
  })
})

describe('the words', () => {
  it('names an action by its level with its arrows, as "Battery to 80% ↑", "Hold" and "No export"', () => {
    expect(kindText(level('a', { chargeUp: true }, at(13), at(14), { targetPercent: 80 }))).toBe('Battery to 80% ↑')
    expect(kindText(level('a', { dischargeDown: true }, at(13), at(14), { targetPercent: 30 }))).toBe('Battery to 30% ↓')
    expect(kindText(level('a', { chargeUp: true, dischargeDown: true }, at(13), at(14), { targetPercent: 50 }))).toBe('Battery to 50% ↑↓')
    expect(kindText(level('a', { chargeUp: true, hold: true }, at(13), at(14), { targetPercent: 80 }))).toBe('Battery to 80% ↑, hold')
    expect(kindText(level('a', { dischargeDown: true, noExport: true }, at(13), at(14), { targetPercent: 20 }))).toBe('Battery to 20% ↓, no export')
    expect(kindText(level('a', { hold: true }, at(13), at(14)))).toBe('Hold')
    expect(kindText(level('a', { noExport: true }, at(13), at(14)))).toBe('No export')
    expect(kindText(level('a', { hold: true, noExport: true }, at(13), at(14)))).toBe('Hold, no export')
    expect(kindText(level('a', { chargeUp: true }, at(13), at(14), { targetPercent: 80 }), { arrow: false })).toBe('Battery to 80%')
  })

  it('words an old kind as the ticks it stands for', () => {
    expect(kindText(make('a', 'charge', at(13), at(14)))).toBe('Battery to 100% ↑')
    expect(kindText(make('a', 'charge', at(13), at(14), { targetPercent: 80 }))).toBe('Battery to 80% ↑')
    expect(kindText(make('a', 'discharge', at(13), at(14), { targetPercent: 30 }))).toBe('Battery to 30% ↓')
    expect(kindText(make('a', 'discharge', at(13), at(14)))).toBe('Battery to the inverter minimum ↓')
    expect(kindText(make('a', 'hold', at(13), at(14)))).toBe('Hold')
    expect(kindText(make('a', 'noExport', at(13), at(14)))).toBe('No export')
  })

  it('describes when, for the list, as upcoming, under way or over', () => {
    expect(describeOverride(make('a', 'hold', at(11), at(16)), t => t, NOON)).toBe('Hold until 16:00')
    expect(describeOverride(make('a', 'hold', at(14), at(16)), t => t, NOON)).toBe('Hold from 14:00 until 16:00')
    expect(describeOverride(make('a', 'charge', at(14), at(16)), t => t, NOON)).toBe('Battery to 100% ↑ from 14:00 until 16:00')
    expect(describeOverride(make('a', 'noExport', at(11), new Date('2026-12-03T00:00:00Z')), t => t, NOON)).toBe('No export until midnight')
    expect(describeOverride(make('a', 'charge', at(11), at(7, 0, 3), { targetPercent: 90 }), t => t, NOON)).toBe('Battery to 90% ↑ until tomorrow 07:00')
    expect(describeOverride(make('a', 'hold', at(11), at(9, 30, 7)), t => t, NOON)).toBe('Hold until Mon 7 Dec 09:30')
    expect(describeOverride(make('a', 'hold', at(8), at(10)), t => t, NOON)).toBe('Hold, 08:00 to 10:00')
    // a date a year away or a year back says its year
    expect(describeOverride(make('a', 'hold', new Date('2027-03-01T10:00:00Z'), new Date('2027-03-01T12:00:00Z')), t => t, NOON)).toBe('Hold from Mon 1 Mar 2027 10:00 until Mon 1 Mar 2027 12:00')
    expect(describeOverride(make('a', 'hold', new Date('2026-03-02T10:00:00Z'), new Date('2026-03-02T12:00:00Z')), t => t, NOON)).toBe('Hold, Mon 2 Mar 10:00 to Mon 2 Mar 12:00')
  })

  it('says what is in force in the tooltip, in the page\'s own words', () => {
    expect(bannerText(make('a', 'charge', at(12), at(13), { targetPercent: 90 }), t => t, NOON)).toBe('Battery to 90% ↑: your battery action until 13:00')
    expect(bannerText(make('a', 'hold', at(12), at(16)), t => t, NOON)).toBe('Hold: your battery action until 16:00')
    expect(bannerText(make('a', 'noExport', at(12), new Date('2026-12-03T00:00:00Z')), t => t, NOON)).toBe('No export: your battery action until midnight')
  })
})

describe('a VPP event in the way', () => {
  const event = { start: at(15), end: at(16), direction: 'export', optedOut: false }
  const over = (kind) => make('a', kind, NOON, at(18))

  it('warns for every old kind but discharge, and only for export events that earn', () => {
    const hold = over('hold')
    expect(vppEventsInTheWay(hold, [event], NOON)).toEqual([event])
    expect(vppEventsInTheWay(over('charge'), [event], NOON)).toEqual([event])
    expect(vppEventsInTheWay(over('noExport'), [event], NOON)).toEqual([event])
    expect(vppEventsInTheWay(over('discharge'), [event], NOON)).toEqual([])
    expect(vppEventsInTheWay(hold, [{ ...event, direction: 'import' }, { ...event, optedOut: true }], NOON)).toEqual([])
    expect(vppEventsInTheWay(make('a', 'hold', NOON, at(14)), [event], NOON)).toEqual([])
  })

  it('has a level entry replace an export event unless it discharges down without "don\'t export"', () => {
    const lv = (flags) => level('l', flags, NOON, at(18), { targetPercent: 20 })
    expect(vppEventsInTheWay(lv({ dischargeDown: true }), [event], NOON)).toEqual([])
    expect(vppEventsInTheWay(lv({ dischargeDown: true, hold: true }), [event], NOON)).toEqual([])
    expect(vppEventsInTheWay(lv({ chargeUp: true, dischargeDown: true }), [event], NOON)).toEqual([])
    expect(vppEventsInTheWay(lv({ dischargeDown: true, noExport: true }), [event], NOON)).toEqual([event])
    expect(vppEventsInTheWay(lv({ chargeUp: true }), [event], NOON)).toEqual([event])
    expect(vppEventsInTheWay(lv({ hold: true }), [event], NOON)).toEqual([event])
    expect(vppEventsInTheWay(lv({ noExport: true }), [event], NOON)).toEqual([event])
  })

  it('says so in words', () => {
    expect(vppWarningText([event], t => t, NOON)).toBe('This replaces the VPP export event at 15:00–16:00, which would earn nothing while it lasts.')
    expect(vppWarningText([event, event], t => t, NOON)).toContain('and 1 more')
    expect(vppWarningText([], t => t, NOON)).toBe('')
  })
})

describe('on the chart', () => {
  it('maps overrides onto the minutes of the day shown, cut at midnight', () => {
    const bands = overrideBandsForDay([make('a', 'hold', at(23), at(1, 0, 3)), level('b', { chargeUp: true }, at(13), at(14), { targetPercent: 80 })], '2026-12-02')
    expect(bands.map(b => [b.id, b.label, b.startMinutes, b.endMinutes])).toEqual([['a', 'Hold', 1380, 1440], ['b', 'Battery to 80% ↑', 780, 840]])
    expect(overrideBandsForDay([make('a', 'hold', at(23), at(1, 0, 3))], '2026-12-03').map(b => [b.startMinutes, b.endMinutes])).toEqual([[0, 60]])
  })

  it('shows an action that is over on its own day, as it would have looked then', () => {
    const over = level('a', { noExport: true }, at(8), at(10))
    expect(overrideBandsForDay([over], '2026-12-02', undefined).map(b => b.label)).toEqual(['No export'])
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

  it('reads a boost saved before there were kinds as planned usage, and the rest by their kind, in start order', () => {
    const boosts = normaliseBoosts(stored)
    expect(boosts.map(b => [b.id, b.kind])).toEqual([['hold', 'hold'], ['usage', 'usage'], ['old', 'usage'], ['charge', 'charge']])
    expect(boosts.find(b => b.id === 'old').kwh).toBe(4)
  })

  it('never reads an action as planned usage, even with an energy figure on it', () => {
    expect(normaliseUsageBoosts([{ id: 'x', kind: 'hold', kwh: 5, start: '2026-12-02T16:00:00Z', end: '2026-12-02T17:00:00Z' }])).toEqual([])
    expect(normaliseUsageBoosts([{ id: 'x', kind: 'level', hold: true, kwh: 5, start: '2026-12-02T16:00:00Z', end: '2026-12-02T17:00:00Z' }])).toEqual([])
    expect(normaliseUsageBoosts(stored).map(b => b.id)).toEqual(['usage', 'old'])
  })

  it('saves them back as the one list, each with its kind, keeping what ended within the year and dropping older', () => {
    const saved = boostsForSave(normaliseBoosts([
      ...stored,
      { id: 'over', kind: 'hold', start: '2026-12-02T08:00:00Z', end: '2026-12-02T09:00:00Z' },
      { id: 'ancient', kind: 'hold', start: '2025-01-02T08:00:00Z', end: '2025-01-02T09:00:00Z' },
      { id: 'ancientUse', kind: 'usage', kwh: 2, start: '2025-01-02T08:00:00Z', end: '2025-01-02T09:00:00Z' }
    ]), NOON)
    expect(saved.map(b => [b.id, b.kind]).sort()).toEqual([['charge', 'charge'], ['hold', 'hold'], ['old', 'usage'], ['over', 'hold'], ['usage', 'usage']])
    expect(saved.find(b => b.id === 'old')).toMatchObject({ kwh: 4 })
    expect(saved.find(b => b.id === 'charge').targetPercent).toBe(80)
    // and what comes back reads the same
    expect(normaliseBoosts(saved).map(b => b.id)).toEqual(['over', 'hold', 'usage', 'old', 'charge'])
  })

  it('carries a level entry written by another device through a save untouched', () => {
    const raw = { id: 'l', kind: 'level', start: '2026-12-03T10:00:00.000Z', end: '2026-12-03T11:00:00.000Z', created: '2026-12-02T12:00:00.000Z', chargeUp: true, dischargeDown: false, hold: true, noExport: false, targetPercent: 80 }
    expect(boostsForSave(normaliseBoosts([raw]), NOON)).toEqual([raw])
  })

  it('lets planned usage overlap anything, and add up, while battery actions still replace each other', () => {
    const usage = normaliseBoosts([{ id: 'u', kind: 'usage', kwh: 4, start: '2026-12-02T16:00:00Z', end: '2026-12-02T18:00:00Z' }])
    const hold = make('h', 'hold', at(15), at(19))
    expect(conflictingOverrides(usage, hold, NOON)).toEqual([])
    const withHold = addOverride(usage, hold, NOON)
    expect(withHold.list.map(b => b.id).sort()).toEqual(['h', 'u'])
    expect(withHold.notes).toEqual([])
    // a second planned usage over the first is no conflict either
    expect(addOverride(withHold.list, { id: 'u2', kind: 'usage', kwh: 1, start: at(16), end: at(17), targetPercent: null }, NOON).list).toHaveLength(3)
    // a level over the hold still replaces it, planned usage untouched
    const second = addOverride(withHold.list, level('c', { chargeUp: true }, at(15), at(19), { targetPercent: 80 }), NOON)
    expect(second.list.map(b => b.id).sort()).toEqual(['c', 'u'])
  })

  it('ignores planned usage when working out what is in force, in the VPP warning and in the chart bands', () => {
    const usage = { id: 'u', kind: 'usage', kwh: 4, start: at(12), end: at(18), targetPercent: null, created: at(12) }
    expect(actionInForce([usage], at(13))).toBeNull()
    expect(vppEventsInTheWay(usage, [{ start: at(15), end: at(16), direction: 'export', optedOut: false }], NOON)).toEqual([])
    expect(overrideBandsForDay([usage], '2026-12-02')).toEqual([])
  })

  it('does not offer planned usage as a battery action: the action form refuses it', () => {
    expect(ACTION_KINDS).toEqual(['charge', 'hold', 'discharge', 'noExport', 'level'])
    expect(validateOverride({ kind: 'usage', kwh: 4, start: at(16), end: at(18) }, NOON)).toBe(CHOICE_ERROR)
  })

  it('carries planned usage, with its name, through a save of an action untouched', () => {
    // The dialog is handed the whole list and hands it all back: a name must not be wiped by adding an action
    const everything = normaliseBoosts([
      { id: 'oven', kind: 'usage', name: 'Oven', kwh: 2, start: '2026-12-02T18:00:00Z', end: '2026-12-02T19:00:00Z' },
      { id: 'old', kwh: 4, start: '2026-12-02T16:00:00Z', end: '2026-12-02T17:00:00Z' }
    ])
    const saved = boostsForSave(addOverride(everything, level('h', { hold: true }, at(15), at(19)), NOON).list, NOON)
    expect(saved.find(b => b.id === 'oven')).toEqual({ kind: 'usage', id: 'oven', name: 'Oven', kwh: 2, start: '2026-12-02T18:00:00.000Z', end: '2026-12-02T19:00:00.000Z' })
    // An entry saved before names has none, and none is written for it
    expect(saved.find(b => b.id === 'old')).not.toHaveProperty('name')
    expect(saved.find(b => b.id === 'old')).toMatchObject({ kind: 'usage', kwh: 4 })
    expect(saved.find(b => b.id === 'h')).toMatchObject({ kind: 'level', hold: true })
    // and cancelling the hold leaves them too
    expect(boostsForSave(withoutOverride(normaliseBoosts(saved), 'h'), NOON).map(b => b.id).sort()).toEqual(['old', 'oven'])
  })
})

describe('the arrows for an action that moves the charge', () => {
  it('has up for charge up, down for discharge down, both for both, and none for the rest', () => {
    expect(chargeDirections('charge')).toEqual(['up'])
    expect(chargeDirections('discharge')).toEqual(['down'])
    expect(chargeDirections(level('a', { chargeUp: true, dischargeDown: true }, at(13), at(14)))).toEqual(['up', 'down'])
    expect(chargeDirections(level('a', { chargeUp: true, hold: true }, at(13), at(14)))).toEqual(['up'])
    for (const kind of ['hold', 'noExport', 'usage', '', undefined, null, 'nonsense']) expect(chargeDirections(kind)).toEqual([])
  })

  it('has the arrows and their accessible label for the ones that move it, and nothing for the rest', () => {
    expect(chargeArrow('charge')).toBe('↑')
    expect(chargeArrow('discharge')).toBe('↓')
    expect(chargeArrow(level('a', { chargeUp: true, dischargeDown: true }, at(13), at(14)))).toBe('↑↓')
    expect(chargeArrowLabel('charge')).toBe('raises the charge')
    expect(chargeArrowLabel('discharge')).toBe('lowers the charge')
    expect(chargeArrowLabel(level('a', { chargeUp: true, dischargeDown: true }, at(13), at(14)))).toMatch(/raises or lowers/)
    for (const kind of ['hold', 'noExport', 'usage']) {
      expect(chargeArrow(kind)).toBe('')
      expect(chargeArrowLabel(kind)).toBe('')
    }
  })

  it('puts the arrows right after the label, and leaves a label with none as it was', () => {
    expect(withChargeArrow('Battery to 80%', 'charge')).toBe('Battery to 80% ↑')
    expect(withChargeArrow('Battery to 20%', 'discharge')).toBe('Battery to 20% ↓')
    expect(withChargeArrow('Hold', 'hold')).toBe('Hold')
    expect(withChargeArrow('No export', 'noExport')).toBe('No export')
  })

  it('shows in every text the page builds for an action: the list line, the banner, the later line and the chart label', () => {
    const charge = level('a', { chargeUp: true }, at(14), at(16), { targetPercent: 80 })
    const discharge = level('b', { dischargeDown: true }, at(12), at(16), { targetPercent: 20 })
    expect(describeOverride(discharge, t => t, NOON)).toBe('Battery to 20% ↓ until 16:00')
    expect(bannerText(discharge, t => t, NOON)).toBe('Battery to 20% ↓: your battery action until 16:00')
    expect(upcomingText(charge, t => t, NOON)).toBe('Later: Battery to 80% ↑ from 14:00 until 16:00')
    expect(overrideBandsForDay([charge], '2026-12-02').map(b => b.label)).toEqual(['Battery to 80% ↑'])
    // Hold and don't export carry none
    expect(describeOverride(make('c', 'hold', at(12), at(16)), t => t, NOON)).toBe('Hold until 16:00')
    expect(bannerText(make('d', 'noExport', at(12), at(16)), t => t, NOON)).toBe('No export: your battery action until 16:00')
  })
})
