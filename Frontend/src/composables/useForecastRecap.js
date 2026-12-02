// Forecast vs actual on the battery page: loads the prediction the NetDaemon app kept for the day shown, when that day
// is in the past and the page is on the hourly energy or cost chart, and works out what to draw and say about it.
// All the sums are in utils/forecastVsActual.js; this only fetches, remembers and ties it to the page's refs.

import { computed, ref, watch } from 'vue'
import { batteryPlanApi } from '../services/batteryPlanApi.js'
import { wallClock } from '../utils/vppEvents.js'
import { compareForecast, normaliseSnapshot, recapBars } from '../utils/forecastVsActual.js'

// A past day's prediction never changes, so it is fetched once per day (including "none was kept") for the visit.
const remembered = new Map()

/**
 * @param {import('vue').Ref<string>} dateKey - the day shown, 'YYYY-MM-DD'
 * @param {import('vue').Ref<string>} chartMode - the page's chart mode ('energy' and 'cost-hourly' show the recap)
 * @param {import('vue').Ref<Array>} energyHistory - the day's real hourly points
 * @param {import('vue').Ref<Date>} now - the page's clock
 * @returns {{ recapEnergy, recapCost, comparison, loading, failed, active }} refs: the dashed bars for the chart (empty
 *   when the recap is off or none was kept), the comparison for the summary (null while anything it needs is loading),
 *   whether something is still loading, whether the prediction could not be fetched, and whether the recap applies to
 *   what is on screen
 */
export function useForecastRecap(dateKey, chartMode, energyHistory, now) {
  const snapshot = ref(null)
  // The day `snapshot` belongs to, and the day whose fetch failed, so an answer for a day already left is ignored
  const loadedFor = ref('')
  const failedFor = ref('')
  // The day the real hours in `energyHistory` are for: the page assigns a new array when a day's history arrives (from
  // its cache, or the API, or empty), so the day shown at that moment is the day they are for.
  const historyFor = ref(dateKey.value)
  watch(energyHistory, () => { historyFor.value = dateKey.value })

  const active = computed(() =>
    (chartMode.value === 'energy' || chartMode.value === 'cost-hourly') && dateKey.value < wallClock(now.value).date
  )

  async function load(day) {
    if (remembered.has(day)) {
      snapshot.value = remembered.get(day)
      loadedFor.value = day
      return
    }
    snapshot.value = null
    loadedFor.value = ''
    failedFor.value = ''
    try {
      const normalised = normaliseSnapshot(await batteryPlanApi.getForecastSnapshot(day))
      remembered.set(day, normalised)
      if (dateKey.value !== day) return
      snapshot.value = normalised
      loadedFor.value = day
    } catch {
      // Not remembered, so the next visit to the day tries again
      if (dateKey.value === day) failedFor.value = day
    }
  }

  watch([dateKey, active], ([day, on]) => {
    if (on) load(day)
  }, { immediate: true })

  const ready = computed(() => active.value && loadedFor.value === dateKey.value)
  const failed = computed(() => active.value && failedFor.value === dateKey.value)
  const loading = computed(() => active.value && !ready.value && !failed.value)

  const bars = computed(() => (ready.value ? recapBars(snapshot.value, dateKey.value) : { energy: [], cost: [] }))
  // Held back until the real hours are the shown day's, or a slow load would compare one day's prediction with another's
  const comparison = computed(() =>
    ready.value && historyFor.value === dateKey.value ? compareForecast(snapshot.value, energyHistory.value, dateKey.value) : null
  )

  return {
    recapEnergy: computed(() => bars.value.energy),
    recapCost: computed(() => bars.value.cost),
    comparison,
    loading,
    failed,
    active
  }
}
