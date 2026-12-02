import { describe, expect, it } from 'vitest'
import {
  netCostPence,
  normaliseVppEvents,
  parseInstant,
  unfinishedVppEvents,
  vppBandsForDay,
  vppEarningsPence,
  vppEventLabel,
  vppEventNotice,
  vppEventsPageRange,
  vppEventsQueryRange,
  vppExportKwh,
  wallClock
} from './vppEvents.js'

const ev = (start, end, direction = 'export', optedOut = false) =>
  normaliseVppEvents([{ start, end, direction, optedOut, firstSeen: start, updatedAt: null }])[0]
const span = (bands) => bands.map(b => [b.startMinutes, b.endMinutes])

describe('parseInstant', () => {
  it('reads the seven fractional digits .NET writes', () => {
    expect(parseInstant('2026-12-02T17:00:00.0000000Z').toISOString()).toBe('2026-12-02T17:00:00.000Z')
  })

  it('returns null for nothing or rubbish', () => {
    expect(parseInstant(null)).toBeNull()
    expect(parseInstant('')).toBeNull()
    expect(parseInstant('not a date')).toBeNull()
  })
})

describe('wallClock', () => {
  it('is the same as UTC in winter and an hour ahead in summer', () => {
    expect(wallClock(new Date('2026-12-02T17:00:00Z'))).toMatchObject({ date: '2026-12-02', minutes: 17 * 60 })
    expect(wallClock(new Date('2026-07-02T17:00:00Z'))).toMatchObject({ date: '2026-07-02', minutes: 18 * 60 })
  })

  it('puts 23:30 UTC in summer on the next local day', () => {
    expect(wallClock(new Date('2026-07-02T23:30:00Z'))).toMatchObject({ date: '2026-07-03', minutes: 30 })
  })

  it('says midnight is minute 0', () => {
    expect(wallClock(new Date('2026-12-03T00:00:00Z'))).toMatchObject({ date: '2026-12-03', minutes: 0, hour: 0 })
  })
})

describe('normaliseVppEvents', () => {
  it('sorts by start, defaults the direction to export and drops events it cannot read', () => {
    const events = normaliseVppEvents([
      { start: '2026-12-03T17:00:00Z', end: '2026-12-03T18:00:00Z', direction: 'import', optedOut: true },
      { start: '2026-12-02T17:00:00.0000000Z', end: '2026-12-02T18:00:00.0000000Z' },
      { start: 'nonsense', end: '2026-12-02T18:00:00Z' },
      { start: '2026-12-04T18:00:00Z', end: '2026-12-04T17:00:00Z' }
    ])
    expect(events.map(e => [e.start.toISOString(), e.direction, e.optedOut])).toEqual([
      ['2026-12-02T17:00:00.000Z', 'export', false],
      ['2026-12-03T17:00:00.000Z', 'import', true]
    ])
  })

  it('drops cancelled events, so they are neither drawn nor announced', () => {
    const events = normaliseVppEvents([
      { start: '2026-12-02T17:00:00Z', end: '2026-12-02T18:00:00Z', direction: 'export', cancelled: true },
      { start: '2026-12-03T17:00:00Z', end: '2026-12-03T18:00:00Z', direction: 'export', cancelled: false }
    ])
    expect(events.map(e => e.start.toISOString())).toEqual(['2026-12-03T17:00:00.000Z'])
  })

  it('copes with no list at all', () => {
    expect(normaliseVppEvents(undefined)).toEqual([])
  })
})

