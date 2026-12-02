<template>
  <div class="override-overlay" :style="{ zIndex }" @click.self="emit('close')">
    <div class="override-modal" role="dialog" aria-modal="true" aria-label="Battery boosts">
      <div class="override-header">
        <h3>Battery boosts</h3>
        <button class="close-btn" aria-label="Close" @click="emit('close')">
          <svg width="20" height="20" viewBox="0 0 20 20" fill="currentColor">
            <path d="M4.646 4.646a.5.5 0 01.708 0L10 9.293l4.646-4.647a.5.5 0 01.708.708L10.707 10l4.647 4.646a.5.5 0 01-.708.708L10 10.707l-4.646 4.647a.5.5 0 01-.708-.708L9.293 10 4.646 5.354a.5.5 0 010-.708z"/>
          </svg>
        </button>
      </div>

      <div class="override-body">
        <p v-if="draft.kind === 'usage' && editing" class="auto-note" :class="{ 'auto-note-warning': !hasAutoZone }" data-testid="auto-note">
          <template v-if="hasAutoZone">Auto zones plan around usage boosts: the battery keeps or buys charge for them.</template>
          <template v-else>Only Auto zones plan around usage boosts; the prediction still includes it.</template>
        </p>

        <p v-if="loadFailed" class="error-text" role="alert">
          The settings couldn't be loaded, so changes can't be saved yet. Close this and try again.
        </p>

        <section v-if="!editing" class="quick" aria-label="Quick boosts" data-testid="quick-actions">
          <span class="quick-label">Quick boost</span>
          <div class="quick-buttons">
            <button type="button" class="quick-btn" :disabled="quickBusy" @click="request(chargeFor(new Date()))">Charge for 1 hour</button>
            <button type="button" class="quick-btn" :class="{ active: holdOpen }" :disabled="quickBusy" :aria-expanded="holdOpen" @click="toggleHold">Hold until…</button>
            <button type="button" class="quick-btn" :disabled="quickBusy" @click="request(noExportToday(new Date()))">No export today</button>
          </div>
          <form v-if="holdOpen" class="quick-hold" @submit.prevent="submitHold">
            <label class="quick-hold-field">
              <span>Hold until</span>
              <input v-model="holdTime" type="time" required aria-label="Hold until" />
            </label>
            <button type="submit" class="quick-btn quick-go" :disabled="quickBusy || !holdTime">Hold</button>
            <button type="button" class="quick-btn" @click="holdOpen = false">Close</button>
          </form>
        </section>

        <div v-if="pending" class="quick-confirm" role="alert" data-testid="override-confirm">
          <p>{{ pending.warning }}</p>
          <div class="quick-confirm-buttons">
            <button type="button" class="quick-btn quick-go" :disabled="saving" @click="confirmPending">Go ahead</button>
            <button type="button" class="quick-btn" :disabled="saving" @click="pending = null">Keep the event</button>
          </div>
        </div>

        <ul v-if="current.length > 0" class="override-list" aria-label="Current battery boosts">
          <li v-for="item in current" :key="item.id" class="override-item" :class="{ editing: editingId === item.id }">
            <div class="override-summary">
              <span class="override-text">{{ describeOverride(item, formatTimeDisplay, now) }}</span>
              <span class="override-status">{{ overrideStatusText(item, formatTimeDisplay, now) }}</span>
              <span v-if="warningFor(item)" class="override-warning" data-testid="override-vpp-warning">{{ warningFor(item) }}</span>
            </div>
            <div class="override-buttons">
              <button type="button" class="small-btn" :disabled="saving" @click="startEdit(item)">Edit</button>
              <button type="button" class="small-btn danger" :disabled="saving" @click="cancelOverride(item)">Cancel boost</button>
            </div>
          </li>
        </ul>
        <p v-else-if="!editing" class="none-yet">No battery boosts set.</p>

        <form v-if="editing" class="editor" novalidate @submit.prevent="applyEdit">
          <h4 class="editor-title">{{ editingIsNew ? 'Add boost' : 'Edit boost' }}</h4>

          <fieldset class="field-group">
            <legend class="field-label">Kind of boost</legend>
            <label v-for="kind in BOOST_KINDS" :key="kind" class="choice">
              <input v-model="draft.kind" type="radio" name="override-kind" :value="kind" />
              <span class="choice-text">
                <span class="choice-title">{{ KIND_LABELS[kind] }}</span>
                <span class="choice-help">{{ KIND_HELP[kind] }}</span>
              </span>
            </label>
          </fieldset>

          <label v-if="draft.kind === 'usage'" class="field">
            <span>Energy to use (kWh)</span>
            <input v-model="draft.kwh" type="number" min="0.1" :max="MAX_BOOST_KWH" step="0.1" inputmode="decimal" required />
          </label>

          <label v-if="draft.kind === 'charge' || draft.kind === 'discharge'" class="field">
            <span>{{ draft.kind === 'charge' ? 'Charge up to (%)' : 'Discharge down to (%)' }}</span>
            <input v-model="draft.target" type="number" min="0" max="100" step="1" inputmode="numeric"
              :placeholder="draft.kind === 'charge' ? '100' : 'The inverter minimum'" aria-label="Level in percent" />
          </label>

          <fieldset class="field-group">
            <legend class="field-label">Starts</legend>
            <div class="segmented" role="radiogroup" aria-label="When it starts">
              <label :class="{ on: draft.startMode === 'now' }"><input v-model="draft.startMode" type="radio" value="now" :disabled="!editingIsNew" /> Now</label>
              <label :class="{ on: draft.startMode === 'later' }"><input v-model="draft.startMode" type="radio" value="later" /> At a set time</label>
            </div>
            <div v-if="draft.startMode === 'later'" class="field-row">
              <input v-model="draft.startDate" type="date" :min="minDate" :max="maxDate" required aria-label="Start date" />
              <input v-model="draft.startTime" type="time" required aria-label="Start time" />
            </div>
          </fieldset>

          <fieldset class="field-group">
            <legend class="field-label">Ends</legend>
            <div class="segmented" role="radiogroup" aria-label="When it ends">
              <label :class="{ on: draft.endMode === 'for' }"><input v-model="draft.endMode" type="radio" value="for" /> After a while</label>
              <label :class="{ on: draft.endMode === 'until' }"><input v-model="draft.endMode" type="radio" value="until" /> At a set time</label>
            </div>
            <div v-if="draft.endMode === 'for'" class="field-row duration">
              <label class="inline-field"><input v-model="draft.durationHours" type="number" min="0" max="168" step="1" inputmode="numeric" aria-label="Hours" /> hours</label>
              <label class="inline-field"><input v-model="draft.durationMinutes" type="number" min="0" max="59" step="5" inputmode="numeric" aria-label="Minutes" /> minutes</label>
            </div>
            <div v-else class="field-row">
              <input v-model="draft.endDate" type="date" :min="minDate" :max="maxDate" required aria-label="End date" />
              <input v-model="draft.endTime" type="time" required aria-label="End time" />
            </div>
          </fieldset>

          <p v-if="draftError" class="error-text" role="alert">{{ draftError }}</p>
          <p v-else-if="previewText" class="field-note preview">{{ previewText }}</p>
          <p v-if="!draftError && conflictText" class="field-note conflict" data-testid="conflict-note">{{ conflictText }}</p>
          <p v-if="!draftError && vppText" class="field-note warning" role="alert" data-testid="vpp-warning">{{ vppText }}</p>

          <div class="editor-actions">
            <button type="button" class="btn btn-secondary" :disabled="saving" @click="cancelEdit">Cancel</button>
            <button type="submit" class="btn btn-primary" :disabled="saving || !!draftError || loadFailed">
              {{ saving ? 'Saving…' : editingIsNew ? 'Add boost' : 'Save changes' }}
            </button>
          </div>
        </form>

        <button v-else type="button" class="add-btn" :disabled="saving || loadFailed" @click="startAdd">Add boost</button>

        <p v-if="note" class="note-text" role="status">{{ note }}</p>
        <p v-if="error" class="error-text" role="alert">{{ error }}</p>

        <p class="override-intro">
          Tell the battery what is coming, or take it over for a while. A usage boost is extra electricity you will use, such as cooking. The
          others charge the battery, hold it, discharge it, or stop it exporting, and win over your zones, Auto and an Axle export event.
          Every boost is saved at once, ends by itself and can be cancelled at any time. Usage boosts can overlap anything; if two of the
          others disagree, the newest wins.
        </p>
      </div>

      <div class="override-actions">
        <button type="button" class="btn btn-secondary" @click="emit('close')">Close</button>
      </div>
    </div>
  </div>
