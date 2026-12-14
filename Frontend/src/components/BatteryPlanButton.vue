<template>
  <button
    type="button"
    class="plan-btn"
    :class="{ active: summary.active, waiting: summary.count > 0 && !summary.active, warned: !!summary.warning }"
    :aria-label="ariaLabel"
    :title="summary.title"
    data-testid="plan-button"
    @click="emit('open')"
  >
    <svg class="plan-icon" width="14" height="14" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
      <rect x="2" y="3" width="12" height="11" rx="1.6" />
      <path d="M2 6.5h12M5 1.5v3M11 1.5v3M8 8.4v4M6 10.4h4" />
    </svg>
    <span v-if="summary.count === 0" class="plan-word" data-testid="plan-word">{{ PLAN_BUTTON_WORD }}</span>
    <span v-if="summary.detail" class="plan-detail" data-testid="plan-detail">{{ summary.detail }}</span>
    <span v-if="summary.others > 0" class="plan-more" data-testid="plan-more">+{{ summary.others }}</span>
    <span v-if="summary.count > 0" class="plan-count" aria-hidden="true" data-testid="plan-count">{{ summary.count }}</span>
    <span v-if="summary.warning" class="plan-warn" aria-hidden="true" data-testid="plan-warning">!</span>
  </button>
</template>

<script setup>
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { useDeviceSettings } from '../composables/useDeviceSettings.js'
import { useFormatting } from '../composables/useFormatting.js'
import { PLAN_BUTTON_WORD, PLAN_TITLE, planButtonSummary } from '../utils/batteryPlan.js'

// The battery page's one control for what the owner tells the battery (2026-12-14: planned usage and the battery actions are one button
// and one dialog), in the date row and, as the old Boost button was, with no row of its own. On a desktop it shows the first thing in
// force or waiting ("Oven 18:00", "Hold until 16:00") and "+N" for the rest, or "Plan" when nothing is set. A phone has room for no
// readable text, and a clipped fragment reads worse than none, so it shows the icon and a count (the word "Plan" with nothing set).
// A solid outline means something is in force, a dashed one that things are only to come, and an orange "!" on the corner that a
// battery action would replace an Axle export event. The whole of it is in the tooltip and the screen-reader label.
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

// The clock above lags by up to half a minute: when the list changes, bring it up to date, or one that started now would show as "later"
watch(batteryBoosts, () => { now.value = new Date() })

const summary = computed(() => planButtonSummary(batteryBoosts.value, props.vppEvents, now.value, formatTimeDisplay))

// The visible text is cut short or dropped on a phone, so a screen reader gets the whole of it
const ariaLabel = computed(() => (summary.value.count > 0 ? `${PLAN_TITLE}. ${summary.value.title.replace(/\n/g, '. ')}` : PLAN_TITLE))
</script>

<style scoped>
.plan-btn {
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

.plan-btn:hover {
  background: var(--color-primary);
  color: var(--text-header);
  border-color: var(--color-primary);
}

.plan-btn:hover .plan-detail,
.plan-btn:hover .plan-more,
.plan-btn:hover .plan-count {
  color: inherit;
}

.plan-btn.active {
  border-color: var(--color-primary);
  color: var(--text-primary);
}

.plan-btn.waiting {
  border-style: dashed;
  border-color: var(--color-primary);
  color: var(--text-primary);
}

.plan-btn.active .plan-icon,
.plan-btn.waiting .plan-icon {
  color: var(--color-primary);
}

.plan-icon {
  flex: 0 0 auto;
}

.plan-word {
  flex: 0 0 auto;
}

.plan-detail {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-weight: 500;
  color: var(--text-primary);
}

.plan-more {
  flex: 0 0 auto;
  font-weight: 600;
  color: var(--text-secondary);
}

.plan-count {
  display: none;
}

/* A phone has room for an icon and a number, not words (a clipped word reads worse than none): the count says how many are set */
@media (max-width: 600px) {
  .plan-detail,
  .plan-more {
    display: none;
  }

  .plan-count {
    display: inline;
    font-weight: 700;
    color: var(--text-primary);
  }

  .plan-btn {
    padding: 0.4rem 0.5rem;
    gap: 0.3rem;
  }
}

/* A badge on the corner, so it takes no room from the text */
.plan-warn {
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
