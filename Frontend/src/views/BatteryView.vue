<template>
  <div class="battery-view">
    <div class="date-nav">
      <button class="date-nav-btn" @click="goToPrevious">&lt;</button>
      <span class="date-label">{{ navLabel }}</span>
      <button class="date-nav-btn" @click="goToNext" :disabled="atRangeEnd">&gt;</button>
      <button
        v-if="!isYearlyMode && !isMonthlyMode"
        class="date-nav-btn recalc-btn"
        :disabled="!canRecalculate || recalculating"
        :title="recalcTooltip"
        @click="recalculateSelectedDay"
      >
        <svg width="16" height="16" viewBox="0 0 16 16" fill="none" xmlns="http://www.w3.org/2000/svg" aria-hidden="true"
          :class="{ 'recalc-spinner': recalculating }">
          <path d="M13.5 2.5v3h-3M2.5 13.5v-3h3" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"/>
          <path d="M12.5 5.5A5 5 0 003.2 6.5M3.5 10.5A5 5 0 0012.8 9.5" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"/>
        </svg>
      </button>
      <BatteryBoostButton v-if="!isYearlyMode && !isMonthlyMode" class="boost-slot" :vpp-events="vppEvents" @open="showBoostModal = true" />
      <PlannedUsageButton v-if="!isYearlyMode && !isMonthlyMode" class="boost-slot planned-slot" @open="showPlannedModal = true" />
    </div>

    <Toast
      v-if="recalcToast"
      :key="recalcToast.key"
      :message="recalcToast.message"
      :type="recalcToast.type"
      @close="recalcToast = null"
    />

    <div v-if="inverterProblem" class="inverter-warning" role="alert">
      <strong>{{ inverterProblem.text }}</strong>
      <span v-if="inverterProblem.detail"> {{ inverterProblem.detail }}</span>
    </div>

    <ScenarioBanner
      v-if="whatIf.active && !isYearlyMode && !isMonthlyMode"
      :label="whatIf.label"
      :working="whatIf.status === 'calculating'"
      @edit="whatIf.panelOpen = true"
      @back="whatIf.reset()"
    />

    <div v-if="vppNotices.length > 0" class="vpp-notices">
      <div
        v-for="notice in vppNotices"
        :key="notice.key"
        :class="['vpp-notice', `vpp-notice-${notice.direction}`, { 'vpp-notice-opted-out': notice.optedOut }]"
        v-tip="notice.direction === 'export' ? VPP_ESTIMATE_NOTE : 'Axle grid event'"
      >
        <span class="vpp-notice-dot" aria-hidden="true"></span>
        {{ notice.text }}
      </div>
    </div>

    <div v-if="sessionNotices.length > 0 && !isYearlyMode && !isMonthlyMode" class="vpp-notices">
      <div v-for="notice in sessionNotices" :key="notice.key" :class="['vpp-notice', 'session-notice', { 'vpp-notice-opted-out': !notice.joined }]">
        <span class="vpp-notice-dot" aria-hidden="true"></span>
        {{ notice.text }}
      </div>
    </div>

    <div class="chart-wrapper">
      <BatteryChart
        :pricing-data="pricingData"
        :pricing-assumed="pricingAssumedFrom !== ''"
        :zones="resolvedZones"
        :outside-zones="outsideZones"
        :date="selectedDate"
        :month="selectedMonth"
        :year="selectedYear"
        :battery-history="batteryChartData"
        :energy-history="energyHistory"
        :daily-energy="dailyEnergy"
        :monthly-energy="monthlyEnergy"
        :forecast-daily="forecastDaily"
        :days-in-month="daysInMonth"
        :chart-mode="chartMode"
        :pending-rule-ids="savingRuleIds"
        :vpp-bands="vppBands"
        :session-bands="sessionBands"
        :boost-bands="boostBands"
        :override-bands="overrideBands"
        :decision-segments="decisionSegments"
        :vpp-plan="vppPlanLines"
        :event-marker="autoEventMarkerForDay"
        :date-key="dateString"
        :planned-segments="plannedSegments"
        :planned-battery-line="plannedBatteryLine"
        :planned-import-runs="plannedImportRuns"
        :forecast-energy="forecastEnergy"
        :forecast-cost="forecastCost"
        :recap-energy="forecastRecap.recapEnergy.value"
        :recap-cost="forecastRecap.recapCost.value"
        @create-zone="handleCreateZone"
        @edit-zone="handleEditZone"
        @update-target="handleUpdateTarget"
        @update-edge-time="handleUpdateEdgeTime"
        @update:chart-mode="chartMode = $event"
        @show-zones-list="showZonesList = true"
      />
    </div>

    <p v-if="pricingAssumedNote && chartMode === 'battery'" class="plan-note assumed-pricing-note">{{ pricingAssumedNote }}</p>
    <p v-if="vppPlanNote && chartMode === 'battery'" class="plan-note">{{ vppPlanNote }}</p>

    <ForecastRecap :active="forecastRecap.active.value" :loading="forecastRecap.loading.value" :failed="forecastRecap.failed.value" :comparison="forecastRecap.comparison.value" />
    <ForecastTuningNote v-if="forecastTuning && (chartMode === 'energy' || chartMode === 'cost-hourly')" :tuning="forecastTuning" />

    <div v-if="!isYearlyMode && !isMonthlyMode" class="outlook-toggle-row">
      <button v-if="outlook" class="outlook-toggle" :aria-expanded="showOutlook" @click="showOutlook = !showOutlook">
        {{ showOutlook ? 'Hide next 7 days' : 'Show next 7 days' }}
      </button>
      <!-- Open or closed: the outlook's own sentence is easy to miss, so the place stays beside the button -->
      <span v-if="outlook" class="weather-place">{{ weatherPlaceLabel(weatherPlace) }}</span>
      <button class="outlook-toggle" :aria-expanded="showHealth" @click="showHealth = !showHealth">{{ showHealth ? 'Hide battery health' : 'Battery health' }}</button>
      <button class="outlook-toggle" @click="showCarModal = true">Expected car charging</button>
      <label class="car-pause-toggle" title="While an Axle export event runs, the app turns the car charger off so the battery's export reaches the grid, then turns it back on.">
        <input type="checkbox" :checked="pauseCarForVppEnabled" :disabled="pauseCarSaving" @change="onPauseCarChange($event.target)" />
        Pause car charging during VPP events
      </label>
      <span v-if="pauseCarError" class="car-pause-error" role="alert">{{ pauseCarError }}</span>
      <button class="outlook-toggle" :class="{ 'whatif-on': whatIf.active }" :aria-expanded="whatIf.panelOpen" @click="whatIf.panelOpen = !whatIf.panelOpen">
        What if?
      </button>
      <button class="outlook-toggle" :aria-expanded="tariffWhatIf.panelOpen" @click="tariffWhatIf.panelOpen = !tariffWhatIf.panelOpen">Tariff what-if</button>
    </div>
    <TariffWhatIf v-if="tariffWhatIf.panelOpen" :model="tariffWhatIf" @close="tariffWhatIf.panelOpen = false" />
    <ScenarioPanel
      v-if="whatIf.panelOpen && !isYearlyMode && !isMonthlyMode"
      :scenario="whatIf.scenario"
      :status="whatIf.status"
      :error="whatIf.error"
      :z-index="1000"
      @change="whatIf.setScenario($event)"
      @reset="whatIf.reset()"
      @retry="whatIf.retry()"
      @close="whatIf.panelOpen = false"
    />
    <BatteryOutlook v-if="showOutlook && outlook && !isYearlyMode && !isMonthlyMode" :model="outlook" :mode="outlookMode" :days="outlookDays" :date-key="dateString" :price-bands="outlookCheapBands" :weather="weatherPlace" @select-day="showDay" />
    <BatteryHealth v-if="showHealth && !isYearlyMode && !isMonthlyMode" @close="showHealth = false" />

    <div v-if="overlapError" class="overlap-toast">
      This zone overlaps an existing zone
    </div>

    <div v-if="saveErrorVisible" class="overlap-toast">
      Failed to save, changes reverted
    </div>

    <ZonesListModal
      v-if="showZonesList"
      :rules="rules"
      :resolved-zones="resolvedZones"
      :outside-zones="outsideZones"
      :z-index="1000"
      @update-outside-zones="setOutsideZones"
      @edit="handleEditZoneFromList"
      @add-auto="handleAddAutoZone"
      @cancel="showZonesList = false"
    />

    <ZoneEditorModal
      v-if="showModal"
      :start-minutes="modalStartMinutes"
      :end-minutes="modalEndMinutes"
      :editing-rule="modalEditingRule"
      :pricing-data="pricingData"
      :suggested-action="modalSuggestedAction"
      :suggested-target-percent="modalSuggestedTargetPercent"
      :suggested-start-rule-type-key="modalSuggestedStartRuleTypeKey"
      :suggested-end-rule-type-key="modalSuggestedEndRuleTypeKey"
      :z-index="editorZIndex"
      @save="handleSave"
      @delete="handleDelete"
      @cancel="closeModal"
    />

    <ExpectedCarChargingModal v-if="showCarModal" @save="showCarModal = false" @cancel="showCarModal = false" />

    <BatteryBoostModal v-if="showBoostModal" :vpp-events="vppEvents" @close="showBoostModal = false" />
    <PlannedUsageModal v-if="showPlannedModal" :has-auto-zone="hasAutoZone" @close="showPlannedModal = false" />

    <BatterySetupModal
      v-if="showSetupModal"
      @save="closeSetupModal"
      @cancel="closeSetupModal"
    />
  </div>
