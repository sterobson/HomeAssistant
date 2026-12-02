import { getHouseId } from '../utils/cookies.js'
import { reportApiError } from '../composables/useApiErrors.js'

// What the battery controller decided and the plan it is following for the next VPP event. Kept apart from
// batteryApi.js, but built the same way: house ID from the cookie, the same base URL and auth headers.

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

export const batteryPlanApi = {
  // The prediction the NetDaemon app kept for one local day ('YYYY-MM-DD'), for the forecast-vs-actual recap on a past
  // day: { date, madeAt, points: [<the projection's hourly points>] }, or null when none was kept (204), or the
  // Functions app does not have the endpoint yet (404). Neither shows an error toast: "no prediction" is a normal answer.
  async getForecastSnapshot(dateKey) {
    try {
      const houseId = getCurrentHouseId()
      const response = await fetch(
        `${API_BASE_URL}/battery-forecast-snapshots?houseId=${houseId}&date=${encodeURIComponent(dateKey)}`,
        { headers: getApiHeaders() }
      )

      if (response.status === 204 || response.status === 404) {
        return null
      }

      if (!response.ok) {
        throw new Error(`Failed to fetch the forecast snapshot: ${response.statusText}`)
      }

      const text = await response.text()
      return text ? JSON.parse(text) : null
    } catch (error) {
      console.error('Error fetching the forecast snapshot:', error)
      throw error
    }
  },

  // The battery controller's decisions in [from, to] (ISO 8601 UTC instants; the window may be at most 40 days),
  // oldest first: { decisions: [{ at, state, cause, reason, zoneRuleId, vppEventStart, batteryPercent }] }. The first
  // may be from before `from`: it is what was in force when the window opened. A 404 means the Functions app does not
  // have the endpoint yet, so it reads as no decisions, without an error toast.
  async getDecisions(from, to) {
    try {
      const houseId = getCurrentHouseId()
      let url = `${API_BASE_URL}/battery-decisions?houseId=${houseId}`
      if (from) url += `&from=${encodeURIComponent(from)}`
      if (to) url += `&to=${encodeURIComponent(to)}`
      const response = await fetch(url, {
        headers: getApiHeaders()
      })

      if (response.status === 404) {
        return { decisions: [] }
      }

      if (!response.ok) {
        throw new Error(`Failed to fetch battery decisions: ${response.statusText}`)
      }

      return await response.json()
    } catch (error) {
      console.error('Error fetching battery decisions:', error)
      reportApiError('Failed to load what the battery did')
      throw error
    }
  },

  // The controller's current plan for the next VPP export event, or null when there is none (204), or the
  // Functions app does not have the endpoint yet (404, no toast):
  // { generatedAt, event: { start, end, direction, optedOut, cancelled, ... } | null,
  //   points: [{ at, reservePercent, holdPercent }] }, sampled every 15 minutes from now to the event's start,
  //   plus (since 2026-12-01) the Auto plan's `slots: [{ at, hours, action, socPercent, solarKwh, loadKwh, importKwh,
  //   exportKwh, clippedKwh, reason }]`, every half hour from now to the end of tomorrow (utils/autoPlan.js).
  //   A 204 drops both, so the app must send a body whenever there are slots.
  async getPlan() {
    try {
      const houseId = getCurrentHouseId()
      const response = await fetch(`${API_BASE_URL}/battery-plan?houseId=${houseId}`, {
        headers: getApiHeaders()
      })

      if (response.status === 204 || response.status === 404) {
        return null
      }

      if (!response.ok) {
        throw new Error(`Failed to fetch battery plan: ${response.statusText}`)
      }

      const text = await response.text()
      return text ? JSON.parse(text) : null
    } catch (error) {
      console.error('Error fetching battery plan:', error)
      reportApiError('Failed to load the VPP plan')
      throw error
    }
  }
}
