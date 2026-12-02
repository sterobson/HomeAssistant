// Per-device heating rules: when a heater plug or radiator valve may be switched on.
//
// Stored in the device-settings blob as `heating.deviceRules`, which is either null (never
// configured, so the app uses its built-in defaults) or an object keyed by Home Assistant entity ID:
//
//   { timeWindows: [{ days, start: 'HH:mm', end: 'HH:mm' }], presence: { match, sources } | null,
//     preHeatMinutes, preHeatAuto }
//
// - `preHeatMinutes` (0–60) is how long before a warmer schedule track starts the device begins heating for it.
//   Per device since 2026-10-19. When missing, a heater plug has none and a radiator valve is on Auto (since
//   2026-10-20): the app works the time out from how fast that valve has warmed its room, and uses 30 minutes until
//   it has measured one. Fixed values for a valve are still honoured.
// - `preHeatAuto` (since 2026-10-21) says Auto or fixed outright, so a heater plug can be Auto too (owner). Missing
//   means the default for the kind of device, as above. An Auto heater with nothing measured yet has no pre-heat.
//   Whatever the pre-heat, a device still only runs while its time windows and presence rule pass.
// - `days` is the Days flags enum used by schedules (Mon = 1 ... Sun = 64, 127 = every day).
// - An `end` at or before `start` means the window runs past midnight.
// - No windows means any time. Null presence, or no sources, means no presence is needed.
// - `match` is 0 for Any and 1 for All.
// - A source is 'house' (any presence zone in use), a zone's canonical `name`, or a presence detector's id, which
//   is how a phone is chosen (since 2026-11-01; phones never count towards 'house').
//
// While the blob is null each drivable device on a room state carries its effective built-in
// `rules` and `rulesAreDefault`.

import { roomLabel } from './rooms.js'
import { parentOf, roomKey } from './roomLayout.js'

export const HOUSE_SOURCE = 'house'
export const PRESENCE_MATCH = { ANY: 0, ALL: 1 }
export const ALL_DAYS = 127

// Match DeviceRulesDto's DefaultValvePreHeatMinutes / DefaultHeaterPreHeatMinutes / MaxPreHeatMinutes in the app:
// a radiator valve pre-heats 30 minutes by default, a heater plug not at all (owner, 2026-10-19).
export const MAX_PRE_HEAT_MINUTES = 60

/** The choices offered: every 5 minutes from none to an hour. */
export const PRE_HEAT_OPTIONS = Array.from({ length: MAX_PRE_HEAT_MINUTES / 5 + 1 }, (_, i) => i * 5)

/** The value the pre-heat choice takes for Auto while it is being edited; saved as no value at all. */
export const PRE_HEAT_AUTO = 'auto'

/** The fixed pre-heat a device of this role uses when nothing is set: for a radiator valve, until Auto has data. */
export const defaultPreHeatFor = (role) => (role === 'radiatorValve' ? 30 : 0)

/**
 * Whether the pre-heat is worked out from the device's measured warm-up: Auto chosen while editing, else what
 * `preHeatAuto` says, else a radiator valve with no minutes set. Matches DeviceRulesDto.IsAutoPreHeat in the app.
 */
export const isAutoPreHeat = (rules, role) => {
  if (rules?.preHeatMinutes === PRE_HEAT_AUTO) return true
  if (rules?.preHeatAuto === true || rules?.preHeatAuto === false) return rules.preHeatAuto
  return role === 'radiatorValve' && rules?.preHeatMinutes == null
}

/**
 * The fixed pre-heat a device with these rules (or none) uses, clamped to 0–60 like the app does. For an Auto
 * valve that is the figure used until it has been measured.
 */
export const preHeatFor = (rules, role) => {
  const fallback = defaultPreHeatFor(role)
  const minutes = Number(rules?.preHeatMinutes ?? fallback)
  if (!Number.isFinite(minutes)) return fallback
  return Math.min(MAX_PRE_HEAT_MINUTES, Math.max(0, Math.round(minutes)))
}

