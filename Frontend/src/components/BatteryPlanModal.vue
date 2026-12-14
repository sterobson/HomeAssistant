<template>
  <div class="plan-overlay" :style="{ zIndex }" @click.self="emit('close')">
    <div class="plan-modal" role="dialog" aria-modal="true" :aria-label="PLAN_TITLE" data-testid="plan-dialog">
      <div class="plan-header">
        <h3>{{ PLAN_TITLE }}</h3>
        <button class="close-btn" aria-label="Close" @click="emit('close')">
          <svg width="20" height="20" viewBox="0 0 20 20" fill="currentColor">
            <path d="M4.646 4.646a.5.5 0 01.708 0L10 9.293l4.646-4.647a.5.5 0 01.708.708L10.707 10l4.647 4.646a.5.5 0 01-.708.708L10 10.707l-4.646 4.647a.5.5 0 01-.708-.708L9.293 10 4.646 5.354a.5.5 0 010-.708z"/>
          </svg>
        </button>
      </div>

      <div class="plan-body">
        <p v-if="loadFailed" class="error-text" role="alert">
          The settings couldn't be loaded, so changes can't be saved yet. Close this and try again.
        </p>

        <section class="plan-section" aria-labelledby="plan-usage-heading" data-testid="planned-section">
          <h4 id="plan-usage-heading" class="plan-section-title">Planned usage</h4>
          <p class="plan-intro">
            Extra electricity you will use, such as cooking. {{ plannedPlanNote(hasAutoZone) }}
            Entries can overlap anything.
          </p>
          <PlannedUsageForm
            v-if="adding === 'planned'"
            :now="now"
            :has-auto-zone="hasAutoZone"
            :saving="saving"
            :disabled="loadFailed"
            @save="savePlanned"
            @cancel="closeEditor"
          />
          <button v-else type="button" class="add-btn" :disabled="saving || loadFailed" data-testid="planned-add" @click="startAdd('planned')">Add planned usage</button>
        </section>

        <section class="plan-section" aria-labelledby="plan-actions-heading" data-testid="actions-section">
          <h4 id="plan-actions-heading" class="plan-section-title">Battery actions</h4>
          <p class="plan-intro">
            Take the battery over for a while: charge it, hold it, discharge it, or stop it exporting. A battery action wins over your zones,
            Auto and an Axle export event. If two disagree, the newest wins.
          </p>

          <div class="quick" role="group" aria-label="Quick battery actions" data-testid="quick-actions">
            <div class="quick-buttons">
              <button type="button" class="quick-btn" :disabled="quickBusy" @click="request(chargeFor(new Date()))">Charge for 1 hour<ChargeArrow kind="charge" /></button>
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
          </div>

          <div v-if="pending" class="quick-confirm" role="alert" data-testid="override-confirm">
            <p>{{ pending.warning }}</p>
            <div class="quick-confirm-buttons">
              <button type="button" class="quick-btn quick-go" :disabled="saving" @click="confirmPending">Go ahead</button>
              <button type="button" class="quick-btn" :disabled="saving" @click="pending = null">Keep the event</button>
            </div>
          </div>

          <BatteryActionForm
            v-if="adding === 'action'"
            :now="now"
            :actions="actionRows"
            :vpp-events="vppEvents"
            :saving="saving"
            :disabled="loadFailed"
            @save="saveAction"
            @cancel="closeEditor"
          />
          <button v-else type="button" class="add-btn" :disabled="saving || loadFailed" data-testid="action-add" @click="startAdd('action')">Add battery action</button>
        </section>

        <p v-if="note" class="note-text" role="status">{{ note }}</p>
        <p v-if="error" class="error-text" role="alert">{{ error }}</p>

        <section class="plan-section" aria-labelledby="plan-list-heading" data-testid="plan-list">
          <h4 id="plan-list-heading" class="plan-section-title">Set now</h4>
          <ul v-if="rows.length > 0" class="plan-list" aria-label="Planned usage and battery actions that are set">
            <li v-for="item in rows" :key="item.id" class="plan-item" :class="{ editing: editingId === item.id }" data-testid="plan-item">
              <PlannedUsageForm
                v-if="editingId === item.id && isPlannedUsage(item)"
                :entry="item"
                :now="now"
                :has-auto-zone="hasAutoZone"
                :saving="saving"
                :disabled="loadFailed"
                @save="savePlanned"
                @cancel="closeEditor"
              />
              <BatteryActionForm
                v-else-if="editingId === item.id"
                :entry="item"
                :now="now"
                :actions="actionRows"
                :vpp-events="vppEvents"
                :saving="saving"
                :disabled="loadFailed"
                @save="saveAction"
                @cancel="closeEditor"
              />
              <template v-else>
                <div class="plan-summary">
                  <span class="plan-chip" :class="isPlannedUsage(item) ? 'chip-planned' : 'chip-action'" data-testid="plan-chip">{{ entryChip(item) }}<ChargeArrow :kind="item.kind" /></span>
                  <span class="plan-text">{{ entryHeadline(item, formatTimeDisplay, now) }}</span>
                  <span class="plan-status">{{ entryWhen(item, formatTimeDisplay, now) }}</span>
                  <span v-if="entryStatus(item, now)" class="plan-status">{{ entryStatus(item, now) }}</span>
                  <span v-if="warningFor(item)" class="plan-warning" data-testid="override-vpp-warning">{{ warningFor(item) }}</span>
                </div>
                <div class="plan-buttons">
                  <button type="button" class="small-btn" :disabled="saving" :aria-label="`Edit ${entryHeadline(item, formatTimeDisplay, now)}`" @click="startEdit(item)">Edit</button>
                  <button type="button" class="small-btn danger" :disabled="saving" :aria-label="`Cancel ${entryHeadline(item, formatTimeDisplay, now)}`" @click="cancelEntry(item)">Cancel</button>
                </div>
              </template>
            </li>
          </ul>
          <p v-else class="none-yet">Nothing set.</p>
        </section>
      </div>

      <div class="plan-actions">
        <button type="button" class="btn btn-secondary" @click="emit('close')">Close</button>
      </div>
    </div>
  </div>