</template>

<script setup>
import { ref, computed, reactive, watch, onMounted, onUnmounted } from 'vue'
import { pricingEventIsForDay, reconnectDetector } from '../utils/liveRefresh.js'
import { cheapBandsWithDispatches, dispatchRunsForDay, normaliseDispatchPrices, plannedDispatchBands } from '../utils/dispatchPrices.js'
import { assumedPricingNote, hasUsablePrices, priceBandsForDays, pricingForDay, publishedKey } from '../utils/assumedPricing.js'
import ScenarioPanel from '../components/ScenarioPanel.vue'
import ScenarioBanner from '../components/ScenarioBanner.vue'
import { useBatteryScenario } from '../composables/useBatteryScenario.js'
import TariffWhatIf from '../components/TariffWhatIf.vue'
import { useTariffWhatIf } from '../composables/useTariffWhatIf.js'
import BatteryChart from '../components/BatteryChart.vue'
import ZoneEditorModal from '../components/ZoneEditorModal.vue'
import ZonesListModal from '../components/ZonesListModal.vue'
import BatterySetupModal from '../components/BatterySetupModal.vue'
import BatteryOutlook from '../components/BatteryOutlook.vue'
import ForecastRecap from '../components/ForecastRecap.vue'
import ForecastTuningNote from '../components/ForecastTuningNote.vue'
import { normaliseTuning } from '../utils/forecastTuning.js'
import BatteryHealth from '../components/BatteryHealth.vue'
import { useForecastRecap } from '../composables/useForecastRecap.js'
import ExpectedCarChargingModal from '../components/ExpectedCarChargingModal.vue'
import BatteryBoostButton from '../components/BatteryBoostButton.vue'
import BatteryBoostModal from '../components/BatteryBoostModal.vue'
import PlannedUsageButton from '../components/PlannedUsageButton.vue'
import PlannedUsageModal from '../components/PlannedUsageModal.vue'
import { useDeviceSettings } from '../composables/useDeviceSettings.js'
import { boostBandsForDay, currentBoosts } from '../utils/usageBoosts.js'
import { currentOverrides, overrideBandsForDay } from '../utils/batteryOverrides.js'
import Toast from '../components/Toast.vue'
import { batteryApi } from '../services/batteryApi.js'
import { batteryPlanApi } from '../services/batteryPlanApi.js'
import { useBatteryRules } from '../composables/useBatteryRules.js'
import { AUTO_DEFAULT_TARGET_PERCENT, hasAutoAnywhere } from '../utils/batteryZones.js'
import { useSignalR } from '../composables/useSignalR.js'
import { getHouseId } from '../utils/cookies.js'
import { getCache, setCache, pruneCache } from '../utils/apiCache.js'
import { useFormatting } from '../composables/useFormatting.js'
import {
  normaliseVppEvents,
  unfinishedVppEvents,
  vppBandsForDay,
  vppEarningsPence,
  vppEventNotice,
  vppEventsPageRange,
  vppExportKwh,
  VPP_ESTIMATE_NOTE
} from '../utils/vppEvents.js'
import { normaliseSessions, sessionBandsForDay, sessionLabel } from '../utils/octoplusSessions.js'
import { normaliseWeatherPlace, weatherPlaceLabel } from '../utils/weatherPlace.js'
import {
  decisionSegmentsForDay,
  decisionsQueryRange,
  normaliseBatteryPlan,
  normaliseDecisions,
  planLinesForDay
} from '../utils/batteryDecisions.js'
import {
  forecastEnergyByHour,
  normaliseAutoPlan,
  planReachesDay,
  plannedBatteryLineForDay,
  plannedSegmentsForDay
} from '../utils/autoPlan.js'
import {
  forecastCostByHour,
  lastProjectionDay,
  normaliseProjection,
  outlookModel,
  dailyProjectionTotals,
  forecastDaysOfMonth,
  projectionToShow
} from '../utils/projection.js'
import { inverterWarning } from '../utils/inverterStatus.js'
import { autoEventMarker, planForZones, planNote, withMarkerOnLine } from '../utils/vppReserve.js'

const props = defineProps({
  showEntitySettings: { type: Boolean, default: false }
})

const emit = defineEmits(['entity-settings-closed'])

watch(() => props.showEntitySettings, (val) => {
  if (val) {
    showSetupModal.value = true
  }
})

function closeSetupModal() {
  showSetupModal.value = false
  emit('entity-settings-closed')
}

// Date navigation
const selectedDate = ref(new Date())

function dateKeyOf(d) {
  const year = d.getFullYear()
  const month = String(d.getMonth() + 1).padStart(2, '0')
  const day = String(d.getDate()).padStart(2, '0')
  return `${year}-${month}-${day}`
}

const dateString = computed(() => dateKeyOf(selectedDate.value))

// A day after today has nothing recorded yet: only its prices, zones and the prediction are shown, and nothing asks
// the app to backfill it. Read when called (not cached), since "today" moves on at midnight.
function isFutureDate(dateKey) {
  return dateKey > dateKeyOf(new Date())
}

const displayDate = computed(() => {
  const d = selectedDate.value
  return d.toLocaleDateString('en-GB', { weekday: 'short', day: 'numeric', month: 'short', year: 'numeric' })
})

const isToday = computed(() => {
  const today = new Date()
  const sel = selectedDate.value
  return sel.getFullYear() === today.getFullYear()
    && sel.getMonth() === today.getMonth()
    && sel.getDate() === today.getDate()
})

const selectedMonth = ref(new Date())

const displayMonth = computed(() => {
  const d = selectedMonth.value
  return d.toLocaleDateString('en-GB', { month: 'long', year: 'numeric' })
})

const isCurrentMonth = computed(() => {
  const today = new Date()
  const sel = selectedMonth.value
  return sel.getFullYear() === today.getFullYear()
    && sel.getMonth() === today.getMonth()
})

const daysInMonth = computed(() => {
  const d = selectedMonth.value
  return new Date(d.getFullYear(), d.getMonth() + 1, 0).getDate()
})

function goToPreviousDay() {
  const d = new Date(selectedDate.value)
  d.setDate(d.getDate() - 1)
  selectedDate.value = d
}

// A day tapped on the "Next 7 days" overview: shown in the chart above, scrolled back up to it
function showDay(dateKey) {
  const [year, month, day] = String(dateKey).split('-').map(Number)
  if (!year || !month || !day) return
  selectedDate.value = new Date(year, month - 1, day)
  document.querySelector('.battery-view')?.scrollTo({ top: 0, behavior: 'smooth' })
}

