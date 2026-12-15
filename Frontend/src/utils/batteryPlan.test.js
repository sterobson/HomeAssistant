import { describe, expect, it } from 'vitest'
import { normaliseBoosts } from './batteryOverrides.js'
import {
  BEYOND_THE_PLAN_TEXT,
  PLAN_TITLE,
  beyondThePlan,
  currentPlanEntries,
  splitPlanEntries,
  entryChip,
  entryHeadline,
  entryStatus,
  entryWhen,
  planButtonSummary
} from './batteryPlan.js'

// Wed 2 Dec 2026, 12:10 GMT (the house's clock is GMT in winter)
const NOW = new Date('2026-12-02T12:10:00Z')
const iso = (h, m = 0, day = 2) => new Date(Date.UTC(2026, 11, day, h, m)).toISOString()
const planned = (id, startH, endH, extra = {}) => ({ id, kind: 'usage', kwh: 2, start: iso(startH), end: iso(endH), ...extra })
const action = (id, kind, startH, endH, extra = {}) => ({ id, kind, start: iso(startH), end: iso(endH), created: iso(startH), ...extra })
// A battery action as the page now writes it: a `level` entry with its four ticks
const lvl = (id, flags, startH, endH, extra = {}) => action(id, 'level', startH, endH, { chargeUp: false, dischargeDown: false, hold: false, noExport: false, ...flags, ...extra })
const read = (...list) => normaliseBoosts(list)
const summary = (list, events = []) => planButtonSummary(read(...list), events, NOW, t => t)
const event = { start: new Date(Date.UTC(2026, 11, 2, 15)), end: new Date(Date.UTC(2026, 11, 2, 16)), direction: 'export', optedOut: false }

describe('the one button', () => {
  it('is plain when nothing is set, or only what has ended', () => {
    expect(summary([])).toMatchObject({ detail: '', others: 0, count: 0, active: false, warning: '' })
    expect(summary([]).title).toMatch(new RegExp(`^${PLAN_TITLE}: `))
    expect(summary([planned('p', 8, 9), action('a', 'hold', 8, 10)])).toMatchObject({ detail: '', count: 0, active: false })
    expect(planButtonSummary(undefined, [], NOW).count).toBe(0)
  })

  it('shows planned usage still to come by its name and start, and an unnamed one by its energy', () => {
    expect(summary([planned('p', 18, 19, { name: 'Oven' })])).toMatchObject({ detail: 'Oven 18:00', others: 0, count: 1, active: false })
    expect(summary([planned('p', 18, 19)]).detail).toBe('2 kWh 18:00')
    expect(summary([planned('p', 24, 25, { kwh: 0.5 })]).detail).toBe('0.5 kWh midnight')
    expect(summary([planned('p', 25, 26, { kwh: 0.5 })]).detail).toBe('0.5 kWh tomorrow 01:00')
  })

  it('shows an action in force as its own words, solid, and one still to come as "from"', () => {
    expect(summary([action('a', 'hold', 11, 16)])).toMatchObject({ detail: 'Hold until 16:00', count: 1, active: true })
    expect(summary([action('a', 'charge', 14, 16)])).toMatchObject({ detail: 'Battery to 100% ↑ from 14:00', count: 1, active: false })
    expect(summary([action('a', 'noExport', 14, 16)]).detail).toBe('No export from 14:00')
    expect(summary([lvl('a', { chargeUp: true }, 14, 16, { targetPercent: 80 })]).detail).toBe('Battery to 80% ↑ from 14:00')
  })

  it('puts what is in force first, whatever its kind, and counts the rest', () => {
    const list = [planned('p', 18, 19, { name: 'Oven' }), action('a', 'hold', 11, 16), planned('q', 11, 13, { name: 'Dryer' })]
    const s = summary(list)
    // The dryer and the hold are both in force: the one that started first leads
    expect(s).toMatchObject({ detail: 'Dryer until 13:00', others: 2, count: 3, active: true })
    expect(summary([planned('p', 18, 19, { name: 'Oven' }), action('a', 'hold', 11, 16)]).detail).toBe('Hold until 16:00')
  })

  it('does not count an action another one has replaced', () => {
    // Of two that disagree the newer wins (the app's rule), so the older charge is not in force
    const s = summary([action('old', 'charge', 11, 16, { created: iso(11) }), action('new', 'hold', 11, 16, { created: iso(12) })])
    expect(s).toMatchObject({ detail: 'Hold until 16:00', count: 1 })
  })

  it('lists every one in the tooltip, planned usage and actions together, in force first', () => {
    const s = summary([planned('p', 18, 19, { name: 'Oven' }), action('a', 'hold', 11, 16), action('b', 'noExport', 20, 24, { created: iso(11, 30) })])
    expect(s.title.split('\n')).toEqual([
      'Hold: your battery action until 16:00',
      'Planned usage: Oven, 2 kWh, today 18:00 to 19:00',
      'Later: No export from 20:00 until midnight'
    ])
    const running = summary([planned('p', 11, 13)])
    expect(running.title).toBe('Planned usage: 2 kWh, today 11:00 to 13:00 (under way)')
  })

  it('carries the VPP warning of an action in the way, and never for planned usage or a discharge', () => {
    const warned = summary([action('a', 'hold', 11, 18)], [event])
    expect(warned.warning).toBe('Hold until 18:00: This replaces the VPP export event at 15:00–16:00, which would earn nothing while it lasts.')
    expect(warned.title).toContain(warned.warning)
    expect(summary([planned('p', 14, 18)], [event]).warning).toBe('')
    expect(summary([action('a', 'discharge', 11, 18)], [event]).warning).toBe('')
    // One still to come warns too, even with planned usage ahead of it in the list
    expect(summary([planned('p', 13, 14), action('a', 'hold', 14, 18)], [event]).warning).toContain('VPP export event')
  })

  it('puts an up arrow after an action that raises the charge and a down arrow after one that lowers it, in the summary and the tooltip', () => {
    const up = summary([action('a', 'charge', 11, 16, { targetPercent: 80 })])
    expect(up.detail).toBe('Battery to 80% ↑ until 16:00')
    expect(up.title).toBe('Battery to 80% ↑: your battery action until 16:00')
    const down = summary([lvl('a', { dischargeDown: true }, 11, 16, { targetPercent: 20 })])
    expect(down.detail).toBe('Battery to 20% ↓ until 16:00')
    expect(down.title).toContain('Battery to 20% ↓')
    expect(summary([lvl('a', { chargeUp: true, dischargeDown: true }, 11, 16, { targetPercent: 50 })]).detail).toBe('Battery to 50% ↑↓ until 16:00')
    expect(summary([action('a', 'discharge', 14, 16, { targetPercent: 30 })]).detail).toBe('Battery to 30% ↓ from 14:00')
    // None for hold, don't export or planned usage
    const plain = summary([action('a', 'hold', 11, 16), planned('p', 18, 19, { name: 'Oven' })])
    expect(`${plain.detail}
${plain.title}`).not.toMatch(/[↑↓]/)
  })

  it('never uses the old word for either kind', () => {
    const s = summary([planned('p', 11, 13, { name: 'Oven' }), action('a', 'hold', 11, 16), action('b', 'noExport', 11, 30, { created: iso(11, 30) }), action('c', 'charge', 20, 21)], [event])
    expect(`${s.detail}\n${s.title}\n${s.warning}`).not.toMatch(/boost/i)
    expect(summary([]).title).not.toMatch(/boost/i)
  })
})

