// Where the Battery % chart's captions go, worked out together so that no two ever overlap (owner, 2026-12-15: "Captions
// should never overlap"). Pure: boxes and numbers in, chosen boxes and texts out, so it is tested without a canvas.
//
// A caption is a *request*: an id and a list of *candidates* in order of preference. A candidate is a box
// ({ left, top, right, bottom }) plus whatever the drawing needs (the text, where to put it, its baseline). The placer picks one
// candidate per request, or none, so that no chosen box is outside its area, touches a fixed obstacle, or touches another chosen box.
// Requests are in priority order: an earlier request is never given up for a later one. A request with no candidate that fits is
// dropped; the line or band it names stays, only the caption goes.
//
// The candidates are built here too (`lineCaptionCandidates`, `zoneLabelCandidates`, `pillRowCandidates`) and `buildCaptionRequests`
// turns the chart's plain numbers into requests, so the real offsets, heights and gaps are what the tests run against.

/** Boxes closer than this (px) count as touching. */
export const CAPTION_GAP = 1

/** An Auto zone's caption: a 10px font, in a box this high, this far from its line. */
export const LINE_CAPTION_HEIGHT = 10
export const LINE_CAPTION_OFFSET = 2
/** From the zone's left edge to the start of its caption. */
export const LINE_CAPTION_INSET = 5

/** A manual zone's label pill: the arrow's gap and size, as BatteryChart has always drawn them. */
export const ARROW_SIZE = 9
export const ARROW_GAP = 5
export const ZONE_PILL_PAD_X = 6
export const ZONE_PILL_PAD_Y = 3
export const ZONE_PILL_TEXT_HEIGHT = 14

/** The pills of planned usage and battery actions, in rows down from the top of the plot. */
export const PILL_HEIGHT = 14
export const PILL_ROW_STEP = 18
export const ACTION_FIRST_ROW = 26
export const USAGE_FIRST_ROW = 44

const ZONE_FONT = 'bold 11px sans-serif'
const CAPTION_FONT = '10px sans-serif'
const PILL_FONT = 'bold 10px sans-serif'

/** Whether two boxes overlap, or come within `gap` of each other. */
export function boxesOverlap(a, b, gap = 0) {
  return a.left < b.right + gap && b.left < a.right + gap && a.top < b.bottom + gap && b.top < a.bottom + gap
}

/** Whether a box lies wholly inside an area. */
export function boxInside(box, area) {
  return box.left >= area.left && box.right <= area.right && box.top >= area.top && box.bottom <= area.bottom
}

/** A line's y, held to the plot area as the drawing does. */
export function clampToArea(area, y) {
  return Math.max(area.top, Math.min(area.bottom, y))
}

/** A thin box standing for a horizontal line, so captions keep off it. */
export function lineBox(startPx, endPx, y, thickness = 1.5) {
  return { left: startPx, right: endPx, top: y - thickness / 2, bottom: y + thickness / 2 }
}

/**
 * The places an Auto zone's caption may go: for each text (widest first), above its line and then below it (or the other way round,
 * per `sides`), starting `LINE_CAPTION_INSET` in from the zone's left edge; then the same two against its right edge, which is
 * somewhere else to go when something already stands near the left. A text wider than the segment leaves no candidate.
 *
 * @param {{ startPx: number, endPx: number, y: number, texts: { text: string, width: number }[], sides?: ('above'|'below')[] }} line
 */
export function lineCaptionCandidates({ startPx, endPx, y, texts, sides = ['above', 'below'] }) {
  const width = endPx - startPx
  const out = []
  for (const { text, width: textWidth } of texts) {
    if (!text || !(width > textWidth + 12)) continue
    for (const edge of ['left', 'right']) {
      const x = edge === 'left' ? startPx + LINE_CAPTION_INSET : endPx - LINE_CAPTION_INSET - textWidth
      for (const side of sides) {
        const above = side === 'above'
        const textY = above ? y - LINE_CAPTION_OFFSET : y + LINE_CAPTION_OFFSET
        out.push({
          text,
          side,
          edge,
          x,
          y: textY,
          baseline: above ? 'bottom' : 'top',
          left: x,
          right: x + textWidth,
          top: above ? textY - LINE_CAPTION_HEIGHT : textY,
          bottom: above ? textY : textY + LINE_CAPTION_HEIGHT
        })
      }
    }
  }
  return out
}

/**
 * A manual zone's label pill, beside its arrow: the full label if the segment is wide enough, else the short one. The pill stays where
 * the zone has always put it (past the arrow, centred on the segment and held inside the plot); only the text may change.
 */
