import { describe, expect, it } from 'vitest'
import {
  LEVEL,
  HEALTH_THRESHOLDS,
  absentSource,
  ageOf,
  energyHoursBehind,
  evaluateHealth,
  failedSource,
  formatAgo,
  formatReleaseVersion,
  inspectPrices,
  levelForAge,
  newestBatteryReading,
  okSource,
  summariseHealth,
  worstLevel
} from './health.js'

// 2026-12-02 12:00 UTC is 12:00 in London (GMT in winter).
const NOW = new Date('2026-12-02T12:00:00Z')
const minutesAgo = (minutes) => new Date(NOW.getTime() - minutes * 60 * 1000).toISOString()
const hoursAgo = (hours) => minutesAgo(hours * 60)

const goodPrices = okSource({ points: [{ importPrice: 7.6, exportPrice: 12 }, { importPrice: 35.6, exportPrice: 12 }] })

// A fully healthy house, with every field a current app reports.
function healthy(overrides = {}) {
  return {
    functionsVersion: okSource({ version: '2026.12.02.09.24-abc1234' }),
    latestRelease: okSource({ version: '20261202092400' }),
    running: okSource({ version: '20261202092400', reportedAt: minutesAgo(12), watchdog: true, boot: 'auto' }),
    batteryHistory: okSource({ points: [{ timestamp: minutesAgo(4) }], previousDayLastPoint: { timestamp: hoursAgo(14) } }),
    energyToday: okSource({ points: [{ hour: 9 }, { hour: 10 }, { hour: 11 }] }),
    roomStates: okSource({
      roomStates: [
        { roomId: 1, lastUpdated: minutesAgo(5), devices: [{ role: 'radiatorValve', name: 'Radiator', valveHealth: [] }] },
        { roomId: 2, lastUpdated: minutesAgo(40), devices: [] }
      ],
      boiler: { appControlsBoiler: true, believedOn: true, since: minutesAgo(30), relayAvailable: true },
      batteries: [{ entityId: 'sensor.a', name: 'A', percent: 80 }]
    }),
    schedules: okSource({ rooms: [{ id: 1, name: 'bedroom 1', displayName: 'Ellie' }, { id: 2, name: 'den' }] }),
    plan: okSource({ generatedAt: minutesAgo(6), inverter: null }),
    pricingToday: goodPrices,
    pricingTomorrow: goodPrices,
    axle: okSource({ tokenSource: 'website', lastPollAt: minutesAgo(3), lastPollOk: true, pushKeySource: 'web' }),
    vppEvents: okSource({ events: [] }),
    ...overrides
  }
}

const rowOf = (snapshot, id, now = NOW) => evaluateHealth(snapshot, now).find(item => item.id === id)

