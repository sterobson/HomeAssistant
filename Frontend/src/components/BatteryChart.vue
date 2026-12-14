<template>
  <div class="battery-chart-container">
    <div class="chart-mode-toggles">
      <div class="chart-mode-toggle">
        <button
          :class="['toggle-btn', { active: props.chartMode === 'battery' }]"
          @click="emit('update:chart-mode', 'battery')"
        >Battery %</button>
        <button
          :class="['toggle-btn', { active: isEnergyGroup }]"
          @click="emit('update:chart-mode', energyTargetMode)"
        >Energy</button>
        <button
          :class="['toggle-btn', { active: isCostGroup }]"
          @click="emit('update:chart-mode', costTargetMode)"
        >Cost</button>
      </div>
      <div v-if="isEnergyGroup" class="chart-mode-toggle sub-toggle">
        <button
          :class="['toggle-btn', { active: props.chartMode === 'energy' }]"
          @click="emit('update:chart-mode', 'energy')"
        >Hourly</button>
        <button
          :class="['toggle-btn', { active: props.chartMode === 'daily' }]"
          @click="emit('update:chart-mode', 'daily')"
        >Daily</button>
        <button
          :class="['toggle-btn', { active: props.chartMode === 'monthly' }]"
          @click="emit('update:chart-mode', 'monthly')"
        >Monthly</button>
      </div>
      <div v-if="isCostGroup" class="chart-mode-toggle sub-toggle">
        <button
          :class="['toggle-btn', { active: props.chartMode === 'cost-hourly' }]"
          @click="emit('update:chart-mode', 'cost-hourly')"
        >Hourly</button>
        <button
          :class="['toggle-btn', { active: props.chartMode === 'cost-daily' }]"
          @click="emit('update:chart-mode', 'cost-daily')"
        >Daily</button>
        <button
          :class="['toggle-btn', { active: props.chartMode === 'cost-monthly' }]"
          @click="emit('update:chart-mode', 'cost-monthly')"
        >Monthly</button>
      </div>
      <button
        v-if="isEnergyGroup || isCostGroup"
        class="view-mode-btn"
        :title="viewMode === 'chart' ? 'Show as table' : 'Show as chart'"
        @click="toggleViewMode"
      >
        <svg v-if="viewMode === 'chart'" width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <rect x="3" y="4" width="18" height="16" rx="1"/>
          <line x1="3" y1="9" x2="21" y2="9"/>
          <line x1="3" y1="14" x2="21" y2="14"/>
          <line x1="12" y1="4" x2="12" y2="20"/>
        </svg>
        <svg v-else width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <line x1="5" y1="20" x2="5" y2="11"/>
          <line x1="12" y1="20" x2="12" y2="4"/>
          <line x1="19" y1="20" x2="19" y2="14"/>
          <line x1="3" y1="20" x2="21" y2="20"/>
        </svg>
      </button>
      <button
        v-if="props.chartMode === 'battery'"
        class="view-mode-btn"
        title="Show zones list"
        @click="emit('show-zones-list')"
      >
        <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <line x1="8" y1="6" x2="21" y2="6"/>
          <line x1="8" y1="12" x2="21" y2="12"/>
          <line x1="8" y1="18" x2="21" y2="18"/>
          <circle cx="4" cy="6" r="1"/>
          <circle cx="4" cy="12" r="1"/>
          <circle cx="4" cy="18" r="1"/>
        </svg>
      </button>
    </div>
    <EnergyTable
      v-if="showTable"
      :mode="tableMode"
      :variant="tableVariant"
      :data="tableData"
      :month="props.month"
      :year="props.year"
    />
    <!-- The canvas gets its own box below the toggles (the chart sizes itself to its parent, so with the toggles in the
         same parent it ran as far below it as the toggles are tall, and over whatever sits under this component) -->
    <div v-else class="chart-canvas-area" @chart-recreate="onChartRecreate">
      <Line ref="chartRef" :key="chartKey" :data="chartData" :options="chartOptions" :plugins="[octoplusSessionPlugin, vppEventPlugin, usageBoostPlugin, batteryOverridePlugin, batteryDecisionsPlugin, zoneRenderingPlugin, zoneInteractionPlugin]" />
    </div>
  </div>
</template>

<script setup>
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { useChartRecreation } from '../composables/useChartRecreation.js'
import { Line } from 'vue-chartjs'
import EnergyTable from './EnergyTable.vue'
import { getAvailableRuleTypes, calculateAveragePrice } from '../utils/priceAnalysis.js'
import { useFormatting } from '../composables/useFormatting.js'
import {
  getElapsedMinutes,
  isAutoZone,
  manualZones,
  zoneAtMinute,
  zoneChartLabel,
  zoneShortChartLabel,
  zonesInDrawOrder,
  zoneChartLabelFallbacks,
  zoneMaxPercent,
  uncoveredZones
} from '../utils/batteryZones.js'
import { drawAutoZoneArea, drawAutoZoneFloor, drawAutoZoneCeiling } from '../utils/batteryZonesCanvas.js'
import { netCostPence, vppEarningsPence, vppEventLabel, VPP_ESTIMATE_NOTE } from '../utils/vppEvents.js'
import { decisionTooltipLines, segmentAtMinute } from '../utils/batteryDecisions.js'
import { plannedTooltipLines, predictionWhyLines } from '../utils/autoPlan.js'
import { dispatchPriceAtMinute, importLineWithDispatches, withDispatchPrices } from '../utils/dispatchPrices.js'
import { PLANNED_USAGE_LABEL } from '../utils/boostWord.js'
import { plannedUsageBandLabel } from '../utils/plannedUsage.js'
import {
  DECISION_STRIP_SPACE,
  PLAN_HOLD_DASH,
  PLAN_RESERVE_DASH,
  decisionStripRect,
  drawDecisionStrip,
  drawEventMarker,
  drawPlanLines,
  drawPlannedStrip,
  lineSwatch
} from '../utils/batteryDecisionsCanvas.js'
import { planLegendLabels } from '../utils/vppReserve.js'
import { placePills, sessionName } from '../utils/octoplusSessions.js'
import {
  Chart as ChartJS,
  LinearScale,
  PointElement,
  LineElement,
  BarElement,
  BarController,
  Title,
  Tooltip,
  Legend,
  Filler
} from 'chart.js'
import { chartSizeDiagnostics } from '../utils/chartDiagnostics.js'
import { chartPixelRatioGuard } from '../utils/chartPixelRatioGuard.js'
import { bridgeStripTooltip, registerChartTooltip, sharedTooltip } from '../utils/chartTooltip.js'

ChartJS.register(
  LinearScale,
  PointElement,
  LineElement,
  BarElement,
  BarController,
  Title,
  Tooltip,
  Legend,
  Filler,
  chartSizeDiagnostics,
  chartPixelRatioGuard
)
registerChartTooltip()

const props = defineProps({
  pricingData: {
    type: Array,
    required: true
  },
  // True when pricingData is another day's daily pattern, repeated because the rates for this day are not published yet
  // (utils/assumedPricing.js): the price lines are then dashed and lighter and say so in the legend.
  pricingAssumed: {
    type: Boolean,
    default: false
  },
  zones: {
    type: Array,
    default: () => []
  },
  date: {
    type: Date,
    required: true
  },
  month: {
    type: Date,
    default: () => new Date()
  },
  batteryHistory: {
    type: Array,
    default: () => []
  },
  energyHistory: {
    type: Array,
    default: () => []
  },
  dailyEnergy: {
    type: Array,
    default: () => []
  },
  // The projection's days in the month shown, for the Daily charts (utils/projection.js forecastDaysOfMonth): the rest of
  // today and the days after it, each with the day's solar, use (house, car, boosts), import, export, charge, discharge and cost.
  forecastDaily: {
    type: Array,
    default: () => []
  },
  monthlyEnergy: {
    type: Array,
    default: () => []
  },
  year: {
    type: Number,
    default: () => new Date().getFullYear()
  },
  daysInMonth: {
    type: Number,
    default: 31
  },
  chartMode: {
    type: String,
    default: 'battery'
  },
  pendingRuleIds: {
    type: Set,
    default: () => new Set()
  },
  // What happens at times no zone covers: { behaviour: 'auto' | 'selfUse', autoMinPercent }. With Auto, the gaps are
  // drawn as Auto zones marked as the default (utils/batteryZones.js → uncoveredZones); they are drawn only, so a click
  // on a gap still starts a new zone.
  outsideZones: {
    type: Object,
    default: null
  },
  // Axle VPP events on this day, already mapped to minutes of the day (utils/vppEvents.js → vppBandsForDay):
  // [{ startMinutes, endMinutes, direction, optedOut }]
  vppBands: {
    type: Array,
    default: () => []
  },
  // Octoplus sessions on this day (utils/octoplusSessions.js → sessionBandsForDay):
  // [{ kind, joined, startMinutes, endMinutes }]. Pink bands, pale and dashed when only offered; draw-only.
  sessionBands: {
    type: Array,
    default: () => []
  },
  // The owner's planned usage on this day (utils/usageBoosts.js → boostBandsForDay), as minutes of the day:
  // [{ id, kwh, name, startMinutes, endMinutes }]. Marked as a faint pink band, labelled with its name (or "Planned usage")
  // and energy; draw-only.
  boostBands: {
    type: Array,
    default: () => []
  },
  // The owner's quick battery overrides on this day (utils/batteryOverrides.js → overrideBandsForDay), as minutes of the day:
  // [{ id, kind, label, startMinutes, endMinutes }]. Marked as a faint teal band with its name; draw-only.
  overrideBands: {
    type: Array,
    default: () => []
  },
  // What the battery controller did over the day, as minutes of the day (utils/batteryDecisions.js →
  // decisionSegmentsForDay), drawn as a strip under the Battery % plot.
  decisionSegments: {
    type: Array,
    default: () => []
  },
  // The controller's plan for the next VPP export event on this day (planLinesForDay), or null:
  // { points: [{ minutes, reservePercent, holdPercent }], eventStartMinutes }
  vppPlan: {
    type: Object,
    default: null
  },
  // What Auto plans for the next event, inside an Auto zone where there are no reserve lines (utils/vppReserve.js →
  // autoEventMarker): { minutes, percent, label } on this day, or null. Drawn as a ring on the predicted line.
  eventMarker: {
    type: Object,
    default: null
  },
  // The day shown, 'YYYY-MM-DD' in the house's zone, for the strip's tooltip
  dateKey: {
    type: String,
    default: ''
  },
  // What is predicted still to come on this day (utils/projection.js, or an older app's Auto plan, utils/autoPlan.js):
  // the stretches for the strip (plannedSegmentsForDay), the predicted battery % as { x: minutes, y }
  // (plannedBatteryLineForDay), and the forecast solar and use per hour (forecastEnergyByHour: [{ hour, solarKwh,
  // loadKwh }]). Empty on past days.
  plannedSegments: {
    type: Array,
    default: () => []
  },
  plannedBatteryLine: {
    type: Array,
    default: () => []
  },
  // The part of Octopus's planned smart charges still to come on this day that the stored prices do not hold yet
  // (utils/dispatchPrices.js dispatchRunsForDay: [{ startMinutes, endMinutes, importPence }]). Drawn as a dip in the red import
  // line itself (importLineWithDispatches, a display-only copy). Empty on past days and from an older app. Never merged into pricingData.
  plannedImportRuns: {
    type: Array,
    default: () => []
  },
  forecastEnergy: {
    type: Array,
    default: () => []
  },
  // The projection's net cost per hour of this day still to come (forecastCostByHour: [{ hour, costPence }]), drawn on
  // the hourly cost chart in the hours with no real figure yet.
  forecastCost: {
    type: Array,
    default: () => []
  },
  // Forecast vs actual on a PAST day (utils/forecastVsActual.js recapBars): what was predicted for each hour of the day,
  // drawn as the same dashed bars as the forecast but over the real bars instead of only in hours without data.
  recapEnergy: {
    type: Array,
    default: () => []
  },
  recapCost: {
    type: Array,
    default: () => []
  }
})

const emit = defineEmits(['create-zone', 'edit-zone', 'update-target', 'update-edge-time', 'update:chart-mode', 'show-zones-list'])

const isDaily = computed(() => props.chartMode === 'daily' || props.chartMode === 'cost-daily')
const isMonthly = computed(() => props.chartMode === 'monthly' || props.chartMode === 'cost-monthly')
const isEnergyGroup = computed(() =>
  props.chartMode === 'energy' || props.chartMode === 'daily' || props.chartMode === 'monthly'
)
const isCostGroup = computed(() =>
  props.chartMode === 'cost-hourly' || props.chartMode === 'cost-daily' || props.chartMode === 'cost-monthly'
)
const energyTargetMode = computed(() => {
  if (props.chartMode === 'daily' || props.chartMode === 'cost-daily') return 'daily'
  if (props.chartMode === 'monthly' || props.chartMode === 'cost-monthly') return 'monthly'
  return 'energy'
})
const costTargetMode = computed(() => {
  if (props.chartMode === 'daily' || props.chartMode === 'cost-daily') return 'cost-daily'
  if (props.chartMode === 'monthly' || props.chartMode === 'cost-monthly') return 'cost-monthly'
  return 'cost-hourly'
})

const viewMode = ref(localStorage.getItem('battery-view-mode') === 'table' ? 'table' : 'chart')
watch(viewMode, (v) => localStorage.setItem('battery-view-mode', v))

function toggleViewMode() {
  viewMode.value = viewMode.value === 'chart' ? 'table' : 'chart'
}

const showTable = computed(() => viewMode.value === 'table' && (isEnergyGroup.value || isCostGroup.value))

const tableVariant = computed(() => isCostGroup.value ? 'cost' : 'energy')

const tableMode = computed(() => {
  if (props.chartMode === 'energy' || props.chartMode === 'cost-hourly') return 'hourly'
  if (props.chartMode === 'daily' || props.chartMode === 'cost-daily') return 'daily'
  return 'monthly'
})

const tableData = computed(() => {
  if (tableMode.value === 'hourly') return props.energyHistory
  if (tableMode.value === 'daily') return props.dailyEnergy
  return props.monthlyEnergy
})

const chartRef = ref(null)
// A chart whose canvas died is remounted on a new canvas (see chartPixelRatioGuard)
const { chartKey, onChartRecreate } = useChartRecreation()
const { formatTimeDisplay, currentTimeFormat } = useFormatting()

// Theme colors from CSS custom properties
const themeColors = ref({
  textPrimary: '#000000',
  textSecondary: '#666666',
  bgTertiary: '#f5f5f5',
  borderColor: '#e0e0e0',
  gridColor: 'rgba(128, 128, 128, 0.1)',
  vppExport: '#f39c12',
  vppImport: '#42a5f5',
  charging: '#e74c3c',
  discharging: '#27ae60',
  auto: '#7986cb'
})

// The battery % line's colour (hard-coded, as before); the predicted battery % is the same colour, dashed and lighter.
const BATTERY_LINE_COLOUR = '#3498db'
const PLANNED_BATTERY_COLOUR = 'rgba(52, 152, 219, 0.65)'
const PLANNED_BATTERY_DASH = [6, 4]

