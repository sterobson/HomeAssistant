<template>
  <section class="outlook" aria-label="Next 7 days">
    <header class="outlook-header">
      <h3 class="outlook-title">Next 7 days</h3>
      <span class="outlook-note">{{ weatherPlaceSentence(weather) }} average use, prices and your battery rules. {{ carNote }}<template v-if="boostIncluded">{{ ' ' + boostNote }}</template><template v-if="isBars"> Today is what is left of it.</template> Tap a day to show it above.</span>
    </header>
    <div class="outlook-chart" @chart-recreate="onChartRecreate">
      <Line v-if="!isBars" ref="lineChart" :key="`line-${chartKey}`" :data="chartData" :options="chartOptions" :plugins="[outlookBackdropPlugin]" />
      <Bar v-else :key="`bar-${chartKey}`" :data="barData" :options="barOptions" />
    </div>
    <ul v-if="mode === 'battery'" class="outlook-legend">
      <li><span class="swatch swatch-battery" aria-hidden="true"></span>Predicted battery %</li>
      <li><span class="swatch swatch-solar" aria-hidden="true"></span>Forecast solar</li>
      <li v-if="hasPublishedCheap"><span class="swatch-box swatch-cheap" aria-hidden="true"></span>Cheap rate</li>
      <li v-if="hasAssumedCheap"><span class="swatch-box swatch-cheap swatch-cheap-assumed" aria-hidden="true"></span>Cheap rate, assumed (repeats the last published day)</li>
      <li v-if="model.bands.length > 0"><span class="swatch swatch-vpp" aria-hidden="true"></span>VPP event</li>
      <li v-if="sessionLegend"><span class="swatch swatch-session" aria-hidden="true"></span>{{ sessionLegend }}</li>
      <li v-if="model.boostBands.length > 0"><span class="swatch swatch-boost" aria-hidden="true"></span>{{ PLANNED_USAGE_LABEL }}</li>
    </ul>
    <ul v-else-if="mode === 'energy'" class="outlook-legend">
      <li v-for="item in energySeries" :key="item.label"><span class="swatch-box" :style="{ background: item.fill, borderColor: item.border }" aria-hidden="true"></span>{{ item.label }}</li>
    </ul>
    <ul v-else class="outlook-legend">
      <li><span class="swatch-box" :style="{ background: COST_FILL, borderColor: COST_BORDER }" aria-hidden="true"></span>Predicted net cost</li>
      <li><span class="swatch-box" :style="{ background: INCOME_FILL, borderColor: INCOME_BORDER }" aria-hidden="true"></span>Predicted net income</li>
    </ul>
  </section>
</template>

<script setup>
import { computed, onMounted, ref, watch } from 'vue'
import { useChartRecreation } from '../composables/useChartRecreation.js'
import { Bar, Line } from 'vue-chartjs'
import {
  Chart as ChartJS,
  CategoryScale,
  LinearScale,
  PointElement,
  LineElement,
  BarElement,
  Title,
  Tooltip,
  Filler
} from 'chart.js'
import { useFormatting } from '../composables/useFormatting.js'
import { dailyTotalsTooltipLines, outlookTooltipLines } from '../utils/projection.js'
import { chartSizeDiagnostics } from '../utils/chartDiagnostics.js'
import { chartPixelRatioGuard } from '../utils/chartPixelRatioGuard.js'
import { registerChartTooltip, sharedTooltip } from '../utils/chartTooltip.js'
import { PLANNED_USAGE_LABEL, PLANNED_USAGE_WORD } from '../utils/boostWord.js'
import { sessionName } from '../utils/octoplusSessions.js'
import { weatherPlaceSentence } from '../utils/weatherPlace.js'

ChartJS.register(CategoryScale, LinearScale, PointElement, LineElement, BarElement, Title, Tooltip, Filler, chartSizeDiagnostics, chartPixelRatioGuard)
registerChartTooltip()

