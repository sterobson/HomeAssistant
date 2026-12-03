import { describe, expect, it } from 'vitest'
import { assumedPricingNote, assumedSourceDays, cheapWindows, hasUsablePrices, priceBandsForDays, pricingForDay, publishedKey, shortDateLabel } from './assumedPricing.js'

// Intelligent Octopus Go as the app stores a day: 7.6p to 05:30, 35.6p to 23:30, 7.6p after
const IOG = [
  { timeMinutes: 0, importPrice: 7.6, exportPrice: 12 },
  { timeMinutes: 330, importPrice: 35.6, exportPrice: 12 },
  { timeMinutes: 1410, importPrice: 7.6, exportPrice: 12 }
]

// The same day with a smart-charge dispatch laid over it (10:30 to 11:00 at 7.6p): what the app stores for today while one is on
const IOG_WITH_DISPATCH = [
  IOG[0],
  IOG[1],
  { timeMinutes: 630, importPrice: 7.6, exportPrice: 12 },
  { timeMinutes: 660, importPrice: 35.6, exportPrice: 12 },
  IOG[2]
]

// A stand-in for GET battery-pricing: only the days it is given have prices, the rest answer an empty list (as the API does)
const apiWith = days => async key => ({ date: key, points: days[key] ?? [] })

describe('assumedSourceDays', () => {
  it('offers tomorrow, then today, for a day after tomorrow', () => {
    expect(assumedSourceDays('2026-12-06', '2026-12-02')).toEqual(['2026-12-03', '2026-12-02'])
  })

  it('offers only today for tomorrow, and nothing for today or a past day', () => {
    expect(assumedSourceDays('2026-12-03', '2026-12-02')).toEqual(['2026-12-02'])
    expect(assumedSourceDays('2026-12-02', '2026-12-02')).toEqual([])
    expect(assumedSourceDays('2026-12-01', '2026-12-02')).toEqual([])
  })
})

describe('pricingForDay', () => {
  it('uses a day own prices when the app has them, and does not call it an assumption', async () => {
    const result = await pricingForDay('2026-12-03', '2026-12-02', apiWith({ '2026-12-03': IOG, '2026-12-02': [] }))
    expect(result).toEqual({ points: IOG, assumedFrom: null })
  })

  // This is the owner's report: day 3 onwards got [] from the API and so drew no prices at all.
  it('repeats tomorrow for a day the app has no prices for, and says which day it repeats', async () => {
    const result = await pricingForDay('2026-12-06', '2026-12-02', apiWith({ '2026-12-03': IOG, '2026-12-02': [] }))
    expect(result.assumedFrom).toBe('2026-12-03')
    expect(result.points).toEqual(IOG)
  })

  it('repeats today when tomorrow is not published yet', async () => {
    const result = await pricingForDay('2026-12-09', '2026-12-02', apiWith({ '2026-12-02': IOG }))
    expect(result.assumedFrom).toBe('2026-12-02')
  })

  it('is null when no day has prices, and never invents them for a past day', async () => {
    expect(await pricingForDay('2026-12-06', '2026-12-02', apiWith({}))).toBeNull()
    expect(await pricingForDay('2026-12-01', '2026-12-02', apiWith({ '2026-12-02': IOG }))).toBeNull()
  })

  it('treats a failed request like a day with none', async () => {
    const fetchDay = async key => (key === '2026-12-06' ? null : { points: IOG })
    expect((await pricingForDay('2026-12-06', '2026-12-02', fetchDay)).assumedFrom).toBe('2026-12-03')
  })
})