onMounted(() => {
  const root = document.documentElement
  const styles = getComputedStyle(root)
  themeColors.value = {
    textPrimary: styles.getPropertyValue('--text-primary').trim() || '#000000',
    textSecondary: styles.getPropertyValue('--text-secondary').trim() || '#666666',
    bgTertiary: styles.getPropertyValue('--bg-tertiary').trim() || '#f5f5f5',
    borderColor: styles.getPropertyValue('--border-color').trim() || '#e0e0e0',
    gridColor: styles.getPropertyValue('--text-secondary').trim()
      ? `${styles.getPropertyValue('--text-secondary').trim()}33`
      : 'rgba(128, 128, 128, 0.1)',
    // VPP event bands: export in the theme's warning (amber) colour, import in its primary colour, so neither
    // is confused with the green/red battery zones.
    vppExport: styles.getPropertyValue('--color-warning').trim() || '#f39c12',
    vppImport: styles.getPropertyValue('--color-primary').trim() || '#42a5f5',
    octoplus: styles.getPropertyValue('--color-octoplus').trim() || '#e0529c',
    // The "what the battery did" strip: charging and discharging in the same red and green as the import and export
    // zones (which hard-code these values).
    charging: styles.getPropertyValue('--color-danger').trim() || '#e74c3c',
    discharging: styles.getPropertyValue('--color-success').trim() || '#27ae60',
    // Auto zones: a neutral indigo, the same in every theme, so it is never read as an import (red) or export (green)
    // zone, nor confused with the theme's primary colour (red or green in some themes).
    auto: styles.getPropertyValue('--color-auto').trim() || '#7986cb'
  }
})

// Repaint when VPP events arrive or change (SignalR refetch); the bands are drawn by a plugin, not a dataset.
watch(() => props.vppBands, () => {
  chartRef.value?.chart?.update('none')
})

// The zones as drawn: the gaps' stand-ins (Auto by default, first, so everything else paints over them), then the zones.
// Clicks, hover and drags use props.zones alone.
function zonesToDraw() {
  const gaps = props.outsideZones ? uncoveredZones(props.zones, props.outsideZones) : []
  return gaps.length > 0 ? [...gaps, ...props.zones] : props.zones
}

// Force chart re-render when zones change (vue-chartjs only watches data/options)
watch(() => [props.zones, props.outsideZones], () => {
  chartRef.value?.chart?.update('none')
}, { deep: true })

// Animated dashed borders for pending zones
let pendingAnimationId = null

function startPendingAnimation() {
  if (pendingAnimationId) return
  function tick() {
    if (props.pendingRuleIds.size === 0) {
      pendingAnimationId = null
      return
    }
    chartRef.value?.chart?.update('none')
    pendingAnimationId = requestAnimationFrame(tick)
  }
  pendingAnimationId = requestAnimationFrame(tick)
}

watch(() => props.pendingRuleIds, (ids) => {
  if (ids.size > 0) {
    startPendingAnimation()
  }
}, { deep: true })

onUnmounted(() => {
  if (pendingAnimationId) {
    cancelAnimationFrame(pendingAnimationId)
  }
  cancelEdgeDragPending()
})

function formatMinutes(minutes) {
  const h = Math.floor(minutes / 60)
  const m = Math.round(minutes % 60)
  const time24 = `${h.toString().padStart(2, '0')}:${m.toString().padStart(2, '0')}`
  return formatTimeDisplay(time24)
}

/**
 * Split a zone into 1-2 display segments for rendering on the [0, 1440] chart.
 * Each segment carries _fullStart/_fullEnd from the original zone for graduated progress.
 */
function getDisplaySegments(zone) {
  if (zone.endMinutes <= 1440) {
    return [{ ...zone, _fullStart: zone.startMinutes, _fullEnd: zone.endMinutes }]
  }
  // Wrapped zone: split into evening + morning visual segments
  const segments = [
    { ...zone, startMinutes: zone.startMinutes, endMinutes: 1440, _fullStart: zone.startMinutes, _fullEnd: zone.endMinutes }
  ]
  const morningEnd = zone.endMinutes - 1440
  if (morningEnd > 0) {
    segments.push({ ...zone, startMinutes: 0, endMinutes: morningEnd, _fullStart: zone.startMinutes, _fullEnd: zone.endMinutes })
  }
  return segments
}

// --- VPP event plugin ---
// Axle VPP grid events as full-height bands on the minutes-of-day charts (battery, hourly energy, hourly cost),
// with a label above the plot. Draw-only: it has no event hooks, so the zone drag/click interactions are untouched,
// and it is registered before zoneRenderingPlugin so the battery zones paint over it.
const VPP_LABEL_SPACE = 18
const MINUTE_AXIS_MODES = ['battery', 'energy', 'cost-hourly']

const hasVisibleVppBands = computed(() =>
  MINUTE_AXIS_MODES.includes(props.chartMode) && props.vppBands.length > 0
)

function vppBandColour(band) {
  return band.direction === 'import' ? themeColors.value.vppImport : themeColors.value.vppExport
}

function vppBandPixels(chart, band) {
  const xScale = chart.scales.x
  const area = chart.chartArea
  return {
    left: Math.max(area.left, xScale.getPixelForValue(band.startMinutes)),
    right: Math.min(area.right, xScale.getPixelForValue(band.endMinutes))
  }
}

// --- Octoplus session plugin ---
// Power Down, Power Up and Happy Hour sessions as pink bands on the same charts as the VPP events (owner, 2026-12-08):
// filled with solid edges where the house is in them, pale with dashed edges where only offered. Each is named above the
// plot where there is room; the page lists them in full above the chart. Draw-only, like the VPP bands.
const hasVisibleSessionBands = computed(() =>
  MINUTE_AXIS_MODES.includes(props.chartMode) && props.sessionBands.length > 0
)

const octoplusSessionPlugin = {
  id: 'octoplusSessions',

  beforeDatasetsDraw(chart) {
    if (!hasVisibleSessionBands.value) return
    const { ctx, chartArea } = chart
    if (!chartArea || !chart.scales.x) return
    const faint = props.chartMode !== 'battery'

    ctx.save()
    for (const band of props.sessionBands) {
      const { left, right } = vppBandPixels(chart, band)
      if (right <= left) continue
      ctx.fillStyle = themeColors.value.octoplus
      ctx.globalAlpha = band.joined ? (faint ? 0.12 : 0.28) : (faint ? 0.05 : 0.1)
      ctx.fillRect(left, chartArea.top, right - left, chartArea.bottom - chartArea.top)

      ctx.globalAlpha = band.joined ? 0.95 : 0.6
      ctx.strokeStyle = themeColors.value.octoplus
      ctx.lineWidth = 1.5
      ctx.setLineDash(band.joined ? [] : [3, 3])
      ctx.beginPath()
      ctx.moveTo(left, chartArea.top)
      ctx.lineTo(left, chartArea.bottom)
      ctx.moveTo(right, chartArea.top)
      ctx.lineTo(right, chartArea.bottom)
      ctx.stroke()
      ctx.setLineDash([])
    }
    ctx.restore()
  },

  afterDatasetsDraw(chart) {
    if (!hasVisibleSessionBands.value) return
    const { ctx, chartArea } = chart
    if (!chartArea || !chart.scales.x) return

    ctx.save()
    ctx.font = 'bold 10px sans-serif'
    ctx.textAlign = 'center'
    ctx.textBaseline = 'middle'
    const drawn = props.sessionBands
      .map(band => ({ band, text: sessionName(band.kind), ...vppBandPixels(chart, band) }))
      .filter(p => p.right > p.left)
      .map(p => ({ ...p, width: ctx.measureText(p.text).width + 10 }))
    const centres = placePills(drawn, chartArea.left, chartArea.right)
    // Above the VPP labels when the day has both
    const pillY = chartArea.top - VPP_LABEL_SPACE * (hasVisibleVppBands.value ? 2 : 1) + 1

    drawn.forEach((p, i) => {
      if (centres[i] == null) return
      ctx.globalAlpha = p.band.joined ? 1 : 0.7
      ctx.fillStyle = themeColors.value.bgTertiary
      ctx.strokeStyle = themeColors.value.octoplus
      ctx.lineWidth = p.band.joined ? 1.5 : 1
      ctx.setLineDash(p.band.joined ? [] : [3, 2])
      ctx.beginPath()
      if (ctx.roundRect) {
        ctx.roundRect(centres[i] - p.width / 2, pillY, p.width, 14, 4)
      } else {
        ctx.rect(centres[i] - p.width / 2, pillY, p.width, 14)
      }
      ctx.fill()
      ctx.stroke()
      ctx.setLineDash([])
      ctx.fillStyle = themeColors.value.textPrimary
      ctx.fillText(p.text, centres[i], pillY + 7.5)
    })
    ctx.restore()
  }
}

// Repaint when the sessions change; they are drawn by a plugin, not a dataset.
watch(() => props.sessionBands, () => {
  chartRef.value?.chart?.update('none')
})

const vppEventPlugin = {
  id: 'vppEvents',

  // Bands behind everything else
  beforeDatasetsDraw(chart) {
    if (!hasVisibleVppBands.value) return
    const { ctx, chartArea } = chart
    if (!chartArea || !chart.scales.x) return

    const top = chartArea.top
    const bottom = chartArea.bottom
    const height = bottom - top
    // On the hourly energy and cost charts a filled band in the event hour looked like a brown cost bar, and the
    // owner read the VPP income as a cost (2026-12-01). There it is only a faint wash with dashed edges, so the bars
    // themselves (the green income below £0) stand out. The Battery % chart keeps the filled band.
    const outlineOnly = props.chartMode !== 'battery'

    ctx.save()
    for (const band of props.vppBands) {
      const { left, right } = vppBandPixels(chart, band)
      if (right <= left) continue
      const colour = vppBandColour(band)

      ctx.fillStyle = colour
      ctx.globalAlpha = outlineOnly ? (band.optedOut ? 0.03 : 0.06) : (band.optedOut ? 0.07 : 0.2)
      ctx.fillRect(left, top, right - left, height)

      if (band.optedOut && !outlineOnly) {
        // Hatched: the event happened, but the house was not taking part
        ctx.save()
        ctx.beginPath()
        ctx.rect(left, top, right - left, height)
        ctx.clip()
        ctx.globalAlpha = 0.35
        ctx.strokeStyle = colour
        ctx.lineWidth = 1
        ctx.beginPath()
        for (let x = left - height; x < right; x += 8) {
          ctx.moveTo(x, bottom)
          ctx.lineTo(x + height, top)
        }
        ctx.stroke()
        ctx.restore()
      }

      ctx.globalAlpha = band.optedOut ? 0.45 : 0.85
      ctx.strokeStyle = colour
      ctx.lineWidth = 1.5
      ctx.setLineDash(outlineOnly ? (band.optedOut ? [2, 4] : [5, 4]) : band.optedOut ? [3, 3] : [])
      ctx.beginPath()
      ctx.moveTo(left, top)
      ctx.lineTo(left, bottom)
      ctx.moveTo(right, top)
      ctx.lineTo(right, bottom)
      ctx.stroke()
      ctx.setLineDash([])
    }
    ctx.restore()
  },

  // Labels in the space reserved above the plot, clear of the zones' labels and edge icons
  afterDatasetsDraw(chart) {
    if (!hasVisibleVppBands.value) return
    const { ctx, chartArea } = chart
    if (!chartArea || !chart.scales.x) return

    ctx.save()
    ctx.font = 'bold 10px sans-serif'
    ctx.textAlign = 'center'
    ctx.textBaseline = 'middle'
    for (const band of props.vppBands) {
      const { left, right } = vppBandPixels(chart, band)
      if (right <= left) continue
      const colour = vppBandColour(band)
      const text = vppEventLabel(band.direction) + (band.optedOut ? ' (opted out)' : '')
      const pillW = ctx.measureText(text).width + 10
      const pillH = 14
      const minCenter = chartArea.left + pillW / 2
      const maxCenter = chartArea.right - pillW / 2
      const centerX = Math.max(minCenter, Math.min(maxCenter, (left + right) / 2))
      const pillY = chartArea.top - VPP_LABEL_SPACE + 1

      ctx.globalAlpha = band.optedOut ? 0.65 : 1
      ctx.fillStyle = themeColors.value.bgTertiary
      ctx.strokeStyle = colour
      ctx.lineWidth = 1
      ctx.beginPath()
      if (ctx.roundRect) {
        ctx.roundRect(centerX - pillW / 2, pillY, pillW, pillH, 4)
      } else {
        ctx.rect(centerX - pillW / 2, pillY, pillW, pillH)
      }
      ctx.fill()
      ctx.stroke()

      ctx.fillStyle = themeColors.value.textPrimary
      ctx.fillText(text, centerX, pillY + pillH / 2 + 0.5)
    }
    ctx.restore()
  }
}

// The owner's planned usage (extra use they said they'd have) as a faint pink band over the window it covers, with a small label
// at the top of the plot: its name and energy ("Oven 2 kWh"), or "Planned usage 2 kWh" with no name. Draw-only, like the VPP
// bands, so the zone interactions are untouched.
const BOOST_COLOUR = '#e84393'
// How far below the top of the plot each row of labels starts. The first is clear of the zones' clock icons (the top 20px) and the
// battery boosts' pills (26px down, 14 high); a label that would overlap another takes the next row.
const PLANNED_LABEL_ROWS = [44, 62, 80]

const hasVisibleBoostBands = computed(() =>
  MINUTE_AXIS_MODES.includes(props.chartMode) && props.boostBands.length > 0
)

function boostBandPixels(chart, band) {
  const xScale = chart.scales.x
  const area = chart.chartArea
  return {
    left: Math.max(area.left, xScale.getPixelForValue(band.startMinutes)),
    right: Math.min(area.right, xScale.getPixelForValue(band.endMinutes))
  }
}

