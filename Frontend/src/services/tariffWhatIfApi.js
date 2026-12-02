import { getHouseId } from '../utils/cookies.js'

// The battery page's "Tariff what-if" request (utils/tariffWhatIf.js). Built like batteryScenarioApi.js: the house ID from the
// cookie, the same base URL and auth headers. Asking changes nothing at the house; it only gets a calculation made.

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

export const tariffWhatIfApi = {
  /**
   * Asks the house app to price a month on the other tariffs (`body` is { month, region?, export }). Resolves to the request's id at
   * once; the app's answers come over SignalR as `tariff-whatif-result` messages with the same `requestId`. Rejects (with a
   * `userMessage` where there is a reason to give) if the request could not be sent. Deliberately no error toast: the panel says what
   * went wrong.
   */
  async request(body) {
    const houseId = getHouseId()
    if (!houseId) {
      throw Object.assign(new Error('House ID not set'), { userMessage: 'The house ID is not set' })
    }
    const response = await fetch(`${API_BASE_URL}/tariff-whatif?houseId=${encodeURIComponent(houseId)}`, {
      method: 'POST',
      headers: getApiHeaders(),
      body: JSON.stringify(body)
    })
    if (response.status === 404) {
      throw Object.assign(new Error('Not found'), { userMessage: 'The server does not have the tariff what-if yet' })
    }
    if (!response.ok) throw new Error(`Failed to ask for a tariff what-if: ${response.statusText}`)
    const result = await response.json()
    return result.requestId
  }
}
