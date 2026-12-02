import { describe, expect, it } from 'vitest'
import {
  ALL_TARIFF_IDS,
  TARIFF_CHOICES,
  createTariffRunner,
  dailyChartData,
  dataQualityText,
  formatPounds,
  hasDailyFigures,
  missingDayText,
  monthLabel,
  monthOptions,
  normaliseResult,
  percentDifference,
  ratesSummary,
  repricingCheck,
  requestBody,
  savingText,
  tariffChoiceSummary,
  tariffTable
} from './tariffWhatIf.js'

const cost = (total, extra = {}) => ({ totalPence: total, importPence: total, exportPence: 0, standingPence: 0, ...extra })

function result(overrides = {}) {
  return {
    requestId: 'r1',
    ok: true,
    final: true,
    month: '2026-11',
    region: 'F',
    currentId: 'iog',
    data: { daysInMonth: 30, daysComplete: 30, expectedHours: 720, coveredHours: 720, missingHours: 0, missingDays: [] },
    actual: { standingFrom: 'Intelligent Go', cost: cost(5434), days: [{ date: '2026-11-01', repricedPence: 150 }, { date: '2026-11-02', repricedPence: 160 }] },
    tariffs: [
      { id: 'iog', name: 'Intelligent Go', current: true, available: true, repriced: cost(5703), planned: cost(5399), days: [] },
      { id: 'go', name: 'Go', available: true, repriced: cost(11893), planned: cost(7082), days: [] },
      { id: 'agile', name: 'Agile', available: false, reason: 'Not offered in region F', days: [] },
      { id: 'cosy', name: 'Cosy', available: true, repriced: cost(5000), planned: null, days: [] }
    ],
    ...overrides
  }
}

describe('months', () => {
  it('lists the twelve months before the current one, newest first, across a year end', () => {
    const options = monthOptions(new Date(2027, 0, 15), 12)
    expect(options[0]).toEqual({ value: '2026-12', label: 'December 2026' })
    expect(options[11].value).toBe('2026-01')
    expect(options).toHaveLength(12)
  })

  it('never offers the month that is still running', () => {
    expect(monthOptions(new Date(2026, 11, 2), 3).map(o => o.value)).toEqual(['2026-11', '2026-10', '2026-09'])
  })

  it('writes a month in words', () => {
    expect(monthLabel('2026-03')).toBe('March 2026')
    expect(monthLabel('nonsense')).toBe('nonsense')
  })
})

describe('figures in words', () => {
  it('formats pounds, credits and the absence of a figure', () => {
    expect(formatPounds(3605)).toBe('£36.05')
    expect(formatPounds(-210)).toBe('-£2.10')
    expect(formatPounds(0)).toBe('£0.00')
    expect(formatPounds(null)).toBe('-')
    expect(formatPounds(undefined)).toBe('-')
    expect(formatPounds(NaN)).toBe('-')
  })

  it('says whether a saving saves or costs more', () => {
    expect(savingText(420)).toBe('saves £4.20')
    expect(savingText(-1280)).toBe('£12.80 more')
    expect(savingText(0.2)).toBe('about the same')
    expect(savingText(null)).toBe('')
  })

  it('gives a percentage difference from a baseline', () => {
    expect(percentDifference(105, 100)).toBe('+5%')
    expect(percentDifference(97, 100)).toBe('-3%')
    expect(percentDifference(5, 0)).toBeNull()
    expect(percentDifference(null, 100)).toBeNull()
  })

  it('summarises rates and the standing charge', () => {
    expect(ratesSummary({ cheapestImportPence: 7.9, dearestImportPence: 37.2179, standingPencePerDay: 60.97 })).toBe('7.9p to 37.2p a kWh, 60.97p a day standing charge')
    expect(ratesSummary({ cheapestImportPence: 20, dearestImportPence: 20, standingPencePerDay: null })).toBe('20p a kWh')
  })
})

describe('data quality', () => {
  it('says all hours are stored when none are missing', () => {
    expect(dataQualityText(result().data)).toBe('All 720 hours of the month are stored')
  })

  it('counts what is missing and says it is left out', () => {
    const data = { expectedHours: 720, coveredHours: 692, missingHours: 28, missingDays: [{ date: '2026-11-05', missingHours: 3 }, { date: '2026-11-09', missingHours: 24 }] }
    expect(dataQualityText(data)).toBe('692 of 720 hours are stored: 28 missing on 2 days, left out of every figure')
    expect(dataQualityText({ ...data, missingDays: [data.missingDays[0]], missingHours: 3, coveredHours: 717 })).toContain('3 missing on 1 day,')
    expect(missingDayText(data.missingDays[0])).toBe('5 Nov (3 hours)')
    expect(missingDayText(data.missingDays[1])).toBe('9 Nov (all day)')
    expect(missingDayText({ date: '2026-11-12', missingHours: 1 })).toBe('12 Nov (1 hour)')
  })
})