describe('the helpers', () => {
  it('words an age', () => {
    expect(formatAgo(10 * 1000)).toBe('just now')
    expect(formatAgo(12 * 60 * 1000)).toBe('12 min ago')
    expect(formatAgo(3 * 3600 * 1000)).toBe('3 h ago')
    expect(formatAgo(72 * 3600 * 1000)).toBe('3 days ago')
    expect(formatAgo(null)).toBe('at an unknown time')
  })

  it('judges an age against thresholds, and a clock a little ahead is fine', () => {
    const rule = { warn: 20, bad: 30 }
    expect(levelForAge(10, rule)).toBe(LEVEL.OK)
    expect(levelForAge(25, rule)).toBe(LEVEL.WARN)
    expect(levelForAge(31, rule)).toBe(LEVEL.BAD)
    expect(levelForAge(-5, rule)).toBe(LEVEL.OK)
    expect(levelForAge(null, rule)).toBe(LEVEL.UNKNOWN)
  })

  it('reads the app\'s version stamps in house time', () => {
    expect(formatReleaseVersion('20261202092400')).toBe('2 Dec, 09:24')
    expect(formatReleaseVersion('20260702092400')).toBe('2 Jul, 10:24') // BST
    expect(formatReleaseVersion('dev')).toBe('dev')
    expect(formatReleaseVersion(null)).toBe('unknown')
  })

  it('gives the worst level, with grey only when nothing else is known', () => {
    expect(worstLevel([LEVEL.OK, LEVEL.WARN, LEVEL.UNKNOWN])).toBe(LEVEL.WARN)
    expect(worstLevel([LEVEL.OK, LEVEL.BAD, LEVEL.WARN])).toBe(LEVEL.BAD)
    expect(worstLevel([LEVEL.UNKNOWN, LEVEL.OK])).toBe(LEVEL.OK)
    expect(worstLevel([LEVEL.UNKNOWN])).toBe(LEVEL.UNKNOWN)
  })

  it('has an age for an instant, and none for rubbish', () => {
    expect(ageOf(minutesAgo(5), NOW)).toBe(5 * 60 * 1000)
    expect(ageOf('rubbish', NOW)).toBeNull()
    expect(ageOf(null, NOW)).toBeNull()
  })

  it('finds the newest battery reading, including the previous day\'s last point just after midnight', () => {
    const justAfterMidnight = okSource({ points: [], previousDayLastPoint: { timestamp: minutesAgo(8) } })
    expect(newestBatteryReading(justAfterMidnight).toISOString()).toBe(new Date(minutesAgo(8)).toISOString())
    expect(newestBatteryReading(okSource({ points: [] }))).toBeNull()
    expect(newestBatteryReading(failedSource())).toBeNull()
  })

  it('inspects prices for missing values and all-zero days', () => {
    expect(inspectPrices([]).missing).toBe(true)
    expect(inspectPrices(undefined).missing).toBe(true)
    expect(inspectPrices([{ importPrice: null, exportPrice: 12 }]).badCount).toBe(1)
    expect(inspectPrices([{ importPrice: NaN, exportPrice: 12 }]).badCount).toBe(1)
    expect(inspectPrices([{ importPrice: 0, exportPrice: 0 }, { importPrice: 0, exportPrice: 0 }]).zero).toEqual(['import', 'export'])
    // One free half hour is a real price, not a fault.
    expect(inspectPrices([{ importPrice: 0, exportPrice: 12 }, { importPrice: 7, exportPrice: 12 }]).zero).toEqual([])
  })
})

describe('a healthy house', () => {
  it('is green all the way down, with nothing grey', () => {
    const rows = evaluateHealth(healthy(), NOW)
    expect(rows.map(item => [item.id, item.level]).filter(([, level]) => level !== LEVEL.OK)).toEqual([])
    const summary = summariseHealth(rows)
    expect(summary).toMatchObject({ level: LEVEL.OK, text: 'Everything is working', needsAttention: false })
    expect(summary.counts.ok).toBe(rows.length)
  })

  it('gives every row a title, a group and a sentence', () => {
    for (const item of evaluateHealth(healthy(), NOW)) {
      expect(item.title).toBeTruthy()
      expect(item.group).toBeTruthy()
      expect(item.text).toMatch(/\.$/)
    }
  })

  it('uses sentence case in its titles (Home Assistant is a name)', () => {
    for (const item of evaluateHealth(healthy(), NOW)) {
      expect(item.title.replace('Home Assistant', 'Home assistant')).not.toMatch(/ [A-Z]/)
    }
  })
})

