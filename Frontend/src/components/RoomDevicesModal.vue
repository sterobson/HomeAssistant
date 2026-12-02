<template>
  <div class="devices-overlay" :style="{ zIndex }" @click.self="emit('close')">
    <div class="devices-modal" role="dialog" aria-modal="true" :aria-label="title">
      <div class="devices-header">
        <h3>{{ title }}</h3>
        <button class="close-btn" aria-label="Close" @click="emit('close')">
          <svg width="20" height="20" viewBox="0 0 20 20" fill="currentColor">
            <path d="M4.646 4.646a.5.5 0 01.708 0L10 9.293l4.646-4.647a.5.5 0 01.708.708L10.707 10l4.647 4.646a.5.5 0 01-.708.708L10 10.707l-4.646 4.647a.5.5 0 01-.708-.708L9.293 10 4.646 5.354a.5.5 0 010-.708z"/>
          </svg>
        </button>
      </div>

      <div class="devices-body">
        <p class="devices-hint">
          What the heating uses here and the batteries that belong here, with each device's state when the house
          last reported.
        </p>

        <!-- Narrow the list to one kind of device (owner, 2026-10-21). -->
        <div class="filter-bar" role="group" aria-label="Show">
          <button
            v-for="filter in DEVICE_FILTERS"
            :key="filter.key"
            type="button"
            class="filter-btn"
            :class="{ active: activeFilter === filter.key }"
            :aria-pressed="activeFilter === filter.key"
            @click="activeFilter = filter.key"
          >
            {{ filter.label }}
          </button>
        </div>

        <p v-if="visibleSections.length === 0" class="no-devices">Nothing here matches this filter.</p>

        <section v-for="section in visibleSections" :key="section.roomId" class="devices-section">
          <h4 v-if="showSectionTitles" class="section-title">
            <span v-if="section.icon" class="section-icon" aria-hidden="true">{{ section.icon }}</span>{{ section.title }}
          </h4>

          <!-- Which presence detectors make this zone count as in use; only once the app reports them. -->
          <div v-if="section.occupancy && section.showOccupancy" class="occupancy-row">
            <span class="occupancy-summary">
              {{ occupancySummary(section) }}<span v-if="zoneOccupancy === null" class="rules-default"> (built-in)</span>
            </span>
            <button type="button" class="rules-btn" @click="openOccupancy(section)">Occupancy</button>
          </div>

          <!-- How long this zone's radiators are expected to take to warm it: the longest of them. -->
          <p v-if="section.showWarmUp && warmUpFor(section)" class="warm-up-row">
            {{ warmUpFor(section) }}
          </p>

          <p v-if="activeFilter === 'all' && section.devices.length === 0 && !section.batteries?.length" class="no-devices">
            No devices. Nothing is bound to this name, or the house has not reported yet.
          </p>

          <template v-if="section.devices.length > 0">
            <div v-for="group in groupDevices(section.devices)" :key="group.key" class="device-group">
              <h5 class="group-title">{{ group.title }}</h5>
              <ul class="device-list">
                <li v-for="device in group.devices" :key="device.entityId" class="device" :class="{ unavailable: isUnavailable(device) }">
                  <div class="device-main">
                    <span class="device-name">{{ deviceName(device) }}</span>
                    <span class="device-state">{{ describeState(device, formatTempWithUnit) }}</span>
                  </div>
                  <div class="device-meta">
                    <span class="device-role">{{ roleLabel(device.role) }}</span>
                  </div>
                  <p v-if="warmUpRateFor(device)" class="device-warm-up">{{ warmUpRateFor(device) }}</p>
                  <!-- What the app has seen this radiator valve do wrong (utils/valveHealth.js): flagged faults in
                       full, with what to check; ones a later boiler run cleared, in a line. -->
                  <div v-for="issue in flaggedIssues(device)" :key="issue.kind" class="valve-issue flagged" role="note">
                    <p class="valve-issue-title">
                      <svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor" aria-hidden="true">
                        <path d="M8.982 1.566a1.13 1.13 0 00-1.96 0L.165 13.233c-.457.778.091 1.767.98 1.767h13.713c.889 0 1.438-.99.98-1.767L8.982 1.566zM8 5c.535 0 .954.462.9.995l-.35 3.507a.552.552 0 01-1.1 0L7.1 5.995A.905.905 0 018 5zm.002 6a1 1 0 110 2 1 1 0 010-2z"/>
                      </svg>
                      {{ valveIssueLabel(issue.kind) }}
                    </p>
                    <p>{{ describeWhatWasSeen(issue, formatTempWithUnit) }} {{ describeHistory(issue, when) }}</p>
                    <p class="valve-issue-hint">{{ suggestion(issue.kind) }}</p>
                  </div>
                  <p v-for="issue in clearedIssues(device)" :key="issue.kind" class="valve-issue cleared">
                    {{ valveIssueLabel(issue.kind) }}: {{ describeHistory(issue, when) }}
                  </p>
                  <!-- Only the devices the heating code switches have rules. -->
                  <div v-if="isDrivable(device)" class="device-rules">
                    <span class="rules-summary">
                      {{ rulesSummary(device) }}<span v-if="rulesAreBuiltIn(device)" class="rules-default"> (built-in)</span>
                    </span>
                    <button type="button" class="rules-btn" @click="openRules(device)">Rules</button>
                  </div>
                </li>
              </ul>
            </div>
          </template>

          <!-- Every replaceable battery shown here: the heating devices' own, and buttons and sensors placed here
               by their Home Assistant area (utils/batteries.js). -->
          <div v-if="section.batteries?.length" class="device-group">
            <h5 class="group-title">Batteries</h5>
            <ul class="device-list">
              <li
                v-for="battery in sortedBatteries(section.batteries)"
                :key="battery.entityId"
                class="device"
                :class="{ unavailable: battery.percent == null, 'battery-low': isLow(battery) }"
              >
                <div class="device-main">
                  <span class="device-name">{{ battery.name }}</span>
                  <span class="device-state">{{ battery.percent == null ? 'Unavailable' : `${Math.round(battery.percent)}%` }}</span>
                </div>
                <div v-if="battery.area" class="device-meta">
                  <span class="device-role">{{ battery.area }}</span>
                </div>
              </li>
            </ul>
          </div>
        </section>
      </div>

      <div class="devices-actions">
        <button type="button" class="btn btn-secondary" @click="emit('close')">Close</button>
      </div>
    </div>

    <DeviceRulesModal
      v-if="editingDevice"
      :key="editingDevice.entityId"
      :device-title="deviceName(editingDevice)"
      :device-role="editingDevice.role"
      :device="editingDevice"
      :rate-from-name="editingDevice.heatingRateFromEntityId ? nameOfDevice(editingDevice.heatingRateFromEntityId) : ''"
      :rules="effectiveRules(editingDevice, deviceRules)"
      :is-default="rulesAreBuiltIn(editingDevice)"
      :presence-sources="presenceSources"
      :saving="savingRules"
      :error="rulesError"
      :z-index="zIndex + 100"
      @save="saveRules"
      @cancel="closeRules"
    />

    <ZoneOccupancyModal
      v-if="editingZone"
      :key="editingZone.roomId"
      :zone-title="editingZone.title"
      :detector-ids="effectiveDetectorIds(editingZone, zoneOccupancy)"
      :available="editingZone.occupancy.available"
      :is-default="zoneOccupancy === null"
      :saving="savingOccupancy"
      :error="occupancyError"
      :z-index="zIndex + 100"
      @save="saveOccupancy"
      @cancel="closeOccupancy"
    />
  </div>