describe('the table', () => {
  it('measures each saving against the house own tariff in the same column', () => {
    const { rows, baselineRepriced, baselinePlanned, baselineName } = tariffTable(normaliseResult(result()))

    expect(baselineRepriced).toBe(5703)
    expect(baselinePlanned).toBe(5399)
    expect(baselineName).toBe('Intelligent Go')
    const go = rows.find(r => r.id === 'go')
    expect(go.repricedSaving).toBe(5703 - 11893)
    expect(go.plannedSaving).toBe(5399 - 7082)
    expect(rows.find(r => r.id === 'iog').repricedSaving).toBeNull() // the baseline has no saving against itself
  })

  it('leaves a saving out where a figure is not there yet, rather than comparing with nothing', () => {
    const cosy = tariffTable(normaliseResult(result())).rows.find(r => r.id === 'cosy')

    expect(cosy.repricedSaving).toBe(5703 - 5000)
    expect(cosy.plannedPence).toBeNull()
    expect(cosy.plannedSaving).toBeNull()
  })

  it('has no figures at all for a tariff that is unavailable, and keeps its reason', () => {
    const agile = tariffTable(normaliseResult(result())).rows.find(r => r.id === 'agile')

    expect(agile.available).toBe(false)
    expect(agile.reason).toBe('Not offered in region F')
    expect(agile.repricedPence).toBeNull()
    expect(agile.repricedSaving).toBeNull()
  })

  it('measures repriced figures against what was paid when the house own tariff has no row', () => {
    const raw = result({ currentId: null, tariffs: result().tariffs.map(t => ({ ...t, current: false })) })

    const table = tariffTable(normaliseResult(raw))

    expect(table.baselineRepriced).toBe(5434)
    expect(table.baselineName).toBe('what was paid')
    expect(table.baselinePlanned).toBeNull()
    expect(table.rows.find(r => r.id === 'go').plannedSaving).toBeNull()
  })

  it('takes the car cost from the planned figure, and from the repriced one until that is in', () => {
    const raw = result()
    raw.tariffs[1].planned.carPence = 2218
    raw.tariffs[1].repriced.carPence = 4471
    raw.tariffs[3].repriced.carPence = 999

    const rows = tariffTable(normaliseResult(raw)).rows

    expect(rows[1]).toMatchObject({ carPence: 2218, carFrom: 'planned' })
    expect(rows[3]).toMatchObject({ carPence: 999, carFrom: 'repriced' })
  })

  it('is empty before anything has been answered', () => {
    expect(tariffTable(null).rows).toEqual([])
  })
})

describe('the repricing check', () => {
  it('compares the own tariff row with the bill, and gives the independent export figures beside it', () => {
    const raw = result()
    raw.tariffs[0].repriced.exportPence = 1885
    raw.actual.cost.exportPence = 2039

    const check = repricingCheck(normaliseResult(raw))

    expect(check.gapPence).toBe(5703 - 5434)
    expect(check.percent).toBe('+5%')
    expect(check.name).toBe('Intelligent Go')
    expect(check.exportRepricedPence).toBe(1885)
    expect(check.exportActualPence).toBe(2039)
  })

  it('is not given when the bill has no standing charge to compare with, or the own tariff has no row', () => {
    expect(repricingCheck(normaliseResult(result({ actual: { standingFrom: null, cost: cost(3605), days: [] } })))).toBeNull()
    expect(repricingCheck(normaliseResult(result({ currentId: null, tariffs: result().tariffs.map(t => ({ ...t, current: false })) })))).toBeNull()
  })
})

describe('the daily chart', () => {
  const row = {
    days: [
      { date: '2026-11-01', repricedPence: 250, plannedPence: 180.4 },
      { date: '2026-11-02', repricedPence: null, plannedPence: null },
      { date: '2026-11-03', repricedPence: 100, plannedPence: null }
    ]
  }

  it('uses pounds, the day of the month, and null where there is no figure', () => {
    const data = dailyChartData(row, { days: [{ date: '2026-11-01', repricedPence: 150 }, { date: '2026-11-03', repricedPence: 90 }] })

    expect(data.labels).toEqual(['1', '2', '3'])
    expect(data.repriced).toEqual([2.5, null, 1])
    expect(data.planned).toEqual([1.8, null, null])
    expect(data.actual).toEqual([1.5, null, 0.9])
  })

  it('has something to draw only when some day has a figure', () => {
    expect(hasDailyFigures(row)).toBe(true)
    expect(hasDailyFigures({ days: [{ date: '2026-11-02', repricedPence: null, plannedPence: null }] })).toBe(false)
    expect(hasDailyFigures({ days: [] })).toBe(false)
  })
})

