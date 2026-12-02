// The battery page's "Tariff what-if" (owner, 2026-12-02): what a past month would have cost on another Octopus tariff, with the
// same use. The pricing is C# in the NetDaemon app (it reads the month's stored history and Octopus's public rates, and replays
// the Auto planner), so the page asks for it: POST tariff-whatif (the Functions app relays it over SignalR to the app), and the
// answers come back over SignalR as `tariff-whatif-result` messages with the same requestId. The first message has the repriced
// figures; further ones add the planned figure tariff by tariff; the last has `final` set. Each carries everything known so
// far, so the page replaces what it showed.
//
// This file is the pure part: month choices, how figures are compared and written, the chart's data, and the runner that sends
// a request, matches the answers to it, and gives up when the app goes quiet. Nothing here changes real settings.

/** Seconds the app may take to say anything: 30 days of history and 14 rate lookups, each of which Octopus may make us retry. */
export const FIRST_ANSWER_TIMEOUT_MS = 90000

/** Once it has said something, how long before the next message (planning one tariff takes a few seconds, more on a small machine). */
export const NEXT_ANSWER_TIMEOUT_MS = 60000

/** How long to wait before asking again after the app said it was busy or that it was too soon. */
export const TARIFF_RETRY_MS = 6000

/** How many times a busy answer is asked again before it is shown as the error it is. */
export const TARIFF_MAX_RETRIES = 3

/** The two exports a request may pair with the tariffs that have none of their own. */
export const EXPORT_CHOICES = [
  { value: 'outgoing', label: 'Outgoing Octopus (flat rate)' },
  { value: 'fixed', label: 'Outgoing Fixed (12 months)' }
]

/** Octopus's regions, by the letter that ends a tariff code (there is no I and no O). */
export const REGIONS = [
  ['A', 'Eastern England'], ['B', 'East Midlands'], ['C', 'London'], ['D', 'Merseyside and North Wales'],
  ['E', 'West Midlands'], ['F', 'North East England'], ['G', 'North West England'], ['H', 'Southern England'],
  ['J', 'South East England'], ['K', 'South Wales'], ['L', 'South West England'], ['M', 'Yorkshire'],
  ['N', 'Southern Scotland'], ['P', 'Northern Scotland']
].map(([value, name]) => ({ value, label: `${value} - ${name}` }))

const MONTH_NAMES = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December']

/** "2026-11" -> "November 2026". */
export function monthLabel(month) {
  const m = /^(\d{4})-(\d{2})$/.exec(String(month))
  if (!m) return String(month ?? '')
  return `${MONTH_NAMES[Number(m[2]) - 1]} ${m[1]}`
}

/** The months that are over, newest first, for the picker: the last twelve before the one `now` is in. */
export function monthOptions(now = new Date(), count = 12) {
  const options = []
  let year = now.getFullYear()
  let month = now.getMonth() // 0-based; the current month is not over, so start one before it
  for (let i = 0; i < count; i++) {
    month -= 1
    if (month < 0) {
      month = 11
      year -= 1
    }
    const value = `${year}-${String(month + 1).padStart(2, '0')}`
    options.push({ value, label: monthLabel(value) })
  }
  return options
}

const pounds = new Intl.NumberFormat('en-GB', { style: 'currency', currency: 'GBP', minimumFractionDigits: 2, maximumFractionDigits: 2 })

/** 3605 -> "£36.05"; a negative is "-£2.10" (a credit). null/undefined/NaN -> "-" (no figure: never a zero). */
export function formatPounds(pence) {
  if (typeof pence !== 'number' || !Number.isFinite(pence)) return '-'
  const text = pounds.format(Math.abs(pence) / 100)
  return pence < 0 && Math.round(Math.abs(pence)) > 0 ? `-${text}` : text
}

/** A saving: "saves £4.20", "costs £12.80 more", "same". `saving` is pence (positive = cheaper than the baseline). */
export function savingText(saving) {
  if (typeof saving !== 'number' || !Number.isFinite(saving)) return ''
  if (Math.round(Math.abs(saving)) === 0) return 'about the same'
  return saving > 0 ? `saves ${formatPounds(saving)}` : `${formatPounds(-saving)} more`
}

