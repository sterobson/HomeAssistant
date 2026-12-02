<template>
  <div class="boost-overlay" :style="{ zIndex }" @click.self="emit('close')">
    <div class="boost-modal" role="dialog" aria-modal="true" :aria-label="`Usage ${BOOST_WORD_PLURAL}`">
      <div class="boost-header">
        <h3>Usage {{ BOOST_WORD_PLURAL }}</h3>
        <button class="close-btn" aria-label="Close" @click="emit('close')">
          <svg width="20" height="20" viewBox="0 0 20 20" fill="currentColor">
            <path d="M4.646 4.646a.5.5 0 01.708 0L10 9.293l4.646-4.647a.5.5 0 01.708.708L10.707 10l4.647 4.646a.5.5 0 01-.708.708L10 10.707l-4.646 4.647a.5.5 0 01-.708-.708L9.293 10 4.646 5.354a.5.5 0 010-.708z"/>
          </svg>
        </button>
      </div>

      <div class="boost-body">
        <p class="boost-intro">
          Tell the battery about extra electricity you'll use, such as cooking. It is spread evenly over the time you give, on top of the
          usual use, and ends by itself. The prediction is made again as soon as you save.
        </p>

        <p class="auto-note" :class="{ 'auto-note-warning': !hasAutoZone }" data-testid="auto-note">
          <template v-if="hasAutoZone">Auto zones plan around {{ BOOST_WORD_PLURAL }}: the battery keeps or buys charge for them.</template>
          <template v-else>Only Auto zones plan around {{ BOOST_WORD_PLURAL }}; the prediction still includes it.</template>
        </p>

        <p v-if="loadFailed" class="error-text" role="alert">
          The settings couldn't be loaded, so changes can't be saved yet. Close this and try again.
        </p>

        <ul v-if="current.length > 0" class="boost-list" :aria-label="`Current usage ${BOOST_WORD_PLURAL}`">
          <li v-for="boost in current" :key="boost.id" class="boost-item" :class="{ editing: editingId === boost.id }">
            <div class="boost-summary">
              <span class="boost-text">{{ boostEnergyText(boost) }}, {{ lowerFirst(whenText(boost)) }}</span>
              <span class="boost-status">{{ statusText(boost) }}</span>
            </div>
            <div class="boost-buttons">
              <button type="button" class="small-btn" :disabled="saving" @click="startEdit(boost)">Edit</button>
              <button type="button" class="small-btn danger" :disabled="saving" @click="cancelBoost(boost)">Cancel {{ BOOST_WORD }}</button>
            </div>
          </li>
        </ul>
        <p v-else-if="!editing" class="none-yet">No usage {{ BOOST_WORD_PLURAL }} set.</p>

        <form v-if="editing" class="editor" @submit.prevent="applyEdit">
          <h4 class="editor-title">{{ editingIsNew ? `Add usage ${BOOST_WORD}` : `Edit usage ${BOOST_WORD}` }}</h4>

          <label class="field">
            <span>Energy to use (kWh)</span>
            <input v-model="draft.kwh" type="number" min="0.1" :max="MAX_BOOST_KWH" step="0.1" inputmode="decimal" required />
          </label>

          <div class="field-group">
            <span class="field-label">Starts</span>
            <div class="field-row">
              <input v-model="draft.startDate" type="date" :min="minDate" :max="maxDate" required aria-label="Start date" />
              <input v-model="draft.startTime" type="time" required aria-label="Start time" />
            </div>
          </div>

          <div class="field-group">
            <span class="field-label">Ends</span>
            <div class="field-row">
              <input v-model="draft.endDate" type="date" :min="minDate" :max="maxDate" required aria-label="End date" />
              <input v-model="draft.endTime" type="time" required aria-label="End time" />
            </div>
          </div>

          <p v-if="draftError" class="error-text" role="alert">{{ draftError }}</p>
          <p v-else class="field-note preview">{{ previewText }}</p>

          <div class="editor-actions">
            <button type="button" class="btn btn-secondary" :disabled="saving" @click="cancelEdit">Cancel</button>
            <button type="submit" class="btn btn-primary" :disabled="saving || !!draftError || loadFailed">
              {{ saving ? 'Saving…' : editingIsNew ? `Add ${BOOST_WORD}` : 'Save changes' }}
            </button>
          </div>
        </form>

        <button v-else type="button" class="add-btn" :disabled="saving || loadFailed" @click="startAdd">Add usage {{ BOOST_WORD }}</button>

        <p v-if="error" class="error-text" role="alert">{{ error }}</p>
      </div>

      <div class="boost-actions">
        <button type="button" class="btn btn-secondary" @click="emit('close')">Close</button>
      </div>
    </div>
  </div>
</template>

