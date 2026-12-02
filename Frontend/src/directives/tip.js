// v-tip: the app's replacement for a `title` attribute that carries information.
//
//     <span v-tip="'Heating active'">…</span>
//     <span v-tip="['Valve 1 leaks when shut', 'Valve 2 stays cold']">…</span>        (one line per entry)
//     <button v-tip.stop="note">ⓘ</button>        (.stop: the tap does not reach a clickable parent)
//
// A `title` shows only on a mouse hover, so a phone user never sees it. This shows the text on hover (after a short
// delay) as the shared tooltip, and on a tap or click pins it with a close button; Enter or Space does the same for
// the keyboard. It removes any `title` so the browser's own tooltip does not appear as well, and makes a plain element
// focusable. Do not use it on something that already does something when tapped (a button that acts, a sortable
// header): a tap cannot do both. Leave those with a `title` as a hint, or add a separate ⓘ.

import { contentFromLines, tooltips } from '../composables/useTooltip.js'

const HOVER_DELAY_MS = 300
const handlers = new WeakMap()
let counter = 0

const NATIVELY_FOCUSABLE = /^(A|BUTTON|INPUT|SELECT|TEXTAREA|SUMMARY)$/

function linesOf(value) {
  if (value === null || value === undefined || value === false) return []
  return (Array.isArray(value) ? value : String(value).split('\n')).map(line => String(line)).filter(line => line !== '')
}

function anchorOf(el) {
  const rect = el.getBoundingClientRect()
  return { x: rect.left + rect.width / 2, y: rect.top + rect.height / 2, width: rect.width, height: rect.height }
}

function setup(el, binding) {
  let record = handlers.get(el)
  if (!record) {
    counter += 1
    record = { owner: `tip:${counter}`, lines: [], timer: null, stop: false }
    const show = pinned => {
      if (record.lines.length === 0) return
      tooltips.show({ owner: record.owner, content: contentFromLines(record.lines), anchor: anchorOf(el), pinned, ownerEl: el })
    }
    const cancelTimer = () => {
      if (record.timer !== null) {
        clearTimeout(record.timer)
        record.timer = null
      }
    }
    const toggle = event => {
      if (record.lines.length === 0) return
      if (record.stop) event.stopPropagation()
      const state = tooltips.getState()
      if (state.open && state.owner === record.owner && state.pinned) tooltips.close()
      else show(true)
    }
    record.listeners = {
      pointerenter: event => {
        // A mouse only: a finger's "enter" comes with the tap, which pins it
        if (event.pointerType !== 'mouse' || record.lines.length === 0) return
        cancelTimer()
        record.timer = setTimeout(() => { record.timer = null; show(false) }, HOVER_DELAY_MS)
      },
      pointerleave: () => {
        cancelTimer()
        tooltips.hide(record.owner)
      },
      click: toggle,
      keydown: event => {
        if (event.key !== 'Enter' && event.key !== ' ') return
        // With no text (an action button that only sometimes has a reason to give) the key is the button's own
        if (record.lines.length === 0 || event.target !== el) return
        event.preventDefault()
        toggle(event)
      }
    }
    record.cancelTimer = cancelTimer
    for (const [type, listener] of Object.entries(record.listeners)) el.addEventListener(type, listener)
    handlers.set(el, record)
  }

  record.stop = !!(binding.modifiers && binding.modifiers.stop)
  record.lines = linesOf(binding.value)
  const hasText = record.lines.length > 0
  // With text, this replaces the title; without (a button that only sometimes has a reason to explain), leave it alone
  if (hasText) el.removeAttribute('title')
  if (hasText && !NATIVELY_FOCUSABLE.test(el.tagName) && !el.hasAttribute('tabindex')) el.setAttribute('tabindex', '0')
  if (hasText && !el.getAttribute('aria-label') && !el.hasAttribute('aria-labelledby')) {
    el.setAttribute('aria-description', record.lines.join('. '))
  }
  if (hasText && !el.style.cursor) el.style.cursor = 'help'

  // The tooltip is showing and the text changed: keep it right
  const state = tooltips.getState()
  if (state.open && state.owner === record.owner && hasText) {
    tooltips.show({ owner: record.owner, content: contentFromLines(record.lines), anchor: anchorOf(el), pinned: state.pinned, ownerEl: el })
  } else if (state.open && state.owner === record.owner) {
    tooltips.release(record.owner)
  }
}

export const vTip = {
  mounted: setup,
  updated: setup,
  beforeUnmount(el) {
    const record = handlers.get(el)
    if (!record) return
    record.cancelTimer()
    for (const [type, listener] of Object.entries(record.listeners)) el.removeEventListener(type, listener)
    tooltips.release(record.owner)
    handlers.delete(el)
  }
}
