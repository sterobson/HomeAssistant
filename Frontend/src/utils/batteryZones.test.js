import { describe, expect, it } from 'vitest'
import {
  AUTO_DEFAULT_NEVER_BELOW_PERCENT,
  AUTO_DEFAULT_TARGET_PERCENT,
  DEFAULT_ZONE_ID,
  clampAutoMinPercent,
  clampNeverBelowPercent,
  hasAutoAnywhere,
  isOutsideZonesAuto,
  outsideZonesFromApi,
  outsideZonesLabel,
  outsideZonesToApi,
  uncoveredZones,
  zoneChartLabelFallbacks,
  hasOverlap,
  isAutoZone,
  isMinuteInZone,
  manualZones,
  zoneActionLabel,
  zoneAtMinute,
  zoneChartLabel,
  zoneShortChartLabel,
  zonesInDrawOrder
} from './batteryZones.js'

const zone = (ruleId, startMinutes, endMinutes, action, targetPercent = 50, extra = {}) =>
  ({ ruleId, startMinutes, endMinutes, action, targetPercent, ...extra })

const allDayAuto = zone('auto', 0, 1440, 'auto', 20)
const nightImport = zone('night', 30, 330, 'import', 95)
const eveningExport = zone('evening', 960, 1140, 'export', 10)

describe('isMinuteInZone', () => {
  it('handles plain and midnight-wrapped zones', () => {
    expect(isMinuteInZone(100, 30, 330)).toBe(true)
    expect(isMinuteInZone(330, 30, 330)).toBe(false)
    expect(isMinuteInZone(1400, 1380, 1500)).toBe(true)
    expect(isMinuteInZone(30, 1380, 1500)).toBe(true)
    expect(isMinuteInZone(90, 1380, 1500)).toBe(false)
  })
})

describe('hasOverlap', () => {
  it('still refuses two manual zones that overlap', () => {
    expect(hasOverlap({ startMinutes: 300, endMinutes: 400 }, [nightImport])).toBe(true)
    expect(hasOverlap({ startMinutes: 330, endMinutes: 400 }, [nightImport])).toBe(false)
  })

  it('lets a new zone sit inside an Auto zone', () => {
    expect(hasOverlap({ startMinutes: 600, endMinutes: 700 }, [allDayAuto, nightImport])).toBe(false)
    expect(hasOverlap({ startMinutes: 300, endMinutes: 700 }, [allDayAuto, nightImport])).toBe(true)
  })

  it('lets an Auto zone cover manual zones', () => {
    expect(hasOverlap({ ...allDayAuto, ruleId: 'new' }, [nightImport, eveningExport])).toBe(false)
  })

  it('ignores the zone being edited', () => {
    expect(hasOverlap({ ruleId: 'night', startMinutes: 0, endMinutes: 400 }, [nightImport])).toBe(false)
  })

  it('checks both parts of a wrapped zone', () => {
    expect(hasOverlap({ startMinutes: 1380, endMinutes: 1500 }, [nightImport])).toBe(true)
  })
})

describe('zoneAtMinute', () => {
  it('prefers a manual zone over the Auto zone it sits in', () => {
    const zones = [allDayAuto, nightImport, eveningExport]
    expect(zoneAtMinute(zones, 100)).toBe(nightImport)
    expect(zoneAtMinute(zones, 1000)).toBe(eveningExport)
    expect(zoneAtMinute(zones, 600)).toBe(allDayAuto)
  })

  it('is null outside every zone', () => {
    expect(zoneAtMinute([nightImport], 600)).toBeNull()
    expect(zoneAtMinute(undefined, 600)).toBeNull()
  })
})

describe('manualZones / isAutoZone', () => {
  it('leaves out the Auto zones', () => {
    expect(manualZones([allDayAuto, nightImport])).toEqual([nightImport])
    expect(isAutoZone(allDayAuto)).toBe(true)
    expect(isAutoZone(nightImport)).toBe(false)
    expect(isAutoZone(null)).toBe(false)
  })
})

describe('labels', () => {
  it('names each action for the zones list', () => {
    expect(zoneActionLabel(nightImport)).toBe('Import to 95%')
    expect(zoneActionLabel(eveningExport)).toBe('Export to 10%')
    expect(zoneActionLabel(allDayAuto)).toBe('Auto, target 20%')
    expect(zoneActionLabel({ ...allDayAuto, neverBelowPercent: 15 })).toBe('Auto, target 20%, never below 15%')
    expect(zoneActionLabel({ ...allDayAuto, neverBelowPercent: 0 })).toBe('Auto, target 20%')
  })

  it('adds the rate for a manual zone on the chart, but not for Auto', () => {
    expect(zoneChartLabel(nightImport)).toBe('Import to 95% by end of zone')
    expect(zoneChartLabel({ ...eveningExport, rateMode: 'fixed' })).toBe('Export to 10% at fixed rate')
    expect(zoneChartLabel({ ...allDayAuto, rateMode: 'fixed' })).toBe('Auto, target 20%')
    expect(zoneChartLabel({ ...allDayAuto, neverBelowPercent: 15 })).toBe('Auto, target 20%')
    expect(zoneShortChartLabel(nightImport)).toBe('95%')
    expect(zoneShortChartLabel(allDayAuto)).toBe('Auto ≥ 20%')
  })

  it('starts a new Auto zone at 20%', () => {
    expect(AUTO_DEFAULT_TARGET_PERCENT).toBe(20)
  })
})

