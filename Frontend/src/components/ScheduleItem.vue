<template>
  <div
    class="schedule-item"
    :class="{
      'is-active': isActive,
      'is-active-heating': isActive && heatingActive,
      'is-active-off': isActive && !heatingActive,
      'condition-unmet': greyedReason !== null
    }"
    :title="greyedReason ?? undefined"
    @click="handleEdit"
  >
    <div class="active-indicator" v-if="isActive" v-tip.stop="'Currently active schedule'">
      <div class="pulse-dot"></div>
    </div>
    <div class="schedule-info">
      <div class="schedule-primary">
        <div class="schedule-time">
          <svg width="16" height="16" viewBox="0 0 16 16" fill="currentColor" class="icon">
            <path d="M8 0a8 8 0 100 16A8 8 0 008 0zm0 14.5a6.5 6.5 0 110-13 6.5 6.5 0 010 13z"/>
            <path d="M8 3v5l3.5 2-.75 1.25L6.5 8.5V3H8z"/>
          </svg>
          <span class="time-value">{{ formatTimeDisplay(schedule.time) }}</span>
        </div>

        <div class="schedule-temp">
          <svg width="16" height="16" viewBox="0 0 16 16" fill="currentColor" class="icon">
            <path d="M6 2a2 2 0 012-2 2 2 0 012 2v7.5a3.5 3.5 0 11-4 0V2zm2-1a1 1 0 00-1 1v8a1 1 0 00.5.866 2.5 2.5 0 102.5 0A1 1 0 0010 10V2a1 1 0 00-1-1z"/>
          </svg>
          <span class="temp-value">{{ formatTempWithUnit(schedule.temperature) }}</span>
        </div>
      </div>

      <div class="schedule-meta">
        <div class="schedule-days">
          <svg width="16" height="16" viewBox="0 0 16 16" fill="currentColor" class="icon">
            <path d="M3.5 0a.5.5 0 01.5.5V1h8V.5a.5.5 0 011 0V1h1a2 2 0 012 2v11a2 2 0 01-2 2H2a2 2 0 01-2-2V3a2 2 0 012-2h1V.5a.5.5 0 01.5-.5zM2 2a1 1 0 00-1 1v1h14V3a1 1 0 00-1-1H2zm13 3H1v9a1 1 0 001 1h12a1 1 0 001-1V5z"/>
          </svg>
          <span class="days-value">{{ daysText }}</span>
        </div>
        <div class="schedule-conditions" v-if="conditionsText">
          <svg width="16" height="16" viewBox="0 0 16 16" fill="currentColor" class="icon">
            <path d="M8 0a8 8 0 100 16A8 8 0 008 0zM7 4h2v5H7V4zm0 6h2v2H7v-2z"/>
          </svg>
          <span class="conditions-value">{{ conditionsText }}</span>
        </div>
      </div>

      <!-- What "occupied" means for this room, for a track that depends on it (owner, 2026-10-21). -->
      <div v-if="hasRoomCondition" class="occupancy-detail">
        <template v-if="occupancyDetectors.length">
          <span class="occupancy-lead">Occupied while any is on:</span>
          <span v-for="detector in occupancyDetectors" :key="detector.id" class="detector" :class="{ on: detector.active }"
                :title="detector.active ? 'On now' : 'Off now'">
            <span class="detector-dot" aria-hidden="true"></span>{{ detector.label }}<span class="visually-hidden">{{ detector.active ? ' (on now)' : ' (off now)' }}</span>
          </span>
        </template>
        <span v-else class="occupancy-lead">Nothing can tell whether this room is occupied, so it never counts as occupied.</span>
      </div>

      <p v-if="waitingForOccupancy" class="waiting-note">
        Due now, but not running: {{ waitingReason }}
      </p>
    </div>

    <div class="schedule-actions">
      <button class="action-btn edit-btn" @click.stop="handleEdit" title="Edit">
        <svg width="16" height="16" viewBox="0 0 16 16" fill="currentColor">
          <path d="M12.146.146a.5.5 0 01.708 0l3 3a.5.5 0 010 .708l-10 10a.5.5 0 01-.168.11l-5 2a.5.5 0 01-.65-.65l2-5a.5.5 0 01.11-.168l10-10zM11.207 2.5L13.5 4.793 14.793 3.5 12.5 1.207 11.207 2.5zm1.586 2.793L10.5 3 1.293 12.207l-.834 2.084 2.084-.834L12.793 5.293z"/>
        </svg>
      </button>
      <button class="action-btn delete-btn" @click.stop="handleDelete" title="Delete">
        <svg width="16" height="16" viewBox="0 0 16 16" fill="currentColor">
          <path d="M5.5 5.5A.5.5 0 016 6v6a.5.5 0 01-1 0V6a.5.5 0 01.5-.5zm2.5 0a.5.5 0 01.5.5v6a.5.5 0 01-1 0V6a.5.5 0 01.5-.5zm3 .5a.5.5 0 00-1 0v6a.5.5 0 001 0V6z"/>
          <path fill-rule="evenodd" d="M14.5 3a1 1 0 01-1 1H13v9a2 2 0 01-2 2H5a2 2 0 01-2-2V4h-.5a1 1 0 01-1-1V2a1 1 0 011-1H6a1 1 0 011-1h2a1 1 0 011 1h3.5a1 1 0 011 1v1zM4.118 4L4 4.059V13a1 1 0 001 1h6a1 1 0 001-1V4.059L11.882 4H4.118zM2.5 3V2h11v1h-11z"/>
        </svg>
      </button>
    </div>
  </div>