// The "Next 7 days" overview (owner, 2026-12-02): the projection from now to the end of the seventh day after today on
// one compact chart. `model` is utils/projection.js → outlookModel. Everything on it is a prediction, so the battery %
// is dashed and the solar a faint area, as on the day charts. It follows the chart above (owner, 2026-12-02): with the
// battery % chart it is that line; with the hourly energy chart it is one bar per day of the energy by type, and with
// the hourly cost chart one bar per day of the net cost (`days`, from utils/projection.js → dailyProjectionTotals).
const emit = defineEmits(['select-day'])

// A chart whose canvas died is remounted on a new canvas (see chartPixelRatioGuard)
const { chartKey, onChartRecreate } = useChartRecreation()

const props = defineProps({
  model: { type: Object, required: true },
  // Where the weather forecast was for (utils/weatherPlace.js), null when not reported
  weather: { type: Object, default: null },
  // 'battery' | 'energy' | 'cost'
  mode: { type: String, default: 'battery' },
  days: { type: Array, default: () => [] },
  // The day shown above, 'YYYY-MM-DD': lightly shaded here so the two charts can be read together
  dateKey: { type: String, default: '' },
  // The cheap-rate stretches of every day (utils/assumedPricing.js → priceBandsForDays); `assumed` ones repeat the last
  // published day's pattern, as the planner does, because Octopus has not published rates that far ahead.
  // Octopus's planned smart charges still to come are in it too, as cheap as any other (utils/dispatchPrices.js cheapBandsWithDispatches)
  priceBands: { type: Array, default: () => [] }
})

// The bands are painted by the backdrop plugin when the chart draws, and a change to them alone (a smart charge moved or
// cancelled) is not a change to the chart's data, so ask it to draw again
const lineChart = ref(null)
watch(() => [props.priceBands, props.model.sessionBands], () => lineChart.value?.chart?.update('none'), { deep: true })

// One legend entry for the Octoplus sessions on the axis, which share a colour: "Power Down, Power Up (paler: not joined)"
const sessionLegend = computed(() => {
  const bands = props.model.sessionBands || []
  const names = [...new Set(bands.map(b => sessionName(b.kind)))].join(', ')
  return names && bands.some(b => !b.joined) ? `${names} (paler: not joined)` : names
})

const { formatTimeDisplay, currentTimeFormat } = useFormatting()

const themeColors = ref({
  textSecondary: '#666666',
  textPrimary: '#000000',
  bgTertiary: '#f5f5f5',
  borderColor: '#e0e0e0',
  vppExport: '#f39c12',
  vppImport: '#42a5f5',
  octoplus: '#e0529c'
})

onMounted(() => {
  const styles = getComputedStyle(document.documentElement)
  const read = (name, fallback) => styles.getPropertyValue(name).trim() || fallback
  themeColors.value = {
    textSecondary: read('--text-secondary', '#666666'),
    textPrimary: read('--text-primary', '#000000'),
    bgTertiary: read('--bg-tertiary', '#f5f5f5'),
    borderColor: read('--border-color', '#e0e0e0'),
    vppExport: read('--color-warning', '#f39c12'),
    vppImport: read('--color-primary', '#42a5f5'),
    octoplus: read('--color-octoplus', '#e0529c')
  }
})

// The owner's planned usage is marked in pink, as on the day chart.
const BOOST_COLOUR = '#e84393'
// The cheap-rate window: the green of the export price line on the day chart.
const CHEAP_COLOUR = '#27ae60'

// Same blue as the battery % line on the day chart, dashed and lighter; the solar yellow of its energy bars.
const BATTERY_COLOUR = 'rgba(52, 152, 219, 0.85)'
const SOLAR_COLOUR = 'rgba(241, 196, 15, 0.85)'

