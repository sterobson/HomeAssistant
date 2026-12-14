<template>
  <button
    type="button"
    class="boost-btn"
    :class="{ active: summary.active, waiting: summary.count > 0 && !summary.active, warned: !!summary.warning, 'has-detail': !!summary.detail }"
    :aria-label="ariaLabel"
    :title="summary.title"
    data-testid="boost-button"
    @click="emit('open')"
  >
    <svg class="boost-icon" width="14" height="14" viewBox="0 0 16 16" fill="currentColor" aria-hidden="true">
      <path d="M9.2 1 3 9h4l-1 6 7-9H9l.2-5z" />
    </svg>
    <span class="boost-word">Boost</span>
    <span v-if="summary.detail" class="boost-detail boost-detail-full" data-testid="boost-detail">{{ summary.detail }}</span>
    <span v-if="summary.others > 0" class="boost-more" data-testid="boost-more">+{{ summary.others }}</span>
    <span v-if="summary.count > 0" class="boost-count" aria-hidden="true" data-testid="boost-count">{{ summary.count }}</span>
    <span v-if="summary.warning" class="boost-warn" aria-hidden="true" data-testid="boost-warning">!</span>
  </button>
</template>

<script setup>
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { useDeviceSettings } from '../composables/useDeviceSettings.js'
import { useFormatting } from '../composables/useFormatting.js'
import { boostButtonSummary } from '../utils/batteryOverrides.js'

// The battery page's one boost control (owner, 2026-12-02: "a single boost button that doesn't cause any more vertical space"). It sits
// in the date row and opens the boost modal. What is in force shows on the button itself, truncated on a phone with the whole
// story in its tooltip; a "!" says a boost would replace an Axle export event (the modal says which, before anything is saved).
const props = defineProps({
  // The Axle events as the page holds them (utils/vppEvents.js normalised), to warn that one would be replaced
  vppEvents: { type: Array, default: () => [] }
})

const emit = defineEmits(['open'])

const { batteryBoosts, loadSettings } = useDeviceSettings()
const { formatTimeDisplay } = useFormatting()

const now = ref(new Date())
let timer = null

onMounted(async () => {
  timer = setInterval(() => { now.value = new Date() }, 30000)
  await loadSettings()
})

onUnmounted(() => clearInterval(timer))

// The clock above lags by up to half a minute: when the boosts change, bring it up to date, or a boost that started now would show as "later"
watch(batteryBoosts, () => { now.value = new Date() })

const summary = computed(() => boostButtonSummary(batteryBoosts.value, props.vppEvents, now.value, formatTimeDisplay))

// The visible text is cut short on a phone, so a screen reader gets the whole of it
const ariaLabel = computed(() => (summary.value.count > 0 ? `Battery boost. ${summary.value.title.replace(/\n/g, '. ')}` : 'Battery boost'))
</script>

<style scoped>
.boost-btn {
  position: relative;
  display: inline-flex;
  align-items: center;
  gap: 0.35rem;
  min-width: 0;
  max-width: 100%;
  padding: 0.4rem 0.7rem;
  background: var(--bg-tertiary);
  color: var(--color-primary);
  border: 1px solid var(--border-color);
  border-radius: 8px;
  font-size: 0.9rem;
  font-weight: 600;
  line-height: 1;
  cursor: pointer;
  transition: background 0.15s, border-color 0.15s, color 0.15s;
}

.boost-btn:hover {
  background: var(--color-primary);
  color: var(--text-header);
  border-color: var(--color-primary);
}

.boost-btn:hover .boost-detail {
  color: inherit;
}

.boost-btn.active {
  border-color: #16a085;
  color: var(--text-primary);
}

.boost-btn.waiting {
  border-style: dashed;
  color: var(--text-primary);
}

.boost-btn.active .boost-icon {
  color: #16a085;
}

.boost-icon {
  flex: 0 0 auto;
}

.boost-word {
  flex: 0 0 auto;
}

.boost-detail {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-weight: 500;
  color: var(--text-secondary);
}

.boost-more {
  flex: 0 0 auto;
  font-weight: 600;
  color: var(--text-secondary);
}

.boost-count {
  display: none;
}

/* A phone has room for an icon and a number, not words (a clipped word reads worse than none): the lightning bolt says what this is and a count says how many are set, with the
   whole of it in the tooltip and the screen-reader label. The orange "!" still sits on the corner. */
@media (max-width: 600px) {
  .boost-detail,
  .boost-more {
    display: none;
  }

  .boost-count {
    display: inline;
    font-weight: 700;
    color: var(--text-primary);
  }

  .boost-btn {
    padding: 0.4rem 0.5rem;
    gap: 0.3rem;
  }

  .boost-btn.has-detail .boost-word {
    display: none;
  }
}

/* A badge on the corner, so it takes no room from the text */
.boost-warn {
  position: absolute;
  top: -6px;
  right: -6px;
  width: 1rem;
  height: 1rem;
  border-radius: 50%;
  background: var(--color-warning, #f39c12);
  color: #fff;
  font-size: 0.7rem;
  font-weight: 700;
  display: inline-flex;
  align-items: center;
  justify-content: center;
}
</style>
