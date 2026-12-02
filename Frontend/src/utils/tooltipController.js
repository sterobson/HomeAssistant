// The one-at-a-time rule for every tooltip in the app (pure: no DOM, so it is unit-tested).
//
// There is a single controller, so there is a single tooltip: showing one replaces whatever was showing, wherever it
// came from. Every opener passes an `owner` id (a chart, a chart's decision strip, an element) and only that owner may
// hide what it showed, which is what stops one chart's "pointer left" from closing the tooltip another just opened.
//
// A tooltip is either *hovering* (a mouse is over the thing; follows the pointer; no close button) or *pinned* (a tap or
// a click; stays until closed by its button, Escape or a tap outside, and can be moved by tapping or clicking another
// point). While one is pinned, hovering cannot replace it: only another click or tap can.
//
// Content is { title: string, rows: [{ text: string, swatch?: string }] }; the anchor is { x, y, width?, height? } in
// viewport pixels, the centre of the point it describes.

const CLOSED = Object.freeze({
  open: false,
  owner: null,
  pinned: false,
  content: null,
  anchor: null,
  bounds: null,
  ownerEl: null,
  seq: 0
})

function sameContent(a, b) {
  if (a === b) return true
  if (!a || !b || a.title !== b.title || a.rows.length !== b.rows.length) return false
  return a.rows.every((row, index) => row.text === b.rows[index].text && row.swatch === b.rows[index].swatch)
}

function sameAnchor(a, b) {
  return !!a && !!b && a.x === b.x && a.y === b.y && a.width === b.width && a.height === b.height
}

export function createTooltipController() {
  let state = CLOSED
  let seq = 0
  const listeners = new Set()
  const closeListeners = new Set()

  function publish(next) {
    state = next
    for (const listener of [...listeners]) listener(state)
  }

  function closeNow() {
    if (!state.open) return false
    const closedOwner = state.owner
    publish({ ...CLOSED, seq: state.seq })
    for (const listener of [...closeListeners]) listener(closedOwner)
    return true
  }

  return {
    getState: () => state,

    /** Called with the new state after every change. Returns an unsubscribe function. */
    subscribe(listener) {
      listeners.add(listener)
      return () => listeners.delete(listener)
    },

    /** Called with the owner id whenever a tooltip closes, so a chart can clear its own hover state. */
    onClose(listener) {
      closeListeners.add(listener)
      return () => closeListeners.delete(listener)
    },

    /**
     * Shows a tooltip, replacing any other. A hover (pinned false) is ignored while a tooltip is pinned.
     * @returns {boolean} whether it was shown
     */
    show({ owner, content, anchor, bounds = null, pinned = false, ownerEl = null }) {
      if (!owner || !content || !anchor) return false
      if (state.open && state.pinned && !pinned) return false
      // The same thing again (a pointer moving within one bar): nothing to do
      if (state.open && state.owner === owner && state.pinned === pinned
        && sameContent(state.content, content) && sameAnchor(state.anchor, anchor)) {
        return true
      }
      seq += 1
      publish({ open: true, owner, pinned, content, anchor, bounds, ownerEl, seq })
      return true
    },

    /** The owner's pointer left or its point went away: closes it, but only a hovering one and only the owner's. */
    hide(owner) {
      if (!state.open || state.owner !== owner || state.pinned) return false
      return closeNow()
    },

    /** Closes whatever is showing (button, Escape, tap outside), or, given an owner, only that owner's. */
    close(owner) {
      if (owner !== undefined && state.owner !== owner) return false
      return closeNow()
    },

    /** The owner is going away (a chart destroyed, an element removed): pinned or not, its tooltip goes. */
    release(owner) {
      if (!state.open || state.owner !== owner) return false
      return closeNow()
    },

    /** Makes the owner's showing tooltip a pinned one. */
    pin(owner) {
      if (!state.open || state.owner !== owner || state.pinned) return false
      publish({ ...state, pinned: true })
      return true
    }
  }
}

/**
 * Whether a tap or click at `target` is outside the tooltip, and so closes a pinned one. A tap on the owning element is
 * left to the owner, which moves the tooltip, shows another or hides it.
 */
export function isOutsideTap(target, panel, ownerEl) {
  if (!target) return true
  const inside = el => !!el && typeof el.contains === 'function' && el.contains(target)
  return !(inside(panel) || inside(ownerEl))
}
