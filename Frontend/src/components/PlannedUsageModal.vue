<template>
  <div class="planned-overlay" :style="{ zIndex }" @click.self="emit('close')">
    <div class="planned-modal" role="dialog" aria-modal="true" aria-label="Planned usage">
      <div class="planned-header">
        <h3>Planned usage</h3>
        <button class="close-btn" aria-label="Close" @click="emit('close')">
          <svg width="20" height="20" viewBox="0 0 20 20" fill="currentColor">
            <path d="M4.646 4.646a.5.5 0 01.708 0L10 9.293l4.646-4.647a.5.5 0 01.708.708L10.707 10l4.647 4.646a.5.5 0 01-.708.708L10 10.707l-4.646 4.647a.5.5 0 01-.708-.708L9.293 10 4.646 5.354a.5.5 0 010-.708z"/>
          </svg>
        </button>
      </div>

      <div class="planned-body">
        <p v-if="loadFailed" class="error-text" role="alert">
          The settings couldn't be loaded, so changes can't be saved yet. Close this and try again.
        </p>

        <ul v-if="current.length > 0" class="planned-list" aria-label="Planned usage">
          <li v-for="item in current" :key="item.id" class="planned-item" :class="{ editing: editingId === item.id }" data-testid="planned-item">
            <div class="planned-summary">
              <span class="planned-text">{{ plannedUsageHeadline(item) }}</span>
              <span class="planned-status">{{ plannedWindowLine(item, formatTimeDisplay, now) }}</span>
              <span v-if="plannedStatusText(item, now)" class="planned-status">{{ plannedStatusText(item, now) }}</span>
            </div>
            <div class="planned-buttons">
              <button type="button" class="small-btn" :disabled="saving" :aria-label="`Edit ${plannedUsageLabel(item)}`" @click="startEdit(item)">Edit</button>
              <button type="button" class="small-btn danger" :disabled="saving" :aria-label="`Cancel ${plannedUsageLabel(item)}`" @click="cancelEntry(item)">Cancel</button>
            </div>
          </li>
        </ul>
        <p v-else-if="!editing" class="none-yet">Nothing planned.</p>

        <form v-if="editing" class="editor" novalidate data-testid="planned-form" @submit.prevent="applyEdit">
          <h4 class="editor-title">{{ editingIsNew ? 'Add planned usage' : 'Edit planned usage' }}</h4>

          <label class="field">
            <span>Name (optional, up to {{ MAX_NAME_LENGTH }} characters)</span>
            <input v-model="draft.name" type="text" :maxlength="MAX_NAME_LENGTH" autocomplete="off" placeholder="Oven" aria-label="Name" data-testid="planned-name" />
          </label>

          <div class="segmented" role="radiogroup" aria-label="How to enter it">
            <label :class="{ on: draft.mode === 'power' }"><input v-model="draft.mode" type="radio" name="planned-mode" value="power" /> Power for a time</label>
            <label :class="{ on: draft.mode === 'energy' }"><input v-model="draft.mode" type="radio" name="planned-mode" value="energy" /> Energy over a time</label>
          </div>

          <label v-if="draft.mode === 'power'" class="field">
            <span>Power (kW)</span>
            <input v-model="draft.power" type="number" min="0.1" step="0.1" inputmode="decimal" required aria-label="Power in kW" data-testid="planned-power" />
          </label>
          <label v-else class="field">
            <span>Energy (kWh)</span>
            <input v-model="draft.energy" type="number" min="0.1" :max="MAX_BOOST_KWH" step="0.1" inputmode="decimal" required aria-label="Energy in kWh" data-testid="planned-energy" />
          </label>

          <fieldset class="field-group">
            <legend class="field-label">{{ draft.mode === 'power' ? 'For' : 'Over' }}</legend>
            <div class="field-row duration">
              <label class="inline-field"><input v-model="draft.durationHours" type="number" min="0" max="24" step="1" inputmode="numeric" aria-label="Hours" data-testid="planned-hours" /> hours</label>
              <label class="inline-field"><input v-model="draft.durationMinutes" type="number" min="0" max="59" step="5" inputmode="numeric" aria-label="Minutes" data-testid="planned-minutes" /> minutes</label>
            </div>
          </fieldset>

          <div class="field-row when">
            <label class="field">
              <span>Day</span>
              <input v-model="draft.date" type="date" :min="editingIsNew ? minDate : undefined" :max="maxDate" required aria-label="Day" data-testid="planned-date" />
            </label>
            <label class="field">
              <span>Starting at</span>
              <input v-model="draft.time" type="time" required aria-label="Starting at" data-testid="planned-time" />
            </label>
          </div>

          <p v-if="draftError" class="error-text" role="alert" data-testid="planned-error">{{ draftError }}</p>
          <p v-else-if="summaryText" class="field-note preview" data-testid="planned-summary">{{ summaryText }}</p>

          <div class="editor-actions">
            <button type="button" class="btn btn-secondary" :disabled="saving" @click="cancelEdit">Cancel</button>
            <button type="submit" class="btn btn-primary" :disabled="saving || !!draftError || loadFailed" data-testid="planned-save">
              {{ saving ? 'Saving…' : editingIsNew ? 'Add' : 'Save changes' }}
            </button>
          </div>
        </form>

        <button v-else type="button" class="add-btn" :disabled="saving || loadFailed" data-testid="planned-add" @click="startAdd">Add planned usage</button>

        <p v-if="error" class="error-text" role="alert">{{ error }}</p>

        <p class="planned-intro">
          Tell the battery plan about extra electricity you will use, such as cooking. The energy is spread evenly over the time. Every change is
          saved at once, an entry ends by itself and can be cancelled at any time, and entries can overlap anything.
          {{ plannedPlanNote(hasAutoZone) }}
        </p>
      </div>

      <div class="planned-actions">
        <button type="button" class="btn btn-secondary" @click="emit('close')">Close</button>
      </div>
    </div>
  </div>
