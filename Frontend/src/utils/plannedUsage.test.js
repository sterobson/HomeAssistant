import { describe, expect, it } from 'vitest'
import {
  MAX_NAME_LENGTH,
  defaultPlannedForm,
  durationText,
  formToPlanned,
  formatKwh,
  isPlannedUsage,
  kwhFromPower,
  plannedStatusText,
  plannedSummaryText,
  plannedToForm,
  plannedUsageBandLabel,
  plannedUsageButtonSummary,
  plannedUsageHeadline,
  plannedUsageLabel,
  plannedWindowText,
  validatePlannedForm,
  withPlannedUsage
} from './plannedUsage.js'
import { boostBandsForDay, cleanName, normaliseUsageBoosts, usageBoostsForSave } from './usageBoosts.js'
import { boostsForSave, normaliseBoosts } from './batteryOverrides.js'

// Wed 2 Dec 2026, 12:10 GMT (the house's clock is GMT in winter)
const NOW = new Date('2026-12-02T12:10:00Z')
const at = (h, m = 0, day = 2) => new Date(Date.UTC(2026, 11, day, h, m))
const entry = (extra = {}) => ({ id: 'e', kwh: 2, start: at(18), end: at(19), name: '', ...extra })
const form = (extra = {}) => ({ ...defaultPlannedForm(NOW), ...extra })

describe('which entries are planned usage', () => {
  it('has no kind, an empty one, or "usage": the others are battery boosts', () => {
    expect(isPlannedUsage({ id: 'a', kwh: 4 })).toBe(true)
    expect(isPlannedUsage({ id: 'a', kind: '', kwh: 4 })).toBe(true)
    expect(isPlannedUsage({ id: 'a', kind: 'usage', kwh: 4 })).toBe(true)
    for (const kind of ['charge', 'hold', 'discharge', 'noExport']) expect(isPlannedUsage({ id: 'a', kind })).toBe(false)
    expect(isPlannedUsage(null)).toBe(false)
    expect(isPlannedUsage('usage')).toBe(false)
  })
})

describe('kW times hours', () => {
  it('is kWh to two decimal places', () => {
    expect(kwhFromPower(2, 1)).toBe(2)
    expect(kwhFromPower('2', '1.5')).toBe(3)
    expect(kwhFromPower(0.35, 1)).toBe(0.35)
    expect(kwhFromPower(1.234, 0.5)).toBe(0.62)
    // 3 kW for 20 minutes
    expect(kwhFromPower(3, 20 / 60)).toBe(1)
  })

  it('is null for anything missing or not above 0', () => {
    for (const [kw, h] of [[0, 1], [-1, 1], [2, 0], [2, -1], ['', 1], [2, ''], [null, 1], ['x', 1], [0.001, 0.01]]) expect(kwhFromPower(kw, h)).toBeNull()
  })

  it('writes energy without needless digits, and a duration in hours and minutes', () => {
    expect([2, 2.5, 0.75, 0.349].map(formatKwh)).toEqual(['2', '2.5', '0.75', '0.35'])
    expect([45, 60, 90, 125].map(durationText)).toEqual(['45 min', '1 h', '1 h 30 min', '2 h 5 min'])
  })
})

