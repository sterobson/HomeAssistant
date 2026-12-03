// "Is everything OK?": the rules behind the status page and the red dot on the menu (2026-12-02, after a day when the
// inverter locked and ignored commands all night, the house app ran old code after a deploy, prices went stale, and a
// website update could leave the app stopped).
//
// PURE: nothing here reads the clock, the network or the page. `evaluateHealth(snapshot, now)` takes what the status page
// fetched and the time, and returns one row per thing worth checking: its level, a plain sentence, and where to go.
// Every threshold and every sentence lives in this file, so they can be changed (and reused) in one place.
//
// SHARED WITH THE PUSH NOTIFICATIONS. Their deciders are C# in the Functions and NetDaemon apps, so this file cannot
// be imported there; what is shared is the set of numbers. `HEALTH_THRESHOLDS` names each one, and where a C# constant
// says the same thing its name is given in the comment ("C#: ..."). Change both together, and say so in the commit.
// A JavaScript consumer (a future alert or digest on the site) should import `evaluateHealth` and `summariseHealth`
// rather than copy a threshold.
//
// LEVELS
//   ok      green: working
//   warn    amber: working but worth a look
//   bad     red: broken, or a thing the house depends on has stopped
//   unknown grey: not reported (an older app that does not send the field, no plan yet, or the site could not ask).
//           NEVER red: "we cannot tell" is not "it is broken".
//
// THE INPUT, `snapshot`: each source is `{ state: 'ok', data }`, `{ state: 'absent' }` (the endpoint answered "none":
// 204 or 404) or `{ state: 'failed' }` (the request failed). A source that is missing altogether has not loaded yet.
//   functionsVersion  GET version                          { version }
//   latestRelease     GET app-release/latest               { version }
//   running           GET app-release/running              { version, reportedAt, watchdog, boot, filesReplaced, diskVersion }
//   batteryHistory    GET battery-history?date=today       { points: [{ timestamp }], previousDayLastPoint }
//   energyToday       GET energy-history?date=today        { points: [{ hour }] }
//   energyYesterday   GET energy-history?date=yesterday    only fetched when today has no points yet
//   roomStates        GET room-states                      { roomStates, boiler, batteries }
//   schedules         GET schedules                        { rooms: [{ id, name, displayName }] }, for room names
//   plan              GET battery-plan                     { generatedAt, inverter, ... }
//   pricingToday, pricingTomorrow  GET battery-pricing     { points: [{ importPrice, exportPrice }] }
//   axle              GET axle-status                      { tokenSource, lastPollAt, lastPollOk, lastError, pushKeySource, ... }
//   vppEvents         GET vpp-events                       { events: [...] }

import { roomLabel } from './rooms.js'
import { isLow, LOW_BATTERY_PERCENT } from './batteries.js'
import { inverterWarning } from './inverterStatus.js'
import { parseInstant, wallClock, normaliseVppEvents, unfinishedVppEvents, vppEventNotice, HOUSE_TIME_ZONE } from './vppEvents.js'

export const LEVEL = Object.freeze({ OK: 'ok', WARN: 'warn', BAD: 'bad', UNKNOWN: 'unknown' })

const MINUTE = 60 * 1000
const HOUR = 60 * MINUTE

/**
 * Every threshold, in one place. Ages are in milliseconds unless the name says otherwise.
 *
 * Where each number comes from (so a change can be judged against what produces the data):
 *  - batteryHistory: the app pushes at least every 10 minutes (BatteryHistoryPushService.MaxPushInterval).
 *      `bad` matches the notifications' offline timeout (C#: AppOfflineDecider.HeartbeatTimeout, 30 minutes).
 *  - energyHistory: the app pushes the previous hour at about two minutes past each hour, so at any time the newest
 *      hour is the one before the current hour, apart from the first minutes of each hour.
 *  - roomStates: the app uploads room states when something in them CHANGES (a temperature, target, track, boiler or
 *      battery level), not on a timer, so a quiet house can go a while without one. That is why this can only ever be
 *      amber: the heartbeat that proves the app is alive is the battery history.
 *  - plan: the battery plan is republished about every 15 minutes (PublishPlanIfDue).
 *  - report: the app reports its running version at start-up and every 6 hours (AppUpdateService.StatusReportInterval).
 *  - axlePoll: the app asks Axle every 10 minutes (VppEventService).
 *  - tomorrowPricesFromHour: Octopus publishes tomorrow's rates about 16:00 (house time).
 */
