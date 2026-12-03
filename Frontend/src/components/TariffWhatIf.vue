<template>
  <section class="tariff-panel" aria-label="Tariff what-if">
    <header class="panel-header">
      <h3 class="panel-title">Tariff what-if</h3>
      <span class="panel-note">What a past month would have cost on other Octopus tariffs, with the same use. Nothing at the house changes.</span>
      <button class="panel-close" aria-label="Close" @click="$emit('close')">&times;</button>
    </header>

    <form class="controls" @submit.prevent="model.run()">
      <label class="field">
        <span class="field-label">Month</span>
        <select v-model="model.month" :disabled="model.busy">
          <option v-for="option in model.months" :key="option.value" :value="option.value">{{ option.label }}</option>
        </select>
      </label>
      <label class="field">
        <span class="field-label">Export paid at</span>
        <select v-model="model.exportChoice" :disabled="model.busy">
          <option v-for="option in EXPORT_CHOICES" :key="option.value" :value="option.value">{{ option.label }}</option>
        </select>
      </label>
      <label class="field">
        <span class="field-label">Region</span>
        <select v-model="model.region" :disabled="model.busy">
          <option value="">From the house's tariff</option>
          <option v-for="option in REGIONS" :key="option.value" :value="option.value">{{ option.label }}</option>
        </select>
      </label>
      <details class="picker">
        <summary>
          <span class="field-label">Import tariffs</span>
          <span class="picker-count">{{ tariffChoiceSummary(ALL_TARIFF_IDS.filter(isChosen)) }}</span>
        </summary>
        <div class="chips" role="group" aria-label="Import tariffs to compare">
          <label
            v-for="choice in TARIFF_CHOICES"
            :key="choice.id"
            class="chip"
            :class="{ 'chip-on': isChosen(choice.id), 'chip-locked': isOwn(choice.id) }"
          >
            <input
              type="checkbox"
              :checked="isChosen(choice.id)"
              :disabled="model.busy || isOwn(choice.id)"
              @change="setChosen(choice.id, $event.target.checked)"
            />
            <span>{{ choice.name }}</span>
            <small v-if="isOwn(choice.id)">Yours</small>
          </label>
          <button v-if="ALL_TARIFF_IDS.some(id => !isChosen(id))" type="button" class="link-btn" :disabled="model.busy" @click="model.tariffs = ALL_TARIFF_IDS.slice()">Choose all</button>
        </div>
        <p class="picker-note">
          The house's own tariff is always in the table, chosen or not: every saving is measured against it. Each uses the product Octopus
          offered at the start of the month (the variable one, if it has one).
        </p>
      </details>
      <button class="run-btn" type="submit" :disabled="model.busy || !model.canRun">{{ model.busy ? 'Working it out…' : result ? 'Work it out again' : 'Work it out' }}</button>
      <p v-if="!model.canRun" class="picker-warning" role="status">Choose at least one import tariff.</p>
    </form>

    <p v-if="model.status === 'working'" class="status status-busy" role="status">
      <span class="spinner" aria-hidden="true"></span>Reading the month and Octopus's rates. This can take a minute…
    </p>
    <p v-else-if="model.status === 'planning'" class="status status-busy" role="status">
      <span class="spinner" aria-hidden="true"></span>Repriced figures are in. Planning the battery for each tariff: {{ model.plannedCount }} of {{ model.plannableCount }} done…
    </p>
    <p v-else-if="model.status === 'error'" class="status status-error" role="alert">
      {{ model.error }}
      <button class="link-btn" @click="model.run()">Try again</button>
    </p>
    <p v-else-if="model.status === 'idle'" class="status">Choose a month and work it out.</p>

    <template v-if="result">
      <p class="summary">
        {{ monthLabel(result.month) }}<template v-if="result.region"> in {{ result.regionName || 'region ' + result.region }} (region {{ result.region }}<template v-if="result.regionSource === 'tariff code'">, read from the house's tariff</template>)</template>
      </p>

      <div class="quality" :class="{ 'quality-gap': result.data && result.data.missingHours > 0 }">
        <p class="quality-line">{{ dataQualityText(result.data) }}</p>
        <details v-if="result.data && result.data.missingDays.length" class="missing">
          <summary>Which days</summary>
          <ul>
            <li v-for="day in result.data.missingDays" :key="day.date">{{ missingDayText(day) }}</li>
          </ul>
        </details>
      </div>

      <div class="table" aria-label="Cost of the month by tariff">
        <div class="row row-head">
          <span>Tariff</span>
          <span class="num">Repriced</span>
          <span class="num">Planned</span>
          <span class="num">Planned saving</span>
        </div>

        <div v-if="result.actual" class="row row-actual">
          <span class="name">
            What was paid
            <small>{{ result.actual.standingFrom ? 'Stored costs plus the ' + result.actual.standingFrom + ' standing charge' : 'Stored costs, no standing charge' }}</small>
          </span>
          <span class="num cell" data-label="Paid"><strong>{{ formatPounds(result.actual.cost.totalPence) }}</strong></span>
          <span class="num cell cell-empty" data-label="Planned">-</span>
          <span class="num cell cell-empty" data-label="Planned saving"></span>
        </div>

        <template v-for="row in model.table.rows" :key="row.id">
          <button
            class="row row-tariff"
            :class="{ 'row-current': row.current, 'row-unavailable': !row.available, 'row-open': openId === row.id }"
           
            :aria-expanded="openId === row.id"
            @click="openId = openId === row.id ? null : row.id"
          >
            <span class="name">
              <span>{{ row.name }}<span v-if="row.current" class="badge">Your tariff</span></span>
              <small v-if="row.available">{{ row.importProduct }} with {{ row.exportName }}</small>
              <small v-else class="reason">Not available: {{ row.reason }}</small>
            </span>
            <template v-if="row.available">
              <span class="num cell" data-label="Repriced">
                {{ formatPounds(row.repricedPence) }}
                <small v-if="row.repricedSaving != null" :class="savingClass(row.repricedSaving)">{{ savingText(row.repricedSaving) }}</small>
              </span>
              <span class="num cell" data-label="Planned">
                <template v-if="row.plannedPence != null">{{ formatPounds(row.plannedPence) }}</template>
                <span v-else-if="row.plannedReason" class="pending" :title="row.plannedReason">n/a</span>
                <span v-else class="pending">Planning…</span>
              </span>
              <span class="num cell" data-label="Planned saving">
                <template v-if="row.plannedSaving != null"><strong :class="savingClass(row.plannedSaving)">{{ savingText(row.plannedSaving) }}</strong></template>
                <span v-else-if="row.current" class="pending">your tariff</span>
              </span>
            </template>
          </button>

          <div v-if="openId === row.id && row.available" class="detail" role="region" :aria-label="row.name + ' in detail'">
            <p v-if="ratesSummary(row)" class="detail-rates">{{ ratesSummary(row) }}</p>
            <dl class="figures">
              <div>
                <dt>Repriced</dt>
                <dd>{{ formatPounds(row.repriced.importPence) }} import - {{ formatPounds(row.repriced.exportPence) }} export + {{ formatPounds(row.repriced.standingPence) }} standing charge</dd>
              </div>
              <div v-if="row.planned">
                <dt>Planned</dt>
                <dd>
                  {{ formatPounds(row.planned.importPence) }} import - {{ formatPounds(row.planned.exportPence) }} export + {{ formatPounds(row.planned.standingPence) }} standing charge
                  <template v-if="Math.round(row.planned.chargeAdjustmentPence) !== 0"> {{ row.planned.chargeAdjustmentPence < 0 ? '-' : '+' }} {{ formatPounds(Math.abs(row.planned.chargeAdjustmentPence)) }} for the battery's change in charge ({{ Math.round(row.planned.startChargePercent) }}% to {{ Math.round(row.planned.endChargePercent) }}%)</template>
                </dd>
              </div>
              <div v-if="row.carPence != null">
                <dt>The car</dt>
                <dd>{{ formatPounds(row.carPence) }} <span class="muted">({{ row.carFrom === 'planned' ? 'planned: charged in the cheapest half hours, between noon and noon' : 'repriced: charged when it was' }})</span></dd>
              </div>
              <div>
                <dt>Energy</dt>
                <dd>{{ Math.round((row.planned || row.repriced).importKwh) }} kWh imported, {{ Math.round((row.planned || row.repriced).exportKwh) }} kWh exported<template v-if="row.planned && row.planned.clippedKwh >= 0.5">, {{ Math.round(row.planned.clippedKwh) }} kWh of solar lost</template></dd>
              </div>
            </dl>

            <div v-if="hasDailyFigures(row)" class="chart-box" @chart-recreate="onChartRecreate">
              <p class="chart-title">Cost each day, with the standing charge</p>
              <Line :key="chartKey" :data="chartData(row)" :options="chartOptions" :plugins="[chartPixelRatioGuard]" />
            </div>

            <ul v-if="row.rules.length" class="rules">
              <li v-for="rule in row.rules" :key="rule">{{ rule }}</li>
            </ul>
          </div>
        </template>
      </div>

      <p v-if="model.check" class="check">
        Repricing the house's own tariff ({{ model.check.name }}) comes to {{ formatPounds(model.check.repricedPence) }} against {{ formatPounds(model.check.actualPence) }} actually paid
        ({{ model.check.percent }}). That is not a measured margin of error: this row's smart-charging hours are read from what was paid, so it is close by construction. The
        gap is netting inside each hour and the product version. Export, which that does not touch, is {{ formatPounds(model.check.exportRepricedPence) }} repriced against
        {{ formatPounds(model.check.exportActualPence) }} paid at the same rate: that difference is the netting alone.
      </p>

      <details class="notes">
        <summary>How these figures are made</summary>
        <ul>
          <li v-for="note in result.notes" :key="note">{{ note }}</li>
        </ul>
      </details>
    </template>
  </section>
</template>

<script setup>
import { computed, onMounted, ref } from 'vue'
import { useChartRecreation } from '../composables/useChartRecreation.js'
import { Line } from 'vue-chartjs'
import { CategoryScale, Chart as ChartJS, Legend, LineElement, LinearScale, PointElement, Tooltip } from 'chart.js'
import { chartPixelRatioGuard } from '../utils/chartPixelRatioGuard.js'
import {
  ALL_TARIFF_IDS,
  EXPORT_CHOICES,
  REGIONS,
  TARIFF_CHOICES,
  dailyChartData,
  dataQualityText,
  formatPounds,
  hasDailyFigures,
  missingDayText,
  monthLabel,
  ratesSummary,
  savingText,
  tariffChoiceSummary
} from '../utils/tariffWhatIf.js'

// The battery page's "Tariff what-if" panel (owner, 2026-12-02). Presentational: it shows the choices, what the app is doing and the
// table; the page owns the state (composables/useTariffWhatIf.js) and the SignalR connection. It is inline in the page, not a sheet,
// because a table needs the width. Tap a tariff for its daily chart and the rules that are listed rather than modelled.
// A chart whose canvas died is remounted on a new canvas (see chartPixelRatioGuard)
const { chartKey, onChartRecreate } = useChartRecreation()

const props = defineProps({
  // The state from useTariffWhatIf, as a reactive object.
  model: { type: Object, required: true }
})

defineEmits(['close'])

ChartJS.register(CategoryScale, LinearScale, PointElement, LineElement, Tooltip, Legend)

const result = computed(() => props.model.result)
const openId = ref(null)

// The tariff picker. Once an answer has come back the house's own tariff is known, and its chip is ticked and locked: the app prices it
// whatever was chosen (every saving is measured on it), so offering to untick it would promise something that does not happen.
const isOwn = id => result.value?.currentId === id
const isChosen = id => isOwn(id) || props.model.tariffs.includes(id)
function setChosen(id, on) {
  const others = props.model.tariffs.filter(t => t !== id)
  props.model.tariffs = ALL_TARIFF_IDS.filter(t => t === id ? on : others.includes(t))
}

const colors = ref({ text: '#666666', grid: 'rgba(128, 128, 128, 0.15)', actual: '#888888', repriced: '#1976d2', planned: '#2e7d32' })
onMounted(() => {
  const styles = getComputedStyle(document.documentElement)
  const read = (name, fallback) => styles.getPropertyValue(name).trim() || fallback
  colors.value = {
    text: read('--text-secondary', '#666666'),
    grid: 'rgba(128, 128, 128, 0.15)',
    actual: read('--text-secondary', '#888888'),
    repriced: read('--color-primary', '#1976d2'),
    planned: read('--color-success', '#2e7d32')
  }
})

function savingClass(saving) {
  if (saving == null || Math.round(Math.abs(saving)) === 0) return 'saving-same'
  return saving > 0 ? 'saving-good' : 'saving-bad'
}

function chartData(row) {
  const d = dailyChartData(row, result.value?.actual)
  const line = (label, data, color, extra = {}) => ({ label, data, borderColor: color, backgroundColor: color, pointRadius: 2, pointHoverRadius: 4, borderWidth: 2, tension: 0.2, spanGaps: false, ...extra })
  const sets = [line('Repriced', d.repriced, colors.value.repriced)]
  if (d.planned.some(v => v != null)) sets.push(line('Planned', d.planned, colors.value.planned))
  if (d.actual.some(v => v != null)) sets.push(line('What was paid', d.actual, colors.value.actual, { borderDash: [5, 4], pointRadius: 0 }))
  return { labels: d.labels, datasets: sets }
}

const chartOptions = computed(() => ({
  responsive: true,
  maintainAspectRatio: false,
  interaction: { mode: 'index', intersect: false },
  plugins: {
    legend: { position: 'bottom', labels: { color: colors.value.text, boxWidth: 14, usePointStyle: true } },
    tooltip: { callbacks: { title: items => (items.length ? `Day ${items[0].label}` : ''), label: item => `${item.dataset.label}: £${item.parsed.y.toFixed(2)}` } }
  },
  scales: {
    x: { ticks: { color: colors.value.text, maxTicksLimit: 10 }, grid: { color: colors.value.grid }, title: { display: true, text: 'Day of the month', color: colors.value.text } },
    y: { ticks: { color: colors.value.text, callback: v => `£${v}` }, grid: { color: colors.value.grid }, beginAtZero: true }
  }
}))
</script>

<style scoped>
.tariff-panel {
  box-sizing: border-box;
  width: min(100%, 980px);
  margin: 0.75rem auto;
  padding: 0.75rem 1rem 1rem;
  background: var(--bg-secondary);
  border: 1px solid var(--border-color);
  border-radius: 12px;
  color: var(--text-primary);
}

.panel-header {
  display: flex;
  flex-wrap: wrap;
  align-items: baseline;
  gap: 0.15rem 0.6rem;
  padding-right: 2rem;
  position: relative;
  margin-bottom: 0.6rem;
}

.panel-title {
  margin: 0;
  font-size: 1.05rem;
}

.panel-note {
  font-size: 0.75rem;
  color: var(--text-secondary);
}

.panel-close {
  position: absolute;
  top: -0.2rem;
  right: -0.25rem;
  width: 2.25rem;
  height: 2.25rem;
  border: none;
  background: none;
  font-size: 1.5rem;
  line-height: 1;
  color: var(--text-secondary);
  cursor: pointer;
}

.controls {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(10.5rem, 1fr));
  gap: 0.5rem 0.75rem;
  align-items: end;
  margin-bottom: 0.6rem;
}