describe('the rows of the one list', () => {
  const list = read(planned('p', 18, 19, { name: 'Oven' }), action('a', 'charge', 14, 16, { targetPercent: 80 }), planned('q', 11, 13), action('h', 'hold', 9, 10))

  it('keeps what has not ended, of both kinds, in start order', () => {
    expect(currentPlanEntries(list, NOW).map(e => e.id)).toEqual(['q', 'a', 'p'])
    expect(currentPlanEntries(undefined, NOW)).toEqual([])
  })

  it('marks each with its kind', () => {
    expect(entryChip(list.find(e => e.id === 'p'))).toBe('Planned usage')
    // every battery action is one kind of thing now: its words, with arrows, are the headline
    expect(entryChip(list.find(e => e.id === 'a'))).toBe('Battery action')
    expect(entryChip(read(action('d', 'discharge', 14, 15))[0])).toBe('Battery action')
    expect(entryChip(read(lvl('n', { noExport: true }, 14, 15))[0])).toBe('Battery action')
    expect(entryChip(read(action('h', 'hold', 14, 15))[0])).toBe('Battery action')
  })

  it('carries the arrow in the row headline of an action that moves the charge, and in no other', () => {
    const rows = read(action('c', 'charge', 14, 16), action('d', 'discharge', 14, 16, { targetPercent: 20 }), action('h', 'hold', 14, 16), planned('p', 18, 19))
    const headline = (id) => entryHeadline(rows.find(e => e.id === id), t => t, NOW)
    expect(headline('c')).toBe('Battery to 100% ↑ from 14:00 until 16:00')
    expect(headline('d')).toBe('Battery to 20% ↓ from 14:00 until 16:00')
    expect(headline('h')).not.toMatch(/[↑↓]/)
    expect(headline('p')).not.toMatch(/[↑↓]/)
  })

  it('says each in its own words, when it runs and, for planned usage under way, how much is left', () => {
    const [q, a, p] = currentPlanEntries(list, NOW)
    expect(entryHeadline(p, t => t, NOW)).toBe('Oven: 2 kWh')
    expect(entryHeadline(a, t => t, NOW)).toBe('Battery to 80% ↑ from 14:00 until 16:00')
    expect(entryWhen(p, t => t, NOW)).toBe('Today 18:00–19:00')
    expect(entryWhen(a, t => t, NOW)).toBe('Starts 14:00')
    expect(entryStatus(q, NOW)).toBe('Under way: 0.83 kWh still to use')
    expect(entryStatus(a, NOW)).toBe('')
    expect(entryStatus(p, NOW)).toBe('')
  })
})