</template>

<script setup>
import { computed } from 'vue'
import { useFormatting } from '../composables/useFormatting.js'
import { roomConditionMet } from '../utils/zoneOccupancy.js'
import { runsOn } from '../utils/trackDays.js'
import { useToday } from '../composables/useToday.js'

const { formatTempWithUnit, formatTimeDisplay, formatConditions, formatDays } = useFormatting()

const props = defineProps({
  schedule: {
    type: Object,
    required: true
  },
  isActive: {
    type: Boolean,
    default: false
  },
  heatingActive: {
    type: Boolean,
    default: false
  },
  // The zone's presence detectors with whether each is on now ({ id, label, active }, utils/zoneOccupancy.js).
  occupancyDetectors: {
    type: Array,
    default: () => []
  },
  // True when the app says this track would be running now but for its room-occupancy condition.
  waitingForOccupancy: {
    type: Boolean,
    default: false
  }
})

// Flags 4 (room in use) and 8 (room not in use); 1 and 2 are the house's Home/Away mode, shown by the header.
const hasRoomCondition = computed(() => ((props.schedule.conditions ?? 0) & 12) !== 0)

// Greyed out, but still opening the editor, while the track cannot run now (owner, 2026-10-21): it is not set for
// today, or its room-occupancy condition is not met. Never the active track: the app is running it (just after
// midnight that can be yesterday's last track, carried over). The reason is the tooltip; "not today" comes first.
const { today } = useToday()
const greyedReason = computed(() => {
  if (props.isActive) return null
  if (!runsOn(props.schedule.days, today.value)) return `Not today (${daysText.value})`
  if (roomConditionMet(props.schedule.conditions, props.occupancyDetectors) === false) {
    return ((props.schedule.conditions ?? 0) & 4) !== 0
      ? 'Not running: the room is not occupied right now'
      : 'Not running: the room is occupied right now'
  }
  return null
})

const waitingReason = computed(() => {
  const conditions = props.schedule.conditions ?? 0
  if (conditions & 4) {
    return props.occupancyDetectors.length
      ? 'the room is not occupied (none of the above is on).'
      : 'nothing can tell whether the room is occupied.'
  }
  if (conditions & 8) return 'the room is occupied.'
  return 'its occupancy condition is not met.'
})

const conditionsText = computed(() => {
  return formatConditions(props.schedule.conditions)
})

const daysText = computed(() => {
  return formatDays(props.schedule.days)
})

const emit = defineEmits(['edit', 'delete'])

const handleEdit = () => {
  emit('edit', props.schedule)
}

const handleDelete = () => {
  emit('delete', props.schedule.id)
}
</script>

<style scoped>
.schedule-item {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 1rem;
  background-color: var(--bg-tertiary);
  border-radius: 6px;
  border: 1px solid var(--border-color);
  transition: all 0.2s;
  position: relative;
  cursor: pointer;
}

.schedule-item:hover {
  border-color: var(--color-primary);
}

/* Not set for today, or its room-occupancy condition is not met right now: faded, but still clickable and editable.
   The note saying why a due track is not running stays at full strength. */
.schedule-item.condition-unmet .schedule-primary,
.schedule-item.condition-unmet .schedule-meta,
.schedule-item.condition-unmet .occupancy-detail,
.schedule-item.condition-unmet .schedule-actions {
  opacity: 0.5;
  transition: opacity 0.2s;
}

