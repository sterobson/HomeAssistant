import { describe, expect, it } from 'vitest'
import {
  boxesOverlap,
  buildCaptionRequests,
  layoutChartCaptions,
  lineCaptionCandidates,
  placeCaptions
} from './chartCaptionLayout.js'

const area = { left: 40, right: 1480, top: 20, bottom: 420 }
const measure = text => String(text).length * 5

// No two placed boxes touch, and every one is inside its area
function expectClean(placed, bounds = area) {
  const boxes = [...placed.values()]
  boxes.forEach((box, i) => {
    expect(box.left).toBeGreaterThanOrEqual(bounds.left)
    expect(box.right).toBeLessThanOrEqual(bounds.right)
    expect(box.top).toBeGreaterThanOrEqual(bounds.top)
    expect(box.bottom).toBeLessThanOrEqual(bounds.bottom)
    boxes.slice(i + 1).forEach(other => expect(boxesOverlap(box, other, 0)).toBe(false))
  })
}

// One Auto zone over the whole width, its target at one y and its aim at another
function autoZone({ targetY, ceilingY, startPx = 100, endPx = 500, extra = {} }) {
  return layoutChartCaptions({
    area, canvasArea: area, measure,
    autos: [{ key: 'a', startPx, endPx, targetY, ceilingY, targetTexts: ['target ≥ 20%'], aimText: 'aim ≤ 90%' }],
    ...extra
  })
}

describe('placeCaptions', () => {
  it('takes each request\'s first candidate when nothing is in the way', () => {
    const placed = placeCaptions([
      { id: 'a', candidates: [{ left: 50, top: 50, right: 90, bottom: 60, n: 1 }, { left: 50, top: 70, right: 90, bottom: 80, n: 2 }] },
      { id: 'b', candidates: [{ left: 200, top: 50, right: 240, bottom: 60, n: 3 }] }
    ], { area })
    expect(placed.get('a').n).toBe(1)
    expect(placed.get('b').n).toBe(3)
  })

  it('moves to the next candidate when the first touches a fixed obstacle, and drops a request with none left', () => {
    const requests = [
      { id: 'a', candidates: [{ left: 50, top: 50, right: 90, bottom: 60, n: 1 }, { left: 50, top: 70, right: 90, bottom: 80, n: 2 }] },
      { id: 'b', candidates: [{ left: 300, top: 50, right: 340, bottom: 60 }] }
    ]
    const placed = placeCaptions(requests, { area, obstacles: [{ left: 40, top: 45, right: 100, bottom: 65 }, { left: 290, top: 40, right: 350, bottom: 70 }] })
    expect(placed.get('a').n).toBe(2)
    expect(placed.has('b')).toBe(false)
  })

  it('drops a candidate that leaves the plot area, and a request whose every candidate does', () => {
    const placed = placeCaptions([
      { id: 'a', candidates: [{ left: 50, top: 10, right: 90, bottom: 20 }, { left: 50, top: 30, right: 90, bottom: 40, n: 2 }] },
      { id: 'b', candidates: [{ left: 50, top: 415, right: 90, bottom: 425 }] }
    ], { area })
    expect(placed.get('a').n).toBe(2)
    expect(placed.has('b')).toBe(false)
  })

  it('never gives up an earlier request for a later one', () => {
    const placed = placeCaptions([
      { id: 'first', candidates: [{ left: 50, top: 50, right: 90, bottom: 60 }] },
      { id: 'second', candidates: [{ left: 60, top: 50, right: 100, bottom: 60 }] }
    ], { area })
    expect(placed.has('first')).toBe(true)
    expect(placed.has('second')).toBe(false)
  })

  it('gives the first request its second choice when that is the only way to place the second', () => {
    const placed = placeCaptions([
      { id: 'a', candidates: [{ left: 50, top: 50, right: 90, bottom: 60, n: 1 }, { left: 50, top: 100, right: 90, bottom: 110, n: 2 }] },
      { id: 'b', candidates: [{ left: 60, top: 50, right: 100, bottom: 60, n: 1 }] }
    ], { area })
    expect(placed.get('a').n).toBe(2)
    expect(placed.get('b').n).toBe(1)
  })

  it('keeps Auto captions off the dashed lines, but not other requests', () => {
    const lines = [{ left: 0, right: 1000, top: 49, bottom: 51 }]
    const candidates = [{ left: 50, top: 45, right: 90, bottom: 55 }]
    const placed = placeCaptions([{ id: 'caption', avoidLines: true, candidates }, { id: 'pill', candidates }], { area, lines })
    expect(placed.has('caption')).toBe(false)
    expect(placed.has('pill')).toBe(true)
  })

  it('is the same every time', () => {
    const run = () => [...autoZone({ targetY: 200, ceilingY: 205 }).entries()]
    expect(run()).toEqual(run())
  })
})

