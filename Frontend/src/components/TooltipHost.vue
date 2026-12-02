<template>
  <!-- The app's one tooltip, mounted once in App.vue (see "Tooltips" in Frontend/README.md). Anything can open it
       through composables/useTooltip.js; opening one closes any other. Hovering shows it without a close button and
       without taking the pointer; a tap or click pins it, with a close button, until it is closed, Escape is pressed
       or something outside it is tapped. -->
  <Teleport to="body">
    <div ref="probeRef" class="app-tooltip-probe" aria-hidden="true"></div>
    <div
      v-if="current.open && current.content"
      ref="panelRef"
      class="app-tooltip"
      :class="{ pinned: current.pinned, placed: !!position }"
      :role="current.pinned ? 'dialog' : 'tooltip'"
      :aria-label="current.pinned ? (current.content.title || 'Details') : undefined"
      tabindex="-1"
      :style="panelStyle"
    >
      <button
        v-if="current.pinned"
        type="button"
        class="app-tooltip-close"
        aria-label="Close"
        @click="tooltips.close()"
      >&times;</button>
      <div v-if="current.content.title" class="app-tooltip-title">{{ current.content.title }}</div>
      <div v-for="(row, index) in current.content.rows" :key="index" class="app-tooltip-row">
        <span v-if="row.swatch" class="app-tooltip-swatch" :style="{ background: row.swatch }" aria-hidden="true"></span>
        <span>{{ row.text }}</span>
      </div>
    </div>
  </Teleport>
</template>

<script setup>
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useTooltip } from '../composables/useTooltip.js'
import { isModalOver, isPointUsable, placeTooltip, shiftPlacement, tooltipZIndex } from '../utils/tooltipPlacement.js'
import { isOutsideTap } from '../utils/tooltipController.js'

const { tooltips, state: current } = useTooltip()

const panelRef = ref(null)
const probeRef = ref(null)
const position = ref(null)
const zIndex = ref(tooltipZIndex([]))

const panelStyle = computed(() => ({
  zIndex: zIndex.value,
  transform: position.value ? `translate(${position.value.left}px, ${position.value.top}px)` : 'translate(0, 0)'
}))

// The safe-area insets (--safe-* in index.html hold env(), which only resolves where it is used): read them off a probe
// that uses them as padding
function readInsets() {
  const probe = probeRef.value
  if (!probe) return {}
  const style = getComputedStyle(probe)
  const px = value => Number.parseFloat(value) || 0
  return { top: px(style.paddingTop), right: px(style.paddingRight), bottom: px(style.paddingBottom), left: px(style.paddingLeft) }
}

// A tooltip inside a modal goes over that modal and under the next one up (modals are 1000, a child 100 higher)
function zIndexAbove(element) {
  const values = []
  for (let node = element; node && node !== document.body; node = node.parentElement) {
    const style = getComputedStyle(node)
    if (style.position !== 'static') values.push(Number.parseInt(style.zIndex, 10))
  }
  return tooltipZIndex(values)
}

// Where the thing that owns the tooltip was when it was placed, so a scroll can be followed
let baseRect = null

function ownerRect() {
  const element = current.value.ownerEl
  return element && element.isConnected ? element.getBoundingClientRect() : null
}

function placeNear(anchor, bounds) {
  const box = panelRef.value.getBoundingClientRect()
  return placeTooltip({
    anchor,
    size: { width: box.width, height: box.height },
    viewport: { width: document.documentElement.clientWidth, height: window.innerHeight },
    insets: readInsets(),
    bounds
  })
}

async function place() {
  await nextTick()
  const panel = panelRef.value
  const request = current.value
  if (!panel || !request.open) return
  zIndex.value = zIndexAbove(request.ownerEl)
  if (modalAlreadyOver()) {
    tooltips.close()
    return
  }
  baseRect = ownerRect()
  position.value = placeNear(request.anchor, request.bounds)
  if (request.pinned) {
    // Focus only works once it is visible, which is the render after it has a position
    await nextTick()
    if (panelRef.value && current.value.pinned) panelRef.value.focus({ preventScroll: true })
  }
}

watch(() => [current.value.seq, current.value.pinned], () => {
  if (!current.value.open) {
    position.value = null
    return
  }
  place()
}, { flush: 'post' })

// Escape closes it before anything else sees the key: a modal under it must not close with it
function onKeydown(event) {
  if (event.key !== 'Escape' || !current.value.open) return
  event.preventDefault()
  event.stopPropagation()
  tooltips.close()
}

// A tap outside a pinned tooltip closes it. A tap on the thing that owns it is left to the owner, which moves the
// tooltip to what was tapped or closes it
function onPointerDown(event) {
  const request = current.value
  if (!request.open || !request.pinned) return
  if (isOutsideTap(event.target, panelRef.value, request.ownerEl)) tooltips.close()
}

// It is placed in the viewport, so a scroll (of the page or of anything the chart sits in) would leave it pointing at
// nothing: it follows the thing that owns it, and goes when that has scrolled out of view
function onScroll(event) {
  const request = current.value
  if (!request.open || !panelRef.value || !position.value) return
  if (event.target instanceof Node && panelRef.value.contains(event.target)) return
  const rect = ownerRect()
  if (!rect || !baseRect) {
    tooltips.close()
    return
  }
  const moved = shiftPlacement(request.anchor, request.bounds, rect.left - baseRect.left, rect.top - baseRect.top)
  if (!isPointUsable(moved.anchor, { width: document.documentElement.clientWidth, height: window.innerHeight }, readInsets())) {
    tooltips.close()
    return
  }
  position.value = placeNear(moved.anchor, moved.bounds)
}