function goToNextDay() {
  if (!canGoToNextDay.value) return
  const d = new Date(selectedDate.value)
  d.setDate(d.getDate() + 1)
  selectedDate.value = d
}

function goToPreviousMonth() {
  const d = new Date(selectedMonth.value)
  d.setMonth(d.getMonth() - 1)
  selectedMonth.value = d
}

function goToNextMonth() {
  if (isCurrentMonth.value) return
  const d = new Date(selectedMonth.value)
  d.setMonth(d.getMonth() + 1)
  selectedMonth.value = d
}

// House ID (needed early for cache operations)
const houseId = getHouseId()

// Pricing data
const pricingData = ref([])

function getNextDateString(dateStr) {
  const d = new Date(dateStr + 'T00:00:00')
  d.setDate(d.getDate() + 1)
  const year = d.getFullYear()
  const month = String(d.getMonth() + 1).padStart(2, '0')
  const day = String(d.getDate()).padStart(2, '0')
  return `${year}-${month}-${day}`
}

function getRecentDateKeys() {
  const keys = []
  for (let i = 0; i < 7; i++) {
    const d = new Date()
    d.setDate(d.getDate() - i)
    const year = d.getFullYear()
    const month = String(d.getMonth() + 1).padStart(2, '0')
    const day = String(d.getDate()).padStart(2, '0')
    keys.push(`${year}-${month}-${day}`)
  }
  // Also keep tomorrow for next-day pricing
  const tomorrow = new Date()
  tomorrow.setDate(tomorrow.getDate() + 1)
  const ty = tomorrow.getFullYear()
  const tm = String(tomorrow.getMonth() + 1).padStart(2, '0')
  const td = String(tomorrow.getDate()).padStart(2, '0')
  keys.push(`${ty}-${tm}-${td}`)
  return keys
}

function pruneDateCache(category) {
  if (!houseId) return
  pruneCache(houseId, category, getRecentDateKeys())
}

function mergePricingPoints(response) {
  if (!response || !hasUsablePrices(response.points)) return null
  const points = [...response.points]
  const lastPoint = response.points[response.points.length - 1]

  // Bridge point: carry today's last rate past midnight so the end-of-day
  // plateau continues smoothly even if the midnight rate is a different tier.
  points.push({
    timeMinutes: 1440,
    importPrice: lastPoint.importPrice,
    exportPrice: lastPoint.exportPrice
  })

  // Self-extend: append today's data shifted by +1440 for cross-midnight zone
  // detection. Skip minute 0 (already covered by the bridge point above).
  for (const pt of response.points) {
    if (pt.timeMinutes === 0) continue
    points.push({
      timeMinutes: pt.timeMinutes + 1440,
      importPrice: pt.importPrice,
      exportPrice: pt.exportPrice
    })
  }
  return points
}

// The day whose daily rate pattern the shown day repeats, when the app has no rates for it yet (it stores only today and
// tomorrow, and the planner repeats the last day for the days after): '' for a day with its own rates. utils/assumedPricing.js
const pricingAssumedFrom = ref('')
const pricingAssumedNote = computed(() => assumedPricingNote(dateString.value, pricingAssumedFrom.value))

async function loadPricing() {
  if (!houseId) return

  const date = dateString.value

  // A day that is not in the future never shows a repeat, even if loading it below fails
  if (!isFutureDate(date)) pricingAssumedFrom.value = ''

  // Show cached data immediately (only a day's own rates are ever cached, never a repeat of another day's)
  if (houseId) {
    const cachedResponse = getCache(houseId, 'pricing', date)
    const cachedPoints = mergePricingPoints(cachedResponse)
    if (cachedPoints) {
      pricingData.value = cachedPoints
      pricingAssumedFrom.value = ''
    }
  }

  // Fetch fresh data in background
  try {
    const found = await pricingForDay(date, dateKeyOf(new Date()), key => batteryApi.getPricing(key))
    if (date !== dateString.value) return // another day was picked while this loaded

    if (found) {
      const response = { points: found.points }
      pricingData.value = mergePricingPoints(response)
      pricingAssumedFrom.value = found.assumedFrom || ''
      if (houseId && !found.assumedFrom) {
        setCache(houseId, 'pricing', date, response)
        pruneDateCache('pricing')
      }
    } else {
      pricingData.value = []
      pricingAssumedFrom.value = ''
      requestBackfillIfNeeded()
    }
  } catch {
    // Keep showing cached data if available
  }
}

// The days the app stores rates for (today and tomorrow), for the cheap-rate bands of the "Next 7 days" overview, which
// repeats the latest of them on the days after, as the planner does.
const pricePattern = ref({})
// Today's published rates, when a live override (a smart-charge dispatch) is laid over its stored prices: a later day repeats these,
// not the dispatch, which is a one-off. Empty when there is no override (the app stores no separate copy then).
const publishedPricePattern = ref({})

async function loadPricePattern() {
  if (!houseId) return
  const today = dateKeyOf(new Date())
  const tomorrow = getNextDateString(today)
  try {
    const [first, second, firstPublished] = await Promise.all([
      batteryApi.getPricing(today), batteryApi.getPricing(tomorrow), batteryApi.getPricing(publishedKey(today)).catch(() => null)
    ])
    const next = {}
    if (hasUsablePrices(first?.points)) next[today] = first.points
    if (hasUsablePrices(second?.points)) next[tomorrow] = second.points
    pricePattern.value = next
    publishedPricePattern.value = firstPublished?.points?.length > 0 ? { [today]: firstPublished.points } : {}
  } catch {
    // Keep the bands from before
  }
}

// Backfill logic — triggers once per date if either battery history or pricing is empty
const backfillRequestedForDate = ref(null)

function requestBackfillIfNeeded() {
  if (!houseId) return
  if (isFutureDate(dateString.value)) return
  if (backfillRequestedForDate.value === dateString.value) return
  backfillRequestedForDate.value = dateString.value
  batteryApi.requestBackfill(dateString.value).catch(err => {
    console.error('Failed to request backfill:', err)
  })
}

// Track which dates/months we've already requested energy backfill for
const energyBackfillRequested = new Set()

function requestEnergyBackfillIfNeeded(date) {
  if (!houseId) return
  if (isFutureDate(date)) return
  if (energyBackfillRequested.has(date)) return
  energyBackfillRequested.add(date)
  batteryApi.requestEnergyBackfill(date).catch(err => {
    console.error('Failed to request energy backfill:', err)
  })
}

const energyBackfillMonthsRequested = new Set()

function requestEnergyBackfillForMonth(year, month, missingDates) {
  if (!houseId || missingDates.length === 0) return
  const monthKey = `${year}-${String(month + 1).padStart(2, '0')}`
  if (energyBackfillMonthsRequested.has(monthKey)) return
  energyBackfillMonthsRequested.add(monthKey)
  // Mark individual dates as requested too
  for (const d of missingDates) {
    energyBackfillRequested.add(d)
  }
  // Send only the specific missing dates — the daemon used to expand
  // [first..last] into every intermediate day, which corrupted unrelated dates
  // during the May 2026 incident.
  batteryApi.requestEnergyBackfillDates(missingDates).catch(err => {
    console.error('Failed to request energy backfill dates:', err)
  })
}

// Manual recalculate for the selected day. Offered for the previous 7 days
// (yesterday back to 7 days ago) — the same window the daemon backfills on
// startup, and the practical limit of Home Assistant recorder history for
// most setups. Today is excluded because the hourly push service is still
// actively writing it.
const recalculating = ref(false)
const recalcToast = ref(null)
let recalcToastKey = 0

const canRecalculate = computed(() => {
  const today = new Date()
  today.setHours(0, 0, 0, 0)
  const sel = new Date(selectedDate.value)
  sel.setHours(0, 0, 0, 0)
  const daysAgo = Math.round((today - sel) / 86_400_000)
  return daysAgo >= 1 && daysAgo <= 7
})

