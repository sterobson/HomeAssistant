import { computed, onUnmounted, ref } from 'vue'
import { tariffWhatIfApi } from '../services/tariffWhatIfApi.js'
import { createTariffRunner, monthOptions, repricingCheck, requestBody, tariffTable } from '../utils/tariffWhatIf.js'

/**
 * The battery page's "Tariff what-if" state (owner, 2026-12-02). One per page, not a singleton: it is for looking at, never kept, so a
 * reload always starts clean. The page feeds `tariff-whatif-result` messages to `handleResult` (it owns the SignalR connection; this
 * never opens one, so it cannot take the page's down).
 *
 * - `month` / `exportChoice` / `region`: what is being asked for (an empty region means "from the house's own tariff").
 * - `status` / `error` / `result`: from the runner (utils/tariffWhatIf.js).
 * - `table`: the rows, with savings against the house's own tariff; `check`: how well repricing reproduces the bill.
 */
export function useTariffWhatIf(send = body => tariffWhatIfApi.request(body), now = () => new Date()) {
  const months = monthOptions(now())
  const month = ref(months[0].value)
  const exportChoice = ref('outgoing')
  const region = ref('')
  const panelOpen = ref(false)
  const status = ref('idle')
  const error = ref(null)
  const errorKind = ref(null)
  const result = ref(null)

  const runner = createTariffRunner({
    send,
    onChange: state => {
      status.value = state.status
      error.value = state.error
      errorKind.value = state.errorKind
      result.value = state.result
    }
  })

  const table = computed(() => tariffTable(result.value))
  const check = computed(() => repricingCheck(result.value))
  const busy = computed(() => status.value === 'working' || status.value === 'planning')
  const plannedCount = computed(() => (result.value?.tariffs ?? []).filter(t => t.planned).length)
  const plannableCount = computed(() => (result.value?.tariffs ?? []).filter(t => t.available && !t.plannedReason).length)

  /** Asks for the month, with the export and region chosen. */
  function run() {
    return runner.run(requestBody({ month: month.value, region: region.value, exportChoice: exportChoice.value }))
  }

  function reset() {
    runner.reset()
  }

  onUnmounted(() => runner.reset())

  return {
    months,
    month,
    exportChoice,
    region,
    panelOpen,
    status,
    error,
    errorKind,
    result,
    table,
    check,
    busy,
    plannedCount,
    plannableCount,
    run,
    reset,
    handleResult: raw => runner.handleResult(raw)
  }
}
