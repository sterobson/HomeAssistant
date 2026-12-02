<template>
  <section class="health" aria-label="Battery health">
    <header class="health-header">
      <h3 class="health-title">Battery health</h3>
      <button class="health-close" type="button" aria-label="Hide battery health" @click="$emit('close')">×</button>
    </header>

    <p v-if="state === 'loading'" class="health-message">Loading battery health…</p>
    <p v-else-if="state === 'failed'" class="health-message">
      Could not load battery health.
      <button class="health-retry" type="button" @click="load">Try again</button>
    </p>
    <p v-else-if="!summary" class="health-message">{{ sentence }}</p>

    <template v-else>
      <p class="health-sentence">{{ sentence }}</p>

      <div class="health-cards">
        <div class="health-card">
          <div class="health-card-label">Cycles to date</div>
          <div class="health-card-value">{{ cycles }}</div>
          <div class="health-card-note">{{ cyclesNote }}</div>
        </div>

        <div class="health-card">
          <div class="health-card-label">Round-trip efficiency</div>
          <div v-if="efficiency30" class="health-card-value">{{ efficiency30.percent }}</div>
          <div v-else-if="efficiencyAll" class="health-card-value">{{ efficiencyAll.percent }}</div>
          <div v-else class="health-card-value">–</div>
          <div class="health-card-note">{{ efficiencyNote }}</div>
          <div v-if="efficiencyShown" class="health-card-detail">{{ efficiencyShown.detail }}. Measured at the battery, not the meter.</div>
          <div v-if="efficiencyShown && efficiencyShown.approximate" class="health-card-detail">{{ efficiencyShown.approximate }}</div>
        </div>

        <div class="health-card health-card-wide">
          <div class="health-card-label">Throughput against the warranty</div>
          <template v-if="warranty">
            <div class="health-card-value">{{ warranty.label }} <span class="health-card-share">({{ warranty.shareLabel }})</span></div>
            <div class="health-bar" role="progressbar" aria-label="Warranty throughput used" aria-valuemin="0" aria-valuemax="100" :aria-valuenow="warranty.percent">
              <div class="health-bar-fill" :style="{ width: warranty.percent + '%' }"></div>
            </div>
            <div class="health-card-detail">{{ warranty.note }}</div>
          </template>
          <template v-else>
            <div class="health-card-value">{{ throughputText }}</div>
            <div class="health-card-detail">
              Add the warranty’s throughput limit in battery setup to see how far through it you are.
              {{ throughputNote }}
            </div>
          </template>
        </div>
      </div>

      <div class="health-chart-block">
        <h4 class="health-subtitle">Capacity estimate by month</h4>
        <p v-if="chart.months.length === 0" class="health-message">No months with enough swings yet.</p>
        <template v-else>
          <div ref="chartBox" class="health-chart-box">
          <svg class="health-chart" :width="W" :height="H" :viewBox="`0 0 ${W} ${H}`" role="img" :aria-label="chartLabel">
            <g class="grid">
              <g v-for="tick in chart.ticks" :key="tick">
                <line :x1="PAD.left" :x2="W - PAD.right" :y1="y(tick)" :y2="y(tick)" />
                <text :x="PAD.left - 6" :y="y(tick) + 4" text-anchor="end">{{ tick }}</text>
              </g>
            </g>
            <line v-if="chart.baseline" class="baseline" :x1="PAD.left" :x2="W - PAD.right" :y1="y(chart.baseline)" :y2="y(chart.baseline)" />

            <polyline v-if="line('charge')" class="line charge" :points="line('charge')" />
            <polyline v-if="line('discharge')" class="line discharge" :points="line('discharge')" />

            <g v-for="(m, i) in chart.months" :key="m.month">
              <text class="x-label" :x="x(i)" :y="H - 8" text-anchor="middle">{{ m.label }}</text>
              <circle v-if="m.charge" class="dot charge" :cx="x(i)" :cy="y(m.charge.median)" r="2.5" />
              <circle v-if="m.discharge" class="dot discharge" :cx="x(i)" :cy="y(m.discharge.median)" r="2.5" />
              <g v-if="m.stored" class="stored">
                <line class="bar" :x1="x(i)" :x2="x(i)" :y1="y(m.stored.low)" :y2="y(m.stored.high)" />
                <line class="cap" :x1="x(i) - 5" :x2="x(i) + 5" :y1="y(m.stored.low)" :y2="y(m.stored.low)" />
                <line class="cap" :x1="x(i) - 5" :x2="x(i) + 5" :y1="y(m.stored.high)" :y2="y(m.stored.high)" />
                <circle class="dot" :cx="x(i)" :cy="y(m.stored.median)" r="4" />
              </g>
            </g>
            <text class="axis-label" x="4" :y="PAD.top - 4">kWh</text>
          </svg>
          </div>

          <ul class="health-legend" aria-hidden="true">
            <li><span class="swatch stored"></span>Stored energy, with the middle half of swings</li>
            <li><span class="swatch charge"></span>Charging, per 100%</li>
            <li><span class="swatch discharge"></span>Discharging, per 100%</li>
            <li v-if="chart.baseline"><span class="swatch baseline"></span>Usable capacity in settings ({{ chart.baseline.toFixed(1) }} kWh)</li>
          </ul>
        </template>

        <p class="health-note">{{ chargeText }}</p>
        <p class="health-note">{{ dischargeText }}</p>
        <p class="health-note">
          Charging and discharging read differently because the battery’s percentage is not the same function of the energy
          stored in both directions, and some energy is lost each way. They are never averaged together as samples. The stored
          energy is their geometric mean, which assumes the same share is lost charging and discharging, so treat it as an
          estimate, and watch its trend more than its level.
        </p>
        <p v-if="inverterHealth" class="health-note">
          The inverter reports its own state of health as {{ inverterHealth }}.
        </p>
      </div>

      <p class="health-note health-foot">{{ note }}</p>
    </template>
  </section>