export const HEALTH_THRESHOLDS = Object.freeze({
  batteryHistory: { warn: 20 * MINUTE, bad: 30 * MINUTE },
  energyHistoryHoursBehind: { warn: 3, bad: 4 },
  roomStates: { warn: 3 * HOUR, bad: Infinity },
  plan: { warn: 30 * MINUTE, bad: 60 * MINUTE },
  report: { warn: 7 * HOUR, bad: 25 * HOUR },
  axlePoll: { warn: 30 * MINUTE, bad: 2 * HOUR },
  tomorrowPricesFromHour: 17,
  // C#: the notifications' own low-battery level is a house setting; this is the heating page's, so the two agree.
  lowBatteryPercent: LOW_BATTERY_PERCENT
})

// --- Small helpers ------------------------------------------------------------------------------------------------

const isObject = (value) => value !== null && typeof value === 'object'
const isNumber = (value) => typeof value === 'number' && Number.isFinite(value)
const asList = (value) => (Array.isArray(value) ? value : [])

/** Fragments as sentences: each starts with a capital and the lot ends with a full stop. */
const joinSentences = (parts) => `${parts.map(part => `${part.charAt(0).toUpperCase()}${part.slice(1)}`).join('. ')}.`

const loaded = (source) => isObject(source) && source.state === 'ok' && isObject(source.data)
const failed = (source) => isObject(source) && source.state === 'failed'
const absent = (source) => isObject(source) && source.state === 'absent'

/** Wraps an answer for the snapshot. */
export const okSource = (data) => ({ state: 'ok', data })
export const absentSource = () => ({ state: 'absent' })
export const failedSource = () => ({ state: 'failed' })

/** The worst of some levels, ignoring unknown unless everything is unknown. */
export function worstLevel(levels) {
  if (levels.includes(LEVEL.BAD)) return LEVEL.BAD
  if (levels.includes(LEVEL.WARN)) return LEVEL.WARN
  if (levels.includes(LEVEL.OK)) return LEVEL.OK
  return LEVEL.UNKNOWN
}

/** "just now", "12 min ago", "3 h ago", "2 days ago". `ms` is how long ago. */
export function formatAgo(ms) {
  if (!isNumber(ms)) return 'at an unknown time'
  const minutes = Math.floor(Math.max(0, ms) / MINUTE)
  if (minutes < 1) return 'just now'
  if (minutes < 60) return `${minutes} min ago`
  const hours = Math.floor(minutes / 60)
  if (hours < 48) return `${hours} h ago`
  return `${Math.floor(hours / 24)} days ago`
}

/** The age of an instant at `now` in milliseconds, or null when it cannot be read. */
export function ageOf(instant, now) {
  const date = parseInstant(instant)
  return date ? now.getTime() - date.getTime() : null
}

/** The level for an age against a pair of thresholds. A negative age (a clock a little ahead) is fine. */
export function levelForAge(ageMs, { warn, bad }) {
  if (!isNumber(ageMs)) return LEVEL.UNKNOWN
  if (ageMs > bad) return LEVEL.BAD
  if (ageMs > warn) return LEVEL.WARN
  return LEVEL.OK
}

/** The app's version stamps are 'yyyyMMddHHmmss' UTC: "2 Dec 09:24". Anything else is shown as it is. */
export function formatReleaseVersion(version) {
  if (typeof version !== 'string' || !/^\d{14}$/.test(version)) return version ? String(version) : 'unknown'
  const iso = `${version.slice(0, 4)}-${version.slice(4, 6)}-${version.slice(6, 8)}T${version.slice(8, 10)}:${version.slice(10, 12)}:${version.slice(12, 14)}Z`
  const date = new Date(iso)
  if (isNaN(date.getTime())) return version
  return new Intl.DateTimeFormat('en-GB', {
    timeZone: HOUSE_TIME_ZONE,
    day: 'numeric',
    month: 'short',
    hour: '2-digit',
    minute: '2-digit',
    hourCycle: 'h23'
  }).format(date)
}

// A sentence starts with a capital even when it starts with a room name the owner typed in lower case ("den").
const row = (id, group, title, level, text, extra = {}) =>
  ({ id, group, title, level, text: `${text.charAt(0).toUpperCase()}${text.slice(1)}`, detail: '', link: null, ...extra })

