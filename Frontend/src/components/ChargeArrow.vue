<template>
  <span v-if="arrow" class="charge-arrow" role="img" :aria-label="label" :title="label" data-testid="charge-arrow">{{ arrow }}</span>
</template>

<script setup>
import { computed } from 'vue'
import { chargeArrow, chargeArrowLabel } from '../utils/batteryOverrides.js'

// The arrows that follow a battery action's name wherever the dialog shows one as markup (owner, 2026-12-14, 2026-12-15): up for an
// action that charges up to a level, down for one that discharges down to one, both for both, nothing for the rest. The mapping lives
// in utils/batteryOverrides.js; the plain characters are the page's own way of showing a direction (the energy table's sort arrows).
// Text built in code (the button's summary, the tooltip, the chart's labels) gets the same characters from kindText.
const props = defineProps({
  // A battery action (its ticks are read), or one of the old kinds as a string; planned usage has no arrow
  entry: { type: [Object, String], default: null }
})

const arrow = computed(() => chargeArrow(props.entry))
const label = computed(() => chargeArrowLabel(props.entry))
</script>

<style scoped>
.charge-arrow {
  margin-left: 0.2em;
  font-weight: 700;
}
</style>
