import { describe, expect, it } from 'vitest'
import {
  MAX_ENTRIES,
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