describe('the house app', () => {
  it('says the version, the last report and that it matches the latest release', () => {
    const app = rowOf(healthy(), 'app')
    expect(app.level).toBe(LEVEL.OK)
    expect(app.text).toContain('last reported 12 min ago')
    expect(app.text).toContain('Matches the latest release')
    expect(app.text).toContain('Watchdog on')
  })

  it('is amber when a newer release has been uploaded (the app kept running old code)', () => {
    const app = rowOf(healthy({ latestRelease: okSource({ version: '20261203100000' }) }), 'app')
    expect(app.level).toBe(LEVEL.WARN)
    expect(app.text).toContain('A newer release')
    expect(app.link).toEqual({ menu: 'system', label: 'Open system settings' })
  })

  it('does not mind the app being ahead of the last upload', () => {
    expect(rowOf(healthy({ latestRelease: okSource({ version: '20261201000000' }) }), 'app').level).toBe(LEVEL.OK)
  })

  it('is amber with the watchdog off, and says what that means', () => {
    const app = rowOf(healthy({ running: okSource({ version: '20261202092400', reportedAt: minutesAgo(12), watchdog: false }) }), 'app')
    expect(app.level).toBe(LEVEL.WARN)
    expect(app.text).toContain('will not restart the app')
  })

  it('is amber when the app says its files were replaced while it was running, and says to restart the add-on', () => {
    const app = rowOf(healthy({ running: okSource({ version: '20261202092400', reportedAt: minutesAgo(12), watchdog: true, filesReplaced: true, diskVersion: '20261203133914' }) }), 'app')
    expect(app.level).toBe(LEVEL.WARN)
    expect(app.text).toContain('files were replaced while it was running')
    expect(app.text).toContain('restarted in Home Assistant')
    expect(app.detail).toContain('Restart the add-on')
  })

  it('says nothing about replaced files when the app did not report it', () => {
    const app = rowOf(healthy({ running: okSource({ version: '20261202092400', reportedAt: minutesAgo(12), watchdog: true, filesReplaced: false }) }), 'app')
    expect(app.level).toBe(LEVEL.OK)
    expect(app.text).not.toContain('replaced')
  })

  it('goes amber then red as its six-hourly report goes missing', () => {
    const running = (hours) => okSource({ version: '20261202092400', reportedAt: hoursAgo(hours), watchdog: true })
    expect(rowOf(healthy({ running: running(5) }), 'app').level).toBe(LEVEL.OK)
    expect(rowOf(healthy({ running: running(8) }), 'app').level).toBe(LEVEL.WARN)
    expect(rowOf(healthy({ running: running(30) }), 'app').level).toBe(LEVEL.BAD)
  })

  it('treats an older app that sends no watchdog as not reported, never red, however old its report', () => {
    const app = rowOf(healthy({ running: okSource({ version: '20261202092400', reportedAt: hoursAgo(30) }) }), 'app')
    expect(app.level).toBe(LEVEL.OK)
    expect(app.text).toContain('Watchdog not reported')
  })

  it('is grey when it has never reported, or the site could not ask', () => {
    expect(rowOf(healthy({ running: okSource({}) }), 'app').level).toBe(LEVEL.UNKNOWN)
    expect(rowOf(healthy({ running: failedSource() }), 'app').level).toBe(LEVEL.UNKNOWN)
    expect(rowOf(healthy({ running: absentSource() }), 'app').level).toBe(LEVEL.UNKNOWN)
  })

  it('copes without the latest release', () => {
    const app = rowOf(healthy({ latestRelease: failedSource() }), 'app')
    expect(app.level).toBe(LEVEL.OK)
    expect(app.text).toContain('Latest release not known')
  })
})

describe('the Functions app', () => {
  it('is green with its version, and red when it does not answer', () => {
    expect(rowOf(healthy(), 'functions').text).toContain('2026.12.02.09.24-abc1234')
    expect(rowOf(healthy({ functionsVersion: failedSource() }), 'functions').level).toBe(LEVEL.BAD)
    expect(rowOf(healthy({ functionsVersion: undefined }), 'functions').level).toBe(LEVEL.UNKNOWN)
  })
})

