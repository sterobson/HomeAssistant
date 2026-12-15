# Frontend

Vue 3 single-page app for the house: heating schedules, battery and energy charts,
device setup, and over-the-air updates for the NetDaemon app. Talks to the Azure
Functions API in `../Backend/HomeAssistant.Functions`.

Deployed to Azure Static Web Apps at `https://homeassistant.everymilesoftware.com`.

## Running it

```bash
npm install
npm run dev          # Vite dev server on http://localhost:3000
```

Point it at an API by creating `.env.local` — see [ENVIRONMENT_SETUP.md](ENVIRONMENT_SETUP.md).
For a local backend, `VITE_API_URL=http://localhost:7071/api` plus `VITE_LOCALHOST_KEY`.

| Script | Does |
|---|---|
| `npm run dev` | Vite dev server, port 3000 |
| `npm run build` | Production build into `dist/` |
| `npm run preview` | Serve the built output |
| `npm run test` | Vitest, watch mode |
| `npm run test:run` | Vitest, single pass |
| `npm run generate-icons` | Regenerate PWA icons from SVG via `sharp` |

Tests are Vitest files next to the pure helpers in `src/utils/` (`energyDistribution`,
`roomLayout`, `rooms`, `roomDevices`, `houseModel`, `vppEvents`, `batteryDecisions`, `autoPlan`, `batteryZones`, `axleToken` and others). There are no component tests.

## Routes

`vue-router` 4 in HTML5 history mode. SPA fallback for Azure Static Web Apps is
`public/staticwebapp.config.json`.