describe('names', () => {
  it('are trimmed, cut to 20 characters, and empty when there is none', () => {
    expect(cleanName('  Oven  ')).toBe('Oven')
    expect(cleanName('')).toBe('')
    expect(cleanName('   ')).toBe('')
    expect(cleanName(undefined)).toBe('')
    expect(cleanName(42)).toBe('')
    expect(cleanName('A'.repeat(25))).toBe('A'.repeat(MAX_NAME_LENGTH))
    expect(cleanName('Washing machine and a bit more')).toBe('Washing machine and')
    // cutting never leaves trailing space
    expect(cleanName('Washing machine on  eco')).toBe('Washing machine on')
  })

  it('label the chart band and the list: the name, or "Planned usage"', () => {
    expect(plannedUsageBandLabel({ name: 'Oven', kwh: 2 })).toBe('Oven 2 kWh')
    expect(plannedUsageBandLabel({ name: '', kwh: 2 })).toBe('Planned usage 2 kWh')
    expect(plannedUsageBandLabel({ kwh: 0.75 })).toBe('Planned usage 0.75 kWh')
    expect(plannedUsageLabel({ name: '  Oven ' })).toBe('Oven')
    expect(plannedUsageHeadline(entry({ name: 'Oven' }))).toBe('Oven: 2 kWh')
    expect(plannedUsageHeadline(entry())).toBe('Planned usage: 2 kWh')
  })

  it('are read from what is stored, kept on the way back, and left out when there is none', () => {
    const read = normaliseUsageBoosts([
      { id: 'a', kind: 'usage', name: ' Oven ', kwh: 2, start: '2026-12-02T18:00:00Z', end: '2026-12-02T19:00:00Z' },
      { id: 'b', kwh: 1, start: '2026-12-02T20:00:00Z', end: '2026-12-02T21:00:00Z' },
      { id: 'c', kwh: 1, name: 7, start: '2026-12-02T22:00:00Z', end: '2026-12-02T23:00:00Z' },
      { id: 'd', kwh: 1, name: 'x'.repeat(30), start: '2026-12-03T00:00:00Z', end: '2026-12-03T01:00:00Z' }
    ])
    expect(read.map(e => e.name)).toEqual(['Oven', '', '', 'x'.repeat(20)])
    const saved = usageBoostsForSave(read, NOW)
    expect(saved[0]).toEqual({ id: 'a', kwh: 2, start: '2026-12-02T18:00:00.000Z', end: '2026-12-02T19:00:00.000Z', name: 'Oven' })
    expect(saved[1]).not.toHaveProperty('name')
    expect(saved[2]).not.toHaveProperty('name')
    expect(saved[3].name).toHaveLength(20)
  })

  it('go onto the chart bands', () => {
    const bands = boostBandsForDay([entry({ name: 'Oven' }), entry({ id: 'f', start: at(20), end: at(21) })], '2026-12-02')
    expect(bands.map(b => [b.name, b.startMinutes, b.endMinutes])).toEqual([['Oven', 1080, 1140], ['', 1200, 1260]])
  })
})

describe('the form', () => {
  it('starts with no name, 2 kW for an hour, at the next whole hour today', () => {
    expect(defaultPlannedForm(NOW)).toEqual({
      id: '', name: '', mode: 'power', power: '2', energy: '2', durationHours: '1', durationMinutes: '0', date: '2026-12-02', time: '13:00'
    })
    expect(defaultPlannedForm(new Date('2026-12-02T23:30:00Z'))).toMatchObject({ date: '2026-12-03', time: '00:00' })
  })

  it('makes kWh from power for a time, or takes the energy as given', () => {
    expect(formToPlanned(form({ power: '2', durationHours: '1', durationMinutes: '30' }))).toMatchObject({ kwh: 3, start: at(13), end: at(14, 30), name: '' })
    expect(formToPlanned(form({ mode: 'energy', energy: '2.5', durationHours: '0', durationMinutes: '45' }))).toMatchObject({ kwh: 2.5, end: at(13, 45) })
    // the other mode's field is ignored
    expect(formToPlanned(form({ mode: 'energy', power: '50', energy: '1' })).kwh).toBe(1)
    expect(formToPlanned(form({ mode: 'power', power: '1', energy: '50' })).kwh).toBe(1)
  })

  it('trims and cuts the name, and carries the id', () => {
    expect(formToPlanned(form({ id: 'x', name: '  Oven  ' }))).toMatchObject({ id: 'x', name: 'Oven' })
    expect(formToPlanned(form({ name: 'A'.repeat(40) })).name).toHaveLength(20)
  })

  it('reads an unfinished form as nulls', () => {
    expect(formToPlanned(form({ power: '' })).kwh).toBeNull()
    expect(formToPlanned(form({ durationHours: '0', durationMinutes: '0' })).end).toBeNull()
    expect(formToPlanned(form({ date: '' })).start).toBeNull()
  })

  it('opens an existing entry as "Energy over a time", with the duration from its times, and writes it back unchanged', () => {
    const existing = entry({ id: 'old', kwh: 4, start: at(16), end: at(17, 45), name: 'Oven' })
    const f = plannedToForm(existing)
    expect(f).toMatchObject({ id: 'old', name: 'Oven', mode: 'energy', energy: '4', durationHours: '1', durationMinutes: '45', date: '2026-12-02', time: '16:00' })
    expect(formToPlanned(f)).toEqual({ id: 'old', name: 'Oven', kwh: 4, start: at(16), end: at(17, 45) })
  })

  it('opens an entry made before there were names, with an empty name', () => {
    const legacy = normaliseUsageBoosts([{ id: 'l', kwh: 4, start: '2026-12-02T16:00:00Z', end: '2026-12-02T18:00:00Z' }])[0]
    expect(plannedToForm(legacy)).toMatchObject({ name: '', mode: 'energy', energy: '4', durationHours: '2', durationMinutes: '0' })
  })

  it('reads a time on the house clock, in summer too', () => {
    // 18:00 on 2 June is 17:00 UTC
    expect(formToPlanned(form({ date: '2026-06-02', time: '18:00' })).start).toEqual(new Date('2026-06-02T17:00:00Z'))
    const june = plannedToForm({ id: 's', kwh: 1, start: new Date('2026-06-02T17:00:00Z'), end: new Date('2026-06-02T18:00:00Z') })
    expect(june).toMatchObject({ date: '2026-06-02', time: '18:00' })
  })
})

