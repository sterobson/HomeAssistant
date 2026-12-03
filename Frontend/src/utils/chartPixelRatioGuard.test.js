import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import * as guard from './chartPixelRatioGuard.js'
import { chartPixelRatioGuard, hasPixelRatioTransform } from './chartPixelRatioGuard.js'
import { recordContextEvent, recordGiveUp, recordRepair } from './chartDiagnostics.js'

// The diagnostic is the other half of the guard: what it is told is what proves a repair on the owner's phone.
vi.mock('./chartDiagnostics.js', () => ({ recordRepair: vi.fn(), recordContextEvent: vi.fn(), recordGiveUp: vi.fn() }))

// The guard's limits, read so these tests also run against the version before them (which had none).
const MAX_REPAIRS_IN_A_ROW = guard.MAX_REPAIRS_IN_A_ROW ?? 3
const RECOVERY_WAIT_MS = guard.RECOVERY_WAIT_MS ?? 3000
const RECREATE_COOLDOWN_MS = guard.RECREATE_COOLDOWN_MS ?? 60_000

// A context that keeps a transform like a real one: setTransform changes it, a lost-and-restored context resets it.
// `lose()` behaves as Chromium's 2D context does while lost (canvas_2d_recorder_context.cc): the state is reset, so
// getTransform reads identity, and setTransform returns early, so nothing changes it. `canSayLost: false` is a
// browser without isContextLost (before Chrome 99).
function fakeContext({ canSayLost = true } = {}) {
  const ctx = {
    lost: false,
    transform: { a: 1, d: 1 },
    setTransform: vi.fn((a, b, c, d) => {
      if (!ctx.lost) ctx.transform = { a, d }
    }),
    getTransform: () => ({ ...ctx.transform }),
    reset() { ctx.transform = { a: 1, d: 1 } },
    lose() {
      ctx.lost = true
      ctx.transform = { a: 1, d: 1 }
    },
    restore() {
      ctx.lost = false
      ctx.transform = { a: 1, d: 1 }
    }
  }
  if (canSayLost) ctx.isContextLost = () => ctx.lost
  return ctx
}

const recreateEvents = target => target.dispatchEvent.mock.calls.map(call => call[0]).filter(e => e.type === 'chart-recreate')

// A tiny event target: records what is added and removed so a test can see that nothing is left behind.
function fakeTarget() {
  const listeners = new Map()
  return {
    listeners,
    addEventListener: vi.fn((type, fn) => {
      if (!listeners.has(type)) listeners.set(type, new Set())
      listeners.get(type).add(fn)
    }),
    removeEventListener: vi.fn((type, fn) => listeners.get(type)?.delete(fn)),
    fire(type, event = {}) {
      for (const fn of [...(listeners.get(type) ?? [])]) fn(event)
    },
    count() {
      let total = 0
      for (const set of listeners.values()) total += set.size
      return total
    }
  }
}

// A canvas in a chart box. `handled` is whether the component listening for chart-recreate cancels it (as
// useChartRecreation does); `box` lets two charts share one box, as a chart and the one that replaces it do.
function fakeChart(ratio = 2, { box = {}, handled = true, canSayLost = true } = {}) {
  const canvas = fakeTarget()
  canvas.parentNode = box
  canvas.dispatchEvent = vi.fn(event => {
    if (handled && event.cancelable) event.preventDefault()
    return !event.defaultPrevented
  })
  const chart = { ctx: fakeContext({ canSayLost }), canvas, currentDevicePixelRatio: ratio, render: vi.fn() }
  chart.ctx.setTransform(ratio, 0, 0, ratio, 0, 0)
  chart.ctx.setTransform.mockClear()
  return chart
}

let doc
let win

beforeEach(() => {
  doc = { ...fakeTarget(), visibilityState: 'visible' }
  win = fakeTarget()
  vi.stubGlobal('document', doc)
  vi.stubGlobal('window', win)
})

afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
  vi.clearAllMocks()
})