const usageBoostPlugin = {
  id: 'usageBoosts',

  beforeDatasetsDraw(chart) {
    if (!hasVisibleBoostBands.value) return
    const { ctx, chartArea } = chart
    if (!chartArea || !chart.scales.x) return
    ctx.save()
    for (const band of props.boostBands) {
      const { left, right } = boostBandPixels(chart, band)
      if (right <= left) continue
      ctx.globalAlpha = props.chartMode === 'battery' ? 0.14 : 0.08
      ctx.fillStyle = BOOST_COLOUR
      ctx.fillRect(left, chartArea.top, right - left, chartArea.bottom - chartArea.top)
      ctx.globalAlpha = 0.7
      ctx.strokeStyle = BOOST_COLOUR
      ctx.lineWidth = 1.5
      ctx.setLineDash([2, 4])
      ctx.beginPath()
      ctx.moveTo(left, chartArea.top)
      ctx.lineTo(left, chartArea.bottom)
      ctx.moveTo(right, chartArea.top)
      ctx.lineTo(right, chartArea.bottom)
      ctx.stroke()
      ctx.setLineDash([])
    }
    ctx.restore()
  },

  afterDatasetsDraw(chart) {
    if (!hasVisibleBoostBands.value) return
    const { ctx, chartArea } = chart
    if (!chartArea || !chart.scales.x) return
    ctx.save()
    ctx.font = 'bold 10px sans-serif'
    ctx.textAlign = 'center'
    ctx.textBaseline = 'middle'
    // The label is never left out for a narrow band (it is what names the band) and may be wider than it
    const rowEdges = PLANNED_LABEL_ROWS.map(() => -Infinity)
    for (const band of props.boostBands) {
      const { left, right } = boostBandPixels(chart, band)
      if (right <= left) continue
      const text = plannedUsageBandLabel(band)
      const pillW = ctx.measureText(text).width + 10
      const pillH = 14
      const centerX = Math.max(chartArea.left + pillW / 2, Math.min(chartArea.right - pillW / 2, (left + right) / 2))
      let row = rowEdges.findIndex(edge => centerX - pillW / 2 >= edge + 3)
      if (row < 0) row = rowEdges.length - 1
      rowEdges[row] = centerX + pillW / 2
      const pillY = chartArea.top + PLANNED_LABEL_ROWS[row]
      ctx.globalAlpha = 1
      ctx.fillStyle = themeColors.value.bgTertiary
      ctx.strokeStyle = BOOST_COLOUR
      ctx.lineWidth = 1
      ctx.beginPath()
      if (ctx.roundRect) {
        ctx.roundRect(centerX - pillW / 2, pillY, pillW, pillH, 4)
      } else {
        ctx.rect(centerX - pillW / 2, pillY, pillW, pillH)
      }
      ctx.fill()
      ctx.stroke()
      ctx.fillStyle = themeColors.value.textPrimary
      ctx.fillText(text, centerX, pillY + pillH / 2 + 0.5)
    }
    ctx.restore()
  }
}

// Repaint when the planned usage changes; it is drawn by a plugin, not a dataset.
watch(() => props.boostBands, () => {
  chartRef.value?.chart?.update('none')
})

// The owner's quick battery overrides (charge now, hold, discharge, don't export) as a faint teal band over the time they cover,
// edged with solid lines (the planned usage's are dotted), and named in a small pill at the top of the plot. Draw-only, like the
// VPP and boost bands, so the zone interactions are untouched.
const OVERRIDE_COLOUR = '#16a085'

const hasVisibleOverrideBands = computed(() =>
  MINUTE_AXIS_MODES.includes(props.chartMode) && props.overrideBands.length > 0
)

const batteryOverridePlugin = {
  id: 'batteryOverrides',

  beforeDatasetsDraw(chart) {
    if (!hasVisibleOverrideBands.value) return
    const { ctx, chartArea } = chart
    if (!chartArea || !chart.scales.x) return
    ctx.save()
    for (const band of props.overrideBands) {
      const { left, right } = boostBandPixels(chart, band)
      if (right <= left) continue
      ctx.globalAlpha = props.chartMode === 'battery' ? 0.12 : 0.07
      ctx.fillStyle = OVERRIDE_COLOUR
      ctx.fillRect(left, chartArea.top, right - left, chartArea.bottom - chartArea.top)
      ctx.globalAlpha = 0.8
      ctx.strokeStyle = OVERRIDE_COLOUR
      ctx.lineWidth = 1.5
      ctx.beginPath()
      ctx.moveTo(left, chartArea.top)
      ctx.lineTo(left, chartArea.bottom)
      ctx.moveTo(right, chartArea.top)
      ctx.lineTo(right, chartArea.bottom)
      ctx.stroke()
    }
    ctx.restore()
  },

  afterDatasetsDraw(chart) {
    if (!hasVisibleOverrideBands.value) return
    const { ctx, chartArea } = chart
    if (!chartArea || !chart.scales.x) return
    ctx.save()
    ctx.font = 'bold 10px sans-serif'
    ctx.textAlign = 'center'
    ctx.textBaseline = 'middle'
    for (const band of props.overrideBands) {
      const { left, right } = boostBandPixels(chart, band)
      if (right <= left) continue
      const text = band.label
      const pillW = ctx.measureText(text).width + 10
      const pillH = 14
      // Too narrow for its name: leave it to the band, rather than a label wider than what it names
      if (right - left < pillW * 0.6) continue
      const centerX = Math.max(chartArea.left + pillW / 2, Math.min(chartArea.right - pillW / 2, (left + right) / 2))
      const pillY = chartArea.top + 26
      ctx.globalAlpha = 1
      ctx.fillStyle = themeColors.value.bgTertiary
      ctx.strokeStyle = OVERRIDE_COLOUR
      ctx.lineWidth = 1
      ctx.beginPath()
      if (ctx.roundRect) {
        ctx.roundRect(centerX - pillW / 2, pillY, pillW, pillH, 4)
      } else {
        ctx.rect(centerX - pillW / 2, pillY, pillW, pillH)
      }
      ctx.fill()
      ctx.stroke()
      ctx.fillStyle = themeColors.value.textPrimary
      ctx.fillText(text, centerX, pillY + pillH / 2 + 0.5)
    }
    ctx.restore()
  }
}

watch(() => props.overrideBands, () => {
  chartRef.value?.chart?.update('none')
})

// --- Battery decisions plugin ---
// The "what the battery did" strip just below the Battery % plot (utils/batteryDecisions.js), with its own HTML
// tooltip, and the controller's VPP plan as a dashed reserve line and a dotted hold line on the battery % axis.
// The strip sits outside the plot area, in room the x axis leaves by pushing its labels down, so the zone
// interactions (which only act inside the plot area) never see it; the plan lines are drawn, not datasets, so they
// take no part in hover or clicks. Their legend entries are point-less datasets (see chartData).
// The strip shows the history up to now and, after it, the Auto plan's planned actions (lighter, dashed outline).
const hasDecisionStrip = computed(() =>
  props.chartMode === 'battery' && (props.decisionSegments.length > 0 || props.plannedSegments.length > 0)
)
const hasPlanLines = computed(() =>
  props.chartMode === 'battery' && !!props.vppPlan && Array.isArray(props.vppPlan.points) && props.vppPlan.points.length >= 2
)

// The strip's tooltip: { left, top, lines } in the container's pixels, or null. It is shown by the app's shared tooltip
// (utils/chartTooltip.js), which keeps it from overlapping the chart's own and gives it a close button.
const stripTooltip = ref(null)
const STRIP_TOOLTIP_HALF_WIDTH = 120
watch(stripTooltip, value => bridgeStripTooltip(chartRef.value?.chart, value), { flush: 'sync' })
const STRIP_EVENTS = ['mousemove', 'click', 'touchstart', 'touchmove']

function decisionColours() {
  const c = themeColors.value
  return {
    charging: c.charging,
    discharging: c.discharging,
    stopped: c.textSecondary,
    selfUse: c.textSecondary,
    vpp: c.vppExport,
    boost: OVERRIDE_COLOUR,
    labelBackground: c.bgTertiary,
    labelText: c.textPrimary
  }
}

// Repaint when the decisions or plan change: both are drawn by the plugin, not datasets.
watch(() => [props.decisionSegments, props.plannedSegments, props.vppPlan, props.eventMarker], () => {
  chartRef.value?.chart?.update('none')
})

watch(() => props.chartMode, () => {
  stripTooltip.value = null
})

// Legend point styles for the plan's lines, built once per colour rather than on every new battery reading.
const planSwatches = computed(() => {
  const colour = themeColors.value.vppExport
  return {
    reserve: lineSwatch(colour, PLAN_RESERVE_DASH) || 'line',
    hold: lineSwatch(colour, PLAN_HOLD_DASH) || 'line'
  }
})

// The planned battery % line's legend swatch (usePointStyle would otherwise hide its dash).
const plannedBatterySwatch = computed(() => lineSwatch(PLANNED_BATTERY_COLOUR, PLANNED_BATTERY_DASH) || 'line')

// The forecast hours drawn on the hourly energy chart: those of the prediction with no real data for the hour yet. The
// current hour, until its real data arrives, shows the forecast for the rest of it.
// On a past day with a kept prediction (the recap) every predicted hour is drawn, over the real bar of the hour.
const hasRecap = computed(() => props.recapEnergy.length > 0 || props.recapCost.length > 0)

const forecastHours = computed(() => {
  if (props.recapEnergy.length > 0) return props.recapEnergy
  if (props.forecastEnergy.length === 0) return []
  const realHours = new Set(props.energyHistory.map(p => p.hour))
  return props.forecastEnergy.filter(f => !realHours.has(f.hour))
})

// The predicted net cost of each day of the month shown that is still to come, in pounds (forecastDaily: the rest of today and up to today + 7).
const forecastDailyCost = computed(() => props.forecastDaily.map(d => ({ day: d.day, pounds: d.costPence / 100 })))

// The same for the hourly cost chart, in pounds like its real bars.
const forecastCostHours = computed(() => {
  if (props.recapCost.length > 0) return props.recapCost.map(f => ({ hour: f.hour, pounds: f.costPence / 100 }))
  if (props.forecastCost.length === 0) return []
  const realHours = new Set(props.energyHistory.map(p => p.hour))
  return props.forecastCost.filter(f => !realHours.has(f.hour)).map(f => ({ hour: f.hour, pounds: f.costPence / 100 }))
})

const batteryDecisionsPlugin = {
  id: 'batteryDecisions',

  afterDatasetsDraw(chart) {
    const { ctx, chartArea, scales } = chart
    if (!chartArea || !scales.x) return
    if (hasPlanLines.value && scales.yCharge) {
      drawPlanLines(ctx, chartArea, scales.x, scales.yCharge, props.vppPlan, themeColors.value.vppExport)
    }
    if (props.chartMode === 'battery' && props.eventMarker && scales.yCharge) {
      const c = themeColors.value
      drawEventMarker(ctx, chartArea, scales.x, scales.yCharge, props.eventMarker,
        { colour: c.vppExport, labelBackground: c.bgTertiary, labelText: c.textPrimary })
    }
    if (hasDecisionStrip.value) {
      const colours = decisionColours()
      drawDecisionStrip(ctx, chartArea, scales.x, props.decisionSegments, colours)
      drawPlannedStrip(ctx, chartArea, scales.x, props.plannedSegments, colours)
    }
  },

  // Runs after Chart.js's own tooltip has handled the event (registered plugins come first).
  afterEvent(chart, args) {
    if (!hasDecisionStrip.value) {
      if (stripTooltip.value) stripTooltip.value = null
      return
    }
    const event = args.event
    if (event.type === 'mouseout') {
      stripTooltip.value = null
      return
    }
    if (!STRIP_EVENTS.includes(event.type)) return

    const { chartArea, scales, canvas } = chart
    if (!chartArea || !scales.x || !canvas) return
    const strip = decisionStripRect(chartArea)
    const inStrip = event.x >= strip.left && event.x <= strip.right
      && event.y >= strip.top - 2 && event.y <= strip.bottom + 2
    const minute = inStrip ? scales.x.getValueForPixel(event.x) : null
    // The planned stretches start at now, where the history stops; a minute in both goes to the plan.
    const planned = inStrip ? segmentAtMinute(props.plannedSegments, minute) : null
    const segment = planned || (inStrip ? segmentAtMinute(props.decisionSegments, minute) : null)
    if (!segment) {
      if (stripTooltip.value) stripTooltip.value = null
      return
    }

    // Outside the plot area Chart.js keeps its last tooltip up; clear it so only the strip's shows.
    if (chart.tooltip && chart.tooltip.getActiveElements().length > 0) {
      chart.tooltip.setActiveElements([], { x: event.x, y: event.y })
      args.changed = true
    }

    const minLeft = canvas.offsetLeft + STRIP_TOOLTIP_HALF_WIDTH + 4
    const maxLeft = canvas.offsetLeft + canvas.clientWidth - STRIP_TOOLTIP_HALF_WIDTH - 4
    const left = Math.max(minLeft, Math.min(maxLeft, canvas.offsetLeft + event.x))
    stripTooltip.value = {
      left: maxLeft > minLeft ? left : canvas.offsetLeft + canvas.clientWidth / 2,
      top: canvas.offsetTop + strip.top - 6,
      lines: planned
        ? plannedTooltipLines(planned, props.dateKey, formatTimeDisplay)
        : decisionTooltipLines(segment, props.dateKey, formatTimeDisplay)
    }
  }
}

// A tooltip describes one day's segment: drop it when the day or the segments change under it, or it stays up
// describing a segment that is no longer drawn.
watch(() => [props.dateKey, props.decisionSegments, props.plannedSegments, props.chartMode], () => {
  stripTooltip.value = null
})