const recalcTooltip = computed(() => {
  if (!canRecalculate.value) return 'Recalculate is only available for the previous 7 days'
  if (recalculating.value) return 'Recalculation in progress…'
  return 'Recalculate this day from Home Assistant history'
})

function showRecalcToast(message, type) {
  recalcToast.value = { key: ++recalcToastKey, message, type }
}

async function recalculateSelectedDay() {
  if (!canRecalculate.value || recalculating.value) return
  const date = dateString.value
  recalculating.value = true
  try {
    await batteryApi.requestEnergyBackfillDates([date])
    // The daemon reads entity history, recomputes hourly totals, and posts them
    // back. When it lands, the existing `energy-history-replaced` SignalR
    // handler re-fetches the day and refreshes the chart.
    showRecalcToast(`Recalculation requested for ${date}. This may take a moment.`, 'info')
  } catch {
    showRecalcToast('Failed to request recalculation', 'error')
  } finally {
    recalculating.value = false
  }
}

// Chart mode toggle (persisted)
const chartMode = ref(localStorage.getItem('battery-chart-mode') || 'battery')
watch(chartMode, (mode) => localStorage.setItem('battery-chart-mode', mode))

// Energy history
const energyHistory = ref([])

async function loadEnergyHistory() {
  if (!houseId) return

  const date = dateString.value
  if (isFutureDate(date)) {
    energyHistory.value = []
    return
  }

  // Show cached data immediately
  if (houseId) {
    const cached = getCache(houseId, 'energyHistory', date)
    if (cached && cached.points && cached.points.length > 0) {
      energyHistory.value = cached.points
    }
  }

  // Fetch fresh data in background
  try {
    const response = await batteryApi.getEnergyHistory(date)
    // The day moved on while this was loading (a future day loads nothing to overwrite it)
    if (dateString.value !== date) return
    if (response && response.points && response.points.length > 0) {
      energyHistory.value = response.points
      if (houseId) {
        setCache(houseId, 'energyHistory', date, response)
        pruneDateCache('energyHistory')
      }
    } else {
      energyHistory.value = []
      requestEnergyBackfillIfNeeded(date)
    }
  } catch {
    // Keep showing cached data if available
  }
}

// Daily energy (monthly aggregation)
const dailyEnergy = ref([])
const dailyEnergyLoading = ref(false)

function formatDateString(year, month, day) {
  return `${year}-${String(month + 1).padStart(2, '0')}-${String(day).padStart(2, '0')}`
}

async function loadDailyEnergy() {
  if (!houseId) return
  dailyEnergyLoading.value = true

  const d = selectedMonth.value
  const year = d.getFullYear()
  const month = d.getMonth()
  const numDays = new Date(year, month + 1, 0).getDate()

  // Determine how many days to fetch (don't fetch future days)
  const today = new Date()
  const isCurrentMonth = year === today.getFullYear() && month === today.getMonth()
  const maxDay = isCurrentMonth ? today.getDate() : numDays

  const fromDate = formatDateString(year, month, 1)
  const toDate = formatDateString(year, month, maxDay)

  try {
    const response = await batteryApi.getEnergyHistoryRange(fromDate, toDate)
    const days = (response && response.days) || []

    const byDate = new Map()
    for (const entry of days) {
      byDate.set(entry.date, entry)
    }

    const results = []
    const missingDates = []
    for (let day = 1; day <= maxDay; day++) {
      const dateStr = formatDateString(year, month, day)
      const entry = byDate.get(dateStr)
      if (entry) {
        results.push({
          day,
          gridKwh: entry.gridKwh,
          batteryKwh: entry.batteryKwh,
          solarKwh: entry.solarKwh,
          houseKwh: entry.houseKwh,
          importCostPence: entry.importCostPence || 0,
          exportCostPence: entry.exportCostPence || 0,
          vppExportKwh: vppExportKwh(entry),
          vppEarningsPence: vppEarningsPence(entry)
        })
      } else {
        missingDates.push(dateStr)
      }
    }

    if (missingDates.length > 0) {
      requestEnergyBackfillForMonth(year, month, missingDates)
    }

    dailyEnergy.value = results
  } catch {
    dailyEnergy.value = []
  } finally {
    dailyEnergyLoading.value = false
  }
}

// Monthly energy (yearly aggregation)
const monthlyEnergy = ref([])
const monthlyEnergyLoading = ref(false)
const selectedYear = ref(new Date().getFullYear())

const displayYear = computed(() => String(selectedYear.value))

const isCurrentYear = computed(() => selectedYear.value === new Date().getFullYear())

function goToPreviousYear() {
  selectedYear.value -= 1
}

function goToNextYear() {
  if (isCurrentYear.value) return
  selectedYear.value += 1
}

async function loadMonthlyEnergy() {
  if (!houseId) return
  monthlyEnergyLoading.value = true

  const year = selectedYear.value
  const today = new Date()
  const isThisYear = year === today.getFullYear()
  const lastMonth = isThisYear ? today.getMonth() : 11
  const lastDayOfLastMonth = new Date(year, lastMonth + 1, 0).getDate()
  const maxDay = isThisYear ? today.getDate() : lastDayOfLastMonth

  const fromDate = formatDateString(year, 0, 1)
  const toDate = isThisYear
    ? formatDateString(year, today.getMonth(), maxDay)
    : `${year}-12-31`

  try {
    const response = await batteryApi.getEnergyHistoryRange(fromDate, toDate)
    const days = (response && response.days) || []

    const buckets = new Array(12).fill(null).map((_, i) => ({
      month: i + 1,
      gridKwh: 0,
      batteryKwh: 0,
      solarKwh: 0,
      houseKwh: 0,
      importCostPence: 0,
      exportCostPence: 0,
      vppExportKwh: 0,
      vppEarningsPence: 0,
      hasData: false
    }))

    for (const entry of days) {
      const parts = entry.date.split('-')
      if (parts.length < 2) continue
      const monthIndex = parseInt(parts[1], 10) - 1
      if (monthIndex < 0 || monthIndex > 11) continue
      const b = buckets[monthIndex]
      b.gridKwh += entry.gridKwh
      b.batteryKwh += entry.batteryKwh
      b.solarKwh += entry.solarKwh
      b.houseKwh += entry.houseKwh
      b.importCostPence += entry.importCostPence || 0
      b.exportCostPence += entry.exportCostPence || 0
      b.vppExportKwh += vppExportKwh(entry)
      b.vppEarningsPence += vppEarningsPence(entry)
      b.hasData = true
    }

    monthlyEnergy.value = buckets.filter(b => b.hasData)
  } catch {
    monthlyEnergy.value = []
  } finally {
    monthlyEnergyLoading.value = false
  }
}

watch([() => chartMode.value, selectedMonth], ([mode]) => {
  if (mode === 'daily' || mode === 'cost-daily') {
    loadDailyEnergy()
  }
}, { immediate: true })

watch([() => chartMode.value, selectedYear], ([mode]) => {
  if (mode === 'monthly' || mode === 'cost-monthly') {
    loadMonthlyEnergy()
  }
}, { immediate: true })

const isMonthlyMode = computed(() => chartMode.value === 'daily' || chartMode.value === 'cost-daily')
const isYearlyMode = computed(() => chartMode.value === 'monthly' || chartMode.value === 'cost-monthly')

const navLabel = computed(() => {
  if (isYearlyMode.value) return displayYear.value
  if (isMonthlyMode.value) return displayMonth.value
  return displayDate.value
})

const atRangeEnd = computed(() => {
  if (isYearlyMode.value) return isCurrentYear.value
  if (isMonthlyMode.value) return isCurrentMonth.value
  return !canGoToNextDay.value
})

function goToPrevious() {
  if (isYearlyMode.value) goToPreviousYear()
  else if (isMonthlyMode.value) goToPreviousMonth()
  else goToPreviousDay()
}

function goToNext() {
  if (isYearlyMode.value) goToNextYear()
  else if (isMonthlyMode.value) goToNextMonth()
  else goToNextDay()
}

