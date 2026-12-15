<template>
  <div class="zones-list-overlay" :style="{ zIndex }" @click.self="emit('cancel')">
    <div class="zones-list-modal">
      <div class="zones-list-header">
        <h3>Zones</h3>
        <button class="close-btn" @click="emit('cancel')">
          <svg width="20" height="20" viewBox="0 0 20 20" fill="currentColor">
            <path d="M4.646 4.646a.5.5 0 01.708 0L10 9.293l4.646-4.647a.5.5 0 01.708.708L10.707 10l4.647 4.646a.5.5 0 01-.708.708L10 10.707l-4.646 4.647a.5.5 0 01-.708-.708L9.293 10 4.646 5.354a.5.5 0 010-.708z"/>
          </svg>
        </button>
      </div>

      <div class="zones-list-body">
        <!-- What the battery does at times no zone covers (owner, 2026-12-02; the row form is from 2026-12-15): Auto, the
             default, aiming for a target and never going below a lower level, or the inverter's own self-use. It is the
             first row, always present, so a house with no drawn zones is never shown an empty list. Saved with the rules. -->
        <div
          class="default-row"
          :class="{ 'default-row-auto': behaviour === 'auto' }"
          data-testid="outside-zones"
        >
          <div class="default-row-head">
            <div class="zone-item-action">
              <span class="action-label" data-testid="outside-zones-title">{{ behaviour === 'auto' ? 'Auto (default)' : 'Self-use (default)' }}</span>
              <span class="rule-type">{{ behaviour === 'auto' ? 'Wherever no other zone covers' : "Wherever no other zone covers: the inverter's own self-use" }}</span>
            </div>
            <div class="zone-item-times">
              <span class="time-chip">All day</span>
            </div>
          </div>

          <div v-if="behaviour === 'auto'" class="default-levels">
            <label class="default-level">
              <span class="default-level-text">Target</span>
              <span class="outside-percent">
                <input
                  v-model="minDraft"
                  class="outside-percent-input"
                  type="number"
                  inputmode="numeric"
                  :min="MIN_PERCENT_RANGE.min"
                  :max="MIN_PERCENT_RANGE.max"
                  step="1"
                  aria-label="Target charge for Auto outside zones, in percent: what it aims to keep, which it may dip below when there is no alternative"
                  data-testid="outside-min-percent"
                  @change="commitMin"
                  @keydown.enter.prevent="commitMin"
                />
                <span aria-hidden="true">%</span>
              </span>
            </label>
            <label class="default-level">
              <span class="default-level-text">Never below</span>
              <span class="outside-percent">
                <input
                  v-model="neverBelowDraft"
                  class="outside-percent-input"
                  type="number"
                  inputmode="numeric"
                  :min="MIN_PERCENT_RANGE.min"
                  :max="MIN_PERCENT_RANGE.max"
                  step="1"
                  aria-label="Never below charge for Auto outside zones, in percent: the plan never goes lower, and under it the battery is charged from the grid"
                  data-testid="outside-never-below-percent"
                  @change="commitNeverBelow"
                  @keydown.enter.prevent="commitNeverBelow"
                />
                <span aria-hidden="true">%</span>
              </span>
            </label>
            <label class="default-level">
              <span class="default-level-text">Aim no higher than</span>
              <span class="outside-percent">
                <input
                  v-model="maxDraft"
                  class="outside-percent-input"
                  type="number"
                  inputmode="numeric"
                  :min="minPercent"
                  max="100"
                  step="1"
                  aria-label="Aim no higher than, for Auto outside zones, in percent: the plan aims for each day's highest charge to be at or under this by buying less beforehand. 100 is no limit."
                  data-testid="outside-max-percent"
                  @change="commitMax"
                  @keydown.enter.prevent="commitMax"
                />
                <span aria-hidden="true">%</span>
              </span>
            </label>
          </div>
          <p v-if="behaviour === 'auto'" class="default-help" data-testid="outside-max-description">{{ maxPercentDescription(maxPercent) }}</p>

          <label class="default-selfuse">
            <input
              type="checkbox"
              :checked="behaviour === 'selfUse'"
              data-testid="outside-self-use"
              @change="choose($event.target.checked ? 'selfUse' : 'auto')"
            />
            <span>Use the inverter's self-use instead</span>
          </label>
        </div>
        <p class="default-note">Zones you draw on the chart, or add here, override the default for their times.</p>

        <button
          v-for="item in items"
          :key="item.rule.id"
          class="zone-item"
          :class="['action-' + item.rule.action]"
          @click="emit('edit', item.rule.id)"
        >
          <div class="zone-item-action">
            <span class="action-label">{{ zoneActionLabel(item.rule) }}</span>
            <span class="rule-type">{{ describeRuleType(item.rule) }}</span>
          </div>
          <div class="zone-item-times">
            <div v-if="item.times.length > 0" class="time-list">
              <span v-for="(t, i) in item.times" :key="i" class="time-chip">{{ t }}</span>
            </div>
            <div v-else class="not-active">Not active today</div>
          </div>
        </button>
      </div>

      <!-- An Auto zone may cover manual zones, which the chart's click and drag cannot start, so it is added here:
           all day (00:00 to 00:00) by default, editable like any zone. -->
      <div class="zones-list-footer">
        <button type="button" class="add-auto-btn" @click="emit('add-auto')">Add auto zone</button>
      </div>
    </div>
  </div>