describe('validating the form', () => {
  const ok = (extra) => validatePlannedForm(form(extra), { now: NOW })

  it('accepts the default, and a named one', () => {
    expect(ok({})).toBe('')
    expect(ok({ name: 'Oven' })).toBe('')
    expect(ok({ name: 'A'.repeat(20) })).toBe('')
  })

  it('refuses a name over 20 characters, once trimmed', () => {
    expect(ok({ name: 'A'.repeat(21) })).toBe('The name can be at most 20 characters.')
    expect(ok({ name: `  ${'A'.repeat(20)}  ` })).toBe('')
  })

  it('wants power or energy above 0, whichever is chosen, and ignores the other', () => {
    expect(ok({ power: '' })).toBe('Enter the power in kW, more than 0.')
    expect(ok({ power: '0' })).toBe('Enter the power in kW, more than 0.')
    expect(ok({ power: '-2' })).toBe('Enter the power in kW, more than 0.')
    expect(ok({ mode: 'energy', energy: '' })).toBe('Enter the energy in kWh, more than 0.')
    expect(ok({ mode: 'energy', energy: '0' })).toBe('Enter the energy in kWh, more than 0.')
    expect(ok({ mode: 'energy', power: '' })).toBe('')
    expect(ok({ mode: 'power', energy: '' })).toBe('')
  })

  it('wants a duration above 0 and at most 24 hours', () => {
    expect(ok({ durationHours: '0', durationMinutes: '0' })).toBe('Enter how long it runs for, more than 0.')
    expect(ok({ mode: 'energy', durationHours: '', durationMinutes: '' })).toBe('Enter how long it takes, more than 0.')
    expect(ok({ durationHours: '-1' })).toBe('Enter how long it runs for, more than 0.')
    expect(ok({ durationHours: '24', durationMinutes: '0', power: '1' })).toBe('')
    expect(ok({ durationHours: '24', durationMinutes: '5', power: '1' })).toBe('Planned usage can last at most 24 hours.')
    expect(ok({ durationHours: '0', durationMinutes: '30' })).toBe('')
  })

  it('judges the energy the power works out to, not just the two inputs', () => {
    // 50 kW for 3 hours is 150 kWh
    expect(ok({ power: '50', durationHours: '3' })).toBe('150 kWh is too much: planned usage can be at most 100 kWh.')
    expect(ok({ power: '50', durationHours: '2' })).toBe('')
    expect(ok({ mode: 'energy', energy: '100.5' })).toBe('The energy can be at most 100 kWh.')
    // each input is fine, but it rounds to nothing
    expect(ok({ power: '0.001', durationHours: '0', durationMinutes: '1' })).toBe('That works out at less than 0.01 kWh.')
    expect(ok({ mode: 'energy', energy: '0.001' })).toBe('The energy must be at least 0.01 kWh.')
  })

  it('wants a day and a time, within the days the prediction covers', () => {
    expect(ok({ date: '' })).toBe('Choose a day and a time to start.')
    expect(ok({ time: '' })).toBe('Choose a day and a time to start.')
    expect(ok({ date: '2026-12-09', time: '10:00' })).toBe('')
    expect(ok({ date: '2026-12-10', time: '10:00' })).toMatch(/last day the prediction covers/)
  })

  it('refuses a new one that starts in the past, but not one starting this minute, and not an edit of one under way', () => {
    expect(ok({ time: '11:00' })).toBe(`The start can't be in the past.`)
    expect(ok({ date: '2026-12-01', time: '23:00' })).toBe(`The start can't be in the past.`)
    expect(ok({ time: '12:10' })).toBe('')
    expect(validatePlannedForm(form({ time: '12:10' }), { now: new Date('2026-12-02T12:10:40Z') })).toBe('')
    expect(validatePlannedForm(form({ time: '12:09' }), { now: new Date('2026-12-02T12:10:40Z') })).toBe(`The start can't be in the past.`)
    // an entry that began at 11:00 and runs to 14:00 can still be edited...
    const underway = form({ time: '11:00', mode: 'energy', energy: '3', durationHours: '3', durationMinutes: '0' })
    expect(validatePlannedForm(underway, { isNew: false, now: NOW })).toBe('')
    // ...unless the change would put its end in the past
    expect(validatePlannedForm({ ...underway, durationHours: '1' }, { isNew: false, now: NOW })).toBe('The end must be in the future.')
  })
})

