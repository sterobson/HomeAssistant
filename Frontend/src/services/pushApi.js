import { getHouseId } from '../utils/cookies.js'
import { describePushTestResponse, subscribeFailureMessage } from '../utils/pushNotifications.js'

const API_BASE_URL = import.meta.env.VITE_API_URL || 'http://localhost:7071/api'
const FUNCTION_KEY = import.meta.env.VITE_FUNCTION_KEY || ''
const LOCALHOST_KEY = import.meta.env.VITE_LOCALHOST_KEY || ''

function getCurrentHouseId() {
  const houseId = getHouseId()
  if (!houseId) {
    throw new Error('House ID not set. Please configure your House ID first.')
  }
  return houseId
}

function getApiHeaders() {
  const headers = {
    'Content-Type': 'application/json'
  }

  if (API_BASE_URL.includes('localhost')) {
    if (LOCALHOST_KEY) {
      headers['X-Localhost-Key'] = LOCALHOST_KEY
    }
  } else {
    if (FUNCTION_KEY) {
      headers['x-functions-key'] = FUNCTION_KEY
    }
  }

  return headers
}

// The body of a response as an object, or null when it has none or is not JSON.
async function readJson(response) {
  try {
    return await response.json()
  } catch (error) {
    return null
  }
}

function subscriptionUrl(houseId, deviceId) {
  const query = `houseId=${encodeURIComponent(houseId)}&deviceId=${encodeURIComponent(deviceId)}`
  return `${API_BASE_URL}/push-subscription?${query}`
}

// Web Push for the house: a device's subscription, which kinds of notification it wants, and a test. The server
// never returns a subscription's endpoint or keys. Failures the page can explain itself (no such device, server not
// set up) come back as values; anything else throws, and the caller shows it next to the control that was used
// rather than in the error bar, since these calls are only ever made from the Notifications settings.
export const pushApi = {
  // { configured, publicKey }, plus unavailable: true when the Functions app does not have the endpoint yet (404),
  // which is not worth an error. Does not need a house.
  async getPushConfig() {
    const response = await fetch(`${API_BASE_URL}/push-config`, { headers: getApiHeaders() })

    if (response.status === 404) {
      return { configured: false, publicKey: null, unavailable: true }
    }

    if (!response.ok) {
      throw new Error(`Failed to load notification setup: ${response.statusText || response.status}`)
    }

    const config = await response.json()
    return { configured: Boolean(config && config.configured), publicKey: (config && config.publicKey) || null }
  },

  // { subscribed, preferences }: preferences is { types } or null. A 404 reads as not subscribed.
  async getPushSubscription(deviceId) {
    const houseId = getCurrentHouseId()
    const response = await fetch(subscriptionUrl(houseId, deviceId), { headers: getApiHeaders() })

    if (response.status === 404) {
      return { subscribed: false, preferences: null }
    }

    if (!response.ok) {
      throw new Error(`Failed to check notifications: ${response.statusText || response.status}`)
    }

    const body = await response.json()
    return { subscribed: Boolean(body && body.subscribed), preferences: (body && body.preferences) || null }
  },

  // `subscription` is { endpoint, keys: { p256dh, auth } } (subscriptionToPayload); `preferences` is { types }.
  async savePushSubscription(deviceId, label, subscription, preferences) {
    const houseId = getCurrentHouseId()
    const response = await fetch(`${API_BASE_URL}/push-subscription?houseId=${encodeURIComponent(houseId)}`, {
      method: 'POST',
      headers: getApiHeaders(),
      body: JSON.stringify({ deviceId, label, subscription, preferences })
    })

    // 409 is a house with too many subscribed devices; the message says so rather than showing a status text.
    if (!response.ok) {
      throw new Error(subscribeFailureMessage(response.status))
    }
  },

  // { subscribed: true } once saved, or { subscribed: false } when the server has no subscription for this device
  // (404): the caller keeps the choice locally and sends it when notifications are next turned on.
  async savePushPreferences(deviceId, preferences) {
    const houseId = getCurrentHouseId()
    const response = await fetch(`${API_BASE_URL}/push-preferences?houseId=${encodeURIComponent(houseId)}`, {
      method: 'POST',
      headers: getApiHeaders(),
      body: JSON.stringify({ deviceId, preferences })
    })

    if (response.status === 404) {
      return { subscribed: false }
    }

    if (!response.ok) {
      throw new Error(`Failed to save notification choices: ${response.statusText || response.status}`)
    }

    return { subscribed: true }
  },

  // A 404 means there was nothing to remove, which is what was wanted.
  async deletePushSubscription(deviceId) {
    const houseId = getCurrentHouseId()
    const response = await fetch(subscriptionUrl(houseId, deviceId), {
      method: 'DELETE',
      headers: getApiHeaders()
    })

    if (!response.ok && response.status !== 404) {
      throw new Error(`Failed to turn notifications off: ${response.statusText || response.status}`)
    }
  },

  // Asks the server to push a test to this device. Never throws: { ok, message, notSubscribed, removed }, where
  // notSubscribed means the server does not know this device, and removed that the push service says the
  // subscription is gone and the server has deleted it.
  async sendPushTest(deviceId) {
    let houseId
    try {
      houseId = getCurrentHouseId()
    } catch (error) {
      return { ok: false, message: error.message, notSubscribed: false, removed: false }
    }

    try {
      const response = await fetch(`${API_BASE_URL}/push-test?houseId=${encodeURIComponent(houseId)}`, {
        method: 'POST',
        headers: getApiHeaders(),
        body: JSON.stringify({ deviceId })
      })
      return describePushTestResponse(response.status, await readJson(response))
    } catch (error) {
      console.error('Error sending test notification:', error)
      return { ok: false, message: 'Could not reach the server to send the test.', notSubscribed: false, removed: false }
    }
  }
}
