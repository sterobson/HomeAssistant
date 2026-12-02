<template>
  <div class="notification-settings">
    <!-- This device -->
    <p class="status-line" :class="{ on: subscribed }" role="status">
      <span class="status-dot" aria-hidden="true"></span>
      {{ subscribed ? 'Notifications are on for this device' : 'Notifications are off for this device' }}
    </p>

    <div v-if="support.state !== 'ready'" class="notice" :class="'notice--' + support.state" role="note">
      <strong v-if="support.state === 'needs-install'">Add this app to your Home Screen first</strong>
      <strong v-else-if="support.state === 'denied'">Notifications are blocked</strong>
      <strong v-else>Notifications are not available here</strong>
      <span>{{ support.message }}</span>
    </div>

    <div v-if="configured === false" class="notice notice--server" role="note">
      <strong>Server not set up yet</strong>
      <span v-if="serverUnavailable">
        The server does not have notifications yet. They will work once the latest version has been deployed.
      </span>
      <span v-else>
        Notifications need push keys, and the owner has not added them to the Functions app yet.
        Once they have, you can turn them on here.
      </span>
    </div>

    <div class="button-row">
      <button
        v-if="!subscribed"
        type="button"
        class="action-btn primary"
        :disabled="!canEnable"
        @click="enable"
      >
        {{ busy ? 'Working...' : 'Enable on this device' }}
      </button>
      <template v-else>
        <button type="button" class="action-btn" :disabled="busy" @click="sendTest">Send test notification</button>
        <button type="button" class="action-btn danger" :disabled="busy" @click="disable">Disable</button>
      </template>
    </div>

    <p v-if="testResult" class="result" :class="testResult.ok ? 'result--ok' : 'result--error'" role="status">
      {{ testResult.message }}
    </p>
    <p v-if="error" class="result result--error" role="alert">{{ error }}</p>

    <!-- Which kinds, for this device -->
    <h3 class="section-title">Send this device notifications about</h3>
    <p class="helper">These choices are for this device only. Other devices choose for themselves.</p>

    <section v-for="group in NOTIFICATION_GROUPS" :key="group.id" class="type-group">
      <div class="group-header">
        <h4 :id="'notification-group-' + group.id" class="group-title">{{ group.label }}</h4>
        <!-- One switch for the whole group. A switch cannot be "mixed", so this is a checkbox that looks like one. -->
        <button
          type="button"
          class="group-toggle"
          role="checkbox"
          :aria-checked="groupAriaChecked(group.id)"
          :aria-label="'All ' + group.label.toLowerCase() + ' notifications'"
          @click="setGroupEnabled(group.id, nextGroupEnabled(preferences, group.id))"
        >
          <span
            class="switch-track"
            :class="{ on: getGroupState(preferences, group.id) === 'all', mixed: getGroupState(preferences, group.id) === 'some' }"
            aria-hidden="true"
          >
            <span class="switch-knob"></span>
          </span>
        </button>
      </div>

      <ul class="switch-list" :aria-labelledby="'notification-group-' + group.id">
        <li v-for="type in group.types" :key="type.id">
          <button
            type="button"
            class="switch-row"
            role="switch"
            :aria-checked="preferences.types[type.id] ? 'true' : 'false'"
            :aria-labelledby="'notification-type-' + type.id"
            :aria-describedby="'notification-type-' + type.id + '-description'"
            @click="setTypeEnabled(type.id, !preferences.types[type.id])"
          >
            <span class="switch-text">
              <span :id="'notification-type-' + type.id" class="switch-label">{{ type.label }}</span>
              <span :id="'notification-type-' + type.id + '-description'" class="switch-description">{{ type.description }}</span>
            </span>
            <span class="switch-track" :class="{ on: preferences.types[type.id] }" aria-hidden="true">
              <span class="switch-knob"></span>
            </span>
          </button>
        </li>
      </ul>
    </section>

    <!-- The whole house -->
    <h3 class="section-title">For the whole house</h3>
    <p class="helper">Quiet hours and the import cost threshold are shared by every device in this house.</p>

    <button
      type="button"
      class="switch-row"
      role="switch"
      :aria-checked="houseSettings.quietHoursEnabled ? 'true' : 'false'"
      aria-labelledby="quiet-hours-label"
      aria-describedby="quiet-hours-help"
      :disabled="savingHouse"
      @click="saveHouse({ quietHoursEnabled: !houseSettings.quietHoursEnabled })"
    >
      <span class="switch-text">
        <span id="quiet-hours-label" class="switch-label">Quiet hours</span>
        <span id="quiet-hours-help" class="switch-description">
          Notifications that arrive during quiet hours wait until they end, if they still matter.
          The inverter alert is the one exception while the battery is meant to be charging.
        </span>
      </span>
      <span class="switch-track" :class="{ on: houseSettings.quietHoursEnabled }" aria-hidden="true">
        <span class="switch-knob"></span>
      </span>
    </button>

    <div class="field-row" :class="{ disabled: !houseSettings.quietHoursEnabled }">
      <label class="field">
        <span class="field-label">From</span>
        <input
          type="time"
          class="field-input"
          :value="houseSettings.quietHoursStart"
          :disabled="savingHouse || !houseSettings.quietHoursEnabled"
          @change="saveTime('quietHoursStart', $event)"
        />
      </label>
      <label class="field">
        <span class="field-label">Until</span>
        <input
          type="time"
          class="field-input"
          :value="houseSettings.quietHoursEnd"
          :disabled="savingHouse || !houseSettings.quietHoursEnabled"
          @change="saveTime('quietHoursEnd', $event)"
        />
      </label>
    </div>

    <div class="field threshold-field" :class="{ disabled: !importCostOn }">
      <label class="field-label" for="import-cost-threshold">Import cost threshold</label>
      <div class="money-input">
        <span class="money-symbol" aria-hidden="true">£</span>
        <input
          id="import-cost-threshold"
          v-model="thresholdDraft"
          type="text"
          inputmode="decimal"
          autocomplete="off"
          class="field-input"
          aria-describedby="import-cost-threshold-help"
          :disabled="savingHouse"
          @blur="commitThreshold"
          @keydown.enter.prevent="commitThreshold"
        />
      </div>
      <p id="import-cost-threshold-help" class="helper">
        <template v-if="importCostOn">
          "High import cost tonight" is sent when tonight's predicted grid import cost is above this.
        </template>
        <template v-else>
          Only used by "High import cost tonight", which is off for this device. You can still change it here, for the whole house.
        </template>
      </p>
    </div>

    <p v-if="houseError" class="result result--error" role="alert">{{ houseError }}</p>
  </div>
