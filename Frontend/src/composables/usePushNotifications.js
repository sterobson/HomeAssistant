import { ref } from 'vue'
import { pushApi } from '../services/pushApi.js'
import { getHouseId } from '../utils/cookies.js'
import {
  applicationServerKeysMatch,
  defaultPreferences,
  describeDevice,
  detectEnvironment,
  GUID_PATTERN,
  getPushSupport,
  newDeviceId,
  normalisePreferences,
  setGroupEnabled as withGroupEnabled,
  setTypeEnabled as withTypeEnabled,
  subscriptionToPayload,
  urlBase64ToUint8Array
} from '../utils/pushNotifications.js'

// Web Push for this device. A singleton like the other composables, and lazy: nothing happens until init() is
// called, and that is called by the Notifications settings, never at startup, so a page that never opens them
// never registers the service worker or asks the server anything. Every action is safe to call anywhere: with no
// house, on a guest page (/r/<token>) or on a device that cannot do push, it does nothing and never throws.

const DEVICE_ID_KEY = 'push-device-id'
const PREFERENCES_KEY = 'push-preferences'

// Which kinds this device wants, and this device's identity, live in localStorage: the server keys a subscription
// by (house, device id), and the choices are applied at once even before notifications are turned on.
function readStorage(key) {
  try {
    return window.localStorage.getItem(key)
  } catch (error) {
    return null
  }
}

function writeStorage(key, value) {
  try {
    window.localStorage.setItem(key, value)
  } catch (error) {
    // Private browsing or a full disk: the choice lasts until the page closes.
  }
}

// The server only accepts a GUID, so a saved id that is not one (never written by this code, but localStorage is
// editable) is replaced rather than sent.
function loadDeviceId() {
  const saved = readStorage(DEVICE_ID_KEY)
  if (saved && GUID_PATTERN.test(saved)) return saved
  const created = newDeviceId()
  writeStorage(DEVICE_ID_KEY, created)
  return created
}

function loadPreferences() {
  const saved = readStorage(PREFERENCES_KEY)
  if (!saved) return defaultPreferences()
  try {
    return normalisePreferences(JSON.parse(saved))
  } catch (error) {
    return defaultPreferences()
  }
}

function isGuestPage() {
  return window.location.pathname.startsWith('/r/') && window.location.pathname.length > 3
}

function canRun() {
  return typeof window !== 'undefined' && !isGuestPage() && Boolean(getHouseId())
}

// Singleton reactive state
const deviceId = ref('')
const support = ref({ state: 'unsupported', message: '' })
const configured = ref(null) // null until the server has answered
const serverUnavailable = ref(false) // the Functions app has no push endpoints yet
const publicKey = ref(null)
const subscribed = ref(false)
const busy = ref(false)
const error = ref(null)
const testResult = ref(null) // { ok, message } from the last test
const preferences = ref(defaultPreferences())

let initPromise = null
let workerRegistered = false
// Preference saves run one at a time, so two quick toggles cannot arrive at the server out of order.
let preferenceQueue = Promise.resolve()

function refreshSupport() {
  if (typeof window === 'undefined') return
  support.value = getPushSupport(detectEnvironment(window))
}

function describeError(failure, fallback) {
  return failure && failure.message ? failure.message : fallback
}

// The service worker's registration once it is active, or null if this page never registered one.
async function getActiveRegistration() {
  if (!workerRegistered) return null
  return navigator.serviceWorker.ready
}

// A local subscription the server has never heard of is left alone: turning notifications on reuses it.
async function readExistingSubscription() {
  const active = await getActiveRegistration()
  if (!active) return null
  return active.pushManager.getSubscription()
}

async function adoptServerState(existingSubscription) {
  if (!existingSubscription) {
    subscribed.value = false
    return
  }

  const state = await pushApi.getPushSubscription(deviceId.value)
  subscribed.value = state.subscribed
  if (state.subscribed && state.preferences) {
    preferences.value = normalisePreferences(state.preferences)
    writeStorage(PREFERENCES_KEY, JSON.stringify(preferences.value))
  }
}

