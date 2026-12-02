import { describe, expect, it } from 'vitest'
import {
  NOTIFICATION_GROUPS,
  NOTIFICATION_TYPES,
  DEFAULT_NOTIFICATION_SETTINGS,
  GUID_PATTERN,
  INSTALL_ON_IOS_MESSAGE,
  applicationServerKeysMatch,
  bufferToBase64Url,
  defaultPreferences,
  describeDevice,
  describePushTestResponse,
  detectEnvironment,
  getGroupState,
  getPushSupport,
  newDeviceId,
  nextGroupEnabled,
  normaliseNotificationSettings,
  normalisePreferences,
  penceToPounds,
  penceToPoundsText,
  poundsToPence,
  setGroupEnabled,
  setTypeEnabled,
  subscribeFailureMessage,
  subscriptionToPayload,
  testResultMessage,
  urlBase64ToUint8Array
} from './pushNotifications.js'

// The server's ids, in the order the server lists them (NotificationTypes.All in PushNotificationDtos.cs).
const IDS = [
  'vppAnnounced', 'vppCancelled', 'vppStartingSoon', 'vppResult',
  'inverterIgnoringCommands', 'batteryFloorBeforeCheap', 'importCostHigh', 'solarWasted', 'pricesMissing',
  'appOffline',
  'thermometerSilent', 'valveFault', 'boilerRelayUnavailable',
  'deviceBatteryLow'
]

const OFF_BY_DEFAULT = ['importCostHigh', 'solarWasted']

describe('NOTIFICATION_TYPES', () => {
  it('lists the fourteen server ids in order', () => {
    expect(NOTIFICATION_TYPES.map(type => type.id)).toEqual(IDS)
    expect(new Set(IDS).size).toBe(14)
  })

  it('has the groups in order, each type in one group', () => {
    expect(NOTIFICATION_GROUPS.map(group => group.id)).toEqual(['energy', 'battery', 'system', 'heating', 'devices'])
    expect(NOTIFICATION_GROUPS.map(group => group.types.length)).toEqual([4, 5, 1, 3, 1])
    expect(NOTIFICATION_TYPES.find(type => type.id === 'appOffline').groupId).toBe('system')
    expect(NOTIFICATION_TYPES.find(type => type.id === 'solarWasted').groupId).toBe('battery')
  })

  it('has the agreed labels', () => {
    const labels = Object.fromEntries(NOTIFICATION_TYPES.map(type => [type.id, type.label]))
    expect(labels).toEqual({
      vppAnnounced: 'VPP event announced',
      vppCancelled: 'VPP event cancelled',
      vppStartingSoon: 'VPP event starting soon',
      vppResult: 'VPP event result',
      inverterIgnoringCommands: 'Inverter ignoring the battery',
      batteryFloorBeforeCheap: 'Battery will run out before the cheap rate',
      importCostHigh: 'High import cost tonight',
      solarWasted: 'Solar being wasted today',
      pricesMissing: 'Electricity prices missing',
      appOffline: 'The house app stopped reporting',
      thermometerSilent: 'A thermometer went silent',
      valveFault: 'A radiator valve fault',
      boilerRelayUnavailable: 'The boiler relay is unavailable',
      deviceBatteryLow: 'A device battery is low'
    })
  })

  it('has a label and one-line description for each, in sentence case', () => {
    for (const type of [...NOTIFICATION_TYPES, ...NOTIFICATION_GROUPS]) {
      expect(type.label.length).toBeGreaterThan(0)
      // Sentence case: no word after the first starts with a capital, apart from the initialism VPP.
      const words = type.label.split(' ').slice(1).filter(word => word !== 'VPP')
      for (const word of words) expect(word[0]).toBe(word[0].toLowerCase())
    }
    for (const type of NOTIFICATION_TYPES) {
      expect(type.description.length).toBeGreaterThan(0)
      expect(type.description).not.toContain('\n')
    }
  })

  it('is off by default for exactly the import cost and solar types', () => {
    expect(NOTIFICATION_TYPES.filter(type => !type.defaultOn).map(type => type.id)).toEqual(OFF_BY_DEFAULT)
  })
})