// --- Zone rendering plugin ---
// Split into two hooks so zone fills are behind datasets but labels are in front.
const zoneRenderingPlugin = {
  id: 'zoneRendering',

  // Zone fill rectangles and vertical borders: drawn BEHIND dataset lines
  beforeDatasetsDraw(chart) {
    if (props.chartMode !== 'battery') return

    const zones = zonesToDraw()
    const ctx = chart.ctx
    const chartArea = chart.chartArea
    const xScale = chart.scales.x

    if (!chartArea || !xScale) return

    ctx.save()

    // Flatten zones into display segments for rendering on [0, 1440]: Auto zones first, so the manual zones that win
    // over them paint on top
    const allSegments = []
    for (const zone of zonesInDrawOrder(zones)) {
      allSegments.push(...getDisplaySegments(zone))
    }

    for (const seg of allSegments) {
      const startPx = xScale.getPixelForValue(seg.startMinutes)
      const endPx = xScale.getPixelForValue(seg.endMinutes)
      const width = endPx - startPx
      const areaHeight = chartArea.bottom - chartArea.top

      const isImport = seg.action === 'import'
      const yChargeScale = chart.scales.yCharge
      const targetY = yChargeScale
        ? yChargeScale.getPixelForValue(seg.targetPercent)
        : chartArea.bottom - (seg.targetPercent / 100) * areaHeight

      if (isAutoZone(seg)) {
        // No direction: a wash over the zone, a little stronger below the floor it keeps
        drawAutoZoneArea(ctx, chartArea, { startPx, endPx, floorY: targetY }, themeColors.value.auto, {
          pending: props.pendingRuleIds.has(seg.ruleId),
          dashOffset: (Date.now() / 50) % 20
        })
        continue
      }

      // Zone shading: two-tone for graduated (by-end) zones, flat fill for fixed-rate zones
      const isGraduated = seg.rateMode !== 'fixed'

      if (isGraduated && yChargeScale) {
        // Two-tone shading divided by the ideal charge/discharge trajectory
        const fullStart = seg._fullStart
        const fullEnd = seg._fullEnd
        const totalDuration = fullEnd - fullStart

        // Calculate progress at segment start and end using elapsed minutes
        const startProgress = getElapsedMinutes(seg.startMinutes, fullStart, fullEnd) / totalDuration
        const endProgress = getElapsedMinutes(seg.endMinutes === 1440 && fullEnd > 1440 ? 0 : seg.endMinutes, fullStart, fullEnd) / totalDuration
        // Handle the special case where segment ends at 1440 (midnight boundary of wrapped zone)
        const adjustedEndProgress = seg.endMinutes === 1440 && fullEnd > 1440
          ? (1440 - fullStart) / totalDuration
          : endProgress

        const defaultStart = isImport ? 0 : 100
        const sortedZones = [...zones].sort((a, b) => a.startMinutes - b.startMinutes)
        // An Auto zone's floor is not a level the battery was taken to, so it never starts a manual zone's trajectory
        const precedingZone = sortedZones.find(z => z.ruleId !== seg.ruleId && !isAutoZone(z) && z.endMinutes === fullStart)
        const baseStartPercent = precedingZone ? precedingZone.targetPercent : defaultStart

        const idealStartPercent = baseStartPercent + startProgress * (seg.targetPercent - baseStartPercent)
        const idealEndPercent = baseStartPercent + adjustedEndProgress * (seg.targetPercent - baseStartPercent)

        const idealStartY = yChargeScale.getPixelForValue(idealStartPercent)
        const idealEndY = yChargeScale.getPixelForValue(idealEndPercent)

        if (isImport) {
          // Above ideal line → target: lighter
          ctx.beginPath()
          ctx.moveTo(startPx, idealStartY)
          ctx.lineTo(endPx, idealEndY)
          ctx.lineTo(endPx, targetY)
          ctx.lineTo(startPx, targetY)
          ctx.closePath()
          ctx.fillStyle = 'rgba(231, 76, 60, 0.10)'
          ctx.fill()

          // Below ideal line → bottom: darker
          ctx.beginPath()
          ctx.moveTo(startPx, idealStartY)
          ctx.lineTo(endPx, idealEndY)
          ctx.lineTo(endPx, chartArea.bottom)
          ctx.lineTo(startPx, chartArea.bottom)
          ctx.closePath()
          ctx.fillStyle = 'rgba(231, 76, 60, 0.25)'
          ctx.fill()
        } else {
          // Above ideal line → top: lighter
          ctx.beginPath()
          ctx.moveTo(startPx, idealStartY)
          ctx.lineTo(endPx, idealEndY)
          ctx.lineTo(endPx, chartArea.top)
          ctx.lineTo(startPx, chartArea.top)
          ctx.closePath()
          ctx.fillStyle = 'rgba(39, 174, 96, 0.10)'
          ctx.fill()

          // Below ideal line → target: darker
          ctx.beginPath()
          ctx.moveTo(startPx, idealStartY)
          ctx.lineTo(endPx, idealEndY)
          ctx.lineTo(endPx, targetY)
          ctx.lineTo(startPx, targetY)
          ctx.closePath()
          ctx.fillStyle = 'rgba(39, 174, 96, 0.25)'
          ctx.fill()
        }
      } else {
        // Flat fill for fixed-rate zones (or fallback when yCharge scale unavailable)
        ctx.fillStyle = isImport
          ? 'rgba(231, 76, 60, 0.2)'
          : 'rgba(39, 174, 96, 0.2)'
        if (isImport) {
          ctx.fillRect(startPx, targetY, width, chartArea.bottom - targetY)
        } else {
          ctx.fillRect(startPx, chartArea.top, width, targetY - chartArea.top)
        }
      }

      // Vertical borders matching zone color
      const isPending = props.pendingRuleIds.has(seg.ruleId)
      ctx.strokeStyle = isImport
        ? 'rgba(231, 76, 60, 0.35)'
        : 'rgba(39, 174, 96, 0.35)'
      ctx.lineWidth = 1.5
      if (isPending) {
        const dashOffset = (Date.now() / 50) % 20
        ctx.setLineDash([8, 4])
        ctx.lineDashOffset = -dashOffset
      } else {
        ctx.setLineDash([])
      }
      ctx.beginPath()
      if (isImport) {
        ctx.moveTo(startPx, targetY)
        ctx.lineTo(startPx, chartArea.bottom)
        ctx.moveTo(endPx, targetY)
        ctx.lineTo(endPx, chartArea.bottom)
      } else {
        ctx.moveTo(startPx, chartArea.top)
        ctx.lineTo(startPx, targetY)
        ctx.moveTo(endPx, chartArea.top)
        ctx.lineTo(endPx, targetY)
      }
      ctx.stroke()

      // Animated dashed outline for pending zones
      if (isPending) {
        const dashOffset = (Date.now() / 50) % 20
        ctx.strokeStyle = isImport
          ? 'rgba(231, 76, 60, 0.5)'
          : 'rgba(39, 174, 96, 0.5)'
        ctx.lineWidth = 2
        ctx.setLineDash([8, 4])
        ctx.lineDashOffset = -dashOffset
        ctx.beginPath()
        if (isImport) {
          ctx.moveTo(startPx, targetY)
          ctx.lineTo(endPx, targetY)
          ctx.lineTo(endPx, chartArea.bottom)
          ctx.lineTo(startPx, chartArea.bottom)
          ctx.closePath()
        } else {
          ctx.moveTo(startPx, chartArea.top)
          ctx.lineTo(endPx, chartArea.top)
          ctx.lineTo(endPx, targetY)
          ctx.lineTo(startPx, targetY)
          ctx.closePath()
        }
        ctx.stroke()
        ctx.setLineDash([])
      }

    }

    ctx.restore()
  },

  // Target lines, arrows, and labels: drawn IN FRONT of dataset lines
  afterDatasetsDraw(chart) {
    if (props.chartMode !== 'battery') return

    const zones = zonesToDraw()
    const ctx = chart.ctx
    const chartArea = chart.chartArea
    const xScale = chart.scales.x

    if (!chartArea || !xScale) return

    ctx.save()

    // Flatten zones into display segments, track which is the largest per zone for label placement
    const segmentsByZone = new Map()
    for (const zone of zonesInDrawOrder(zones)) {
      const segs = getDisplaySegments(zone)
      segmentsByZone.set(zone, segs)
    }

    // Auto zones first (zonesInDrawOrder), so the labels of the manual zones that win over them are on top
    const allSegments = []
    for (const [zone, segs] of segmentsByZone) {
      // Find the largest segment for this zone (where we draw labels)
      let largestIdx = 0
      let largestWidth = 0
      for (let i = 0; i < segs.length; i++) {
        const w = segs[i].endMinutes - segs[i].startMinutes
        if (w > largestWidth) { largestWidth = w; largestIdx = i }
      }
      for (let i = 0; i < segs.length; i++) {
        allSegments.push({ seg: segs[i], zone, isLargest: i === largestIdx })
      }
    }

    for (const { seg, zone, isLargest } of allSegments) {
      const startPx = xScale.getPixelForValue(seg.startMinutes)
      const endPx = xScale.getPixelForValue(seg.endMinutes)
      const width = endPx - startPx
      const areaHeight = chartArea.bottom - chartArea.top
      const centerX = startPx + width / 2

      const isImport = seg.action === 'import'
      const isAuto = isAutoZone(seg)
      const yChargeScale = chart.scales.yCharge
      const targetY = yChargeScale
        ? yChargeScale.getPixelForValue(seg.targetPercent)
        : chartArea.bottom - (seg.targetPercent / 100) * areaHeight

      if (isAuto) {
        // The floor it keeps and its label; no arrow
        drawAutoZoneFloor(ctx, chartArea, { startPx, endPx, floorY: targetY },
          isLargest ? zoneChartLabel(zone) : null, zoneChartLabelFallbacks(zone), {
            colour: themeColors.value.auto,
            labelBackground: themeColors.value.bgTertiary,
            labelText: themeColors.value.textPrimary
          })
        // "Aim no higher than", only where it limits something (under 100)
        const aimMax = zoneMaxPercent(seg)
        if (aimMax < 100) {
          const ceilingY = yChargeScale
            ? yChargeScale.getPixelForValue(aimMax)
            : chartArea.bottom - (aimMax / 100) * areaHeight
          drawAutoZoneCeiling(ctx, chartArea, { startPx, endPx, ceilingY }, isLargest ? `aim ≤ ${aimMax}%` : null,
            { colour: themeColors.value.auto })
        }
      } else {
      // Target line (red for import, green for export)
      ctx.beginPath()
      ctx.strokeStyle = isImport ? 'rgba(231, 76, 60, 0.85)' : 'rgba(39, 174, 96, 0.85)'
      ctx.lineWidth = 1.5
      ctx.moveTo(startPx, targetY)
      ctx.lineTo(endPx, targetY)
      ctx.stroke()

      // Only draw label and arrow on the largest segment
      if (isLargest) {
        const label = zoneChartLabel(zone)
        const textColor = isImport ? '#c0392b' : '#1e8449'
        const arrowColor = isImport ? 'rgba(231, 76, 60, 0.9)' : 'rgba(39, 174, 96, 0.9)'
        const arrowSize = 9
        const arrowGap = 5

        ctx.font = 'bold 11px sans-serif'
        const fullTextWidth = ctx.measureText(label).width
        const shortLabel = zoneShortChartLabel(zone)

        let displayLabel = null
        if (width > fullTextWidth + 16) {
          displayLabel = label
        } else {
          const shortWidth = ctx.measureText(shortLabel).width
          if (width > shortWidth + 8) {
            displayLabel = shortLabel
          }
        }

        const arrowTip = arrowGap
        const arrowBase = arrowGap + arrowSize * 1.5
        const textOffset = arrowBase + 5

        const pillBg = 'rgba(255, 255, 255, 0.92)'
        const pillBorder = isImport ? 'rgba(231, 76, 60, 0.5)' : 'rgba(39, 174, 96, 0.5)'
        const labelPadX = 6
        const labelPadY = 3
        const pillRadius = 4

        if (isImport) {
          ctx.beginPath()
          ctx.moveTo(centerX, targetY + arrowTip)
          ctx.lineTo(centerX - arrowSize, targetY + arrowBase)
          ctx.lineTo(centerX + arrowSize, targetY + arrowBase)
          ctx.closePath()
          ctx.fillStyle = arrowColor
          ctx.fill()
          if (displayLabel) {
            const labelW = ctx.measureText(displayLabel).width
            const pillW = labelW + labelPadX * 2
            const pillH = 14 + labelPadY * 2
            let labelCenterX = centerX
            const minCenter = chartArea.left + pillW / 2 + 2
            const maxCenter = chartArea.right - pillW / 2 - 2
            labelCenterX = Math.max(minCenter, Math.min(maxCenter, labelCenterX))
            const pillX = labelCenterX - pillW / 2
            const pillY = targetY + textOffset - labelPadY

            ctx.fillStyle = pillBg
            if (ctx.roundRect) {
              ctx.beginPath()
              ctx.roundRect(pillX, pillY, pillW, pillH, pillRadius)
              ctx.fill()
              ctx.strokeStyle = pillBorder
              ctx.lineWidth = 1
              ctx.stroke()
            } else {
              ctx.fillRect(pillX, pillY, pillW, pillH)
              ctx.strokeStyle = pillBorder
              ctx.lineWidth = 1
              ctx.strokeRect(pillX, pillY, pillW, pillH)
            }

            ctx.fillStyle = textColor
            ctx.textAlign = 'center'
            ctx.textBaseline = 'top'
            ctx.fillText(displayLabel, labelCenterX, targetY + textOffset)
          }
        } else {
          ctx.beginPath()
          ctx.moveTo(centerX, targetY - arrowTip)
          ctx.lineTo(centerX - arrowSize, targetY - arrowBase)
          ctx.lineTo(centerX + arrowSize, targetY - arrowBase)
          ctx.closePath()
          ctx.fillStyle = arrowColor
          ctx.fill()
          if (displayLabel) {
            const labelW = ctx.measureText(displayLabel).width
            const pillW = labelW + labelPadX * 2
            const pillH = 14 + labelPadY * 2
            let labelCenterX = centerX
            const minCenter = chartArea.left + pillW / 2 + 2
            const maxCenter = chartArea.right - pillW / 2 - 2
            labelCenterX = Math.max(minCenter, Math.min(maxCenter, labelCenterX))
            const pillX = labelCenterX - pillW / 2
            const pillY = targetY - textOffset - 14 - labelPadY

            ctx.fillStyle = pillBg
            if (ctx.roundRect) {
              ctx.beginPath()
              ctx.roundRect(pillX, pillY, pillW, pillH, pillRadius)
              ctx.fill()
              ctx.strokeStyle = pillBorder
              ctx.lineWidth = 1
              ctx.stroke()
            } else {
              ctx.fillRect(pillX, pillY, pillW, pillH)
              ctx.strokeStyle = pillBorder
              ctx.lineWidth = 1
              ctx.strokeRect(pillX, pillY, pillW, pillH)
            }

            ctx.fillStyle = textColor
            ctx.textAlign = 'center'
            ctx.textBaseline = 'bottom'
            ctx.fillText(displayLabel, labelCenterX, targetY - textOffset)
          }
        }
      }
      }

      // Boundary type icons at zone edges (an Auto zone's along the bottom, like an import zone's)
      const iconSize = 14
      const iconPad = 3
      // None for the default's gaps: their edges are the neighbouring zones' edges, which carry the icons
      const edges = seg.isDefault ? [] : [
        { px: startPx, type: seg.startTimeType },
        { px: endPx, type: seg.endTimeType }
      ]

      for (const edge of edges) {
        const isFixed = edge.type === 'fixed-time'
        const iconY = isImport || isAuto
          ? chartArea.bottom - iconSize - iconPad
          : chartArea.top + iconPad
        const iconX = edge.px - iconSize / 2

        const cx = iconX + iconSize / 2
        const cy = iconY + iconSize / 2
        const radius = iconSize / 2 + 2
        ctx.beginPath()
        ctx.arc(cx, cy, radius, 0, Math.PI * 2)
        ctx.fillStyle = 'rgba(255, 255, 255, 0.9)'
        ctx.fill()
        ctx.strokeStyle = isAuto
          ? themeColors.value.auto
          : isImport
            ? 'rgba(231, 76, 60, 0.4)'
            : 'rgba(39, 174, 96, 0.4)'
        ctx.lineWidth = 1
        ctx.stroke()

        const iconColor = isAuto ? themeColors.value.auto : isImport ? '#c0392b' : '#1e8449'

        if (isFixed) {
          drawClockIcon(ctx, cx, cy, iconSize * 0.4, iconColor)
        } else {
          drawBoltIcon(ctx, cx, cy, iconSize * 0.4, iconColor)
        }
      }
    }

    ctx.restore()
  }
}

function drawClockIcon(ctx, cx, cy, r, color) {
  ctx.beginPath()
  ctx.arc(cx, cy, r, 0, Math.PI * 2)
  ctx.strokeStyle = color
  ctx.lineWidth = 1.5
  ctx.stroke()
  // Hour hand (pointing to 12)
  ctx.beginPath()
  ctx.moveTo(cx, cy)
  ctx.lineTo(cx, cy - r * 0.65)
  ctx.strokeStyle = color
  ctx.lineWidth = 1.5
  ctx.stroke()
  // Minute hand (pointing to 3)
  ctx.beginPath()
  ctx.moveTo(cx, cy)
  ctx.lineTo(cx + r * 0.5, cy)
  ctx.stroke()
}

function drawBoltIcon(ctx, cx, cy, r, color) {
  const s = r * 1.1
  ctx.beginPath()
  ctx.moveTo(cx + s * 0.1, cy - s)
  ctx.lineTo(cx - s * 0.4, cy + s * 0.1)
  ctx.lineTo(cx + s * 0.05, cy + s * 0.1)
  ctx.lineTo(cx - s * 0.1, cy + s)
  ctx.lineTo(cx + s * 0.4, cy - s * 0.1)
  ctx.lineTo(cx - s * 0.05, cy - s * 0.1)
  ctx.closePath()
  ctx.fillStyle = color
  ctx.fill()
}