/** "+5%" / "-3%": how far `value` is from `baseline`, in percent of the baseline. */
export function percentDifference(value, baseline) {
  if (typeof value !== 'number' || typeof baseline !== 'number' || !Number.isFinite(value) || !Number.isFinite(baseline) || baseline === 0) return null
  const percent = Math.round(((value - baseline) / Math.abs(baseline)) * 100)
  return percent > 0 ? `+${percent}%` : `${percent}%`
}

const arrayOr = value => (Array.isArray(value) ? value : [])
const numberOrNull = value => (typeof value === 'number' && Number.isFinite(value) ? value : null)

function normaliseCost(cost) {
  if (!cost || typeof cost !== 'object') return null
  const n = key => numberOrNull(cost[key]) ?? 0
  return {
    importPence: n('importPence'),
    exportPence: n('exportPence'),
    standingPence: n('standingPence'),
    carPence: n('carPence'),
    chargeAdjustmentPence: n('chargeAdjustmentPence'),
    totalPence: n('totalPence'),
    importKwh: n('importKwh'),
    exportKwh: n('exportKwh'),
    clippedKwh: n('clippedKwh'),
    startChargePercent: n('startChargePercent'),
    endChargePercent: n('endChargePercent')
  }
}

/**
 * A `tariff-whatif-result` message read into what the page uses, or null if it is not one. Arrays are always arrays, and a missing
 * figure stays null (it is shown as "-", never as £0.00).
 */
export function normaliseResult(raw) {
  if (!raw || typeof raw !== 'object') return null
  const data = raw.data && typeof raw.data === 'object' ? raw.data : null
  return {
    requestId: String(raw.requestId ?? ''),
    ok: raw.ok === true,
    error: typeof raw.error === 'string' && raw.error ? raw.error : null,
    retry: raw.retry === true,
    final: raw.final === true,
    generatedAt: typeof raw.generatedAt === 'string' ? raw.generatedAt : null,
    month: typeof raw.month === 'string' ? raw.month : null,
    region: typeof raw.region === 'string' ? raw.region : null,
    regionName: typeof raw.regionName === 'string' ? raw.regionName : null,
    regionSource: typeof raw.regionSource === 'string' ? raw.regionSource : null,
    currentId: typeof raw.currentId === 'string' ? raw.currentId : null,
    planningSeconds: numberOrNull(raw.planningSeconds),
    notes: arrayOr(raw.notes).filter(n => typeof n === 'string'),
    data: data && {
      daysInMonth: numberOrNull(data.daysInMonth) ?? 0,
      daysComplete: numberOrNull(data.daysComplete) ?? 0,
      daysPartial: numberOrNull(data.daysPartial) ?? 0,
      daysEmpty: numberOrNull(data.daysEmpty) ?? 0,
      expectedHours: numberOrNull(data.expectedHours) ?? 0,
      coveredHours: numberOrNull(data.coveredHours) ?? 0,
      missingHours: numberOrNull(data.missingHours) ?? 0,
      missingDays: arrayOr(data.missingDays).map(d => ({ date: String(d?.date ?? ''), missingHours: numberOrNull(d?.missingHours) ?? 0 })),
      carHours: numberOrNull(data.carHours) ?? 0,
      carKwh: numberOrNull(data.carKwh) ?? 0
    },
    actual: raw.actual && typeof raw.actual === 'object'
      ? {
          cost: normaliseCost(raw.actual.cost),
          standingFrom: typeof raw.actual.standingFrom === 'string' ? raw.actual.standingFrom : null,
          days: arrayOr(raw.actual.days).map(d => ({ date: String(d?.date ?? ''), repricedPence: numberOrNull(d?.repricedPence) }))
        }
      : null,
    tariffs: arrayOr(raw.tariffs).map(t => ({
      id: String(t?.id ?? ''),
      name: String(t?.name ?? ''),
      importProduct: typeof t?.importProduct === 'string' ? t.importProduct : null,
      exportProduct: typeof t?.exportProduct === 'string' ? t.exportProduct : null,
      exportName: typeof t?.exportName === 'string' ? t.exportName : null,
      current: t?.current === true,
      available: t?.available === true,
      reason: typeof t?.reason === 'string' ? t.reason : null,
      rules: arrayOr(t?.rules).filter(r => typeof r === 'string'),
      cheapestImportPence: numberOrNull(t?.cheapestImportPence),
      dearestImportPence: numberOrNull(t?.dearestImportPence),
      standingPencePerDay: numberOrNull(t?.standingPencePerDay),
      repriced: normaliseCost(t?.repriced),
      planned: normaliseCost(t?.planned),
      plannedReason: typeof t?.plannedReason === 'string' ? t.plannedReason : null,
      days: arrayOr(t?.days).map(d => ({ date: String(d?.date ?? ''), repricedPence: numberOrNull(d?.repricedPence), plannedPence: numberOrNull(d?.plannedPence) }))
    }))
  }
}

