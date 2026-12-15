import { ref, computed } from 'vue'
import { deviceSettingsApi } from '../services/deviceSettingsApi.js'
import { getHouseId } from '../utils/cookies.js'
import { getCache, setCache } from '../utils/apiCache.js'
import { firstSaveMap } from '../utils/deviceRules.js'
import { occupancyFirstSaveMap } from '../utils/zoneOccupancy.js'
import { normaliseNotificationSettings } from '../utils/pushNotifications.js'
import { carWindowsForSave, normaliseCarWindows } from '../utils/expectedCarCharging.js'
import { normaliseUsageBoosts } from '../utils/usageBoosts.js'
import { boostsForSave, normaliseBoosts } from '../utils/batteryOverrides.js'

// Who runs the boiler: by hand with the boiler thermostat, or the app through the boiler relay (which replaced the
// fingerbot on 2026-10-31, keeping its value). Values match the BoilerControlPath enum in the API.
export const BOILER_CONTROL_PATHS = {
  BOILER_THERMOSTAT: 0,
  RELAY: 1
}

// Singleton reactive state
const settings = ref(null)
const entities = ref([])
const loading = ref(false)
const error = ref(null)

let entitiesLoaded = false
// True once the server has answered. The settings may already be on screen from this device's saved copy
// (below) before then, but a save merges into them and replaces the whole blob, so it must wait for the real ones.
let settingsLoaded = false

const CACHE_CATEGORY = 'device-settings'

// The saved copy of the settings, so a reload shows battery placement and the like straight away instead of
// after the round trip. Read while the server is asked for the latest; see loadSettings.
function loadSavedSettings() {
  if (settings.value) return
  const houseId = getHouseId()
  if (!houseId) return
  const saved = getCache(houseId, CACHE_CATEGORY, 'current')
  if (saved) settings.value = saved
}

function saveSettingsCopy(value) {
  const houseId = getHouseId()
  if (houseId) setCache(houseId, CACHE_CATEGORY, 'current', value)
}

// Saving merges into what is held, so refuse when that is only the saved copy and the server has not answered.
function requireServerSettings(what) {
  if (!settingsLoaded || !settings.value) {
    throw new Error(`Device settings have not loaded, so the ${what} was not saved.`)
  }
}

async function loadEntities() {
  if (entitiesLoaded) return
  try {
    loading.value = true
    error.value = null
    const response = await deviceSettingsApi.getEntities()
    entities.value = response.entities || []
    entitiesLoaded = true
  } catch (err) {
    console.error('Failed to load entities:', err)
    error.value = err.message
  } finally {
    loading.value = false
  }
}

async function reloadSettings() {
  settingsLoaded = false
  await loadSettings()
}

async function loadSettings() {
  if (settingsLoaded) return
  loadSavedSettings()
  try {
    loading.value = true
    error.value = null
    const response = await deviceSettingsApi.getSettings()
    settings.value = response
    settingsLoaded = true
    saveSettingsCopy(response)
  } catch (err) {
    console.error('Failed to load device settings:', err)
    error.value = err.message
  } finally {
    loading.value = false
  }
}

async function saveSettings(newSettings) {
  // Whatever built newSettings may have started from the saved copy, which can be out of date.
  if (settings.value && !settingsLoaded) {
    const failure = new Error('Device settings have not loaded, so they were not saved.')
    error.value = failure.message
    throw failure
  }
  try {
    loading.value = true
    error.value = null
    await deviceSettingsApi.saveSettings(newSettings)
    settings.value = newSettings
    saveSettingsCopy(newSettings)
  } catch (err) {
    console.error('Failed to save device settings:', err)
    error.value = err.message
    throw err
  } finally {
    loading.value = false
  }
}

function entitiesByDomain(domain) {
  return computed(() => entities.value.filter(e => e.domain === domain))
}

const boilerControlPath = computed(() => {
  const path = settings.value?.heating?.boilerControlPath
  return path === BOILER_CONTROL_PATHS.RELAY
    ? BOILER_CONTROL_PATHS.RELAY
    : BOILER_CONTROL_PATHS.BOILER_THERMOSTAT
})

// Saves only the boiler control path, keeping everything else in the device settings blob.
async function saveBoilerControlPath(path) {
  await loadSettings()
  // Only the saved copy would be merged into: it could undo a change made elsewhere.
  if (settings.value) requireServerSettings('boiler control')

  await saveSettings({
    ...(settings.value || {}),
    heating: {
      ...(settings.value?.heating || {}),
      boilerControlPath: path
    }
  })
}

