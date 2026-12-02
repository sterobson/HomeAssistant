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

// Reads the push payload without ever throwing. Returns an object, possibly empty: a missing, empty or non-JSON
// payload gives the fallback title and body below, never a silent push.
function readPayload(event) {
  if (!event.data) return {}

  try {
    const parsed = event.data.json()
    return parsed && typeof parsed === 'object' && !Array.isArray(parsed) ? parsed : {}
  } catch (jsonError) {
    return {}
  }
}

function nonEmptyString(value) {
  return typeof value === 'string' && value.trim() !== '' ? value : null
}

// The page a notification opens. Only a path on this site is accepted ("/battery", "/heating?x=1"): anything else
// (an absolute URL, "//host", a backslash trick, nothing at all) opens the scope root, because a notification must
// never be made to open somewhere else. A path is resolved under the worker's scope, so it also works when the site
// lives under a sub-path (GitHub Pages).
function resolveTargetUrl(url) {
  const scope = self.registration.scope
  if (typeof url !== 'string' || !url.startsWith('/') || url.startsWith('//') || url.includes('\\')) {
    return scope
  }

  try {
    const target = new URL(url.slice(1), scope)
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
      let focused = null
      try {
        // Focus first: it needs the click's permission to open a window, which a slow navigate could lose.
        focused = 'focus' in client ? await client.focus() : client
      } catch (error) {
        // This window cannot be focused (closed meanwhile, or not allowed): try the next one.
        continue
      }

      // The window is now in front. If it cannot be moved to the page, it still is the app's window, so stop here
      // rather than open a second one.
      try {
        const target = focused || client
        if ('navigate' in target) {
          await target.navigate(targetUrl)
        }
      } catch (error) {
        // Left on whatever page it was showing.
      }
      return
    }

    await self.clients.openWindow(targetUrl)
  })())
})
