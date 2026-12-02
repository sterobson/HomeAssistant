<template>
  <!-- A guest opening a QR code gets the bare view: no header, no menus, no house-ID prompt. -->
  <div v-if="isGuestRoute" class="app app--guest">
    <router-view />
  </div>

  <div v-else class="app">
    <header class="app-header">
      <div class="header-left">
        <router-link
          v-if="route.name !== 'home'"
          to="/"
          class="home-btn"
          title="Home"
        >
          <svg width="20" height="20" viewBox="0 0 16 16" fill="currentColor">
            <path fill-rule="evenodd" d="M15 8a.5.5 0 0 0-.5-.5H2.707l3.147-3.146a.5.5 0 1 0-.708-.708l-4 4a.5.5 0 0 0 0 .708l4 4a.5.5 0 0 0 .708-.708L2.707 8.5H14.5A.5.5 0 0 0 15 8z"/>
          </svg>
        </router-link>
        <h1
          @pointerdown="startTitlePress"
          @pointerup="cancelTitlePress"
          @pointercancel="cancelTitlePress"
          @pointerleave="cancelTitlePress"
          @contextmenu.prevent
        >{{ pageTitle }}</h1>
      </div>
      <div class="header-controls">
        <button
          v-if="route.name === 'battery' && isPowerMonitorConfigured"
          class="power-monitor-btn"
          title="Live power monitor"
          @click="showPowerMonitor = true"
        >
          <svg width="22" height="22" viewBox="0 0 16 16" fill="currentColor">
            <path d="M5.52.359A.5.5 0 0 1 6 0h4a.5.5 0 0 1 .474.658L8.694 6H12.5a.5.5 0 0 1 .395.807l-7 9a.5.5 0 0 1-.873-.454L6.823 9.5H3.5a.5.5 0 0 1-.48-.641l2.5-8.5z"/>
          </svg>
        </button>
        <div v-if="route.name === 'heating'" class="occupancy-filter">
          <button
            class="filter-btn"
            :class="{ active: currentHouseState === 0 }"
            @click="setHouseState(0)"
            title="Set house to Occupied (Home)"
          >
            <svg width="24" height="24" viewBox="0 0 16 16" fill="currentColor">
              <path d="M8.707 1.5a1 1 0 0 0-1.414 0L.646 8.146a.5.5 0 0 0 .708.708L2 8.207V13.5A1.5 1.5 0 0 0 3.5 15h9a1.5 1.5 0 0 0 1.5-1.5V8.207l.646.647a.5.5 0 0 0 .708-.708L13 5.793V2.5a.5.5 0 0 0-.5-.5h-1a.5.5 0 0 0-.5.5v1.293L8.707 1.5ZM13 7.207V13.5a.5.5 0 0 1-.5.5h-9a.5.5 0 0 1-.5-.5V7.207l5-5 5 5Z"/>
            </svg>
          </button>
          <button
            class="filter-btn"
            :class="{ active: currentHouseState === 1 }"
            @click="setHouseState(1)"
            title="Set house to Vacant (Away)"
          >
            <svg width="24" height="24" viewBox="0 0 16 16" fill="currentColor">
              <path d="M6.428 1.151C6.708.591 7.213 0 8 0s1.292.592 1.572 1.151C9.861 1.73 10 2.431 10 3v3.691l5.17 2.585a1.5 1.5 0 0 1 .83 1.342V12a.5.5 0 0 1-.582.493l-5.507-.918-.375 2.253 1.318 1.318A.5.5 0 0 1 10.5 16h-5a.5.5 0 0 1-.354-.854l1.319-1.318-.376-2.253-5.507.918A.5.5 0 0 1 0 12v-1.382a1.5 1.5 0 0 1 .83-1.342L6 6.691V3c0-.568.14-1.271.428-1.849Zm.894.448C7.111 2.02 7 2.569 7 3v4a.5.5 0 0 1-.276.447l-5.448 2.724a.5.5 0 0 0-.276.447v.792l5.418-.903a.5.5 0 0 1 .575.41l.5 3a.5.5 0 0 1-.14.437L6.708 15h2.586l-.647-.646a.5.5 0 0 1-.14-.436l.5-3a.5.5 0 0 1 .576-.411L15 11.41v-.792a.5.5 0 0 0-.276-.447L9.276 7.447A.5.5 0 0 1 9 7V3c0-.432-.11-.979-.322-1.401C8.458 1.159 8.213 1 8 1c-.213 0-.458.158-.678.599Z"/>
            </svg>
          </button>
        </div>
        <SettingsMenu
          @disconnect="handleDisconnect"
          @switch-house="handleSwitchHouse"
          @add-house="handleAddHouse"
          @open-entity-settings="handleOpenEntitySettings"
        />
      </div>
    </header>
    <div v-if="apiErrors.length > 0" class="error-bar">
      <div v-for="error in apiErrors" :key="error.id" class="error-bar-item">
        <svg width="16" height="16" viewBox="0 0 16 16" fill="currentColor" class="error-bar-icon">
          <path d="M8.982 1.566a1.13 1.13 0 0 0-1.96 0L.165 13.233c-.457.778.091 1.767.98 1.767h13.713c.889 0 1.438-.99.98-1.767L8.982 1.566zM8 5c.535 0 .954.462.9.995l-.35 3.507a.552.552 0 0 1-1.1 0L7.1 5.995A.905.905 0 0 1 8 5zm.002 6a1 1 0 1 1 0 2 1 1 0 0 1 0-2z"/>
        </svg>
        <span>{{ error.message }}</span>
        <button class="error-bar-dismiss" @click="dismissApiError(error.id)" title="Dismiss">&times;</button>
      </div>
    </div>

    <main class="app-main" :class="{ 'app-main--full-width': route.name === 'battery', 'app-main--scene': route.name === 'house3d' }">
      <router-view
        :occupancy-filter="occupancyFilter"
        :show-entity-settings="showEntitySettings"
        @house-state-changed="handleHouseStateChanged"
        @entity-settings-closed="showEntitySettings = false"
      />
    </main>

    <!-- House ID Modal -->
    <HouseIdModal
      v-model="showHouseIdModal"
      :allow-cancel="hasHouseId"
      @submit="handleHouseIdSubmit"
    />

    <!-- Power Monitor Modal -->
    <PowerMonitorModal
      v-if="showPowerMonitor"
      @close="showPowerMonitor = false"
    />

    <!-- Chart size diagnostic: only on a long press of the page title, or with ?chartdebug in the address -->
    <ChartDiagnosticsPanel
      v-if="showChartDiagnostics"
      @close="showChartDiagnostics = false"
    />
  </div>

  <!-- The app's one tooltip, drawn here for every page, guests included -->
  <TooltipHost />
