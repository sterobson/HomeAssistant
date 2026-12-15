<template>
  <form class="plan-form" style="--accent: #16a085" novalidate data-testid="action-form" @submit.prevent="submit">
    <h4 class="form-title">{{ isNew ? 'Add battery action' : 'Edit battery action' }}</h4>

    <label class="field level-field" :class="{ off: levelOff }">
      <span>Battery level (%)</span>
      <input v-model="draft.target" type="number" min="0" max="100" step="1" inputmode="numeric" :disabled="levelOff"
        aria-label="Battery level in percent" data-testid="action-level" />
    </label>

    <fieldset class="field-group">
      <legend class="field-label">What the battery does</legend>
      <label class="tick">
        <input v-model="draft.chargeUp" type="checkbox" data-testid="tick-charge-up" />
        <span>Charge up to it if it's lower<ChargeArrow entry="charge" /></span>
      </label>
      <label class="tick">
        <input v-model="draft.dischargeDown" type="checkbox" data-testid="tick-discharge-down" />
        <span>Discharge down to it if it's higher<ChargeArrow entry="discharge" /></span>
      </label>
      <label class="tick">
        <input v-model="draft.hold" type="checkbox" data-testid="tick-hold" />
        <span>Hold it there once it's reached</span>
      </label>
      <label class="tick">
        <input v-model="draft.noExport" type="checkbox" data-testid="tick-no-export" />
        <span>Don't export</span>
      </label>
    </fieldset>

    <p v-if="summary" class="summary-line" data-testid="action-summary">{{ summary }}</p>

    <label class="field">
      <span>Day</span>
      <input v-model="draft.date" type="date" :min="isNew ? minDate : undefined" :max="maxDate" required aria-label="Day" data-testid="action-date" />
    </label>
    <div class="field-row when">
      <label class="field">
        <span>From</span>
        <input v-model="draft.from" type="time" required aria-label="From" data-testid="action-from" />
      </label>
      <label class="field">
        <span>Until</span>
        <input v-model="draft.until" type="time" required aria-label="Until" data-testid="action-until" />
      </label>
    </div>
    <label v-if="draft.longEnd" class="field">
      <span>Until day</span>
      <input v-model="draft.endDate" type="date" :min="draft.date" required aria-label="Until day" data-testid="action-end-date" />
    </label>

    <p v-if="choiceError" class="error-text" role="alert" data-testid="action-choice-error">{{ choiceError }}</p>
    <p v-else-if="draftError" class="error-text" role="alert">{{ draftError }}</p>
    <p v-else-if="previewText" class="field-note preview" data-testid="action-preview">{{ previewText }}</p>
    <p v-if="!draftError && !choiceError && conflictText" class="field-note conflict" data-testid="conflict-note">{{ conflictText }}</p>
    <p v-if="!draftError && !choiceError && vppText" class="field-note warning" role="alert" data-testid="vpp-warning">{{ vppText }}</p>

    <div class="form-actions">
      <button type="button" class="btn btn-secondary" :disabled="saving" @click="emit('cancel')">Cancel</button>
      <button type="submit" class="btn btn-primary" :disabled="saving || !!draftError || disabled" data-testid="action-save">
        {{ saving ? 'Saving…' : isNew ? 'Add' : 'Save changes' }}
      </button>
    </div>
  </form>
</template>

<script setup>
import { computed, reactive, ref } from 'vue'
import ChargeArrow from './ChargeArrow.vue'
import { useFormatting } from '../composables/useFormatting.js'
import { batteryActionSummary } from '../utils/batteryLevelSummary.js'
import {
  CHOICE_ERROR,
  actionFlags,
  addOverride,
  conflictingOverrides,
  defaultOverrideForm,
  describeOverride,
  formToOverride,
  newOverrideId,
  overrideDateRange,
  overrideToForm,
  takesLevel,
  validateOverride,
  vppEventsInTheWay,
  vppWarningText
} from '../utils/batteryOverrides.js'

