import { describe, expect, it } from 'vitest'
import {
  ACKNOWLEDGE_TIMEOUT_MS,
  DONE_SHOWN_MS,
  RESTART_TIMEOUT_MS,
  STAGE,
  STALL_TIMEOUT_MS,
  applyProgressEvent,
  deriveUpdateState,
  progressSteps,
  serverNowMs
} from './updateProgress.js'

const OLD = '20261203120000'
const NEW = '20261203133914'
const T0 = Date.parse('2026-12-03T13:40:00Z')
const at = (ms) => new Date(T0 + ms).toISOString()

function status({ running = OLD, latest = NEW, update = null, filesReplaced, diskVersion } = {}) {
  return {
    serverTime: at(0),
    latest,
    desired: update?.version ?? null,
    running: { version: running, reportedAt: at(-60000), filesReplaced, diskVersion },
    update
  }
}

function update(stage, over = {}) {
  return {
    version: NEW,
    requestedAt: at(0),
    signalSent: true,
    signalError: null,
    stage,
    stageAt: at(0),
    detail: null,
    ...over
  }
}

const derive = (s, nowOffsetMs = 0) => deriveUpdateState(s, T0 + nowOffsetMs)

describe('nothing is claimed that has not been reported', () => {
  it('is unknown until the running and latest versions are both known', () => {
    expect(derive(null).kind).toBe('unknown')
    expect(derive(status({ running: null })).kind).toBe('unknown')
    expect(derive(status({ latest: null })).kind).toBe('unknown')
  })

  it('offers the update when the running version is behind and nothing has been requested', () => {
    const state = derive(status())
    expect(state.kind).toBe('update-available')
    expect(state.canUpdate).toBe(true)
    expect(state.inFlight).toBe(false)
    expect(state.steps).toEqual([])
  })

  it('is up to date, with no button, when the running version is the latest', () => {
    const state = derive(status({ running: NEW }))
    expect(state.kind).toBe('up-to-date')
    expect(state.canUpdate).toBe(false)
    expect(state.message).toBeNull()
  })

  it('is up to date, not pending, when the desired version equals the running one but nothing else says an update is going on', () => {
    const s = status({ running: NEW })
    s.desired = NEW // not cleared yet: the app clears it at its next check
    expect(derive(s).kind).toBe('up-to-date')
  })
})

describe('an update that is going to plan', () => {
  it('says it was requested and is waiting, until the house app speaks', () => {
    const state = derive(status({ update: update(STAGE.REQUESTED) }), 30 * 1000)
    expect(state.kind).toBe('requested')
    expect(state.inFlight).toBe(true)
    expect(state.canUpdate).toBe(false)
    expect(state.message).toContain('Waiting for the house app')
    expect(state.steps.map((step) => step.state)).toEqual(['current', 'waiting', 'waiting', 'waiting', 'waiting', 'waiting'])
  })

  it('says so when the signal could not be sent, without calling it a failure yet', () => {
    const state = derive(status({ update: update(STAGE.REQUESTED, { signalSent: false, signalError: 'timeout' }) }), 30 * 1000)
    expect(state.kind).toBe('requested')
    expect(state.message).toContain('could not be sent')
    expect(state.message).toContain('every couple of minutes')
  })

  it.each([
    [STAGE.RECEIVED, 'Received', ['done', 'current', 'waiting', 'waiting', 'waiting', 'waiting']],
    [STAGE.DOWNLOADING, 'Downloading', ['done', 'done', 'current', 'waiting', 'waiting', 'waiting']],
    [STAGE.APPLYING, 'Applying', ['done', 'done', 'done', 'current', 'waiting', 'waiting']]
  ])('shows what the house app reported: %s', (stage, label, steps) => {
    const state = derive(status({ update: update(stage) }), 10 * 1000)
    expect(state.kind).toBe(stage)
    expect(state.label).toBe(label)
    expect(state.inFlight).toBe(true)
    expect(state.steps.map((step) => step.state)).toEqual(steps)
  })

  it('shows restarting', () => {
    const state = derive(status({ update: update(STAGE.RESTARTING) }), 10 * 1000)
    expect(state.kind).toBe('restarting')
    expect(state.steps.map((step) => step.state)).toEqual(['done', 'done', 'done', 'done', 'current', 'waiting'])
  })

  it('shows the finished update for a while, then plain up to date', () => {
    const finished = status({ running: NEW, update: update(STAGE.RUNNING) })
    expect(derive(finished, 60 * 1000).kind).toBe('done')
    expect(derive(finished, 60 * 1000).steps.every((step) => step.state === 'done')).toBe(true)
    expect(derive(finished, DONE_SHOWN_MS + 1000).kind).toBe('up-to-date')
  })
})