describe('data freshness', () => {
  it('judges the battery history against its 10-minute cadence', () => {
    const history = (minutes) => okSource({ points: [{ timestamp: minutesAgo(minutes) }] })
    expect(rowOf(healthy({ batteryHistory: history(9) }), 'batteryHistory').level).toBe(LEVEL.OK)
    expect(rowOf(healthy({ batteryHistory: history(24) }), 'batteryHistory').level).toBe(LEVEL.WARN)
    expect(rowOf(healthy({ batteryHistory: history(45) }), 'batteryHistory').level).toBe(LEVEL.BAD)
    expect(rowOf(healthy({ batteryHistory: history(45) }), 'batteryHistory').text).toContain('45 min ago')
  })

  it('is red with no readings at all', () => {
    expect(rowOf(healthy({ batteryHistory: okSource({ points: [] }) }), 'batteryHistory').level).toBe(LEVEL.BAD)
  })

  it('does not mistake just-after-midnight for a dead app', () => {
    const justAfterMidnight = new Date('2026-12-02T00:05:00Z')
    const history = okSource({ points: [], previousDayLastPoint: { timestamp: '2026-12-01T23:58:00Z' } })
    expect(rowOf(healthy({ batteryHistory: history }), 'batteryHistory', justAfterMidnight).level).toBe(LEVEL.OK)
  })

  it('judges the energy history by the newest hour against the clock', () => {
    const hours = (...list) => okSource({ points: list.map(hour => ({ hour })) })
    expect(rowOf(healthy({ energyToday: hours(10) }), 'energyHistory').level).toBe(LEVEL.OK) // 12:00, newest 10: behind 2
    expect(rowOf(healthy({ energyToday: hours(9) }), 'energyHistory').level).toBe(LEVEL.WARN)
    expect(rowOf(healthy({ energyToday: hours(7) }), 'energyHistory').level).toBe(LEVEL.BAD)
  })

  it('falls back to yesterday\'s last hour early in the day, and is amber with nothing at all', () => {
    const early = new Date('2026-12-02T01:30:00Z')
    const snapshot = healthy({ energyToday: okSource({ points: [] }), energyYesterday: okSource({ points: [{ hour: 22 }, { hour: 23 }] }) })
    expect(energyHoursBehind(snapshot, early)).toBe(2)
    expect(rowOf(snapshot, 'energyHistory', early).level).toBe(LEVEL.OK)
    expect(rowOf(healthy({ energyToday: okSource({ points: [] }) }), 'energyHistory').level).toBe(LEVEL.WARN)
  })

  it('counts clock hours in house time, not UTC', () => {
    const summer = new Date('2026-07-02T11:00:00Z') // 12:00 BST
    expect(energyHoursBehind(healthy({ energyToday: okSource({ points: [{ hour: 10 }] }) }), summer)).toBe(2)
  })

  it('is only ever amber for quiet room states, because they upload on change', () => {
    const rooms = (minutes) => okSource({ roomStates: [{ roomId: 1, lastUpdated: minutesAgo(minutes) }], boiler: { appControlsBoiler: false }, batteries: [] })
    expect(rowOf(healthy({ roomStates: rooms(100) }), 'roomStates').level).toBe(LEVEL.OK)
    expect(rowOf(healthy({ roomStates: rooms(300) }), 'roomStates').level).toBe(LEVEL.WARN)
    expect(rowOf(healthy({ roomStates: rooms(60 * 24 * 5) }), 'roomStates').level).toBe(LEVEL.WARN)
  })

  it('judges the plan by when it was made, and is grey with none', () => {
    const plan = (minutes) => okSource({ generatedAt: minutesAgo(minutes), inverter: null })
    expect(rowOf(healthy({ plan: plan(10) }), 'plan').level).toBe(LEVEL.OK)
    expect(rowOf(healthy({ plan: plan(40) }), 'plan').level).toBe(LEVEL.WARN)
    expect(rowOf(healthy({ plan: plan(90) }), 'plan').level).toBe(LEVEL.BAD)
    expect(rowOf(healthy({ plan: absentSource() }), 'plan').level).toBe(LEVEL.UNKNOWN)
  })

  it('goes grey, not red, when it could not fetch a source', () => {
    for (const id of ['batteryHistory', 'energyHistory', 'roomStates', 'plan']) {
      const key = { batteryHistory: 'batteryHistory', energyHistory: 'energyToday', roomStates: 'roomStates', plan: 'plan' }[id]
      expect(rowOf(healthy({ [key]: failedSource() }), id).level).toBe(LEVEL.UNKNOWN)
    }
  })
})