</template>

<script setup>
import { computed, onMounted, ref } from 'vue'
import DeviceRulesModal from './DeviceRulesModal.vue'
import ZoneOccupancyModal from './ZoneOccupancyModal.vue'
import { useDeviceSettings } from '../composables/useDeviceSettings.js'
import { useFormatting } from '../composables/useFormatting.js'
import { DEVICE_FILTERS, describeState, deviceName, filterSection, groupDevices, isUnavailable, roleLabel } from '../utils/roomDevices.js'
import { effectiveRules, isDrivable, summariseRules } from '../utils/deviceRules.js'
import { effectiveDetectorIds, summariseOccupancy } from '../utils/zoneOccupancy.js'
import { isLow } from '../utils/batteries.js'
import { describeWarmUpRate, formatMinutes, zoneWarmUp } from '../utils/warmUp.js'
import { clearedIssues, describeHistory, describeWhatWasSeen, flaggedIssues, formatWhen, suggestion, valveIssueLabel } from '../utils/valveHealth.js'

// Lowest first, so a battery that needs changing is at the top; then by name.
const sortedBatteries = (batteries) => [...batteries].sort((a, b) =>
  (a.percent ?? 101) - (b.percent ?? 101) || a.name.localeCompare(b.name, undefined, { numeric: true, sensitivity: 'base' }))