| Route | View | Notes |
|---|---|---|
| `/` | `LandingView.vue` | Feature cards |
| `/heating` | `HeatingView.vue` | **The** heating UI — room cards, schedules, boost |
| `/battery` | `BatteryView.vue` | Battery zones, pricing, energy charts and tables |
| `/3d` | `House3DView.vue` | **3D house** (since 2026-10-22, the landing page's "3D" card): every Home Assistant device in its room, see below |
| `/status` | `StatusView.vue` | **Status** (since 2026-12-02; the landing page's "Status" card and the first item in the settings menu): one row per thing worth checking, green, amber, red or grey (not reported), with a sentence and a link to where it is fixed. See "Status page" below |
| `/manual-import` | `ManualImportView.vue` | Hidden recovery page, not linked from anywhere. Restores missing daily energy data by distributing a total across hours using another day's shape. |
| `/r/:token` | `GuestRoomView.vue` | **Guest page** opened from a zone's or group's QR code (since 2026-10-19): the zone's temperatures (a group lists each zone) and an override form (16–24 °C, up to 6 h) that stays available while one runs, so it can be changed, plus cancel. `App.vue` renders it bare — no header, menus or house-ID prompt — and it never reads or writes the house-ID cookie; it talks only to the `guest/*` endpoints with the token (`services/guestApi.js`) and refreshes every 30 s. A revoked or unknown token shows "This link is no longer valid". |

**Sharing a zone or group.** An expanded zone card has a quiet **Share** link beside "Devices (n)", and an
expanded group card one beside "Devices in …"; both open `ShareRoomModal.vue` (`room` or `group` prop) with the
QR code (the `qrcode` package, rendered in the browser), Copy link, Print, and "Revoke and make a new link"
(`services/roomShareApi.js`, which takes `{ roomId }` or `{ groupId }`).

**Boosts.** Every boost sets the exact temperature, up or down. A zone card's ⚡ stays available while its own
boost runs, so boosting again changes it. A group card has its own ⚡ (`BoostModal` with `is-group`), which puts
the same boost on every zone in the group in one save, each tagged with the group's id (`handleGroupBoost` in
`HeatingView.vue`, `groupBoost` in `utils/boosts.js`). That supersedes any boost already inside. While a group's
boost runs, everything inside it is locked: the zones' and smaller groups' ⚡ are disabled, a zone's boost card
says "Boosted with …" instead of offering Cancel, and the group itself shows "Boost running: … until …" with
**Cancel boost**, which clears only its own boost. `LayoutNode` works out each card's `lockedBy` with
`roomLockedBy` / `groupLockedBy` (tested in `boosts.test.js`). The guest page shows the same lock. The
server-side rules and the security model are in the Functions README and CLAUDE.md → "Access".

**"Ready by" boosts** (since 2026-11-09). `BoostModal` offers **Start now** (the default) or **Ready by** with a time;
the time is the next time the clock reads it, so 07:00 chosen in the evening means tomorrow (`nextOccurrence`). The
modal emits `readyBy` (a Date or null), and `boostTimes` in `utils/boosts.js` turns it into the saved `startTime`,
`readyBy` and `endTime`: with a ready-by time the hold of "Duration" (labelled **Hold for**) starts then, so
`endTime = readyBy + duration`. Guest overrides have no ready-by. Until its ready-by time a boost is *pending*
(`isBoostPending`): the card says "Boost scheduled" and the zone follows its schedule, while the NetDaemon app starts
each device early enough to arrive on time (CLAUDE.md → heating). A pending boost still counts as active for locks and
for the ⚡ "change" state, since the saved boost is what holds the zone.

**The 3D house** (`/3d`). [HouseScene.vue](src/components/HouseScene.vue) draws the plan in
[utils/houseModel.js](src/utils/houseModel.js) (tested) with three.js: rooms as floor slabs with see-through walls
(a wall two rooms share is drawn once), stairs in the hallway, both storeys (the first lifted clear of the ground
floor under "Both floors"), and one marker per device. Laminate floors, doors (standing open), windows and
open-plan gaps (`OPENINGS`, cut out of the walls by `cutOpenings`) and furniture (`FURNITURE`, built by
[houseFurniture.js](src/components/houseFurniture.js)) come from the owner's description; a fitting with `litBy`
glows while that device is on (the stick lights and the heaters). A device listed in `DEVICE_SPOTS` (by its HA
name) sits at that spot and height; any other goes in the room its Home Assistant **area** maps to
(`roomForArea`), on a grid across the room's `free` area in alphabetical order; one with no area, or an area the
plan does not know, goes on the "Not in a room" pad beside the house. A marker's shape is its kind (`deviceKind`) and its colour
its status (`deviceStatus`: amber on, grey off, red unavailable or wet, blue a reading). `OrbitControls`: drag or one
finger turns it, scroll or pinch zooms, right-drag or two fingers move it. Tapping a marker (a press that moved under
6 px) opens [HouseDeviceModal](src/components/HouseDeviceModal.vue): status, the entities that can be used, its
readings, and everything else folded away. The plan's geometry, room sizes and the area mapping all live in
`houseModel.js`; the layout was inferred from the Zigbee mesh and corrected by the owner (den on the left, front to
back), see HOME-ASSISTANT.md → Zigbee mesh. The data comes from `services/houseDevicesApi.js`: the snapshot the
NetDaemon app uploads (`GET house-devices`), a request for live states on opening and every 4 minutes
(`house-devices/watch`), and commands. Switches and lights send `turn_on` / `turn_off`, buttons `press`; the panel
shows "Sending…" until `house-device-command-result` arrives (or "No answer from the house" after 20 s), and the
switch itself only moves when the new state arrives. Only entities whose `actions` the snapshot lists can be used;
the rest show `controlledBy`.

Devices are drawn by [houseDeviceModels.js](src/components/houseDeviceModels.js): smart plugs as white UK sockets,
buttons as white push buttons, thermometers white with an LCD that shows their own reading, each with a small LED
in its state's colour; wall-mounted kinds turn to face away from the nearest wall unless their spot gives a
rotation. The household are `person` items in `FURNITURE`, drawn by [houseFigures.js](src/components/houseFigures.js)
from a short description (height, build, hair, glasses, beard), sat on their chair or standing; they can be moved
in arrange mode like any furniture. Ruth, Ste and Ellie move by [utils/household.js](src/utils/household.js)
(tested): drawn only while their phone is home (the house app's `*-phone-home` detectors, read from the room
states), Ellie at the dining table Monday to Friday 08:00–15:00, at their desk while its plug is switched on
(Ellie has none), otherwise on the sofa in front of a TV
drawing 30 W or more (den first), otherwise in the kitchen 07:00–21:00, otherwise their bedroom (Bedroom 1, and
Bedroom 3 for Ellie). Joseph stays put. The house redraws only when one of them moves. Arrange
mode shows everyone at their usual place. A heater whose plug is on shows a cone of heat out of its front.

**Signal** (the 3D page's **Signal** button, since 2026-10-22) draws the Zigbee mesh the house app sends with its
snapshot: every link, coloured by LQI band (150+ green, 100–149 amber, under 100 red), faint when weak. With a
device selected, only its links, labelled with their LQI, and its likely route to the hub, thicker. The device panel
lists the same under "Zigbee signal". ZHA reports neighbour tables, not the routes messages take, so the route is
worked out ([utils/zigbee.js](src/utils/zigbee.js), tested): a battery device goes through its parent, then the
path whose weakest link is strongest. A link's LQI is its weaker direction. In the 3D view the device panel is
docked at the side with no backdrop (`docked`), so the house and its signal lines stay visible and tappable.

**Arrange mode** (the 3D page's **Arrange** button, since 2026-10-22) is how the owner corrects the layout. Anything
can be picked and dragged: devices across their floor (dropping one in another room moves it there), furniture, and
doors, windows and open gaps, which snap to the nearest wall. [HouseArrangePanel](src/components/HouseArrangePanel.vue)
offers turning in 45° steps, height for devices, longer/shorter/deeper/shallower for furniture, wider/narrower plus
"Hinge on other side" and "Open other way" for doors, and duplicate/delete. The edits are pure helpers in
`houseModel.js` (tested) and are kept in `localStorage` (`house3d-arrangement-v3`, bumped each time an arrangement is pasted in) until the owner copies the JSON
the panel shows (`layoutJson`: `devices` in `DEVICE_SPOTS`' shape, `furniture` and `openings` as in `FURNITURE` and
`OPENINGS`) and it is pasted into `houseModel.js`. A device's key is its name in lower case, or `id:<device id>`
when two devices share a name.

The system configuration section shows the running and latest app versions and, from the app's report, the
NetDaemon add-on's watchdog (`useAppUpdate().addonWatchdog`: `true`, `false` or `null`; `utils/addonWatchdog.js`).
"Watchdog: Off" adds a hint; `null` (an older app) shows nothing.

**The update row says what the house app has reported, never that the button was pressed** (2026-12-03, not yet deployed;
Functions deployed first). [utils/updateProgress.js](src/utils/updateProgress.js) (tested) turns
`GET app-release/update-status` into the badge, a sentence, a list of steps (requested, house app received it, downloading,
applying, restarting, running the new version) and whether to offer "Update now" or "Try again". The record behind it is written
by the Functions app and the house app (see the Functions README, "Update progress"), so it survives a page reload and shows on
every device. Judged against the **server's clock** (`serverNowMs`), so a wrong clock on the phone cannot hide a timeout:
no stage from the house app within 4 minutes is "Not acknowledged" (and says whether the message could not be sent), a stage
with nothing after it for 5 minutes is "Stalled", "restarting" with the old version still reporting after 3 minutes is "Not back
yet", and a failure shows the app's own reason. When the running version is the latest it is "Up to date" with no button,
even if the desired version has not been cleared yet; a finished update shows "Updated" for 10 minutes first. If the app says
its own files were replaced while it was running (`running.filesReplaced`) a warning is shown whatever else is going on, and
`utils/health.js` makes the Status page's app row amber. `useAppUpdate` asks again every 5 s while an update is in flight
(every 30 s while it looks stuck) as well as listening for `update-progress`, so a lost event only delays the picture. A
Functions app without `update-status` (404) falls back to `latest` and `running`, with no progress.

There is no `/settings` route. Settings is a menu component, `SettingsMenu.vue`, which is
also where OTA updates are triggered.

## Installing as a phone app

`App.vue` swaps the manifest, favicon, apple-touch-icon and theme colour per page, so Home (`manifest.json`),
Heating (`manifest-heating.json`) and Battery (`manifest-battery.json`) each install as their own app.

- **Each manifest's `id` equals its `start_url`** (JSON can't carry comments, so it is noted here): without an `id`
  Chrome derives the app's identity from `start_url`, so stating it keeps the apps already installed the same app. Don't
  change an `id` or `start_url` casually, or the installed copies are treated as a different app.
- Every icon is listed twice, `purpose: "any"` (the plain icon) and `purpose: "maskable"` (`*-maskable-192/512.png`:
  artwork at 60% of the icon on a solid background, inside Android's central safe zone, since the launcher crops the
  rest). `npm run generate-icons` makes both from the SVGs.
- The page is drawn edge to edge (`viewport-fit=cover` in `index.html`), so it must keep clear of the notch, status bar
  and gesture bar itself. `index.html` defines `--safe-top`, `--safe-right`, `--safe-bottom` and `--safe-left` (the
  `env(safe-area-inset-*)` values, all 0 in an ordinary browser tab). The app header grows by `--safe-top`, `.app-main`
  and the guest page pad by the others, modal overlays use `max(1rem, var(--safe-*))`, and the full-screen mobile modals
  are shortened by the top and bottom insets. **A new fixed or bottom-anchored element, or a new modal overlay, should do
  the same.** To try it without a phone, set the variables from the console
  (`document.documentElement.style.setProperty('--safe-top', '44px')`), or emulate real insets over the DevTools protocol
  (`Emulation.setSafeAreaInsetsOverride`).

## Layout

```
src/
  views/           One per route
  components/      Shared components
  composables/     Singleton reactive state, auto-persisted
  services/        One API client per backend area
  utils/           Pure functions
```

**Composables** are singletons, not factories — importing one twice gives the same
reactive state. They persist themselves: cookies for small settings, `localStorage` for
structured JSON such as battery zone rules.

`useApiErrors`, `useAppUpdate`, `useBatteryRules`, `useDeviceSettings`, `useFormatting`,
`usePushNotifications`, `useSettings`, `useSignalR`, `useTheme`, `useToday`. (`useHeatingConfig` went with the Heating 2 page,
removed 2026-10-22.) Not a singleton: `useChartRecreation`, one per chart component, which remounts a chart whose canvas
died (see "A blank chart with a broken-image icon" below).

`reportApiError` (`useApiErrors`) feeds the red error bar under the header, and **shows only one error at a time**
(owner, 2026-12-02): with the server unreachable every request fails together, and a bar per request was noise. An error
that arrives while one is showing is dropped from the bar (each call site has already logged it to the console); the
next shows once the first is dismissed or times out after 8 s.

`useDeviceSettings` also owns the boiler control path (`boilerControlPath`,
`saveBoilerControlPath`, `BOILER_CONTROL_PATHS`), surfaced on the heating page as
**Settings → Boiler control** in `SettingsMenu.vue`. It says which of the boiler's two
control paths the house is wired to; nothing can read the physical switch at the boiler, so
the setting has to be kept in step with it by hand.

`loadSettings()` fetches the device settings once per page load, and nothing pushes later changes to the page.
Every save writes the whole blob back, so a dialog that shows or saves part of it calls `reloadSettings()` when it
opens (`RoomDevicesModal`, `ScheduleEditor`, since 2026-10-21). Before that, a page left open kept showing
occupancy ticks from when it loaded, while its device lists, which are polled, were current.

**Services** wrap `fetch` and attach auth headers: `x-functions-key` for deployed
environments, `X-Localhost-Key` when the URL is localhost. Every call is scoped by a
`houseId` read from a cookie — if it is unset the service throws, and `HouseIdModal.vue`
prompts for it.

`appReleaseApi`, `axleApi`, `batteryApi`, `batteryPlanApi`, `deviceSettingsApi`, `heatingApi`, `houseDevicesApi`, `pushApi`.

`batteryPlanApi` (since 2026-12-01) has `getDecisions(from, to)` (`GET battery-decisions`, ISO 8601 UTC, at most 40
days: `{ decisions: [{ at, state, cause, reason, zoneRuleId, vppEventStart, batteryPercent }] }`, oldest first, the
first possibly from before `from`) and `getPlan()` (`GET battery-plan`: `{ generatedAt, event, points: [{ at,
reservePercent, holdPercent, reserveCapped }], eventExceedsBattery }`, or `null` on 204; `points` is empty when the event
is in an Auto zone; it also carries the Octoplus `sessions`, see Charts). A 404 from either reads as nothing, without a toast.

`batteryApi.getVppEvents(from, to)` (since 2026-12-01) reads the Axle VPP grid events (`GET vpp-events`, optional
ISO 8601 UTC `from`/`to`; the API defaults to 31 days ago → 2 days ahead). A 404 reads as no events, so a frontend
deployed ahead of the Functions app shows nothing rather than an error toast.

**The Axle token** (since 2026-12-01; battery page → gear → **Axle VPP** tab in `BatterySetupModal.vue`) lets an
owner who cannot reach their Home Assistant give the house app its Axle API token. The site can never read a token
back, and since every endpoint and SignalR broadcast is open to anyone with the house ID, the token is **encrypted in
the browser** to the app's own RSA public key before it leaves the page: RSA-OAEP with SHA-256, the public key base64
SPKI from the status, the ciphertext base64 (`encryptAxleToken` in [utils/axleToken.js](src/utils/axleToken.js),
tested, including a decrypt with OpenSSL's OAEP SHA-256 as .NET's `RSAEncryptionPadding.OaepSHA256` does). A 2048-bit
key fits at most 190 bytes of token; a longer one is refused with a message. The token is only ever in the input's
`ref`: never logged, stored or shown. `services/axleApi.js` has `getAxleStatus()` (`GET axle-status`: `publicKey`,
`tokenSource` none/settings/web, `lastPollAt`/`lastPollOk`/`lastError`, `reportedAt`, `pendingToken`; a 404 reads as
`null` with no toast) and `setAxleToken(encryptedToken)` (`POST axle-token` with `{ encryptedToken }`; `""` removes
the token set from the website, and the app falls back to its config file's). The status lines are
`axleStatusLines` in the same util. With no `publicKey` the app has not reported in, so the input is disabled. The
modal re-reads the status just before encrypting (the key may have changed), and refetches on
`axle-status-changed` and 5 s after a save. It only adds and removes its own SignalR handler: the connection is the
battery page's.

## Status page

"Is everything OK?" (2026-12-02, after a day when the inverter locked and ignored commands all night, the house app ran
old code after a deploy, prices went stale and an update left the app stopped). **Not yet deployed; seen only against a
stub API in the browser.**

- **The rules are one pure file, [utils/health.js](src/utils/health.js)**: `evaluateHealth(snapshot, now)` returns the
  rows (`{ id, group, title, level, text, detail, link }`), `summariseHealth(rows)` the headline and `needsAttention`
  (any red). Every threshold is in `HEALTH_THRESHOLDS`, with where each cadence comes from in its comment, and every
  sentence is in that file. Tests: `health.test.js`. **The push notifications branch is C#**, so it cannot import this;
  what is shared is the numbers (`HEALTH_THRESHOLDS`, with the C# constant's name beside each that has one, e.g.
  `AppOfflineDecider.HeartbeatTimeout` = 30 minutes = `batteryHistory.bad`). Change one, change both. Anything on the
  site that wants a health verdict should call `evaluateHealth`, not copy a number.
- **Levels:** `ok` (green), `warn` (amber), `bad` (red), `unknown` (grey, "not reported"). **Grey is never red**: a
  field an older app does not send, a 204/404, or a request that failed all read as grey. A plan with no `inverter`
  key at all (older app) is grey; `inverter: null` (the app looked and found nothing) is green.
- **Rows:** the house app (version, last report, matches the latest release, watchdog), the Functions app, data freshness
  (battery history, energy history, room states, battery plan), inverter, prices (today and tomorrow, import and
  export, missing / null / NaN / all-zero), Axle (token, last poll, next event), push notifications (whether the house app
  has its push send key and where from: `pushKeySource` on the same `axle-status`; grey from an app that does not report it,
  amber for `none`, green for `web` or `settings`), and for heating: silent thermometers,
  valve faults, the boiler relay, rooms held off by rules, and low device batteries.
- **Which cadences are real:** battery history is the app's 10-minute heartbeat, so it is the row that goes red when the
  app dies. The app's own version report is only every 6 hours (an app with no `watchdog` field is from before that and is
  never judged on report age). **Room states upload only when something changes**, so they can only ever be amber (a
  quiet house can go hours). Energy history is judged by the newest `hour` against the clock (points have no timestamp),
  falling back to yesterday's last hour early in the day. Tomorrow's prices are not expected before 17:00 house time.
- **Data layer:** [services/healthApi.js](src/services/healthApi.js) fetches 12 endpoints in parallel and returns each as
  `{ state: 'ok' | 'absent' | 'failed', data }`; it **never shows an error toast** (a house with no Axle would
  otherwise complain on every refresh). [composables/useHealth.js](src/composables/useHealth.js) is a singleton that
  holds the snapshot and re-judges it every 30 s against the clock (a dead app sends no events, so nothing else would
  turn "4 min ago" into red), and refetches every 5 minutes. `App.vue` starts it on every page except the guest page.
- **The menu's red dot** (on the hamburger, and beside "Status" in the menu) shows when anything is red; it wins over
  the amber "update available" dot. The landing page's Status card shows the headline and the same red dot.
- **Refreshing:** `StatusView` refetches on `room-states-changed`, `battery-plan-changed`, `battery-pricing-changed`,
  `battery-state-changed`, `energy-history-changed`, `axle-status-changed`, `vpp-events-changed` and
  `device-settings-changed`, on the tab becoming visible again (reconnecting SignalR first), and when the settings menu's
  `version-report` handler updates the shared update state. It does **not** register `version-report` itself: the handler
  map in `useSignalR` is keyed by event name app-wide, so a second registration would replace the menu's, and removing
  it on leaving the page would silence the menu.
- **"Open system settings"** links dispatch a `open-settings-menu` window event, which `SettingsMenu` answers by opening
  at that section.

## Push notifications

Web Push to this device (since 2026-12-02; plan and the full list: [docs/NOTIFICATIONS-PLAN.md](../docs/NOTIFICATIONS-PLAN.md)).
The Functions app stores each device's subscription and sends; the NetDaemon app decides when. The site holds **no send
key and no VAPID private key**, and the VAPID **public** key is never in the bundle or an env var: it is read at run
time from `GET push-config`.

- **The service worker, [public/sw.js](public/sw.js), does push and nothing else, and caches nothing.** It handles
  `install` and `activate` (`skipWaiting`, `clients.claim`), `push` and `notificationclick`. It has **no `fetch`
  handler, never touches `caches` and precaches nothing**, so it is never asked about a request and can never serve an
  old build or a stale API answer; the page loads exactly as it did before there was a worker. Do not add caching or
  offline here without a plan of its own (the plan lists what that needs: cache keyed to the build, a reload prompt, a
  kill switch). A push **always** shows a notification, even for a missing or non-JSON payload (title "Home Assistant",
  body "Something changed"), because iOS revokes a subscription that receives silent pushes. Payload: JSON
  `{ title, body, tag, url, type }`; `tag` replaces an earlier notification with the same tag; the icon is
  `icons/home-180.png`. A tap focuses an open window and moves it to `url`, or opens one; only a path on this site
  (`/battery`) is accepted, anything else opens the scope root. [public/staticwebapp.config.json](public/staticwebapp.config.json)
  serves `/sw.js` with `Cache-Control: no-cache` so a changed worker is picked up; the `navigationFallback` is unchanged.
  To remove it, ship an `sw.js` that unregisters itself. Pinned by [src/utils/serviceWorker.test.js](src/utils/serviceWorker.test.js),
  which runs the file against a fake worker scope.
- **Registration happens only from the Notifications section's `init()`** (`usePushNotifications`), at
  `${BASE_URL}sw.js`: never from `main.js`, never on a guest `/r/<token>` page, never without a house ID, and only on a
  device where push is `ready` (not blocked, not unsupported, not an iPhone tab). A person who never opens the section
  never gets a worker.
- **iPhone and iPad** only allow web push for the app **installed to the Home Screen**, on iOS or iPadOS 16.4 or later;
  in a Safari tab `getPushSupport` says `needs-install`, the section shows that prominently and Enable stays off
  (`detectEnvironment` also treats an iPad that reports itself as a Mac with a touch screen as iOS). **The permission
  prompt must come from a tap**: `enable()` calls `Notification.requestPermission()` before anything is awaited, because
  iOS refuses a prompt that is not directly from the tap and cannot be asked again until the app is reinstalled.
  Blocked in the device's settings: the page cannot undo that, and says where to turn it back on.
- **Where things are kept.** `push-device-id` (localStorage): a GUID made once with `crypto.randomUUID()` (or from
  `crypto.getRandomValues` on an http:// address, where `randomUUID` does not exist); the server insists on a GUID.
  `push-preferences` (localStorage): this device's switches, kept even while notifications are off and sent when they are
  turned on. While subscribed a switch is also saved with `POST push-preferences` (one request, also for a whole group),
  and put back if that fails. The subscription itself (endpoint and keys) lives in the browser's push manager and, for
  sending, on the server; the page never reads it back.
- **Settings → Notifications** ([NotificationSettings.vue](src/components/NotificationSettings.vue); an accordion in
  `SettingsMenu.vue`, so on every page but the guest one): the status, why Enable is off if it is, **Enable on this
  device** / **Disable** / **Send test notification** (404, 410, 429 with `retryAfterSeconds`, 502 and 503 each have their
  own friendly text in `testResultMessage`), the switches by group (a switch per group, "mixed" while only some of its
  types are on, a `role="checkbox"`), and the house-wide settings. A server without push (`GET push-config` 404, or
  `configured: false`) shows "Server not set up yet", not an error.
- **House-wide settings** are the `notifications` key of the **device-settings** blob, saved by
  `useDeviceSettings().saveNotificationSettings` with the same load-then-guard merge as the boiler path:
  `{ quietHoursEnabled, quietHoursStart, quietHoursEnd, importCostThresholdPence }` (defaults `true`, `"23:00"`,
  `"07:00"`, `200`; `normaliseNotificationSettings`). Quiet hours and the threshold are for the whole house, because the
  NetDaemon app reads them. The threshold is typed in pounds and saved on blur or Enter, not per keystroke, and is greyed
  (still editable) while "High import cost tonight" is off for this device. **Deploy the Functions app first**: a
  `DeviceSettingsDto` without `notifications` drops it on the next save.
- **The fourteen types** (`NOTIFICATION_GROUPS` / `NOTIFICATION_TYPES` in
  [utils/pushNotifications.js](src/utils/pushNotifications.js); the ids are the server's, in
  `Backend/App/Shared/Notifications/PushNotificationDtos.cs`, and must stay in step). A type with no stored choice takes
  its own default, so a type added later never switches itself on for a device that did not ask:
  Energy: `vppAnnounced`, `vppCancelled`, `vppStartingSoon`, `vppResult`; Battery: `inverterIgnoringCommands`,
  `batteryFloorBeforeCheap`, `importCostHigh` (**off**), `solarWasted` (**off**); System: `appOffline`; Heating:
  `thermometerSilent`, `valveFault`, `boilerRelayUnavailable`; Devices: `deviceBatteryLow`. Every other type defaults
  on. The pure logic (types, defaults, group state, support detection, subscription payload, message text) is in that
  file with tests; the reactive part is `usePushNotifications`, the API calls `services/pushApi.js`
  (`push-config`, `push-subscription` GET/POST/DELETE, `push-preferences`, `push-test`, all under the house ID).
- **Checking it without a phone**: Chrome and Edge allow service workers and push on `localhost` (not tried here); the Claude desktop app's built-in
  browser pane cannot register a service worker at all, so there the section can only be checked with the browser's
  `navigator.serviceWorker` replaced by a fake (as the screenshots for this feature were). A real iPhone, with the app on
  the Home Screen and the test button, is the only proof the whole chain works.

## Real-time updates

`useSignalR` connects to the Functions SignalR hub via `/api/signalr/negotiate` and joins
the group `house-{houseId}`. Handlers are registered with `on(event, handler)`.

The events **this app consumes** are:

`room-states-changed`, `schedules-changed`,
`battery-state-changed`, `battery-history-replaced`, `energy-history-changed`,
`energy-history-replaced`, `vpp-events-changed` (the battery page refetches the VPP events),
`battery-decisions-changed` and `battery-plan-changed` (it refetches the decisions or the VPP plan),
`axle-status-changed` (the battery setup modal refetches the Axle status while open), `power-snapshot`, and for the 3D house `house-devices-changed`, `house-device-states` and
`house-device-command-result`.

The API emits several more — `battery-rules-changed`, `device-settings-changed`,
`update-available`, `update-progress`, `version-report`, and the `backfill-*` / `start-power-monitor`
commands aimed at the hardware app. The full list is in
[the API README](../Backend/HomeAssistant.Functions/README.md).

Two older PascalCase names, `RoomStatesUpdated` and `SchedulesUpdated`, still appear in
commented-out code in `services/heatingApi.js`. The live names are the kebab-case ones.

## Charts

`vue-chartjs` over Chart.js 4, with `chartjs-adapter-date-fns` for time axes. Chart.js
components must be registered explicitly. Theme colours are CSS custom properties, so
charts read them via `getComputedStyle` in `onMounted` rather than hard-coding hex values.

**A chart drawn into a fraction of its box (observed on the owner's phone, 2026-12-02, screenshot).** The canvas element was
full size but the drawing filled only its top-left ~38% × ~40%, with tiny labels: the phone's `devicePixelRatio` is about
2.6 and 1 ÷ 2.6 ≈ 0.385. So the canvas's 2D context had lost the pixel-ratio scale. Chart.js sets
`ctx.setTransform(ratio, 0, 0, ratio, 0, 0)` only when the canvas size or the ratio changes, so a context back at an
identity transform stays that way, and `chart.resize()` at an unchanged size repairs nothing. Only a reload did, which is
why it looked like a layout fault: the earlier belief that the *element* was too small was wrong (the box was fine).
The owner's diagnostic export from that phone (read 2026-12-02) shows **when**: every entry across four page loads has the
canvas at full size (395.4×620.4 in a 395×624 container, window 411×784, ratio 2.6, visible, standalone). In the bad load
(opened 08:17Z) the chart was created at full size at 0.7 s, there were normal resizes until about 08:23 (the outlook
opened and closed three times), and then **no entries at all** until the 08:55 screenshot showed the quarter-size drawing;
a reload at 08:57 was normal. Nothing resized and nothing was re-created, so the drawing lost its scale while the
installed app sat in the background. That fits Android resetting the 2D context, but the mechanism itself (a lost and
restored context, or some other reset) has not been seen: the export predates the guard's logging. Every Chart.js chart therefore registers `chartPixelRatioGuard` (`utils/chartPixelRatioGuard.js`): before each
draw it puts the scale back if it is missing, and it redraws on `contextrestored`, `visibilitychange` (to visible) and
`pageshow`. Reproduced and fixed by hand:
`ctx.resetTransform()` then `chart.render()` at 375×812, ratio 2, drew a quarter-size chart before and a full-size one
with the guard, and logged the repair. A new Chart.js chart must register the guard and the diagnostic below, **and be
recreatable** (next paragraph).

**A blank chart with a broken-image icon was the guard's own doing** (2026-12-03). The owner sometimes saw a white box
with an icon in its top-left corner instead of the battery charts, and only a reload brought them back. Their log from
the phone at 13:05 that day had nothing but `repaired (noticed by beforeDraw)` lines for both charts, every 10–20 ms,
draw scale 1 of 2.6. The cause: the guard cancelled `contextlost` (`preventDefault`). That is how WebGL asks for its
context back, but for a **2D** canvas it does the opposite and tells the browser never to restore it. What is proven
from the source code (Chromium main, read 2026-12-03; not run on the phone):
- `DispatchContextLostEvent` sets `context_restorable_ = false` when the event is cancelled. MDN says the same: "User
  code can prevent the context from being restored by calling Event.preventDefault()".
- `HTMLCanvasElement::Paint` fills a lost context's canvas white and draws `IDR_BROKENCANVAS`. That is the owner's screenshot.
- While the context is lost, `resetTransform` and `transform` return early, so `setTransform` changes nothing, and
  `getTransform` reads the reset state. So every draw found scale 1 and "repaired" it in vain.

The `contextlost` line itself was in neither log: the 40-entry log was full of repairs. Two things are inferred, not seen:
- **What lost the context** around 18 minutes after the page loaded. Most likely Android or Chrome reclaimed GPU memory.
- **What drew every frame.** The guard never calls `render()` from a draw hook, so it caused no loop. Most likely a
  finger moving over the chart (Chart.js redraws the tooltip on every `touchmove`) or an animation.

The fix, in `chartPixelRatioGuard.js` (tests in `chartPixelRatioGuard.test.js`, which fail against the old guard):
- **`contextlost` is never cancelled**, so Chrome restores the context (4 tries, 500 ms apart) and `contextrestored`
  redraws the chart.
- **While the context is lost, `beforeDraw` cancels the draw** and repairs nothing. A loss with no event counts too:
  `ctx.isContextLost()`, Chrome 99+.
- **It gives up and asks for a new chart**, logging `gave up (<why>)` once, in three cases:
  - the context is still lost 3 s after it went (`RECOVERY_WAIT_MS`), as `context still lost`;
  - a repair reads back wrong at once (`repair did not hold`: a dead context in a browser without `isContextLost`);
  - 3 draws in a row each needed one (`MAX_REPAIRS_IN_A_ROW`, `repaired on every draw`). After that it still repairs,
    silently.
- **How it asks for a new chart.** It fires a bubbling `chart-recreate` event at the canvas. The component's
  `useChartRecreation()` (`composables/useChartRecreation.js`) cancels it and bumps the chart's `:key`. Vue then
  destroys the chart and mounts a new one on a **new canvas element**, which gets a new context, the one thing a dead
  canvas cannot get back.
- **At most once a minute per chart box** (`RECREATE_COOLDOWN_MS`, keyed by the canvas's parent, which survives the
  remount), so a canvas that keeps dying cannot loop. A dead replacement refused for that reason is asked for again
  when the minute is up (`gave up (still dead after the wait)`), so it is never left blank. A refused chart that is
  drawing again is left alone.

**Probably the same cause as the small chart** (inferred). Before the guard existed, `contextlost` was not cancelled,
so Chrome restored the context, with its state reset to an identity transform. Chart.js does not set the scale again,
which is exactly the quarter-size drawing of 2026-12-02. Cancelling the event then turned that small chart into a dead
one. A `repaired (noticed by contextrestored)` line in the log would prove it.

All five Chart.js components are wired: the battery chart, the 7-day outlook (line and bars), the temperature chart,
the manual import preview and the tariff what-if rows. A new one needs `@chart-recreate="onChartRecreate"` on the element
holding the chart and `:key="chartKey"` on the vue-chartjs component. Without that, the give-up line says
`new chart: unhandled`.

**How it was checked.** The Vite page ran against a stub API at 411×784 with the pixel ratio forced to 2.6, and each
chart's context was made to behave as Chromium's lost one: `isContextLost()` true, `setTransform` a no-op, identity
transform. Then a real `contextlost` was dispatched and the chart drawn 60 times.
- With the old guard: the event was cancelled, all 60 draws "repaired" at scale 1, and the dead canvas stayed.
- With the new one: the event was not cancelled and nothing was repaired. 3 s later came `gave up (context still lost)
  … new chart: asked`, and the chart was back on a new canvas at scale 2.6, with the same datasets and plugins.
- Forcing the scale off before every draw gave `gave up (repaired on every draw) … after 3 repairs in a row` and a
  new chart.

What was not reproduced: a real GPU context loss. No page API causes one, so Chrome's own restore, and a new canvas
truly getting a working context on the phone, are unproven until it happens there.

**Chart size diagnostic** (since 2026-12-02). Every Chart.js chart registers `chartSizeDiagnostics`
(`utils/chartDiagnostics.js`), which records an entry when the chart is created and on each resize: time since load,
canvas and container size, window and `visualViewport` size, pixel ratio, visibility and standalone mode, plus the scale
the context is drawing with (`draw scale X of R`: X is `ctx.getTransform().a`, R the ratio Chart.js believes it set; a
chart drawn small has X = 1 while R is not). The guard adds an entry whenever it has to **repair** a transform (`repaired
(noticed by beforeDraw | contextrestored | visible | pageshow)`, with the scale it found), and one for each `contextlost`
and `contextrestored`, so a future occurrence is proven rather than inferred: a `repaired` line in the log after a bad
chart means the guard fixed it, and its reason says what made the transform go. Since 2026-12-03:
- A run of identical repairs is **one line with a count** (`repaired (noticed by beforeDraw) x130 until 1117.80s`), so a
  flood can no longer push the earlier lines out.
- A lost context shows as `context lost` on every line.
- The guard's `gave up (<why>)` lines say what came of asking for a new chart (`new chart: asked | unhandled | cooldown`).

The last 40 entries are kept in memory and
in `localStorage` (`chart-size-diagnostic`), so they survive a reload. To read them, **press and hold the page title in
the header for about a second** (or open any page with `?chartdebug` in the address): a read-only panel lists them by page
load, with a Copy button. Nothing shows otherwise. Remove it once the cause of the lost transform is found.

`BoilerHistoryModal.vue` (since 2026-10-21, opened from the boiler status on the heating page) is not a Chart.js
chart: the boiler is one on/off state over time, so it is a timeline strip of stretches positioned by time, with a
headline total, a hover readout, a legend of the states shown and a table of the changes. The cutting into stretches
is `utils/boilerHistory.js` (tested); inferred (backfilled) stretches are drawn hatched.

`TemperatureHistoryModal.vue` (since 2026-11-03) is the one history view for a zone and a group alike: it takes
`rooms` (the one zone, or every zone in the group) and `isGroup`, and loads for itself through `useZoneHistory`
(not a singleton: one per modal). `RoomCard` and `RoomGroupCard` ("Temperature history" in an open group) only
say what to show. A group draws the **range across its zones** (`utils/groupHistory.js`: lowest and highest
temperature and target at each moment) as two shaded bands, and everything draws **when it was heating** as a
background (`heatingBackgroundPlugin` in `TemperatureChart.vue`; its legend entry is a point-less dataset, so
toggling it hides the shading). "Heating" is **genuine**: calling for heat while the boiler was on
(`utils/heatingStretches.js`). The boiler's off time (`utils/boilerHistory.js`) is taken out of a radiator's
stretches; a heater plug is never gated by it; where the boiler is not known (nothing recorded, thermostat mode, or
it fails to load) the stretches are as recorded, which is how the chart worked before. The stats show the total,
and where a zone or group has both kinds of heat, the boiler's and the electric heater's time separately; they can
overlap, so they may add up to more than the total. Points from before 2026-11-03 do not say which source: a zone
with one kind of hardware is assumed to be that source, and a zone with both (Bedroom 1) counts it in the total
only. Boiler history only reaches back 31 days.

`BatteryChart.vue` carries two custom plugins: `zoneRenderingPlugin` (`afterDatasetsDraw`,
paints the coloured action zones and grey gaps) and `zoneInteractionPlugin`
(drag-to-create, click-to-edit).

**Axle VPP events** (since 2026-12-01). The house's battery is in Axle Energy's virtual power plant; during an
*export* event every kWh exported earns £1 on top of the export tariff. All the pure logic is
[utils/vppEvents.js](src/utils/vppEvents.js) (tested): it reads the API's instants (seven fractional digits),
drops `cancelled` events (Axle stopped announcing them before they started), maps each event to minutes of the
selected day in **Europe/London** explicitly (`vppBandsForDay`: clipped at local midnight, an event ending exactly at
midnight is not on the next day, and on the clocks-back night an event in the repeated hour keeps its real length),
writes the notice text (`vppEventNotice`) and works out costs (`netCostPence` = import − export − VPP, a missing
`vppEarningsPence` counting as 0). `BatteryView.vue` loads the events with the day and on `vpp-events-changed`, shows
one line per event that has not ended above the chart ("VPP export event: Wed 2 Dec, 17:00–18:00", "… in progress
until 18:00", "(opted out)"), and passes the day's bands to `BatteryChart` as `vppBands`. There, `vppEventPlugin`
draws them on the minutes-of-day charts (Battery %, hourly energy, hourly cost): full-height bands behind the zones,
export in `--color-warning`, import in `--color-primary`, opted-out ones faded and hatched. On the hourly energy and
cost charts the band is only a faint wash (alpha 0.06) with dashed edges and no hatching: filled, it looked like a cost
bar in the event hour and the owner read the VPP income as a cost (2026-12-01). Each band is labelled in a strip
the chart reserves above the plot (`layout.padding.top`) so it never sits on the zones' labels or edge icons. It has no
event hooks, so the zone interactions are unchanged. The battery line still uses the browser's own clock, so the two
agree only when the browser is in UK time.

**Octoplus sessions as pink bands** (owner, 2026-12-08; built, **not deployed**; checked in the browser against a stub API at
375x812 and desktop width, light and dark, never against a real house). `GET battery-plan` carries `sessions: [{ kind
("powerDown" | "powerUp" | "happyHour"), start, end, pointsPerKwh, joined }]`; an older app or server sends none and nothing
is drawn. The pure logic is [utils/octoplusSessions.js](src/utils/octoplusSessions.js) (tested). The colour is
`--color-octoplus` (`index.html`, one value for every theme). A session the house is in has a filled band with solid edges;
a Power Down only offered is paler and dashed, and says "(not joined)". Only Power Downs are ever shown as offered.
- **Day chart** (Battery %, hourly energy, hourly cost): `BatteryChart`'s `sessionBands` prop and `octoplusSessionPlugin`,
  drawn like the VPP bands and fainter on the energy and cost charts. Short names sit in their own row above the VPP
  labels; `placePills` slides one right rather than cover the one before it, and leaves it out when it would no longer be
  over its band.
- **Above the chart**: one line for each session on the shown day, e.g. "Power Down 17:00–18:00, 144 points/kWh". Not on
  the daily, monthly or yearly views.
- **"Next 7 days"**: bands behind the lines, one legend entry for the three kinds, and the session's text in the hour's
  tooltip (`outlookModel` takes the sessions). The week strip has no mark for them.
- Planned usage is also pink (`#e84393`). The two are told apart by the labels and edges, not by colour.

**What the battery did, and the VPP plan** (since 2026-12-01; owner: "so we can see WHY we imported before an
export"). `BatteryView.vue` loads the controller's decisions for the shown day's Europe/London midnight-to-midnight
window (`decisionsQueryRange`, 23 or 25 hours on clock-change days) whenever the date changes and on
`battery-decisions-changed`, and the current plan for the next VPP export event on load and on `battery-plan-changed`.
The pure logic is [utils/batteryDecisions.js](src/utils/batteryDecisions.js) (tested): `decisionSegmentsForDay` cuts the
decisions into minutes of the day (each holds until the next; the first, carried in from before the day, starts at 0;
the last runs to now on today, and on a past day is drawn to midnight with its end unknown), `planLinesForDay` clips the
plan to the day (interpolated at midnight, the last values carried on to the event's start; a cancelled event's plan is
dropped, an opted-out one's kept), plus the wording and tooltip text. In `BatteryChart.vue`, `batteryDecisionsPlugin`
draws ([utils/batteryDecisionsCanvas.js](src/utils/batteryDecisionsCanvas.js), smoke-tested on a stub context) a strip
**just below** the Battery % plot, in room the x axis leaves by pushing its labels down (tick marks off): charging in
`--color-danger`, discharging in `--color-success` (the zones' red and green), holding (battery stopped) in
`--text-secondary`, self-use a faint wash, and a decision made for the VPP hatched in `--color-warning` with "VPP" on it
when wide enough. Hovering (or tapping) it shows the shared tooltip (state, times, the controller's reason, "For the VPP
event at 17:00"; see **Tooltips**) and clears Chart.js's own. Being outside the plot area, the zone drag and click never see it. The
plan is drawn as a dashed "Kept for the VPP event" (the reserve: export zones may not export below it) and a dotted
"Event needs" line (the event's own energy: below it the battery is stopped) in `--color-warning`, named in the legend by
point-less datasets whose point style is a small canvas of the dash. Not yet seen rendered against real data.

**The reserve lines are honest about when they apply** (2026-12-02, built, not deployed; `utils/vppReserve.js`, pure,
with tests). They were first named "VPP reserve" and "Holds at", and a house with a 15 kWh battery in an Auto zone saw the
reserve flat at 100% all day and read it as the planner's aim. It was only the house's draw until the event (1 kW, fixed)
added to the event's energy and cut to a full battery; Auto was not following it at all. So:
- **No lines inside an Auto zone.** The app sends no points when the event starts in an Auto zone, and leaves out the
  stretches before it that fall in one (`BatteryPlanDto.Points`). The page applies the same rule itself (`planForZones`,
  by `zoneAtMinute`: a manual zone that overlaps an Auto one wins) as a guard against an older app, or rules edited since
  the plan was made. `normaliseBatteryPlan` therefore keeps a plan with an event and no points (it was null before), and
  `planLinesForDay` breaks the line wherever the points are more than 20 minutes apart (`gapBefore`) rather than joining
  across a stretch the app left out, and never interpolates across one at midnight.
- **What Auto plans is marked instead** (`autoEventMarker`, `plannedPercentAt`): a ring on the predicted line at the event's
  start with "Planned for the event: 62%" (`drawEventMarker`, in `batteryDecisionsPlugin`, prop `eventMarker`). The charge
  is read from the **half-hour `slots`** (the end of the slot that ends at the start, so a 19:30 start is exact), never from
  the hourly projection, which would read it between 19:00 and 20:00. The marker's point is put into the predicted line
  (`withMarkerOnLine`) so it sits on it. Only for an upcoming, export, not opted-out event that starts in an Auto zone, on
  the day shown.
- **A reserve cut to a full battery says so.** Each point carries `reserveCapped` (the backward walk wanted more than a
  full battery) and the plan `eventExceedsBattery` (the event alone is more than the battery holds above its floor). A
  capped stretch is drawn faint (`PLAN_CAPPED_ALPHA`), the legend entry becomes "Kept for the VPP event (cut to full)", and a
  note under the chart explains it (`planLegendLabels`, `planNote`). Both fields are absent from an older app's plan, which
  reads as not capped.

**Aim no higher than** (owner, 2026-12-14; page side built, committed on `claude/auto-max-frontend-889b77`, **not deployed**; the planner side is
built by another session against this contract; seen against a stub API at 375x812 and 1280x900, never against a real house). A third, **advisory** level
on an Auto zone and on the outside-zones Auto default, 100% by default (= no limit): the plan aims for each day's highest charge, from grid charging and
forecast sun together, to be at or under it by importing less beforehand, so surplus sun is not sold cheaply. More sun than forecast may still fill the
rest, and imports that clearly pay (VPP events, Happy Hours, Power Ups, good exports) may go past it. The contract with the app: an Auto rule gains
**`maxPercent`** (int 0-100) and the rules blob **`defaultAutoMaxPercent`**; a missing or null value is 100 on both sides. Rules, all in
[utils/batteryZones.js](src/utils/batteryZones.js) (tested): `clampMaxPercent(value, target)` (a whole percentage from the **target** up to 100, anything unreadable 100),
`zoneMaxPercent`, `maxPercentDescription` (the help text, "No limit: the plan may fill the battery to 100%." at 100), `levelsForTarget` / `ruleWithTarget` (the three levels
stay in order: moving the target pulls "Never below" down and pushes "Aim no higher than" up, also for the chart's target drag in `handleUpdateTarget`).
In the zone editor ([ZoneEditorModal.vue](src/components/ZoneEditorModal.vue)) the slider sits **above** "Target" for Auto zones only (range target to 100, step 1);
raising the target past it pushes it up, but only while the zone is Auto, so a manual zone's 95% target never leaves a 95% limit behind. **Saved as `maxPercent` only below 100:**
at 100 the field is left out (a missing one means 100, and `updateRule` replaces the whole rule, so editing a zone back to 100 removes it), so a zone nobody limits saves exactly what it
always did and an older Functions app that drops the field loses nothing. The zones list label gains ", aim no higher than 80%" under 100; the chart's own label does not.
On the Battery % chart `drawAutoZoneCeiling` ([utils/batteryZonesCanvas.js](src/utils/batteryZonesCanvas.js), smoke-tested) draws a faint dashed line at the level across each
Auto segment, the default's gaps included, with a small "aim ≤ 80%" caption on the widest segment, only where the level is under 100 ("never below" is not drawn; the target is drawn in the same style, below; the chart has no legend or tooltip entries for levels, so none was added). **Deploy order: Functions first** (both rule and blob DTO copies must know
the fields or a save drops them), then the app, then the website; the website before the app shows the slider but nothing acts on it.

**Auto zones and the Auto plan** (built 2026-12-01, backend not yet live). A battery rule's `action` is `import`,
`export` or **`auto`**: inside an Auto zone the NetDaemon app plans the battery itself, and `targetPercent` is the
charge it aims to stay at or above ("Target", 20% for a new one; **soft**: the plan dips below it only where there is no alternative, such as covering the house through the evening peak instead of buying at 35.6p) and `neverBelowPercent` ("Never below", 15% for a new one, 0 is off, never more than the target: the slider stops there
and lowering the target lowers it; it is the **hard floor** the plan never goes under, and under it the app charges the battery from the grid back up to the target, CLAUDE.md "An Auto zone has a Target % and a Never below %",
built 2026-12-04, soft target built and tested with fakes the same day, not deployed; the editor's text under each slider says which is which, and the default row in the zones list carries the same help under "Aim no higher than"); `rateMode` means nothing for it (hidden in the editor, saved as it
was). A manual zone overlapping an Auto zone wins over it, so the zone rules in
[utils/batteryZones.js](src/utils/batteryZones.js) (tested; `useBatteryRules` re-exports `isMinuteInZone` and uses its
`hasOverlap`) never count an overlap with an Auto zone, a click opens the manual zone before the Auto one around it,
and drag-to-create and the smart selection fit around manual zones only (so to add a zone inside an all-day Auto zone,
drag across it; a click opens the Auto zone). Since the chart cannot start a zone on top of manual ones, an Auto zone
is added from the zones list (**Add auto zone**: 00:00 to 00:00, which resolves to the whole day here and in the app's
`BatteryZoneResolver`, aiming for 20%). On the chart an Auto zone is drawn first, in `--color-auto` (a fixed
indigo in `index.html`, never red or green), as a wash that is stronger below its target line (the soft target: the plan may
dip below it, down to Never below, which the chart does not draw). **The target line is drawn like the "aim no higher than" one (owner, 2026-12-15: much preferred to
what it replaced, a solid line with a bordered pill):** the same faint dashed line, colour, alpha and 10px caption, "target ≥ 20%" (a promise it is not: it is the aim), on the zone's widest
segment when it fits, **above** its line (the first place tried; see "Chart captions never overlap" below for where it goes when that is taken). The default's gaps read
"Auto (default) target ≥ 20%", falling back to "target ≥ 20%" as the stretch narrows (`autoTargetCaptions` in [utils/batteryZones.js](src/utils/batteryZones.js), tested; `drawAutoZoneFloor` in
[utils/batteryZonesCanvas.js](src/utils/batteryZonesCanvas.js), smoke-tested). No arrow. Manual zones keep their solid line, arrow and pill, and click, hover and drag are untouched; the Auto zone
it never starts a manual zone's trajectory. The zones list labels and colours it the same way.

**Chart captions never overlap (owner, 2026-12-15: "Captions should never overlap"; built, not deployed, seen against a stub API at 375x812 and 1280x800).** Every text the
Battery % chart writes inside its plot is laid out together, once per draw, by [utils/chartCaptionLayout.js](src/utils/chartCaptionLayout.js) (pure, `chartCaptionLayout.test.js`), in the first
hook of the first chart plugin (`captionLayoutPlugin`); each plugin then draws only what was placed for it, where it always drew it, so styles and paint order are unchanged and click, hover and
drag never see any of this (hit tests use the arrows and zone edges, not captions). The texts are: the manual zones' label pills (also: they keep their arrows), the battery action pills ("Hold"), the planned usage
pills ("Oven 2 kWh"), and the Auto zones' target ("target ≥ 20%") and aim ("aim ≤ 97%") captions. What is not in it, because it is outside the plot or not a caption: the VPP and Octoplus pills above
the plot (two VPP pills over the same hours can still meet, as before), the decision strip under it, the clock icons and arrows (a caption may still sit on one), and the percentage and time
labels shown while a zone is dragged. The planned event's label box ("Planned for the event: 62%") is a fixed obstacle that the others keep off.
- **A caption is a list of candidate boxes in order of preference.** An Auto caption tries, for each text widest first ("Auto (default) target ≥ 20%", then "target ≥ 20%"): above its line at the zone's left end, below it, above at the zone's right
  end, below at the right end. A pill tries its rows in turn (battery actions from 26px below the top of the plot, planned usage from 44px, 18px apart, as far down as the plot goes). A manual zone's pill has one place (past its arrow,
  as it always had) with the full or the short label, and may rise above the plot as it always could; it is bounded by the canvas, not the plot.
- **Placing.** Candidates that leave their area or touch a fixed obstacle are discarded (a 1px gap counts as touching). An Auto caption also keeps off every Auto zone's dashed target and aim line, so one is never struck through by the other's
  line. Requests are in priority order: manual zone pills, battery action pills, planned usage pills, then the target captions, then the aim captions; **an earlier one is never given up for a later one**. Requests that could touch are searched
  together (a small depth-first search, capped, falling back to the greedy answer), so that with the lines 5px apart the target takes the place under its line and the aim the place above its own instead of the aim being lost.
  If nothing fits, that caption is **dropped; its line or band always stays** (for example the aim caption of lines 10px apart at the very top of the plot, where it has no room above and the target line is under it).
- **Seen** (stub API, target 95 and aim 97 with three planned usage bands, a battery action and a manual export zone): at 375x812 and 1280x800 both captions showed, the aim under its line and the target at the zone's right end under its own, because
  the pills held the left end; the first version, with only left-hand places, lost the target caption there (the pills took the place under its line), which is why the right-hand places were added.
  With the lines 10px apart at the very top of the plot the aim caption has no free place (under its line is the target line, above is outside the plot), so it is left out and the line stays (seen at 800x600 before the right-hand places were added, and pinned by a test).
- **Stable:** the layout is a pure function of the boxes, so the zone-pending animation redrawing every frame does not make captions jump.
- **Tests:** `chartCaptionLayout.test.js` (lines 0, 5, 12 and 20px apart in both orders; a line at the very top and bottom and outside the plot; two adjacent zones; a stand-in default under a drawn zone; a narrow segment; short text fallback; pills in rows; pill
  and event marker obstacles; manual pills; 300 seeded random charts where no pair of output boxes ever touches and all lie in their area); the exact caption positions in `batteryZonesCanvas.test.js` are unchanged from before.

`GET battery-plan` also
carries the plan's `slots` (every half hour from now to the end of tomorrow), read by `normaliseAutoPlan` in
[utils/autoPlan.js](src/utils/autoPlan.js) (tested, GMT and BST days and midnight), separately from the VPP lines.
Only what is still to come is drawn: on the Battery % chart a dashed "Predicted battery %" line from the battery's
charge now (the live SignalR reading, else today's last) through each slot's planned end, and the strip carried on
past now in lighter fills with a dashed outline (`drawPlannedStrip`; consecutive slots with the same action and reason
merged, tooltip "Predicted: Charging", the stretch's times and the reason); on the hourly energy chart the plan's solar
and house use per hour as faint outlined "Forecast solar" and "Forecast use" bars (and, since 2026-12-03, the planned import, export,
charge and discharge: see "The hourly forecast bars carry every flow" below) in the same stack, only in hours
with no real data yet (the current hour shows the forecast for the rest of it). A future day loads prices, zones,
VPP events and the prediction, never battery or energy history, and never asks the app to backfill. Only the zone
editor has been seen rendered; the Auto zone on the chart has not yet been drawn against real data.

**Outside zones** (owner, 2026-12-02; built, not deployed; seen rendered at 375×812 and desktop size against a stub
API, never against a real house). **Since 2026-12-14 the Auto default also has "aim no higher than N%"** (see above): a third number box in the same row, saved as
`defaultAutoMaxPercent` (state field `maxPercent`), with its help line under it; raising the target past it pushes it up. It is posted with the other defaults on every save,
**except while it is not known**: the cache is read in the page's own shape (`outsideZonesFromCache`; before 2026-12-14 it was fed through the API reader, which read every cached
field as missing, so after a failed load a cached self-use came back as Auto 20/15) and a cache that predates the level, or a failed load with no cache, leaves the level out of the
save (`outsideMaxKnown` in `useBatteryRules`; the list sends back its 100% with every other edit, which does not count as choosing it), so a failed load never posts a value the
owner did not choose (`useBatteryRules.test.js`). What the battery does at times no zone covers: **Self-use** (the inverter's own, as
before) or **Auto, target N%, never below M%** (the app's planner, defaults 20% and 15%; the zones list has a number box for each, in its default row, and the labels read "Auto, target 20%, never below 15%", the chart's just "Auto, target 20%"). **Auto is the default**: a house whose rules
blob has no `defaultBehaviour` reads as Auto at 20%, in the page and in the NetDaemon app alike (`outsideZonesFromApi`).
**The setting is the first row of the zones list (owner, 2026-12-15, replacing a separate "Outside zones" section with two radio rows below the list, and the "No zones
configured." empty state, which was misleading when a default Auto zone is already in force).** `ZonesListModal` always shows it first, whatever the drawn zones are: an
accent-tinted row "Auto (default)", "Wherever no other zone covers", with "All day" on the right; three labelled boxes (Target, Never below, Aim no higher than, in
a row that stacks nothing at 375px: no horizontal overflow, measured 343 of 343px), the help text under "Aim no higher than"; and a tick box "Use the inverter's self-use
instead". Ticked, the row reads "Self-use (default)" and "Wherever no other zone covers: the inverter's own self-use", the boxes are hidden and the tick box stays to switch back.
A muted line under it says "Zones you draw on the chart, or add here, override the default for their times." "Add auto zone" stays in the footer. It is a layout change only: the
tick box calls the same `choose('selfUse' | 'auto')` the radios did, the number boxes the same commit-on-change/Enter functions, so the events (`update-outside-zones`) and the
`useBatteryRules` calls are exactly as before (seen against a stub API at 375x812 and desktop width: ticking saved `defaultBehaviour: 'selfUse'` with the levels unchanged, raising the
target to 99 saved a max of 99). The number commits on change
or Enter and snaps into 0–100. It is saved in the same blob as the rules: `useBatteryRules` holds
`outsideZones: { behaviour: 'auto' | 'selfUse', autoMinPercent }`, caches it beside the rules, posts it as
`{ rules, defaultBehaviour, defaultAutoMinPercent }` on **every** save (the blob is replaced whole, so leaving it out
would reset a saved self-use), except until they have come from the API, the cache or the owner (a failed load then
leaves them out, and the Functions app keeps what is stored), and reverts it with the rules when a save fails. **A load is never saved back**
(fixed 2026-12-04): the watcher that auto-saves flushes after `loadFromApi` returns, so the load waits `nextTick()` before clearing its `loading` flag;
before that every load re-posted the rules, and a failed load posted the empty fallback over the stored ones (`useBatteryRules.test.js`, against a mocked API). On the Battery % chart the gaps are drawn
as Auto zones whose target line is captioned "Auto (default) target ≥ N%" (falling back to "target ≥ N%"
as the stretch narrows; see "Auto zones" above): `uncoveredZones` in [utils/batteryZones.js](src/utils/batteryZones.js) (tested) is the
complement of every zone, a drawn Auto zone included (it keeps its own minimum), as stand-in zones with `isDefault`.
They are **drawn only**: the chart's click, hover, drag and smart-selection still read `props.zones`, so clicking a gap
still starts a new zone, and the stand-ins carry no edge icons. Self-use draws nothing, as before. The planned usage
modal's "Auto zones plan around boosts" note counts the default (`hasAutoAnywhere`). Back-end: see "Outside zones" in
the root `CLAUDE.md`.

**The inverter warning** (2026-12-02). `GET battery-plan` carries `inverter` while the inverter is locked or ignoring the
battery's commands (HOME-ASSISTANT.md gotcha 40); [utils/inverterStatus.js](src/utils/inverterStatus.js) (`inverterWarning`, tested) turns the
**raw** response into the red notice above the chart in `BatteryView.vue`, because `normaliseBatteryPlan` drops a plan with no VPP event.
"The inverter is locked, so it is ignoring the battery's commands", or "may ignore" before a revert has been seen, or "is not following"
when unlocked but reverting, with what it was told and what it reads.

**What makes the battery page fetch again** (2026-12-02): `battery-plan-changed` reloads the plan, `battery-pricing-changed`
`{ date }` reloads the prices when it is the day shown, and `battery-history-replaced` the history and prices; when the
SignalR connection drops and returns, or the tab becomes visible again, everything is reloaded (`reloadEverything`,
[utils/liveRefresh.js](src/utils/liveRefresh.js)). Before the pricing event the prices were fetched only on a change of
day, a history replacement or a return to the tab, so a rate override that changed stayed wrong on an open page.

**The projection's line keeps half-hour detail** (2026-12-02): each hourly point may carry `socMidPercent`, the predicted
charge at :30 (null when no slot ends there, e.g. the part-gone first hour; an older app or Functions build sends none, and
the line is then the hourly one as before). `plannedBatteryLineForDay` ([utils/autoPlan.js](src/utils/autoPlan.js)) adds a
point at :30 from it, so a charge that stops at 11:30 is drawn stopping there, not climbing to 12:00. Everything else reads
only the hourly charge. **Deploy the Functions app first** or it drops the field.

The planned-actions strip does the same with `actionFirstHalf`/`actionSecondHalf` (and their reasons): a point's single
`action` is the one that held longest in the hour and a tie went to the earlier, so charge 11:00-11:30 then hold read as
"charge" until 12:00 (seen 2026-12-02). `normaliseProjection` keeps them as `halves` only when the two differ, and
`plannedSegmentsForDay` cuts such an hour at :30 before merging. The hour's `action` is still what the outlook colours use.

**Where the weather forecast was for** (owner, 2026-12-10; the app, Functions and first page version are live, as reported
by the session that deployed them: production's plan says York; the changes to where it shows, same day, are not deployed
and were seen against a stub API at 375x812 and 1280x800). `GET battery-plan` carries `weather: { used, place, area }`,
worked out by the house app so that a wrong home location is obvious.
[utils/weatherPlace.js](src/utils/weatherPlace.js) words it (tested), and it shows in three places:

- the home page's "This week" strip, beside the title: "Weather: near York". That is where the owner looks at the forecast;
- the battery page, beside the "next 7 days" button, **whether the overview is open or closed** (it first showed only
  while closed, so an owner who keeps the overview open never saw it);
- the overview itself: "Predicted from the weather forecast near York, ...".

With no town near, the location to 0.1° ("(no place name)"); with `used: false`, "no forecast in use"; with no `weather`
at all (an older app or Functions), "place not reported". The page never receives anything finer. At 1024 px the extra
words push the last button of the battery page's row onto a second line.

**The 7-day projection and "Next 7 days"** (built 2026-12-02, backend not yet live). `GET battery-plan` also carries
`projection`: one point per UTC hour from now to the end of the seventh day after today, from the same planner but
**with or without an Auto zone** (then it is what the manual rules will do), over forecast solar, average use, prices,
Octopus's planned car charging and VPP export events; the car is not forecast on its own, and the page says "Doesn't
include the car" unless the owner has set **expected car charging** (below). [utils/projection.js](src/utils/projection.js)
(tested, GMT, BST, midnight inside the horizon, the clocks changing, clipping to today + 7) reads it
(`normaliseProjection`; a point has the shape of a one-hour Auto slot, so `slots` are drawn by the **same functions as
the Auto plan**: `plannedBatteryLineForDay`, `plannedSegmentsForDay`, `forecastEnergyByHour`, `planReachesDay`).
`BatteryView` predicts from `projectionToShow(projection, now)` (what is still to come, nothing past today + 7) and
falls back to the Auto plan's `slots` only for an older app that sends none. So the dashed **"Predicted battery %"**
line runs from the real charge now (from now, not from the start of the hour) to midnight, and the strip beside it says
"Predicted: Charging" with the reason; the day navigation **goes up to today + 7 while the prediction reaches the next
day** (`canGoToNextDay`); on a future day the Energy view shows the forecast bars in the real bars' colours and stack
(solar, import and discharge up; use, export and charge down) and the Cost view
"Predicted net cost" bars (`forecastCostByHour`, the projection's `costPence`, which is net of what a VPP event pays,
as the history's is) in hours with no real figure. **The hourly forecast bars carry every flow, not just solar and use** (owner, 2026-12-03:
"Kevin's future hourly use is not showing the planned export or imports, etc."; built, not deployed, seen against a stub API
serving a saved copy of Kevin's real stored plan at 375x812 and desktop size). `forecastEnergyByHour` (utils/autoPlan.js) adds
`importKwh`, `exportKwh` (each slot's own, added up over the hour) and `chargeKwh`/`dischargeKwh` (the hour's battery balance,
`slotBatteryKwh`: solar + import − use − export − solar lost, netted over the hour like the real history, so an hour never has
both). `dailyProjectionTotals` uses the same `slotBatteryKwh`, so an hour and its day agree (`projection.test.js`). The past-day
recap keeps to solar and use (`recapBars` strips the rest): its real bars are netted per hour and would not match. Not a Kevin
bug: before this the chart drew only solar and use for **every** house, though every point of every house's projection carried the
import and export (checked in production 2026-12-03: both houses' stored plans and API answers have the same 18 fields, with
non-zero import and export), and the page needs no newer app than the one sending the projection. The tooltip shows one bar at a
time (as it does for the real bars). **The Daily charts carry the prediction too** (owner, 2026-12-03: "the daily graphs should also
show these predictions ... everything should be included in the forecast"; built, not deployed, seen against the same stub at 375x812
and desktop size, with a made-up car charge and planned usage added to one day). `forecastDaysOfMonth` (utils/projection.js, from
`dailyProjectionTotals`) gives the days of the month shown that still have a point to come: the rest of today and up to today + 7,
numbered by day of the month, so a week across a month end splits between the two months. **Daily · Energy** draws them as the
same faint dashed bars in the same stack as the real days (solar, import, discharge up; use, export, charge down), plus a car bar and a
usage-boost bar when there is any (the real days have no car or boost split: their "House" includes both). Today's real bar is what
has happened so far, with the rest of the day stacked on it. **Daily · Cost** draws a dashed "Predicted net cost" bar per day the
same way (stacked with today's real figure; bars of opposite sign grow apart, and `yCostDailyBounds` allows for that). The hourly chart
shows the car and the boost apart from use the same way (`forecastEnergyDatasets`, one builder for both). Not done: the Monthly charts
(this month's bar is not topped up), and the "Show as table" views, which stay real figures only. **Prices on days past the ones the app stores** (it stores today and
tomorrow only; `GET battery-pricing` answers an empty list for any other date) **repeat the latest stored day's daily
pattern, as the planner does, and are marked as assumed** (owner, 2026-12-02: "the graphs don't show" the regular tariff
changes on future days; the planner always priced them, the page drew nothing). [utils/assumedPricing.js](src/utils/assumedPricing.js)
(tested): `pricingForDay` fetches the day and, for a future day with none, tomorrow's and then today's, saying which it
repeated (`assumedFrom`); **a stored day whose export (or import) is exactly 0 in every point counts as having none** (`hasUsablePrices`:
2026-12-02's failed export fetch was stored as 0p, HOME-ASSISTANT.md gotcha 48; the app no longer pushes one, but an older app can),
so it is a repeat or nothing, never a line at 0p, while a single zero slot or a negative price is drawn as stored; `BatteryView.loadPricing` uses it, never caches an assumed day (a cached day would hide the real
rates once published) and follows `battery-pricing-changed` for the source day too. The day chart then draws the import and
export lines **dashed and lighter, labelled "Import (p/kWh, assumed)"** (`BatteryChart`'s `pricingAssumed` prop), with a note
under it ("Rates for Sun 6 Dec are not published yet. The prices shown are the daily pattern of Thu 3 Dec, repeated"), and
price-relative zones resolve on those days from the same prices. The **"Next 7 days" overview shades the cheap-rate window
of every day** (`priceBandsForDays`: the import price in the lower half of the day's range, only when the day has a real
difference): solid for the days the app has rates for, fainter with a dashed top edge for the repeats, with legend entries
"Cheap rate" and "Cheap rate, assumed (repeats the last published day)". (A stored day can itself be partly Octopus's: Flux is published only to 02:00 the next morning, so the app completes the rest of tomorrow from today's pattern before storing it, and the page cannot tell that part from the published one; it is not marked as assumed. See CLAUDE.md, "A day Octopus has published only part of is completed from the day before".) `BatteryView` fetches today's and tomorrow's rates
for it (`loadPricePattern`). **A live override (a smart-charge dispatch on today) is never repeated** (2026-12-02): while tomorrow's
rates are not out, today is the day repeated and its stored prices carry the dispatch's half hours, so while a day has an override the
app also stores its published rates under the date `{date}-published` (same `GET battery-pricing`, an empty list when there is none).
`pricingForDay` asks for that key first for each source day and falls back to the day itself (`publishedKey`), and
`loadPricePattern` fetches `{today}-published` for the overview's repeated cheap bands (`priceBandsForDays`' last argument). The day
itself, today or tomorrow, still shows its own prices with the dispatch. Unit-tested only (`assumedPricing.test.js`); not seen in the
browser. Seen only against a stub API (rates for today and tomorrow, empty beyond) at 375x812 and
desktop width. `GET vpp-events` is now always asked for 31 days back
to 9 ahead (`vppEventsPageRange`; the API's default stops 2 days ahead), so a future day's bands show.
**Planned smart charges on the price line** (owner, 2026-12-03: why the import line had no dip for the car charge the plan already priced at
7.6p; redrawn 2026-12-04 as real dips after the owner asked "why do they appear as dashed green rectangles? They should show as actual drops in
the red import price line"; built, committed, **not deployed**; checked in the browser against a stub API at 375x812 and desktop width, never against a real house).
On Intelligent Octopus Go the whole house is billed at the night rate while the car charges, and the app's plan prices every planned dispatch
so, but the stored prices the import line is drawn from gain the dip only when the live rate sensor flips. The app publishes
`dispatchPrices: [{ start, end, importPence }]` on `GET battery-plan` (the stretches a planned dispatch overlaps that Octopus would bill below the
published price, so none for a dispatch inside the night window; from the projection, so with or without an Auto zone) and the page reads them
again on every plan load. Since 2026-12-04 this is **every dispatch Octopus has planned, near or far**, even though the plan itself counts only
one that has started or starts within 30 minutes as cheap (CLAUDE.md, "A planned dispatch is trusted only 30 minutes ahead"), and the app
re-publishes within seconds when Octopus changes its windows, so a window that Octopus withdraws disappears from the line instead of lingering
for a quarter of an hour. Not deployed. [utils/dispatchPrices.js](src/utils/dispatchPrices.js) (tested):
- **`dispatchRunsForDay`** cuts the stretches at *now* (what has happened stays as stored) and at the day's ends, and **leaves out a run the stored
  prices already hold**, so a dip the live sensor has put in is never applied twice.
- **The day chart's red import line itself dips.** `importLineWithDispatches(storedPoints, runs)` makes the points `BatteryChart` draws for the import
  dataset: the stored line, except that over each run it holds the planned price and after the run it is back at the stored price in force there
  (a stored point inside a run is left out of the copy). The line is stepped like the stored one, so a run is one point at its start and one at its end,
  plus an invisible point every quarter hour inside it so the tooltip's nearest-point lookup lands inside a long run. It is the same dataset, so the same
  colour, width and (on an assumed day) faint dash: there is **no separate dataset, legend entry or teal colour any more**. A point inside a run says
  "Import (p/kWh): 7.6p (planned car charge)" in the tooltip (the run is half-open: its end point is the stored price and says nothing extra). The
  "why" tooltip on the predicted battery line still quotes the planned price inside a run (`withDispatchPrices`).
- **It is a display-only copy.** `pricingData` is **never written to**: the zones, the price analysis and the cache read it, so price-relative zones do not
  move. The merge lives in `BatteryChart`'s `chartData`, from `props.pricingData` and `props.plannedImportRuns`; `importLineWithDispatches` does not change what it
  is given (tested). With no runs it returns the stored line as it was.
- **The "Next 7 days" overview treats a planned dispatch like any other cheap stretch.** `plannedDispatchBands` makes bands of the stretches still to come (cut at *now*
  and at the axis, minus what a published cheap band already shows), and `cheapBandsWithDispatches` lays them in with the cheap-rate bands as solid
  published-style bands (`assumed: false`), cutting out the part of a repeated ("assumed") band they cover so the two are not drawn on top of each other. `BatteryView`
  passes the result as the overview's one `priceBands` prop; the overview's teal dashed bands, its "Planned car charge (cheap rate)" legend entry and its
  `plannedCharges` prop are gone. Because a change to the bands alone is not a change to the chart's data, `BatteryOutlook` asks its chart to redraw when `priceBands` changes.
- **A cancelled or moved slot is redrawn without a reload.** `BatteryView.loadBatteryPlan` replaces `dispatchStretches` with the response's whole
  `dispatchPrices` (an empty list, a missing field or a 204 all mean none), and runs on the SignalR `battery-plan-changed` event, on the page coming back to the
  foreground and on a reconnect. Everything above is computed from that ref, so a slot Octopus cancels or moves loses its dip and gains the new one at once. Checked in the
  browser with a stub hub firing the event: the day chart's dips at 15:00 and 18:00 became one at 20:00 with no reload, and a second push (Fri 15:00 and Sun 10:00 to 13:00
  became Sat 14:00 alone) moved the overview's bands, seen by scanning its canvas before and after. Not shown: that the `priceBands` watcher, rather than the stub's fresh
  projection on every request, is what redraws those bands. The app re-makes the projection at most every 15 minutes, so a new dispatch can take up to that long to show; the redraw itself is immediate.
- Absent from an older app: nothing extra is drawn. The hourly and daily cost predictions already read the plan's slot prices, so they carry the dip with no change.
**Planned usage and battery actions: one button, one dialog** (owner, 2026-12-02: "these should be merged with the boosts"; split in two on 2026-12-14 when the owner said usage entries are not
boosts but *planned usage*; the same day, "these belong in one button and one dialog", and the word "boost" came off the page; built, not yet deployed or tried on a real inverter or house, checked in the browser against a
stub API at 375x812, 320 wide and 1280x900). One list in the device settings, `battery.usageBoosts`, holds both: **planned usage** (the entries with no `kind`, or `kind: 'usage'`: `kwh`, `start`, `end` and an
optional `name`) and **battery actions**. **Since 2026-12-15 (owner, wireframes approved) there is one battery action form and one stored kind for new actions, `kind: "level"`**:
`{ id, kind: 'level', start, end, created, targetPercent, chargeUp, dischargeDown, hold, noExport, name? }`, the four flags being booleans and `targetPercent` left off when only hold and/or don't export are ticked. The four older kinds
(`charge`, `hold`, `discharge`, `noExport`) are **still read, shown and cancellable and are written back unchanged** (no migration); only editing one saves it as `level` (`actionFlags` is the one view of an entry's flags: charge = chargeUp, discharge = dischargeDown,
hold = hold, noExport = noExport; an old charge with no target is 100, an old discharge with none is "the inverter minimum"). **The stored key and the kind values keep their old names** so nothing saved is lost. The app follows a battery action over the zones, Auto and VPP events, records it as cause `boost` (internal), and re-plans at once (CLAUDE.md → "Battery boosts"). Planned usage may overlap
anything; battery actions replace each other, the newest winning, and the page says which. **No string on the battery page says "boost" any more** (checked by reading the page text, titles and labels with the dialog open and closed);
"planned usage" is one phrase (`PLANNED_USAGE_WORD` and `PLANNED_USAGE_LABEL` in [utils/boostWord.js](src/utils/boostWord.js)), and "battery action" is `BATTERY_ACTION_WORD` in [utils/batteryOverrides.js](src/utils/batteryOverrides.js).
**Not in the page's hands:** the app's own decision reasons ("Holding now: your battery boost until 16:00") are backend wording, shown in the decision strip's tooltip, so they still say "boost" until the app's session changes them.
- **[BatteryPlanButton.vue](src/components/BatteryPlanButton.vue)** is the one control, **in the date row** (beside the arrows and the recalculate button; not on the yearly or monthly views), adding no height. It is a calendar-with-plus icon
  and: with nothing set, the word "Plan"; with entries, the first thing in force (else the first to come) in its own words, **planned usage or battery action alike** ("Oven 18:00", "Hold until 16:00", "Charge from 14:00") and "+N" for the
  rest; a solid outline when something is in force, a dashed one when things are only to come; an orange "!" on the corner when a battery action would replace an Axle export event (the badge takes no width). **On a phone
  (600px or narrower) the words and detail go and it is the icon and a count** ("5"; "Plan" with none), because the row has room for no readable text and a clipped fragment reads worse than none; the "!" stays. The whole of it is in the
  tooltip and the screen-reader label (one line per entry, then the warning). The text comes from `planButtonSummary` in [utils/batteryPlan.js](src/utils/batteryPlan.js) (tested): what is in force first, then what is to come, by start time; an
  action another has replaced (the newer wins) is not counted. **At 320px or narrower the date row tightens** (`BatteryView.vue`) so the five controls fit. **Measured against the stub API** (`getBoundingClientRect` on `.date-nav`, headless
  Edge): the row is 46.78px tall at 320, 375 and 1280px in seven mixes (none; 1 and 3 planned; 1 and 2 actions; 1 of each; 3 planned with 2 actions), with no overflow and every count whole; `BatteryView.vue` holds no other control for this.
- **[BatteryPlanModal.vue](src/components/BatteryPlanModal.vue)** (title **Planned usage and battery actions**; `zIndex`, base 1000, `vppEvents` and `hasAutoZone` props; opened by the button). From the top:
  1. **Planned usage**: an intro, then **Add planned usage**, which opens [PlannedUsageForm.vue](src/components/PlannedUsageForm.vue) in place: an optional **Name** (up to 20 characters), **Power for a time** (*Power (kW)* and *For* hours and minutes; the energy is
     power times time) or **Energy over a time** (*Energy (kWh)* and *Over*), a **Day** (today to today + 7) and **Starting at**, and a live summary ("Oven: 2 kWh, today 18:00 to 19:00. The battery plan keeps charge for it."; with no Auto zone it says the
     prediction includes it but only Auto zones plan around it). Either way what is stored is `kwh`, `start`, `end` and `name`. **An entry saved earlier opens as "Energy over a time"** with its kWh and length, since that is all it recorded, and keeps its `kind` and id when
     edited. A new entry may not start in the past. The name is trimmed, stops at 20 characters while typed, and `cleanName` cuts an over-long stored one on reading. Power or energy must be above 0 and at most 100 kWh, the length above 0 and at most 24 hours; the form says so
     beside the field and disables **Add** until it is fixed.
  2. **Battery actions**: an intro and **Add battery action**, which opens [BatteryActionForm.vue](src/components/BatteryActionForm.vue) in place. **The quick actions (charge for an hour, hold until, no export today) are gone** and so is the choice of kind. The form is a
     **Battery level (%)** box, four tick boxes (*Charge up to it if it's lower* ↑, *Discharge down to it if it's higher* ↓, *Hold it there once it's reached*, *Don't export*), an accent-tinted **plain-words summary line**, then **Day**, **From** and **Until** (an Until at or before From runs to the next day; equal times
     are refused; an old entry that spans days keeps its end day and shows an extra *Until day*). **The level box is greyed out when only Hold and/or Don't export are ticked.** With nothing ticked **Add is not disabled**: clicking it shows "Choose at least one of the options" (`CHOICE_ERROR`, shown only after that click). Under it the
     preview, the newest-wins note and the export-event warning, as before.
     **The summary** is `batteryActionSummary(flags, level)` in [utils/batteryLevelSummary.js](src/utils/batteryLevelSummary.js) (pure, tested; all 15 combinations are non-empty and distinct; the level reads "the level" while the box is empty). Seven sentences are the owner's, word for word: charge ("Charges to 80% if it's lower, then the house uses the battery as normal."),
     charge+hold, charge+discharge+hold, discharge, discharge+don't export, hold, don't export. **The other eight are my inference by the same rules and need the owner's eye** (they are listed in the shared notes folder, `battery-level-summaries.md`).
  3. **Upcoming** and **Past (N)**: **one list** of everything not yet over, planned usage and battery actions together in start order, **each row marked with its kind** (a "Planned usage" or "Battery action" chip, pink and teal as on the chart), its headline, when it runs, how much planned usage is left while it is under way, the export-event warning in
     orange for an action that would replace one, and **"Beyond the plan for now"** in muted text for an entry starting after today + 7 days (`beyondThePlan`: the prediction does not reach it yet). **Edit** opens the same form in place; **Cancel** removes it. Below it a **folded "Past (N)"** (`splitPlanEntries`): everything that ended within 365 days, newest first,
     greyed, with a one-line description and **Remove** only (not editable).
  **Direction arrows** (owner, 2026-12-14, reworked 2026-12-15 for the flags): an action shows ↑ if it charges up, ↓ if it discharges down, both if both; hold, don't export and planned usage have none. `chargeDirections` / `chargeArrow` / `chargeArrowLabel` / `withChargeArrow` in [utils/batteryOverrides.js](src/utils/batteryOverrides.js), tested; the characters are the plain ones the page already uses for sort direction. Text built in code
     takes them from `kindText`, which makes the labels ("Battery to 80% ↑", "Battery to 50% ↑↓, hold", "Hold", "No export", "Hold, no export"; an old discharge with no level reads "Battery to the inverter minimum ↓"): the button's summary and tooltip, the list headlines, the banner and "Later" lines and the chart's pills. Markup uses [ChargeArrow.vue](src/components/ChargeArrow.vue)
     (`entry` prop: an entry or an old kind name), a span with `role="img"` labelled "raises the charge" / "lowers the charge" (the form's two tick boxes, the list's chips).
  Each add, edit or cancel is **saved at once** through `changeBoosts`, which refetches and hands the change the *whole* list, so each change touches only its own entry and a name is never wiped by an action's save. The shared look of the two forms is [planForm.css](src/components/planForm.css).
  **Checked in the browser (2026-12-15) against a stub API** that returns ended and old-kind entries, at desktop width and 375x812: the list, the nothing-ticked error (Add stays enabled), the live summary, a save writing a `level` entry with all four flags while old kinds stay untouched, the folded Past list with Remove, "Beyond the plan for now", and the previous day's chart showing an ended planned usage and ended action bands and pills. **Not seen:** a real house or Functions app, and editing an old kind in the UI (covered by unit tests only).
  Rules: cancel any time; **ended entries are kept for 365 days** (`PAST_KEEP_DAYS`, `isKept`; older ones are dropped on save, so `usageBoostsForSave` and `boostsForSave` no longer drop an entry the moment it ends) and listed under Past and drawn on past days' charts; **the Day picker offers today to today + 365** (`boostDateRange`, `YEAR_AHEAD_DAYS`; "The start can't be more than a year ahead.");
  `dayWord` / `describeInstant` add the year when it is not this year. **Any two overlapping battery actions conflict and the newest (`created`) wins**, with the same trim, split and replace wording, applied to old kinds too (`kindsConflict`, `conflictingOverrides`, `addOverride`, which ignores ended entries). **The VPP warning** applies to every action except one with discharge ticked and
  Don't export not (`vppEventsInTheWay`). The old Boost and Planned usage buttons and dialogs, and before them the BatteryBoostBar, are gone.
  **Deploy order: Functions first.** Its `UsageBoostDto` copy must know `chargeUp`, `dischargeDown`, `hold`, `noExport` and `kind: "level"`, and its retention (`UsageBoostRetention`) must keep ended entries for 365 days instead of dropping them, or the Past list stays empty and a save from an older Functions app drops the flags. Then the app, then the website. Not changed here: `Backend/`.
- **On the chart** ([BatteryChart.vue](src/components/BatteryChart.vue)): planned usage is a faint pink band with dotted edges over its hours, with a label above it, "Oven 2 kWh" or "Planned usage 2 kWh" (`boostBands`, which carry the
  name; the `usageBoosts` plugin; draw-only, on the Battery %, Energy and hourly Cost charts). **The labels sit 44px or more below the top of the plot**, in rows (44, 62, 80, 98... px: as many as the plot has room for, chosen by the caption layout below) so that ones that would overlap take the next row:
  the first row was 4px down at first and was hidden behind the zones' clock icons (the top 20px) and sat under the VPP pill, which showed up in the stub screenshots; the battery actions' pills are at 26px.
  Battery actions get a teal band with solid edges and a pill naming them ("Hold", "Charge to 80%", "Don't export") (`overrideBands`, `batteryOverrides` plugin). **On the
  decision strip** ([utils/batteryDecisionsCanvas.js](src/utils/batteryDecisionsCanvas.js)): a decision with `cause: 'boost'` is outlined in teal with a heavy top edge and "Action" on it
  when there is room, even when the battery did nothing different; its tooltip adds "(your battery action)" and the app's reason. (An outlined block on the one strip, not a second row.)
- **Rules** are in [utils/batteryOverrides.js](src/utils/batteryOverrides.js) (tested; the action kinds only, and `normaliseBoosts` / `boostsForSave` for the whole list, building on `usageBoosts.js`): reading (`normaliseOverrides` accepts `level`, drops a level with nothing ticked or a level out of range, keeps ended entries),
  `actionFlags`, `actionInForce` (replaces `effectAt`: the single newest active action; **a limit**: a pair of legacy overlapping actions, such as an old charge with an old noExport, now shows only the newer as in force, where `effectAt` combined them), `addOverride` (newest wins, with the wording), `validateOverride`, `overrideToForm` / `formToOverride` on the house's clock, the words,
  `vppEventsInTheWay` and `overrideBandsForDay`. **On the chart, past days show their planned usage bands and action pills** (`BatteryView.vue` feeds the unfiltered lists to the bands; the 7-day outlook still uses only current planned usage). The button's text and the list's rows are in [utils/batteryPlan.js](src/utils/batteryPlan.js) (tested, pure): `planButtonSummary`, `currentPlanEntries`, `entryChip`, `entryHeadline`, `entryWhen` and `entryStatus`. The planned usage side is in [utils/plannedUsage.js](src/utils/plannedUsage.js) (tested, pure): the
  form (`defaultPlannedForm`, `plannedToForm`, `formToPlanned`), `validatePlannedForm`, `kwhFromPower` / `kwhFromEnergy`, `plannedSummaryText`, `plannedUsageBandLabel` and `withPlannedUsage`
  (add or replace one in the list without touching the rest). `normaliseUsageBoosts` skips an entry with any other kind, so the outlook, bands and projection still see only planned usage.
- **Saving** is `changeBoosts(change)` in `useDeviceSettings`: it **fetches the settings afresh first** (`reloadSettings`), hands the current list (every kind) to `change`, and saves the result merged into the blob,
  so an entry cancelled on another device is not brought back by a stale tab. The one dialog uses it, and every change must hand back the whole list. `boostsForSave` and `usageBoostsForSave` keep each planned usage's `name` (and
  leave it off when empty), or any save, a battery action's included, would wipe the names; the stub run saved a boost after renaming and the names were still in the POST. The page also listens for `device-settings-changed` and
  reloads the settings, so a change made elsewhere shows at once. **Deploy Functions first:** its `UsageBoostDto` copy has to know `name`, or a save drops it (the backend session adds it).

**Planned usage** (owner, 2026-12-02 as "usage boosts", renamed and given its own dialog 2026-12-14; built, not yet deployed or tried on a real house, checked in the browser against a stub API at 375x812 and
desktop size): a one-off amount of extra use ("4 kWh between 16:00 and 18:00 today", or "2.5 kW for an hour and a half") that the planner and the prediction take into account, added in the Planned usage dialog above.
**Cancel** works before it starts and while it runs (its remaining energy leaves the plan at once, `withoutBoost`). Many can be planned and they may overlap anything (their energy adds up in the shared slots, in the app). An
entry that has ended moves to the dialog's folded Past list and stays on its day's chart for 365 days (changed 2026-12-15; before, it vanished and was not saved). The date picker offers today to today + 365 (`boostDateRange`); an entry beyond today + 7 is stored and says "Beyond the plan for now" until the prediction reaches it. All the date and amount rules are in [utils/usageBoosts.js](src/utils/usageBoosts.js) (tested): reading and
sorting (`normaliseUsageBoosts`), validation (energy above 0 and at most 100 kWh, an end after the start and in the future, at most 24 hours, not starting after the prediction's last day), the wall-clock fields to instants on the house's
clock (`wallTimeToInstant`, right across a clock change; the form is never in the browser's zone), the descriptions ("Today 16:00–18:00") and `boostBandsForDay`. The page marks each entry on the day chart (above), lists the ones not over as
clickable notices above the chart, and draws them on the 7-day overview (`outlookModel(..., boosts)` → `boostBands`, `boostKwh` and, since 2026-12-14, `plannedUsageNames` on each hour) with a "Planned usage" legend entry. **The hour tooltip
on the overview names them** where it shows the energy: "Planned usage: Oven 2 kWh, Dryer 4 kWh" (`outlookTooltipLines`, unit-tested in `projectionBoosts.test.js`; not hovered in the browser). Each projection point carries `boostKwh` (inside `loadKwh`);
`dailyProjectionTotals` splits it out of the house (car first, then planned usage, never more than the use) as its own pink **Planned usage** bar next to House, and the tooltips say "Planned usage … kWh" and "Includes your planned usage: … kWh".
`BatterySetupModal` used to replace the whole `battery` object on save and would have wiped the entries (and `minDischargePercent`); it now spreads the existing one first.
**Not seen:** a real house; the labels with many overlapping entries (a fourth now takes a fourth row, or is left out if the plot has no room); the outlook tooltip in a browser.

**Pause car charging during VPP events** (owner, 2026-12-03; built, seen in the browser at 375x812 and desktop size against a stub API, which showed the saves below; not deployed): a checkbox
beside "Expected car charging" (`pauseCarForVppEnabled` / `savePauseCarForVpp` in `useDeviceSettings`, device setting `carCharger.pauseForVpp`, on unless
unticked), saved when ticked and shown with an error if the save fails. "Charger on/off switch" in battery setup → Car charger is `carCharger.chargerSwitchId`
(empty is saved as null, and the app then uses `switch.hypervolt_charging` if Home Assistant has it). **Since 2026-12-15 the pause locks the charger instead** (the "Charger lock" picker, below), and the on/off switch is used only
by the wasted-solar charging; the checkbox's wording is unchanged. `BatterySetupModal` spreads the existing `carCharger` object
when it saves, so the new fields survive an edit of the sensor. The checkbox's save keeps the rest of `carCharger`, `battery` and `heating`
(read back from the stub's POST), and after a failed save it is put back to the stored setting by hand: Vue does not repaint a checkbox whose bound value did not
change, so it otherwise showed unticked while the app still paused.

**Charge the car from solar that would be wasted** (owner, 2026-12-14; built, `npm run build` passes, not deployed; the checkbox was seen in the dev server with no API behind it, so only the default (ticked) and the toggle were checked, not a save or a load of a saved value): a checkbox in battery setup →
Car charger (`BatterySetupModal`, form field `chargeFromWastedSolar`, device setting `carCharger.chargeFromWastedSolar`, on unless unticked: a missing value reads as ticked). It is saved with the
rest of the modal, which spreads the existing `carCharger` object first, so the other fields survive. What it does is in the NetDaemon app (CLAUDE.md, Battery); it acts only when the charger is in **Super Eco**, never Eco (owner: "surplus only, never import"; the vendor describes Eco as solar with a grid top-up to keep its minimum rate, not verified on this unit); the Functions app
must carry the field or a save drops it, so a website deployed before it would un-set the choice the next time anything saves.

**Power Down top-up checkboxes** (owner, 2026-12-15; built, not deployed, no frontend test run because no util changed; the modal was not opened in a browser): two checkboxes in
`BatterySetupModal`, both on unless unticked (a missing value reads as ticked) and saved with the rest of the modal, which spreads the existing `battery` and `carCharger` objects first so the
other fields survive. "Export a little in each Power Down half hour so it counts" (`form.powerDownTopUp`, device setting `battery.powerDownTopUp`) sits beside the other Power Down
checkboxes and is disabled when Power Downs are off. "Pause car charging during Power Down sessions" (`form.pauseForPowerDown`, `carCharger.pauseForPowerDown`) is in the Car charger tab, separate from the
VPP pause checkbox (which lives on the battery page). **"Charger lock"** (2026-12-15, `form.chargerLockId`, device setting `carCharger.chargerLockId`) is a picker beside "Charger on/off switch" in the same tab, saved
empty as null (the app then uses `switch.hypervolt_lock_state` if Home Assistant has it): the app now **locks** the charger for a VPP event or a Power Down instead of switching charging off, and the on/off switch's
hint now says it is only for the wasted-solar charging. Not opened in a browser. What they do is in the NetDaemon app (CLAUDE.md, "The car charger is locked for a VPP export event" and "Octopus Power Downs"); **deploy the Functions app first**, or a save drops all three fields.

**Expected car charging** (owner, 2026-12-02; built, not yet deployed or tried on a real house, checked in the browser
against a stub API): the "Expected car charging" button beside "Show next 7 days" opens
[ExpectedCarChargingModal.vue](src/components/ExpectedCarChargingModal.vue), a list of recurring windows (days it
starts on, local start and end time, an optional charge rate in kW, default 7, and an optional most energy per charge
in kWh) with add, edit and delete; Save writes the whole list to `carCharger.expectedCharging` in the device settings
(`saveExpectedCarCharging` in `useDeviceSettings`, which merges into the loaded blob like the other saves). All the rules
are in [utils/expectedCarCharging.js](src/utils/expectedCarCharging.js) (tested): validation, the window's length and
energy, the one-line summary, and `normaliseCarWindows`, which drops anything unreadable and sorts by start time. The
times are the house's wall clock and are never converted here; the NetDaemon app lays them out against Europe/London, so
they stay right across a clock change. **Only the prediction reads them**, never the live controller. Each projection
point then carries `carKwh` (inside `loadKwh`), and `dailyProjectionTotals` splits it out: `houseKwh` is the house
without the car, `carKwh` its own teal **Car** bar below the axis next to House in the Energy overview (the series
appears only when some car energy is predicted), and the tooltips say "Car … kWh (expected charging)". The overview
note reads "Includes the car, from the charging you've set" when `model.carKwh > 0` (`outlookModel` sums it), else
"Doesn't include the car." The prediction is remade every 15 minutes, so a change shows within about that long; nothing
tells the app to re-plan at once. `BatterySetupModal` used to save a payload of only the sections it edits (replacing
the whole blob, so the heating settings went with it); it now starts from the held settings, which also keeps these windows.
The owner's steer (2026-12-02) is that predictions should show **the way history does, a day at a time, dashed**, not
all 7 days at once; so the day views above are the main thing, with dashed outlines on the predicted bars as well as the
predicted line and strip. [BatteryOutlook.vue](src/components/BatteryOutlook.vue) is an optional **"Next 7 days"**
overview under the chart, **off until "Show next 7 days" is pressed** (remembered in `localStorage`
`battery-show-outlook`; the button shows whenever there is a projection): `outlookModel` gives it the predicted battery % (dashed, from the live charge now, one
point per hour), forecast solar as a faint area, a line at each local midnight, the shown day lightly shaded, and VPP
event bands; the tooltip is per hour (`outlookTooltipLines`: time, predicted charge, action and reason, solar, use,
import, export, cost, whether it is in a VPP event). **The overview follows the chart mode** (owner, 2026-12-02;
`outlookMode` in `BatteryView`): with the **Battery %** chart it is that line; with the **hourly Energy** chart it is a
stacked bar per day (today being only what is left of it) of the energy by type, with the energy chart's names, colours
and sides of the axis (solar, import and discharge up; house, export and charge down; lighter fill, dashed outline); with
the **hourly Cost** chart it is a bar per day of the predicted net cost (red a cost, green income; VPP earnings are
already in it, and the tooltip says how much of it the VPP events earned). `dailyProjectionTotals` in
[utils/projection.js](src/utils/projection.js) adds the hourly points per **local** day (a 23- or 25-hour day on a clock
change). The projection has no battery flow, so charge and discharge are the balance of the others hour by hour (solar +
import − house − export − solar lost), a day adding its charging and discharging hours separately: it is at the house's
side of the inverter, so a little off the battery's own count. The page now scrolls (`.chart-wrapper` has a minimum
height of most of the screen). **`BatteryChart`'s canvas sits in its own `.chart-canvas-area` under the mode toggles**:
Chart.js sizes a canvas to its parent, so with the toggles in the same parent the chart ran as far below the component
as the toggles are tall (two rows on a phone), which put the legend under whatever sat beneath it ("Show next 7 days").
Seen rendered only against a made-up mock API at 375×812 and 1280×800, not against real data.

**"What if?"** (owner, 2026-12-02; seen only against a stub API with a minimal SignalR server, not the real app). A
**What if?** button beside "Show next 7 days" opens [ScenarioPanel.vue](src/components/ScenarioPanel.vue), a sheet at the
bottom of the screen (not a modal, so the chart above stays visible; z-index 1000) with presets (Use +20%, Cloudy week,
No export), sliders for use (−50% to +100%) and solar (0 to 150% of the forecast), an "Allow export to the grid" switch,
the status ("Calculating…", an error with "Try again", or "Showing this what-if on the charts") and Reset. The sliders
ask when let go (`change`), not while dragged. While a what-if is on, [ScenarioBanner.vue](src/components/ScenarioBanner.vue)
("What-if: use +20%, solar 40%", amber, with "Change" and "Show real forecast") sits under the date bar, and the day
charts and the 7-day overview draw the what-if's prediction in place of the live one: `BatteryView` has one swap,
`shownProjection = whatIf.projection || projection`, used wherever it read `projection.value`, and `projection` itself is
never written by a what-if, so going back is instant. State is in memory only (`useBatteryScenario`, one per page):
a reload always shows the real forecast. The planner is C# in the app, so the page only asks: `batteryScenarioApi.request`
POSTs `battery-scenario` (404 reads as "The server does not have what-if yet") and the answer arrives over SignalR as
`battery-scenario-result`, handled by the page's existing connection (`useSignalR` keeps one handler per event name and
`BatteryView` disconnects on unmount, so the panel never opens a connection of its own). The pure logic and the request
runner are in [utils/scenario.js](src/utils/scenario.js) with tests: one request at a time (the newest wish wins), the
answer matched by `requestId` (one that beats the POST's reply is kept until the id is known), a busy or too-soon app
asked again every 3.5 s up to 4 times, and "The house app did not answer. Is it running?" after 20 s. The result has the same
points as `battery-plan`'s `projection`, so `normaliseProjection`, `projectionToShow`, `dailyProjectionTotals` and the
chart code are reused unchanged. Back-end: see "What if? scenarios" in the root `CLAUDE.md`.
`useSignalR`'s `ensureConnected()` (called when a phone's tab becomes visible again) used to lose every handler registered
with `on()` when it had to reconnect, because `disconnect()` forgets them; it now keeps the instance's handlers across
the reconnect (found while adding this; it affected the battery page's other events too).
**Testing it locally:** the browser's cookie jar is shared across `localhost` ports, so another page's house ID can
replace yours; use a host like `scenario.localhost:3000` and `VITE_API_URL` in a git-ignored `.env.local`.

**"Tariff what-if"** (owner, 2026-12-02; seen against the local Functions app and SignalR emulator with a stand-in house app that replays messages recorded from the real
service, at 375x812 and desktop width; not against the NetDaemon app itself). A **Tariff what-if** button in the same row opens
[TariffWhatIf.vue](src/components/TariffWhatIf.vue), an inline panel (a table needs the width, so it is not a sheet): choose a month (the last twelve that are over),
what export is paid at (Outgoing Octopus or Outgoing Fixed), the region (default: read from the house's tariff) and **which import tariffs to compare** (a closed
"Import tariffs" disclosure showing "All 7 tariffs" or "3 of 7 tariffs"; open, a pill with a checkbox per tariff and "Choose all"), then "Work it out". Until the owner
unticks some, all seven are compared; with none ticked the button is disabled and says to choose one (the app reads an empty list as all). Once an answer is in, the
house's own tariff's pill is ticked and locked ("Yours"): the app prices it whatever was chosen, since every saving is measured on it. A request names `tariffs` only when
some are left out; the products themselves (variable before 12-month fixed) are still the app's choice. The table has
what was paid, then a row per tariff with the repriced and planned cost and the saving against the house's own tariff in the same column; tap a row for the rates,
the figures behind the total, the car's cost, a daily chart (Chart.js `Line`; a day with no data is a gap, never a zero) and the rules that are listed, not
modelled. It says how many hours were missing (and which days), has "How these figures are made" for the caveats, and shows how close repricing comes to the bill
on the house's own tariff, saying that this is close by construction for that row (not a measured error), with the independent export figures beside it. A tariff that cannot be priced says why and has no figures. On a phone each row becomes a card with its figures
under their own labels.
State is in memory only (`useTariffWhatIf`, one per page). The pricing is C# in the app, so the page only asks: `tariffWhatIfApi.request` POSTs `tariff-whatif`
(404 reads as "The server does not have the tariff what-if yet") and the answers arrive over SignalR as **several** `tariff-whatif-result` messages with the same
`requestId`: the first has the repriced figures, then one per tariff as its planned figure is worked out, the last with `final: true`; each replaces the last.
The pure part, with tests, is [utils/tariffWhatIf.js](src/utils/tariffWhatIf.js): `TARIFF_CHOICES` / `ALL_TARIFF_IDS` (a copy of the catalog's ids: change them with `TariffWhatIfRequestDto.KnownTariffIds`), `requestBody`, `monthOptions`, `normaliseResult` (a missing figure stays `null` and shows as "-"),
`tariffTable` (savings against the own-tariff row, or against what was paid when it has none), `repricingCheck`, `dailyChartData`, and `createTariffRunner`: one request at a
time, an answer that beats the POST's reply kept until the id is known, a busy app asked again 3 times 6 s apart, 90 s to the first message and 60 s between the rest
before "The house app did not answer". Back-end: see "Tariff what-if" in the root `CLAUDE.md`. The page's SignalR handler is the one extra `signalR.on` in `BatteryView.vue`.

**"Why?", tap-to-select and "This week"** (owner, 2026-12-02). *Why:* the tooltip on the dashed predicted battery % line
(tap on a phone) says what the battery does there, the planner's reason (a plain sentence for the action when it gave
none), the price context (buying vs the peak later, the export rate, or what importing would cost) and that hour's solar
and house use (`predictionWhyLines`, `priceAtMinute` in `utils/autoPlan.js`; the reason is one line, which the shared tooltip wraps
to its own width: it used to be wrapped to 34 characters by hand, see **Tooltips**). A tap on the line no longer opens the zone editor under it (the click handler in
`BatteryChart`'s interaction plugin skips a hit on the predicted line; the dataset has a 14 px `pointHitRadius`). *Tap a
day:* tapping the "Next 7 days" overview (line or bars) emits `select-day` and `BatteryView.showDay` shows that day above
and scrolls back up to it. *This week:* [WeekStrip.vue](src/components/WeekStrip.vue) on the landing page is one cell per
day from the same projection (`weekStrip` in `utils/projection.js`): a sun, partly-sunny or cloud icon rated against the
week's best solar day (two thirds / a third; the seasons make an absolute cut-off meaningless), predicted solar kWh and
net cost (green `+£` is income), and a dot where a VPP event falls (not one the house has opted out of). Beside the title
is the place the forecast was for (see "Where the weather forecast was for"), under it where the two do not fit. It shows
nothing without a house ID or projection, and the whole strip opens the battery page. **Layout:** `BatteryChart`'s root is
`position: absolute; inset: 0` inside the now `position: relative` `.chart-wrapper`: with `height: 100%` the first layout
pass left the percentage unresolved, the chart was created some 40 px too tall (seen in the chart size diagnostic: container
620 against 580) and overran the "Show next 7 days" button.

**Forecast vs actual on a past day** (owner request, 2026-12-02; backend not yet live). On the hourly **Energy** and
**Cost** charts, a day before today shows the prediction the app kept for it (`GET battery-forecast-snapshots?date=`,
[batteryPlanApi.getForecastSnapshot](src/services/batteryPlanApi.js); 204 and 404 are "none kept", no toast) as the
usual dashed forecast bars **over the real bars, at the same width** (the recap datasets are in their own stack with
`grouped: false`, and so are the real ones while a recap is shown; otherwise Chart.js would put them side by side at
half width, unreadable at 375px), with the [ForecastRecap](src/components/ForecastRecap.vue) panel beneath:
"Predicted £0.75, actual £1.25; solar was 30% under forecast", a table of net cost, solar, house use, import and
export (predicted, actual, difference), when it was made, and the caveats. Where nothing was kept it says so plainly.
It is off on today, future days and the Battery % chart. The wiring in `BatteryView` is one composable call
([useForecastRecap](src/composables/useForecastRecap.js): fetches once per day for the visit, ignores an answer for a day
already left) and two chart props `recap-energy` and `recap-cost`; the sums are in
[utils/forecastVsActual.js](src/utils/forecastVsActual.js) (tested: BST, the 23- and 25-hour days, a snapshot made late
in the day, hours not recorded, netting the grid per hour, cost turning into income, tiny predictions). It reuses
`forecastEnergyByHour` and `forecastCostByHour` by reading the snapshot "as of" the moment it was made. **Like for like:**
only wall hours present on both sides are summed (the note says "Compared over N hours" when that is not the whole day);
import and export are netted per hour on both sides, because the prediction's are gross and the history's `gridKwh` is
net; the cost difference is money, never a percentage; a prediction under 0.5 kWh gets no percentage (December
solar), and house use then stands in for the sentence. The prediction **leaves out the car and plans use with a safety margin on top** (×1.1 before forecast tuning), so
real use, import and cost run higher on a car-charging day: the panel says so and does not adjust. Seen rendered only
against a made-up mock API at 375×812 and desktop size.

**Forecast tuning note** (owner request, 2026-12-02; backend not yet live; seen rendered only against a made-up stub API at
375×812 and 1280×900). Under the forecast recap, on the hourly **Energy** and **Cost** charts (any day),
[ForecastTuningNote](src/components/ForecastTuningNote.vue) says what the planner plans with, from `tuning` on
`GET battery-plan` ([normaliseTuning](src/utils/forecastTuning.js)): "Planning use at ×1.03 and solar at ×0.91 on sunny days
and ×1.06 on dull ones, from the last 21 days." While the app is still collecting days it says so ("3 of 14 days measured",
the constants), and with the switch off it says "Forecast tuning is off". Two checkboxes save, **Tune house use from past errors** (on by default)
and **Also tune solar** (off by default: the replay found it loses more solar, so the page says "solar as forecast" until the owner opts in),
`battery.forecastTuning` and `battery.forecastTuningSolar` ([useDeviceSettings.saveForecastTuning and saveForecastTuningSolar](src/composables/useDeviceSettings.js), whole-blob save like the
planned usage; the app re-plans at once), and a "How wrong the forecast has been" disclosure holds the table (days, real vs
forecast, daily error, and how often the plan came out at or above what happened; about 50% is balanced), where the factors are
heading, and the latest changes with their reasons. Nothing shows from an older app (no `tuning`). The recap's caveat about
the use margin no longer names a number (it was "110%"), because the factor now moves. Back-end: "Self-tuning forecasts" in the root `CLAUDE.md`.
**Battery health** (owner request, 2026-12-02; backend not yet live, rendered only against a made-up mock API at 375×812 and
desktop size). A **Battery health** button in the row under the chart (with "Show next 7 days") opens the
[BatteryHealth](src/components/BatteryHealth.vue) section (remembered in `localStorage` `battery-show-health`; hidden in the
yearly and monthly views). It loads `GET battery-health` once when it opens ([batteryHealthApi](src/services/batteryHealthApi.js);
404 = "no figures yet", no toast) and **does none of the sums**: the Functions app works the summary out
(`BatteryHealthSummarizer`), and [utils/batteryHealth.js](src/utils/batteryHealth.js) words and lays it out (tested: the
sentence, the warranty bar, the chart model, months and ticks). Contents: one plain sentence ("About 98% of the usable
capacity you entered (19.7 kWh), from 579 large charge swings; no clear change since March", or "too early to see a trend",
or that there are too few swings, never a number it cannot back); **cycles to date**; **round-trip efficiency** for the last
30 days and all time, saying how many of those days come from hourly history (which reads low); **throughput against the
warranty** as a bar, which only appears once the house has set the limit (battery setup → Warranty throughput limit; until
then it says how) and says whether the figure is the inverter's lifetime counter or a sum of stored days (a floor); and the
**capacity estimate by month**: an SVG (not Chart.js, so the error bars are plain lines) of the stored-energy estimate with
its middle-half range, and the charging and discharging medians behind it as thin lines, plus the usable capacity as a dashed
reference line. Charging and discharging are shown as two series and never pooled: see CLAUDE.md → Battery health for why
(on the owner's battery they read 20.9 and 17.7 kWh per 100%). The SVG is drawn at the width of its box (a `ResizeObserver`),
not scaled from a fixed viewBox, because scaling made its text 6px on a phone. Months at either end with too few swings
are left off; one in the middle is a gap. The year is on the first month only when the chart crosses a year. The battery
setup modal's Battery tab gained **Usable capacity**, **Warranty throughput limit** and a collapsed "Battery health
sensors" group (optional entity IDs; typed, not picked, because Home Assistant disables the entities and so they are not
in the pushed entity list). The modal keeps every other field of the battery settings on save, as before.

**VPP earnings in costs.** Energy history points (hours, and the days from `energy-history-range`) carry
`vppExportKwh` (net export during VPP export events) and `vppEarningsPence` (an estimate: Axle pays on smart meter
readings). `loadDailyEnergy` and `loadMonthlyEnergy` in `BatteryView.vue` carry and sum them, the cost table
(`EnergyTable.vue`, cost variant) has a **VPP** column after Export with Net = import − export − VPP, and the cost
charts, which draw one net bar per period, take VPP off the net and say how much of it was VPP in the tooltip, marked
estimated.

## Tooltips

There is **one tooltip in the whole app** (2026-12-02, after the owner found them hard to use on a phone: Chart.js's canvas
tooltip sat on top of the decision strip's, neither had a close button, and a touch tooltip vanished as the finger lifted).
`TooltipHost.vue` is mounted once in `App.vue` and draws it as HTML, teleported to `body`; everything that wants to show one
goes through the singleton controller in `composables/useTooltip.js` (`tooltips.show({ owner, content, anchor, ... })`), so
opening one replaces whatever was showing, wherever it came from. Behaviour:

| | Mouse | Finger |
|---|---|---|
| Show | hover (no close button, never takes the pointer) | a **tap** (not the touch-down, which may be a scroll) |
| Pin | a click: stays, with a **×** (32 × 32 px) | every tap pins |
| Move | click another point (hovering does not move a pinned one) | tap another point |
| Close | ×, Escape, a tap outside it, the window resizing, its point scrolling out of view, a modal opening over it | the same |

A scroll (of the page or of anything the chart sits in) does not close it: it follows the chart that owns it, by that
element's movement, and goes once its point is off screen. (A tap on the "Next 7 days" overview also scrolls the page
back up to the chart above, so its tooltip follows the overview off the top of the screen: that tap is for picking the day.)

Escape is handled in the capture phase and stops there, so it closes the tooltip and not a modal under it. Pinned, it is
`role="dialog"` and takes focus; hovering, `role="tooltip"`. Text wraps to the tooltip's width (max 20 rem): never wrap
lines by hand.

- **Placement** is pure, in `utils/tooltipPlacement.js` (`placeTooltip`, tested): above the point, else below, else
  beside it, never covering it when any side has room; inside the viewport less the `--safe-*` insets (read off a hidden
  probe, because those custom properties hold `env()`, which only resolves where it is used) and inside the chart's box
  on each axis where it fits there.
- **z-index** follows the opener: 900 normally (over the page, under every modal) and, inside a modal, 50 over that
  modal's own z-index (so under its child modal, which is 100 over). It is read from the anchor's ancestors; nothing is
  passed in.
- **One at a time and pinning** live in `utils/tooltipController.js` (tested). Every opener has an `owner` id and only the
  owner can hide what it showed, so one chart's "the pointer left" cannot close the tooltip another just opened.

**Adding a tooltip to a chart.** Put `...sharedTooltip` (from `utils/chartTooltip.js`) in the chart's `plugins.tooltip`
options, call `registerChartTooltip()` next to the other `ChartJS.register`, and keep the `callbacks` you already have:
the title and lines they return are what the HTML tooltip shows (`displayColors` still decides whether the first line of
each dataset has a colour swatch). `sharedTooltip` turns Chart.js's own canvas tooltip off and hands it to `external`.
The click and tap behaviour comes from a plugin registered once for every chart. A chart that draws a tooltip of its own,
as `BatteryChart` does for the decision strip, keeps its own state and passes it to `bridgeStripTooltip(chart, state)`
from a **synchronous** `watch`, so it takes part in one-at-a-time too.

**Replacing a `title` attribute.** A `title` shows only on a mouse hover, so use `v-tip` (`directives/tip.js`, registered
in `main.js`) wherever it carries information: `<span v-tip="text">`, one line per array entry, `v-tip.stop` to keep the
tap from reaching a clickable parent. It shows on hover after 300 ms, pins on a tap, click or Enter/Space, removes the
`title` (or the browser would show two) and makes a plain element focusable. **Do not put it on something that already
does something when tapped** (an action button, a sortable header, a row that opens an editor): a tap cannot do both.
Those keep their `title` as a desktop hint, or get a separate ⓘ as the energy table's columns have. For a button that is
`disabled` because of something worth explaining (a group boost locking a zone's boost button, the 3D view's Signal
button without a Zigbee mesh), do not use `disabled` — a disabled button gets no taps — use `aria-disabled`, a class that
styles it the same, a guard in the handler, and `v-tip` with the reason only while it applies.

**What was checked.** Rendered against a made-up harness (real `BatteryChart`, `BatteryOutlook` and `TemperatureChart`
with stub data, not committed) at 375 × 812 and desktop size, light and dark: taps on the battery % line, the decision
strip, the 7-day overview and the temperature chart inside a modal; hover, click, ×, Escape, tap outside, scroll, and a
modal opening over a pinned tooltip. The browser pane's mobile preset still sends mouse clicks, so the finger path was
driven with synthetic `touchstart` / `touchend` / `click` events, which is not a real phone. Its animation frames are
slow, so Chart.js's throttled events arrive about a second late there. **Not seen on a real phone.**

Not moved (a tap on them acts, or the text only repeats a label): the `title`s on action buttons (move up and down,
edit, delete, history, the layout buttons), on `ValveHealthBadge` (a button that opens the Devices list, which explains
each finding), on a greyed-out `ScheduleItem` (the row opens its editor, so its reason, "Not today" or "not running: the room is not
occupied", stays a hover-only `title`; the days it runs on and "Due now, but not running: ..." are on the row, but the
reason for an unmet room condition that is not due yet is not), on
the schedule editor's detector dots (their state is also a hidden text and a colour), on the weekday buttons and theme
swatches, and on the boiler line in `HeatingView` (a button that opens the history).

## Conventions

- Composition API throughout, `<script setup>`.
- No UI framework — plain CSS, mobile-first.
- 20 themes, defined as CSS custom properties on `[data-theme]` in `index.html` and
  switched by `useTheme`.
- Modals: fixed overlay plus centred panel, base `z-index` 1000, `fadeIn`/`slideUp`
  animations. A modal opened from another modal takes a `z-index` 100 higher, passed as
  a prop.
- Sentence case for all UI text — "Add new room", not "Add New Room".
- Tooltips: never a bespoke popup or a `title` that carries information; see **Tooltips** above.
- **Never render `room.name` directly.** Rooms have two names: `name` is the canonical one
  the NetDaemon app matches on to find the room's radiator, plugs and sensors, and
  `displayName` is the UI-only one the user can edit. Always go through
  `roomLabel(room)` in [src/utils/rooms.js](src/utils/rooms.js), which falls back to
  `name`. Renaming is display-only by design — see **Heating** in the root
  [CLAUDE.md](../CLAUDE.md) for why changing `name` breaks hardware.
- `cleanRoomsForApi` in `HeatingView.vue` whitelists the fields sent to `POST /schedules`,
  and that payload replaces the entire blob. Any room field not in that whitelist is
  silently wiped the next time anything is saved — add new fields there as well as to the
  C# DTO.
- **The layout is a tree of any depth.** `layout` (rooms and groups, groups holding more of either) is saved
  next to the flat `rooms` list; `LayoutNode` renders itself for each group's children, and a group shows
  whether anything inside is heating plus the temperature (one value if every room agrees, otherwise the
  range). Edit layout mode gives every card choose-icon / move-up / move-down / "Move to…" buttons, and
  the toolbar adds "Add group". All the rules (moving, nesting without cycles, deleting a group without
  losing its rooms, reconciling a layout with the room list) are pure functions in `utils/roomLayout.js`.
  Layout state reaches `LayoutNode` through provide/inject (`utils/layoutContext.js`) rather than props,
  since it recurses. `cleanRoomsForApi` must keep sending `layout`, or the next save resets everyone's arrangement.
- **Devices per room.** Each room state carries `devices` (thermometer, radiator valves, heater plugs, the
  upstairs bathroom's towel rail (role `towelRail`: not in HA, never shown as unavailable, its state the boiler's) and
  presence devices — desk plugs and their power, TV power, the living room's lights plug, phones (since
  2026-10-21 listed as the phone, "On the home Wi-Fi", not the router's online list) — each with its live HA
  state), built by the NetDaemon app from the same switches that bind the zone. An expanded room card has a quiet
  "Devices (n)" link under its schedules, an expanded group a "Devices in …" link at the top listing every zone
  inside it, and the page toolbar a **Devices** button for the whole house (`houseDeviceSections`, layout order,
  then batteries placed nowhere; since 2026-10-21); all open `RoomDevicesModal`, which has filter toggles (All,
  TRVs, Plugs, Heating = TRVs and heater plugs, Thermometers, Battery = the battery list; `DEVICE_FILTERS` /
  `filterSection` in `utils/roomDevices.js`) and
  shows each zone's devices under **Readers**, **Heaters** and **Presence** (`groupDevices` /
  `DEVICE_GROUPS` in `utils/roomDevices.js`) by friendly name. Entity IDs are deliberately not shown (owner,
  2026-10-19); they are only keys.
  Labels and state text are pure functions in `utils/roomDevices.js`. `devices` is display only and is
  never sent back: `cleanRoomsForApi` leaves it out, as it should. The readings are a snapshot taken when
  the NetDaemon app last uploaded room states, which it does only when some room's temperature, heating
  on/off or active track changes, so a device-only change (plug switched, TV power, valve target) waits for
  the next such upload. Left that way deliberately (2026-10-19).
- **Silent thermometer.** A room card shows "No reading" and a dash for the temperature while its room state's
  `thermometerSilentSince` is set (since 2026-10-31): the zone's thermometer has stopped reporting, and the app gives
  the zone no heat until it does. Carried through both room-state merges in `HeatingView.vue`.
- **Boiler indicator.** In relay mode the heating page's toolbar shows "Boiler on/off since …" from the
  `boiler` that comes with room states (`boilerState` in `HeatingView.vue`): the state the app keeps the boiler
  relay in (until 2026-10-31, a belief from fingerbot presses). Nothing is shown while the boiler thermostat runs it.
- **Low batteries** (owner, 2026-10-20). Room states carry `batteries`, every replaceable battery with its HA
  area and its device's entities. `utils/batteries.js` (with tests) places each: on every zone whose heating
  uses the device; else on the zone or group its HA area is mapped to (`heating.areaPlacement`, edited in the
  `BatteriesModal`, opened from **Edit layout → Batteries** or by tapping the toolbar's battery); else at the
  top of the page. `BatteryBadge` shows the lowest battery at 20% or below (`LOW_BATTERY_PERCENT`; red at 10%)
  before the temperature on its zone or group card, and in the toolbar for unplaced devices. A collapsed group
  also shows the lowest of everything inside it (`LayoutNode` works this out), so folding cannot hide one.
  Devices lists show a **Batteries** block per zone, and sections for batteries placed on a group. Batteries
  only change on the app's next room-state upload, which a changed battery now triggers by itself.
- **Zone occupancy.** Each zone in a devices list shows which presence detectors make it count as in use
  ("In use when: …") and an **Occupancy** button opening `ZoneOccupancyModal`. It ticks from every detector the
  app offers, with whether each is on now and whether it counts towards House. The detectors arrive on room
  states as `occupancy`, and `mergeSchedulesWithStates` / `loadRoomStates` must copy it across. The choice is
  saved as `heating.zoneOccupancy` through `useDeviceSettings().saveZoneOccupancy`; the first save writes every
  zone's built-in detectors plus the edit (`occupancyFirstSaveMap`). Pure helpers and tests are in
  `utils/zoneOccupancy.js`.
- **Device rules.** Each heater plug and radiator valve in a devices list shows its rules summary and a
  **Rules** button opening `DeviceRulesModal` (schedule windows, presence sources with Any/All: House, the zones and
  the phones, from `presenceSources(rooms, layoutTree)` in `utils/deviceRules.js`, which names a clashing zone label
  by its group; and the device's
  **pre-heat**, 0–60 minutes in 5-minute steps; unset is **Auto** for a radiator valve (the app works it out from how
  fast that valve has warmed its room; saved as no value, `PRE_HEAT_AUTO` while editing) and none for a heater plug, so
  the dialog takes the device's `role`, and the summary mentions pre-heat only when it differs from that default).
  The dialog also takes the `device` to say what Auto amounts to, from the `preHeatAuto`, `heatingRateCelsiusPerHour`,
  `heatingRateSamples` and `warmUpMinutes` the app publishes on a valve; `utils/warmUp.js` formats them, and the
  devices list shows each valve's rate and, per zone, the longest expected warm-up. A valve with no warm-up of its own
  that goes by another valve's in its zone carries `heatingRateFromEntityId` (since 2026-10-23); the list and the
  dialog name that valve (`RoomDevicesModal` passes the name as `rateFromName`), and an Auto valve on the 30-minute
  fallback says so on its own line.
- **Radiator valve health** (since 2026-10-23): each valve carries `valveHealth`, what the NetDaemon app has seen it
  do wrong (let hot water through while shut, or stay cold while open), each kind with whether it is `flagged` (seen
  and not cleared by a later boiler run). `utils/valveHealth.js` (with tests) turns it into sentences in the user's
  temperature unit and time format; the devices list shows a flagged fault in full with what to check, and a cleared
  one in a line. `ValveHealthBadge` puts a "Valve" warning on the zone's card, and on a collapsed group's card for
  any zone inside, and opens the devices list. Read-only: nothing in the UI tests or moves a valve.
  `normaliseRules` must carry `preHeatMinutes`, or saving the dialog would wipe it. Tracks still carry a
  `rampUpMinutes` (the schedule editor always sends 30), but since 2026-10-19 the app ignores it: pre-heat is
  per device. Rules live
  in the device-settings blob as `heating.deviceRules` (see CLAUDE.md → heating). While that is `null` each
  drivable device carries the app's built-in `rules` (`rulesAreDefault: true`); the first save writes every
  device's defaults plus the edit (`firstSaveMap`), because once saved a missing entry means "no rules".
  Pure helpers and their tests are in `utils/deviceRules.js`; saving goes through
  `useDeviceSettings().saveDeviceRules`.

- **What is open is remembered** (owner, 2026-10-20). Any number of groups can be open at once, and one zone
  card at a time. Both are kept in `localStorage` as `heating-expanded` (`{ roomId, groupIds }`), saved by a watch
  in `HeatingView.vue` and restored on mount. It replaced the `heating-app-expanded-room` cookie, which stored the
  room id as text and so never matched the numeric id again; the old cookie is deleted on load.
- **The heating page paints from a saved copy, then updates it** (owner request, 2026-11-10; checked in the browser
  against a stand-in API; deployed to the live site the same day). `HeatingView.vue` keeps the last schedules and room-states
  responses, and `useDeviceSettings` the last device settings, in `localStorage` through `utils/apiCache.js`
  (`cache:{houseId}:heating:schedules`, `…:heating:room-states`, `cache:{houseId}:device-settings:current`; cleared on
  disconnecting a house). On load the rooms render from it in the first frame, with no spinner, while schedules and
  room states are fetched together; new values replace the old ones when both have arrived, and a failed fetch keeps
  what is shown ("Showing saved data" with a Retry). The spinner and the error page appear only when there is nothing
  saved. Three things to keep true if you touch it:
  - **Saves are refused until the server has answered** (`schedulesConfirmed`, `requireConfirmedData`; in the composable,
    `settingsLoaded` and `requireServerSettings`). A save replaces the whole blob from what is on screen, so one made
    from a stale saved copy would undo a change made on another device. Every new save handler needs the guard.
  - A refresh that is overtaken by a newer one is discarded (`loadSequence`), and a tab that was hidden refreshes
    silently, with no toast.
  - Room-state *failures* no longer reset temperatures to defaults; the last ones stay.
  The page itself is still blank for the moment the JS bundle loads (the service worker, if registered, is push-only
  and caches nothing, so it makes no difference: see **Push notifications**).
- **A group's header counts what sits directly inside it** as zones ("4 zones"), rooms and groups alike, not
  every room nested below.