</template>

<script setup>
import { computed, ref, watch } from 'vue'
import { formatMinutesAsTime } from '../utils/time.js'
import { zoneActionLabel, clampAutoMinPercent, clampNeverBelowPercent, clampMaxPercent, maxPercentDescription, isOutsideZonesAuto, MIN_PERCENT_RANGE } from '../utils/batteryZones.js'

const props = defineProps({
  rules: {
    type: Array,
    required: true
  },
  // What happens at times no zone covers: { behaviour: 'auto' | 'selfUse', autoMinPercent, neverBelowPercent, maxPercent }
  outsideZones: {
    type: Object,
    default: () => ({ behaviour: 'auto', autoMinPercent: 20, neverBelowPercent: 15, maxPercent: 100 })
  },
  resolvedZones: {
    type: Array,
    default: () => []
  },
  zIndex: {
    type: Number,
    default: 1000
  }
})

const emit = defineEmits(['cancel', 'edit', 'add-auto', 'update-outside-zones'])

const behaviour = computed(() => (isOutsideZonesAuto(props.outsideZones) ? 'auto' : 'selfUse'))
const minPercent = computed(() => clampAutoMinPercent(props.outsideZones && props.outsideZones.autoMinPercent))
const neverBelowPercent = computed(() => clampNeverBelowPercent(props.outsideZones && props.outsideZones.neverBelowPercent))
// "Aim no higher than": never under the target, 100 is no limit
const maxPercent = computed(() => clampMaxPercent(props.outsideZones && props.outsideZones.maxPercent, minPercent.value))

// The numbers being typed, committed on change or Enter; an empty or out-of-range entry snaps back into range
const minDraft = ref(minPercent.value)
watch(minPercent, value => { minDraft.value = value })
const neverBelowDraft = ref(neverBelowPercent.value)
watch(neverBelowPercent, value => { neverBelowDraft.value = value })
const maxDraft = ref(maxPercent.value)
watch(maxPercent, value => { maxDraft.value = value })

function levels(overrides) {
  return { behaviour: 'auto', autoMinPercent: minPercent.value, neverBelowPercent: neverBelowPercent.value, maxPercent: maxPercent.value, ...overrides }
}

function choose(next) {
  if (next === behaviour.value) return
  emit('update-outside-zones', levels({ behaviour: next }))
}

function commitMin() {
  const value = clampAutoMinPercent(minDraft.value)
  minDraft.value = value
  if (value === minPercent.value && behaviour.value === 'auto') return
  // Raising the target past "aim no higher than" pushes it up, as the zone editor does
  emit('update-outside-zones', levels({ autoMinPercent: value, maxPercent: clampMaxPercent(maxPercent.value, value) }))
}

function commitNeverBelow() {
  const value = clampNeverBelowPercent(neverBelowDraft.value)
  neverBelowDraft.value = value
  if (value === neverBelowPercent.value && behaviour.value === 'auto') return
  emit('update-outside-zones', levels({ neverBelowPercent: value }))
}