// A dispatch is a one-off, so what a later day repeats is the published rates (the app stores them next to today's own prices
// while it has an override on today), never today's prices with the dispatch in them.
describe('a live override is not repeated', () => {
  it('names the published copy of a day by a suffix on its date', () => {
    expect(publishedKey('2026-12-02')).toBe('2026-12-02-published')
  })

  it('repeats the published rates, not today with its dispatch, while tomorrow is not published', async () => {
    const api = apiWith({ '2026-12-02': IOG_WITH_DISPATCH, [publishedKey('2026-12-02')]: IOG })
    const result = await pricingForDay('2026-12-06', '2026-12-02', api)
    expect(result).toEqual({ points: IOG, assumedFrom: '2026-12-02' })
  })

  it('still uses a day own prices, dispatch and all, for the day itself', async () => {
    const api = apiWith({ '2026-12-02': IOG_WITH_DISPATCH, [publishedKey('2026-12-02')]: IOG })
    expect(await pricingForDay('2026-12-02', '2026-12-02', api)).toEqual({ points: IOG_WITH_DISPATCH, assumedFrom: null })
  })

  it('falls back to the day when there is no published copy (an older app, or no override)', async () => {
    const result = await pricingForDay('2026-12-06', '2026-12-02', apiWith({ '2026-12-02': IOG }))
    expect(result).toEqual({ points: IOG, assumedFrom: '2026-12-02' })
  })

  it('draws the overview bands for later days from the published rates: no 10:30 band', () => {
    const day = (key, startIso, endIso) => ({ key, startMs: Date.parse(startIso), endMs: Date.parse(endIso) })
    const days = [
      day('2026-12-02', '2026-12-02T00:00:00Z', '2026-12-03T00:00:00Z'),
      day('2026-12-05', '2026-12-05T00:00:00Z', '2026-12-06T00:00:00Z')
    ]
    const range = { startMs: Date.parse('2026-12-02T00:00:00Z'), endMs: Date.parse('2026-12-06T00:00:00Z') }
    const known = { '2026-12-02': IOG_WITH_DISPATCH }

    // What the page used to draw: the dispatch repeated on the 5th
    const before = priceBandsForDays(days, known, range)
    expect(before.filter(b => b.dayKey === '2026-12-05')).toHaveLength(3)

    const bands = priceBandsForDays(days, known, range, undefined, { '2026-12-02': IOG })
    // today keeps its dispatch band, the 5th has only the two overnight stretches
    expect(bands.filter(b => b.dayKey === '2026-12-02')).toHaveLength(3)
    const fifth = bands.filter(b => b.dayKey === '2026-12-05')
    expect(fifth.map(b => [b.startMs, b.endMs])).toEqual([
      [Date.parse('2026-12-05T00:00:00Z'), Date.parse('2026-12-05T05:30:00Z')],
      [Date.parse('2026-12-05T23:30:00Z'), Date.parse('2026-12-06T00:00:00Z')]
    ])
    expect(fifth.every(b => b.assumed && b.sourceKey === '2026-12-02')).toBe(true)
  })
})

describe('cheapWindows', () => {
  it('finds the overnight window of Intelligent Octopus Go, joined across the day edge', () => {
    expect(cheapWindows(IOG)).toEqual([{ fromMinute: 0, toMinute: 330 }, { fromMinute: 1410, toMinute: 1440 }])
  })

  it('finds nothing in a flat tariff, or without prices', () => {
    expect(cheapWindows([{ timeMinutes: 0, importPrice: 24, exportPrice: 12 }, { timeMinutes: 600, importPrice: 24.5, exportPrice: 12 }])).toEqual([])
    expect(cheapWindows([])).toEqual([])
    expect(cheapWindows(null)).toEqual([])
  })

  it('finds a mid-day cheap stretch, and a window with several price steps', () => {
    const cosy = [
      { timeMinutes: 0, importPrice: 30, exportPrice: 12 },
      { timeMinutes: 240, importPrice: 13, exportPrice: 12 },
      { timeMinutes: 420, importPrice: 30, exportPrice: 12 },
      { timeMinutes: 960, importPrice: 40, exportPrice: 12 }
    ]
    expect(cheapWindows(cosy)).toEqual([{ fromMinute: 240, toMinute: 420 }])
  })
})