describe('the summary line', () => {
  const opts = { hasAutoZone: true, now: NOW }

  it('says the name, the energy, the day and the time, and what the plan does', () => {
    expect(plannedSummaryText(form({ name: 'Oven', mode: 'energy', energy: '2' }), opts))
      .toBe('Oven: 2 kWh, today 13:00 to 14:00. The battery plan keeps charge for it.')
    expect(plannedSummaryText(form({ name: 'Oven', mode: 'energy', energy: '2', time: '18:00' }), opts))
      .toBe('Oven: 2 kWh, today 18:00 to 19:00. The battery plan keeps charge for it.')
  })

  it('does the sum for power, and says how it came about', () => {
    expect(plannedSummaryText(form({ name: 'Oven', power: '2', durationHours: '1', durationMinutes: '30', time: '18:00' }), opts))
      .toBe('Oven: 3 kWh (2 kW for 1 h 30 min), today 18:00 to 19:30. The battery plan keeps charge for it.')
  })

  it('leaves the name out when there is none, and says tomorrow, across midnight, or the date', () => {
    expect(plannedSummaryText(form({ mode: 'energy', time: '23:30', durationHours: '1', durationMinutes: '0' }), opts))
      .toBe('2 kWh, today 23:30 to tomorrow 00:30. The battery plan keeps charge for it.')
    expect(plannedSummaryText(form({ mode: 'energy', date: '2026-12-03', time: '07:00' }), opts)).toMatch(/^2 kWh, tomorrow 07:00 to 08:00\./)
    expect(plannedSummaryText(form({ mode: 'energy', date: '2026-12-05', time: '07:00' }), opts)).toMatch(/^2 kWh, Sat 5 Dec 07:00 to 08:00\./)
  })

  it('uses the user\'s time format', () => {
    expect(plannedSummaryText(form({ mode: 'energy', time: '18:00' }), { ...opts, formatTime: t => `${t}h` })).toMatch(/today 18:00h to 19:00h\./)
  })

  it('keeps the existing note for a house with no Auto zone', () => {
    expect(plannedSummaryText(form({ name: 'Oven', mode: 'energy' }), { hasAutoZone: false, now: NOW }))
      .toBe('Oven: 2 kWh, today 13:00 to 14:00. Only Auto zones plan around planned usage; the prediction still includes it.')
  })

  it('is empty while the form cannot be made into an entry', () => {
    expect(plannedSummaryText(form({ power: '' }), opts)).toBe('')
    expect(plannedSummaryText(form({ durationHours: '0', durationMinutes: '0' }), opts)).toBe('')
  })

  it('writes a window on its own', () => {
    expect(plannedWindowText(entry(), t => t, NOW)).toBe('today 18:00 to 19:00')
  })
})