const LINKS = {
  settings: { menu: 'system', label: 'Open system settings' },
  battery: { to: '/battery', label: 'Open the battery page' },
  heating: { to: '/heating', label: 'Open the heating page' }
}

const notLoaded = (id, group, title, what) =>
  row(id, group, title, LEVEL.UNKNOWN, `Could not check ${what}.`, { detail: 'The site could not load it just now.' })

/** A source that is missing, failed or absent becomes a grey row; null when it is loaded and usable. */
function unavailable(source, id, group, title, what, absentText) {
  if (loaded(source)) return null
  if (absent(source)) return row(id, group, title, LEVEL.UNKNOWN, absentText ?? `Nothing reported about ${what} yet.`)
  return notLoaded(id, group, title, what)
}

// --- The rows -----------------------------------------------------------------------------------------------------

/** The newest time the app has been heard from, from the battery history (the 10-minute heartbeat). */
export function newestBatteryReading(source) {
  if (!loaded(source)) return null
  const stamps = [
    ...(Array.isArray(source.data.points) ? source.data.points.map(point => point?.timestamp) : []),
    source.data.previousDayLastPoint?.timestamp
  ]
    .map(parseInstant)
    .filter(Boolean)
  return stamps.length ? new Date(Math.max(...stamps.map(date => date.getTime()))) : null
}

function checkApp(snapshot, now) {
  const id = 'app'
  const title = 'Home Assistant app'
  const { running, latestRelease } = snapshot
  const missing = unavailable(running, id, 'System', title, 'the house app')
  if (missing) return { ...missing, link: LINKS.settings }

  const { version, reportedAt, watchdog, filesReplaced } = running.data
  if (!version) {
    return row(id, 'System', title, LEVEL.UNKNOWN, 'The house app has not reported a version yet.', { link: LINKS.settings })
  }

  const levels = []
  const parts = [`Running ${formatReleaseVersion(version)}`]

  const age = ageOf(reportedAt, now)
  // An app that sends no watchdog is from before the six-hourly report: it reports once, at start-up, so an old report
  // is normal for it and says nothing.
  if (isNumber(age)) {
    parts[0] += `, last reported ${formatAgo(age)}`
    if (watchdog === true || watchdog === false) levels.push(levelForAge(age, HEALTH_THRESHOLDS.report))
  }

  let detail = ''
  const latest = loaded(latestRelease) ? latestRelease.data.version : null
  if (latest && version) {
    if (latest === version) {
      parts.push('matches the latest release')
    } else if (String(latest) > String(version)) {
      levels.push(LEVEL.WARN)
      parts.push(`a newer release (${formatReleaseVersion(latest)}) has been uploaded`)
      detail = 'The house is running older code than the latest upload. Update it from the system settings.'
    } else {
      parts.push('newer than the latest upload')
    }
  } else {
    parts.push('latest release not known')
  }

  if (watchdog === false) {
    levels.push(LEVEL.WARN)
    parts.push('the add-on watchdog is off, so Home Assistant will not restart the app if it stops')
  } else if (watchdog === true) {
    parts.push('watchdog on')
  } else {
    parts.push('watchdog not reported')
  }

  // The app noticed that the files it runs from were replaced while it was running (a deploy that copied over the running
  // add-on). A .NET process cannot be trusted after that, and cannot apply a website update: it needs the add-on restarted.
  if (filesReplaced === true) {
    levels.push(LEVEL.WARN)
    parts.push('its files were replaced while it was running, so it needs the add-on restarted in Home Assistant')
    detail = 'After files are copied over a running add-on the app can fail in odd ways, including not acting on a website update. Restart the add-on.'
  }

  if (isNumber(age) && levelForAge(age, HEALTH_THRESHOLDS.report) !== LEVEL.OK && (watchdog === true || watchdog === false)) {
    detail = detail || 'It reports every six hours, so it may have stopped. The battery history row says whether data is still arriving.'
  }

  const level = levels.length ? worstLevel(levels) : LEVEL.OK
  return row(id, 'System', title, level, joinSentences(parts), { detail, link: LINKS.settings })
}

function checkFunctions(snapshot) {
  const id = 'functions'
  const title = 'Functions app'
  const source = snapshot.functionsVersion
  if (loaded(source) && source.data.version) {
    return row(id, 'System', title, LEVEL.OK, `Answering. Version ${source.data.version}.`)
  }
  if (failed(source)) {
    return row(id, 'System', title, LEVEL.BAD, 'The Functions app is not answering, so nothing on this page can be trusted.', {
      detail: 'Everything the website shows comes through it.'
    })
  }
  if (loaded(source)) return row(id, 'System', title, LEVEL.OK, 'Answering, but it did not say its version.')
  return notLoaded(id, 'System', title, 'the Functions app')
}

