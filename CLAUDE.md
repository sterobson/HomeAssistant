# Claude instructions for this repo

Home automation for a single house: a NetDaemon app that talks to Home Assistant
hardware, an Azure Functions API that stores configuration and history, and a Vue
SPA that drives both.

## Write back what you learn

These docs are the project's memory. Much of what matters here — which battery a device
takes, that an API lies about timestamps, that renaming a room unbinds its hardware — is
not recoverable from code, so if it isn't written down it is lost and the next person
rediscovers it the hard way. Before ending a session in which any of the following
happened, update the doc named:

| You learned | Write it here |
|---|---|
| A physical fact about a device (battery type, tooling, where it is, that it's deliberately offline) | [HOME-ASSISTANT.md](HOME-ASSISTANT.md) → Device inventory |
| An API or tool behaved in a surprising way, or a timestamp/status code misled you | [HOME-ASSISTANT.md](HOME-ASSISTANT.md) → Gotchas, as a new numbered row |
| You confirmed a spec marked † by hand | Upgrade it to ✔︎ in the battery table |
| You wrote a Home Assistant query or setup step you'd run again | A script in [tools/ha/](tools/ha/README.md), listed in its README |
| A deploy target, slot, URL or secret location changed | [DEPLOYMENT.md](DEPLOYMENT.md) |
| An endpoint, storage container or SignalR event was added or removed | [Functions README](Backend/HomeAssistant.Functions/README.md) |
| A route, composable, service or convention changed | [Frontend README](Frontend/README.md) |
| Structure, commands or a load-bearing gotcha changed | This file |

Prefer correcting a wrong line over appending a new one, and say how a fact was
established — verified by hand, read from the API, or taken from a vendor spec. A
confident wrong doc is worse than a gap. All of these docs were ~11 months stale as of
October 2026; that is what this section exists to prevent.

## The three deployables

| Path | What it is | Runs on |
|---|---|---|
| `Backend/App` | NetDaemon 5 app (`net10.0`). Owns all hardware control — heating, battery, lights, reminders, waste. | The Home Assistant host, at `\homeassistant.local\config\netdaemon6`. Updated over the air. |
| `Backend/HomeAssistant.Functions` | Azure Functions, isolated worker (`net10.0`). The HTTP API plus all Blob/Table persistence and SignalR fan-out. | Azure, slot `homeassistant-prod-functions`. |
| `Frontend` | Vue 3 + Vite SPA. | Azure Static Web Apps, at `https://homeassistant.everymilesoftware.com`. |

`Backend/Tests` (MSTest + NSubstitute + Shouldly) covers `Backend/App` only. There are
no tests for the Functions app, and the frontend's are Vitest files for the pure helpers in
`Frontend/src/utils/` only (no component tests).

Solution file: `Backend/HomeAssistant.sln`.

## Commands

```bash
# Backend
dotnet build Backend/HomeAssistant.sln
dotnet test Backend/Tests                    # MSTest

# NetDaemon codegen — regenerates HomeAssistantGenerated.cs from the live HA instance.
# Required after adding entities in Home Assistant. Needs HA reachable.
cd Backend/App && dotnet tool restore && dotnet nd-codegen

# Frontend
cd Frontend && npm install
npm run dev                                   # Vite dev server on port 3000
npm run build
npm run test:run                              # Vitest, single pass
```

## Deployment

Deployment lives in a **separate repo**: `C:\Users\stero\source\repos\Deployment\`.
Run `deploy.ps1` from there; it discovers this repo via `.deployment/deploy-config.json`.
See [DEPLOYMENT.md](DEPLOYMENT.md).

Two things to know before touching deployment:

- `.deployment/` is **git-ignored**, so `deploy-config.json` exists only on the machine
  that deployed last. It is not version controlled.
- The `deploy.ps1` in *this* repo's root is the superseded red/green script. It still
  works but writes to different secret and state locations. Prefer the Deployment repo.

To check what is actually live, don't infer it from git — ask the deployed app:

```bash
curl -s https://homeassistant-prod-functions.azurewebsites.net/api/version
```

That returns the `DeploymentVersion` baked into the assembly at build time
(`/p:DeploymentVersion=<stamp>-<sha>`), so the SHA tells you the deployed commit.
The NetDaemon app reports its own version separately via `version.txt`
(`yyyyMMddHHmmss` UTC), written by the `GenerateVersionFile` MSBuild target on publish.

## Running it locally — do NOT `func start` in the Functions folder

`Backend/HomeAssistant.Functions/local.settings.json` points `ScheduleStorageConnectionString` at a **real
Azure storage account** and `AzureSignalRConnectionString` at the **live SignalR service**. Running the
Functions project from its own folder reads and writes real Azure data, separated only by the house ID. That
account is **not** the one production uses, though: it is `personalprojectsa4ee`, while the production Functions app's
own setting names `homeassistantprodstorage` (read from the app's settings with `az`, 2026-10-21, after a backfill
written with the local connection string never appeared in production). For anything that must reach production's
data, take the connection string from the Function app's settings, as `tools/ha/boiler-history-backfill.cjs` does. The NetDaemon app has two matching traps: it loads its `appsettings.*development*.json` files *after*
environment variables (so env vars cannot redirect it), and it caches schedules, device settings, battery
rules, warm-up rates and valve health in `%LOCALAPPDATA%\HomeAssistant`, shared by every copy and not keyed by house.
(On the host, as an add-on, the same caches live in `/data/HomeAssistant`, the only folder that survives an
add-on restart; see `LocalStorageFolder`.)

**[LocalEnv/](LocalEnv/README.md) runs the whole stack safely**: a published copy of the Functions app on the
Azurite emulator with its own settings, a one-off snapshot of production data under the non-production house ID
`LOCAL-COPY`, the real NetDaemon app reading your real devices, and `ha-guard-proxy.cjs` between it and Home
Assistant, which blocks every command that could change a device and logs it as `WOULD CALL ...`. Without that
guard, a local app immediately tries to drive the real SolaX inverter. Its isolation was checked at the network
level, not just by configuration; see the README for how, and for the one-time start sequence.

Set `HOMEASSISTANT_LOCAL_STORAGE` to give any extra copy of the app its own cache folder.

## Querying the live house

You can read and control the real Home Assistant instance from a dev machine:
`http://homeassistant.local:8123`, bearer token in
`Backend/App/appsettings.secrets.development.json` → `HomeAssistant.Token` (git-ignored;
never print or commit the value).

**Read [HOME-ASSISTANT.md](HOME-ASSISTANT.md) before querying it.** Several non-obvious
traps there will otherwise produce confidently wrong conclusions — chiefly that
`/api/history/period/{start}` silently defaults to a one-day window, that a state object's
`last_changed` is rewritten on every HA restart and integration reload (so it does *not*
tell you when a device failed), and that service calls return **HTTP 200 even when the
device is unreachable**. Always read state back instead of trusting the status code.

That file also holds the device inventory — battery types and levels, which sensors are
mains versus battery, and which devices are deliberately offline.

**Use the scripts in [tools/ha/](tools/ha/README.md) before writing your own queries.** They cover
state history (`entity-history.cjs`), what caused each change (`who-changed.cjs`: a user, the
NetDaemon app as "Supervisor", or the device itself), add-on state, logs and restarts (`addon.cjs`), running the
monthly valve exercise now (`valve-exercise.cjs`),
finding entities by friendly name (`find-entities.cjs`),
the device/area registry (`list-devices.cjs`), pairing a Zigbee device with house-style names
(`pair-zigbee.cjs`) and creating HA automations from version-controlled JSON
(`put-automation.cjs`, with the files in `tools/ha/automations/`) and updating a Zigbee device's firmware (`ota-update.cjs`,
whose `--install` is the third that writes; the entity keeps showing the old version afterwards, so it asks the device), and rebuilding stored
battery price days from Octopus's public rates (`pricing-repair.cjs`, a dry run unless `--apply --i-mean-production`: a fourth, and it writes the
**production Functions app**, not Home Assistant). Only those four write, apart from `remote-export-test.cjs --apply`, which
discharges the battery to the grid by remote control (only with the owner watching; the README's table marks every writer). They read the token without printing it and already
dodge the history and timestamp traps. When you write a new query you'd want again, add it there
and list it in that README.

Writes move real hardware in someone's home. Ask first, and say what will physically
happen.

## Heating: the one thing that will catch you out

**Room names are the join key between configuration and hardware.** Room names are not
defined in code — they live in the `schedules/{houseId}.json` blob. Three separate
`switch` statements match on `room.Name.Trim().ToLower()` to decide what a room is
wired to:

- `GetSwitchesForRoom` — which plugs and valves to drive
- `GetCurrentTemperatureForRoom` — which sensor to read
- `PresenceService.CanDetectIfRoomInUse`

all in [HeatingControlService.cs](Backend/App/Services/Climate/HeatingControlService.cs)
and [PresenceService.cs](Backend/App/Services/PresenceService.cs). Renaming a room in the
blob silently unbinds it from its hardware — every switch falls through to `[]` or `null`
with no error. Adding a room means adding arms to all three.

**So rooms are renamed through `displayName`, never `name`.** `RoomDto`/`RoomSchedule`
carry an optional `DisplayName` that is UI-only — nothing binds to it, and the heating
code never reads it. The frontend renders every room through `roomLabel(room)`
([Frontend/src/utils/rooms.js](Frontend/src/utils/rooms.js)), which falls back to `name`
when no display name is set. In Edit layout the pencil button on a room or group opens one dialog that
changes its name and emoji together (a room leaves the name empty to fall back). `name`
stays as the canonical hardware key. Two traps if you touch this:

- `cleanRoomsForApi` in [HeatingView.vue](Frontend/src/views/HeatingView.vue) whitelists
  the fields it POSTs, and that payload replaces the whole blob. A field missing from the
  whitelist is wiped on the next save of anything.
- Render room names via `roomLabel`, not `room.name`, or renamed rooms will show their
  old name in whichever corner you missed.

**A "room" is really a heating zone, and the two dining zones share a thermometer.** The
dining room and the den each hold two zones that are scheduled and controlled independently:

| Group | Zone (`name`) | Drives | Reads | Presence |
|---|---|---|---|---|
| Dining room | `dining desk` ("Ruth's desk") | dining heater plug | dining room thermometer | yes — desk plug on and ≥ 30 W for 5 s (since 2026-10-19), until under 30 W for 15 s (since 2026-10-22) |
| Dining room | `dining room` ("Dining room") | dining TRV | dining room thermometer | yes — Ruth's desk plug switched on (since 2026-10-19; not part of "house") |
| Den | `games desk` ("Ste's desk") | games heater plug | desk thermometer (`sensor.sonoff_snzb_02d_temperature`) | yes — desk plug power |
| Den | `den` ("Den") | the two den radiator TRVs (`climate.den_radiator_1_thermostat`, `_2_`; paired 2026-10-18) | den thermometer (`sensor.den_climate_temperature`, since 2026-10-19) | yes — TV plug power (since 2026-10-19) |

Which zones sit together, and in what order, is the **layout**: an ordered tree saved as `layout` next to the
room list, whose nodes are rooms (`{ roomId }`) or groups (`{ id, name, icon, children }`), nested to any
depth ("Downstairs" can hold the Dining room group, a Kitchen, and so on). It is **purely presentation**: the
heating code never reads it, and every room is scheduled, controlled and reported on its own wherever it
sits. The room list stays flat, and a room the layout does not mention appears at the end of the top level, so
the two cannot get stuck out of step. The UI is [RoomGroupCard](Frontend/src/components/RoomGroupCard.vue) and
the recursive [LayoutNode](Frontend/src/components/LayoutNode.vue); all the tree rules live in
[roomLayout.js](Frontend/src/utils/roomLayout.js) with tests. Rooms also carry an optional `icon` (an emoji).

Four consequences worth knowing before changing any of this:

- **Presence comes from fixed detectors, and which ones count for each zone is configurable** (owner,
  2026-10-19). The detectors, each a way of telling from plugs that something is in use with its own wattage
  and hold, are defined in code in `PresenceService`. Each zone's choice of them is saved in device settings
  as `heating.zoneOccupancy` (zone canonical name → detector ids), edited from the zone's **Devices** list →
  **Occupancy** ([ZoneOccupancyModal](Frontend/src/components/ZoneOccupancyModal.vue)). Since 2026-10-21 they are
  also shown where they matter (owner): the schedule editor lists them, each with whether it is on now, under its
  room-occupancy buttons, and every track with a "room in use" or "not in use" condition lists them too
  (`zoneDetectors` in `utils/zoneOccupancy.js`; the track uses the app's reported choice, the editor the saved one).
  Each room state carries `waitingForOccupancyTrackIds`: tracks due now (started today, for the house's Home/Away
  mode, no earlier than the active track) that only their room condition holds back
  (`FindTracksWaitingForOccupancyAsync`), and the track says "Due now, but not running" with why. A track that cannot run
  now is greyed out but still opens the editor (owner, 2026-10-21): one not set for today (`utils/trackDays.js`, with
  `useToday` keeping "today" current past midnight), or one whose room condition is not met right now
  (`roomConditionMet`). Never the active track, which just after midnight can be yesterday's last one carried over. A track's
  "house occupied/unoccupied" flags (1 and 2) are **not** presence: they are the Home/Away (plane) switch in the
  page header (`HouseOccupancyState` in the schedules blob). Each phone detector is listed in a zone's Devices list as
  the phone itself (role `phone`, entity ID `phone.ste` / `phone.ruth` / `phone.ellie`, the app's own, state
  "home"/"away"; `PresenceService.DescribeOwnDevice`), not as the router's whole-house online list it is read from,
  which apps before 2026-10-21 showed as "Router". A zone is in use while
  any of its detectors is. `null` means the built-in defaults (`DefaultZoneDetectors`), which reproduce
  exactly what follows. Once saved the map is authoritative, so the UI's first save writes every zone's
  current detectors plus the edit, and a zone it leaves out has no presence. "House" is any detector that
  shows someone is there (`MeansSomeoneHome`), whichever zone it belongs to. Each room state carries its
  `occupancy` (its detector ids, whether default, and every detector with whether it is active now). Every
  detector is checked once per pass (`GetSnapshotAsync`), and both schedule conditions and device rules read
  that snapshot. Adding a *new kind* of detector is still a code change. **Phones** (owner, 2026-10-20): "Ste's
  phone on the home Wi-Fi", "Ruth's" and "Ellie's" are active while the router's online list
  (`sensor.mesh_online_devices` → `devices`, from the Linksys Velop integration) holds that phone's router id.
  They do not count towards "house" and no zone uses them by default. They read the list, not the integration's
  device trackers, which are blind to a phone on a secondary Velop unit. Ruth's phone is in flight mode
  overnight, so hers reads "away" while she sleeps. A phone that gets a new random Wi-Fi address shows up as a
  new router device, and its detector silently reads "away" until the id in `PresenceService` is updated (see
  HOME-ASSISTANT.md → router note for finding it). The built-in defaults:
  Ste's desk (`games desk`) uses its desk
  plug (on, and ≥ 40 W within the last 5 minutes). **Ruth's desk plug gives two detectors** (owner,
  2026-10-19): `dining desk` comes into use once the plug is on **and** has drawn ≥ 30 W for the whole of the last
  5 s (the desk is really being used, which her heater's default rule needs), and stays in use until the draw has
  been under 30 W for **15 s** (`DiningDeskHold`, a `LatchedCondition`; owner). Written 2026-10-22 but only deployed
  at 17:50 BST on 2026-10-23 (version `20261023165001`): until then the heater still flapped, as at 14:23–14:24 that
  day, each "off" 6 s after a single reading under 30 W. Switching the plug
  off still ends it at once. Before the hold, her equipment's dip under 30 W as it starts up switched the heater on,
  off and on again within half a minute every time the desk was switched on (HOME-ASSISTANT.md gotcha 21); `dining room` is
  in use while the plug is merely **switched on**, so the radiator can have a track for "the desk is set up".
  The second is left out of `house` (`IPresenceService.HouseZones`), because a plug left on says nobody is
  home. The `den` uses its TV plug's **power
  alone**, since 2026-10-19, through a **latch with two thresholds** (`PowerLatch`; owner, 2026-10-22): the TV is
  on once it draws ≥ 100 W and stays on until it is down to ≤ 30 W, whatever it does in between. The HA
  motion-lights automations use the same pair. Neither threshold works alone: at night the plug draws 35–80 W on
  its own (about 40 W for a minute or two most hours, 55–80 W for 35 minutes around 3 am), which with the old
  single 30 W made the den "in use" and started the boiler; and watching YouTube draws anywhere from 73 to 160 W
  as the picture changes, which with a single 100 W flipped the motion lights every few seconds (both seen on
  2026-10-22). At startup the latch replays the plug's last 10 minutes from the recorder, so it starts as it really
  was: without that, the 06:48 restart on 2026-10-22 came up during a dark scene (62–77 W), read the den as empty,
  and turned the boiler off with someone watching. "Den TV on recently" is the latch on, or off for less than 5 minutes: the hold, for the heating,
  and it does **not** count towards "house" (owner: a TV that was on a
  few minutes ago does not mean anyone is home). "Den TV on now" (the latch on for 5 s, no
  hold) does count towards "house", and matches the motion lights' rule; they follow it through their own HA
  automations, not the app. The
  `living room` (also since 2026-10-19) is in use when its stick lights plug is switched on,
  **or** its TV has drawn ≥ 30 W for the whole of the last 5 seconds — no
  hold, as specified by the owner. The TV plugs' on/off switches are deliberately not read (owner:
  only the draw matters, and a switched-off plug reads 0 W), so each TV has one presence device, its
  power sensor; the desks still check their switch. The stick lights plug follows the WiZ lamp through two HA
  automations, so living room presence inherits that lamp's detection lag (HOME-ASSISTANT.md
  gotcha 15). Heating re-evaluates 6 s after the den TV's power crosses 100 W or 30 W, or the living room TV's or Ruth's desk's crosses 30 W
  (16 s after Ruth's desk drops under it, once its hold is over). Every "for 5
  seconds" detector (den TV on now, living room TV) is a `SustainedCondition`, and Ruth's desk a `LatchedCondition`, fed by live
  readings, not a history query: the history API lags a few seconds, which made Ruth's heater flap on a
  pulsing load on 2026-10-20 (HOME-ASSISTANT.md gotcha 21). Ruth's also requires the plug to be on in the
  same condition. That was added because an off plug then kept its last power reading, but the recorder shows
  Ruth's desk plug and the dining heater plug reading 0 W within 10 ms of every switch-off on 2026-11-03 to 06
  (checked 2026-11-06), so the check is now a harmless safeguard, not a fix for something seen lately. After an app restart a steady draw counts
  as "on now" only 5 s later.
  `IsRoomInUse` returns `false` for any name it doesn't recognise, so a `RoomInUse`
  track on a presence-blind zone silently never fires, and a `RoomNotInUse` track always
  fires. That asymmetry is why the dining radiator took only the presence-free baseline
  tracks in the split. Neither the den's, the living room's nor the dining room's live tracks used a
  room condition when they gained presence, so nothing they did changed. All the rules live in
  [PresenceService.cs](Backend/App/Services/PresenceService.cs), pinned by
  [PresenceServiceTests](Backend/Tests/PresenceServiceTests.cs); the heating tests all use a
  mock and never exercise them.
- `"games room"` no longer exists — it was only ever the desk's plug and thermometer, so
  it became `games desk`. `den` drives both den radiators and, since 2026-10-19, reads its
  own room thermometer; until then it borrowed the games desk's, which read ~0.6 °C warmer
  than the room at pairing. Before the radiators were fitted its arm was deliberately empty so
  it read as "no controls".
- [RoomZoneBindingTests.cs](Backend/Tests/RoomZoneBindingTests.cs) pins each zone to the
  hardware it owns, including that an unknown name binds to nothing. If you rename a zone
  and those fail, that is the silent unbinding being caught for once.
- **The UI's device list comes from the same switches.** `GetDevicesForRoom` in `HeatingControlService`
  reads `GetThermometerForRoom`, `GetSwitchesForRoom` and `IPresenceService.GetPresenceDevices` and
  publishes the result as `devices` on each room state, which the web UI shows behind a "Devices" link.
  So adding a zone's hardware to those switches is enough for it to appear; never keep a second copy of
  the wiring in the frontend. A zone that has lost its hardware shows an empty list there.
  A zone's switches also decide its capabilities: with none it cannot set a temperature, and the UI hides its
  boost, schedules and share link. The upstairs bathroom used to have a `DummySwitchEntity` so it could be
  scheduled, which offered controls that did nothing; that was removed on 2026-10-19. Never give a zone a dummy
  device to make it look controllable. **Since 2026-10-20 it has a real one instead: its towel rail** (`TowelRail`),
  which sits on the boiler's circuit with no valve or switch, so it is hot whenever the boiler runs (owner). It is
  listed with the zone's switches, so the bathroom can be scheduled and boosted; nothing is ever sent to it, and it
  counts in the boiler decision as a radiator that is always open (below). It is not in HA, so its `devices` entry
  (role `towelRail`) has the app's own ID, and its state is the boiler's in relay mode, null otherwise.

**The hallway** (since 2026-10-20) is a zone of its own that is only a thermometer: `hallway` reads `sensor.hallway_climate_temperature`
(`HallwayClimateTemperature`) and has no switches, so it reports a temperature and nothing else (no boost, schedules or share link). Like every zone it exists only once a room named "Hallway" is in the schedules blob and the layout; the heating page cannot add rooms, so that is done with `LocalEnv/add-room.mjs` (dry run first; production needs `--apply --i-mean-production`), after the app that knows the name is deployed. It was added to production on 2026-10-20 as room 11 in the Downstairs group (`g3`), with no icon.

More heating notes:

- **Two temperature sources per room.** Schedules and the UI read the standalone room
  thermometer (`sensor.*`); valve health reads the TRV's own onboard sensor
  (`climate.*` → `Attributes.CurrentTemperature`). They are different numbers from
  different devices. Don't assume one when you mean the other.
- **A silent thermometer makes its zone's temperature unknown, and an unknown temperature means no heat (since
  2026-10-31; HOME-ASSISTANT.md gotcha 32).** HA keeps a battery thermometer's last value and calls it available for
  hours after it stops reporting, and NetDaemon sees only changes of value (a working thermometer can go 8 hours
  without one), so at the start of every pass `RefreshSilentThermometersAsync` asks when ZHA last heard from each room
  thermometer's device (`IThermometerReports` → `ThermometerReports`: `zha/devices` → `last_seen`, cached a minute).
  Not the state's `last_reported`, which sat 3¾ hours old on working thermometers while ZHA had heard from them within
  minutes (measured 2026-10-31). `last_seen` has no time zone, so after the first reading the app counts from when it
  saw the value change, on its own clock. One silent for more than `ThermometerSilentAfter` (90 minutes; an hour's sample that day heard from every
  room thermometer at least every 32 minutes) is logged once
  ("has not been heard from since"), and
  `GetCurrentTemperatureForRoom` returns null for every zone that reads it. A zone with devices and no reading, silent
  or unavailable, is switched off by `StopHeatingWithoutAReadingAsync`: heater plugs off, valves shut (unless waiting
  for the boiler), and no call for the boiler. Until then such a zone was skipped and its devices left as they were,
  so a heater that was on stayed on. A report time that cannot be read is taken as working, so a failed check never
  stops the heating. Room states carry `thermometerSilentSince`, and the room card shows "No reading" with a dash for
  the temperature. Tests: the silent-thermometer cases in `DeviceRulesHeatingTests` and `HeatingBoilerControlTests`,
  and `ThermometerReportsTests`. Live since 18:48 GMT on 2026-10-31 (NetDaemon `20261031184734`, Functions
  `2026.10.31.18.45-d4bfa74`, commit `d4bfa74`).