// Battery history
const batteryHistory = ref([])
const previousDayLastPoint = ref(null)
const nextDayFirstPoint = ref(null)

const batteryChartData = computed(() => {
  const points = batteryHistory.value
    .filter(point => point.batteryPercent != null && !isNaN(point.batteryPercent))
    .map(point => {
      const date = new Date(point.timestamp)
      const minutesFromMidnight = date.getHours() * 60 + date.getMinutes()
      return { x: minutesFromMidnight, y: point.batteryPercent }
    })

  if (points.length === 0) return points

  // Interpolate a point at x=0 (midnight start) from the previous day's last point
  if (previousDayLastPoint.value && points[0].x > 0) {
    const prev = previousDayLastPoint.value
    const prevDate = new Date(prev.timestamp)
    const prevMinutes = prevDate.getHours() * 60 + prevDate.getMinutes()
    const first = points[0]
    // Time gap: minutes from prev point to midnight + minutes from midnight to first point
    const totalGapMinutes = (1440 - prevMinutes) + first.x
    const midnightOffset = 1440 - prevMinutes
    if (totalGapMinutes > 0) {
      const ratio = midnightOffset / totalGapMinutes
      const interpolatedY = prev.batteryPercent + (first.y - prev.batteryPercent) * ratio
      points.unshift({ x: 0, y: Math.round(interpolatedY * 10) / 10 })
    }
  }

  // Interpolate a point at x=1440 (midnight end) from the next day's first point
  if (nextDayFirstPoint.value && points[points.length - 1].x < 1440) {
    const next = nextDayFirstPoint.value
    const nextDate = new Date(next.timestamp)
    const nextMinutes = nextDate.getHours() * 60 + nextDate.getMinutes()
    const last = points[points.length - 1]
    // Time gap: minutes from last point to midnight + minutes from midnight to next point
    const totalGapMinutes = (1440 - last.x) + nextMinutes
    const midnightOffset = 1440 - last.x
    if (totalGapMinutes > 0) {
      const ratio = midnightOffset / totalGapMinutes
      const interpolatedY = last.y + (next.batteryPercent - last.y) * ratio
      points.push({ x: 1440, y: Math.round(interpolatedY * 10) / 10 })
    }
  }

  return points
})

function applyHistoryResponse(response) {
  batteryHistory.value = response.points.map(p => ({
    timestamp: p.timestamp,
    batteryPercent: p.batteryPercent
  }))
  previousDayLastPoint.value = response.previousDayLastPoint || null
  nextDayFirstPoint.value = response.nextDayFirstPoint || null
}

async function loadBatteryHistory() {
  if (!houseId) return

  const date = dateString.value
  if (isFutureDate(date)) {
    batteryHistory.value = []
    previousDayLastPoint.value = null
    nextDayFirstPoint.value = null
    return
  }

  // Show cached data immediately
  if (houseId) {
    const cached = getCache(houseId, 'history', date)
    if (cached && cached.points && cached.points.length > 0) {
      applyHistoryResponse(cached)
    }
  }

  // Fetch fresh data in background
  try {
    const response = await batteryApi.getHistory(date)
    // The day moved on while this was loading (a future day loads nothing to overwrite it)
    if (dateString.value !== date) return
    if (response && response.points && response.points.length > 0) {
      applyHistoryResponse(response)
      if (houseId) {
        setCache(houseId, 'history', date, response)
        pruneDateCache('history')
      }
    } else {
      batteryHistory.value = []
      previousDayLastPoint.value = null
      nextDayFirstPoint.value = null
      requestBackfillIfNeeded()
    }
  } catch {
    // Keep showing cached data if available
  }
}

// Axle VPP grid events: drawn as bands on the day's chart, and announced above it until they end.
// Declared before the date watcher below, which loads them immediately.
const vppEvents = ref([])
let vppLoadSequence = 0

async function loadVppEvents() {
  if (!houseId) return
  const sequence = ++vppLoadSequence
  const range = vppEventsPageRange(dateString.value)
  try {
    const response = await batteryApi.getVppEvents(range.from, range.to)
    if (sequence !== vppLoadSequence) return
    vppEvents.value = normaliseVppEvents(response && response.events)
  } catch {
    // Keep the events already shown
  }
}

const vppBands = computed(() => vppBandsForDay(vppEvents.value, dateString.value))

// Ticks once a minute so "in progress" and finished events update without a reload.
const now = ref(new Date())
const nowTimer = setInterval(() => { now.value = new Date() }, 60000)

const { formatTimeDisplay } = useFormatting()

// The owner's planned usage (extra use they said they'd have, see utils/usageBoosts.js): the ones not yet over, marked on the
// shown day's chart and drawn on the 7-day overview. Read here so they show without opening the editor.
const { usageBoosts, batteryOverrides, pauseCarForVppEnabled, savePauseCarForVpp, loadSettings: loadDeviceSettings, reloadSettings: reloadDeviceSettings } = useDeviceSettings()

// The car pause switch (owner, 2026-12-03): saved as soon as it is ticked, and put back if the save fails.
const pauseCarSaving = ref(false)
const pauseCarError = ref('')
async function onPauseCarChange(box) {
  pauseCarSaving.value = true
  pauseCarError.value = ''
  try {
    await savePauseCarForVpp(box.checked)
  } catch (error) {
    pauseCarError.value = error?.message || 'Could not save this setting'
  } finally {
    pauseCarSaving.value = false
    // Vue does not repaint a checkbox whose bound value did not change, so after a failed save the box would keep the
    // tick the person just gave it while the stored setting (and the app) is as before: show the real one.
    box.checked = pauseCarForVppEnabled.value
  }
}
loadDeviceSettings()
const liveBoosts = computed(() => currentBoosts(usageBoosts.value, now.value))
const boostBands = computed(() => boostBandsForDay(liveBoosts.value, dateString.value))
// The owner's action boosts (charge, hold, discharge, don't export; utils/batteryOverrides.js): the ones not yet over, marked on the shown day's chart. The
// Boost button (in the date row; what is in force shows on it) and the modal behind it read the same settings.
const overrideBands = computed(() => overrideBandsForDay(currentOverrides(batteryOverrides.value, now.value), dateString.value))

const vppNotices = computed(() => unfinishedVppEvents(vppEvents.value, now.value).map(event => ({
  key: event.start.toISOString() + event.direction,
  text: vppEventNotice(event, now.value, formatTimeDisplay),
  direction: event.direction,
  optedOut: event.optedOut
})))

// What the battery controller decided over the shown day (the strip under the Battery % chart), and the plan it is
// following for the next VPP export event (the reserve and hold lines). Declared before the date watcher below.
const batteryDecisions = ref([])
let decisionsLoadSequence = 0

async function loadBatteryDecisions({ clear = false } = {}) {
  if (!houseId) return
  const sequence = ++decisionsLoadSequence
  // On a new day, drop the old day's decisions at once: the one carried in from before it would otherwise be drawn
  // on the new day until the fetch lands.
  if (clear) batteryDecisions.value = []
  const range = decisionsQueryRange(dateString.value)
  if (!range) return
  try {
    const response = await batteryPlanApi.getDecisions(range.from, range.to)
    if (sequence !== decisionsLoadSequence) return
    batteryDecisions.value = normaliseDecisions(response && response.decisions)
  } catch {
    // Keep the decisions already shown
  }
}

const decisionSegments = computed(() => decisionSegmentsForDay(batteryDecisions.value, dateString.value, now.value))

const batteryPlan = ref(null)
let planLoadSequence = 0

// The Auto plan (the same response's `slots`): the app's slot-by-slot plan inside Auto zones, from now to the end
// of tomorrow. Read apart from the VPP lines, so either can be there without the other.
const autoPlan = ref(null)

// The 7-day projection (the same response's `projection`): the app's prediction of the battery hour by hour from now
// to the end of the seventh day after today, with or without an Auto zone. It is what the page draws as the predicted
// battery %, strip, forecast solar, use and cost; the Auto plan above only stands in where an older app sends none.
const projection = ref(null)

