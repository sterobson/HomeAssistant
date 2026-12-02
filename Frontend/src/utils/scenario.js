// The battery page's "What if?" panel (owner, 2026-12-02): the 7-day prediction re-planned with the week's use and solar
// scaled, or with export switched off. The planner is C# in the NetDaemon app and cannot run in the browser, so the page
// asks for it: POST battery-scenario (the Functions app relays it over SignalR to the app), and the app's answer comes
// back over SignalR as `battery-scenario-result`, in the shape of battery-plan's `projection`, so normaliseProjection
// reads it unchanged. Nothing here changes real settings or the live prediction.
//
// This file is the pure part: the scenario's values, how they are described and sent, and the runner that sends one
// request at a time (the newest wish wins), matches the answer to it, retries when the app is busy and gives up when it
// does not answer.

import { normaliseProjection } from './projection.js'

/** Use, as a change from the forecast: -50% to +100% (the app takes 0.5 to 2 times). */
export const LOAD_RANGE = { min: -50, max: 100, step: 5 }

/** Solar, as a share of the forecast: 0 to 150%. */
export const SOLAR_RANGE = { min: 0, max: 150, step: 5 }

/** The forecast as it is: no change to use, all of the solar, export allowed. */
export const DEFAULT_SCENARIO = Object.freeze({ loadPercent: 0, solarPercent: 100, exportAllowed: true })

/** Quick starting points; each only says what it changes, the rest stays as it is. */
export const SCENARIO_PRESETS = [
  { key: 'use-up', label: 'Use +20%', apply: s => ({ ...s, loadPercent: 20 }) },
  { key: 'cloudy', label: 'Cloudy week', apply: s => ({ ...s, solarPercent: 40 }) },
  { key: 'no-export', label: 'No export', apply: s => ({ ...s, exportAllowed: false }) }
]

/** How long to wait for the app's answer before saying it did not answer. Planning a week takes about a second. */
export const SCENARIO_TIMEOUT_MS = 20000

/** How long to wait before asking again after the app said it was busy or that it was too soon. */
export const SCENARIO_RETRY_MS = 3500

/** How many times a busy answer is asked again before it is shown as the error it is. */
export const SCENARIO_MAX_RETRIES = 4

const clamp = (value, { min, max, step }) => {
  const n = Number(value)
  if (!Number.isFinite(n)) return null
  return Math.min(max, Math.max(min, Math.round(n / step) * step))
}

/** The scenario with every value inside its range (and on its step), falling back to the forecast's own for a bad one. */
export function clampScenario(scenario) {
  const s = scenario && typeof scenario === 'object' ? scenario : DEFAULT_SCENARIO
  return {
    loadPercent: clamp(s.loadPercent, LOAD_RANGE) ?? DEFAULT_SCENARIO.loadPercent,
    solarPercent: clamp(s.solarPercent, SOLAR_RANGE) ?? DEFAULT_SCENARIO.solarPercent,
    exportAllowed: s.exportAllowed !== false
  }
}

/** True when nothing differs from the real forecast. */
export function isDefaultScenario(scenario) {
  const s = clampScenario(scenario)
  return s.loadPercent === DEFAULT_SCENARIO.loadPercent && s.solarPercent === DEFAULT_SCENARIO.solarPercent && s.exportAllowed === DEFAULT_SCENARIO.exportAllowed
}

/** What POST battery-scenario takes: factors (1 = the forecast as it is). */
export function scenarioRequestBody(scenario) {
  const s = clampScenario(scenario)
  return {
    loadFactor: Math.round((1 + s.loadPercent / 100) * 1000) / 1000,
    solarFactor: Math.round((s.solarPercent / 100) * 1000) / 1000,
    exportAllowed: s.exportAllowed
  }
}

/** "+20%" / "-10%" / "0%": a signed change. */
export function signedPercent(value) {
  return value > 0 ? `+${value}%` : `${value}%`
}

/**
 * The scenario in words, for the banner: "use +20%, solar 40%, no export"; only what differs from the forecast.
 * @returns {string[]} the parts, empty when nothing differs
 */
export function scenarioParts(scenario) {
  const s = clampScenario(scenario)
  const parts = []
  if (s.loadPercent !== DEFAULT_SCENARIO.loadPercent) parts.push(`use ${signedPercent(s.loadPercent)}`)
  if (s.solarPercent !== DEFAULT_SCENARIO.solarPercent) parts.push(`solar ${s.solarPercent}%`)
  if (!s.exportAllowed) parts.push('no export')
  return parts
}

/** "What-if: use +20%, solar 40%, no export". */
export function scenarioLabel(scenario) {
  const parts = scenarioParts(scenario)
  return parts.length === 0 ? 'What-if' : `What-if: ${parts.join(', ')}`
}