describe('the inverter', () => {
  it('is green when the app looked and found no problem', () => {
    const inverter = rowOf(healthy(), 'inverter')
    expect(inverter.level).toBe(LEVEL.OK)
    expect(inverter.text).toBe('No inverter problem reported.')
  })

  it('is red when it is locked and ignoring commands, with what it was told and what it reads', () => {
    const inverter = rowOf(healthy({
      plan: okSource({
        generatedAt: minutesAgo(5),
        inverter: { lockState: 'Locked', locked: true, ignoringCommands: true, wanted: 'ForceCharging', reads: 'NormalTOU' }
      })
    }), 'inverter')
    expect(inverter.level).toBe(LEVEL.BAD)
    expect(inverter.text).toBe("The inverter is locked, so it is ignoring the battery's commands.")
    expect(inverter.detail).toContain('told to switch to charging but still reads self-use')
  })

  it('is red when it is merely not following commands', () => {
    const inverter = rowOf(healthy({ plan: okSource({ generatedAt: minutesAgo(5), inverter: { locked: false, ignoringCommands: true } }) }), 'inverter')
    expect(inverter.level).toBe(LEVEL.BAD)
  })

  it('is grey, not green, when the plan has no inverter field (an older app)', () => {
    const inverter = rowOf(healthy({ plan: okSource({ generatedAt: minutesAgo(5) }) }), 'inverter')
    expect(inverter.level).toBe(LEVEL.UNKNOWN)
  })

  it('is grey with no plan or a failed fetch', () => {
    expect(rowOf(healthy({ plan: absentSource() }), 'inverter').level).toBe(LEVEL.UNKNOWN)
    expect(rowOf(healthy({ plan: failedSource() }), 'inverter').level).toBe(LEVEL.UNKNOWN)
  })
})

describe('prices', () => {
  it('is green when both days have prices', () => {
    expect(rowOf(healthy(), 'prices').level).toBe(LEVEL.OK)
  })

  it('is red when today has none, or one has a missing value, or the day is all zero', () => {
    expect(rowOf(healthy({ pricingToday: okSource({ points: [] }) }), 'prices').level).toBe(LEVEL.BAD)
    expect(rowOf(healthy({ pricingToday: absentSource() }), 'prices').level).toBe(LEVEL.BAD)
    expect(rowOf(healthy({ pricingToday: okSource({ points: [{ importPrice: null, exportPrice: 12 }] }) }), 'prices').level).toBe(LEVEL.BAD)
    const zero = rowOf(healthy({ pricingToday: okSource({ points: [{ importPrice: 0, exportPrice: 0 }] }) }), 'prices')
    expect(zero.level).toBe(LEVEL.BAD)
    expect(zero.text).toContain('import and export price is 0 all day')
  })

  it('does not mind tomorrow\'s prices being missing before they are published', () => {
    const morning = rowOf(healthy({ pricingTomorrow: okSource({ points: [] }) }), 'prices')
    expect(morning.level).toBe(LEVEL.OK)
    expect(morning.text).toContain('not published yet')
  })

  it('is amber when tomorrow\'s prices are still missing in the evening', () => {
    const evening = new Date('2026-12-02T18:00:00Z')
    const row = rowOf(healthy({ pricingTomorrow: okSource({ points: [] }) }), 'prices', evening)
    expect(row.level).toBe(LEVEL.WARN)
    expect(row.text).toContain("Tomorrow's prices have not arrived")
  })

  it('is amber, not red, when tomorrow\'s are bad', () => {
    expect(rowOf(healthy({ pricingTomorrow: okSource({ points: [{ importPrice: 0, exportPrice: 0 }] }) }), 'prices').level).toBe(LEVEL.WARN)
  })

  it('stays red for today even when tomorrow is also amber', () => {
    const evening = new Date('2026-12-02T18:00:00Z')
    const row = rowOf(healthy({ pricingToday: okSource({ points: [] }), pricingTomorrow: okSource({ points: [] }) }), 'prices', evening)
    expect(row.level).toBe(LEVEL.BAD)
  })

  it('is grey when today\'s prices could not be fetched', () => {
    expect(rowOf(healthy({ pricingToday: failedSource() }), 'prices').level).toBe(LEVEL.UNKNOWN)
  })
})

