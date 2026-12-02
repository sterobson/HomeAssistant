import { describe, expect, it } from 'vitest'
import {
  NOTIFICATION_TYPES,
  DEFAULT_NOTIFICATION_SETTINGS,
  INSTALL_ON_IOS_MESSAGE,
  applicationServerKeysMatch,
  bufferToBase64Url,
  defaultPreferences,
  describeDevice,
  describePushTestResponse,
  detectEnvironment,
  getPushSupport,
  normaliseNotificationSettings,
  normalisePreferences,
  penceToPounds,
  penceToPoundsText,
  poundsToPence,
  setTypeEnabled,
  subscriptionToPayload,
  urlBase64ToUint8Array
} from './pushNotifications.js'

const IDS = ['vppAnnounced', 'vppStartingSoon', 'importCostHigh', 'solarWasted', 'batteryFloorBeforeCheap']

describe('NOTIFICATION_TYPES', () => {
  it('lists the server ids in order', () => {
    expect(NOTIFICATION_TYPES.map(type => type.id)).toEqual(IDS)
  })

  it('has a label and description for each, in sentence case', () => {
    for (const type of NOTIFICATION_TYPES) {
      expect(type.label.length).toBeGreaterThan(0)
      expect(type.description.length).toBeGreaterThan(0)
      // Sentence case: no word after the first starts with a capital, apart from the initialism VPP.
      const words = type.label.split(' ').slice(1).filter(word => word !== 'VPP')
      for (const word of words) expect(word[0]).toBe(word[0].toLowerCase())
    }
  })
})

describe('preferences', () => {
  it('defaults every type to on', () => {
    expect(defaultPreferences()).toEqual({
      types: { vppAnnounced: true, vppStartingSoon: true, importCostHigh: true, solarWasted: true, batteryFloorBeforeCheap: true }
    })
  })

  it('drops unknown ids, and turns missing or non-boolean ones on', () => {
    const result = normalisePreferences({ types: { vppAnnounced: false, solarWasted: 'no', mystery: false } })
    expect(result.types.vppAnnounced).toBe(false)
    expect(result.types.solarWasted).toBe(true)
    expect(result.types.vppStartingSoon).toBe(true)
    expect(result.types).not.toHaveProperty('mystery')
    expect(Object.keys(result.types)).toEqual(IDS)
  })

  it('treats nothing at all as the defaults', () => {
    expect(normalisePreferences(null)).toEqual(defaultPreferences())
    expect(normalisePreferences(undefined)).toEqual(defaultPreferences())
    expect(normalisePreferences('x')).toEqual(defaultPreferences())
    expect(normalisePreferences({ types: 5 })).toEqual(defaultPreferences())
  })

  it('changes one type without touching the original', () => {
    const original = defaultPreferences()
    const changed = setTypeEnabled(original, 'importCostHigh', false)

    expect(changed.types.importCostHigh).toBe(false)
    expect(changed.types.vppAnnounced).toBe(true)
    expect(original.types.importCostHigh).toBe(true)
    expect(changed).not.toBe(original)
  })

  it('ignores an unknown id', () => {
    const changed = setTypeEnabled(defaultPreferences(), 'mystery', false)
    expect(changed).toEqual(defaultPreferences())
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

describe('describePushTestResponse', () => {
  it('says what each answer means', () => {
    expect(describePushTestResponse(200, { sent: 1 })).toMatchObject({ ok: true })
    expect(describePushTestResponse(404, {})).toMatchObject({ ok: false, notSubscribed: true })
    expect(describePushTestResponse(410, { error: 'gone', removed: true })).toMatchObject({ ok: false, removed: true })
    expect(describePushTestResponse(503, { error: 'push-not-configured' })).toMatchObject({ ok: false })
    expect(describePushTestResponse(503, { error: 'push-not-configured' }).message).toContain('push keys')
    expect(describePushTestResponse(500, { error: 'boom' }).message).toContain('boom')
    expect(describePushTestResponse(500, null).ok).toBe(false)
  })
})

describe('normaliseNotificationSettings', () => {
  it('is the defaults when nothing is saved', () => {
    const expected = { quietHoursEnabled: true, quietHoursStart: '23:00', quietHoursEnd: '07:00', importCostThresholdPence: 100 }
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
    expect(normaliseNotificationSettings({ importCostThresholdPence: NaN }).importCostThresholdPence).toBe(100)
    expect(normaliseNotificationSettings({ importCostThresholdPence: Infinity }).importCostThresholdPence).toBe(100)
    expect(normaliseNotificationSettings({ importCostThresholdPence: '200' }).importCostThresholdPence).toBe(100)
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