describe('an Auto zone\'s target and aim captions', () => {
  it.each([0, 5, 12, 20])('places both with the lines %i px apart (aim above target), without touching', gap => {
    const placed = autoZone({ targetY: 200, ceilingY: 200 - gap })
    expect(placed.has('target:a')).toBe(true)
    expect(placed.has('aim:a')).toBe(true)
    expectClean(placed)
  })

  it.each([5, 12])('places both with the aim %i px below the target too', gap => {
    const placed = autoZone({ targetY: 200, ceilingY: 200 + gap })
    expect(placed.has('target:a')).toBe(true)
    expect(placed.has('aim:a')).toBe(true)
    expectClean(placed)
  })

  it('keeps the target above and the aim below at 0 px, as before', () => {
    const placed = autoZone({ targetY: 200, ceilingY: 200 })
    expect(placed.get('target:a')).toMatchObject({ side: 'above', x: 105, y: 198 })
    expect(placed.get('aim:a')).toMatchObject({ side: 'below', x: 105, y: 202 })
  })

  it('moves them apart at 5 px: the target below its line, the aim above its own', () => {
    const placed = autoZone({ targetY: 200, ceilingY: 195 })
    expect(placed.get('target:a').side).toBe('below')
    expect(placed.get('aim:a').side).toBe('above')
  })

  it('keeps the ordinary arrangement when the lines are far apart', () => {
    const placed = autoZone({ targetY: 300, ceilingY: 100 })
    expect(placed.get('target:a')).toMatchObject({ side: 'above', y: 298 })
    expect(placed.get('aim:a')).toMatchObject({ side: 'below', y: 102 })
  })

  it('puts the target caption below a line at the very top, and the aim above a line at the very bottom', () => {
    const top = autoZone({ targetY: 20, ceilingY: 20 })
    expect(top.get('target:a')).toMatchObject({ side: 'below', y: 22 })
    expectClean(top)
    const bottom = autoZone({ targetY: 300, ceilingY: 420 })
    expect(bottom.get('aim:a')).toMatchObject({ side: 'above', y: 418 })
    expectClean(bottom)
  })

  it('puts both captions of lines at the very bottom above them, the aim caption at the other end of the zone', () => {
    const both = autoZone({ targetY: 420, ceilingY: 420 })
    expect(both.get('target:a')).toMatchObject({ side: 'above', edge: 'left', y: 418 })
    expect(both.get('aim:a')).toMatchObject({ side: 'above', edge: 'right', y: 418 })
    expectClean(both)
  })

  it('clamps a line outside the plot as the drawing does', () => {
    const placed = autoZone({ targetY: -50, ceilingY: 900 })
    expect(placed.get('target:a')).toMatchObject({ side: 'below', y: 22 })
    expect(placed.get('aim:a')).toMatchObject({ side: 'above', y: 418 })
  })

  it('drops a caption that fits nowhere (the line it names stays)', () => {
    // Both lines at the very top, 3px apart: the target caption cannot go above (outside) or below (it would sit on the aim's line)
    // and the aim's cannot go above; only the aim's, under both lines, fits
    const placed = autoZone({ targetY: 20, ceilingY: 23 })
    expect(placed.has('target:a')).toBe(false)
    expect(placed.get('aim:a')).toMatchObject({ side: 'below', y: 25 })
    expectClean(placed)
  })

  it('leaves a narrow segment without captions, and a wide enough one with the short text', () => {
    const narrow = layoutChartCaptions({
      area, canvasArea: area, measure,
      autos: [{ key: 'n', startPx: 100, endPx: 130, targetY: 200, ceilingY: 100, targetTexts: ['target ≥ 20%'], aimText: 'aim ≤ 90%' }]
    })
    expect(narrow.size).toBe(0)
    const medium = layoutChartCaptions({
      area, canvasArea: area, measure,
      autos: [{ key: 'm', startPx: 100, endPx: 190, targetY: 200, targetTexts: ['Auto (default) target ≥ 20%', 'target ≥ 20%'] }]
    })
    expect(medium.get('target:m').text).toBe('target ≥ 20%')
  })

  it('writes the full text where there is room', () => {
    const placed = layoutChartCaptions({
      area, canvasArea: area, measure,
      autos: [{ key: 'w', startPx: 100, endPx: 600, targetY: 200, targetTexts: ['Auto (default) target ≥ 20%', 'target ≥ 20%'] }]
    })
    expect(placed.get('target:w').text).toBe('Auto (default) target ≥ 20%')
  })

  it('tries the shorter text when the long one has no place', () => {
    // The long one fits the segment but runs into a fixed obstacle on both sides of the line; the short one does not reach it
    const obstacle = { left: 170, top: 150, right: 600, bottom: 250 }
    const placed = layoutChartCaptions({
      area, canvasArea: area, measure, obstacles: [obstacle],
      autos: [{ key: 'w', startPx: 100, endPx: 600, targetY: 200, targetTexts: ['Auto (default) target ≥ 20%', 'target ≥ 20%'] }]
    })
    expect(placed.get('target:w').text).toBe('target ≥ 20%')
    expectClean(placed)
  })
})