const { formatTempWithUnit, currentTempUnit, formatTimeDisplay } = useFormatting()
// "today at 15:05", in the user's time format, for valve findings.
const when = (iso) => formatWhen(iso, new Date(), formatTimeDisplay)
const { deviceRules, reloadSettings, saveDeviceRules, zoneOccupancy, saveZoneOccupancy } = useDeviceSettings()

const props = defineProps({
  title: {
    type: String,
    default: 'Devices'
  },
  // [{ roomId, title, icon, devices }] from deviceSections() in utils/roomDevices.js
  sections: {
    type: Array,
    required: true
  },
  zIndex: {
    type: Number,
    default: 1000
  },
  // [{ name, label, kind }] zones that can detect presence, then phones (utils/deviceRules.js presenceSources), for
  // labelling and choosing rule sources.
  presenceSources: {
    type: Array,
    default: () => []
  },
  // Every drivable device in the house, so the first save can keep the other devices' built-in defaults.
  allDevices: {
    type: Array,
    default: () => []
  },
  // Every zone ({ name, occupancy }), so the first occupancy save can keep the other zones' built-in detectors.
  allZones: {
    type: Array,
    default: () => []
  }
})

const emit = defineEmits(['close'])

// A single zone needs no heading of its own; the modal title already names it.
const showSectionTitles = computed(() => props.sections.length > 1)

// Which kind of device to show; sections the filter leaves empty are hidden (utils/roomDevices.js).
const activeFilter = ref('all')
const visibleSections = computed(() =>
  props.sections.map(section => filterSection(section, activeFilter.value)).filter(Boolean))

// The rules blob decides what a device's rules are once it exists, so it has to be loaded to show them.
// Fetched afresh on every opening: the page loads device settings once and nothing pushes changes to it, so a
// choice saved elsewhere (another tab or device) would otherwise show stale ticks, and a save would write them back.
onMounted(() => reloadSettings())

// "Radiators take about 45 min to warm this room": the longest of the zone's radiators, or the 30 minutes an Auto
// radiator assumes until it has been measured.
const warmUpFor = (section) => {
  const warmUp = zoneWarmUp(section.devices)
  if (!warmUp) return ''
  return warmUp.assumed
    ? `Radiators are assumed to take about ${formatMinutes(warmUp.minutes)} to warm this room until they have been measured.`
    : `Radiators take about ${formatMinutes(warmUp.minutes)} to warm this room.`
}
// The name of the valve an unmeasured one borrows its warm-up rate from: in this list if it is here, else anywhere.
const nameOfDevice = (entityId) => {
  const found = props.sections.flatMap(section => section.devices).find(d => d.entityId === entityId)
    ?? props.allDevices.find(d => d.entityId === entityId)
  return found ? deviceName(found) : entityId
}
const warmUpRateFor = (device) => describeWarmUpRate(device, currentTempUnit.value, nameOfDevice)

const zoneLabel = (name) => props.presenceSources.find(z => z.name === name)?.label ?? name
const rulesSummary = (device) => summariseRules(effectiveRules(device, deviceRules.value), zoneLabel, device.role)
// Built-in defaults only apply while nothing has been saved.
const rulesAreBuiltIn = (device) => deviceRules.value === null && device.rulesAreDefault === true

const editingDevice = ref(null)
const savingRules = ref(false)
const rulesError = ref('')

const openRules = (device) => {
  rulesError.value = ''
  editingDevice.value = device
}