describe('priceBandsForDays', () => {
  const day = (key, startIso, endIso) => ({ key, startMs: Date.parse(startIso), endMs: Date.parse(endIso) })
  // Wed 2 Dec to Sun 6 Dec 2026 (GMT)
  const days = [
    day('2026-12-02', '2026-12-02T00:00:00Z', '2026-12-03T00:00:00Z'),
    day('2026-12-03', '2026-12-03T00:00:00Z', '2026-12-04T00:00:00Z'),
    day('2026-12-04', '2026-12-04T00:00:00Z', '2026-12-05T00:00:00Z'),
    day('2026-12-05', '2026-12-05T00:00:00Z', '2026-12-06T00:00:00Z')
  ]
  const range = { startMs: Date.parse('2026-12-02T12:10:00Z'), endMs: Date.parse('2026-12-06T00:00:00Z') }

  it('draws the cheap window on every day, the published days as they are and later days as assumed repeats', () => {
    const bands = priceBandsForDays(days, { '2026-12-02': IOG, '2026-12-03': IOG }, range)

    // Today: the morning is past, so only 23:30 on is left of it
    expect(bands.filter(b => b.dayKey === '2026-12-02')).toEqual([
      { startMs: Date.parse('2026-12-02T23:30:00Z'), endMs: Date.parse('2026-12-03T00:00:00Z'), dayKey: '2026-12-02', assumed: false, sourceKey: '2026-12-02' }
    ])
    expect(bands.filter(b => b.dayKey === '2026-12-03').map(b => b.assumed)).toEqual([false, false])
    // 4 and 5 December: both cheap stretches, repeated from the latest known day
    for (const key of ['2026-12-04', '2026-12-05']) {
      const own = bands.filter(b => b.dayKey === key)
      expect(own).toHaveLength(2)
      expect(own.every(b => b.assumed && b.sourceKey === '2026-12-03')).toBe(true)
    }
    const fourth = bands.filter(b => b.dayKey === '2026-12-04')
    expect([fourth[0].startMs, fourth[0].endMs]).toEqual([Date.parse('2026-12-04T00:00:00Z'), Date.parse('2026-12-04T05:30:00Z')])
    expect([fourth[1].startMs, fourth[1].endMs]).toEqual([Date.parse('2026-12-04T23:30:00Z'), Date.parse('2026-12-05T00:00:00Z')])
  })

  it('repeats today when only today is known', () => {
    const bands = priceBandsForDays(days, { '2026-12-02': IOG }, range)
    expect(bands.filter(b => b.dayKey === '2026-12-05' && b.assumed && b.sourceKey === '2026-12-02')).toHaveLength(2)
    expect(bands.filter(b => b.dayKey === '2026-12-03' && b.assumed)).toHaveLength(2)
  })

  it('keeps the window at local time across a clock change: 05:30 BST is 04:30 UTC', () => {
    // 3 April 2027 is British Summer Time (the clocks went forward on 28 March)
    const summer = [{ key: '2027-04-03', startMs: Date.parse('2027-04-02T23:00:00Z'), endMs: Date.parse('2027-04-03T23:00:00Z') }]
    const bands = priceBandsForDays(summer, { '2027-03-26': IOG, '2027-03-27': IOG }, { startMs: 0, endMs: Date.parse('2027-04-04T00:00:00Z') })
    expect(bands.map(b => [b.startMs, b.endMs])).toEqual([
      [Date.parse('2027-04-02T23:00:00Z'), Date.parse('2027-04-03T04:30:00Z')],
      [Date.parse('2027-04-03T22:30:00Z'), Date.parse('2027-04-03T23:00:00Z')]
    ])
  })

  it('has no bands without prices', () => {
    expect(priceBandsForDays(days, {}, range)).toEqual([])
    expect(priceBandsForDays(days, { '2026-12-02': [] }, range)).toEqual([])
  })
})

describe('the notes', () => {
  it('names the days in sentence case', () => {
    expect(shortDateLabel('2026-12-03')).toBe('Thu 3 Dec')
    expect(assumedPricingNote('2026-12-06', '2026-12-03')).toBe(
      'Rates for Sun 6 Dec are not published yet. The prices shown are the daily pattern of Thu 3 Dec, repeated: an assumption, not a published rate.'
    )
  })

  it('has no note for a day with its own prices', () => {
    expect(assumedPricingNote('2026-12-03', null)).toBe('')
  })
})

// 2026-12-02: a failed export fetch had the app store 0p export for the day. Such a day is not prices to draw.
describe('a day whose export (or import) is zero throughout', () => {
  const ZERO_EXPORT = IOG.map(point => ({ ...point, exportPrice: 0 }))
  const ZERO_IMPORT = IOG.map(point => ({ ...point, importPrice: 0 }))

  it('is not usable, but a lone zero slot, a negative price and a normal day are', () => {
    expect(hasUsablePrices(ZERO_EXPORT)).toBe(false)
    expect(hasUsablePrices(ZERO_IMPORT)).toBe(false)
    expect(hasUsablePrices([])).toBe(false)
    expect(hasUsablePrices(undefined)).toBe(false)
    expect(hasUsablePrices(IOG)).toBe(true)
    expect(hasUsablePrices([IOG[0], { ...IOG[1], exportPrice: 0 }, IOG[2]])).toBe(true)
    expect(hasUsablePrices(IOG.map(point => ({ ...point, exportPrice: -3 })))).toBe(true)
  })

  it('shows no prices for today, rather than 0p export', async () => {
    expect(await pricingForDay('2026-12-02', '2026-12-02', apiWith({ '2026-12-02': ZERO_EXPORT }))).toBeNull()
  })

  it('shows a later day as a repeat of the last good day, marked as assumed, not as its own 0p', async () => {
    const found = await pricingForDay('2026-12-04', '2026-12-02', apiWith({ '2026-12-02': IOG, '2026-12-03': ZERO_EXPORT, '2026-12-04': ZERO_EXPORT }))
    expect(found.assumedFrom).toBe('2026-12-02')
    expect(found.points).toEqual(IOG)
  })
})
