<template>
  <span v-if="arrow" class="charge-arrow" role="img" :aria-label="label" :title="label" data-testid="charge-arrow">{{ arrow }}</span>
</template>

<script setup>
import { computed } from 'vue'
import { chargeArrow, chargeArrowLabel } from '../utils/batteryOverrides.js'

// The arrow that follows a battery action's name wherever the dialog shows one as markup (owner, 2026-12-14): up for an action that
// raises the charge, down for one that lowers it, nothing for the rest. The mapping lives in utils/batteryOverrides.js; the plain
// characters are the page's own way of showing a direction (the energy table's sort arrows). Text built in code (the button's summary,
// the tooltip, the chart's labels) gets the same character from kindText.
const props = defineProps({
  // 'charge', 'discharge', 'hold', 'noExport' or 'usage'
  kind: { type: String, default: '' }
})

const arrow = computed(() => chargeArrow(props.kind))
const label = computed(() => chargeArrowLabel(props.kind))
</script>

<style scoped>
.charge-arrow {
  margin-left: 0.2em;
  font-weight: 700;
}
</style>
