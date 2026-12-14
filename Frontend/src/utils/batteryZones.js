// Pure rules for battery zones (the resolved zones of the battery rules, see composables/useBatteryRules.js), kept
// apart from the composable so they can be tested: it loads cookies, local storage and the API when imported.
//
// A zone's action is "import" (charge to the target), "export" (discharge to the target) or, since 2026-12-01,
// "auto": the NetDaemon app plans the battery itself inside the zone, and `targetPercent` is the charge it aims to stay
// at or above ("Target N%"; soft since 2026-12-04: the plan dips below it only when there is no alternative);
// `neverBelowPercent` ("Never below N%", since 2026-12-04) is the hard floor: the plan never goes lower, and under it the app
// charges the battery from the grid, back up to the target, whatever the plan says. A manual import or export zone that overlaps an Auto zone wins over it, so Auto zones may
// overlap manual ones; two manual zones still may not overlap.

export const ZONE_ACTIONS = ['import', 'export', 'auto']

/** The target a new Auto zone starts with. */
export const AUTO_DEFAULT_TARGET_PERCENT = 20

/** The "never below" level a new Auto zone starts with (0 switches it off). */
export const AUTO_DEFAULT_NEVER_BELOW_PERCENT = 15

export function isAutoZone(zone) {
  return !!zone && zone.action === 'auto'
}

/**
 * Check if a minute value falls within a zone, handling zones where endMinutes > 1440 (midnight wrap).
 */
export function isMinuteInZone(currentMinutes, startMinutes, endMinutes) {
  if (endMinutes <= 1440) {
    return currentMinutes >= startMinutes && currentMinutes < endMinutes
  }
  // Wrapped zone
  return currentMinutes >= startMinutes || currentMinutes < (endMinutes - 1440)
}

/**
 * Get elapsed minutes since zone start, handling zones where endMinutes > 1440 (midnight wrap).
 */
export function getElapsedMinutes(currentMinutes, startMinutes, endMinutes) {
  if (currentMinutes >= startMinutes) {
    return currentMinutes - startMinutes
  }
  // Morning portion of a wrapped zone
  return (1440 - startMinutes) + currentMinutes
}

/**
 * Expand a zone into 1-2 [start, end) segments within [0, 1440).
 */
export function getZoneSegments(zone) {
  if (zone.endMinutes <= 1440) {
    return [{ start: zone.startMinutes, end: zone.endMinutes }]
  }
  // Wrapped zone: split into evening + morning
  return [
    { start: zone.startMinutes, end: 1440 },
    { start: 0, end: zone.endMinutes - 1440 }
  ]
}

/**
 * Check if a proposed zone overlaps any existing resolved zones. Overlaps with an Auto zone, on either side, do not
 * count: a manual zone inside an Auto zone simply wins over it. A proposal without an action (a new zone, before its
 * action is chosen) is treated as manual.
 */
export function hasOverlap(newZone, existingZones) {
  if (isAutoZone(newZone)) return false
  const newSegs = getZoneSegments(newZone)
  for (const zone of existingZones) {
    // Skip zones from the same rule (when editing)
    if (newZone.ruleId && zone.ruleId === newZone.ruleId) continue
    if (isAutoZone(zone)) continue
    const existingSegs = getZoneSegments(zone)
    for (const a of newSegs) {
      for (const b of existingSegs) {
        if (a.start < b.end && a.end > b.start) {
          return true
        }
      }
    }
  }
  return false
}

/**
 * The zone in force at a minute of the day: a manual zone wins over an Auto zone it sits inside, as it does in the
 * app. Null when there is none.
 */
export function zoneAtMinute(zones, minute) {
  if (!Array.isArray(zones)) return null
  const inZone = zones.filter(z => isMinuteInZone(minute, z.startMinutes, z.endMinutes))
  return inZone.find(z => !isAutoZone(z)) || inZone[0] || null
}

/** The zones a new manual zone has to fit around: every zone but the Auto ones. */
export function manualZones(zones) {
  return Array.isArray(zones) ? zones.filter(z => !isAutoZone(z)) : []
}

/** "Auto, target 20%" and, when the zone has a level above zero, ", never below 15%". */
function autoLabel(zone, withNeverBelow) {
  const base = zone.isDefault ? 'Auto (default)' : 'Auto'
  const neverBelow = Number(zone.neverBelowPercent)
  const tail = withNeverBelow && Number.isFinite(neverBelow) && neverBelow > 0 ? `, never below ${neverBelow}%` : ''
  return `${base}, target ${zone.targetPercent}%${tail}`
}

