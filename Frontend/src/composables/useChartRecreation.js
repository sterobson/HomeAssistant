import { ref } from 'vue'

/**
 * Lets the pixel-ratio guard replace a chart whose canvas has died (a 2D context that is lost and not restored can
 * never draw again, and only a new canvas element gets a new one). Not a singleton: one per chart component.
 *
 * Put `@chart-recreate="onChartRecreate"` on the element that holds the chart and `:key="chartKey"` on the vue-chartjs
 * component: the guard fires a bubbling `chart-recreate` at the canvas, this cancels it (telling the guard someone
 * handled it) and bumps the key, so Vue unmounts the chart (destroying it) and mounts a new one on a new canvas.
 */
export function useChartRecreation() {
  const chartKey = ref(0)
  function onChartRecreate(event) {
    event.preventDefault()
    chartKey.value += 1
  }
  return { chartKey, onChartRecreate }
}
