import { describe, expect, it } from 'vitest'
import { pricingEventIsForDay, reconnectDetector } from './liveRefresh.js'

describe('pricingEventIsForDay', () => {
  it('is for the day shown only when the dates match', () => {
    expect(pricingEventIsForDay({ date: '2026-12-02' }, '2026-12-02')).toBe(true)
    expect(pricingEventIsForDay({ date: '2026-12-03' }, '2026-12-02')).toBe(false)
  })

  it('reloads when the event carries no readable date', () => {
    expect(pricingEventIsForDay({}, '2026-12-02')).toBe(true)
    expect(pricingEventIsForDay(null, '2026-12-02')).toBe(true)
    expect(pricingEventIsForDay({ date: 5 }, '2026-12-02')).toBe(true)
  })
})

describe('reconnectDetector', () => {
  it('does not count the first connection', () => {
    const seen = reconnectDetector()
    expect(seen(false)).toBe(false)
    expect(seen(true)).toBe(false)
  })

  it('says so once when a lost connection comes back', () => {
    const seen = reconnectDetector()
    seen(true)
    expect(seen(false)).toBe(false)
    expect(seen(true)).toBe(true)
    expect(seen(true)).toBe(false)
  })

  it('says so again after each later loss', () => {
    const seen = reconnectDetector()
    seen(true)
    seen(false)
    expect(seen(true)).toBe(true)
    seen(false)
    expect(seen(true)).toBe(true)
  })
})
