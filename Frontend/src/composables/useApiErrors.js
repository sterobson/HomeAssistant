import { ref } from 'vue'

const errors = ref([])
let nextId = 0

const AUTO_DISMISS_MS = 8000

/**
 * Show an API error in the error bar. Only one is ever showing: when the server is unreachable every request
 * fails at once, and a bar per request (each with a different "Failed to load ..." message) is just noise. Errors
 * that arrive while one is showing are dropped from the bar; every call site has already logged its own to the
 * console. The next one is shown once the first is dismissed or times out.
 */
export function reportApiError(message) {
  if (errors.value.length > 0) return

  const id = nextId++
  errors.value.push({ id, message })

  setTimeout(() => {
    dismissError(id)
  }, AUTO_DISMISS_MS)
}

export function dismissError(id) {
  errors.value = errors.value.filter(e => e.id !== id)
}

export function useApiErrors() {
  return {
    errors,
    dismissError
  }
}