describe('zonesInDrawOrder', () => {
  it('draws Auto zones first, then the rest by start', () => {
    expect(zonesInDrawOrder([eveningExport, nightImport, allDayAuto]).map(z => z.ruleId))
      .toEqual(['auto', 'night', 'evening'])
  })

  it('draws the default stand-ins before everything, even an Auto zone that starts earlier', () => {
    const standIn = zone(DEFAULT_ZONE_ID, 600, 700, 'auto', 20, { isDefault: true })
    const earlyAuto = zone('early', 0, 100, 'auto', 10)
    expect(zonesInDrawOrder([nightImport, earlyAuto, standIn]).map(z => z.ruleId))
      .toEqual([DEFAULT_ZONE_ID, 'early', 'night'])
  })
})

describe('the outside-zones setting', () => {
  it('is Auto with a target of 20% and never below 15% when missing, whatever is missing', () => {
    const auto20 = { behaviour: 'auto', autoMinPercent: 20, neverBelowPercent: 15 }
    expect(outsideZonesFromApi(undefined)).toEqual(auto20)
    expect(outsideZonesFromApi(null)).toEqual(auto20)
    expect(outsideZonesFromApi({ rules: [] })).toEqual(auto20)
    expect(outsideZonesFromApi({ defaultBehaviour: null, defaultAutoMinPercent: null })).toEqual(auto20)
    expect(outsideZonesFromApi({ defaultBehaviour: 'something else' })).toEqual(auto20)
  })

  it('reads self-use, in any case, and keeps the minimum for when Auto is chosen again', () => {
    expect(outsideZonesFromApi({ defaultBehaviour: 'selfUse', defaultAutoMinPercent: 35, defaultAutoNeverBelowPercent: 10 }))
      .toEqual({ behaviour: 'selfUse', autoMinPercent: 35, neverBelowPercent: 10 })
    expect(outsideZonesFromApi({ defaultBehaviour: 'SELFUSE' }).behaviour).toBe('selfUse')
  })

  it('keeps the minimum a whole percentage from 0 to 100', () => {
    expect(clampAutoMinPercent(250)).toBe(100)
    expect(clampAutoMinPercent(-3)).toBe(0)
    expect(clampAutoMinPercent('42.6')).toBe(43)
    expect(clampAutoMinPercent('')).toBe(AUTO_DEFAULT_TARGET_PERCENT)
    expect(clampAutoMinPercent('abc')).toBe(AUTO_DEFAULT_TARGET_PERCENT)
    expect(clampAutoMinPercent(undefined)).toBe(AUTO_DEFAULT_TARGET_PERCENT)
    expect(clampAutoMinPercent(0)).toBe(0)
  })

  it('keeps the never-below level a whole percentage from 0 to 100, and 0 stays 0 (off)', () => {
    expect(clampNeverBelowPercent(250)).toBe(100)
    expect(clampNeverBelowPercent(-3)).toBe(0)
    expect(clampNeverBelowPercent(0)).toBe(0)
    expect(clampNeverBelowPercent('12.4')).toBe(12)
    expect(clampNeverBelowPercent('')).toBe(AUTO_DEFAULT_NEVER_BELOW_PERCENT)
    expect(clampNeverBelowPercent(undefined)).toBe(15)
  })

  it('is posted as the three fields the app reads, and reads back the same', () => {
    expect(outsideZonesToApi({ behaviour: 'selfUse', autoMinPercent: 35, neverBelowPercent: 10 }))
      .toEqual({ defaultBehaviour: 'selfUse', defaultAutoMinPercent: 35, defaultAutoNeverBelowPercent: 10 })
    expect(outsideZonesToApi({ behaviour: 'auto', autoMinPercent: 20 }))
      .toEqual({ defaultBehaviour: 'auto', defaultAutoMinPercent: 20, defaultAutoNeverBelowPercent: 15 })
    expect(outsideZonesToApi(undefined))
      .toEqual({ defaultBehaviour: 'auto', defaultAutoMinPercent: 20, defaultAutoNeverBelowPercent: 15 })
    const state = { behaviour: 'selfUse', autoMinPercent: 55, neverBelowPercent: 0 }
    expect(outsideZonesFromApi(outsideZonesToApi(state))).toEqual(state)
  })

  it('is labelled with the zones list wording', () => {
    expect(outsideZonesLabel({ behaviour: 'selfUse', autoMinPercent: 20 })).toBe('Self-use')
    expect(outsideZonesLabel({ behaviour: 'auto', autoMinPercent: 20 })).toBe('Auto, target 20%, never below 15%')
    expect(outsideZonesLabel({ behaviour: 'auto', autoMinPercent: 45, neverBelowPercent: 30 })).toBe('Auto, target 45%, never below 30%')
    expect(outsideZonesLabel({ behaviour: 'auto', autoMinPercent: 45, neverBelowPercent: 0 })).toBe('Auto, target 45%')
    expect(isOutsideZonesAuto(undefined)).toBe(true)
  })

  it('marks the default on the chart label, but not a drawn Auto zone', () => {
    const standIn = zone(DEFAULT_ZONE_ID, 0, 1440, 'auto', 20, { isDefault: true })
    expect(zoneActionLabel(standIn)).toBe('Auto (default), target 20%')
    expect(zoneChartLabel(standIn)).toBe('Auto (default), target 20%')
    expect(zoneShortChartLabel(standIn)).toBe('Auto ≥ 20%')
    expect(zoneActionLabel(allDayAuto)).toBe('Auto, target 20%')
  })

  it('keeps the default marker in the shorter chart label while it fits', () => {
    const standIn = zone(DEFAULT_ZONE_ID, 0, 1440, 'auto', 35, { isDefault: true })
    expect(zoneChartLabelFallbacks(standIn)).toEqual(['Auto (default) ≥ 35%', 'Auto ≥ 35%'])
    expect(zoneChartLabelFallbacks(allDayAuto)).toEqual(['Auto ≥ 20%'])
    expect(zoneChartLabelFallbacks(nightImport)).toEqual(['95%'])
    expect(zoneChartLabelFallbacks(null)).toEqual([])
  })

  it('counts as Auto for the usage boost note', () => {
    expect(hasAutoAnywhere([nightImport], { behaviour: 'auto', autoMinPercent: 20 })).toBe(true)
    expect(hasAutoAnywhere([nightImport], { behaviour: 'selfUse', autoMinPercent: 20 })).toBe(false)
    expect(hasAutoAnywhere([{ action: 'auto' }], { behaviour: 'selfUse', autoMinPercent: 20 })).toBe(true)
  })
})

