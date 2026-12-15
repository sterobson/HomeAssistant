// The plain-words line under the battery action form's four tick boxes (owner, 2026-12-15): what the choice will do, in every
// combination. Pure, so the wording is tested and the form only shows it.
//
// The four ticks and the battery level L:
//   chargeUp       "Charge up to it if it's lower"      raises the charge to L when it is under it
//   dischargeDown  "Discharge down to it if it's higher" lowers the charge to L when it is over it
//   hold           "Hold it there once it's reached"    the battery then neither charges nor discharges
//   noExport       "Don't export"                       no battery energy goes to the grid
//
// The sentences for charge up, discharge down, charge up with hold, charge up with discharge down and hold, discharge down with
// don't export, hold alone and don't export alone are the owner's own. The others (marked below) are worked out from those by the
// same rules and have not been checked against what the app does with the combination.

const trimNumber = (n) => String(Math.round(n * 10) / 10)

/** The level as the sentences write it: "80%", or "the level" while none is entered. */
const levelWords = (level) => {
  const n = level === '' || level == null ? NaN : Number(level)
  return Number.isFinite(n) ? `${trimNumber(n)}%` : 'the level'
}

/**
 * What a combination of ticks does, in a sentence, or '' when nothing is ticked.
 * @param {{ chargeUp?: boolean, dischargeDown?: boolean, hold?: boolean, noExport?: boolean }} flags
 * @param {number|string|null} level the battery level in percent; ignored when only hold and/or don't export are ticked
 */
export function batteryActionSummary(flags, level) {
  const c = flags?.chargeUp === true
  const d = flags?.dischargeDown === true
  const h = flags?.hold === true
  const n = flags?.noExport === true
  const L = levelWords(level)

  if (!c && !d) {
    if (h && n) return 'Holds the battery where it is, so nothing from it goes to the grid.'
    if (h) return 'Holds the battery where it is.'
    if (n) return 'Normal running, but no battery energy goes to the grid.'
    return ''
  }

  if (c && d) {
    const from = `Takes the battery to ${L} from either side`
    if (h) return n ? `${from} without exporting, and holds it there.` : `${from} and holds it there.`
    return n ? `${from} without exporting, then normal running.` : `${from}, then normal running.`
  }

  if (c) {
    const charge = `Charges to ${L} if it's lower`
    if (h) return n ? `${charge}, and doesn't let it drop below ${L}. Nothing from the battery goes to the grid.` : `${charge}, and doesn't let it drop below ${L}.`
    return n ? `${charge}, then the house uses the battery as normal, but nothing goes to the grid.` : `${charge}, then the house uses the battery as normal.`
  }

  // Discharge down only
  if (h) return n ? `Lets the house use the battery down to ${L}, without exporting, and doesn't let it rise above ${L}.` : `Exports down to ${L} if it's higher, and doesn't let it rise above ${L}.`
  return n ? `Lets the house use the battery down to ${L}, without exporting.` : `Exports down to ${L} if it's higher, then normal running.`
}

/** Every combination of the four ticks except none, as { chargeUp, dischargeDown, hold, noExport }: for tests and the notes. */
export function allTickCombinations() {
  const result = []
  for (let bits = 1; bits < 16; bits++) {
    result.push({ chargeUp: !!(bits & 1), dischargeDown: !!(bits & 2), hold: !!(bits & 4), noExport: !!(bits & 8) })
  }
  return result
}
