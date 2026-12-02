import { readFileSync } from 'node:fs'
import { runInNewContext } from 'node:vm'
import { describe, expect, it } from 'vitest'

// Runs public/sw.js against a fake service worker scope, since a real one cannot be started in a test. Pins what the
// worker promises: every push shows a notification, a notification only ever opens a path on this site, and the worker
// has no fetch handler and no cache.

const SOURCE = readFileSync(new URL('../../public/sw.js', import.meta.url), 'utf8')
const SCOPE = 'https://home.example/'

function startWorker({ clients = [], scope = SCOPE } = {}) {
  const handlers = {}
  const shown = []
  const opened = []
  const claimed = { value: false }
  const skipped = { value: false }

  const self = {
    location: new URL(scope),
    registration: {
      scope,
      showNotification: (title, options) => {
        shown.push({ title, options })
        return Promise.resolve()
      }
    },
    clients: {
      claim: () => {
        claimed.value = true
        return Promise.resolve()
      },
      matchAll: () => Promise.resolve(clients),
      openWindow: (url) => {
        opened.push(url)
        return Promise.resolve({})
      }
    },
    skipWaiting: () => {
      skipped.value = true
    },
    addEventListener: (type, handler) => {
      handlers[type] = handler
    }
  }

  runInNewContext(SOURCE, { self, URL, console })
  return { handlers, shown, opened, claimed, skipped }
}

function pushEvent(data) {
  const waits = []
  return { event: { data, waitUntil: (promise) => waits.push(promise) }, waits }
}

function jsonData(value) {
  return { json: () => value, text: () => JSON.stringify(value) }
}

async function deliverPush(worker, data) {
  const { event, waits } = pushEvent(data)
  worker.handlers.push(event)
  await Promise.all(waits)
}

async function click(worker, url) {
  const waits = []
  let closed = false
  worker.handlers.notificationclick({
    notification: { data: url === undefined ? undefined : { url }, close: () => { closed = true } },
    waitUntil: (promise) => waits.push(promise)
  })
  await Promise.all(waits)
  return closed
}

describe('the push-only service worker', () => {
  it('registers only the handlers push needs, and no fetch handler', () => {
    const worker = startWorker()
    expect(Object.keys(worker.handlers).sort()).toEqual(['activate', 'install', 'notificationclick', 'push'])
    expect(SOURCE).not.toMatch(/\bcaches\b/)
    expect(SOURCE).not.toMatch(/addEventListener\(\s*['"]fetch['"]/)
  })

  it('takes over at once', async () => {
    const worker = startWorker()
    worker.handlers.install({})
    const waits = []
    worker.handlers.activate({ waitUntil: (promise) => waits.push(promise) })
    await Promise.all(waits)
    expect(worker.skipped.value).toBe(true)
    expect(worker.claimed.value).toBe(true)
  })

  it('shows the payload, using the tag and the url', async () => {
    const worker = startWorker()
    await deliverPush(worker, jsonData({ title: 'VPP event announced', body: 'Thu 17:00', tag: 'vpp-1', url: '/battery', type: 'vppAnnounced' }))

    expect(worker.shown).toHaveLength(1)
    expect(worker.shown[0].title).toBe('VPP event announced')
    expect(worker.shown[0].options).toMatchObject({ body: 'Thu 17:00', tag: 'vpp-1', data: { url: '/battery', type: 'vppAnnounced' } })
    expect(worker.shown[0].options.icon).toBe('https://home.example/icons/home-180.png')
  })

  it('always shows a notification, even with no payload, empty payload or text that is not JSON', async () => {
    for (const data of [null, undefined, jsonData(null), jsonData({}), jsonData([1, 2]), jsonData('text'), { json: () => { throw new SyntaxError('no') }, text: () => 'plain' }]) {
      const worker = startWorker()
      await deliverPush(worker, data)
      expect(worker.shown).toHaveLength(1)
      expect(worker.shown[0].title).toBe('Home Assistant')
      expect(worker.shown[0].options.body).toBe('Something changed')
      expect(worker.shown[0].options).not.toHaveProperty('tag')
    }
  })

  it('falls back field by field', async () => {
    const worker = startWorker()
    await deliverPush(worker, jsonData({ title: '  ', body: 5, tag: '' }))
    expect(worker.shown[0].title).toBe('Home Assistant')
    expect(worker.shown[0].options.body).toBe('Something changed')
  })

  describe('opening a notification', () => {
    function client({ focusFails = false, navigateFails = false } = {}) {
      const record = { focused: 0, navigated: [] }
      return Object.assign(record, {
        focus: () => {
          if (focusFails) return Promise.reject(new Error('cannot focus'))
          record.focused++
          return Promise.resolve(record)
        },
        navigate: (url) => {
          if (navigateFails) return Promise.reject(new Error('cannot navigate'))
          record.navigated.push(url)
          return Promise.resolve(record)
        }
      })
    }

    it('closes it and opens a window when none is open', async () => {
      const worker = startWorker()
      expect(await click(worker, '/battery')).toBe(true)
      expect(worker.opened).toEqual(['https://home.example/battery'])
    })

    it('focuses an open window and moves it to the page', async () => {
      const open = client()
      const worker = startWorker({ clients: [open] })
      await click(worker, '/heating')
      expect(open.focused).toBe(1)
      expect(open.navigated).toEqual(['https://home.example/heating'])
      expect(worker.opened).toEqual([])
    })

    it('does not open a second window when the first was focused but could not be moved', async () => {
      const worker = startWorker({ clients: [client({ navigateFails: true })] })
      await click(worker, '/heating')
      expect(worker.opened).toEqual([])
    })

    it('tries the next window when one cannot be focused, then opens a new one', async () => {
      const second = client()
      const worker = startWorker({ clients: [client({ focusFails: true }), second] })
      await click(worker, '/battery')
      expect(second.navigated).toEqual(['https://home.example/battery'])

      const lonely = startWorker({ clients: [client({ focusFails: true })] })
      await click(lonely, '/battery')
      expect(lonely.opened).toEqual(['https://home.example/battery'])
    })

    it('only ever opens a path on this site, otherwise the app\'s root', async () => {
      for (const url of ['https://evil.example/x', '//evil.example/x', 'http://home.example/x', '\\\\evil.example', '/\\evil.example', 'battery', '', undefined, 42, 'javascript:alert(1)']) {
        const worker = startWorker()
        await click(worker, url)
        expect(worker.opened).toEqual([SCOPE])
      }
    })

    it('keeps a path inside the scope when the site lives under a sub-path', async () => {
      const worker = startWorker({ scope: 'https://home.example/app/' })
      await click(worker, '/battery?x=1')
      expect(worker.opened).toEqual(['https://home.example/app/battery?x=1'])
    })
  })
})
