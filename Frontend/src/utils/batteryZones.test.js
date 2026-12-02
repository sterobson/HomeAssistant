import { describe, expect, it } from 'vitest'
import {
  AUTO_DEFAULT_TARGET_PERCENT,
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
    expect(zoneActionLabel(allDayAuto)).toBe('Auto, keeps at least 20%')
  })

  it('adds the rate for a manual zone on the chart, but not for Auto', () => {
    expect(zoneChartLabel(nightImport)).toBe('Import to 95% by end of zone')
    expect(zoneChartLabel({ ...eveningExport, rateMode: 'fixed' })).toBe('Export to 10% at fixed rate')
    expect(zoneChartLabel({ ...allDayAuto, rateMode: 'fixed' })).toBe('Auto, keeps at least 20%')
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
})