</template>

<script setup>
import { computed, onMounted, onUnmounted, reactive, ref, watch } from 'vue'
import { useDeviceSettings } from '../composables/useDeviceSettings.js'
import { useFormatting } from '../composables/useFormatting.js'
import {
  addOverride,
  chargeFor,
  conflictingOverrides,
  currentOverrides,
  defaultOverrideForm,
  describeOverride,
  formToOverride,
  holdUntil,
  KIND_HELP,
  KIND_LABELS,
  newOverrideId,
  nextWholeHour,
  noExportToday,
  BOOST_KINDS,
  formForKind,
  overrideDateRange,
  overrideStatusText,
  overrideToForm,
  validateOverride,
  vppEventsInTheWay,
  vppWarningText,
  withoutOverride
} from '../utils/batteryOverrides.js'
import { MAX_BOOST_KWH } from '../utils/usageBoosts.js'

// The battery boost modal (owner, 2026-12-02), opened by the Boost button in the battery page's date row: the quick actions (charge for
// an hour, hold until, no export today) at the top, the list of what is set with edit and cancel, and the editor for every kind. Each
// add, edit or cancel is saved at once, so the app hears of it straight away. Anything that would replace an Axle export event says so,
// in the list, in the editor, and (for a quick action) asks first, before anything is saved.
const props = defineProps({
  // Opened from the battery page, so the base modal level; raise it by 100 when opened from another modal.
  zIndex: { type: Number, default: 1000 },
  // The Axle events as the page holds them, to warn before one is replaced
  vppEvents: { type: Array, default: () => [] },
  // Whether any Auto zone exists: only those plan around a usage boost, so the editor says what happens without one
  hasAutoZone: { type: Boolean, default: false }
})