describe('vppBandsForDay', () => {
  it('places a winter event at its UTC clock time', () => {
    const bands = vppBandsForDay([ev('2026-12-02T17:00:00Z', '2026-12-02T18:00:00Z')], '2026-12-02')
    expect(span(bands)).toEqual([[1020, 1080]])
    expect(bands[0].direction).toBe('export')
  })

  it('places a summer event an hour later than its UTC time', () => {
    expect(span(vppBandsForDay([ev('2026-07-02T16:00:00Z', '2026-07-02T17:00:00Z')], '2026-07-02'))).toEqual([[1020, 1080]])
  })

  it('leaves out events on other days', () => {
    const events = [ev('2026-12-01T17:00:00Z', '2026-12-01T18:00:00Z'), ev('2026-12-03T17:00:00Z', '2026-12-03T18:00:00Z')]
    expect(vppBandsForDay(events, '2026-12-02')).toEqual([])
  })

  it('splits an event crossing local midnight between the two days', () => {
    const events = [ev('2026-12-02T23:30:00Z', '2026-12-03T00:30:00Z')]
    expect(span(vppBandsForDay(events, '2026-12-02'))).toEqual([[1410, 1440]])
    expect(span(vppBandsForDay(events, '2026-12-03'))).toEqual([[0, 30]])
  })

  it('in summer, puts an event at 23:30 UTC entirely on the next local day', () => {
    const events = [ev('2026-07-02T23:30:00Z', '2026-07-03T00:30:00Z')]
    expect(vppBandsForDay(events, '2026-07-02')).toEqual([])
    expect(span(vppBandsForDay(events, '2026-07-03'))).toEqual([[30, 90]])
  })

  it('splits a summer event at local, not UTC, midnight', () => {
    // 22:30–23:30 UTC is 23:30–00:30 BST.
    const events = [ev('2026-07-02T22:30:00Z', '2026-07-02T23:30:00Z')]
    expect(span(vppBandsForDay(events, '2026-07-02'))).toEqual([[1410, 1440]])
    expect(span(vppBandsForDay(events, '2026-07-03'))).toEqual([[0, 30]])
  })

  it('does not show an event that ends exactly at midnight on the next day', () => {
    const events = [ev('2026-12-02T23:00:00Z', '2026-12-03T00:00:00Z')]
    expect(span(vppBandsForDay(events, '2026-12-02'))).toEqual([[1380, 1440]])
    expect(vppBandsForDay(events, '2026-12-03')).toEqual([])
  })

  it('spans the whole day for an event longer than the day', () => {
    expect(span(vppBandsForDay([ev('2026-12-01T12:00:00Z', '2026-12-03T12:00:00Z')], '2026-12-02'))).toEqual([[0, 1440]])
  })

  it('maps wall-clock time across the clocks going forward', () => {
    // 29 March 2026: 01:00 GMT becomes 02:00 BST. 00:30–01:30 UTC is 00:30 GMT to 02:30 BST.
    expect(span(vppBandsForDay([ev('2026-03-29T00:30:00Z', '2026-03-29T01:30:00Z')], '2026-03-29'))).toEqual([[30, 150]])
  })

  it('never gives an event in the repeated hour, when the clocks go back, no width', () => {
    // 25 October 2026: 00:00–01:00 UTC is 01:00 BST to 01:00 GMT, the same wall-clock time.
    const bands = vppBandsForDay([ev('2026-10-25T00:00:00Z', '2026-10-25T01:00:00Z')], '2026-10-25')
    expect(span(bands)).toEqual([[60, 120]])
  })

  it('carries the opted-out flag and direction through', () => {
    const bands = vppBandsForDay([ev('2026-12-02T17:00:00Z', '2026-12-02T18:00:00Z', 'import', true)], '2026-12-02')
    expect(bands[0]).toMatchObject({ direction: 'import', optedOut: true })
  })
})

describe('unfinishedVppEvents', () => {
  it('keeps events that are running or still to come, soonest first', () => {
    const now = new Date('2026-12-02T17:30:00Z')
    const events = [
      ev('2026-12-03T17:00:00Z', '2026-12-03T18:00:00Z'),
      ev('2026-12-01T17:00:00Z', '2026-12-01T18:00:00Z'),
      ev('2026-12-02T17:00:00Z', '2026-12-02T18:00:00Z'),
      ev('2026-12-02T16:30:00Z', '2026-12-02T17:30:00Z')
    ]
    expect(unfinishedVppEvents(events, now).map(e => e.start.toISOString())).toEqual([
      '2026-12-02T17:00:00.000Z',
      '2026-12-03T17:00:00.000Z'
    ])
  })
})

