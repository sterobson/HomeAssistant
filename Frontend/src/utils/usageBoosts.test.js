import { describe, expect, it } from 'vitest'
import {
  boostBandsForDay,
  boostEnergyText,
  boostNoticeText,
  boostStatus,
  boostToForm,
  currentBoosts,
  defaultBoostForm,
  describeBoostWindow,
  formToBoost,
  hasBoosts,
  instantToWallFields,
  KEEP_ENDED_MS,
  MAX_BOOST_KWH,
  normaliseUsageBoosts,
  remainingKwh,
  usageBoostsForSave,
  validateBoost,
  wallTimeToInstant
} from './usageBoosts.js'
import { BOOST_WORD, BOOST_WORD_PLURAL } from './boostWord.js'

// Wed 2 Dec 2026, 12:10 GMT
const NOW = new Date('2026-12-02T12:10:00Z')
const at = iso => new Date(iso)
const boost = (start, end, kwh = 4, id = `${start}-${end}`) => ({ id, kwh, start: at(start), end: at(end) })

describe('the word for a boost', () => {
  it('is one word in one place', () => {
    expect(BOOST_WORD).toBe('boost')
    expect(BOOST_WORD_PLURAL).toBe('boosts')
  })
})

describe('normaliseUsageBoosts', () => {
  it('reads the boosts, parses the times, and sorts by start', () => {
    const list = normaliseUsageBoosts([
      { id: 'b', kwh: '1.5', start: '2026-12-03T07:00:00.0000000Z', end: '2026-12-03T07:30:00.0000000Z' },
      { id: 'a', kwh: 4, start: '2026-12-02T16:00:00.0000000Z', end: '2026-12-02T18:00:00.0000000Z' }
    ])
    expect(list.map(b => b.id)).toEqual(['a', 'b'])
    expect(list[0]).toMatchObject({ kwh: 4 })
    expect(list[0].start.toISOString()).toBe('2026-12-02T16:00:00.000Z')
    expect(list[1].kwh).toBe(1.5)
  })

  it('drops anything unreadable: no energy, bad times, an end that is not after the start', () => {
    const good = { id: 'ok', kwh: 1, start: '2026-12-02T16:00:00Z', end: '2026-12-02T17:00:00Z' }
    const list = normaliseUsageBoosts([
      good,
      null,
      'nonsense',
      { ...good, id: 'zero', kwh: 0 },
      { ...good, id: 'negative', kwh: -3 },
      { ...good, id: 'blank', kwh: '' },
      { ...good, id: 'time', start: 'not a time' },
      { ...good, id: 'backwards', start: '2026-12-02T18:00:00Z', end: '2026-12-02T17:00:00Z' },
      { ...good, id: 'empty', end: '2026-12-02T16:00:00Z' }
    ])
    expect(list.map(b => b.id)).toEqual(['ok'])
    expect(normaliseUsageBoosts(undefined)).toEqual([])
    expect(normaliseUsageBoosts({})).toEqual([])
  })

  it('gives one with no id an id of its own', () => {
    const [one] = normaliseUsageBoosts([{ kwh: 1, start: '2026-12-02T16:00:00Z', end: '2026-12-02T17:00:00Z' }])
    expect(typeof one.id).toBe('string')
    expect(one.id).not.toBe('')
  })
})