</template>

<script setup>
import { ref, computed, onMounted, watch, watchEffect } from 'vue'
import { useRoute } from 'vue-router'
import SettingsMenu from './components/SettingsMenu.vue'
import HouseIdModal from './components/HouseIdModal.vue'
import PowerMonitorModal from './components/PowerMonitorModal.vue'
import ChartDiagnosticsPanel from './components/ChartDiagnosticsPanel.vue'
import TooltipHost from './components/TooltipHost.vue'
import { hasHouseId as checkHouseId, setHouseId, getHouseId, clearHouseId, addSavedHouse, removeSavedHouse, getSavedHouses } from './utils/cookies.js'
import { clearCache } from './utils/apiCache.js'
import { useApiErrors } from './composables/useApiErrors.js'
import { useDeviceSettings } from './composables/useDeviceSettings.js'
import { useHealth } from './composables/useHealth.js'

const route = useRoute()

// The route is not resolved yet when the app first mounts, so fall back to the address itself. Either way
// nothing below may run for a guest: the house-ID cookie must not be read, written or prompted for.
const guestPathAtLoad = window.location.pathname.startsWith('/r/') && window.location.pathname.length > 3
const isGuestRoute = computed(() => (route.name ? route.name === 'guestRoom' : guestPathAtLoad))
const { errors: apiErrors, dismissError: dismissApiError } = useApiErrors()
const { isPowerMonitorConfigured, loadSettings } = useDeviceSettings()
const { start: startHealth } = useHealth()

const showHouseIdModal = ref(false)
const hasHouseId = ref(false)
const showPowerMonitor = ref(false)
const occupancyFilter = ref('occupied') // 'occupied', 'vacant', or null for all
const currentHouseState = ref(0) // 0 = Home, 1 = Away
const showEntitySettings = ref(false)

