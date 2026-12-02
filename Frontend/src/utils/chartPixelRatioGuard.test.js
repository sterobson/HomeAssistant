import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { chartPixelRatioGuard, hasPixelRatioTransform } from './chartPixelRatioGuard.js'
import { recordContextEvent, recordRepair } from './chartDiagnostics.js'

// The diagnostic is the other half of the guard: what it is told is what proves a repair on the owner's phone.
vi.mock('./chartDiagnostics.js', () => ({ recordRepair: vi.fn(), recordContextEvent: vi.fn() }))

// A context that keeps a transform like a real one: setTransform changes it, a lost-and-restored context resets it.
function fakeContext() {
  const ctx = {
    transform: { a: 1, d: 1 },
    setTransform: vi.fn((a, b, c, d) => { ctx.transform = { a, d } }),
    getTransform: () => ({ ...ctx.transform }),
    reset() { ctx.transform = { a: 1, d: 1 } }
  }
  return ctx
}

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

function fakeChart(ratio = 2) {
  const canvas = fakeTarget()
  const chart = { ctx: fakeContext(), canvas, currentDevicePixelRatio: ratio, render: vi.fn() }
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

  it('cancels contextlost so the browser will restore the context', () => {
    const chart = fakeChart(2)
    chartPixelRatioGuard.afterInit(chart)
    const event = { preventDefault: vi.fn() }

    chart.canvas.fire('contextlost', event)

    expect(event.preventDefault).toHaveBeenCalled()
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
})
