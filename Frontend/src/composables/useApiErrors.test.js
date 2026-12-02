import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest'
import { useApiErrors, reportApiError } from './useApiErrors.js'

describe('reportApiError', () => {
  beforeEach(() => {
    vi.useFakeTimers()
  })

  afterEach(() => {
    vi.runAllTimers()
    vi.useRealTimers()
  })

  it('shows only one error at a time, whatever fails', () => {
    const { errors } = useApiErrors()

    reportApiError('Failed to load battery history')
    reportApiError('Failed to load energy pricing')
    reportApiError('Failed to load device settings')

    expect(errors.value.map((e) => e.message)).toEqual(['Failed to load battery history'])
  })

  it('shows the next error once the first has timed out', () => {
    const { errors } = useApiErrors()

    reportApiError('first')
    vi.advanceTimersByTime(8001)
    expect(errors.value).toHaveLength(0)

    reportApiError('second')
    expect(errors.value.map((e) => e.message)).toEqual(['second'])
  })

  it('shows the next error once the first is dismissed', () => {
    const { errors, dismissError } = useApiErrors()

    reportApiError('first')
    dismissError(errors.value[0].id)
    reportApiError('second')

    expect(errors.value.map((e) => e.message)).toEqual(['second'])
  })
})
