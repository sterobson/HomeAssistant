import { describe, expect, it } from 'vitest'
import { allowedArea, intersectRects, isModalOver, isPointUsable, placeTooltip, shiftPlacement, tooltipZIndex, usableArea } from './tooltipPlacement.js'

const phone = { width: 411, height: 784 }
const size = { width: 200, height: 100 }

function inside(result, area, tooltipSize = size) {
  return result.left >= area.left && result.top >= area.top
    && result.left + tooltipSize.width <= area.right && result.top + tooltipSize.height <= area.bottom
}

describe('placeTooltip', () => {
  it('goes above the point, centred on it, when there is room', () => {
    const result = placeTooltip({ anchor: { x: 200, y: 400 }, size, viewport: phone })
    expect(result.placement).toBe('above')
    expect(result.left).toBe(100)
    expect(result.top).toBe(400 - 10 - 100)
    expect(result.covers).toBe(false)
  })

  it('flips below when the point is near the top', () => {
    const result = placeTooltip({ anchor: { x: 200, y: 60 }, size, viewport: phone })
    expect(result.placement).toBe('below')
    expect(result.top).toBe(70)
  })

  it('keeps clear of the sides of the screen', () => {
    const left = placeTooltip({ anchor: { x: 5, y: 400 }, size, viewport: phone })
    expect(left.left).toBe(0)
    const right = placeTooltip({ anchor: { x: 405, y: 400 }, size, viewport: phone })
    expect(right.left).toBe(411 - 200)
  })

  it('respects the safe-area insets', () => {
    const insets = { top: 40, bottom: 30, left: 12, right: 12 }
    const near = placeTooltip({ anchor: { x: 2, y: 100 }, size, viewport: phone, insets })
    expect(near.left).toBeGreaterThanOrEqual(12)
    expect(near.placement).toBe('below')
    expect(near.top).toBeGreaterThanOrEqual(40)
    const bottom = placeTooltip({ anchor: { x: 200, y: 770 }, size, viewport: phone, insets, prefer: ['below', 'above'] })
    expect(bottom.top + size.height).toBeLessThanOrEqual(784 - 30)
  })

  it('never covers the point when a side has room', () => {
    for (const y of [20, 120, 300, 700, 780]) {
      const anchor = { x: 200, y, width: 8, height: 8 }
      const result = placeTooltip({ anchor, size, viewport: phone })
      const overlaps = result.left < anchor.x + 4 && result.left + size.width > anchor.x - 4
        && result.top < anchor.y + 4 && result.top + size.height > anchor.y - 4
      expect(overlaps).toBe(false)
    }
  })

  it('moves to the side when it fits neither above nor below', () => {
    const tall = { width: 120, height: 500 }
    const viewport = { width: 600, height: 600 }
    const result = placeTooltip({ anchor: { x: 100, y: 300 }, size: tall, viewport })
    expect(result.placement).toBe('right')
    expect(result.left).toBe(110)
    expect(result.covers).toBe(false)
  })

  it('squeezes into the area and says so when nothing has room beside the point', () => {
    const big = { width: 380, height: 700 }
    const result = placeTooltip({ anchor: { x: 200, y: 400 }, size: big, viewport: phone })
    expect(result.covers).toBe(true)
    expect(inside(result, usableArea(phone), big)).toBe(true)
  })

  it('stays inside the chart sideways when it fits there', () => {
    const bounds = { left: 20, top: 100, right: 380, bottom: 300 }
    const result = placeTooltip({ anchor: { x: 30, y: 250 }, size, viewport: phone, bounds })
    expect(result.left).toBe(20)
    const far = placeTooltip({ anchor: { x: 375, y: 250 }, size, viewport: phone, bounds })
    expect(far.left).toBe(380 - 200)
  })

  it('may leave a short chart vertically but not sideways', () => {
    const bounds = { left: 10, top: 500, right: 400, bottom: 560 }
    const result = placeTooltip({ anchor: { x: 200, y: 530 }, size, viewport: phone, bounds })
    expect(result.left).toBeGreaterThanOrEqual(10)
    expect(result.left + size.width).toBeLessThanOrEqual(400)
    expect(result.placement).toBe('above')
    expect(result.top).toBe(530 - 10 - 100)
  })

  it('ignores bounds that the tooltip does not fit in on that axis', () => {
    const bounds = { left: 100, top: 100, right: 180, bottom: 300 }
    const result = placeTooltip({ anchor: { x: 140, y: 250 }, size, viewport: phone, bounds })
    expect(result.left).toBeGreaterThanOrEqual(0)
    expect(result.left + size.width).toBeLessThanOrEqual(411)
  })

  it('honours the preferred order', () => {
    const result = placeTooltip({ anchor: { x: 200, y: 400 }, size, viewport: phone, prefer: ['below', 'above'] })
    expect(result.placement).toBe('below')
  })

  it('stays in the viewport wherever the point is, on any phone-sized screen', () => {
    for (let x = 0; x <= 411; x += 37) {
      for (let y = 0; y <= 784; y += 41) {
        const result = placeTooltip({ anchor: { x, y }, size, viewport: phone, insets: { top: 24, bottom: 24, left: 0, right: 0 } })
        expect(inside(result, usableArea(phone, { top: 24, bottom: 24 }))).toBe(true)
      }
    }
  })
})