// --- Target drag state (arrow dragging) ---
const targetDragState = {
  active: false,
  ruleId: null,
  zone: null,
  startY: 0,
  currentY: 0,
  currentPercent: 0,
  didMove: false
}

// --- Edge drag state (zone start/end time dragging) ---
const edgeDragState = {
  active: false,
  ruleId: null,
  zone: null,
  edge: null, // 'start' or 'end'
  startX: 0,
  currentX: 0,
  currentMinutes: 0,
  didMove: false
}

let suppressNextClick = false
let mouseDownX = null
let mouseDownY = null
const DRAG_THRESHOLD_PX = 10
const ARROW_HIT_RADIUS = 18
const EDGE_HIT_PX = 8
const EDGE_HOLD_DELAY_MS = 200

// Pending edge drag — armed after a hold delay, only then promoted to active
const edgeDragPending = {
  active: false,
  zone: null,
  edge: null,
  startX: 0,
  timerId: null
}

function armEdgeDrag() {
  if (!edgeDragPending.active) return
  edgeDragState.active = true
  edgeDragState.ruleId = edgeDragPending.zone.ruleId
  edgeDragState.zone = edgeDragPending.zone
  edgeDragState.edge = edgeDragPending.edge
  edgeDragState.startX = edgeDragPending.startX
  edgeDragState.currentX = edgeDragPending.startX
  edgeDragState.currentMinutes = edgeDragPending.edge === 'start'
    ? edgeDragPending.zone.startMinutes
    : edgeDragPending.zone.endMinutes
  edgeDragState.didMove = false
  edgeDragPending.active = false
  edgeDragPending.timerId = null
}

function cancelEdgeDragPending() {
  if (edgeDragPending.timerId) {
    clearTimeout(edgeDragPending.timerId)
    edgeDragPending.timerId = null
  }
  edgeDragPending.active = false
  edgeDragPending.zone = null
  edgeDragPending.edge = null
}

/**
 * Check if a point is near a draggable edge of a zone (fixed-time only).
 * Returns { zone, edge } if hit, null otherwise.
 */
function hitTestZoneEdge(x, y, chart) {
  const zones = props.zones
  const xScale = chart.scales.x
  const chartArea = chart.chartArea
  if (!xScale || !chartArea) return null
  if (y < chartArea.top || y > chartArea.bottom) return null

  const hits = []
  for (const zone of zones) {
    // Use display segments so edges are tested at their visual positions
    const segs = getDisplaySegments(zone)
    for (const seg of segs) {
      if (zone.startTimeType === 'fixed-time') {
        const edgePx = xScale.getPixelForValue(seg.startMinutes)
        const dist = Math.abs(x - edgePx)
        if (dist <= EDGE_HIT_PX) {
          hits.push({ zone, edge: 'start', dist, edgePx })
        }
      }
      if (zone.endTimeType === 'fixed-time') {
        const edgePx = xScale.getPixelForValue(seg.endMinutes)
        const dist = Math.abs(x - edgePx)
        if (dist <= EDGE_HIT_PX) {
          hits.push({ zone, edge: 'end', dist, edgePx })
        }
      }
    }
  }

  if (hits.length === 0) return null
  if (hits.length === 1) return hits[0]

  // Sort by distance — closest edge wins
  hits.sort((a, b) => a.dist - b.dist)

  // If top two are at the same pixel (shared boundary), disambiguate:
  // mouse left of edge → prefer 'end' (left zone), mouse right → prefer 'start' (right zone)
  if (Math.abs(hits[0].dist - hits[1].dist) < 1) {
    const edgePx = hits[0].edgePx
    if (x >= edgePx) {
      const startHit = hits.find(h => h.edge === 'start')
      if (startHit) return startHit
    } else {
      const endHit = hits.find(h => h.edge === 'end')
      if (endHit) return endHit
    }
  }

  return hits[0]
}

/**
 * Check if a point is near a zone's arrow.
 * Returns the zone if hit, null otherwise.
 */
function hitTestArrow(x, y, chart) {
  const zones = props.zones
  const xScale = chart.scales.x
  const yChargeScale = chart.scales.yCharge
  if (!xScale || !yChargeScale) return null

  for (const zone of zones) {
    // An Auto zone has no arrow to drag
    if (isAutoZone(zone)) continue
    // For wrapped zones, test arrow on the largest display segment
    const segs = getDisplaySegments(zone)
    let largestSeg = segs[0]
    for (const seg of segs) {
      if ((seg.endMinutes - seg.startMinutes) > (largestSeg.endMinutes - largestSeg.startMinutes)) {
        largestSeg = seg
      }
    }

    const startPx = xScale.getPixelForValue(largestSeg.startMinutes)
    const endPx = xScale.getPixelForValue(largestSeg.endMinutes)
    const centerX = startPx + (endPx - startPx) / 2
    const targetY = yChargeScale.getPixelForValue(zone.targetPercent)

    const isImport = zone.action === 'import'
    const arrowGap = 6
    const arrowCenterY = isImport
      ? targetY + arrowGap + 6
      : targetY - arrowGap - 6

    const dx = Math.abs(x - centerX)
    const dy = Math.abs(y - arrowCenterY)
    if (dx < ARROW_HIT_RADIUS && dy < ARROW_HIT_RADIUS) {
      return zone
    }
  }
  return null
}

// Re-entrancy guard
let isUpdating = false

const zoneInteractionPlugin = {
  id: 'zoneInteraction',

  afterDraw(chart) {
    if (props.chartMode !== 'battery') return

    const ctx = chart.ctx
    const chartArea = chart.chartArea
    if (!chartArea) return

    // Draw target drag preview
    if (targetDragState.active && targetDragState.didMove) {
      const zone = targetDragState.zone
      const xScale = chart.scales.x
      const yChargeScale = chart.scales.yCharge
      if (xScale && yChargeScale) {
        const startPx = xScale.getPixelForValue(zone.startMinutes)
        const endPx = xScale.getPixelForValue(zone.endMinutes)
        const width = endPx - startPx
        const newTargetY = yChargeScale.getPixelForValue(targetDragState.currentPercent)
        const isImport = zone.action === 'import'
        const centerX = startPx + width / 2

        ctx.save()

        // Preview dashed target line
        ctx.setLineDash([5, 4])
        ctx.strokeStyle = isImport ? 'rgba(231, 76, 60, 0.6)' : 'rgba(39, 174, 96, 0.6)'
        ctx.lineWidth = 2
        ctx.beginPath()
        ctx.moveTo(startPx, newTargetY)
        ctx.lineTo(endPx, newTargetY)
        ctx.stroke()
        ctx.setLineDash([])

        // Preview arrow
        const arrowSize = 8
        const arrowGap = 6
        const arrowTip = arrowGap
        const arrowBase = arrowGap + arrowSize * 1.5
        const arrowColor = isImport ? 'rgba(231, 76, 60, 0.85)' : 'rgba(39, 174, 96, 0.85)'

        ctx.beginPath()
        if (isImport) {
          ctx.moveTo(centerX, newTargetY + arrowTip)
          ctx.lineTo(centerX - arrowSize, newTargetY + arrowBase)
          ctx.lineTo(centerX + arrowSize, newTargetY + arrowBase)
        } else {
          ctx.moveTo(centerX, newTargetY - arrowTip)
          ctx.lineTo(centerX - arrowSize, newTargetY - arrowBase)
          ctx.lineTo(centerX + arrowSize, newTargetY - arrowBase)
        }
        ctx.closePath()
        ctx.fillStyle = arrowColor
        ctx.fill()

        // Percentage label
        const label = `${targetDragState.currentPercent}%`
        ctx.font = 'bold 12px sans-serif'
        ctx.fillStyle = arrowColor
        ctx.textAlign = 'center'
        const textOffset = arrowBase + 4
        if (isImport) {
          ctx.textBaseline = 'top'
          ctx.fillText(label, centerX, newTargetY + textOffset)
        } else {
          ctx.textBaseline = 'bottom'
          ctx.fillText(label, centerX, newTargetY - textOffset)
        }

        ctx.restore()
      }
    }

    // Draw edge drag preview
    if (edgeDragState.active && edgeDragState.didMove) {
      const zone = edgeDragState.zone
      const xScale = chart.scales.x
      if (xScale) {
        const newEndPx = xScale.getPixelForValue(edgeDragState.currentMinutes)

        ctx.save()

        // Vertical line at new end position
        ctx.setLineDash([5, 4])
        ctx.strokeStyle = 'rgba(128, 128, 128, 0.8)'
        ctx.lineWidth = 2
        ctx.beginPath()
        ctx.moveTo(newEndPx, chartArea.top)
        ctx.lineTo(newEndPx, chartArea.bottom)
        ctx.stroke()
        ctx.setLineDash([])

        // Time label
        const timeText = formatMinutes(edgeDragState.currentMinutes)
        ctx.font = 'bold 11px sans-serif'
        const textW = ctx.measureText(timeText).width
        const pad = 4
        const labelY = chartArea.bottom + 2
        ctx.fillStyle = 'rgba(80, 80, 80, 0.9)'
        if (ctx.roundRect) {
          ctx.beginPath()
          ctx.roundRect(newEndPx - textW / 2 - pad, labelY, textW + pad * 2, 16, 3)
          ctx.fill()
        } else {
          ctx.fillRect(newEndPx - textW / 2 - pad, labelY, textW + pad * 2, 16)
        }
        ctx.fillStyle = '#ffffff'
        ctx.textAlign = 'center'
        ctx.textBaseline = 'top'
        ctx.fillText(timeText, newEndPx, labelY + 2)

        ctx.restore()
      }
    }
  },

  afterEvent(chart, args) {
    if (props.chartMode !== 'battery') return
    if (isUpdating) return
    const event = args.event
    const chartArea = chart.chartArea
    const xScale = chart.scales.x
    const yChargeScale = chart.scales.yCharge
    if (!chartArea || !xScale) return

    // Check if event is within chart area vertically
    const inChartArea = event.y >= chartArea.top && event.y <= chartArea.bottom
      && event.x >= chartArea.left && event.x <= chartArea.right

    if (event.type === 'mousedown' || event.type === 'pointerdown' || event.type === 'touchstart') {
      if (!inChartArea) return

      mouseDownX = event.x
      mouseDownY = event.y

      // Check if mousedown is on an arrow
      const hitArrowZone = hitTestArrow(event.x, event.y, chart)
      if (hitArrowZone) {
        targetDragState.active = true
        targetDragState.ruleId = hitArrowZone.ruleId
        targetDragState.zone = hitArrowZone
        targetDragState.startY = event.y
        targetDragState.currentY = event.y
        targetDragState.currentPercent = hitArrowZone.targetPercent
        targetDragState.didMove = false
        chart.canvas.style.cursor = 'ns-resize'
        return
      }

      // Check if mousedown is on a zone edge (fixed-time only)
      // Don't activate immediately — require a hold delay to avoid accidental drags
      const hitEdge = hitTestZoneEdge(event.x, event.y, chart)
      if (hitEdge) {
        edgeDragPending.active = true
        edgeDragPending.zone = hitEdge.zone
        edgeDragPending.edge = hitEdge.edge
        edgeDragPending.startX = event.x
        edgeDragPending.timerId = setTimeout(() => armEdgeDrag(), EDGE_HOLD_DELAY_MS)
        return
      }

      return
    }

    if (event.type === 'mousemove' || event.type === 'pointermove' || event.type === 'touchmove') {
      // Target arrow drag
      if (targetDragState.active) {
        const dy = Math.abs(event.y - targetDragState.startY)
        if (!targetDragState.didMove && dy < DRAG_THRESHOLD_PX) return

        targetDragState.didMove = true
        targetDragState.currentY = Math.max(chartArea.top, Math.min(event.y, chartArea.bottom))

        if (yChargeScale) {
          const rawPercent = yChargeScale.getValueForPixel(targetDragState.currentY)
          targetDragState.currentPercent = Math.max(0, Math.min(100, Math.round(rawPercent)))
        }

        chart.canvas.style.cursor = 'ns-resize'
        args.changed = true
        return
      }

      // Edge drag
      if (edgeDragState.active) {
        const dx = Math.abs(event.x - edgeDragState.startX)
        if (!edgeDragState.didMove && dx < DRAG_THRESHOLD_PX) return

        edgeDragState.didMove = true
        edgeDragState.currentX = Math.max(chartArea.left, Math.min(event.x, chartArea.right))

        const rawMinutes = xScale.getValueForPixel(edgeDragState.currentX)
        const snapped = Math.round(rawMinutes / 30) * 30
        if (edgeDragState.edge === 'start') {
          edgeDragState.currentMinutes = Math.max(
            0,
            Math.min(edgeDragState.zone.endMinutes - 30, snapped)
          )
        } else {
          edgeDragState.currentMinutes = Math.max(
            edgeDragState.zone.startMinutes + 30,
            Math.min(1440, snapped)
          )
        }

        chart.canvas.style.cursor = 'col-resize'
        args.changed = true
        return
      }

      // Hover cursor
      if (inChartArea) {
        const hitArrowZone = hitTestArrow(event.x, event.y, chart)
        if (hitArrowZone) {
          chart.canvas.style.cursor = 'ns-resize'
        } else {
          const hitEdge = hitTestZoneEdge(event.x, event.y, chart)
          if (hitEdge) {
            chart.canvas.style.cursor = 'col-resize'
          } else {
            const hoverMinutes = xScale.getValueForPixel(event.x)
            const overZone = zoneAtMinute(props.zones, Math.round(hoverMinutes))
            chart.canvas.style.cursor = overZone ? 'pointer' : 'crosshair'
          }
        }
      } else {
        chart.canvas.style.cursor = ''
      }
      return
    }

    if (event.type === 'mouseup' || event.type === 'pointerup' || event.type === 'touchend') {
      // Target arrow drag end
      if (targetDragState.active) {
        chart.canvas.style.cursor = ''

        if (targetDragState.didMove) {
          suppressNextClick = true
          emit('update-target', {
            ruleId: targetDragState.ruleId,
            targetPercent: targetDragState.currentPercent
          })
        }

        targetDragState.active = false
        targetDragState.didMove = false
        targetDragState.ruleId = null
        targetDragState.zone = null
        args.changed = true
        return
      }

      // Cancel pending edge drag if mouseup before hold delay
      if (edgeDragPending.active) {
        cancelEdgeDragPending()
        // Let the click event fire normally (will open zone editor)
      }

      // Edge drag end
      if (edgeDragState.active) {
        chart.canvas.style.cursor = ''

        if (edgeDragState.didMove) {
          suppressNextClick = true
          emit('update-edge-time', {
            ruleId: edgeDragState.ruleId,
            edge: edgeDragState.edge,
            minutes: edgeDragState.currentMinutes
          })
        }

        edgeDragState.active = false
        edgeDragState.didMove = false
        edgeDragState.ruleId = null
        edgeDragState.zone = null
        args.changed = true
        return
      }

      return
    }

    if (event.type === 'mouseout') {
      cancelEdgeDragPending()
      if (targetDragState.active) {
        chart.canvas.style.cursor = ''
        targetDragState.active = false
        targetDragState.didMove = false
        targetDragState.ruleId = null
        targetDragState.zone = null
        args.changed = true
        return
      }
      if (edgeDragState.active) {
        chart.canvas.style.cursor = ''
        edgeDragState.active = false
        edgeDragState.didMove = false
        edgeDragState.ruleId = null
        edgeDragState.zone = null
        args.changed = true
      }
      return
    }

    if (event.type === 'click') {
      // Suppress click if we just finished an arrow/edge drag
      if (suppressNextClick) {
        suppressNextClick = false
        mouseDownX = null
        return
      }

      if (!inChartArea) { mouseDownX = null; return }

      // Detect if this click followed a drag (mouse moved significantly from mousedown)
      const wasDrag = mouseDownX !== null &&
        (Math.abs(event.x - mouseDownX) > DRAG_THRESHOLD_PX || Math.abs(event.y - mouseDownY) > DRAG_THRESHOLD_PX)

      if (wasDrag) {
        // Only allow drag-to-create over unzoned time
        const startMinutes = xScale.getValueForPixel(mouseDownX)
        const endMinutes = xScale.getValueForPixel(event.x)
        const dragStart = Math.round(Math.min(startMinutes, endMinutes) / 30) * 30
        const dragEnd = Math.round(Math.max(startMinutes, endMinutes) / 30) * 30
        mouseDownX = null

        if (dragStart >= dragEnd) return

        // Check entire drag range is free of manual zones (a new zone may sit inside an Auto zone, and wins over it)
        const overlapsZone = manualZones(props.zones).some(z => {
          // Check if the drag range [dragStart, dragEnd) overlaps with any segment of this zone
          if (z.endMinutes <= 1440) {
            return dragStart < z.endMinutes && dragEnd > z.startMinutes
          }
          // Wrapped zone: check against both segments
          return (dragStart < 1440 && dragEnd > z.startMinutes) || (dragStart < (z.endMinutes - 1440) && dragEnd > 0)
        })
        if (overlapsZone) return

        // Treat as drag-to-create
        const midMinutes = (dragStart + dragEnd) / 2
        const selection = getSmartSelection(midMinutes)
        if (selection) {
          // Use the dragged range but keep the smart suggestions
          selection.startMinutes = dragStart
          selection.endMinutes = dragEnd
          emit('create-zone', selection)
        } else {
          emit('create-zone', { startMinutes: dragStart, endMinutes: dragEnd })
        }
        return
      }

      mouseDownX = null

      // Don't open editor if clicking on an arrow (drag handles it)
      if (hitTestArrow(event.x, event.y, chart)) return

      // A tap on the predicted line is asking "why?", which its tooltip answers: not for a zone editor to open over it
      const onPredictedLine = chart.getElementsAtEventForMode(event.native || event, 'nearest', { intersect: true }, false)
        .some(element => chart.data.datasets[element.datasetIndex] && chart.data.datasets[element.datasetIndex].label === 'Predicted battery %')
      if (onPredictedLine) return

      // Check if clicked on an existing zone: a manual zone inside an Auto zone opens the manual one. To add a zone
      // inside an Auto zone, drag across it.
      const clickMinutes = xScale.getValueForPixel(event.x)
      const clickedZone = zoneAtMinute(props.zones, Math.round(clickMinutes))
      if (clickedZone) {
        emit('edit-zone', clickedZone.ruleId)
      } else {
        // Smart select: detect price region and suggest a zone
        const selection = getSmartSelection(clickMinutes)
        if (selection) {
          emit('create-zone', selection)
        }
      }
    }
  }
}

