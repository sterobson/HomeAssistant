import { ref, computed, watch } from 'vue'
import { appReleaseApi } from '../services/appReleaseApi.js'
import { getHouseId } from '../utils/cookies.js'
import { readWatchdog } from '../utils/addonWatchdog.js'
import { applyProgressEvent, deriveUpdateState, serverNowMs } from '../utils/updateProgress.js'

// The last `app-release/update-status` answer (latest release, what the house app reports running, the record of the
// last update request), the browser's clock when it arrived, and a ticking clock so waiting states can time out.
const updateStatus = ref(null)
const fetchedAtMs = ref(null)
const nowMs = ref(Date.now())
const loading = ref(false)
const requesting = ref(false)
const requestError = ref(null)

// While an update is going on the page asks again every few seconds, so a lost `update-progress` event only delays the picture.
// An update that looks stuck is asked about more slowly: the house app may still turn up, and a page left open should show it.
const WATCH_INTERVAL_MS = 5000
const STUCK_WATCH_INTERVAL_MS = 30000
const STUCK_KINDS = ['not-acknowledged', 'stalled', 'not-back']
let tickTimer = null
let watchTimer = null
let watchIntervalMs = 0

function formatVersion(version) {
  if (!version || version.length !== 14) return version || 'Unknown'

  const year = version.substring(0, 4)
  const month = version.substring(4, 6)
  const day = version.substring(6, 8)
  const hour = version.substring(8, 10)
  const minute = version.substring(10, 12)
  const second = version.substring(12, 14)

  const date = new Date(`${year}-${month}-${day}T${hour}:${minute}:${second}Z`)
  return date.toLocaleString()
}

const serverNow = computed(() => serverNowMs(updateStatus.value, fetchedAtMs.value, nowMs.value))
const state = computed(() => deriveUpdateState(updateStatus.value, serverNow.value, formatVersion))

const runningVersion = computed(() => updateStatus.value?.running?.version || null)
const runningReportedAt = computed(() => updateStatus.value?.running?.reportedAt || null)
// The add-on's watchdog as the app reported it: true, false, or null when it has not said (an older app).
const addonWatchdog = computed(() => readWatchdog(updateStatus.value?.running))
const latestVersion = computed(() => updateStatus.value?.latest || null)

function startWatching(intervalMs) {
  if (!tickTimer) {
    tickTimer = setInterval(() => { nowMs.value = Date.now() }, 1000)
  }
  if (watchTimer && watchIntervalMs !== intervalMs) {
    clearInterval(watchTimer)
    watchTimer = null
  }
  if (!watchTimer) {
    watchIntervalMs = intervalMs
    watchTimer = setInterval(() => { refresh({ quiet: true }) }, intervalMs)
  }
}

function stopWatching() {
  if (tickTimer) clearInterval(tickTimer)
  if (watchTimer) clearInterval(watchTimer)
  tickTimer = null
  watchTimer = null
}

// 0 = not watching; otherwise how often to ask
const watchMode = computed(() => {
  if (requesting.value || state.value.inFlight) return WATCH_INTERVAL_MS
  if (STUCK_KINDS.includes(state.value.kind)) return STUCK_WATCH_INTERVAL_MS
  return 0
})

watch(watchMode, (intervalMs) => {
  if (intervalMs > 0) startWatching(intervalMs)
  else stopWatching()
})

function remember(status) {
  updateStatus.value = status
  fetchedAtMs.value = Date.now()
  nowMs.value = Date.now()
}

async function refresh({ quiet = false } = {}) {
  if (!getHouseId()) {
    updateStatus.value = null
    fetchedAtMs.value = null
    return
  }

  if (!quiet) loading.value = true
  try {
    let status = await appReleaseApi.getUpdateStatus({ quiet })

    if (!status) {
      // A Functions app from before update progress was recorded: all it can say is what is running and what is latest.
      const [latestResult, runningResult] = await Promise.all([
        appReleaseApi.getLatestVersion(),
        appReleaseApi.getRunningVersion()
      ])
      status = {
        serverTime: null,
        latest: latestResult.version || null,
        desired: null,
        running: runningResult,
        update: null
      }
    }

    remember(status)
  } catch (error) {
    console.error('Failed to refresh app update state:', error)
  } finally {
    loading.value = false
  }
}

async function requestUpdate() {
  const latest = latestVersion.value
  if (!latest || requesting.value) return

  requesting.value = true
  requestError.value = null
  try {
    await appReleaseApi.requestUpdate(latest)
    // The Functions app has written the request down; show what it says rather than assuming.
    await refresh({ quiet: true })
  } catch (error) {
    console.error('Failed to request update:', error)
    requestError.value = 'The update could not be requested. Check your connection and try again.'
  } finally {
    requesting.value = false
  }
}

// A `version-report` event: the house app said what it is running (at start-up, or every few hours).
function handleVersionReport(data) {
  if (!data?.version || !updateStatus.value) return

  updateStatus.value = {
    ...updateStatus.value,
    running: {
      ...updateStatus.value.running,
      version: data.version,
      reportedAt: new Date().toISOString(),
      // Each report replaces the last, so an app that does not send these clears them.
      watchdog: readWatchdog(data) ?? undefined,
      boot: data.boot ?? undefined,
      filesReplaced: data.filesReplaced === true ? true : undefined,
      diskVersion: data.diskVersion ?? undefined
    }
  }

  // The Functions app marks the update as running at the same time; ask what it says.
  refresh({ quiet: true })
}

// An `update-progress` event: the house app (or the Functions app) moved the update on.
function handleProgressEvent(data) {
  if (!data?.version || !data.stage) return

  const next = applyProgressEvent(updateStatus.value, data)
  if (next === updateStatus.value) {
    // Not the request this page knows about (made from another device): load it.
    refresh({ quiet: true })
    return
  }
  updateStatus.value = next
}

export function useAppUpdate() {
  return {
    runningVersion,
    runningReportedAt,
    addonWatchdog,
    latestVersion,
    loading,
    state,
    requesting,
    requestError,
    formatVersion,
    refresh,
    requestUpdate,
    handleVersionReport,
    handleProgressEvent
  }
}