export function zoneLabelCandidates({ area, startPx, endPx, targetY, isImport, texts }) {
  const width = endPx - startPx
  const centreX = startPx + width / 2
  const arrowBase = ARROW_GAP + ARROW_SIZE * 1.5
  const textOffset = arrowBase + 5
  const out = []
  texts.forEach(({ text, width: textWidth }, index) => {
    // The full label needs 16px to spare, the short one 8
    if (!text || !(width > textWidth + (index === 0 ? 16 : 8))) return
    const pillW = textWidth + ZONE_PILL_PAD_X * 2
    const pillH = ZONE_PILL_TEXT_HEIGHT + ZONE_PILL_PAD_Y * 2
    const centre = Math.max(area.left + pillW / 2 + 2, Math.min(area.right - pillW / 2 - 2, centreX))
    const pillY = isImport ? targetY + textOffset - ZONE_PILL_PAD_Y : targetY - textOffset - ZONE_PILL_TEXT_HEIGHT - ZONE_PILL_PAD_Y
    out.push({
      text,
      pill: true,
      isImport,
      x: centre,
      y: isImport ? targetY + textOffset : targetY - textOffset,
      baseline: isImport ? 'top' : 'bottom',
      left: centre - pillW / 2,
      right: centre + pillW / 2,
      top: pillY,
      bottom: pillY + pillH
    })
  })
  return out
}

/**
 * A pill (planned usage, a battery action) centred over its band and held inside the plot, in the first row that is free: the rows run
 * down from `firstRow`, `PILL_ROW_STEP` apart, as far as the plot goes.
 */
export function pillRowCandidates({ area, left, right, text, width, firstRow }) {
  const pillW = width + 10
  const centre = Math.max(area.left + pillW / 2, Math.min(area.right - pillW / 2, (left + right) / 2))
  const out = []
  for (let offset = firstRow; area.top + offset + PILL_HEIGHT <= area.bottom; offset += PILL_ROW_STEP) {
    out.push({
      text,
      pill: true,
      x: centre,
      y: area.top + offset + PILL_HEIGHT / 2 + 0.5,
      left: centre - pillW / 2,
      right: centre + pillW / 2,
      top: area.top + offset,
      bottom: area.top + offset + PILL_HEIGHT
    })
  }
  return out
}

/**
 * Choose a candidate for each request (or none).
 *
 * Fixed `obstacles` rule candidates out. A request with `avoidLines` also keeps off every box in `lines` (the zones' dashed lines: a
 * caption struck through by another zone's line is as unreadable as one over another caption). Among what is left, requests that
 * could not touch each other are solved apart, and each group is searched so that, in priority order, as many requests as possible are
 * placed, each on its most preferred candidate that lets the rest be placed: when the target caption above its line would leave the
 * aim caption nowhere, the target takes its second place instead. The search is capped, so a pathological crowd falls back to the
 * best found, which is never worse than placing one request at a time.
 *
 * @param {{ id: string, candidates: object[], area?: object, avoidLines?: boolean }[]} requests - in priority order
 * @param {{ area: object, obstacles?: object[], lines?: object[], gap?: number, nodeLimit?: number }} options
 * @returns {Map<string, object>} the chosen candidate for each request that has one
 */
export function placeCaptions(requests, { area, obstacles = [], lines = [], gap = CAPTION_GAP, nodeLimit = 20000 } = {}) {
  const viable = requests.map(request => {
    const bounds = request.area || area
    return (request.candidates || []).filter(box =>
      boxInside(box, bounds)
      && !obstacles.some(o => boxesOverlap(box, o, gap))
      && !(request.avoidLines && lines.some(o => boxesOverlap(box, o, gap))))
  })

  // Group the requests that could touch each other
  const parent = requests.map((_, i) => i)
  const find = i => (parent[i] === i ? i : (parent[i] = find(parent[i])))
  for (let i = 0; i < requests.length; i++) {
    for (let j = i + 1; j < requests.length; j++) {
      if (find(i) !== find(j) && viable[i].some(a => viable[j].some(b => boxesOverlap(a, b, gap)))) {
        parent[find(j)] = find(i)
      }
    }
  }
  const groups = new Map()
  requests.forEach((_, i) => {
    const root = find(i)
    if (!groups.has(root)) groups.set(root, [])
    groups.get(root).push(i)
  })

  const placed = new Map()
  for (const members of groups.values()) {
    const picks = searchGroup(members.map(i => viable[i]), gap, nodeLimit)
    members.forEach((requestIndex, k) => {
      if (picks[k] >= 0) placed.set(requests[requestIndex].id, viable[requestIndex][picks[k]])
    })
  }
  return placed
}

// The best choice for one group: for each request, the index of its candidate or -1. Better = more important requests placed first,
// then more preferred candidates. Depth-first in preference order, so the first complete answer is the greedy one.
function searchGroup(candidateLists, gap, nodeLimit) {
  const n = candidateLists.length
  let best = null
  let nodes = 0
  const picks = new Array(n).fill(-1)
  const chosen = []

  const isBetter = (a, b) => {
    for (let i = 0; i < n; i++) {
      if ((a[i] >= 0) !== (b[i] >= 0)) return a[i] >= 0
    }
    for (let i = 0; i < n; i++) {
      if (a[i] !== b[i]) return a[i] < b[i]
    }
    return false
  }

  // How the requests chosen so far compare with the best answer's, on whether each is placed: -1 worse, 0 the same, 1 better
  const comparePrefix = i => {
    if (!best) return 1
    for (let k = 0; k < i; k++) {
      if ((picks[k] >= 0) !== (best[k] >= 0)) return picks[k] >= 0 ? 1 : -1
    }
    return 0
  }

  const visit = i => {
    if (nodes++ > nodeLimit) return
    if (comparePrefix(i) < 0) return
    if (i === n) {
      if (!best || isBetter(picks, best)) best = [...picks]
      return
    }
    candidateLists[i].forEach((box, index) => {
      if (chosen.some(other => boxesOverlap(box, other, gap))) return
      picks[i] = index
      chosen.push(box)
      visit(i + 1)
      chosen.pop()
      picks[i] = -1
    })
    // Giving the request up cannot beat an answer that places it, if everything before it is the same
    if (best && best[i] >= 0 && comparePrefix(i) === 0) return
    picks[i] = -1
    visit(i + 1)
  }
  visit(0)
  return best || picks
}

