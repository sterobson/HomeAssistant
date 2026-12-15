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
            Take the battery over for a while: set a level for it to reach, hold it there, or stop it exporting. A battery action wins over
            your zones, Auto and an Axle export event (except one that only discharges and still exports). If two overlap, the newest wins.
          </p>

          <BatteryActionForm
            v-if="adding === 'action'"
            :now="now"
            :actions="actionRows"
            :vpp-events="vppEvents"
            :discharge-default="dischargeDefault"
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
          <h4 id="plan-list-heading" class="plan-section-title">Upcoming</h4>
          <ul v-if="upcoming.length > 0" class="plan-list" aria-label="Planned usage and battery actions that are set">
            <li v-for="item in upcoming" :key="item.id" class="plan-item" :class="{ editing: editingId === item.id }" data-testid="plan-item">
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
                :discharge-default="dischargeDefault"
                :saving="saving"
                :disabled="loadFailed"
                @save="saveAction"
                @cancel="closeEditor"
              />
              <template v-else>
                <div class="plan-summary">
                  <span class="plan-chip" :class="isPlannedUsage(item) ? 'chip-planned' : 'chip-action'" data-testid="plan-chip">{{ entryChip(item) }}</span>
                  <span class="plan-text">{{ entryHeadline(item, formatTimeDisplay, now) }}</span>
                  <span class="plan-status">{{ entryWhen(item, formatTimeDisplay, now) }}</span>
                  <span v-if="entryStatus(item, now)" class="plan-status">{{ entryStatus(item, now) }}</span>
                  <span v-if="beyondThePlan(item, now)" class="plan-status beyond" data-testid="beyond-plan">{{ BEYOND_THE_PLAN_TEXT }}</span>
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

          <details v-if="past.length > 0" class="plan-past" data-testid="plan-past">
            <summary data-testid="plan-past-summary">Past ({{ past.length }})</summary>
            <ul class="plan-list" aria-label="Planned usage and battery actions that are over">
              <li v-for="item in past" :key="item.id" class="plan-item past" data-testid="plan-past-item">
                <div class="plan-summary">
                  <span class="plan-chip" :class="isPlannedUsage(item) ? 'chip-planned' : 'chip-action'">{{ entryChip(item) }}</span>
                  <span class="plan-text">{{ entryHeadline(item, formatTimeDisplay, now) }}</span>
                  <span class="plan-status">{{ entryWhen(item, formatTimeDisplay, now) }}</span>
                </div>
                <div class="plan-buttons">
                  <button type="button" class="small-btn danger" :disabled="saving" :aria-label="`Remove ${entryHeadline(item, formatTimeDisplay, now)}`" @click="cancelEntry(item)">Remove</button>
                </div>
              </li>
            </ul>
          </details>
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
import PlannedUsageForm from './PlannedUsageForm.vue'
import { useDeviceSettings } from '../composables/useDeviceSettings.js'
import { useFormatting } from '../composables/useFormatting.js'
import {
  addOverride,
  vppEventsInTheWay,
  vppWarningText,
  withoutOverride
} from '../utils/batteryOverrides.js'
import { isPlannedUsage, plannedPlanNote, withPlannedUsage } from '../utils/plannedUsage.js'
import {
  BEYOND_THE_PLAN_TEXT,
  PLAN_TITLE,
  beyondThePlan,
  entryChip,
  entryHeadline,
  entryStatus,
  entryWhen,
  isBatteryAction,
  splitPlanEntries
} from '../utils/batteryPlan.js'

// The one dialog for what the owner tells the battery (2026-12-14: planned usage and the battery actions belong together): planned
// usage first (an optional name, power or energy over a time, when it starts), then the battery actions (one form: a level, four tick
// boxes, a day with From and Until; 2026-12-15), then the list: "Upcoming" (in force or still to come, each with edit in place and
// cancel) and a folded "Past (N)" (ended within the last year, greyed, viewable and removable but not editable). Every add, edit or
// cancel is saved at once, so the app hears of it straight away. An action that would replace an Axle export event says so in its list
// row and its form. What is saved is always the whole list (changeBoosts): each change touches only its own entry.
const props = defineProps({
  // Opened from the battery page, so the base modal level; raise it by 100 when opened from another modal.
  zIndex: { type: Number, default: 1000 },
  // The Axle events as the page holds them, to warn before one is replaced
  vppEvents: { type: Array, default: () => [] },
  // Whether any Auto zone exists: only those plan around planned usage, so the form says what happens without one
  hasAutoZone: { type: Boolean, default: false }
})

const emit = defineEmits(['close'])

const { batteryBoosts, batteryMinDischargePercent, loadSettings, changeBoosts, error: settingsError } = useDeviceSettings()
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

const split = computed(() => splitPlanEntries(batteryBoosts.value, now.value))
const upcoming = computed(() => split.value.upcoming)
const past = computed(() => split.value.past)
// Only what is still to come can be replaced by a new action: what is over is kept history
const actionRows = computed(() => upcoming.value.filter(isBatteryAction))
// An old "discharge" with no level opens at the inverter's own minimum when the page knows it, else 20
const dischargeDefault = computed(() => batteryMinDischargePercent.value ?? 20)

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

.plan-status.beyond {
  font-style: italic;
  opacity: 0.8;
}

.plan-past {
  margin-top: 0.75rem;
}

.plan-past > summary {
  cursor: pointer;
  padding: 0.35rem 0;
  font-size: 0.9rem;
  font-weight: 600;
  color: var(--text-secondary);
}

.plan-past .plan-list {
  margin-top: 0.4rem;
}

.plan-item.past {
  opacity: 0.6;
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