function commitMax() {
  const value = clampMaxPercent(maxDraft.value, minPercent.value)
  maxDraft.value = value
  if (value === maxPercent.value && behaviour.value === 'auto') return
  emit('update-outside-zones', levels({ maxPercent: value }))
}

const ruleTypeLabels = {
  'fixed-time': 'Fixed time',
  'export-exceeds-import': 'Export exceeds import',
  'import-exceeds-export': 'Import exceeds export',
  'local-extrema-boundary': 'Price extrema',
  'cheapest-import': 'Cheapest import',
  'cheapest-export': 'Cheapest export',
  'most-expensive-import': 'Most expensive import',
  'most-expensive-export': 'Most expensive export'
}

function describeEdge(time) {
  if (!time) return ''
  if (time.type === 'fixed-time') {
    return `Fixed (${formatMinutesAsTime(time.fixedTimeMinutes || 0)})`
  }
  return ruleTypeLabels[time.type] || time.type
}

function describeRuleType(rule) {
  const startDesc = describeEdge(rule.startTime)
  const endDesc = describeEdge(rule.endTime)
  if (startDesc === endDesc) return startDesc
  return `${startDesc} → ${endDesc}`
}

function formatRange(startMinutes, endMinutes) {
  const startStr = formatMinutesAsTime(startMinutes % 1440)
  const endStr = formatMinutesAsTime(endMinutes % 1440)
  return `${startStr} – ${endStr}`
}

const items = computed(() => {
  const zonesByRule = new Map()
  for (const zone of props.resolvedZones) {
    if (!zonesByRule.has(zone.ruleId)) zonesByRule.set(zone.ruleId, [])
    zonesByRule.get(zone.ruleId).push(zone)
  }
  return props.rules.map(rule => {
    const zones = (zonesByRule.get(rule.id) || []).slice().sort((a, b) => a.startMinutes - b.startMinutes)
    const times = zones.map(z => formatRange(z.startMinutes, z.endMinutes))
    return { rule, times }
  })
})
</script>

<style scoped>
.zones-list-overlay {
  position: fixed;
  top: 0;
  left: 0;
  right: 0;
  bottom: 0;
  background-color: var(--overlay);
  display: flex;
  align-items: center;
  justify-content: center;
  padding: max(1rem, var(--safe-top)) max(1rem, var(--safe-right)) max(1rem, var(--safe-bottom)) max(1rem, var(--safe-left));
  animation: fadeIn 0.2s;
}

@keyframes fadeIn {
  from { opacity: 0; }
  to { opacity: 1; }
}

.zones-list-modal {
  background: var(--bg-secondary);
  border-radius: 12px;
  box-shadow: 0 8px 32px var(--shadow-md);
  width: 100%;
  max-width: 480px;
  max-height: 80vh;
  display: flex;
  flex-direction: column;
  animation: slideUp 0.2s;
}

@keyframes slideUp {
  from { transform: translateY(8px); opacity: 0; }
  to { transform: translateY(0); opacity: 1; }
}

.zones-list-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 1rem 1.25rem;
  border-bottom: 1px solid var(--border-color);
}

.zones-list-header h3 {
  margin: 0;
  font-size: 1.1rem;
  font-weight: 600;
  color: var(--text-primary);
}

.close-btn {
  background: none;
  border: none;
  color: var(--text-secondary);
  cursor: pointer;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  padding: 0.25rem;
  border-radius: 6px;
}

.close-btn:hover {
  background: var(--bg-tertiary);
  color: var(--text-primary);
}

.zones-list-body {
  overflow-y: auto;
  padding: 0.5rem;
}

.zone-item {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 0.75rem;
  width: 100%;
  background: var(--bg-tertiary);
  border: 1px solid var(--border-color);
  border-left: 4px solid var(--border-color);
  border-radius: 8px;
  padding: 0.6rem 0.9rem;
  margin: 0.35rem 0;
  cursor: pointer;
  text-align: left;
  color: var(--text-primary);
  transition: background 0.15s, border-color 0.15s, transform 0.05s;
}

