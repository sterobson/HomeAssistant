import { describe, expect, it } from 'vitest'
import { allTickCombinations, batteryActionSummary } from './batteryLevelSummary.js'

const flags = (chargeUp, dischargeDown, hold, noExport) => ({ chargeUp, dischargeDown, hold, noExport })

describe('the plain-words line under the ticks', () => {
  it("says the owner's own sentences exactly", () => {
    expect(batteryActionSummary(flags(true, false, false, false), 80)).toBe("Charges to 80% if it's lower, then the house uses the battery as normal.")
    expect(batteryActionSummary(flags(true, false, true, false), 80)).toBe("Charges to 80% if it's lower, and doesn't let it drop below 80%.")
    expect(batteryActionSummary(flags(true, true, true, false), 80)).toBe("Takes the battery to 80% from either side and holds it there.")
    expect(batteryActionSummary(flags(false, true, false, false), 80)).toBe("Exports down to 80% if it's higher, then normal running.")
    expect(batteryActionSummary(flags(false, true, false, true), 80)).toBe('Lets the house use the battery down to 80%, without exporting.')
    expect(batteryActionSummary(flags(false, false, true, false), 80)).toBe('Holds the battery where it is.')
    expect(batteryActionSummary(flags(false, false, false, true), 80)).toBe('Normal running, but no battery energy goes to the grid.')
  })

  it('has a sentence for every one of the 15 combinations, each different, none empty', () => {
    const combos = allTickCombinations()
    expect(combos).toHaveLength(15)
    const sentences = combos.map(c => batteryActionSummary(c, 80))
    for (const sentence of sentences) {
      expect(sentence).not.toBe('')
      expect(sentence.endsWith('.')).toBe(true)
    }
    // the level is in every sentence that has one, and in none that cannot
    combos.forEach((c, i) => {
      const takesLevel = c.chargeUp || c.dischargeDown
      expect(sentences[i].includes('80%')).toBe(takesLevel)
    })
    // hold-only and don't-export-only sentences ignore whatever is in the level box
    expect(batteryActionSummary(flags(false, false, true, true), 55)).toBe(batteryActionSummary(flags(false, false, true, true), 20))
  })

  it("has no two combinations say the same thing", () => {
    const sentences = allTickCombinations().map(c => batteryActionSummary(c, 80))
    expect(new Set(sentences).size).toBe(15)
  })

  it('says nothing when nothing is ticked', () => {
    expect(batteryActionSummary(flags(false, false, false, false), 80)).toBe('')
    expect(batteryActionSummary(undefined, 80)).toBe('')
  })

  it('uses the level as typed, tidily, and "the level" while the box is empty or not a number', () => {
    expect(batteryActionSummary(flags(true, false, false, false), '65')).toMatch(/^Charges to 65% /)
    expect(batteryActionSummary(flags(true, false, false, false), 72.04)).toMatch(/^Charges to 72% /)
    expect(batteryActionSummary(flags(true, false, false, false), '')).toMatch(/^Charges to the level /)
    expect(batteryActionSummary(flags(false, true, false, false), null)).toMatch(/^Exports down to the level /)
  })

  it('mentions not exporting wherever don\'t export is ticked', () => {
    for (const c of allTickCombinations().filter(x => x.noExport)) {
      const text = batteryActionSummary(c, 80)
      expect(/without exporting|no battery energy goes to the grid|nothing from it goes to the grid|nothing goes to the grid|nothing from the battery goes to the grid/i.test(text)).toBe(true)
    }
  })
})
