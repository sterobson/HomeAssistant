import { describe, expect, it } from 'vitest'
import {
  MAX_ENTRIES,
  addEntry,
  appendEntry,
  chartLabel,
  formatEntries,
  makeEntry,
  parseEntries,
  readEnvironment
} from './chartDiagnostics.js'

function fakeChart() {
  const container = { className: 'battery-chart-container extra', clientWidth: 359, clientHeight: 652 }
  return {
    width: 359,
    height: 648,
    config: { type: 'line' },
    canvas: { parentNode: container, getBoundingClientRect: () => ({ width: 359.04, height: 648 }) }
  }
}

const env = {
  innerWidth: 375,
  innerHeight: 812,
  visualViewportHeight: 812,
  devicePixelRatio: 2,
  visibility: 'visible',
  standalone: true
}

describe('readEnvironment', () => {
  it('reads the window the way a phone reports it', () => {
    const win = {
      innerWidth: 375,
      innerHeight: 700,
      visualViewport: { height: 699.6 },
      devicePixelRatio: 2.625,
      matchMedia: query => ({ matches: query === '(display-mode: standalone)' })
    }
    expect(readEnvironment(win, { visibilityState: 'hidden' })).toEqual({
      innerWidth: 375,
      innerHeight: 700,
      visualViewportHeight: 699.6,
      devicePixelRatio: 2.6,
      visibility: 'hidden',
      standalone: true
    })
  })

  it('leaves out what the browser does not have', () => {
    const win = { innerWidth: 1, innerHeight: 2, devicePixelRatio: 1 }
    const result = readEnvironment(win, { visibilityState: 'visible' })
    expect(result.visualViewportHeight).toBeNull()
    expect(result.standalone).toBeNull()
  })
})

describe('makeEntry', () => {
  it('records the canvas, the chart, the container and the window', () => {
    const entry = makeEntry('created', fakeChart(), env, 1234.6, 1000)
    expect(entry).toMatchObject({
      loadedAt: 1000,
      t: 1235,
      event: 'created',
      chart: 'battery-chart-container',
      canvas: { w: 359, h: 648 },
      chartSize: { w: 359, h: 648 },
      container: { w: 359, h: 652 },
      innerHeight: 812,
      standalone: true
    })
  })

  it('records the scale the context draws with beside the ratio the chart believes it set', () => {
    const chart = { ...fakeChart(), currentDevicePixelRatio: 2.625, ctx: { getTransform: () => ({ a: 1, d: 1 }) } }
    const entry = makeEntry('created', chart, env, 10, 1000)
    expect(entry).toMatchObject({ ctxScale: 1, chartRatio: 2.6 })
  })

  it('leaves the scale unknown for a context that cannot say', () => {
    expect(makeEntry('created', fakeChart(), env, 10, 1000).ctxScale).toBeNull()
  })

  it('lets a repair give the scale it found and why it looked', () => {
    const chart = { ...fakeChart(), currentDevicePixelRatio: 2.625, ctx: { getTransform: () => ({ a: 2.625, d: 2.625 }) } }
    const entry = makeEntry('repaired', chart, env, 10, 1000, { reason: 'visible', ctxScale: 1 })
    expect(entry).toMatchObject({ event: 'repaired', reason: 'visible', ctxScale: 1, chartRatio: 2.6 })
  })

  it('names a chart by its type when its container has no class', () => {
    const chart = fakeChart()
    chart.canvas.parentNode.className = ''
    expect(chartLabel(chart)).toBe('line')
  })
})

describe('appendEntry', () => {
  it('keeps the newest entries and does not change the list it was given', () => {
    const original = Array.from({ length: MAX_ENTRIES }, (_, i) => ({ t: i }))
    const next = appendEntry(original, { t: 999 })
    expect(next).toHaveLength(MAX_ENTRIES)
    expect(next[0]).toEqual({ t: 1 })
    expect(next[next.length - 1]).toEqual({ t: 999 })
    expect(original[0]).toEqual({ t: 0 })
    expect(original).toHaveLength(MAX_ENTRIES)
  })
})

describe('addEntry', () => {
  const repair = (t, extra = {}) => ({ loadedAt: 1000, t, event: 'repaired', chart: 'outlook-chart', reason: 'beforeDraw', ...extra })

  // The owner's log of 2026-12-03: 40 "repaired" lines in two seconds, and everything before them gone.
  it('counts a run of repairs on one line, so it cannot push the lines before it out', () => {
    let entries = [{ loadedAt: 1000, t: 5, event: 'contextlost', chart: 'outlook-chart' }]
    for (let i = 0; i < 500; i++) entries = addEntry(entries, repair(1115840 + i * 15))

    expect(entries).toHaveLength(2)
    expect(entries[0].event).toBe('contextlost')
    expect(entries[1]).toMatchObject({ event: 'repaired', t: 1115840, count: 500, lastT: 1115840 + 499 * 15 })
  })

  it('keeps repairs apart when the chart, the reason or the page load differ', () => {
    let entries = []
    entries = addEntry(entries, repair(1))
    entries = addEntry(entries, repair(2, { chart: 'chart-canvas-area' }))
    entries = addEntry(entries, repair(3, { chart: 'chart-canvas-area', reason: 'visible' }))
    entries = addEntry(entries, repair(4, { chart: 'chart-canvas-area', reason: 'visible', loadedAt: 2000 }))
    expect(entries).toHaveLength(4)
  })

  it('never counts anything but repairs', () => {
    let entries = []
    entries = addEntry(entries, { loadedAt: 1000, t: 1, event: 'resize', chart: 'a' })
    entries = addEntry(entries, { loadedAt: 1000, t: 2, event: 'resize', chart: 'a' })
    expect(entries).toHaveLength(2)
  })
})