function checkBatteryHistory(snapshot, now) {
  const id = 'batteryHistory'
  const title = 'Battery history'
  const missing = unavailable(snapshot.batteryHistory, id, 'Data', title, 'the battery history')
  if (missing) return { ...missing, link: LINKS.battery }

  const newest = newestBatteryReading(snapshot.batteryHistory)
  if (!newest) {
    return row(id, 'Data', title, LEVEL.BAD, 'No battery readings today or yesterday: the house app is not sending data.', { link: LINKS.battery })
  }
  const age = now.getTime() - newest.getTime()
  const level = levelForAge(age, HEALTH_THRESHOLDS.batteryHistory)
  const text = level === LEVEL.OK
    ? `Last reading ${formatAgo(age)}. It arrives about every 10 minutes.`
    : `Last reading ${formatAgo(age)}, but one should arrive about every 10 minutes. The house app may have stopped.`
  return row(id, 'Data', title, level, text, { link: LINKS.battery })
}

/** How many hours behind `now` the newest energy hour is, or null when there is none. */
export function energyHoursBehind(snapshot, now) {
  const hourNow = wallClock(now).hour
  const today = loaded(snapshot.energyToday) && Array.isArray(snapshot.energyToday.data.points) ? snapshot.energyToday.data.points : []
  const hours = today.map(point => point?.hour).filter(isNumber)
  if (hours.length) return hourNow - Math.max(...hours)

  const yesterday = loaded(snapshot.energyYesterday) && Array.isArray(snapshot.energyYesterday.data.points) ? snapshot.energyYesterday.data.points : []
  const yesterdayHours = yesterday.map(point => point?.hour).filter(isNumber)
  if (yesterdayHours.length) return hourNow + 24 - Math.max(...yesterdayHours)
  return null
}

function checkEnergyHistory(snapshot, now) {
  const id = 'energyHistory'
  const title = 'Energy history'
  const missing = unavailable(snapshot.energyToday, id, 'Data', title, 'the energy history')
  if (missing) return { ...missing, link: LINKS.battery }

  const behind = energyHoursBehind(snapshot, now)
  if (behind === null) {
    return row(id, 'Data', title, LEVEL.WARN, 'No energy readings for today or yesterday yet.', { link: LINKS.battery })
  }
  const { warn, bad } = HEALTH_THRESHOLDS.energyHistoryHoursBehind
  const level = behind >= bad ? LEVEL.BAD : behind >= warn ? LEVEL.WARN : LEVEL.OK
  const text = level === LEVEL.OK
    ? 'Up to date. A new hour arrives just after each hour.'
    : `The newest hour is ${behind} hours old, but one should arrive just after each hour.`
  return row(id, 'Data', title, level, text, { link: LINKS.battery })
}

function newestRoomUpdate(roomStates) {
  const stamps = (Array.isArray(roomStates) ? roomStates : []).map(state => parseInstant(state?.lastUpdated)).filter(Boolean)
  return stamps.length ? new Date(Math.max(...stamps.map(date => date.getTime()))) : null
}

function checkRoomStates(snapshot, now) {
  const id = 'roomStates'
  const title = 'Room states'
  const missing = unavailable(snapshot.roomStates, id, 'Data', title, 'the room states')
  if (missing) return { ...missing, link: LINKS.heating }

  const newest = newestRoomUpdate(snapshot.roomStates.data.roomStates)
  if (!newest) return row(id, 'Data', title, LEVEL.UNKNOWN, 'No room states reported yet.', { link: LINKS.heating })
  const age = now.getTime() - newest.getTime()
  const level = levelForAge(age, HEALTH_THRESHOLDS.roomStates)
  const text = level === LEVEL.OK
    ? `A room last changed ${formatAgo(age)}.`
    : `No room has changed for ${formatAgo(age).replace(' ago', '')}, which is unusually long. This only changes when a temperature or target does.`
  return row(id, 'Data', title, level, text, { link: LINKS.heating })
}