describe('two adjacent Auto zones', () => {
  it('lays out each on its own side of the boundary', () => {
    const placed = layoutChartCaptions({
      area, canvasArea: area, measure,
      autos: [
        { key: 'a', startPx: 100, endPx: 300, targetY: 200, ceilingY: 205, targetTexts: ['target ≥ 20%'], aimText: 'aim ≤ 90%' },
        { key: 'b', startPx: 300, endPx: 500, targetY: 200, ceilingY: 205, targetTexts: ['target ≥ 20%'], aimText: 'aim ≤ 90%' }
      ]
    })
    expect(placed.size).toBe(4)
    expectClean(placed)
  })

  it('keeps a stand-in default under a drawn zone from having its caption struck through by the zone\'s line', () => {
    const placed = layoutChartCaptions({
      area, canvasArea: area, measure,
      autos: [
        { key: 'default', startPx: 100, endPx: 600, targetY: 200, targetTexts: ['Auto (default) target ≥ 20%', 'target ≥ 20%'] },
        { key: 'zone', startPx: 100, endPx: 600, targetY: 190, ceilingY: 150, targetTexts: ['target ≥ 25%'], aimText: 'aim ≤ 90%' }
      ]
    })
    expectClean(placed)
    // No caption box meets either target line
    for (const box of placed.values()) {
      for (const y of [190, 200, 150]) expect(box.top < y + 1 && box.bottom > y - 1).toBe(false)
    }
  })
})

describe('with pills in the plot', () => {
  const lineInput = (extra = {}) => ({
    area, canvasArea: area, measure,
    autos: [{ key: 'a', startPx: 100, endPx: 700, targetY: 70, ceilingY: 60, targetTexts: ['target ≥ 95%'], aimText: 'aim ≤ 97%' }],
    ...extra
  })

  it('places target 95 and aim 97 under a planned usage band\'s label without touching it', () => {
    const placed = layoutChartCaptions(lineInput({ usage: [{ key: 'oven', text: 'Oven 2 kWh', left: 100, right: 400 }] }))
    expect(placed.get('usage:oven').top).toBe(area.top + 44)
    expect(placed.has('target:a')).toBe(true)
    expect(placed.has('aim:a')).toBe(true)
    expectClean(placed)
  })

  it('lets two planned usage labels over the same hours take different rows, never overlapping', () => {
    const placed = layoutChartCaptions(lineInput({
      autos: [],
      usage: [
        { key: 'a', text: 'Oven 2 kWh', left: 300, right: 400 },
        { key: 'b', text: 'Kettle 1 kWh', left: 310, right: 410 },
        { key: 'c', text: 'Planned usage 3 kWh', left: 320, right: 420 }
      ]
    }))
    expect(placed.size).toBe(3)
    expect(new Set([...placed.values()].map(b => b.top)).size).toBe(3)
    expectClean(placed)
  })

  it('puts a battery action and a planned usage label on different rows when they meet', () => {
    const placed = layoutChartCaptions(lineInput({
      autos: [],
      actions: [{ key: 'hold', text: 'Hold until 16:00', left: 300, right: 500 }],
      usage: [{ key: 'oven', text: 'Oven 2 kWh', left: 300, right: 500 }]
    }))
    expect(placed.get('action:hold').top).toBe(area.top + 26)
    expect(placed.get('usage:oven').top).toBe(area.top + 44)
    expectClean(placed)
  })

  it('leaves a battery action too narrow for its name without a pill', () => {
    const placed = layoutChartCaptions(lineInput({ autos: [], actions: [{ key: 'x', text: 'Hold until 16:00', left: 300, right: 310 }] }))
    expect(placed.size).toBe(0)
  })

  it('keeps an Auto caption off a pill that sits where it would go, taking the other side or dropping', () => {
    // The pill (rows 64-78) is first in priority; above this line the caption would sit on it, so it goes below
    const placed = layoutChartCaptions({
      area, canvasArea: area, measure,
      usage: [{ key: 'oven', text: 'Oven 2 kWh', left: 100, right: 140 }],
      autos: [{ key: 'a', startPx: 100, endPx: 600, targetY: 80, targetTexts: ['target ≥ 95%'] }]
    })
    expect(placed.get('target:a').side).toBe('below')
    expectClean(placed)
  })

  it('moves a caption to the right end of its zone when pills crowd the left end', () => {
    // Pills in the first rows over the left of the zone; the target line sits under them, with the aim line just above it
    const placed = layoutChartCaptions({
      area, canvasArea: area, measure,
      actions: [{ key: 'hold', text: 'Hold', left: 100, right: 200 }],
      usage: [{ key: 'oven', text: 'Oven 4 kWh', left: 100, right: 200 }],
      autos: [{ key: 'a', startPx: 100, endPx: 700, targetY: area.top + 34, ceilingY: area.top + 24, targetTexts: ['target ≥ 95%'], aimText: 'aim ≤ 97%' }]
    })
    expect(placed.get('target:a')).toMatchObject({ edge: 'right' })
    expect(placed.has('aim:a')).toBe(true)
    expectClean(placed)
  })

  it('keeps a planned event marker\'s box clear', () => {
    const marker = { left: 90, top: 150, right: 300, bottom: 168 }
    const placed = layoutChartCaptions({
      area, canvasArea: area, measure, obstacles: [marker],
      autos: [{ key: 'a', startPx: 100, endPx: 700, targetY: 178, targetTexts: ['target ≥ 95%'] }]
    })
    expect(placed.get('target:a').side).toBe('below')
  })
})