const withAlpha = (colour, alpha) => {
  const match = /^#([0-9a-f]{6})$/i.exec(colour)
  if (!match) return colour
  const n = parseInt(match[1], 16)
  return `rgba(${(n >> 16) & 255}, ${(n >> 8) & 255}, ${n & 255}, ${alpha})`
}

const chartData = computed(() => ({
  datasets: [
    {
      label: 'Predicted battery %',
      data: props.model.battery,
      borderColor: BATTERY_COLOUR,
      backgroundColor: BATTERY_COLOUR,
      borderWidth: 2,
      borderDash: [6, 4],
      pointRadius: 0,
      pointHoverRadius: 4,
      pointHitRadius: 12,
      fill: false,
      tension: 0,
      yAxisID: 'yCharge',
      order: 1
    },
    {
      label: 'Forecast solar',
      data: props.model.solar,
      borderColor: 'rgba(241, 196, 15, 0.6)',
      backgroundColor: 'rgba(241, 196, 15, 0.16)',
      borderWidth: 1,
      pointRadius: 0,
      pointHoverRadius: 0,
      pointHitRadius: 12,
      fill: 'origin',
      tension: 0.3,
      yAxisID: 'ySolar',
      order: 2
    }
  ]
}))

// Behind the lines: the shown day, the VPP event bands, and a line at each midnight.
const outlookBackdropPlugin = {
  id: 'outlookBackdrop',
  beforeDatasetsDraw(chart) {
    const { ctx, chartArea, scales } = chart
    if (!chartArea || !scales.x) return
    const x = scales.x
    const clampX = ms => Math.min(chartArea.right, Math.max(chartArea.left, x.getPixelForValue(ms)))
    ctx.save()
    ctx.beginPath()
    ctx.rect(chartArea.left, chartArea.top, chartArea.right - chartArea.left, chartArea.bottom - chartArea.top)
    ctx.clip()

    const shown = props.model.days.find(d => d.key === props.dateKey)
    if (shown) {
      const left = clampX(shown.startMs)
      const right = clampX(shown.startMs + 24 * 3600000)
      ctx.fillStyle = withAlpha(themeColors.value.textSecondary, 0.07)
      ctx.fillRect(left, chartArea.top, Math.max(0, right - left), chartArea.bottom - chartArea.top)
    }

    // The cheap rate, behind everything else: solid for the days Octopus has published, fainter and dashed along the top for
    // the days that repeat the pattern
    for (const band of props.priceBands) {
      const left = clampX(band.startMs)
      const right = clampX(band.endMs)
      if (right <= left) continue
      ctx.fillStyle = withAlpha(CHEAP_COLOUR, band.assumed ? 0.1 : 0.2)
      ctx.fillRect(left, chartArea.top, right - left, chartArea.bottom - chartArea.top)
      if (band.assumed) {
        ctx.save()
        ctx.strokeStyle = withAlpha(CHEAP_COLOUR, 0.7)
        ctx.lineWidth = 2
        ctx.setLineDash([3, 3])
        ctx.beginPath()
        ctx.moveTo(left, chartArea.top + 1)
        ctx.lineTo(right, chartArea.top + 1)
        ctx.stroke()
        ctx.restore()
      }
    }

    for (const band of props.model.boostBands || []) {
      const left = clampX(band.startMs)
      const right = Math.max(left + 3, clampX(band.endMs))
      ctx.fillStyle = withAlpha(BOOST_COLOUR, 0.28)
      ctx.fillRect(left, chartArea.top, right - left, chartArea.bottom - chartArea.top)
    }

    // Octoplus sessions: pink, paler when only offered
    for (const band of props.model.sessionBands || []) {
      const left = clampX(band.startMs)
      const right = Math.max(left + 3, clampX(band.endMs))
      ctx.fillStyle = withAlpha(themeColors.value.octoplus, band.joined ? 0.45 : 0.18)
      ctx.fillRect(left, chartArea.top, right - left, chartArea.bottom - chartArea.top)
    }

    for (const band of props.model.bands) {
      const colour = band.direction === 'import' ? themeColors.value.vppImport : themeColors.value.vppExport
      const left = clampX(band.startMs)
      // An event is often an hour on a week-wide axis: never narrower than a few pixels
      const right = Math.max(left + 3, clampX(band.endMs))
      ctx.fillStyle = withAlpha(colour, band.optedOut ? 0.12 : 0.3)
      ctx.fillRect(left, chartArea.top, right - left, chartArea.bottom - chartArea.top)
    }

    ctx.strokeStyle = withAlpha(themeColors.value.textSecondary, 0.35)
    ctx.lineWidth = 1
    for (const day of props.model.days) {
      if (day.startMs <= props.model.startMs) continue
      const px = Math.round(x.getPixelForValue(day.startMs)) + 0.5
      ctx.beginPath()
      ctx.moveTo(px, chartArea.top)
      ctx.lineTo(px, chartArea.bottom)
      ctx.stroke()
    }
    ctx.restore()
  }
}