// The battery action form of the "Planned usage and battery actions" dialog (owner, 2026-12-15): a battery level, four tick boxes
// (charge up to it if it's lower, discharge down to it if it's higher, hold it there once it's reached, don't export), a line in
// plain words on what that does, and a day with From and Until. It adds a new action (no `entry`) or edits one (an old kind opens
// with the ticks it stands for and is saved as a `level` entry), shows before saving which others the newest-wins rule would
// replace, trim or split and whether an Axle export event would lose its earnings, and hands the result to the dialog, which saves
// it. Add is never disabled for an empty choice: clicking it then says "Choose at least one of the options". The rules are in
// utils/batteryOverrides.js and the wording in utils/batteryLevelSummary.js.
const props = defineProps({
  // The action being edited, or null to add a new one
  entry: { type: Object, default: null },
  now: { type: Date, default: () => new Date() },
  // Every upcoming battery action in the list (planned usage may be in it: it never conflicts), to say which this would replace
  actions: { type: Array, default: () => [] },
  // The Axle events as the page holds them, to warn that one would be replaced
  vppEvents: { type: Array, default: () => [] },
  // The inverter's own discharge minimum, for an old "discharge" with no level, when the page knows it
  dischargeDefault: { type: Number, default: 20 },
  saving: { type: Boolean, default: false },
  // The settings could not be loaded, so nothing can be saved yet
  disabled: { type: Boolean, default: false }
})

const emit = defineEmits(['save', 'cancel'])

const { formatTimeDisplay } = useFormatting()

const isNew = computed(() => !props.entry)
const draft = reactive(props.entry ? overrideToForm(props.entry, undefined, props.dischargeDefault) : defaultOverrideForm(new Date()))

const minDate = computed(() => overrideDateRange(props.now).min)
const maxDate = computed(() => overrideDateRange(props.now).max)

const flags = computed(() => actionFlags({ kind: 'level', chargeUp: draft.chargeUp, dischargeDown: draft.dischargeDown, hold: draft.hold, noExport: draft.noExport }))
// The level box is greyed out when only hold and/or don't export are ticked; with nothing ticked it is still open
const levelOff = computed(() => !takesLevel(flags.value) && (flags.value.hold || flags.value.noExport))

const summary = computed(() => batteryActionSummary(flags.value, draft.target))

// A new one takes its id when saved; an edit keeps its own
const draftOverride = computed(() => formToOverride(draft, props.now))
const rawError = computed(() => validateOverride(draftOverride.value, props.now))

// "Choose at least one of the options" appears only once Add has been clicked with nothing ticked, and never disables Add
const attempted = ref(false)
const choiceError = computed(() => (attempted.value && rawError.value === CHOICE_ERROR ? CHOICE_ERROR : ''))
const draftError = computed(() => (rawError.value === CHOICE_ERROR ? '' : rawError.value))

const previewText = computed(() => {
  const o = draftOverride.value
  if (!o.start || !o.end || rawError.value) return ''
  return `${describeOverride(o, formatTimeDisplay, props.now)}.`
})

// Which of the others this would replace, trim or split: the newest wins, and it says so before saving
const conflictText = computed(() => {
  const o = { ...draftOverride.value, id: draft.id }
  if (!o.start || !o.end) return ''
  const others = props.actions.filter(b => b.id !== draft.id)
  if (conflictingOverrides(others, o, props.now).length === 0) return ''
  const { notes } = addOverride(others, o, props.now, { formatTime: formatTimeDisplay })
  return `The newest wins. ${notes.join('. ')}.`
})

const vppText = computed(() => {
  const o = draftOverride.value
  if (!o.start || !o.end) return ''
  return vppWarningText(vppEventsInTheWay(o, props.vppEvents, props.now), formatTimeDisplay, props.now)
})

function submit() {
  if (props.disabled) return
  if (rawError.value === CHOICE_ERROR) {
    attempted.value = true
    return
  }
  if (draftError.value) return
  emit('save', { ...draftOverride.value, id: draft.id || newOverrideId() })
}
</script>

<style scoped src="./planForm.css"></style>
<style scoped>
.tick {
  display: flex;
  align-items: flex-start;
  gap: 0.5rem;
  padding: 0.4rem 0.5rem;
  border: 1px solid var(--border-color);
  border-radius: 6px;
  color: var(--text-primary);
  font-size: 0.9rem;
  cursor: pointer;
}

.tick:has(input:checked) {
  border-color: var(--accent);
}

.tick input {
  margin-top: 0.2rem;
}

.level-field input {
  max-width: 8rem;
}

.level-field.off {
  opacity: 0.5;
}

.summary-line {
  margin: 0.75rem 0 0;
  padding: 0.5rem 0.65rem;
  border-radius: 6px;
  border-left: 3px solid var(--accent);
  background: color-mix(in srgb, var(--accent) 12%, transparent);
  color: var(--text-primary);
  font-size: 0.85rem;
}

.field-row.when .field {
  margin-top: 0.75rem;
}
</style>
