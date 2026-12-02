// Pure helpers for Web Push notifications: which kinds there are, what the device can do, the subscription as the
// API wants it, and the house-wide settings (quiet hours, import cost threshold). The reactive part is
// composables/usePushNotifications.js; nothing here touches the browser except detectEnvironment, which is given the
// window it reads.

// The kinds of notification, in groups. The ids are the server's: they are what the Functions app and the NetDaemon app
// send and store, so never rename one, and keep this table in step with NotificationTypes in
// Backend/App/Shared/Notifications/PushNotificationDtos.cs (including which are off by default). The order here is the
// order shown. `defaultOn` is what a device that has never chosen gets.
export const NOTIFICATION_GROUPS = [
  {
    id: 'energy',
    label: 'Energy',
    types: [
      {
        id: 'vppAnnounced',
        label: 'VPP event announced',
        description: 'Axle has announced a grid event, with the battery charge predicted for its start.',
        defaultOn: true
      },
      {
        id: 'vppCancelled',
        label: 'VPP event cancelled',
        description: 'An event you were told about has been withdrawn.',
        defaultOn: true
      },
      {
        id: 'vppStartingSoon',
        label: 'VPP event starting soon',
        description: 'An event starts within about 30 minutes.',
        defaultOn: true
      },
      {
        id: 'vppResult',
        label: 'VPP event result',
        description: 'What an event exported and about what it earned, once it has finished.',
        defaultOn: true
      }
    ]
  },
  {
    id: 'battery',
    label: 'Battery',
    types: [
      {
        id: 'inverterIgnoringCommands',
        label: 'Inverter ignoring the battery',
        description: 'The inverter is reverting the battery\'s commands, or is locked.',
        defaultOn: true
      },
      {
        id: 'batteryFloorBeforeCheap',
        label: 'Battery will run out before the cheap rate',
        description: 'The house is predicted to import at the peak rate until the cheap rate starts.',
        defaultOn: true
      },
      {
        id: 'importCostHigh',
        label: 'High import cost tonight',
        description: 'Tonight\'s predicted grid import cost is above your threshold.',
        defaultOn: false
      },
      {
        id: 'solarWasted',
        label: 'Solar being wasted today',
        description: 'The battery will be full and export is at its limit, so solar is going to waste.',
        defaultOn: false
      },
      {
        id: 'pricesMissing',
        label: 'Electricity prices missing',
        description: 'Import or export prices for today or tomorrow are missing, zero for hours or not a number, so the battery cannot plan.',
        defaultOn: true
      }
    ]
  },
  {
    id: 'system',
    label: 'System',
    types: [
      {
        id: 'appOffline',
        label: 'The house app stopped reporting',
        description: 'Nothing has been heard from the house app, so heating and battery control may not be running.',
        defaultOn: true
      }
    ]
  },
  {
    id: 'heating',
    label: 'Heating',
    types: [
      {
        id: 'thermometerSilent',
        label: 'A thermometer went silent',
        description: 'A room thermometer has stopped reporting, so its heating is off.',
        defaultOn: true
      },
      {
        id: 'valveFault',
        label: 'A radiator valve fault',
        description: 'A valve leaks when shut, or stays cold when open.',
        defaultOn: true
      },
      {
        id: 'boilerRelayUnavailable',
        label: 'The boiler relay is unavailable',
        description: 'The app cannot switch the boiler, so there may be no heating.',
        defaultOn: true
      }
    ]
  },
  {
    id: 'devices',
    label: 'Devices',
    types: [
      {
        id: 'deviceBatteryLow',
        label: 'A device battery is low',
        description: 'A sensor or valve needs its battery replaced soon.',
        defaultOn: true
      }
    ]
  }
]

// Every type in display order, each with the id of its group.
export const NOTIFICATION_TYPES = NOTIFICATION_GROUPS.flatMap(group =>
  group.types.map(type => ({ ...type, groupId: group.id }))
)

const NOTIFICATION_TYPE_IDS = NOTIFICATION_TYPES.map(type => type.id)

// The id of the type whose threshold is the house-wide import cost threshold.
export const IMPORT_COST_TYPE_ID = 'importCostHigh'

// --- Per-device preferences: which types this device wants -----------------------------------------------------

// What a device that has never chosen gets: on, except the types marked off by default.
export function defaultPreferences() {
  const types = {}
  for (const type of NOTIFICATION_TYPES) types[type.id] = type.defaultOn
  return { types }
}

// Anything unknown is dropped, anything missing or not a boolean takes its type's default. A type added in future
// therefore arrives with its own default and never switches itself on for a device that did not ask.
export function normalisePreferences(preferences) {
  const saved = preferences && typeof preferences === 'object' && preferences.types && typeof preferences.types === 'object'
    ? preferences.types
    : {}

  const types = {}
  for (const type of NOTIFICATION_TYPES) {
    types[type.id] = typeof saved[type.id] === 'boolean' ? saved[type.id] : type.defaultOn
  }
  return { types }
}