/**
 * Build a rule-type key from a rule type object (mirrors ZoneEditorModal's getRuleTypeKey).
 */
function getRuleTypeKey(ruleType) {
  let key = ruleType.type
  if (ruleType.priceType) key += ':' + ruleType.priceType
  if (ruleType.regionType) key += ':' + ruleType.regionType
  if (ruleType.extremaType) key += ':' + ruleType.extremaType
  return key
}

/**
 * Pick the best rule type key for a boundary, preferring price-based rules
 * that align with the suggested action.
 */
function pickBestRuleTypeKey(availableTypes, action) {
  let bestType = availableTypes[0] // fixed-time fallback
  let bestScore = 0

  for (const rt of availableTypes) {
    if (rt.type === 'fixed-time') continue

    let score = 1 // any price-based rule beats fixed-time

    // Crossover types: strong match when aligned with action
    if (rt.type === 'export-exceeds-import') score += action === 'export' ? 5 : 2
    if (rt.type === 'import-exceeds-export') score += action === 'import' ? 5 : 2

    // Extrema boundary: most descriptive — prefer over crossovers when aligned
    if (rt.type === 'local-extrema-boundary') {
      score += rt.priceType === action ? 6 : 1
    }

    // Peak/trough: prefer matching price type
    if (rt.type === 'local-peak-trough') {
      score += rt.priceType === action ? 3 : 1
    }

    if (score > bestScore) {
      bestScore = score
      bestType = rt
    }
  }

  return getRuleTypeKey(bestType)
}

/**
 * Analyze a time range against pricing data to suggest action, target, and rule types.
 * Used by both the smart-click (region detection) and drag paths.
 */
function analyzePriceRange(startMinutes, endMinutes) {
  const pricingData = props.pricingData
  if (!pricingData || pricingData.length === 0) return {}

  // Find the slot at startMinutes
  let startSlotIndex = -1
  for (let i = pricingData.length - 1; i >= 0; i--) {
    if (pricingData[i].timeMinutes <= startMinutes) {
      startSlotIndex = i
      break
    }
  }
  if (startSlotIndex === -1) return {}

  const currentImport = pricingData[startSlotIndex].importPrice
  const currentExport = pricingData[startSlotIndex].exportPrice

  // Determine action from price change direction at the start boundary
  let suggestedAction = 'import'
  let suggestedTargetPercent = 95

  // Find the price in the slot just before startMinutes (may be a different price level)
  let prevSlotIndex = -1
  for (let i = pricingData.length - 1; i >= 0; i--) {
    if (pricingData[i].timeMinutes < startMinutes) {
      prevSlotIndex = i
      break
    }
  }

  if (prevSlotIndex >= 0) {
    const prevImport = pricingData[prevSlotIndex].importPrice
    const prevExport = pricingData[prevSlotIndex].exportPrice

    if (prevImport !== currentImport || prevExport !== currentExport) {
      // Price changed at this boundary — use direction
      const exportOpportunity = currentExport - prevExport
      const importOpportunity = prevImport - currentImport

      if (exportOpportunity > importOpportunity) {
        suggestedAction = 'export'
        suggestedTargetPercent = 10
      }
    } else {
      // No price change at start — use relative levels
      suggestedAction = getActionFromLevels(currentImport, currentExport, pricingData)
      suggestedTargetPercent = suggestedAction === 'export' ? 10 : 95
    }
  } else {
    // First region of the day
    suggestedAction = getActionFromLevels(currentImport, currentExport, pricingData)
    suggestedTargetPercent = suggestedAction === 'export' ? 10 : 95
  }

  // Pick best rule types for start and end boundaries
  const startRuleTypes = getAvailableRuleTypes(startMinutes, pricingData)
  const endRuleTypes = getAvailableRuleTypes(endMinutes, pricingData)

  return {
    suggestedAction,
    suggestedTargetPercent,
    suggestedStartRuleTypeKey: pickBestRuleTypeKey(startRuleTypes, suggestedAction),
    suggestedEndRuleTypeKey: pickBestRuleTypeKey(endRuleTypes, suggestedAction)
  }
}

/**
 * Fallback: determine action from relative price levels when there's no
 * boundary transition to analyze.
 */
function getActionFromLevels(currentImport, currentExport, pricingData) {
  const importAvg = calculateAveragePrice(pricingData, 'importPrice')
  const exportAvg = calculateAveragePrice(pricingData, 'exportPrice')

  const isCheapImport = importAvg !== null && currentImport <= importAvg * 0.75
  const isExpensiveExport = exportAvg !== null && currentExport >= exportAvg * 1.25

  if (isCheapImport && isExpensiveExport) {
    // Both apply — prefer whichever is further from its threshold
    const importDistance = (importAvg * 0.75 - currentImport) / importAvg
    const exportDistance = (currentExport - exportAvg * 1.25) / exportAvg
    return exportDistance >= importDistance ? 'export' : 'import'
  }
  if (isExpensiveExport) return 'export'
  if (isCheapImport) return 'import'

  // Neither clearly cheap nor expensive — fall back to relative comparison
  if (currentExport > currentImport) return 'export'
  return 'import'
}

/**
 * Smart zone selection: finds the contiguous price region around the click,
 * constrains by existing zones, then analyzes for suggestions.
 */
function getSmartSelection(clickMinutes) {
  const pricingData = props.pricingData
  // A new zone has to fit around the manual zones only: inside an Auto zone it wins over it
  const zones = manualZones(props.zones)

  if (!pricingData || pricingData.length === 0) return null

  // Find the slot containing the click
  let slotIndex = -1
  for (let i = pricingData.length - 1; i >= 0; i--) {
    if (pricingData[i].timeMinutes <= clickMinutes) {
      slotIndex = i
      break
    }
  }
  if (slotIndex === -1) return null

  const currentSlot = pricingData[slotIndex]
  const currentImport = currentSlot.importPrice
  const currentExport = currentSlot.exportPrice

  // Expand backwards to find region start
  let regionStartIndex = slotIndex
  while (regionStartIndex > 0 &&
    pricingData[regionStartIndex - 1].importPrice === currentImport &&
    pricingData[regionStartIndex - 1].exportPrice === currentExport) {
    regionStartIndex--
  }

  // Expand forwards to find region end
  let regionEndIndex = slotIndex
  while (regionEndIndex < pricingData.length - 1 &&
    pricingData[regionEndIndex + 1].importPrice === currentImport &&
    pricingData[regionEndIndex + 1].exportPrice === currentExport) {
    regionEndIndex++
  }

  let regionStart = pricingData[regionStartIndex].timeMinutes
  let regionEnd = regionEndIndex < pricingData.length - 1
    ? pricingData[regionEndIndex + 1].timeMinutes
    : 1440

  // Constrain by existing zones
  for (const zone of zones) {
    if (zone.endMinutes > regionStart && zone.endMinutes <= clickMinutes) {
      regionStart = Math.max(regionStart, zone.endMinutes)
    }
    if (zone.startMinutes < regionEnd && zone.startMinutes >= clickMinutes) {
      regionEnd = Math.min(regionEnd, zone.startMinutes)
    }
  }

  // Snap to 30-minute boundaries
  regionStart = Math.round(regionStart / 30) * 30
  regionEnd = Math.round(regionEnd / 30) * 30

  if (regionEnd <= regionStart) return null

  return {
    startMinutes: regionStart,
    endMinutes: regionEnd,
    ...analyzePriceRange(regionStart, regionEnd)
  }
}

// One bar of a cost chart: the net cost in £ (import − export − VPP), carrying the VPP part for the tooltip.
function costPoint(x, p) {
  return { x, y: netCostPence(p) / 100, vpp: vppEarningsPence(p) / 100 }
}

const ASSUMED_PRICE_DASH = [3, 3]

// The prediction's bars for any energy chart, in the real bars' colours and positions (solar, import and discharge up; use,
// export and charge down), faint and dashed. `points` are [{ x, solarKwh, houseKwh, carKwh, boostKwh, importKwh, exportKwh,
// chargeKwh, dischargeKwh }]: the grid and battery flows only where the prediction carries them (the past-day recap's
// bars are solar and use alone), and the car and the planned usage only when there is some, each apart from the house.
function forecastEnergyDatasets(points, base) {
  const bar = (label, key, sign, rgb, order) => ({
    ...base,
    label,
    data: points.map(f => ({ x: f.x, y: sign * (f[key] || 0) })),
    backgroundColor: `rgba(${rgb}, 0.15)`,
    borderColor: `rgba(${rgb}, 0.85)`,
    order
  })
  const datasets = [
    bar('Forecast solar', 'solarKwh', 1, '241, 196, 15', 8),
    bar('Forecast use', 'houseKwh', -1, '155, 89, 182', 9)
  ]
  if (points.some(f => f.importKwh != null)) {
    datasets.push(
      bar('Forecast import', 'importKwh', 1, '231, 76, 60', 10),
      bar('Forecast export', 'exportKwh', -1, '39, 174, 96', 11),
      bar('Forecast discharge', 'dischargeKwh', 1, '230, 126, 34', 12),
      bar('Forecast charge', 'chargeKwh', -1, '52, 152, 219', 13)
    )
  }
  if (points.some(f => f.carKwh > 0)) datasets.push(bar('Forecast car', 'carKwh', -1, '26, 188, 156', 14))
  if (points.some(f => f.boostKwh > 0)) datasets.push(bar(`Forecast ${PLANNED_USAGE_LABEL.toLowerCase()}`, 'boostKwh', -1, '232, 67, 147', 15))
  return datasets
}