async function runInit() {
  deviceId.value = loadDeviceId()
  preferences.value = loadPreferences()
  refreshSupport()

  if (!canRun()) return

  try {
    const config = await pushApi.getPushConfig()
    configured.value = config.configured
    serverUnavailable.value = Boolean(config.unavailable)
    publicKey.value = config.publicKey
  } catch (failure) {
    console.error('Failed to load the push setup:', failure)
    error.value = 'Could not check whether notifications are set up on the server.'
  }

  // Only a device that can do push, and has not blocked it, gets a service worker. A Safari tab on iPhone cannot, and
  // says why. A blocked device cannot be asked again from the page (the person has to allow it in the device's own
  // settings, after which the page is reloaded), so nothing is registered for it. It still asks the server whether
  // this device is subscribed, so a device that was blocked after subscribing can be turned off.
  if (support.value.state === 'denied') {
    try {
      await adoptServerState(true)
    } catch (failure) {
      console.error('Failed to check this device\'s notifications:', failure)
    }
    return
  }
  if (support.value.state !== 'ready') return

  try {
    await navigator.serviceWorker.register(`${import.meta.env.BASE_URL}sw.js`)
    workerRegistered = true
  } catch (failure) {
    console.error('Failed to register the service worker:', failure)
    error.value = 'Could not start the notification service on this device.'
    return
  }

  try {
    await adoptServerState(await readExistingSubscription())
  } catch (failure) {
    console.error('Failed to check this device\'s notifications:', failure)
    error.value = 'Could not check whether notifications are on for this device.'
  }
}

// Safe to call any number of times: the work runs once per page load.
function init() {
  if (!initPromise) {
    initPromise = runInit().catch((failure) => {
      console.error('Notification setup failed:', failure)
      error.value = describeError(failure, 'Notification setup failed.')
    })
  }
  return initPromise
}

// Turns notifications on for this device. MUST be called straight from a click handler: the permission prompt is
// shown only for a user gesture, so nothing may be awaited before Notification.requestPermission().
async function enable() {
  if (busy.value) return
  busy.value = true
  error.value = null
  testResult.value = null

  try {
    if (!canRun() || support.value.state === 'unsupported' || support.value.state === 'needs-install') return
    if (typeof Notification === 'undefined') return

    const permission = await Notification.requestPermission()
    refreshSupport()
    if (permission === 'denied') {
      error.value = 'Notifications are blocked for this app. Allow them in your device\'s settings, then try again.'
      return
    }
    if (permission !== 'granted') {
      error.value = 'Notifications were not allowed, so nothing has been turned on.'
      return
    }

    await init()
    if (!publicKey.value) {
      const config = await pushApi.getPushConfig()
      configured.value = config.configured
      serverUnavailable.value = Boolean(config.unavailable)
      publicKey.value = config.publicKey
    }
    if (!configured.value || !publicKey.value) {
      error.value = 'The server is not set up for notifications yet.'
      return
    }

    const active = await getActiveRegistration()
    if (!active) {
      error.value = 'The notification service is not running on this device.'
      return
    }

    const serverKey = urlBase64ToUint8Array(publicKey.value)
    let subscription = await active.pushManager.getSubscription()
    let createdHere = false

    // subscribe() throws if a subscription made with another key exists, which happens if the server's keys changed.
    if (subscription && !applicationServerKeysMatch(subscription.options && subscription.options.applicationServerKey, serverKey)) {
      await subscription.unsubscribe()
      subscription = null
    }
    if (!subscription) {
      subscription = await active.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: serverKey })
      createdHere = true
    }

    try {
      await pushApi.savePushSubscription(
        deviceId.value,
        describeDevice(navigator.userAgent, navigator),
        subscriptionToPayload(subscription),
        preferences.value
      )
    } catch (failure) {
      // Do not leave a subscription the server does not know about.
      if (createdHere) {
        try { await subscription.unsubscribe() } catch (unsubscribeFailure) { /* nothing more to do */ }
      }
      throw failure
    }

    subscribed.value = true
  } catch (failure) {
    console.error('Failed to turn notifications on:', failure)
    error.value = describeError(failure, 'Could not turn notifications on.')
  } finally {
    busy.value = false
  }
}