/**
 * The table's rows. The saving is measured against the house's own tariff in the same column (repriced against repriced, planned
 * against planned), so a saving is the tariff's and not the planner's against the owner's own rules; with no row for the house's
 * tariff, the repriced column is measured against what was actually paid and the planned one has no saving.
 *
 * @returns {{ rows: object[], baselineRepriced: number|null, baselinePlanned: number|null, baselineName: string }}
 */
export function tariffTable(result) {
  if (!result) return { rows: [], baselineRepriced: null, baselinePlanned: null, baselineName: '' }
  const current = result.tariffs.find(t => t.current && t.available)
  const baselineRepriced = current?.repriced?.totalPence ?? result.actual?.cost?.totalPence ?? null
  const baselinePlanned = current?.planned?.totalPence ?? null
  const rows = result.tariffs.map(t => {
    const repriced = t.repriced?.totalPence ?? null
    const planned = t.planned?.totalPence ?? null
    return {
      ...t,
      repricedPence: repriced,
      plannedPence: planned,
      repricedSaving: repriced != null && baselineRepriced != null && !t.current ? baselineRepriced - repriced : null,
      plannedSaving: planned != null && baselinePlanned != null && !t.current ? baselinePlanned - planned : null,
      carPence: t.planned?.carPence ?? t.repriced?.carPence ?? null,
      carFrom: t.planned ? 'planned' : t.repriced ? 'repriced' : null
    }
  })
  return { rows, baselineRepriced, baselinePlanned, baselineName: current ? current.name : 'what was paid' }
}

/**
 * How close repricing comes to the bill on the house's own tariff: the repriced figure for its own row against what was actually paid
 * (history costs plus standing charge). This is NOT an independent error bar: the own row's smart-charging hours are read from what each
 * hour really cost, so it is partly derived from the bill it is compared with. What the gap does measure is netting inside each hour and
 * the product version (7.9p night against the 7.6p paid). The export figures are the independent part: export is priced at a flat rate
 * on both sides and the dispatch inference does not touch it, so the difference between them is the netting alone. Null without both figures.
 */
export function repricingCheck(result) {
  const own = result?.tariffs.find(t => t.current && t.available)
  const repriced = own?.repriced?.totalPence
  const actual = result?.actual?.cost?.totalPence
  if (repriced == null || actual == null || !result.actual?.standingFrom) return null
  return {
    name: own.name,
    repricedPence: repriced,
    actualPence: actual,
    gapPence: repriced - actual,
    percent: percentDifference(repriced, actual),
    exportRepricedPence: own.repriced.exportPence,
    exportActualPence: result.actual.cost.exportPence
  }
}

/** The data-quality line: "All 720 hours" or "698 of 720 hours: 22 missing on 3 days, left out of every figure". */
export function dataQualityText(data) {
  if (!data) return ''
  if (data.missingHours === 0) return `All ${data.expectedHours} hours of the month are stored`
  const days = data.missingDays.length
  return `${data.coveredHours} of ${data.expectedHours} hours are stored: ${data.missingHours} missing on ${days} ${days === 1 ? 'day' : 'days'}, left out of every figure`
}

/** "5 Nov (3 h)" for each day with missing hours, and "all day" for one with none stored. */
export function missingDayText(day) {
  const [, , month, date] = /^(\d{4})-(\d{2})-(\d{2})$/.exec(day.date) ?? []
  const label = month ? `${Number(date)} ${MONTH_NAMES[Number(month) - 1].slice(0, 3)}` : day.date
  return `${label} (${day.missingHours >= 24 ? 'all day' : `${day.missingHours} ${day.missingHours === 1 ? 'hour' : 'hours'}`})`
}