describe('Axle', () => {
  it('shows the token, the last poll and the next event', () => {
    const events = okSource({ events: [{ start: '2026-12-03T17:00:00Z', end: '2026-12-03T18:00:00Z', direction: 'export', optedOut: false, cancelled: false }] })
    const axle = rowOf(healthy({ vppEvents: events }), 'axle')
    expect(axle.level).toBe(LEVEL.OK)
    expect(axle.text).toContain('Token set')
    expect(axle.text).toContain('Last polled 3 min ago')
    expect(axle.text).toContain('Next: VPP export event: Thu 3 Dec, 17:00–18:00')
  })

  it('says when no event is announced, and ignores cancelled and finished ones', () => {
    const events = okSource({
      events: [
        { start: '2026-12-01T17:00:00Z', end: '2026-12-01T18:00:00Z', direction: 'export' },
        { start: '2026-12-04T17:00:00Z', end: '2026-12-04T18:00:00Z', direction: 'export', cancelled: true }
      ]
    })
    expect(rowOf(healthy({ vppEvents: events }), 'axle').text).toContain('No event announced')
  })

  it('is red when the last poll failed, with why', () => {
    const axle = rowOf(healthy({ axle: okSource({ tokenSource: 'website', lastPollAt: minutesAgo(3), lastPollOk: false, lastError: 'Axle refused the token' }) }), 'axle')
    expect(axle.level).toBe(LEVEL.BAD)
    expect(axle.text).toContain('Axle refused the token')
  })

  it('goes amber then red as polls stop', () => {
    const status = (minutes) => okSource({ tokenSource: 'website', lastPollAt: minutesAgo(minutes), lastPollOk: true })
    expect(rowOf(healthy({ axle: status(25) }), 'axle').level).toBe(LEVEL.OK)
    expect(rowOf(healthy({ axle: status(45) }), 'axle').level).toBe(LEVEL.WARN)
    expect(rowOf(healthy({ axle: status(180) }), 'axle').level).toBe(LEVEL.BAD)
  })

  it('is grey with no token, and says a token is waiting if one is', () => {
    expect(rowOf(healthy({ axle: okSource({ tokenSource: 'none' }) }), 'axle').level).toBe(LEVEL.UNKNOWN)
    const waiting = rowOf(healthy({ axle: okSource({ tokenSource: 'none', pendingToken: true }) }), 'axle')
    expect(waiting.level).toBe(LEVEL.UNKNOWN)
    expect(waiting.text).toContain('waiting')
  })

  it('is grey when the Functions app has no Axle endpoint, or the fetch failed', () => {
    expect(rowOf(healthy({ axle: absentSource() }), 'axle').level).toBe(LEVEL.UNKNOWN)
    expect(rowOf(healthy({ axle: failedSource() }), 'axle').level).toBe(LEVEL.UNKNOWN)
  })

  it('is grey when the house app does not report a push send key, and when the status itself is missing', () => {
    expect(rowOf(healthy({ axle: okSource({ tokenSource: 'none' }) }), 'push').level).toBe(LEVEL.UNKNOWN)
    expect(rowOf(healthy({ axle: absentSource() }), 'push').level).toBe(LEVEL.UNKNOWN)
    expect(rowOf(healthy({ axle: failedSource() }), 'push').level).toBe(LEVEL.UNKNOWN)
  })

  it('is amber with no push send key, and green when it came from the Functions app or the config file', () => {
    const none = rowOf(healthy({ axle: okSource({ tokenSource: 'none', pushKeySource: 'none' }) }), 'push')
    expect(none.level).toBe(LEVEL.WARN)
    expect(none.text).toContain('No push send key')
    expect(rowOf(healthy({ axle: okSource({ pushKeySource: 'web' }) }), 'push').level).toBe(LEVEL.OK)
    expect(rowOf(healthy({ axle: okSource({ pushKeySource: 'settings' }) }), 'push').level).toBe(LEVEL.OK)
  })

  it('still shows the poll when the events could not be fetched', () => {
    const axle = rowOf(healthy({ vppEvents: failedSource() }), 'axle')
    expect(axle.level).toBe(LEVEL.OK)
    expect(axle.text).not.toContain('Next')
  })
})

