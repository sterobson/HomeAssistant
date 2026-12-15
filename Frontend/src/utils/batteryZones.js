// Pure rules for battery zones (the resolved zones of the battery rules, see composables/useBatteryRules.js), kept
// apart from the composable so they can be tested: it loads cookies, local storage and the API when imported.
//
// A zone's action is "import" (charge to the target), "export" (discharge to the target) or, since 2026-12-01,
// "auto": the NetDaemon app plans the battery itself inside the zone, and `targetPercent` is the charge it aims to stay
// at or above ("Target N%"; soft since 2026-12-04: the plan dips below it only when there is no alternative);
// `neverBelowPercent` ("Never below N%", since 2026-12-04) is the hard floor: the plan never goes lower, and under it the app
// charges the battery from the grid, back up to the target, whatever the plan says; `maxPercent` ("Aim no higher than N%", since 2026-12-14, 100 = no limit,
// never under the target) is advisory: the plan buys less beforehand so each day's highest charge stays at or under it. A manual import or export zone that overlaps an Auto zone wins over it, so Auto zones may
// overlap manual ones; two manual zones still may not overlap.

export const ZONE_ACTIONS = ['import', 'export', 'auto']

/** The target a new Auto zone starts with. */
export const AUTO_DEFAULT_TARGET_PERCENT = 20

/** The "never below" level a new Auto zone starts with (0 switches it off). */
export const AUTO_DEFAULT_NEVER_BELOW_PERCENT = 15

/**
 * The "aim no higher than" level a new Auto zone starts with, and what a missing one means (owner, 2026-12-14). It is
 * advisory: the plan aims for each day's highest charge, from grid charging and forecast sun together, to be at or under
 * it by importing less beforehand, so surplus sun is not sold cheaply. More sun than forecast may still fill the rest, and
 * imports that clearly pay (a VPP event, a Happy Hour, a Power Up, a good export) may go past it. 100 is "no limit".
 */
export const AUTO_DEFAULT_MAX_PERCENT = 100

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

/** "Auto, target 20%" and, when the zone has a level above zero, ", never below 15%" and, under 100, ", aim no higher than 80%". */
function autoLabel(zone, withLevels) {
  const base = zone.isDefault ? 'Auto (default)' : 'Auto'
  const neverBelow = Number(zone.neverBelowPercent)
  const neverBelowTail = withLevels && Number.isFinite(neverBelow) && neverBelow > 0 ? `, never below ${neverBelow}%` : ''
  const max = zoneMaxPercent(zone)
  const maxTail = withLevels && max < AUTO_DEFAULT_MAX_PERCENT ? `, aim no higher than ${max}%` : ''
  return `${base}, target ${zone.targetPercent}%${neverBelowTail}${maxTail}`
}

/**
 * A whole percentage for an "aim no higher than" level: no lower than the target (the slider starts there), no higher than
 * 100; anything that is not a number, or a missing value, is 100 (no limit).
 */
export function clampMaxPercent(value, target = 0) {
  const n = value == null || (typeof value === 'string' && value.trim() === '') ? NaN : Number(value)
  if (!Number.isFinite(n)) return AUTO_DEFAULT_MAX_PERCENT
  const floor = Number.isFinite(Number(target)) ? Math.min(100, Math.max(0, Math.round(Number(target)))) : 0
  return Math.min(AUTO_DEFAULT_MAX_PERCENT, Math.max(floor, Math.round(n)))
}

/** An Auto zone's "aim no higher than" level as the plan will read it (a missing one is 100). */
export function zoneMaxPercent(zone) {
  if (!zone) return AUTO_DEFAULT_MAX_PERCENT
  return clampMaxPercent(zone.maxPercent, zone.targetPercent)
}

/** True when the level actually limits something (under 100). */
export function isMaxPercentActive(maxPercent) {
  return clampMaxPercent(maxPercent) < AUTO_DEFAULT_MAX_PERCENT
}

/** The help text under the "Aim no higher than" slider. */
export function maxPercentDescription(maxPercent) {
  const max = clampMaxPercent(maxPercent)
  if (max >= AUTO_DEFAULT_MAX_PERCENT) return 'No limit: the plan may fill the battery to 100%.'
  return `The plan aims for the battery's highest charge each day, from the grid and the sun together, to be no more than ${max}%, by buying less beforehand. More sun than forecast can still fill the rest. It may go higher when buying clearly pays, such as for a VPP export event.`
}

/**
 * The Auto levels after the target changes: "never below" is pulled down to the target and "aim no higher than" pushed up
 * to it, so the three always stay in order (never below <= target <= aim no higher than).
 */
export function levelsForTarget({ targetPercent, neverBelowPercent, maxPercent }) {
  const target = clampAutoMinPercent(targetPercent)
  return {
    targetPercent: target,
    neverBelowPercent: Math.min(clampNeverBelowPercent(neverBelowPercent), target),
    maxPercent: clampMaxPercent(maxPercent, target)
  }
}