- **A thermometer's snowflake means "below target" (owner, 2026-12-03; live since 09:14 GMT that day, NetDaemon `20261203091357`,
  uncommitted on top of `801c04b`).** Each SNZB-02D
  shows a snowflake on its screen below its ZHA "Comfort temperature min". Every heating pass,
  `UpdateThermometerFrostSettings` ([HeatingControlService.FrostIcon.cs](Backend/App/Services/Climate/HeatingControlService.FrostIcon.cs))
  works out what each one should be: the target of the zone that reads the thermometer (the room state's, so a pre-heat or
  a boost counts) less `HysteresisOffset` (0.2 °C), and where zones share one (Ruth's desk and the dining room) the highest
  of them. A thermometer no zone has a target for that pass (the hallway, a silent one) is left as it is; the hallway's
  stays at the factory 19 °C. **The value is sent when that thermometer next reports**, not from the pass: the thermometers
  sleep and hear a write only in the moment after they report (HOME-ASSISTANT.md gotcha 50). `SubscribeToThermometerReports`
  watches each one's temperature and humidity, and on a change `OnThermometerReportedAsync` sends the setting once, through
  `IConfirmedServiceCaller` (no retry layer: the next report is the retry; a report within 20 s of a send, the humidity
  arriving with the temperature, sends nothing). A value not taken 30 minutes after it was wanted or last sent is sent from a
  pass instead, at most one per pass (`number` is not a paced domain: the SolaX inverter's settings are numbers too). A value
  HA already shows is never sent. The first version (`20261203082947`, 08:42–09:14) sent from the pass through the retry
  layer, and its writes mostly failed after 16 s each while keeping ZHA busy. The thermometer → setting map is
  `ThermometerFrostSettings` (real entity IDs; tests swap in their own via `FrostSettings`), so a re-paired thermometer with
  new entity IDs needs it updated. A success logs "… set to N°C (sent on report)"; a failure only at Debug. Nothing here can
  stop the heating. Tests: the frost cases in `HeatingBoilerControlTests`.
- **The boiler is switched by a relay, and the app keeps the relay where it wants it (since 2026-10-31).**
  `switch.den_boiler_relay` ("Den - Boiler relay", a SONOFF MINI-ZBD dry-contact relay on the boiler's control
  input; owner: nothing else can fire the boiler) is `NamedEntities.BoilerRelay`. `_boilerOn` is what the app wants
  the boiler doing; `EnsureBoilerRelayAsync` puts the relay that way on **every evaluation pass**, whether or not the
  decision changed (owner: "at every check we need to ensure the state of the relay is what we expect"), so a relay
  switched from the HA UI or the 3D view, a command that never arrived, or a relay back from a power cut the other way
  is put right at the next pass ("The boiler relay reads off, but the boiler should be on" in the add-on log, Warning).
  A change of the relay is itself a trigger for a pass. Relay commands can be repeated without harm, so they go out once
  each through `TurnOnConfirmedAsync`/`TurnOffConfirmedAsync` (no retry layer: the next pass is the retry), and one is
  not re-sent within `RelayReportGrace` (30 s) while HA has not yet reported it. An unavailable relay is warned about
  once per outage. On entering relay mode, at startup included, the app carries on from what the relay is doing (no
  saved state; "Boiler on since" comes from HA's `last_changed`, which HA rewrites on its own restart); on leaving it
  for the boiler thermostat, it switches the relay off once and then leaves it alone. The 3D view refuses to switch the
  relay (`OwnedEntities` in `HouseDevicesService`). **History:** until 2026-10-31 a Tuya fingerbot pressed the boiler's
  button (`switch.tz3210_j4pdtz9v_ts0001`), a toggle with no feedback, so `_boilerOn` was a belief kept by counting
  presses, saved in `boiler-state.json`, and checked against the radiators by `BoilerVerificationService` (with
  corrective presses, held-open valves, a press-in-doubt guard, a 10-minute minimum between presses and a shower guard).
  All of that was removed with the relay; HOME-ASSISTANT.md gotchas 23, 24, 27, 29, 30 and 31 record why it existed.
  The boiler state goes to the UI as `boiler` on every room-state upload (`RoomStatesResponse.Boiler`; its field
  `believedOn` keeps its old name and now means the relay's wanted state), shown as "Boiler on since …" at the top of
  the heating page, which opens the **boiler history** chart (the Functions app records each change in the
  `boilerhistory` table; the week before 2026-10-21 was backfilled, marked inferred, by
  `tools/ha/boiler-history-backfill.cjs`). Tests: `HeatingBoilerControlTests`. Live since 16:01 GMT on 2026-10-31
  (NetDaemon `20261031155756`, commit `85b1e9b`), with the frontend's "Relay" option.
- **Who runs the boiler is a setting.** `heating.boilerControlPath` in the **device-settings** blob, a number:
  0 = `BoilerThermostat` (the default: run by hand with the portable boiler thermostat, normally in the kitchen;
  "external" or "kitchen scheduler" in older notes), 1 = `Relay` (the value the fingerbot had, so a saved 1 carried
  over). Set from the web UI under **Settings → Boiler control** on the heating page and delivered by the existing
  `device-settings-changed` SignalR event. On the boiler thermostat `HeatingControlService` does not touch the relay or
  hold any boiler state; rooms are still controlled normally, and valves follow their rooms since the thermostat may be
  running the boiler.
- **In relay mode the boiler follows the rooms with radiator valves (since 2026-10-18, reworked
  2026-10-19).** Only valves whose device rules allow them count; heater-plug rooms (kitchen, desks) have no
  valve and never involve the boiler. Temperatures are the room thermometer's, not the TRV's own sensor.
  - **The upstairs bathroom counts too (since 2026-10-20)**, through its towel rail: a radiator with no valve,
    so always open. It calls for heat, adds to the deficit and starts the boiler on a boost exactly like a valve
    room, with a radiator's default 30-minute pre-heat. It has no rules and nothing to wait for the boiler. Because it
    cannot be shut it is also hot whenever the boiler runs for another room, and reports `heatingActive` whenever the
    boiler is on.
  - **Calling for heat.** A valve room starts calling once it is `HysteresisOffset` (0.2 °C) below its
    target, the point at which its valve would open, and stops once it is 0.2 °C **above** it, the point at which
    its valve shuts (`_roomsCallingForHeat`; owner, 2026-11-14; live since 14:57 GMT that day, NetDaemon `20261114145647`, commit
    `f02a6ca`; it used to stop at the
    target). A room between its target and that point still calls, to finish a run that is on, but cannot start one
    (`current < valveTarget`). Why: Bedroom 3, "in use" overnight through Ellie's phone, ran the boiler 5-7 times a
    night in 17-minute runs, each switching on at 17.7 and off at 18.1 (HOME-ASSISTANT.md gotcha 37). Expect roughly a
    fifth fewer such starts and a room about 0.1 °C warmer on average.
  - **On** needs at least one room calling, and one of: a total deficit ≥ 3 °C (`BoilerDeficitThresholdCelsius`,
    inclusive); a calling room with a running boost; or a calling room that is **in use**, meaning its active
    track has the "room in use" condition, which is only selected while its presence says someone is there
    (owner, 2026-10-19). The in-use rule came from the den: its TV was on and its 21 °C in-use track active, but
    1 °C short on its own it never started the boiler. A room short of an ordinary track still waits for the 3 °C. The deficit is the sum of target − current over rooms
    below target; a room that is too hot adds nothing and does not offset a cold one. Boosts include owner
    zone and group boosts and guest QR overrides. A boost sets the target for every device in its zone, and
    heater plugs follow it whenever their rules allow (`ABoostRunsAHeaterPlug_OnlyIfItsRulesAllow`).
  - **A room about to stop needing heat cannot start the boiler** (owner, 2026-11-03; `WhyHeatStopsSoonAsync`). If the
    track active 5 minutes from now (`BoilerStartLookAhead`) is at or below the room's temperature now, the room neither
    starts the boiler nor adds to the total. It came from Bedroom 3 running the boiler for 61 seconds: 0.3 °C short of
    19 °C at 22:58:59 on 2026-11-02, with 18 °C from 23:00 and the room at 18.7 °C. **A boost replaces the schedule**, so
    a schedule drop during a boost does not count, but a boost ending within the 5 minutes is judged by the schedule after
    it. A valve pre-heating for a warmer track is exempt, and a boiler already on carries on until the room really
    stops calling. It is logged once ("is not counted towards starting the boiler"). Live since 06:39 GMT on 2026-11-03 (NetDaemon
    `20261103063855`, commit `f184bad`).
  - **Off** once no room is calling. Until 2026-10-19 it was "total deficit is 0", so Bedroom 3 at 17.9 °C
    against 18 °C, too little to open its valve, held the boiler on with every valve shut. That was found live
    after a boost was cancelled. There is no minimum run or off time: the relay can switch as often as the rooms ask
    (a minimum off time would not have helped the overnight cycles: their gaps are already 50-67 minutes).
  - **Valves move only when there will be hot water behind them.** While the boiler is off, valves
    are neither opened nor shut (`_valvesWaitForBoiler`): their position makes no difference, and each move
    costs TRV battery. They are brought into line in the pass that turns the boiler on. While waiting, a valve room
    reports `heatingActive: false` even if its valve was left open.
  - **Order inside `EvaluateAllSchedules`:**
    1. `UpdateBoilerControlPathAsync`: the mode, and on entering relay mode, the relay's state.
    2. `ResolveTargetAsync` for every room: what each room wants, before anything moves.
    3. `DecideBoiler`, then `EnsureBoilerRelayAsync`: the boiler decided and the relay put that way.
    4. The rooms' devices, each decided on its own in `EvaluateSchedule` (see "Each device decides for itself" below).
    5. `ObserveValveHealth`, with whether the boiler is on.
  - **Monthly valve exercise** (owner, 2026-10-19, after finding a TRV seized from months without moving):
    08:00 on the 1st (`ValveExerciseCron`), or on demand with `tools/ha/valve-exercise.cjs` (an HA event). If the
    boiler is on, the heating is evidently working and that month is skipped. Otherwise the relay is
    switched on and every TRV flipped (open to shut, shut to open); after 2½ minutes each is put back to its exact
    setpoint, and at 5 minutes the boiler goes off unless the rooms would have turned it on themselves
    (`_boilerOnForExercise` in `DecideBoiler`). Normal evaluations are skipped while it runs. In
    boiler-thermostat mode only the valves are exercised. [HeatingControlService.ValveExercise.cs](Backend/App/Services/Climate/HeatingControlService.ValveExercise.cs)
  - **A valve is opened by setting it 5 °C above its own reading and shut by setting it 5 °C below
    (`ValveCommandOffset`), and it counts as open only at 1.5 °C or more above (`ValveOpenMargin`), as shut below its
    reading, and in between is sent whichever it should be** (2026-11-15; live since 07:21 GMT that day, NetDaemon
    `20261115072031`, commit `4fe1c7a`). Until then "open" meant setpoint ≥ reading,
    so a valve shut in a warm room read as open once the room had cooled 5 °C, and was never sent open: den radiator 1
    sat idle for 5 hours with the den calling (HOME-ASSISTANT.md gotcha 39). A TRV less than 1 °C under its setpoint
    often does not heat. The valve health monitor still treats "not shut" as open (`IsValveOpenAfterPass`), as it was
    tuned on. Tests: `AValve*` in `HeatingBoilerControlTests`.
  - **One command per device per pass.** HA reports a device's new state only a moment after the command, so
    anything that reads a device again in the same pass sees the old state and sends the command again (seen
    2026-10-19 on the kitchen plug, when a separate rules pass followed the room's switch). Each device is now
    decided once per pass; `SwitchingAZoneOn_SendsEachDeviceOneCommand` pins it with a switch that reports late.
- **A boost can be "ready by" a time (owner request, live since 16:54 GMT on 2026-11-09: NetDaemon `20261109165132`,
  Functions `2026.11.09.16.48-4da9b4c`; not yet tried with a real boost).** `boost.readyBy` (ISO instant, optional; `Boost.ReadyBy` in the app) means the zone should be at the
  boost's temperature by then, and the hold lasts from then until `endTime` (so `endTime = readyBy + duration`).
  Without it a boost starts now, exactly as before. Until `readyBy` the boost is *pending*: `IsBoostRunning` is false,
  `ResolveTargetAsync` returns the schedule's target as usual and attaches the `PendingBoost`, and `TargetFor` lets
  each device (`BoostPreHeatTarget`) switch to the boost's temperature once `readyBy` minus its lead has passed. **The
  lead is the time the room needs to rise from where it is now at that device's measured warm-up rate** (a valve
  with none borrows the zone's slowest, as for Auto pre-heat), whatever the device's schedule pre-heat setting says,
  capped at 6 hours; with no rate at all it uses the device's configured pre-heat (30 minutes for a radiator, none
  for a heater plug). Once a device has started it carries on until the boost holds (`_boostPreHeatStarted`, keyed by
  the boost's start and ready-by), because the estimate shrinks as the room warms. A boost that is not warmer than
  the schedule's target never starts early (no pre-cooling), and rules still gate each device. A radiator pre-heating
  for a pending boost starts the boiler like a running boost, whatever the 3 °C total (`DeviceTarget.IsBoostPreHeat`
  in `DecideBoiler`). The estimate is the room thermometer's rate over the whole run, radiator warm-up included, so
  a big rise on a cold room can arrive a little late: nothing corrects it once the pre-heat has begun. Tests:
  `AReadyByBoost_*` in `HeatingBoilerControlTests`, `ABoostsReadyByTime_*` in `ScheduleMapperTests`. Guest QR
  overrides do not offer it. **Deploy the Functions app first**: it links `BoostDto` from `Backend/App/Shared`, and an
  older build deserialises the schedules without `readyBy` and drops it on the next save.
- **Every heating device can carry rules, and a device runs only while its zone wants heat AND its
  rules pass (since 2026-10-19).** Rules are per device — heater plug or radiator valve — keyed by entity ID
  in the **device-settings** blob, `heating.deviceRules`: time windows (days + `HH:mm` start/end; end ≤
  start runs past midnight and belongs to the start day; none = any time) AND a presence rule (sources
  combined Any/All; none = no presence needed). A source is a presence zone's canonical name or `house` =
  any of the zones that mean someone is home in use (games desk, dining desk, den, living room; not the
  dining room's "desk switched on"; never motion sensors, the cat sets them off), or, since 2026-11-01, a single
  detector's id, which is how a **phone** is chosen (`ste-phone-home` etc.; owner: phones never count towards
  `house`, but a device may wait for one). The UI lists the phones under their own heading (`isPhone` on each
  detector), and zones whose labels clash ("Whole room" in the den and the dining room) carry their group's name.
  A device that wants heat while its rules hold it off publishes `heldOffByRules`, and a running boost on its zone
  says so ("… is held off by its rules"): found when the kitchen heater sat off through a boost at 07:06 that day,
  because Ste's desk had been switched off 47 s earlier and nothing else showed anyone home. Each device also has a
  **pre-heat** (`PreHeatMinutes`, 0–60; owner, 2026-10-19): how long before a warmer track starts it begins
  heating for it. Unset means **Auto** for a radiator valve (owner, 2026-10-20) and none for a heater plug; a valve can
  still be given a fixed value. Since 2026-10-21 `PreHeatAuto` (bool?) says Auto or fixed outright, so a **heater plug
  can be Auto** too (owner); null keeps the default for the kind. An Auto heater with nothing measured has no pre-heat.
  Whatever the pre-heat, a device still only runs while its rules pass (`DeviceTarget` brings the target forward,
  `IsDeviceAllowed` still gates it; `AnAutoHeaterPlug_StillWaitsForItsRules`). It replaced the per-track `RampUpMinutes`, which is still stored but no longer read,
  because a radiator warms a room far more slowly than a fan heater.
  **Auto works the time out from how fast that valve has actually warmed its room.** [WarmUpRates](Backend/App/Services/Climate/WarmUpRates.cs)
  times each run of a valve being open with the boiler on, from the moment it began until the room's
  thermometer first reached the valve's target. A run counts only if that took 30 minutes or more and did reach the
  target (a run cut short by the boiler going off, or by the target moving, is dropped), and gives one sample; the
  rate is the mean °C/h of the last 5 per valve, kept in `warm-up-rates.json` in the local cache folder. Relay
  mode only, since in boiler-thermostat mode nothing says when the boiler runs. **Heater plugs are measured too**
  (since 2026-10-21): a run is the plug meant to be on, no boiler needed, and counts from **5 minutes**
  (`HeaterMinimumMinutes`, owner) rather than a radiator's 30. They publish the same fields, and their seed estimates
  (Ste's and Ruth's desk heaters; the kitchen and Bedroom 1 heaters had no usable runs) come from
  `warmup-history.cjs --only heaters --seed`, which merges into the file. Auto then starts the valve when
  (target − room now) ÷ rate, rounded up and at most 120 minutes, reaches back to the track; once started it carries
  on until the track begins (`_autoPreHeatTrackIds`), or a rate a little pessimistic would shut it again part-way as
  the room warmed. **A valve with no samples of its own goes by the slowest measured valve in its zone** (owner, 2026-10-23;
`WarmUpRateSourceFor`), published as `heatingRateFromEntityId` with that valve's rate, samples and minutes, and the
UI names it. Only with no measured valve in the zone does it use 30 minutes. Heater plugs never borrow or lend. Before
this a second valve could stay unmeasured for ever: den radiator 2 had 0 samples on 2026-10-23 (read from room states)
because on the 30-minute fallback it opened after radiator 1 had nearly warmed the room, which then reached the target
before the 30-minute minimum, so the run was dropped every time (05:30 → 05:45 that morning). Opening alongside the
other, its runs are long enough to give it samples of its own; nothing is copied into its own history. Since 2026-10-20 each valve starts with estimates from the recorder's history, shipped in the app as `Backend/App/warm-up-seed.json` (made by `tools/ha/warmup-history.cjs --seed`, rough: see that script's header) and merged with its own measurements by start time, so the valve's own warm-ups push them out as they come in. Regenerating the file and redeploying the app is how to refresh them. The rate is the room thermometer's, so it includes the radiator
  warming up, which is why a small deficit comes out a little under. Passes have to see the reading that reached the
  target: when that room was the last calling, the boiler is turned off in the same pass, so the observation counts the
  boiler as on if it was at the start of the pass (`_boilerWasOnAtStartOfPass`). Each valve and heater plug publishes `preHeatAuto`,
  `heatingRateCelsiusPerHour`, `heatingRateSamples` and `warmUpMinutes` (time to the next warmer track, from the
  room's temperature now) on its room-state device, and the UI shows the longest per zone. Evaluated by [DeviceRulesEvaluator](Backend/App/Services/Climate/DeviceRulesEvaluator.cs),
  once-per-pass presence snapshot in `HeatingControlService.PrepareDeviceRulesAsync`.
  **Each device decides for itself** in `EvaluateSchedule`: its own target (the room's, brought forward by its
  own pre-heat, so in one room a radiator can be pre-heating while the heater waits), its own 0.2 °C hysteresis
  (`_devicesWantingHeat`, not read from the device, since rules can hold a device off while it wants heat), then
  its rules. A device whose rules stop passing is **switched off** even if it still wants heat (owner's choice),
  and back on when they pass again. The room reports the highest target any of its devices is aiming at, and
  the boiler judges a room by its valves' targets, so a radiator's pre-heat calls for the boiler early. A boost does not
  bypass rules. Valves held off by their rules add no boiler demand. `deviceRules: null` (never saved) means
  the built-in [DefaultDeviceRules](Backend/App/Services/Climate/DefaultDeviceRules.cs): kitchen
  05:30–22:00 + House; Bedroom 1 08:00–08:30 and 21:00–21:15 + House; Ste's desk heater needs the games
  desk; Ruth's needs the dining desk; valves none. Once anything is saved the blob is authoritative and a
  missing entry means no rules — so the UI's first save writes every device's defaults plus the edit.
  Unreadable settings fall back to the defaults. Edited from each zone's **Devices** list → **Rules**
  ([DeviceRulesModal](Frontend/src/components/DeviceRulesModal.vue)). This replaced the hard-coded
  `HeaterConditions`/`CustomSwitchWithConditions` gate (which only blocked turning on) and the desk-only
  `HousePresenceSensor`. **Deploy the Functions app first**: its `DeviceSettingsDto` copy must know
  `deviceRules` or a save drops it. Tests: `DeviceRulesEvaluatorTests`, `DeviceRulesHeatingTests`; the
  schedule-selection tests in `HeatingControlServiceTests` run with empty saved rules on purpose.
- **The app watches every radiator valve for two faults, and the UI flags them (owner, 2026-10-23).** After den
  radiator 2 was found letting hot water through while shut (its head had learnt its travel wrongly; HOME-ASSISTANT.md
  → Radiator TRVs), [ValveHealthMonitor](Backend/App/Services/Climate/ValveHealth.cs) is fed every valve once per pass
  (`ObserveValveHealth`, after the valves move) and records **leaks when shut** (a valve shut 45 minutes or more whose
  own reading climbs 2 °C while hot water is likely) and **stays cold while open** (a valve with its setpoint 1 °C or
  more above its reading, cold at the start, open a whole hour while another radiator proves hot water in both halves
  of it, rising under 1 °C). Proof of hot water is another open valve's radiator still climbing; the boiler being on only
  counts towards a leak, never towards calling a valve stuck or clearing a fault (designed when the boiler state was a
  fingerbot belief that had been wrong both ways; with the relay it could be trusted more, but has not been changed).
  A later run that shows the valve behaving clears the flag. Findings are kept in `valve-health.json` in the local
  cache folder and published as `valveHealth` on each valve's room-state device; the room card shows a "Valve" badge.
  Owner's choice: automatic only, read-only (nothing is moved to test a valve). The thresholds were tuned by replaying
  ten days of recorder history (2026-10-13 to 23) through the C# monitor: only den radiator 2 was flagged, for its
  leaks on the 20th and 23rd and for staying cold on the 19th. Pinned by `ValveHealthMonitorTests` (including that
  afternoon replayed) and `ARadiatorValve_PublishesWhatTheValveHealthMonitorHasSeen`. The valve exercise resets it.
  Deploy the Functions app first: it rebuilds room states from `RoomStateDto` and would drop `valveHealth`. Live since
  17:50 BST on 2026-10-23 (NetDaemon `20261023165001`, Functions `2026.10.23.16.45-6fd64c5`), starting with no
  findings: every valve then published an empty `valveHealth`.
- **Boost expiry compares instants, never clock faces (fixed 2026-10-17).** A boost's end is a
  `DateTimeOffset` (the UI sends UTC) while the evaluation's `now` is the *local* wall clock, so comparing
  `EndTime.DateTime` to `now` was wrong by the UTC offset: in British Summer Time every boost ended an hour
  early and any boost shorter than an hour never ran at all. It now compares against
  `_timeProvider.GetUtcNow()`. [BoostExpiryTests](Backend/Tests/BoostExpiryTests.cs) uses a London clock for
  this; the shared `FakeTimeProvider` is hard-wired to GMT and can never show a summer-time bug, so do not
  use it for anything that depends on local time.

## Battery: Axle VPP events (built 2026-12-01, not yet deployed or live)

The owner joined Axle Energy's virtual power plant. Axle pays about £1 per kWh *net* exported during a "grid event"
(usually an hour, announced the day before), on top of the export tariff. **Our battery code runs the export itself**
(owner: Axle's Self Dispatch mode, not SolaXCloud), so nothing else may command the inverter. The owner confirmed on
2026-12-02 that Axle offers Self Dispatch for this SolaX inverter and that it is allowed on Intelligent Octopus Go.
Background and sources are in [AXLE-VPP-RESEARCH.md](AXLE-VPP-RESEARCH.md).

- **The token** (owner, 2026-12-01: some owners can't reach their Home Assistant) is entered on the website, battery
  setup → "Axle VPP". The page encrypts it in the browser to the app's RSA-4096 public key (RSA-OAEP SHA-256), so the
  Functions app and anyone with the house ID only ever see ciphertext; the app is told over SignalR (`axle-token-set`),
  fetches and decrypts it, and keeps it with its private key in `axle.json` in the local cache folder
  ([AxleTokenStore](Backend/App/Services/Energy/Vpp/AxleTokenStore.cs)), in memory while running. It wins over
  `Axle.Token` in `appsettings.secrets.*`, which still works. Losing the cache folder means a new key, and the token
  must be entered again. The app reports `axle-status` (public key, token source, last poll) after every poll, which
  the page shows. **No token, or a refused one, must leave the battery exactly as before:** nothing is read, known
  events are kept, the error is reported (`VppTests` pin both).
- **Reading events:** [VppEventService](Backend/App/Services/Energy/Vpp/VppEventService.cs) polls
  `GET https://api.axle.energy/vpp/home-assistant/event` every 10 minutes with that token. Axle shows only the current
  or next event, so every event seen is kept in `vpp-events.json` in the local cache folder and in the Functions
  `vppevents` table, and read back from there at startup. An announced event that has not started and is no longer the
  one Axle shows is marked `cancelled`. With no token it reads nothing and the battery behaves exactly as before.
- **Planning:** [VppEventPlanner](Backend/App/Services/Energy/Vpp/VppEventPlanner.cs) (pure, `VppTests`). An event can
  only use (export limit 3.68 kW + house load) × duration, about 24% of the battery for an hour, so the aim is to hold
  that above the 20% floor at the start, not to fill the battery. It works backwards from the start: house drain adds
  to what must be held, charging in a "cheap" slot (import price below export price, i.e. IOG's overnight window) takes
  it off. Before that window nothing changes; after it, export zones may not go below the reserve; if short it stops
  the battery, and charges at the peak rate only just in time, and only the shortfall. During an export event it
  force-discharges to the floor whatever the zones and the car say (a charging car eats the export; it is logged). **That is not a rare case**: on 2026-12-03 an Octopus dispatch (12:30-16:00, 7.4 kW) covered the whole 15:00-16:00 event, so the car and house took nearly all of the inverter's 8 kW and about 50p reached the grid instead of about £4.10 (HOME-ASSISTANT.md gotcha 53). The Auto plan holds in a car slot, so it shows no export in the event, and says why; the controller still discharges. The fix is not charging the car during the event, which the app now does itself ("The car's charging is paused for a VPP export event", below; not deployed).
  `BatteryControlService` lays the plan over the zone decision (`ApplyVppPlan`) and re-evaluates at each event's exact
  start and end. Import events are drawn but not acted on: no Axle user has reported one as of 2026-12-01.
  Two thresholds, deliberately: export zones may not go below the **reserve** (event + house draw until then), but the
  battery is only **stopped** below the **hold** level (the event alone), since a stopped battery feeds the house
  nothing and stopping at the reserve would import at peak to protect energy the event can't use.
- **VPP preparation imports as late as it safely can** (owner, 2026-12-03: "where we need to prepare for exporting as much as we can, really
  we should import as late as we can, because we don't know what the usage and solar will actually be"; built, tested with fakes, **not
  deployed, never run on a real inverter**). Before, `VppEventPlanner` already charged at the peak rate only "just in time", but with no
  margin, solar ignored, a fixed 1 kW house draw and 5 kW all the way to full. Now, in both the planner and the Auto plan:
  - **Energy margin**: the event is prepared for its energy plus the larger of 0.5 kWh and 5% of it (`EnergyMarginKwh`, `EnergyMarginFraction`;
    `RequiredAtStartPercent` includes it, so the reserve, hold and chart lines do too). A missing kWh costs ~£1.12 (the VPP £1 plus the 12p it
    would have exported for), an extra one bought ~24p net (35.6p less the 12p it exports for afterwards), so it errs on having it. In the Auto
    plan `AutoPlanner.WithVppMargin` spreads it over each export run as `AutoSlot.ReserveKwh`, planned as extra use and never shown as use;
    `Execute`, the replay, has none. An owner override's slots are left alone.
  - **Time margin**: a peak-rate charge is planned to take 1.25× as long as the charge rate says and to finish 15 minutes before the start
    (`TimeMarginFactor`, `TimeMarginLead`), for a pass up to a minute late, the inverter's mode switch, and whole-number percentages. Cheap-rate
    charging, which goes ahead early on purpose, has no such margin.
  - **Taper**: above 93% of capacity charging is assumed to run at 2.5 kW (`TaperAbovePercent`, `TaperChargeKw`). **An assumption from the
    2026-12-03 measurements** (grid-charging in Feed-in Priority: 6.4 kW averaged at 90%, 4.8 kW at 94%, 3.2 kW at 97%, ~0 at 99%; HOME-ASSISTANT.md
    gotcha 51), deliberately on the slow side, not the BMS's curve. A charge target is cut to full before the taper is applied.
  - **House draw from the forecast, not a fixed 1 kW** where the planner's projection covers the stretch (`BatteryControlService.ForecastForVpp`
    → `VppBatteryFacts.Forecast`; the projection must be under an hour old, else the fixed `VppHouseLoadKw` stands): use (without usage boosts,
    which are counted apart, × the planner's use margin) less solar. A solar surplus refills the battery in the run-up (the reserve falls), but counts
    for nothing inside the event, where the battery gains nothing. Car-charging slots count as 0/0 (the controller holds the battery then).
  - **A just-in-time charge carries on** to the event's level once started (`VppPlan.JustInTime`, `continuingJustInTimeCharge`, the controller's
    `_vppJustInTimeCharging`): the line it started on is lower than where charging at full rate takes the battery, so stopping at it would switch
    the inverter every few minutes. The controller clears the flag whenever the plan is not a charge.
  - Effect on the old numbers: the 4.9 kWh sized at "44%" is now ~5.4 kWh and ~47% for the owner's 20.4 kWh battery; a pre-event charge that
    started 2 slots before an event now starts about 15 minutes earlier; `LogEventSizeOnce` logs the new figures. **Not changed:** the Auto plan's
    own timing (a flat price ties, and the DP picks charge only when strictly cheaper, which favours later:
    `AtAFlatPrice_AVppEventsChargeIsBoughtInTheLastSlotsThatCanDoIt` now pins it, charging only in the last five slots before an event), the cheap-window charge, the 20% floor, and
    anything about the inverter's settings (owner: no writes to HA). **Unproven:** the taper rate, how right the forecast draw is on a real day,
    and that the controller's reactive start (it watches the live charge against the line each pass) lands at the right minute on a real inverter.
- **Buying power to sell it at a good price, and a VPP event as one very high export price** (owner, 2026-12-03: "where there's decent profit
  to be made we can import so we can export as much as possible in the good export. For example, if it costs 30p to import but we can sell for
  50p, then that's definitely worth topping up"; and "VPP preparation isn't anything special, it's just a period of extremely high export bonus
  (it's in addition to what Octopus provide!!!), so the preparations should be the same". Built and tested with fakes, **not deployed, never run
  on a real inverter**.) One mechanism in the Auto planner, not two:
  - **The rule** (`AutoPlanner.ArbitrageAllowed`): a slot is a good export when its export price (plus the 100p VPP bonus inside an event)
    less the cheapest import at or before it divided by the round trip (0.95 × 0.95) is at least **`MinArbitrageProfitPence` = 8p**
    (`AutoBattery.MinArbitrageProfitPence`, a constant, not a setting). 8p sits between the owner's two examples: above the 3.6p of the 7.6p
    night against 12p export they called pointless on 2026-12-01 ("a few pence") and about what wear is likely to cost (3.5–9p, switched off for now),
    well under the 16.8p of 30p in, 50p out. In a good export slot battery energy exported is credited in full, so the DP tops up for it; elsewhere the
    2026-12-01 no-arbitrage rule is unchanged (energy exported while importing is cheaper than exporting is credited at no more than its rebuy cost).
    The 2026-12-01 rule therefore stands for small margins and the new one allows decent ones. A VPP slot is always allowed.
  - **Late, and only what the window can take.** The DP buys in the cheapest slots before the good export and, between slots of one price, the latest
    (a tie goes to waiting: an action wins only if strictly cheaper). The size is the export limit read live (`AutoBattery.ExportLimitKw`, from the
    inverter's own number, so Kevin's differs from the owner's) × the window plus the house, since leftover charge is only worth what using it saves.
    Charge comes in whole half-hour slots at full rate, so the window gets most of what it can take, not every watt. `ProfitExportTests` pins:
    30p in, 50p out charges; 38p out (4.8p after losses) does not; the owner's night against 12p still does not; the charge lands in the last slots
    before the window; it is no more than the window takes; Kevin's higher export limit buys more; a VPP event and a plain 112p export price plan alike.
  - **A VPP slot in a free (Auto) stretch is no longer forced to Export**: `Allowed` gives it every action and the price (tariff export + 100p bonus,
    net of import, in the real cost) decides; at 112p the DP exports at the limit through the event, and `WithVppMargin`'s margin is
    still laid over it. Where a battery rule fixes the slot (a manual zone, `SelfUseOnly`, a charge or export target) the plan still shows Export, as
    the controller discharges whatever the rule says. **The controller is unchanged**: `ApplyVppPlan`'s Discharge during an event is still applied
    (it is the safety net if the plan is missing or stale, and it never overrides a battery boost), and an Auto-plan Charge or Export at a good price
    already reaches the inverter as any Auto decision does.
  - **An event still shows as an event everywhere** (owner, 2026-12-03: "VPP events still should show special on the charts"). Only the
    planning treats it as a price: the slot keeps `IsVppExport` for identity, so the chart bands and next-event notice (from the events), the projection's
    `vpp` hour flag (`ProjectionPoints.Hourly`, from the slot), the cost table's VPP column and `vppExportKwh`/`vppEarningsPence` (from history), the planned-VPP
    markers, and the decision records (the controller's overlay, cause `vpp`) are all unchanged, and a plan reason in an event slot always names the event,
    even when the plan chose not to export (a battery at its floor). Nothing in the frontend changed. Pinned by `AnEventSlot_StaysMarkedAsAnEvent_WhateverThePlanDoesInIt`.
  - **The evening after an event is kept for, when it fits** (owner, 2026-12-03: "I would like to keep something back for the evening if we can,
    but exporting as much as possible during VPP is the priority. If the plan states we can manage until the next cheap import opportunity then
    this is fine"; built, tested with fakes, **not deployed**). `AutoPlanner.EveningStretches`: from an event's last slot to the first slot
    priced under 75% of what it cost when the event ended (`EveningCheapRatio`: a cheap window), with the sun above the house, or inside
    another event; the end of the plan if none. In those slots every kWh imported counts `EveningReserveFraction` = 15% dearer to the DP
    (`AutoBattery.EveningReserveFraction`, 0 turns it off; the real cost is untouched), so keeping charge for the house beats importing.
    Why 15%: buying at the peak to use at the peak loses about 11% of the price to the two efficiencies, so anything over that tips the
    plan to carry the evening and 15% leaves a net 4% (the owner's "roughly 2p a kWh"); it is nothing beside an event's 112p a kWh, so
    **the event always wins**: when the battery cannot hold both, or there is no time to charge for both, the event exports in full and the evening gets the rest.
    Sources come out in the order of cost, which is the owner's order: a cheap window first, then solar, and last a late peak-rate top-up (its
    gain is only that 4%, so the last kWh or two of an evening bought at the day rate is not chased, and whole-slot charging overshoots a little).
    **All imports in the stretch carry the 15%, charging included**, or the plan bought at the peak after the event to hold for the evening, the same import later
    with 11% lost. Reasons: the first slot after the event says "Keeping N kWh for the evening: the battery carries the house after the VPP event
    until HH:mm, when power is cheaper" or, short, "Keeping N of the evening's M kWh ...: X kWh short, the event comes first", and the pre-event charge
    says "for the VPP export event at 15:00 and the evening after it until HH:mm". Because every import in the stretch is dearer, the plan may import
    house power at the day rate *before* the event to keep the battery full for the evening (same price, same kWh, later import avoided): a reordering
    that costs nothing, not extra imports. No conflict with the profit rule: it changes only what an import in that stretch is worth, never an export's credit, and
    keeping charge for the house always beats exporting where import is dearer than export (Kevin's Flux evening, 41p against 30p). **Not done:** houses on
    manual zones (`VppEventPlanner`) do not keep an evening reserve; the Auto plan is the only place it lives.
  - **Two cuts to the plan's choices** (`PlanActions`; replays through `Execute` keep every action): feed-in first only on a nearly full battery (99%, as the
    controller's `FeedInGate` sends it only then: below that the plan's model of it is a grid charge that tied with "charge" and, chosen, would be refused by
    the gate and run as self-use, so the night's charge never happened), and "charge" is not offered on a full battery (it only bought the house's power under that name).
  - **Replay (Mar–Nov 2026, 275 days, run 2026-12-03; cost = imports − exports so negative is income; no VPP events in this history, so the VPP and evening rules cannot show):**
    at the previous commit (feed-in modelled as the inverter behaves, fix 1) Auto earned £641.62 (perfect forecasts £672.74), lost 294.2 kWh of solar, 261 cycles; with the
    profit rule and the floor on a step £641.71 (£672.73), the same solar, 261 cycles. **The honest feed-in model cost £43.59 over the 275 days against the £685.21 and 72.4 kWh lost
    recorded above, which came from a feed-in that never imported and never grid-charged: the loss is the benefit that model credited, which the inverter does not give** (unless its
    setting changes: HOME-ASSISTANT.md gotcha 51). The owner's rules were £607.75 before and after.
  - **Floor on a step.** The DP's charge steps are 0.1 kWh and the owner's floor (4.08) is not one, so a battery at the floor sat on the step above it
    (4.1) and self-use "drained" 0.02 kWh every slot, which the plan read as waste; it held instead and so bought for a later export at the first chance
    rather than the last. The DP now plans from a floor rounded up to a step (`stepped` in `Plan`); the walk forward uses the real floor.
    This moves other plans by a few hundredths of a kWh.
  - **Which real tariffs trigger it.** From their price structure, not production data: the owner's Intelligent Go (7.6p night, 35.6p day, 12p
    export) never does (the night trade is 3.6p, and by day import is dearer than export); Kevin's Flux (import never below export, even in the
    16:00–19:00 export peak) never does, because the 2026-12-01 rule only applied where import was below export, and buying at the night rate to
    export at the Flux peak was already allowed (`AGoodExportThatImportingIsNotCheaperThan_NeedsNoRule` shows the plan is identical with the rule
    on or off). It matters on a tariff whose export can beat its import: Agile with Agile Outgoing, or an export-bonus event.
  - **Not unified: houses that run manual zones** (`defaultBehaviour: selfUse`, or zones covering the event) still use `VppEventPlanner`, with the
    margin, time margin, taper and forecast draw added on 2026-12-03 (see the bullet above), a reserve/hold/charge overlay on the zone rules rather than a
    price. Unifying them would mean making the Auto planner decide inside zones whose rules it must obey, and replacing the reserve and hold lines on the
    chart and the decision records; proposed to the owner rather than done.
- **Two planner rules built and replayed over nine months** (2026-12-10; `AutoPlanner.LimitThinTopUps` and
  `AutoPlanner.MorningSelfUse`). Both were off until 2026-12-17. **Now `MorningSelfUse` is on everywhere, and the thin top-up limit
  applies wherever an "Aim no higher than" level is set** (the switch stays `false`, so without a level it is still the owner's open
  call); see "The evening and the day's peak" below. Not deployed.
  - **Why the plan buys at 25.6p to sell at 29.0p on Flux** (about 0.6p a kWh after losses): the 8p rule judges the *export*
    half hour against the cheapest import at or before it (29.0p against the 15.5p night clears it), never the price actually
    paid, and the 2026-12-01 rule applies only where import is under export.
  - **`LimitThinTopUps`** (`WithTopUpCaps`): above the cheapest rate, with no export paying 8p over *that* price, grid charging
    stops at what later, dearer half hours will need from the battery (not use at the same price). Tests: `ThinTopUpTests`.
  - **`MorningSelfUse`** (`WithMorningSelfUse`): from the end of the night rate until the best of the recent days' sun would
    cover the house (noon at the latest), a battery above its target covers the house instead of holding or buying. Not before
    a VPP event or on one price all day. Tests: `MorningSelfUseTests`.
  - **Replay** (`AutoReplay.CompareRules`; owner March to November 2026, the second house 10 March to 9 December; the next 6
    hours' forecasts refreshed unless said; change in income against both off; the owner's "off" row matches the earlier
    baseline):

    | Data and tariff | Both off | Top-up limit | Morning self-use | Both |
    |---|---|---|---|---|
    | Owner, Intelligent Go (274 days) | £646.56 | £0.00 | -£0.01 | -£0.01 |
    | Second house, Flux (272 days) | £708.41 | -£1.57 | +£0.79 | -£0.84 |
    | The same, day-ahead forecasts only | £707.78 | -£2.35 | +£0.39 | -£2.04 |
    | Owner's data on Flux prices (274 days) | £823.61 | -£0.03 | +£0.32 | -£0.02 |

  - **Neither changes the solar lost** (277.6, 0, 0 and 189.4 kWh). Cycles: the limit takes 235 to 222 on the second house
    (236 to 220 day-ahead; 189 to 187 on the owner's data on Flux, 260 unchanged on Go), morning self-use adds at most 1.
    On the second house's 1-9 December alone every change is within 12p.
  - **Why they were off:** the limit gives up the thin profit it was asked to stop (about 216 kWh less imported for £1.57 less income).
    Morning self-use gains under £1 and saves no solar. **The owner's call on the limit:** it saves 13 to 16 cycles (about
    195-240 kWh of discharge), roughly £7 to £22 at the 3.5-9p wear estimate the planner does not currently count.
  - **A tried idea not to build:** letting a holding battery take surplus sun (it would need the controller to watch live
    readings) lost £11.53 on the owner's Go data and £7.43 on Flux prices, from solar clipped later in the day; it gained
    under 50p on the second house.
  - **Not covered:** January and February (nothing recorded, and the hardest case for the morning rule), most of December,
    the car, VPP events and Octoplus sessions. The second house is replayed with York-area sunlight (as if its home location were right),
    an assumed 7.6 kW export limit (its history shows 6.2 kWh exported in an hour), and one set of Flux rates for all months.
- **The evening and the day's peak** (owner, 2026-12-17, about the second house on Flux: "The export is supposed to target 20% as a minimum, so any
  additional usage won't take him below that", and of the 97% level, "the maximum the plan targets, so what's the highest level the battery
  will get to AT ALL that day, including solar". Built, tested with fakes, replayed; **not deployed, never run on a real inverter**.)
  - **What had happened:** the plan sold down to the 20% target by 19:00 at 29.0p, the house then took the battery through the band, and it
    imported at 25.6p until 02:00. By day it held its charge all morning, so the sun took it to 100% by noon.
  - **The evening: exports keep the house's use back** (`AutoPlanner.WithHouseReserve`, `AutoSlot.KeepForHouseKwh`). A battery export in a
    free slot leaves, above the target, what the house is forecast to use until the next cheap rate (within a quarter of the next 24 hours'
    price range from the cheapest; later sun is credited, car slots left out). Use that can be bought back for 8p less than the export pays
    (`MinArbitrageProfitPence`) is not kept for, and nothing is kept unless some of it would be bought back for less than the export pays, so
    **Intelligent Go's 12p export and any one-price tariff keep nothing back**. VPP events, manual zones and the owner's actions are not held to it.
    It is a hard limit, not a price: Export is not offered when nothing is left to sell, since the controller force-discharges on the label.
    More use than forecast can still take the battery below the target. Sun in a half hour that pays more than power costs after it is not
    credited, since the plan sells that too.
  - **The day's peak, sun included** (`Plan`, `WithAimNoHigherCaps`, `AutoSlot.AimCapKwh`): the peak is judged with no safety margin on use (the
    plan's 10% hid about 1 kWh by the afternoon), except with a VPP event ahead; a battery over its cap is used, not held; later passes lower
    every cap alike (each night slot used to be tied to its own planned charge, so the charge stopped and started and ran past 05:00); and
    `MorningSelfUse` runs the house from the battery until the sun is up.
  - **The plan's line stays between the target and the level** (owner, the same day: the line, "which includes solar and estimated usage", "should not go
    above the 97%" and "should not go below 20%"; "but if we use more power than planned near the end of the day, we won't import specifically to
    avoid going below 20%", only below 15%).
    - *Over it:* the level is met by charging less from the grid, **never by selling sun** (owner, 2026-12-18: "The whole point is so solar doesn't make us
      export when we have the low export rate"). Sun beyond the level, more than forecast or more than the caps could make room for, is stored up to
      full. A first version (17 Dec, deployed to the second house) held the battery at the level and sold the rest of the sun at 10.6p; it was removed
      the next morning. Tests: `ThePlansLine_LeavesRoomForTheSun_...` and `CarriedOut_...` fail a day that charged from the grid past what the morning needed and
      still went over the level, or that sold sun at the low rate with room left. On a very sunny day a small charge that keeps the morning over the
      target is allowed, since the sun alone fills the battery past the level.
    - *Under it:* the Never below to target band is open only until the next cheap rate (`BandClosed`, `NextCheapSlot`); after that the plan has to
      charge enough there instead. On one price it stays open. A battery under the target at the cheap rate is charged back to it and held
      (`FillToTarget`), the aim's caps leave what the house uses before the sun is over it, and the last cheap half hour charges to exactly what is
      needed before the next cheap rate (`CapLastCheapSlots`), since a whole half hour or nothing came out as nothing before a very sunny day.
    - **Judge a plan by carrying it out, not by looking at one:** each plan looked right while the next gave way (at 04:30 it imported
      for the morning, at 05:00 it ran the battery to 15% instead), on 193 of 273 nights in the replay.
      `CarriedOut_ReplanningEveryHalfHour_...` does that. A day that needs more than the battery holds can still be planned under the target.
  - **Stopped at Never below** (`NeverBelowGuard.ShouldHoldAtLevel`, `SetBatteryState`): at the level, with self-use planned and the sun not covering
    the house, the battery is stopped until it is 2% above. The plan calls that self-use, but an inverter with a lower minimum of its own (his is
    10%) carries on to 14%, which sets off the Never below charge to 20% at the day rate. That is the likely cause of the charge seen on
    his chart at about 00:10 on 2026-12-17; read from the chart only, not from his logs.
  - **Cost** (`CompareRules`, the owner's March to November 2026 data, 274 days, with the second house's battery and Flux prices; before = `923830b`):

    | Run | | Income | Cycles | Imported | Imported 19:00-02:00 | Charged above cheapest |
    |---|---|---|---|---|---|---|
    | Flux, 97% | before | £904.91 | 245 | 2216 kWh | 635 kWh | 119.8 kWh |
    | | after | £842.46 | 225 | 1299 kWh | 134 kWh | 0.1 kWh |
    | Flux, 100% | before | £911.47 | 252 | 2303 kWh | 635 kWh | 101.5 kWh |
    | | after | £845.46 | 234 | 1516 kWh | 134 kWh | 115.4 kWh |
    | Intelligent Go, 100% | before | £647.90 | 260 | 5381 kWh | 3640 kWh | 0.0 kWh |
    | | after | £647.54 | 260 | 5383 kWh | 3718 kWh | 0.0 kWh |
    | Intelligent Go, 97% | before | £598.67 | 201 | 3994 kWh | 2314 kWh | 0.0 kWh |
    | | after | £571.71 | 183 | 3204 kWh | 900 kWh | 0.0 kWh |

    So the rules cost about 23p a day on Flux at 97% and 24p at 100%, nearly all of it the evening rule; the 97% level itself costs £3 over
    the nine months against 100% (replayed 2026-12-18, after the sun-selling was removed; that version made £826.52 at 97%). **A level under 100%
    is expensive on Intelligent Go** (£76 over the nine months). At 97%, 211 days still went over the level, 99 of them with no grid charge at all
    (the sun alone); the replay plans on forecasts and carries out what really happened, so more sun than forecast puts a day over, as intended.
    Measured on the sun-selling version: 111 of 273 nights still go under
    19%: at 05:00 seven of those were planned to (two November days that need more than a full battery, five by under 0.4 kWh, not
    explained), and of the other 104, 100 used more or had less sun than forecast. Not replayed: the second house's own data, January, February, December, the car, VPP events.
  - Tests: `HouseReserveTests`. Changed pins: `AimNoHigherTests` (a full battery is no longer held all night before a sunny day),
    `SoftTargetTests` (from 60% on Flux nothing is sold at the peak: the house needs it), `PartiallyPublishedRatesTests` (0.9 to 0.85).
    **Deploy: the NetDaemon app only** (no DTO changed).
- **The page draws a planned smart charge's price before the stored prices have it** (owner, 2026-12-03: "why no dip for the car charge
  the plan already prices at 7.6p?"; built, committed, **not deployed**). `AutoPlanService.BuildSlotsWithCar` prices a slot a
  planned dispatch overlaps at the cheapest import (`import = Math.Min(import, cheapest)`) **only once that dispatch is under way or starts
  within 30 minutes** (2026-12-04, "A planned dispatch is trusted only 30 minutes ahead" below), but the stored prices the page's import line
  comes from gain the dip only when the live rate sensor flips. **The page still draws every dispatch Octopus has planned, near or far**
  (chosen 2026-12-04: they are Octopus's announcement, and they vanish within seconds when it withdraws them, since the plan is re-made
  at once when the planned windows change): `DispatchPriceStretches` prices a far one at the cheapest import itself, not at the plan's day rate. [DispatchPriceStretches](Backend/App/Services/Energy/Auto/DispatchPriceStretches.cs)
  (pure, `DispatchPriceStretchTests`) lists, from the built slots, the stretches a dispatch overlaps **and whose price the dispatch actually
  lowered** (compared with `PriceAt` for the slot, so a dispatch inside the night window, a charge already running with no dispatch, and the owner's
  expected-car windows, which keep the slot's own price, are not stretches), touching ones at one price joined. `AutoProjection.DispatchPrices`
  carries them (built with the projection, so with or without an Auto zone, to today + 7, and re-made at once when Octopus's planned windows change; before 2026-12-04 up to ~15 minutes later),
  and `BatteryControlService` publishes them as `BatteryPlanDto.DispatchPrices` (`dispatchPrices` on `battery-plan`). **The record `AutoSlot` and
  `AutoPlanner` are untouched** (another session works there); the decision and the plan's own cost are unchanged: `CostPence` already comes from
  the dispatch-priced slot, so the hourly and daily cost predictions carry the dip with no change. The page: see [Frontend/README.md](Frontend/README.md)
  ("Planned smart charges on the price line"). **Deploy order: Functions first** (the linked `BatteryPlanDto` must know the field or it drops it on
  the next POST), then the app on the house, then the website; the website alone, or the app before Functions, shows nothing new and breaks
  nothing. **Unproven:** not seen with a real planned dispatch (the page was driven against a stub API; the C# against fakes through the real
  `BuildSlotsWithCar`); a dispatch Octopus extends or cancels now shows at once, see below.
- **The battery and the car charger switched each other on and off on 2026-12-04; five fixes (owner approved all, 2026-12-04; built, tested with
  fakes, committed on `claude/battery-car-fixes-895e15`, **not deployed**, never tried on the real charger).** Cause and timeline are in
  HOME-ASSISTANT.md gotchas 59 and 60. Octopus announced daytime dispatches, the Auto plan priced them at 7.6p and chose to force-export at
  12p to buy back cheap; the Hypervolt in Super Eco read that export as solar surplus and started the car; the controller saw the car and
  stopped the battery; the export vanished and the car stopped 4-10 s later, over and over (13:31-14:15). Meanwhile a running charge was priced
  as a dispatch, so the plan sometimes answered a Super Eco start with a grid charge at what was really 35.6p.
  1. **A running car charge is not a dispatch.** `BuildSlotsWithCar` still marks the first slot `CarCharging` when the car draws current (the
     battery is held), but lowers its price only where a dispatch covers the slot (and is imminent, see 4) or the live rate is already cheap.
     `AutoSlot.OctopusDispatch` says a dispatch covers it, and the plan's reason names Octopus only then ("Charging at Xp while the car charges"
     otherwise). **Real dispatches are unchanged** (12:00-12:30 that day: a genuine 7.6p charge).
  2. **No forced export into a car whose charger follows surplus.** [CarSurplusMode](Backend/App/Devices/CarChargers/CarSurplusMode.cs):
     plugged in and mode Eco or Super Eco (Boost and anything unreadable do not). Then `AutoSlot.CarAbsorbsExport` (every slot to the end of the local
     day `PlanDays`, set by `BuildSlotsWithCar` from `AutoPlanRequest.CarAbsorbsExport`) makes `AutoPlanner.Allowed` drop Export and Feed-in first
     in a free slot outside a VPP export event, and the controller **also** swaps an Auto Export decision for self-use with its own reason
     (`BatteryControlService.SetBatteryState`), as the guard if the plan is stale. Read **live every pass** (`ReadCarAbsorbsExport`); a change of the
     answer forces the plan and the projection to be remade. A manual export zone, a battery boost and a VPP event still export (the event's own pause
     is `CarChargerVppPause`). The entities are in device settings `carCharger.chargerPluggedSensorId` and `chargeModeSelectId` (both
     `DeviceSettingsDto` copies; `BatterySetupModal` keeps unknown fields), else `binary_sensor.hypervolt_car_plugged` and
     `select.hypervolt_charge_mode` **only if Home Assistant has them**; a house with neither behaves exactly as before. The reason in the plan and
     decision says why ("Self-use: the car is plugged in and its charger follows surplus, so an export would go into the car, not the grid").
  3. **Damped car detection.** `isCarCharging` was `ChargerCurrent > 1 A` raw, so a 4 s blip flipped the plan. [CarChargeDamper](Backend/App/Devices/CarChargers/CarChargeDamper.cs):
     the car counts as charging after **10 s** above 1 A and stops counting only after **30 s** at or below it (the first reading is taken as it is);
     a pass is scheduled for the moment the damped answer will change (`ScheduleCarDamperWake`). **Chosen numbers, not measured as a whole:** the Hypervolt's
     start took 8-43 s from switch-on to above 1 A and its Super Eco stops came 4-18 s after the export went, so 10 s ignores a blip and 30 s bridges
     a dip without holding the battery long after a real stop. The car now reads a few seconds later than before: a start in a free slot is acted on
     10 s late (`SetBatteryState_UpdatesAfterChange` waits 11 s).
  4. **A planned dispatch is trusted only 30 minutes ahead.** `AutoPlanService.DispatchCheapLead` = 30 minutes: a slot a dispatch overlaps is priced
     at the cheapest import only if the dispatch has started or starts within that (`d.Start <= now + lead`), otherwise it keeps its day rate but is
     still a car slot (the battery holds). Octopus re-plans at about :28 and :58 and most daytime windows are gone by the next (gotcha 60), so an
     export now at 12p to buy back at 7.6p from 14:30 is a bet. **The owner's evening export against the night window still happens** (the 23:30
     night is a published rate, not a dispatch: `TheEveningExportAgainstTheNightWindow_StillHappens_WithADispatchFarAway`); a dispatch at 15:30 no
     longer makes the plan export at 13:48 (`WithADispatchAt1530_ThePlanDoesNotExportBeforeItToBuyBack`), and the same dispatch from 13:50 does count.
     **Page: still shows every announced dispatch** (see the bullet above): the stretches are priced by `DispatchPriceStretches`, not the plan.
  5. **A change to Octopus's planned dispatches re-plans at once.** `HypervoltPro3.WatchPlannedDispatches` watches every Octopus intelligent dispatching sensor
     (`OctopusDispatches.IsDispatchingSensor`) and raises `PlannedDispatchesChanged` only when the planned windows differ from the last seen
     (`OctopusDispatches.Key`: order and formatting ignored, a moved window counts); the controller forces the Auto plan and the projection and runs a
     pass, as for a usage boost. Before, the plan and the page's `dispatchPrices` could be up to ~15 minutes behind: HA cleared the dispatches 0.5 s after
     the plan that priced them was published and the page kept showing them.
  **Tests:** `DispatchPricingTests` (11), `CarLoopControlTests` (21: a car at 7 A at the day rate with a dispatch later, a dispatch covering now, the
  Super Eco guard with the car current rising, Boost / unplugged / unreadable / no entities, a VPP event, the damper, the wake-up, the change
  re-plan); a mutation check (the old `if (car)` pricing put back) failed 6 of them. **Unproven:** how the real charger behaves with the guard (whether
  Super Eco then leaves the car alone while the battery self-uses, and whether Octopus starts a dispatch with the mode in Eco), and that the sensor's
  attributes change as the unit tests assume. **Deploy order: Functions first** (both `DeviceSettingsDto` fields, or a save drops them), then the
  NetDaemon app on the house, then the website (which changed only to stop re-saving the rules, below).
- **A car charger reading only counts while it is fresh, and while the meter shows it** (owner, 2026-12-06; built, tested with fakes, committed on
  `claude/car-reading-stale-fix-3b7c53`, **not deployed**, never tried on the real charger; HOME-ASSISTANT.md gotcha 62). The Hypervolt lost its cloud link at 13:13
  and Home Assistant kept every entity at its last value (27.7 A) until 16:57; the car really charged until 16:00, then the battery was held for the hour after
  (0.577 kWh imported at 35.6p, with the battery on 99%). [CarReadingGuard](Backend/App/Devices/CarChargers/CarReadingGuard.cs) (pure, `CarReadingGuardTests`) runs on every pass before
  the damper: **(1) stale** when the newest `LastUpdated` among `sensor.hypervolt_grid_power`, `house_power`, `ct_power`, `ev_power` and the current
  (`HypervoltPro3.LastReportedAt`; null, so trusted as before, for a house without those sensors) is over **5 minutes** old (recorder, 10 days: their gaps have a median under 2 s
  and 12 s at p99.9; the only gaps over 3 minutes were real outages, the shortest of the rest 12.6 min); **(2) contradicted** when a claim of 2 kW or more
  (current x 230 V) is met by a house load (`FeedInGate.HouseLoadW`) under a third of it for 2 minutes (794 minutes of real charging: load 1.01 times the claim at p1; the only
  low stretches outside the incident were 10-20 s at session edges). **A stale reading is not simply "not charging"**: the car charged for 2 h 47 min after the link died, so
  releasing the battery at the 5-minute mark would have fed it 6.6 kW; while stale the last claim stands only while the meter still shows a fitting load, and with no
  meter reading or a claim under 2 kW it does not. The meter is trusted only after this run of the app has seen it agree with a fresh claim for 30 s, so a house whose car
  is not behind the meter (Kevin's: unverified) is never judged by it, and then a stale reading releases the battery. A disbelieved reading goes to the damper as
  `Distrust()` (no 30 s wait) and the headroom for the battery's charge current ignores it. **Disbelief is sticky**: an ignored reading counts again only once the meter shows 90% of the claim
  for 30 s (or the claim falls under 2 kW from a reporting charger); a load that merely climbs back over a third of it, like the 16:20 oven on 2026-12-06 (2.5 kW against 6.4 kW), does not restore it. The decision reason ends "(the car charger has not reported since 13:13, so its reading is ignored)"
  or "(the car charger says N W but the meter shows M W ...)", and the log says once when the charger goes quiet and when it is back, and once per contradiction. `IsPluggedIn`, `ChargeMode` and
  `IsSwitchOn` and `IsLocked` read null while the charger is quiet, which `CarSurplusMode` and `VppCarPause` already take as unknown. A planned-dispatch car slot does not depend on the charger and still holds.
  **Limits:** a stale hold lasts through any sustained load over about 2.1 kW from the moment the car stops; an app restart (a deploy) during a stale but charging spell loses the meter latch and releases the battery into the car; a coincidental 30 s of matching load would latch the meter on a house whose car is not behind it. **Unproven:** whether Octopus billed 13:30-16:00 on 6 Dec at 7.6p; the thresholds are from one charger and ten days; what `LastUpdated` shows after a HA restart with the charger offline; `ReadCarKwhAsync` still integrates the frozen current (about 6 kWh of phantom car on 6 Dec).
  **Deploy order:** the NetDaemon app only (no DTO changed).
- **A quiet car charger no longer means "no car", and an export that never reaches the grid is stopped** (owner approved both, 2026-12-14; built, tested with
  fakes, committed on `claude/export-into-car-fix-0fe963`, **not deployed**, never tried on the real charger or inverter; HOME-ASSISTANT.md gotcha 68).
  On 2026-12-14 the plan force-exported 85% into a plugged-in Super Eco car: the charger had been silent since 13:47, `IsPluggedIn` and `ChargeMode` read null,
  `CarSurplusMode` took null for "no car", and about 7 kWh (85% to 39%) went into the car for a planned 2.4 kWh export. Two fixes:
  1. **The export guard reads what Home Assistant still holds.** `ICarCharger.LastKnownIsPluggedIn` / `LastKnownChargeMode` are the entities' states whether or not the
     charger is reporting (null only when missing, unknown or unavailable); `BatteryControlService.ReadCarAbsorbsExport` uses the live reads and falls back to these, so
     `carAbsorbsExport` (the plan's `AutoPlanRequest.CarAbsorbsExport` and the controller's swap to self-use) is true for a quiet charger whose last state is plugged in
     in Eco or Super Eco. The swap's reason then says "the car charger has not reported since 13:47, so its last known plug state and mode are used". A house with neither
     entity reads null from both and behaves exactly as before. **The charging-current claim is untouched** (`CarReadingGuard` still decides whether the current is believed).
     **What else reads these, and what was chosen:** `CarSurplusMode` is pure and unchanged (its callers choose the inputs). `HappyHourService` (`IsPluggedIn == true`, a forecast of
     how much free import a booked hour is worth) keeps the stale-null: a car it cannot confirm is plugged in is not counted, so a free hour is not booked for energy that may not
     be wanted. `CarChargerVppPause` (`IsLocked`, since 2026-12-15; `IsSwitchOn` before) keeps the stale-null: a "lock" to an offline charger cannot be heard and its read-back cannot be trusted, so it would neither
     have paused the car on 2026-12-14 nor should it claim to; the VPP export event is therefore the one case where a quiet charger can still take an export (fix 2 records it).
     **Limit:** a charger whose entities read `unavailable` (an integration reloaded while the charger is offline) is still null, so unknown still means no car there; and a car
     unplugged while the charger is quiet is still taken as plugged until the charger reports, which costs only exports held back as self-use.
  2. **An export that does not reach the grid is stopped** ([ExportDiversionGuard](Backend/App/Services/Energy/ExportDiversionGuard.cs), pure; `ExportDiversionTests`). Each pass
     `BatteryControlService` gives it whether the battery is force-discharging (the inverter's mode, or a trimmed remote-control export), what was being sent (the trimmed power, else the live
     export limit) and `IHomeBattery.LivePower`. The house load comes from `FeedInGate.HouseLoadW` and the baseline is the load of the last pass before the export began (not older than
     15 minutes). It trips when the export has been in force **60 s** (the Hypervolt took 8-43 s to start, gotcha 59), the grid export is **under half** of what was sent, and the load is
     **2 kW or more above the baseline**, with both holding for **15 s**: one reading is not a diversion. Then, for an **Auto** export only (including the Power Down's full-limit one and
     a trimmed one, whose remote control is stopped by the same pass): self-use, Auto exports held off **60 minutes** (doubling to a cap of 4 hours for a trip within 12 hours of the
     last), a warning once, the plans told no export counts (`CarAbsorbsExport` is set while held, so the plan does not count on one and re-plans when the hold ends), and the decision
     reason "Self-use: the export went into the house (7.46 kW load), not the grid (0.55 kW of the 3.68 kW sent reached it at 16:18); something follows surplus. Exports are held off
     until 17:18". **A manual export zone, an owner's discharge boost and a VPP export event keep exporting**; the trip is still logged (warning) and recorded in the decision
     ("...carries on because of a VPP export event"). **Unknown never judges:** no live reading, no export limit, no baseline, or a limit under 1 kW means no trip. Checked against the
     incident's numbers in `TheIncident_TheExportIsStoppedMinutesIn_...` (it stops about 80 s after the export begins; the real one ran for an hour), and a trimmed Power Down export in `ATrimmedPowerDownExport_...` (stopped, remote control disabled, no Force Discharge sent). **Limits:** the baseline is the last
     pass before the export, so a car already drawing then (or still drawing after a trip) hides a second diversion; a real household load over about 5.5 kW with the export limit
     3.68 kW and the inverter's 8 kW also trips it (the export it stops would have mostly displaced import, so little is lost); the 60 s, half and 2 kW are chosen, not fitted to more than
     this one incident. **`SolaxRemoteExport`'s own 45 s check does not cover this:** it reads "grid under half the trimmed power on two looks" as "the inverter did not take the
     remote control" and falls back to the ordinary full-limit Force Discharge for 30 minutes, which a car following surplus diverts just the same; with this guard the diverted trimmed
     export is stopped to self-use at the pass that trips.
  **Deploy order:** the NetDaemon app only (`ICarCharger` gains two members; no DTO changed).
- **The car charger is switched on to take solar that would be wasted** (owner, 2026-12-14: "we are allowed to force charge the car if the prediction is for us
  to waste solar"; built, tested with fakes, committed on `claude/car-solar-soak-f069f8`, **not deployed**, never tried on the real charger; setting
  `carCharger.chargeFromWastedSolar`, `bool?`, null = on, a checkbox "Charge the car from solar that would be wasted" in battery setup → Car charger). Code:
  [CarSolarSoak.cs](Backend/App/Services/Energy/CarSolarSoak.cs) (`CarSolarSoakRules.FindWaste`, the pure `CarSolarSoak.Decide`, the service `CarChargerSolarSoak`,
  record `car-solar-soak.json` in the cache folder), run by `BatteryControlService.UpdateCarSoakAsync` on every pass; tests `CarSolarSoakTests` and
  `CarSolarSoakControlTests`. It sits beside `CarChargerVppPause` and copies its method: confirmed `ICarChargerControl.SetSwitchAsync`, never retried by the command
  layer, **judged by reading the switch back 30 s later**, a command not awaited by the pass, a record that decides what the app may undo.
  - **What counts as wasted** (`FindWaste`, from `IAutoPlanService.LatestProjection`, which pairs `Slots[i]` prices with `Plan.Slots[i]`, and must be under an hour old):
    the slot now, or one starting within 15 minutes, that wastes at least **0.5 kWh** (an average of 1 kW: a Hypervolt will not start under 6 A, about 1.4 kW, and a slot is an
    average of a bursty surplus). Waste is the slot's `ClippedKwh` (battery full, export limit reached) **plus solar exported at a price under the cheapest import in
    the next 24 hours less 1p** (`min(ExportKwh, solar - load)`, never in an Export-action or VPP slot, which is battery energy). The charging loss is the same
    through the charger whether a kWh is solar or bought, so it is not applied to the comparison. The run's end (contiguous qualifying slots, joined within 60 s because
    a plan's first slot is part of a half hour) is the window's end.
    **A value test as well (deviation from the brief's "clipped always counts", added after review):** a charger following surplus takes **all** of the surplus, not only the part
    that would be lost (gotcha 59), so a slot qualifies only if `(C + E) x cheapest import ahead - E x export price` is at least 1p per kWh taken (`MinGainPencePerKwh`),
    C being the clipped kWh and E the exported surplus. **On Intelligent Go (12p out, 7.6p night) that needs about 0.82 kWh clipped for each kWh exported** (about 1.5 kWh
    clipped in a half hour at the 3.68 kW limit; a slot with 0.9 clipped and 1.2 exported loses money and does not start), so only heavy clipping counts there.
    On Flux (10.6p off-peak out, 15.5p in) cheap sales count and pass. The owner may prefer the simpler rule; it is two constants in `CarSolarSoakRules`.
  - **Switch on** only when the plan shows waste, the car is plugged in, the switch reads **off**, the mode is already **Super Eco** (never changed; **Eco and Boost: nothing is done and it
    is logged once per stretch of waste**, for Eco as "Eco tops up from the grid". Owner, via the Axle session, 2026-12-14: "surplus only, never import". The source is the vendor's
    description, **not verified on this unit**: Eco is solar with a grid top-up to keep its minimum charge rate, Super Eco charges from surplus alone and pauses otherwise), no dispatch covers now, no VPP export event runs or is within 10 minutes either side, the battery is not force discharging (a
    zone's or boost's export, or a trimmed one: the car would take it, gotcha 68), the setting is on, the charger is reporting (a stale charger reads null, so
    nothing starts), and 10 minutes have passed since the last soak ended. Words: "Car charger switched on to take 1.4 kWh of solar that would otherwise be lost" or
    "... of solar that would be sold at 10.6p, less than charging the car later at 15.5p".
  - **Switch off** only what the app switched on (the record; it survives a restart, and a charger already on with no record is never touched). It stays on at least 10
    minutes, and until the plan has shown no waste for 10 minutes (each sighting restarts the hold, and the window is extended while later plans still show waste), so a
    forecast that wobbles for one re-plan does not switch it. It goes off at once if the setting is turned off, a VPP event comes
    within 10 minutes (**the VPP pause used to adopt a charger that was on and charging and put it back on after the event with nobody to switch
    it off, so it never saw one the soak owns; it locks now and puts nothing back on, but the controller still skips the pause while a soak record exists that is not `LeftOff`**), or the battery starts a forced export. **Checked first,
    before the mode: a dispatch covering now, or the car unplugged, forgets the record and sends nothing** (Octopus puts the charger in Boost for a dispatch, which must not read as "no longer
    following surplus"; a charge it started is left running). **A mode that stops following surplus (Boost) mid-soak also forgets the record and sends nothing** (not an "off": the
    charge in Boost is the owner's or Octopus's, and `SuppressesCarHold` reads the live mode, so the battery is held for the car again at once).
    The decision strip gets a row when the soak switches the charger on, off, or finds it left off (cause as the battery's own, reason "the car charger is taking ..." or "Switching
    the car charger off: ..."), even when the battery's state does not change. A charger that stops reporting keeps the record and gets no command, and the record is dropped 30 minutes after the
    window. **Someone switching it off during the window** (seen on once, then off) is left off for the rest of that window (`LeftOff`), and a command that never landed is retried
    once, an off that did not land three times, then an error says it needs doing by hand.
  - **The battery is not held while the car soaks.** `ICarSolarSoak.SuppressesCarHold(mode)` is true while a record exists (not `LeftOff`), or for 90 s after the app or a person ended
    one (the current takes a while to reach zero and the damper holds "charging" 30 s more), and only while the charger's **live** mode is still Super Eco (`CarSurplusMode.IsSuperEco`; Eco is not). The controller then sets
    `isCarCharging` false for everything the decision does (the battery's own state, the plan's `CarChargingNow`, the damper-driven re-plans, the feed-in gate, the overrides), so the
    battery keeps its planned action instead of `Stopped`, and the plan is never told a car is charging, which would have marked its first slot a car slot and changed the waste the soak
    was switched on for (no flip-flop). In Boost or Eco, or for a car a person is charging in Super Eco without a record, the car is held for as ever. The VPP pause is given the raw reading.
  - **The forced-export guard (gotcha 68) does not trip**: the soak never starts under a forced export, no forced export is planned while the car is plugged in and in a surplus
    mode (gotcha 59), and a forced export that begins mid-soak ends the soak.
  - **Unproven**: that a Hypervolt in Octopus activation mode charges from surplus when its switch is turned on outside a dispatch (rather than doing nothing, or charging at full
    rate); whether Octopus then treats the charge as a bump charge or otherwise reacts to the switch; that Super Eco, as opposed to Eco, really charges from surplus alone
    (the vendor's description, taken as the reason Eco is excluded; the history of `sensor.hypervolt_grid_power` in past sessions was **not** read: the Home Assistant token is not in the worktree it was built in); that the
    plan's `ClippedKwh` and surplus exports match what the charger then sees; the 0.5 kWh, 15-minute lead and 10-minute holds are chosen, not fitted; Flux's house is
    unverified to have a Hypervolt. **Limits**: a soak still running when the app restarts keeps its record but loses the 10-minute cooldown; the VPP pause's own record is not
    visible to the soak (it is kept apart by the 10-minute lead and tail around events). **Deploy order: Functions first** (its `DeviceSettingsDto` copy must know
    `carCharger.chargeFromWastedSolar` or a save drops it), then the NetDaemon app, then the website (which alone shows a checkbox that does nothing).
- **An Auto zone has a "Target %" and a "Never below %"** (owner, 2026-12-04: "Target % will default to 20%, Never below % will default to 15%. If the battery
  gets below that then it will import to charge it"; built, tested with fakes, **not deployed**, never run on a real inverter). *Target* is the existing
  `targetPercent` (its label changed from "Keep at least"; **since later that day it is the plan's soft aim, not its floor: see "The target is soft" below**). *Never below* is new: `BatteryZoneRule.NeverBelowPercent` on each Auto zone
  and `BatteryZoneRules.DefaultAutoNeverBelowPercent` for the outside-zones gaps (both DTO copies and `BatteryDefaultSettings` validation in Functions, 0 to 100,
  **0 switches it off**; a missing value is 15, applied in `BatteryRuleMapper` like the outside-zones default, so every existing Auto zone and house gets 15 on deploy).
  [NeverBelowGuard](Backend/App/Services/Energy/NeverBelowGuard.cs) (pure) and `SetBatteryState`: in an Auto zone (drawn or the default gaps) whose charge is
  **below** the level, the battery is **force-charged from the grid at any price**, whatever the plan or the car says, and it carries on (latched in
  `_neverBelowCharging`) **until the charge is back up to the target** (never less than level + 2%, the hysteresis, so a target at or under the level cannot start and
  stop at one charge; never more than 100). Decided to charge back to the *target*, not just over the level: that is what "Target" reads as, and it avoids hovering at the
  level; the cost is a grid charge from 14% to 20% at whatever the rate is (about 1.2 kWh for the owner's 20.4 kWh battery), so it is a safety net, not a plan.
  It sits after the Auto decision and before the VPP plan and the owner's battery boosts, which can still override it (a hold or a discharge boost the owner chose
  wins; a VPP discharge only starts at target + 2%, so it cannot clash with a level under the target). Manual zones and self-use gaps are not touched. The
  decision is recorded with cause `auto` and the reason "Charging to 20%: the battery is below its Never below 15%" (or "Charging back to ..." while it recovers),
  and the app logs a warning when it starts. **Worth knowing:** whether the charge can fall below the inverter's own minimum at all: see "The target is soft"
  below (it reads 20% for self-use, 2026-12-04, and went through it to 10% on 2026-12-02: HOME-ASSISTANT.md gotcha 42). The plan **is** told about the level since 2026-12-04 (it is the plan's hard floor, so the guard is only the net under
  it), and so is the 7-day projection. Page: see [Frontend/README.md](Frontend/README.md)
  ("Outside zones", "Auto zones"). Tests: `NeverBelowTests` (16; a mutation check made 7 of them fail), `batteryZones.test.js`, `useBatteryRules.test.js`.
  **Deploy order: Functions first** (both DTO copies must know the fields or a save drops them), then the NetDaemon app, then the website; the website before the
  app shows the sliders but nothing acts on them.
- **The target is soft: the plan may dip below it where there is no alternative, down to Never below** (owner, 2026-12-04: "the target is just what it aims for, it
  is allowed to dip below if there's no alternative"; built and tested with fakes, **not deployed, never run on a real inverter**). Until then the Auto planner's floor was
  the target, so the plan ran the battery to 20% and then imported at 35.6p through the evening with about 1 kWh sitting unused between 20% and 15%. Now:
  - **Two levels in the planner.** `AutoBattery.FloorKwh` is the hard floor (Never below; the target where Never below is 0, or not under the target: the guard charges under
    Never below whatever the plan says, so planning lower would only be undone) and `AutoBattery.TargetKwh` is the soft target (0, or at or under the floor, means
    **no band, and every new branch is dead: the plan is identical slot for slot to the old one**, pinned by `WithNeverBelowOff_ThePlanIsTheOneItAlwaysWas`).
    `NeverBelowGuard.PlanLevels` works the two out from a zone's levels; `AutoPlanRequest.TargetPercent` carries the soft one (null: no band) beside `FloorPercent`, for both the plan
    the controller follows (`GetAutoSlotAsync`) and the projection (`ProjectionLevels`, which keeps `ProjectionFloorPercent` returning the target). One pair serves the whole plan,
    as one floor always did (the active Auto zone's, or the highest-target Auto zone's).
  - **The band is free for covering the house, and an export cap stops it buying back an export** (owner, 2026-12-16: "Target 20%, but don't bother topping up unless you get below
    15%", and "no extra exports counting on the band": the plan never exports more because the band will cover the house later; the band is for the house only. Replaced the
    below-target penalty of 2026-12-04 and its per-slot form of this morning (`4122d49`); built and tested with fakes, **not deployed, never run on a real inverter**). Below the target (a free
    slot only): *export and feed-in first are not offered*, and a battery energy export takes only what is above the target (`availableToGrid`); *self-use may draw the band with **no price
    on it***, down to Never below. **Why no price can do it:** a penalty large enough to stop selling the band by substitution (export now at 12p, cover the house from the band, buy the band
    back at 7.6p) is also charged on plain house cover, because on Intelligent Go's flat 12p export the substitution margin is about 4.4p in **every** slot; so any price kept
    the plan importing at the day rate with the band unused (the per-slot form of `4122d49` fixed Kevin's Flux evening but still charged Intelligent Go 4.4p a kWh for house cover). **So the plan is made twice**
    (`AutoPlanner.PlanPrepared`, under every outer pass: `VppFirst`, `WithTopUpCaps`, `WithAimNoHigherCaps`, `WithVppMargin`; one pass where there is no band):
    1. **Pass 1** plans with the target as a hard floor and no band: exactly the plan from before the soft target (`Hard()` in `SoftTargetTests`). Only what it sends to the grid in each slot is read.
    2. **Pass 2** plans with the floor at Never below and the band free, with each free slot's **total export to the grid** capped at pass 1's figure (`AutoSlot.ExportCapKwh`, set only by
       the planner, only on free slots, so a manual zone or an owner's override is untouched). This is the plan returned, with its reasons. The cap is enforced three ways:
       `Simulate` clips the Export action's battery discharge to `cap - net`; `PlanActions` drops Export where it could add under 0.01 kWh (so **a slot with no export to make is never
       labelled Export**: the controller force-discharges on the label alone); and it drops Hold and feed-in first where the sun's surplus alone is over the cap. **That last one is needed**
       (`WithSun_NoSlotExportsMoreThanWithTheBandOff_...` fails without it): with the band free, a Hold on a surplus sells at the day's export price the sun the hard plan stored, and the band
       covers the house later, the same substitution through the sun. Plain self-use and charge export a surplus as physics, not as a choice, so they are not capped (the battery in pass 2 is
       usually lower, so they export no more).
    Tests, all in `SoftTargetTests`: every slot's export is at most the hard plan's on Intelligent Go (seven starting charges), on Flux (six) and with sun, and the band is never
    exported from; a capped slot never exports more than its cap; manual zones are identical. **What changed on flat prices:** the plan used to sit at the target and import
    (`OnAFlatPrice_ThePlanDoesNotDip`, `ABatteryAlreadyUnderTheTarget_OnAFlatPrice_IsNotDrawnFurther`, both now `...IsDrawnDownToNeverBelow`): it now covers the house from the band
    down to Never below and buys nothing to store it, which is the owner's rule; the quarter penny (`TerminalPencePerKwh`) that favours using charge over keeping it is what decides
    there. The Flux test that said the peak exports "match" the hard plan's (`...TheSameEnergyIsExportedAsWithTheBandOff`) became "no slot exports more" (`...NoSlotExportsMoreThanWithTheBandOff`):
    from 60% at 15:00 the new plan exports 5.2 kWh at the peak to the hard plan's 6.9, because it no longer charges 2.4 kWh at 25.6p for a 0.6p margin when the band carries the house after
    the peak. `AboveTheTarget_TheSameEnergyIsExported_...` gained a per-slot check. **Cost:** a second DP: a 360-slot projection plans in about 40-60 ms against 30-50 ms with no band, and with
    "Aim no higher than" on about 85-95 ms against 45-50 ms (Release, one noisy machine, 2026-12-16). **Unproven:** the controller's behaviour with the plan's partial-slot exports (a
    capped Export is sent as a full force discharge until the next re-plan a minute later, which re-caps it from the real charge), and any real inverter.
    **Replay** (`AutoReplay.CompareRules`, Release, 2026-12-16, 275 days of the owner's data, next 6 hours' forecasts refreshed; `AUTO_REPLAY_BAND=1` gives the owner's battery the 15%/20% band, which
    the replay had not had before, so the older tables with no band are not comparable; income = exports less imports; the second house's data was **not available locally**, so the Flux row is the owner's data on
    Flux prices with Kevin's 15 kWh battery, 2.25 kWh floor and 3 kWh target):

    | Run | | Income | Solar lost | Cycles | Imported | Exported | Charged above cheapest |
    |---|---|---|---|---|---|---|---|
    | Owner, Intelligent Go, band | before (penalty) | £646.61 | 277.5 kWh | 262 | 5419 kWh | 8931 kWh | 0.0 kWh |
    | | after (export cap) | £646.77 | 276.9 kWh | 261 | 5402 kWh | 8916 kWh | 0.0 kWh |
    | Owner's data on Flux, Kevin's battery | before | £908.57 | 1.4 kWh | 248 | 2367 kWh | 6325 kWh | 115.7 kWh |
    | | after | £909.09 | 1.4 kWh | 252 | 2329 kWh | 6281 kWh | 101.5 kWh |

    **Reading it:** the new rule is worth +£0.16 on Intelligent Go and +£0.52 on Flux over 275 days, which is nothing in income, as it should be: the band is about 1 kWh. What it buys is the owner's
    rule (the band is free for the house, no price on it, nothing exported on its account). Imports fall by 17 kWh and 38 kWh. Flux gains 4 cycles (the band is used more) and charges 14 kWh less above
    the cheapest rate. Not replayed: January and February, the car, VPP events, Octoplus sessions, and the second house's own data.
    A kWh used at 35.6p instead of bought back at 7.6p is worth about 26p, so tonight dips; during the cheap night window importing is the alternative, so the band is not drawn there. The charge is
    refilled in the night window as before. Only **free slots** dip: a manual zone's slot (`SelfUseOnly`, `ChargeTo`, `ExportTo`) and an owner's boost keep the target as their floor,
    **and a car-charging slot still only charges or holds** (the battery never feeds the car), so none of those change. The target is rounded up to a 0.1 kWh step like the floor. Where the
    step rounding leaves no band (floor and target in one step) it is one pass, as before.
  - **VPP.** The plan's export in an event slot takes only what is above the target, as it always did (an event slot is still a free slot with the 112p price). The controller's own
    discharge overlay is unchanged and goes down to the inverter-minimum-based `MinDischargePercent` (default 20), whatever the Auto target.
  - **The controller needed no relaxing.** Nothing in `SetBatteryState` held an Auto zone at its target: the Auto path just sends the plan slot's action (`ToBatteryState`), so a planned dip is
    self-use (`NormalTOU`), not a hold (pinned by `APlannedDip_IsSelfUse_NotAHold_AndTheDecisionSaysWhy`). Whatever stopped the battery at 20% was the plan's floor and, at the inverter,
    its own minimum (next). The guard's recovery target stays the zone's target; the decision reason is the plan's ("Below the 20% target: the battery covers the house rather than buying
    at 35.6p (never lower than 15%)"). Manual zones, boosts and self-use gaps are untouched.
  - **The inverter's own minimum decides whether any of this can happen.** **Lowered to 15% at 16:06 GMT on 2026-12-04 (owner's request, read back as 15),** so the plan's dips to Never below can now happen. What follows is how it stood before. Read-only from Home Assistant on 2026-12-04: `number.solax_inverter_selfuse_discharge_min_soc` was **20%** (unchanged
    since 2026-11-10), `feedin_discharge_min_soc` 10%, `backup_discharge_min_soc` 30%. The inverter is in self-use, so **it is expected to stop discharging at 20%**, in which case the plan's dips below it cannot happen
    until the owner lowers that number (on 2026-12-02 it did not stop there: gotcha 42, down to 10% with the register reading 20, cause not established, so the real behaviour is unknown) (to Never below, 15, or less; a write to the inverter that only the owner can approve, and nothing in the app reads or writes it). Until then the
    battery sits at 20% and the house imports, the plan having expected to run on the band (unless it goes through it as it did on 2026-12-02); the 7-day projection draws dips that cannot happen. Lower it **no lower than Never below**: if the inverter's
    minimum is under Never below, a forecast miss can drift the battery to 14%, and the guard then imports 14% to 20% at the day rate. `MinDischargePercent` in device settings (`battery`) is
    **not that setting and the planner never reads it**: it is the VPP planner's floor, the default of a discharge boost, and the projection's floor only when there is no Auto zone. Its stored value was not read
    (a device-settings GET can write back, see Functions); it defaults to 20.
  - Tests: `SoftTargetTests` (25: tonight dips to the floor and no lower, a flat price covers the house from the band down to Never below, nothing exports or feeds in below the target even at 60p,
    no slot exports more than the hard-target plan on Intelligent Go, Flux and with sun, a capped slot never exports more than its cap or is labelled Export, a manual zone is identical, a cheap
    top-up is still taken, a VPP event exports only above the target (with a 0.1 kW charger: in an event slot the plan otherwise buys at the peak rate to export), the car, Never below 0 is identical
    slot for slot, the controller sends self-use and asks for floor 15 / target 20, the guard still charges, and a timing of the two passes). **Mutation checks (2026-12-16):** no cap set in pass 2 fails five
    (`AboveTheTarget_...`, both Flux no-more-export tests, the sun test, the Intelligent Go test); only the Hold/feed-in-on-surplus filter removed fails the sun test alone; the old per-slot penalty put back
    (with no cap) fails the two flat-price tests, the Flux no-more-export test and the sun test, but **not** the Flux evening tests, which `4122d49` had already fixed. Three older expectations in
    `DefaultBehaviourTests` changed from "floor == target" to "floor == Never below, `TargetPercent` == target".
  - **A drawn Auto zone whose target is under 15 now plans with a floor of 15** (the default Never below, applied by the mapper when none is saved; the page caps a saved Never below at the target, so only a
    zone saved before 2026-12-04 or by an older page is affected). The guard already charged under 15 whatever the plan said, so this only makes the plan agree with it; check Kevin's zones before deploying.
  - **Deploy order:** the NetDaemon app, then the website. No DTO changed, so Functions is untouched.
- **An Auto zone has an "Aim no higher than %" (owner, 2026-12-14; built and tested with fakes, replayed, **not deployed**, never run on a real
  inverter).** A third level beside Target and Never below, default 100 (no limit): the plan aims to keep each local day's highest planned charge
  (grid charging and forecast sun together) at or under it by importing less beforehand. Kevin (Flux) would use 95 for headroom: on 2026-12-10/11 his
  plan charged to 100% overnight and the sun then had to be sold at about 10.6p. **Advisory:** more sun than forecast may fill the rest, and the plan
  never exports or wastes solar to stay under it. **Changed 2026-12-17** (the peak, the correcting passes, holding over the level, thin top-ups:
  "The evening and the day's peak" above); `AimCapped` is now `AimCapKwh`, and the replay table below is from before that.
  - **Settings.** `BatteryZoneRule.MaxPercent` and `BatteryZoneRules.DefaultAutoMaxPercent` (the gaps), both DTO copies as `maxPercent` /
    `defaultAutoMaxPercent` (int 0-100, **missing = 100**, applied in `BatteryRuleMapper`; the Functions app validates 0-100 and keeps a stored
    `defaultAutoMaxPercent` when a save omits it). `NeverBelowGuard.PlanMaxPercent` gives the plan's value: null (no limit) at 100 or at or under the
    floor and the target. `AutoPlanRequest.MaxPercent` carries it for the live plan and the projection (the same zone choice as the target:
    `ProjectionMaxPercent`), `AutoBattery.MaxKwh` is the planner's copy (0 = off).
  - **Planner** (`AutoPlanner.WithAimNoHigherCaps`, in `Plan`, same shape as `WithTopUpCaps`): plan, then for each local day whose highest planned
    charge is over the level, cap the grid charging in the day up to that peak with `AutoSlot.ChargeCapKwh` (`AimCapped` marks them), and plan again,
    up to 6 passes. Caps, not a changed price, so the DP cannot just buy the same energy at a dearer rate (Flux's 25.6p instead of the 15.5p night). A
    slot's cap is the level less the surplus the forecast sun puts in the battery from the end of that slot to the end of the day, counted as if the
    battery had room (the plan's own peak is no use: a full battery hides the sun it turned away). The first caps assume the house draws on the battery
    overnight, which a plan that holds and imports instead does not, so the later passes cut every free slot of the day by the excess left; the plan kept is
    the one with the least excess over the level (a pass that brings nothing, because the forecast sun alone fills the battery over the level, is not
    kept). The sun's own excess is never held back (`ChargeCapKwh` only limits the grid fill), the 98.5% "full for charging" rule still applies, and
    caps never go under the floor or the target. **At 100, or a level at or under the floor or target, the plan is identical slot for slot** (pinned).
  - **Left alone** (a day whose slots up to its peak hold one is not touched): a VPP export event's preparation (the day's level is raised to what must
    still be held for exports after the peak that clearly pay), a booked Happy Hour (`FreeImportKwh`), a joined Power Up, a battery rule's slots and the
    owner's charge boosts (not free slots), the Never below guard. **How "a good export" was read** (the task said "a good export under the 8p profit
    rule"): a VPP export, or a slot where `ArbitrageAllowed` **and** import costs less than export pays, with the plan's action Export. Flux's evening
    peak (import 35.8p, export 29p) is therefore not one, so a day's level is not raised for it.
  - **Reasons.** Plan: "Charging only to 54.1%: leaving room for more sun than forecast (aim no higher than 95%)" and, for a hold above the floor or
    target, "Holding at ...". `PlannedSlot.AimCapKwh` is the cap the controller follows.
  - **Controller** (`SetBatteryState`, Auto path, after the plan's action and before Never below): an Auto Charge with an `AimCapKwh` is held (state
    Stopped, as a hold) once the charge reaches the cap, and held until it falls 2% (`HysteresisPercent`) below, `AimNoHigherGuard`. The plan is re-made
    from the real charge every minute so this is only the net under a plan up to a minute old. Decision reason: "Holding at 95%: leaving room for
    more sun than forecast (aim no higher than 95%)". Never below, VPP and the owner's boosts still come after or over it.
  - **Replay** (`AutoReplay.CompareRules` with `AUTO_REPLAY_AIM=1`, optional `AUTO_REPLAY_AIM_LEVELS`, Release, run 2026-12-14; the replay plans in UTC
    days and carries out each plan's first slot with its cap against what really happened; both 100% rows match the earlier baselines to the penny;
    income = exports less imports):

    | Data and tariff | Level | Income | Change | Solar lost | Cycles | Imported kWh | Charged above the cheapest rate |
    |---|---|---|---|---|---|---|---|
    | Owner, Intelligent Go (274 days) | 100 | £646.56 | | 277.6 kWh | 260 | 5378 | 0.0 kWh |
    | | 95 | £591.30 | -£55.27 | 264.0 kWh | 194 | 3847 | 0.0 kWh |
    | Second house, Flux (272 days) | 100 | £708.41 | | 0.0 kWh | 235 | 1966 | 245.3 kWh |
    | | 95 | £690.83 | -£17.58 | 0.0 kWh | 222 | 1761 | 309.9 kWh |

    **Reading it:** 95 costs income in the replay on both houses, so it is a price for headroom, not a saving; whether it is worth it is the owner's call.
    - *Owner (-£55.27):* imports fall by 1,531 kWh and cycles by 66 (about 1,350 kWh less discharged; at the 3.5-9p wear estimate, which the planner
      does not count, roughly £47 to £121), and 13.6 kWh less solar is lost. On sunny days the cap removes most of the night charge, so the sun is stored
      instead of exported at 12p, which is a loss: -£21.79 on the sunniest third. The -£19.89 on the dullest third was **not traced** (a plan trimmed
      against a forecast that overshoots, then buying the shortfall at 35.6p, is the likely reading, not a finding).
    - *Second house (-£17.58):* its replay loses no solar even at 100, so it cannot show the benefit Kevin wants (more sun than forecast fitting in), only
      the cost, mostly on dull days (-£12.35). Kevin's Flux plan **charges 65 kWh more above the cheapest rate** (310 against 245 kWh): the level trades
      15.5p night energy for dearer day energy on days when the forecast sun is not enough, a design cost of the level, not a fault.
    - *A fault the first replay found and this fixed:* the DP picked "charge" in aim-capped midday slots that bought nothing (the cap equalled the sun's
      own path; it avoided the cost of changing action), which the controller would have turned into a grid fill at 25.6p whenever the sun came in under
      forecast. Such a slot is now labelled self-use (`PlanPrepared`'s walk forward); the Flux test asserts no charge outside 02:00-05:00. The Kevin figure
      above is after that (first run: £689.63, 399 kWh).
    - **Not replayed:** January and February, the car, VPP events, and days where the sun beats its forecast by more than the replay's own errors (the
      thing the level is for). **Run time:** a plan with a level makes up to 7 DP runs (one, then up to 6 capped passes) against one; not measured on the
      7-day projection (360 slots took about 1 s in a Debug test before, so a few seconds every 15 minutes, off the control path, is the expectation).
  - **Tests:** `AimNoHigherTests` (18: a sunny day's overnight charge cut so the peak is at the level and no solar wasted, the reasons, a dull day not
    cut, forecast sun alone over the level leaves the plan unchanged, 100 identical, a VPP event day still charging for it, a rule and a Happy Hour left
    alone, Flux's night charge cut with nothing bought at the dearer rates, two days each on their own, the settings and mapper, the projection's zone,
    the controller stopping at the level, continuing under it and latching). **Unproven:** the controller guard against a real inverter, the first-pass cap
    on days whose house use is not what the forecast says, and the effect on a day with a VPP event and a dip in the same day. **Deploy order:** Functions
    first (both DTO copies must know the fields or a save drops them), then the NetDaemon app, then the website (which shows the control).
- **The battery page no longer re-saves the zone rules every time it loads them (fixed 2026-12-04, built, not deployed).** `useBatteryRules.js` cleared its
  `loading` flag in `finally`, synchronously, but its deep watcher flushes after that, so each load looked like an edit and was `POST`ed straight back: about
  150 "Battery zone rules updated via SignalR" lines an hour in the add-on log, each forcing a re-plan (and the 13:31:09 pass on 2026-12-04). A failed load
  was worse: the empty localStorage fallback was saved over the stored rules (confirmed by a Vitest test against a mocked API before the fix: three tests failed,
  one showed `setRules({ rules: [] })`). It now waits `nextTick()` before clearing the flag; `useBatteryRules.test.js` pins a pure load, a failed load and a real
  edit (saved once). The Functions app is unchanged. The other watchers in `Frontend/src/composables` (settings, theme, app update, forecast recap) do not save to the API (grep, 2026-12-04).
- **The chart's reserve and hold lines only describe what the overlay does (2026-12-02, built, not deployed).** A house with a
  15 kWh battery in an Auto zone saw the reserve flat at 100% all day and took it for the planner's aim. It was the cap:
  `VppHouseLoadKw` (a fixed 1.0 kW for every house) × the hours until the event, added to the event's energy, passes a 15 kWh
  battery about five hours out (66% needed at the start; 14:30 for a 19:30 event), and with Flux-like prices (import never below
  export, so no slot counts as "cheap" to charge in) nothing takes any of it off. `VppEventPlanner.Forecast` now says when a step
  was clamped (`VppForecastPoint.ReserveCapped`) and `EventExceedsBattery` when the event alone is more than the battery (pinned
  by `KevinsReserve_*` in `VppTests`). Under an Auto zone the overlay only adds the discharge during the event, so
  `PublishPlanIfDue` publishes **no points when the event starts in an Auto zone**, and leaves out the stretches before it
  that fall in one (`ChartPoints`, using `RuleAt` on the zones cached by each pass, `_resolvedZones`; an edit to an Auto zone
  republishes at once); the page marks the Auto plan's own charge at the event's start instead, from its half-hour slots, and
  also hides lines inside Auto zones itself as a guard against an older app (see [Frontend/README.md](Frontend/README.md)).
  The event's size is from the live export limit (`MaximumExportRateW`, the number entity in device settings) and the
  configured capacity (0 = no plan at all, no default); the only fallback is 3.68 kW when the limit reads 0, unavailable or
  unconfigured, which `ResolveExportLimitW` warns about once per outage, and `LogEventSizeOnce` logs each event's size
  (kWh, % at the start, whether it exceeds the battery). Usage boosts (`VppBatteryFacts.Boosts`) add to the event's energy
  and to the run-up's draw before the cap is judged, so a boost can push the reserve to the cap and flag it
  (`ABoost*` in `VppTests`). **Still a guess for other houses: the fixed 1 kW house draw.**
- **A rate the live sensor switches to lasts as long as Home Assistant's half hours say** (2026-12-02, HOME-ASSISTANT.md
  gotcha 41; committed, not deployed). The end is fixed when the sensor flips: a dispatch Octopus extends afterwards is not
  picked up by the override (Auto still prices it cheap through `planned_dispatches`), and if HA's rates have not caught up
  at the flip it falls back to the 60-minute guess. The prices the battery plans with are Octopus's published rates (REST, three blocks on IOG) with the live
  import-rate sensor laid over them as an *override* when it differs (`ReactToRateChangeAsync`). A smart-charge dispatch is
  in neither the published rates nor a boundary, so the override used to be guessed at 60 minutes, and a 30-minute dispatch
  (10:30-11:00) was planned as 7.6p until 11:30. `PriceAnalysis.DetermineOverrideEndMinutes` now scans HA's half hours
  (`IElectricityRatesReader.GetDispatchAwareImportRatesAsync`) for where that rate stops, and also does so for the pushed
  price history (`ElectricityRatePushService`). Not the sensor's own `end`: a multi-slot dispatch leaves the sensor at one
  value and it reports no change at each half hour. Tests: `DetermineOverrideEndMinutes_ADispatch*`,
  `ReactToRateChangeAsync_ADispatchOverride_*`. Still not done: `BuildSlots` prices a whole half hour cheap if a dispatch
  touches any of it (`import = Math.Min(import, cheapest)`), which is harmless for the half-hour-aligned dispatches seen so far but would overprice a part-covered slot.
- **A day Octopus has published only part of is completed from the day before** (2026-12-03, Kevin's plan: HOME-ASSISTANT.md
  gotcha 49; built, tested, not deployed). Flux rates are out only to 02:00 the next morning, so "tomorrow" was one record, the
  day rate to 02:00, and `PricingSlot.FromEnergyRatesExact` turned it into one slot held to midnight: no 15.5p window and no 35.8p peak
  tomorrow or on any day the projection repeats, and the Auto plan (the one the controller follows) charged at 25.6p in the evening,
  "the cheapest time ahead", instead of waiting for the 02:00 window. `PricingSlot.UncoveredFrom` finds where each side (import,
  export) of a day's rates stops (an open-ended rate, `DateTime.MaxValue`, covers the day), and `CompleteFromPreviousDay` fills only
  the rest from the same local time on the previous day, import and export separately; what Octopus published stands, and a whole
  day is returned as it was. It is applied in `RefreshRatesAsync` (tomorrow from today's published slots, and today from
  yesterday's, which matters just after midnight), in `ReactToRateChangeAsync`'s rebuild of today, and in
  `ElectricityRatePushService.PushPricingForDateAsync`, so the page's stored day matches what the planner assumes (**the stored day
  is then the completed one, not marked as assumed**: Octopus's own and the pattern look the same on the page until the rest is
  out). The app logs once "Octopus has published tomorrow's rates only to HH:MM". It is a guess for a tariff whose later rates
  genuinely differ (Agile, if its rates were ever partial): there it repeats yesterday's, which is no worse than the flat rate it
  replaces. Tests: `PartiallyPublishedRatesTests` (Kevin's real prices through the controller and the planner). **What it cost:**
  on the evening of 3 December the live Auto plan had a 2.6 kWh charge at 25.6p at 19:00 UTC and no charge in the 02:00 window; the
  night of 2-3 December was unaffected (his battery charged at 15.5p from 02:31 because by then the day's rates were out). It
  affects only a tariff whose rates are published less than a day ahead, so not the owner's.
- **A rate change refreshes everything that was made from the old price** (2026-12-02, same incident; committed, not
  deployed). `BatteryControlService.OnImportRateChangedAsync` forces the Auto plan and the projection to be re-made in the
  pass that follows (`_forceRePlan`, `_forceProjection`), which publishes at once; before, they were reused for up to a minute
  and 15 minutes. `ElectricityRatePushService` keeps a list of the day's overrides (`_overrides`), applies every one on
  each push (the hourly push used to drop them: the stored prices came from the published rates alone), ends an override at
  the moment the sensor leaves its rate and pushes the day again. **The list is only in memory, so a restart used to wipe
  the day's dispatch dips from the stored prices** (2026-12-02: the 15:18 restart replaced 10:30-11:00 and 12:00-12:30 with
  the published rates, HOME-ASSISTANT.md gotcha 47). Before the first push of each day, in each run of the app,
  `RestoreOverridesFromSensorHistoryAsync` rebuilds today's overrides from the import-rate sensor's recorder history
  (`OverrideRunsFromSensorHistory`: every stretch where it differed from the published rate by 0.1p or more; a stretch
  that reaches now ends where HA's half hours say, as a live change does). It adds only the minutes the app's own
  overrides do not already cover, and a failed read is tried again at the next push. Pinned by `RateOverridePricingTests`
  (`AfterARestart_*`, `ADispatchStillRunningAtTheRestart_*`). Not covered: `BatteryControlService._activeOverride`
  (the planner's own price for a dispatch running at the restart) is still in memory only. The Functions app tells the page with
  `battery-pricing-changed { date }`, and the battery page also reloads everything when its SignalR connection comes back
  after dropping (`utils/liveRefresh.js`), as it already did when the tab becomes visible again.
- **Why the battery did what it did** (owner, 2026-12-01): every change of commanded state is recorded with a cause
  (`zone`, `vpp`, `car`, `default`) and a reason (`RecordDecision`, Functions `battery-decisions`), and the plan's
  reserve and hold levels up to the next event are published every 15 minutes (`battery-plan`). The battery chart
  draws them as a history strip and dashed lines.
- **Earnings:** each energy-history hour carries `vppExportKwh` (net export inside export events) and
  `vppEarningsPence` (× 100p, an estimate from the inverter's readings, not the meter's), written by both the hourly
  push and the backfill (which waits for the stored events, or a fresh cache folder would wipe them). The battery page
  shows events as bands on its chart, a notice for the next one, and a "VPP" column in the cost table.
- **Auto zones** (owner, 2026-12-01): a third zone action, `"auto"`, whose target is the charge it aims to stay at or above
  ("Target N%", default 20; since 2026-12-04 it also has a "Never below N%", default 15, the plan's hard floor, and the target is soft: the plan goes below it only where there is no
  alternative, see "The target is soft" above); a manual zone overlapping it wins (`FindBestZone`). Inside one,
  [AutoPlanner](Backend/App/Services/Energy/Auto/AutoPlanner.cs) (pure, `AutoPlannerTests`) plans half-hour slots to
  the end of tomorrow by dynamic programming over the charge in 0.1 kWh steps: self-use, charge, hold, export, or
  **feed-in first** (SolaX "Feedin Priority", `BatteryState.FeedInPriority`: solar to the house, then the grid up to the
  export limit, and only the excess to the battery), with the inverter's real limits (export limit read live, 5 kW
  charge, 8 kW discharge, 0.95 each way, solar beyond house + export + battery room lost). Self-use charges the battery
  *first*, so on a sunny day it fills by late morning and the afternoon's solar is lost; feed-in first is what stopped
  that (July 2026 replay: 77 → 7 kWh lost; with perfect forecasts 48 → 0; **made with a feed-in model the inverter does not
  follow, see "Feed-in priority" below**). **No import-then-export** (owner, 2026-12-01:
  "don't import then export during cheap periods just for a few pence, it's pointless"): battery energy sent to the grid
  is weighed at a little under what it costs to buy back (cheapest import ahead, after losses), at any time of day, so
  only a VPP event or solar that would otherwise be lost makes it worth exporting; the plan's decision cost therefore
  differs from its real cost. Without it the plan cycled the battery all night, and charged to 100% overnight to export
  at 12p in the morning, leaving no room for the sun. **Battery wear is switched off for now** (owner, 2026-12-02: "ignore
  it for now, we'll come back to that after future investigations"): `AutoPlanner.WearPencePerKwh` is 0, so the plan's
  decision cost has no wear in it. The mechanism stays (`AutoBattery.WearPencePerKwh`, charged on every kWh taken from the
  battery, tested with it set to 5p), so turning it back on is one number. The estimate it was built on, worked out
  2026-12-02 from the owner's battery (4 × SolaX TP-HS50E, ~£6,000 to replace, warranted to 70% after 63.6 MWh, rated 6,000
  cycles): 3.5–9p a kWh; at 5p, more than the 3.4p of buying at 7.6p to export at 12p, the plan stops that trade unless a
  VPP event, the peak rate or lost solar pays for it. With wear off, the only no-arbitrage rule left is the owner's
  original one (battery energy is weighed at a little under its rebuy cost during cheap-import periods, import below
  export, `NoArbitrageAllDay` false), so an evening export at 12p against a 7.6p night is allowed again. Replay Mar–Nov
  2026 (275 days, run 2026-12-02, wear 0, cost = imports − exports): owner's rules £607.75, **Auto £685.21** (perfect
  forecasts £698.96), 72.4 kWh solar lost against 498.7, 238 battery cycles against 270 (run 2026-12-03 with the planner fixes below;
  before them Auto was £669.15, perfect £696.63, 99.7 kWh lost, 244 cycles, and the figures that follow in this paragraph, and the
  tuning table under "Self-tuning forecasts", were made with that older planner). For comparison, the same replay
  with wear at 5p, counted in the net: owner's rules £335, Auto without wear £422, Auto never exporting bought energy
  £467, Auto with wear £498 (45 kWh solar lost, 61 cycles). Cost = imports − exports − 100p × net export in VPP events; charge left at the end is
  worth what using it would save at the cheapest import price, less ¼p (`TerminalPencePerKwh`: valuing it at the last slot's
  price made it hoard and buy at the peak, and valuing it at the cheapest price over the charging efficiency, which was the
  rule until 2026-12-03, put it above what using it can ever save, so on **flat prices** the plan held whatever charge it had
  while the house imported at full price, and bought a little from the grid to hold at full; at 25.6p import it valued a kWh at 26.7p
  against the 24.3p it saves when used; `FlatPriceTests`). **The DP reads the cost ahead by interpolating between the two 0.1 kWh
  steps either side of a slot's end charge** (it used to round to the nearer): rounding gave or took up to 0.05 kWh (~1.2p) with
  the action, more than the quarter penny between using and keeping charge, and more than the loss of a grid charge. Measured on a
  sunny flat day from the floor (`FlatPriceTests`): unchanged, 1.6 kWh bought at 16:30 and 14 holds; end value alone, no grid charge
  but still 14 holds; interpolation alone, the same (no grid charge, 14 holds); both, no charge and no hold. A use factor of 1.0
  in place of 1.1 also removed the grid charge but not the holds, so the margin is not the cause. **The top step was wrong too:**
  `levels` was `floor(20.4 / 0.1) + 1` and 20.4 / 0.1 is 203.99999999999997, so a full battery was clamped to 20.3 kWh and its last
  0.1 kWh was invisible (a hold looked the same as self-use there); it now has an epsilon, like `floorLevel`. The change also removed a plan
  that "exported" at the floor all day. On Intelligent Go the end value alone changes the replay by £0.03 (685.24 against 685.21),
  so the replay gain, £669.15 to £685.21 (and 99.7 to 72.4 kWh of solar lost), is the interpolation and the top step. A side effect: a usage boost on a day with one price all day no longer makes the plan
  hold (keeping charge for it is a tie there; it holds or charges only when power costs more at the boost, `UsageBoostTests`). Plans with
  use × 1.1 and solar as forecast (solar × 0.9 lost ~50 kWh more solar in the replay; owner chose none, 2026-12-01), a 0.3p cost per change of action. Slots outside the Auto zone follow their zone (none:
  the outside-zones default: Auto unless the owner chose self-use, see "Outside zones" below). [AutoPlanService](Backend/App/Services/Energy/Auto/AutoPlanService.cs) re-plans every pass, at most once a
  minute (at once when the car starts or stops), from: the past week's solar and use from the stored energy history
  (hourly), the car's own energy (charger current × 230 V, recorder) taken out of use, Open-Meteo's sunlight (hourly,
  [OpenMeteoClient](Backend/App/Services/Energy/Auto/OpenMeteoClient.cs), `zone.home`'s location; none: last week's
  solar alone), and Octopus's `planned_dispatches` (a slot is priced at the cheap rate only once its dispatch is under way or starts within 30 minutes; battery may charge or hold
  but never discharge into the car). The solar model ([Forecasters.cs](Backend/App/Services/Energy/Auto/Forecasters.cs))
  won the backtest in `tools/ha/solar-backtest.cjs`: last week's solar per unit of sunlight × the sunlight forecast,
  today's rest corrected halfway towards how today has gone. The decision is recorded with cause `auto`, and the plan is
  published in `battery-plan` → `slots`. `Backend/Tests/AutoReplay.cs` (opt-in, `AUTO_REPLAY_INPUT`) replays the past
  through it against the owner's rules (its input is the file `node tools/ha/solar-backtest.cjs --offline --out f.json`
  writes from `analysis/battery/history.json`, not that cache itself). The planner allocates its working buffers once per
  plan: a `stackalloc` inside the slot loop is never freed until return and would overflow NetDaemon's 1 MB thread stack on a
  long plan (CA2014; `ALongPlan_DoesNotOverflowAOneMegabyteStack` plans 360 slots on such a thread).
- **Feed-in priority imports at the peak rate, so the plan models that and the controller gates it** (owner, 2026-12-03: "we
  ordinarily NEVER need to import during expensive times"; built, committed on `claude/feedin-vpp-late`, **not deployed**). Measured
  from the recorder on 2026-12-03 (HOME-ASSISTANT.md gotcha 51): in SolaX "Feedin Priority" the inverter **grid-charges the battery
  below its upper limit even with no sun** (4.84 kWh at up to 8.3 kW in three windows, ~£1.72 at 35.6p) and **does not discharge it
  for the house** (0 W at 99-100% while the house imported 0.59 kWh in 80 minutes), so the Auto plan, which modelled the mode as
  "sun first, battery covers the rest", chose it for free and the day's import cost 239p against 42p of export. The cause
  (the all-day charge period 00:00-23:59 plus `feedin_nightcharge_upper_soc` 100) is **not verified**; the owner declined an
  inverter settings change, so nothing was written to Home Assistant. Two defences, both kept:
  - **The planner tells the truth** (`AutoPlanner.Simulate`, `AutoAction.FeedIn`): no discharge, a deficit is imported, and the battery
    charges at full rate below full from the sun's excess and then the grid. It therefore chooses feed-in only when that pays, which
    in practice is when the battery is full (where it equals self-use, and ties go to self-use). **Chosen over forbidding it where
    solar < use** because that would not have stopped the 08:47 grid charge (the sun was close to the house then) and a model
    that is true stays true if the inverter's setting is changed later. The cost: the sunny-day benefit the replay found
    (77 → 7 kWh of solar lost) is gone until the inverter stops grid-charging in that mode; `WithWear_TheNightBeforeABigSolarDay_…`
    no longer asserts "no solar lost" (the plan prefers to export it at 12p), and the replay's feed-in figures in this file were
    made with the old model.
  - **The controller gates it** (`FeedInGate`, `BatteryControlService.ApplyFeedInGate`, tests `FeedInPriorityTests` and the
    `FeedIn_*` cases in `BatteryOverrideTests`): `FeedInPriority` is sent only while the battery is at 99% or more **and** the live
    readings (`IHomeBattery.LivePower`: solar, battery, grid import and export; the house is solar + import - export - battery
    charge) show the sun 300 W above the house and no import; while it is on, a look every 30 s, and import over 150 W sends it back
    to self-use and blocks re-entry for 5 minutes. Unknown readings mean no. The decision record says why ("Self-use instead of feed-in
    first: the house is importing 1000 W"). The published plan can still show a "Sending solar to the grid first" slot the gate
    then declines; the chart shows the plan, the decision strip shows what was done.
  - A decision stored as `"2"` (08:20:36, gotcha 52) is fixed by writing the names explicitly (`StateName`); its cause was not found.
- **The plan treats 98.5% of capacity as full for charging** (2026-12-06, built, tested with fakes, **not deployed**; HOME-ASSISTANT.md gotcha 61).
  `AutoPlanner.PlanActions` used `soc >= CapacityKwh`, so a battery held at 100% that had drifted to 99% (20.2 of 20.4 kWh) looked like it had
  0.2 kWh of room and was topped up in the last 7.6p slot; the inverter takes nothing at 99% (0 W for 29 minutes under Force Charge, seen
  2026-12-05 and 06), which tripped the not-charging alert (Push notifications, below). Now `ChargeTaper.FullForChargingPercent` (98.5, kept beside
  the alert's 97 in `ChargeTaper`) and over offers no "charge", so the slot holds or self-uses. **Feed-in first no longer grid-charges there either** (`Simulate`'s `FeedIn` branch): removing "charge" alone
  left the DP buying the same 0.2 kWh as "sending solar to the grid first" (found by a test that asserts the slot buys nothing under any name; the
  sun's excess still goes in). `PlanActions`' offer of feed-in from 99% and the controller's `FeedInGate` are unchanged; `Execute` (replays) keeps every action
  but its `Simulate` has the new feed-in model; the top-step epsilon and the controller's own charge targets (zones, boosts, Never below) are untouched, so a
  zone or boost can still send Force Charge at 99% (not seen to happen). Replay Mar-Nov 2026 (275 days, Release, 2026-12-06, input regenerated offline that day,
  cost = imports - exports so negative is income): **before** Auto -£641.66, perfect forecasts -£672.76, 293.3 kWh solar lost, 261 cycles; **after** Auto -£641.93,
  perfect -£673.06, 292.7 kWh lost, 261 cycles, so 27p and 30p more income and 0.6 kWh less lost over the 275 days. With only "charge" removed the replay was
  identical to the penny, which is what showed feed-in was standing in for it. The replay's slots do reach the band (a full battery at the end of the cheap
  window with the sun to come), where feed-in's phantom grid charge is gone. **Unmeasured:** whether Force Charge at 98% charges; 98.5 is a chosen threshold
  between the 97% (3.2 kW) and 99% (0 W) points, and the model still lets self-use and feed-in take solar into the last 1.5%. Tests: `ChargeTaperTests`.
- **The stored prices of a past day are written by `BatteryHistoryBackfillService.BackfillPricingAsync` only when the sensors' history prices the whole day** (2026-12-03, HOME-ASSISTANT.md
  gotcha 55; built, committed, **not deployed**). It used to rewrite the **whole month** of the requested date on every start-up (7 times), and for any day the
  recorder (about 10 days) and `OctopusReader` (a week) could not see it posted one flat price (the first rate it had), so every month back to February 2026 is flat
  outside its last days on both houses and the days still to come held the rate at the restart. Now: one day, only if it has ended, only if both sides pass
  `EnergyRateHistory.IsPricedThroughout`; otherwise the stored day stays as it is, and the rate reader is asked for that day ±24 h only. Pinned by `PricingBackfillTests`.
  **The flat days already in production are not repaired by the app**: `tools/ha/pricing-repair.cjs` rebuilds them (dry run first), `--clear` empties the flat future days;
  dispatch dips on repaired days are gone for good. **Deploy the app to each house before running it**, or a restart flattens another day. Unproven: not run on a real house.
  **Rule (owner, 2026-12-03: "historic data that's verified to be good shouldn't be wiped"): a backfill never replaces a stored day with less**
  ([StoredHistoryRules](Backend/App/Services/Energy/StoredHistoryRules.cs), pinned by `PricingBackfillTests`). Before posting a day's prices the
  backfill GETs what is stored and replaces it only if it is empty, holds a price of 0, or the rebuilt day has at least as many points (extra stored
  points are dispatch dips or cheap windows a rebuild cannot see); before `battery-history-replace` it reads
  the stored times and replaces only if the recorder-built day reaches back to the stored day's start; a failed read replaces nothing.
  **That endpoint now merges** (2026-12-04, built, not deployed; HOME-ASSISTANT.md gotcha 57): it used to delete every point of the day first, and the recorder
  holds only changes, so every restart wiped the app's ten-minute readings and the page showed an hour-long gap (2026-12-03, 17:35). Now `BatteryHistoryMerge`
  (pure, in `Shared`, linked into Functions) deletes only stored points the recorder's points repeat (same level within 10 s) or contradict (fit neither the level
  held nor the line between neighbours); `?mode=replace` is the old behaviour. Days already wiped are not restored. **Also (gotcha 58):** after Home Assistant
  drops its connection NetDaemon loads new apps in the same process, and anything that watched only the process-wide shutdown token or sat on the shared
  `SignalRConnectionService` kept running as a ghost. `IGracefulShutdownService` and `ISignalRConnectionService` are now scoped per app instance
  (`AppScopeShutdownService`, `AppScopedSignalRConnection`): a new background loop must watch `IGracefulShutdownService.ShutdownToken` (the instance's), never
  the process one, and a `System.Threading.Timer` must check it too. `RetryingHaContext` sends nothing once disposed. Energy history
  needs no rule (its replace is a per-hour upsert). Audit 2026-12-03: only `energypricehistory` was ever damaged; hourly energy and battery history for
  31 Oct to 23 Nov are complete on both houses. Any new backfill or re-push of stored history must go through the same kind of check. **Deploy: the app only.**
- **Outside zones: what the battery does where no zone covers** (owner, 2026-12-02: "Auto will be the default"; built,
  not deployed). `BatteryZoneRules.DefaultBehaviour` (`SelfUse` | `Auto`) and `DefaultAutoMinPercent` (0–100, 20) ride
  in the battery rules blob (`defaultBehaviour: "auto" | "selfUse"`, `defaultAutoMinPercent`; `BatteryZoneRulesDto`, the
  Functions copy, `BatteryRuleMapper`, the local cache file). **Missing means Auto at 20%**, applied in
  `BatteryRuleMapper.MapFromDto`; a bare `new BatteryZoneRules()` is `SelfUse` (what "no rules loaded yet" and most
  tests mean), so the mapper is where the default lives. **Deploying this changes every house's gaps to Auto** once that
  house's app has it: that includes Kevin's, whose app updates from the website, and a house with no blob at all. A
  house cannot opt out first through the page, since under the deploy order (Functions, the app, the website) the page
  with the choice arrives last; its owner can only choose self-use afterwards. Opening the new page also writes the
  explicit `auto`/20 into that house's blob (a failed load does not: until the two fields have come from the API, the
  cache or the owner, a save omits them and the Functions app keeps what is stored). Until a house's app updates, the older app ignores both fields and keeps self-use
  while the updated page draws Auto (default) in the gaps. **One rule everywhere**: `BatteryControlService.ZoneAt`
  returns the best drawn zone, else `DefaultZone(rules)` (a stand-in `ResolvedZone`: Auto, all day, `IsDefault`, empty
  `RuleId`, null for self-use), and `IsAutoAt` (static, and an instance one taking a local time) is the one answer to "is
  this time Auto?". It is never put in the resolved zone list, because `FindBestZone`'s "higher target wins" would let a
  default at 20% beat a drawn Auto zone at 10%: a drawn zone of any kind, a drawn Auto zone with its own minimum, always
  wins. Used by `SetBatteryState` (so `isAuto`, the VPP overlay's "only Discharge applies in Auto", `GetAutoSlotAsync`
  and the `auto` decision cause follow), `RuleAt` (so the Auto plan and the 7-day projection treat a gap as free), and
  `ProjectionFloorPercent` (the default's minimum counts only if some minute is uncovered, `HasUncoveredTime`). Also:
  `PublishPlanIfDue` publishes the plan slots when the default is Auto, a rules update forces the Auto plan to be re-made,
  and with the default Auto and no plan to follow (no capacity or charge reading) a decision is cause `default` with
  its own reason, never `zone`, and `ZoneRuleId` is null for the default. **A session changing how the VPP reserve is
  published "when the event lies in an Auto zone" must ask `IsAutoAt`**, not look for Auto rules. The page: see
  [Frontend/README.md](Frontend/README.md) ("Outside zones"). Tests: `DefaultBehaviourTests`, `batteryZones.test.js`.
  The Functions app validates the two fields and, when a save omits both (an older page), keeps the stored ones
  (`BatteryDefaultSettings`; no tests: `Backend/Tests` covers the NetDaemon app only).
- **The 7-day projection** (owner, 2026-12-02): the battery page predicts the rest of today and the next 7 days
  ("use the model and incorporate average usage, expected solar, expected behaviour if we're in auto mode, and
  account for any VPP events"). `AutoPlanService.GetProjectionAsync` runs the same `AutoPlanner` from the real charge
  over half-hour slots to the end of the local day +7 (`ProjectionDays` = 8; `BuildSlots` is shared with the Auto plan,
  which still runs to the end of tomorrow and is what controls the battery), **whether or not there is an Auto
  zone**: the slot rules come from `BatteryControlService.RuleAt` (Auto zone free, manual zones fixed, no zone the outside-zones default: free if Auto, else self-use;
  the zones repeat daily because their minutes wrap), so with no Auto zone it shows what the manual rules do, and its
  floor is the Auto zone's target (the default's minimum counts too, where some time is uncovered) or else the inverter's `MinDischargePercent`. Inputs: `SolarForecaster` on Open-Meteo's
  now 8 forecast days (an hour without a sunlight forecast falls back to last week's average), `LoadForecaster`,
  `PriceAt` (repeats the last known day's local pattern however far past; it used to stop after 3 days and would
  have held the last price flat; the owner asked on 2026-12-02 whether the plan "takes into account the regular tariff
  changes" on future days, and `ProjectionTariffPatternTests` shows it does, with or without tomorrow's rates published,
  through the slots and through the plan itself, so **the gap was the page**: the app pushes rates for today and tomorrow
  only, so the day chart and the overview showed none beyond. They now repeat the latest stored day, marked as assumed:
  [Frontend/README.md](Frontend/README.md), "Prices on days past the ones the app stores". No Functions or DTO change.
  **A live override is never repeated on those days** (2026-12-02, found by reading the code, confirmed by a test that failed
  with 7.6p on 3 December at 10:30, then fixed; unit-tested only, not run against a live house): `ReactToRateChangeAsync`
  writes a dispatch's rate (7.6p) into `_cachedPricingSlots` and `ElectricityRatePushService` stores it in today's pushed
  day, and while tomorrow's rates are not published today is the last day known, so `PriceAt` copied that override's half
  hours onto every later day, and so did the page's assumed lines and cheap-rate bands. Now the controller keeps today's slots
  as published beside the overridden ones (`_publishedTodaySlots`, set by `ReactToRateChangeAsync` and `ReapplyActiveOverride`,
  cleared by `RefreshRatesAsync`), `BuildPlanningPrices` hands the planner both (`AutoPlanRequest.PublishedPrices`, null when
  nothing is overridden), and `PriceAt` looks a future day up in the published list only; today and tomorrow themselves keep
  the override (`RateOverrideRepeatTests`). The page cannot see that, since its prices are the stored ones, so while a day has an
  override the push service **also stores that day's published rates under the date key `{date}-published`** (the same
  `battery-pricing` endpoint and table: Functions needs no change, and an old Functions app stores it harmlessly), posted before
  the day's own prices so the event that redraws the page finds it, and left in place when the override ends (it is Octopus's own
  rates). The page prefers that copy for an assumed day and for the overview's repeated cheap bands, and falls back to the day's
  own prices when there is none (`publishedKey`, `pricingForDay`, `priceBandsForDays`). The Functions app's
  `battery-pricing-changed` event also fires for the `-published` key (its `date` ends in `-published`, which matches no day the
  page shows, so only the overview's pattern reloads). `VppEventPlanner` still reads the overridden prices (`BuildPricePoints()`),
  which is right for it: it looks only as far as the next event and holds the last price flat, it repeats no day. **Deploy
  order for this part:** the app (it posts the extra key) and the website can go in either order, an old page just keeps
  repeating the override; the Functions app is unchanged), Octopus planned dispatches, and VPP export events. **The car is not forecast on its own**: only
  a charge already running (first slot) and Octopus's planned dispatches are known, **plus the owner's expected car
  charging** (2026-12-02, built, not yet deployed): the device setting `carCharger.expectedCharging`, recurring windows (days
  they start on, local `start`/`end` "HH:mm" on the Europe/London wall clock, the end the next day when not later than the
  start, optional `kw` default 7 and optional `kwh` cap per window; a start in the hour a clock change skips begins when
  that hour ends, one in the repeated hour at its first occurrence). `ExpectedCarCharging.Expand` lays them out in real
  time and `BuildSlotsWithCar` adds each slot's car energy to its use (divided by `AutoPlanner.LoadMargin` so the planned use
  holds exactly the car's kWh) and marks it `CarCharging`, so the battery is held, as the controller does while the car
  charges. It is priced as the slot is (not forced to the cheap rate as an Octopus dispatch is). In a slot a dispatch or a running charge
  covers, that supplies only the flag, and the cheap price only where a dispatch is imminent or the live rate is already cheap (a running
  charge with no dispatch is billed at the day rate; it adds no energy to use), so the window still adds its kWh once; a
  dispatch outside every window still adds no car energy. **Only the projection reads them**: `GetPlanAsync`, the plan the controller
  follows, passes `includeExpectedCar: false`. Published per hour as `carKwh` (inside `loadKwh`), drawn as a separate Car bar. It is made at the end of
  `SetBatteryState` (so it can never delay a command), at most every 15 minutes, at once when the car starts or
  stops, VPP events or the rules change, and published by `PublishPlanIfDue` as `BatteryPlanDto.Projection`:
  `ProjectionPoints.Hourly` adds the slots into UTC hours (energy and cost summed, charge at the hour's end, the action
  that held longest, `vpp` if any slot is in an event). 360 half-hour slots took 981 ms in a Debug test run alongside the rest of the suite (so no hourly slots after 48 h were needed; it runs off the control path every 15 minutes), . Both plans
  also run on a thread with a 128 MB stack (`AutoPlanService.PlanOnLargeStackAsync`), added while the planner still had a
  `stackalloc` inside its loop (~3 MB for 7 days); that is fixed (above), so the big stack is now only a safety margin. Not modelled: before a VPP
  event with only manual rules the controller's reserve/hold/charge preparation (the projection self-uses until the
  event); the 1.1× use margin is in its energy and cost figures. Tests: `ProjectionTests`. Frontend: see
  [Frontend/README.md](Frontend/README.md) ("The 7-day projection").
- **The hourly energy chart drew only forecast solar and use until 2026-12-03** (owner: "Kevin's future hourly use is not showing the
  planned export or imports"). Not Kevin-specific and not the data: production's stored plans and API answers for both houses carry the same
  18 projection fields with non-zero import and export, Functions keeps them, and energy history is empty for future days for both. The page
  simply never drew them for anyone; it now does (built, not deployed; [Frontend/README.md](Frontend/README.md), "The hourly forecast bars
  carry every flow"). **Website only to deploy**: no app or Functions change. Seen while reading it, not investigated: Kevin's projection
  planned 3.9 and 6.8 kWh exported in consecutive hours (17:00 and 18:00 UTC) with a 3.68 kW export limit assumed, and charged at 25.6p while
  already full "for use from 16:00 at 35.8p".
- **Usage boosts** (owner, 2026-12-02: "like with heating, a sort of 'Boost' mode ... I'll be using 4kWh between 4pm and 6pm
  today"; built, not yet deployed or tried on a real house): the owner tells the planner about extra use ahead. A boost is
  a one-off: `{ id, kwh, start, end }` (ISO instants) in the device setting **`battery.usageBoosts`** (chosen over the battery
  rules: it is a short-lived list that needs no zone resolution, the app already hears of it through the
  "device-settings-changed" event, and `BatterySetupModal` now keeps the rest of `battery` when it saves). Owner's
  rules, added the same day: **cancel at any time**, before it starts or while it runs (a running one's remaining energy leaves the plan
  at once: the settings change forces an immediate re-plan of the Auto plan and the projection); **a finished boost disappears by
  itself, no history** (**until 2026-12-15, when the owner asked for a year of history: every kind is now kept until 365 days after it ends, see "The `level` kind" below**): the app ignores an ended one (`UsageBoosts.Current`), the page never saves one, and the Functions app drops ended
  (and unreadable) ones from the stored blob itself, on the next read or save of the device settings (`UsageBoostRetention`; on a
  read it writes back only if nobody saved in between, by ETag), which the NetDaemon app makes at least every 10 minutes;
  **many at once, overlapping allowed** (energy adds in the slots they share); **up to a week ahead**, today to today + 7, matching
  the projection, and a boost past the projection's horizon is stored but counts only once its slots are inside it (one across the
  end counts the part inside). `BatteryControlService` remembers the boosts each pass plans with (`NoteUsageBoostsAsync`) so that
  cancelling the only boost that was there when the app started is still seen as a change. `AutoPlanService.BuildSlotsWithCar` adds each boost's energy to the slots it covers, evenly over
  the time (`UsageBoost.KwhBetween`, so one already under way counts only what is left of it from now), divided by
  `AutoPlanner.LoadMargin` as the car's is so the planned use holds exactly the boost's kWh, and records it in
  `AutoSlot.BoostKwh` (and the boost's whole size in `BoostTotalKwh`). **Both** the plan the controller follows and the
  projection include it (unlike the expected car charging, which is the projection's alone), whether or not there is an Auto
  zone; but only Auto (a drawn zone, or the gaps under the outside-zones default) can act on it: elsewhere the slot's rule fixes the action, so the boost changes the
  predicted use and nothing else (the modal says so). Unlike the car it does not hold the battery. The planner's reasons name it
  where it is why charge is bought or kept (since 2026-12-14 in the owner's words, "planned usage", see the next bullet: "Charging at 7.6p for your 6 kWh of planned usage at 16:00, when power costs 35.6p",
  "Keeping charge for your 6 kWh of planned usage at 16:00, when power costs 35.6p", "Self-use: the battery covers the house and your 6
  kWh of planned usage"; before then "your 6 kWh boost", from `AutoPlanner.BoostWord`, now removed). A charge or hold names a boost only if it starts within 24 hours
  (`BoostReasonHorizon`) and power then costs at least what it does now; it is a proximity rule, not a counterfactual, so
  a charge that would have happened anyway can still cite a boost the next evening. **At the real Intelligent Octopus Go
  prices the boost rarely changes what is bought**: the plan fills the battery overnight with or without it (to sell in the
  evening at 12p, as the owner's rules do), and it did not export at midday even without one; what changes is the battery
  covering the boost instead of a later export. **On Intelligent Go's one day rate it does not hold charge for a boost** (changed
  2026-12-03: before, a hold at about 35% at noon was a rounding tie; keeping a kWh for 16:00 saves what using it at noon does when
  power costs 35.6p either way, `AtTheRealPrices_ABoostWhenPowerCostsTheSameAllDay_*`). It holds, or charges, only when power costs
  more at the boost than before it: `BeforeADearerPeak_ABoostMakesThePlanKeepCharge_AndSaysSo` (33p then 35.6p: a hold) and the
  7.6p-night charge tests. `VppEventPlanner` takes the boosts in `VppBatteryFacts.Boosts`: one inside
  an event adds its energy there to what the event needs (`EventEnergyKwh`, so `RequiredAtStartPercent` and the reserve and
  hold levels rise), one in the lead-up adds to what the house draws from the battery before it (the reserve, not the hold
  level, since a stopped battery feeds the house nothing); the chart's reserve line follows. `BatteryControlService`
  listens to `SettingsUpdated`, compares `UsageBoosts.Key` of the current boosts with the last, and only when they differ forces
  the Auto plan and the projection to be remade at once (`_forceAutoPlan`, `_forceProjection`), so adding a boost shows within
  seconds and an unrelated settings change does nothing. Published per hour as `boostKwh` (inside `loadKwh`,
  `BatteryProjectionPointDto`). Tests: `UsageBoostTests` (including the controller re-planning). The frontend is in
  [Frontend/README.md](Frontend/README.md) ("Planned usage", called "Usage boosts" until 2026-12-14). Not seen with a real inverter or house; replayed only against a
  stub API in the browser.
- **The usage boost is "planned usage", and may have a name** (owner, 2026-12-14: they are "not really boosts", they are planned usage;
  backend built and tested with fakes, **not deployed**; the page is a separate change). User-facing, the usage kind is **planned usage**;
  the action kinds stay **battery boosts**, and the code, the setting's key (`battery.usageBoosts`) and the decision cause `boost` keep their
  names (no migration). Stored shape: a usage entry gains an optional **`name`**: trimmed, empty or white space means none, **at most 20
  characters, counted as a person counts them (code points, so an emoji is one)**. Existing entries without one are unchanged. The page also
  lets the owner enter "2 kW for 1 hour" or "4 kWh over 2 hours", but it converts both to `kwh` + `start`/`end` before saving, so the app and
  Functions know nothing of kW.
  - **One rule for the name**: [UsageBoostName.Normalize](Backend/App/Shared/UsageBoostName.cs) (in `Shared`, linked into Functions). **A longer
    name is cut to 20, not refused** (the brief for this change, 2026-12-14), so a save never fails over it; the cut drops trailing spaces and never
    splits an emoji. The Functions app does it on `SetDeviceSettings` (`UsageBoostRetention.NormalizeNames`, beside `DropEnded`; GET does not
    rewrite names), and `UsageBoosts.Current` applies it again so an older Functions app or another client cannot put a long or blank name
    into a reason. The names are on every kind of entry, but only the usage kind reads one. `UsageBoostDto.Name` is in **both** DTO copies
    (a missing one in the Functions copy would drop it on every save); `UsageBoost.Name` is the app's. `UsageBoosts.Key` includes the name,
    so a rename re-plans at once.
  - **Plan reasons** (`AutoPlanner.UsageText`): a named one is its name, the time, then its size, an unnamed one says planned usage. Examples,
    as pinned by `UsageBoostTests`: "Charging at 7.6p for Oven at 16:00 (6 kWh), when power costs 35.6p"; "Charging at 7.6p for your 2.5 kWh of
    planned usage at 16:00, when power costs 35.6p"; "Keeping charge for Oven at 16:00 (6 kWh), when power costs 35.6p"; "Self-use: the battery
    covers the house and Oven (4 kWh)" or "... and your 4 kWh of planned usage". Several in the first slot a reason refers to: two or three named,
    "Kettle and Oven at 16:00 (8 kWh)" / "Iron, Kettle and Oven ..." (alphabetical, so the order never depends on how they were saved); more, "Item 1,
    Item 2 and 3 more"; some without a name, "Oven and 1 other planned usage at 16:00 (6 kWh)"; none named, "your 6 kWh of planned usage".
    The slot carries `AutoSlot.BoostParts` (each usage's name and whole size) beside `BoostTotalKwh`. The reason names the usages in the slot a
    charge or hold looks ahead to, not every one in the plan. Action-boost reasons ("your battery boost until 12:00") are unchanged, and so is
    the VPP planner (it counts the energy only; it has no wording about them).
  - **No plan or projection field was added**: the page reads names from the device settings it already loads (checked: nothing in
    `BatteryPlanDto` or the projection points needs one, and the hourly `boostKwh` is unchanged).
  - **Deploy order: Functions first** (its DTO copy and the cut; an older one drops `name` on save), then the app, then the website.
    Tests: `UsageBoostTests` (names, wording, the cut, the key), `UsageBoostLifecycleTests` (a name through the Functions DTO copy, JSON and
    `NormalizeNames`; the Functions entry points themselves, `SetDeviceSettings`, are not unit-tested, since `Backend/Tests` links only the DTO copy and
    `UsageBoostRetention`). **Unproven:** a real save through the deployed Functions app.
- **Battery boosts: the usage boost and the action boosts are one feature** (owner, 2026-12-02: "these should be merged with the boosts"; the action
  kinds are built, **not yet deployed or tried on a real inverter**: tested with fakes only, and the page seen against a stub API at 375x812 and
  desktop size). The one list `battery.usageBoosts` (above) holds every kind, each entry with an optional **`kind`**: `usage` (the default: **a
  missing kind is usage, so every boost saved before kinds keeps working**) or one of the **action kinds** `charge`, `hold`, `discharge`, `noExport`, which
  take over the battery between `start` and `end`. Action entries add `targetPercent?` and `created`; they use no `kwh`. The setting's name stays
  `usageBoosts` (renaming would have broken the deploy order for no gain): no migration, no second read path. The Functions app drops finished ones of
  **any** kind in the same `UsageBoostRetention` call (since 2026-12-15 a year after they end, not at once: see the `level` kind below); its `UsageBoostDto` copy must know `kind`, `targetPercent`, `created` and, since 2026-12-15, `chargeUp`, `dischargeDown`, `hold` and `noExport` or a save drops them.
  The code calls the action kinds "overrides" (their first name): [Overrides/BatteryOverrides.cs](Backend/App/Services/Energy/Overrides/BatteryOverrides.cs)
  (pure: reading the list's action entries, which is in force, reasons) and [BatteryOverrideRules.cs](Backend/App/Services/Energy/Overrides/BatteryOverrideRules.cs)
  (what each kind asks of the battery). `UsageBoosts.Current` reads only the usage entries, `BatteryOverrides.Current` only the action ones. **Wording:**
  the page and the app's reasons say "battery boost" ("Charging now: your battery boost until 12:00"), so it is not confused with the heating page's
  boosts; the decision cause is `boost`.
  - **Overlaps.** *Usage boosts may overlap anything* (each other, any action boost) and add up in the slots they share, as before. *Action boosts cannot conflict
    with each other in the same time, and the **newest wins**, it is not refused* (decision, 2026-12-02: a quick tap should just work, and the page says what it
    did): charge, hold and discharge are alternatives; "don't export" goes with charge and hold but not with discharge; two of a kind conflict. When one is
    added the page trims, splits or drops the older one and says so (`addOverride`: "Hold until 16:00 pauses for this, then carries on", "… ends when this
    starts", "… is replaced") and stamps the new one `created` now (an edit counts as new). The app resolves any leftover conflict itself by `created`
    (`BatteryOverrides.At`), so two devices cannot leave it ambiguous.
  - **What each action kind does.** *Charge now*: force charge up to `targetPercent` (default 100); at the level it falls back to self-use (or the car stop),
    and is not started again until 2% below it, as a zone is not. With no charge reading it never starts a charge (as a zone does not) but keeps one
    already running. *Hold*: `Stopped`. *Discharge now*: force discharge down to `targetPercent` (default the inverter's `minDischargePercent`, else 20); never
    blind and never into the car. *Don't export*: whatever else decided stands, minus `ForceDischarging` and `FeedInPriority` (both become self-use, or
    `Stopped` while the car charges): no battery energy to the grid and no feed-in first. Solar surplus the battery cannot take still exports.
  - **Priority.** `SetBatteryState` applies an action boost *after* the zone, Auto and VPP decisions and *before* `BatteryWriteGuard.Assess`, so it beats all three
    (and the "default behaviour" outside zones, which is a zone-layer decision), and the inverter guard judges its command like any other
    (`AnInverterThatRevertsAnOverridesCommand_IsStillHeldBack_ByTheWriteGuard`). The **car-charging stop** yields only to *Charge now* below its level (as a
    zone charge already did); *Hold*, *Discharge* and *Don't export* keep it. `SetMaxChargeCurrentHeadroom` is untouched.
  - **Decision for a VPP export event: the action boost wins** (the owner's suggestion, taken). A hold, charge or "don't export" over an event means the
    battery does not export into it and the event earns nothing for that time (the plan does not count it either: `IsVppExport` is cleared in those slots, so
    the projection's hour is not marked VPP); a *discharge* boost still exports into it. The decision record says what it replaced ("Holding now: your battery
    boost until 18:00 (instead of the VPP export event at 16:00)"), the app logs a warning once per event and boost, and the page warns **before** saving (a
    confirm on the quick actions, a note in the editor) and in the banner. A *usage* boost never conflicts with an event: it is extra use, counted as house draw.
  - **Decisions.** Recorded with cause `boost`, and when an action boost **starts, changes or ends**, not only when the commanded state changes
    (`_overrideDecisionKey`; the key holds the kind, end and level, so editing a running one records the new reason), so a "don't export" over self-use, or a
    cancel that changes nothing, still gets its row on the strip, with no write to the inverter.
  - **The plan follows.** `AutoPlanService.BuildSlotsWithCar` reads the action entries from the settings (`ReadOverridesAsync`, beside the usage boosts) and fixes each
    slot's rule by *instant*, not by wall-clock minute like zones: `SlotRule.OwnerOverride(inner, noExport, label, byMode)` (`HoldOnly` is new; charge and discharge
    reuse `ChargeTo` and `ExportTo`), which `AutoPlanner.Allowed` honours over a VPP export slot, and `Explain` names. Slots are **cut at each boost's start and
    end**, so a 12:37-14:07 hold is exact in the plan and the projection. `RuleAt` and the zone branches are not touched. The what-if's "no export" rewrites a
    discharge boost to self-use (`ProjectionScenario.WithoutExport`). Known imprecision: like a charge zone, the plan can run one slot's charge past a charge
    boost's level (the controller itself stops at it).
  - **Re-planning at once.** The `SettingsUpdated` handler compares the usage-boost key *and* the action-boost key (`BatteryOverrides.Key`), forces the Auto plan and the
    projection, and runs a pass; a wake-up is scheduled at the next start or end of any action boost (`ScheduleOverrideWake`, 1 s after) and forces both plans too.
    Unreadable settings mean no boosts, never an exception out of the pass. Pinned through the real `AutoPlanService` for the live plan, the projection and the what-if.
  - **Page: one button and one dialog (owner, 2026-12-14: usage entries are not boosts but *planned usage*, and "these belong in one button and one dialog"; built on branch `claude/planned-usage-frontend-2f9660`, not deployed, seen only against a stub API).**
    The page's one control, [BatteryPlanButton.vue](Frontend/src/components/BatteryPlanButton.vue), sits in the battery page's existing date row (owner, 2026-12-02: "too many options on the screen ... a single boost button
    that doesn't cause any more vertical space"), so the page is no taller than with no such UI (46.78px at 320, 375 and 1280). It shows the first thing in force or waiting, of either kind ("Oven 18:00", "Hold until 16:00"), "+N" for the rest, "Plan" when nothing is set,
    dashed when only waiting, an orange "!" when a battery action would replace an export event; on a phone just the icon and a count, with the tooltip holding all of it. It opens
    [BatteryPlanModal.vue](Frontend/src/components/BatteryPlanModal.vue), titled "Planned usage and battery actions": planned usage first (an optional name of up to 20 characters, "Power for a time" (kW and a duration) or "Energy over a time" (kWh and a duration),
    a day and a start), then the battery actions (the quick ones: charge for an hour, hold until, no export today, which ask before replacing an export event; and a form for any of the four kinds including discharge), then **one list** of everything set, each row marked
    with its kind, with edit (in place) and cancel and the per-entry export-event warning. Planned usage is stored as `kwh`, `start`, `end` and a new optional **`name`** (trimmed, at most 20, empty means none; `usage` entries with no name keep working, and an old one
    opens as "Energy over a time"). **The dialog saves the whole list through `changeBoosts`**, so a battery action's save keeps every planned usage's `name`. **Deploy Functions first:** its `UsageBoostDto` copy must know `name`. The chart labels each planned usage
    ("Oven 2 kWh") above its band and the 7-day outlook's hour tooltip names them. **No user-facing string on the page says "boost" any more** (the decision strip says "Action", its tooltip "(your battery action)"); the stored key `usageBoosts`, every `kind` value, the decision
    cause `boost` and the code's names are unchanged. **Direction arrows (owner, 2026-12-14):** an action that raises the charge (charge) gets an up arrow after its label and one that lowers it (discharge) a down arrow, everywhere it is named (the button, the list rows, the quick buttons, the form's kinds, the chart's pills); `chargeDirection` in `utils/batteryOverrides.js` holds the mapping. **Not changed, and not the page's to change:** the app's own decision reasons ("Holding now: your battery boost until 16:00"), shown in the decision tooltip, still say "boost" until the NetDaemon side is reworded.
    See [Frontend/README.md](Frontend/README.md) ("Planned usage and battery actions").
  - **Known limit: a stale tab can undo a boost.** `changeBoosts` fetches the settings afresh before it merges, so adding, editing or cancelling a boost is safe; but every
    *other* save in `useDeviceSettings` (boiler path, car windows, device rules...) merges into the copy that tab holds and does not refetch, so a tab left open since
    before a boost was set or cancelled can bring a cancelled one back, or drop a new one, the next time it saves something else. Action boosts move the inverter,
    so a follow-up should make every `save*` refetch first (or the Functions app merge the list itself). The page reloads the settings on `device-settings-changed`,
    which narrows the window a lot.
  - **Not built / not done:** no "Discharge now" quick action (it is in the editor: exporting is a deliberate choice); not seen on a real inverter; an action boost
    ending at a boundary is acted on up to ~1 s late (the wake-up delay).
  - **The `level` kind: one battery action with a target and four flags (owner, 2026-12-15; backend built and tested with fakes, **not deployed**, never run on
    a real inverter; the page is a separate session's work).** Entry `{ id, kind: "level", start, end, created, targetPercent, chargeUp, dischargeDown, hold,
    noExport, name? }`; the four flags are `bool?` in **both** `UsageBoostDto` copies (**missing means false**); at least one must be set, and `targetPercent` is
    required unless the only flags are `hold` and/or `noExport` (an entry that cannot act is skipped by `BatteryOverrides.Current`, never an exception). The four
    older kinds are **not** converted to levels: they keep their own code path and wording ("your battery boost") exactly as before; the two models differ in
    one place, below. What a level does at target T and charge S, with the 2% hysteresis as the charge kind has ([BatteryOverrideRules.ApplyLevel](Backend/App/Services/Energy/Overrides/BatteryOverrideRules.cs)):
    - `chargeUp` and S < T: force charge to T (latched: after reaching T it is not started again until 2% below). It wins over the car-charging stop, like the charge kind.
    - `dischargeDown` and S > T: force discharge down to T (latched the same way; never into the car: with the car charging the battery is stopped). **With
      `noExport` too: no force discharge, self-use**, so the house uses the battery. It is not stopped at T unless `hold` is set: below T the zones' and plan's
      decision stands again. (The owner's wording, "down to T", was read this way: self-use cannot be stopped at a level except by a hold.)
    - `hold`: with neither direction, Stopped whatever the charge (the old hold). With `chargeUp` alone, Stopped once S is at or within 0.5 of T (so it does not
      drop below T; above T it runs normally until it falls to T); with `dischargeDown` alone, symmetrically at T or just under it; with both, Stopped from either
      side once at T.
    - Otherwise **whatever the zones, the Auto plan and the VPP plan decided stands**. That is the other difference: the charge kind, once at its level, forces
      self-use over everything, a level does not.
    - `noExport` then filters the result: no `ForceDischarging` and no `FeedInPriority`, self-use instead (Stopped while the car charges).
    - **A VPP export event** still exports over a level only if the entry has `dischargeDown` without `noExport` (`BatteryOverride.KeepsVppExport`); any other level wins,
      with the same decision wording and warning as a hold or charge over an event ("... (instead of the VPP export event at 12:00)"), the plan does not count the
      event in those slots, and the car pause treats it as a boost stopping the export (`BatteryOverrideEffect.StopsVppExport`). `Apply` is told an event is running
      (`vppExportEvent`, from the VPP plan's Discharge).
    - **Conflicts:** any two overlapping actions, old or new, conflict and the newest `created` wins (`BatteryOverrides.At`): a level stands alone, so a newer level
      replaces an older hold, no-export and charge, and a newer old-kind entry replaces an older level. Among old kinds only the old rules apply (a no-export still
      goes with a hold or charge): **this is a change from "no-export goes with everything but discharge" only for a pair that includes a level.**
    - **Decision reasons** (cause stays `boost`): "Charging to 80%: your battery action until 19:00", "Discharging to 30%: ...", "Using the battery down to 30% with no export: ...",
      "Holding at 80%: ..." (a hold-only entry says "Holding: ...", a no-export-only one "No battery export: ..."). A level that is in force but leaves the zones' decision as it
      was adds no reason of its own until it starts, changes or ends.
    - **Planner:** `SlotRule.Level(TargetKwh, ChargeUp, DischargeDown, Hold, Underlying)` as the `Inner` of `SlotRule.OwnerOverride` (a hold-only level is the old
      `HoldOnly`, a no-export-only level the old don't-export, with `Underlying` kept): charge allowed only below T when `chargeUp`, export only above T when `dischargeDown`
      (the override's no-export turns it into self-use), hold per the flags, otherwise the rule the zones give. Slots are cut at the entry's start and end as before,
      and the rule is decided by the charge in the DP, with a 0.05 kWh tolerance around T (the plan's steps are 0.1 kWh, so a plan can run one slot past T, as it can for
      a charge zone). The what-if's no-export sets the override's own no-export and strips the underlying rule's export (`ProjectionScenario.WithoutExport`), so the level keeps its
      hold and charge and its discharge becomes self-use. The plan's reasons name the level where it decides. **A level that charges, discharges or holds is never a "free
      slot"** (`IsFreeSlot`, soc-independent, so also inside its band): the soft-target dip, the Happy Hour and Power Up filters, the aim caps and the morning self-use rule leave
      it alone, as they leave a charge or discharge action alone. (A first version widened `IsFreeSlot` to a level over a free rule; that let a Happy Hour filter remove
      a level's discharge and a soft-target dip draw under the level, so it was narrowed.)
    - **The Auto plan's echo does not bypass the 2% latch.** The plan is made with the level in it, so just inside the band (reached, not yet 2% off) it still says charge
      below T or export above it. `ApplyLevel` is told the state came from the Auto plan (`autoPlanDecided`, true when `GetAutoSlotAsync` gave a slot) and replaces such a
      force state in the level's own direction with self-use (Stopped while the car charges); a manual zone's own charge or export stands. A VPP discharge is not an echo.
    - **Things that differ from the older kinds, on purpose:** old kinds were not converted to levels and keep their wording ("your battery boost"); a level at T does not force
      self-use over everything as the charge kind does (whatever the zones, plan and VPP decided stands); a level `dischargeDown` over a VPP export event keeps exporting
      below T (the old `discharge` kind stops at its floor); three overlapping entries are not strictly "newest wins" when an old hold, a level and a newer old no-export meet
      (the level is older than the no-export, so it is dropped entirely and the old rules give hold plus no-export; a level wins only if it is newer than every old-kind entry in force); the 12-hour wake stretches were added by this work, since
      one timer for a wait of months is unsafe, there was never an ahead-limit in code to remove.
    - **A year ahead, a year of history (owner, 2026-12-15):** nothing in the app or the Functions app limits how far ahead an entry may start (there was no such limit in
      code, only the page's: checked 2026-12-15); the planner counts one only once its slots are inside its horizon (`BuildSlots` stops at the horizon: 8 days for the
      projection), the controller only while it is in force. A boundary more than 12 hours away is waited for in 12-hour stretches (`ScheduleOverrideWake`,
      `MaxOverrideWake`): no timer is set for 200 days. `UsageBoostRetention.DropEnded` is now **`DropExpired`**: **every kind is kept until 365 days after its end and then
      dropped** (on every save and every GET, as before; an entry whose times cannot be read is still dropped, its age being unknown). So **the stored list now holds up to a
      year of ended entries: every reader must ignore ended ones itself.** The app's readers do (`UsageBoosts.Current`, `BatteryOverrides.Current`, the VPP planner through the
      former; checked, 2026-12-15); the page's must too. This is a change from "a finished boost disappears by itself, no history" above.
    - **Deploy order:** Functions first (both DTOs must know the four fields or a save drops them, and the retention must be the new one before the page keeps history),
      then the NetDaemon app (an older app skips a `level` entry as an unknown kind), then the website. Tests: `BatteryOverrideTests` (the `level` cases from "The level
      battery action" down, retention at 364 and 366 days, an entry 200 days ahead, VPP, car); mutation checks (hysteresis removed, VPP rule loosened) made them fail.
- **The car charger is locked for a VPP export event** (owner, 2026-12-03, after an Octopus dispatch covered a whole event, HOME-ASSISTANT.md
  gotcha 53; **changed 2026-12-15 from switching charging off to locking the charger**; built, tested with fakes, **not deployed, never run on the real charger**: no test
  toggled it). The name `VppCarPause` stayed. [VppCarPause.cs](Backend/App/Services/Energy/Vpp/VppCarPause.cs):
  the pure `VppCarPause.Decide` (every rule, in `CarPauseTests`) and `CarChargerVppPause`, which runs it on **every `SetBatteryState` pass** (after the VPP plan
  and the boosts are known, so a lock is always lifted whatever else the pass does; it awaits only the decision, the lock command goes unawaited, and a failure
  there leaves the car charging). Commands go through `ICarChargerControl.SetLockAsync` (`HypervoltPro3`, `IConfirmedServiceCaller`: confirmed, never retried, paced
  like other switches) and are judged by **reading the lock back 30 s later** (`VppCarPause.Settle`, a pass is scheduled for it), not by the status code.
  - **Why a lock, not the charging switch** (owner's decision, 2026-12-15): in Super Eco the Hypervolt turns `switch.hypervolt_charging` back on by itself within seconds of
    seeing an export (gotcha 59: seen 2026-12-04 with the switch off beforehand), so a charger switched off does not stay off and the export goes into the car anyway. And
    since the dispatch ended at 05:40 on 2026-12-15 that switch had been off with the car plugged in on Super Eco, which the old rule ("the switch reads on") treated as
    "nothing to pause". The lock is `switch.hypervolt_lock_state` (on is locked; it exists and had read off, unchanged, for the 10 days before; read from the recorder).
    **The lock is used for both windows, a VPP export event and a joined Power Down** (see the Power Down section), since the same Super Eco problem applies to both.
  - **Lock** when a window is running (an export event: the VPP plan says Discharge), the setting is on, the house has a lock entity, the lock reads **off**, the car is
    plugged in (`IsPluggedIn ?? LastKnownIsPluggedIn`) or already drawing current, **whatever `switch.hypervolt_charging` reads**, and for an event the battery is above the event's
    floor + 2% and no hold/charge/"don't export" boost is in force. **What changed from the switch version:** "the car is drawing current **or** an Octopus dispatch covers now"
    became "plugged in or drawing current" (a plugged-in Super Eco car starts from the export with no dispatch and no current yet); the other two conditions are unchanged. A charger
    already locked by someone else is never touched (and never unlocked), and is not counted as proof. **Unlock** when a record exists and any of that stops holding: the window ended or was
    cancelled, the setting went off, a boost started, or the app restarted after the end. `car-pause.json` in the cache folder is the record (`via`: lock, window, entity,
    re-asserts): **only what the record says the app locked is unlocked**, and it survives a restart.
  - **What was removed with the switch** (reasoned, not just dropped): the dispatch-aware "don't switch on between dispatches" resume (`InDispatch`, `chargeWanted`), because
    unlocking starts no charge (Octopus and the charge mode decide that), so there is nothing to guard; the check that the switch reads "on" before pausing; and the "forget an
    unreadable charger after 30 minutes" release, because a charger left **locked** stops the owner charging at all (the old one was merely off). An unreadable lock after a window now
    keeps the record, tries every minute, warns once ("may still be locked") and unlocks as soon as it reads. **Kept:** the 30 s settling time, the three tries to unlock then an
    error ("needs unlocking by hand"), the pause for a window that began under a boost being refused, the stale charger reading as null (a lock that cannot be read back is not
    claimed), and `GaveUp`.
  - **Unlocked during the window** (a person in the Hypervolt app, or anything else): locked once more, then left alone for the window (`GaveUp`), and **a charger the app has given up on is not
    unlocked at the end** (it is no longer the app's). `IsPauseConfirmed` is then false.
  - **Records from before the lock** (`via` missing, which reads as the charging switch) are put back **the old way, once**: nothing while their window still runs (no lock is
    sent over them and nothing is re-asserted), then after it the charging switch goes back on only if a dispatch covers now or the charge was not Octopus's, else the charger is left off
    (as the Hypervolt leaves it between dispatches); only then does a new window get its lock. `ICarChargerControl.SetSwitchAsync` and `IsSwitchOn` stay for that and for the
    solar soak (`CarSolarSoak` switches charging on to take wasted solar); `carCharger.chargerSwitchId` is therefore still used, by the soak.
  - **Setting** `carCharger.pauseForVpp` (`bool?`, null = on) and the new `carCharger.chargerLockId` (`string?`; unset means `switch.hypervolt_lock_state` **only if
    Home Assistant has that entity**, else the house has nothing to pause and nothing happens), both in both `DeviceSettingsDto` copies. The owner's own settings
    were the only ones read; **Kevin's house is unverified** (whether it has a Hypervolt, or a lock under another name). Page: a checkbox "Pause car charging
    during VPP events" beside "Expected car charging", and "Charger lock" (new) beside "Charger on/off switch" in battery setup → Car charger. A `lock.*` entity also works
    (`lock.lock` / `lock.unlock`).
  - **Unproven** (nothing has locked a real charger): that a locked Hypervolt stops Super Eco following an export; that a lock stops a charge **already running** (the VPP case
    with the car mid-charge: the old pause turned charging off, this only locks); whether Octopus minds a locked charger in a dispatch (it may fail to start one: the lock is
    held only for the window, but a dispatch inside a window is possible); what the charger does on unlock (does it start charging by itself?); how long the cloud takes to
    show the lock (30 s is assumed). Try it with `tools/ha/charger-lock-test.cjs` (a dry run unless `--apply`, never run) with the owner watching.
  - **The plan follows**: `AutoPlanRequest.PauseCarForVpp` (true when the setting is on and a charger lock exists) makes `BuildSlotsWithCar` plan an event slot car-free
    (`AutoSlot.CarPaused`, `CarCharging` false, expected-charging energy not drawn there), so the plan and projection export in it; the price stays the dispatch's
    cheap one (Octopus bills a dispatch window cheap whether or not the car draws: **unproven for a paused window**). The plan's reason says "with the car's charging
    paused for it", and the controller's decision reason ends "(the car's charging is paused for the event)". With the pause off a car-covered event slot holds and its
    reason says the car is why.
  - **Deploy order: Functions first** (all three `CarChargerSettingsDto` fields, `pauseForVpp`, `pauseForPowerDown` and `chargerLockId`, or a save drops them), then the NetDaemon app on each house, then the website.
- **"What if?" scenarios** (owner, 2026-12-02; built, not yet deployed; **run end to end on 2026-12-02 in LocalEnv**: a
  slider in the web page, the local Functions app on Azurite and the SignalR emulator, and the real NetDaemon app on the
  real devices behind the guard, which planned the week with the changed inputs in 10–16 ms in a Release build and answered
  through the Functions app to the page, which drew it; each request is logged by the app as "What-if … asked for by the
  page" / "planned N slots … in N ms" / "answered (ok); result posted"; the guard saw no command from it): the battery page's "What if?" panel re-plans the 7 days with use ×0.5–2, solar ×0–1.5 and/or export off, and
  draws that in place of the live prediction. The planner is C# and cannot run in the browser, so the page asks the app:
  `POST battery-scenario` (Functions; checks the ranges, returns `{ requestId }`) relays `battery-scenario-request` over
  SignalR, [BatteryScenarioService](Backend/App/Services/Energy/Auto/BatteryScenarioService.cs) (started from `EnergyApp`,
  so it shares the controller's `AutoPlanService`) answers through `POST battery-scenario/result`, which relays
  `battery-scenario-result` with the same hourly `projection` points as `battery-plan`. Nothing is stored. The page matches
  the answer by `requestId` and says "The house app did not answer" after 20 s. **It cannot disturb the battery:**
  `AutoPlanService.GetScenarioProjectionAsync` plans from a copy of the controller's last projection request, scales the slots
  after they are built ([ProjectionScenario](Backend/App/Services/Energy/Auto/ProjectionScenario.cs)), and never sets `Latest`,
  `LatestProjection` or the intervals (`AScenario_NeverTouchesTheLiveProjectionOrPlan`); the shared lock is held only while
  the slots are built, and planning runs outside it. One at a time (an overlapping request is refused with `retry`), at
  least 3 s apart, and only from a request under 30 minutes old; every refusal is still answered, with a reason. **"No
  export" is the inverter's export limit set to 0, not a price:** forced exports (a VPP event, an export zone) are rewritten
  too (`IsVppExport` off, `ExportTo` → `SelfUseOnly`), because the planner's Export action against a closed grid would clip
  the solar surplus instead of storing it and still call the hour a "VPP export event" (`NoExport_AMiddayVppEventWith…`).
  With the grid closed, "feed-in" and "export" hours are simulated exactly as self-use, so the plan's labels are renamed
  to self-use (`ProjectionScenario.Relabel`; a feed-in start is also taken as self-use, or the planner's cost for changing
  action keeps every hour "feed-in": "Sending solar to the grid first" with no grid; `NoExport_NeverLabels…`).
  The owner's expected car charging stays in a what-if, unscaled: "use" scales the house only (`Apply(slots, carKwh)` takes
  the car's energy out of each slot's use first, and the result keeps `carKwh`).
  Not changed by a scenario: prices, Octopus dispatches, the starting charge and the 1.1× use margin. The day charts'
  VPP bands and the planned-VPP lines still come from the real events while a no-export what-if is shown. Tests:
  `BatteryScenarioTests`, `scenario.test.js`. The DTO is [BatteryScenarioDto.cs](Backend/App/Shared/Energy/BatteryScenarioDto.cs),
  linked into Functions (it re-checks the ranges). Frontend: see [Frontend/README.md](Frontend/README.md) ("What if?").
- **Tariff what-if** (owner, 2026-12-02; built, not deployed; the real NetDaemon host was **not** run: see "How it was checked" below):
  the battery page's "Tariff what-if" panel prices a past month on other Octopus tariffs with the same use, next to what the house paid. Same
  route as the What if? sliders: `POST tariff-whatif` (Functions checks it, relays `tariff-whatif-request`),
  [TariffWhatIfService](Backend/App/Services/Energy/Tariffs/TariffWhatIfService.cs) answers with several `tariff-whatif-result` messages through
  `POST tariff-whatif/result` (the first as soon as the repriced figures are known, then one per tariff as its battery plan finishes, the last with
  `final`; each carries everything so far), and nothing is stored. It reads only: the month's stored hourly history, Octopus's **public** product
  and rate endpoints (never the account API or the owner's key), and Home Assistant's Octopus entities for the house's tariff code. It sends nothing to
  Home Assistant or the inverter. One at a time, at least 5 s apart. Planning runs on a thread of its own, one tariff at a time (one core at most); it asks for the lowest
    priority, which Linux, where the add-on runs, may ignore, and its effect on the controller on the house's host has not been measured.
  - **Region** is the last letter of the house's tariff code (`TariffRegion`), read from the `tariff_code`/`tariff` attribute of the Octopus
    integration's entities (`DetectTariffCodes`); the page can override it. The code also marks which row is "Your tariff" (`TariffCatalog.FamilyOf`).
  - **Which tariffs are compared is the request's choice (owner, 2026-12-02: "doesn't seem to allow changing import tariffs for me"; built, not deployed).**
    Until then the page offered only month, export and region: the seven rows below were fixed, and `TariffCatalog.Choose` picked each one's Octopus product
    itself, so there was nowhere to choose an import tariff. The request now carries an optional `tariffs` (family ids, `TariffWhatIfRequestDto.KnownTariffIds`:
    `iog go flux agile cosy tracker flexible`; null or empty means all seven, which is what an older page sends). The Functions app rejects an unknown or repeated id
    with 400 and relays the list (written out by hand, so a field left off the relay is dropped silently). The service filters **after** `Choose`, so a chosen
    tariff Octopus cannot supply (Tracker) still comes back as an unavailable row with its reason, and **always adds the house's own tariff** when it is one of the
    rows, chosen or not, because every saving, the standing charge added to what was paid and the repricing check are measured on it (a note says when it did).
    The ids are a copy in the DTO because Functions cannot see the catalog; `TheIdsTheFunctionsAppChecksAgainst_AreTheCatalogsOwn_InTheOrderOfTheTable` pins them.
    **Not offered:** choosing a product *within* a family (variable versus 12-month fixed: Go and Cosy have 12M Fixed versions, Intelligent Go's is fixed, and
    the Go Max variant is deliberately excluded) and tariffs outside the seven (Snug, Intelligent Flux, Octopus 12M Fixed, read from the product list on
    2026-12-02: each is a plain rate series the pricing could take, but each adds two rate lookups and a planning pass against the 90 s first-answer limit, Intelligent
    Flux has no export product of its own in that list, and none is verified). Adding one is a `Family` in `TariffCatalog` plus its id in the DTO and the page.
  - **Tariffs** are seven rows (`TariffCatalog`, all of them unless the request chooses): Intelligent Go, Go, Flux (paired with Flux export), Agile (with Agile Outgoing), Cosy, Tracker, Flexible, the
    rest with Outgoing Octopus (the flat variable export the house is on, 12p; the owner asked for "Outgoing Fixed", the current 12-month SEG product, which pays 4.1p, so it is a toggle) or, if asked, Outgoing Fixed. The products are those **available at the
    start of the month** (`/v1/products/?available_at=`), by code prefix and direction, variable before fixed, newest first; asking for today's versions
    priced November on tariffs that did not exist yet. A tariff with no product, no region, or rates that do not cover the whole month (or no standing
    charge) is shown **unavailable with the reason, never priced at 0p** (Tracker has no listed product at all as of 2026-12-02).
  - **Two figures per tariff.** *Repriced*: each half hour's **net** grid energy at that tariff's rates (the history is hourly and net: gross import and export
    are not stored, only costs integrated from them, so this is close, not exact), plus the standing charge for every day. *Planned*: the real solar and
    house use run through `AutoPlanner` for that tariff ([TariffReplay](Backend/App/Services/Energy/Tariffs/TariffReplay.cs)), re-planning every 6 hours with
    perfect knowledge of the next 48 hours (so it flatters the battery by a few percent), from 50% charge on every tariff, with the charge left at the end
    valued at what it would save at the cheapest import price. Savings are measured **against the house's own tariff in the same column**, so a planned saving is the tariff's,
    not the planner's against the owner's manual rules.
  - **Intelligent Go dispatches.** Octopus bills the whole house at the night rate whenever it smart-charges the car, and published rates do not contain
    those. When the house really is on Intelligent Go the repriced figure infers it from each hour's stored cost per kWh (`DispatchBilling.Observed`); without
    that it prices the hours the car charged in at the night rate. It assumes the house was on Intelligent Go all month (the page says so). Without the inference the
    repriced own-tariff row was £71.44 against £54.34 paid (+31%); with it £57.03 (+5%). **That +5% is not an independent error bar**: the row is partly derived from the bill it is
    compared with. What it does show is netting inside each hour plus the product version (7.9p night against the 7.6p paid). The independent figure is export, priced flat on both
    sides and untouched by the inference: £18.85 repriced against £20.39 paid, the netting alone (about 8%). The planned Intelligent Go row gets no dispatch benefit (the car is
    re-timed into the night window instead), which for this house comes to about the same cost.
  - **The car** is not stored. An hour over 3 kWh is taken to be the car (house use less 0.6 kWh); the page says the figure is estimated. Planned keeps its energy and
    charges it in each tariff's cheapest half hours of the same noon-to-noon window, at up to 7 kW, the battery held while it does, on every tariff; repriced
    leaves it where it was. Its cost is shown apart.
  - **Data quality** (`TariffMonth`): rows are keyed by local date and hour and placed in real time, so a clock change neither loses nor invents hours: 25 October 2026
    is 25 hours with 24 stored rows, so one real hour is reported missing; 29 March has 23 and none missing. Missing hours are counted, listed by day and left out of
    every figure alike (the replay keeps the battery's charge across a gap); never filled.
  - **Rates are cached** for months that are over, in `tariff-rates/` in the app's cache folder; a month still running is always fetched fresh. Octopus's API often
    answers **410** for a request that works a moment later (seen on ~1 in 5 calls, 2026-12-02), so 410, 429 and 5xx are retried. Some records have `valid_from: null`
    (Agile Outgoing's standing charge) and Flexible lists a rate per `payment_method` (direct debit is used).
  - **November 2026 for the house** (region F, Intelligent Go, the real service on the stored history and Octopus's live rates, run 2026-12-02): paid £54.34 (stored
    costs £36.05 plus £18.29 standing). Repriced on Intelligent Go £57.03 (+5%, see above). Agile's November rates (read from the API) were 25p to 95p with a median of 36.8p, so even
    its cheapest half hours for the car average about 31p: that row is real, not a fault. Planned: Intelligent Go £53.99, Go £70.82,
    Cosy £93.22, Flux £91.43, Flexible £153.74, Agile £190.14; Tracker unavailable. Whole run 18 s in Release on a dev PC (1.4-2.4 s per tariff after the first).
  - **How it was checked:** unit tests (`TariffRegionAndCatalogTests`, `TariffMonthPricingTests`, `TariffWhatIfServiceTests`: region lookup, clock changes, standing
    charges, a hand-checked replay day, client retries and paging, the service end to end with fakes); the opt-in `TariffReplayRun` (set `TARIFF_REPLAY_INPUT` from
    `tools/ha/energy-month.cjs`) runs the real service on a saved month against Octopus's live rates. The page was driven through the **local Functions app, the SignalR
    emulator and the Vite page** with `LocalEnv/tariff-whatif-standin.mjs` standing in for the house app (replaying messages recorded from the real service; since the
    tariff choice it keeps only the rows the request named plus the house's own, and prints the `tariffs` it received, which proved the field survives the page, the
    Functions validation and the relay: 3 of 7 ticked arrived as `iog,agile,tracker`; that run replayed messages recorded by `TariffReplayRun.RecordTheServicesMessages`
    on a made-up month and Octopus's live rates, so its figures are not the house's). That found
    that a `JsonElement` payload never reaches the page (SignalR does not write it as JSON): the Functions relay writes every field out by hand, like the others. The NetDaemon host
    itself was not run, because the Home Assistant token could not be copied into the worktree; run it on `LocalEnv/` before relying on this. What is proven instead of the host:
    `HandleAsync` against the SignalR message shape (answers, refusals when busy or too soon, a malformed message ignored) and `TariffWhatIfRegistration.AddTariffWhatIf` resolving the
    service from the registrations the battery services already have (`TheRegistrations_ResolveTheService…`, which matters because `EnergyApp` takes the service in its
    constructor, so an unresolvable one would stop the battery controller starting). `program.cs` itself was not run, so the shared registrations it supplies are assumed.
  - **Not modelled, listed on the page:** Intelligent Go's cap on smart-charging hours, Flux's battery requirement, tariff-specific eligibility, exit fees, 12-month fixed terms.
  - **Deploy order:** Functions first (it links `TariffWhatIfDto`), then the NetDaemon app on the house, then the frontend (a 404 reads as "The server does not have the tariff what-if yet").
- **The battery notices an inverter that ignores its commands** (2026-12-02, after the night of 1-2 December:
  HOME-ASSISTANT.md gotcha 40). [BatteryWriteGuard](Backend/App/Services/Energy/BatteryWriteGuard.cs) is asked on **every**
  pass of `SetBatteryState` with the state wanted and the state read. A command is judged only 30 s after it was sent (the
  inverter shows it for ~13 s before reverting it, so an earlier read proves nothing), and nothing is sent again for the
  same state before then. A revert is warned about once per outage ("The inverter reverted the battery mode: wanted X,
  reads Y", naming `Locked` if so), and the same command is held back 1 minute, doubling to 10; the back-off ends when a
  command holds or the wanted state changes, the outage only when one holds. A held-back send also skips the write, the
  decision record and the "Battery state changed" line. A wake-up pass is scheduled at the 30 s mark and when a back-off ends.
  It lives in the controller, not in `SolaxInverter`, because only the controller knows the wanted state on every pass.
  `select.solax_inverter_lock_state` (a fixed ID, `SolaxInverter.LockStateEntityId`) is watched too: `Locked` warns once and
  is published, with the revert state, as `inverter` on `battery-plan` (`InverterStatusDto`; null when fine), which the
  battery page shows as a warning. Tests: `InverterObedienceTests`.
- **The battery page names the place the weather forecast was for** (owner, 2026-12-10; built, tested with fakes, **not
  deployed, not seen with a real house**), so a wrong `zone.home` is obvious. [PlaceNames](Backend/App/Services/Energy/Auto/PlaceNames.cs)
  names the location Open-Meteo was asked about with the nearest town within 30 km from a list built into the app
  (`PlaceNames.List.cs`: 318 UK towns and world cities, so Home Assistant's Amsterdam default reads "Amsterdam"; remade by
  `node tools/places/make-place-list.cjs`, which sends only town names), and
  `BatteryPlanDto.Weather` publishes only that name, or with none the location to the nearest 0.1°. **Never publish or log
  anything finer: the page is readable with the house ID.** No reverse-geocoding service, on purpose: the location goes
  nowhere new and there are no service terms to follow (Open-Meteo, already used, documents name search only; docs read
  2026-12-10). The list's coordinates are GeoNames' (CC BY 4.0, read from geonames.org/about.html), got through Open-Meteo's
  name search. It is a nearest town centre, so a house between two towns may be named after either, two towns share the
  name Bangor, and outside the UK only large cities are known. A corrected location should show within about two hours
  (an hour's cache each in `LocationProvider` and the forecast; read from the code). Tests: `PlaceNamesTests`,
  `ProjectionTests`. **Deploy Functions first** (an older one drops `weather` and the page says "place not reported"),
  then the app on each house, then the website.
  - **Not closed by this:** the uploaded entity list includes every `sensor`'s state, the Sun integration's
    `sensor.sun_next_*` times among them, and `GET entities` returns it to anyone with the house ID (read from the code), so
    the home location can still be worked out to about a kilometre (gotcha 67).
- **Each day's prediction keeps the sunlight it was forecast from** (owner, 2026-12-10; built, tested with fakes, **not
  deployed, never written to real storage**). `OpenMeteoClient.LastFetch` is the read behind its cache (figures, when, and the
  location as sent, two decimals); the projection carries it (`AutoProjection.Sunlight`) and the day's snapshot stores the
  hours from a week before it was made to the end of the day (`ForecastSnapshots.SunlightFor`, `ForecastSunlightDto`), in the
  `SunlightJson` column. **The location stays in table storage**: no endpoint returns it, since the house ID is the only
  credential. It came from a bad week of solar forecasts on a house that could not be traced from what was stored; that
  house's `zone.home` turned out to be the default (central Amsterdam), very likely the cause (HOME-ASSISTANT.md
  gotcha 67). The shared DTO is linked into Functions: **deploy Functions first**,
  or that day's row is written without the sunlight and kept. Nothing yet warns of a default or missing location.
- **Forecast vs actual** (owner request, 2026-12-02; built, not deployed): the live projection is overwritten every
  15 minutes, so [ForecastSnapshots](Backend/App/Services/Energy/Auto/ForecastSnapshots.cs) (pure) keeps the prediction
  for each local day. `BatteryControlService.StoreForecastSnapshotsIfDue` runs after each projection refresh and uploads,
  never awaited by the control pass, **tomorrow's prediction from 22:00 local** (so all 24 hours of it are still to
  come: the **day-ahead** prediction) and **today's if none is stored yet** (an app restart, which stores only the hours
  after the projection's `MadeAt`: the hour already part gone is left out, since its energy is only what was left of
  it). The Functions app stores it in table `batteryforecastsnapshots` (**first write per house and day wins**, 60 days
  kept, `battery-forecast-snapshots`), so repeating after a restart is harmless and the app never has to GET. A day
  is marked stored only when the POST returned success; a failure waits 5 minutes. Chosen over the "each morning"
  the task suggested because a morning snapshot (or one at 00:05) loses the night, the cheap-rate hours that matter
  most for cost. The page (`useForecastRecap`, `utils/forecastVsActual.js`; see [Frontend/README.md](Frontend/README.md))
  draws it over the real bars on a **past** day and adds a summary. **The prediction differs from the real figures by
  design, and the page says so rather than adjusting:** it leaves out the car, it plans use at ×1.1, and its import and
  export are gross per slot while the history's `gridKwh` is net per hour (the comparison nets both per hour).
  Tests: `ForecastSnapshotTests` (London zone: BST, 23/25-hour days, partial hour), the three at the end of
  `ProjectionTests`, `forecastVsActual.test.js`. Seen rendered only against a made-up mock API at 375×812 and desktop
  size. **Deploy Functions first** (new endpoint and table; the shared DTO is in `BatteryDecisionDto.cs`), then the
  NetDaemon app (an older Functions app answers its POST with 404, so it retries every 5 minutes without harm), then
  the frontend (a 404 reads as "no prediction kept").
- **Self-tuning forecasts** (owner, 2026-12-02: "make the forecasts tune themselves from how wrong they have been"; built,
  not deployed, never run on a real house). The planner's hand-picked margins (use ×1.1, solar ×1.0) are now **factors** that
  [ForecastTuning](Backend/App/Services/Energy/Auto/ForecastTuning.cs) (pure, `ForecastTuningTests`) works out from the last
  28 days, and [ForecastTuningService](Backend/App/Services/Energy/Auto/ForecastTuningService.cs) keeps in `forecast-tuning.json`
  in the local cache folder (so `/data` on the add-on). **Measure:** from 22:00 each evening the app stores tomorrow's *raw*
  hourly forecasts (`GetRawDayForecastAsync`: no factor, no car, no usage boost: measuring the snapshot's `LoadKwh`/`SolarKwh`
  instead would chase its own tuning); the morning after the day (from 01:00, so its last hour is in the history; a day whose
  history cannot be read is retried at most every 30 minutes, not on every pass) it reads what really happened
  (`GetDayActualsAsync`, the same hourly history and recorder car energy as the planner's own) and keeps the pair. What is
  enforced as an **ignored day**: the record was not a whole day made before the day began (a restart's partial "today"
  snapshot never counts), or the real history has a missing hour (an empty day or a gap). I did not check that an outage or an
  app restart always leaves a missing hour: the hourly push and backfill may fill it. A day whose car energy was guessed from large hours rather
  than read from the charger, or that had a usage boost, still counts for solar but not for use. **Adjust,
  once a local day, and only when a new day was measured:** use = the **median** of the days' real ÷ forecast use (so the plan
  over- and under-estimates equally often) × **1.05**, one factor for the whole day (14–28 samples per hour of the day would be
  noise), bounded 0.9–1.4; solar = the ratio of sums (a dull December day at 49% cannot dominate), separately for **sunny**
  days (raw daily solar forecast at least the median of the window's days, so it follows the season) and **dull** ones, no
  safety bias, bounded 0.6–1.3, a class with under 5 days using the overall ratio; days with under 2 kWh of solar forecast or 3 kWh of
  use forecast are left out of their ratio. Each factor moves at most **0.02 a day** and nothing changes until **14 usable days** exist
  (the constants until then; nothing before this build was recorded, so the first tuned step is no sooner than about 15 days
  after the first evening it runs). **The planner reads them** through `IForecastTuning`: `AutoBattery.LoadMargin` is the use
  factor (and the car's and boosts' energy is divided by that same number in `BuildSlotsWithCar` and `ProjectionScenario.Apply`,
  so it still comes back exactly), the solar factor scales each day's solar when the slots are built (the planner's own solar
  margin is passed as 1), in the plan, the projection and the what-if alike. A failing, unreadable or switched-off tuner gives
  `ForecastFactors.Constants`; it is measured off the control path (`_ = _forecastTuning.RunAsync(...)` after the projection) and
  cannot throw into it. **Two switches** (device settings, both `DeviceSettingsDto` copies; a change re-plans at once like a usage
  boost; set from the battery page): `battery.forecastTuning`, **on by default**, tunes house use (my proposal; the owner has not
  confirmed it: it holds the constants for the first 14 days, is bounded and rate-limited, and the replay shows use tuning loses
  no more solar than the constants and earns the same within £0.4); and `battery.forecastTuningSolar`, **off by default**, also
  applies the solar factors. Solar tuning is the owner's call because the replay says it earns about £3 more over nine months
  but loses 16 kWh more solar, the direction they turned down on 2026-12-01 (×0.9 lost ~50 kWh more); with it off, solar is
  planned as forecast and the page says "solar as forecast", though the solar error is still measured and shown.
  **Visible:** every change is logged with its reason ("Forecast tuning: Use factor 1.10 → 1.08: the median of 17 days' real ÷
  forecast use is 0.95, plus 5% safety, heading for 1.00") and kept (last 8) in `ForecastTuningDto.Changes`; the factors in
  force, where they are heading and the error behind them (bias, daily and hourly error, and the share of days the plan came
  out at or above reality) go out as `tuning` on `battery-plan` whenever they change, about once a day. Frontend: see
  [Frontend/README.md](Frontend/README.md) ("Forecast tuning note"). **Replay** (`AutoReplay`, `AUTO_REPLAY_TUNING=1`, with
  `AUTO_REPLAY_TUNING_BIAS` and `AUTO_REPLAY_TUNING_PARTS=use|solar` to vary it; Mar–Nov 2026, 275 days, run 2026-12-02 in Release,
  about 11 minutes; cost = imports − exports, so negative is income and the table gives net income; "off" reproduces the numbers
  above exactly; the replay plans from the day-ahead forecasts only, so the live today's-solar correction on top of the factor
  was **not** replayed): 

  | Tuning | Net income | Solar lost |
  |---|---|---|
  | off (constants) | £669.15 | 99.7 kWh |
  | use and solar, bias 5% | £671.47 | 103.7 kWh |
  | use only, bias 5% (the default) | £668.76 | 91.8 kWh |
  | solar only (use ×1.1) | £672.53 | 115.7 kWh |
  | use and solar, bias 0% | £674.03 | 89.7 kWh |
  | use and solar, bias 10% | £670.30 | 116.7 kWh |

  Final factors with both on: use 1.03, solar 0.87 on sunny days and 1.00 on dull ones. So the differences are small (under 1%,
  within what a different year would move): the use forecast is already unbiased (median real ÷ forecast 0.96), so the old ×1.1
  was a margin the replay does not reward (10% bias is the worst of the use settings), and the case for tuning is that it follows
  a changing house (a new load, a different car, a season) without anyone re-running the backtest, not that it earns more today.
  The 5% is a lean the owner asked to keep ("a small safety bias"), not what the replay prefers (0%): one constant,
  `ForecastTuning.UseSafetyBias`. Not done: a per-hour-of-day use factor (noise at this window), a backfill of past days (their
  raw forecasts were never kept), and replaying the live same-day solar correction.
- **Deploy order:** Functions first (it links `VppEventDto`, `AxleStatusDto`, `BatteryDecisionDto`, `InverterStatusDto`, `ForecastTuningDto` (`tuning` on the plan) and, for the
  projection, `BatteryProjectionPointDto` (with `carKwh`, `boostKwh`, and `socMidPercent` for the half-hour line) and `DeviceSettingsDto`'s `carCharger.expectedCharging` and
  `battery.usageBoosts` and `battery.forecastTuning` (the Functions copy of the DTO must know all three or a save drops them), and drops
  unknown energy fields), then the NetDaemon app on each house (it then reports its public key), then the frontend,
- **Battery health** (owner, 2026-12-02; built, committed, **not deployed**; run end to end only as a replay of the stored
  history plus the page against a mock API; the NetDaemon service has never run against a real inverter, and the Functions
  table has never been written). The battery page's "Battery health" section tracks wear. **Daily rows**, one per local day,
  made by [BatteryHealthService](Backend/App/Services/Energy/Health/BatteryHealthService.cs) at 03:00 local (so a swing across
  midnight is seen to end) and at start-up: energy charged and discharged (kWh, at the battery terminals, from
  `RealtimePower.BatteryPowerSensorId`), full-cycle equivalents (discharged ÷ the house's usable capacity), the state of
  charge at the start and end of the day, and the day's capacity samples. Stored indefinitely in the Functions table
  `batteryhealthdays`; **the summary is worked out when the page asks**, by
  [BatteryHealthSummarizer](Backend/App/Shared/Energy/BatteryHealthSummarizer.cs) (pure, linked into Functions, so a change to
  the house's settings shows at once). Nothing is read from this repo's owner: capacity comes from the house's battery
  settings per call (`BatteryHealthCalculator.CapacityForCycles`: `batteryUsableCapacityKwh`, else `batteryCapacityKwh`), and
  Kevin's 15 kWh gets its own cycles and its own samples.
  - **Where a day's energy comes from, and the bias** (`source` on every row). The last ~9 days come from **Home Assistant's
    recorder** (15 s readings, charge and discharge separated exactly: `"recorder"`). Older days come from the **Functions
    app's stored hourly history** (`"history"`), which is **net per hour**: energy that went in and out inside one hour
    cancels. Checked 2026-12-02 against exact integration over 8 recorder days (204 hours): the netting hides **13.1% of
    charge and 14.0% of discharge**, so history-source charged, discharged, cycles and throughput read about **14% low**, and
    efficiency about **1 point low** (92.6% netted against 93.6% exact). The recorder's integrated power agrees with the
    inverter's own `battery_input/output_energy_today` counters to about 1% (9 days, 2026-11-23 to 12-02). Rows from the
    recorder replace history rows when the app next works the day out; each row carries its source and the page says how many
    days of a window are approximate.
  - **The inverter has lifetime counters and a state of health, but HA disables them** (HOME-ASSISTANT.md gotcha 43):
    `sensor.solax_inverter_battery_input_energy_total`, `..._output_energy_total`, `..._battery_state_of_health`,
    `..._bms_battery_capacity`, `..._remaining_battery_capacity`, `..._battery_voltage_cell_difference` all exist in the
    registry as "disabled by integration" with no state. Enabling them is a write to HA (not done). The app reads them when
    they have a number (IDs overridable in battery settings; they fall back to the SolaX names) and stores the day's reading;
    throughput then **seeds from the lifetime counter** and the page shows the inverter's own state of health beside the
    estimate. Until someone enables them, throughput is the sum of stored days **since the first day with battery energy
    (2026-02-28 for the owner)**, and the page says it is a floor. **That date is not when the battery started.** The stored
    `batteryKwh` is exactly 0 for every hour before 2026-02-28 (and the stored hours go back, as zeros, to December 2025)
    although the state of charge swung 20 to 100% every day from at least 2026-02-14: the battery energy sensor was not being
    recorded. `StoredHistoryDay.HasEnergy` (a day must move ≥ 0.05 kWh) keeps those days from becoming rows or from stopping
    the walk-back, which would otherwise have run through December and dated "since" there. The battery is older than the
    figures: the lifetime counter is the only way to see its true throughput.
  - **Efficiency** is measured over a window, never a day: (energy out + the change in stored energy) ÷ energy in, where the
    change in state of charge is valued at what a kWh of charge delivers (the discharge-side median, else the usable
    capacity). Windows: the last 30 days, all time, and each calendar month with ≥ 10 days; a window needs ≥ 7 days and
    ≥ 50 kWh charged (the zero-energy days before 2026-02-28 read 276% when they were counted). **First numbers for the owner:
    91.7% over 277 days, 91.2% over the last 30, 90–91% in most months (May 94.6%, a month with a 30-point fall in charge that
    the correction values at the discharge side's 17.7 kWh per 100%).** The planner's `AutoPlanner` assumes 0.95 each way, 90.25% round trip, so it is
    in the right place; that is at the battery, not the meter (the inverter's own conversion comes on top). The planner is unchanged.
  - **The capacity estimate, and why it is two numbers.** A sample is a run of whole hours in which the battery only charged
    or only discharged, the state of charge moved the same way, trimmed to **12%–93%** (the BMS tapers above that: the last
    few percent cost 33 kWh per 100% against 21), spanning ≥ **30 points**, and **steady** (the hours' kWh per 1% have a median
    absolute deviation ≤ 30% of their median). A run touching the first or last hour handed in is dropped, since the data may
    have cut it short. The state of charge is interpolated at hour boundaries between its change events (a gap over 3 h is
    unknown). **Charging and discharging disagree on the same battery: about 20.9 and 17.7 kWh per 100% on the owner's
    (297 and 282 swings, 2026-02-28 to 2026-12-01), and the page never mixes them as samples.** Not a measurement
    error: battery power matches V × I at the battery, the implied house load is plausible, and daily totals match the
    inverter's counters. The BMS percentage is not the same function of stored energy in both directions, and it is
    non-conservative on discharge: on 2026-11-29 16:45–18:02 it fell 81→47% on 3.4 kWh (about 10 kWh/100%), at 17:00–17:12
    3% on 0.1 kWh, then charging later that evening put 22% back on for 4.5 kWh (20 kWh/100%). Charge-side figures are tight
    (middle half 20.0–21.8); discharge-side wide (16.1–19.6). The **stored energy** shown (19.25 kWh, middle half 17.95–20.64,
    = 97.8% of the 19.69 usable the owner quotes) is the **geometric mean of the two medians, which assumes charging and
    discharging lose the same share**: an assumption, not a measurement, and the page says so. Trust the **trend** more than the level.
    **Trend so far: none.** Charge side −0.8% and discharge side +4.5% between the first and last 60 days, neither beyond noise
    (twice the combined standard error of the two medians); monthly stored estimate 18.7–20.0 with no direction. "Known" needs
    ≥ 120 days between the first and last samples and ≥ 15 samples in each stretch. If the inverter's state of health is ever
    enabled, compare it with this.
  - **Both sources pick the same swings** (checked 2026-12-02): selection is made on each hour's **net** energy whichever way
    the hour was read, so the recorder's rows (exact charge and discharge) and the history's (net only) choose identically, and
    one trend is one series. Run over the last 8 complete recorder days both ways (`RecorderPathAgainstStoredHistory`): 13
    swings picked from each, the same charge ranges, kWh per 100% within about 0.6 of each other, and the netting hiding 13.3%
    of charge and 14.3% of discharge. The recorder path has otherwise never run in the app itself.
  - **Backfill**: on the first start-up the service walks back from the oldest stored day until 14 days in a row hold nothing.
    The replay (`BatteryHealthReplay`, opt-in, input from `node tools/ha/battery-health-export.cjs`) ran the same code over
    the owner's stored history: **278 days, 2026-02-28 to 2026-12-02, 579 usable capacity samples (297 charging, 282
    discharging)**, 240.4 full cycles, 4,732 kWh discharged (history-source, so a floor; the 14% bias was measured on 8 winter
    days, so scaling the whole year by it, about 5,400 kWh, is only a guess) = 7.4% of the 63.6 MWh warranty if throughput is
    counted as energy discharged (the warranty text is not in the repo: confirm whether it counts discharge only).
  - **The summary follows the settings, not the rows.** Cycles are the throughput divided by the usable capacity *in the house's
    settings now* (a row keeps the figure it was written with, so a backfill made before the maker's usable figure was entered is
    not stuck with the nominal one). **What the owner will see before entering anything:** "About 94% of the capacity in battery
    setup (20.4 kWh)" (19.25 ÷ 20.4 = 94%), 232 cycles, and **no warranty bar**. After entering usable capacity 19.69 and the warranty
    limit 63,600 kWh: "About 98% of the usable capacity you entered (19.7 kWh)", 240 cycles and a 7.4% bar.
  - **The equal-loss assumption is not exact.** The stored estimate (geometric mean) assumes charging and discharging lose the
    same share, but the measured per-percent ratio (17.7 ÷ 20.9 = 0.85) is below the measured energy round trip (0.92), so the
    two are not the same loss. Treat the level as indicative and the trend as the finding.
  - **Settings added to the battery device settings** (both copies of `BatterySettingsDto`, so deploy Functions first):
    `batteryUsableCapacityKwh` (the maker's usable figure, e.g. 19.69), `batteryWarrantyThroughputKwh` (e.g. 63600; the page
    shows no bar until it is set), and optional `batteryLifetimeChargeEnergySensorId`, `batteryLifetimeDischargeEnergySensorId`,
    `batteryStateOfHealthSensorId`. None is set on the owner's house yet. **To do for the owner:** enter those two numbers in
    battery setup, and (their decision, a write to HA) enable `battery_output_energy_total`, `battery_input_energy_total` and
    `battery_state_of_health` in Settings → Devices → SolaX Inverter → entities → show disabled, then read them back.
  - **How this settles the parked wear cost.** `AutoPlanner.WearPencePerKwh` stays 0 (owner, 2026-12-02: "until further
    investigation"). The 5p estimate above came from a *replacement cost spread over rated throughput*. Real fade gives a
    better number: wear per kWh = (the battery's replacement cost × the share of life one kWh uses) where the share comes from
    **measured fade per kWh of throughput**: take the trend of the stored-energy estimate (or the inverter's state of health,
    if enabled) against cumulative discharged energy, extrapolate to the 70% the warranty promises or to the owner's own
    replacement point, and divide the replacement cost by the throughput that takes. The bounds already in use are ~£6,000 over the
    warranty's 63.6 MWh (9.4p per kWh discharged, if the battery were replaced exactly at its limit) and over the rated 6,000
    cycles (about 5p). With no measurable fade after ~4.7 MWh (what the data says today) the real cost is below those, but
    the data cannot yet say by how much: that needs a significant trend. Nothing is changed until then. Cycle counts are in the
    same unit as the 6,000-cycle rating (240 so far, 4%).
- **Deploy order:** Functions first (it links `VppEventDto`, `AxleStatusDto`, `BatteryDecisionDto`, `InverterStatusDto`, the battery
  health DTOs, and its `DeviceSettingsDto` copy must know the boost `kind`, `targetPercent` and `created` (`UsageBoostDto`) or a
  save drops them, and, for the
  projection, `BatteryProjectionPointDto` (with `carKwh`, `boostKwh`, and `socMidPercent` for the half-hour line) and `DeviceSettingsDto`'s `carCharger.expectedCharging` and
  `battery.usageBoosts` (the Functions copy of the DTO must know both, and the five battery-health fields, or a save drops them), `BatteryPlanDto`'s
  `eventExceedsBattery` and `BatteryPlanPointDto`'s `reserveCapped`, and drops
  unknown energy fields; it also creates the `batteryhealthdays` table on first use), then the NetDaemon app on each house (it then reports its public key, and starts
  filling battery health at 03:00 and after 90 s at start-up), then the frontend,
  then enter each house's token on the website.

## Octopus Power Downs (built 2026-12-08, not deployed, never run against the real house)

The owner asked (2026-12-08) for every Power Down offered to the house's region to be joined, and for the export to be trimmed
around them. Code in [Services/Energy/Octoplus](Backend/App/Services/Energy/Octoplus/); tests in `PowerDownTests`, all with fakes.
**Nothing has called the join service or used the inverter's remote control.**

- **The app never writes the inverter's export-limit settings** (owner, 2026-12-08): not
  `number.solax_inverter_export_control_user_limit` and not `config_max_export`. The first version of the trim wrote the former and
  was removed before it ran; that number could not have been written anyway (HOME-ASSISTANT.md gotcha 63). The app decides the export
  speed itself, by remote control (below).
- **Joining** (`PowerDownService`): every minute and when an Octoplus event entity changes. Entities are found by pattern
  (`event.octopus_energy_*_octoplus_power_down_events` and `..._saving_session_events`), so a house without them is untouched, and
  a house with them gets auto-join by default. Joins each session offered for its region (`target_regions` empty or holding
  `account_region_id`) that has not started, once, through the Power Down service when both entities list it, with no retry layer.
  Only the id appearing in `joined_events` confirms it; an accepted join still unlisted after 20 minutes is warned about and sent
  again; a refused one is retried after 2, 5, then every 15 minutes (6 tries) while still offered.
- **History**: every session seen (offered for the region, joined or not) is kept 35 days in `power-downs.json` in the cache folder,
  seeded from `joined_events`. Sessions offered before this was deployed and not joined are not in it (the integration drops them), so
  the trim starts from the first session the app sees. Seeding from the recorder is not built.
- **The rules** (`PowerDownRules`, owner's): export 250 W under the limit at a local (Europe/London) half hour that has had a session on
  that date or in the 30 days before; the full limit at every other time, during a joined session and during a VPP export event. "Had a
  session" counts any offered, joined or not. An offered session that is running but **not** joined does not lift the trim. It holds only a
  **forced export** (an Export decision from the plan, a zone or a discharge boost): solar surplus in self-use or feed-in first still
  goes out up to the inverter's own limit. A session that does not start on a half hour would lose its last part half hour
  from the rule (none seen).
- **How a trimmed export is made** (owner, 2026-12-08: SolaX Modbus remote control, "Enabled Grid Control";
  [SolaxRemoteExport](Backend/App/Devices/Batteries/SolaxRemoteExport.cs), facts in HOME-ASSISTANT.md gotcha 66; tests
  `RemoteExportTests`, all with fakes). **Used only while the trim applies**: a forced export at a trimmed time with no joined
  session and no VPP event. Every other export is the inverter's own Force Discharge, unchanged.
  - **The inverter stays in self-use (Smart Schedule) underneath**, never Force Discharge, so that however remote control ends there
    is no forced export left behind. A trimmed time that begins during a full export sends self-use first and starts remote control
    on the next pass, once the mode reads self-use; one that ends stops remote control and then sends Force Discharge.
  - **Sent**: grid control, "Set", active power -(limit - 250) W (negative is export), reactive 0, duration 30 s, autorepeat 120 s,
    timeout 0, then the trigger button, pressed again every 25 s or more by controller passes woken every 30 s. A dead app stops
    exporting within about two and a half minutes, a dead Home Assistant within about half a minute (the inverter's duration). All
    calls are confirmed ones, with no retry layer. The limit is the live reading; unreadable means no trim.
  - **Stopped explicitly**: mode Disabled, autorepeat 0, trigger; done only once the power control sensor reads Disabled and no
    autorepeat is left; sent again after 45 s three times, then every 5 minutes. A shutdown stops the app's own export.
  - **With the trim off the app never touches remote control**, so a house using it for something else is left alone. With it on,
    remote control left on when the app starts is switched off (three tries, then an error in the log and left alone); a use by
    someone else after that first look is not touched. One left running by a restart with the trim since switched off ends by
    itself within two minutes.
  - **Checked**: 45 s after a start, two looks in a row with power control Disabled or the grid meter under half the number stop it,
    and for 30 minutes the export is the ordinary full-limit Force Discharge (also after three refused sends). `BatteryWriteGuard`
    judges the use mode sent underneath, as always.
  - **Not used** without a charge reading or at or under the discharge floor (`battery.minDischargePercent`, else 20), because
    remote control is not held to the inverter's minimum charge: there the export is the ordinary one. Also not used if an entity is
    missing, the select does not offer grid control, or the inverter reads "Locked".
  - While trimming, the controller treats the battery as force discharging, so a zone's hysteresis works as before. The decision
    record says "Exporting at 3.43 kW (the limit less 250 W)".
  - **Off unless switched on** (`battery.powerDownExportTrim`), until the owner has watched the supervised test,
    `tools/ha/remote-export-test.cjs` (writes only with `--apply`; never run on the house). That default was the builder's choice.
  - **Unproven** (nothing has run on the real inverter): that remote control overrides Smart Schedule and that the inverter returns
    to it afterwards; that a Disabled write is honoured; -3430 W against the entity's 100 W step; behaviour near full (oscillation is
    reported after disabling at 98% and over); what a locked inverter does.
- **The plan**: `AutoSlot.ExportTrimKw` lowers the cap on that slot's forced export (the same rules, only while
  the trim is switched on and the remote control entities are there).
  `AutoSlot.PowerDown` (a joined session): no "charge" or "feed-in first" unless the battery is at its floor, and the points are a
  price on the slot (owner, 2026-12-08; 800 points are £1, <https://octopus.energy/octoplus/>, read 2026-12-08): each kWh imported
  costs `points_per_kwh / 8` pence on top and each kWh exported earns it (18p at 144 points). The plan takes the house's usual net
  import as nothing (it cannot read the baseline ahead). **In the choice** the price applies both ways; **in the cost** only net export
  earns, since Octopus takes no points back. **Never sell what the evening needs** (the same day's decision): in the choice an export's
  worth, tariff and points together, is held 1p under the slot's import price, so above about 180 points the plan gives up a sale that
  would pay on a zero baseline rather than sell energy the house buys back (`APowerDown_NeverSellsEnergyTheEveningNeeds_*`). The slot
  keeps its tariff prices, so the cheapest import, the end value and the arbitrage and evening rules see no session. It may top up at
  the day rate just before a session to avoid importing in it. "Full limit" is a cap: nothing forces an export. The controller also stops
  a rule's or older plan's grid charge during a joined session (Never below, VPP and the owner's boosts still win), re-plans when
  sessions change and at their start and end, and prefixes decision reasons with "Power Down HH:mm-HH:mm". Tests:
  `OctoplusPricingTests`. The replay of March to November 2026 is unchanged by this (no sessions in that history).
- **A VPP export event always comes before a Power Down** (owner, 2026-12-08). Order: (1) in the event's half hours there is no
  session and no trim at all (`PowerDownPlan.JoinedBetween` with the events, and the planner drops `PowerDown` from VPP slots), so the
  event's full-limit export, overlay and 112p pricing are exactly as without one; (2) before the event, `AutoPlanner.VppFirst` plans once
  with no sessions at all, and if that plan would charge in a session within 24 hours of an event, the sessions before the event are
  dropped, so the session never blocks or delays what the event needs; with enough already in the battery the session still counts;
  (3) the controller's own "no charge in a session" guard stands aside whenever an export event is within 24 hours. The session is
  still joined when it overlaps an event.
- **Settings** (battery setup, both `DeviceSettingsDto` copies; null means on, except the trim, where null means off): `battery.powerDownEnabled` (the whole feature),
  `battery.powerDownSavingSessions` (a Saving Session under an id of its own; in integration 19.2.1 the two entities are one list, so it
  changes nothing today), `battery.powerDownExportTrim`.
- **Top-up export, and the car's charging paused (locked) for a joined session** (owner, 2026-12-15; built, tested with fakes, committed on
  `claude/powerdown-topup-2afb26`, **not deployed, never run on the real inverter or charger**). Why: a Power Down earns a Happy Hour token only when the
  half hour's **net** grid import (import less export) is under Octopus's baseline. Measured on the owner's house on 2026-12-15, the inverter in self-use
  leaks 10-16 Wh of import in a half hour and the baseline is that same leak (13.9 / 13.3 Wh per half hour that day, export baseline 0), so self-use alone is
  a coin flip, while exporting 0.05-0.1 kWh in the half hour beats it clearly. But the car is usually plugged in on Super Eco, and a Super Eco charger
  takes any forced export as surplus and starts (the reason `carAbsorbsExport` and `ExportDiversionGuard` exist), so the owner's decision was to pause the
  charger for the session and export a small top-up.
  - **One pause, one record, one owner of the lock.** `VppCarPause` / `CarChargerVppPause` was generalised, not duplicated: `CarPauseRecord.Source`
    (`VppEvent` = 0, the default for records on disk from before; `PowerDown` = 1) and a `CarPauseWindow` (source, start, end) replace "the event". A VPP
    export event comes first; otherwise a joined session running now (`IPowerDownExport.Running`, joined only: an offered one pauses nothing). **How it is paused changed on
    2026-12-15, the same day: the charger is locked, not switched off** (`switch.hypervolt_lock_state`, for both windows; the reasons, the conditions, what was removed and the
    old records are in "The car charger is locked for a VPP export event" above): in Super Eco the Hypervolt turns its charging switch back on by itself within seconds of an
    export (HOME-ASSISTANT.md gotcha 59), so a switched-off charger would hand the top-up to the car. A Power Down window is locked when the lock reads **off** and the car is
    plugged in (`IsPluggedIn ?? LastKnownIsPluggedIn`) **or** charging, **whether or not it draws current and whatever the charging switch reads** (a car charging ruins the session, and
    in Super Eco the top-up would start it), and needs no battery energy or boost check (those are the event's). Every existing guarantee is the same code: the 30 s read-back, only
    what the app locked is unlocked, "unlocked during the window: locked once more, then left alone", the record in `car-pause.json`. **A VPP event and a session back to back** (or the
    reverse) keep the charger locked with no unlock between: `CarPauseKind.Extend` moves the record to the new window. Setting `carCharger.pauseForPowerDown` (`bool?`, null = on,
    **both** `DeviceSettingsDto` copies; a separate switch from `pauseForVpp` so neither turns the other off), checkbox "Pause car charging during Power Down
    sessions" in battery setup → Car charger. Tests: `PowerDownCarPauseTests`, `CarPauseTests`.
  - **`ICarChargerVppPause.IsPauseConfirmed(now)`** is true only when the app's own record is a **lock** for a window still running, the lock reads **on**, and
    30 s have passed since the command. `BatteryControlService.ReadCarAbsorbsExport` returns false while it is (the plan's `CarAbsorbsExport`, the swap to
    self-use and the top-up all read it), for a VPP event's lock as well as a session's. **A charger that is off, or locked, for any other reason does not count**
    (no record), and neither does a lock the app has given up on, a lock that never read back (Home Assistant said yes and it still reads off), or a quiet charger (the lock reads
    null). That is why the top-up now runs on a plugged-in Super Eco car with the charging switch off between dispatches (the owner's house since 05:40 on 2026-12-15): the lock does
    not depend on the switch. A Power Down record made before the lock is not confirmed.
  - **The top-up** ([PowerDownTopUp.cs](Backend/App/Services/Energy/Octoplus/PowerDownTopUp.cs), pure `PowerDownTopUpRules` and `PowerDownTopUpTracker`;
    controller side `UpdatePowerDownTopUpAsync`; tests `PowerDownTopUpRulesTests`, `PowerDownTopUpControlTests`): in each half hour (UTC :00 / :30, which
    are also the local half hours) of a joined session that no VPP export event touches, force-discharge briefly so the half hour's net grid import ends at
    least **0.05 kWh** under the baseline.
    - **Baseline**: `IPowerDownBaselines` (`PowerDownBaselines`) reads `sensor.octopus_energy_electricity_*_octoplus_power_down_baseline` (import) and
      `..._export_octoplus_power_down_baseline`, found by pattern; each `baselines` attribute is a list of `{start, end, baseline}` in kWh. Net = import less
      export for the half hour's start. **Unknown is 0** (neither lists it), and the decision reason says "not known, taken as 0". Re-read once a half hour, and every
      minute while unknown.
    - **Measure**: the tracker integrates `IHomeBattery.LivePower` (`GridImportW` less `GridExportW`, trapezoid) from the half hour's start; the controller samples every
      15 s while a session half hour runs (`ScheduleTopUpWake`), so each such pass is a full `SetBatteryState`. A gap over 90 s is not integrated across, and
      unseen time counts as nothing (the leak is about 12 W, so it costs little). No live grid reading means no top-up ("unknown never judges").
    - **Size**: a burst is wanted while `net so far > (baseline net - 0.05) - allowance`, the allowance being the time left in the half hour at the larger of 50 W and the
      import seen outside bursts. It stops once net is at or under that line and the burst is at least 30 s old. Never starts before 90 s into the half hour (the pause
      is confirmed by then: 30 s) or in the last minute, never more than **3 bursts** a half hour, 2 minutes apart, none over 3 minutes, and none when more than 0.4 kWh would be
      needed (the house is importing far more than a top-up can undo). An import later in the half hour that pushes it back over starts another burst. With 12 W of
      idle import it comes to one burst of about 65 s and 0.066 kWh at 3.68 kW (simulated in `PowerDownTopUpRulesTests`, not measured).
    - **How it is applied**: Force Discharge (the inverter's own, at the export limit); **`SolaxRemoteExport` is not used** (unproven, off by default). It is laid over the
      decision after the VPP plan and the owner's battery actions are applied, and is skipped if **any** such action is in force, so it never overrides one. Skipped, with
      one Information line each time the reason changes, when: the battery is within 2% of the floor (`MinDischargePercent`, else 20) or of an Auto zone's Never below; the
      VPP plan holds, charges, discharges or (Reserve) has less than reserve + 2%; the car is charging; **`carAbsorbsExport` is still true, which is a plugged-in Eco or Super
      Eco car whose charging the app has not confirmed paused** (and the same with a quiet charger: its last known state is used); the grid readings are missing; the setting is off;
      or `ExportDiversionGuard` has held exports off (a top-up that goes into the house is therefore stopped at the next pass after the guard trips: it needs the export in force
      60 s and 15 s more, and a burst that is getting nowhere is cut at 3 minutes anyway). If something else already exports (the plan, a zone, a trimmed export) the tracker does
      nothing and its own burst ends. The decision's cause is whatever decided before it (`auto`, `zone`), never `vpp`, and the reason is
      "Power Down 17:00-18:00: exporting 0.06 kWh so this half hour is below the baseline (13.9 Wh)". One Information line per burst, with the net so far, the self-use import and the charge.
    - **Setting** `battery.powerDownTopUp` (`bool?`, null = on, **both** `BatterySettingsDto` copies), checkbox "Export a little in each Power Down half hour so it counts" beside the other
      Power Down ones, disabled when Power Downs are off. **The Auto plan does not model it** (it is about 0.07 kWh a half hour, so the plan and projection are left as they are).
    - The car solar soak also stands aside for a session (`vppNear` is true for a joined session within its 10-minute lead and tail), so it never switches the charger on in one.
  - **Unproven**: that a locked Hypervolt stops Super Eco following the top-up's export and stops a charge already running (the lock's four unknowns are listed under "The car charger is locked for a VPP export event"); what the charger does on unlock; that Force Discharge for about a minute lands in the grid meter
    as the model expects and that the inverter's mode switch is quick enough for a 30-65 s burst; the 90 s, 30 s, 2 minutes, 3 bursts and 0.4 kWh numbers are chosen, not fitted; the
    baseline sensors' real shape (read only through `tools/ha/octoplus.cjs` and the owner's report, never parsed by the app before); whether the net Octopus measures matches the
    live sensors' integral; whether a locked charger leaves the car in a state Octopus is happy with afterwards. **Deploy order:** Functions first
    (both `DeviceSettingsDto` copies must know `carCharger.pauseForPowerDown`, `carCharger.chargerLockId` and `battery.powerDownTopUp`, or a save drops them), then the NetDaemon app, then the website.
- **How Octopus measures a Power Down** (its FAQ, <https://octopus.energy/blog/saving-sessions-faqs>, updated 20 October 2026, read
  2026-12-08; the owner pointed to it):
  - Homes with solar or a battery are measured **net of export**: export counts as part of typical use, and the reward is on the change
    across import and export together. So the trim does change the result: a session at the full limit is about 0.125 kWh a half hour
    better than a baseline of trimmed days, at the cost of the 12p that energy would have earned.
  - Baseline: for a weekday session, each half hour over the last 10 weekdays without a session or bank holiday; for a weekend session,
    the last 4 weekend days. Each half hour of a session is measured on its own.
  - Points are per kWh below the baseline (no cap stated; the rate comes with the invitation). Octopoints expire 3 years after earning.
  - **What a token needs** (terms read 2026-12-15: Octoplus terms, Saving Sessions clauses 12, 17 and 21, Happy Hours v6.0 dated
    15 December 2026, clause 3.3): one token for each Power Down where the home is below its baseline. No minimum kWh or percentage
    is stated; the FAQ says any reduction "however small" counts. Whether one half hour below is enough is not stated. Clause 17 says
    the baseline is up to 60 days (P376, no in-day adjustment), which contradicts the FAQ's 10 weekdays; trust the
    `*_octoplus_power_down_baseline` sensors (`tools/ha/octoplus.cjs`) over either.
  - **Plain self-use only just beats the baseline (meter half hours, read 2026-12-15).** In self-use the meter shows a steady import
    of 10-16 Wh per half hour (about 25-30 W the inverter does not cancel), and at 17:00-18:00 on ordinary days it exports nothing.
    So the baseline is that leak: 13.9 and 13.3 Wh on 2026-12-15, with an export baseline of 0. The sessions on 8 Dec (13 and 12 Wh)
    and the second half of 14 Dec (13 Wh) were within 1-2 Wh of it. Exporting 0.05-0.1 kWh in each half hour beats it by a clear margin.
    Only four ordinary days and that one hour were checked. The happy-hours sensor went 0 → 1 (two tokens) at 10:04 on 2026-12-15;
    it is not known which two sessions earned them. With the car plugged in on Super Eco, a forced export goes into the car (gotcha 68).
  - Join before the session starts or it earns nothing. Notice is usually 2 to 6 hours; Power Downs are usually between 16:00 and 19:00.
  - Eligibility: a smart meter with 80% of half-hourly readings over the last 15 days.
  - The page has no rule against changing use on baseline days. The Happy Hours terms (clause 6.2) do name "artificial load inflation
    during baseline periods for Power Down Saving Sessions"; **the owner has seen this and accepts it** (2026-12-08).
    `powerDownExportTrim` still switches the trim off on its own. Terms: <https://octopus.energy/Octoplus-terms-and-conditions/>.
- **Power Ups** (built 2026-12-08, not deployed, never seen on the house). A Saving Session Power Up: import is billed as normal and
  what is imported above the baseline, net of export, is paid back in points **at the import unit rate** (not a points-per-kWh
  figure), with no limit; **each must be opted into before it starts** (the FAQ above and
  <https://octopus.energy/Octoplus-terms-and-conditions/>, read 2026-12-08). Octopus suggests charging a home battery in one.
  - **Joining is by hand.** The integration has no service to join one (its services on the house, read 2026-12-08: saving session,
    power down, weekend happy hour, redeem points), so the app only plans what appears joined: a code-less entry in `events` on
    `event.octopus_energy_*_octoplus_power_up_events` that is not a Happy Hour the app asked for (`HappyHours.JoinedPowerUps`).
    A Happy Hour booked by hand looks the same and is planned as a Power Up. No other entity needs enabling.
  - **The plan** (`AutoSlot.PowerUp`): in a free slot only "charge" or "hold" (a discharge would cost nothing either way), and the
    slot's import price comes off each kWh imported and off the worth of each kWh exported; in the cost only net import is paid back.
    A VPP export event, a joined Power Down and a Happy Hour all come first. A manual zone, self-use gap or boost keeps its own rule
    (its cost still counts the payback), and the car is not switched on. The controller re-plans when the list changes and at each
    start and end.
  - Not known: what a joined entry looks like on this house (none seen), and whether a Power Up is listed there as soon as it is
    joined. The FAQ also says not to use "boost" in the Octopus app during a smart-charging session.
- **Pink bands on the battery page** (owner, 2026-12-08): Power Downs (offered or joined), joined Power Ups and booked Happy
  Hours, published as `sessions` on `battery-plan` (`BuildSessions`; re-published when they change, with or without a VPP event
  or an Auto zone). Seen only against a stub API; see [Frontend/README.md](Frontend/README.md). A Power Up only offered is not
  shown: it cannot be told from a Happy Hour on offer.
- **Not built**: a push notification on a join; a status-page row.
- **Deploy order**: Functions (or a save drops the three settings, and the plan's `sessions` are dropped), then the NetDaemon
  app, then the website. The supervised test comes before the trim is switched on.

## Octoplus weekend Happy Hours (built 2026-12-08, not deployed, never run against the real house)

The owner approved (2026-12-08) booking Happy Hours and planning around them. A successful Power Down (less import than the baseline in
at least one half hour) earns a token; tokens buy one-hour weekend slots in which all import is free up to 16 kWh an hour (the standing
charge still applies). Usually two tokens an hour and up to two hours a weekend, announced Thursdays; tokens expire at 23:59 on
14 February 2027 (Octopus's page, read 2026-12-08). Code in [Services/Energy/Octoplus](Backend/App/Services/Energy/Octoplus/)
(`HappyHourRules`, `HappyHourService`); tests in `HappyHourTests`, all with fakes. **The booking service has never been called.** It stays
idle until a Power Down succeeds: the hours sensor read 0, nothing was listed, and the house had joined no session since August.

- **Booking** (`HappyHourService`): every minute and on changes to `event.octopus_energy_*_octoplus_power_up_events` and
  `sensor.octopus_energy_*_octoplus_weekend_happy_hours` (a house without them is untouched), after 5 minutes from start. Books through
  `octopus_energy.join_octoplus_weekend_happy_hour_event` while the sensor is above 0 (it reads **bookable hours at two tokens each**,
  HOME-ASSISTANT.md gotcha 65), one at a time, at most two a weekend counting hours booked by hand. Skips slots marked full, over a VPP
  export event or a joined Power Down, or starting within 5 minutes. Picks the slot where free import is worth most (battery room at
  its start in the 7-day projection, up to 5 kW for the hour, plus the car where a charge is expected then, or it is plugged in and the
  slot is within a day), the earliest of equals. The projection's room is a forecast made days ahead.
- **A booking spends tokens and no way to cancel one is known**, so: the attempt is saved to `happy-hours.json` before it is sent; only
  a refused one (error or no answer from Home Assistant) is sent again, 30 minutes apart, 3 times at most; one accepted but never listed
  is never re-sent, is warned about, and still counts as spent.
- **Free only once listed.** The plan treats an hour as free only when the app asked for it **and** Octopus lists it among the account's
  events (a code-less entry with the same start and end). **An hour booked by hand is not planned as free** (it is planned as a Power
  Up, above, which is much alike). An hour that stops being listed
  stops being free. Not seen yet: what a booked entry looks like, so whether its id is the offered one (either is accepted).
- **The plan**: `AutoSlot.FreeImportKwh` (16 kWh x the slot's length). In those slots only "charge" or "hold" (no discharge, no export
  from the battery), import up to the allowance costs nothing, and the slot keeps its tariff price so a free hour is not taken for a
  cheap tariff: the following night is still bought. The plan buys less beforehand to leave room. Only Auto acts on it; a manual zone, a
  self-use gap or a boost keeps its own rule, and **the car is not switched on for the free hour**. The controller re-plans on a booking
  and at the hour's start and end.
- **Order: VPP export event, then Power Down, then Happy Hour.** Slots overlapping either are not booked, and where one arrives later the
  half hours it covers are not free. A VPP event's preparation is never blocked by a free hour.
- **Not verified**: whether export during a Happy Hour counts for anything (the plan exports no battery energy in it; solar surplus
  still exports); whether free energy sold later is within the terms (the plan may sell it at 12p as it would any other charge);
  whether stored cost history shows the hour as free (it uses the rate sensor, so expect it not to).
- **Setting** `battery.happyHourBooking` (both `DeviceSettingsDto` copies; null means on), a checkbox in battery setup. Switching it off
  stops booking, not the use of an hour already booked.
- **Baselines**: the import and export `*_octoplus_power_down_baseline` sensors (enabled 2026-12-08) read unknown with nothing joined.
  With the 17:00-18:00 session of 2026-12-08 listed as joined (not by this build) they read, for each half hour, export 0.0 kWh and
  import 0.0142 kWh, so for that one session the house's usual was next to nothing either way. Not used by the app; the plan assumes
  it. Look at them with `tools/ha/octoplus.cjs`.
- **Deploy order**: Functions (or a save drops the setting), then the NetDaemon app, then the website.

## Status page (built 2026-12-02, not yet deployed)

`/status` in the web app answers "is everything OK?": one green, amber, red or grey row per check (the house app and its
release and watchdog, the Functions app, data freshness, the inverter, prices, Axle, push notifications (whether the app has
its push send key: `pushKeySource` on `axle-status`, amber for `none`), silent thermometers, valve faults,
the boiler relay, rooms held off by rules, low device batteries). The menu and the landing card show a red dot when
anything is red. **All the rules and thresholds are one pure file, `Frontend/src/utils/health.js`**, with tests; see
[Frontend/README.md](Frontend/README.md) ("Status page"). Things that will catch you out:

- **Grey is "not reported", never red.** An older app that omits a field, a 204/404 and a failed request are all grey.
- **Room states are uploaded only when something changes** (`HeatingControlService`, `hasStateChanged`), not every pass, so
  their age can only be amber. The 10-minute battery history is the app's real heartbeat. (The push notifications branch's
  comments say room states upload every pass; the code does not.)
- **One backend change:** `BoilerStateDto.RelayAvailable` (bool?; false when the relay is unavailable, null outside relay
  mode), uploaded with the boiler and compared against what was last uploaded, since an outage that begins between passes
  cannot be seen by comparing the boiler before and after one pass. It is in the shared DTO the Functions app links, so
  **deploy the Functions app first**, or it drops the field on save and the relay row stays grey. Test:
  `TheRelaysAvailability_IsUploadedWithTheBoiler_AndAChangeIsUploadedOnItsOwn`.
- Low device batteries were already published (`batteries` on the room states), so nothing new was needed for them.
- **Shared with the push notifications branch (C#):** only the numbers. `HEALTH_THRESHOLDS` names the C# constant beside
  each one that has a twin; change both together.

## Push notifications (built 2026-12-02, not yet deployed or tried on a real phone)

The owner asked for notifications on the installed web app (PWA), each type switchable. The agreed list is
[docs/NOTIFICATIONS-PLAN.md](docs/NOTIFICATIONS-PLAN.md) (14 types, who decides, defaults, quiet hours). Three parts:

- **Frontend** ([README](Frontend/README.md)): a hand-written service worker `Frontend/public/sw.js` with only `push` and
  `notificationclick` handlers. **It caches nothing**: no `fetch` handler, no `caches`, so a deploy can never be shadowed by an
  old build. It always shows a notification (iOS revokes subscriptions that push silently). A "Notifications" accordion in the
  settings menu: Enable on this device (the permission request is the first thing the tap does), Disable, Send test
  notification, one switch per type, quiet hours, the import cost threshold. iOS only allows push for an app installed to the
  Home Screen (16.4+); the UI says so.
- **Functions** ([README](Backend/HomeAssistant.Functions/README.md)): subscriptions and each device's per-type choices live in
  the `pushsubscriptions` table, delivered with `Lib.Net.Http.WebPush`. App settings (names only, values never in the repo or
  the website): `VapidPublicKey`, `VapidPrivateKey`, `VapidSubject`, `PushSendKey` (setup in
  [DEPLOYMENT.md](DEPLOYMENT.md#web-push-vapid-keys)). `PushSendKey` is only the **master secret**: each house has its own send
  key, `HMAC-SHA256(PushSendKey, "push-send:" + houseId)` base64 (`PushSendKeys`), and `push-send` needs *that* in the header
  `X-Push-Send-Key` (fails closed if the setting is unset; another house's key and the master are refused; no transition
  period, push was never deployed). It filters by each device's choices and deletes a subscription the push service reports gone (404/410);
  `push-test` is limited to once a minute per device; a timer every 6 hours (`AppOfflineFunctions`, pure
  `AppOfflineDecider`) decides type 9, "the house app stopped reporting", because the NetDaemon app cannot report its own death.
- **NetDaemon app** (`Backend/App/Services/Notifications/`): decides *when* for the other 12. `PushNotificationService` checks
  every minute and whenever VPP events change, gathers the facts (below), and the pure `NotificationDecider` returns what to
  send; it posts to `push-send` with its house's key (no key: it decides and sends nothing, and says so once in the log). The
  app holds no VAPID keys and **no file on the host is needed** (owner, 2026-12-02: Kevin cannot edit his host's files). The key
  is delivered the way the Axle token is, in the other direction: the app's RSA-4096 key pair (`AppKeyPair`, one instance, in
  `axle.json`'s `PrivateKey`, shared with `AxleTokenStore`) reports its public key in `axle-status`, the Functions app
  announces `push-key-changed` (only when that public key is new or changed, or the app and Functions app would ping-pong),
  `PushKeyService` fetches `push-key` (RSA-OAEP SHA-256), decrypts it, and `PushKeyStore` keeps it in memory and in
  `push-key.json` in the cache folder, never in a log. It also fetches at start-up, on SignalR reconnect, every 30 minutes and,
  rate-limited to one in five minutes, when a send finds no key or a 401 (a `PushSendKey` set or rotated later is announced by
  nothing). `Push:SendKey` in `appsettings.secrets.*` still works and **wins** as an override, but it must then be that
  house's derived key: a host that still has the old global key there gets 401 until it is removed. The registrations are
  `AddPushKeys` (`PushKeyRegistration`), resolved by a test because `EnergyApp` takes `PushKeyService`; the host itself, the two
  Functions endpoints (only `PushSendKeys` is unit-tested) and real SignalR delivery have **not been run**. The app reports
  `pushKeySource` (`web`, `settings`, `none`) on `axle-status`; the status page's "Push notifications" row is amber for `none`.
  **What this protects:** one house's key cannot push to another's phones, and the master never leaves the Functions app.
  **What it does not:** anyone with a house ID can register a public key (post `axle-status`), GET `push-key` and decrypt that
  house's key, the same exposure as the Axle token: the house ID is still the credential. Tests: `PushKeyTests`.

**The 14 types** (ids shared in `Backend/App/Shared/Notifications/PushNotificationDtos.cs` and `NOTIFICATION_TYPES` in the
frontend; all on by default except `importCostHigh` and `solarWasted`): `vppAnnounced`, `vppCancelled`, `vppStartingSoon`,
`vppResult`, `inverterIgnoringCommands`, `batteryFloorBeforeCheap`, `importCostHigh`, `solarWasted`, `pricesMissing`, `appOffline`,
`thermometerSilent`, `valveFault`, `boilerRelayUnavailable`, `deviceBatteryLow`.

Where each reads from:

- VPP: `IVppEventSource` (`EventsBetween`, and `CancelledEventsBetween` for cancellations, only for events we announced);
  the result sums `vppExportKwh`/`vppEarningsPence` from the hourly energy push through `VppHourLedger` (`vpp-hours.json`), and
  waits until every hour the event touched is in.
- Inverter: `BatteryControlService.GetInverterFacts()` (`BatteryWriteGuard` outage, lock state, and a `ChargeWatch`: told to
  force-charge for 20 minutes and the charge has not risen a point). It is the one alert that **breaks through quiet hours**,
  and only while a charge is wanted.
  **The not-charging alert (2026-12-06, built, not deployed; HOME-ASSISTANT.md gotcha 61):** a charge that began at 97% or more
  (`ChargeTaper.NoStallAlertFromPercent`) is never accused, because a battery at 99% takes 0 W under Force Charge and the alert had
  fired at 05:21 on 2026-12-05 and 06 for a full battery; a stall at 96% or lower still alerts. It is its own episode, entity
  `inverter-charge`, titled "Battery not charging", and **sends no follow-up**: it ends because the wish for a charge stopped, not
  because the battery charged, so neither "obeying again" nor "charging again" would be true. The write-guard and lock episodes keep
  entity `inverter`, their title and "obeying again"; a revert and a stall at once are reported as the revert only. A stall alert
  sent before this build has the old `inverter` key, and if its episode was not yet cleared when the build starts it gets one "obeying again".
- Heating: `HeatingControlService.PublishHeatingFacts` after each room-state upload (silent thermometers, flagged valve
  faults, relay unavailable in relay mode); the relay must be unavailable 10 minutes. Device batteries: `DeviceBatteryPushService`
  hands each day's readings to `DeviceBatteryLevelStore`; a cell is low when two daily readings in a row are ≤ 20%, and stays
  listed until over 30%.
- Prices (`pricesMissing`): `BatteryControlService.GetPriceFacts()`, its cached price slots for today and tomorrow (a fetch that finds
  nothing leaves none; a rate missing on one side carries the last one that day had, or leaves the slot out, and is **never priced 0**
  since 2026-12-03, built not deployed: before that a failed export fetch put 0p export on the page and in the plan for up to an hour,
  HOME-ASSISTANT.md gotcha 48; `OctopusReader` keeps its last good rates over a failed fetch and asks again after 5 minutes, the controller asks again after 5
  minutes while it has no slots, the Auto planner makes no plan from no prices, a day with a side missing is not pushed, and the page
  ignores a stored day whose export or import is 0 throughout), judged by the pure `PriceHealth`: no slots, nothing covering now,
  NaN/infinite/impossible (> 200p or < -100p), every price on a side ≤ 0 for the rest of the day, or an **exact** zero for 2 h or more.
  **Negative prices are genuine** (Agile) and never flagged. Tomorrow is due from 17:00; it must last 15 minutes; an import-side problem
  **breaks through quiet hours** (the overnight cheap-window charge cannot be planned); reminder 12 h; "Prices are back" when it clears.
  Not covered: the HA import-rate *sensor* unavailable while Octopus REST is fine (it spoils history costs, gotcha 36, not planning).
- Projection: `IAutoPlanService.LatestProjection` (ignored if over an hour old): `importCostHigh` (Σ import kWh × import pence for the
  local 17:00–midnight slots, checked 12:00–23:00, against the house's threshold, default **200p**), `solarWasted` (≥ 2 kWh of
  `clippedKwh` in today's remaining slots), `batteryFloorBeforeCheap` (a slot within 24 h at ≤ floor + 1.5% **importing at a non-cheap
  rate**, a cheap slot after it, ≥ 0.5 kWh imported before then; the floor is `MinDischargePercent`, not an Auto zone's target).

Traps worth knowing:

- **Which settings live where.** Which *types* a device gets is per device (Functions table); a type never chosen takes its default
  (`NotificationTypes.DefaultOn`). Quiet hours (default 23:00–07:00) and the import-cost threshold are per *house*, in the device-settings
  blob under `notifications` (so the app and the Functions timer can read them); both `DeviceSettingsDto` copies carry them, and
  `NotificationSettings` (in `Shared`, linked into Functions) holds the rules. Deploy Functions first or a save drops them.
- **De-duplication.** Every notification has a key; once sent it is never sent again. Keys are recorded in `notifications-sent.json`
  (key → when) only after `push-send` accepted it (any 2xx, even with no device to receive it); a failure is retried after 5 minutes.
  Things that last are *episodes*: `type:ep:entity@start` for the alert, `:rN` for the Nth reminder after the alert (inverter every 6 h,
  thermometer every 24 h), `:cleared` for the one "it is fine again" message (inverter, relay). The start comes from `EpisodeLedger`
  (`notification-episodes.json`): a condition not reported for 15 minutes has ended, so the next one is a new alert, and a restart
  in the middle of one keeps its identity. Several new alerts of one type in one check (thermometers, low batteries) become one
  notification standing for all their keys. A lost cache folder: what is still true is sent once more.
- **Quiet hours hold, never drop**: nothing is returned or recorded, so the same decision is made each minute and goes out when quiet
  hours end if it still matters ("starting soon" for an event that has begun never does).
- **A global cap**: at most 6 an hour, 2 of one type; the excess is held to a later minute rather than dropped (a deliberate change from
  the plan's "dropped": still true later, or not sent).
- **Verified here** (2026-12-02): the real `PushSender` against a stand-in push service that verifies the VAPID JWT (ES256) and decrypts
  the `aes128gcm` payload as a browser would (RFC 8291), and its handling of 201, 404, 410, 403 and 500 (`tools/push-harness`, run with
  `dotnet run --project tools/push-harness`; the unit tests cover the rest). **Not verified:** delivery through a real push service to a real phone. The
  first proof is the Send test notification button after deploying.

## In-flight work

- The **Heating 2** UI (`/heating2`, its components, `useHeatingConfig` and `heatingConfigApi`) was removed on
  2026-10-22 (owner). The heating UI is the original room-card view (`HeatingView.vue` + `RoomCard.vue`).
- The newer heating config engine (`HeatingConfigDto`, `heating-config` container,
  `HeatingConfigFunctions`) is **shipped dark**: the Functions app stores and serves it,
  but nothing in `Backend/App` references it yet, and since Heating 2 went no page edits it either. The legacy schedule stack is still what
  actually runs the house.

## Access: the house ID is the only credential

Every Functions endpoint is `AuthorizationLevel.Anonymous` and keyed by `houseId`, so **anyone with the house
ID can read and change everything** — schedules, device rules, device settings. The web app keeps it in a
cookie. Two consequences:

- **Guests use QR links instead (since 2026-10-19).** Each zone, and each layout group, can have one share
  token (Share on the zone's or group's card). The `/r/<token>` page and the `guest/*` endpoints let the holder
  set, change or cancel an override on that zone — or on every zone in that group, at any depth — within
  16–24 °C and ≤ 6 h, stored as those zones' boosts, and never see the house ID. Revoking issues a new token and
  kills the old QR; a link to a deleted group stops working. Never put the house ID in a guest-facing page, link
  or response, and never let a `guest/*` endpoint save anything but those zones' boosts — `GuestOverrideTests`
  pins that.
- **Every boost sets the exact temperature, up or down** (owner, 2026-10-19, after briefly trying "raise-only"):
  an owner's zone boost, an owner's group boost (the ⚡ on a group card — the same boost on every zone inside),
  and a guest's override all replace the schedule until they end, and boosting again changes a running one.
  Per-device rules still decide whether each heater or valve may actually run.
- **A group's boost locks everything inside it** (owner, 2026-10-19). A group boost is stored as the same boost on
  every zone inside, each tagged `boost.groupId`. While it runs, those zones and any smaller groups inside cannot
  be boosted, changed or cancelled on their own, by the owner or a guest: only that group can, or a group around
  it, whose boost supersedes it by overwriting every zone inside. Cancelling a group clears only boosts tagged
  with it. The rules are `utils/boosts.js` in the UI and `GuestOverride.LockedBy` on the server, which refuses a
  locked guest change with 409. The owner endpoints still trust the house ID, so the owner's lock is UI-only.
  Before the tag existed a group boost was indistinguishable from identical zone boosts, and cancelling one zone
  inside a boosted group left the group and the zone disagreeing.
- **The 3D house view can switch real devices** (since 2026-10-22, `/3d`; endpoints `house-devices/*`). The
  NetDaemon app decides what it may touch, in [HouseDeviceRules](Backend/App/Services/HouseDevices/HouseDeviceRules.cs)
  (pinned by `HouseDeviceRulesTests`): only switches, lights and buttons on the house's own Zigbee (`zha`), TP-Link
  and WiZ devices, and never a device the app drives itself (the boiler relay, the heater plugs, the dehumidifier
  plug, any device with a radiator valve). The car, charger, inverter, router and speakers can only be viewed. It
  re-reads the registry for every command rather than trusting the page, and waits for HA's answer. Anyone with the
  house ID can use it, like everything else here. Adding a new integration's devices to it means adding its platform
  to `ControllablePlatforms`; adding a device the app drives means adding it to `OwnedEntities` in
  `HouseDevicesService`.
- **The production house ID is short and guessable** (seven digits). That makes the owner endpoints
  effectively public to anyone who tries. Not fixed by the QR work; replacing it with a long random ID (or
  real auth) is an open follow-up.

## Conventions

- **Every command the NetDaemon app sends is retried if HA answers with an error** (owner, 2026-10-21).
  `AddServiceCallRetries` in `program.cs` wraps NetDaemon's `IHaContext` in `RetryingHaContext`, so `TurnOn()`,
  `CallService` and generated entities all go through `ServiceCallRetrier`
  ([ServiceCallRetries.cs](Backend/App/Services/ServiceCallRetries.cs)): 30 s, 1, 2, 5, 10, 15 min, then it gives
  up with an error log. A newer command to the same entity cancels a pending retry. Anything where a repeat is
  not harmless (a toggle, like the old boiler fingerbot), or that has its own retry (the boiler relay, re-checked every
  pass), uses `IConfirmedServiceCaller` / `TurnOnConfirmedAsync` instead and handles the failure itself. It must be registered after `UseNetDaemonRuntime`, and throws at startup
  if it finds no `IHaContext` to wrap (`ServiceCallRetrierTests` builds the real host to check). **NetDaemon's own
  `CallServiceAsync` extension does not wait for HA's answer** (it only logs a failure), which made the first
  version of this, deployed 2026-10-21, retry nothing: commands go as our own `CallServiceMessage` through
  `SendCommandAndReturnResponseRawAsync`, which waits up to 20 s and throws on an error *or no answer*.
  `ServiceCallAgainstRealClientTests` drives NetDaemon's real websocket client against a stand-in HA to pin that;
  never test this layer only against a fake that throws.
- **Zigbee commands go 3 seconds apart (owner, 2026-11-13; live since 21:13 GMT that day, NetDaemon `20261113211130`, commit `9d6dc76`).** The Zigbee network can be overloaded
  by too many commands at once, and there are many radiator valves, so `ServiceCallRetrier` holds every `climate` and `switch`
  command to an entity behind [CommandPacer](Backend/App/Services/CommandPacer.cs): at least `CommandPacer.Spacing` (3 s) after
  the one before, the first after a quiet spell at once. Confirmed commands (the **boiler relay**, a switch from the 3D view) go
  to the front of the queue, so the boiler is first in a pass and never waits behind valves an earlier pass queued. A
  fire-and-forget command (valves, heater plugs) waits its turn, and a newer command to the same entity **takes the place** of
  a waiting one rather than queueing a second, because the heating decides a device again on every thermometer report until
  HA shows it moved. Notifications and the inverter's commands are not paced. A pass of ten changes therefore takes about
  30 s to send, and the retries are paced too. `CommandPacerTests`.
- **A website update restarts the app's own add-on (written 2026-12-02; seen working in the add-on log at 08:35 and 08:41 GMT on 2026-12-03: "Asking the Supervisor to restart this add-on").** After the
  folder swap `AppUpdateService` hands `AddonRestarter` the job: one `POST http://supervisor/addons/self/restart` with the
  container's `SUPERVISOR_TOKEN` (never retried, never another add-on's slug, never made without that token, so a dev or
  LocalEnv copy cannot restart the house's add-on), then `StopApplication()` whatever the outcome, since a clean exit is
  not something the watchdog is trusted to restart (DEPLOYMENT.md → OTA update). `last-update-applied.json` refuses the
  same version twice in an hour so a bad `version.txt` cannot loop. The app also reports the add-on's `watchdog` and
  `boot` with its version, shown in the settings menu. Anything else that must restart the add-on goes through the same
  class, not `hassio.addon_restart` via `IHaContext` (which would be retried).
- **Copying a build over the running add-on breaks the running process; update through the website or stop the add-on first (found 2026-12-03).**
  The Deployment repo's `hardware` task copied to the share without stopping the add-on; since 2026-12-04 it stops it before
  the copy and starts it after (`preCopyCommands`/`postCopyCommands` in the git-ignored `deploy-config.json`; DEPLOYMENT.md). The running .NET process has
  `HomeAssistant.dll` mapped, so the next method it has not yet run, or the logger itself, fails with `BadImageFormatException`
  and SignalR swallows it: the `update-available` handler silently did nothing on both of the owner's presses that day
  (evidence and fix in DEPLOYMENT.md → "Why a website update did nothing"). Built, not deployed: `InstalledFiles` notices
  the replacement every 30 s and reports `filesReplaced` (the Status page row goes amber); the app polls every 2 minutes (was hourly) and
  on SignalR reconnect; a desired version older than the running build is cleared, never applied (**so `desired` can no longer be used
  to go back**); each update is recorded (`update/{houseId}` row) and the app reports `received`/`downloading`/`applying`/`restarting`/`failed`
  (`POST app-release/progress`, event `update-progress`, `GET app-release/update-status`), which the settings menu shows
  (`utils/updateProgress.js`). It does not restart the add-on by itself on a detected replacement: owner's decision.
  Deploy order Functions, app, website; the first install of this build is by the old code and gets none of it.
- **No `var` in C#** — explicit types everywhere.
- **Sentence case** for all UI text: labels, buttons, modal titles, accordions.
  "Add new room", not "Add New Room".
- Modals: fixed overlay + centred panel, base `z-index` 1000. A modal opened from another
  modal goes 100 higher, passed in as a prop.
- Frontend composables are singletons holding reactive state, auto-persisted — cookies for
  small settings, `localStorage` for structured JSON.
- Keep the docs current as you learn — see **Write back what you learn** at the top of
  this file for which doc takes what.
