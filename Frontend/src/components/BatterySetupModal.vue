<template>
  <div class="setup-overlay" @click.self="handleCancel">
    <div class="setup-modal">
      <div class="setup-header">
        <h3>Battery setup</h3>
        <button class="close-btn" @click="handleCancel">
          <svg width="20" height="20" viewBox="0 0 20 20" fill="currentColor">
            <path d="M4.646 4.646a.5.5 0 01.708 0L10 9.293l4.646-4.647a.5.5 0 01.708.708L10.707 10l4.647 4.646a.5.5 0 01-.708.708L10 10.707l-4.646 4.647a.5.5 0 01-.708-.708L9.293 10 4.646 5.354a.5.5 0 010-.708z"/>
          </svg>
        </button>
      </div>

      <div v-if="loading" class="setup-loading">Loading...</div>

      <template v-else>
        <div class="tab-bar">
          <button
            v-for="tab in tabs"
            :key="tab.key"
            class="tab-btn"
            :class="{ active: activeTab === tab.key }"
            @click="activeTab = tab.key"
          >
            {{ tab.label }}
          </button>
        </div>

        <div class="setup-form">
          <!-- Battery tab -->
          <template v-if="activeTab === 'battery'">
            <div class="form-group">
              <label>Charge % sensor</label>
              <SearchableSelect
                v-model="form.batteryChargePercentSensorId"
                :options="sensorEntities"
                placeholder="Select sensor..."
              />
            </div>

            <div class="form-group">
              <label>Power charge sensor</label>
              <SearchableSelect
                v-model="form.totalBatteryPowerChargeSensorId"
                :options="sensorEntities"
                placeholder="Select sensor..."
              />
            </div>

            <div class="form-group">
              <label>Charger use mode</label>
              <SearchableSelect
                v-model="form.chargerUseModeSelectorId"
                :options="selectEntities"
                placeholder="Select entity..."
              />
            </div>

            <div class="form-group">
              <label>Manual mode</label>
              <SearchableSelect
                v-model="form.manualModeSelectorId"
                :options="selectEntities"
                placeholder="Select entity..."
              />
            </div>

            <div class="form-group">
              <label>Max charge current entity</label>
              <SearchableSelect
                v-model="form.batteryChargeMaxCurrentNumberId"
                :options="numberEntities"
                placeholder="Select entity..."
              />
            </div>

            <div class="form-group">
              <label>Max charge current (A)</label>
              <input
                type="number"
                v-model.number="form.maxChargeCurrentAmps"
                class="text-input"
                step="1"
                min="1"
                placeholder="e.g. 50"
              />
            </div>

            <div class="form-group">
              <label>Capacity (kWh)</label>
              <input
                type="number"
                v-model.number="form.batteryCapacityKwh"
                class="text-input"
                step="0.1"
                min="0"
                placeholder="e.g. 20.4"
              />
            </div>

            <div class="form-group">
              <label>Usable capacity (kWh)</label>
              <input
                type="number"
                v-model.number="form.batteryUsableCapacityKwh"
                class="text-input"
                step="0.01"
                min="0"
                placeholder="Optional, e.g. 19.69"
              />
              <small class="hint">What the maker quotes as usable, a little under the nominal capacity. Battery health counts cycles against it. Left empty, the capacity above is used.</small>
            </div>

            <div class="form-group">
              <label>Warranty throughput limit (kWh)</label>
              <input
                type="number"
                v-model.number="form.batteryWarrantyThroughputKwh"
                class="text-input"
                step="100"
                min="0"
                placeholder="Optional, e.g. 63600"
              />
              <small class="hint">The energy the warranty allows through the battery. Battery health shows how far through it you are. Left empty, no bar is shown.</small>
            </div>

            <details class="form-group health-sensors">
              <summary>Battery health sensors (optional)</summary>
              <div class="health-sensors-body">
                <small class="hint">Entity IDs for the inverter’s lifetime energy counters and state of health, if it has them. Left empty, the SolaX integration’s usual names are tried. Home Assistant disables these entities by default, so a house that has not enabled them uses its stored history instead.</small>
                <label>Lifetime energy into the battery</label>
                <input type="text" v-model.trim="form.batteryLifetimeChargeEnergySensorId" class="text-input" placeholder="sensor.…battery_input_energy_total" />
                <label>Lifetime energy out of the battery</label>
                <input type="text" v-model.trim="form.batteryLifetimeDischargeEnergySensorId" class="text-input" placeholder="sensor.…battery_output_energy_total" />
                <label>State of health</label>
                <input type="text" v-model.trim="form.batteryStateOfHealthSensorId" class="text-input" placeholder="sensor.…battery_state_of_health" />
              </div>
            </details>

            <div class="form-group">
              <label>Export control limit (W)</label>
              <SearchableSelect
                v-model="form.exportLimitNumberId"
                :options="numberEntities"
                placeholder="Select entity..."
              />
            </div>

            <div class="form-group">
              <label class="check-row">
                <input type="checkbox" v-model="form.powerDownEnabled" />
                Join Octopus Power Down sessions automatically
              </label>
              <label class="check-row">
                <input type="checkbox" v-model="form.powerDownSavingSessions" :disabled="!form.powerDownEnabled" />
                Also join saving sessions
              </label>
              <label class="check-row">
                <input type="checkbox" v-model="form.powerDownExportTrim" :disabled="!form.powerDownEnabled" />
                Export 250 W less at times that have had a Power Down
              </label>
              <small class="hint">The lower export applies only at times of day that had a session in the last 30 days, and never during a session or a VPP event. It uses the inverter's remote control, so switch it on only after the supervised test.</small>
              <label class="check-row">
                <input type="checkbox" v-model="form.powerDownTopUp" :disabled="!form.powerDownEnabled" />
                Export a little in each Power Down half hour so it counts
              </label>
              <small class="hint">A Power Down earns a Happy Hour token only when the half hour's net grid import is under Octopus's baseline, and the inverter's own idle import is about the same as the baseline. In each half hour of a session you have joined, the battery exports at the full limit for a minute or two so it ends clearly under. It never runs below the battery's floor, over one of your battery actions, or while the car could take the export (the car's charging has to be paused first, see the Car charger tab).</small>
              <label class="check-row">
                <input type="checkbox" v-model="form.happyHourBooking" />
                Book Octoplus Happy Hours automatically
              </label>
              <small class="hint">Spends tokens on up to two free hours a weekend. In Auto, the battery charges in a booked hour.</small>
            </div>

          </template>

          <!-- Solar tab -->
          <template v-if="activeTab === 'solar'">
            <div class="form-group">
              <label>PV power sensor</label>
              <SearchableSelect
                v-model="form.totalPvPowerSensorId"
                :options="sensorEntities"
                placeholder="Select sensor..."
              />
            </div>
          </template>

          <!-- Grid tab -->
          <template v-if="activeTab === 'grid'">
            <div class="form-group">
              <label>Import rate sensor</label>
              <SearchableSelect
                v-model="form.electricityRateSensorId"
                :options="sensorEntities"
                placeholder="Select sensor..."
              />
            </div>

            <div class="form-group">
              <label>Export rate sensor</label>
              <SearchableSelect
                v-model="form.exportRateSensorId"
                :options="sensorEntities"
                placeholder="Select sensor..."
              />
            </div>
          </template>

          <!-- Car charger tab -->
          <template v-if="activeTab === 'carCharger'">
            <div class="form-group">
              <label>Charger current sensor</label>
              <SearchableSelect
                v-model="form.chargerCurrentSensorId"
                :options="sensorEntities"
                placeholder="Select sensor..."
              />
            </div>
            <div class="form-group">
              <label>Charger on/off switch</label>
              <SearchableSelect
                v-model="form.chargerSwitchId"
                :options="switchEntities"
                placeholder="Select switch (optional)..."
              />
              <small class="hint">The app switches this on for wasted solar (below). Left empty it uses switch.hypervolt_charging if Home Assistant has it.</small>
            </div>
            <div class="form-group">
              <label>Charger lock</label>
              <SearchableSelect
                v-model="form.chargerLockId"
                :options="switchEntities"
                placeholder="Select lock switch (optional)..."
              />
              <small class="hint">The app locks the charger during a VPP export event or a Power Down you have joined, and unlocks it after, so a charger in Super Eco cannot follow the battery's export into the car. Left empty it uses switch.hypervolt_lock_state if Home Assistant has it, and otherwise does nothing.</small>
            </div>
            <div class="form-group">
              <label class="check-row">
                <input type="checkbox" v-model="form.pauseForPowerDown" />
                Pause car charging during Power Down sessions
              </label>
              <small class="hint">While a Power Down you have joined runs and the car is plugged in, the app locks the charger, so the car's charging does not count against the session and the top-up export does not go into the car. It unlocks it afterwards.</small>
            </div>
            <div class="form-group">
              <label class="check-row">
                <input type="checkbox" v-model="form.chargeFromWastedSolar" />
                Charge the car from solar that would be wasted
              </label>
              <small class="hint">When the plan expects solar to be lost, or sold for less than charging the car later would cost, and the charger is plugged in and already in Super Eco, the app switches the charger on so the car takes only that surplus. It never changes the charge mode, does nothing in Eco (which tops up from the grid) or Boost, and switches the charger off again afterwards (never during an Octopus dispatch).</small>
            </div>
          </template>

          <!-- Realtime power tab -->
          <template v-if="activeTab === 'realtimePower'">
            <div class="form-group">
              <label>Grid import power sensor</label>
              <SearchableSelect
                v-model="form.gridImportPowerSensorId"
                :options="powerSensorEntities"
                placeholder="Select sensor..."
              />
            </div>

            <div class="form-group">
              <label>Grid export power sensor</label>
              <SearchableSelect
                v-model="form.gridExportPowerSensorId"
                :options="powerSensorEntities"
                placeholder="Select sensor..."
              />
            </div>

            <div class="form-group">
              <label>Solar power sensor</label>
              <SearchableSelect
                v-model="form.solarPowerSensorId"
                :options="powerSensorEntities"
                placeholder="Select sensor..."
              />
            </div>

            <div class="form-group">
              <label>Battery power sensor</label>
              <SearchableSelect
                v-model="form.batteryPowerSensorId"
                :options="powerSensorEntities"
                placeholder="Select sensor..."
              />
            </div>

          </template>

          <!-- Axle VPP tab: the token is saved on its own, never with the settings above -->
          <template v-if="activeTab === 'axle'">
            <div class="axle-status">
              <div v-if="!axleStatusLoaded" class="axle-line tone-muted">Checking the app's Axle status...</div>
              <div
                v-for="(line, i) in axleLines"
                :key="i"
                class="axle-line"
                :class="'tone-' + line.tone"
              >
                {{ line.text }}
              </div>
            </div>

            <form class="form-group" autocomplete="off" @submit.prevent="saveAxleToken">
              <label for="axle-token-input">Axle token</label>
              <input
                id="axle-token-input"
                v-model="axleToken"
                type="password"
                class="text-input"
                autocomplete="new-password"
                autocapitalize="off"
                spellcheck="false"
                :disabled="!axleCanSend || axleBusy"
                placeholder="Paste the token from Axle"
              />
              <p class="help-text">
                In your Axle account: Account settings → Home Assistant → Generate token. It's encrypted in your
                browser so only your house's app can read it.
              </p>

              <div class="axle-actions">
                <button
                  type="submit"
                  class="btn btn-save"
                  :disabled="!axleToken.trim() || !axleCanSend || axleBusy"
                >
                  {{ axleSaving ? 'Saving...' : 'Save token' }}
                </button>
                <template v-if="axleStatus?.tokenSource === 'web'">
                  <button
                    v-if="!confirmingRemove"
                    type="button"
                    class="btn btn-cancel"
                    :disabled="axleBusy"
                    @click="confirmingRemove = true"
                  >
                    Remove token
                  </button>
                  <template v-else>
                    <span class="confirm-text">Remove the token set from this website?</span>
                    <button type="button" class="btn btn-danger" :disabled="axleBusy" @click="removeAxleToken">
                      {{ axleRemoving ? 'Removing...' : 'Remove' }}
                    </button>
                    <button type="button" class="btn btn-cancel" :disabled="axleBusy" @click="confirmingRemove = false">
                      Keep
                    </button>
                  </template>
                </template>
              </div>
            </form>

            <div v-if="axleMessage" class="axle-line tone-ok">{{ axleMessage }}</div>
            <div v-if="axleError" class="axle-line tone-error">{{ axleError }}</div>
          </template>
        </div>
      </template>

      <div v-if="saveError" class="error-message">{{ saveError }}</div>

      <div class="setup-footer">
        <button class="btn btn-cancel" @click="handleCancel">{{ activeTab === 'axle' ? 'Close' : 'Cancel' }}</button>
        <button v-if="activeTab !== 'axle'" class="btn btn-save" @click="handleSave" :disabled="saving">
          {{ saving ? 'Saving...' : 'Save' }}
        </button>
      </div>
    </div>
  </div>
</template>

<script setup>
import { ref, reactive, computed, onMounted, onUnmounted } from 'vue'
import SearchableSelect from './SearchableSelect.vue'
import { useDeviceSettings } from '../composables/useDeviceSettings.js'
import { useSignalR } from '../composables/useSignalR.js'
import { useFormatting } from '../composables/useFormatting.js'
import { axleApi } from '../services/axleApi.js'
import { getHouseId } from '../utils/cookies.js'
import { AxleTokenError, axleStatusLines, encryptAxleToken } from '../utils/axleToken.js'

const emit = defineEmits(['save', 'cancel'])

const { loadEntities, loadSettings, saveSettings, settings, entities, entitiesByDomain, loading: settingsLoading } = useDeviceSettings()

const loading = ref(true)
const saving = ref(false)
const saveError = ref(null)
const activeTab = ref('battery')

const tabs = [
  { key: 'battery', label: 'Battery' },
  { key: 'solar', label: 'Solar' },
  { key: 'grid', label: 'Grid' },
  { key: 'carCharger', label: 'Car charger' },
  { key: 'realtimePower', label: 'Realtime power' },
  { key: 'axle', label: 'Axle VPP' }
]

// --- Axle VPP token ---
// The token lives only in this ref while the modal is open: it is never logged, stored or shown, and leaves the
// page only encrypted to the house app's public key (utils/axleToken.js).
const { formatTimeDisplay } = useFormatting()
const houseId = getHouseId()
// The connection belongs to the battery page; this modal only adds and removes its own handler, and must never
// connect or disconnect it.
const signalR = houseId ? useSignalR(houseId) : null

const axleStatus = ref(null)
const axleStatusLoaded = ref(false)
const axleStatusFailed = ref(false)
const axleToken = ref('')
const axleSaving = ref(false)
const axleRemoving = ref(false)
const axleError = ref(null)
const axleMessage = ref(null)
const confirmingRemove = ref(false)
let axleRefetchTimer = null

const axleBusy = computed(() => axleSaving.value || axleRemoving.value)
const axleCanSend = computed(() => !!axleStatus.value?.publicKey)
const axleLines = computed(() => {
  if (!axleStatusLoaded.value) return []
  if (axleStatusFailed.value) return [{ text: "Couldn't load the app's Axle status.", tone: 'error' }]
  return axleStatusLines(axleStatus.value, { formatClock: formatTimeDisplay })
})

async function loadAxleStatus() {
  try {
    axleStatus.value = await axleApi.getAxleStatus()
    axleStatusFailed.value = false
  } catch {
    // axleApi has already shown an error toast.
    axleStatusFailed.value = true
  } finally {
    axleStatusLoaded.value = true
  }
}

// SignalR's axle-status-changed normally arrives first; this covers a page whose connection is down.
function refetchAxleStatusSoon() {
  clearTimeout(axleRefetchTimer)
  axleRefetchTimer = setTimeout(loadAxleStatus, 5000)
}

async function saveAxleToken() {
  if (!axleToken.value.trim() || axleBusy.value) return
  axleSaving.value = true
  axleError.value = null
  axleMessage.value = null
  try {
    // The app's key can change while the modal sits open, so encrypt to the one it reports now.
    const fresh = await axleApi.getAxleStatus()
    axleStatus.value = fresh
    axleStatusFailed.value = false
    const encryptedToken = await encryptAxleToken(fresh?.publicKey, axleToken.value)
    await axleApi.setAxleToken(encryptedToken)
    axleToken.value = ''
    axleMessage.value = 'Token sent. The app will start using it next time it checks in.'
    await loadAxleStatus()
    refetchAxleStatusSoon()
  } catch (err) {
    axleError.value = err instanceof AxleTokenError ? err.message : "The token wasn't saved. Try again."
  } finally {
    axleSaving.value = false
  }
}

async function removeAxleToken() {
  if (axleBusy.value) return
  axleRemoving.value = true
  axleError.value = null
  axleMessage.value = null
  try {
    await axleApi.setAxleToken('')
    confirmingRemove.value = false
    axleMessage.value = "Token removed. The app will fall back to its config file's token, if it has one."
    await loadAxleStatus()
    refetchAxleStatusSoon()
  } catch {
    axleError.value = "The token wasn't removed. Try again."
  } finally {
    axleRemoving.value = false
  }
}

// The app has reported: its status now says what happened to the token, so the "sent" note has done its job.
function handleAxleStatusChanged() {
  axleMessage.value = null
  loadAxleStatus()
}

onMounted(() => {
  signalR?.on('axle-status-changed', handleAxleStatusChanged)
  loadAxleStatus()
})

onUnmounted(() => {
  clearTimeout(axleRefetchTimer)
  signalR?.off('axle-status-changed')
  axleToken.value = ''
})

const sensorEntities = entitiesByDomain('sensor')
const selectEntities = entitiesByDomain('select')
const switchEntities = entitiesByDomain('switch')
const numberEntities = entitiesByDomain('number')
const powerSensorEntities = computed(() =>
  sensorEntities.value.filter(e => {
    const state = e.state || ''
    return state.endsWith(' W') || state.endsWith(' kW')
  })
)

const form = reactive({
  // Device settings battery.powerDown*: on unless switched off, except the export trim, which is off unless switched on.
  powerDownEnabled: true,
  powerDownSavingSessions: true,
  powerDownExportTrim: false,
  powerDownTopUp: true,
  happyHourBooking: true,
  batteryChargePercentSensorId: '',
  chargerUseModeSelectorId: '',
  manualModeSelectorId: '',
  batteryChargeMaxCurrentNumberId: '',
  totalBatteryPowerChargeSensorId: '',
  exportLimitNumberId: '',
  totalPvPowerSensorId: '',
  electricityRateSensorId: '',
  exportRateSensorId: '',
  chargerCurrentSensorId: '',
  chargerSwitchId: '',
  chargerLockId: '',
  chargeFromWastedSolar: true,
  pauseForPowerDown: true,
  batteryCapacityKwh: null,
  batteryUsableCapacityKwh: null,
  batteryWarrantyThroughputKwh: null,
  batteryLifetimeChargeEnergySensorId: '',
  batteryLifetimeDischargeEnergySensorId: '',
  batteryStateOfHealthSensorId: '',
  maxChargeCurrentAmps: null,
  gridImportPowerSensorId: '',
  gridExportPowerSensorId: '',
  solarPowerSensorId: '',
  batteryPowerSensorId: ''
})

// Find an entity by exact ID, returning the ID if it exists
function findEntity(entityId) {
  return entities.value.find(e => e.entityId === entityId)?.entityId || ''
}

// Find an entity by pattern (supports * wildcards), returning the first match
// excludePattern optionally filters out matches containing a substring
function findEntityByPattern(pattern, excludeSubstring) {
  const regex = new RegExp('^' + pattern.replace(/\*/g, '.*') + '$')
  return entities.value.find(e =>
    regex.test(e.entityId) && (!excludeSubstring || !e.entityId.includes(excludeSubstring))
  )?.entityId || ''
}

// Default entity mappings — exact IDs or wildcard patterns
const defaults = {
  batteryChargePercentSensorId: 'sensor.solax_inverter_battery_capacity',
  chargerUseModeSelectorId: 'select.solax_inverter_charger_use_mode',
  manualModeSelectorId: 'select.solax_inverter_manual_mode_select',
  batteryChargeMaxCurrentNumberId: 'number.solax_inverter_battery_charge_max_current',
  totalBatteryPowerChargeSensorId: 'sensor.solax_inverter_total_battery_power_charge',
  totalPvPowerSensorId: 'sensor.solax_inverter_pv_power_total',
  exportLimitNumberId: 'number.solax_inverter_export_control_user_limit',
  electricityRateSensorId: 'sensor.octopus_energy_electricity_*_current_rate',
  exportRateSensorId: 'sensor.octopus_energy_electricity_*_export_current_rate',
  chargerCurrentSensorId: 'sensor.hypervolt_charger_current',
  gridImportPowerSensorId: 'sensor.solax_inverter_grid_import',
  gridExportPowerSensorId: 'sensor.solax_inverter_grid_export',
  solarPowerSensorId: 'sensor.solax_inverter_pv_power_total',
  batteryPowerSensorId: 'sensor.solax_inverter_total_battery_power_charge'
}

function resolveDefault(key) {
  const pattern = defaults[key]
  if (!pattern.includes('*')) return findEntity(pattern)
  // For import rate, exclude export entities so the wildcard doesn't match the wrong one
  if (key === 'electricityRateSensorId') return findEntityByPattern(pattern, 'export')
  return findEntityByPattern(pattern)
}

onMounted(async () => {
  try {
    await Promise.all([loadEntities(), loadSettings()])

    if (settings.value?.battery) {
      const b = settings.value.battery
      form.batteryChargePercentSensorId = b.batteryChargePercentSensorId || ''
      form.chargerUseModeSelectorId = b.chargerUseModeSelectorId || ''
      form.manualModeSelectorId = b.manualModeSelectorId || ''
      form.batteryChargeMaxCurrentNumberId = b.batteryChargeMaxCurrentNumberId || ''
      form.totalBatteryPowerChargeSensorId = b.totalBatteryPowerChargeSensorId || ''
      form.exportLimitNumberId = b.exportLimitNumberId || ''
      form.totalPvPowerSensorId = b.totalPvPowerSensorId || ''
      form.electricityRateSensorId = b.electricityRateSensorId || ''
      form.exportRateSensorId = b.exportRateSensorId || ''
      form.batteryCapacityKwh = b.batteryCapacityKwh ?? null
      form.batteryUsableCapacityKwh = b.batteryUsableCapacityKwh ?? null
      form.batteryWarrantyThroughputKwh = b.batteryWarrantyThroughputKwh ?? null
      form.batteryLifetimeChargeEnergySensorId = b.batteryLifetimeChargeEnergySensorId || ''
      form.batteryLifetimeDischargeEnergySensorId = b.batteryLifetimeDischargeEnergySensorId || ''
      form.batteryStateOfHealthSensorId = b.batteryStateOfHealthSensorId || ''
      form.maxChargeCurrentAmps = b.maxChargeCurrentAmps ?? null
      form.powerDownEnabled = b.powerDownEnabled !== false
      form.powerDownSavingSessions = b.powerDownSavingSessions !== false
      form.powerDownExportTrim = b.powerDownExportTrim === true
      form.powerDownTopUp = b.powerDownTopUp !== false
      form.happyHourBooking = b.happyHourBooking !== false
    }

    if (settings.value?.carCharger) {
      const c = settings.value.carCharger
      form.chargerCurrentSensorId = c.chargerCurrentSensorId || ''
      form.chargerSwitchId = c.chargerSwitchId || ''
      form.chargerLockId = c.chargerLockId || ''
      form.chargeFromWastedSolar = c.chargeFromWastedSolar !== false
      form.pauseForPowerDown = c.pauseForPowerDown !== false
    }

    if (settings.value?.realtimePower) {
      const rp = settings.value.realtimePower
      form.gridImportPowerSensorId = rp.gridImportPowerSensorId || ''
      form.gridExportPowerSensorId = rp.gridExportPowerSensorId || ''
      form.solarPowerSensorId = rp.solarPowerSensorId || ''
      form.batteryPowerSensorId = rp.batteryPowerSensorId || ''
    }

    // Auto-populate empty fields with defaults if matching entities exist
    for (const key of Object.keys(defaults)) {
      if (!form[key]) {
        form[key] = resolveDefault(key)
      }
    }
  } finally {
    loading.value = false
  }
})

function handleCancel() {
  emit('cancel')
}

async function handleSave() {
  saving.value = true
  saveError.value = null

  try {
    // The whole blob is replaced on save, so start from what is held: this form edits only some of it (not the heating
    // settings, the car's expected charging windows, nor the battery's boosts and planned usage and the limits it has no field for).
    const payload = {
      ...(settings.value || {}),
      battery: {
        ...(settings.value?.battery || {}),
        batteryChargePercentSensorId: form.batteryChargePercentSensorId || null,
        chargerUseModeSelectorId: form.chargerUseModeSelectorId || null,
        manualModeSelectorId: form.manualModeSelectorId || null,
        batteryChargeMaxCurrentNumberId: form.batteryChargeMaxCurrentNumberId || null,
        totalBatteryPowerChargeSensorId: form.totalBatteryPowerChargeSensorId || null,
        exportLimitNumberId: form.exportLimitNumberId || null,
        totalPvPowerSensorId: form.totalPvPowerSensorId || null,
        electricityRateSensorId: form.electricityRateSensorId || null,
        exportRateSensorId: form.exportRateSensorId || null,
        batteryCapacityKwh: form.batteryCapacityKwh || null,
        batteryUsableCapacityKwh: form.batteryUsableCapacityKwh || null,
        batteryWarrantyThroughputKwh: form.batteryWarrantyThroughputKwh || null,
        batteryLifetimeChargeEnergySensorId: form.batteryLifetimeChargeEnergySensorId || null,
        batteryLifetimeDischargeEnergySensorId: form.batteryLifetimeDischargeEnergySensorId || null,
        batteryStateOfHealthSensorId: form.batteryStateOfHealthSensorId || null,
        maxChargeCurrentAmps: form.maxChargeCurrentAmps || null,
        powerDownEnabled: form.powerDownEnabled,
        powerDownSavingSessions: form.powerDownSavingSessions,
        powerDownExportTrim: form.powerDownExportTrim,
        powerDownTopUp: form.powerDownTopUp,
        happyHourBooking: form.happyHourBooking
      },
      carCharger: {
        ...(settings.value?.carCharger || {}),
        chargerCurrentSensorId: form.chargerCurrentSensorId || null,
        chargerSwitchId: form.chargerSwitchId || null,
        chargerLockId: form.chargerLockId || null,
        chargeFromWastedSolar: form.chargeFromWastedSolar,
        pauseForPowerDown: form.pauseForPowerDown
      },
      realtimePower: {
        ...(settings.value?.realtimePower || {}),
        gridImportPowerSensorId: form.gridImportPowerSensorId || null,
        gridExportPowerSensorId: form.gridExportPowerSensorId || null,
        solarPowerSensorId: form.solarPowerSensorId || null,
        batteryPowerSensorId: form.batteryPowerSensorId || null
      }
    }

    await saveSettings(payload)
    emit('save')
  } catch (err) {
    saveError.value = err.message || 'Failed to save settings'
  } finally {
    saving.value = false
  }
}
</script>

<style scoped>
.setup-overlay {
  position: fixed;
  inset: 0;
  background-color: var(--overlay);
  display: flex;
  align-items: center;
  justify-content: center;
  padding: var(--safe-top) var(--safe-right) var(--safe-bottom) var(--safe-left);
  z-index: 1000;
  animation: fadeIn 0.2s;
}

.setup-modal {
  background: var(--bg-secondary);
  border: 1px solid var(--border-color);
  border-radius: 12px;
  width: 90%;
  max-width: 520px;
  max-height: 90vh;
  display: flex;
  flex-direction: column;
  box-shadow: 0 8px 32px var(--shadow-md);
  animation: slideUp 0.25s;
}

.setup-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 1rem 1.25rem;
  border-bottom: 1px solid var(--border-color);
}