</template>

<script setup>
import { computed, onMounted, onUnmounted, ref } from 'vue'
import BatteryActionForm from './BatteryActionForm.vue'
import ChargeArrow from './ChargeArrow.vue'
import PlannedUsageForm from './PlannedUsageForm.vue'
import { useDeviceSettings } from '../composables/useDeviceSettings.js'
import { useFormatting } from '../composables/useFormatting.js'
import {
  addOverride,
  chargeFor,
  describeOverride,
  holdUntil,
  newOverrideId,
  nextWholeHour,
  noExportToday,
  validateOverride,
  vppEventsInTheWay,
  vppWarningText,
  withoutOverride
} from '../utils/batteryOverrides.js'
import { isPlannedUsage, plannedPlanNote, withPlannedUsage } from '../utils/plannedUsage.js'
import {
  PLAN_TITLE,
  currentPlanEntries,
  entryChip,
  entryHeadline,
  entryStatus,
  entryWhen,
  isBatteryAction
} from '../utils/batteryPlan.js'

// The one dialog for what the owner tells the battery (2026-12-14: planned usage and the battery actions belong together): planned
// usage first (an optional name, power or energy over a time, when it starts), then the battery actions (the quick ones, and a form
// for any of charge now, hold, discharge now and don't export), then one list of everything set, each row marked with its kind, with
// edit (in place) and cancel. Every add, edit or cancel is saved at once, so the app hears of it straight away. An action that would
// replace an Axle export event says so in its list row and its form, and a quick one asks first, before anything is saved. What is
// saved is always the whole list (changeBoosts): each change touches only its own entry.
const props = defineProps({
  // Opened from the battery page, so the base modal level; raise it by 100 when opened from another modal.
  zIndex: { type: Number, default: 1000 },
  // The Axle events as the page holds them, to warn before one is replaced
  vppEvents: { type: Array, default: () => [] },
  // Whether any Auto zone exists: only those plan around planned usage, so the form says what happens without one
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

// Which form is open: a new one in its section ('planned' or 'action'), or the row being edited
const adding = ref('')
const editingId = ref('')

onMounted(async () => {
  timer = setInterval(() => { now.value = new Date() }, 30000)
  await loadSettings()
  // A failed load leaves nothing, or only an old saved copy: saving then could replace what the server holds.
  loadFailed.value = !!settingsError.value
})

onUnmounted(() => clearInterval(timer))

const rows = computed(() => currentPlanEntries(batteryBoosts.value, now.value))
const actionRows = computed(() => rows.value.filter(isBatteryAction))

const startAdd = (which) => {
  error.value = ''
  note.value = ''
  editingId.value = ''
  adding.value = which
}

const startEdit = (item) => {
  error.value = ''
  note.value = ''
  adding.value = ''
  editingId.value = item.id
}

const closeEditor = () => {
  adding.value = ''
  editingId.value = ''
}

async function persist(change) {
  saving.value = true
  error.value = ''
  try {
    const result = await changeBoosts(change)
    now.value = new Date()
    return result
  } catch (err) {
    error.value = err.message || 'It was not saved.'
    return null
  } finally {
    saving.value = false
  }
}

async function savePlanned(entry) {
  const result = await persist(list => withPlannedUsage(list, entry, new Date()))
  if (result) {
    note.value = ''
    closeEditor()
  }
}

async function saveAction(asked) {
  const result = await persist(list => addOverride(list, asked, new Date(), { formatTime: formatTimeDisplay }))
  if (result) {
    note.value = result.notes.length > 0 ? `${result.notes.join('. ')}.` : ''
    closeEditor()
  }
}

async function cancelEntry(item) {
  const result = await persist(list => ({ list: withoutOverride(list, item.id), notes: [] }))
  if (result && editingId.value === item.id) closeEditor()
}

// The warning on an action already set, so the list says it too (planned usage never has one)
const warningFor = (item) => vppWarningText(vppEventsInTheWay(item, props.vppEvents, now.value), formatTimeDisplay, now.value)

// ----- The quick actions -----

const holdOpen = ref(false)
const holdTime = ref('')
// A quick action that would replace an Axle export event, waiting for "Go ahead"
const pending = ref(null)
const quickBusy = computed(() => saving.value || loadFailed.value || !!pending.value)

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
</script>

<style scoped>
.plan-overlay {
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

.plan-modal {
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

.plan-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 1rem;
  padding: 1.25rem 1.5rem;
  border-bottom: 1px solid var(--border-color);
}

.plan-header h3 {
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

.plan-body {
  padding: 1rem 1.5rem;
  overflow-y: auto;
  flex: 1 1 auto;
}

.plan-section {
  margin: 0 0 1.25rem;
}

.plan-section-title {
  margin: 0 0 0.25rem;
  font-size: 1rem;
  font-weight: 600;
  color: var(--text-primary);
}

.plan-intro {
  margin: 0 0 0.6rem;
  font-size: 0.85rem;
  color: var(--text-secondary);
}

.none-yet {
  margin: 0;
  color: var(--text-primary);
  font-weight: 500;
}

.plan-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 0.5rem;
}

.plan-item {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 0.75rem;
  padding: 0.6rem 0.75rem;
  background: var(--bg-primary);
  border: 1px solid var(--border-color);
  border-radius: 8px;
}

.plan-item.editing {
  display: block;
  padding: 0;
  border: none;
  background: none;
}

.plan-summary {
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 0.15rem;
  min-width: 0;
}

.plan-chip {
  padding: 0.05rem 0.45rem;
  border: 1px solid;
  border-radius: 999px;
  font-size: 0.7rem;
  font-weight: 600;
  line-height: 1.4;
  color: var(--text-secondary);
}

.chip-planned {
  border-color: #e84393;
}

.chip-action {
  border-color: #16a085;
}

.plan-text {
  color: var(--text-primary);
  font-weight: 500;
  overflow-wrap: anywhere;
}

.plan-status {
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.plan-warning {
  font-size: 0.8rem;
  color: var(--color-warning, #b9770e);
}

.quick {
  display: flex;
  flex-direction: column;
  gap: 0.5rem;
  margin: 0 0 0.6rem;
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
  margin: 0 0 0.6rem;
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

.plan-buttons {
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

.note-text {
  margin: 0 0 1rem;
  font-size: 0.85rem;
  color: var(--text-primary);
}

.error-text {
  margin: 0 0 1rem;
  font-size: 0.85rem;
  color: var(--color-danger, #e74c3c);
}

.plan-actions {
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

.btn-secondary {
  background-color: var(--btn-secondary-bg);
  color: var(--text-primary);
}

@media (max-width: 600px) {
  .plan-modal {
    border-radius: 0;
    max-height: calc(100vh - var(--safe-top) - var(--safe-bottom));
    height: 100%;
    max-width: none;
  }

  .plan-body {
    padding: 1rem;
  }

  .plan-item {
    flex-direction: column;
    align-items: stretch;
  }

  .plan-buttons .small-btn {
    flex: 1;
  }
}
</style>