describe('the diagnostic', () => {
  it('is told about a repair, with the scale found and what made the guard look', () => {
    const chart = fakeChart(2.625)
    chart.ctx.reset()

    chartPixelRatioGuard.beforeDraw(chart)

    expect(recordRepair).toHaveBeenCalledTimes(1)
    expect(recordRepair).toHaveBeenCalledWith(chart, 'beforeDraw', { a: 1, d: 1 })
  })

  it('hears nothing when the transform was fine', () => {
    const chart = fakeChart(2.625)

    chartPixelRatioGuard.beforeDraw(chart)

    expect(recordRepair).not.toHaveBeenCalled()
  })

  it('names the event that noticed it', () => {
    const chart = fakeChart(2)
    chartPixelRatioGuard.afterInit(chart)

    chart.ctx.reset()
    chart.canvas.fire('contextrestored')
    chart.ctx.reset()
    doc.fire('visibilitychange')
    chart.ctx.reset()
    win.fire('pageshow')

    expect(recordRepair.mock.calls.map(call => call[1])).toEqual(['contextrestored', 'visible', 'pageshow'])
  })

  it('records a lost and a restored context even when nothing needed repair', () => {
    const chart = fakeChart(2)
    chartPixelRatioGuard.afterInit(chart)

    chart.canvas.fire('contextlost', { preventDefault: vi.fn() })
    chart.canvas.fire('contextrestored')

    expect(recordContextEvent.mock.calls.map(call => call[0])).toEqual(['contextlost', 'contextrestored'])
    expect(recordRepair).not.toHaveBeenCalled()
  })
})

describe('beforeDraw', () => {
  it('puts the scale back when the transform is identity', () => {
    const chart = fakeChart(2)
    chart.ctx.reset()

    chartPixelRatioGuard.beforeDraw(chart)

    expect(chart.ctx.setTransform).toHaveBeenCalledWith(2, 0, 0, 2, 0, 0)
    expect(chart.ctx.getTransform().a).toBe(2)
    expect(chart.ctx.getTransform().d).toBe(2)
  })

  it('leaves a correct transform alone', () => {
    const chart = fakeChart(2)

    chartPixelRatioGuard.beforeDraw(chart)

    expect(chart.ctx.setTransform).not.toHaveBeenCalled()
  })

  it('tolerates a ratio that is only slightly off', () => {
    const chart = fakeChart(2.625)
    chart.ctx.transform = { a: 2.6254, d: 2.6246 }

    chartPixelRatioGuard.beforeDraw(chart)

    expect(chart.ctx.setTransform).not.toHaveBeenCalled()
  })

  it('fixes one axis that is wrong', () => {
    const chart = fakeChart(2)
    chart.ctx.transform = { a: 2, d: 1 }

    chartPixelRatioGuard.beforeDraw(chart)

    expect(chart.ctx.getTransform()).toEqual({ a: 2, d: 2 })
  })

  it('does nothing for a context that cannot report its transform', () => {
    const chart = fakeChart(2)
    delete chart.ctx.getTransform

    expect(() => chartPixelRatioGuard.beforeDraw(chart)).not.toThrow()
    expect(chart.ctx.setTransform).not.toHaveBeenCalled()
    expect(hasPixelRatioTransform(chart.ctx, 2)).toBe(true)
  })
})

describe('redrawing a canvas that came back', () => {
  it('re-applies the scale and renders when the context is restored', () => {
    const chart = fakeChart(2)
    chartPixelRatioGuard.afterInit(chart)
    chart.ctx.reset()

    chart.canvas.fire('contextrestored')

    expect(chart.ctx.getTransform().a).toBe(2)
    expect(chart.render).toHaveBeenCalledTimes(1)
  })

  // The cause of the blank chart on 2026-12-03: for a 2D canvas a cancelled contextlost is never restored
  // (Chromium's DispatchContextLostEvent: defaultPrevented() sets context_restorable_ = false).
  it('never cancels contextlost, so the browser restores a 2D context', () => {
    const chart = fakeChart(2)
    chartPixelRatioGuard.afterInit(chart)
    const event = { preventDefault: vi.fn() }

    chart.canvas.fire('contextlost', event)

    expect(event.preventDefault).not.toHaveBeenCalled()
  })

  it('renders when the page becomes visible, but not when it is hidden', () => {
    const chart = fakeChart(2)
    chartPixelRatioGuard.afterInit(chart)
    chart.ctx.reset()

    doc.visibilityState = 'hidden'
    doc.fire('visibilitychange')
    expect(chart.render).not.toHaveBeenCalled()

    doc.visibilityState = 'visible'
    doc.fire('visibilitychange')
    expect(chart.render).toHaveBeenCalledTimes(1)
    expect(chart.ctx.getTransform().a).toBe(2)
  })

  it('renders on pageshow', () => {
    const chart = fakeChart(2)
    chartPixelRatioGuard.afterInit(chart)
    chart.ctx.reset()

    win.fire('pageshow')

    expect(chart.render).toHaveBeenCalledTimes(1)
    expect(chart.ctx.getTransform().a).toBe(2)
  })
})