describe('preferences', () => {
  it('uses each type\'s default', () => {
    const expected = {}
    for (const id of IDS) expected[id] = !OFF_BY_DEFAULT.includes(id)
    expect(defaultPreferences()).toEqual({ types: expected })
    expect(defaultPreferences().types.importCostHigh).toBe(false)
    expect(defaultPreferences().types.solarWasted).toBe(false)
    expect(defaultPreferences().types.vppAnnounced).toBe(true)
  })

  it('drops unknown ids, and gives missing or non-boolean ones their default', () => {
    const result = normalisePreferences({ types: { vppAnnounced: false, solarWasted: 'yes', importCostHigh: 1, valveFault: null, mystery: true } })
    expect(result.types.vppAnnounced).toBe(false)
    expect(result.types.solarWasted).toBe(false)
    expect(result.types.importCostHigh).toBe(false)
    expect(result.types.valveFault).toBe(true)
    expect(result.types.vppStartingSoon).toBe(true)
    expect(result.types).not.toHaveProperty('mystery')
    expect(Object.keys(result.types)).toEqual(IDS)
  })

  it('keeps a saved choice that differs from the default', () => {
    const result = normalisePreferences({ types: { importCostHigh: true, solarWasted: true, appOffline: false } })
    expect(result.types.importCostHigh).toBe(true)
    expect(result.types.solarWasted).toBe(true)
    expect(result.types.appOffline).toBe(false)
  })

  it('treats nothing at all as the defaults', () => {
    expect(normalisePreferences(null)).toEqual(defaultPreferences())
    expect(normalisePreferences(undefined)).toEqual(defaultPreferences())
    expect(normalisePreferences('x')).toEqual(defaultPreferences())
    expect(normalisePreferences({ types: 5 })).toEqual(defaultPreferences())
    expect(normalisePreferences({ types: {} })).toEqual(defaultPreferences())
  })

  it('changes one type without touching the original', () => {
    const original = defaultPreferences()
    const changed = setTypeEnabled(original, 'importCostHigh', true)

    expect(changed.types.importCostHigh).toBe(true)
    expect(changed.types.vppAnnounced).toBe(true)
    expect(original.types.importCostHigh).toBe(false)
    expect(changed).not.toBe(original)
  })

  it('ignores an unknown id', () => {
    const changed = setTypeEnabled(defaultPreferences(), 'mystery', false)
    expect(changed).toEqual(defaultPreferences())
  })
})

describe('groups', () => {
  it('reads all, none or some', () => {
    const defaults = defaultPreferences()
    expect(getGroupState(defaults, 'energy')).toBe('all')
    expect(getGroupState(defaults, 'system')).toBe('all')
    // Battery has two on and two off by default.
    expect(getGroupState(defaults, 'battery')).toBe('some')

    const allOff = setGroupEnabled(defaults, 'energy', false)
    expect(getGroupState(allOff, 'energy')).toBe('none')
    expect(getGroupState(setTypeEnabled(allOff, 'vppResult', true), 'energy')).toBe('some')
  })

  it('treats an unknown group as none and changes nothing for it', () => {
    expect(getGroupState(defaultPreferences(), 'mystery')).toBe('none')
    expect(setGroupEnabled(defaultPreferences(), 'mystery', false)).toEqual(defaultPreferences())
  })

  it('sets a whole group without touching the others or the original', () => {
    const original = defaultPreferences()
    const changed = setGroupEnabled(original, 'battery', true)

    expect(getGroupState(changed, 'battery')).toBe('all')
    expect(changed.types.importCostHigh).toBe(true)
    expect(changed.types.solarWasted).toBe(true)
    expect(changed.types.vppAnnounced).toBe(true)
    expect(original.types.importCostHigh).toBe(false)

    const off = setGroupEnabled(changed, 'heating', false)
    expect(getGroupState(off, 'heating')).toBe('none')
    expect(off.types.thermometerSilent).toBe(false)
    expect(off.types.valveFault).toBe(false)
    expect(off.types.boilerRelayUnavailable).toBe(false)
    expect(getGroupState(off, 'devices')).toBe('all')
  })

  it('turns a partly on group fully on, and a fully on one off', () => {
    const defaults = defaultPreferences()
    expect(nextGroupEnabled(defaults, 'battery')).toBe(true)
    expect(nextGroupEnabled(defaults, 'energy')).toBe(false)
    expect(nextGroupEnabled(setGroupEnabled(defaults, 'energy', false), 'energy')).toBe(true)
  })
})

