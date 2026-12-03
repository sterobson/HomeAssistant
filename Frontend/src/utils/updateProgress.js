// What the settings menu says about an update of the house app, worked out from what the house app and the Functions app
// have recorded, never from the fact that the button was pressed.
//
// The answer is `GET app-release/update-status`: the latest release, the running version the house app last reported
// (with whether it noticed its own files being replaced), the desired version, the record of the last request
// ({ version, requestedAt, signalSent, signalError, stage, stageAt, detail }) and the server's clock. Judging "no answer yet"
// against the server's clock means a wrong clock on the phone cannot invent or hide a timeout.
//
// Stages, in order: requested (written by the Functions app when the button is pressed), received, downloading, applying,
// restarting (reported by the house app), running (written by the Functions app when the house app reports exactly that
// version). `failed` is the house app giving up, with the reason. Mirrors Backend/App/Shared/AppUpdateStages.cs.

export const STAGE = {
  REQUESTED: 'requested',
  RECEIVED: 'received',
  DOWNLOADING: 'downloading',
  APPLYING: 'applying',
  RESTARTING: 'restarting',
  RUNNING: 'running',
  FAILED: 'failed'
}

// The house app also polls every two minutes (AppUpdateService.PollingInterval), so a request nobody has acknowledged after
// this long means the app is offline, stuck or unable to act on it, not that it is slow.
export const ACKNOWLEDGE_TIMEOUT_MS = 4 * 60 * 1000
// Between the app's own reports: the longest step is the download and unpack.
export const STALL_TIMEOUT_MS = 5 * 60 * 1000
// From "restarting" to the new version reporting in: the restart itself takes about 15 seconds.
export const RESTART_TIMEOUT_MS = 3 * 60 * 1000
// How long a finished update is shown as just done before the row goes back to plain "up to date".
export const DONE_SHOWN_MS = 10 * 60 * 1000

const STEPS = [
  { stage: STAGE.REQUESTED, label: 'Requested' },
  { stage: STAGE.RECEIVED, label: 'House app received it' },
  { stage: STAGE.DOWNLOADING, label: 'Downloading' },
  { stage: STAGE.APPLYING, label: 'Applying' },
  { stage: STAGE.RESTARTING, label: 'Restarting' },
  { stage: STAGE.RUNNING, label: 'Running the new version' }
]

/**
 * The server's idea of "now", from an update-status answer fetched at `fetchedAtMs` (the browser's clock then) and the
 * browser's clock now. Falls back to the browser's clock for an answer without one.
 */
export function serverNowMs(status, fetchedAtMs, nowMs) {
  const server = Date.parse(status?.serverTime)
  if (Number.isNaN(server) || typeof fetchedAtMs !== 'number') return nowMs
  return server + Math.max(0, nowMs - fetchedAtMs)
}

function minutesText(ms) {
  const minutes = Math.max(1, Math.round(ms / 60000))
  return minutes === 1 ? '1 minute' : `${minutes} minutes`
}

function ageMs(iso, nowMs) {
  const at = Date.parse(iso)
  return Number.isNaN(at) ? 0 : Math.max(0, nowMs - at)
}

/**
 * The steps to draw for an update in flight or stuck: each is done, current, failed (where it stopped) or waiting. Empty
 * for a failure, since the house app reports the reason, not which step it was on, and for nothing to draw.
 */
export function progressSteps(update, tone) {
  if (!update || update.stage === STAGE.FAILED) return []
  const index = STEPS.findIndex((step) => step.stage === update.stage)
  return STEPS.map((step, i) => {
    let state = 'waiting'
    if (update.stage === STAGE.RUNNING || i < index) {
      state = 'done'
    } else if (i === index) {
      state = tone === 'error' ? 'failed' : 'current'
    }
    return { stage: step.stage, label: step.label, state }
  })
}

/**
 * What to show.
 *
 *   kind        up-to-date | update-available | requested | received | downloading | applying | restarting | done |
 *               not-acknowledged | stalled | not-back | failed | unknown
 *   label       the status badge
 *   tone        ok | info | pending | warn | error | unknown
 *   message     one or two sentences saying what is happening (or null)
 *   canUpdate   whether the "Update now" button should be offered ("Try again" after a failure)
 *   inFlight    whether an update is under way, so the page should keep asking
 *   warning     the files-replaced warning, shown whatever else is going on, or null
 *   steps       what progressSteps says
 *
 * @param status   the update-status answer, or null when it has not loaded (an older Functions app answers 404)
 * @param nowMs    the server's "now" (see serverNowMs)
 * @param format   how to show a build stamp, e.g. formatVersion
 */