describe('boosts that have ended', () => {
  const list = [
    boost('2026-12-02T08:00:00Z', '2026-12-02T10:00:00Z', 3, 'over'),
    boost('2026-12-02T11:00:00Z', '2026-12-02T14:00:00Z', 6, 'underway'),
    boost('2026-12-02T16:00:00Z', '2026-12-02T18:00:00Z', 4, 'later')
  ]

  it('are not current', () => {
    expect(currentBoosts(list, NOW).map(b => b.id)).toEqual(['underway', 'later'])
    expect(hasBoosts(list, NOW)).toBe(true)
    expect(hasBoosts([list[0]], NOW)).toBe(false)
    expect(currentBoosts(null, NOW)).toEqual([])
  })

  it('end exactly at their end time', () => {
    const b = boost('2026-12-02T11:00:00Z', '2026-12-02T12:10:00Z')
    expect(currentBoosts([b], NOW)).toEqual([])
    expect(currentBoosts([b], new Date(NOW.getTime() - 1))).toHaveLength(1)
  })

  it('are kept for an hour when saving, then dropped, and the save has the API shape', () => {
    const saved = usageBoostsForSave([
      boost('2026-12-02T06:00:00Z', '2026-12-02T08:00:00Z', 3, 'long ago'),
      boost('2026-12-02T10:30:00Z', '2026-12-02T11:30:00Z', 2, 'recent'),
      boost('2026-12-02T16:00:00Z', '2026-12-02T18:00:00Z', 4.256, 'later')
    ], NOW)
    expect(saved.map(b => b.id)).toEqual(['recent', 'later'])
    expect(saved[1]).toEqual({ id: 'later', kwh: 4.26, start: '2026-12-02T16:00:00.000Z', end: '2026-12-02T18:00:00.000Z' })
    // A boost that ended exactly an hour ago is dropped
    const edge = boost('2026-12-02T10:00:00Z', new Date(NOW.getTime() - KEEP_ENDED_MS).toISOString(), 1, 'edge')
    expect(usageBoostsForSave([edge], NOW)).toEqual([])
    expect(usageBoostsForSave(null, NOW)).toEqual([])
  })
})

describe('what is left of a boost', () => {
  const b = boost('2026-12-02T16:00:00Z', '2026-12-02T18:00:00Z', 4)

  it('is all of it before it starts, the remaining share while it runs, and none after', () => {
    expect(remainingKwh(b, NOW)).toBe(4)
    expect(remainingKwh(b, new Date('2026-12-02T17:00:00Z'))).toBeCloseTo(2, 9)
    expect(remainingKwh(b, new Date('2026-12-02T17:10:00Z'))).toBeCloseTo(4 * 50 / 120, 9)
    expect(remainingKwh(b, new Date('2026-12-02T18:00:00Z'))).toBe(0)
    expect(remainingKwh(b, new Date('2026-12-02T19:00:00Z'))).toBe(0)
  })

  it('is upcoming, under way or ended', () => {
    expect(boostStatus(b, NOW)).toBe('upcoming')
    expect(boostStatus(b, new Date('2026-12-02T16:00:00Z'))).toBe('underway')
    expect(boostStatus(b, new Date('2026-12-02T18:00:00Z'))).toBe('ended')
  })
})

