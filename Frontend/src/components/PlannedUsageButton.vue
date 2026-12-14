<template>
  <button
    type="button"
    class="planned-btn"
    :class="{ active: summary.active, waiting: summary.count > 0 && !summary.active, 'has-detail': !!summary.detail }"
    :aria-label="ariaLabel"
    :title="summary.title"
    data-testid="planned-button"
    @click="emit('open')"
  >
    <svg class="planned-icon" width="14" height="14" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
      <rect x="2" y="3" width="12" height="11" rx="1.6" />
      <path d="M2 6.5h12M5 1.5v3M11 1.5v3M8 8.4v4M6 10.4h4" />
    </svg>
    <span class="planned-word">Planned usage</span>
    <span v-if="summary.detail" class="planned-detail planned-detail-full" data-testid="planned-detail">{{ summary.detail }}</span>
    <span v-if="summary.others > 0" class="planned-more" data-testid="planned-more">+{{ summary.others }}</span>
    <span v-if="summary.count > 0" class="planned-count" aria-hidden="true" data-testid="planned-count">{{ summary.count }}</span>
  </button>
</template>

<script setup>
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { useDeviceSettings } from '../composables/useDeviceSettings.js'
import { useFormatting } from '../composables/useFormatting.js'
import { plannedUsageButtonSummary } from '../utils/plannedUsage.js'

// The battery page's Planned usage control (owner, 2026-12-14), beside the Boost button in the date row and, like it, no row of its own.
// It opens the Planned usage dialog and shows what is planned on the button itself: "Planned usage Oven 18:00", "+N" for the rest, a
// solid outline while one is under way and a dashed one while they are only to come. On a phone the words go, as the Boost button's do:
// the calendar icon stays to say what this is, and the whole of it is in the tooltip and the screen-reader label.
const emit = defineEmits(['open'])

const { usageBoosts, loadSettings } = useDeviceSettings()
const { formatTimeDisplay } = useFormatting()

const now = ref(new Date())
let timer = null

onMounted(async () => {
  timer = setInterval(() => { now.value = new Date() }, 30000)
  await loadSettings()
})

onUnmounted(() => clearInterval(timer))

// The clock above lags by up to half a minute: when the entries change, bring it up to date, or one that started now would show as "later"
watch(usageBoosts, () => { now.value = new Date() })

const summary = computed(() => plannedUsageButtonSummary(usageBoosts.value, now.value, formatTimeDisplay))

const ariaLabel = computed(() => (summary.value.count > 0 ? `Planned usage. ${summary.value.title.replace(/\n/g, '. ')}` : 'Planned usage'))
</script>

<style scoped>
.planned-btn {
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

.planned-btn:hover {
  background: var(--color-primary);
  color: var(--text-header);
  border-color: var(--color-primary);
}

.planned-btn:hover .planned-detail,
.planned-btn:hover .planned-more {
  color: inherit;
}

.planned-btn.active {
  border-color: #e84393;
  color: var(--text-primary);
}

.planned-btn.waiting {
  border-style: dashed;
  border-color: #e84393;
  color: var(--text-primary);
}

.planned-btn.active .planned-icon,
.planned-btn.waiting .planned-icon {
  color: #e84393;
}

.planned-icon {
  flex: 0 0 auto;
}

.planned-word {
  flex: 0 0 auto;
}

.planned-detail {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-weight: 500;
  color: var(--text-secondary);
}

.planned-more {
  flex: 0 0 auto;
  font-weight: 600;
  color: var(--text-secondary);
}

.planned-count {
  display: none;
}

/* A phone has room for an icon and a number, not words (a clipped word reads worse than none): the words go whatever is planned, the calendar icon says what this is and a count
   says how many are planned, with the whole of it in the tooltip and the screen-reader label */
@media (max-width: 600px) {
  .planned-detail,
  .planned-more {
    display: none;
  }

  .planned-count {
    display: inline;
    font-weight: 700;
    color: var(--text-primary);
  }

  .planned-btn {
    padding: 0.4rem 0.5rem;
    gap: 0.3rem;
  }

  .planned-word {
    display: none;
  }
}
</style>