const isBars = computed(() => props.mode === 'energy' || props.mode === 'cost')

const hasPublishedCheap = computed(() => props.priceBands.some(b => !b.assumed))
const hasAssumedCheap = computed(() => props.priceBands.some(b => b.assumed))

// Whether the car is in the prediction (the projection carries `carKwh` only where the owner has set expected car
// charging windows, see the "Expected car charging" editor).
const carIncluded = computed(() => props.model.carKwh > 0)
const carNote = computed(() =>
  carIncluded.value
    ? "Includes the car, from the charging you've set. A charge Octopus has planned is included too."
    : "Doesn't include the car.")

// The energy types, with the colours and names of the energy chart: solar, import and discharge above the axis, house,
// export and charge below it. Predictions are a lighter fill with a dashed outline.
const ENERGY_SERIES = [
  { label: 'Solar', field: 'solarKwh', sign: 1, fill: 'rgba(241, 196, 15, 0.3)', border: '#f1c40f' },
  { label: 'House', field: 'houseKwh', sign: -1, fill: 'rgba(155, 89, 182, 0.3)', border: '#9b59b6' },
  { label: 'Import', field: 'importKwh', sign: 1, fill: 'rgba(231, 76, 60, 0.3)', border: '#e74c3c' },
  { label: 'Export', field: 'exportKwh', sign: -1, fill: 'rgba(39, 174, 96, 0.3)', border: '#27ae60' },
  { label: 'Discharge', field: 'dischargeKwh', sign: 1, fill: 'rgba(230, 126, 34, 0.3)', border: '#e67e22' },
  { label: 'Charge', field: 'chargeKwh', sign: -1, fill: 'rgba(52, 152, 219, 0.3)', border: '#3498db' }
]
// The owner's expected car charging is part of use, so it stacks with the house below the axis, in teal, and only appears
// when some is predicted. The house bar is then the house without the car (dailyProjectionTotals).
const CAR_SERIES = { label: 'Car', field: 'carKwh', sign: -1, fill: 'rgba(26, 188, 156, 0.3)', border: '#1abc9c' }
const energySeries = computed(() => {
  const list = [...ENERGY_SERIES]
  let at = list.findIndex(s => s.field === 'houseKwh') + 1
  if (carIncluded.value) list.splice(at++, 0, CAR_SERIES)
  if (boostIncluded.value) list.splice(at, 0, { ...BOOST_SERIES, label: PLANNED_USAGE_LABEL })
  return list
})
// Likewise the owner's planned usage (extra use they said they'd have): part of use, so stacked with the house below the axis,
// in pink, and only there when the projection holds some. The house bar is then the house without them.
const BOOST_SERIES = { label: PLANNED_USAGE_LABEL, field: 'boostKwh', sign: -1, fill: 'rgba(232, 67, 147, 0.3)', border: BOOST_COLOUR }
const boostIncluded = computed(() => props.model.boostKwh > 0)
const boostNote = computed(() => `Includes your ${PLANNED_USAGE_WORD}.`)
const COST_FILL = 'rgba(231, 76, 60, 0.3)'
const COST_BORDER = '#e74c3c'
const INCOME_FILL = 'rgba(39, 174, 96, 0.3)'
const INCOME_BORDER = '#27ae60'

