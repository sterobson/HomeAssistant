// Everything the status page reads, in one place, as a snapshot for utils/health.js.
//
// Unlike the other services this NEVER shows an error toast: a source that cannot be read is a grey row on the status
// page, not a banner across every page (a house with no Axle or no battery would otherwise complain on each refresh).
// Each source comes back as { state: 'ok', data } | { state: 'absent' } | { state: 'failed' }.

import { getHouseId } from '../utils/cookies.js'
import { okSource, absentSource, failedSource } from '../utils/health.js'
import { wallClock } from '../utils/vppEvents.js'
import { dateKeyPlus } from '../utils/projection.js'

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

/**
 * GET one endpoint, as a source. 204 and 404 are "absent" (nothing there, or an older Functions app without the
 * endpoint); anything else that is not OK, and a network error, is "failed".
 */
async function read(path, query = {}) {
  const params = new URLSearchParams(query)
  const url = `${API_BASE_URL}/${path}${params.toString() ? `?${params}` : ''}`
  try {
    const response = await fetch(url, { headers: getApiHeaders() })
    if (response.status === 204 || response.status === 404) return absentSource()
    if (!response.ok) return failedSource()
    const text = await response.text()
    if (!text) return absentSource()
    const data = JSON.parse(text)
    return data !== null && typeof data === 'object' ? okSource(data) : failedSource()
  } catch (error) {
    return failedSource()
  }
}

/**
 * Fetch everything. `now` decides which days "today", "tomorrow" and "yesterday" are, in house time.
 * Returns null when there is no house ID (nothing can be asked). The site's own calls never throw.
 */
export async function loadHealthSnapshot(now = new Date()) {
  const houseId = getHouseId()
  if (!houseId) return null

  const house = { houseId }
  const today = wallClock(now).date
  const yesterday = dateKeyPlus(today, -1)
  const tomorrow = dateKeyPlus(today, 1)

  const [
    functionsVersion, latestRelease, running, batteryHistory, energyToday, roomStates, schedules, plan,
    pricingToday, pricingTomorrow, axle, vppEvents
  ] = await Promise.all([
    read('version'),
    read('app-release/latest'),
    read('app-release/running', house),
    read('battery-history', { ...house, date: today }),
    read('energy-history', { ...house, date: today }),
    read('room-states', house),
    read('schedules', house),
    read('battery-plan', house),
    read('battery-pricing', { ...house, date: today }),
    read('battery-pricing', { ...house, date: tomorrow }),
    read('axle-status', house),
    read('vpp-events', house)
  ])

  // Yesterday's energy only matters in the first hours of the day, before today has a point of its own.
  const todayHasPoints = energyToday.state === 'ok' && Array.isArray(energyToday.data.points) && energyToday.data.points.length > 0
  const energyYesterday = todayHasPoints || energyToday.state !== 'ok'
    ? undefined
    : await read('energy-history', { ...house, date: yesterday })

  return {
    functionsVersion, latestRelease, running, batteryHistory, energyToday, energyYesterday, roomStates, schedules,
    plan, pricingToday, pricingTomorrow, axle, vppEvents
  }
}