/** "Import to 95%", "Export to 10%", "Auto, target 20%, never below 15%", for the zones list. */
export function zoneActionLabel(zone) {
  if (!zone) return ''
  const target = zone.targetPercent
  if (zone.action === 'auto') return autoLabel(zone, true)
  if (zone.action === 'import') return `Import to ${target}%`
  if (zone.action === 'export') return `Export to ${target}%`
  return `${zone.action} to ${target}%`
}

/** The zone's label on the Battery % chart: the list's label, plus the rate for a manual zone. */
export function zoneChartLabel(zone) {
  if (!zone) return ''
  if (isAutoZone(zone)) return autoLabel(zone, false)
  const rateLabel = zone.rateMode === 'fixed' ? 'at fixed rate' : 'by end of zone'
  return `${zoneActionLabel(zone)} ${rateLabel}`
}

/** The chart's label when the full one does not fit: "20%", or "Auto ≥ 20%" for an Auto zone. */
export function zoneShortChartLabel(zone) {
  if (!zone) return ''
  return isAutoZone(zone) ? `Auto ≥ ${zone.targetPercent}%` : `${zone.targetPercent}%`
}

/**
 * The shorter labels to try, widest first, when the full chart label does not fit: the default's gaps keep "(default)"
 * as long as there is room ("Auto (default) ≥ 20%"), then the plain short label.
 */
export function zoneChartLabelFallbacks(zone) {
  if (!zone) return []
  if (isAutoZone(zone) && zone.isDefault) return [`Auto (default) ≥ ${zone.targetPercent}%`, zoneShortChartLabel(zone)]
  return [zoneShortChartLabel(zone)]
}

/**
 * Draw order on the chart: the default's stand-ins first, then Auto zones, so the manual zones that win over them paint
 * on top; otherwise by start.
 */
export function zonesInDrawOrder(zones) {
  if (!Array.isArray(zones)) return []
  const rank = z => (z && z.isDefault ? 0 : isAutoZone(z) ? 1 : 2)
  return [...zones].sort((a, b) => rank(a) - rank(b) || a.startMinutes - b.startMinutes)
}

// ---------------------------------------------------------------------------------------------------------------------
// What happens outside the zones (owner, 2026-12-02). Times no zone covers are either left to the inverter's self-use or
// planned by Auto, which aims to keep a chosen charge. Auto is the default. The state is { behaviour: 'auto' |
// 'selfUse', autoMinPercent } here, and { defaultBehaviour, defaultAutoMinPercent } in the rules blob next to `rules`
// (the NetDaemon app reads the same two fields; a missing value means Auto at 20%, on both sides).
// ---------------------------------------------------------------------------------------------------------------------

export const OUTSIDE_ZONES_BEHAVIOURS = ['auto', 'selfUse']

/** The id of the stand-in zones drawn for the gaps. Never a real rule's id. */
export const DEFAULT_ZONE_ID = '__default'

/** The least charge Auto may keep, as the Auto zone's slider allows. */
export const MIN_PERCENT_RANGE = { min: 0, max: 100 }

/** A whole percentage from 0 to 100; anything that is not a number is the default 20. */
export function clampAutoMinPercent(value) {
  const n = typeof value === 'string' && value.trim() === '' ? NaN : Number(value)
  if (!Number.isFinite(n)) return AUTO_DEFAULT_TARGET_PERCENT
  return Math.min(MIN_PERCENT_RANGE.max, Math.max(MIN_PERCENT_RANGE.min, Math.round(n)))
}

/** A whole percentage from 0 to 100 for a "never below" level; anything that is not a number is the default 15. */
export function clampNeverBelowPercent(value) {
  const n = typeof value === 'string' && value.trim() === '' ? NaN : Number(value)
  if (!Number.isFinite(n)) return AUTO_DEFAULT_NEVER_BELOW_PERCENT
  return Math.min(MIN_PERCENT_RANGE.max, Math.max(MIN_PERCENT_RANGE.min, Math.round(n)))
}

/**
 * The setting as the page holds it. A missing value, or one not recognised, is Auto with a target of 20% and
 * never below 15% (as in the app).
 */
