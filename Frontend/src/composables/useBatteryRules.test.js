import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest'

// 2026-12-04: the battery page re-saved the zone rules every time it loaded them (about 150 "Battery zone rules updated via SignalR" lines
// in the add-on log in an hour, each forcing a re-plan), because the watcher on the rules ran after loadFromApi had set `loading` back to
// false. The composable is a singleton that loads on import, so every test starts from a fresh module with a mocked API.

const SAVED = {
  rules: [
    {
      id: 'auto-1',
      action: 'auto',
      targetPercent: 20,
      startTime: { type: 'fixed-time', fixedTimeMinutes: 0 },
      endTime: { type: 'fixed-time', fixedTimeMinutes: 1440 }
    }
  ],
  defaultBehaviour: 'auto',
  defaultAutoMinPercent: 20
}

function stubBrowser() {
  const store = new Map()
  vi.stubGlobal('localStorage', {
    getItem: (key) => (store.has(key) ? store.get(key) : null),
    setItem: (key, value) => store.set(key, String(value)),
    removeItem: (key) => store.delete(key)
  })
}

async function load(getRules) {
  vi.resetModules()
  const setRules = vi.fn().mockResolvedValue({})
  vi.doMock('../utils/cookies.js', () => ({ getHouseId: () => 'HOUSE' }))
  vi.doMock('../services/batteryApi.js', () => ({ batteryApi: { getRules, setRules } }))
  const module = await import('./useBatteryRules.js')
  return { setRules, rules: module.useBatteryRules() }
}

/** Lets the load finish, the watchers run, and the 500 ms save debounce expire. */
async function settle() {
  await vi.advanceTimersByTimeAsync(0)
  await vi.advanceTimersByTimeAsync(1000)
}

describe('useBatteryRules', () => {
  beforeEach(() => {
    vi.useFakeTimers()
    stubBrowser()
  })

  afterEach(() => {
    vi.useRealTimers()
    vi.unstubAllGlobals()
    vi.doUnmock('../utils/cookies.js')
    vi.doUnmock('../services/batteryApi.js')
  })

  it('does not save the rules it has just loaded', async () => {
    const { setRules, rules } = await load(vi.fn().mockResolvedValue(structuredClone(SAVED)))

    await settle()

    expect(rules.rules.value).toHaveLength(1)
    expect(setRules).not.toHaveBeenCalled()
  })

  it('does not save when a failed load falls back to what is cached', async () => {
    const { setRules } = await load(vi.fn().mockRejectedValue(new Error('offline')))

    await settle()

    expect(setRules).not.toHaveBeenCalled()
  })

  it('still saves a change the owner makes after loading, once', async () => {
    const { setRules, rules } = await load(vi.fn().mockResolvedValue(structuredClone(SAVED)))
    await settle()

    rules.updateRule('auto-1', { targetPercent: 30 })
    await settle()

    expect(setRules).toHaveBeenCalledTimes(1)
    expect(setRules.mock.calls[0][0].rules[0].targetPercent).toBe(30)
    expect(setRules.mock.calls[0][0].defaultBehaviour).toBe('auto')
  })
})

describe('useBatteryRules: the never-below level', () => {
  beforeEach(() => {
    vi.useFakeTimers()
    stubBrowser()
  })

  afterEach(() => {
    vi.useRealTimers()
    vi.unstubAllGlobals()
    vi.doUnmock('../utils/cookies.js')
    vi.doUnmock('../services/batteryApi.js')
  })

  it('posts the default of 15% with the rules when none was ever chosen', async () => {
    const { setRules, rules } = await load(vi.fn().mockResolvedValue(structuredClone(SAVED)))
    await settle()

    rules.updateRule('auto-1', { ...SAVED.rules[0], targetPercent: 30 })
    await settle()

    expect(setRules.mock.calls[0][0].defaultAutoNeverBelowPercent).toBe(15)
  })

  it('keeps a zone\'s own level through the resolved zones and a save', async () => {
    const saved = structuredClone(SAVED)
    saved.rules[0].neverBelowPercent = 8
    saved.defaultAutoNeverBelowPercent = 12
    const { setRules, rules } = await load(vi.fn().mockResolvedValue(saved))
    await settle()

    const zones = rules.getResolvedZones({ value: [] }).value
    expect(zones[0].neverBelowPercent).toBe(8)

    rules.updateRule('auto-1', { ...saved.rules[0], targetPercent: 25 })
    await settle()
    const posted = setRules.mock.calls[0][0]
    expect(posted.rules[0].neverBelowPercent).toBe(8)
    expect(posted.defaultAutoNeverBelowPercent).toBe(12)
  })

  it('saves a change to the level outside zones, once', async () => {
    const { setRules, rules } = await load(vi.fn().mockResolvedValue(structuredClone(SAVED)))
    await settle()

    rules.setOutsideZones({ behaviour: 'auto', autoMinPercent: 20, neverBelowPercent: 10 })
    await settle()

    expect(setRules).toHaveBeenCalledTimes(1)
    expect(setRules.mock.calls[0][0]).toMatchObject({ defaultBehaviour: 'auto', defaultAutoMinPercent: 20, defaultAutoNeverBelowPercent: 10 })
  })
})