describe('newDeviceId', () => {
  it('uses crypto.randomUUID when there is one', () => {
    expect(newDeviceId({ randomUUID: () => '11111111-2222-4333-8444-555555555555' })).toBe('11111111-2222-4333-8444-555555555555')
  })

  it('makes a version 4 GUID from getRandomValues when randomUUID is missing (an http address)', () => {
    const fake = { getRandomValues: (bytes) => { bytes.fill(0xff); return bytes } }
    const id = newDeviceId(fake)
    expect(id).toMatch(GUID_PATTERN)
    expect(id).toBe('ffffffff-ffff-4fff-bfff-ffffffffffff')
  })

  it('still makes a GUID with no crypto at all, and a different one each time', () => {
    const first = newDeviceId({})
    expect(first).toMatch(GUID_PATTERN)
    expect(newDeviceId({})).not.toBe(first)
  })

  it('makes a GUID with the real crypto', () => {
    expect(newDeviceId()).toMatch(GUID_PATTERN)
  })
})

describe('getPushSupport', () => {
  const capable = { hasServiceWorker: true, hasPushManager: true, hasNotification: true, isIos: false, isStandalone: false, permission: 'default' }

  it('is ready when everything is there', () => {
    expect(getPushSupport(capable)).toEqual({ state: 'ready', message: '' })
    expect(getPushSupport({ ...capable, permission: 'granted' }).state).toBe('ready')
  })

  it('needs an install on iOS outside the Home Screen, even though Safari lacks PushManager there', () => {
    const result = getPushSupport({ ...capable, isIos: true, isStandalone: false, hasPushManager: false })
    expect(result.state).toBe('needs-install')
    expect(result.message).toContain('Home Screen')
    expect(result.message).toContain('Share')
    expect(result.message).toContain('Add to Home Screen')
    expect(result.message).toContain('16.4')
    expect(result.message).toBe(INSTALL_ON_IOS_MESSAGE)
  })

  it('is ready on iOS once installed', () => {
    expect(getPushSupport({ ...capable, isIos: true, isStandalone: true }).state).toBe('ready')
  })

  it('is unsupported without a service worker, push manager or notifications', () => {
    expect(getPushSupport({ ...capable, hasServiceWorker: false }).state).toBe('unsupported')
    expect(getPushSupport({ ...capable, hasPushManager: false }).state).toBe('unsupported')
    expect(getPushSupport({ ...capable, hasNotification: false }).state).toBe('unsupported')
    expect(getPushSupport({}).state).toBe('unsupported')
    expect(getPushSupport(undefined).state).toBe('unsupported')
  })

  it('mentions iOS 16.4 when an installed iOS app still cannot push', () => {
    const result = getPushSupport({ ...capable, isIos: true, isStandalone: true, hasPushManager: false })
    expect(result.state).toBe('unsupported')
    expect(result.message).toContain('16.4')
  })

  it('says to allow notifications in the device settings when denied', () => {
    const result = getPushSupport({ ...capable, permission: 'denied' })
    expect(result.state).toBe('denied')
    expect(result.message).toContain('settings')
  })
})