describe('normaliseResult', () => {
  it('turns anything that is not a result into null, and missing parts into empty ones', () => {
    expect(normaliseResult(null)).toBeNull()
    expect(normaliseResult('x')).toBeNull()
    const empty = normaliseResult({ requestId: 'a' })
    expect(empty).toMatchObject({ ok: false, final: false, tariffs: [], notes: [], data: null, actual: null })
  })

  it('keeps a missing figure null, never zero', () => {
    const t = normaliseResult({ requestId: 'a', ok: true, tariffs: [{ id: 'go', available: true, repriced: { totalPence: 100 } }] }).tariffs[0]

    expect(t.planned).toBeNull()
    expect(t.cheapestImportPence).toBeNull()
    expect(t.repriced.totalPence).toBe(100)
  })
})

describe('the request', () => {
  it('sends the region only when one was chosen, and an export that is one of the two', () => {
    expect(requestBody({ month: '2026-11', region: '', exportChoice: 'outgoing' })).toEqual({ month: '2026-11', export: 'outgoing' })
    expect(requestBody({ month: '2026-11', region: 'F', exportChoice: 'fixed' })).toEqual({ month: '2026-11', export: 'fixed', region: 'F' })
    expect(requestBody({ month: '2026-11', exportChoice: 'agile' }).export).toBe('outgoing')
  })

  it('names the tariffs only when some are left out, in the table\'s order, and never an id that is not one', () => {
    const base = { month: '2026-11', region: '', exportChoice: 'outgoing' }
    expect(requestBody({ ...base, tariffs: ['agile', 'go'] }).tariffs).toEqual(['go', 'agile'])
    expect(requestBody({ ...base, tariffs: ['go', 'economy7'] }).tariffs).toEqual(['go'])
    // Every tariff chosen is what the app does without the field, and an empty choice would read as "all" there, so neither names any.
    expect(requestBody({ ...base, tariffs: [...ALL_TARIFF_IDS] })).not.toHaveProperty('tariffs')
    expect(requestBody({ ...base, tariffs: [] })).not.toHaveProperty('tariffs')
    expect(requestBody(base)).not.toHaveProperty('tariffs')
  })

  it('offers the seven tariffs the app knows, each once, and says how many are chosen', () => {
    expect(ALL_TARIFF_IDS).toEqual(['iog', 'go', 'flux', 'agile', 'cosy', 'tracker', 'flexible'])
    expect(new Set(TARIFF_CHOICES.map(t => t.name)).size).toBe(7)
    expect(tariffChoiceSummary([...ALL_TARIFF_IDS])).toBe('All 7 tariffs')
    expect(tariffChoiceSummary(['go', 'agile', 'cosy'])).toBe('3 of 7 tariffs')
    expect(tariffChoiceSummary(['go'])).toBe('1 of 7 tariffs')
    expect(tariffChoiceSummary([])).toBe('No tariffs chosen')
    expect(tariffChoiceSummary(['economy7'])).toBe('No tariffs chosen')
  })
})