const emit = defineEmits(['close'])

const { batteryBoosts, loadSettings, changeBoosts, error: settingsError } = useDeviceSettings()
const { formatTimeDisplay } = useFormatting()

const saving = ref(false)
const error = ref('')
const note = ref('')
const loadFailed = ref(false)

const now = ref(new Date())
let timer = null

const draft = reactive(defaultOverrideForm(new Date()))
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

const current = computed(() => currentOverrides(batteryBoosts.value, now.value))

const minDate = computed(() => overrideDateRange(now.value).min)
const maxDate = computed(() => overrideDateRange(now.value).max)

const loadDraft = (form) => Object.assign(draft, form)

const startAdd = () => {
  error.value = ''
  note.value = ''
  loadDraft(defaultOverrideForm(new Date()))
  editingId.value = ''
  editingIsNew.value = true
  editing.value = true
}

const startEdit = (item) => {
  error.value = ''
  note.value = ''
  loadDraft(overrideToForm(item))
  editingId.value = item.id
  editingIsNew.value = false
  editing.value = true
}

const cancelEdit = () => {
  editing.value = false
  editingId.value = ''
}

// A new one takes its id when saved; an edit keeps its own
// Switching the kind of a new boost moves its start: a usage boost at the next whole hour, an action boost now
watch(() => draft.kind, (kind, was) => {
  if (!editing.value || !editingIsNew.value || kind === was) return
  const usageSwitch = (kind === 'usage') !== (was === 'usage')
  if (usageSwitch) loadDraft(formForKind({ ...draft }, kind, new Date()))
})