describe('useBatteryRules: aim no higher than', () => {
  beforeEach(() => {
    vi.useFakeTimers()
    stubBrowser()
  })

  afterEach(() => {
    vi.useRealTimers()
    vi.unstubAllGlobals()
    vi.doUnmock('../utils/cookies.js')
    vi.doUnmock('../services/batteryApi.js')
  })

  const NEW_RULE = { action: 'auto', targetPercent: 20, startTime: { type: 'fixed-time', fixedTimeMinutes: 0 }, endTime: { type: 'fixed-time', fixedTimeMinutes: 1440 } }

  it('posts 100 for the default when none was ever chosen, and does not save on load', async () => {
    const { setRules, rules } = await load(vi.fn().mockResolvedValue(structuredClone(SAVED)))
    await settle()
    expect(setRules).not.toHaveBeenCalled()
    expect(rules.outsideZones.value.maxPercent).toBe(100)

    rules.updateRule('auto-1', { ...SAVED.rules[0], targetPercent: 30 })
    await settle()
    expect(setRules.mock.calls[0][0].defaultAutoMaxPercent).toBe(100)
  })

  it('keeps a zone\'s own level through the resolved zones and a save, and the default\'s', async () => {
    const saved = structuredClone(SAVED)
    saved.rules[0].maxPercent = 80
    saved.defaultAutoMaxPercent = 90
    const { setRules, rules } = await load(vi.fn().mockResolvedValue(saved))
    await settle()

    expect(rules.getResolvedZones({ value: [] }).value[0].maxPercent).toBe(80)
    expect(rules.outsideZones.value.maxPercent).toBe(90)

    rules.updateRule('auto-1', { ...saved.rules[0], targetPercent: 25 })
    await settle()
    const posted = setRules.mock.calls[0][0]
    expect(posted.rules[0].maxPercent).toBe(80)
    expect(posted.defaultAutoMaxPercent).toBe(90)
  })

  it('saves a change to the level outside zones, once', async () => {
    const { setRules, rules } = await load(vi.fn().mockResolvedValue(structuredClone(SAVED)))
    await settle()

    rules.setOutsideZones({ behaviour: 'auto', autoMinPercent: 20, neverBelowPercent: 15, maxPercent: 75 })
    await settle()

    expect(setRules).toHaveBeenCalledTimes(1)
    expect(setRules.mock.calls[0][0]).toMatchObject({ defaultBehaviour: 'auto', defaultAutoMinPercent: 20, defaultAutoNeverBelowPercent: 15, defaultAutoMaxPercent: 75 })
  })

  it('keeps the level when only the target changes, and pushes it up when the target passes it', async () => {
    const saved = structuredClone(SAVED)
    saved.defaultAutoMaxPercent = 60
    const { setRules, rules } = await load(vi.fn().mockResolvedValue(saved))
    await settle()

    rules.setOutsideZones({ behaviour: 'auto', autoMinPercent: 30, neverBelowPercent: 15 })
    await settle()
    expect(setRules.mock.calls[0][0].defaultAutoMaxPercent).toBe(60)

    rules.setOutsideZones({ behaviour: 'auto', autoMinPercent: 70, neverBelowPercent: 15 })
    await settle()
    expect(setRules.mock.calls[1][0].defaultAutoMaxPercent).toBe(70)
  })

  it('never saves a default a failed load only filled in', async () => {
    // Nothing cached and the load failed: the page shows the defaults, but none is something the owner chose, so a save leaves all of them out
    const { setRules, rules } = await load(vi.fn().mockRejectedValue(new Error('offline')))
    await settle()

    rules.addRule(NEW_RULE)
    await settle()

    expect(setRules).toHaveBeenCalledTimes(1)
    const posted = setRules.mock.calls[0][0]
    expect(posted).not.toHaveProperty('defaultAutoMaxPercent')
    expect(posted).not.toHaveProperty('defaultBehaviour')
  })

  it('reads a cache saved before the level existed as it was saved, and still leaves the level out of a save', async () => {
    localStorage.setItem('cache:HOUSE:rules:outside', JSON.stringify({ behaviour: 'selfUse', autoMinPercent: 35, neverBelowPercent: 10 }))
    const { setRules, rules } = await load(vi.fn().mockRejectedValue(new Error('offline')))
    await settle()
    expect(rules.outsideZones.value).toEqual({ behaviour: 'selfUse', autoMinPercent: 35, neverBelowPercent: 10, maxPercent: 100 })

    rules.addRule(NEW_RULE)
    await settle()

    const posted = setRules.mock.calls[0][0]
    expect(posted).toMatchObject({ defaultBehaviour: 'selfUse', defaultAutoMinPercent: 35, defaultAutoNeverBelowPercent: 10 })
    expect(posted).not.toHaveProperty('defaultAutoMaxPercent')
  })

  it('reads a cache that holds the level, and posts it', async () => {
    localStorage.setItem('cache:HOUSE:rules:outside', JSON.stringify({ behaviour: 'auto', autoMinPercent: 20, neverBelowPercent: 15, maxPercent: 85 }))
    const { setRules, rules } = await load(vi.fn().mockRejectedValue(new Error('offline')))
    await settle()
    expect(rules.outsideZones.value.maxPercent).toBe(85)

    rules.addRule(NEW_RULE)
    await settle()
    expect(setRules.mock.calls[0][0].defaultAutoMaxPercent).toBe(85)
  })

  it('does not post the 100% the list sends back with another edit while the level is not known', async () => {
    localStorage.setItem('cache:HOUSE:rules:outside', JSON.stringify({ behaviour: 'auto', autoMinPercent: 20, neverBelowPercent: 15 }))
    const { setRules, rules } = await load(vi.fn().mockRejectedValue(new Error('offline')))
    await settle()

    // the list always sends every field, the level it was showing (100) included
    rules.setOutsideZones({ behaviour: 'auto', autoMinPercent: 20, neverBelowPercent: 12, maxPercent: 100 })
    await settle()

    const posted = setRules.mock.calls[0][0]
    expect(posted.defaultAutoNeverBelowPercent).toBe(12)
    expect(posted).not.toHaveProperty('defaultAutoMaxPercent')
  })
})
