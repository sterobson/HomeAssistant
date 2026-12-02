<template>
  <div class="status-view">
    <!-- The headline: the worst level, in words, with when the site last asked -->
    <section class="summary" :class="`summary--${summary.level}`" aria-live="polite">
      <span class="summary-dot" :class="`dot--${summary.level}`" aria-hidden="true"></span>
      <div class="summary-text">
        <h2>{{ summary.text }}</h2>
        <p v-if="fetchedAt">Checked {{ checkedAgo }}</p>
        <p v-else-if="!houseId">Choose a house to see its status.</p>
        <p v-else>Asking the house…</p>
      </div>
      <button class="refresh-btn" :disabled="loading" @click="refresh({ force: true })">
        {{ loading ? 'Checking…' : 'Check now' }}
      </button>
    </section>

    <template v-if="rows.length > 0">
      <section v-for="group in groups" :key="group.name" class="group">
        <h3>{{ group.name }}</h3>
        <ul class="rows">
          <li v-for="item in group.rows" :key="item.id" class="row" :class="`row--${item.level}`" :data-row="item.id" :data-level="item.level">
            <span class="row-dot" :class="`dot--${item.level}`" aria-hidden="true"></span>
            <div class="row-body">
              <div class="row-head">
                <span class="row-title">{{ item.title }}</span>
                <span class="row-level" :class="`level--${item.level}`">{{ levelWord(item.level) }}</span>
              </div>
              <p class="row-text">{{ item.text }}</p>
              <p v-if="item.detail" class="row-detail">{{ item.detail }}</p>
              <router-link v-if="item.link && item.link.to" :to="item.link.to" class="row-link">{{ item.link.label }}</router-link>
              <button v-else-if="item.link && item.link.menu" class="row-link row-link--button" @click="openMenu(item.link.menu)">{{ item.link.label }}</button>
            </div>
          </li>
        </ul>
      </section>
    </template>

    <p class="footnote">
      Grey rows are not reported: an older house app may not send that yet, or the site could not ask. They are never
      counted as broken. The red dot on the menu shows when anything here is red.
    </p>
  </div>
</template>

<script setup>
import { computed, onMounted, onUnmounted, watch } from 'vue'
import { useHealth } from '../composables/useHealth.js'
import { useAppUpdate } from '../composables/useAppUpdate.js'
import { useSignalR } from '../composables/useSignalR.js'
import { getHouseId } from '../utils/cookies.js'
import { LEVEL, formatAgo } from '../utils/health.js'

const houseId = getHouseId()
const { rows, summary, fetchedAt, now, loading, refresh, start } = useHealth()
const { runningReportedAt } = useAppUpdate()

const GROUP_ORDER = ['System', 'Data', 'Battery', 'Heating']

const groups = computed(() =>
  GROUP_ORDER
    .map(name => ({ name, rows: rows.value.filter(item => item.group === name) }))
    .filter(group => group.rows.length > 0)
)

const checkedAgo = computed(() => formatAgo(now.value.getTime() - fetchedAt.value.getTime()))

const LEVEL_WORDS = {
  [LEVEL.OK]: 'Working',
  [LEVEL.WARN]: 'Needs a look',
  [LEVEL.BAD]: 'Broken',
  [LEVEL.UNKNOWN]: 'Not reported'
}
const levelWord = (level) => LEVEL_WORDS[level] ?? ''

// A link that opens the settings menu at a section (the menu owns its own open state).
function openMenu(section) {
  window.dispatchEvent(new CustomEvent('open-settings-menu', { detail: { section } }))
}

// What each event means for this page: any of them can change a row, so each simply asks again (refresh skips a burst).
const EVENTS = [
  'room-states-changed',
  'battery-plan-changed',
  'battery-pricing-changed',
  'battery-state-changed',
  'energy-history-changed',
  'axle-status-changed',
  'vpp-events-changed',
  'device-settings-changed'
]

const signalR = houseId ? useSignalR(houseId) : null

const onVisible = () => {
  if (document.visibilityState !== 'visible') return
  // A phone that slept has lost its connection and missed events: reconnect, then ask again.
  if (signalR) signalR.ensureConnected().catch(() => {})
  refresh({ force: true })
}