describe('upcoming and past', () => {
  const DAY = 86400000
  const ago = (days, hours = 1) => ({ start: new Date(NOW.getTime() - days * DAY - hours * 3600000).toISOString(), end: new Date(NOW.getTime() - days * DAY).toISOString() })
  const list = read(
    planned('later', 18, 19, { name: 'Oven' }),
    action('running', 'hold', 11, 16),
    { id: 'yesterday', kind: 'usage', kwh: 1, ...ago(1) },
    { id: 'lastMonth', kind: 'level', chargeUp: true, targetPercent: 80, ...ago(30) },
    { id: 'almostAYear', kind: 'noExport', ...ago(364) },
    { id: 'tooOld', kind: 'hold', ...ago(366) },
    action('over', 'hold', 8, 10)
  )

  it('splits what is in force or to come, in start order, from what ended, newest first', () => {
    const { upcoming, past } = splitPlanEntries(list, NOW)
    expect(upcoming.map(e => e.id)).toEqual(['running', 'later'])
    expect(past.map(e => e.id)).toEqual(['over', 'yesterday', 'lastMonth', 'almostAYear'])
  })

  it('leaves out of Past what ended more than a year ago, and has nothing for nothing', () => {
    expect(splitPlanEntries(list, NOW).past.map(e => e.id)).not.toContain('tooOld')
    expect(splitPlanEntries(undefined, NOW)).toEqual({ upcoming: [], past: [] })
  })

  it('moves an entry from Upcoming to Past the moment it ends', () => {
    const one = read(action('a', 'hold', 11, 16))
    expect(splitPlanEntries(one, new Date(Date.UTC(2026, 11, 2, 15, 59))).upcoming).toHaveLength(1)
    const after = splitPlanEntries(one, new Date(Date.UTC(2026, 11, 2, 16)))
    expect(after.upcoming).toHaveLength(0)
    expect(after.past).toHaveLength(1)
  })

  it('leaves the button showing only what is in force or to come', () => {
    expect(planButtonSummary(list, [], NOW, t => t).count).toBe(2)
  })

  it('says how a past row reads: its words and when it ended', () => {
    const [over] = splitPlanEntries(list, NOW).past
    expect(entryHeadline(over, t => t, NOW)).toBe('Hold, 08:00 to 10:00')
    expect(entryWhen(over, t => t, NOW)).toBe('Ended 10:00')
    const lastMonth = splitPlanEntries(list, NOW).past.find(e => e.id === 'lastMonth')
    expect(entryHeadline(lastMonth, t => t, NOW)).toMatch(/^Battery to 80% ↑, Mon 2 Nov \d\d:\d\d to Mon 2 Nov \d\d:\d\d$/)
  })
})

describe('entries beyond the 7-day plan', () => {
  const startsOn = (day, month = 12, year = 2026) => ({ start: new Date(Date.UTC(year, month - 1, day, 10)), end: new Date(Date.UTC(year, month - 1, day, 12)) })

  it('is false up to the end of the last day the plan covers (today + 7) and true after it', () => {
    expect(beyondThePlan(startsOn(2), NOW)).toBe(false)
    expect(beyondThePlan(startsOn(9), NOW)).toBe(false)
    expect(beyondThePlan({ start: new Date('2026-12-09T23:59:00Z'), end: new Date('2026-12-10T01:00:00Z') }, NOW)).toBe(false)
    expect(beyondThePlan({ start: new Date('2026-12-10T00:00:00Z'), end: new Date('2026-12-10T01:00:00Z') }, NOW)).toBe(true)
    expect(beyondThePlan(startsOn(2, 11, 2027), NOW)).toBe(true)
  })

  it('has its own muted words, and only the start decides', () => {
    expect(BEYOND_THE_PLAN_TEXT).toBe('Beyond the plan for now')
    expect(beyondThePlan({ start: new Date('2026-12-08T10:00:00Z'), end: new Date('2026-12-12T10:00:00Z') }, NOW)).toBe(false)
    expect(beyondThePlan(null, NOW)).toBe(false)
  })
})
