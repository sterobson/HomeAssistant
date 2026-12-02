// Pure helpers for Web Push notifications: which kinds there are, what the device can do, the subscription as the
// API wants it, and the house-wide settings (quiet hours, import cost threshold). The reactive part is
// composables/usePushNotifications.js; nothing here touches the browser except detectEnvironment, which is given the
// window it reads.

// The kinds of notification. The ids are the server's: they are what the Functions app and the NetDaemon app send
// and store, so never rename one. Order is the order shown.
export const NOTIFICATION_TYPES = [
  {
    id: 'vppAnnounced',
    label: 'VPP event announced',
    description: 'A new Axle grid event has been announced.'
  },
  {
    id: 'vppStartingSoon',
    label: 'VPP event starting soon',
    description: 'An event starts within about 30 minutes, with the battery charge predicted for its start.'
  },
  {
    id: 'importCostHigh',
    label: 'High import cost tonight',
    description: 'Tonight\'s predicted grid import cost is above your threshold.'
  },
  {
    id: 'solarWasted',
    label: 'Solar being wasted',
    description: 'The forecast says solar will be wasted today, because the battery is full and export is at its limit.'
  },
  {
    id: 'batteryFloorBeforeCheap',
    label: 'Battery will run flat before the cheap rate',
    description: 'The battery is predicted to hit its floor, so the house will import at the peak rate until the cheap rate starts.'
  }
]

const NOTIFICATION_TYPE_IDS = NOTIFICATION_TYPES.map(type => type.id)

// --- Per-device preferences: which types this device wants -----------------------------------------------------

export function defaultPreferences() {
  const types = {}
  for (const id of NOTIFICATION_TYPE_IDS) types[id] = true
  return { types }
}

// Anything unknown is dropped, anything missing or not a boolean is on: a new kind of notification reaches everyone
// until they turn it off.
export function normalisePreferences(preferences) {
  const saved = preferences && typeof preferences === 'object' && preferences.types && typeof preferences.types === 'object'
    ? preferences.types
    : {}

  const types = {}
  for (const id of NOTIFICATION_TYPE_IDS) {
    types[id] = typeof saved[id] === 'boolean' ? saved[id] : true
  }
  return { types }
}

// A new preferences object with one type changed. An unknown id changes nothing.
export function setTypeEnabled(preferences, id, enabled) {
  const normalised = normalisePreferences(preferences)
  if (!NOTIFICATION_TYPE_IDS.includes(id)) return normalised
  return { types: { ...normalised.types, [id]: Boolean(enabled) } }
}

// --- What this device can do ----------------------------------------------------------------------------------

export const INSTALL_ON_IOS_MESSAGE =
  'Notifications on iPhone and iPad only work once this app is added to the Home Screen. Tap the Share button, ' +
  'choose Add to Home Screen, then open the app from there. It needs iOS or iPadOS 16.4 or later.'

// input: { hasServiceWorker, hasPushManager, hasNotification, isIos, isStandalone, permission }
// state: 'needs-install' (iOS, not opened from the Home Screen: Safari tabs have no push at all, so this is checked
// before anything is called missing), 'unsupported', 'denied', or 'ready'.
export function getPushSupport(input) {
  const environment = input || {}

  if (environment.isIos && !environment.isStandalone) {
    return { state: 'needs-install', message: INSTALL_ON_IOS_MESSAGE }
  }

  if (!environment.hasServiceWorker || !environment.hasPushManager || !environment.hasNotification) {
    return {
      state: 'unsupported',
      message: environment.isIos
        ? 'This version of iOS or iPadOS cannot show push notifications. It needs 16.4 or later.'
        : 'This browser cannot show push notifications.'
    }
  }

  if (environment.permission === 'denied') {
    return {
      state: 'denied',
      message: 'Notifications are blocked for this app. Allow notifications for it in your device\'s settings, then come back here.'
    }
  }

  return { state: 'ready', message: '' }
}

