import { describe, expect, it } from 'vitest'
import { normaliseBoosts } from './batteryOverrides.js'
import {
  PLAN_TITLE,
  currentPlanEntries,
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
    expect(summary([action('a', 'charge', 14, 16)])).toMatchObject({ detail: 'Charge ↑ from 14:00', count: 1, active: false })
    expect(summary([action('a', 'noExport', 14, 16)]).detail).toBe(`Don't export from 14:00`)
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
    const s = summary([planned('p', 18, 19, { name: 'Oven' }), action('a', 'hold', 11, 16), action('b', 'noExport', 11, 24, { created: iso(11, 30) })])
    expect(s.title.split('\n')).toEqual([
      'Holding now: your battery action until 16:00',
      'No battery export: your battery action until midnight',
      'Planned usage: Oven, 2 kWh, today 18:00 to 19:00'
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
    expect(up.detail).toBe('Charge to 80% ↑ until 16:00')
    expect(up.title).toBe('Charging now ↑: your battery action until 16:00, to 80%')
    const down = summary([action('a', 'discharge', 11, 16, { targetPercent: 20 })])
    expect(down.detail).toBe('Discharge to 20% ↓ until 16:00')
    expect(down.title).toContain('Discharging now ↓')
    expect(summary([action('a', 'discharge', 14, 16)]).detail).toBe('Discharge ↓ from 14:00')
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
    expect(entryChip(list.find(e => e.id === 'a'))).toBe('Charge')
    expect(entryChip(read(action('d', 'discharge', 14, 15))[0])).toBe('Discharge')
    expect(entryChip(read(action('n', 'noExport', 14, 15))[0])).toBe(`Don't export`)
    expect(entryChip(read(action('h', 'hold', 14, 15))[0])).toBe('Hold')
  })

  it('carries the arrow in the row headline of an action that moves the charge, and in no other', () => {
    const rows = read(action('c', 'charge', 14, 16), action('d', 'discharge', 14, 16, { targetPercent: 20 }), action('h', 'hold', 14, 16), planned('p', 18, 19))
    const headline = (id) => entryHeadline(rows.find(e => e.id === id), t => t, NOW)
    expect(headline('c')).toBe('Charge ↑ from 14:00 until 16:00')
    expect(headline('d')).toBe('Discharge to 20% ↓ from 14:00 until 16:00')
    expect(headline('h')).not.toMatch(/[↑↓]/)
    expect(headline('p')).not.toMatch(/[↑↓]/)
  })

  it('says each in its own words, when it runs and, for planned usage under way, how much is left', () => {
    const [q, a, p] = currentPlanEntries(list, NOW)
    expect(entryHeadline(p, t => t, NOW)).toBe('Oven: 2 kWh')
    expect(entryHeadline(a, t => t, NOW)).toBe('Charge to 80% ↑ from 14:00 until 16:00')
    expect(entryWhen(p, t => t, NOW)).toBe('Today 18:00–19:00')
    expect(entryWhen(a, t => t, NOW)).toBe('Starts 14:00')
    expect(entryStatus(q, NOW)).toBe('Under way: 0.83 kWh still to use')
    expect(entryStatus(a, NOW)).toBe('')
    expect(entryStatus(p, NOW)).toBe('')
  })
})
