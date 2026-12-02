<template>
  <section class="scenario-panel" :style="{ zIndex }" role="dialog" aria-label="What if?">
    <header class="panel-header">
      <h3 class="panel-title">What if?</h3>
      <span class="panel-note">Re-plans the next 7 days. Your real settings are not changed.</span>
      <button class="panel-close" aria-label="Close" @click="$emit('close')">&times;</button>
    </header>

    <div class="presets" role="group" aria-label="Quick what-ifs">
      <button
        v-for="preset in SCENARIO_PRESETS"
        :key="preset.key"
        :class="['preset', { 'preset-on': presetOn(preset) }]"
        :aria-pressed="presetOn(preset)"
        @click="$emit('change', presetOn(preset) ? undoPreset(preset) : preset.apply(scenario))"
      >{{ preset.label }}</button>
    </div>

    <div class="control">
      <label class="control-label" for="scenario-load">
        Use
        <output class="control-value" for="scenario-load">{{ signedPercent(draft.loadPercent) }}</output>
      </label>
      <input
        id="scenario-load"
        v-model.number="draft.loadPercent"
        class="slider"
        type="range"
        :min="LOAD_RANGE.min"
        :max="LOAD_RANGE.max"
        :step="LOAD_RANGE.step"
        @change="commit"
      />
      <div class="scale"><span>{{ signedPercent(LOAD_RANGE.min) }}</span><span>Forecast</span><span>{{ signedPercent(LOAD_RANGE.max) }}</span></div>
    </div>

    <div class="control">
      <label class="control-label" for="scenario-solar">
        Solar
        <output class="control-value" for="scenario-solar">{{ draft.solarPercent }}% of forecast</output>
      </label>
      <input
        id="scenario-solar"
        v-model.number="draft.solarPercent"
        class="slider"
        type="range"
        :min="SOLAR_RANGE.min"
        :max="SOLAR_RANGE.max"
        :step="SOLAR_RANGE.step"
        @change="commit"
      />
      <div class="scale"><span>{{ SOLAR_RANGE.min }}%</span><span>Forecast</span><span>{{ SOLAR_RANGE.max }}%</span></div>
    </div>

    <label class="toggle">
      <input v-model="draft.exportAllowed" type="checkbox" @change="commit" />
      <span>Allow export to the grid</span>
      <span class="toggle-hint">{{ draft.exportAllowed ? '' : 'Off: no solar or battery goes to the grid, and VPP events earn nothing' }}</span>
    </label>

    <footer class="panel-footer">
      <p v-if="status === 'calculating'" class="status status-busy" role="status">
        <span class="spinner" aria-hidden="true"></span>Calculating…
      </p>
      <p v-else-if="status === 'error'" class="status status-error" role="alert">
        {{ error }}
        <button class="link-btn" @click="$emit('retry')">Try again</button>
      </p>
      <p v-else-if="status === 'ready'" class="status status-ready" role="status">Showing this what-if on the charts</p>
      <p v-else class="status">Move a slider to try a what-if</p>
      <button class="reset-btn" :disabled="isDefault && status === 'idle'" @click="$emit('reset')">Reset</button>
    </footer>
  </section>
</template>

<script setup>
import { computed, reactive, watch } from 'vue'
import { LOAD_RANGE, SCENARIO_PRESETS, SOLAR_RANGE, DEFAULT_SCENARIO, isDefaultScenario, signedPercent } from '../utils/scenario.js'

// The "What if?" panel (owner, 2026-12-02). Presentational: it shows the sliders and what the app is doing, and says what
// the person changed (`change`, with the whole scenario, when a slider is let go or a switch flipped, so one request is
// sent per change, not one per pixel). The page owns the state (composables/useBatteryScenario.js) and the SignalR
// connection. It is a sheet at the bottom of the screen rather than a modal, so the chart above stays visible and moves
// as the sliders are let go.
const props = defineProps({
  // The values being asked for: { loadPercent, solarPercent, exportAllowed }
  scenario: { type: Object, required: true },
  // 'idle' | 'calculating' | 'ready' | 'error'
  status: { type: String, default: 'idle' },
  error: { type: String, default: null },
  zIndex: { type: Number, default: 1000 }
})

const emit = defineEmits(['change', 'reset', 'retry', 'close'])

// The slider values while they are being dragged, before they are asked for.
const draft = reactive({ ...props.scenario })
watch(() => props.scenario, (next) => Object.assign(draft, next), { deep: true })

const isDefault = computed(() => isDefaultScenario(props.scenario))

function commit() {
  emit('change', { ...draft })
}

// A preset is on when it is the only thing that differs from the forecast (so two can be on at once: they are not
// exclusive), which is what turning it off puts back.
function presetOn(preset) {
  const changed = preset.apply(DEFAULT_SCENARIO)
  return Object.keys(changed).every(key => changed[key] === DEFAULT_SCENARIO[key] || props.scenario[key] === changed[key])
}