// Whether the inverter is locked or ignoring the battery's commands (the same response's `inverter`), as a warning, or null.
const inverterProblem = ref(null)

// How the planner's forecasts are tuned from how wrong they have been (the same response's `tuning`), or null: shown under the recap.
const forecastTuning = ref(null)

// The stretches Octopus has planned a smart charge for (the same response's `dispatchPrices`), which the plan prices at the night
// rate. The day chart draws the part still to come on the day shown as a dip in the red import line, unless the stored prices
// have it already (utils/dispatchPrices.js). Replaced whole by every plan load, so a slot that moved or was cancelled is redrawn.
// Never merged into `pricingData`, which the zones and the price analysis read: the chart makes its own copy of the line.
const dispatchStretches = ref([])
const plannedImportRuns = computed(() => dispatchRunsForDay(dispatchStretches.value, pricingData.value, dateString.value, now.value))

// Octoplus sessions (the same response's `sessions`): pink bands on the day's chart and the overview, and a line above the
// chart for each on the day shown (utils/octoplusSessions.js).
const octoplusSessions = ref([])
// The town whose weather the predictions were made from (the same response's `weather`, utils/weatherPlace.js)
const weatherPlace = ref(null)
const sessionBands = computed(() => sessionBandsForDay(octoplusSessions.value, dateString.value))
const sessionNotices = computed(() => sessionBands.value.map(band => ({
  key: band.kind + band.start.toISOString(),
  text: sessionLabel(band, formatTimeDisplay),
  joined: band.joined
})))

async function loadBatteryPlan() {
  if (!houseId) return
  const sequence = ++planLoadSequence
  try {
    const response = await batteryPlanApi.getPlan()
    if (sequence !== planLoadSequence) return
    batteryPlan.value = normaliseBatteryPlan(response)
    autoPlan.value = normaliseAutoPlan(response)
    projection.value = normaliseProjection(response)
    inverterProblem.value = inverterWarning(response)
    forecastTuning.value = normaliseTuning(response)
    dispatchStretches.value = normaliseDispatchPrices(response)
    octoplusSessions.value = normaliseSessions(response)
    weatherPlace.value = normaliseWeatherPlace(response)
  } catch {
    // Keep the plan already shown
  }
}

// The reserve lines only where the app's overlay can act: never inside an Auto zone, which plans the event itself (the
// app leaves those points out; this is the guard for an older app, or rules edited since the plan was made). What Auto
// plans for the event is marked on the predicted line instead.
const vppPlanLines = computed(() => planLinesForDay(planForZones(batteryPlan.value, resolvedZones.value), dateString.value))
const vppPlanNote = computed(() => planNote(vppPlanLines.value))
const autoEventMarkerForDay = computed(() =>
  autoEventMarker(batteryPlan.value, autoPlan.value, resolvedZones.value, dateString.value, now.value)
)

// The battery's charge now, for the start of the planned battery % line: the latest live reading, else today's last.
const liveBatteryPercent = ref(null)
const currentBatteryPercent = computed(() => {
  if (Number.isFinite(liveBatteryPercent.value)) return liveBatteryPercent.value
  if (!isToday.value) return null
  const last = batteryHistory.value[batteryHistory.value.length - 1]
  return last && Number.isFinite(last.batteryPercent) ? last.batteryPercent : null
})

// The "What if?" panel (owner, 2026-12-02): while a what-if is on, the prediction below is the app's re-plan with the
// sliders' inputs, drawn in place of the live one. `projection` itself is never touched, so going back is instant.
const whatIf = reactive(useBatteryScenario())
const tariffWhatIf = reactive(useTariffWhatIf())
const shownProjection = computed(() => whatIf.projection || projection.value)

// What is predicted: the projection (what is still to come, to today + 7), else the Auto plan from an older app.
const predicted = computed(() => projectionToShow(shownProjection.value, now.value) || autoPlan.value)

const plannedSegments = computed(() => plannedSegmentsForDay(predicted.value, dateString.value, now.value))
const plannedBatteryLine = computed(() =>
  withMarkerOnLine(
    plannedBatteryLineForDay(predicted.value, dateString.value, currentBatteryPercent.value, now.value),
    autoEventMarkerForDay.value
  )
)
const forecastEnergy = computed(() => forecastEnergyByHour(predicted.value, dateString.value, now.value))
const forecastCost = computed(() => forecastCostByHour(shownProjection.value, dateString.value, now.value))
// The Daily charts' prediction (owner, 2026-12-03: "everything should be included in the forecast"): the rest of today and the
// days after it that fall in the month shown, with every flow the projection carries.
const forecastDaily = computed(() =>
  forecastDaysOfMonth(shownProjection.value, selectedMonth.value.getFullYear(), selectedMonth.value.getMonth(), now.value)
)

// Forecast vs actual on a past day: the prediction kept for it, drawn over the real hourly bars with a summary beneath
const forecastRecap = useForecastRecap(dateString, chartMode, energyHistory, now)

// "Next 7 days": the whole projection on one chart, from now. Off until asked for (owner, 2026-12-02: the predictions
// should show the way the history does, a day at a time, not all 7 days at once), and remembered.
const showOutlook = ref(localStorage.getItem('battery-show-outlook') === '1')
watch(showOutlook, (on) => localStorage.setItem('battery-show-outlook', on ? '1' : '0'))

// The "Battery health" section (2026-12-02), remembered like the outlook
const showHealth = ref(localStorage.getItem('battery-show-health') === '1')
watch(showHealth, (on) => localStorage.setItem('battery-show-health', on ? '1' : '0'))
// It follows the chart above: the battery % line, or one bar per day of the energy (hourly energy chart) or of the
// net cost (hourly cost chart).
const outlookMode = computed(() => (chartMode.value === 'energy' ? 'energy' : chartMode.value === 'cost-hourly' ? 'cost' : 'battery'))
const outlookDays = computed(() => dailyProjectionTotals(shownProjection.value, now.value))
const outlook = computed(() =>
  outlookModel(shownProjection.value, vppEvents.value, Number.isFinite(liveBatteryPercent.value) ? liveBatteryPercent.value : null, now.value,
    undefined, liveBoosts.value, octoplusSessions.value)
)
// The cheap-rate window of every day of the overview: the published days' own, the later days a repeat of the latest of them
const outlookPriceBands = computed(() =>
  outlook.value ? priceBandsForDays(outlook.value.days, pricePattern.value, { startMs: outlook.value.startMs, endMs: outlook.value.endMs }, undefined, publishedPricePattern.value) : []
)
// The smart charges Octopus has planned that the stored prices do not hold yet, as bands over the same axis (utils/dispatchPrices.js),
// laid in with the cheap-rate bands as cheap as any other
const outlookCheapBands = computed(() =>
  outlook.value
    ? cheapBandsWithDispatches(
      outlookPriceBands.value,
      plannedDispatchBands(dispatchStretches.value, { startMs: outlook.value.startMs, endMs: outlook.value.endMs }, outlookPriceBands.value, now.value)
    )
    : outlookPriceBands.value
)

// The days after the one shown can be opened while the prediction reaches them, up to today + 7. Days before today
// always can (the next of them is today).
const canGoToNextDay = computed(() => {
  const next = new Date(selectedDate.value)
  next.setDate(next.getDate() + 1)
  const nextKey = dateKeyOf(next)
  if (nextKey <= dateKeyOf(now.value)) return true
  return nextKey <= lastProjectionDay(now.value) && planReachesDay(predicted.value, nextKey, now.value)
})

loadBatteryPlan()
loadPricePattern()

watch(dateString, () => {
  backfillRequestedForDate.value = null
  loadPricing()
  loadBatteryHistory()
  loadEnergyHistory()
  loadVppEvents()
  loadBatteryDecisions({ clear: true })
}, { immediate: true })

// SignalR connection for real-time battery updates
let signalR = houseId ? useSignalR(houseId) : null