</template>

<script setup>
import { computed, onMounted, ref, watch } from 'vue'
import { usePushNotifications } from '../composables/usePushNotifications.js'
import { useDeviceSettings } from '../composables/useDeviceSettings.js'
import {
  IMPORT_COST_TYPE_ID,
  NOTIFICATION_GROUPS,
  getGroupState,
  nextGroupEnabled,
  penceToPoundsText,
  poundsToPence
} from '../utils/pushNotifications.js'

const {
  support,
  configured,
  serverUnavailable,
  subscribed,
  busy,
  error,
  testResult,
  preferences,
  init,
  enable,
  disable,
  sendTest,
  setTypeEnabled,
  setGroupEnabled
} = usePushNotifications()

const {
  notificationSettings: houseSettings,
  saveNotificationSettings,
  reloadSettings
} = useDeviceSettings()

const canEnable = computed(() => support.value.state === 'ready' && configured.value === true && !busy.value)

// The threshold only matters to one type, so it is greyed (not locked) while that type is off for this device.
const importCostOn = computed(() => preferences.value.types[IMPORT_COST_TYPE_ID] === true)

// A group's checkbox: 'true', 'false' or 'mixed' when only some of its types are on.
const groupAriaChecked = (groupId) => {
  const state = getGroupState(preferences.value, groupId)
  if (state === 'all') return 'true'
  return state === 'some' ? 'mixed' : 'false'
}

// Quiet hours and the threshold are saved straight away, one change at a time.
const savingHouse = ref(false)
const houseError = ref(null)

const saveHouse = async (partial) => {
  if (savingHouse.value) return false

  savingHouse.value = true
  houseError.value = null
  try {
    await saveNotificationSettings(partial)
    return true
  } catch (failure) {
    console.error('Failed to save the notification settings:', failure)
    houseError.value = 'Could not save that. Nothing has changed.'
    return false
  } finally {
    savingHouse.value = false
  }
}