describe('the Planned usage button', () => {
  const summary = (entries, now = NOW) => plannedUsageButtonSummary(entries, now, t => t)

  it('says nothing is planned when there is nothing, or only what has ended', () => {
    expect(summary([])).toMatchObject({ detail: '', shortDetail: '', others: 0, count: 0, active: false })
    expect(summary([entry({ start: at(8), end: at(9) })])).toMatchObject({ detail: '', count: 0 })
    expect(summary(undefined).count).toBe(0)
  })

  it('names the first to come with its start, and counts the rest', () => {
    expect(summary([entry({ name: 'Oven' })])).toMatchObject({ detail: 'Oven 18:00', shortDetail: 'Oven 18:00', others: 0, count: 1, active: false })
    const two = summary([entry({ id: 'b', name: 'Washing', start: at(20), end: at(21) }), entry({ name: 'Oven' })])
    expect(two).toMatchObject({ detail: 'Oven 18:00', others: 1, count: 2 })
    expect(two.title).toBe('Oven: 2 kWh, today 18:00 to 19:00\nWashing: 2 kWh, today 20:00 to 21:00')
  })

  it('calls an unnamed one by its energy, since the button already says "Planned usage"', () => {
    expect(summary([entry()]).detail).toBe('2 kWh 18:00')
    expect(summary([entry({ start: at(0, 30, 3), end: at(1, 0, 3), kwh: 0.5 })]).detail).toBe('0.5 kWh tomorrow 00:30')
    expect(summary([entry({ start: at(0, 0, 3), end: at(1, 0, 3) })]).detail).toBe('2 kWh midnight')
  })

  it('puts one under way first, outlined solid, and says until when (and "now" on a phone)', () => {
    const s = summary([entry({ name: 'Oven' }), entry({ id: 'u', name: 'Dryer', start: at(11), end: at(13) })])
    expect(s).toMatchObject({ detail: 'Dryer until 13:00', shortDetail: 'Dryer now', active: true, others: 1 })
    expect(s.title.split('\n')[0]).toBe('Dryer: 2 kWh, today 11:00 to 13:00 (under way)')
  })

  it('explains itself when idle', () => {
    expect(summary([]).title).toMatch(/^Planned usage: /)
  })
})

describe('the list in the dialog', () => {
  it('says how much of one under way is left, and nothing for one still to come', () => {
    // 2 kWh from 11:00 to 13:00, 12:10 now: 50 minutes of 120 left
    expect(plannedStatusText(entry({ start: at(11), end: at(13) }), NOW)).toBe('Under way: 0.83 kWh still to use')
    expect(plannedStatusText(entry(), NOW)).toBe('')
  })
})

describe('changing the one list from the Planned usage dialog', () => {
  const everything = normaliseBoosts([
    { id: 'hold', kind: 'hold', start: '2026-12-02T15:00:00Z', end: '2026-12-02T17:00:00Z', created: '2026-12-02T12:00:00Z' },
    { id: 'old', kwh: 4, start: '2026-12-02T16:00:00Z', end: '2026-12-02T17:00:00Z' }
  ])

  it('adds an entry and leaves every other entry, of either kind, as it was', () => {
    const { list, notes } = withPlannedUsage(everything, { id: 'new', name: ' Oven ', kwh: 2, start: at(18), end: at(19) }, NOW)
    expect(notes).toEqual([])
    expect(list.map(b => b.id)).toEqual(['hold', 'old', 'new'])
    const saved = boostsForSave(list, NOW)
    expect(saved.find(b => b.id === 'new')).toEqual({ kind: 'usage', id: 'new', kwh: 2, start: '2026-12-02T18:00:00.000Z', end: '2026-12-02T19:00:00.000Z', name: 'Oven' })
    expect(saved.find(b => b.id === 'hold')).toMatchObject({ kind: 'hold' })
    expect(saved.find(b => b.id === 'old')).toMatchObject({ kind: 'usage', kwh: 4 })
  })

  it('replaces the entry with its id when it is edited, and can name one that had no name', () => {
    const edited = withPlannedUsage(everything, { id: 'old', name: 'Oven', kwh: 5, start: at(16), end: at(17) }, NOW).list
    expect(edited.filter(b => b.id === 'old')).toHaveLength(1)
    expect(boostsForSave(edited, NOW).find(b => b.id === 'old')).toMatchObject({ kwh: 5, name: 'Oven' })
  })

  it('takes a name off by saving it empty', () => {
    const named = withPlannedUsage(everything, { id: 'n', name: 'Oven', kwh: 1, start: at(18), end: at(19) }, NOW).list
    const cleared = withPlannedUsage(named, { id: 'n', name: '  ', kwh: 1, start: at(18), end: at(19) }, NOW).list
    expect(boostsForSave(cleared, NOW).find(b => b.id === 'n')).not.toHaveProperty('name')
  })
})