/**
 * A rule with a new target, as the chart's drag sets it. An Auto rule's other levels follow it (see levelsForTarget);
 * a manual rule just takes the target.
 */
export function ruleWithTarget(rule, targetPercent) {
  if (!isAutoZone(rule)) return { ...rule, targetPercent }
  const levels = levelsForTarget({ targetPercent, neverBelowPercent: rule.neverBelowPercent, maxPercent: rule.maxPercent })
  const next = { ...rule, targetPercent: levels.targetPercent, neverBelowPercent: levels.neverBelowPercent }
  if (levels.maxPercent < AUTO_DEFAULT_MAX_PERCENT) next.maxPercent = levels.maxPercent
  else delete next.maxPercent
  return next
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
 * The captions to try for an Auto zone's target line on the chart, widest first (owner, 2026-12-15: drawn like the "aim no
 * higher than" line, a faint dashed line with a small caption): "target ≥ 20%", and for the default's gaps "Auto (default)
 * target ≥ 20%" first while there is room. Empty for a manual zone, whose label is the pill from `zoneChartLabel`.
 */
export function autoTargetCaptions(zone) {
  if (!zone || !isAutoZone(zone)) return []
  const plain = `target ≥ ${zone.targetPercent}%`
  return zone.isDefault ? [`Auto (default) ${plain}`, plain] : [plain]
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
  const autoMinPercent = raw.defaultAutoMinPercent == null ? AUTO_DEFAULT_TARGET_PERCENT : clampAutoMinPercent(raw.defaultAutoMinPercent)
  return {
    behaviour: selfUse ? 'selfUse' : 'auto',
    autoMinPercent,
    neverBelowPercent: raw.defaultAutoNeverBelowPercent == null
      ? AUTO_DEFAULT_NEVER_BELOW_PERCENT
      : clampNeverBelowPercent(raw.defaultAutoNeverBelowPercent),
    // Never under the target; a missing one is 100 (no limit)
    maxPercent: clampMaxPercent(raw.defaultAutoMaxPercent, autoMinPercent)
  }
}

/** The fields to post with the rules. */
export function outsideZonesToApi(state) {
  const normal = outsideZonesFromApi({
    defaultBehaviour: state && state.behaviour,
    defaultAutoMinPercent: state && state.autoMinPercent,
    defaultAutoNeverBelowPercent: state && state.neverBelowPercent,
    defaultAutoMaxPercent: state && state.maxPercent
  })
  return {
    defaultBehaviour: normal.behaviour,
    defaultAutoMinPercent: normal.autoMinPercent,
    defaultAutoNeverBelowPercent: normal.neverBelowPercent,
    // Always sent, 100 included: the blob carries every default, and a missing value means 100 anyway
    defaultAutoMaxPercent: normal.maxPercent
  }
}

/**
 * The cached state ({ behaviour, autoMinPercent, ... }, the page's own shape, not the API's) read back into the page's
 * state. `maxKnown` is false for a cache that predates "aim no higher than": the level then shows as 100 but is not
 * something the owner chose, so useBatteryRules leaves it out of a save. Null for no cache.
 */
export function outsideZonesFromCache(cached) {
  if (!cached || typeof cached !== 'object') return null
  return { state: outsideZonesFromApi(outsideZonesToApi(cached)), maxKnown: cached.maxPercent != null }
}

/** True when the gaps are planned by Auto. */
export function isOutsideZonesAuto(state) {
  return !state || state.behaviour !== 'selfUse'
}

/** "Self-use" or "Auto, target 20%, never below 15%" (and ", aim no higher than 80%" under 100) for the zones list's "Outside zones" choice. */
export function outsideZonesLabel(state) {
  if (!isOutsideZonesAuto(state)) return 'Self-use'
  const target = clampAutoMinPercent(state ? state.autoMinPercent : undefined)
  const neverBelow = clampNeverBelowPercent(state ? state.neverBelowPercent : undefined)
  const max = clampMaxPercent(state ? state.maxPercent : undefined, target)
  const base = neverBelow > 0 ? `Auto, target ${target}%, never below ${neverBelow}%` : `Auto, target ${target}%`
  return max < AUTO_DEFAULT_MAX_PERCENT ? `${base}, aim no higher than ${max}%` : base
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
  const max = clampMaxPercent(state ? state.maxPercent : undefined, target)
  return gaps.map(gap => ({
    ruleId: DEFAULT_ZONE_ID,
    startMinutes: gap.start,
    endMinutes: gap.end,
    action: 'auto',
    targetPercent: target,
    neverBelowPercent: neverBelow,
    maxPercent: max,
    rateMode: 'fixed',
    isDefault: true
  }))
}

/** True when Auto plans the battery somewhere: a drawn Auto zone, or the gaps being Auto (the Planned usage dialog asks). */
export function hasAutoAnywhere(rules, state) {
  return isOutsideZonesAuto(state) || (Array.isArray(rules) && rules.some(rule => rule && rule.action === 'auto'))
}
