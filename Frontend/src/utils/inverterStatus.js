// The inverter's obedience (GET battery-plan → `inverter`): set by the NetDaemon app while the inverter is locked, or
// has taken a battery command and then reverted it (seen 2026-12-01 to 02: after a firmware update the inverter read
// "Locked", accepted every mode write, and reverted it about 13 s later, so the battery never charged). Null when
// there is no problem, and absent from an older app's plan.
//
// { lockState, locked, ignoringCommands, wanted, reads, since }, where `wanted` and `reads` are the app's battery
// states (NormalTOU, ForceCharging, ForceDischarging, Stopped, FeedInPriority, Unknown).

const STATE_WORDS = {
  NormalTOU: 'self-use',
  ForceCharging: 'charging',
  ForceDischarging: 'discharging',
  Stopped: 'stopped',
  FeedInPriority: 'feed-in first'
}

function stateWord(state) {
  return STATE_WORDS[state] || null
}

/**
 * The warning to show on the battery page, from the raw battery-plan response, or null when there is none.
 * Sentence case, like all the page's text. Reads the raw response because the plan normaliser drops a plan with no
 * VPP event.
 * @returns {{ text: string, detail: string } | null}
 */
export function inverterWarning(raw) {
  const status = raw && typeof raw === 'object' ? raw.inverter : null
  if (!status || typeof status !== 'object') return null

  const locked = status.locked === true
  const ignoring = status.ignoringCommands === true
  if (!locked && !ignoring) return null

  const wanted = stateWord(status.wanted)
  const reads = stateWord(status.reads)
  const detail = ignoring && wanted && reads ? `It was told to switch to ${wanted} but still reads ${reads}.` : ''

  if (locked) {
    return {
      text: ignoring
        ? "The inverter is locked, so it is ignoring the battery's commands"
        : "The inverter is locked, so it may ignore the battery's commands",
      detail
    }
  }

  return { text: "The inverter is not following the battery's commands", detail }
}
