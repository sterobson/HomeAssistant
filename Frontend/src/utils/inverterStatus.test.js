import { describe, expect, it } from 'vitest'
import { inverterWarning } from './inverterStatus.js'

describe('inverterWarning', () => {
  it('says nothing when the plan has no inverter problem, or is from an older app', () => {
    expect(inverterWarning(null)).toBeNull()
    expect(inverterWarning({ generatedAt: '2026-12-02T10:00:00Z', points: [] })).toBeNull()
    expect(inverterWarning({ inverter: null })).toBeNull()
    expect(inverterWarning({ inverter: { locked: false, ignoringCommands: false } })).toBeNull()
  })

  it('warns that a locked inverter that is ignoring commands is ignoring them', () => {
    const warning = inverterWarning({
      inverter: { lockState: 'Locked', locked: true, ignoringCommands: true, wanted: 'ForceCharging', reads: 'NormalTOU' }
    })
    expect(warning.text).toBe("The inverter is locked, so it is ignoring the battery's commands")
    expect(warning.detail).toBe('It was told to switch to charging but still reads self-use.')
  })

  it('only says a locked inverter may ignore commands before one has been seen to', () => {
    const warning = inverterWarning({ inverter: { lockState: 'Locked', locked: true, ignoringCommands: false } })
    expect(warning.text).toBe("The inverter is locked, so it may ignore the battery's commands")
    expect(warning.detail).toBe('')
  })

  it('warns about an unlocked inverter that reverts commands anyway', () => {
    const warning = inverterWarning({
      inverter: { lockState: 'Unlocked', locked: false, ignoringCommands: true, wanted: 'ForceDischarging', reads: 'NormalTOU' }
    })
    expect(warning.text).toBe("The inverter is not following the battery's commands")
    expect(warning.detail).toContain('discharging')
  })

  it('shows the warning even for a plan that has no VPP event, slots or projection', () => {
    expect(inverterWarning({ generatedAt: 'x', event: null, points: [], slots: [], projection: [], inverter: { locked: true } }))
      .not.toBeNull()
  })

  it('leaves out the detail when a state is not one it knows', () => {
    const warning = inverterWarning({ inverter: { ignoringCommands: true, wanted: 'Mystery', reads: 'NormalTOU' } })
    expect(warning.detail).toBe('')
  })
})