// Chart size diagnostic (see utils/chartDiagnostics.js): opened by holding the page title for a moment, or by
// ?chartdebug in the address.
const showChartDiagnostics = ref(new URLSearchParams(window.location.search).has('chartdebug'))
const TITLE_LONG_PRESS_MS = 700
let titlePressTimer = null

function startTitlePress() {
  cancelTitlePress()
  titlePressTimer = setTimeout(() => {
    titlePressTimer = null
    showChartDiagnostics.value = true
  }, TITLE_LONG_PRESS_MS)
}

function cancelTitlePress() {
  if (titlePressTimer !== null) {
    clearTimeout(titlePressTimer)
    titlePressTimer = null
  }
}

const pageTitle = computed(() => {
  switch (route.name) {
    case 'heating': return 'Heating Control'
    case 'battery': return 'Battery Management'
    case 'manualImport': return 'Manual energy import'
    case 'house3d': return '3D house'
    case 'status': return 'Status'
    default: return 'Home Assistant'
  }
})

// The menu's red dot needs the status checks running on every page, not only on /status. Never for a guest, who has
// no house ID; it starts over if the house changed (see useHealth).
watch(() => route.name, (name) => {
  if (name && name !== 'guestRoom' && getHouseId()) startHealth()
}, { immediate: true })

// Load device settings when navigating to battery route (for power monitor button)
watch(() => route.name, (name) => {
  if (name === 'battery') {
    loadSettings()
  }
}, { immediate: true })

// Dynamic favicon, apple-touch-icon, manifest, and theme-color based on current route
watchEffect(() => {
  const faviconLink = document.querySelector("link[rel~='icon']")
  const touchIconLink = document.querySelector("link[rel='apple-touch-icon']")
  const manifestLink = document.querySelector("link[rel='manifest']")
  const themeColorMeta = document.querySelector("meta[name='theme-color']")

  const config = {
    heating: { favicon: '/favicon-heating.svg', touchIcon: '/icons/heating-180.png', manifest: '/manifest-heating.json', themeColor: '#ff6b35' },
    battery: { favicon: '/favicon-battery.svg', touchIcon: '/icons/battery-180.png', manifest: '/manifest-battery.json', themeColor: '#4caf50' },
    default: { favicon: '/favicon.svg', touchIcon: '/icons/home-180.png', manifest: '/manifest.json', themeColor: '#2196f3' }
  }

  const current = config[route.name] || config.default
  if (faviconLink) faviconLink.href = current.favicon
  if (touchIconLink) touchIconLink.href = current.touchIcon
  if (manifestLink) manifestLink.href = current.manifest
  if (themeColorMeta) themeColorMeta.content = current.themeColor
})

// Cookie helpers
const OCCUPANCY_FILTER_COOKIE = 'heating-app-occupancy-filter'

const setCookie = (name, value, days = 365) => {
  const expires = new Date()
  expires.setTime(expires.getTime() + days * 24 * 60 * 60 * 1000)
  document.cookie = `${name}=${encodeURIComponent(value)};expires=${expires.toUTCString()};path=/`
}

const getCookie = (name) => {
  const nameEQ = name + "="
  const ca = document.cookie.split(';')
  for (let i = 0; i < ca.length; i++) {
    let c = ca[i]
    while (c.charAt(0) === ' ') c = c.substring(1, c.length)
    if (c.indexOf(nameEQ) === 0) return decodeURIComponent(c.substring(nameEQ.length, c.length))
  }
  return null
}

// Handle house state changes from HeatingView (when loaded from API)
function handleHouseStateChanged(newState) {
  currentHouseState.value = newState

  // Update filter to match the new house state
  if (newState === 0) {
    // Home state - show occupied schedules
    occupancyFilter.value = 'occupied'
    setCookie(OCCUPANCY_FILTER_COOKIE, 'occupied')
  } else if (newState === 1) {
    // Away state - show vacant schedules
    occupancyFilter.value = 'vacant'
    setCookie(OCCUPANCY_FILTER_COOKIE, 'vacant')
  }
}

// Set house state when user clicks the icons
function setHouseState(state) {
  // Don't do anything if clicking the already active state
  if (currentHouseState.value === state) {
    return
  }

  // Update local state
  currentHouseState.value = state

  // Update filter to match
  if (state === 0) {
    occupancyFilter.value = 'occupied'
    setCookie(OCCUPANCY_FILTER_COOKIE, 'occupied')
  } else if (state === 1) {
    occupancyFilter.value = 'vacant'
    setCookie(OCCUPANCY_FILTER_COOKIE, 'vacant')
  }
}