describe('detectEnvironment', () => {
  function fakeWindow({ userAgent = '', platform = '', maxTouchPoints = 0, standalone, displayModeStandalone = false, withPush = true, permission = 'default' } = {}) {
    const navigatorObject = { userAgent, platform, maxTouchPoints, serviceWorker: {} }
    if (standalone !== undefined) navigatorObject.standalone = standalone
    const win = {
      navigator: navigatorObject,
      matchMedia: (query) => ({ matches: query === '(display-mode: standalone)' && displayModeStandalone }),
      Notification: { permission }
    }
    if (withPush) win.PushManager = function PushManager() {}
    return win
  }

  const IPHONE = 'Mozilla/5.0 (iPhone; CPU iPhone OS 17_4 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.4 Mobile/15E148 Safari/604.1'
  const MAC_UA = 'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.4 Safari/605.1.15'

  it('reads an iPhone in a Safari tab', () => {
    const environment = detectEnvironment(fakeWindow({ userAgent: IPHONE, standalone: false, withPush: false }))
    expect(environment).toMatchObject({ isIos: true, isStandalone: false, hasPushManager: false, hasServiceWorker: true, hasNotification: true })
  })

  it('reads an iPhone from the Home Screen through navigator.standalone', () => {
    expect(detectEnvironment(fakeWindow({ userAgent: IPHONE, standalone: true })).isStandalone).toBe(true)
  })

  it('reads standalone through the display mode media query', () => {
    expect(detectEnvironment(fakeWindow({ userAgent: IPHONE, displayModeStandalone: true })).isStandalone).toBe(true)
  })

  it('tells an iPad that reports itself as a Mac from a Mac', () => {
    expect(detectEnvironment(fakeWindow({ userAgent: MAC_UA, platform: 'MacIntel', maxTouchPoints: 5 })).isIos).toBe(true)
    expect(detectEnvironment(fakeWindow({ userAgent: MAC_UA, platform: 'MacIntel', maxTouchPoints: 0 })).isIos).toBe(false)
  })

  it('passes the permission on and survives missing APIs', () => {
    expect(detectEnvironment(fakeWindow({ permission: 'denied' })).permission).toBe('denied')

    const bare = detectEnvironment({ navigator: { userAgent: 'x' } })
    expect(bare).toMatchObject({ hasServiceWorker: false, hasPushManager: false, hasNotification: false, isIos: false, isStandalone: false, permission: 'default' })

    expect(() => detectEnvironment(undefined)).not.toThrow()
  })

  it('feeds getPushSupport', () => {
    const tab = detectEnvironment(fakeWindow({ userAgent: IPHONE, standalone: false, withPush: false }))
    expect(getPushSupport(tab).state).toBe('needs-install')

    const installed = detectEnvironment(fakeWindow({ userAgent: IPHONE, standalone: true }))
    expect(getPushSupport(installed).state).toBe('ready')
  })
})

describe('describeDevice', () => {
  it('names common devices briefly', () => {
    expect(describeDevice('Mozilla/5.0 (iPhone; CPU iPhone OS 17_4 like Mac OS X) Mobile/15E148 Safari/604.1')).toBe('iPhone')
    expect(describeDevice('Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 Chrome/124.0 Mobile Safari/537.36')).toBe('Android phone, Chrome')
    expect(describeDevice('Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/124.0 Safari/537.36 Edg/124.0')).toBe('Windows, Edge')
    expect(describeDevice('Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 Version/17.4 Safari/605.1.15', { maxTouchPoints: 5 })).toBe('iPad')
    expect(describeDevice('Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 Version/17.4 Safari/605.1.15')).toBe('Mac, Safari')
    expect(describeDevice('')).toBe('Device')
    expect(describeDevice(undefined)).toBe('Device')
  })
})

describe('urlBase64ToUint8Array', () => {
  it('decodes base64url with and without padding', () => {
    // 0xfb 0xff 0xfe is "+//+" in base64 and "-__-" in base64url.
    expect(Array.from(urlBase64ToUint8Array('-__-'))).toEqual([0xfb, 0xff, 0xfe])
    // "hi" is "aGk=" in base64.
    expect(Array.from(urlBase64ToUint8Array('aGk'))).toEqual([104, 105])
    expect(Array.from(urlBase64ToUint8Array('aGk='))).toEqual([104, 105])
  })

  it('decodes a 65-byte VAPID-length key', () => {
    const bytes = new Uint8Array(65).map((_, index) => (index * 7 + 4) % 256)
    const encoded = bufferToBase64Url(bytes)
    expect(encoded).not.toMatch(/[+/=]/)
    expect(Array.from(urlBase64ToUint8Array(encoded))).toEqual(Array.from(bytes))
  })
})

describe('bufferToBase64Url', () => {
  it('encodes an ArrayBuffer or a Uint8Array without padding', () => {
    expect(bufferToBase64Url(new Uint8Array([0xfb, 0xff, 0xfe]).buffer)).toBe('-__-')
    expect(bufferToBase64Url(new Uint8Array([104, 105]))).toBe('aGk')
  })
})

describe('applicationServerKeysMatch', () => {
  it('compares an ArrayBuffer to bytes', () => {
    const key = new Uint8Array([1, 2, 3])
    expect(applicationServerKeysMatch(new Uint8Array([1, 2, 3]).buffer, key)).toBe(true)
    expect(applicationServerKeysMatch(new Uint8Array([1, 2, 4]).buffer, key)).toBe(false)
    expect(applicationServerKeysMatch(new Uint8Array([1, 2]).buffer, key)).toBe(false)
    expect(applicationServerKeysMatch(null, key)).toBe(false)
  })
})

