/*
 * Service worker for Web Push notifications. It does nothing else.
 *
 * There is deliberately NO `fetch` handler and no cache: a worker that intercepts requests could serve a stale copy
 * of the app or, worse, of an API response (the heating and battery pages poll live state). Adding one here would
 * need a very good reason. Handlers: install and activate (take over at once), push and notificationclick.
 *
 * Payload sent by the Functions app (JSON): { title, body, tag, url, type }. Every field is optional.
 *
 * iOS and iPadOS revoke a push subscription whose pushes do not each show a notification, so the push handler
 * ALWAYS shows one, even when the payload is missing or is not JSON.
 */

const FALLBACK_TITLE = 'Home Assistant'
const FALLBACK_BODY = 'Something changed'

self.addEventListener('install', () => {
  self.skipWaiting()
})

self.addEventListener('activate', (event) => {
  event.waitUntil(self.clients.claim())
})

// Reads the push payload without ever throwing. Returns an object, possibly empty.
function readPayload(event) {
  if (!event.data) return {}

  try {
    const parsed = event.data.json()
    return parsed && typeof parsed === 'object' ? parsed : {}
  } catch (jsonError) {
    // Not JSON: treat plain text as the body.
    try {
      const text = event.data.text()
      return text ? { body: text } : {}
    } catch (textError) {
      return {}
    }
  }
}

function nonEmptyString(value) {
  return typeof value === 'string' && value.trim() !== '' ? value : null
}

// Resolves against the worker's scope, so it works under a sub-path (GitHub Pages). Anything that would leave this
// site falls back to the scope root: a notification must never open somewhere else.
function resolveTargetUrl(url) {
  const scope = self.registration.scope
  try {
    const target = new URL(typeof url === 'string' && url !== '' ? url : scope, scope)
    return target.origin === self.location.origin ? target.href : scope
  } catch (error) {
    return scope
  }
}

self.addEventListener('push', (event) => {
  const payload = readPayload(event)
  const tag = nonEmptyString(payload.tag)

  const options = {
    body: nonEmptyString(payload.body) || FALLBACK_BODY,
    icon: new URL('icons/home-180.png', self.registration.scope).href,
    data: { url: nonEmptyString(payload.url), type: nonEmptyString(payload.type) }
  }

  // A tag replaces an earlier notification with the same tag; renotify makes the replacement still alert.
  if (tag) {
    options.tag = tag
    options.renotify = true
  }

  event.waitUntil(self.registration.showNotification(nonEmptyString(payload.title) || FALLBACK_TITLE, options))
})

self.addEventListener('notificationclick', (event) => {
  event.notification.close()

  const targetUrl = resolveTargetUrl(event.notification.data && event.notification.data.url)

  event.waitUntil((async () => {
    const windowClients = await self.clients.matchAll({ type: 'window', includeUncontrolled: true })

    for (const client of windowClients) {
      try {
        // Focus first: it needs the click's permission to open a window, which a slow navigate could lose.
        const focused = 'focus' in client ? await client.focus() : client
        const target = focused || client
        if ('navigate' in target) {
          await target.navigate(targetUrl)
        }
        return
      } catch (error) {
        // This window could not be focused or moved (closed meanwhile, or not allowed): try the next one.
      }
    }

    await self.clients.openWindow(targetUrl)
  })())
})