// Builds getPushSupport's input from a window (or a fake one in tests). iPadOS 13 and later reports itself as a
// Mac, so it is told apart by being a Mac with a touch screen.
export function detectEnvironment(win) {
  const navigatorObject = (win && win.navigator) || {}
  const userAgent = navigatorObject.userAgent || ''

  const isIphoneOrIpod = /iPhone|iPod/.test(userAgent)
  const isIpad = /iPad/.test(userAgent)
  const isMacWithTouch = (navigatorObject.platform === 'MacIntel' || /Macintosh/.test(userAgent))
    && (navigatorObject.maxTouchPoints || 0) > 1

  let displayModeStandalone = false
  if (win && typeof win.matchMedia === 'function') {
    try {
      displayModeStandalone = Boolean(win.matchMedia('(display-mode: standalone)').matches)
    } catch (error) {
      displayModeStandalone = false
    }
  }

  const hasNotification = Boolean(win) && 'Notification' in win

  return {
    hasServiceWorker: 'serviceWorker' in navigatorObject,
    hasPushManager: Boolean(win) && 'PushManager' in win,
    hasNotification,
    isIos: isIphoneOrIpod || isIpad || isMacWithTouch,
    isStandalone: navigatorObject.standalone === true || displayModeStandalone,
    permission: hasNotification && win.Notification ? win.Notification.permission : 'default'
  }
}