// Removes this device's subscription from the server, then from the browser. If the server cannot be reached the
// device stays subscribed, so the two never disagree.
async function disable() {
  if (busy.value) return
  busy.value = true
  error.value = null
  testResult.value = null

  try {
    if (!canRun()) return

    await pushApi.deletePushSubscription(deviceId.value)

    const subscription = await readExistingSubscription()
    if (subscription) await subscription.unsubscribe()

    subscribed.value = false
  } catch (failure) {
    console.error('Failed to turn notifications off:', failure)
    error.value = describeError(failure, 'Could not turn notifications off.')
  } finally {
    busy.value = false
  }
}

// The server has dropped this device (410): drop the browser's copy too, so turning on again starts clean.
async function forgetLocalSubscription() {
  subscribed.value = false
  try {
    const subscription = await readExistingSubscription()
    if (subscription) await subscription.unsubscribe()
  } catch (failure) {
    console.error('Failed to remove the old subscription:', failure)
  }
}

// Asks the server to push a test to this device. The answer is in testResult, { ok, message }.
async function sendTest() {
  if (busy.value) return
  busy.value = true
  error.value = null
  testResult.value = null

  try {
    if (!canRun()) return

    const result = await pushApi.sendPushTest(deviceId.value)
    testResult.value = { ok: result.ok, message: result.message }

    if (result.removed) await forgetLocalSubscription()
    if (result.notSubscribed) subscribed.value = false
  } finally {
    busy.value = false
  }
}

// Replaces this device's choices with `after`. It always changes the local copy; while subscribed it is also sent to
// the server (one request whatever number of types changed), and the types it changed are put back if the server
// refuses it, so the switches never show what the server does not have. Only the changed types are put back: a later
// choice made while this one was in flight is left alone.
function applyPreferences(after) {
  const before = preferences.value
  const changedIds = Object.keys(after.types).filter(id => after.types[id] !== before.types[id])
  if (changedIds.length === 0) return Promise.resolve()

  preferences.value = after
  writeStorage(PREFERENCES_KEY, JSON.stringify(after))

  if (!subscribed.value || !canRun()) return Promise.resolve()

  preferenceQueue = preferenceQueue.then(async () => {
    try {
      const result = await pushApi.savePushPreferences(deviceId.value, preferences.value)
      if (!result.subscribed) {
        // The server has no subscription for this device: keep the choice and send it when notifications are on again.
        subscribed.value = false
      }
      error.value = null
    } catch (failure) {
      console.error('Failed to save the notification choices:', failure)
      const restored = { types: { ...preferences.value.types } }
      for (const id of changedIds) restored.types[id] = before.types[id]
      preferences.value = restored
      writeStorage(PREFERENCES_KEY, JSON.stringify(restored))
      error.value = 'Could not save that choice. It has been put back.'
    }
  })
  return preferenceQueue
}

// Sets one kind on or off for this device.
function setTypeEnabled(id, enabled) {
  return applyPreferences(withTypeEnabled(preferences.value, id, enabled))
}

// Sets every kind in a group on or off for this device, as one change.
function setGroupEnabled(groupId, enabled) {
  return applyPreferences(withGroupEnabled(preferences.value, groupId, enabled))
}

export function usePushNotifications() {
  return {
    deviceId,
    support,
    configured,
    serverUnavailable,
    subscribed,
    busy,
    error,
    testResult,
    preferences,
    init,
    enable,
    disable,
    sendTest,
    setTypeEnabled,
    setGroupEnabled
  }
}