// An empty time box, which some browsers allow, is not saved: the input goes back to the saved time.
const saveTime = async (key, event) => {
  const value = event.target.value
  if (!/^\d{2}:\d{2}$/.test(value)) {
    event.target.value = houseSettings.value[key]
    return
  }
  if (value === houseSettings.value[key]) return

  const saved = await saveHouse({ [key]: value })
  if (!saved) event.target.value = houseSettings.value[key]
}

// The threshold is typed, so it is saved when the box loses focus or Enter is pressed, not on every key.
const thresholdDraft = ref(penceToPoundsText(houseSettings.value.importCostThresholdPence))

watch(() => houseSettings.value.importCostThresholdPence, (pence) => {
  thresholdDraft.value = penceToPoundsText(pence)
})

const commitThreshold = async () => {
  const pence = poundsToPence(thresholdDraft.value)
  if (pence === null) {
    houseError.value = 'Enter the threshold in pounds, for example 1.00.'
    thresholdDraft.value = penceToPoundsText(houseSettings.value.importCostThresholdPence)
    return
  }

  // Show it tidied (1.5 becomes 1.50) whether or not it changed.
  thresholdDraft.value = penceToPoundsText(pence)
  if (pence === houseSettings.value.importCostThresholdPence) {
    houseError.value = null
    return
  }

  const saved = await saveHouse({ importCostThresholdPence: pence })
  if (!saved) thresholdDraft.value = penceToPoundsText(houseSettings.value.importCostThresholdPence)
}

onMounted(() => {
  init()
  // The settings are saved as a whole blob, so start from the server's copy, whichever page this is.
  reloadSettings().catch(failure => console.error('Failed to load device settings:', failure))
})
</script>

<style scoped>
.notification-settings {
  display: flex;
  flex-direction: column;
  gap: 0.75rem;
}

.status-line {
  display: flex;
  align-items: center;
  gap: 0.5rem;
  margin: 0;
  font-size: 0.9rem;
  font-weight: 600;
  color: var(--text-secondary);
}

.status-line.on {
  color: var(--text-primary);
}

.status-dot {
  width: 0.6rem;
  height: 0.6rem;
  border-radius: 50%;
  background: var(--text-tertiary);
  flex-shrink: 0;
}

.status-line.on .status-dot {
  background: var(--color-success);
}

.notice {
  display: flex;
  flex-direction: column;
  gap: 0.25rem;
  padding: 0.75rem 0.875rem;
  border-radius: 8px;
  border: 1px solid var(--border-color);
  background: var(--bg-tertiary);
  color: var(--text-primary);
  font-size: 0.85rem;
  line-height: 1.4;
}

.notice strong {
  font-size: 0.9rem;
}

/* The iOS install message is the one thing standing between the person and notifications, so it stands out. */
.notice--needs-install {
  border-color: var(--color-warning);
  border-width: 2px;
  background: color-mix(in srgb, var(--color-warning) 12%, var(--bg-secondary));
}

.notice--denied {
  border-color: var(--color-danger);
}

.button-row {
  display: flex;
  flex-wrap: wrap;
  gap: 0.5rem;
}

.action-btn {
  flex: 1 1 auto;
  min-height: 44px;
  padding: 0.5rem 1rem;
  border: 1px solid var(--border-color);
  border-radius: 8px;
  background: var(--bg-secondary);
  color: var(--text-primary);
  font-size: 0.95rem;
  font-weight: 600;
  cursor: pointer;
  transition: all 0.2s;
}

.action-btn:hover:not(:disabled) {
  border-color: var(--border-hover);
}

.action-btn.primary {
  background: var(--color-primary);
  border-color: var(--color-primary);
  color: #fff;
}

.action-btn.primary:hover:not(:disabled) {
  background: var(--color-primary-hover);
  border-color: var(--color-primary-hover);
}

.action-btn.danger {
  color: var(--color-danger);
}

.action-btn.danger:hover:not(:disabled) {
  border-color: var(--color-danger);
}

.action-btn:disabled {
  opacity: 0.5;
  cursor: not-allowed;
}

.result {
  margin: 0;
  font-size: 0.85rem;
  line-height: 1.4;
}

.result--ok {
  color: var(--color-success);
}

.result--error {
  color: var(--color-danger);
}