/** One line about the tariff's rates: "7.9p night, 37.2p day, 60.97p a day standing charge". */
export function ratesSummary(row) {
  const parts = []
  const p = value => `${Math.round(value * 10) / 10}p`
  if (row.cheapestImportPence != null) {
    parts.push(row.dearestImportPence != null && row.dearestImportPence !== row.cheapestImportPence ? `${p(row.cheapestImportPence)} to ${p(row.dearestImportPence)} a kWh` : `${p(row.cheapestImportPence)} a kWh`)
  }
  if (row.standingPencePerDay != null) parts.push(`${Math.round(row.standingPencePerDay * 100) / 100}p a day standing charge`)
  return parts.join(', ')
}

/**
 * The daily breakdown for one tariff: labels are the day of the month, each series in pounds, null where there is no figure (a day with no
 * data, or a figure not yet worked out), so the chart leaves a gap rather than a zero.
 */
export function dailyChartData(row, actual) {
  const days = row?.days ?? []
  const actualByDate = new Map((actual?.days ?? []).map(d => [d.date, d.repricedPence]))
  const toPounds = pence => (pence == null ? null : Math.round(pence) / 100)
  return {
    labels: days.map(d => String(Number(d.date.slice(8, 10)))),
    dates: days.map(d => d.date),
    actual: days.map(d => toPounds(actualByDate.get(d.date) ?? null)),
    repriced: days.map(d => toPounds(d.repricedPence)),
    planned: days.map(d => toPounds(d.plannedPence))
  }
}

/** True when the daily chart has anything to draw. */
export function hasDailyFigures(row) {
  return (row?.days ?? []).some(d => d.repricedPence != null || d.plannedPence != null)
}

/**
 * The import tariffs that can be compared, in the table's order. The ids are TariffCatalog's (C#, `TariffWhatIfRequestDto.KnownTariffIds`,
 * which the Functions app checks a request against and a backend test pins to the catalog): change them together. Octopus's product for
 * each is chosen by the app (variable before 12-month fixed, newest first), not here.
 */
export const TARIFF_CHOICES = [
  { id: 'iog', name: 'Intelligent Go' },
  { id: 'go', name: 'Go' },
  { id: 'flux', name: 'Flux' },
  { id: 'agile', name: 'Agile' },
  { id: 'cosy', name: 'Cosy' },
  { id: 'tracker', name: 'Tracker' },
  { id: 'flexible', name: 'Flexible' }
]

/** Every tariff, which is what is compared until the owner chooses otherwise. */
export const ALL_TARIFF_IDS = TARIFF_CHOICES.map(t => t.id)

/** "All 7 tariffs", "3 of 7 tariffs" or "No tariffs", for the picker's summary. */
export function tariffChoiceSummary(chosen) {
  const count = ALL_TARIFF_IDS.filter(id => (chosen ?? []).includes(id)).length
  if (count === 0) return 'No tariffs chosen'
  if (count === ALL_TARIFF_IDS.length) return `All ${count} tariffs`
  return `${count} of ${ALL_TARIFF_IDS.length} tariffs`
}

/**
 * What POST tariff-whatif takes. `tariffs` is left off when every tariff is chosen (that is what the app does without it, and what an
 * older app does whatever it is sent), and in the table's order otherwise; ids that are not tariffs are dropped. An empty choice also
 * leaves it off, because the app reads none as all: the page does not let that be asked (`useTariffWhatIf`'s `canRun`).
 */
export function requestBody({ month, region, exportChoice, tariffs }) {
  const body = { month, export: exportChoice === 'fixed' ? 'fixed' : 'outgoing' }
  if (region) body.region = region
  if (Array.isArray(tariffs)) {
    const chosen = ALL_TARIFF_IDS.filter(id => tariffs.includes(id))
    if (chosen.length > 0 && chosen.length < ALL_TARIFF_IDS.length) body.tariffs = chosen
  }
  return body
}