// Display order is Monday first, matching the flag values.
export const DAYS = [
  { value: 1, short: 'M', label: 'Mon', full: 'Monday' },
  { value: 2, short: 'T', label: 'Tue', full: 'Tuesday' },
  { value: 4, short: 'W', label: 'Wed', full: 'Wednesday' },
  { value: 8, short: 'T', label: 'Thu', full: 'Thursday' },
  { value: 16, short: 'F', label: 'Fri', full: 'Friday' },
  { value: 32, short: 'S', label: 'Sat', full: 'Saturday' },
  { value: 64, short: 'S', label: 'Sun', full: 'Sunday' }
]

const WEEKDAYS = 31
const WEEKEND = 96
const TIME_PATTERN = /^([01]\d|2[0-3]):[0-5]\d$/
const DRIVABLE_ROLES = ['heaterPlug', 'radiatorValve']

const naturalCompare = (a, b) => a.localeCompare(b, undefined, { numeric: true, sensitivity: 'base' })

/** True for the devices the heating code switches, which are the only ones that carry rules. */
export const isDrivable = (device) => DRIVABLE_ROLES.includes(device?.role)

/** Rules that constrain nothing: any time, no presence needed. */
export const noRules = () => ({ timeWindows: [], presence: null })

/**
 * The rules in force for a device. Once the blob exists it is the whole truth, so a device it does
 * not mention has no rules; until then the device carries the built-in defaults.
 * @param {{ entityId: string, rules?: object|null }} device
 * @param {Record<string, object>|null|undefined} deviceRulesBlob `heating.deviceRules` from the settings
 * @returns {object|null}
 */
export const effectiveRules = (device, deviceRulesBlob) => {
  if (deviceRulesBlob != null) {
    return deviceRulesBlob[device?.entityId] ?? null
  }
  return device?.rules ?? null
}

/**
 * The blob to save when it is still null. Saving one device must not wipe the built-in defaults of
 * every other, so each drivable device's current default is written out alongside the new rules.
 * @param {object[]} allDevices every drivable device, possibly with repeats (a device can sit in two zones)
 * @param {string} entityId
 * @param {object} newRules
 * @returns {Record<string, object>}
 */
export const firstSaveMap = (allDevices, entityId, newRules) => {
  const map = {}
  for (const device of allDevices ?? []) {
    if (device?.entityId && isDrivable(device) && device.rules != null && !(device.entityId in map)) {
      map[device.entityId] = device.rules
    }
  }
  map[entityId] = newRules
  return map
}

export const daysText = (days) => {
  if (days === ALL_DAYS) return 'every day'
  if (days === WEEKDAYS) return 'Mon–Fri'
  if (days === WEEKEND) return 'Sat–Sun'
  return DAYS.filter(d => (days & d.value) !== 0).map(d => d.label).join(', ')
}

const joinList = (items, word) =>
  items.length <= 1 ? items.join('') : `${items.slice(0, -1).join(', ')} ${word} ${items[items.length - 1]}`

/**
 * A short sentence-case description, e.g. "05:30–22:00 every day · House".
 * @param {object|null} rules
 * @param {(source: string) => string} zoneLabel label for a zone name; 'house' is handled here
 * @param {string} [role] the device's role, for its default pre-heat
 */
export const summariseRules = (rules, zoneLabel = (name) => name, role = 'heaterPlug') => {
  const windows = rules?.timeWindows ?? []
  const everyDay = windows.every(w => w.days === ALL_DAYS)

  let timeText = 'Any time'
  if (windows.length > 0) {
    timeText = windows
      .map(w => {
        const range = `${w.start}–${w.end}`
        // Only a single window spells out "every day"; a list of them would repeat it on each.
        return everyDay ? range : `${range} ${daysText(w.days)}`
      })
      .join(', ')
    if (everyDay && windows.length === 1) timeText += ' every day'
  }

  // Only worth saying when it differs from the default: none for a heater, Auto for a radiator.
  const auto = isAutoPreHeat(rules, role)
  const isDefaultPreHeat = role === 'radiatorValve' ? auto : !auto && preHeatFor(rules, role) === 0
  const preHeatText = isDefaultPreHeat ? '' : auto ? ' · pre-heat Auto' : ` · pre-heat ${preHeatFor(rules, role)} min`

  const sources = rules?.presence?.sources ?? []
  if (sources.length === 0) return `${timeText} · no presence needed${preHeatText}`

  const labels = sources.map(s => (s === HOUSE_SOURCE ? 'House' : zoneLabel(s)))
  const word = rules.presence.match === PRESENCE_MATCH.ALL ? 'and' : 'or'
  return `${timeText} · ${joinList(labels, word)}${preHeatText}`
}