describe('heating', () => {
  const withRooms = (roomStates, extra = {}) =>
    healthy({ roomStates: okSource({ roomStates, boiler: { appControlsBoiler: true, believedOn: false, relayAvailable: true }, batteries: [], ...extra }) })

  it('names a silent thermometer\'s room by its display name and says how long', () => {
    const snapshot = withRooms([{ roomId: 1, lastUpdated: minutesAgo(2), thermometerSilentSince: minutesAgo(130) }])
    const row = rowOf(snapshot, 'thermometers')
    expect(row.level).toBe(LEVEL.BAD)
    expect(row.text).toContain('Ellie has a thermometer that has not reported for 2 h')
    expect(row.text).toContain('not being heated')
  })

  it('lists several silent rooms', () => {
    const snapshot = withRooms([
      { roomId: 1, lastUpdated: minutesAgo(2), thermometerSilentSince: minutesAgo(100) },
      { roomId: 2, lastUpdated: minutesAgo(2), thermometerSilentSince: minutesAgo(200) }
    ])
    expect(rowOf(snapshot, 'thermometers').text).toContain('Ellie and den have thermometers')
  })

  it('falls back to the room number when the schedules could not be read', () => {
    const snapshot = { ...withRooms([{ roomId: 7, lastUpdated: minutesAgo(2), thermometerSilentSince: minutesAgo(100) }]), schedules: failedSource() }
    expect(rowOf(snapshot, 'thermometers').text).toContain('Room 7')
  })

  it('flags valves with a fault, amber, and ignores faults that were cleared', () => {
    const flagged = withRooms([{ roomId: 2, lastUpdated: minutesAgo(2), devices: [{ role: 'radiatorValve', name: 'Radiator 2', valveHealth: [{ kind: 'leaksWhenShut', flagged: true, count: 2 }] }] }])
    expect(rowOf(flagged, 'valves').level).toBe(LEVEL.WARN)
    expect(rowOf(flagged, 'valves').text).toContain('den (Radiator 2)')
    const cleared = withRooms([{ roomId: 2, lastUpdated: minutesAgo(2), devices: [{ role: 'radiatorValve', valveHealth: [{ kind: 'leaksWhenShut', flagged: false, count: 2 }] }] }])
    expect(rowOf(cleared, 'valves').level).toBe(LEVEL.OK)
  })

  it('reads the boiler relay: red when unavailable, green when working', () => {
    const down = healthy({ roomStates: okSource({ roomStates: [], boiler: { appControlsBoiler: true, relayAvailable: false }, batteries: [] }) })
    expect(rowOf(down, 'relay').level).toBe(LEVEL.BAD)
    expect(rowOf(down, 'relay').text).toContain('cannot switch the boiler')
    const up = rowOf(healthy(), 'relay')
    expect(up.level).toBe(LEVEL.OK)
    expect(up.text).toContain('boiler is on')
  })

  it('is grey about the relay from an older app, and fine when the app does not run the boiler', () => {
    const older = healthy({ roomStates: okSource({ roomStates: [], boiler: { appControlsBoiler: true, believedOn: true }, batteries: [] }) })
    expect(rowOf(older, 'relay').level).toBe(LEVEL.UNKNOWN)
    const thermostat = healthy({ roomStates: okSource({ roomStates: [], boiler: { appControlsBoiler: false, relayAvailable: null }, batteries: [] }) })
    expect(rowOf(thermostat, 'relay').level).toBe(LEVEL.OK)
    const none = healthy({ roomStates: okSource({ roomStates: [], batteries: [] }) })
    expect(rowOf(none, 'relay').level).toBe(LEVEL.UNKNOWN)
  })

  it('lists rooms held off by rules, amber', () => {
    const snapshot = withRooms([{ roomId: 2, lastUpdated: minutesAgo(2), devices: [{ role: 'heaterPlug', heldOffByRules: true }] }])
    const row = rowOf(snapshot, 'heldOff')
    expect(row.level).toBe(LEVEL.WARN)
    expect(row.text).toBe('Den wants heat but is held off by device rules.')
  })

  it('flags low device batteries but not an unavailable sensor, and is grey from an older app', () => {
    const low = withRooms([], { batteries: [{ entityId: 'sensor.a', name: 'Den thermometer', percent: 12 }, { entityId: 'sensor.b', name: 'B', percent: 90 }] })
    expect(rowOf(low, 'deviceBatteries').level).toBe(LEVEL.WARN)
    expect(rowOf(low, 'deviceBatteries').text).toContain('Den thermometer at 12%')
    const unavailable = withRooms([], { batteries: [{ entityId: 'sensor.a', name: 'A', percent: null }] })
    expect(rowOf(unavailable, 'deviceBatteries').level).toBe(LEVEL.OK)
    const older = healthy({ roomStates: okSource({ roomStates: [], boiler: { appControlsBoiler: false } }) })
    expect(rowOf(older, 'deviceBatteries').level).toBe(LEVEL.UNKNOWN)
  })

  it('is grey in every heating row when the room states could not be fetched', () => {
    const snapshot = healthy({ roomStates: failedSource() })
    for (const id of ['thermometers', 'valves', 'relay', 'heldOff', 'deviceBatteries']) {
      expect(rowOf(snapshot, id).level).toBe(LEVEL.UNKNOWN)
    }
  })
})

