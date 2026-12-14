<template>
  <form class="plan-form" style="--accent: #16a085" novalidate data-testid="action-form" @submit.prevent="submit">
    <h4 class="form-title">{{ isNew ? 'Add battery action' : 'Edit battery action' }}</h4>

    <fieldset class="field-group">
      <legend class="field-label">What the battery does</legend>
      <label v-for="kind in ACTION_KINDS" :key="kind" class="choice">
        <input v-model="draft.kind" type="radio" name="action-kind" :value="kind" />
        <span class="choice-text">
          <span class="choice-title">{{ KIND_LABELS[kind] }}<ChargeArrow :kind="kind" /></span>
          <span class="choice-help">{{ KIND_HELP[kind] }}</span>
        </span>
      </label>
    </fieldset>

    <label v-if="draft.kind === 'charge' || draft.kind === 'discharge'" class="field">
      <span>{{ draft.kind === 'charge' ? 'Charge up to (%)' : 'Discharge down to (%)' }}</span>
      <input v-model="draft.target" type="number" min="0" max="100" step="1" inputmode="numeric"
        :placeholder="draft.kind === 'charge' ? '100' : 'The inverter minimum'" aria-label="Level in percent" />
    </label>

    <fieldset class="field-group">
      <legend class="field-label">Starts</legend>
      <div class="segmented" role="radiogroup" aria-label="When it starts">
        <label :class="{ on: draft.startMode === 'now' }"><input v-model="draft.startMode" type="radio" value="now" :disabled="!isNew" /> Now</label>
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

    <div class="form-actions">
      <button type="button" class="btn btn-secondary" :disabled="saving" @click="emit('cancel')">Cancel</button>
      <button type="submit" class="btn btn-primary" :disabled="saving || !!draftError || disabled" data-testid="action-save">
        {{ saving ? 'Saving…' : isNew ? 'Add' : 'Save changes' }}
      </button>
    </div>
  </form>
</template>

<script setup>
import { computed, reactive } from 'vue'
import ChargeArrow from './ChargeArrow.vue'
import { useFormatting } from '../composables/useFormatting.js'
import {
  ACTION_KINDS,
  KIND_HELP,
  KIND_LABELS,
  addOverride,
  conflictingOverrides,
  defaultOverrideForm,
  describeOverride,
  formToOverride,
  newOverrideId,
  overrideDateRange,
  overrideToForm,
  validateOverride,
  vppEventsInTheWay,
  vppWarningText
} from '../utils/batteryOverrides.js'

// The battery action form of the "Planned usage and battery actions" dialog: charge now, hold, discharge now or don't export, from now
// or a set time, for a while or until a set time. It adds a new action (no `entry`) or edits one, shows before saving which others the
// newest-wins rule would replace, trim or split and whether an Axle export event would lose its earnings, and hands the result to the
// dialog, which saves it. The rules are in utils/batteryOverrides.js.
const props = defineProps({
  // The action being edited, or null to add a new one
  entry: { type: Object, default: null },
  now: { type: Date, default: () => new Date() },
  // Every battery action in the list (planned usage may be in it: it never conflicts), to say which this would replace
  actions: { type: Array, default: () => [] },
  // The Axle events as the page holds them, to warn that one would be replaced
  vppEvents: { type: Array, default: () => [] },
  saving: { type: Boolean, default: false },
  // The settings could not be loaded, so nothing can be saved yet
  disabled: { type: Boolean, default: false }
})

const emit = defineEmits(['save', 'cancel'])

const { formatTimeDisplay } = useFormatting()

const isNew = computed(() => !props.entry)
const draft = reactive(props.entry ? overrideToForm(props.entry) : defaultOverrideForm(new Date()))

const minDate = computed(() => overrideDateRange(props.now).min)
const maxDate = computed(() => overrideDateRange(props.now).max)

// A new one takes its id when saved; an edit keeps its own
const draftOverride = computed(() => formToOverride(draft, props.now))
const draftError = computed(() => validateOverride(draftOverride.value, props.now))

const previewText = computed(() => {
  const o = draftOverride.value
  if (!o.start || !o.end || draftError.value) return ''
  return `${describeOverride(o, formatTimeDisplay, props.now)}.`
})

// Which of the others this would replace, trim or split: the newest wins, and it says so before saving
const conflictText = computed(() => {
  const o = { ...draftOverride.value, id: draft.id }
  if (!o.start || !o.end) return ''
  const others = props.actions.filter(b => b.id !== draft.id)
  if (conflictingOverrides(others, o).length === 0) return ''
  const { notes } = addOverride(others, o, props.now, { formatTime: formatTimeDisplay })
  return `The newest wins. ${notes.join('. ')}.`
})

const vppText = computed(() => {
  const o = draftOverride.value
  if (!o.start || !o.end) return ''
  return vppWarningText(vppEventsInTheWay(o, props.vppEvents, props.now), formatTimeDisplay, props.now)
})

function submit() {
  if (draftError.value || props.disabled) return
  emit('save', { ...draftOverride.value, id: draft.id || newOverrideId() })
}
</script>

<style scoped src="./planForm.css"></style>