function checkPlan(snapshot, now) {
  const id = 'plan'
  const title = 'Battery plan'
  const missing = unavailable(snapshot.plan, id, 'Data', title, 'the battery plan', 'The house app has not published a battery plan yet.')
  if (missing) return { ...missing, link: LINKS.battery }

  const age = ageOf(snapshot.plan.data.generatedAt, now)
  if (!isNumber(age)) return row(id, 'Data', title, LEVEL.UNKNOWN, 'The battery plan has no time on it.', { link: LINKS.battery })
  const level = levelForAge(age, HEALTH_THRESHOLDS.plan)
  const text = level === LEVEL.OK
    ? `Made ${formatAgo(age)}. It is renewed about every 15 minutes.`
    : `Made ${formatAgo(age)}, but it should be renewed about every 15 minutes.`
  return row(id, 'Data', title, level, text, { link: LINKS.battery })
}

function checkInverter(snapshot) {
  const id = 'inverter'
  const title = 'Inverter'
  const missing = unavailable(snapshot.plan, id, 'Battery', title, 'the inverter', 'No battery plan yet, so nothing is known about the inverter.')
  if (missing) return { ...missing, link: LINKS.battery }

  const raw = snapshot.plan.data
  // A plan with no `inverter` key at all comes from an app (or a Functions app) from before it was reported; a key that
  // is null means the app looked and found no problem. They are not the same, so they do not read the same.
  if (!('inverter' in raw)) {
    return row(id, 'Battery', title, LEVEL.UNKNOWN, 'The house app does not report the inverter\'s state yet.', { link: LINKS.battery })
  }
  const warning = inverterWarning(raw)
  if (warning) {
    return row(id, 'Battery', title, LEVEL.BAD, `${warning.text}.`, { detail: warning.detail, link: LINKS.battery })
  }
  return row(id, 'Battery', title, LEVEL.OK, 'No inverter problem reported.', { link: LINKS.battery })
}

/** What is wrong with a day's prices: { missing, bad, allZero } for import and export. */
export function inspectPrices(points) {
  const list = Array.isArray(points) ? points : []
  if (list.length === 0) return { missing: true, badCount: 0, zero: [] }

  const badCount = list.filter(point => !isNumber(point?.importPrice) || !isNumber(point?.exportPrice)).length
  const zero = []
  const imports = list.map(point => point?.importPrice).filter(isNumber)
  const exports = list.map(point => point?.exportPrice).filter(isNumber)
  if (imports.length > 0 && imports.every(price => price === 0)) zero.push('import')
  if (exports.length > 0 && exports.every(price => price === 0)) zero.push('export')
  return { missing: false, badCount, zero }
}

function checkPrices(snapshot, now) {
  const id = 'prices'
  const title = 'Prices'
  const todaySource = snapshot.pricingToday
  const tomorrowSource = snapshot.pricingTomorrow
  if (!loaded(todaySource) && !absent(todaySource)) {
    return { ...notLoaded(id, 'Battery', title, 'the prices'), link: LINKS.battery }
  }

  const problems = []
  let level = LEVEL.OK

  const today = inspectPrices(loaded(todaySource) ? todaySource.data.points : [])
  if (today.missing) {
    level = LEVEL.BAD
    problems.push("today's import and export prices are missing")
  } else {
    if (today.badCount > 0) {
      level = LEVEL.BAD
      problems.push(`${today.badCount} of today's prices are missing a value`)
    }
    if (today.zero.length > 0) {
      level = LEVEL.BAD
      problems.push(`today's ${today.zero.join(' and ')} price is 0 all day`)
    }
  }

  let tomorrowText = ''
  if (loaded(tomorrowSource) || absent(tomorrowSource)) {
    const tomorrow = inspectPrices(loaded(tomorrowSource) ? tomorrowSource.data.points : [])
    const afterPublishing = wallClock(now).hour >= HEALTH_THRESHOLDS.tomorrowPricesFromHour
    if (tomorrow.missing) {
      if (afterPublishing) {
        level = worstLevel([level, LEVEL.WARN])
        problems.push("tomorrow's prices have not arrived, though Octopus publishes them about 4pm")
      } else {
        tomorrowText = "Tomorrow's prices are not published yet (Octopus publishes them about 4pm)."
      }
    } else {
      if (tomorrow.badCount > 0) {
        level = worstLevel([level, LEVEL.WARN])
        problems.push(`${tomorrow.badCount} of tomorrow's prices are missing a value`)
      }
      if (tomorrow.zero.length > 0) {
        level = worstLevel([level, LEVEL.WARN])
        problems.push(`tomorrow's ${tomorrow.zero.join(' and ')} price is 0 all day`)
      }
    }
  }

  if (problems.length > 0) {
    const sentence = problems.join('; ')
    return row(id, 'Battery', title, level, `${sentence[0].toUpperCase()}${sentence.slice(1)}.`, { link: LINKS.battery })
  }
  const text = tomorrowText
    ? `Today's import and export prices are present. ${tomorrowText}`
    : "Today's and tomorrow's import and export prices are present."
  return row(id, 'Battery', title, LEVEL.OK, text, { link: LINKS.battery })
}