describe('subscriptionToPayload', () => {
  it('uses the keys of toJSON()', () => {
    const subscription = {
      toJSON: () => ({ endpoint: 'https://push.example/abc', expirationTime: null, keys: { p256dh: 'PUB', auth: 'AUTH' } })
    }
    expect(subscriptionToPayload(subscription)).toEqual({ endpoint: 'https://push.example/abc', keys: { p256dh: 'PUB', auth: 'AUTH' } })
  })

  it('accepts a plain JSON object', () => {
    expect(subscriptionToPayload({ endpoint: 'https://push.example/x', keys: { p256dh: 'a', auth: 'b' } }))
      .toEqual({ endpoint: 'https://push.example/x', keys: { p256dh: 'a', auth: 'b' } })
  })

  it('falls back to getKey, encoded as base64url', () => {
    const subscription = {
      endpoint: 'https://push.example/y',
      getKey: (name) => (name === 'p256dh' ? new Uint8Array([0xfb, 0xff, 0xfe]).buffer : new Uint8Array([104, 105]).buffer)
    }
    expect(subscriptionToPayload(subscription)).toEqual({ endpoint: 'https://push.example/y', keys: { p256dh: '-__-', auth: 'aGk' } })
  })

  it('refuses half a subscription', () => {
    expect(() => subscriptionToPayload(null)).toThrow()
    expect(() => subscriptionToPayload({ endpoint: 'https://push.example/z', keys: { p256dh: 'a' } })).toThrow()
    expect(() => subscriptionToPayload({ keys: { p256dh: 'a', auth: 'b' } })).toThrow()
  })
})

describe('testResultMessage', () => {
  it('says what each answer means', () => {
    expect(testResultMessage(200, { sent: 1 })).toContain('Test notification sent')
    expect(testResultMessage(404, {})).toContain('not signed up')
    expect(testResultMessage(410, { removed: true })).toContain('Turn notifications on again')
    expect(testResultMessage(502, {})).toContain('did not accept')
    expect(testResultMessage(503, { error: 'push-not-configured' })).toContain('push keys')
    expect(testResultMessage(500, { error: 'boom' })).toBe('The test notification could not be sent.')
    expect(testResultMessage(500, null)).toBe('The test notification could not be sent.')
  })

  it('says how long to wait after a 429', () => {
    expect(testResultMessage(429, { retryAfterSeconds: 42 })).toContain('Try again in 42 seconds')
    expect(testResultMessage(429, { retryAfterSeconds: 41.2 })).toContain('42 seconds')
    expect(testResultMessage(429, { retryAfterSeconds: 1 })).toContain('1 second.')
    expect(testResultMessage(429, {})).toContain('in a moment')
    expect(testResultMessage(429, null)).toContain('in a moment')
    expect(testResultMessage(429, { retryAfterSeconds: 'soon' })).toContain('in a moment')
  })
})

describe('describePushTestResponse', () => {
  it('flags what the composable must forget', () => {
    expect(describePushTestResponse(200, { sent: 1 })).toMatchObject({ ok: true, notSubscribed: false, removed: false })
    expect(describePushTestResponse(404, {})).toMatchObject({ ok: false, notSubscribed: true, removed: false })
    expect(describePushTestResponse(410, { error: 'gone', removed: true })).toMatchObject({ ok: false, notSubscribed: false, removed: true })
    expect(describePushTestResponse(429, { retryAfterSeconds: 30 })).toMatchObject({ ok: false, notSubscribed: false, removed: false })
    expect(describePushTestResponse(429, { retryAfterSeconds: 30 }).message).toContain('30 seconds')
    expect(describePushTestResponse(502, null).ok).toBe(false)
  })
})

describe('subscribeFailureMessage', () => {
  it('explains a full house and a server without notifications', () => {
    expect(subscribeFailureMessage(409)).toContain('as many devices')
    expect(subscribeFailureMessage(404)).toContain('latest version')
    expect(subscribeFailureMessage(500)).toContain('Could not turn notifications on')
  })
})