/**
 * The requests for everything the Battery % chart writes inside its plot, from plain numbers, in priority order: manual zone labels
 * (they are tied to their arrows), battery action pills, planned usage pills, then the Auto zones' target captions and aim captions.
 * Also returns the boxes of the Auto zones' dashed lines, which only the Auto captions keep off.
 *
 * @param {object} input
 * @param {{ left, right, top, bottom }} input.area - the plot area
 * @param {{ left, right, top, bottom }} input.canvasArea - what a zone label may use (it may rise above the plot)
 * @param {(text: string, font: string) => number} input.measure
 * @param {{ key, startPx, endPx, targetY, isImport, label, shortLabel }[]} [input.manual] - the largest segment of each manual zone
 * @param {{ key, text, left, right }[]} [input.actions] - battery action bands (pixels, clipped to the plot)
 * @param {{ key, text, left, right }[]} [input.usage] - planned usage bands
 * @param {{ key, startPx, endPx, targetY, ceilingY?, targetTexts?, aimText? }[]} [input.autos] - every Auto segment; the texts only on the zone's widest
 */
export function buildCaptionRequests({ area, canvasArea, measure, manual = [], actions = [], usage = [], autos = [] }) {
  const requests = []

  for (const m of manual) {
    const texts = [m.label, m.shortLabel].map(text => ({ text, width: text ? measure(text, ZONE_FONT) : 0 }))
    requests.push({
      id: `zone:${m.key}`,
      area: canvasArea,
      candidates: zoneLabelCandidates({ area, startPx: m.startPx, endPx: m.endPx, targetY: m.targetY, isImport: m.isImport, texts })
    })
  }

  actions.forEach(a => {
    const width = measure(a.text, PILL_FONT)
    if (!(a.right > a.left)) return
    // Too narrow for its name: leave it to the band, rather than a label wider than what it names
    if (a.right - a.left < (width + 10) * 0.6) return
    requests.push({ id: `action:${a.key}`, candidates: pillRowCandidates({ area, left: a.left, right: a.right, text: a.text, width, firstRow: ACTION_FIRST_ROW }) })
  })

  usage.forEach(u => {
    if (!(u.right > u.left)) return
    const width = measure(u.text, PILL_FONT)
    requests.push({ id: `usage:${u.key}`, candidates: pillRowCandidates({ area, left: u.left, right: u.right, text: u.text, width, firstRow: USAGE_FIRST_ROW }) })
  })

  const lines = []
  const targets = []
  const aims = []
  for (const a of autos) {
    if (!(a.endPx > a.startPx)) continue
    const targetY = clampToArea(area, a.targetY)
    lines.push(lineBox(a.startPx, a.endPx, targetY))
    if (a.targetTexts && a.targetTexts.length) {
      targets.push({
        id: `target:${a.key}`,
        avoidLines: true,
        candidates: lineCaptionCandidates({
          startPx: a.startPx, endPx: a.endPx, y: targetY,
          texts: a.targetTexts.map(text => ({ text, width: measure(text, CAPTION_FONT) })),
          sides: ['above', 'below']
        })
      })
    }
    if (a.ceilingY != null) {
      const ceilingY = clampToArea(area, a.ceilingY)
      lines.push(lineBox(a.startPx, a.endPx, ceilingY))
      if (a.aimText) {
        aims.push({
          id: `aim:${a.key}`,
          avoidLines: true,
          candidates: lineCaptionCandidates({
            startPx: a.startPx, endPx: a.endPx, y: ceilingY,
            texts: [{ text: a.aimText, width: measure(a.aimText, CAPTION_FONT) }],
            sides: ['below', 'above']
          })
        })
      }
    }
  }
  requests.push(...targets, ...aims)
  return { requests, lines }
}

/**
 * Lay out the chart's captions: `buildCaptionRequests`, then `placeCaptions`. Pass `obstacles` for boxes that are drawn elsewhere and
 * cannot move (the planned-event marker).
 *
 * @returns {Map<string, object>} the chosen candidate by request id (`zone:`, `action:`, `usage:`, `target:`, `aim:` + the key)
 */
export function layoutChartCaptions(input) {
  const { requests, lines } = buildCaptionRequests(input)
  return placeCaptions(requests, { area: input.area, obstacles: input.obstacles || [], lines })
}