onMounted(async () => {
  start()
  refresh()
  document.addEventListener('visibilitychange', onVisible)
  if (signalR) {
    await signalR.connect()
    EVENTS.forEach(name => signalR.on(name, () => refresh()))
  }
})

onUnmounted(() => {
  document.removeEventListener('visibilitychange', onVisible)
  // Only this page's events: the settings menu owns 'version-report' on the same connection, which stays up.
  if (signalR) EVENTS.forEach(name => signalR.off(name))
})

// The house app's version report arrives through the settings menu's own listener, which updates this; ask again.
watch(runningReportedAt, () => refresh())
</script>

<style scoped>
.status-view {
  max-width: 720px;
  margin: 0 auto;
  padding: 1rem 0 2rem;
  display: flex;
  flex-direction: column;
  gap: 1.25rem;
}

.summary {
  display: flex;
  align-items: center;
  gap: 0.9rem;
  padding: 1rem 1.1rem;
  background: var(--bg-secondary);
  border: 1px solid var(--border-color);
  border-left-width: 6px;
  border-radius: 12px;
}

.summary--ok { border-left-color: var(--color-success); }
.summary--warn { border-left-color: var(--color-warning); }
.summary--bad { border-left-color: var(--color-danger); }
.summary--unknown { border-left-color: var(--text-tertiary); }

.summary-text { flex: 1; min-width: 0; }
.summary-text h2 { margin: 0; font-size: 1.2rem; color: var(--text-primary); }
.summary-text p { margin: 0.15rem 0 0; font-size: 0.85rem; color: var(--text-secondary); }

.refresh-btn {
  flex-shrink: 0;
  padding: 0.5rem 0.9rem;
  border: 1px solid var(--border-color);
  border-radius: 8px;
  background: var(--bg-tertiary);
  color: var(--text-primary);
  font: inherit;
  font-size: 0.85rem;
  cursor: pointer;
}
.refresh-btn:disabled { opacity: 0.6; cursor: default; }

.dot--ok { background: var(--color-success); }
.dot--warn { background: var(--color-warning); }
.dot--bad { background: var(--color-danger); }
.dot--unknown { background: var(--text-tertiary); }

.summary-dot, .row-dot {
  flex-shrink: 0;
  border-radius: 50%;
}
.summary-dot { width: 18px; height: 18px; }
.row-dot { width: 12px; height: 12px; margin-top: 0.35rem; }

.group h3 {
  margin: 0 0 0.5rem 0.25rem;
  font-size: 0.8rem;
  font-weight: 600;
  letter-spacing: 0.04em;
  text-transform: uppercase;
  color: var(--text-secondary);
}

.rows { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 0.5rem; }

.row {
  display: flex;
  gap: 0.75rem;
  padding: 0.8rem 1rem;
  background: var(--bg-secondary);
  border: 1px solid var(--border-color);
  border-radius: 10px;
}

.row-body { flex: 1; min-width: 0; }
.row-head { display: flex; align-items: baseline; justify-content: space-between; gap: 0.75rem; flex-wrap: wrap; }
.row-title { font-weight: 600; color: var(--text-primary); }

.row-level { font-size: 0.75rem; font-weight: 600; }
.level--ok { color: var(--color-success); }
.level--warn { color: var(--color-warning); }
.level--bad { color: var(--color-danger); }
.level--unknown { color: var(--text-tertiary); }

.row-text { margin: 0.2rem 0 0; font-size: 0.92rem; color: var(--text-primary); overflow-wrap: anywhere; }
.row-detail { margin: 0.25rem 0 0; font-size: 0.82rem; color: var(--text-secondary); overflow-wrap: anywhere; }

.row-link {
  display: inline-block;
  margin-top: 0.4rem;
  padding: 0;
  font: inherit;
  font-size: 0.82rem;
  color: var(--color-primary-hover);
  text-decoration: none;
}
.row-link:hover { text-decoration: underline; }
.row-link--button { background: none; border: 0; cursor: pointer; }

.row--bad { border-color: var(--color-danger); }

.footnote { margin: 0; font-size: 0.8rem; color: var(--text-tertiary); }

@media (max-width: 600px) {
  .summary { padding: 0.85rem; gap: 0.7rem; }
  .row { padding: 0.7rem 0.8rem; }
}
</style>