describe('uncoveredZones', () => {
  const auto20 = { behaviour: 'auto', autoMinPercent: 20 }
  const spans = zones => zones.map(z => [z.startMinutes, z.endMinutes])

  it('draws nothing when the gaps are self-use, which is how they look today', () => {
    expect(uncoveredZones([nightImport], { behaviour: 'selfUse', autoMinPercent: 20 })).toEqual([])
  })

  it('is the whole day when there are no zones', () => {
    const [gap] = uncoveredZones([], auto20)
    expect(gap).toMatchObject({ ruleId: DEFAULT_ZONE_ID, startMinutes: 0, endMinutes: 1440, action: 'auto', targetPercent: 20, neverBelowPercent: 15, isDefault: true })
  })

  it('is the stretches between zones, with the minimum chosen', () => {
    const gaps = uncoveredZones([nightImport, eveningExport], { behaviour: 'auto', autoMinPercent: 35 })
    // 00:00-00:30 and 22:00-24:00 are one gap across midnight; 05:30-16:00 and 19:00-22:00 are the others
    expect(spans(gaps)).toEqual([[330, 960], [1140, 1440 + 30]])
    expect(gaps.every(g => g.targetPercent === 35 && g.isDefault)).toBe(true)
  })

  it('joins the evening and the morning into one gap that wraps past midnight, like a wrapped zone', () => {
    const [gap] = uncoveredZones([zone('day', 360, 1320, 'export', 10)], auto20)
    expect(spans([gap])).toEqual([[1320, 1440 + 360]])
    expect(isMinuteInZone(1400, gap.startMinutes, gap.endMinutes)).toBe(true)
    expect(isMinuteInZone(100, gap.startMinutes, gap.endMinutes)).toBe(true)
    expect(isMinuteInZone(600, gap.startMinutes, gap.endMinutes)).toBe(false)
  })

  it('counts a drawn Auto zone as covering, so it keeps its own minimum', () => {
    const gaps = uncoveredZones([zone('auto-day', 360, 1320, 'auto', 10)], auto20)
    expect(spans(gaps)).toEqual([[1320, 1440 + 360]])
  })

  it('is empty when the zones cover the whole day', () => {
    expect(uncoveredZones([zone('all', 0, 1440, 'export', 10)], auto20)).toEqual([])
    expect(uncoveredZones([zone('a', 0, 700, 'import', 90), zone('b', 700, 1440, 'export', 10)], auto20)).toEqual([])
  })

  it('handles a wrapped zone', () => {
    const gaps = uncoveredZones([zone('night', 1380, 1500, 'import', 95)], auto20)
    // 23:00 to 01:00 is the zone, so the gap is 01:00 to 23:00
    expect(spans(gaps)).toEqual([[60, 1380]])
  })

  it('does not change the zones it is given', () => {
    const zones = [nightImport]
    uncoveredZones(zones, auto20)
    expect(zones).toEqual([nightImport])
    expect(zoneAtMinute([...zones, ...uncoveredZones(zones, auto20)], 600)?.isDefault).toBe(true)
  })
})