<script setup>
import { computed, onMounted, onUnmounted, reactive, ref, watch } from 'vue'
import { useDeviceSettings } from '../composables/useDeviceSettings.js'
import { useFormatting } from '../composables/useFormatting.js'
import { lastProjectionDay } from '../utils/projection.js'
import { BOOST_WORD, BOOST_WORD_PLURAL } from '../utils/boostWord.js'
import {
  boostEnergyText,
  boostStatus,
  boostToForm,
  currentBoosts,
  defaultBoostForm,
  describeBoostWindow,
  formToBoost,
  instantToWallFields,
  MAX_BOOST_KWH,
  newBoostId,
  remainingKwh,
  validateBoost
} from '../utils/usageBoosts.js'
import { wallClock } from '../utils/vppEvents.js'

// The "Usage boosts" editor (owner, 2026-12-02): extra energy the house will use at a known time, which the Auto plan
// and the 7-day prediction take into account. One-offs: each ends by itself. Unlike the car's windows, each add, edit
// or cancel is saved at once, so the planner hears of it straight away.
defineProps({
  // Opened from the battery page, so the base modal level; raise it by 100 when opened from another modal.
  zIndex: { type: Number, default: 1000 },
  // Whether any Auto zone exists: only those plan around a boost, so the modal says what happens without one
  hasAutoZone: { type: Boolean, default: false }
})

const emit = defineEmits(['close'])

const { usageBoosts, loadSettings, saveUsageBoosts, error: settingsError } = useDeviceSettings()
const { formatTimeDisplay } = useFormatting()

const saving = ref(false)
const error = ref('')
const loadFailed = ref(false)

// What time it is, kept fresh so "under way" and "ended" are right while this stays open
const now = ref(new Date())
let timer = null

const draft = reactive({ id: '', kwh: '', startDate: '', startTime: '', endDate: '', endTime: '' })
const editing = ref(false)
const editingId = ref('')
const editingIsNew = ref(false)

onMounted(async () => {
  timer = setInterval(() => { now.value = new Date() }, 30000)
  await loadSettings()
  // A failed load leaves nothing, or only an old saved copy: saving then could replace what the server holds.
  loadFailed.value = !!settingsError.value
})

onUnmounted(() => clearInterval(timer))

const current = computed(() => currentBoosts(usageBoosts.value, now.value))

const whenText = (boost) => describeBoostWindow(boost, formatTimeDisplay, now.value)
const lowerFirst = (text) => (/^(Today|Tomorrow)/.test(text) ? text.charAt(0).toLowerCase() + text.slice(1) : text)

const statusText = (boost) => {
  const left = remainingKwh(boost, now.value)
  return boostStatus(boost, now.value) === 'underway'
    ? `Under way: ${Math.round(left * 10) / 10} kWh still to use`
    : 'Not started yet'
}

// The dates the pickers offer: today to the last day the prediction covers
const minDate = computed(() => wallClock(now.value).date)
const maxDate = computed(() => lastProjectionDay(now.value))

const draftBoost = computed(() => formToBoost(draft))
// Shown only for what can be wrong while typing; the same check stops the save button.
const draftError = computed(() => validateBoost(draftBoost.value, now.value))

const previewText = computed(() => {
  const { kwh, start, end } = draftBoost.value
  const hours = (end - start) / 3600000
  if (!(kwh > 0) || !(hours > 0)) return ''
  const perHour = Math.round((kwh / hours) * 100) / 100
  return `About ${perHour} kWh an hour on top of the usual use.`
})

// The start the form last had, so that moving it moves the end by the same amount. Set whenever a form is loaded, so loading
// a different boost (which also changes the start fields) never counts as the person moving the start.
let lastStart = null

const loadDraft = (form) => {
  lastStart = formToBoost(form).start
  draft.id = form.id
  draft.kwh = form.kwh
  draft.startDate = form.startDate
  draft.startTime = form.startTime
  draft.endDate = form.endDate
  draft.endTime = form.endTime
}

const startAdd = () => {
  error.value = ''
  loadDraft(defaultBoostForm(new Date()))
  draft.id = newBoostId()
  editingId.value = draft.id
  editingIsNew.value = true
  editing.value = true
}

const startEdit = (boost) => {
  error.value = ''
  loadDraft(boostToForm(boost))
  editingId.value = boost.id
  editingIsNew.value = false
  editing.value = true
}

const cancelEdit = () => {
  editing.value = false
  editingId.value = ''
}

// Moving the start moves the end with it, so the length stays what was chosen
watch(() => [draft.startDate, draft.startTime], () => {
  if (!editing.value) return
  const is = formToBoost(draft).start
  // Half-typed (no valid start yet): leave the end alone and keep the last good start to measure from
  if (!is) return
  const was = lastStart
  lastStart = is
  const end = formToBoost(draft).end
  if (!was || !end || is.getTime() === was.getTime()) return
  const moved = instantToWallFields(new Date(end.getTime() + (is.getTime() - was.getTime())))
  draft.endDate = moved.date
  draft.endTime = moved.time
})

async function persist(boosts) {
  saving.value = true
  error.value = ''
  try {
    await saveUsageBoosts(boosts)
    return true
  } catch (err) {
    error.value = err.message || `Failed to save the usage ${BOOST_WORD}`
    return false
  } finally {
    saving.value = false
  }
}