describe('afterDestroy', () => {
  it('removes every listener it added', () => {
    const chart = fakeChart(2)
    chartPixelRatioGuard.afterInit(chart)
    expect(chart.canvas.count() + doc.count() + win.count()).toBe(4)

    // Chart.js clears chart.canvas before afterDestroy runs.
    const canvas = chart.canvas
    chart.canvas = null
    chart.ctx = null
    chartPixelRatioGuard.afterDestroy(chart)

    expect(canvas.count()).toBe(0)
    expect(doc.count()).toBe(0)
    expect(win.count()).toBe(0)
  })

  it('keeps charts apart: destroying one leaves the other listening', () => {
    const first = fakeChart(2)
    const second = fakeChart(2)
    chartPixelRatioGuard.afterInit(first)
    chartPixelRatioGuard.afterInit(second)

    chartPixelRatioGuard.afterDestroy(first)
    win.fire('pageshow')

    expect(first.render).not.toHaveBeenCalled()
    expect(second.render).toHaveBeenCalledTimes(1)
  })

  it('is harmless for a chart that was never initialised', () => {
    expect(() => chartPixelRatioGuard.afterDestroy(fakeChart(2))).not.toThrow()
  })

  it('cancels a pending recovery, so a destroyed chart is never asked to recreate', () => {
    vi.useFakeTimers()
    const chart = fakeChart(2)
    chartPixelRatioGuard.afterInit(chart)
    chart.ctx.lose()
    chart.canvas.fire('contextlost', { preventDefault: vi.fn() })

    chartPixelRatioGuard.afterDestroy(chart)
    vi.advanceTimersByTime(RECOVERY_WAIT_MS * 2)

    expect(recreateEvents(chart.canvas)).toHaveLength(0)
  })
})

// The owner's log of 2026-12-03: both charts "repaired (noticed by beforeDraw)" every 15 ms, draw scale 1 of 2.6,
// for as long as anything drew, while the screen showed Chrome's broken-canvas icon.
describe('a canvas whose context is lost', () => {
  it('is not repaired on every draw: the owner\'s flood of repairs', () => {
    const chart = fakeChart(2.6)
    chartPixelRatioGuard.afterInit(chart)
    chart.ctx.lose()

    for (let i = 0; i < 50; i++) chartPixelRatioGuard.beforeDraw(chart)

    expect(recordRepair.mock.calls.length).toBeLessThanOrEqual(1)
    expect(chart.ctx.setTransform.mock.calls.length).toBeLessThanOrEqual(1)
  })

  it('skips drawing while lost, and says once that it noticed', () => {
    const chart = fakeChart(2.6)
    chartPixelRatioGuard.afterInit(chart)
    chart.ctx.lose()

    const results = [chartPixelRatioGuard.beforeDraw(chart), chartPixelRatioGuard.beforeDraw(chart)]

    expect(results).toEqual([false, false])
    expect(recordContextEvent).toHaveBeenCalledTimes(1)
    expect(recordContextEvent).toHaveBeenCalledWith('contextlost', chart, { reason: 'beforeDraw' })
  })

  it('is redrawn, not recreated, when the browser restores the context in time', () => {
    vi.useFakeTimers()
    const chart = fakeChart(2)
    chartPixelRatioGuard.afterInit(chart)
    chart.ctx.lose()
    chart.canvas.fire('contextlost', { preventDefault: vi.fn() })
    chartPixelRatioGuard.beforeDraw(chart)

    vi.advanceTimersByTime(1000)
    chart.ctx.restore()
    chart.canvas.fire('contextrestored')
    vi.advanceTimersByTime(RECOVERY_WAIT_MS * 2)

    expect(chart.render).toHaveBeenCalledTimes(1)
    expect(chart.ctx.getTransform().a).toBe(2)
    expect(recreateEvents(chart.canvas)).toHaveLength(0)
    expect(chartPixelRatioGuard.beforeDraw(chart)).not.toBe(false)
  })

  it('is recreated once on a new canvas when the browser has not restored it after the wait', () => {
    vi.useFakeTimers()
    const chart = fakeChart(2)
    chartPixelRatioGuard.afterInit(chart)
    chart.ctx.lose()
    chart.canvas.fire('contextlost', { preventDefault: vi.fn() })

    vi.advanceTimersByTime(RECOVERY_WAIT_MS - 1)
    expect(recreateEvents(chart.canvas)).toHaveLength(0)
    vi.advanceTimersByTime(1)
    vi.advanceTimersByTime(1) // the guard asks for a new chart a task later

    const events = recreateEvents(chart.canvas)
    expect(events).toHaveLength(1)
    expect(events[0].bubbles).toBe(true)
    expect(recordGiveUp).toHaveBeenCalledWith(chart, 'context still lost', expect.objectContaining({ recreate: 'asked' }))

    // Drawing and becoming visible again while it waits for the new chart ask for nothing more.
    for (let i = 0; i < 20; i++) chartPixelRatioGuard.beforeDraw(chart)
    doc.fire('visibilitychange')
    vi.advanceTimersByTime(RECOVERY_WAIT_MS * 5)
    expect(recreateEvents(chart.canvas)).toHaveLength(1)
    expect(chart.render).not.toHaveBeenCalled()
  })

  it('found lost by a draw, with no event, is still recreated after the wait', () => {
    vi.useFakeTimers()
    const chart = fakeChart(2)
    chartPixelRatioGuard.afterInit(chart)
    chart.ctx.lose()

    chartPixelRatioGuard.beforeDraw(chart)
    vi.advanceTimersByTime(RECOVERY_WAIT_MS)
    vi.advanceTimersByTime(1) // the guard asks for a new chart a task later

    expect(recreateEvents(chart.canvas)).toHaveLength(1)
  })
})