/**
 * Why a window cannot be saved, or null when it is fine.
 * @param {{ days: number, start: string, end: string }} window
 * @returns {string|null}
 */
export const validateWindow = (window) => {
  if (!window || !TIME_PATTERN.test(window.start ?? '')) return 'Enter a start time.'
  if (!TIME_PATTERN.test(window.end ?? '')) return 'Enter an end time.'
  if (!Number.isInteger(window.days) || (window.days & ALL_DAYS) === 0) return 'Choose at least one day.'
  return null
}

/**
 * What a presence rule can name besides 'house': every room whose state has the occupancy capability (flag 2),
 * labelled and naturally sorted, then each phone the app offers (a detector with `isPhone`, named by its id; owner,
 * 2026-11-01). Rooms sharing a name appear once. Zones whose labels clash (the den's and the dining room's "Whole
 * room") are told apart by the group each sits in, e.g. "Whole room (Den)".
 * @param {object[]} rooms rooms merged with their states
 * @param {object[]} [layoutTree] the layout (utils/roomLayout.js), for the groups
 * @returns {{ name: string, label: string, kind: 'zone'|'phone' }[]}
 */
export const presenceSources = (rooms, layoutTree = []) => {
  const byName = new Map()
  for (const room of rooms ?? []) {
    if (room && ((room.capabilities ?? 0) & 2) !== 0 && !byName.has(room.name)) {
      byName.set(room.name, { name: room.name, label: roomLabel(room), kind: 'zone', roomId: room.id })
    }
  }

  const zones = [...byName.values()]
  const labelCounts = new Map()
  for (const zone of zones) {
    const key = zone.label.toLocaleLowerCase()
    labelCounts.set(key, (labelCounts.get(key) ?? 0) + 1)
  }
  const labelled = zones.map(({ roomId, ...zone }) => {
    if (labelCounts.get(zone.label.toLocaleLowerCase()) < 2) return zone
    const group = parentOf(layoutTree ?? [], roomKey(roomId))
    return group?.name ? { ...zone, label: `${zone.label} (${group.name})` } : zone
  })

  const phones = new Map()
  for (const room of rooms ?? []) {
    for (const detector of room?.occupancy?.available ?? []) {
      if (detector?.isPhone && !phones.has(detector.id)) {
        phones.set(detector.id, { name: detector.id, label: detector.label, kind: 'phone' })
      }
    }
  }

  return [
    ...labelled.sort((a, b) => naturalCompare(a.label, b.label)),
    ...[...phones.values()].sort((a, b) => a.label.localeCompare(b.label, undefined, { sensitivity: 'base' }))
  ]
}

/** Every drivable device across the rooms, each entity once. */
export const drivableDevices = (rooms) => {
  const byEntity = new Map()
  for (const room of rooms ?? []) {
    for (const device of room?.devices ?? []) {
      if (isDrivable(device) && !byEntity.has(device.entityId)) byEntity.set(device.entityId, device)
    }
  }
  return [...byEntity.values()]
}

/** Tidies rules for saving: drops a presence rule with no sources and keeps only known fields. */
export const normaliseRules = (rules, role = 'heaterPlug') => {
  const sources = [...new Set(rules?.presence?.sources ?? [])]
  return {
    timeWindows: (rules?.timeWindows ?? []).map(w => ({ days: w.days, start: w.start, end: w.end })),
    presence: sources.length === 0
      ? null
      : { match: sources.length > 1 ? (rules.presence.match ?? PRESENCE_MATCH.ANY) : PRESENCE_MATCH.ANY, sources },
    // Auto is saved as no minutes as well, so an app too old to know preHeatAuto still reads a radiator as Auto
    // (and a heater as its default of none, the nearest it can do).
    preHeatMinutes: isAutoPreHeat(rules, role) ? null : preHeatFor(rules, role),
    preHeatAuto: isAutoPreHeat(rules, role)
  }
}
