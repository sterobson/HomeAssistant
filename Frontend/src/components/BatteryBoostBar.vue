<template>
  <section class="override-bar" aria-label="Battery boosts" data-testid="override-bar">
    <div v-if="banners.length > 0" class="override-banners">
      <div
        v-for="banner in banners"
        :key="banner.id"
        class="override-banner"
        :class="{ 'override-banner-later': banner.later }"
        role="status"
        data-testid="override-banner"
      >
        <div class="override-banner-row">
          <span class="override-dot" aria-hidden="true"></span>
          <button type="button" class="override-banner-text" :title="`Change or cancel this ${BATTERY_BOOST_WORD}`" @click="emit('open-modal', 'list')">{{ banner.text }}</button>
          <button type="button" class="override-cancel" :disabled="saving" @click="cancel(banner.id)">Cancel</button>
        </div>
        <p v-if="banner.warning" class="override-warning" data-testid="override-vpp-warning">{{ banner.warning }}</p>
      </div>
    </div>

    <div class="override-actions">
      <span class="override-label">Battery boost</span>
      <button type="button" class="override-btn" :disabled="busy" @click="request(chargeFor(new Date()))">Charge for 1 hour</button>
      <button type="button" class="override-btn" :class="{ active: holdOpen }" :disabled="busy" :aria-expanded="holdOpen" @click="toggleHold">Hold until…</button>
      <button type="button" class="override-btn" :disabled="busy" @click="request(noExportToday(new Date()))">No export today</button>
      <button type="button" class="override-btn override-more" :disabled="!settingsReady" @click="emit('open-modal', 'add')">Add boost…</button>
    </div>

    <form v-if="holdOpen" class="override-hold" @submit.prevent="submitHold">
      <label class="override-hold-field">
        <span>Hold until</span>
        <input v-model="holdTime" type="time" required aria-label="Hold until" />
      </label>
      <button type="submit" class="override-btn override-go" :disabled="busy || !holdTime">Hold</button>
      <button type="button" class="override-btn" @click="holdOpen = false">Close</button>
    </form>

    <div v-if="pending" class="override-confirm" role="alert" data-testid="override-confirm">
      <p>{{ pending.warning }}</p>
      <div class="override-confirm-buttons">
        <button type="button" class="override-btn override-go" :disabled="saving" @click="confirmPending">Go ahead</button>
        <button type="button" class="override-btn" :disabled="saving" @click="pending = null">Keep the event</button>
      </div>
    </div>

    <p v-if="note" class="override-note" role="status" data-testid="override-note">{{ note }}</p>
    <p v-if="error" class="override-error" role="alert">{{ error }}</p>
  </section>
</template>

<script setup>
import { computed, onMounted, onUnmounted, ref } from 'vue'
import { useDeviceSettings } from '../composables/useDeviceSettings.js'
import { useFormatting } from '../composables/useFormatting.js'
import {
  addOverride,
  BATTERY_BOOST_WORD,
  bannerText,
  chargeFor,
  currentOverrides,
  describeOverride,
  effectAt,
  holdUntil,
  nextWholeHour,
  noExportToday,
  upcomingText,
  validateOverride,
  vppEventsInTheWay,
  vppWarningText,
  withoutOverride
} from '../utils/batteryOverrides.js'

// The battery page's boost control (owner, 2026-12-02): one banner for any boost in force or still to come, of whatever kind, and
// the one- or two-tap actions for the action boosts, with "Add boost…" for everything else (the modal).
// Each is saved at once Each is saved at once, with the newest winning where two disagree, and the bar says which it replaced. An
// override that would replace an Axle export event asks first, before anything is saved.
const props = defineProps({
  // The Axle events as the page holds them (utils/vppEvents.js normalised), to warn before one is replaced
  vppEvents: { type: Array, default: () => [] }
})

// 'open-modal' says what to open: 'add' (the add form, the "Add boost…" button) or 'list' (the list, from a banner)
const emit = defineEmits(['open-modal'])