function checkAxle(snapshot, now) {
  const id = 'axle'
  const title = 'Axle'
  const status = snapshot.axle
  if (absent(status)) {
    return row(id, 'Battery', title, LEVEL.UNKNOWN, 'The house app has not reported Axle yet.', { link: LINKS.battery })
  }
  if (!loaded(status)) return { ...notLoaded(id, 'Battery', title, 'Axle'), link: LINKS.battery }

  const data = status.data
  const hasToken = typeof data.tokenSource === 'string' && data.tokenSource !== 'none'
  if (!hasToken) {
    const pending = data.pendingToken === true
    return row(id, 'Battery', title, LEVEL.UNKNOWN,
      pending ? 'A token has been entered on the website and is waiting for the house app to pick it up.' : 'No Axle token is set, so grid events are not being read.',
      { link: LINKS.battery })
  }

  const levels = []
  const parts = ['Token set']

  const pollAge = ageOf(data.lastPollAt, now)
  if (data.lastPollOk === false) {
    levels.push(LEVEL.BAD)
    parts.push(`the last poll failed${data.lastError ? ` (${data.lastError})` : ''}`)
  } else if (isNumber(pollAge)) {
    const pollLevel = levelForAge(pollAge, HEALTH_THRESHOLDS.axlePoll)
    levels.push(pollLevel)
    parts.push(pollLevel === LEVEL.OK ? `last polled ${formatAgo(pollAge)}` : `last polled ${formatAgo(pollAge)}, but it should be about every 10 minutes`)
  } else {
    parts.push('not polled yet')
  }

  const next = nextEventText(snapshot.vppEvents, now)
  if (next) parts.push(next)

  return row(id, 'Battery', title, levels.length ? worstLevel(levels) : LEVEL.OK, joinSentences(parts), { link: LINKS.battery })
}

// The push send key lives in the house app (delivered by the Functions app, or Push:SendKey in its config file); the app
// reports only where it came from, on the same axle-status the Axle row reads. Not "red": the app also needs a public key
// reported and the Functions app a PushSendKey before one can arrive, so "none" is a thing to look at, not a break.
function checkPush(snapshot) {
  const id = 'push'
  const title = 'Push notifications'
  const status = snapshot.axle
  if (absent(status)) {
    return row(id, 'System', title, LEVEL.UNKNOWN, 'The house app has not reported its push send key yet.', { link: LINKS.settings })
  }
  if (!loaded(status)) return { ...notLoaded(id, 'System', title, 'the push send key'), link: LINKS.settings }

  const source = status.data.pushKeySource
  if (source === 'web') {
    return row(id, 'System', title, LEVEL.OK, 'The house app has its push send key, delivered by the Functions app.', { link: LINKS.settings })
  }
  if (source === 'settings') {
    return row(id, 'System', title, LEVEL.OK, "The house app has a push send key from its config file (Push:SendKey).", { link: LINKS.settings })
  }
  if (source === 'none') {
    return row(id, 'System', title, LEVEL.WARN, 'No push send key: the house app cannot send notifications.', {
      detail: 'The Functions app hands each house its own key once the house app has reported its public key and the Functions app has a PushSendKey setting. If it stays like this, check that setting.',
      link: LINKS.settings
    })
  }
  return row(id, 'System', title, LEVEL.UNKNOWN, 'This house app version does not report its push send key.', { link: LINKS.settings })
}

function nextEventText(source, now) {
  if (!loaded(source)) return null
  const events = unfinishedVppEvents(normaliseVppEvents(source.data.events), now)
  if (events.length === 0) return 'No event announced'
  const text = vppEventNotice(events[0], now)
  return `Next: ${text}`
}