describe('vppEventNotice', () => {
  const winter = ev('2026-12-02T17:00:00Z', '2026-12-02T18:00:00Z')

  it('gives the day and times of an event still to come', () => {
    expect(vppEventNotice(winter, new Date('2026-12-01T09:00:00Z'))).toBe('VPP export event: Wed 2 Dec, 17:00–18:00')
  })

  it('says until when an event that has started runs', () => {
    expect(vppEventNotice(winter, new Date('2026-12-02T17:10:00Z'))).toBe('VPP export event in progress until 18:00')
  })

  it('says when the house has opted out, and names import events', () => {
    const optedOutImport = ev('2026-12-02T03:00:00Z', '2026-12-02T04:00:00Z', 'import', true)
    expect(vppEventNotice(optedOutImport, new Date('2026-12-01T09:00:00Z'))).toBe('VPP import event: Wed 2 Dec, 03:00–04:00 (opted out)')
  })

  it('uses London time in summer', () => {
    const summer = ev('2026-07-02T16:00:00Z', '2026-07-02T17:00:00Z')
    expect(vppEventNotice(summer, new Date('2026-07-01T09:00:00Z'))).toBe('VPP export event: Thu 2 Jul, 17:00–18:00')
  })

  it('formats times with the formatter it is given', () => {
    const twelveHour = t => (t === '17:00' ? '5:00 PM' : t === '18:00' ? '6:00 PM' : t)
    expect(vppEventNotice(winter, new Date('2026-12-01T09:00:00Z'), twelveHour)).toBe('VPP export event: Wed 2 Dec, 5:00 PM–6:00 PM')
  })
})

describe('vppEventLabel', () => {
  it('is in sentence case', () => {
    expect(vppEventLabel('export')).toBe('VPP export')
    expect(vppEventLabel('import')).toBe('VPP import')
  })
})

describe('costs', () => {
  it('takes VPP earnings off the net cost', () => {
    expect(netCostPence({ importCostPence: 120, exportCostPence: 30, vppEarningsPence: 250 })).toBe(-160)
  })

  it('treats a point from before VPP as having no VPP earnings', () => {
    const old = { importCostPence: 120, exportCostPence: 30 }
    expect(vppEarningsPence(old)).toBe(0)
    expect(vppExportKwh(old)).toBe(0)
    expect(netCostPence(old)).toBe(90)
  })

  it('treats missing or null values as 0', () => {
    expect(netCostPence({ vppEarningsPence: null })).toBe(0)
    expect(netCostPence(null)).toBe(0)
    expect(vppExportKwh({ vppExportKwh: 2.5 })).toBe(2.5)
  })
})

describe('vppEventsQueryRange', () => {
  const now = new Date('2026-12-01T12:00:00Z')

  it('leaves recent days to the API default', () => {
    expect(vppEventsQueryRange('2026-12-01', now)).toBeNull()
    expect(vppEventsQueryRange('2026-11-05', now)).toBeNull()
  })

  it('asks for an older day explicitly, reaching forward to cover upcoming events', () => {
    expect(vppEventsQueryRange('2026-09-15', now)).toEqual({
      from: '2026-09-14T00:00:00.000Z',
      to: '2026-12-03T12:00:00.000Z'
    })
  })
})

describe('vppEventsPageRange', () => {
  const now = new Date('2026-12-01T12:00:00Z')

  it('always reaches 9 days ahead, so the events of the next 7 days come with it', () => {
    expect(vppEventsPageRange('2026-12-01', now)).toEqual({ from: '2026-11-01T12:00:00.000Z', to: '2026-12-10T12:00:00.000Z' })
    expect(vppEventsPageRange('2026-12-08', now).to).toBe('2026-12-10T12:00:00.000Z')
  })

  it('goes back as far as an older day needs', () => {
    expect(vppEventsPageRange('2026-09-15', now)).toEqual({ from: '2026-09-14T00:00:00.000Z', to: '2026-12-10T12:00:00.000Z' })
  })
})