.setup-header h3 {
  margin: 0;
  font-size: 1.1rem;
  font-weight: 600;
  color: var(--text-primary);
}

.close-btn {
  background: none;
  border: none;
  color: var(--icon-color);
  cursor: pointer;
  padding: 4px;
  border-radius: 4px;
  transition: background-color 0.15s, color 0.15s;
}

.close-btn:hover {
  color: var(--text-primary);
  background-color: var(--hover-bg);
}

.tab-bar {
  display: flex;
  border-bottom: 1px solid var(--border-color);
  padding: 0 1.25rem;
  gap: 0.25rem;
  overflow-x: auto;
  /* Scrolls sideways when six tabs don't fit; a thin themed bar, not the browser's bright default. */
  scrollbar-width: thin;
  scrollbar-color: var(--border-color) transparent;
}

.tab-btn {
  flex-shrink: 0;
  white-space: nowrap;
  background: none;
  border: none;
  border-bottom: 2px solid transparent;
  padding: 0.65rem 0.75rem;
  font-size: 0.85rem;
  font-weight: 500;
  color: var(--text-secondary);
  cursor: pointer;
  transition: color 0.15s, border-color 0.15s;
}

.tab-btn:hover {
  color: var(--text-primary);
}

.tab-btn.active {
  color: var(--color-primary);
  border-bottom-color: var(--color-primary);
}

