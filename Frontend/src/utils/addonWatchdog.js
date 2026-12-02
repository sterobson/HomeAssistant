// What the settings menu says about the NetDaemon add-on's watchdog.
//
// The app reads `watchdog` from the Home Assistant Supervisor and reports it with its running version. It is
// true, false, or absent: an app from before it was reported sends nothing, and that must show nothing, which is
// not the same as "off".

/** "On" or "Off", or null when the app has not said. */
export function watchdogLabel(watchdog) {
  if (watchdog === true) return 'On'
  if (watchdog === false) return 'Off'
  return null
}

/** The sentence to show under the row, only when the watchdog is known to be off. */
export function watchdogHint(watchdog) {
  if (watchdog !== false) return null
  return "Home Assistant won't restart the app if it stops. Turn on the watchdog in the add-on's settings."
}

/** Reads the watchdog from an API answer or a `version-report` event: only a real boolean counts. */
export function readWatchdog(data) {
  return typeof data?.watchdog === 'boolean' ? data.watchdog : null
}