function undoPreset(preset) {
  const changed = preset.apply(DEFAULT_SCENARIO)
  const next = { ...props.scenario }
  for (const key of Object.keys(changed)) {
    if (changed[key] !== DEFAULT_SCENARIO[key]) next[key] = DEFAULT_SCENARIO[key]
  }
  return next
}
</script>

<style scoped>
.scenario-panel {
  position: fixed;
  left: 50%;
  bottom: 0;
  transform: translateX(-50%);
  width: min(100%, 520px);
  max-height: 65dvh;
  overflow-y: auto;
  box-sizing: border-box;
  padding: 0.75rem 1rem 0;
  background: var(--bg-secondary);
  border: 1px solid var(--border-color);
  border-bottom: none;
  border-radius: 12px 12px 0 0;
  box-shadow: 0 -6px 24px rgba(0, 0, 0, 0.25);
  color: var(--text-primary);
  animation: sheet-up 0.2s ease-out;
}

@keyframes sheet-up {
  from { transform: translate(-50%, 24px); opacity: 0; }
  to { transform: translate(-50%, 0); opacity: 1; }
}

.panel-header {
  display: flex;
  flex-wrap: wrap;
  align-items: baseline;
  gap: 0.15rem 0.6rem;
  padding-right: 2rem;
  position: relative;
  margin-bottom: 0.6rem;
}

.panel-title {
  margin: 0;
  font-size: 1.05rem;
}

.panel-note {
  font-size: 0.75rem;
  color: var(--text-secondary);
}

.panel-close {
  position: absolute;
  top: -0.2rem;
  right: -0.25rem;
  width: 2.25rem;
  height: 2.25rem;
  border: none;
  background: none;
  font-size: 1.5rem;
  line-height: 1;
  color: var(--text-secondary);
  cursor: pointer;
}

.panel-close:hover {
  color: var(--text-primary);
}

.presets {
  display: flex;
  flex-wrap: wrap;
  gap: 0.4rem;
  margin-bottom: 0.75rem;
}

.preset {
  min-height: 2.25rem;
  padding: 0.25rem 0.8rem;
  border: 1px solid var(--border-color);
  border-radius: 999px;
  background: var(--bg-tertiary);
  color: var(--text-primary);
  font-size: 0.85rem;
  cursor: pointer;
}

.preset-on {
  background: var(--color-primary);
  border-color: var(--color-primary);
  color: var(--text-header);
}

.control {
  margin-bottom: 0.7rem;
}

.control-label {
  display: flex;
  justify-content: space-between;
  align-items: baseline;
  font-size: 0.9rem;
  font-weight: 600;
}

.control-value {
  font-weight: 500;
  font-variant-numeric: tabular-nums;
  color: var(--color-primary);
}

.slider {
  width: 100%;
  height: 1.75rem;
  margin: 0.1rem 0 0;
  accent-color: var(--color-primary);
}

.scale {
  display: flex;
  justify-content: space-between;
  font-size: 0.7rem;
  color: var(--text-tertiary, var(--text-secondary));
}

.toggle {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 0.15rem 0.6rem;
  min-height: 2.25rem;
  font-size: 0.9rem;
  font-weight: 600;
  cursor: pointer;
}

.toggle input {
  width: 1.2rem;
  height: 1.2rem;
  accent-color: var(--color-primary);
}

.toggle-hint {
  flex-basis: 100%;
  margin-left: 1.8rem;
  font-size: 0.75rem;
  font-weight: 400;
  color: var(--text-secondary);
}

/* Stays in view whatever the screen's height: what the app is doing and the way back to the real forecast. */
.panel-footer {
  position: sticky;
  bottom: 0;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 0.75rem;
  margin: 0.6rem -1rem 0;
  padding: 0.6rem 1rem calc(0.6rem + var(--safe-bottom, 0px));
  background: var(--bg-secondary);
  border-top: 1px solid var(--border-color);
}

.status {
  margin: 0;
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.status-busy,
.status-ready {
  color: var(--text-primary);
}

.status-error {
  color: var(--color-danger);
}

.spinner {
  display: inline-block;
  width: 0.8rem;
  height: 0.8rem;
  margin-right: 0.4rem;
  vertical-align: -0.1rem;
  border: 2px solid var(--border-color);
  border-top-color: var(--color-primary);
  border-radius: 50%;
  animation: scenario-spin 0.8s linear infinite;
}

@keyframes scenario-spin {
  to { transform: rotate(360deg); }
}

.link-btn {
  margin-left: 0.4rem;
  padding: 0;
  border: none;
  background: none;
  color: var(--color-primary);
  text-decoration: underline;
  font-size: inherit;
  cursor: pointer;
}

.reset-btn {
  flex-shrink: 0;
  min-height: 2.25rem;
  padding: 0.25rem 1rem;
  border: 1px solid var(--border-color);
  border-radius: 6px;
  background: none;
  color: var(--text-primary);
  font-size: 0.85rem;
  cursor: pointer;
}

.reset-btn:disabled {
  opacity: 0.4;
  cursor: default;
}
</style>
