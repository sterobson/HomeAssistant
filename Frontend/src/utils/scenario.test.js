import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  DEFAULT_SCENARIO,
  SCENARIO_PRESETS,
  SCENARIO_RETRY_MS,
  SCENARIO_TIMEOUT_MS,
  clampScenario,
  createScenarioRunner,
  isDefaultScenario,
  scenarioLabel,
  scenarioParts,
  scenarioRequestBody,
  signedPercent
} from './scenario.js'
import { dailyProjectionTotals, normaliseProjection, projectionToShow } from './projection.js'

const point = (at, extra = {}) => ({
  at, socPercent: 50, solarKwh: 1, loadKwh: 0.5, importKwh: 0, exportKwh: 0, clippedKwh: 0, costPence: 1, action: 'selfUse', reason: '', vpp: false, ...extra
})

const okResult = (requestId, extra = {}) => ({
  requestId, ok: true, error: null, retry: false, generatedAt: '2026-12-02T12:00:00Z',
  projection: [point('2026-12-02T12:00:00Z'), point('2026-12-02T13:00:00Z')], ...extra
})

describe('the scenario values', () => {
  it('starts as the real forecast', () => {
    expect(isDefaultScenario(DEFAULT_SCENARIO)).toBe(true)
    expect(isDefaultScenario(null)).toBe(true)
    expect(isDefaultScenario({ loadPercent: 20, solarPercent: 100, exportAllowed: true })).toBe(false)
    expect(isDefaultScenario({ loadPercent: 0, solarPercent: 100, exportAllowed: false })).toBe(false)
  })

  it('keeps every value inside its range and on its step', () => {
    expect(clampScenario({ loadPercent: -80, solarPercent: 200, exportAllowed: true })).toEqual({ loadPercent: -50, solarPercent: 150, exportAllowed: true })
    expect(clampScenario({ loadPercent: 22, solarPercent: -3, exportAllowed: false })).toEqual({ loadPercent: 20, solarPercent: 0, exportAllowed: false })
    expect(clampScenario({ loadPercent: 'x', solarPercent: undefined })).toEqual(DEFAULT_SCENARIO)
  })

  it('sends factors, 1 being the forecast as it is', () => {
    expect(scenarioRequestBody(DEFAULT_SCENARIO)).toEqual({ loadFactor: 1, solarFactor: 1, exportAllowed: true })
    expect(scenarioRequestBody({ loadPercent: 20, solarPercent: 40, exportAllowed: false })).toEqual({ loadFactor: 1.2, solarFactor: 0.4, exportAllowed: false })
    expect(scenarioRequestBody({ loadPercent: -50, solarPercent: 0, exportAllowed: true })).toEqual({ loadFactor: 0.5, solarFactor: 0, exportAllowed: true })
    expect(scenarioRequestBody({ loadPercent: 100, solarPercent: 150, exportAllowed: true })).toEqual({ loadFactor: 2, solarFactor: 1.5, exportAllowed: true })
  })

  it('describes only what differs, in sentence case', () => {
    expect(scenarioParts(DEFAULT_SCENARIO)).toEqual([])
    expect(scenarioLabel(DEFAULT_SCENARIO)).toBe('What-if')
    expect(scenarioLabel({ loadPercent: 20, solarPercent: 100, exportAllowed: true })).toBe('What-if: use +20%')
    expect(scenarioLabel({ loadPercent: -10, solarPercent: 40, exportAllowed: false })).toBe('What-if: use -10%, solar 40%, no export')
    expect(signedPercent(0)).toBe('0%')
  })

  it('has presets that each change one thing', () => {
    const results = Object.fromEntries(SCENARIO_PRESETS.map(p => [p.key, p.apply(DEFAULT_SCENARIO)]))
    expect(results['use-up']).toEqual({ loadPercent: 20, solarPercent: 100, exportAllowed: true })
    expect(results.cloudy).toEqual({ loadPercent: 0, solarPercent: 40, exportAllowed: true })
    expect(results['no-export']).toEqual({ loadPercent: 0, solarPercent: 100, exportAllowed: false })
  })
})