/**
 * Sends one request at a time and follows its answers. The answers are matched to the request by id; one that arrives before the
 * request's own HTTP response (SignalR can be quicker) is kept until the id is known. A busy app (`retry`) is asked again, a few times.
 * The first message may take a minute (reading the month, fetching rates); every later one has a minute of its own; none is the error
 * "the app did not answer". `state` is what the page reads: { status: 'idle'|'working'|'planning'|'ready'|'error', error, errorKind:
 * 'timeout'|'refused'|'unreachable'|null, result: normalised result | null }. `working` is before anything is known and `planning` is
 * with the repriced figures showing while the battery is still being planned; `result` is what the latest request has found so far (cleared when a new one starts).
 *
 * @param {{ send: (body) => Promise<string>, onChange?: (state) => void, firstTimeoutMs?: number, nextTimeoutMs?: number,
 *   retryMs?: number, maxRetries?: number, setTimer?: Function, clearTimer?: Function }} options
 */
export function createTariffRunner({
  send,
  onChange = () => {},
  firstTimeoutMs = FIRST_ANSWER_TIMEOUT_MS,
  nextTimeoutMs = NEXT_ANSWER_TIMEOUT_MS,
  retryMs = TARIFF_RETRY_MS,
  maxRetries = TARIFF_MAX_RETRIES,
  setTimer = (fn, ms) => setTimeout(fn, ms),
  clearTimer = id => clearTimeout(id)
}) {
  const state = { status: 'idle', error: null, errorKind: null, result: null }
  let pending = null // { body, requestId: string|null, early: object[], answered: boolean }
  let timeoutTimer = null
  let retryTimer = null
  let retries = 0

  const publish = () => onChange({ ...state })

  function clearTimers() {
    if (timeoutTimer != null) clearTimer(timeoutTimer)
    if (retryTimer != null) clearTimer(retryTimer)
    timeoutTimer = null
    retryTimer = null
  }

  function fail(kind, message) {
    clearTimers()
    pending = null
    state.status = 'error'
    state.errorKind = kind
    state.error = message
    publish()
  }

  function startTimeout(mine, ms) {
    if (timeoutTimer != null) clearTimer(timeoutTimer)
    timeoutTimer = setTimer(() => {
      if (pending === mine) fail('timeout', mine.answered ? 'The house app stopped answering part-way. Try again.' : 'The house app did not answer. Is it running?')
    }, ms)
  }

  async function dispatch(body) {
    retryTimer = null
    pending = { body, requestId: null, early: [], answered: false }
    const mine = pending
    state.status = 'working'
    state.error = null
    state.errorKind = null
    state.result = null
    publish()
    startTimeout(mine, firstTimeoutMs)
    try {
      const requestId = await send(body)
      if (pending !== mine) return
      mine.requestId = String(requestId)
      for (const early of mine.early.filter(r => r && String(r.requestId) === mine.requestId)) handleResult(early)
    } catch (error) {
      if (pending === mine) fail('unreachable', error?.userMessage || 'Could not reach the server')
    }
  }

  function handleResult(raw) {
    if (!pending || !raw || typeof raw !== 'object') return
    if (pending.requestId == null) {
      pending.early.push(raw)
      return
    }
    if (String(raw.requestId) !== pending.requestId) return

    const mine = pending
    const result = normaliseResult(raw)
    if (!result) return

    if (!result.ok) {
      // Busy or too soon is worth asking again shortly; anything else is the answer.
      if (result.retry && retries < maxRetries) {
        retries += 1
        const body = mine.body
        pending = null
        if (timeoutTimer != null) clearTimer(timeoutTimer)
        timeoutTimer = null
        state.status = 'working'
        publish()
        retryTimer = setTimer(() => dispatch(body), retryMs)
        return
      }
      retries = 0
      fail('refused', result.error ?? 'The app could not work that out')
      return
    }

    mine.answered = true
    retries = 0
    state.result = result
    state.error = null
    state.errorKind = null
    if (result.final) {
      clearTimers()
      pending = null
      state.status = 'ready'
    } else {
      state.status = 'planning'
      startTimeout(mine, nextTimeoutMs)
    }
    publish()
  }

  return {
    get state() {
      return { ...state }
    },

    /** Asks for a month. A request already out is dropped (its answers will be ignored). */
    run(body) {
      clearTimers()
      pending = null
      retries = 0
      return dispatch(body)
    },

    /** Gives a message from SignalR to the request it belongs to; anything else is ignored. */
    handleResult,

    /** Forgets the request and what it found. */
    reset() {
      clearTimers()
      pending = null
      retries = 0
      state.status = 'idle'
      state.error = null
      state.errorKind = null
      state.result = null
      publish()
    }
  }
}
