<template>
  <div class="car-overlay" :style="{ zIndex }" @click.self="emit('cancel')">
    <div class="car-modal" role="dialog" aria-modal="true" aria-label="Expected car charging">
      <div class="car-header">
        <h3>Expected car charging</h3>
        <button class="close-btn" aria-label="Close" :disabled="saving" @click="emit('cancel')">
          <svg width="20" height="20" viewBox="0 0 20 20" fill="currentColor">
            <path d="M4.646 4.646a.5.5 0 01.708 0L10 9.293l4.646-4.647a.5.5 0 01.708.708L10.707 10l4.647 4.646a.5.5 0 01-.708.708L10 10.707l-4.646 4.647a.5.5 0 01-.708-.708L9.293 10 4.646 5.354a.5.5 0 010-.708z"/>
          </svg>
        </button>
      </div>

      <div class="car-body">
        <p class="car-intro">
          Tell the 7-day prediction when the car normally charges, so the days it predicts include it.
          Only the prediction uses this; it doesn't change what the battery does. A charge Octopus has planned,
          or one that is running now, is used as it comes and never counted twice. The prediction is made again
          every 15 minutes, so a change shows within about that time.
        </p>

        <p v-if="loadFailed" class="error-text" role="alert">
          The settings couldn't be loaded, so changes can't be saved yet. Close this and try again.
        </p>

        <ul v-if="windows.length > 0" class="window-list" aria-label="Expected charging windows">
          <li v-for="(w, index) in windows" :key="w.id" class="window-item" :class="{ editing: editingId === w.id }">
            <div class="window-summary">
              <span class="window-text">{{ summarise(w) }}</span>
              <span class="window-energy">About {{ carWindowKwh(w) }} kWh each time</span>
            </div>
            <div class="window-buttons">
              <button type="button" class="small-btn" :disabled="saving" @click="startEdit(index)">Edit</button>
              <button type="button" class="small-btn danger" :disabled="saving" @click="removeWindow(index)">Delete</button>
            </div>
          </li>
        </ul>
        <p v-else-if="!editing" class="none-yet">
          No charging set, so the prediction leaves the car out.
        </p>

        <form v-if="editing" class="editor" @submit.prevent="applyEdit">
          <h4 class="editor-title">{{ editingIsNew ? 'Add charging' : 'Edit charging' }}</h4>

          <div class="days-selector" role="group" aria-label="Days it starts on">
            <button
              v-for="day in DAYS"
              :key="day.value"
              type="button"
              class="day-btn"
              :class="{ active: (draft.days & day.value) !== 0 }"
              :aria-pressed="(draft.days & day.value) !== 0"
              :title="day.full"
              @click="toggleDay(day.value)"
            >
              {{ day.short }}
            </button>
          </div>

          <div class="field-row">
            <label class="field">
              <span>Starts</span>
              <input v-model="draft.start" type="time" required />
            </label>
            <label class="field">
              <span>Ends</span>
              <input v-model="draft.end" type="time" required />
            </label>
          </div>
          <p v-if="carWindowWraps(draft)" class="field-note">Ends the next day.</p>

          <div class="field-row">
            <label class="field">
              <span>Charge rate (kW)</span>
              <input
                v-model="draft.kw"
                type="number"
                min="0.1"
                :max="MAX_CAR_KW"
                step="0.1"
                inputmode="decimal"
                :placeholder="`${DEFAULT_CAR_KW} (typical)`"
              />
            </label>
            <label class="field">
              <span>Most energy each time (kWh)</span>
              <input v-model="draft.kwh" type="number" min="1" :max="MAX_CAR_KWH" step="1" inputmode="decimal" placeholder="No limit" />
            </label>
          </div>
          <p class="field-note">
            Leave the rate empty for a typical home charger ({{ DEFAULT_CAR_KW }} kW). Give an energy if the car stops
            sooner, when it is full, and charging stops once that much has gone in.
          </p>

          <p v-if="draftError" class="error-text" role="alert">{{ draftError }}</p>
          <p v-else class="field-note preview">This adds about {{ carWindowKwh(draft) }} kWh each time.</p>

          <div class="editor-actions">
            <button type="button" class="btn btn-secondary" @click="cancelEdit">Cancel</button>
            <button type="submit" class="btn btn-primary">{{ editingIsNew ? 'Add' : 'Apply' }}</button>
          </div>
        </form>

        <button v-else type="button" class="add-btn" :disabled="saving" @click="startAdd">Add charging</button>

        <p v-if="windows.length > 0" class="weekly">
          About {{ weeklyCarKwh(windows) }} kWh a week in all.
        </p>

        <p v-if="error" class="error-text" role="alert">{{ error }}</p>
      </div>

      <div class="car-actions">
        <button type="button" class="btn btn-secondary" :disabled="saving" @click="emit('cancel')">Cancel</button>
        <button type="button" class="btn btn-primary" :disabled="saving || loadFailed || editing" @click="handleSave">
          {{ saving ? 'Saving…' : 'Save' }}
        </button>
      </div>
    </div>
  </div>
