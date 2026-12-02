<template>
  <section v-if="tuning" class="tuning" aria-label="Forecast tuning">
    <p class="tuning-summary">{{ summary }}</p>

    <label class="tuning-switch">
      <input type="checkbox" :checked="tuning.enabled" :disabled="saving" @change="toggle($event, saveForecastTuning, tuning.enabled)" />
      <span>Tune house use from past errors</span>
    </label>
    <label class="tuning-switch">
      <input type="checkbox" :checked="tuning.solarEnabled" :disabled="saving || !tuning.enabled"
        @change="toggle($event, saveForecastTuningSolar, tuning.solarEnabled)" />
      <span>Also tune solar (earned a little more in the replay, but lost more solar)</span>
    </label>
    <p v-if="saveError" class="tuning-error" role="alert">{{ saveError }}</p>

    <details class="tuning-details">
      <summary>How wrong the forecast has been</summary>
      <table class="tuning-table">
        <thead>
          <tr>
            <th scope="col"><span class="sr-only">Forecast</span></th>
            <th scope="col">Days</th>
            <th scope="col">Real vs forecast</th>
            <th scope="col">Daily error</th>
            <th scope="col">Plan at or above real</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="row in rows" :key="row.key">
            <th scope="row">{{ row.label }}</th>
            <td>{{ row.days }}</td>
            <td>{{ row.bias }}</td>
            <td>{{ row.daily }}</td>
            <td>{{ row.balance }}</td>
          </tr>
        </tbody>
      </table>
      <p class="tuning-note">
        Measured against the forecast made the evening before, before any factor is applied, over the last {{ tuning.windowDays }} days at most.
        The factors move by at most 0.02 a day, stay within set limits, and hold until {{ tuning.minimumDays }} usable days exist.
        A day is ignored if the energy history has gaps; a day with the car guessed rather than measured, or a usage {{ BOOST_WORD }}, counts for solar only.
      </p>
      <p v-if="tuning.enabled && tuning.tuned" class="tuning-note">
        Heading for use {{ factorText(tuning.useTarget) }}, solar {{ factorText(tuning.solarSunnyTarget) }} on sunny days and
        {{ factorText(tuning.solarDullTarget) }} on dull ones.
      </p>
      <ul v-if="tuning.changes.length" class="tuning-changes">
        <li v-for="(change, index) in tuning.changes" :key="index">
          <span v-if="change.at" class="tuning-when">{{ whenText(change.at) }}</span> {{ change.reason }}
        </li>
      </ul>
      <p v-else class="tuning-note">No change to the factors yet.</p>
    </details>
  </section>
</template>

<script setup>
import { computed, ref } from 'vue'
import { errorRows, factorText, tuningSummary } from '../utils/forecastTuning.js'
import { BOOST_WORD } from '../utils/usageBoosts.js'
import { wallClock } from '../utils/vppEvents.js'
import { useDeviceSettings } from '../composables/useDeviceSettings.js'

// What the battery planner's forecasts are tuned by (owner request, 2026-12-02), under the forecast recap: one line saying
// what it plans with, the switch, and the error behind it. `tuning` is utils/forecastTuning.js → normaliseTuning.
const props = defineProps({
  tuning: { type: Object, default: null }
})

const { saveForecastTuning, saveForecastTuningSolar } = useDeviceSettings()
const saving = ref(false)
const saveError = ref('')

const summary = computed(() => tuningSummary(props.tuning))
const rows = computed(() => errorRows(props.tuning))

const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec']

// "20 Dec", on the house's clock
function whenText(date) {
  const wall = wallClock(date)
  const [, month, day] = wall.date.split('-').map(Number)
  return `${day} ${MONTHS[month - 1]}`
}

// Saves a switch; if that fails, the box goes back to what is really set (the page only learns the new state from the app).
async function toggle(event, save, current) {
  const box = event.target
  saving.value = true
  saveError.value = ''
  try {
    await save(box.checked)
  } catch (error) {
    box.checked = current === true
    saveError.value = error && error.message ? error.message : 'Could not save the setting.'
  } finally {
    saving.value = false
  }
}
</script>

<style scoped>
.tuning {
  flex-shrink: 0;
  margin: 0 0.5rem 1rem;
  padding: 0.5rem 0.75rem;
  background: var(--bg-secondary, var(--bg-tertiary));
  border: 1px solid var(--border-color);
  border-radius: 8px;
  color: var(--text-primary);
  font-size: 0.85rem;
}

.tuning-summary {
  margin: 0 0 0.35rem;
  font-weight: 600;
}

.tuning-switch {
  display: flex;
  align-items: center;
  gap: 0.4rem;
  font-size: 0.8rem;
  color: var(--text-secondary);
  cursor: pointer;
}

.tuning-error {
  margin: 0.25rem 0 0;
  font-size: 0.75rem;
  color: var(--danger-color, #c0392b);
}

.tuning-details {
  margin-top: 0.4rem;
  font-size: 0.8rem;
}

.tuning-details summary {
  cursor: pointer;
  color: var(--text-secondary);
}

.tuning-table {
  width: 100%;
  max-width: 600px;
  margin-top: 0.4rem;
  border-collapse: collapse;
  font-size: 0.78rem;
}

.tuning-table th,
.tuning-table td {
  padding: 0.2rem 0.4rem;
  text-align: right;
  font-weight: normal;
  border-bottom: 1px solid var(--border-color);
}

.tuning-table thead th {
  color: var(--text-secondary);
  font-size: 0.7rem;
}

.tuning-table tbody th {
  text-align: left;
  padding-left: 0;
}

.tuning-note,
.tuning-changes {
  margin: 0.4rem 0 0;
  font-size: 0.75rem;
  color: var(--text-secondary);
}

.tuning-changes {
  padding-left: 1.1rem;
}

.tuning-when {
  font-weight: 600;
}

.sr-only {
  position: absolute;
  width: 1px;
  height: 1px;
  overflow: hidden;
  clip: rect(0 0 0 0);
  white-space: nowrap;
}

@media (max-width: 600px) {
  .tuning-table {
    font-size: 0.7rem;
  }

  .tuning-table th,
  .tuning-table td {
    padding: 0.2rem 0.25rem;
  }
}
</style>