async function applyEdit() {
  if (draftError.value) return
  const { kwh, start, end } = draftBoost.value
  const others = usageBoosts.value.filter(b => b.id !== draft.id)
  if (await persist([...others, { id: draft.id, kwh, start, end }])) cancelEdit()
}

async function cancelBoost(boost) {
  if (await persist(usageBoosts.value.filter(b => b.id !== boost.id)) && editingId.value === boost.id) cancelEdit()
}
</script>

<style scoped>
.boost-overlay {
  position: fixed;
  inset: 0;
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

.boost-modal {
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

.boost-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 1rem;
  padding: 1.25rem 1.5rem;
  border-bottom: 1px solid var(--border-color);
}

.boost-header h3 {
  font-size: 1.25rem;
  font-weight: 600;
  color: var(--text-primary);
  margin: 0;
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

.boost-body {
  padding: 1rem 1.5rem;
  overflow-y: auto;
  flex: 1 1 auto;
}

.boost-intro {
  margin: 0 0 0.75rem;
  font-size: 0.85rem;
  color: var(--text-secondary);
}

.auto-note {
  margin: 0 0 1rem;
  padding: 0.5rem 0.75rem;
  font-size: 0.85rem;
  color: var(--text-primary);
  background: var(--bg-primary);
  border: 1px solid var(--border-color);
  border-radius: 8px;
}

.auto-note-warning {
  border-color: var(--color-warning, #f39c12);
}

.none-yet {
  margin: 0 0 0.75rem;
  color: var(--text-primary);
  font-weight: 500;
}

.boost-list {
  list-style: none;
  margin: 0 0 0.75rem;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 0.5rem;
}

.boost-item {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 0.75rem;
  padding: 0.6rem 0.75rem;
  background: var(--bg-primary);
  border: 1px solid var(--border-color);
  border-radius: 8px;
}

.boost-item.editing {
  border-color: var(--color-primary);
}

.boost-summary {
  display: flex;
  flex-direction: column;
  gap: 0.15rem;
  min-width: 0;
}

.boost-text {
  color: var(--text-primary);
  font-weight: 500;
  overflow-wrap: anywhere;
}

.boost-status {
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.boost-buttons {
  display: flex;
  gap: 0.4rem;
  flex: 0 0 auto;
}

.small-btn,
.add-btn {
  padding: 0.4rem 0.7rem;
  border: 1px solid var(--border-color);
  border-radius: 6px;
  background: var(--bg-secondary);
  color: var(--text-primary);
  font-size: 0.85rem;
  cursor: pointer;
}

.add-btn {
  padding: 0.5rem 0.75rem;
  font-size: 0.9rem;
}

.small-btn:hover,
.add-btn:hover {
  background-color: var(--hover-bg);
}

.small-btn.danger {
  color: var(--color-danger, #e74c3c);
}

.small-btn:disabled,
.add-btn:disabled {
  opacity: 0.6;
  cursor: not-allowed;
}

.editor {
  padding: 0.75rem;
  margin-bottom: 0.5rem;
  background: var(--bg-primary);
  border: 1px solid var(--color-primary);
  border-radius: 8px;
}

.editor-title {
  margin: 0 0 0.6rem;
  font-size: 1rem;
  font-weight: 600;
  color: var(--text-primary);
}

.field,
.field-group {
  display: flex;
  flex-direction: column;
  gap: 0.25rem;
  margin-top: 0.75rem;
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.field-label {
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.field-row {
  display: flex;
  gap: 0.5rem;
}

.field-row input {
  flex: 1 1 0;
}

.field input,
.field-row input {
  padding: 0.5rem;
  border: 1px solid var(--border-color);
  border-radius: 6px;
  background: var(--bg-secondary);
  color: var(--text-primary);
  font-size: 1rem;
  min-width: 0;
}

.field-note {
  margin: 0.5rem 0 0;
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.field-note.preview {
  color: var(--text-primary);
}

.error-text {
  margin: 0.5rem 0 0;
  font-size: 0.85rem;
  color: var(--color-danger, #e74c3c);
}

.editor-actions {
  display: flex;
  gap: 0.75rem;
  margin-top: 0.75rem;
}

.boost-actions {
  display: flex;
  gap: 0.75rem;
  padding: 1rem 1.5rem 1.25rem;
  border-top: 1px solid var(--border-color);
}

.btn {
  flex: 1;
  padding: 0.75rem;
  border: none;
  border-radius: 8px;
  font-size: 0.95rem;
  font-weight: 600;
  cursor: pointer;
}

.btn:disabled {
  opacity: 0.6;
  cursor: not-allowed;
}

.btn-secondary {
  background-color: var(--btn-secondary-bg);
  color: var(--text-primary);
}

.btn-primary {
  background-color: var(--color-primary);
  color: white;
}

@media (max-width: 600px) {
  .boost-modal {
    border-radius: 0;
    max-height: calc(100vh - var(--safe-top) - var(--safe-bottom));
    height: 100%;
    max-width: none;
  }

  .boost-body {
    padding: 1rem;
  }

  .boost-item {
    flex-direction: column;
    align-items: stretch;
  }

  .boost-buttons .small-btn {
    flex: 1;
  }
}
</style>