describe('areas', () => {
  it('intersects rectangles', () => {
    expect(intersectRects({ left: 0, top: 0, right: 10, bottom: 10 }, { left: 5, top: 5, right: 20, bottom: 20 }))
      .toEqual({ left: 5, top: 5, right: 10, bottom: 10 })
    expect(intersectRects({ left: 0, top: 0, right: 10, bottom: 10 }, { left: 10, top: 0, right: 20, bottom: 10 })).toBeNull()
  })

  it('falls back to the usable area when the chart is off screen', () => {
    const area = allowedArea(size, phone, {}, { left: 1000, top: 0, right: 1200, bottom: 100 })
    expect(area).toEqual({ left: 0, top: 0, right: 411, bottom: 784 })
  })
})

describe('tooltipZIndex', () => {
  it('sits above the page but under the modals by default', () => {
    expect(tooltipZIndex([])).toBe(900)
    expect(tooltipZIndex([10, 500])).toBe(900)
    expect(tooltipZIndex([undefined, NaN])).toBe(900)
  })

  it('sits 50 above the modal it is inside, which is under that modal\'s child', () => {
    expect(tooltipZIndex([1, 1000])).toBe(1050)
    expect(tooltipZIndex([1100, 1000])).toBe(1150)
  })
})

describe('isModalOver', () => {
  const full = { width: 411, height: 784 }
  const overlay = { position: 'fixed', zIndex: 1000, rect: full }

  it('is true for a full-screen overlay at or above the tooltip', () => {
    expect(isModalOver(overlay, 900, phone)).toBe(true)
    expect(isModalOver({ ...overlay, zIndex: 1100 }, 1050, phone)).toBe(true)
  })

  it('is false for a toast, a badge, or something below the tooltip', () => {
    expect(isModalOver({ ...overlay, rect: { width: 300, height: 60 } }, 900, phone)).toBe(false)
    expect(isModalOver({ ...overlay, zIndex: 1000 }, 1050, phone)).toBe(false)
    expect(isModalOver({ ...overlay, position: 'absolute' }, 900, phone)).toBe(false)
    expect(isModalOver({ ...overlay, zIndex: NaN }, 900, phone)).toBe(false)
  })
})

describe('following a scroll', () => {
  it('moves the anchor and the bounds by what the owner moved', () => {
    const moved = shiftPlacement({ x: 100, y: 200, width: 12, height: 12 }, { left: 10, top: 150, right: 390, bottom: 350 }, 0, -120)
    expect(moved.anchor).toEqual({ x: 100, y: 80, width: 12, height: 12 })
    expect(moved.bounds).toEqual({ left: 10, top: 30, right: 390, bottom: 230 })
    expect(shiftPlacement({ x: 1, y: 2 }, null, 5, 5).bounds).toBeNull()
  })

  it('says whether the point is still on screen, inside the insets', () => {
    expect(isPointUsable({ x: 100, y: 100 }, phone)).toBe(true)
    expect(isPointUsable({ x: 100, y: -10 }, phone)).toBe(false)
    expect(isPointUsable({ x: 100, y: 770 }, phone, { bottom: 30 })).toBe(false)
    expect(isPointUsable({ x: 500, y: 100 }, phone)).toBe(false)
  })
})