const chartData = computed(() => {
  const todayOnly = props.pricingData.filter(d => d.timeMinutes <= 1440)
  // The import line, with the smart charges Octopus has planned dipping it (a copy for drawing: pricingData itself is untouched)
  const importData = importLineWithDispatches(todayOnly, props.plannedImportRuns)
  const exportData = todayOnly.map(d => ({ x: d.timeMinutes, y: d.exportPrice }))

  const datasets = []

  if (props.chartMode === 'energy') {
    // Stacked energy bar datasets — positive stack up, negative stack down.
    // Grid and Battery are split into positive/negative datasets.
    if (props.energyHistory.length > 0) {
      const barBase = { type: 'bar', yAxisID: 'yEnergy', barPercentage: 1.0, categoryPercentage: 1.0, borderWidth: 1, grouped: !hasRecap.value }
      const toXY = (p, val) => ({ x: p.hour * 60 + 30, y: val })
      const pos = v => v > 0 ? v : 0
      const neg = v => v < 0 ? v : 0

      datasets.push(
        {
          ...barBase,
          label: 'Solar',
          data: props.energyHistory.map(p => toXY(p, p.solarKwh)),
          backgroundColor: 'rgba(241, 196, 15, 0.7)',
          borderColor: '#f1c40f',
          stack: 'energy',
          order: 2
        },
        {
          ...barBase,
          label: 'House',
          data: props.energyHistory.map(p => toXY(p, -p.houseKwh)),
          backgroundColor: 'rgba(155, 89, 182, 0.7)',
          borderColor: '#9b59b6',
          stack: 'energy',
          order: 3
        },
        {
          ...barBase,
          label: 'Import',
          data: props.energyHistory.map(p => toXY(p, pos(p.gridKwh))),
          backgroundColor: 'rgba(231, 76, 60, 0.7)',
          borderColor: '#e74c3c',
          stack: 'energy',
          order: 4
        },
        {
          ...barBase,
          label: 'Export',
          data: props.energyHistory.map(p => toXY(p, neg(p.gridKwh))),
          backgroundColor: 'rgba(39, 174, 96, 0.7)',
          borderColor: '#27ae60',
          stack: 'energy',
          order: 5
        },
        {
          ...barBase,
          label: 'Discharge',
          data: props.energyHistory.map(p => toXY(p, pos(-p.batteryKwh))),
          backgroundColor: 'rgba(230, 126, 34, 0.7)',
          borderColor: '#e67e22',
          stack: 'energy',
          order: 6
        },
        {
          ...barBase,
          label: 'Charge',
          data: props.energyHistory.map(p => toXY(p, neg(-p.batteryKwh))),
          backgroundColor: 'rgba(52, 152, 219, 0.7)',
          borderColor: '#3498db',
          stack: 'energy',
          order: 7
        }
      )
    }
    // The Auto plan's forecast for the hours still to come, as faint outlined bars in the same stack (so the real
    // bars keep their width), only in hours with no real data yet.
    if (forecastHours.value.length > 0) {
      // Dashed outlines, like the predicted battery % line
      // In the recap they get a stack of their own, drawn over the real bars at the same width (not grouped beside them).
      const forecastBase = {
        type: 'bar', yAxisID: 'yEnergy', barPercentage: 1.0, categoryPercentage: 1.0, borderWidth: 1.5, borderDash: [4, 3],
        stack: hasRecap.value ? 'recap' : 'energy', grouped: !hasRecap.value
      }
      datasets.push(...forecastEnergyDatasets(
        forecastHours.value.map(f => ({ ...f, x: f.hour * 60 + 30, houseKwh: Math.max(0, f.loadKwh - (f.carKwh || 0) - (f.boostKwh || 0)) })),
        forecastBase
      ))
    }
  } else if (props.chartMode === 'daily') {
    // Daily energy bar datasets — same structure as hourly but x = day number
    if (props.dailyEnergy.length > 0) {
      const barBase = { type: 'bar', yAxisID: 'yEnergy', barPercentage: 1.0, categoryPercentage: 1.0, borderWidth: 1 }
      const toXY = (p, val) => ({ x: p.day, y: val })
      const pos = v => v > 0 ? v : 0
      const neg = v => v < 0 ? v : 0

      datasets.push(
        {
          ...barBase,
          label: 'Solar',
          data: props.dailyEnergy.map(p => toXY(p, p.solarKwh)),
          backgroundColor: 'rgba(241, 196, 15, 0.7)',
          borderColor: '#f1c40f',
          stack: 'energy',
          order: 2
        },
        {
          ...barBase,
          label: 'House',
          data: props.dailyEnergy.map(p => toXY(p, -p.houseKwh)),
          backgroundColor: 'rgba(155, 89, 182, 0.7)',
          borderColor: '#9b59b6',
          stack: 'energy',
          order: 3
        },
        {
          ...barBase,
          label: 'Import',
          data: props.dailyEnergy.map(p => toXY(p, pos(p.gridKwh))),
          backgroundColor: 'rgba(231, 76, 60, 0.7)',
          borderColor: '#e74c3c',
          stack: 'energy',
          order: 4
        },
        {
          ...barBase,
          label: 'Export',
          data: props.dailyEnergy.map(p => toXY(p, neg(p.gridKwh))),
          backgroundColor: 'rgba(39, 174, 96, 0.7)',
          borderColor: '#27ae60',
          stack: 'energy',
          order: 5
        },
        {
          ...barBase,
          label: 'Discharge',
          data: props.dailyEnergy.map(p => toXY(p, pos(-p.batteryKwh))),
          backgroundColor: 'rgba(230, 126, 34, 0.7)',
          borderColor: '#e67e22',
          stack: 'energy',
          order: 6
        },
        {
          ...barBase,
          label: 'Charge',
          data: props.dailyEnergy.map(p => toXY(p, neg(-p.batteryKwh))),
          backgroundColor: 'rgba(52, 152, 219, 0.7)',
          borderColor: '#3498db',
          stack: 'energy',
          order: 7
        }
      )
    }
    // The prediction for the rest of today and the days after, in the same stack: today's bar is what has happened so far
    // with what is still to come on top of it
    if (props.forecastDaily.length > 0) {
      datasets.push(...forecastEnergyDatasets(
        props.forecastDaily.map(d => ({ ...d, x: d.day })),
        { type: 'bar', yAxisID: 'yEnergy', barPercentage: 1.0, categoryPercentage: 1.0, borderWidth: 1.5, borderDash: [4, 3], stack: 'energy' }
      ))
    }
  } else if (props.chartMode === 'monthly') {
    // Monthly energy bar datasets — same structure as daily but x = month number (1-12)
    if (props.monthlyEnergy.length > 0) {
      const barBase = { type: 'bar', yAxisID: 'yEnergy', barPercentage: 1.0, categoryPercentage: 1.0, borderWidth: 1 }
      const toXY = (p, val) => ({ x: p.month, y: val })
      const pos = v => v > 0 ? v : 0
      const neg = v => v < 0 ? v : 0

      datasets.push(
        {
          ...barBase,
          label: 'Solar',
          data: props.monthlyEnergy.map(p => toXY(p, p.solarKwh)),
          backgroundColor: 'rgba(241, 196, 15, 0.7)',
          borderColor: '#f1c40f',
          stack: 'energy',
          order: 2
        },
        {
          ...barBase,
          label: 'House',
          data: props.monthlyEnergy.map(p => toXY(p, -p.houseKwh)),
          backgroundColor: 'rgba(155, 89, 182, 0.7)',
          borderColor: '#9b59b6',
          stack: 'energy',
          order: 3
        },
        {
          ...barBase,
          label: 'Import',
          data: props.monthlyEnergy.map(p => toXY(p, pos(p.gridKwh))),
          backgroundColor: 'rgba(231, 76, 60, 0.7)',
          borderColor: '#e74c3c',
          stack: 'energy',
          order: 4
        },
        {
          ...barBase,
          label: 'Export',
          data: props.monthlyEnergy.map(p => toXY(p, neg(p.gridKwh))),
          backgroundColor: 'rgba(39, 174, 96, 0.7)',
          borderColor: '#27ae60',
          stack: 'energy',
          order: 5
        },
        {
          ...barBase,
          label: 'Discharge',
          data: props.monthlyEnergy.map(p => toXY(p, pos(-p.batteryKwh))),
          backgroundColor: 'rgba(230, 126, 34, 0.7)',
          borderColor: '#e67e22',
          stack: 'energy',
          order: 6
        },
        {
          ...barBase,
          label: 'Charge',
          data: props.monthlyEnergy.map(p => toXY(p, neg(-p.batteryKwh))),
          backgroundColor: 'rgba(52, 152, 219, 0.7)',
          borderColor: '#3498db',
          stack: 'energy',
          order: 7
        }
      )
    }
  } else if (props.chartMode === 'cost-hourly') {
    // Hourly net cost bar chart — red if positive (cost), green if negative (income)
    if (props.energyHistory.length > 0) {
      const netData = props.energyHistory.map(p => costPoint(p.hour * 60 + 30, p))
      datasets.push({
        type: 'bar',
        label: 'Net cost',
        data: netData,
        backgroundColor: netData.map(d => d.y >= 0 ? 'rgba(231, 76, 60, 0.7)' : 'rgba(39, 174, 96, 0.7)'),
        borderColor: netData.map(d => d.y >= 0 ? '#e74c3c' : '#27ae60'),
        borderWidth: 1,
        barPercentage: 1.0,
        categoryPercentage: 1.0,
        grouped: !hasRecap.value,
        yAxisID: 'yCostDaily',
        order: 2
      })
    }
    // The prediction for the hours with no real figure yet (in the recap: every predicted hour, over the real bar): faint outlined bars, red for a cost and green for income
    if (forecastCostHours.value.length > 0) {
      const predicted = forecastCostHours.value.map(f => ({ x: f.hour * 60 + 30, y: f.pounds }))
      datasets.push({
        type: 'bar',
        label: 'Predicted net cost',
        data: predicted,
        backgroundColor: predicted.map(d => d.y >= 0 ? 'rgba(231, 76, 60, 0.15)' : 'rgba(39, 174, 96, 0.15)'),
        borderColor: predicted.map(d => d.y >= 0 ? 'rgba(231, 76, 60, 0.85)' : 'rgba(39, 174, 96, 0.85)'),
        borderWidth: 1.5,
        borderDash: [4, 3],
        barPercentage: 1.0,
        categoryPercentage: 1.0,
        grouped: !hasRecap.value,
        yAxisID: 'yCostDaily',
        order: 3
      })
    }
  } else if (props.chartMode === 'cost-daily') {
    // Daily net cost bar chart
    if (props.dailyEnergy.length > 0) {
      const netData = props.dailyEnergy.map(p => costPoint(p.day, p))
      datasets.push({
        type: 'bar',
        label: 'Net cost',
        data: netData,
        backgroundColor: netData.map(d => d.y >= 0 ? 'rgba(231, 76, 60, 0.7)' : 'rgba(39, 174, 96, 0.7)'),
        borderColor: netData.map(d => d.y >= 0 ? '#e74c3c' : '#27ae60'),
        borderWidth: 1,
        barPercentage: 1.0,
        categoryPercentage: 1.0,
        stack: 'cost',
        yAxisID: 'yCostDaily',
        order: 2
      })
    }
    // The predicted net cost of the rest of today and the days after, stacked on today's real figure so far
    if (forecastDailyCost.value.length > 0) {
      const predicted = forecastDailyCost.value.map(f => ({ x: f.day, y: f.pounds }))
      datasets.push({
        type: 'bar',
        label: 'Predicted net cost',
        data: predicted,
        backgroundColor: predicted.map(d => d.y >= 0 ? 'rgba(231, 76, 60, 0.15)' : 'rgba(39, 174, 96, 0.15)'),
        borderColor: predicted.map(d => d.y >= 0 ? 'rgba(231, 76, 60, 0.85)' : 'rgba(39, 174, 96, 0.85)'),
        borderWidth: 1.5,
        borderDash: [4, 3],
        barPercentage: 1.0,
        categoryPercentage: 1.0,
        stack: 'cost',
        yAxisID: 'yCostDaily',
        order: 3
      })
    }
  } else if (props.chartMode === 'cost-monthly') {
    // Monthly net cost bar chart
    if (props.monthlyEnergy.length > 0) {
      const netData = props.monthlyEnergy.map(p => costPoint(p.month, p))
      datasets.push({
        type: 'bar',
        label: 'Net cost',
        data: netData,
        backgroundColor: netData.map(d => d.y >= 0 ? 'rgba(231, 76, 60, 0.7)' : 'rgba(39, 174, 96, 0.7)'),
        borderColor: netData.map(d => d.y >= 0 ? '#e74c3c' : '#27ae60'),
        borderWidth: 1,
        barPercentage: 1.0,
        categoryPercentage: 1.0,
        yAxisID: 'yCostDaily',
        order: 2
      })
    }
  } else {
    // Battery mode — show battery % line and price lines
    if (props.batteryHistory.length > 0) {
      datasets.push({
        label: 'Battery (%)',
        data: props.batteryHistory,
        borderColor: BATTERY_LINE_COLOUR,
        borderWidth: 3,
        pointRadius: 0,
        pointHoverRadius: 0,
        fill: false,
        tension: 0,
        yAxisID: 'yCharge',
        order: 1
      })
    }
    if (props.plannedBatteryLine.length >= 2) {
      // The predicted battery %, carrying the real line on into the future
      datasets.push({
        label: 'Predicted battery %',
        data: props.plannedBatteryLine,
        borderColor: PLANNED_BATTERY_COLOUR,
        backgroundColor: PLANNED_BATTERY_COLOUR,
        borderWidth: 2,
        borderDash: PLANNED_BATTERY_DASH,
        pointRadius: 0,
        pointHoverRadius: 0,
        pointHitRadius: 14,
        pointStyle: plannedBatterySwatch.value,
        fill: false,
        tension: 0,
        yAxisID: 'yCharge',
        order: 1
      })
    }
    datasets.push(
      {
        label: props.pricingAssumed ? 'Import (p/kWh, assumed)' : 'Import (p/kWh)',
        data: importData,
        isImportLine: true,
        borderColor: props.pricingAssumed ? 'rgba(231, 76, 60, 0.55)' : '#e74c3c',
        backgroundColor: 'rgba(231, 76, 60, 0.05)',
        borderWidth: 2,
        borderDash: props.pricingAssumed ? ASSUMED_PRICE_DASH : [],
        pointRadius: 0,
        pointHoverRadius: 0,
        fill: false,
        tension: 0,
        stepped: 'before',
        yAxisID: 'yCost',
        order: 10
      },
      {
        label: props.pricingAssumed ? 'Export (p/kWh, assumed)' : 'Export (p/kWh)',
        data: exportData,
        borderColor: props.pricingAssumed ? 'rgba(39, 174, 96, 0.55)' : '#27ae60',
        backgroundColor: 'rgba(39, 174, 96, 0.05)',
        borderWidth: 2,
        borderDash: props.pricingAssumed ? ASSUMED_PRICE_DASH : [],
        pointRadius: 0,
        pointHoverRadius: 0,
        fill: false,
        tension: 0,
        stepped: 'before',
        yAxisID: 'yCost',
        order: 11
      }
    )
    if (hasPlanLines.value) {
      // No points: they exist so the legend names the plan's lines, which batteryDecisionsPlugin draws.
      const colour = themeColors.value.vppExport
      const legendOnly = { data: [], borderColor: colour, backgroundColor: colour, borderWidth: 2, pointRadius: 0, yAxisID: 'yCharge' }
      const labels = planLegendLabels(props.vppPlan)
      datasets.push(
        { ...legendOnly, label: labels.reserve, borderDash: PLAN_RESERVE_DASH, pointStyle: planSwatches.value.reserve, order: 12 },
        { ...legendOnly, label: labels.hold, borderDash: PLAN_HOLD_DASH, pointStyle: planSwatches.value.hold, order: 13 }
      )
    }
  }

  return { datasets }
})

const yCostMax = computed(() => {
  if (!props.pricingData || props.pricingData.length === 0) return undefined
  const allPrices = props.pricingData.filter(d => d.timeMinutes <= 1440).flatMap(d => [d.importPrice, d.exportPrice])
  const max = Math.max(...allPrices)
  const step = 5
  return Math.ceil(max / step) * step + step
})