describe('a manual zone\'s label pill', () => {
  const manual = (extra = {}) => ({ key: 'z', startPx: 200, endPx: 600, targetY: 300, isImport: false, label: 'Export to 80%', shortLabel: '80%', ...extra })

  it('stays where it has always been drawn, past the arrow', () => {
    const placed = layoutChartCaptions({ area, canvasArea: area, measure, manual: [manual()] })
    const pill = placed.get('zone:z')
    expect(pill.text).toBe('Export to 80%')
    expect(pill.baseline).toBe('bottom')
    expect(pill.y).toBe(300 - 23.5)
    expect(pill.x).toBe(400)
    expect(pill.bottom - pill.top).toBe(20)
  })

  it('goes below the line for an import zone', () => {
    const pill = layoutChartCaptions({ area, canvasArea: area, measure, manual: [manual({ isImport: true })] }).get('zone:z')
    expect(pill.baseline).toBe('top')
    expect(pill.y).toBe(300 + 23.5)
  })

  it('falls back to the short label in a narrow segment, and to nothing in a very narrow one', () => {
    const narrow = layoutChartCaptions({ area, canvasArea: area, measure, manual: [manual({ startPx: 200, endPx: 250 })] })
    expect(narrow.get('zone:z').text).toBe('80%')
    const tiny = layoutChartCaptions({ area, canvasArea: area, measure, manual: [manual({ startPx: 200, endPx: 215 })] })
    expect(tiny.has('zone:z')).toBe(false)
  })

  it('may rise above the plot for a high target, as it always has, but never leaves the canvas', () => {
    const canvasArea = { left: 0, right: 1500, top: 0, bottom: 480 }
    const high = layoutChartCaptions({ area, canvasArea, measure, manual: [manual({ targetY: 60 })] })
    expect(high.get('zone:z').top).toBeLessThan(area.top)
    const off = layoutChartCaptions({ area, canvasArea, measure, manual: [manual({ targetY: -20 })] })
    expect(off.has('zone:z')).toBe(false)
  })

  it('keeps an Auto caption off a manual zone\'s pill', () => {
    const placed = layoutChartCaptions({
      area, canvasArea: area, measure,
      manual: [manual({ targetY: 200 })],
      autos: [{ key: 'a', startPx: 150, endPx: 700, targetY: 160, targetTexts: ['target ≥ 20%'], ceilingY: 165, aimText: 'aim ≤ 90%' }]
    })
    expect(placed.has('zone:z')).toBe(true)
    expectClean(placed, { left: 0, right: 1500, top: 0, bottom: 480 })
  })

  it('two manual zones side by side keep their own pills', () => {
    const placed = layoutChartCaptions({
      area, canvasArea: area, measure,
      manual: [manual({ key: 'a', startPx: 100, endPx: 300 }), manual({ key: 'b', startPx: 300, endPx: 500, isImport: true })]
    })
    expect(placed.size).toBe(2)
    expectClean(placed)
  })
})