const barData = computed(() => {
  const labels = props.days.map(d => d.label)
  if (props.mode === 'energy') {
    return {
      labels,
      datasets: energySeries.value.map(series => ({
        label: series.label,
        data: props.days.map(d => series.sign * d[series.field]),
        backgroundColor: series.fill,
        borderColor: series.border,
        borderWidth: 1.5,
        borderDash: [4, 3],
        stack: 'energy'
      }))
    }
  }
  // Cost: pounds, positive a cost; red for a cost and green for income, as the cost chart
  const values = props.days.map(d => d.costPence / 100)
  return {
    labels,
    datasets: [{
      label: 'Predicted net cost',
      data: values,
      backgroundColor: values.map(v => (v >= 0 ? COST_FILL : INCOME_FILL)),
      borderColor: values.map(v => (v >= 0 ? COST_BORDER : INCOME_BORDER)),
      borderWidth: 1.5,
      borderDash: [4, 3]
    }]
  }
})

// Tapping the overview picks the day under the pointer, for the chart above
function pickDayFromLine(event, elements, chart) {
  const x = chart.scales.x.getValueForPixel(event.x)
  if (!Number.isFinite(x)) return
  const days = props.model.days
  for (let i = days.length - 1; i >= 0; i--) {
    if (x >= days[i].startMs) {
      emit('select-day', days[i].key)
      return
    }
  }
  if (days.length > 0) emit('select-day', days[0].key)
}

function pickDayFromBars(event, elements, chart) {
  const index = chart.scales.x.getValueForPixel(event.x)
  const day = props.days[Math.round(index)]
  if (day) emit('select-day', day.key)
}

const barOptions = computed(() => {
  void currentTimeFormat.value
  const isEnergy = props.mode === 'energy'
  return {
    responsive: true,
    maintainAspectRatio: false,
    onClick: pickDayFromBars,
    interaction: { mode: 'index', intersect: false },
    plugins: {
      legend: { display: false },
      tooltip: {
        ...sharedTooltip,
        displayColors: false,
        callbacks: {
          title: items => (items.length ? dailyTotalsTooltipLines(props.days[items[0].dataIndex], props.mode)[0] || '' : ''),
          // One block of lines for the day, on its first row only
          label: context => (context.datasetIndex === 0 ? dailyTotalsTooltipLines(props.days[context.dataIndex], props.mode).slice(1) : [])
        }
      }
    },
    scales: {
      x: {
        stacked: isEnergy,
        grid: { display: false },
        border: { color: themeColors.value.borderColor },
        ticks: { color: themeColors.value.textSecondary, maxRotation: 0, autoSkip: false, font: { size: window.innerWidth <= 600 ? 9 : 11 } }
      },
      y: {
        stacked: isEnergy,
        grid: { color: withAlpha(themeColors.value.textSecondary, 0.15) },
        border: { display: false },
        ticks: {
          color: themeColors.value.textSecondary,
          font: { size: 10 },
          callback: value => (isEnergy ? `${Math.abs(value)}` : `£${Number(value).toFixed(2)}`)
        },
        title: { display: isEnergy, text: 'kWh', color: themeColors.value.textSecondary, font: { size: 10 } }
      }
    }
  }
})

