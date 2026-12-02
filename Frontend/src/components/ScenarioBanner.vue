<template>
  <div class="scenario-banner" role="status">
    <span class="banner-badge" aria-hidden="true">?</span>
    <span class="banner-text">
      <strong>{{ label }}</strong>
      <span class="banner-sub">{{ working ? 'Updating…' : 'Predictions below are not your real forecast.' }}</span>
    </span>
    <button class="banner-btn" @click="$emit('edit')">Change</button>
    <button class="banner-btn banner-btn-main" @click="$emit('back')">Show real forecast</button>
  </div>
</template>

<script setup>
// The unmistakable "What-if: ..." strip shown at the top of the battery page while a what-if is drawn in place of the
// real prediction (owner, 2026-12-02), with the one-tap way back. Presentational.
defineProps({
  label: { type: String, required: true },
  working: { type: Boolean, default: false }
})

defineEmits(['edit', 'back'])
</script>

<style scoped>
.scenario-banner {
  flex-shrink: 0;
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 0.4rem 0.6rem;
  margin: 0 1rem 0.5rem;
  padding: 0.5rem 0.75rem;
  border: 1px solid var(--color-warning);
  border-left-width: 6px;
  border-radius: 8px;
  background: color-mix(in srgb, var(--color-warning) 18%, var(--bg-secondary));
  color: var(--text-primary);
  font-size: 0.9rem;
}

.banner-badge {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
  width: 1.5rem;
  height: 1.5rem;
  border-radius: 50%;
  background: var(--color-warning);
  color: #000;
  font-weight: 700;
}

.banner-text {
  display: flex;
  flex-direction: column;
  flex: 1 1 12rem;
  min-width: 0;
}

.banner-sub {
  font-size: 0.75rem;
  color: var(--text-secondary);
}

.banner-btn {
  min-height: 2.25rem;
  padding: 0.25rem 0.8rem;
  border: 1px solid var(--border-color);
  border-radius: 6px;
  background: var(--bg-secondary);
  color: var(--text-primary);
  font-size: 0.85rem;
  cursor: pointer;
}

.banner-btn-main {
  background: var(--color-primary);
  border-color: var(--color-primary);
  color: var(--text-header);
}
</style>
