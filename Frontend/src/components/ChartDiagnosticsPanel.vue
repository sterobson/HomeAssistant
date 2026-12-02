<template>
  <div class="diag-overlay" @click.self="emit('close')">
    <div class="diag-panel" role="dialog" aria-label="Chart size diagnostic">
      <div class="diag-header">
        <h2>Chart size diagnostic</h2>
        <button class="diag-btn" @click="emit('close')">Close</button>
      </div>
      <p class="diag-note">
        What each chart measured when it was created and each time it resized, kept across reloads. Copy it and send it on.
      </p>
      <pre ref="textRef" class="diag-text">{{ text }}</pre>
      <div class="diag-footer">
        <span v-if="copyMessage" class="diag-copy-message">{{ copyMessage }}</span>
        <button class="diag-btn diag-btn-primary" @click="copy">Copy</button>
      </div>
    </div>
  </div>
</template>

<script setup>
import { onMounted, onUnmounted, ref } from 'vue'
import { formatEntries, getEntries } from '../utils/chartDiagnostics.js'

const props = defineProps({
  zIndex: { type: Number, default: 2000 }
})
const emit = defineEmits(['close'])

// Refreshed while open: with ?chartdebug the panel opens before the charts exist.
const text = ref(formatEntries(getEntries()))
let refreshTimer = null
onMounted(() => {
  refreshTimer = setInterval(() => { text.value = formatEntries(getEntries()) }, 1000)
})
onUnmounted(() => clearInterval(refreshTimer))
const textRef = ref(null)
const copyMessage = ref('')

async function copy() {
  try {
    await navigator.clipboard.writeText(text.value)
    copyMessage.value = 'Copied'
  } catch {
    // No clipboard access (an insecure page, say): select the text so it can be copied by hand.
    const range = document.createRange()
    range.selectNodeContents(textRef.value)
    const selection = window.getSelection()
    selection.removeAllRanges()
    selection.addRange(range)
    copyMessage.value = 'Selected: press and hold to copy'
  }
}
</script>

<style scoped>
.diag-overlay {
  position: fixed;
  inset: 0;
  z-index: v-bind('props.zIndex');
  background: rgba(0, 0, 0, 0.6);
  display: flex;
  align-items: center;
  justify-content: center;
  padding: 0.75rem;
}

.diag-panel {
  background: var(--bg-primary);
  color: var(--text-primary);
  border: 1px solid var(--border-color);
  border-radius: 10px;
  width: 100%;
  max-width: 640px;
  max-height: 90dvh;
  display: flex;
  flex-direction: column;
  padding: 0.75rem;
}

.diag-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 0.5rem;
}

.diag-header h2 {
  margin: 0;
  font-size: 1.05rem;
}

.diag-note {
  margin: 0.4rem 0;
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.diag-text {
  flex: 1;
  min-height: 0;
  overflow: auto;
  margin: 0;
  padding: 0.5rem;
  background: var(--bg-tertiary);
  border-radius: 6px;
  font-size: 0.7rem;
  line-height: 1.4;
  white-space: pre-wrap;
  word-break: break-word;
  user-select: text;
}

.diag-footer {
  display: flex;
  align-items: center;
  justify-content: flex-end;
  gap: 0.75rem;
  margin-top: 0.5rem;
}

.diag-copy-message {
  font-size: 0.8rem;
  color: var(--text-secondary);
}

.diag-btn {
  background: var(--bg-tertiary);
  color: var(--text-primary);
  border: 1px solid var(--border-color);
  border-radius: 6px;
  padding: 0.35rem 0.9rem;
  font-size: 0.85rem;
  cursor: pointer;
}

.diag-btn-primary {
  background: var(--color-primary);
  border-color: var(--color-primary);
  color: var(--text-header);
}
</style>