.field {
  display: flex;
  flex-direction: column;
  gap: 0.15rem;
  min-width: 0;
}

.field-label {
  font-size: 0.75rem;
  font-weight: 600;
  color: var(--text-secondary);
}

.field select {
  min-height: 2.5rem;
  padding: 0.25rem 0.5rem;
  border: 1px solid var(--border-color);
  border-radius: 8px;
  background: var(--bg-tertiary);
  color: var(--text-primary);
  font-size: 0.9rem;
  min-width: 0;
}

.picker {
  grid-column: 1 / -1;
  border: 1px solid var(--border-color);
  border-radius: 8px;
  background: var(--bg-tertiary);
}

.picker summary {
  display: flex;
  flex-wrap: wrap;
  align-items: baseline;
  gap: 0.1rem 0.6rem;
  min-height: 2.5rem;
  box-sizing: border-box;
  padding: 0.4rem 0.6rem;
  cursor: pointer;
}

.picker-count {
  font-size: 0.9rem;
}

.chips {
  display: flex;
  flex-wrap: wrap;
  gap: 0.4rem;
  padding: 0 0.6rem 0.4rem;
}

.chip {
  display: inline-flex;
  align-items: center;
  gap: 0.35rem;
  min-height: 2.25rem;
  box-sizing: border-box;
  padding: 0.2rem 0.7rem 0.2rem 0.5rem;
  border: 1px solid var(--border-color);
  border-radius: 999px;
  background: var(--bg-secondary);
  font-size: 0.85rem;
  cursor: pointer;
}