async function initializeSignalR() {
  if (!signalR) return

  try {
    await signalR.connect()
    signalR.on('battery-state-changed', (data) => {
      if (data.batteryPercent == null) return
      const percent = Number(data.batteryPercent)
      if (Number.isFinite(percent)) liveBatteryPercent.value = percent
      if (!isToday.value) return

      const newPoint = {
        timestamp: new Date().toISOString(),
        batteryPercent: data.batteryPercent
      }

      // Only append if newer than the last point
      const lastPoint = batteryHistory.value[batteryHistory.value.length - 1]
      if (!lastPoint || new Date(newPoint.timestamp) > new Date(lastPoint.timestamp)) {
        batteryHistory.value = [...batteryHistory.value, newPoint]
      }
    })

    signalR.on('battery-history-replaced', (data) => {
      if (data.date === dateString.value) {
        loadBatteryHistory()
        loadPricing()
      }
    })

    signalR.on('energy-history-changed', (data) => {
      if (data.date === dateString.value) {
        loadEnergyHistory()
      }
      if (chartMode.value === 'daily' || chartMode.value === 'cost-daily') {
        loadDailyEnergy()
      }
      if (chartMode.value === 'monthly' || chartMode.value === 'cost-monthly') {
        loadMonthlyEnergy()
      }
    })

    signalR.on('energy-history-replaced', (data) => {
      if (data.date === dateString.value) {
        loadEnergyHistory()
      }
      if (chartMode.value === 'daily' || chartMode.value === 'cost-daily') {
        loadDailyEnergy()
      }
      if (chartMode.value === 'monthly' || chartMode.value === 'cost-monthly') {
        loadMonthlyEnergy()
      }
    })

    signalR.on('vpp-events-changed', () => {
      loadVppEvents()
    })

    // The device settings changed, possibly on another device (an override set or cancelled there): read them again
    signalR.on('device-settings-changed', () => {
      reloadDeviceSettings()
    })

    signalR.on('battery-decisions-changed', () => {
      loadBatteryDecisions()
    })

    signalR.on('battery-plan-changed', () => {
      loadBatteryPlan()
    })

    // The app pushed a day's prices (a rate override began or ended): redraw them if it is the day shown
    signalR.on('battery-pricing-changed', (data) => {
      // (a day showing a repeat of another day's rates follows that day's too)
      if (pricingEventIsForDay(data, dateString.value) || pricingEventIsForDay(data, pricingAssumedFrom.value)) loadPricing()
      loadPricePattern()
    })

    // The app's answer to a "What if?" request (matched to it by requestId in useBatteryScenario)
    signalR.on('battery-scenario-result', (data) => {
      whatIf.handleResult(data)
    })

    // The app's answers to a "Tariff what-if" request: repriced first, then each tariff's planned figure (useTariffWhatIf)
    signalR.on('tariff-whatif-result', (data) => {
      tariffWhatIf.handleResult(data)
    })
  } catch (err) {
    console.error('Failed to connect to SignalR for battery updates:', err)
  }
}

onMounted(() => {
  initializeSignalR()
  document.addEventListener('visibilitychange', handleVisibilityChange)
})

onUnmounted(async () => {
  document.removeEventListener('visibilitychange', handleVisibilityChange)
  clearInterval(nowTimer)
  if (signalR) {
    signalR.off('battery-state-changed')
    signalR.off('battery-history-replaced')
    signalR.off('energy-history-changed')
    signalR.off('energy-history-replaced')
    signalR.off('vpp-events-changed')
    signalR.off('battery-decisions-changed')
    signalR.off('battery-plan-changed')
    signalR.off('battery-pricing-changed')
    signalR.off('battery-scenario-result')
    signalR.off('tariff-whatif-result')
    await signalR.disconnect()
  }
})

async function handleVisibilityChange() {
  if (document.visibilityState !== 'visible') return

  // Reconnect SignalR if the connection dropped while dormant
  if (signalR) {
    await signalR.ensureConnected()
  }

  // Reload data to catch up on anything missed
  reloadEverything()
}

// Fetch everything on the page again, for when events may have been missed (the app came back to the foreground, or the
// live connection dropped and returned).
function reloadEverything() {
  now.value = new Date()
  loadPricing()
  loadPricePattern()
  loadBatteryHistory()
  loadEnergyHistory()
  loadVppEvents()
  loadBatteryDecisions()
  loadBatteryPlan()
}

// A connection that dropped and came back may have missed any of the events above
const reconnected = reconnectDetector()
if (signalR) {
  watch(signalR.isConnected, (connected) => {
    if (reconnected(connected)) reloadEverything()
  })
}

// Zone rules
const { rules, outsideZones, setOutsideZones, getResolvedZones, addRule, updateRule, deleteRule, getRuleById, hasOverlap, savingRuleIds, saveError } = useBatteryRules()

const resolvedZones = getResolvedZones(pricingData)

// Zones list modal
const showZonesList = ref(false)

// Editor sits above the list when it was opened from the list (so list stays
// visible underneath and the user can pick another zone after closing it).
const editorZIndex = computed(() => showZonesList.value ? 1100 : 1000)

function handleEditZoneFromList(ruleId) {
  handleEditZone(ruleId)
}

// Setup modal state
const showSetupModal = ref(false)
const showCarModal = ref(false)
// The battery boost modal (the four kinds of boost, the quick actions, one list), opened by the Boost button in the date row
const showBoostModal = ref(false)
// The planned usage modal, opened by the Planned usage button beside it
const showPlannedModal = ref(false)
// Only Auto plans around planned usage (a drawn Auto zone, or the gaps being Auto), so the dialog says so when there is none
const hasAutoZone = computed(() => hasAutoAnywhere(rules.value, outsideZones.value))

// Modal state
const showModal = ref(false)
const modalStartMinutes = ref(0)
const modalEndMinutes = ref(0)
const modalEditingRule = ref(null)
const modalSuggestedAction = ref(null)
const modalSuggestedTargetPercent = ref(null)
const modalSuggestedStartRuleTypeKey = ref(null)
const modalSuggestedEndRuleTypeKey = ref(null)
const overlapError = ref(false)
let overlapTimer = null
const saveErrorVisible = ref(false)
let saveErrorTimer = null

function showOverlapError() {
  overlapError.value = true
  clearTimeout(overlapTimer)
  overlapTimer = setTimeout(() => {
    overlapError.value = false
  }, 3000)
}

watch(saveError, (val) => {
  if (val) {
    saveErrorVisible.value = true
    clearTimeout(saveErrorTimer)
    saveErrorTimer = setTimeout(() => {
      saveErrorVisible.value = false
      saveError.value = null
    }, 4000)
  }
})

function handleCreateZone({ startMinutes, endMinutes, suggestedAction, suggestedTargetPercent, suggestedStartRuleTypeKey, suggestedEndRuleTypeKey }) {
  const proposed = { startMinutes, endMinutes }
  if (hasOverlap(proposed, resolvedZones.value)) {
    showOverlapError()
    return
  }

  modalStartMinutes.value = startMinutes
  modalEndMinutes.value = endMinutes
  modalEditingRule.value = null
  modalSuggestedAction.value = suggestedAction || null
  modalSuggestedTargetPercent.value = suggestedTargetPercent ?? null
  modalSuggestedStartRuleTypeKey.value = suggestedStartRuleTypeKey || null
  modalSuggestedEndRuleTypeKey.value = suggestedEndRuleTypeKey || null
  showModal.value = true
}

// From the zones list: a new Auto zone, all day by default (00:00 to 00:00, which resolves to the whole day here and
// in the app's BatteryZoneResolver alike), aiming for 20%. No overlap check: an Auto zone may cover manual ones.
function handleAddAutoZone() {
  modalStartMinutes.value = 0
  modalEndMinutes.value = 0
  modalEditingRule.value = null
  modalSuggestedAction.value = 'auto'
  modalSuggestedTargetPercent.value = AUTO_DEFAULT_TARGET_PERCENT
  modalSuggestedStartRuleTypeKey.value = null
  modalSuggestedEndRuleTypeKey.value = null
  showModal.value = true
}