.zone-item:hover {
  background: var(--bg-secondary);
}

.zone-item:active {
  transform: scale(0.99);
}

.zone-item.action-import {
  border-left-color: #e74c3c;
}

.zone-item.action-export {
  border-left-color: #27ae60;
}

.zone-item.action-auto {
  border-left-color: var(--color-auto, #7986cb);
}

.zone-item-action {
  display: flex;
  flex-direction: column;
  gap: 0.15rem;
  min-width: 0;
  flex: 1;
}

.action-label {
  font-weight: 600;
  font-size: 0.95rem;
}

.rule-type {
  color: var(--text-secondary);
  font-size: 0.78rem;
}

.zone-item-times {
  display: flex;
  flex-direction: column;
  align-items: flex-end;
  gap: 0.2rem;
  flex-shrink: 0;
}

.time-list {
  display: flex;
  flex-direction: column;
  align-items: flex-end;
  gap: 0.2rem;
}

.time-chip {
  background: var(--bg-secondary);
  border: 1px solid var(--border-color);
  border-radius: 999px;
  padding: 0.1rem 0.55rem;
  font-size: 0.78rem;
  font-variant-numeric: tabular-nums;
  color: var(--text-primary);
}

/* The default row: what the battery does where no zone covers. Tinted with the Auto colour while it is Auto. */
.default-row {
  margin: 0.35rem 0;
  padding: 0.6rem 0.9rem;
  background: var(--bg-tertiary);
  border: 1px solid var(--border-color);
  border-left: 4px solid var(--border-color);
  border-radius: 8px;
  color: var(--text-primary);
}

.default-row-auto {
  border-left-color: var(--color-auto, #7986cb);
  background: color-mix(in srgb, var(--color-auto, #7986cb) 14%, var(--bg-tertiary));
}

.default-row-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 0.75rem;
}

.default-levels {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  align-items: end; /* a label that wraps ("Aim no higher than") must not push its box below the others */
  gap: 0.6rem;
  margin-top: 0.6rem;
}

.default-level {
  display: flex;
  flex-direction: column;
  gap: 0.2rem;
  min-width: 0;
}

.default-level-text {
  font-size: 0.78rem;
  font-weight: 600;
  color: var(--text-secondary);
}

.default-help {
  margin: 0.5rem 0 0;
  font-size: 0.78rem;
  color: var(--text-secondary);
}

.default-selfuse {
  display: flex;
  align-items: center;
  gap: 0.5rem;
  min-height: 44px;
  margin-top: 0.25rem;
  font-size: 0.85rem;
  cursor: pointer;
}

.default-selfuse input[type='checkbox'] {
  accent-color: var(--color-auto, #7986cb);
  width: 1.1rem;
  height: 1.1rem;
  margin: 0;
}

.default-note {
  margin: 0.2rem 0.25rem 0.5rem;
  font-size: 0.78rem;
  color: var(--text-secondary);
}

.outside-percent {
  display: inline-flex;
  align-items: center;
  gap: 0.25rem;
  font-size: 0.9rem;
}

.outside-percent-input {
  flex: 1;
  width: 100%;
  min-width: 0;
  padding: 0.3rem 0.4rem;
  font-size: 1rem;
  text-align: right;
  color: var(--text-primary);
  background: var(--bg-secondary);
  border: 1px solid var(--border-color);
  border-radius: 6px;
}

.zones-list-footer {
  display: flex;
  justify-content: flex-end;
  padding: 0.6rem 1rem 0.9rem;
  border-top: 1px solid var(--border-color);
}

.add-auto-btn {
  background: var(--bg-tertiary);
  color: var(--text-primary);
  border: 1px solid var(--border-color);
  border-left: 4px solid var(--color-auto, #7986cb);
  border-radius: 8px;
  padding: 0.45rem 0.9rem;
  font-size: 0.85rem;
  font-weight: 600;
  cursor: pointer;
}

.add-auto-btn:hover {
  background: var(--bg-secondary);
}

.not-active {
  color: var(--text-secondary);
  font-style: italic;
  font-size: 0.8rem;
}
</style>