.chip input {
  margin: 0;
}

.chip small {
  font-size: 0.65rem;
  font-weight: 600;
  color: var(--text-secondary);
}

.chip-on {
  border-color: var(--color-primary);
}

.chip-locked {
  cursor: default;
}

.picker-note {
  margin: 0;
  padding: 0 0.6rem 0.5rem;
  font-size: 0.75rem;
  color: var(--text-secondary);
}

.picker-warning {
  grid-column: 1 / -1;
  margin: 0;
  font-size: 0.8rem;
  color: var(--color-danger);
}

.run-btn {
  min-height: 2.5rem;
  padding: 0.25rem 1rem;
  border: none;
  border-radius: 8px;
  background: var(--color-primary);
  color: var(--text-header);
  font-size: 0.9rem;
  font-weight: 600;
  cursor: pointer;
}

.run-btn:disabled {
  opacity: 0.6;
  cursor: default;
}

.status {
  display: flex;
  align-items: center;
  gap: 0.5rem;
  margin: 0.4rem 0;
  font-size: 0.85rem;
  color: var(--text-secondary);
}

.status-error {
  color: var(--color-danger);
}

.link-btn {
  border: none;
  background: none;
  color: var(--color-primary);
  text-decoration: underline;
  font-size: inherit;
  min-height: 2.25rem;
  cursor: pointer;
}