const { batteryBoosts, loadSettings, changeBoosts, settings, error: settingsError } = useDeviceSettings()
const { formatTimeDisplay } = useFormatting()

const now = ref(new Date())
let timer = null
const saving = ref(false)
const error = ref('')
const note = ref('')
const holdOpen = ref(false)
const holdTime = ref('')
const pending = ref(null)
let noteTimer = null

onMounted(async () => {
  timer = setInterval(() => { now.value = new Date() }, 30000)
  await loadSettings()
})

onUnmounted(() => {
  clearInterval(timer)
  clearTimeout(noteTimer)
})

// The settings have loaded from the server (not only this device's saved copy), so a save is safe
const settingsReady = computed(() => !!settings.value && !settingsError.value)
const busy = computed(() => saving.value || !settingsReady.value || !!pending.value)

const live = computed(() => currentOverrides(batteryBoosts.value, now.value))

// One banner for whatever is active, every kind: the action boosts in force first (the app's own rule for which), then the usage
// boosts under way, then what is still to come, soonest first
const banners = computed(() => {
  const effect = effectAt(live.value, now.value)
  const underwayUsage = live.value.filter(o => o.kind === 'usage' && o.start <= now.value)
  const inForce = [effect.mode, effect.noExport, ...underwayUsage].filter(Boolean)
  const ids = new Set(inForce.map(o => o.id))
  const later = live.value.filter(o => o.start > now.value && !ids.has(o.id))
  const rows = [
    ...inForce.map(o => ({ o, later: false, text: bannerText(o, formatTimeDisplay, now.value) })),
    ...later.map(o => ({ o, later: true, text: upcomingText(o, formatTimeDisplay, now.value) }))
  ]
  return rows.map(({ o, later: isLater, text }) => ({
    id: o.id,
    later: isLater,
    text,
    warning: vppWarningText(vppEventsInTheWay(o, props.vppEvents, now.value), formatTimeDisplay, now.value)
  }))
})

function toggleHold() {
  holdOpen.value = !holdOpen.value
  if (holdOpen.value && !holdTime.value) holdTime.value = nextWholeHour(new Date())
}

function showNote(text) {
  note.value = text
  clearTimeout(noteTimer)
  noteTimer = setTimeout(() => { note.value = '' }, 8000)
}

function submitHold() {
  const candidate = holdUntil(new Date(), holdTime.value)
  if (!candidate) {
    error.value = 'Choose a time to hold until.'
    return
  }
  request(candidate)
}

// Checks it, asks first if it would replace an export event, and saves
function request(candidate) {
  error.value = ''
  note.value = ''
  const problem = validateOverride(candidate, new Date())
  if (problem) {
    error.value = problem
    return
  }
  const clash = vppEventsInTheWay(candidate, props.vppEvents, new Date())
  if (clash.length > 0) {
    pending.value = { candidate, warning: vppWarningText(clash, formatTimeDisplay, new Date()) }
    return
  }
  apply(candidate)
}

function confirmPending() {
  const { candidate } = pending.value
  pending.value = null
  apply(candidate)
}

async function apply(candidate) {
  saving.value = true
  try {
    const result = await changeBoosts(list => addOverride(list, candidate, new Date(), { formatTime: formatTimeDisplay }))
    holdOpen.value = false
    // The page's own clock lags by up to half a minute: bring it up to date so what started now shows as under way, not "later"
    now.value = new Date()
    const set = describeOverride(candidate, formatTimeDisplay, now.value)
    showNote(result.notes.length > 0 ? `${set}. ${result.notes.join('. ')}.` : `${set}.`)
  } catch (err) {
    error.value = err.message || 'The battery boost was not saved.'
  } finally {
    saving.value = false
  }
}

async function cancel(id) {
  saving.value = true
  error.value = ''
  try {
    await changeBoosts(list => ({ list: withoutOverride(list, id), notes: [] }))
    now.value = new Date()
    showNote('Battery boost cancelled.')
  } catch (err) {
    error.value = err.message || 'The battery boost was not cancelled.'
  } finally {
    saving.value = false
  }
}
</script>