// Room names for the heating rows, from the schedules; a room it cannot name is "Room 5".
function roomNamer(snapshot) {
  const rooms = loaded(snapshot.schedules) && Array.isArray(snapshot.schedules.data.rooms) ? snapshot.schedules.data.rooms : []
  const byId = new Map(rooms.map(room => [String(room.id), room]))
  return (roomId) => {
    const room = byId.get(String(roomId))
    return room ? roomLabel(room) : `Room ${roomId}`
  }
}

const joinNames = (names) => {
  if (names.length <= 1) return names.join('')
  return `${names.slice(0, -1).join(', ')} and ${names[names.length - 1]}`
}

function checkThermometers(snapshot, now) {
  const id = 'thermometers'
  const title = 'Thermometers'
  const missing = unavailable(snapshot.roomStates, id, 'Heating', title, 'the thermometers')
  if (missing) return { ...missing, link: LINKS.heating }

  const nameOf = roomNamer(snapshot)
  const silent = asList(snapshot.roomStates.data.roomStates).filter(state => state?.thermometerSilentSince)
  if (silent.length === 0) return row(id, 'Heating', title, LEVEL.OK, 'Every room thermometer is reporting.', { link: LINKS.heating })

  const names = silent.map(state => nameOf(state.roomId))
  const oldest = silent
    .map(state => parseInstant(state.thermometerSilentSince))
    .filter(Boolean)
    .sort((a, b) => a - b)[0]
  const since = oldest ? ` for ${formatAgo(now.getTime() - oldest.getTime()).replace(' ago', '')}` : ''
  return row(id, 'Heating', title, LEVEL.BAD,
    `${joinNames(names)} ${names.length === 1 ? 'has a thermometer' : 'have thermometers'} that has not reported${since}, so ${names.length === 1 ? 'that room is' : 'those rooms are'} not being heated.`,
    { detail: 'A room with no reading is switched off rather than left running.', link: LINKS.heating })
}

function checkValves(snapshot) {
  const id = 'valves'
  const title = 'Radiator valves'
  const missing = unavailable(snapshot.roomStates, id, 'Heating', title, 'the radiator valves')
  if (missing) return { ...missing, link: LINKS.heating }

  const nameOf = roomNamer(snapshot)
  const faults = []
  for (const state of asList(snapshot.roomStates.data.roomStates)) {
    for (const device of asList(state?.devices)) {
      if (device?.role !== 'radiatorValve') continue
      const flagged = asList(device.valveHealth).filter(issue => issue?.flagged)
      if (flagged.length > 0) faults.push(`${nameOf(state.roomId)}${device.name ? ` (${device.name})` : ''}`)
    }
  }
  if (faults.length === 0) return row(id, 'Heating', title, LEVEL.OK, 'No valve faults found.', { link: LINKS.heating })
  return row(id, 'Heating', title, LEVEL.WARN,
    `${faults.length === 1 ? 'A valve has' : `${faults.length} valves have`} a fault: ${joinNames(faults)}.`,
    { detail: 'Open the heating page, then the room, to see what was seen and when.', link: LINKS.heating })
}

function checkRelay(snapshot, now) {
  const id = 'relay'
  const title = 'Boiler relay'
  const missing = unavailable(snapshot.roomStates, id, 'Heating', title, 'the boiler relay')
  if (missing) return { ...missing, link: LINKS.heating }

  const boiler = snapshot.roomStates.data.boiler
  if (!isObject(boiler)) return row(id, 'Heating', title, LEVEL.UNKNOWN, 'The house app has not reported the boiler yet.', { link: LINKS.heating })
  if (boiler.appControlsBoiler !== true) {
    return row(id, 'Heating', title, LEVEL.OK, "The boiler runs from its own thermostat, so the app doesn't switch it.", { link: LINKS.heating })
  }
  if (boiler.relayAvailable === false) {
    return row(id, 'Heating', title, LEVEL.BAD, 'The boiler relay is unavailable, so the app cannot switch the boiler and there may be no heating.', {
      detail: 'Check the relay in Home Assistant: it may be out of range or without power.',
      link: LINKS.heating
    })
  }
  if (boiler.relayAvailable === true) {
    const since = ageOf(boiler.since, now)
    const state = boiler.believedOn ? 'on' : 'off'
    return row(id, 'Heating', title, LEVEL.OK, `The relay is working, and the boiler is ${state}${isNumber(since) ? ` (since ${formatAgo(since).replace(' ago', '')} ago)` : ''}.`, { link: LINKS.heating })
  }
  return row(id, 'Heating', title, LEVEL.UNKNOWN, "The house app does not report whether the relay is available yet.", { link: LINKS.heating })
}