describe('validateBoost', () => {
  const ok = { kwh: 4, start: at('2026-12-02T16:00:00Z'), end: at('2026-12-02T18:00:00Z') }
  const needEnergy = "Enter how many kWh you'll use."

  it('accepts a sensible boost', () => {
    expect(validateBoost(ok, NOW)).toBe('')
  })

  it('wants some energy, not too much', () => {
    expect(validateBoost({ ...ok, kwh: null }, NOW)).toBe(needEnergy)
    expect(validateBoost({ ...ok, kwh: 0 }, NOW)).toBe(needEnergy)
    expect(validateBoost({ ...ok, kwh: -1 }, NOW)).toBe(needEnergy)
    expect(validateBoost({ ...ok, kwh: MAX_BOOST_KWH + 1 }, NOW)).toMatch(/at most/)
  })

  it('wants a start and an end, in order, in the future, and not more than a day', () => {
    expect(validateBoost({ ...ok, start: null }, NOW)).toBe('Choose a start and an end.')
    expect(validateBoost({ ...ok, end: new Date('nope') }, NOW)).toBe('Choose a start and an end.')
    expect(validateBoost({ ...ok, end: ok.start }, NOW)).toBe('The end must be after the start.')
    expect(validateBoost({ ...ok, start: at('2026-12-02T09:00:00Z'), end: at('2026-12-02T11:00:00Z') }, NOW)).toBe('The end must be in the future.')
    expect(validateBoost({ ...ok, end: at('2026-12-03T17:00:00Z') }, NOW)).toBe('A boost can last at most 24 hours.')
  })

  it('allows one already under way, and any day the prediction covers, but not beyond', () => {
    expect(validateBoost({ ...ok, start: at('2026-12-02T11:00:00Z'), end: at('2026-12-02T14:00:00Z') }, NOW)).toBe('')
    expect(validateBoost({ ...ok, start: at('2026-12-09T20:00:00Z'), end: at('2026-12-09T23:00:00Z') }, NOW)).toBe('')
    expect(validateBoost({ ...ok, start: at('2026-12-09T23:00:00Z'), end: at('2026-12-10T01:00:00Z') }, NOW)).toMatch(/can't be after/)
  })
})

describe("wall-clock times on the house's clock", () => {
  it('turns a date and a time in winter into the same instant in UTC', () => {
    expect(wallTimeToInstant('2026-12-02', '16:00').toISOString()).toBe('2026-12-02T16:00:00.000Z')
  })

  it('knows summer time: 16:00 in June is 15:00 UTC', () => {
    expect(wallTimeToInstant('2027-06-02', '16:00').toISOString()).toBe('2027-06-02T15:00:00.000Z')
  })

  it('is right either side of the clocks changing', () => {
    // 28 March 2027: 01:00 GMT becomes 02:00 BST
    expect(wallTimeToInstant('2027-03-28', '00:30').toISOString()).toBe('2027-03-28T00:30:00.000Z')
    expect(wallTimeToInstant('2027-03-28', '03:00').toISOString()).toBe('2027-03-28T02:00:00.000Z')
    // 31 October 2027: 02:00 BST becomes 01:00 GMT
    expect(wallTimeToInstant('2027-10-31', '00:30').toISOString()).toBe('2027-10-30T23:30:00.000Z')
    expect(wallTimeToInstant('2027-10-31', '03:00').toISOString()).toBe('2027-10-31T03:00:00.000Z')
  })

  it('is null for what is not a date and a time', () => {
    expect(wallTimeToInstant('', '16:00')).toBeNull()
    expect(wallTimeToInstant('2026-12-02', '')).toBeNull()
    expect(wallTimeToInstant('2026-12-02', '25:00')).toBeNull()
    expect(wallTimeToInstant('02/12/2026', '16:00')).toBeNull()
    expect(wallTimeToInstant(null, null)).toBeNull()
  })

  it('goes both ways', () => {
    expect(instantToWallFields(at('2027-06-02T15:30:00Z'))).toEqual({ date: '2027-06-02', time: '16:30' })
    expect(instantToWallFields(at('2026-12-02T23:59:00Z'))).toEqual({ date: '2026-12-02', time: '23:59' })
    expect(instantToWallFields(at('2027-06-02T23:30:00Z'))).toEqual({ date: '2027-06-03', time: '00:30' })
  })
})

describe('the form', () => {
  it('starts at the next whole hour today, for an hour', () => {
    const form = defaultBoostForm(NOW)
    expect(form).toMatchObject({ startDate: '2026-12-02', startTime: '13:00', endDate: '2026-12-02', endTime: '14:00', kwh: '2' })
  })

  it('starts at the next hour even when it is exactly on one, and rolls into tomorrow late at night', () => {
    expect(defaultBoostForm(new Date('2026-12-02T13:00:00Z'))).toMatchObject({ startTime: '14:00', endTime: '15:00' })
    expect(defaultBoostForm(new Date('2026-12-02T23:30:00Z'))).toMatchObject({ startDate: '2026-12-03', startTime: '00:00', endDate: '2026-12-03', endTime: '01:00' })
  })

  it("gives the next whole hour on the house's clock in summer time too", () => {
    expect(defaultBoostForm(new Date('2027-06-02T12:10:00Z'))).toMatchObject({ startDate: '2027-06-02', startTime: '14:00' })
  })

  it('turns a boost into a form and back', () => {
    const b = boost('2027-06-02T15:00:00Z', '2027-06-02T17:30:00Z', 2.5, 'x')
    const form = boostToForm(b)
    expect(form).toEqual({ id: 'x', kwh: '2.5', startDate: '2027-06-02', startTime: '16:00', endDate: '2027-06-02', endTime: '18:30' })
    const back = formToBoost(form)
    expect(back.id).toBe('x')
    expect(back.kwh).toBe(2.5)
    expect(back.start.toISOString()).toBe('2027-06-02T15:00:00.000Z')
    expect(back.end.toISOString()).toBe('2027-06-02T17:30:00.000Z')
  })

  it('reads an unfinished form as nulls, which validateBoost refuses', () => {
    const back = formToBoost({ id: '', kwh: '', startDate: '2026-12-02', startTime: '', endDate: '2026-12-02', endTime: '18:00' })
    expect(back).toEqual({ id: '', kwh: null, start: null, end: wallTimeToInstant('2026-12-02', '18:00') })
    expect(validateBoost(back, NOW)).not.toBe('')
  })
})

describe('describing a boost', () => {
  it('says today, tomorrow, or the date', () => {
    expect(describeBoostWindow(boost('2026-12-02T16:00:00Z', '2026-12-02T18:00:00Z'), t => t, NOW)).toBe('Today 16:00–18:00')
    expect(describeBoostWindow(boost('2026-12-03T07:00:00Z', '2026-12-03T07:30:00Z'), t => t, NOW)).toBe('Tomorrow 07:00–07:30')
    expect(describeBoostWindow(boost('2026-12-05T18:00:00Z', '2026-12-05T20:00:00Z'), t => t, NOW)).toBe('Sat 5 Dec 18:00–20:00')
  })

  it("says both days across midnight, and uses the user's time format", () => {
    expect(describeBoostWindow(boost('2026-12-02T23:00:00Z', '2026-12-03T01:00:00Z'), t => t, NOW)).toBe('Today 23:00 to tomorrow 01:00')
    expect(describeBoostWindow(boost('2026-12-02T16:00:00Z', '2026-12-02T18:00:00Z'), t => `[${t}]`, NOW)).toBe('Today [16:00]–[18:00]')
  })

  it("gives the house's own day in summer time", () => {
    // 23:30 UTC on 2 June is 00:30 BST on the 3rd
    const now = new Date('2027-06-02T12:00:00Z')
    expect(describeBoostWindow(boost('2027-06-02T23:30:00Z', '2027-06-03T00:30:00Z'), t => t, now)).toBe('Tomorrow 00:30–01:30')
  })

  it('says the energy to a tenth', () => {
    expect(boostEnergyText({ kwh: 4 })).toBe('4 kWh')
    expect(boostEnergyText({ kwh: 2.54 })).toBe('2.5 kWh')
  })

  it('writes the notice, marking one under way', () => {
    expect(boostNoticeText(boost('2026-12-02T16:00:00Z', '2026-12-02T18:00:00Z'), t => t, NOW)).toBe('Usage boost: 4 kWh, today 16:00–18:00')
    expect(boostNoticeText(boost('2026-12-02T11:00:00Z', '2026-12-02T14:00:00Z', 6), t => t, NOW)).toBe('Usage boost: 6 kWh, today 11:00–14:00 (under way)')
    expect(boostNoticeText(boost('2026-12-05T18:00:00Z', '2026-12-05T20:00:00Z'), t => t, NOW)).toBe('Usage boost: 4 kWh, Sat 5 Dec 18:00–20:00')
  })
})

describe("boosts on a day's chart", () => {
  it('are minutes of the day', () => {
    const bands = boostBandsForDay([boost('2026-12-02T16:00:00Z', '2026-12-02T18:30:00Z', 4, 'a')], '2026-12-02')
    expect(bands).toHaveLength(1)
    expect(bands[0]).toMatchObject({ id: 'a', kwh: 4, startMinutes: 960, endMinutes: 1110 })
  })

  it('are cut at midnight, and appear on both days', () => {
    const b = boost('2026-12-02T23:00:00Z', '2026-12-03T01:00:00Z', 2, 'night')
    expect(boostBandsForDay([b], '2026-12-02')[0]).toMatchObject({ startMinutes: 1380, endMinutes: 1440 })
    expect(boostBandsForDay([b], '2026-12-03')[0]).toMatchObject({ startMinutes: 0, endMinutes: 60 })
    expect(boostBandsForDay([b], '2026-12-04')).toEqual([])
  })

  it("are on the house's wall clock in summer", () => {
    expect(boostBandsForDay([boost('2027-06-02T15:00:00Z', '2027-06-02T17:00:00Z')], '2027-06-02')[0]).toMatchObject({ startMinutes: 960, endMinutes: 1080 })
  })

  it('are none for no boosts or no day', () => {
    expect(boostBandsForDay([], '2026-12-02')).toEqual([])
    expect(boostBandsForDay(null, '2026-12-02')).toEqual([])
    expect(boostBandsForDay([boost('2026-12-02T16:00:00Z', '2026-12-02T18:00:00Z')], '')).toEqual([])
  })
})