</template>

<script setup>
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { batteryHealthApi } from '../services/batteryHealthApi.js'
import {
  healthSentence, cyclesText, warrantyBar, efficiencyView, directionSentence, trendChart, dataNote, dayLabel,
  formatThroughput, formatPercent
} from '../utils/batteryHealth.js'

// The "Battery health" section of the battery page (2026-12-02). Fetches once when it opens; all the figures are worked out
// by the house app and the Functions app, and utils/batteryHealth.js words and lays them out.
defineEmits(['close'])

const state = ref('loading')
const summary = ref(null)

async function load() {
  state.value = 'loading'
  try {
    const response = await batteryHealthApi.get()
    summary.value = (response && response.summary) || null
    state.value = 'ready'
  } catch {
    state.value = 'failed'
  }
}

// The drawing is made as wide as the box it sits in, so its text keeps its real size on a phone as well as on a desktop
const chartBox = ref(null)
const boxWidth = ref(640)
let observer = null

onMounted(() => {
  load()
  if (typeof ResizeObserver !== 'undefined') {
    observer = new ResizeObserver((entries) => {
      const width = Math.floor(entries[0].contentRect.width)
      if (width > 0) boxWidth.value = width
    })
    // The box exists once the figures have loaded
    watch(chartBox, (box) => { if (box) observer.observe(box) }, { immediate: true })
  }
})

onBeforeUnmount(() => { if (observer) observer.disconnect() })