describe('giving up on repairs that do not hold', () => {
  it('stops after a repair that reads back wrong, in a browser that cannot say the context is lost', () => {
    vi.useFakeTimers()
    const chart = fakeChart(2.6, { canSayLost: false })
    chartPixelRatioGuard.afterInit(chart)
    chart.ctx.lose()

    for (let i = 0; i < 50; i++) chartPixelRatioGuard.beforeDraw(chart)
    vi.advanceTimersByTime(1) // the guard asks for a new chart a task later

    expect(recordRepair).toHaveBeenCalledTimes(1)
    expect(recordGiveUp).toHaveBeenCalledTimes(1)
    expect(recordGiveUp).toHaveBeenCalledWith(chart, 'repair did not hold', expect.objectContaining({ recreate: 'asked' }))
    expect(recreateEvents(chart.canvas)).toHaveLength(1)
  })

  it(`stops logging after ${MAX_REPAIRS_IN_A_ROW} draws in a row that each needed one, but keeps the chart the right size`, () => {
    vi.useFakeTimers()
    const chart = fakeChart(2)
    chartPixelRatioGuard.afterInit(chart)

    // Something takes the scale away before every draw; each repair holds for that draw only.
    for (let i = 0; i < 50; i++) {
      chart.ctx.reset()
      chartPixelRatioGuard.beforeDraw(chart)
      expect(chart.ctx.getTransform().a).toBe(2)
    }
    vi.advanceTimersByTime(1) // the guard asks for a new chart a task later

    expect(recordRepair).toHaveBeenCalledTimes(1)
    expect(recordGiveUp).toHaveBeenCalledTimes(1)
    expect(recordGiveUp).toHaveBeenCalledWith(chart, 'repaired on every draw', { repairs: MAX_REPAIRS_IN_A_ROW, recreate: 'asked' })
    expect(recreateEvents(chart.canvas)).toHaveLength(1)
  })

  it('does not give up on the original small-chart case: one repair, then good draws', () => {
    vi.useFakeTimers()
    const chart = fakeChart(2.6)
    chartPixelRatioGuard.afterInit(chart)

    for (let incident = 0; incident < 5; incident++) {
      chart.ctx.reset()
      for (let i = 0; i < 10; i++) chartPixelRatioGuard.beforeDraw(chart)
    }
    vi.advanceTimersByTime(1) // the guard asks for a new chart a task later

    expect(recordRepair).toHaveBeenCalledTimes(5)
    expect(recordGiveUp).not.toHaveBeenCalled()
    expect(recreateEvents(chart.canvas)).toHaveLength(0)
  })

  it('recreates a chart box at most once a minute, so a canvas that keeps failing cannot loop', () => {
    vi.useFakeTimers()
    const box = {}
    const first = fakeChart(2, { box, canSayLost: false })
    chartPixelRatioGuard.afterInit(first)
    first.ctx.lose()
    chartPixelRatioGuard.beforeDraw(first)
    vi.advanceTimersByTime(1) // the guard asks for a new chart a task later
    chartPixelRatioGuard.afterDestroy(first)

    // The chart that replaced it fails straight away too.
    const second = fakeChart(2, { box, canSayLost: false })
    chartPixelRatioGuard.afterInit(second)
    second.ctx.lose()
    chartPixelRatioGuard.beforeDraw(second)
    vi.advanceTimersByTime(1) // the guard asks for a new chart a task later

    expect(recreateEvents(first.canvas)).toHaveLength(1)
    expect(recreateEvents(second.canvas)).toHaveLength(0)
    expect(recordGiveUp.mock.calls[1][2]).toMatchObject({ recreate: 'cooldown' })

    // A minute later a third may try again.
    chartPixelRatioGuard.afterDestroy(second)
    vi.advanceTimersByTime(RECREATE_COOLDOWN_MS)
    const third = fakeChart(2, { box, canSayLost: false })
    chartPixelRatioGuard.afterInit(third)
    third.ctx.lose()
    chartPixelRatioGuard.beforeDraw(third)
    vi.advanceTimersByTime(1) // the guard asks for a new chart a task later
    expect(recreateEvents(third.canvas)).toHaveLength(1)
  })

  it('asks again when the minute is up for a replacement that died too, so it is never left blank', () => {
    vi.useFakeTimers()
    const box = {}
    const first = fakeChart(2, { box })
    chartPixelRatioGuard.afterInit(first)
    first.ctx.lose()
    first.canvas.fire('contextlost', { preventDefault: vi.fn() })
    vi.advanceTimersByTime(RECOVERY_WAIT_MS + 1)
    expect(recreateEvents(first.canvas)).toHaveLength(1)
    chartPixelRatioGuard.afterDestroy(first)

    // Its replacement loses its context a few seconds later and Chrome never restores it.
    const second = fakeChart(2, { box })
    chartPixelRatioGuard.afterInit(second)
    vi.advanceTimersByTime(5000)
    second.ctx.lose()
    second.canvas.fire('contextlost', { preventDefault: vi.fn() })
    vi.advanceTimersByTime(RECOVERY_WAIT_MS + 1)
    expect(recreateEvents(second.canvas)).toHaveLength(0) // refused: the box was recreated under a minute ago
    expect(recordGiveUp.mock.calls.at(-1)[2]).toMatchObject({ recreate: 'cooldown' })

    vi.advanceTimersByTime(RECREATE_COOLDOWN_MS)

    expect(recreateEvents(second.canvas)).toHaveLength(1)
    expect(recordGiveUp.mock.calls.at(-1)).toEqual([second, 'still dead after the wait', expect.objectContaining({ recreate: 'asked' })])
  })

  it('does not ask again for a refused chart that is drawing again', () => {
    vi.useFakeTimers()
    const box = {}
    const first = fakeChart(2, { box })
    chartPixelRatioGuard.afterInit(first)
    for (let i = 0; i < MAX_REPAIRS_IN_A_ROW; i++) {
      first.ctx.reset()
      chartPixelRatioGuard.beforeDraw(first)
    }
    vi.advanceTimersByTime(1)
    chartPixelRatioGuard.afterDestroy(first)

    const second = fakeChart(2, { box })
    chartPixelRatioGuard.afterInit(second)
    for (let i = 0; i < MAX_REPAIRS_IN_A_ROW; i++) {
      second.ctx.reset()
      chartPixelRatioGuard.beforeDraw(second)
    }
    vi.advanceTimersByTime(1)
    expect(recordGiveUp.mock.calls.at(-1)[2]).toMatchObject({ recreate: 'cooldown' })

    vi.advanceTimersByTime(RECREATE_COOLDOWN_MS * 3)

    expect(recreateEvents(second.canvas)).toHaveLength(0)
  })

  it('says so when no component handles the request for a new chart', () => {
    vi.useFakeTimers()
    const chart = fakeChart(2, { handled: false, canSayLost: false })
    chartPixelRatioGuard.afterInit(chart)
    chart.ctx.lose()

    chartPixelRatioGuard.beforeDraw(chart)
    vi.advanceTimersByTime(1) // the guard asks for a new chart a task later

    expect(recordGiveUp.mock.calls[0][2]).toMatchObject({ recreate: 'unhandled' })
  })
})
