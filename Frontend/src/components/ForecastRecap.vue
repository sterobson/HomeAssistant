<template>
  <section v-if="active" class="recap" aria-label="Forecast vs actual">
    <header class="recap-header">
      <h3 class="recap-title">Forecast vs actual</h3>
      <span v-if="madeAtLabel" class="recap-made">{{ madeAtLabel }}</span>
    </header>

    <p v-if="failed" class="recap-message recap-none">Could not load the prediction for this day.</p>
    <p v-else-if="loading || !comparison" class="recap-message">Loading the prediction…</p>
    <p v-else-if="comparison.status !== 'ok'" class="recap-message recap-none">{{ comparison.message }}</p>
    <template v-else>
      <p class="recap-headline">{{ comparison.headline }}</p>
      <table class="recap-table">
        <thead>
          <tr>
            <th scope="col"><span class="sr-only">Figure</span></th>
            <th scope="col">Predicted</th>
            <th scope="col">Actual</th>
            <th scope="col">Difference</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="row in comparison.rows" :key="row.key">
            <th scope="row">{{ row.label }}</th>
            <td>{{ row.predicted }}</td>
            <td>{{ row.actual }}</td>
            <td class="recap-diff">{{ row.difference }}</td>
          </tr>
        </tbody>
      </table>
      <p v-for="note in comparison.notes" :key="note" class="recap-note">{{ note }}</p>
      <p class="recap-note">{{ CAVEATS.join(' ') }}</p>
    </template>
  </section>
</template>

<script setup>
import { computed } from 'vue'
import { CAVEATS } from '../utils/forecastVsActual.js'
import { wallClock } from '../utils/vppEvents.js'
import { useFormatting } from '../composables/useFormatting.js'

// The forecast-vs-actual recap under the hourly energy and cost charts on a past day (owner request, 2026-12-02): a
// one-line summary and the figures behind it, or a plain statement that no prediction was kept for the day.
// `comparison` is utils/forecastVsActual.js → compareForecast.
const props = defineProps({
  active: { type: Boolean, default: false },
  loading: { type: Boolean, default: false },
  failed: { type: Boolean, default: false },
  comparison: { type: Object, default: null }
})

const { formatTimeDisplay } = useFormatting()

const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec']

// "Predicted at 22:05 on 2 Dec", on the house's clock
const madeAtLabel = computed(() => {
  const madeAt = props.comparison && props.comparison.madeAt
  if (!madeAt) return ''
  const wall = wallClock(madeAt)
  const time = formatTimeDisplay(`${String(wall.hour).padStart(2, '0')}:${String(wall.minute).padStart(2, '0')}`)
  const [, month, day] = wall.date.split('-').map(Number)
  return `Predicted at ${time} on ${day} ${MONTHS[month - 1]}`
})
</script>

<style scoped>
.recap {
  flex-shrink: 0;
  margin: 0.5rem 0.5rem 1rem;
  padding: 0.5rem 0.75rem 0.75rem;
  background: var(--bg-secondary, var(--bg-tertiary));
  border: 1px solid var(--border-color);
  border-radius: 8px;
  color: var(--text-primary);
}

.recap-header {
  display: flex;
  flex-wrap: wrap;
  align-items: baseline;
  gap: 0.25rem 0.75rem;
  margin-bottom: 0.25rem;
}

.recap-title {
  margin: 0;
  font-size: 0.95rem;
}

.recap-made,
.recap-note,
.recap-message {
  font-size: 0.75rem;
  color: var(--text-secondary);
}

.recap-message,
.recap-note {
  margin: 0.35rem 0 0;
}

.recap-none {
  font-size: 0.85rem;
}

.recap-headline {
  margin: 0.25rem 0 0.5rem;
  font-size: 0.95rem;
  font-weight: 600;
}

.recap-table {
  width: 100%;
  max-width: 560px;
  border-collapse: collapse;
  font-size: 0.8rem;
}

.recap-table th,
.recap-table td {
  padding: 0.2rem 0.4rem;
  text-align: right;
  font-weight: normal;
  border-bottom: 1px solid var(--border-color);
}

.recap-table thead th {
  color: var(--text-secondary);
  font-size: 0.7rem;
}

.recap-table tbody th {
  text-align: left;
  padding-left: 0;
}

.recap-table .recap-diff {
  color: var(--text-secondary);
  padding-right: 0;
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
  .recap-table {
    font-size: 0.72rem;
  }

  .recap-table th,
  .recap-table td {
    padding: 0.2rem 0.25rem;
  }
}
</style>
