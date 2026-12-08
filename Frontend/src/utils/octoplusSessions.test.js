import { describe, expect, it } from 'vitest'
import { normaliseSessions, placePills, sessionBandsBetween, sessionBandsForDay, sessionLabel } from './octoplusSessions.js'

const plan = {
  sessions: [
    // .NET's seven fractional digits
    { kind: 'powerUp', start: '2026-12-09T13:00:00.0000000Z', end: '2026-12-09T14:00:00.0000000Z', pointsPerKwh: null, joined: true },
    { kind: 'powerDown', start: '2026-12-08T17:00:00.0000000Z', end: '2026-12-08T18:00:00.0000000Z', pointsPerKwh: 144, joined: true },
    { kind: 'powerDown', start: '2026-12-10T16:30:00Z', end: '2026-12-10T17:30:00Z', pointsPerKwh: 200, joined: false },
    { kind: 'happyHour', start: '2026-12-13T11:00:00Z', end: '2026-12-13T12:00:00Z', joined: true },
    { kind: 'other', start: '2026-12-08T10:00:00Z', end: '2026-12-08T11:00:00Z' },
    { kind: 'powerDown', start: 'nonsense', end: '2026-12-08T11:00:00Z' },
    { kind: 'powerDown', start: '2026-12-08T11:00:00Z', end: '2026-12-08T11:00:00Z' },
    null
  ]
}

describe('normaliseSessions', () => {
  it('keeps the readable sessions, from the earliest', () => {
    expect(normaliseSessions(plan).map(s => `${s.kind} ${s.start.toISOString().slice(0, 10)}`)).toEqual([
      'powerDown 2026-12-08', 'powerUp 2026-12-09', 'powerDown 2026-12-10', 'happyHour 2026-12-13'
    ])
  })

  it('reads an older app, a 204 and nonsense as none', () => {
    expect(normaliseSessions(null)).toEqual([])
    expect(normaliseSessions({ slots: [] })).toEqual([])
    expect(normaliseSessions({ sessions: 'x' })).toEqual([])
  })
})

describe('sessionLabel', () => {
  const [down, up, offered, happy] = normaliseSessions(plan)

  it('names each with its time, and the points of a Power Down', () => {
    expect(sessionLabel(down)).toBe('Power Down 17:00–18:00, 144 points/kWh')
    expect(sessionLabel(up)).toBe('Power Up 13:00–14:00')
    expect(sessionLabel(offered)).toBe('Power Down 16:30–17:30, 200 points/kWh (not joined)')
    expect(sessionLabel(happy)).toBe('Happy Hour 11:00–12:00, free import')
  })

  it('uses the time format given', () => {
    expect(sessionLabel(up, t => `[${t}]`)).toBe('Power Up [13:00]–[14:00]')
  })

  it('uses the house wall clock in summer', () => {
    const [summer] = normaliseSessions({ sessions: [{ kind: 'powerUp', start: '2026-07-01T12:00:00Z', end: '2026-07-01T13:00:00Z', joined: true }] })
    expect(sessionLabel(summer)).toBe('Power Up 13:00–14:00')
  })
})

describe('sessionBandsForDay', () => {
  const sessions = normaliseSessions(plan)

  it('gives the day shown its bands in minutes, keeping whether the house is in them', () => {
    expect(sessionBandsForDay(sessions, '2026-12-08')).toMatchObject([
      { startMinutes: 1020, endMinutes: 1080, kind: 'powerDown', joined: true, pointsPerKwh: 144 }
    ])
    expect(sessionBandsForDay(sessions, '2026-12-10')).toMatchObject([{ startMinutes: 990, endMinutes: 1050, joined: false }])
    expect(sessionBandsForDay(sessions, '2026-12-11')).toEqual([])
    expect(sessionBandsForDay(null, '2026-12-08')).toEqual([])
  })
})

describe('sessionBandsBetween', () => {
  const sessions = normaliseSessions(plan)

  it('cuts to the window and drops what is outside it', () => {
    const from = Date.parse('2026-12-08T17:30:00Z')
    const to = Date.parse('2026-12-10T00:00:00Z')
    const bands = sessionBandsBetween(sessions, from, to)
    expect(bands.map(b => b.kind)).toEqual(['powerDown', 'powerUp'])
    expect(bands[0].startMs).toBe(from)
    expect(bands[0].session).toBe(sessions[0])
  })
})

describe('placePills', () => {
  it('keeps pills inside the chart and leaves out one that would cover another', () => {
    const pills = [
      { left: 10, right: 20, width: 60 },
      { left: 30, right: 40, width: 60 },
      { left: 280, right: 300, width: 60 }
    ]
    expect(placePills(pills, 0, 300)).toEqual([30, null, 270])
  })

  it('slides a pill right while it still reaches back over its own band', () => {
    const pills = [
      { left: 90, right: 110, width: 60 }, // 70 to 130
      { left: 140, right: 160, width: 60 } // would start at 120, so it starts at 134, short of its middle at 150
    ]
    expect(placePills(pills, 0, 300)).toEqual([100, 164])
  })

  it('does not slide a pill past the right of the chart', () => {
    const pills = [
      { left: 90, right: 110, width: 60 },
      { left: 140, right: 160, width: 60 }
    ]
    expect(placePills(pills, 0, 180)).toEqual([100, null])
  })
})