function checkHeldOff(snapshot) {
  const id = 'heldOff'
  const title = 'Rooms held off by rules'
  const missing = unavailable(snapshot.roomStates, id, 'Heating', title, 'which rooms are held off')
  if (missing) return { ...missing, link: LINKS.heating }

  const nameOf = roomNamer(snapshot)
  const held = asList(snapshot.roomStates.data.roomStates).filter(state => asList(state?.devices).some(device => device?.heldOffByRules === true))
  if (held.length === 0) return row(id, 'Heating', title, LEVEL.OK, 'No room wants heat and is being held off by its rules.', { link: LINKS.heating })
  const names = held.map(state => nameOf(state.roomId))
  return row(id, 'Heating', title, LEVEL.WARN,
    `${joinNames(names)} ${names.length === 1 ? 'wants' : 'want'} heat but ${names.length === 1 ? 'is' : 'are'} held off by device rules.`,
    { detail: 'That is by design (for example no one is home), but it is the first thing to look at if a room is cold.', link: LINKS.heating })
}

function checkDeviceBatteries(snapshot) {
  const id = 'deviceBatteries'
  const title = 'Device batteries'
  const missing = unavailable(snapshot.roomStates, id, 'Heating', title, 'the device batteries')
  if (missing) return { ...missing, link: LINKS.heating }

  const batteries = snapshot.roomStates.data.batteries
  if (!Array.isArray(batteries)) {
    return row(id, 'Heating', title, LEVEL.UNKNOWN, 'The house app does not report device batteries yet.', { link: LINKS.heating })
  }
  const low = batteries.filter(isLow)
  if (low.length === 0) {
    return row(id, 'Heating', title, LEVEL.OK, `${batteries.length} device ${batteries.length === 1 ? 'battery' : 'batteries'} checked; none is at or below ${LOW_BATTERY_PERCENT}%.`, { link: LINKS.heating })
  }
  const lowest = low.reduce((a, b) => (b.percent < a.percent ? b : a))
  return row(id, 'Heating', title, LEVEL.WARN,
    `${low.length === 1 ? 'One battery is' : `${low.length} batteries are`} low. The lowest is ${lowest.name || lowest.entityId} at ${Math.round(lowest.percent)}%.`,
    { detail: low.map(battery => `${battery.name || battery.entityId}: ${Math.round(battery.percent)}%`).join('; '), link: LINKS.heating })
}

// --- The whole page -----------------------------------------------------------------------------------------------

/**
 * Every row, in the order the page shows them.
 * @param {object} snapshot see the top of this file
 * @param {Date} now
 */
export function evaluateHealth(snapshot, now = new Date()) {
  const input = isObject(snapshot) ? snapshot : {}
  const rows = [
    checkApp(input, now),
    checkFunctions(input),
    checkBatteryHistory(input, now),
    checkEnergyHistory(input, now),
    checkRoomStates(input, now),
    checkPlan(input, now),
    checkInverter(input),
    checkPrices(input, now),
    checkAxle(input, now),
    checkPush(input),
    checkThermometers(input, now),
    checkValves(input),
    checkRelay(input, now),
    checkHeldOff(input),
    checkDeviceBatteries(input)
  ]

  // If the Functions app does not answer at all, every other grey row is only a symptom: say so once, at the top.
  return rows
}

/**
 * The page's headline and the menu dot: the worst level, how many rows are in each, and a sentence.
 * `needsAttention` is the menu dot (red only: amber is for the page).
 */
export function summariseHealth(rows) {
  const list = Array.isArray(rows) ? rows : []
  const counts = { ok: 0, warn: 0, bad: 0, unknown: 0 }
  for (const item of list) {
    if (item && counts[item.level] !== undefined) counts[item.level]++
  }
  const level = worstLevel(list.map(item => item.level))

  let text
  if (list.length === 0) text = 'Checking…'
  else if (counts.bad > 0) text = counts.bad === 1 ? '1 thing is broken' : `${counts.bad} things are broken`
  else if (counts.warn > 0) text = counts.warn === 1 ? '1 thing needs a look' : `${counts.warn} things need a look`
  else if (counts.ok === 0) text = 'Nothing could be checked'
  else text = 'Everything is working'

  return { level, counts, text, needsAttention: counts.bad > 0 }
}
