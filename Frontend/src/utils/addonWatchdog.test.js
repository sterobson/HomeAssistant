import { describe, expect, it } from 'vitest'
import { readWatchdog, watchdogHint, watchdogLabel } from './addonWatchdog.js'

describe('watchdogLabel', () => {
  it('says on or off when the app reported it', () => {
    expect(watchdogLabel(true)).toBe('On')
    expect(watchdogLabel(false)).toBe('Off')
  })

  it('says nothing when an older app reported nothing', () => {
    expect(watchdogLabel(null)).toBeNull()
    expect(watchdogLabel(undefined)).toBeNull()
  })
})

describe('watchdogHint', () => {
  it('appears only when the watchdog is off', () => {
    expect(watchdogHint(false)).toContain("won't restart the app")
    expect(watchdogHint(true)).toBeNull()
    expect(watchdogHint(null)).toBeNull()
    expect(watchdogHint(undefined)).toBeNull()
  })
})

describe('readWatchdog', () => {
  it('keeps only a real boolean', () => {
    expect(readWatchdog({ watchdog: true })).toBe(true)
    expect(readWatchdog({ watchdog: false })).toBe(false)
    expect(readWatchdog({ version: '1' })).toBeNull()
    expect(readWatchdog({ watchdog: 'true' })).toBeNull()
    expect(readWatchdog(null)).toBeNull()
  })
})