// Check for house ID on mount
onMounted(() => {
  if (isGuestRoute.value) return

  hasHouseId.value = checkHouseId()
  if (!hasHouseId.value) {
    // Show modal if no house ID is set
    showHouseIdModal.value = true
  } else {
    // Migrate existing cookie-only house into saved houses list
    const currentId = getHouseId()
    const saved = getSavedHouses()
    if (currentId && !saved.some(h => h.id === currentId)) {
      addSavedHouse(currentId, currentId)
    }
  }

  // Load occupancy filter from cookie
  const savedFilter = getCookie(OCCUPANCY_FILTER_COOKIE)
  if (savedFilter === 'occupied' || savedFilter === 'vacant') {
    occupancyFilter.value = savedFilter

    // Initialize house state to match the filter
    // This will be overwritten when actual state loads from API
    if (savedFilter === 'occupied') {
      currentHouseState.value = 0 // Home
    } else if (savedFilter === 'vacant') {
      currentHouseState.value = 1 // Away
    }
  }
})

// Handle house ID submission
async function handleHouseIdSubmit(houseId) {
  // Temporarily set the house ID to test it
  setHouseId(houseId)

  try {
    // Validate by attempting to fetch schedules
    const { heatingApi } = await import('./services/heatingApi.js')
    const schedulesResponse = await heatingApi.getSchedules()

    // Check if we got a valid response (empty rooms is fine for a new house)
    if (!schedulesResponse || !Array.isArray(schedulesResponse.rooms)) {
      throw new Error('Invalid response from server')
    }

    // Fetch house name and save to multi-house list
    let houseName = houseId
    try {
      const details = await heatingApi.getHouseDetails()
      if (details.name) houseName = details.name
    } catch {
      // Name fetch failed — use the ID as fallback
    }
    addSavedHouse(houseId, houseName)

    // Valid house ID - keep it and reload
    hasHouseId.value = true
    console.log('House ID validated and set:', houseId)
    window.location.reload()
  } catch (error) {
    // Invalid house ID - clear it and show error
    clearHouseId()
    hasHouseId.value = false

    // Delay before showing the error to prevent enumeration attacks
    await new Promise(resolve => setTimeout(resolve, 1500))

    // Re-show the modal with error
    showHouseIdModal.value = true

    console.error('Failed to validate house ID:', error)

    // Provide a user-friendly message for 404s
    const message = error.message?.includes('Not Found')
      ? 'House not found. Please check your House ID and try again.'
      : error.message || 'Unable to connect. Please try again.'
    throw new Error(message)
  }
}

// Handle entity settings request from hamburger menu
function handleOpenEntitySettings() {
  showEntitySettings.value = true
}

// Handle disconnect from house
function handleDisconnect() {
  const currentId = getHouseId()
  if (currentId) {
    removeSavedHouse(currentId)
    clearCache(currentId) // this device's saved copy of the house's data
  }

  // Check if there are other saved houses to switch to
  const remaining = getSavedHouses()
  if (remaining.length > 0) {
    setHouseId(remaining[0].id)
  } else {
    clearHouseId()
    hasHouseId.value = false
    showHouseIdModal.value = true
  }

  window.location.reload()
}

// Handle switching to a different saved house
function handleSwitchHouse(id) {
  setHouseId(id)
  window.location.reload()
}

// Handle adding a new house
function handleAddHouse() {
  showHouseIdModal.value = true
}
</script>

<style>
.app {
  min-height: 100vh;
  display: flex;
  flex-direction: column;
}

.app-header {
  background-color: var(--bg-header);
  color: var(--text-header);
  /* The header is drawn under the status bar / notch in an installed app, so it grows by the inset. */
  padding: calc(1rem + var(--safe-top)) max(1rem, var(--safe-right)) 1rem max(1rem, var(--safe-left));
  box-shadow: 0 2px 4px var(--shadow);
  display: flex;
  align-items: center;
  justify-content: space-between;
}

.header-left {
  display: flex;
  align-items: center;
  gap: 0.75rem;
}