const closeRules = () => {
  if (!savingRules.value) editingDevice.value = null
}

const occupancySummary = (section) =>
  summariseOccupancy(effectiveDetectorIds(section, zoneOccupancy.value), section.occupancy?.available ?? [])

const editingZone = ref(null)
const savingOccupancy = ref(false)
const occupancyError = ref('')

const openOccupancy = (section) => {
  occupancyError.value = ''
  editingZone.value = section
}

const closeOccupancy = () => {
  if (!savingOccupancy.value) editingZone.value = null
}

const saveOccupancy = async (detectorIds) => {
  savingOccupancy.value = true
  occupancyError.value = ''
  try {
    await saveZoneOccupancy(editingZone.value.name, detectorIds, props.allZones)
    editingZone.value = null
  } catch (err) {
    occupancyError.value = err?.message || 'The occupancy could not be saved. Try again.'
  } finally {
    savingOccupancy.value = false
  }
}

const saveRules = async (rules) => {
  savingRules.value = true
  rulesError.value = ''
  try {
    await saveDeviceRules(editingDevice.value.entityId, rules, props.allDevices)
    editingDevice.value = null
  } catch (err) {
    rulesError.value = err?.message || 'The rules could not be saved. Try again.'
  } finally {
    savingRules.value = false
  }
}
</script>

<style scoped>
.devices-overlay {
  position: fixed;
  top: 0;
  left: 0;
  right: 0;
  bottom: 0;
  background-color: var(--overlay);
  display: flex;
  align-items: center;
  justify-content: center;
  padding: max(1rem, var(--safe-top)) max(1rem, var(--safe-right)) max(1rem, var(--safe-bottom)) max(1rem, var(--safe-left));
  animation: fadeIn 0.2s;
  cursor: default;
}

@keyframes fadeIn {
  from { opacity: 0; }
  to { opacity: 1; }
}

.devices-modal {
  background: var(--bg-secondary);
  border-radius: 12px;
  box-shadow: 0 8px 32px var(--shadow-md);
  width: 100%;
  max-width: 480px;
  max-height: 90vh;
  display: flex;
  flex-direction: column;
  animation: slideUp 0.3s;
}

@keyframes slideUp {
  from { transform: translateY(20px); opacity: 0; }
  to { transform: translateY(0); opacity: 1; }
}

.devices-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 1rem;
  padding: 1.25rem 1.5rem;
  border-bottom: 1px solid var(--border-color);
}

.devices-header h3 {
  font-size: 1.25rem;
  font-weight: 600;
  color: var(--text-primary);
  margin: 0;
  overflow-wrap: anywhere;
}

.close-btn {
  background: none;
  border: none;
  cursor: pointer;
  color: var(--icon-color);
  padding: 0.25rem;
  display: flex;
  border-radius: 4px;
  flex: 0 0 auto;
}

.close-btn:hover {
  background-color: var(--hover-bg);
}

.devices-body {
  padding: 1rem 1.5rem;
  overflow-y: auto;
}

.devices-hint {
  margin: 0 0 0.75rem;
  font-size: 0.85rem;
  color: var(--text-secondary);
}

.devices-section + .devices-section {
  margin-top: 1rem;
}

.section-title {
  margin: 0 0 0.5rem;
  font-size: 0.95rem;
  font-weight: 600;
  color: var(--text-primary);
}

.section-icon {
  margin-right: 0.35rem;
}

.no-devices {
  margin: 0;
  font-size: 0.85rem;
  color: var(--text-secondary);
}

.device-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 0.375rem;
}

.device {
  padding: 0.625rem 0.75rem;
  background: var(--bg-primary);
  border: 1px solid var(--border-color);
  border-radius: 8px;
}