<style scoped>
.override-bar {
  display: flex;
  flex-direction: column;
  gap: 0.5rem;
  margin: 0.5rem 0;
}

.override-banners {
  display: flex;
  flex-direction: column;
  gap: 0.4rem;
}

.override-banner {
  padding: 0.5rem 0.75rem;
  background: var(--bg-secondary);
  border: 1px solid #16a085;
  border-radius: 8px;
}

.override-banner-later {
  border-style: dashed;
  border-color: var(--border-color);
}

.override-banner-row {
  display: flex;
  align-items: center;
  gap: 0.6rem;
}

.override-dot {
  flex: 0 0 auto;
  width: 0.6rem;
  height: 0.6rem;
  border-radius: 50%;
  background: #16a085;
}

.override-banner-later .override-dot {
  background: transparent;
  border: 2px solid #16a085;
  box-sizing: border-box;
}

.override-banner-text {
  flex: 1 1 auto;
  min-width: 0;
  font-size: 0.9rem;
  font-weight: 500;
  color: var(--text-primary);
  overflow-wrap: anywhere;
  text-align: left;
  background: none;
  border: none;
  padding: 0;
  font-family: inherit;
  cursor: pointer;
}

.override-banner-text:hover {
  text-decoration: underline;
}

.override-cancel {
  flex: 0 0 auto;
  padding: 0.3rem 0.65rem;
  border: 1px solid var(--border-color);
  border-radius: 6px;
  background: var(--bg-primary);
  color: var(--color-danger, #e74c3c);
  font-size: 0.85rem;
  cursor: pointer;
}

.override-warning {
  margin: 0.4rem 0 0 1.2rem;
  font-size: 0.82rem;
  color: var(--color-warning, #b9770e);
}

.override-actions {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 0.4rem;
}

.override-label {
  font-size: 0.8rem;
  font-weight: 600;
  color: var(--text-secondary);
  margin-right: 0.15rem;
}

.override-btn {
  padding: 0.4rem 0.75rem;
  border: 1px solid var(--border-color);
  border-radius: 999px;
  background: var(--bg-secondary);
  color: var(--text-primary);
  font-size: 0.85rem;
  cursor: pointer;
  white-space: nowrap;
}

.override-btn:hover:not(:disabled) {
  background: var(--hover-bg);
}

.override-btn.active {
  border-color: #16a085;
}

.override-btn:disabled,
.override-cancel:disabled {
  opacity: 0.6;
  cursor: not-allowed;
}

.override-go {
  background: var(--color-primary);
  border-color: var(--color-primary);
  color: white;
}

.override-hold,
.override-confirm {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 0.5rem;
  padding: 0.5rem 0.75rem;
  background: var(--bg-secondary);
  border: 1px solid var(--border-color);
  border-radius: 8px;
}

.override-confirm {
  flex-direction: column;
  align-items: stretch;
  border-color: var(--color-warning, #f39c12);
}

.override-confirm p {
  margin: 0;
  font-size: 0.9rem;
  color: var(--text-primary);
}

.override-confirm-buttons {
  display: flex;
  gap: 0.5rem;
  flex-wrap: wrap;
}

.override-hold-field {
  display: flex;
  align-items: center;
  gap: 0.5rem;
  font-size: 0.85rem;
  color: var(--text-secondary);
}

.override-hold-field input {
  padding: 0.35rem 0.5rem;
  border: 1px solid var(--border-color);
  border-radius: 6px;
  background: var(--bg-primary);
  color: var(--text-primary);
  font-size: 1rem;
}

.override-note {
  margin: 0;
  font-size: 0.85rem;
  color: var(--text-primary);
}

.override-error {
  margin: 0;
  font-size: 0.85rem;
  color: var(--color-danger, #e74c3c);
}
</style>