.setup-loading {
  padding: 2rem;
  text-align: center;
  color: var(--text-secondary);
}

.setup-form {
  padding: 1rem 1.25rem;
  overflow-y: auto;
  flex: 1;
  display: flex;
  flex-direction: column;
  gap: 0.85rem;
}

.form-group {
  display: flex;
  flex-direction: column;
  gap: 0.35rem;
}

.form-group label {
  font-size: 0.8rem;
  font-weight: 500;
  color: var(--text-secondary);
}

.form-group label.check-row {
  display: flex;
  align-items: center;
  gap: 8px;
}

.check-row input {
  flex: none;
}

.form-group .hint {
  font-size: 0.72rem;
  line-height: 1.4;
  color: var(--text-tertiary);
}

.health-sensors summary {
  cursor: pointer;
  min-height: 44px;
  display: flex;
  align-items: center;
  gap: 0.4rem;
  font-size: 0.8rem;
  font-weight: 500;
  color: var(--text-secondary);
}

/* A flex summary loses the browser's own marker, so draw one */
.health-sensors summary::before {
  content: '▸';
  display: inline-block;
  transition: transform 0.15s;
}

.health-sensors[open] summary::before {
  transform: rotate(90deg);
}

.health-sensors-body {
  display: flex;
  flex-direction: column;
  gap: 0.35rem;
  padding-bottom: 0.5rem;
}