function onResize() {
  if (current.value.open) tooltips.close()
}

// A modal that opens over a tooltip (a tap on the battery chart also opens its zone editor) takes it away: it would be
// stale, and out of place, when the modal closed. Watched from the moment the tooltip opens, because the modal is often
// opened by the same tap; and once more when it has been placed, in case it got there first.
let modalWatcher = null
let unsubscribe = null

function asCandidate(node) {
  const style = getComputedStyle(node)
  return { position: style.position, zIndex: Number.parseInt(style.zIndex, 10), rect: node.getBoundingClientRect() }
}

function viewportSize() {
  return { width: document.documentElement.clientWidth, height: window.innerHeight }
}

function onNodesAdded(records) {
  if (!current.value.open) return
  for (const record of records) {
    for (const node of record.addedNodes) {
      if (!(node instanceof HTMLElement) || (panelRef.value && panelRef.value.contains(node))) continue
      if (isModalOver(asCandidate(node), zIndex.value, viewportSize())) {
        tooltips.close()
        return
      }
    }
  }
}

function modalAlreadyOver() {
  const viewport = viewportSize()
  for (const node of document.elementsFromPoint(viewport.width / 2, viewport.height / 2)) {
    if (node === panelRef.value || (panelRef.value && panelRef.value.contains(node))) continue
    for (let el = node; el && el !== document.body; el = el.parentElement) {
      if (isModalOver(asCandidate(el), zIndex.value, viewport)) return true
    }
  }
  return false
}

onMounted(() => {
  unsubscribe = tooltips.subscribe(state => {
    if (state.open && !modalWatcher) {
      modalWatcher = new MutationObserver(onNodesAdded)
      modalWatcher.observe(document.body, { childList: true, subtree: true })
    } else if (!state.open && modalWatcher) {
      modalWatcher.disconnect()
      modalWatcher = null
    }
  })
  window.addEventListener('keydown', onKeydown, true)
  document.addEventListener('pointerdown', onPointerDown, true)
  window.addEventListener('scroll', onScroll, true)
  window.addEventListener('resize', onResize)
})

onBeforeUnmount(() => {
  if (modalWatcher) modalWatcher.disconnect()
  if (unsubscribe) unsubscribe()
  window.removeEventListener('keydown', onKeydown, true)
  document.removeEventListener('pointerdown', onPointerDown, true)
  window.removeEventListener('scroll', onScroll, true)
  window.removeEventListener('resize', onResize)
})
</script>

<style>
/* Not scoped: it is teleported to body. */
.app-tooltip-probe {
  position: fixed;
  inset: 0;
  padding: var(--safe-top) var(--safe-right) var(--safe-bottom) var(--safe-left);
  visibility: hidden;
  pointer-events: none;
}

.app-tooltip {
  position: fixed;
  top: 0;
  left: 0;
  box-sizing: border-box;
  width: max-content;
  max-width: min(20rem, calc(100vw - 1rem - var(--safe-left) - var(--safe-right)));
  padding: 0.5rem 0.65rem;
  background: var(--bg-tertiary);
  color: var(--text-secondary);
  border: 1px solid var(--border-color);
  border-radius: 8px;
  box-shadow: 0 4px 14px var(--shadow-md, rgba(0, 0, 0, 0.2));
  font-size: 0.8rem;
  line-height: 1.4;
  overflow-wrap: anywhere;
  /* Unseen until it has been measured and placed, and never in the way of a pointer that is only hovering */
  visibility: hidden;
  pointer-events: none;
  outline: none;
}

.app-tooltip.placed {
  visibility: visible;
}

.app-tooltip.pinned {
  pointer-events: auto;
  max-height: calc(100vh - 2rem - var(--safe-top) - var(--safe-bottom));
  overflow-y: auto;
}

.app-tooltip-title {
  color: var(--text-primary);
  font-weight: 600;
}

.app-tooltip-row {
  display: flex;
  align-items: baseline;
  gap: 0.4rem;
  margin-top: 0.1rem;
}

.app-tooltip-title + .app-tooltip-row {
  margin-top: 0.25rem;
}

.app-tooltip-swatch {
  flex: none;
  width: 0.65rem;
  height: 0.65rem;
  border-radius: 2px;
  transform: translateY(0.05rem);
}

.app-tooltip-close {
  position: absolute;
  top: 0;
  right: 0;
  width: 32px;
  height: 32px;
  display: flex;
  align-items: center;
  justify-content: center;
  padding: 0;
  background: transparent;
  color: var(--text-secondary);
  border: none;
  border-radius: 0 8px 0 8px;
  font-size: 1.4rem;
  line-height: 1;
  cursor: pointer;
}

.app-tooltip-close:hover {
  color: var(--text-primary);
  background: var(--hover-bg, transparent);
}

.app-tooltip-close:focus-visible {
  outline: 2px solid var(--color-primary);
  outline-offset: -2px;
}

/* Room for the close button: the first line must not run under it */
.app-tooltip.pinned > .app-tooltip-title,
.app-tooltip.pinned > .app-tooltip-close + .app-tooltip-row {
  padding-right: 1.5rem;
}
</style>