describe('parseEntries', () => {
  it('reads what was saved and shrugs off anything else', () => {
    expect(parseEntries(JSON.stringify([{ t: 1 }, null, 'x']))).toEqual([{ t: 1 }])
    expect(parseEntries('not json')).toEqual([])
    expect(parseEntries('{"a":1}')).toEqual([])
    expect(parseEntries(null)).toEqual([])
  })
})

describe('formatEntries', () => {
  it('shows a repair with the scale it found and what noticed it', () => {
    const chart = { ...fakeChart(), currentDevicePixelRatio: 2.625 }
    const entry = makeEntry('repaired', chart, env, 61000, Date.UTC(2026, 11, 2, 8), { reason: 'pageshow', ctxScale: 1 })
    expect(formatEntries([entry])).toContain('61.00s repaired (noticed by pageshow) battery-chart-container')
    expect(formatEntries([entry])).toContain('draw scale 1 of 2.6')
  })

  it('shows how many repairs a line stands for, and until when', () => {
    const chart = { ...fakeChart(), currentDevicePixelRatio: 2.6 }
    const entry = { ...makeEntry('repaired', chart, env, 1115840, 0, { reason: 'beforeDraw', ctxScale: 1 }), count: 130, lastT: 1117800 }
    expect(formatEntries([entry])).toContain('1115.84s repaired (noticed by beforeDraw) x130 until 1117.80s battery-chart-container')
  })

  it('shows a give-up with why, how many repairs and what came of asking for a new chart', () => {
    const entry = makeEntry('gave up', fakeChart(), env, 2000, 0, { reason: 'repaired on every draw', repairs: 3, recreate: 'asked' })
    const text = formatEntries([entry])
    expect(text).toContain('2.00s gave up (repaired on every draw) battery-chart-container | after 3 repairs in a row | new chart: asked |')
    const lost = makeEntry('gave up', fakeChart(), env, 3000, 0, { reason: 'context still lost', repairs: 0, recreate: 'asked' })
    expect(formatEntries([lost])).toContain('3.00s gave up (context still lost) battery-chart-container | new chart: asked |')
  })

  it('marks a lost context, and says nothing when it is not or the browser cannot say', () => {
    const lost = { ...fakeChart(), ctx: { getTransform: () => ({ a: 1, d: 1 }), isContextLost: () => true } }
    const fine = { ...fakeChart(), ctx: { getTransform: () => ({ a: 2, d: 2 }), isContextLost: () => false } }
    expect(makeEntry('repaired', lost, env, 1, 0).ctxLost).toBe(true)
    expect(makeEntry('repaired', fine, env, 1, 0).ctxLost).toBe(false)
    expect(makeEntry('created', fakeChart(), env, 1, 0).ctxLost).toBeNull()
    expect(formatEntries([makeEntry('repaired', lost, env, 1, 0)])).toContain('| context lost |')
    expect(formatEntries([makeEntry('repaired', fine, env, 1, 0)])).not.toContain('context lost')
  })

  it('says so when there is nothing', () => {
    expect(formatEntries([])).toBe('Nothing recorded yet.')
  })

  it('groups lines by page load, in order', () => {
    const first = makeEntry('created', fakeChart(), env, 900, Date.UTC(2026, 11, 2, 8))
    const second = makeEntry('resize', fakeChart(), env, 1500, Date.UTC(2026, 11, 2, 8))
    const later = makeEntry('created', fakeChart(), { ...env, standalone: false }, 400, Date.UTC(2026, 11, 2, 9))
    const text = formatEntries([first, second, later])

    expect(text.match(/Page load at/g)).toHaveLength(2)
    expect(text).toContain('Page load at 2026-12-02T08:00:00.000Z')
    expect(text).toContain('0.90s created battery-chart-container | canvas 359x648 (chart 359x648) | container 359x652')
    expect(text).toContain('1.50s resize')
    expect(text).toContain('draw scale ? of ?')
    expect(text).toContain('standalone no')
    expect(text.indexOf('08:00:00')).toBeLessThan(text.indexOf('09:00:00'))
  })
})