.spinner {
  width: 0.9rem;
  height: 0.9rem;
  flex: none;
  border: 2px solid var(--border-color);
  border-top-color: var(--color-primary);
  border-radius: 50%;
  animation: spin 0.8s linear infinite;
}

@keyframes spin {
  to { transform: rotate(360deg); }
}

.summary {
  margin: 0.6rem 0 0.25rem;
  font-weight: 600;
  font-size: 0.95rem;
}

.quality {
  margin-bottom: 0.5rem;
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.quality-gap .quality-line {
  color: var(--color-warning);
}

.quality-line {
  margin: 0;
}

.missing summary {
  cursor: pointer;
  min-height: 1.75rem;
}

.missing ul {
  margin: 0.2rem 0 0;
  padding-left: 1.2rem;
  columns: 2;
}

.table {
  display: flex;
  flex-direction: column;
  border: 1px solid var(--border-color);
  border-radius: 10px;
  overflow: hidden;
}

.row {
  display: grid;
  grid-template-columns: minmax(0, 2.2fr) repeat(3, minmax(0, 1fr));
  gap: 0.25rem 0.75rem;
  align-items: center;
  box-sizing: border-box;
  width: 100%;
  padding: 0.55rem 0.75rem;
  border: none;
  border-top: 1px solid var(--border-color);
  background: transparent;
  color: inherit;
  font: inherit;
  text-align: left;
}

.row-head {
  border-top: none;
  background: var(--bg-tertiary);
  font-size: 0.75rem;
  font-weight: 600;
  color: var(--text-secondary);
}

.row-actual {
  background: var(--bg-tertiary);
}

.row-tariff {
  min-height: 3.25rem;
  cursor: pointer;
}

.row-tariff:hover,
.row-open {
  background: var(--hover-bg, var(--bg-tertiary));
}

.row-current .name {
  font-weight: 700;
}

.row-unavailable {
  opacity: 0.75;
}

.name {
  display: flex;
  flex-direction: column;
  gap: 0.1rem;
  min-width: 0;
  font-weight: 600;
  overflow-wrap: anywhere;
}

.name small {
  font-size: 0.7rem;
  font-weight: 400;
  color: var(--text-secondary);
}

.reason {
  color: var(--color-warning) !important;
}

.badge {
  display: inline-block;
  margin-left: 0.4rem;
  padding: 0.05rem 0.45rem;
  border-radius: 999px;
  background: var(--color-primary);
  color: var(--text-header);
  font-size: 0.65rem;
  font-weight: 600;
  vertical-align: middle;
}

.num {
  text-align: right;
  font-variant-numeric: tabular-nums;
}

.cell {
  display: flex;
  flex-direction: column;
  align-items: flex-end;
  gap: 0.05rem;
  font-size: 0.95rem;
}

.cell small {
  font-size: 0.7rem;
  color: var(--text-secondary);
}

.cell .saving-good,
.saving-good {
  color: var(--color-success);
}

.cell .saving-bad,
.saving-bad {
  color: var(--color-danger);
}

.cell .saving-same,
.saving-same {
  color: var(--text-secondary);
}

.pending {
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.detail {
  padding: 0.6rem 0.75rem 0.8rem;
  border-top: 1px solid var(--border-color);
  background: var(--bg-primary, transparent);
  font-size: 0.85rem;
}

.detail-rates {
  margin: 0 0 0.4rem;
  color: var(--text-secondary);
}

.figures {
  display: grid;
  gap: 0.35rem;
  margin: 0 0 0.6rem;
}

.figures div {
  display: grid;
  grid-template-columns: 5.5rem minmax(0, 1fr);
  gap: 0.5rem;
}

.figures dt {
  font-weight: 600;
  color: var(--text-secondary);
}

.figures dd {
  margin: 0;
  overflow-wrap: anywhere;
}

.muted {
  color: var(--text-secondary);
  font-size: 0.8rem;
}

.chart-box {
  height: 15rem;
  margin-bottom: 0.6rem;
  display: flex;
  flex-direction: column;
}

.chart-box > :last-child {
  flex: 1;
  min-height: 0;
}

.chart-title {
  margin: 0 0 0.25rem;
  font-size: 0.8rem;
  font-weight: 600;
  color: var(--text-secondary);
}

.rules {
  margin: 0;
  padding-left: 1.1rem;
  color: var(--text-secondary);
  font-size: 0.8rem;
}

.check {
  margin: 0.6rem 0 0;
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.notes {
  margin-top: 0.5rem;
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.notes summary {
  cursor: pointer;
  min-height: 2rem;
  display: flex;
  align-items: center;
  font-weight: 600;
}

.notes ul {
  margin: 0.2rem 0 0;
  padding-left: 1.1rem;
}

.notes li {
  margin-bottom: 0.3rem;
}

/* Phones: the table's columns become a card per tariff, each figure under its own label. */
@media (max-width: 640px) {
  .row-head {
    display: none;
  }

  .row {
    grid-template-columns: repeat(3, minmax(0, 1fr));
  }

  .row > .name {
    grid-column: 1 / -1;
  }

  .cell {
    align-items: flex-start;
    text-align: left;
  }

  .cell::before {
    content: attr(data-label);
    font-size: 0.65rem;
    font-weight: 600;
    color: var(--text-secondary);
  }

  .num {
    text-align: left;
  }

  .row-actual .cell-empty {
    display: none;
  }

  .missing ul {
    columns: 1;
  }

  .figures div {
    grid-template-columns: 1fr;
    gap: 0;
  }
}
</style>
