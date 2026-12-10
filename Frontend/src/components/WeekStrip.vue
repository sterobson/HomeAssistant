<template>
  <router-link v-if="cells.length > 0" to="/battery" class="week-strip" :aria-label="`This week's battery predictions. ${weatherPlaceLabel(weather)}`">
    <div class="week-heading">
      <h2 class="week-title">This week</h2>
      <span class="week-place">{{ weatherPlaceLabel(weather) }}</span>
    </div>
    <div class="week-cells">
      <div v-for="cell in cells" :key="cell.key" :class="['week-cell', { 'week-cell-today': cell.partial }]">
        <span class="week-day">{{ cell.label }}</span>
        <svg class="week-icon" :class="`week-icon-${cell.icon}`" width="26" height="26" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" role="img" :aria-label="iconLabel(cell.icon)">
          <template v-if="cell.icon === 'sun'">
            <circle cx="12" cy="12" r="4" />
            <path d="M12 2v2M12 20v2M4.9 4.9l1.4 1.4M17.7 17.7l1.4 1.4M2 12h2M20 12h2M4.9 19.1l1.4-1.4M17.7 6.3l1.4-1.4" />
          </template>
          <template v-else-if="cell.icon === 'partly'">
            <circle cx="9" cy="8" r="3" />
            <path d="M9 1.5v1M2.5 8h1M4.4 3.4l.7.7M13.6 3.4l-.7.7" />
            <path d="M7 20h10a4 4 0 0 0 .5-7.97A5 5 0 0 0 8 13a3.5 3.5 0 0 0-1 7z" />
          </template>
          <path v-else d="M7 19h10a4 4 0 0 0 .5-7.97A5.5 5.5 0 0 0 7 10.5 4.25 4.25 0 0 0 7 19z" />
        </svg>
        <span class="week-solar">{{ cell.solarKwh.toFixed(1) }} kWh</span>
        <span :class="['week-cost', cell.costPence < 0 ? 'week-income' : 'week-spend']">{{ costText(cell.costPence) }}</span>
        <span v-if="cell.vpp" class="week-vpp" title="VPP event" aria-label="VPP event"></span>
        <span v-else class="week-vpp week-vpp-none" aria-hidden="true"></span>
      </div>
    </div>
    <p class="week-note">Predicted solar and net cost. Dot: a VPP event.</p>
  </router-link>
</template>

<script setup>
import { computed, onMounted, ref } from 'vue'
import { batteryApi } from '../services/batteryApi.js'
import { batteryPlanApi } from '../services/batteryPlanApi.js'
import { getHouseId } from '../utils/cookies.js'
import { dailyProjectionTotals, normaliseProjection, weekStrip } from '../utils/projection.js'
import { normaliseVppEvents, vppEventsPageRange } from '../utils/vppEvents.js'
import { normaliseWeatherPlace, weatherPlaceLabel } from '../utils/weatherPlace.js'

// "This week" on the landing page (owner, 2026-12-02): the next 7 days at a glance, from the same projection as the
// battery page. Quiet when there is no house ID or no projection yet; tapping it opens the battery page.
const cells = ref([])
// Where the forecast behind the icons was for: this is where the owner looks at the weather (utils/weatherPlace.js)
const weather = ref(null)

const ICON_LABELS = { sun: 'Sunny', partly: 'Partly sunny', cloud: 'Cloudy' }
const iconLabel = icon => ICON_LABELS[icon] || ''

function costText(pence) {
  const pounds = Math.abs(pence) / 100
  return pence < 0 ? `+£${pounds.toFixed(2)}` : `£${pounds.toFixed(2)}`
}

const hasHouse = computed(() => !!getHouseId())

onMounted(async () => {
  if (!hasHouse.value) return
  const now = new Date()
  try {
    const range = vppEventsPageRange(`${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, '0')}-${String(now.getDate()).padStart(2, '0')}`, now)
    const [plan, events] = await Promise.all([
      batteryPlanApi.getPlan(),
      batteryApi.getVppEvents(range.from, range.to).catch(() => ({ events: [] }))
    ])
    const projection = normaliseProjection(plan)
    weather.value = normaliseWeatherPlace(plan)
    cells.value = weekStrip(dailyProjectionTotals(projection, now), normaliseVppEvents(events && events.events))
  } catch {
    // Nothing to show; the landing page works without it
  }
})
</script>

<style scoped>
.week-strip {
  display: block;
  margin-top: 1rem;
  padding: 0.9rem 0.75rem 0.7rem;
  background: var(--bg-secondary);
  border: 1px solid var(--border-color);
  border-radius: 12px;
  color: var(--text-primary);
  text-decoration: none;
}

/* The place drops under the title when the two do not fit side by side */
.week-heading {
  display: flex;
  flex-wrap: wrap;
  align-items: baseline;
  gap: 0 0.6rem;
  margin: 0 0.25rem 0.5rem;
}

.week-title {
  margin: 0;
  font-size: 1rem;
  font-weight: 600;
}

.week-place {
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.week-cells {
  display: grid;
  grid-template-columns: repeat(8, minmax(0, 1fr));
  gap: 0.25rem;
}

.week-cell {
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 0.2rem;
  padding: 0.35rem 0.1rem;
  border-radius: 8px;
  font-size: 0.7rem;
  text-align: center;
}

.week-cell-today {
  background: var(--bg-tertiary);
}

.week-day {
  font-weight: 600;
  color: var(--text-secondary);
  white-space: nowrap;
}

.week-icon-sun {
  color: #f1c40f;
}

.week-icon-partly {
  color: #e6b422;
}

.week-icon-cloud {
  color: var(--text-secondary);
}

.week-solar {
  color: var(--text-secondary);
  white-space: nowrap;
}

.week-spend {
  color: #e74c3c;
  white-space: nowrap;
}

.week-income {
  color: #27ae60;
  white-space: nowrap;
}

.week-vpp {
  width: 8px;
  height: 8px;
  border-radius: 50%;
  background: var(--color-warning, #f39c12);
}

.week-vpp-none {
  background: transparent;
}

.week-note {
  margin: 0.4rem 0 0 0.25rem;
  font-size: 0.7rem;
  color: var(--text-secondary);
}

@media (max-width: 600px) {
  .week-cells {
    gap: 0.1rem;
  }

  .week-cell {
    font-size: 0.6rem;
  }

  .week-icon {
    width: 20px;
    height: 20px;
  }
}
</style>