const yEnergyBounds = computed(() => {
  const data = props.chartMode === 'monthly' ? props.monthlyEnergy
    : props.chartMode === 'daily' ? props.dailyEnergy
    : props.energyHistory
  // The forecast bars (hourly only) sit in hours without real data, so they set the bounds on their own
  const forecast = props.chartMode === 'energy' ? forecastHours.value : []
  // The predicted days of the Daily chart stack on today's real bar, so they are added to it
  const forecastDays = props.chartMode === 'daily' ? props.forecastDaily : []
  if ((!data || data.length === 0) && forecast.length === 0 && forecastDays.length === 0) return { min: -1, max: 1 }
  // Calculate stacked totals per period (positive up, negative down)
  let maxPos = 0
  let minNeg = 0
  for (const f of forecast) {
    // The forecast bars stack like the real ones: solar, import and discharge up; use, export and charge down
    maxPos = Math.max(maxPos, f.solarKwh + (f.importKwh || 0) + (f.dischargeKwh || 0))
    minNeg = Math.min(minNeg, -(f.loadKwh + (f.exportKwh || 0) + (f.chargeKwh || 0)))
  }
  const forecastOfDay = new Map(forecastDays.map(d => [d.day, d]))
  for (const f of forecastDays) {
    if (data.some(p => p.day === f.day)) continue
    maxPos = Math.max(maxPos, f.solarKwh + f.importKwh + f.dischargeKwh)
    minNeg = Math.min(minNeg, -(f.houseKwh + f.carKwh + f.boostKwh + f.exportKwh + f.chargeKwh))
  }
  for (const p of data) {
    const pos = v => v > 0 ? v : 0
    const neg = v => v < 0 ? v : 0
    // Match the dataset values from chartData
    const values = [p.solarKwh, -p.houseKwh, pos(p.gridKwh), neg(p.gridKwh), pos(-p.batteryKwh), neg(-p.batteryKwh)]
    const f = forecastOfDay.get(p.day)
    if (f) values.push(f.solarKwh, f.importKwh, f.dischargeKwh, -f.houseKwh, -f.carKwh, -f.boostKwh, -f.exportKwh, -f.chargeKwh)
    const posSum = values.reduce((s, v) => s + pos(v), 0)
    const negSum = values.reduce((s, v) => s + neg(v), 0)
    maxPos = Math.max(maxPos, posSum)
    minNeg = Math.min(minNeg, negSum)
  }
  return {
    min: Math.floor(minNeg),
    max: Math.ceil(maxPos)
  }
})

const yCostDailyBounds = computed(() => {
  const data = props.chartMode === 'cost-monthly' ? props.monthlyEnergy
    : props.chartMode === 'cost-daily' ? props.dailyEnergy
    : props.chartMode === 'cost-hourly' ? props.energyHistory
    : []
  const predicted = props.chartMode === 'cost-hourly' ? forecastCostHours.value
    : props.chartMode === 'cost-daily' ? forecastDailyCost.value.map(f => {
      // Stacked on today's real figure: bars of the same sign add up, those of opposite signs grow apart
      const real = props.dailyEnergy.find(p => p.day === f.day)
      const realPounds = real ? netCostPence(real) / 100 : 0
      return { pounds: Math.sign(realPounds) === Math.sign(f.pounds) ? realPounds + f.pounds : f.pounds }
    })
    : []
  if ((!data || data.length === 0) && predicted.length === 0) return { min: -1, max: 1 }
  let maxVal = 0
  let minVal = 0
  for (const f of predicted) {
    maxVal = Math.max(maxVal, f.pounds)
    minVal = Math.min(minVal, f.pounds)
  }
  for (const p of data) {
    const net = netCostPence(p) / 100
    maxVal = Math.max(maxVal, net)
    minVal = Math.min(minVal, net)
  }
  if (maxVal === 0 && minVal === 0) return { min: -0.5, max: 0.5 }
  const absMax = Math.max(Math.abs(minVal), Math.abs(maxVal))
  if (absMax < 0.5) return { min: -0.5, max: 0.5 }
  return {
    min: Math.floor(minVal),
    max: Math.ceil(maxVal)
  }
})

const chartOptions = computed(() => {
  // Access timeFormat so Vue tracks it as a dependency and recomputes when it changes
  void currentTimeFormat.value

  const isEnergyMode = props.chartMode === 'energy'
  const isDailyMode = props.chartMode === 'daily'
  const isMonthlyMode = props.chartMode === 'monthly'
  const isCostHourly = props.chartMode === 'cost-hourly'
  const isCostDaily = props.chartMode === 'cost-daily'
  const isCostMonthly = props.chartMode === 'cost-monthly'
  const isCostMode = isCostHourly || isCostDaily || isCostMonthly
  const isBarMode = isEnergyMode || isDailyMode || isMonthlyMode || isCostMode
  const isDayXAxis = isDailyMode || isCostDaily
  const isMonthXAxis = isMonthlyMode || isCostMonthly
  const monthNames = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec']

  const xScale = isMonthXAxis
    ? {
        type: 'linear',
        min: 0.5,
        max: 12.5,
        offset: false,
        afterBuildTicks: function (axis) {
          axis.ticks = []
          for (let m = 1; m <= 12; m++) {
            axis.ticks.push({ value: m })
          }
        },
        grid: {
          color: themeColors.value.gridColor,
          drawBorder: true,
          lineWidth: 1
        },
        ticks: {
          color: themeColors.value.textSecondary,
          maxRotation: 0,
          autoSkip: false,
          callback: function (value) {
            const m = Math.round(value)
            if (m < 1 || m > 12) return ''
            return monthNames[m - 1]
          }
        }
      }
    : isDayXAxis
    ? {
        type: 'linear',
        min: 0.5,
        max: props.daysInMonth + 0.5,
        offset: false,
        afterBuildTicks: function (axis) {
          axis.ticks = []
          for (let d = 1; d <= props.daysInMonth; d++) {
            axis.ticks.push({ value: d })
          }
        },
        grid: {
          color: themeColors.value.gridColor,
          drawBorder: true,
          lineWidth: 1
        },
        ticks: {
          color: themeColors.value.textSecondary,
          maxRotation: 0,
          autoSkip: true
        }
      }
    : {
        type: 'linear',
        min: 0,
        max: 1440,
        offset: false,
        grid: {
          color: themeColors.value.gridColor,
          drawBorder: true,
          lineWidth: 1,
          // The decisions strip takes the place of the tick marks, just below the plot
          drawTicks: !hasDecisionStrip.value
        },
        ticks: {
          color: themeColors.value.textSecondary,
          maxRotation: 0,
          autoSkip: true,
          stepSize: 120,
          padding: hasDecisionStrip.value ? DECISION_STRIP_SPACE : 3,
          callback: function (value) {
            const h = Math.floor(value / 60)
            const time24 = `${h.toString().padStart(2, '0')}:00`
            return formatTimeDisplay(time24)
          }
        }
      }

  const scales = {
    x: xScale,
    yCharge: {
      type: 'linear',
      display: !isBarMode,
      position: 'left',
      min: 0,
      max: 100,
      grid: {
        color: themeColors.value.gridColor,
        drawOnChartArea: !isBarMode,
        lineWidth: 1
      },
      ticks: {
        color: themeColors.value.textSecondary,
        stepSize: 20,
        callback: function (value) {
          return value + '%'
        }
      }
    },
    yEnergy: {
      type: 'linear',
      position: 'left',
      display: isEnergyMode || isDailyMode || isMonthlyMode,
      stacked: true,
      min: yEnergyBounds.value.min,
      max: yEnergyBounds.value.max,
      grid: {
        color: themeColors.value.gridColor,
        drawOnChartArea: isEnergyMode || isDailyMode || isMonthlyMode,
        lineWidth: 1
      },
      ticks: {
        color: themeColors.value.textSecondary,
        stepSize: isMonthlyMode ? undefined : 1,
        callback: function (value) {
          return value + ' kWh'
        }
      }
    },
    yCostDaily: {
      type: 'linear',
      position: 'left',
      display: isCostMode,
      min: yCostDailyBounds.value.min,
      max: yCostDailyBounds.value.max,
      grid: {
        color: themeColors.value.gridColor,
        drawOnChartArea: isCostMode,
        lineWidth: 1
      },
      ticks: {
        color: themeColors.value.textSecondary,
        callback: function (value) {
          return '£' + value.toFixed(2)
        }
      }
    },
    yCost: {
      type: 'linear',
      position: 'right',
      display: !isBarMode,
      min: 0,
      max: yCostMax.value,
      grid: {
        drawOnChartArea: false
      },
      ticks: {
        color: themeColors.value.textSecondary,
        stepSize: 5,
        callback: function (value) {
          return value.toFixed(0) + 'p'
        }
      }
    }
  }

  return {
  responsive: true,
  maintainAspectRatio: false,
  events: ['mousemove', 'mouseout', 'click', 'touchstart', 'touchmove', 'touchend', 'mousedown', 'mouseup'],
  interaction: {
    mode: 'nearest',
    intersect: false
  },
  plugins: {
    legend: {
      display: !isCostMode || (isCostHourly && forecastCostHours.value.length > 0) || (isCostDaily && forecastDailyCost.value.length > 0),
      position: 'bottom',
      labels: {
        color: themeColors.value.textPrimary,
        usePointStyle: true,
        padding: window.innerWidth <= 600 ? 8 : 15,
        font: {
          size: window.innerWidth <= 600 ? 10 : 12
        },
        boxWidth: window.innerWidth <= 600 ? 8 : 40
      },
      onClick: function () {
        // Legend toggling disabled
      }
    },
    tooltip: {
      ...sharedTooltip,
      displayColors: true,
      callbacks: {
        title: function (items) {
          if (items.length === 0) return ''
          if (props.chartMode === 'daily' || props.chartMode === 'cost-daily') {
            const day = Math.round(items[0].parsed.x)
            const d = new Date(props.month.getFullYear(), props.month.getMonth(), day)
            return d.toLocaleDateString('en-GB', { day: 'numeric', month: 'long' })
          }
          if (props.chartMode === 'monthly' || props.chartMode === 'cost-monthly') {
            const monthIndex = Math.round(items[0].parsed.x) - 1
            if (monthIndex < 0 || monthIndex > 11) return ''
            const d = new Date(props.year, monthIndex, 1)
            return d.toLocaleDateString('en-GB', { month: 'long', year: 'numeric' })
          }
          const minutes = items[0].parsed.x
          if (props.chartMode === 'energy' || props.chartMode === 'cost-hourly') {
            const hour = Math.round((minutes - 30) / 60)
            return formatMinutes(hour * 60) + ' to ' + formatMinutes((hour + 1) * 60)
          }
          return formatMinutes(minutes)
        },
        label: function (context) {
          // Hide zero-value energy bars from tooltip
          if ((context.dataset.yAxisID === 'yEnergy' || context.dataset.yAxisID === 'yCostDaily') && context.parsed.y === 0) {
            return null
          }
          let label = context.dataset.label || ''
          if (label) label += ': '
          // "Why?": on the predicted line the tooltip also says what the battery does there and why (tap on a phone)
          if (context.dataset.label === 'Predicted battery %') {
            const why = predictionWhyLines(props.plannedSegments, context.parsed.x, {
              // The planned car charge's price inside a dispatch, not the published one the stored line still shows
              prices: withDispatchPrices(props.pricingData, props.plannedImportRuns),
              forecast: forecastHours.value,
              formatTime: formatTimeDisplay
            })
            return [label + Math.round(context.parsed.y) + '%', ...why]
          }
          if (context.dataset.isImportLine) {
            // A point inside a planned run is a planned car charge, not in Octopus's published rates yet; the point that ends
            // the run is back at the stored price, and the run is half-open, so it says nothing
            const planned = dispatchPriceAtMinute(props.plannedImportRuns, context.parsed.x)
            if (planned != null) return `${label}${context.parsed.y.toFixed(1)}p (planned car charge)`
          }
          if (context.dataset.yAxisID === 'yCharge') {
            label += Math.round(context.parsed.y) + '%'
          } else if (context.dataset.yAxisID === 'yEnergy') {
            label += Math.abs(context.parsed.y).toFixed(3) + ' kWh'
          } else if (context.dataset.yAxisID === 'yCostDaily') {
            const predictedBar = context.dataset.label === 'Predicted net cost'
            label = (predictedBar ? 'Predicted ' : '') + (context.parsed.y >= 0 ? (predictedBar ? 'net cost: ' : 'Net cost: ') : (predictedBar ? 'net income: ' : 'Net income: '))
              + '£' + Math.abs(context.parsed.y).toFixed(2)
          } else {
            label += context.parsed.y.toFixed(1) + 'p'
          }
          return label
        },
        afterLabel: function (context) {
          if (context.dataset.yAxisID !== 'yCostDaily') return ''
          const vpp = context.raw && context.raw.vpp
          if (!vpp) return ''
          return `Includes VPP earnings: £${vpp.toFixed(2)}\n(${VPP_ESTIMATE_NOTE})`
        }
      }
    }
  },
  layout: {
    // Room above the plot for the VPP event and Octoplus session labels, a row each, only when a band is drawn.
    padding: { top: VPP_LABEL_SPACE * (Number(hasVisibleVppBands.value) + Number(hasVisibleSessionBands.value)) }
  },
  scales
}})
</script>

<style scoped>
/* Fills .chart-wrapper (position: relative in BatteryView), however that has been sized: a percentage height did not
   resolve in the first layout pass, the chart was created too tall and then overran what is below it */
.battery-chart-container {
  position: absolute;
  inset: 0;
  display: flex;
  flex-direction: column;
  padding: 8px;
}

/* Everything under the mode toggles: the chart fills what is left of the container, no more */
.chart-canvas-area {
  position: relative;
  flex: 1 1 0;
  min-height: 0;
}

.chart-mode-toggles {
  position: relative;
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 0.5rem;
  margin-bottom: 4px;
}

.chart-mode-toggle {
  display: flex;
  justify-content: center;
  gap: 0;
}


.toggle-btn {
  background: var(--bg-tertiary);
  color: var(--text-secondary);
  border: 1px solid var(--border-color);
  padding: 0.25rem 0.75rem;
  font-size: 0.8rem;
  font-weight: 500;
  cursor: pointer;
  transition: background 0.15s, color 0.15s, border-color 0.15s;
}

.toggle-btn:first-child {
  border-radius: 6px 0 0 6px;
}

.toggle-btn + .toggle-btn {
  border-left: none;
}

.toggle-btn:last-child {
  border-radius: 0 6px 6px 0;
}

.toggle-btn.active {
  background: var(--color-primary);
  color: var(--text-header);
  border-color: var(--color-primary);
}

.toggle-btn:hover:not(.active) {
  background: var(--bg-secondary, var(--bg-tertiary));
}

.view-mode-btn {
  position: absolute;
  right: 0;
  top: 50%;
  transform: translateY(-50%);
  background: var(--bg-tertiary);
  color: var(--text-secondary);
  border: 1px solid var(--border-color);
  border-radius: 6px;
  padding: 0.25rem 0.4rem;
  cursor: pointer;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  transition: background 0.15s, color 0.15s, border-color 0.15s;
}

.view-mode-btn:hover {
  background: var(--bg-secondary, var(--bg-tertiary));
  color: var(--text-primary);
}

@media (max-width: 600px) {
  .battery-chart-container {
    padding: 2px 0;
  }

  .chart-mode-toggles {
    flex-wrap: wrap;
    row-gap: 0.25rem;
  }

  /* Sub-toggle (Hourly/Daily/Monthly) wraps to its own row on mobile so the
     icon button on the right doesn't clip the last button. */
  .chart-mode-toggle.sub-toggle {
    flex-basis: 100%;
  }

  /* Anchor icon to the first toggle row rather than vertical-centring across
     both wrapped rows. */
  .view-mode-btn {
    top: 0;
    transform: none;
  }
}
</style>