describe('normaliseNotificationSettings', () => {
  it('is the defaults when nothing is saved', () => {
    const expected = { quietHoursEnabled: true, quietHoursStart: '23:00', quietHoursEnd: '07:00', importCostThresholdPence: 200 }
    expect(normaliseNotificationSettings(undefined)).toEqual(expected)
    expect(normaliseNotificationSettings(null)).toEqual(expected)
    expect(normaliseNotificationSettings({})).toEqual(expected)
    expect(DEFAULT_NOTIFICATION_SETTINGS).toEqual(expected)
  })

  it('keeps valid values', () => {
    const saved = { quietHoursEnabled: false, quietHoursStart: '22:30', quietHoursEnd: '06:15', importCostThresholdPence: 250 }
    expect(normaliseNotificationSettings(saved)).toEqual(saved)
  })

  it('replaces each invalid value with its default on its own', () => {
    const result = normaliseNotificationSettings({ quietHoursEnabled: 'yes', quietHoursStart: '24:00', quietHoursEnd: '7:00', importCostThresholdPence: -5 })
    expect(result).toEqual(DEFAULT_NOTIFICATION_SETTINGS)

    expect(normaliseNotificationSettings({ quietHoursStart: '23:60' }).quietHoursStart).toBe('23:00')
    expect(normaliseNotificationSettings({ quietHoursStart: '07:00:00' }).quietHoursStart).toBe('23:00')
    expect(normaliseNotificationSettings({ quietHoursEnd: 700 }).quietHoursEnd).toBe('07:00')
    expect(normaliseNotificationSettings({ quietHoursEnabled: false }).quietHoursEnabled).toBe(false)
  })

  it('rounds the threshold to a whole penny and rejects non-numbers', () => {
    expect(normaliseNotificationSettings({ importCostThresholdPence: 149.6 }).importCostThresholdPence).toBe(150)
    expect(normaliseNotificationSettings({ importCostThresholdPence: 0 }).importCostThresholdPence).toBe(0)
    expect(normaliseNotificationSettings({ importCostThresholdPence: NaN }).importCostThresholdPence).toBe(200)
    expect(normaliseNotificationSettings({ importCostThresholdPence: Infinity }).importCostThresholdPence).toBe(200)
    expect(normaliseNotificationSettings({ importCostThresholdPence: '150' }).importCostThresholdPence).toBe(200)
  })
})

describe('pence and pounds', () => {
  it('formats pence', () => {
    expect(penceToPounds(100)).toBe('£1.00')
    expect(penceToPounds(150)).toBe('£1.50')
    expect(penceToPounds(5)).toBe('£0.05')
    expect(penceToPounds(0)).toBe('£0.00')
    expect(penceToPounds(12345)).toBe('£123.45')
    expect(penceToPounds(NaN)).toBe('£0.00')
    expect(penceToPoundsText(250)).toBe('2.50')
  })

  it('reads what someone types', () => {
    expect(poundsToPence('1')).toBe(100)
    expect(poundsToPence('1.5')).toBe(150)
    expect(poundsToPence('1.50')).toBe(150)
    expect(poundsToPence('£2.25')).toBe(225)
    expect(poundsToPence(' 2 ')).toBe(200)
    expect(poundsToPence('.75')).toBe(75)
    expect(poundsToPence('1.')).toBe(100)
    expect(poundsToPence('0')).toBe(0)
    expect(poundsToPence('1,250.00')).toBe(125000)
  })

  it('rounds a third decimal half up, without floating point drift', () => {
    expect(poundsToPence('1.005')).toBe(101)
    expect(poundsToPence('1.004')).toBe(100)
    expect(poundsToPence('1.999')).toBe(200)
  })

  it('refuses anything else', () => {
    expect(poundsToPence('')).toBeNull()
    expect(poundsToPence('.')).toBeNull()
    expect(poundsToPence('abc')).toBeNull()
    expect(poundsToPence('-1')).toBeNull()
    expect(poundsToPence('1.2.3')).toBeNull()
    expect(poundsToPence(null)).toBeNull()
    expect(poundsToPence(5)).toBeNull()
  })

  it('round trips', () => {
    for (const pence of [0, 1, 99, 100, 101, 250, 9999, 12345]) {
      expect(poundsToPence(penceToPoundsText(pence))).toBe(pence)
      expect(poundsToPence(penceToPounds(pence))).toBe(pence)
    }
  })
})