const draftOverride = computed(() => formToOverride(draft, now.value))
const draftError = computed(() => validateOverride(draftOverride.value, now.value))

const previewText = computed(() => {
  const o = draftOverride.value
  if (!o.start || !o.end || draftError.value) return ''
  return `${describeOverride(o, formatTimeDisplay, now.value)}.`
})

// Which of the others this would replace, trim or split: the newest wins, and it says so before saving
const conflictText = computed(() => {
  const o = { ...draftOverride.value, id: draft.id }
  if (!o.start || !o.end) return ''
  const others = batteryBoosts.value.filter(b => b.id !== draft.id)
  if (conflictingOverrides(current.value.filter(b => b.id !== draft.id), o).length === 0) return ''
  const { notes } = addOverride(others, o, now.value, { formatTime: formatTimeDisplay })
  return `The newest wins. ${notes.join('. ')}.`
})

const vppText = computed(() => {
  const o = draftOverride.value
  if (!o.start || !o.end) return ''
  return vppWarningText(vppEventsInTheWay(o, props.vppEvents, now.value), formatTimeDisplay, now.value)
})

async function persist(change) {
  saving.value = true
  error.value = ''
  try {
    const result = await changeBoosts(change)
    now.value = new Date()
    return result
  } catch (err) {
    error.value = err.message || 'The battery boost was not saved.'
    return null
  } finally {
    saving.value = false
  }
}

async function applyEdit() {
  if (draftError.value) return
  const asked = { ...draftOverride.value, id: draft.id || newOverrideId() }
  const result = await persist(list => addOverride(list, asked, new Date(), { formatTime: formatTimeDisplay }))
  if (result) {
    note.value = result.notes.length > 0 ? `${result.notes.join('. ')}.` : ''
    cancelEdit()
  }
}

// ----- The quick actions -----

const holdOpen = ref(false)
const holdTime = ref('')
// A quick action that would replace an Axle export event, waiting for "Go ahead"
const pending = ref(null)
const quickBusy = computed(() => saving.value || loadFailed.value || !!pending.value)

// The warning on a boost already set, so the list says it too
const warningFor = (item) => vppWarningText(vppEventsInTheWay(item, props.vppEvents, now.value), formatTimeDisplay, now.value)

function toggleHold() {
  holdOpen.value = !holdOpen.value
  if (holdOpen.value && !holdTime.value) holdTime.value = nextWholeHour(new Date())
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
  applyQuick(candidate)
}

function confirmPending() {
  const { candidate } = pending.value
  pending.value = null
  applyQuick(candidate)
}

async function applyQuick(candidate) {
  const result = await persist(list => addOverride(list, { ...candidate, id: candidate.id || newOverrideId() }, new Date(), { formatTime: formatTimeDisplay }))
  if (!result) return
  holdOpen.value = false
  const set = describeOverride(candidate, formatTimeDisplay, now.value)
  note.value = result.notes.length > 0 ? `${set}. ${result.notes.join('. ')}.` : `${set}.`
}

async function cancelOverride(item) {
  const result = await persist(list => ({ list: withoutOverride(list, item.id), notes: [] }))
  if (result && editingId.value === item.id) cancelEdit()
}
</script>