.home-btn {
  display: flex;
  align-items: center;
  justify-content: center;
  color: var(--text-header);
  padding: 0.375rem;
  border-radius: 6px;
  transition: all 0.2s;
  text-decoration: none;
  opacity: 0.8;
}

.home-btn:hover {
  opacity: 1;
  background-color: rgba(255, 255, 255, 0.1);
}

.home-btn:active {
  transform: scale(0.95);
}

.app-header h1 {
  font-size: 1.5rem;
  font-weight: 600;
  /* A long press on the title opens the chart size diagnostic, so it must not select text or show a menu. */
  user-select: none;
  -webkit-touch-callout: none;
}

.header-controls {
  display: flex;
  align-items: center;
  gap: 1rem;
}

.power-monitor-btn {
  display: flex;
  align-items: center;
  justify-content: center;
  background: none;
  border: none;
  color: var(--text-header);
  cursor: pointer;
  padding: 0.375rem;
  border-radius: 6px;
  transition: all 0.2s;
  opacity: 0.8;
}

.power-monitor-btn:hover {
  opacity: 1;
  background-color: rgba(255, 255, 255, 0.1);
}

.power-monitor-btn:active {
  transform: scale(0.95);
}

.occupancy-filter {
  display: flex;
  gap: 0.5rem;
  align-items: center;
}

.filter-btn {
  background: none;
  border: 2px solid transparent;
  color: var(--text-header);
  cursor: pointer;
  padding: 0.5rem;
  border-radius: 6px;
  display: flex;
  align-items: center;
  justify-content: center;
  transition: all 0.2s;
  opacity: 0.6;
}

.filter-btn:hover {
  opacity: 1;
  background-color: rgba(255, 255, 255, 0.1);
}

.filter-btn.active {
  opacity: 1;
  border-color: var(--color-primary);
  background-color: rgba(52, 152, 219, 0.2);
}

.filter-btn:active {
  transform: scale(0.95);
}

/* Guests get no header, so the page itself keeps clear of the notch and the gesture bar. */
.app--guest {
  padding: var(--safe-top) var(--safe-right) var(--safe-bottom) var(--safe-left);
}

.app-main {
  flex: 1;
  padding: 1rem max(1rem, var(--safe-right)) calc(1rem + var(--safe-bottom)) max(1rem, var(--safe-left));
  max-width: 800px;
  margin: 0 auto;
  width: 100%;
}

.app-main--full-width {
  max-width: none;
  padding: 0.5rem max(0.5rem, var(--safe-right)) calc(0.5rem + var(--safe-bottom)) max(0.5rem, var(--safe-left));
}

/* The 3D house fills the screen under the header, so the page itself never scrolls while you drag the model. */
.app:has(.app-main--scene) {
  height: 100vh;
  height: 100dvh;
  overflow: hidden;
}

.app-main--scene {
  max-width: none;
  padding: 0; /* the scene's own toolbar and status bar keep clear of the insets */
  min-height: 0;
  display: flex;
}

.error-bar {
  display: flex;
  flex-direction: column;
  gap: 0;
}

.error-bar-item {
  display: flex;
  align-items: center;
  gap: 0.5rem;
  padding: 0.5rem max(1rem, var(--safe-right)) 0.5rem max(1rem, var(--safe-left));
  background: var(--color-danger, #e74c3c);
  color: white;
  font-size: 0.85rem;
  font-weight: 500;
  animation: slideDown 0.25s;
}

.error-bar-icon {
  flex-shrink: 0;
  opacity: 0.9;
}

.error-bar-item span {
  flex: 1;
}

.error-bar-dismiss {
  background: none;
  border: none;
  color: white;
  font-size: 1.2rem;
  cursor: pointer;
  padding: 0 0.25rem;
  opacity: 0.7;
  transition: opacity 0.15s;
  line-height: 1;
}

.error-bar-dismiss:hover {
  opacity: 1;
}

@keyframes slideDown {
  from { opacity: 0; transform: translateY(-100%); }
  to { opacity: 1; transform: translateY(0); }
}

@media (max-width: 600px) {
  .app-main {
    padding: 0.5rem max(0.5rem, var(--safe-right)) calc(0.5rem + var(--safe-bottom)) max(0.5rem, var(--safe-left));
  }

  .app-header h1 {
    font-size: 1.25rem;
  }
}
</style>