export function deriveUpdateState(status, nowMs, format = (version) => version) {
  const running = status?.running?.version || null
  const latest = status?.latest || null

  const warning = status?.running?.filesReplaced === true
    ? filesReplacedWarning(status.running.diskVersion, format)
    : null

  if (!running || !latest) {
    return base('unknown', 'Unknown', 'unknown', null, { warning })
  }

  const update = status?.update || null
  const isThisRelease = update && update.version === latest

  if (running === latest) {
    if (isThisRelease && update.stage === STAGE.RUNNING && ageMs(update.stageAt, nowMs) < DONE_SHOWN_MS) {
      return base('done', 'Updated', 'ok', `The house app is running the new version, ${format(running)}.`, { warning, update })
    }
    return base('up-to-date', 'Up to date', 'ok', null, { warning })
  }

  // A newer release than the one the last request asked for, or no request at all.
  if (!isThisRelease || update.stage === STAGE.RUNNING) {
    return base('update-available', 'Update available', 'info', warning ? RESTART_FIRST : null, { warning, canUpdate: true })
  }

  if (update.stage === STAGE.FAILED) {
    const why = update.detail ? ` ${sentence(update.detail)}` : ''
    return base('failed', 'Update failed', 'error', `The house app could not apply the update.${why}`, {
      warning, update, canUpdate: true
    })
  }

  const sinceRequest = ageMs(update.requestedAt, nowMs)
  const sinceStage = ageMs(update.stageAt, nowMs)

  if (update.stage === STAGE.REQUESTED) {
    if (sinceRequest >= ACKNOWLEDGE_TIMEOUT_MS) {
      const signal = update.signalSent === false
        ? 'The message to the house app could not be sent, and it has not picked the request up when it checked either.'
        : 'The house app has not responded.'
      if (warning) {
        return base('not-acknowledged', 'Not acknowledged', 'error',
          `Requested ${minutesText(sinceRequest)} ago and the house app has not responded. Its files were replaced while it was running, so it cannot be relied on to update itself: ${RESTART_FIRST_TAIL}`,
          { warning, update, canUpdate: true })
      }
      return base('not-acknowledged', 'Not acknowledged', 'error',
        `Requested ${minutesText(sinceRequest)} ago. ${signal} It may be offline, or running files that were replaced while it was running. Check the Status page, and restart the add-on in Home Assistant if it is not responding. You can also try again.`,
        { warning, update, canUpdate: true })
    }
    const how = update.signalSent === false
      ? 'The message to the house app could not be sent, so it will find the request when it next checks (every couple of minutes).'
      : 'Waiting for the house app to pick it up. It normally takes a few seconds.'
    return base('requested', 'Requested', 'pending', how, { warning, update, inFlight: true })
  }

  if (update.stage === STAGE.RESTARTING) {
    if (sinceStage >= RESTART_TIMEOUT_MS) {
      return base('not-back', 'Not back yet', 'error',
        `The house app said it was restarting ${minutesText(sinceStage)} ago but has not reported the new version. It is still reporting ${format(running)}. Check the add-on in Home Assistant.`,
        { warning, update, canUpdate: true })
    }
    return base('restarting', 'Restarting', 'pending', 'The new version is installed and the add-on is restarting.', { warning, update, inFlight: true })
  }

  // received, downloading, applying
  if (sinceStage >= STALL_TIMEOUT_MS) {
    return base('stalled', 'Stalled', 'error',
      `The house app last reported "${stageLabel(update.stage)}" ${minutesText(sinceStage)} ago and has said nothing since. Check the add-on's log in Home Assistant.`,
      { warning, update, canUpdate: true })
  }
  return base(update.stage, stageLabel(update.stage), 'pending', stageMessage(update.stage), { warning, update, inFlight: true })
}

const RESTART_FIRST_TAIL = 'restart the add-on in Home Assistant, then update again if it is still needed.'
const RESTART_FIRST = `The house app's files were replaced while it was running, so an update from here may not be picked up. Restart the add-on in Home Assistant first.`

function base(kind, label, tone, message, extra = {}) {
  const update = extra.update || null
  return {
    kind,
    label,
    tone,
    message,
    canUpdate: extra.canUpdate === true,
    inFlight: extra.inFlight === true,
    warning: extra.warning || null,
    steps: update && (extra.inFlight || tone === 'error' || kind === 'done') ? progressSteps(update, tone) : []
  }
}

function stageLabel(stage) {
  switch (stage) {
    case STAGE.RECEIVED: return 'Received'
    case STAGE.DOWNLOADING: return 'Downloading'
    case STAGE.APPLYING: return 'Applying'
    default: return stage
  }
}

function stageMessage(stage) {
  switch (stage) {
    case STAGE.RECEIVED: return 'The house app has the request and is starting.'
    case STAGE.DOWNLOADING: return 'The house app is downloading the new version.'
    case STAGE.APPLYING: return 'The house app is installing the new version.'
    default: return null
  }
}

function sentence(text) {
  const trimmed = String(text).trim()
  return /[.!?]$/.test(trimmed) ? trimmed : `${trimmed}.`
}

function filesReplacedWarning(diskVersion, format) {
  const on = diskVersion && diskVersion !== 'unknown' ? ` The version now on disk is ${format(diskVersion)}.` : ''
  return `The house app's files were replaced while it was running.${on} The app may not be able to update itself until the add-on is restarted in Home Assistant.`
}

/**
 * Applies an `update-progress` event (SignalR) to the last update-status answer, so the page moves at once. Returns a new
 * object; an event for a different version, or one that arrives after the update is already running, changes nothing.
 */
export function applyProgressEvent(status, event) {
  if (!status || !event?.version || !event.stage) return status
  const update = status.update
  if (!update || update.version !== event.version) return status
  if (update.stage === STAGE.RUNNING) return status
  return {
    ...status,
    update: {
      ...update,
      stage: event.stage,
      stageAt: event.stageAt || update.stageAt,
      detail: event.detail ?? null
    }
  }
}