</template>

<script setup>
import { computed, onMounted, reactive, ref } from 'vue'
import { useDeviceSettings } from '../composables/useDeviceSettings.js'
import { useFormatting } from '../composables/useFormatting.js'
import { DAYS } from '../utils/deviceRules.js'
import {
  carWindowKwh,
  carWindowWraps,
  DEFAULT_CAR_KW,
  MAX_CAR_KW,
  MAX_CAR_KWH,
  newCarWindow,
  normaliseCarWindows,
  summariseCarWindow,
  validateCarWindow,
  weeklyCarKwh
} from '../utils/expectedCarCharging.js'

// The "Expected car charging" editor (owner, 2026-12-02): a list of recurring windows saved in the device settings
// (`carCharger.expectedCharging`) for the 7-day prediction. Edits go to a working copy and are saved together.
defineProps({
  // Opened from the battery page, so the base modal level; raise it by 100 when opened from another modal.
  zIndex: { type: Number, default: 1000 }
})

const emit = defineEmits(['save', 'cancel'])

const { expectedCarCharging, loadSettings, saveExpectedCarCharging, error: settingsError } = useDeviceSettings()
const { formatTimeDisplay } = useFormatting()

const windows = ref([])
const saving = ref(false)
const error = ref('')
const loadFailed = ref(false)

// The window being added or edited, as strings the inputs can hold; null when none is.
const draft = reactive({ id: '', days: 127, start: '23:30', end: '05:30', kw: '', kwh: '' })
const editing = ref(false)
const editingId = ref('')
const editingIsNew = ref(false)

onMounted(async () => {
  await loadSettings()
  // A failed load leaves nothing, or only an old saved copy: saving then could replace what the server holds.
  loadFailed.value = !!settingsError.value
  windows.value = normaliseCarWindows(expectedCarCharging.value)
})

const summarise = (w) => summariseCarWindow(w, formatTimeDisplay)

const draftWindow = computed(() => ({
  id: draft.id,
  days: draft.days,
  start: draft.start,
  end: draft.end,
  kw: draft.kw === '' || draft.kw == null ? null : Number(draft.kw),
  kwh: draft.kwh === '' || draft.kwh == null ? null : Number(draft.kwh)
}))
// Shown only for what can be wrong while typing; the same check stops Add and Apply.
const draftError = computed(() => validateCarWindow(draftWindow.value))

// The draft's numbers as inputs show them: carWindowKwh reads the cleaned window, and the draft holds the typed ones.
const loadDraft = (w) => {
  draft.id = w.id
  draft.days = w.days
  draft.start = w.start
  draft.end = w.end
  draft.kw = w.kw ?? ''
  draft.kwh = w.kwh ?? ''
}

const startAdd = () => {
  loadDraft(newCarWindow())
  editingId.value = draft.id
  editingIsNew.value = true
  editing.value = true
}