.device.unavailable {
  border-color: var(--color-danger, #e74c3c);
}

.device-group + .device-group {
  margin-top: 0.75rem;
}

.group-title {
  margin: 0 0 0.375rem;
  font-size: 0.8rem;
  font-weight: 600;
  color: var(--text-secondary);
}

/* On a narrow screen the state drops onto its own line rather than squeezing the name. */
.device-main,
.device-meta {
  display: flex;
  flex-wrap: wrap;
  align-items: baseline;
  justify-content: space-between;
  column-gap: 0.75rem;
  min-width: 0;
}

.device-name {
  flex: 1 1 10rem;
  font-weight: 500;
  color: var(--text-primary);
  overflow-wrap: anywhere;
}

.device-state {
  margin-left: auto;
  font-size: 0.9rem;
  color: var(--text-primary);
  text-align: right;
}

.device.unavailable .device-state {
  color: var(--color-danger, #e74c3c);
  font-weight: 600;
}

.device.battery-low {
  border-color: var(--color-warning);
}

.device.battery-low .device-state {
  color: var(--color-warning);
  font-weight: 600;
}

.device-meta {
  margin-top: 0.2rem;
  font-size: 0.75rem;
  color: var(--text-secondary);
}

.device-rules {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 0.5rem;
  margin-top: 0.5rem;
  padding-top: 0.5rem;
  border-top: 1px solid var(--border-color);
}

.rules-summary {
  flex: 1 1 10rem;
  font-size: 0.85rem;
  color: var(--text-primary);
}

.warm-up-row {
  margin: 0 0 0.75rem;
  font-size: 0.9rem;
  color: var(--text-secondary);
}

.device-warm-up {
  margin: 0.25rem 0 0;
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.valve-issue {
  margin: 0.5rem 0 0;
  font-size: 0.8rem;
}

.valve-issue.flagged {
  padding: 0.5rem 0.6rem;
  border-left: 3px solid var(--color-warning);
  border-radius: 4px;
  background: color-mix(in srgb, var(--color-warning) 10%, transparent);
}

.valve-issue.flagged p {
  margin: 0;
}

.valve-issue.flagged p + p {
  margin-top: 0.3rem;
}

.valve-issue-title {
  display: flex;
  align-items: center;
  gap: 0.35rem;
  font-weight: 600;
  color: var(--color-warning);
}

.valve-issue-hint,
.valve-issue.cleared {
  color: var(--text-secondary);
}

.filter-bar {
  display: flex;
  flex-wrap: wrap;
  gap: 0.4rem;
  margin-bottom: 1rem;
}

.filter-btn {
  padding: 0.3rem 0.75rem;
  border: 1px solid var(--border-color);
  border-radius: 999px;
  background: var(--bg-secondary);
  color: var(--text-primary);
  font-size: 0.85rem;
  font-weight: 600;
  cursor: pointer;
  transition: all 0.2s;
}

.filter-btn:hover {
  border-color: var(--color-primary);
}

.filter-btn.active {
  background: var(--color-primary);
  border-color: var(--color-primary);
  color: white;
}

.occupancy-row {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 0.5rem;
  margin-bottom: 0.75rem;
  padding: 0.6rem 0.75rem;
  background: var(--bg-primary);
  border: 1px solid var(--border-color);
  border-radius: 8px;
}

.occupancy-summary {
  flex: 1 1 10rem;
  font-size: 0.85rem;
  color: var(--text-primary);
}

.rules-default {
  color: var(--text-secondary);
}

.rules-btn {
  padding: 0.35rem 0.75rem;
  border: 1px solid var(--border-color);
  border-radius: 6px;
  background: var(--bg-secondary);
  color: var(--text-primary);
  font-size: 0.85rem;
  cursor: pointer;
}

.rules-btn:hover {
  background-color: var(--hover-bg);
}

.devices-actions {
  padding: 1rem 1.5rem 1.25rem;
  border-top: 1px solid var(--border-color);
}

.btn {
  width: 100%;
  padding: 0.75rem;
  border: none;
  border-radius: 8px;
  font-size: 0.95rem;
  font-weight: 600;
  cursor: pointer;
}

.btn-secondary {
  background-color: var(--btn-secondary-bg);
  color: var(--text-primary);
}

@media (max-width: 600px) {
  .devices-modal {
    border-radius: 0;
    max-height: calc(100vh - var(--safe-top) - var(--safe-bottom));
    height: 100%;
    max-width: none;
  }

  .devices-body {
    padding: 1rem;
  }
}
</style>