// A new preferences object with one type changed. An unknown id changes nothing.
export function setTypeEnabled(preferences, id, enabled) {
  const normalised = normalisePreferences(preferences)
  if (!NOTIFICATION_TYPE_IDS.includes(id)) return normalised
  return { types: { ...normalised.types, [id]: Boolean(enabled) } }
}

// 'all' when every type in the group is on, 'none' when every one is off, otherwise 'some'. An unknown group is 'none'.
export function getGroupState(preferences, groupId) {
  const group = NOTIFICATION_GROUPS.find(candidate => candidate.id === groupId)
  if (!group || group.types.length === 0) return 'none'

  const normalised = normalisePreferences(preferences)
  const onCount = group.types.filter(type => normalised.types[type.id]).length

  if (onCount === group.types.length) return 'all'
  return onCount === 0 ? 'none' : 'some'
}

// A new preferences object with every type in the group on or off. An unknown group changes nothing.
export function setGroupEnabled(preferences, groupId, enabled) {
  const normalised = normalisePreferences(preferences)
  const group = NOTIFICATION_GROUPS.find(candidate => candidate.id === groupId)
  if (!group) return normalised

  const types = { ...normalised.types }
  for (const type of group.types) types[type.id] = Boolean(enabled)
  return { types }
}

// What pressing a group's switch does: anything but fully on turns the whole group on, and fully on turns it off.
export function nextGroupEnabled(preferences, groupId) {
  return getGroupState(preferences, groupId) !== 'all'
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

// --- The device id ---------------------------------------------------------------------------------------------

export const GUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

// A new random device id. The server insists on a GUID, so this is always one: crypto.randomUUID when there is
// one, otherwise built from crypto.getRandomValues (randomUUID needs a secure context, which an http:// address on a
// local network is not, and getRandomValues does not). `cryptoObject` is only passed in by tests.
export function newDeviceId(cryptoObject) {
  const source = cryptoObject || (typeof crypto !== 'undefined' ? crypto : undefined)

  if (source && typeof source.randomUUID === 'function') {
    return source.randomUUID()
  }

  const bytes = new Uint8Array(16)
  if (source && typeof source.getRandomValues === 'function') {
    source.getRandomValues(bytes)
  } else {
    for (let index = 0; index < bytes.length; index++) bytes[index] = Math.floor(Math.random() * 256)
  }

  // Version 4, variant 1.
  bytes[6] = (bytes[6] & 0x0f) | 0x40
  bytes[8] = (bytes[8] & 0x3f) | 0x80

  const hex = Array.from(bytes, byte => byte.toString(16).padStart(2, '0')).join('')
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`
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

// --- What the server's answers mean ----------------------------------------------------------------------------

// The friendly text for a push-test response: 200 sent, 404 this device is not known to the server, 410 the push
// service says the subscription is gone (and the server removed it), 429 too soon (retryAfterSeconds), 502 the push
// service did not accept it, 503 the server has no push keys.
export function testResultMessage(status, body) {
  if (status >= 200 && status < 300) {
    return 'Test notification sent. It should arrive in a few seconds.'
  }
  if (status === 404) {
    return 'This device is not signed up for notifications. Turn them on first.'
  }
  if (status === 410) {
    return 'The push service no longer knows this device, so it has been removed. Turn notifications on again.'
  }
  if (status === 429) {
    const seconds = body && Number(body.retryAfterSeconds)
    return seconds > 0 && Number.isFinite(seconds)
      ? `That was too soon after the last test. Try again in ${Math.ceil(seconds)} ${Math.ceil(seconds) === 1 ? 'second' : 'seconds'}.`
      : 'That was too soon after the last test. Try again in a moment.'
  }
  if (status === 502) {
    return 'The push service did not accept the notification. Try again in a minute.'
  }
  if (status === 503) {
    return 'The server does not have its push keys yet, so it cannot send notifications.'
  }
  return 'The test notification could not be sent.'
}

// { ok, message, notSubscribed, removed } for a push-test response. The two flags tell the composable what to
// forget: notSubscribed (404) means the server does not know this device, removed (410) that it just deleted it.
export function describePushTestResponse(status, body) {
  return {
    ok: status >= 200 && status < 300,
    message: testResultMessage(status, body),
    notSubscribed: status === 404,
    removed: status === 410
  }
}

// The text for a failed subscribe call. 409: the house already has as many subscribed devices as it may.
export function subscribeFailureMessage(status) {
  if (status === 409) {
    return 'This house already has as many devices with notifications on as it can have. Turn them off on one of the others first.'
  }
  if (status === 404) {
    return 'The server does not have notifications yet. They will work once the latest version has been deployed.'
  }
  return 'Could not turn notifications on. Try again in a moment.'
}

// --- House-wide settings: quiet hours and the import cost threshold ---------------------------------------------

export const DEFAULT_NOTIFICATION_SETTINGS = {
  quietHoursEnabled: true,
  quietHoursStart: '23:00',
  quietHoursEnd: '07:00',
  importCostThresholdPence: 200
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