<style scoped>
.override-overlay {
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

.override-modal {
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

.override-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 1rem;
  padding: 1.25rem 1.5rem;
  border-bottom: 1px solid var(--border-color);
}

.override-header h3 {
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

.override-body {
  padding: 1rem 1.5rem;
  overflow-y: auto;
  flex: 1 1 auto;
}

.override-intro {
  margin: 1rem 0 0;
  font-size: 0.85rem;
  color: var(--text-secondary);
}

.auto-note {
  margin: 0 0 0.75rem;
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

.override-list {
  list-style: none;
  margin: 0 0 0.75rem;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 0.5rem;
}

.override-item {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 0.75rem;
  padding: 0.6rem 0.75rem;
  background: var(--bg-primary);
  border: 1px solid var(--border-color);
  border-radius: 8px;
}

.override-item.editing {
  border-color: var(--color-primary);
}

.override-summary {
  display: flex;
  flex-direction: column;
  gap: 0.15rem;
  min-width: 0;
}

.override-text {
  color: var(--text-primary);
  font-weight: 500;
  overflow-wrap: anywhere;
}

.override-status {
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.override-warning {
  font-size: 0.8rem;
  color: var(--color-warning, #b9770e);
}

.quick {
  display: flex;
  flex-direction: column;
  gap: 0.5rem;
  margin: 0 0 0.75rem;
}

.quick-label {
  font-size: 0.8rem;
  font-weight: 600;
  color: var(--text-secondary);
}

.quick-buttons,
.quick-hold,
.quick-confirm-buttons {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 0.4rem;
}

.quick-btn {
  padding: 0.4rem 0.75rem;
  border: 1px solid var(--border-color);
  border-radius: 999px;
  background: var(--bg-primary);
  color: var(--text-primary);
  font-size: 0.85rem;
  cursor: pointer;
  white-space: nowrap;
}

.quick-btn:hover:not(:disabled) {
  background: var(--hover-bg);
}

.quick-btn.active {
  border-color: #16a085;
}

.quick-btn:disabled {
  opacity: 0.6;
  cursor: not-allowed;
}

.quick-go {
  background: var(--color-primary);
  border-color: var(--color-primary);
  color: white;
}

.quick-hold-field {
  display: flex;
  align-items: center;
  gap: 0.5rem;
  font-size: 0.85rem;
  color: var(--text-secondary);
}

.quick-hold-field input {
  padding: 0.35rem 0.5rem;
  border: 1px solid var(--border-color);
  border-radius: 6px;
  background: var(--bg-secondary);
  color: var(--text-primary);
  font-size: 1rem;
}

.quick-confirm {
  display: flex;
  flex-direction: column;
  gap: 0.5rem;
  margin: 0 0 0.75rem;
  padding: 0.5rem 0.75rem;
  background: var(--bg-primary);
  border: 1px solid var(--color-warning, #f39c12);
  border-radius: 8px;
}

.quick-confirm p {
  margin: 0;
  font-size: 0.9rem;
  color: var(--text-primary);
}

.override-buttons {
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

.choice {
  display: flex;
  align-items: flex-start;
  gap: 0.5rem;
  padding: 0.4rem 0.5rem;
  border: 1px solid var(--border-color);
  border-radius: 6px;
  cursor: pointer;
}

.choice:has(input:checked) {
  border-color: #16a085;
}

.choice input {
  margin-top: 0.2rem;
}

.choice-text {
  display: flex;
  flex-direction: column;
  gap: 0.1rem;
  min-width: 0;
}

.choice-title {
  font-size: 0.9rem;
  font-weight: 500;
  color: var(--text-primary);
}

.choice-help {
  font-size: 0.78rem;
  color: var(--text-secondary);
}

.segmented {
  display: flex;
  gap: 0.4rem;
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
}

.segmented label.on {
  border-color: #16a085;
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

.inline-field {
  flex: 1 1 0;
  display: flex;
  align-items: center;
  gap: 0.4rem;
  color: var(--text-primary);
  font-size: 0.9rem;
}

.field input,
.field-row input[type='date'],
.field-row input[type='time'],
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

.field-note.warning {
  color: var(--color-warning, #b9770e);
}

.note-text {
  margin: 0.5rem 0 0;
  font-size: 0.85rem;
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

.override-actions {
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
  .override-modal {
    border-radius: 0;
    max-height: calc(100vh - var(--safe-top) - var(--safe-bottom));
    height: 100%;
    max-width: none;
  }

  .override-body {
    padding: 1rem;
  }

  .override-item {
    flex-direction: column;
    align-items: stretch;
  }

  .override-buttons .small-btn {
    flex: 1;
  }
}
</style>