export function outsideZonesFromApi(response) {
  const raw = response && typeof response === 'object' ? response : {}
  const selfUse = typeof raw.defaultBehaviour === 'string' && raw.defaultBehaviour.trim().toLowerCase() === 'selfuse'
  return {
    behaviour: selfUse ? 'selfUse' : 'auto',
    autoMinPercent: raw.defaultAutoMinPercent == null ? AUTO_DEFAULT_TARGET_PERCENT : clampAutoMinPercent(raw.defaultAutoMinPercent),
    neverBelowPercent: raw.defaultAutoNeverBelowPercent == null
      ? AUTO_DEFAULT_NEVER_BELOW_PERCENT
      : clampNeverBelowPercent(raw.defaultAutoNeverBelowPercent)
  }
}

/** The fields to post with the rules. */
export function outsideZonesToApi(state) {
  const normal = outsideZonesFromApi({
    defaultBehaviour: state && state.behaviour,
    defaultAutoMinPercent: state && state.autoMinPercent,
    defaultAutoNeverBelowPercent: state && state.neverBelowPercent
  })
  return {
    defaultBehaviour: normal.behaviour,
    defaultAutoMinPercent: normal.autoMinPercent,
    defaultAutoNeverBelowPercent: normal.neverBelowPercent
  }
}

/** True when the gaps are planned by Auto. */
export function isOutsideZonesAuto(state) {
  return !state || state.behaviour !== 'selfUse'
}

/** "Self-use" or "Auto, target 20%, never below 15%" for the zones list's "Outside zones" choice. */
export function outsideZonesLabel(state) {
  if (!isOutsideZonesAuto(state)) return 'Self-use'
  const target = clampAutoMinPercent(state ? state.autoMinPercent : undefined)
  const neverBelow = clampNeverBelowPercent(state ? state.neverBelowPercent : undefined)
  return neverBelow > 0 ? `Auto, target ${target}%, never below ${neverBelow}%` : `Auto, target ${target}%`
}

/**
 * The stretches of the day no zone covers, as stand-in Auto zones to draw ([] when the gaps are self-use, which is how
 * they look today). Every zone counts as covering, a drawn Auto zone too (it keeps its own minimum). A gap that runs
 * past midnight is one zone, with an end after 1440, as a wrapped zone is.
 *
 * @returns {Array<{ ruleId: string, startMinutes: number, endMinutes: number, action: 'auto', targetPercent: number,
 *   rateMode: 'fixed', isDefault: true }>}
 */
export function uncoveredZones(zones, state) {
  if (!isOutsideZonesAuto(state)) return []

  const covered = new Array(1440).fill(false)
  for (const zone of Array.isArray(zones) ? zones : []) {
    for (const seg of getZoneSegments(zone)) {
      const from = Math.max(0, Math.floor(seg.start))
      const to = Math.min(1440, Math.ceil(seg.end))
      for (let m = from; m < to; m++) covered[m] = true
    }
  }

  const gaps = []
  let start = null
  for (let m = 0; m <= 1440; m++) {
    const open = m < 1440 && !covered[m]
    if (open && start === null) start = m
    if (!open && start !== null) {
      gaps.push({ start, end: m })
      start = null
    }
  }

  // The evening gap and the morning gap are one gap across midnight
  if (gaps.length > 1 && gaps[0].start === 0 && gaps[gaps.length - 1].end === 1440) {
    const morning = gaps.shift()
    gaps[gaps.length - 1].end = 1440 + morning.end
  }

  const target = clampAutoMinPercent(state ? state.autoMinPercent : undefined)
  const neverBelow = clampNeverBelowPercent(state ? state.neverBelowPercent : undefined)
  return gaps.map(gap => ({
    ruleId: DEFAULT_ZONE_ID,
    startMinutes: gap.start,
    endMinutes: gap.end,
    action: 'auto',
    targetPercent: target,
    neverBelowPercent: neverBelow,
    rateMode: 'fixed',
    isDefault: true
  }))
}

/** True when Auto plans the battery somewhere: a drawn Auto zone, or the gaps being Auto (the Planned usage dialog asks). */
export function hasAutoAnywhere(rules, state) {
  return isOutsideZonesAuto(state) || (Array.isArray(rules) && rules.some(rule => rule && rule.action === 'auto'))
}
