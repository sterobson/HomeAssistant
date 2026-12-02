import { getHouseId } from '../utils/cookies.js'
import { reportApiError } from '../composables/useApiErrors.js'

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

// The Axle VPP token the house's NetDaemon app uses. The site can never read a token back: it only sees the
// app's status, and sends a token encrypted to the app's public key (utils/axleToken.js).
export const axleApi = {
  // { publicKey, tokenSource, tokenSetAt, lastPollAt, lastPollOk, lastError, reportedAt, pendingToken }, or null
  // on 404, which means the Functions app does not have the endpoint yet: not worth an error toast.
  async getAxleStatus() {
    try {
      const houseId = getCurrentHouseId()
      const response = await fetch(`${API_BASE_URL}/axle-status?houseId=${encodeURIComponent(houseId)}`, {
        headers: getApiHeaders()
      })

      if (response.status === 404) {
        return null
      }

      if (!response.ok) {
        throw new Error(`Failed to fetch Axle status: ${response.statusText}`)
      }

      return await response.json()
    } catch (error) {
      console.error('Error fetching Axle status:', error)
      reportApiError('Failed to load Axle status')
      throw error
    }
  },

  // `encryptedToken` is base64 RSA-OAEP ciphertext from encryptAxleToken, or '' to remove the token set from
  // this website (the app falls back to its config file's token, if any). Never pass the plain token here.
  async setAxleToken(encryptedToken) {
    try {
      const houseId = getCurrentHouseId()
      const response = await fetch(`${API_BASE_URL}/axle-token?houseId=${encodeURIComponent(houseId)}`, {
        method: 'POST',
        headers: getApiHeaders(),
        body: JSON.stringify({ encryptedToken })
      })

      if (!response.ok) {
        throw new Error(`Failed to save Axle token: ${response.statusText}`)
      }
    } catch (error) {
      // The error never contains the token: only the status text or a network failure.
      console.error('Error saving Axle token:', error)
      reportApiError(encryptedToken ? 'Failed to save Axle token' : 'Failed to remove Axle token')
      throw error
    }
  }
}