</template>

<script setup>
import { computed, onMounted, onUnmounted, reactive, ref } from 'vue'
import { useDeviceSettings } from '../composables/useDeviceSettings.js'
import { useFormatting } from '../composables/useFormatting.js'
import { MAX_BOOST_KWH, MAX_NAME_LENGTH, boostDateRange, currentBoosts, newBoostId, withoutBoost } from '../utils/usageBoosts.js'
import {
  defaultPlannedForm,
  formToPlanned,
  plannedPlanNote,
  plannedStatusText,
  plannedSummaryText,
  plannedToForm,
  plannedUsageHeadline,
  plannedUsageLabel,
  plannedWindowLine,
  validatePlannedForm,
  withPlannedUsage
} from '../utils/plannedUsage.js'

// The Planned usage dialog (owner, 2026-12-14: "the usage entries are not boosts, they are planned usage"), opened by the Planned
// usage button beside the Boost button. It lists what is planned (edit, cancel) and adds or edits one: an optional name, "Power for
// a time" or "Energy over a time", and when it starts. Each add, edit or cancel is saved at once, because the app re-plans at that
// moment. What is saved is the whole list, the battery boosts included: this dialog is handed all of it and hands all of it back
// (changeBoosts), changing only its own entry. The rules are in utils/plannedUsage.js.
const props = defineProps({
  // Opened from the battery page, so the base modal level; raise it by 100 when opened from another modal.
  zIndex: { type: Number, default: 1000 },
  // Whether any Auto zone exists: only those plan around planned usage, so the summary says what happens without one
  hasAutoZone: { type: Boolean, default: false }
})

const emit = defineEmits(['close'])

const { usageBoosts, loadSettings, changeBoosts, error: settingsError } = useDeviceSettings()
const { formatTimeDisplay } = useFormatting()

const saving = ref(false)
const error = ref('')
const loadFailed = ref(false)

const now = ref(new Date())
let timer = null

const draft = reactive(defaultPlannedForm(new Date()))
const editing = ref(false)
const editingId = ref('')
const editingIsNew = ref(false)

const current = computed(() => currentBoosts(usageBoosts.value, now.value))

onMounted(async () => {
  timer = setInterval(() => { now.value = new Date() }, 30000)
  await loadSettings()
  // A failed load leaves nothing, or only an old saved copy: saving then could replace what the server holds.
  loadFailed.value = !!settingsError.value
  // Opened to plan something: with nothing planned yet, go straight to the form
  if (!loadFailed.value && current.value.length === 0) startAdd()
})

onUnmounted(() => clearInterval(timer))

const minDate = computed(() => boostDateRange(now.value).min)
const maxDate = computed(() => boostDateRange(now.value).max)

const startAdd = () => {
  error.value = ''
  Object.assign(draft, defaultPlannedForm(new Date()))
  editingId.value = ''
  editingIsNew.value = true
  editing.value = true
}

