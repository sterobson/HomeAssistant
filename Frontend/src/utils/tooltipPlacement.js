// Where a tooltip goes (pure; the TooltipHost measures things and calls this).
//
// All rectangles are in viewport pixels (what getBoundingClientRect gives), because the host is `position: fixed`.
//
// The rules, in order:
//  1. It must stay inside the viewport less the safe-area insets (a notch, the home indicator).
//  2. When it fits inside `bounds` (the chart's own box) it stays inside that too, on each axis separately: a tall
//     "Why?" tooltip on a 200 px chart can leave the chart vertically, but should not hang off its sides.
//  3. It sits beside the point it describes, never on it, on the first side of `prefer` that has room. A fingertip
//     covers what is below it, so above comes first by default.
//  4. If no side has room it goes on the side with the most, squeezed into the area, and `covers` says so.

export const TOOLTIP_GAP = 10

/** Intersection of two {left, top, right, bottom} rectangles; null when they do not overlap. */
export function intersectRects(a, b) {
  const left = Math.max(a.left, b.left)
  const top = Math.max(a.top, b.top)
  const right = Math.min(a.right, b.right)
  const bottom = Math.min(a.bottom, b.bottom)
  return right > left && bottom > top ? { left, top, right, bottom } : null
}

/** The viewport less the insets, as {left, top, right, bottom}. */
export function usableArea(viewport, insets = {}) {
  const { top = 0, right = 0, bottom = 0, left = 0 } = insets
  return { left, top, right: viewport.width - right, bottom: viewport.height - bottom }
}

function clamp(value, min, max) {
  // When it does not fit at all, favour the start edge so the first line stays readable
  return Math.max(min, Math.min(max, value))
}

/**
 * The room a tooltip of `size` may use: the usable area, narrowed to `bounds` on each axis where it still fits.
 */
export function allowedArea(size, viewport, insets, bounds) {
  const area = usableArea(viewport, insets)
  if (!bounds) return area
  const narrowed = intersectRects(area, bounds)
  if (!narrowed) return area
  return {
    left: narrowed.right - narrowed.left >= size.width ? narrowed.left : area.left,
    right: narrowed.right - narrowed.left >= size.width ? narrowed.right : area.right,
    top: narrowed.bottom - narrowed.top >= size.height ? narrowed.top : area.top,
    bottom: narrowed.bottom - narrowed.top >= size.height ? narrowed.bottom : area.bottom
  }
}

/**
 * @param {object} request
 * @param {{x: number, y: number, width?: number, height?: number}} request.anchor - the point (or box) described; x/y
 *   is its centre
 * @param {{width: number, height: number}} request.size - the tooltip's size
 * @param {{width: number, height: number}} request.viewport
 * @param {{top?: number, right?: number, bottom?: number, left?: number}} [request.insets]
 * @param {{left: number, top: number, right: number, bottom: number}} [request.bounds] - the chart's box
 * @param {number} [request.gap]
 * @param {Array<'above'|'below'|'right'|'left'>} [request.prefer]
 * @returns {{left: number, top: number, placement: string, covers: boolean}}
 */
export function placeTooltip({
  anchor,
  size,
  viewport,
  insets = {},
  bounds = null,
  gap = TOOLTIP_GAP,
  prefer = ['above', 'below', 'right', 'left']
}) {
  const area = allowedArea(size, viewport, insets, bounds)
  const halfW = (anchor.width ?? 0) / 2
  const halfH = (anchor.height ?? 0) / 2
  const box = { left: anchor.x - halfW, right: anchor.x + halfW, top: anchor.y - halfH, bottom: anchor.y + halfH }

  const centredLeft = clamp(anchor.x - size.width / 2, area.left, area.right - size.width)
  const centredTop = clamp(anchor.y - size.height / 2, area.top, area.bottom - size.height)

  const candidates = {
    above: { left: centredLeft, top: box.top - gap - size.height, fits: box.top - gap - size.height >= area.top, room: box.top - area.top },
    below: { left: centredLeft, top: box.bottom + gap, fits: box.bottom + gap + size.height <= area.bottom, room: area.bottom - box.bottom },
    right: { left: box.right + gap, top: centredTop, fits: box.right + gap + size.width <= area.right, room: area.right - box.right },
    left: { left: box.left - gap - size.width, top: centredTop, fits: box.left - gap - size.width >= area.left, room: box.left - area.left }
  }

  for (const side of prefer) {
    const candidate = candidates[side]
    if (candidate && candidate.fits) {
      // A point outside the area itself (under a home indicator) still leaves the tooltip inside it
      return {
        left: Math.round(clamp(candidate.left, area.left, area.right - size.width)),
        top: Math.round(clamp(candidate.top, area.top, area.bottom - size.height)),
        placement: side,
        covers: false
      }
    }
  }

  // Nothing has room beside the point: take the side with the most and squeeze it into the area
  const sides = prefer.filter(side => candidates[side])
  const best = sides.reduce((winner, side) => (candidates[side].room > candidates[winner].room ? side : winner), sides[0] || 'above')
  const chosen = candidates[best]
  const left = clamp(chosen.left, area.left, area.right - size.width)
  const top = clamp(chosen.top, area.top, area.bottom - size.height)
  const overlaps = left < box.right && left + size.width > box.left && top < box.bottom && top + size.height > box.top
  return { left: Math.round(left), top: Math.round(top), placement: best, covers: overlaps }
}

/**
 * The z-index for a tooltip opened from something inside the elements whose z-indexes are `ancestorZIndexes`.
 * Modals are 1000 and a modal opened from one 100 higher, so a tooltip inside one sits 50 above it (over it, under its
 * child); anywhere else it sits above the page's own layers but under every modal.
 */
export const TOOLTIP_BASE_Z_INDEX = 900
export const MODAL_Z_INDEX = 1000

export function tooltipZIndex(ancestorZIndexes = []) {
  let highest = 0
  for (const value of ancestorZIndexes) {
    if (Number.isFinite(value) && value > highest) highest = value
  }
  return highest >= MODAL_Z_INDEX ? highest + 50 : TOOLTIP_BASE_Z_INDEX
}

/**
 * Whether something that has just appeared is a modal over this tooltip: fixed, nearly the whole viewport (an overlay,
 * not a toast or a badge), and at or above the tooltip's own layer. A tooltip left open behind a modal that a tap
 * opened (a tap on the battery chart also opens its zone editor) would be stale once the modal closed.
 */
export function isModalOver({ position, zIndex, rect }, tooltipZIndex, viewport) {
  if (position !== 'fixed' || !Number.isFinite(zIndex) || zIndex < tooltipZIndex) return false
  return rect.width >= viewport.width * 0.9 && rect.height >= viewport.height * 0.9
}

/** The anchor and bounds of a tooltip, moved by what the thing that owns them has moved (a scroll). */
export function shiftPlacement(anchor, bounds, dx, dy) {
  return {
    anchor: { ...anchor, x: anchor.x + dx, y: anchor.y + dy },
    bounds: bounds ? { left: bounds.left + dx, right: bounds.right + dx, top: bounds.top + dy, bottom: bounds.bottom + dy } : null
  }
}

/** Whether a point is inside the usable area: a tooltip whose point has scrolled out of view has nothing left to describe. */
export function isPointUsable(point, viewport, insets = {}) {
  const area = usableArea(viewport, insets)
  return point.x >= area.left && point.x <= area.right && point.y >= area.top && point.y <= area.bottom
}