.section-title {
  margin: 0.75rem 0 0;
  font-size: 0.95rem;
  font-weight: 600;
  color: var(--text-primary);
}

.type-group {
  display: flex;
  flex-direction: column;
}

.group-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 1rem;
  min-height: 44px;
  border-bottom: 1px solid var(--border-color);
}

.group-title {
  margin: 0;
  font-size: 0.75rem;
  font-weight: 700;
  color: var(--text-secondary);
}

/* 44px square touch target around the small switch. */
.group-toggle {
  display: flex;
  align-items: center;
  justify-content: flex-end;
  min-width: 44px;
  min-height: 44px;
  padding: 0;
  border: none;
  background: none;
  cursor: pointer;
}

.group-toggle:focus-visible {
  outline: 2px solid var(--color-primary);
  outline-offset: 2px;
}

.helper {
  margin: 0;
  font-size: 0.8rem;
  line-height: 1.4;
  color: var(--text-secondary);
}

.switch-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
}

.switch-row {
  width: 100%;
  min-height: 44px;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 1rem;
  padding: 0.625rem 0;
  border: none;
  border-bottom: 1px solid var(--border-color);
  background: none;
  color: var(--text-primary);
  text-align: left;
  font: inherit;
  cursor: pointer;
}

.switch-list li:last-child .switch-row {
  border-bottom: none;
}

.switch-row:disabled {
  opacity: 0.6;
  cursor: progress;
}

.switch-row:focus-visible,
.action-btn:focus-visible,
.field-input:focus-visible {
  outline: 2px solid var(--color-primary);
  outline-offset: 2px;
}

.switch-text {
  display: flex;
  flex-direction: column;
  gap: 0.15rem;
  min-width: 0;
}

.switch-label {
  font-size: 0.9rem;
  font-weight: 600;
}

.switch-description {
  font-size: 0.8rem;
  line-height: 1.35;
  color: var(--text-secondary);
}

.switch-track {
  position: relative;
  flex-shrink: 0;
  width: 44px;
  height: 26px;
  border-radius: 13px;
  background: var(--btn-secondary-bg);
  border: 1px solid var(--border-color);
  transition: background 0.2s, border-color 0.2s;
}

.switch-track.on {
  background: var(--color-primary);
  border-color: var(--color-primary);
}

.switch-knob {
  position: absolute;
  top: 2px;
  left: 2px;
  width: 20px;
  height: 20px;
  border-radius: 50%;
  background: #fff;
  box-shadow: 0 1px 3px var(--shadow-md);
  transition: transform 0.2s;
}

.switch-track.on .switch-knob {
  transform: translateX(18px);
}

/* Part of a group is on: the knob sits in the middle, on a tinted track. */
.switch-track.mixed {
  background: color-mix(in srgb, var(--color-primary) 45%, var(--btn-secondary-bg));
  border-color: var(--color-primary);
}

.switch-track.mixed .switch-knob {
  transform: translateX(9px);
}

.field-row {
  display: grid;
  grid-template-columns: 1fr 1fr;
  gap: 0.75rem;
}

.field-row.disabled {
  opacity: 0.5;
}

.field {
  display: flex;
  flex-direction: column;
  gap: 0.25rem;
  min-width: 0;
}

.field-label {
  font-size: 0.8rem;
  font-weight: 600;
  color: var(--text-secondary);
}

.field-input {
  width: 100%;
  min-height: 44px;
  padding: 0.5rem 0.75rem;
  border: 1px solid var(--border-color);
  border-radius: 8px;
  background: var(--bg-secondary);
  color: var(--text-primary);
  font: inherit;
  font-size: 1rem;
  box-sizing: border-box;
}

.field-input:disabled {
  cursor: not-allowed;
}

.threshold-field {
  margin-top: 0.25rem;
}

/* Greyed, but still editable: the number is the house's, whichever device is looking. */
.threshold-field.disabled .field-label,
.threshold-field.disabled .money-input {
  opacity: 0.55;
}

.money-input {
  position: relative;
}

.money-symbol {
  position: absolute;
  left: 0.75rem;
  top: 50%;
  transform: translateY(-50%);
  color: var(--text-secondary);
  pointer-events: none;
}

.money-input .field-input {
  padding-left: 1.75rem;
}
</style>