describe('an old app that reports fewer fields', () => {
  it('shows grey rows, never red, and the headline is still green', () => {
    const old = healthy({
      running: okSource({ version: '20261101000000', reportedAt: hoursAgo(40) }),
      latestRelease: okSource({ version: '20261101000000' }),
      plan: okSource({ generatedAt: minutesAgo(5) }),
      roomStates: okSource({ roomStates: [{ roomId: 1, lastUpdated: minutesAgo(5) }], boiler: { appControlsBoiler: true, believedOn: false } }),
      axle: absentSource()
    })
    const rows = evaluateHealth(old, NOW)
    expect(rows.filter(item => item.level === LEVEL.BAD)).toEqual([])
    const grey = rows.filter(item => item.level === LEVEL.UNKNOWN).map(item => item.id)
    expect(grey).toEqual(expect.arrayContaining(['inverter', 'relay', 'deviceBatteries', 'axle']))
    expect(summariseHealth(rows).needsAttention).toBe(false)
  })
})

describe('the headline', () => {
  it('counts what is broken and what needs a look, and drives the menu dot from red only', () => {
    const amber = summariseHealth(evaluateHealth(healthy({ latestRelease: okSource({ version: '20261203100000' }) }), NOW))
    expect(amber).toMatchObject({ level: LEVEL.WARN, text: '1 thing needs a look', needsAttention: false })

    const red = summariseHealth(evaluateHealth(healthy({ plan: okSource({ generatedAt: minutesAgo(5), inverter: { locked: true, ignoringCommands: true } }), functionsVersion: failedSource() }), NOW))
    expect(red).toMatchObject({ level: LEVEL.BAD, text: '2 things are broken', needsAttention: true })
  })

  it('copes with nothing loaded yet', () => {
    expect(summariseHealth([]).text).toBe('Checking…')
    const rows = evaluateHealth({}, NOW)
    expect(rows.every(item => item.level === LEVEL.UNKNOWN)).toBe(true)
    expect(summariseHealth(rows).text).toBe('Nothing could be checked')
  })

  it('does not throw on a null or odd snapshot', () => {
    expect(() => evaluateHealth(null, NOW)).not.toThrow()
    expect(() => evaluateHealth({ roomStates: okSource({ roomStates: 'x', batteries: 'y', boiler: 3 }), plan: okSource({}) }, NOW)).not.toThrow()
  })
})

describe('the thresholds', () => {
  it('match the notifications\' offline timeout for the heartbeat', () => {
    // C#: AppOfflineDecider.HeartbeatTimeout is 30 minutes. Change both together.
    expect(HEALTH_THRESHOLDS.batteryHistory.bad).toBe(30 * 60 * 1000)
  })
})