// House-wide notification settings the NetDaemon app reads: quiet hours and the high import cost threshold. Always
// complete: anything not yet saved is the default, so an unsaved house reads the same as the app does.
const notificationSettings = computed(() => normaliseNotificationSettings(settings.value?.notifications))

// Saves some of the notification settings, keeping everything else in the device settings blob. Writes all four
// values, so the app never depends on its own defaults for a house that has saved any.
async function saveNotificationSettings(partial) {
  await loadSettings()

  requireServerSettings('notification settings')

  const merged = normaliseNotificationSettings({
    ...(settings.value.notifications || {}),
    ...partial
  })

  await saveSettings({
    ...settings.value,
    notifications: {
      ...(settings.value.notifications || {}),
      ...merged
    }
  })
}

// The per-device heating rules blob: null until someone first saves, then entity ID -> rules.
const deviceRules = computed(() => settings.value?.heating?.deviceRules ?? null)

// Saves one device's rules, keeping everything else in the device settings blob. While no rules have
// ever been saved the app is running on built-in defaults, so the first save writes every drivable
// device's current default alongside the new rules instead of wiping them.
async function saveDeviceRules(entityId, rules, allDrivableDevices) {
  await loadSettings()

  // A failed load leaves nothing, or only the saved copy, to merge into, and saving then would replace the whole blob.
  requireServerSettings('rules')

  const current = settings.value.heating?.deviceRules ?? null
  const nextRules = current === null
    ? firstSaveMap(allDrivableDevices, entityId, rules)
    : { ...current, [entityId]: rules }

  await saveSettings({
    ...settings.value,
    heating: {
      ...(settings.value.heating || {}),
      deviceRules: nextRules
    }
  })
}

// Which presence detectors count for each zone: null until someone first saves, then zone name -> detector ids.
const zoneOccupancy = computed(() => settings.value?.heating?.zoneOccupancy ?? null)

// Saves one zone's detectors, keeping everything else in the device settings blob. While nothing has been saved
// the app runs on its built-in defaults, so the first save writes every zone's current detectors too.
async function saveZoneOccupancy(zoneName, detectorIds, allZones) {
  await loadSettings()

  requireServerSettings('occupancy')

  const current = settings.value.heating?.zoneOccupancy ?? null
  const next = current === null
    ? occupancyFirstSaveMap(allZones, zoneName, detectorIds)
    : { ...Object.fromEntries(Object.entries(current).filter(([key]) => key.trim().toLowerCase() !== zoneName.trim().toLowerCase())), [zoneName]: [...detectorIds] }

  await saveSettings({
    ...settings.value,
    heating: {
      ...(settings.value.heating || {}),
      zoneOccupancy: next
    }
  })
}

// Where battery devices outside any zone's heating are shown, by HA area name: 'room:{id}' or 'group:{id}'.
// Empty until someone saves; an area with no entry shows its devices at the top of the heating page.
const areaPlacement = computed(() => settings.value?.heating?.areaPlacement ?? {})

// Saves the whole area -> place map (the batteries dialog edits every area at once), keeping everything else.
async function saveAreaPlacement(placement) {
  await loadSettings()

  requireServerSettings('areas')

  await saveSettings({
    ...settings.value,
    heating: {
      ...(settings.value.heating || {}),
      areaPlacement: Object.fromEntries(Object.entries(placement).filter(([, place]) => !!place))
    }
  })
}

// When the car is normally charged, for the battery page's 7-day prediction: a clean, time-ordered list of windows
// (utils/expectedCarCharging.js), empty until someone sets some.
const expectedCarCharging = computed(() => normaliseCarWindows(settings.value?.carCharger?.expectedCharging))

// Saves the whole list of windows (the editor changes it as one), keeping everything else in the device settings blob.
async function saveExpectedCarCharging(windows) {
  await loadSettings()

  requireServerSettings('expected car charging')

  await saveSettings({
    ...settings.value,
    carCharger: {
      ...(settings.value.carCharger || {}),
      expectedCharging: carWindowsForSave(windows)
    }
  })
}

// Whether the app pauses the car's charging during a VPP export event and puts it back after (owner, 2026-12-03; device setting
// carCharger.pauseForVpp): on unless the owner switched it off.
const pauseCarForVppEnabled = computed(() => settings.value?.carCharger?.pauseForVpp !== false)

async function savePauseCarForVpp(enabled) {
  await reloadSettings()

  requireServerSettings('car charging pause')

  await saveSettings({
    ...settings.value,
    carCharger: {
      ...(settings.value.carCharger || {}),
      pauseForVpp: enabled === true
    }
  })
}