const chartOptions = computed(() => {
  // Read so the chart redraws when the time format changes
  void currentTimeFormat.value
  const days = props.model.days
  const solarMax = Math.max(1, Math.ceil(props.model.maxSolarKwh * 1.15))
  return {
    responsive: true,
    maintainAspectRatio: false,
    onClick: pickDayFromLine,
    interaction: { mode: 'nearest', axis: 'x', intersect: false },
    plugins: {
      legend: { display: false },
      tooltip: {
        ...sharedTooltip,
        displayColors: false,
        callbacks: {
          title: items => (items.length ? outlookTooltipLines(items[0].raw, formatTimeDisplay)[0] || '' : ''),
          label: context => outlookTooltipLines(context.raw, formatTimeDisplay).slice(1)
        }
      }
    },
    scales: {
      x: {
        type: 'linear',
        min: props.model.startMs,
        max: props.model.endMs,
        grid: { display: false },
        border: { color: themeColors.value.borderColor },
        afterBuildTicks(axis) {
          axis.ticks = days.map(d => ({ value: d.middayMs }))
        },
        ticks: {
          color: themeColors.value.textSecondary,
          maxRotation: 0,
          autoSkip: false,
          font: { size: window.innerWidth <= 600 ? 9 : 11 },
          callback: value => (days.find(d => d.middayMs === value) || {}).label || ''
        }
      },
      yCharge: {
        type: 'linear',
        position: 'left',
        min: 0,
        max: 100,
        grid: { color: withAlpha(themeColors.value.textSecondary, 0.15) },
        border: { display: false },
        ticks: {
          color: themeColors.value.textSecondary,
          stepSize: 25,
          font: { size: 10 },
          callback: value => `${value}%`
        }
      },
      ySolar: {
        type: 'linear',
        position: 'right',
        min: 0,
        max: solarMax,
        display: false
      }
    }
  }
})
</script>

<style scoped>
.outlook {
  flex-shrink: 0;
  margin: 0.5rem 0.5rem 2rem;
  padding: 0.5rem 0.75rem 0.75rem;
  background: var(--bg-secondary, var(--bg-tertiary));
  border: 1px solid var(--border-color);
  border-radius: 8px;
}

.outlook-header {
  display: flex;
  flex-wrap: wrap;
  align-items: baseline;
  gap: 0.25rem 0.75rem;
  margin-bottom: 0.25rem;
}

.outlook-title {
  margin: 0;
  font-size: 0.95rem;
  color: var(--text-primary);
}

.outlook-note {
  font-size: 0.75rem;
  color: var(--text-secondary);
}

.outlook-chart {
  position: relative;
  height: 200px;
  cursor: pointer;
}

.outlook-legend {
  display: flex;
  flex-wrap: wrap;
  justify-content: center;
  gap: 0.25rem 1rem;
  margin: 0.35rem 0 0;
  padding: 0;
  list-style: none;
  font-size: 0.75rem;
  color: var(--text-primary);
}

.outlook-legend li {
  display: inline-flex;
  align-items: center;
  gap: 0.35rem;
}

.swatch {
  display: inline-block;
  width: 22px;
  height: 0;
  border-top: 2px dashed rgba(52, 152, 219, 0.85);
}

.swatch-box {
  display: inline-block;
  width: 14px;
  height: 10px;
  border: 1px dashed;
  border-radius: 2px;
}

.swatch-solar {
  height: 10px;
  border: 1px solid rgba(241, 196, 15, 0.6);
  background: rgba(241, 196, 15, 0.16);
  width: 16px;
}

.swatch-vpp {
  height: 10px;
  width: 16px;
  border: 0;
  background: var(--color-warning, #f39c12);
  opacity: 0.45;
}

.swatch-session {
  height: 10px;
  width: 16px;
  border: 0;
  background: var(--color-octoplus, #e0529c);
  opacity: 0.55;
}

.swatch-cheap {
  border: 1px solid #27ae60;
  background: rgba(39, 174, 96, 0.22);
}

.swatch-cheap-assumed {
  border-style: dashed;
  background: rgba(39, 174, 96, 0.08);
}

.swatch-boost {
  height: 10px;
  width: 16px;
  border: 0;
  background: #e84393;
  opacity: 0.45;
}
</style>