describe('the scenario runner', () => {
  let sent
  let changes
  let nextId
  let runner

  const makeRunner = (options = {}) => {
    sent = []
    changes = []
    nextId = 1
    runner = createScenarioRunner({
      send: async body => {
        sent.push(body)
        return `req-${nextId++}`
      },
      onChange: s => changes.push(s),
      ...options
    })
    return runner
  }

  const flush = () => vi.advanceTimersByTimeAsync(0)

  beforeEach(() => {
    vi.useFakeTimers()
  })
  afterEach(() => {
    vi.useRealTimers()
  })

  it('asks the app, shows calculating, and then the scenario with its projection', async () => {
    makeRunner()
    runner.run({ loadPercent: 20, solarPercent: 100, exportAllowed: true })
    await flush()

    expect(sent).toEqual([{ loadFactor: 1.2, solarFactor: 1, exportAllowed: true }])
    expect(runner.state.status).toBe('calculating')

    runner.handleResult(okResult('req-1'))
    const state = runner.state
    expect(state.status).toBe('ready')
    expect(state.result.scenario).toEqual({ loadPercent: 20, solarPercent: 100, exportAllowed: true })
    expect(state.result.projection.slots).toHaveLength(2)
  })

  it('gives the page a projection that the existing helpers read as they do the live one', async () => {
    makeRunner()
    runner.run({ loadPercent: 0, solarPercent: 40, exportAllowed: true })
    await flush()
    runner.handleResult(okResult('req-1'))

    const projection = runner.state.result.projection
    expect(projection).toEqual(normaliseProjection(okResult('req-1')))
    const now = new Date('2026-12-02T12:10:00Z')
    expect(projectionToShow(projection, now).slots).toHaveLength(2)
    expect(dailyProjectionTotals(projection, now)[0].solarKwh).toBe(2)
  })

  it('ignores an answer to another request, and one when nothing is out', async () => {
    makeRunner()
    runner.handleResult(okResult('req-1'))
    expect(runner.state.status).toBe('idle')

    runner.run({ loadPercent: 20, solarPercent: 100, exportAllowed: true })
    await flush()
    runner.handleResult(okResult('somebody-elses'))
    expect(runner.state.status).toBe('calculating')
    runner.handleResult(okResult('req-1'))
    expect(runner.state.status).toBe('ready')
  })

  it('keeps an answer that beats the request’s own reply until its id is known', async () => {
    let release
    makeRunner({
      send: body => new Promise(resolve => {
        sent.push(body)
        release = () => resolve('req-early')
      })
    })
    runner.run({ loadPercent: 20, solarPercent: 100, exportAllowed: true })
    await flush()
    runner.handleResult(okResult('req-early'))
    expect(runner.state.status).toBe('calculating')

    release()
    await flush()
    expect(runner.state.status).toBe('ready')
  })

  it('sends one request at a time, and the newest wish wins', async () => {
    makeRunner()
    runner.run({ loadPercent: 10, solarPercent: 100, exportAllowed: true })
    await flush()
    runner.run({ loadPercent: 20, solarPercent: 100, exportAllowed: true })
    runner.run({ loadPercent: 30, solarPercent: 100, exportAllowed: true })
    await flush()
    expect(sent).toHaveLength(1)

    runner.handleResult(okResult('req-1'))
    await flush()
    expect(sent).toHaveLength(2)
    expect(sent[1].loadFactor).toBe(1.3)
    // The first answer is shown meanwhile, not the real forecast.
    expect(runner.state.status).toBe('calculating')
    expect(runner.state.result.scenario.loadPercent).toBe(10)

    runner.handleResult(okResult('req-2'))
    expect(runner.state.result.scenario.loadPercent).toBe(30)
    expect(runner.state.status).toBe('ready')
  })

  it('says the app did not answer after the timeout, and ignores a late answer', async () => {
    makeRunner()
    runner.run({ loadPercent: 20, solarPercent: 100, exportAllowed: true })
    await flush()
    await vi.advanceTimersByTimeAsync(SCENARIO_TIMEOUT_MS + 1)

    expect(runner.state.status).toBe('error')
    expect(runner.state.errorKind).toBe('timeout')
    expect(runner.state.error).toMatch(/did not answer/)

    runner.handleResult(okResult('req-1'))
    expect(runner.state.status).toBe('error')
    expect(runner.state.result).toBeNull()
  })

  it('shows an error when the request cannot be sent', async () => {
    makeRunner({ send: async () => { throw new Error('offline') } })
    runner.run({ loadPercent: 20, solarPercent: 100, exportAllowed: true })
    await flush()

    expect(runner.state.status).toBe('error')
    expect(runner.state.errorKind).toBe('unreachable')
  })

  it('asks again with the newest wish when the app says it is busy', async () => {
    makeRunner()
    runner.run({ loadPercent: 20, solarPercent: 100, exportAllowed: true })
    await flush()
    runner.handleResult({ requestId: 'req-1', ok: false, retry: true, error: 'Another what-if is still being worked out', projection: [] })
    expect(runner.state.status).toBe('calculating')
    expect(sent).toHaveLength(1)

    runner.run({ loadPercent: 25, solarPercent: 100, exportAllowed: true })
    expect(sent).toHaveLength(1)
    await vi.advanceTimersByTimeAsync(SCENARIO_RETRY_MS + 1)
    expect(sent).toHaveLength(2)
    expect(sent[1].loadFactor).toBe(1.25)

    runner.handleResult(okResult('req-2'))
    expect(runner.state.status).toBe('ready')
  })

  it('gives up on a busy app after a few tries and shows its reason', async () => {
    makeRunner({ maxRetries: 2 })
    runner.run({ loadPercent: 20, solarPercent: 100, exportAllowed: true })
    await flush()
    for (let i = 1; i <= 3; i++) {
      runner.handleResult({ requestId: `req-${i}`, ok: false, retry: true, error: 'Too soon after the last what-if', projection: [] })
      await vi.advanceTimersByTimeAsync(SCENARIO_RETRY_MS + 1)
    }
    expect(runner.state.status).toBe('error')
    expect(runner.state.error).toBe('Too soon after the last what-if')
    expect(sent).toHaveLength(3)
  })

  it('shows the app’s reason when it cannot plan, without retrying', async () => {
    makeRunner()
    runner.run({ loadPercent: 20, solarPercent: 100, exportAllowed: true })
    await flush()
    runner.handleResult({ requestId: 'req-1', ok: false, retry: false, error: 'The battery controller has not made its forecast recently', projection: [] })

    expect(runner.state.status).toBe('error')
    expect(runner.state.errorKind).toBe('refused')
    expect(runner.state.error).toBe('The battery controller has not made its forecast recently')
    await vi.advanceTimersByTimeAsync(SCENARIO_RETRY_MS * 3)
    expect(sent).toHaveLength(1)
  })

  it('goes back to the real forecast on reset, asking nothing, and ignores the answer still on its way', async () => {
    makeRunner()
    runner.run({ loadPercent: 20, solarPercent: 100, exportAllowed: true })
    await flush()
    runner.reset()
    runner.handleResult(okResult('req-1'))

    expect(runner.state).toEqual({ status: 'idle', error: null, errorKind: null, result: null })
    await vi.advanceTimersByTimeAsync(SCENARIO_TIMEOUT_MS * 2)
    expect(runner.state.status).toBe('idle')
  })

  it('treats the forecast’s own values as a reset, without asking the app', async () => {
    makeRunner()
    runner.run({ loadPercent: 20, solarPercent: 100, exportAllowed: true })
    await flush()
    runner.handleResult(okResult('req-1'))
    runner.run(DEFAULT_SCENARIO)

    expect(runner.state.status).toBe('idle')
    expect(runner.state.result).toBeNull()
    expect(sent).toHaveLength(1)
  })

  it('treats a prediction-less success as an error rather than showing nothing', async () => {
    makeRunner()
    runner.run({ loadPercent: 20, solarPercent: 100, exportAllowed: true })
    await flush()
    runner.handleResult(okResult('req-1', { projection: [] }))

    expect(runner.state.status).toBe('error')
  })
})