function handleEditZone(ruleId) {
  const rule = getRuleById(ruleId)
  if (!rule) return

  const zone = resolvedZones.value.find(z => z.ruleId === ruleId)
  modalStartMinutes.value = zone ? zone.startMinutes : (rule.startTime?.fixedTimeMinutes ?? 0)
  modalEndMinutes.value = zone ? zone.endMinutes : (rule.endTime?.fixedTimeMinutes ?? 0)
  modalEditingRule.value = rule
  showModal.value = true
}

function closeModal() {
  showModal.value = false
}

function handleUpdateTarget({ ruleId, targetPercent }) {
  const rule = getRuleById(ruleId)
  if (!rule) return
  updateRule(ruleId, { ...rule, targetPercent })
}

function handleUpdateEdgeTime({ ruleId, edge, minutes }) {
  const rule = getRuleById(ruleId)
  if (!rule) return
  if (edge === 'start') {
    updateRule(ruleId, {
      ...rule,
      startTime: { ...rule.startTime, type: 'fixed-time', fixedTimeMinutes: minutes }
    })
  } else {
    updateRule(ruleId, {
      ...rule,
      endTime: { ...rule.endTime, type: 'fixed-time', fixedTimeMinutes: minutes }
    })
  }
}

function handleSave({ ruleData, editingRuleId }) {
  if (editingRuleId) {
    updateRule(editingRuleId, ruleData)
  } else {
    addRule(ruleData)
  }
  closeModal()
}

function handleDelete(ruleId) {
  deleteRule(ruleId)
  closeModal()
}
</script>

<style scoped>
.battery-view {
  display: flex;
  flex-direction: column;
  height: calc(100dvh - 60px - var(--safe-top) - var(--safe-bottom));
  width: 100%;
  position: relative;
  overflow-y: auto;
}

.date-nav {
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 0.5rem;
  padding: 0.5rem 1rem;
  flex-shrink: 0;
  position: relative;
}

.date-nav-btn {
  background: var(--bg-tertiary);
  color: var(--color-primary);
  border: 1px solid var(--border-color);
  border-radius: 8px;
  padding: 0.4rem 0.7rem;
  font-size: 1rem;
  font-weight: 600;
  cursor: pointer;
  transition: background 0.15s, border-color 0.15s, color 0.15s;
  line-height: 1;
}

.date-nav-btn:hover:not(:disabled) {
  background: var(--color-primary);
  color: var(--text-header);
  border-color: var(--color-primary);
}

.date-nav-btn:disabled {
  opacity: 0.3;
  cursor: not-allowed;
}

.recalc-btn {
  margin-left: 0.25rem;
  padding: 0.4rem 0.55rem;
  display: inline-flex;
  align-items: center;
  justify-content: center;
}

.recalc-btn svg {
  display: block;
}

.recalc-spinner {
  animation: recalc-spin 1s linear infinite;
}

@keyframes recalc-spin {
  from { transform: rotate(0deg); }
  to { transform: rotate(360deg); }
}

.date-label {
  font-size: 1.05rem;
  font-weight: 600;
  color: var(--text-primary);
  min-width: 200px;
  text-align: center;
  letter-spacing: 0.01em;
}

/* The Boost and Planned usage buttons share the date row (no row of their own). They give way first: an active one's text is cut short with an ellipsis. */
.boost-slot {
  flex: 0 1 auto;
  min-width: 0;
  max-width: 22rem;
  margin-left: 0.25rem;
}

@media (max-width: 600px) {
  .date-nav {
    padding-left: 0.5rem;
    padding-right: 0.5rem;
    gap: 0.35rem;
  }

  .date-label {
    min-width: 0;
    flex: 0 0 auto;
    font-size: 0.95rem;
  }

  .date-nav-btn {
    padding-left: 0.55rem;
    padding-right: 0.55rem;
  }

  .recalc-btn {
    margin-left: 0;
    padding-left: 0.45rem;
    padding-right: 0.45rem;
  }

  .boost-slot {
    margin-left: 0;
  }
}

/* The narrowest phones (320px): everything in the row tightens a little so all six controls fit on the one line, whole, with the counts showing */
@media (max-width: 360px) {
  .date-nav {
    padding-left: 0.25rem;
    padding-right: 0.25rem;
    gap: 0.25rem;
  }

  .date-label {
    font-size: 0.8rem;
  }

  .date-nav-btn {
    padding-left: 0.4rem;
    padding-right: 0.4rem;
    font-size: 0.9rem;
  }

  .recalc-btn {
    padding-left: 0.35rem;
    padding-right: 0.35rem;
  }
}

.chart-wrapper {
  position: relative;
  /* At least most of the screen, so the "Next 7 days" overview below it is reached by scrolling */
  flex: 1 0 max(320px, calc(100dvh - 200px));
  min-height: 0;
}

.outlook-toggle-row {
  flex-shrink: 0;
  display: flex;
  justify-content: center;
  flex-wrap: wrap;
  gap: 0.5rem;
  padding: 0 1rem 0.5rem;
}

.outlook-toggle {
  background: none;
  border: 1px solid var(--border-color);
  border-radius: 6px;
  padding: 0.3rem 0.8rem;
  font-size: 0.8rem;
  color: var(--text-secondary);
  cursor: pointer;
}

.outlook-toggle:hover {
  color: var(--text-primary);
  background: var(--bg-tertiary);
}

.weather-place {
  align-self: center;
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.car-pause-toggle {
  display: inline-flex;
  align-items: center;
  gap: 0.35rem;
  font-size: 0.8rem;
  color: var(--text-secondary);
  cursor: pointer;
}

.car-pause-error {
  font-size: 0.8rem;
  color: var(--color-error, #c0392b);
}

.outlook-toggle.whatif-on {
  border-color: var(--color-warning);
  color: var(--text-primary);
}

.inverter-warning {
  flex-shrink: 0;
  margin: 0 1rem 0.5rem;
  padding: 0.5rem 0.9rem;
  border-radius: 8px;
  border: 1px solid var(--color-danger, #e74c3c);
  background: color-mix(in srgb, var(--color-danger, #e74c3c) 12%, transparent);
  color: var(--text-primary);
  font-size: 0.9rem;
  text-align: center;
}

.vpp-notices {
  flex-shrink: 0;
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 0.15rem;
  padding: 0 1rem 0.25rem;
}

.plan-note {
  margin: 0.5rem 0.75rem 0;
  font-size: 0.8rem;
  line-height: 1.4;
  color: var(--text-secondary);
}

.vpp-notice {
  display: inline-flex;
  align-items: center;
  gap: 0.4rem;
  font-size: 0.85rem;
  font-weight: 500;
  color: var(--text-primary);
  text-align: center;
}

.vpp-notice-dot {
  width: 0.6rem;
  height: 0.6rem;
  border-radius: 2px;
  flex-shrink: 0;
  background: var(--color-warning, #f39c12);
}

.session-notice .vpp-notice-dot {
  background: var(--color-octoplus, #e0529c);
}

.vpp-notice-import .vpp-notice-dot {
  background: var(--color-primary);
}

.vpp-notice-opted-out {
  color: var(--text-secondary);
}


.vpp-notice-opted-out .vpp-notice-dot {
  opacity: 0.45;
}

.overlap-toast {
  position: absolute;
  bottom: 80px;
  left: 50%;
  transform: translateX(-50%);
  background: var(--color-danger, #e74c3c);
  color: white;
  padding: 0.75rem 1.25rem;
  border-radius: 8px;
  font-size: 0.9rem;
  font-weight: 500;
  box-shadow: 0 4px 12px rgba(0, 0, 0, 0.15);
  z-index: 500;
  animation: fadeIn 0.2s;
  white-space: nowrap;
}

@keyframes fadeIn {
  from { opacity: 0; transform: translateX(-50%) translateY(10px); }
  to { opacity: 1; transform: translateX(-50%) translateY(0); }
}
</style>