.text-input {
  padding: 0.5rem 0.75rem;
  background: var(--bg-tertiary);
  color: var(--text-primary);
  border: 1px solid var(--border-color);
  border-radius: 6px;
  font-size: 0.85rem;
  outline: none;
  width: 100%;
  box-sizing: border-box;
}

.text-input:focus {
  border-color: var(--color-primary);
}

.text-input:disabled {
  opacity: 0.5;
  cursor: not-allowed;
}

.axle-status {
  display: flex;
  flex-direction: column;
  gap: 0.35rem;
}

.axle-line {
  font-size: 0.85rem;
  line-height: 1.4;
  color: var(--text-primary);
}

.axle-line.tone-muted {
  color: var(--text-secondary);
}

.axle-line.tone-ok {
  color: var(--color-success);
}

.axle-line.tone-warning {
  color: var(--color-warning);
}

.axle-line.tone-error {
  color: var(--color-danger);
}

.help-text {
  margin: 0;
  font-size: 0.75rem;
  line-height: 1.4;
  color: var(--text-secondary);
}

.axle-actions {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 0.5rem;
  margin-top: 0.35rem;
}

.confirm-text {
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.btn-cancel:disabled,
.btn-danger:disabled {
  opacity: 0.5;
  cursor: not-allowed;
}

.btn-danger {
  background-color: var(--color-danger);
  color: white;
}

.btn-danger:hover:not(:disabled) {
  background-color: var(--color-danger-hover);
}

.error-message {
  padding: 0.5rem 1.25rem;
  color: var(--color-danger);
  font-size: 0.8rem;
}

.setup-footer {
  display: flex;
  justify-content: flex-end;
  gap: 0.5rem;
  padding: 1rem 1.25rem;
  border-top: 1px solid var(--border-color);
}

.btn {
  padding: 0.5rem 1.25rem;
  border: none;
  border-radius: 6px;
  font-size: 0.85rem;
  font-weight: 500;
  cursor: pointer;
  transition: background-color 0.15s;
}

.btn-cancel {
  background-color: var(--btn-secondary-bg);
  color: var(--text-primary);
}

.btn-cancel:hover {
  background-color: var(--btn-secondary-hover);
}

.btn-save {
  background-color: var(--color-primary);
  color: white;
}

.btn-save:hover:not(:disabled) {
  background-color: var(--color-primary-hover);
}

.btn-save:disabled {
  opacity: 0.5;
  cursor: not-allowed;
}

@keyframes fadeIn {
  from { opacity: 0; }
  to { opacity: 1; }
}

@keyframes slideUp {
  from { opacity: 0; transform: translateY(20px); }
  to { opacity: 1; transform: translateY(0); }
}
</style>