/**
 * Sends one scenario at a time. The newest wish wins: a change made while a request is out is sent as soon as it
 * answers. The answer is matched to its request by id; one that arrives before the request's own response (SignalR can
 * be quicker than the HTTP reply) is kept until the id is known. A busy app (`retry`) is asked again, a few times; no
 * answer at all is the error "the app did not answer". Setting the forecast's own values clears everything without
 * asking the app.
 *
 * `state` is what the page reads: { status: 'idle'|'calculating'|'ready'|'error', error, errorKind: 'timeout'|'refused'|
 * 'unreachable'|null, result: { scenario, projection (normaliseProjection), generatedAt } | null }. `result` stays while a
 * newer one is being worked out, so the charts do not flicker back to the real forecast in between.
 *
 * @param {{ send: (body) => Promise<string>, onChange?: (state) => void, timeoutMs?: number, retryMs?: number,
 *   maxRetries?: number, setTimer?: Function, clearTimer?: Function }} options `send` posts the request and resolves to
 *   its requestId.
 */
export function createScenarioRunner({
  send,
  onChange = () => {},
  timeoutMs = SCENARIO_TIMEOUT_MS,
  retryMs = SCENARIO_RETRY_MS,
  maxRetries = SCENARIO_MAX_RETRIES,
  setTimer = (fn, ms) => setTimeout(fn, ms),
  clearTimer = id => clearTimeout(id)
}) {
  const state = { status: 'idle', error: null, errorKind: null, result: null }
  let wanted = null
  let pending = null // { scenario, requestId: string|null, early: object[] }
  let timeoutTimer = null
  let retryTimer = null
  let retries = 0
  let dirty = false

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
    dirty = false
    state.status = 'error'
    state.errorKind = kind
    state.error = message
    publish()
  }

  async function dispatch() {
    retryTimer = null
    const scenario = wanted
    pending = { scenario, requestId: null, early: [] }
    const mine = pending
    dirty = false
    state.status = 'calculating'
    state.error = null
    state.errorKind = null
    publish()
    if (timeoutTimer != null) clearTimer(timeoutTimer)
    timeoutTimer = setTimer(() => {
      if (pending === mine) fail('timeout', 'The house app did not answer. Is it running?')
    }, timeoutMs)
    try {
      const requestId = await send(scenarioRequestBody(scenario))
      if (pending !== mine) return
      mine.requestId = String(requestId)
      const early = mine.early.find(r => r && String(r.requestId) === mine.requestId)
      if (early) handleResult(early)
    } catch (error) {
      // `userMessage` is for a reason the page can give (the server has no what-if yet); anything else is just unreachable.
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

    const answered = pending
    if (raw.ok === true) {
      const projection = normaliseProjection(raw)
      if (!projection) {
        fail('refused', 'The app sent back no prediction')
        return
      }
      clearTimers()
      pending = null
      retries = 0
      state.result = { scenario: answered.scenario, projection, generatedAt: projection.generatedAt }
      state.status = 'ready'
      state.error = null
      state.errorKind = null
      publish()
      if (dirty) dispatch()
      return
    }

    // Not worked out. Busy or too soon is worth asking again shortly (with the newest wish); anything else is the answer.
    if (raw.retry === true && retries < maxRetries) {
      retries += 1
      pending = null
      if (timeoutTimer != null) clearTimer(timeoutTimer)
      timeoutTimer = null
      state.status = 'calculating'
      publish()
      retryTimer = setTimer(() => dispatch(), retryMs)
      return
    }
    retries = 0
    fail('refused', typeof raw.error === 'string' && raw.error ? raw.error : 'The app could not work that out')
  }

  return {
    get state() {
      return { ...state }
    },

    /** Asks for this scenario (or, if it is the forecast's own, goes back to the real forecast without asking). */
    run(scenario) {
      if (isDefaultScenario(scenario)) {
        this.reset()
        return
      }
      wanted = clampScenario(scenario)
      if (retryTimer != null) {
        // Waiting to ask again: the retry will send this newest wish.
        return
      }
      retries = 0
      if (pending) {
        // One request at a time: this goes as soon as the one out has answered.
        dirty = true
        return
      }
      dispatch()
    },

    /** Gives an answer from SignalR to the request it belongs to; anything else is ignored. */
    handleResult,

    /** Back to the real forecast: forgets the scenario and any request out, whose answer will then be ignored. */
    reset() {
      clearTimers()
      pending = null
      wanted = null
      dirty = false
      retries = 0
      state.status = 'idle'
      state.error = null
      state.errorKind = null
      state.result = null
      publish()
    }
  }
}
