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

export const batteryApi = {
  async getRules() {
    try {
      const houseId = getCurrentHouseId()
      const response = await fetch(`${API_BASE_URL}/battery-rules?houseId=${houseId}`, {
        headers: getApiHeaders()
      })

      if (!response.ok) {
        throw new Error(`Failed to fetch battery rules: ${response.statusText}`)
      }

      return await response.json()
    } catch (error) {
      console.error('Error fetching battery rules:', error)
      reportApiError('Failed to load battery rules')
      throw error
    }
  },

  async setRules(rules) {
    try {
      const houseId = getCurrentHouseId()
      const response = await fetch(`${API_BASE_URL}/battery-rules?houseId=${houseId}`, {
        method: 'POST',
        headers: getApiHeaders(),
        body: JSON.stringify(rules)
      })

      if (!response.ok) {
        throw new Error(`Failed to save battery rules: ${response.statusText}`)
      }

      return await response.json()
    } catch (error) {
      console.error('Error saving battery rules:', error)
      reportApiError('Failed to save battery rules')
      throw error
    }
  },

  async getPricing(date) {
    try {
      const houseId = getCurrentHouseId()
      const response = await fetch(`${API_BASE_URL}/battery-pricing?houseId=${houseId}&date=${date}`, {
        headers: getApiHeaders()
      })

      if (!response.ok) {
        throw new Error(`Failed to fetch battery pricing: ${response.statusText}`)
      }

      return await response.json()
    } catch (error) {
      console.error('Error fetching battery pricing:', error)
      reportApiError('Failed to load energy pricing')
      throw error
    }
  },

  async setBatteryState(state) {
    try {
      const houseId = getCurrentHouseId()
      const response = await fetch(`${API_BASE_URL}/battery-state?houseId=${houseId}`, {
        method: 'POST',
        headers: getApiHeaders(),
        body: JSON.stringify(state)
      })

      if (!response.ok) {
        throw new Error(`Failed to save battery state: ${response.statusText}`)
      }

      return await response.json()
    } catch (error) {
      console.error('Error saving battery state:', error)
      reportApiError('Failed to save battery state')
      throw error
    }
  },

  async getHistory(date) {
    try {
      const houseId = getCurrentHouseId()
      const response = await fetch(`${API_BASE_URL}/battery-history?houseId=${houseId}&date=${date}`, {
        headers: getApiHeaders()
      })

      if (!response.ok) {
        throw new Error(`Failed to fetch battery history: ${response.statusText}`)
      }

      return await response.json()
    } catch (error) {
      console.error('Error fetching battery history:', error)
      reportApiError('Failed to load battery history')
      throw error
    }
  },

  async startPowerMonitor() {
    try {
      const houseId = getCurrentHouseId()
      const response = await fetch(`${API_BASE_URL}/power-monitor/start?houseId=${houseId}`, {
        method: 'POST',
        headers: getApiHeaders()
      })

      if (!response.ok) {
        throw new Error(`Failed to start power monitor: ${response.statusText}`)
      }

      return await response.json()
    } catch (error) {
      console.error('Error starting power monitor:', error)
      reportApiError('Failed to start power monitor')
      throw error
    }
  },

  async requestBackfill(date) {
    try {
      const houseId = getCurrentHouseId()
      const response = await fetch(`${API_BASE_URL}/battery-history-backfill?houseId=${houseId}&date=${date}`, {
        method: 'POST',
        headers: getApiHeaders()
      })

      if (!response.ok) {
        throw new Error(`Failed to request battery history backfill: ${response.statusText}`)
      }

      return await response.json()
    } catch (error) {
      console.error('Error requesting battery history backfill:', error)
      reportApiError('Failed to request history backfill')
      throw error
    }
  },

  async getEnergyHistory(date) {
    try {
      const houseId = getCurrentHouseId()
      const response = await fetch(`${API_BASE_URL}/energy-history?houseId=${houseId}&date=${date}`, {
        headers: getApiHeaders()
      })

      if (!response.ok) {
        throw new Error(`Failed to fetch energy history: ${response.statusText}`)
      }

      return await response.json()
    } catch (error) {
      console.error('Error fetching energy history:', error)
      reportApiError('Failed to load energy history')
      throw error
    }
  },

  async getEnergyHistoryRange(fromDate, toDate) {
    try {
      const houseId = getCurrentHouseId()
      const response = await fetch(`${API_BASE_URL}/energy-history-range?houseId=${houseId}&fromDate=${fromDate}&toDate=${toDate}`, {
        headers: getApiHeaders()
      })

      if (!response.ok) {
        throw new Error(`Failed to fetch energy history range: ${response.statusText}`)
      }

      return await response.json()
    } catch (error) {
      console.error('Error fetching energy history range:', error)
      reportApiError('Failed to load energy history range')
      throw error
    }
  },

  // Axle VPP grid events overlapping [from, to] (ISO 8601 UTC instants, both optional: the API defaults to
  // 31 days ago → 2 days ahead), ordered by start. Returns { events: [{ start, end, direction, optedOut,
  // firstSeen, updatedAt }] }. A 404 means the Functions app does not have the endpoint yet, which is not worth
  // an error toast on every battery page load, so it reads as no events.
  async getVppEvents(from, to) {
    try {
      const houseId = getCurrentHouseId()
      let url = `${API_BASE_URL}/vpp-events?houseId=${houseId}`
      if (from) url += `&from=${encodeURIComponent(from)}`
      if (to) url += `&to=${encodeURIComponent(to)}`
      const response = await fetch(url, {
        headers: getApiHeaders()
      })

      if (response.status === 404) {
        return { events: [] }
      }

      if (!response.ok) {
        throw new Error(`Failed to fetch VPP events: ${response.statusText}`)
      }

      return await response.json()
    } catch (error) {
      console.error('Error fetching VPP events:', error)
      reportApiError('Failed to load VPP events')
      throw error
    }
  },

  // Per-hour upsert for a single day. Used by the manual-import page to push
  // a reconstructed 24-hour set. Hours not in the array are left untouched.
  async replaceEnergyHistoryDay(date, points) {
    try {
      const houseId = getCurrentHouseId()
      const response = await fetch(`${API_BASE_URL}/energy-history-replace?houseId=${houseId}&date=${date}`, {
        method: 'POST',
        headers: getApiHeaders(),
        body: JSON.stringify(points)
      })

      if (!response.ok) {
        throw new Error(`Failed to save energy history: ${response.statusText}`)
      }

      return await response.json()
    } catch (error) {
      console.error('Error saving energy history:', error)
      reportApiError('Failed to save energy history')
      throw error
    }
  },

  async requestEnergyBackfill(date) {
    try {
      const houseId = getCurrentHouseId()
      const response = await fetch(`${API_BASE_URL}/energy-history-backfill?houseId=${houseId}&date=${date}`, {
        method: 'POST',
        headers: getApiHeaders()
      })

      if (!response.ok) {
        throw new Error(`Failed to request energy history backfill: ${response.statusText}`)
      }

      return await response.json()
    } catch (error) {
      console.error('Error requesting energy history backfill:', error)
      reportApiError('Failed to request energy backfill')
      throw error
    }
  },

  async requestEnergyBackfillRange(fromDate, toDate) {
    try {
      const houseId = getCurrentHouseId()
      const response = await fetch(`${API_BASE_URL}/energy-history-backfill?houseId=${houseId}&fromDate=${fromDate}&toDate=${toDate}`, {
        method: 'POST',
        headers: getApiHeaders()
      })

      if (!response.ok) {
        throw new Error(`Failed to request energy history backfill: ${response.statusText}`)
      }

      return await response.json()
    } catch (error) {
      console.error('Error requesting energy history backfill range:', error)
      reportApiError('Failed to request energy backfill')
      throw error
    }
  },

  // Preferred over requestEnergyBackfillRange: sends the exact list of dates
  // the caller wants backfilled, so the daemon only evaluates those dates
  // rather than every date in [first, last] (which used to amplify damage
  // when a few scattered gaps existed).
  async requestEnergyBackfillDates(dates) {
    if (!dates || dates.length === 0) return null
    try {
      const houseId = getCurrentHouseId()
      const response = await fetch(`${API_BASE_URL}/energy-history-backfill?houseId=${houseId}`, {
        method: 'POST',
        headers: getApiHeaders(),
        body: JSON.stringify({ dates })
      })

      if (!response.ok) {
        throw new Error(`Failed to request energy history backfill: ${response.statusText}`)
      }

      return await response.json()
    } catch (error) {
      console.error('Error requesting energy history backfill dates:', error)
      reportApiError('Failed to request energy backfill')
      throw error
    }
  }
}
