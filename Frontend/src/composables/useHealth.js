import { ref, computed } from 'vue'
import { evaluateHealth, summariseHealth } from '../utils/health.js'
import { loadHealthSnapshot } from '../services/healthApi.js'
import { getHouseId } from '../utils/cookies.js'

// The status page's data and the menu's red dot, as one singleton so the dot and the page agree and the site asks the
// Functions app once, not once for each. The rules are in utils/health.js; this only fetches and keeps time.
//
// Two clocks drive it, and they are different on purpose:
//  - The SNAPSHOT is fetched again (a) when the page or the app asks (`refresh`), (b) every FETCH_EVERY_MS, and (c) when
//    the tab becomes visible again or a SignalR event arrives (the status page calls `refresh` from those).
//  - The ROWS are judged again every TICK_MS against the clock without fetching anything. A dead house app sends no
//    events, so nothing would ever prompt a re-judgement: the data would simply age, and "last reading 4 min ago" has to
//    turn into "47 min ago" and red by itself.

const FETCH_EVERY_MS = 5 * 60 * 1000
const TICK_MS = 30 * 1000
// A refresh asked for within this long of the last one is skipped, so a burst of events costs one fetch.
const MIN_GAP_MS = 5 * 1000

const snapshot = ref(null)
const fetchedAt = ref(null)
const now = ref(new Date())
const loading = ref(false)

let started = false
let fetchTimer = null
let tickTimer = null
let inFlight = null
let startedForHouse = null

const rows = computed(() => (snapshot.value ? evaluateHealth(snapshot.value, now.value) : []))
const summary = computed(() => summariseHealth(rows.value))
const needsAttention = computed(() => snapshot.value !== null && summary.value.needsAttention)

/**
 * Fetch the snapshot. Concurrent calls share one request; a call soon after the last returns without fetching unless
 * `force` is set. Never throws.
 */
async function refresh({ force = false } = {}) {
  if (!getHouseId()) {
    snapshot.value = null
    fetchedAt.value = null
    return
  }
  if (inFlight) return inFlight
  if (!force && fetchedAt.value && Date.now() - fetchedAt.value.getTime() < MIN_GAP_MS) return

  loading.value = true
  inFlight = (async () => {
    try {
      const at = new Date()
      const next = await loadHealthSnapshot(at)
      if (next) {
        snapshot.value = next
        fetchedAt.value = at
        now.value = new Date()
      }
    } catch (error) {
      console.error('Failed to load the status snapshot:', error)
    } finally {
      loading.value = false
      inFlight = null
    }
  })()
  return inFlight
}

/** Start the two clocks. Safe to call more than once; a changed house ID starts over. */
function start() {
  const houseId = getHouseId()
  if (started && startedForHouse === houseId) return
  stop()
  if (!houseId) return

  started = true
  startedForHouse = houseId
  snapshot.value = null
  fetchedAt.value = null
  refresh({ force: true })
  fetchTimer = setInterval(() => refresh({ force: true }), FETCH_EVERY_MS)
  tickTimer = setInterval(() => { now.value = new Date() }, TICK_MS)
}

function stop() {
  if (fetchTimer) clearInterval(fetchTimer)
  if (tickTimer) clearInterval(tickTimer)
  fetchTimer = null
  tickTimer = null
  started = false
  startedForHouse = null
}

export function useHealth() {
  return { snapshot, fetchedAt, now, loading, rows, summary, needsAttention, refresh, start, stop }
}