const startEdit = (item) => {
  error.value = ''
  Object.assign(draft, plannedToForm(item))
  editingId.value = item.id
  editingIsNew.value = false
  editing.value = true
}

const cancelEdit = () => {
  editing.value = false
  editingId.value = ''
}

// The name is cut off at the limit as it is typed (the box takes no more); a longer one that gets in anyway is refused with a message
const draftError = computed(() => validatePlannedForm(draft, { isNew: editingIsNew.value, now: now.value }))
const summaryText = computed(() => plannedSummaryText(draft, { hasAutoZone: props.hasAutoZone, formatTime: formatTimeDisplay, now: now.value }))

async function persist(change) {
  saving.value = true
  error.value = ''
  try {
    const result = await changeBoosts(change)
    now.value = new Date()
    return result
  } catch (err) {
    error.value = err.message || 'The planned usage was not saved.'
    return null
  } finally {
    saving.value = false
  }
}

async function applyEdit() {
  if (draftError.value) return
  const planned = { ...formToPlanned(draft), id: draft.id || newBoostId() }
  const result = await persist(list => withPlannedUsage(list, planned, new Date()))
  if (result) cancelEdit()
}

async function cancelEntry(item) {
  const result = await persist(list => ({ list: withoutBoost(list, item.id), notes: [] }))
  if (result && editingId.value === item.id) cancelEdit()
}
</script>

<style scoped>
.planned-overlay {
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

.planned-modal {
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

.planned-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 1rem;
  padding: 1.25rem 1.5rem;
  border-bottom: 1px solid var(--border-color);
}

.planned-header h3 {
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

.planned-body {
  padding: 1rem 1.5rem;
  overflow-y: auto;
  flex: 1 1 auto;
}

.planned-intro {
  margin: 1rem 0 0;
  font-size: 0.85rem;
  color: var(--text-secondary);
}

.none-yet {
  margin: 0 0 0.75rem;
  color: var(--text-primary);
  font-weight: 500;
}

.planned-list {
  list-style: none;
  margin: 0 0 0.75rem;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 0.5rem;
}

.planned-item {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 0.75rem;
  padding: 0.6rem 0.75rem;
  background: var(--bg-primary);
  border: 1px solid var(--border-color);
  border-radius: 8px;
}

.planned-item.editing {
  border-color: var(--color-primary);
}

.planned-summary {
  display: flex;
  flex-direction: column;
  gap: 0.15rem;
  min-width: 0;
}

.planned-text {
  color: var(--text-primary);
  font-weight: 500;
  overflow-wrap: anywhere;
}

.planned-status {
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.planned-buttons {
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
  gap: 0.35rem;
  margin: 0.75rem 0 0;
  padding: 0;
  border: none;
  min-width: 0;
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.field-label {
  padding: 0;
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.segmented {
  display: flex;
  gap: 0.4rem;
  margin-top: 0.75rem;
}

.segmented label {
  flex: 1 1 0;
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 0.35rem;
  padding: 0.45rem 0.5rem;
  border: 1px solid var(--border-color);
  border-radius: 6px;
  background: var(--bg-secondary);
  color: var(--text-primary);
  font-size: 0.85rem;
  cursor: pointer;
  text-align: center;
}

.segmented label.on {
  border-color: #e84393;
}

.segmented input {
  margin: 0;
}

.field-row {
  display: flex;
  gap: 0.5rem;
}

.field-row input {
  flex: 1 1 0;
}

.field-row.when .field {
  flex: 1 1 0;
}

.inline-field {
  flex: 1 1 0;
  display: flex;
  align-items: center;
  gap: 0.4rem;
  color: var(--text-primary);
  font-size: 0.9rem;
}

.field input,
.inline-field input {
  padding: 0.5rem;
  border: 1px solid var(--border-color);
  border-radius: 6px;
  background: var(--bg-secondary);
  color: var(--text-primary);
  font-size: 1rem;
  min-width: 0;
}

.inline-field input {
  width: 100%;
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

.planned-actions {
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
  .planned-modal {
    border-radius: 0;
    max-height: calc(100vh - var(--safe-top) - var(--safe-bottom));
    height: 100%;
    max-width: none;
  }

  .planned-body {
    padding: 1rem;
  }

  .planned-item {
    flex-direction: column;
    align-items: stretch;
  }

  .planned-buttons .small-btn {
    flex: 1;
  }
}
</style>