const sentence = computed(() => healthSentence(summary.value))
const cycles = computed(() => cyclesText(summary.value && summary.value.cyclesTotal))
const cyclesNote = computed(() => {
  const s = summary.value
  if (!s) return ''
  const against = s.usableCapacityKwh ? ` of ${s.usableCapacityKwh.toFixed(1)} kWh` : ''
  return s.throughputSource === 'inverter-counter'
    ? `Full cycles${against}, from the inverter’s lifetime counter.`
    : `Full cycles${against}, counted from ${dayLabel(s.firstDay)}.`
})
const efficiency30 = computed(() => efficiencyView(summary.value && summary.value.efficiencyLast30Days))
const efficiencyAll = computed(() => efficiencyView(summary.value && summary.value.efficiencyAllTime))
const efficiencyShown = computed(() => efficiency30.value || efficiencyAll.value)
const efficiencyNote = computed(() => {
  if (efficiency30.value && efficiencyAll.value) return `Last 30 days. ${efficiencyAll.value.percent} over all days.`
  if (efficiency30.value) return 'Last 30 days.'
  if (efficiencyAll.value) return 'Over all days so far.'
  return 'Not enough days with enough energy yet.'
})
const warranty = computed(() => warrantyBar(summary.value))
const throughputText = computed(() => (summary.value ? formatThroughput(summary.value.throughputKwh) : ''))
const throughputNote = computed(() => {
  const s = summary.value
  if (!s) return ''
  return s.throughputSource === 'inverter-counter' ? 'From the inverter’s own lifetime counter.' : `Counted from ${dayLabel(s.throughputSince)}; the battery may be older.`
})
const chart = computed(() => trendChart(summary.value))
const chargeText = computed(() => directionSentence('Charging', summary.value && summary.value.capacity.charge))
const dischargeText = computed(() => directionSentence('Discharging', summary.value && summary.value.capacity.discharge))
const note = computed(() => dataNote(summary.value))
const inverterHealth = computed(() => {
  const s = summary.value
  return s && s.inverterStateOfHealthPercent != null ? formatPercent(s.inverterStateOfHealthPercent, 0) : ''
})

// Chart geometry: a fixed drawing that scales to the width it is given
const W = computed(() => Math.max(280, Math.min(boxWidth.value, 760)))
const H = computed(() => (W.value < 500 ? 230 : 270))
const PAD = { left: 34, right: 10, top: 22, bottom: 28 }

function x(index) {
  const count = chart.value.months.length
  if (count <= 1) return (PAD.left + W.value - PAD.right) / 2
  return PAD.left + ((W.value - PAD.left - PAD.right) * (index + 0.5)) / count
}

function y(value) {
  const { yMin, yMax } = chart.value
  return PAD.top + (H.value - PAD.top - PAD.bottom) * (1 - (value - yMin) / (yMax - yMin || 1))
}

// A line through the months that have a value, as SVG points; null when fewer than two (a lone dot needs no line)
function line(key) {
  const points = chart.value.months
    .map((m, i) => (m[key] ? `${x(i).toFixed(1)},${y(m[key].median).toFixed(1)}` : null))
    .filter(Boolean)
  return points.length >= 2 ? points.join(' ') : null
}

const chartLabel = computed(() => {
  const months = chart.value.months.filter((m) => m.stored)
  if (months.length === 0) return 'Capacity estimate by month, no complete months yet'
  const last = months[months.length - 1]
  return `Capacity estimate by month: ${months.length} months, the latest ${last.stored.median.toFixed(1)} kilowatt-hours, between ${last.stored.low.toFixed(1)} and ${last.stored.high.toFixed(1)}`
})
</script>

<style scoped>
.health {
  flex-shrink: 0;
  margin: 0.5rem 0.5rem 1rem;
  padding: 0.5rem 0.75rem 0.85rem;
  background: var(--bg-secondary, var(--bg-tertiary));
  border: 1px solid var(--border-color);
  border-radius: 8px;
  color: var(--text-primary);
}

.health-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 0.5rem;
}

.health-title {
  margin: 0;
  font-size: 1rem;
}

.health-close {
  background: none;
  border: none;
  color: var(--text-secondary);
  font-size: 1.4rem;
  line-height: 1;
  padding: 0.25rem 0.5rem;
  min-width: 44px;
  min-height: 44px;
  cursor: pointer;
}

.health-message {
  margin: 0.35rem 0 0;
  font-size: 0.85rem;
  color: var(--text-secondary);
}