// The owner's battery boosts: one list in the device settings (`battery.usageBoosts`) holding every kind (utils/batteryOverrides.js):
// planned usage (extra use at a known time, for the Auto plan and the prediction) and the action boosts (charge now, hold,
// discharge, don't export, each for a while). `batteryBoosts` is all of them, start-ordered, as { id, kind, start: Date, end: Date,
// kwh (usage), targetPercent, created }; `usageBoosts` and `batteryOverrides` are its two halves. One that has ended is still in
// it, and kept a year after (the next save drops older ones), so filter with currentBoosts / currentOverrides before counting what is still live.
const batteryBoosts = computed(() => normaliseBoosts(settings.value?.battery?.usageBoosts))
const usageBoosts = computed(() => normaliseUsageBoosts(settings.value?.battery?.usageBoosts))
const batteryOverrides = computed(() => batteryBoosts.value.filter(b => b.kind !== 'usage'))
// The inverter's own discharge minimum as the battery settings hold it (or null): where an old "discharge" with no level opens in the form
const batteryMinDischargePercent = computed(() => {
  const n = Number(settings.value?.battery?.minDischargePercent)
  return Number.isFinite(n) && settings.value?.battery?.minDischargePercent != null && n >= 0 && n <= 100 ? n : null
})

// Changes the boosts: fetches the settings afresh, hands the current list (every kind) to `change`, which returns { list, notes }
// (see addOverride), saves what it returns as the one list, keeping everything else in the blob, and returns that result. Fetched
// afresh, not from what this tab holds, because a boost cancelled on another device would otherwise come back when this one saves.
// The NetDaemon app hears of it over the usual settings-changed event and re-plans at once.
async function changeBoosts(change) {
  await reloadSettings()

  requireServerSettings('planned usage or battery action')

  const result = change(normaliseBoosts(settings.value?.battery?.usageBoosts))
  await saveSettings({
    ...settings.value,
    battery: {
      ...(settings.value.battery || {}),
      usageBoosts: boostsForSave(result.list)
    }
  })
  return result
}

// Whether the planner tunes its forecasts from how wrong they have been (device setting battery.forecastTuning, owner
// request 2026-12-02): on unless the owner switched it off.
const forecastTuningEnabled = computed(() => settings.value?.battery?.forecastTuning !== false)

// Saves the switch, keeping everything else in the device settings blob. The NetDaemon app hears of it over the usual
// settings-changed event and re-plans at once.
async function saveForecastTuning(enabled) {
  await loadSettings()

  requireServerSettings('forecast tuning')

  await saveSettings({
    ...settings.value,
    battery: {
      ...(settings.value.battery || {}),
      forecastTuning: enabled === true
    }
  })
}

// The second switch (device setting battery.forecastTuningSolar): off unless the owner turns it on, because tuned solar
// lowered the sunny days' forecast and lost more solar in the replay (root CLAUDE.md, "Self-tuning forecasts").
const forecastTuningSolarEnabled = computed(() => settings.value?.battery?.forecastTuningSolar === true)

async function saveForecastTuningSolar(enabled) {
  await loadSettings()

  requireServerSettings('forecast tuning')

  await saveSettings({
    ...settings.value,
    battery: {
      ...(settings.value.battery || {}),
      forecastTuningSolar: enabled === true
    }
  })
}

const isPowerMonitorConfigured = computed(() => {
  const rp = settings.value?.realtimePower
  if (!rp) return false
  return !!(
    rp.gridImportPowerSensorId &&
    rp.gridExportPowerSensorId &&
    rp.solarPowerSensorId &&
    rp.batteryPowerSensorId
  )
})

export function useDeviceSettings() {
  return {
    settings,
    entities,
    loading,
    error,
    loadEntities,
    loadSettings,
    reloadSettings,
    saveSettings,
    entitiesByDomain,
    isPowerMonitorConfigured,
    boilerControlPath,
    saveBoilerControlPath,
    notificationSettings,
    saveNotificationSettings,
    deviceRules,
    saveDeviceRules,
    zoneOccupancy,
    saveZoneOccupancy,
    areaPlacement,
    saveAreaPlacement,
    expectedCarCharging,
    saveExpectedCarCharging,
    pauseCarForVppEnabled,
    savePauseCarForVpp,
    usageBoosts,
    forecastTuningEnabled,
    saveForecastTuning,
    forecastTuningSolarEnabled,
    saveForecastTuningSolar,
    batteryBoosts,
    batteryOverrides,
    batteryMinDischargePercent,
    changeBoosts,
    BOILER_CONTROL_PATHS
  }
}