const startEdit = (index) => {
  const w = windows.value[index]
  loadDraft(w)
  editingId.value = w.id
  editingIsNew.value = false
  editing.value = true
}

const cancelEdit = () => {
  editing.value = false
  editingId.value = ''
}

const toggleDay = (value) => {
  draft.days = (draft.days & value) !== 0 ? draft.days & ~value : draft.days | value
}

const applyEdit = () => {
  if (draftError.value) return
  const cleaned = normaliseCarWindows([draftWindow.value])
  if (cleaned.length === 0) return
  const rest = windows.value.filter(w => w.id !== draft.id)
  windows.value = normaliseCarWindows([...rest, cleaned[0]])
  cancelEdit()
}

const removeWindow = (index) => {
  windows.value = windows.value.filter((_, i) => i !== index)
  if (editing.value && !windows.value.some(w => w.id === editingId.value) && !editingIsNew.value) cancelEdit()
}

async function handleSave() {
  saving.value = true
  error.value = ''
  try {
    await saveExpectedCarCharging(windows.value)
    emit('save')
  } catch (err) {
    error.value = err.message || 'Failed to save expected car charging'
  } finally {
    saving.value = false
  }
}
</script>

<style scoped>
.car-overlay {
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

.car-modal {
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

.car-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 1rem;
  padding: 1.25rem 1.5rem;
  border-bottom: 1px solid var(--border-color);
}

.car-header h3 {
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

.car-body {
  padding: 1rem 1.5rem;
  overflow-y: auto;
  flex: 1 1 auto;
}

.car-intro {
  margin: 0 0 1rem;
  font-size: 0.85rem;
  color: var(--text-secondary);
}

.none-yet {
  margin: 0 0 0.75rem;
  color: var(--text-primary);
  font-weight: 500;
}

.window-list {
  list-style: none;
  margin: 0 0 0.75rem;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 0.5rem;
}

.window-item {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 0.75rem;
  padding: 0.6rem 0.75rem;
  background: var(--bg-primary);
  border: 1px solid var(--border-color);
  border-radius: 8px;
}

.window-item.editing {
  border-color: var(--color-primary);
}

.window-summary {
  display: flex;
  flex-direction: column;
  gap: 0.15rem;
  min-width: 0;
}

.window-text {
  color: var(--text-primary);
  font-weight: 500;
  overflow-wrap: anywhere;
}

.window-energy {
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.window-buttons {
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

.days-selector {
  display: flex;
  gap: 0.35rem;
}

.day-btn {
  flex: 1;
  min-width: 0;
  padding: 0.5rem 0;
  border: 2px solid var(--border-color);
  background: var(--bg-secondary);
  color: var(--text-primary);
  border-radius: 6px;
  cursor: pointer;
  font-weight: 600;
  transition: all 0.2s;
}

.day-btn:hover {
  border-color: var(--color-primary);
  background-color: var(--hover-bg);
}

.day-btn.active {
  background-color: var(--color-primary);
  border-color: var(--color-primary);
  color: white;
}

.field-row {
  display: flex;
  flex-wrap: wrap;
  gap: 0.75rem;
  margin-top: 0.75rem;
}

.field {
  display: flex;
  flex-direction: column;
  gap: 0.25rem;
  flex: 1 1 8rem;
  min-width: 0;
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.field input {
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

.weekly {
  margin: 0.75rem 0 0;
  font-size: 0.85rem;
  color: var(--text-secondary);
}

.car-actions {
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

.btn:disabled,
.close-btn:disabled {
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
  .car-modal {
    border-radius: 0;
    max-height: calc(100vh - var(--safe-top) - var(--safe-bottom));
    height: 100%;
    max-width: none;
  }

  .car-body {
    padding: 1rem;
  }

  .window-item {
    flex-direction: column;
    align-items: stretch;
  }

  .window-buttons .small-btn {
    flex: 1;
  }
}
</style>