.health-retry {
  margin-left: 0.5rem;
  min-height: 44px;
  padding: 0 0.75rem;
  background: var(--btn-secondary-bg);
  color: var(--text-primary);
  border: none;
  border-radius: 6px;
  cursor: pointer;
}

.health-sentence {
  margin: 0.25rem 0 0.75rem;
  font-size: 0.95rem;
  font-weight: 600;
  line-height: 1.35;
}

.health-cards {
  display: grid;
  grid-template-columns: 1fr;
  gap: 0.6rem;
}

.health-card {
  padding: 0.6rem 0.75rem;
  background: var(--bg-tertiary);
  border: 1px solid var(--border-color);
  border-radius: 6px;
  min-width: 0;
}

.health-card-label {
  font-size: 0.75rem;
  color: var(--text-secondary);
}

.health-card-value {
  margin-top: 0.1rem;
  font-size: 1.5rem;
  font-weight: 700;
  line-height: 1.2;
}

.health-card-share {
  font-size: 0.95rem;
  font-weight: 500;
  color: var(--text-secondary);
}

.health-card-note,
.health-card-detail,
.health-note {
  font-size: 0.75rem;
  color: var(--text-secondary);
  line-height: 1.4;
}

.health-card-note {
  margin-top: 0.1rem;
}

.health-card-detail {
  margin-top: 0.3rem;
}

.health-bar {
  height: 12px;
  margin-top: 0.4rem;
  background: var(--border-color);
  border-radius: 6px;
  overflow: hidden;
}

.health-bar-fill {
  height: 100%;
  min-width: 2px;
  background: var(--color-primary);
  border-radius: 6px;
}

.health-chart-block {
  margin-top: 0.9rem;
}

.health-subtitle {
  margin: 0 0 0.3rem;
  font-size: 0.9rem;
}

.health-chart {
  display: block;
}

.health-chart-box {
  width: 100%;
  max-width: 760px;
}

.health-chart .grid line {
  stroke: var(--border-color);
  stroke-width: 1;
}

.health-chart text {
  fill: var(--text-secondary);
  font-size: 11px;
}

.health-chart .baseline {
  stroke: var(--text-tertiary);
  stroke-width: 1;
  stroke-dasharray: 4 3;
}


.health-chart .line {
  fill: none;
  stroke-width: 1.5;
  opacity: 0.75;
}

.health-chart .line {
  fill: none;
}

.health-chart .line.charge {
  stroke: var(--color-success);
}

.health-chart .line.discharge {
  stroke: var(--color-warning);
}

.health-chart .dot.charge {
  fill: var(--color-success);
}

.health-chart .dot.discharge {
  fill: var(--color-warning);
}

.health-chart .stored .bar,
.health-chart .stored .cap {
  stroke: var(--color-primary);
  stroke-width: 2;
}

.health-chart .stored .dot {
  fill: var(--color-primary);
  stroke: var(--bg-secondary);
  stroke-width: 1.5;
}

.health-legend {
  display: flex;
  flex-wrap: wrap;
  gap: 0.2rem 1rem;
  margin: 0.3rem 0 0.4rem;
  padding: 0;
  list-style: none;
  font-size: 0.75rem;
  color: var(--text-secondary);
}

.health-legend .swatch {
  display: inline-block;
  width: 10px;
  height: 10px;
  margin-right: 0.35rem;
  border-radius: 50%;
}

.health-legend .stored { background: var(--color-primary); }
.health-legend .charge { background: var(--color-success); }
.health-legend .discharge { background: var(--color-warning); }

.health-legend .swatch.baseline {
  width: 14px;
  height: 0;
  border-radius: 0;
  background: none;
  border-top: 2px dashed var(--text-tertiary);
  vertical-align: middle;
}

.health-note {
  margin: 0.35rem 0 0;
}

.health-foot {
  margin-top: 0.75rem;
}

@media (min-width: 700px) {
  .health-cards {
    grid-template-columns: 1fr 1fr;
  }

  .health-card-wide {
    grid-column: 1 / -1;
  }
}
</style>
