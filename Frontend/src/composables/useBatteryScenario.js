import { computed, onUnmounted, ref } from 'vue'
import { batteryScenarioApi } from '../services/batteryScenarioApi.js'
import {
  DEFAULT_SCENARIO,
  clampScenario,
  createScenarioRunner,
  isDefaultScenario,
  scenarioLabel
} from '../utils/scenario.js'

/**
 * The battery page's "What if?" state (owner, 2026-12-02). One per page, not a singleton: a scenario is for looking at,
 * never kept, so a reload or a visit later always shows the real forecast.
 *
 * - `scenario`: the slider values (what is being asked for).
 * - `projection`: the app's prediction for the scenario being shown, or null for the real forecast; the page draws this
 *   in place of the live one while it is set.
 * - `status` / `error`: 'idle' | 'calculating' | 'ready' | 'error', and why.
 *
 * The page feeds `battery-scenario-result` messages to `handleResult` (it owns the SignalR connection; this never opens
 * one, so it cannot take the page's down).
 */
export function useBatteryScenario(send = body => batteryScenarioApi.request(body)) {
  const scenario = ref({ ...DEFAULT_SCENARIO })
  const panelOpen = ref(false)
  const status = ref('idle')
  const error = ref(null)
  const errorKind = ref(null)
  const result = ref(null)

  const runner = createScenarioRunner({
    send,
    onChange: state => {
      status.value = state.status
      error.value = state.error
      errorKind.value = state.errorKind
      result.value = state.result
    }
  })

  const projection = computed(() => result.value?.projection ?? null)
  const shownScenario = computed(() => result.value?.scenario ?? null)
  const active = computed(() => projection.value !== null)
  const label = computed(() => (shownScenario.value ? scenarioLabel(shownScenario.value) : 'What-if'))
  const calculatedAt = computed(() => result.value?.generatedAt ?? null)

  /** Changes the sliders and asks for the new prediction (the forecast's own values go back to the real one). */
  function setScenario(next) {
    scenario.value = clampScenario(next)
    runner.run(scenario.value)
  }

  /** Back to the real forecast, sliders too. */
  function reset() {
    scenario.value = { ...DEFAULT_SCENARIO }
    runner.reset()
  }

  /** Asks again for the scenario already set, after an error. */
  function retry() {
    runner.run(scenario.value)
  }

  onUnmounted(() => runner.reset())

  return {
    scenario,
    panelOpen,
    status,
    error,
    errorKind,
    projection,
    shownScenario,
    active,
    label,
    calculatedAt,
    isDefault: computed(() => isDefaultScenario(scenario.value)),
    setScenario,
    reset,
    retry,
    handleResult: raw => runner.handleResult(raw)
  }
}