// A short description of this device for the server to store ("iPhone", "Windows, Chrome"), from the user agent.
// It is only a label for a human; nothing branches on it.
export function describeDevice(userAgent, navigatorObject) {
  const agent = userAgent || ''
  const touchPoints = (navigatorObject && navigatorObject.maxTouchPoints) || 0

  let device = 'Device'
  if (/iPhone|iPod/.test(agent)) device = 'iPhone'
  else if (/iPad/.test(agent) || (/Macintosh/.test(agent) && touchPoints > 1)) device = 'iPad'
  else if (/Android/.test(agent)) device = /Mobile/.test(agent) ? 'Android phone' : 'Android tablet'
  else if (/Windows/.test(agent)) device = 'Windows'
  else if (/Macintosh|Mac OS X/.test(agent)) device = 'Mac'
  else if (/CrOS/.test(agent)) device = 'Chromebook'
  else if (/Linux/.test(agent)) device = 'Linux'

  let browser = ''
  if (/Edg\//.test(agent)) browser = 'Edge'
  else if (/OPR\/|Opera/.test(agent)) browser = 'Opera'
  else if (/Firefox\/|FxiOS\//.test(agent)) browser = 'Firefox'
  else if (/Chrome\/|CriOS\//.test(agent)) browser = 'Chrome'
  else if (/Safari\//.test(agent)) browser = 'Safari'

  // On iPhone and iPad the browser name adds nothing: only one engine can send push there.
  return browser && device !== 'iPhone' && device !== 'iPad' ? `${device}, ${browser}` : device
}

// --- The subscription, as the API wants it ---------------------------------------------------------------------

// The VAPID public key arrives as base64url text; pushManager.subscribe wants bytes.
export function urlBase64ToUint8Array(base64Url) {
  const padding = '='.repeat((4 - (base64Url.length % 4)) % 4)
  const base64 = (base64Url + padding).replace(/-/g, '+').replace(/_/g, '/')
  const binary = atob(base64)
  const bytes = new Uint8Array(binary.length)
  for (let index = 0; index < binary.length; index++) {
    bytes[index] = binary.charCodeAt(index)
  }
  return bytes
}

export function bufferToBase64Url(buffer) {
  const bytes = buffer instanceof Uint8Array ? buffer : new Uint8Array(buffer)
  let binary = ''
  for (let index = 0; index < bytes.length; index++) {
    binary += String.fromCharCode(bytes[index])
  }
  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '')
}

// Whether the key a subscription was made with (its options.applicationServerKey, an ArrayBuffer) is this key.
// subscribe() throws if a subscription already exists with a different key, so the composable checks first.
export function applicationServerKeysMatch(existingKey, expectedKey) {
  if (!existingKey || !expectedKey) return false
  const existing = existingKey instanceof Uint8Array ? existingKey : new Uint8Array(existingKey)
  if (existing.length !== expectedKey.length) return false
  for (let index = 0; index < existing.length; index++) {
    if (existing[index] !== expectedKey[index]) return false
  }
  return true
}

// { endpoint, keys: { p256dh, auth } } from a PushSubscription, or from the plain object its toJSON() returns.
// Throws if anything is missing, since the server cannot use half a subscription.
export function subscriptionToPayload(pushSubscription) {
  if (!pushSubscription) throw new Error('There is no push subscription.')

  const json = typeof pushSubscription.toJSON === 'function' ? pushSubscription.toJSON() : pushSubscription
  const endpoint = json.endpoint || pushSubscription.endpoint

  let p256dh = json.keys && json.keys.p256dh
  let auth = json.keys && json.keys.auth

  // A subscription object that cannot describe itself as JSON still has the raw keys.
  if ((!p256dh || !auth) && typeof pushSubscription.getKey === 'function') {
    const p256dhKey = pushSubscription.getKey('p256dh')
    const authKey = pushSubscription.getKey('auth')
    if (p256dhKey) p256dh = bufferToBase64Url(p256dhKey)
    if (authKey) auth = bufferToBase64Url(authKey)
  }

  if (!endpoint || !p256dh || !auth) {
    throw new Error('The push subscription is missing its endpoint or keys.')
  }

  return { endpoint, keys: { p256dh, auth } }
}

// --- What the test endpoint's answers mean ---------------------------------------------------------------------

// { ok, message, notSubscribed, removed } for the push-test response. 404: this device is not known to the server.
// 410: the push service says the subscription is gone, and the server removed it.
export function describePushTestResponse(status, body) {
  if (status >= 200 && status < 300) {
    return { ok: true, message: 'Test notification sent. It should arrive in a few seconds.', notSubscribed: false, removed: false }
  }
  if (status === 404) {
    return { ok: false, message: 'This device is not signed up for notifications. Turn them on first.', notSubscribed: true, removed: false }
  }
  if (status === 410) {
    return {
      ok: false,
      message: 'The push service no longer knows this device, so it has been removed. Turn notifications on again.',
      notSubscribed: false,
      removed: true
    }
  }
  if (status === 503) {
    return { ok: false, message: 'The server does not have its push keys yet, so it cannot send notifications.', notSubscribed: false, removed: false }
  }
  const detail = body && typeof body.error === 'string' && body.error ? ` (${body.error})` : ''
  return { ok: false, message: `The test notification could not be sent${detail}.`, notSubscribed: false, removed: false }
}

// --- House-wide settings: quiet hours and the import cost threshold ---------------------------------------------

export const DEFAULT_NOTIFICATION_SETTINGS = {
  quietHoursEnabled: true,
  quietHoursStart: '23:00',
  quietHoursEnd: '07:00',
  importCostThresholdPence: 100
}

const TIME_PATTERN = /^([01]\d|2[0-3]):[0-5]\d$/

// The saved `notifications` object with every value valid. Anything missing or invalid takes its default.
export function normaliseNotificationSettings(raw) {
  const defaults = DEFAULT_NOTIFICATION_SETTINGS
  const source = raw && typeof raw === 'object' ? raw : {}

  const threshold = source.importCostThresholdPence

  return {
    quietHoursEnabled: typeof source.quietHoursEnabled === 'boolean' ? source.quietHoursEnabled : defaults.quietHoursEnabled,
    quietHoursStart: typeof source.quietHoursStart === 'string' && TIME_PATTERN.test(source.quietHoursStart)
      ? source.quietHoursStart
      : defaults.quietHoursStart,
    quietHoursEnd: typeof source.quietHoursEnd === 'string' && TIME_PATTERN.test(source.quietHoursEnd)
      ? source.quietHoursEnd
      : defaults.quietHoursEnd,
    importCostThresholdPence: typeof threshold === 'number' && Number.isFinite(threshold) && threshold >= 0
      ? Math.round(threshold)
      : defaults.importCostThresholdPence
  }
}

// 150 -> "1.50": the number for the threshold input, which has its own £ sign beside it.
export function penceToPoundsText(pence) {
  const whole = Number.isFinite(pence) && pence > 0 ? Math.round(pence) : 0
  const remainder = String(whole % 100).padStart(2, '0')
  return `${Math.floor(whole / 100)}.${remainder}`
}

// 150 -> "£1.50"
export function penceToPounds(pence) {
  return `£${penceToPoundsText(pence)}`
}

// "1.5", "£1.50", " 2 ", ".75" -> whole pence. null for anything else (empty, negative, letters). More than two
// decimals round half up, by the third digit, so there is no floating point in it.
export function poundsToPence(text) {
  if (typeof text !== 'string') return null

  const match = /^£?(\d*)(?:\.(\d*))?$/.exec(text.replace(/[\s,]/g, ''))
  if (!match) return null

  const wholeDigits = match[1] || ''
  const fractionDigits = match[2] || ''
  if (wholeDigits === '' && fractionDigits === '') return null

  const pounds = wholeDigits === '' ? 0 : parseInt(wholeDigits, 10)
  const pence = parseInt((fractionDigits + '00').slice(0, 2), 10)
  const roundUp = fractionDigits.length > 2 && fractionDigits[2] >= '5' ? 1 : 0

  return pounds * 100 + pence + roundUp
}
