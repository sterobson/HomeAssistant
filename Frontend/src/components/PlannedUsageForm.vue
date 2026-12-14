<template>
  <form class="plan-form" style="--accent: #e84393" novalidate data-testid="planned-form" @submit.prevent="submit">
    <h4 class="form-title">{{ isNew ? 'Add planned usage' : 'Edit planned usage' }}</h4>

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
        <input v-model="draft.date" type="date" :min="isNew ? minDate : undefined" :max="maxDate" required aria-label="Day" data-testid="planned-date" />
      </label>
      <label class="field">
        <span>Starting at</span>
        <input v-model="draft.time" type="time" required aria-label="Starting at" data-testid="planned-time" />
      </label>
    </div>

    <p v-if="draftError" class="error-text" role="alert" data-testid="planned-error">{{ draftError }}</p>
    <p v-else-if="summaryText" class="field-note preview" data-testid="planned-summary">{{ summaryText }}</p>

    <div class="form-actions">
      <button type="button" class="btn btn-secondary" :disabled="saving" @click="emit('cancel')">Cancel</button>
      <button type="submit" class="btn btn-primary" :disabled="saving || !!draftError || disabled" data-testid="planned-save">
        {{ saving ? 'Saving…' : isNew ? 'Add' : 'Save changes' }}
      </button>
    </div>
  </form>
</template>

<script setup>
import { computed, reactive } from 'vue'
import { useFormatting } from '../composables/useFormatting.js'
import { MAX_BOOST_KWH, MAX_NAME_LENGTH, boostDateRange, newBoostId } from '../utils/usageBoosts.js'
import {
  defaultPlannedForm,
  formToPlanned,
  plannedSummaryText,
  plannedToForm,
  validatePlannedForm
} from '../utils/plannedUsage.js'

// The planned usage form of the "Planned usage and battery actions" dialog (owner, 2026-12-14): an optional name, "Power for a time"
// or "Energy over a time", and when it starts. It adds a new entry (no `entry`) or edits one, and hands the result to the dialog,
// which saves it. The rules are in utils/plannedUsage.js; the dialog opens it in the planned usage section to add and in the list,
// in place of the row, to edit.
const props = defineProps({
  // The entry being edited, or null to add a new one
  entry: { type: Object, default: null },
  // The dialog's clock, so "in the past" and the day limits agree with what it lists
  now: { type: Date, default: () => new Date() },
  // Whether any Auto zone exists: only those plan around planned usage, so the summary says what happens without one
  hasAutoZone: { type: Boolean, default: false },
  saving: { type: Boolean, default: false },
  // The settings could not be loaded, so nothing can be saved yet
  disabled: { type: Boolean, default: false }
})

const emit = defineEmits(['save', 'cancel'])

const { formatTimeDisplay } = useFormatting()

const isNew = computed(() => !props.entry)
const draft = reactive(props.entry ? plannedToForm(props.entry) : defaultPlannedForm(new Date()))

const minDate = computed(() => boostDateRange(props.now).min)
const maxDate = computed(() => boostDateRange(props.now).max)

// The name is cut off at the limit as it is typed (the box takes no more); a longer one that gets in anyway is refused with a message
const draftError = computed(() => validatePlannedForm(draft, { isNew: isNew.value, now: props.now }))
const summaryText = computed(() => plannedSummaryText(draft, { hasAutoZone: props.hasAutoZone, formatTime: formatTimeDisplay, now: props.now }))

function submit() {
  if (draftError.value || props.disabled) return
  emit('save', { ...formToPlanned(draft), id: draft.id || newBoostId() })
}
</script>

<style scoped src="./planForm.css"></style>
