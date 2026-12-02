// When the battery page has to fetch again because something it shows has changed behind its back (2026-12-02: the
// prices and the plan changed at 11:00 and the open page kept the old ones).

/**
 * Whether a `battery-pricing-changed` event (the app pushed that day's prices) is for the day the page is showing.
 * An event with no readable date is taken to be for any day, so it reloads rather than risk showing stale prices.
 * @param {{ date?: string }|null|undefined} event
 * @param {string} shownDate 'YYYY-MM-DD'
 */
export function pricingEventIsForDay(event, shownDate) {
  const date = event && typeof event.date === 'string' ? event.date : null
  return date == null || date === shownDate
}

/**
 * Feed it the SignalR connection's state each time it changes: it says true when the connection has come back after
 * being lost, which is when events may have been missed and everything on the page is worth fetching again. The first
 * connection is not a reconnection (the page has just loaded its data).
 * @returns {(connected: boolean) => boolean}
 */
export function reconnectDetector() {
  let wasUp = false
  let lost = false
  return connected => {
    if (connected) {
      const back = lost
      wasUp = true
      lost = false
      return back
    }
    if (wasUp) lost = true
    return false
  }
}