.schedule-item.condition-unmet:hover .schedule-primary,
.schedule-item.condition-unmet:hover .schedule-meta,
.schedule-item.condition-unmet:hover .occupancy-detail,
.schedule-item.condition-unmet:hover .schedule-actions {
  opacity: 0.8;
}

.schedule-item.is-active {
  /* Active indicator is shown via the pulse dot only */
}

.schedule-item.is-active-heating {
  background: linear-gradient(135deg, rgba(243, 156, 18, 0.1) 0%, rgba(230, 126, 34, 0.1) 100%);
  border: 2px solid #f39c12;
}

.schedule-item.is-active-off {
  background: linear-gradient(135deg, rgba(39, 174, 96, 0.1) 0%, rgba(46, 204, 113, 0.1) 100%);
  border: 2px solid #27ae60;
}

.active-indicator {
  position: absolute;
  left: 0.5rem;
  top: 50%;
  transform: translateY(-50%);
}

.pulse-dot {
  width: 8px;
  height: 8px;
  background-color: var(--color-primary);
  border-radius: 50%;
  position: relative;
  animation: pulse 2s ease-in-out infinite;
}

.pulse-dot::before {
  content: '';
  position: absolute;
  width: 100%;
  height: 100%;
  background-color: var(--color-primary);
  border-radius: 50%;
  animation: pulse-ring 2s ease-in-out infinite;
}

@keyframes pulse {
  0%, 100% {
    opacity: 1;
  }
  50% {
    opacity: 0.6;
  }
}

@keyframes pulse-ring {
  0% {
    transform: scale(1);
    opacity: 1;
  }
  100% {
    transform: scale(2.5);
    opacity: 0;
  }
}

.schedule-info {
  display: flex;
  flex-direction: column;
  gap: 0.5rem;
  flex: 1;
  margin-left: 1rem;
}

.schedule-primary {
  display: flex;
  align-items: center;
  gap: 1.5rem;
}

.schedule-time,
.schedule-temp,
.schedule-days,
.schedule-conditions {
  display: flex;
  align-items: center;
  gap: 0.5rem;
  font-size: 0.9rem;
}

.schedule-meta {
  display: flex;
  flex-direction: column;
  gap: 0.25rem;
}

.icon {
  color: var(--icon-color);
  flex-shrink: 0;
}

.time-value {
  font-weight: 600;
  color: var(--text-primary);
}

.temp-value {
  font-weight: 500;
  color: var(--color-danger);
}

.days-value {
  color: var(--text-primary);
  font-weight: 500;
}

.conditions-value {
  color: var(--text-secondary);
}

.occupancy-detail {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 0.25rem 0.5rem;
  margin-top: 0.4rem;
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.occupancy-lead {
  margin-right: 0.1rem;
}

.detector {
  display: inline-flex;
  align-items: center;
  gap: 0.3rem;
  padding: 0.1rem 0.45rem;
  border: 1px solid var(--border-color);
  border-radius: 999px;
  color: var(--text-primary);
}

.detector-dot {
  width: 7px;
  height: 7px;
  border-radius: 50%;
  background: var(--border-color);
  flex-shrink: 0;
}

.detector.on .detector-dot {
  background: var(--color-success, #27ae60);
}

.waiting-note {
  margin: 0.5rem 0 0;
  padding: 0.35rem 0.6rem;
  border-left: 3px solid var(--color-warning, #f39c12);
  background: var(--bg-secondary);
  border-radius: 4px;
  font-size: 0.8rem;
  color: var(--text-primary);
}

.visually-hidden {
  position: absolute;
  width: 1px;
  height: 1px;
  overflow: hidden;
  clip: rect(0 0 0 0);
  white-space: nowrap;
}

.schedule-actions {
  display: flex;
  gap: 0.5rem;
}

.action-btn {
  background: none;
  border: none;
  cursor: pointer;
  padding: 0.5rem;
  border-radius: 4px;
  display: flex;
  align-items: center;
  justify-content: center;
  transition: all 0.2s;
}

.edit-btn {
  color: var(--color-primary);
}

.edit-btn:hover {
  background-color: var(--hover-bg);
}

.delete-btn {
  color: var(--color-danger);
}

.delete-btn:hover {
  background-color: var(--hover-bg);
}

.action-btn:active {
  transform: scale(0.95);
}

@media (max-width: 600px) {
  .schedule-item {
    padding: 0.75rem;
  }

  .schedule-info {
    font-size: 0.85rem;
  }

  .action-btn {
    padding: 0.4rem;
  }
}
</style>
