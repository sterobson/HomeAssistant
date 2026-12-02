import { getHouseId } from '../utils/cookies.js'
import { reportApiError } from '../composables/useApiErrors.js'

// The battery health figures the house app works out each night (2026-12-02). Built like batteryPlanApi.js: house ID from
// the cookie, the same base URL and auth headers.

const API_BASE_URL = import.meta.env.VITE_API_URL || 'http://localhost:7071/api'
const FUNCTION_KEY = import.meta.env.VITE_FUNCTION_KEY || ''
const LOCALHOST_KEY = import.meta.env.VITE_LOCALHOST_KEY || ''

function getApiHeaders() {
  const headers = { 'Content-Type': 'application/json' }
  if (API_BASE_URL.includes('localhost')) {
    if (LOCALHOST_KEY) headers['X-Localhost-Key'] = LOCALHOST_KEY
  } else if (FUNCTION_KEY) {
    headers['x-functions-key'] = FUNCTION_KEY
  }
  return headers
}

export const batteryHealthApi = {
  // { days: [{ date, chargedKwh, dischargedKwh, fullCycles, ... , samples }], summary } for the house, or null when the
  // Functions app does not have the endpoint yet (404), which shows as "no figures yet" without an error toast.
  async get() {
    try {
      const houseId = getHouseId()
      if (!houseId) throw new Error('House ID not set. Please configure your House ID first.')
      const response = await fetch(`${API_BASE_URL}/battery-health?houseId=${houseId}`, { headers: getApiHeaders() })
      if (response.status === 404) return null
      if (!response.ok) throw new Error(`Failed to fetch battery health: ${response.statusText}`)
      return await response.json()
    } catch (error) {
      console.error('Error fetching battery health:', error)
      reportApiError('Failed to load battery health')
      throw error
    }
  }
}