describe('the runner', () => {
  function setup(overrides = {}) {
    const states = []
    const timers = []
    const sent = []
    const runner = createTariffRunner({
      send: async body => {
        sent.push(body)
        return overrides.requestId ?? 'r1'
      },
      onChange: s => states.push(s),
      firstTimeoutMs: 1000,
      nextTimeoutMs: 500,
      retryMs: 50,
      maxRetries: 2,
      setTimer: (fn, ms) => {
        timers.push({ fn, ms, live: true })
        return timers.length - 1
      },
      clearTimer: id => {
        if (timers[id]) timers[id].live = false
      }
    })
    return { runner, states, timers, sent }
  }

  const flush = () => new Promise(resolve => setTimeout(resolve, 0))
  const live = timers => timers.filter(t => t.live)

  it('works, shows the repriced figures while planning, and is ready on the final message', async () => {
    const { runner, states, sent } = setup()

    await runner.run({ month: '2026-11', export: 'outgoing' })
    expect(sent).toEqual([{ month: '2026-11', export: 'outgoing' }])
    expect(runner.state.status).toBe('working')

    runner.handleResult({ requestId: 'r1', ok: true, final: false, tariffs: [{ id: 'go', available: true, repriced: { totalPence: 100 } }] })
    expect(runner.state.status).toBe('planning')
    expect(runner.state.result.tariffs[0].planned).toBeNull()

    runner.handleResult({ requestId: 'r1', ok: true, final: true, tariffs: [{ id: 'go', available: true, repriced: { totalPence: 100 }, planned: { totalPence: 70 } }] })
    expect(runner.state.status).toBe('ready')
    expect(runner.state.result.tariffs[0].planned.totalPence).toBe(70)
    expect(states.map(s => s.status)).toEqual(['working', 'planning', 'ready'])
  })

  it('keeps an answer that comes before the request own response', async () => {
    const { runner } = setup()
    const asking = runner.run({ month: '2026-11' })

    runner.handleResult({ requestId: 'r1', ok: true, final: true, tariffs: [] })
    await asking

    expect(runner.state.status).toBe('ready')
  })

  it('ignores another request answers', async () => {
    const { runner } = setup()
    await runner.run({ month: '2026-11' })

    runner.handleResult({ requestId: 'other', ok: true, final: true, tariffs: [] })

    expect(runner.state.status).toBe('working')
  })

  it('asks again when the app is busy, a few times, then shows the error', async () => {
    const { runner, timers, sent } = setup()
    await runner.run({ month: '2026-11' })

    runner.handleResult({ requestId: 'r1', ok: false, retry: true, final: true, error: 'Another tariff what-if is still being worked out' })
    expect(runner.state.status).toBe('working')
    live(timers).find(t => t.ms === 50).fn()
    await flush()
    expect(sent).toHaveLength(2)

    runner.handleResult({ requestId: 'r1', ok: false, retry: true, final: true, error: 'busy' })
    live(timers).find(t => t.ms === 50).fn()
    await flush()
    runner.handleResult({ requestId: 'r1', ok: false, retry: true, final: true, error: 'still busy' })

    expect(runner.state.status).toBe('error')
    expect(runner.state.error).toBe('still busy')
    expect(sent).toHaveLength(3)
  })

  it('shows the reason an answer gives when the app cannot price the month', async () => {
    const { runner } = setup()
    await runner.run({ month: '2026-11' })

    runner.handleResult({ requestId: 'r1', ok: false, final: true, error: 'There is no stored energy history for that month' })

    expect(runner.state).toMatchObject({ status: 'error', errorKind: 'refused', error: 'There is no stored energy history for that month' })
  })

  it('says the app did not answer when it says nothing, and that it stopped when it goes quiet part-way', async () => {
    const first = setup()
    await first.runner.run({ month: '2026-11' })
    live(first.timers).find(t => t.ms === 1000).fn()
    expect(first.runner.state).toMatchObject({ status: 'error', errorKind: 'timeout' })
    expect(first.runner.state.error).toContain('did not answer')

    const part = setup()
    await part.runner.run({ month: '2026-11' })
    part.runner.handleResult({ requestId: 'r1', ok: true, final: false, tariffs: [] })
    live(part.timers).find(t => t.ms === 500).fn()
    expect(part.runner.state.status).toBe('error')
    expect(part.runner.state.error).toContain('stopped answering')
    expect(part.runner.state.result).not.toBeNull() // what had arrived stays on show
  })

  it('reports a request that could not be sent, with the reason when there is one', async () => {
    const states = []
    const runner = createTariffRunner({ send: async () => { throw Object.assign(new Error('x'), { userMessage: 'The server does not have the tariff what-if yet' }) }, onChange: s => states.push(s) })

    await runner.run({ month: '2026-11' })

    expect(runner.state).toMatchObject({ status: 'error', errorKind: 'unreachable', error: 'The server does not have the tariff what-if yet' })
  })

  it('drops a request that is still out when a new one is made, and ignores its late answers', async () => {
    let id = 0
    const states = []
    const runner = createTariffRunner({ send: async () => `r${++id}`, onChange: s => states.push(s) })

    await runner.run({ month: '2026-10' })
    await runner.run({ month: '2026-11' })
    runner.handleResult({ requestId: 'r1', ok: true, final: true, tariffs: [] })
    expect(runner.state.status).toBe('working')

    runner.handleResult({ requestId: 'r2', ok: true, final: true, month: '2026-11', tariffs: [] })
    expect(runner.state.result.month).toBe('2026-11')
  })
})