describe('lineCaptionCandidates', () => {
  it('offers each text above then below its line at the left edge, then at the right, widest first', () => {
    const out = lineCaptionCandidates({ startPx: 100, endPx: 600, y: 200, texts: [{ text: 'long text', width: 45 }, { text: 'short', width: 25 }] })
    expect(out.map(c => `${c.text}:${c.edge}:${c.side}`)).toEqual([
      'long text:left:above', 'long text:left:below', 'long text:right:above', 'long text:right:below',
      'short:left:above', 'short:left:below', 'short:right:above', 'short:right:below'
    ])
    expect(out[0].x).toBe(105)
    expect(out[2].x).toBe(600 - 5 - 45)
  })

  it('needs 12px to spare in the segment', () => {
    expect(lineCaptionCandidates({ startPx: 100, endPx: 157, y: 200, texts: [{ text: 'x', width: 45 }] })).toHaveLength(0)
    expect(lineCaptionCandidates({ startPx: 100, endPx: 158, y: 200, texts: [{ text: 'x', width: 45 }] })).toHaveLength(4)
  })
})

describe('no output box ever touches another', () => {
  // A small seeded generator, so a failure repeats
  function random(seed) {
    let s = seed
    return () => {
      s = (s * 1664525 + 1013904223) % 4294967296
      return s / 4294967296
    }
  }

  it('holds over many random charts', () => {
    const rand = random(12345)
    for (let run = 0; run < 300; run++) {
      const autos = []
      const count = 1 + Math.floor(rand() * 4)
      for (let i = 0; i < count; i++) {
        const startPx = 40 + rand() * 1200
        const targetY = 10 + rand() * 420
        autos.push({
          key: `a${i}`,
          startPx,
          endPx: startPx + 20 + rand() * 600,
          targetY,
          ceilingY: rand() < 0.7 ? targetY + (rand() - 0.5) * 40 : null,
          targetTexts: ['Auto (default) target ≥ 20%', 'target ≥ 20%'],
          aimText: 'aim ≤ 97%'
        })
      }
      const usage = Array.from({ length: Math.floor(rand() * 4) }, (_, i) => {
        const left = 40 + rand() * 1200
        return { key: `u${i}`, text: 'Oven 2 kWh', left, right: left + 20 + rand() * 300 }
      })
      const actions = Array.from({ length: Math.floor(rand() * 3) }, (_, i) => {
        const left = 40 + rand() * 1200
        return { key: `x${i}`, text: 'Hold until 16:00', left, right: left + 60 + rand() * 300 }
      })
      const manual = Array.from({ length: Math.floor(rand() * 3) }, (_, i) => {
        const startPx = 40 + rand() * 1200
        return { key: `m${i}`, startPx, endPx: startPx + 40 + rand() * 400, targetY: 20 + rand() * 400, isImport: rand() < 0.5, label: 'Export to 80%', shortLabel: '80%' }
      })
      const canvasArea = { left: 0, right: 1520, top: 0, bottom: 480 }
      const placed = layoutChartCaptions({ area, canvasArea, measure, autos, usage, actions, manual })
      const boxes = [...placed.entries()]
      boxes.forEach(([id, box], i) => {
        const bounds = id.startsWith('zone:') ? canvasArea : area
        expect(box.left).toBeGreaterThanOrEqual(bounds.left)
        expect(box.right).toBeLessThanOrEqual(bounds.right)
        expect(box.top).toBeGreaterThanOrEqual(bounds.top)
        expect(box.bottom).toBeLessThanOrEqual(bounds.bottom)
        boxes.slice(i + 1).forEach(([, other]) => expect(boxesOverlap(box, other, 0)).toBe(false))
      })
    }
  })
})

describe('buildCaptionRequests', () => {
  it('gives the Auto captions\' lines to keep off, one for each line of each segment, captioned or not', () => {
    const { lines } = buildCaptionRequests({
      area, canvasArea: area, measure,
      autos: [
        { key: 'a', startPx: 100, endPx: 300, targetY: 200, ceilingY: 100, targetTexts: ['t'], aimText: 'a' },
        { key: 'b', startPx: 300, endPx: 400, targetY: 200 }
      ]
    })
    expect(lines).toHaveLength(3)
  })
})
