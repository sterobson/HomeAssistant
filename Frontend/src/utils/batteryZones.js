// Pure rules for battery zones (the resolved zones of the battery rules, see composables/useBatteryRules.js), kept
// apart from the composable so they can be tested: it loads cookies, local storage and the API when imported.
//
// A zone's action is "import" (charge to the target), "export" (discharge to the target) or, since 2026-12-01,
// "auto": the NetDaemon app plans the battery itself inside the zone, and `targetPercent` is the floor it keeps
// ("Keep at least N%"). A manual import or export zone that overlaps an Auto zone wins over it, so Auto zones may
// overlap manual ones; two manual zones still may not overlap.

export const ZONE_ACTIONS = ['import', 'export', 'auto']

/** The floor a new Auto zone starts with. */
export const AUTO_DEFAULT_TARGET_PERCENT = 20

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

/** "Import to 95%", "Export to 10%", "Auto, keeps at least 20%", for the zones list. */
export function zoneActionLabel(zone) {
  if (!zone) return ''
  const target = zone.targetPercent
  if (zone.action === 'auto') return `Auto, keeps at least ${target}%`
  if (zone.action === 'import') return `Import to ${target}%`
  if (zone.action === 'export') return `Export to ${target}%`
  return `${zone.action} to ${target}%`
}

/** The zone's label on the Battery % chart: the list's label, plus the rate for a manual zone. */
export function zoneChartLabel(zone) {
  if (!zone) return ''
  if (isAutoZone(zone)) return zoneActionLabel(zone)
  const rateLabel = zone.rateMode === 'fixed' ? 'at fixed rate' : 'by end of zone'
  return `${zoneActionLabel(zone)} ${rateLabel}`
}

/** The chart's label when the full one does not fit: "20%", or "Auto ≥ 20%" for an Auto zone. */
export function zoneShortChartLabel(zone) {
  if (!zone) return ''
  return isAutoZone(zone) ? `Auto ≥ ${zone.targetPercent}%` : `${zone.targetPercent}%`
}

/**
 * Draw order on the chart: Auto zones first, so the manual zones that win over them paint on top; otherwise by start.
 */
export function zonesInDrawOrder(zones) {
  if (!Array.isArray(zones)) return []
  return [...zones].sort((a, b) => {
    const autoA = isAutoZone(a) ? 0 : 1
    const autoB = isAutoZone(b) ? 0 : 1
    return autoA - autoB || a.startMinutes - b.startMinutes
  })
}