describe('an update that is not going to plan says so plainly', () => {
  it('says the house app has not acknowledged after a few minutes', () => {
    const state = derive(status({ update: update(STAGE.REQUESTED) }), ACKNOWLEDGE_TIMEOUT_MS + 1000)
    expect(state.kind).toBe('not-acknowledged')
    expect(state.tone).toBe('error')
    expect(state.message).toContain('has not responded')
    expect(state.message).toContain('Check the Status page')
    expect(state.canUpdate).toBe(true)
    expect(state.inFlight).toBe(false)
    expect(state.steps[0].state).toBe('failed')
  })

  it('adds that the message could not be sent when that was so', () => {
    const state = derive(status({ update: update(STAGE.REQUESTED, { signalSent: false }) }), ACKNOWLEDGE_TIMEOUT_MS + 1000)
    expect(state.kind).toBe('not-acknowledged')
    expect(state.message).toContain('could not be sent')
  })

  it('is stalled when the house app reported a step and then went quiet', () => {
    const state = derive(status({ update: update(STAGE.DOWNLOADING, { requestedAt: at(-STALL_TIMEOUT_MS - 20000), stageAt: at(-STALL_TIMEOUT_MS - 1000) }) }))
    expect(state.kind).toBe('stalled')
    expect(state.message).toContain('Downloading')
    expect(state.canUpdate).toBe(true)
  })

  it('says the app has not come back when it was restarting and the old version still reports', () => {
    const state = derive(status({ update: update(STAGE.RESTARTING, { stageAt: at(-RESTART_TIMEOUT_MS - 1000) }) }))
    expect(state.kind).toBe('not-back')
    expect(state.message).toContain('still reporting')
    expect(state.canUpdate).toBe(true)
  })

  it('shows the house app\'s own reason for giving up, and offers another go', () => {
    const state = derive(status({ update: update(STAGE.FAILED, { detail: 'No download link for version 20261203133914: has it been uploaded?' }) }))
    expect(state.kind).toBe('failed')
    expect(state.label).toBe('Update failed')
    expect(state.message).toContain('No download link')
    expect(state.canUpdate).toBe(true)
    expect(state.steps).toEqual([])
  })

  it('does not treat a request for an older release as the current one', () => {
    const state = derive(status({ update: update(STAGE.REQUESTED, { version: '20261203100000' }) }), ACKNOWLEDGE_TIMEOUT_MS * 3)
    expect(state.kind).toBe('update-available')
  })
})

describe('files replaced under the running app', () => {
  it('warns whatever else is shown, with the version on disk', () => {
    const state = derive(status({ filesReplaced: true, diskVersion: NEW }), 0)
    expect(state.kind).toBe('update-available')
    expect(state.warning).toContain('replaced while it was running')
    expect(state.warning).toContain(NEW)
    expect(state.warning).toContain('restarted in Home Assistant')
  })

  it('warns even when the disk version could not be read', () => {
    const state = derive(status({ running: NEW, filesReplaced: true, diskVersion: 'unknown' }))
    expect(state.kind).toBe('up-to-date')
    expect(state.warning).toContain('replaced while it was running')
    expect(state.warning).not.toContain('unknown')
  })

  it('says to restart the add-on first when an update is offered', () => {
    const state = derive(status({ filesReplaced: true, diskVersion: NEW }), 0)
    expect(state.canUpdate).toBe(true)
    expect(state.message).toContain('Restart the add-on in Home Assistant first')
  })

  it('says so, not a generic timeout, when nothing acknowledges a request', () => {
    const state = derive(status({ filesReplaced: true, diskVersion: NEW, update: update(STAGE.REQUESTED) }), ACKNOWLEDGE_TIMEOUT_MS + 1000)
    expect(state.kind).toBe('not-acknowledged')
    expect(state.message).toContain('files were replaced while it was running')
    expect(state.message).toContain('restart the add-on in Home Assistant')
  })

  it('shows no warning when the app did not report it', () => {
    expect(derive(status()).warning).toBeNull()
    expect(derive(status({ filesReplaced: false })).warning).toBeNull()
  })

  it('uses the given formatter for versions', () => {
    const state = deriveUpdateState(status({ filesReplaced: true, diskVersion: NEW }), T0, (version) => `v-${version}`)
    expect(state.warning).toContain(`v-${NEW}`)
  })
})

describe('serverNowMs', () => {
  it('follows the server clock, not the browser\'s', () => {
    const s = { serverTime: '2026-12-03T13:40:00Z' }
    const browserFetchedAt = Date.parse('2026-12-03T09:00:00Z') // a browser clock hours out
    expect(serverNowMs(s, browserFetchedAt, browserFetchedAt)).toBe(T0)
    expect(serverNowMs(s, browserFetchedAt, browserFetchedAt + 90 * 1000)).toBe(T0 + 90 * 1000)
  })

  it('falls back to the browser clock without a server time', () => {
    expect(serverNowMs({}, 1000, 5000)).toBe(5000)
    expect(serverNowMs(null, 1000, 5000)).toBe(5000)
  })
})

describe('applyProgressEvent', () => {
  it('moves the update to the reported stage', () => {
    const next = applyProgressEvent(status({ update: update(STAGE.REQUESTED) }), { version: NEW, stage: STAGE.DOWNLOADING, stageAt: at(5000), detail: null })
    expect(next.update.stage).toBe(STAGE.DOWNLOADING)
    expect(next.update.stageAt).toBe(at(5000))
  })

  it('ignores an event for another version or an update already running, or when there is no update', () => {
    const requested = status({ update: update(STAGE.REQUESTED) })
    expect(applyProgressEvent(requested, { version: 'other', stage: STAGE.DOWNLOADING })).toBe(requested)
    const running = status({ running: NEW, update: update(STAGE.RUNNING) })
    expect(applyProgressEvent(running, { version: NEW, stage: STAGE.RESTARTING })).toBe(running)
    const none = status()
    expect(applyProgressEvent(none, { version: NEW, stage: STAGE.RECEIVED })).toBe(none)
    expect(applyProgressEvent(null, { version: NEW, stage: STAGE.RECEIVED })).toBeNull()
  })

  it('carries a failure\'s reason', () => {
    const next = applyProgressEvent(status({ update: update(STAGE.RECEIVED) }), { version: NEW, stage: STAGE.FAILED, stageAt: at(1000), detail: 'Disk full' })
    expect(next.update.detail).toBe('Disk full')
    expect(deriveUpdateState(next, T0 + 2000).kind).toBe('failed')
  })
})

describe('progressSteps', () => {
  it('draws nothing without an update, or for a failure', () => {
    expect(progressSteps(null, 'pending')).toEqual([])
    expect(progressSteps(update(STAGE.FAILED), 'error')).toEqual([])
  })
})
