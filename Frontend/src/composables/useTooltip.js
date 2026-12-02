import { shallowRef } from 'vue'
import { createTooltipController } from '../utils/tooltipController.js'

// The app's one tooltip. Everything that wants to show one (the charts through utils/chartTooltip.js, the v-tip
// directive, a component calling `tooltips.show` itself) goes through this single controller, so only one is ever open.
// TooltipHost.vue, mounted once in App.vue, draws it. See "Tooltips" in Frontend/README.md.
export const tooltips = createTooltipController()

const state = shallowRef(tooltips.getState())
tooltips.subscribe(next => {
  state.value = next
})

/** The controller, and its state as a ref the host renders from. */
export function useTooltip() {
  return { tooltips, state }
}

/** A tooltip's content from plain lines: the first is the title when `withTitle`, the rest are rows. */
export function contentFromLines(lines, withTitle = false) {
  const list = (Array.isArray(lines) ? lines : [lines]).map(line => String(line)).filter(line => line !== '')
  if (withTitle && list.length > 0) return { title: list[0], rows: list.slice(1).map(text => ({ text })) }
  return { title: '', rows: list.map(text => ({ text })) }
}
