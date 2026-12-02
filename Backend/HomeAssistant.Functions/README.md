# API (Azure Functions)

The HTTP API and persistence layer for the house. Azure Functions on the **isolated
worker** model (`net10.0`). Serves the Vue frontend and acts as the sync point between
the frontend and the NetDaemon hardware app in `../App`.

Deployed to slot `homeassistant-prod-functions` — see [../../DEPLOYMENT.md](../../DEPLOYMENT.md).

## Running locally

```bash
func start                          # http://localhost:7071/api
```

Needs Azure Functions Core Tools and a `local.settings.json` (git-ignored). Storage can
be Azurite — the deploy tool's `local` environment starts one on blob 10030, queue 10031,
table 10032.

App settings required in production:

- `AzureWebJobsStorage`
- `ScheduleStorageConnectionString` — **every** storage service reads this one connection
  string, for both Blob and Table
- `AzureSignalRConnectionString`

There is a Bruno collection in `Bruno/` for manual request testing, including
`set-schedules.bru`.

**Room names.** `RoomDto` has two: `name` is the canonical one and is the join key the
NetDaemon app matches on to find a room's hardware, so changing it silently unbinds the
room; `displayName` is optional, UI-only, and safe to change. The heating UI edits
`displayName` and leaves `name` alone. `POST /schedules` replaces the whole blob with
whatever it is sent, so a client that omits `displayName` will wipe it for every room.

`layout` is a third, separate thing: an ordered tree of rooms and groups (groups hold more nodes, to any
depth) saying how the UI arranges the rooms, plus `RoomDto.icon` for an emoji beside a room. Nothing server-side
reads either. A room missing from the tree shows at the end of the top level, and a node naming a room that no
longer exists is skipped. Both are subject to the same whole-blob replacement rule as `displayName`.

## Conventions

- **Scoped by `houseId`.** Nearly every endpoint takes a `?houseId=` query parameter and
  uses it as the blob name or partition key. A missing or blank value is a 400.
- **camelCase JSON, flexible enums.** `JsonConfiguration` configures both the worker and
  ASP.NET Core serializer options so enums deserialize from either strings or numbers,
  and properties serialize as camelCase for the frontend.
- **No tests.** `Backend/Tests` covers the NetDaemon app only. Shared DTO serialization is
  covered indirectly by `JsonSerializationTests` there.

## Authentication — none, in practice

Every HTTP trigger is `AuthorizationLevel.Anonymous` except two:

| Endpoint | Level |
|---|---|
| `POST /api/app-release/desired` | `Function` |
| `POST /api/app-release/upload` | `Function` |

There is no worker middleware and no custom key validation in this project. The
`x-functions-key` header the frontend sends is ignored by every other endpoint, as is
`X-Localhost-Key`. Anyone who knows the host name and a `houseId` can read and write
schedules, heating config, battery rules, device settings and history.

If you close this, the data endpoints are the ones that matter, and rotating the key
achieves nothing until they require one. See
[../../Frontend/ENVIRONMENT_SETUP.md](../../Frontend/ENVIRONMENT_SETUP.md).

## Endpoints

### Heating

| Method | Route | Function |
|---|---|---|
| GET/POST | `schedules` | Room schedules — the legacy model that actually runs the house |
| GET/POST | `room-states` | Live room temperature, heating state, active track, `devices` (the HA entities each zone is bound to, with their state) and `occupancy` (the zone's presence detectors), plus a house-wide `boiler`: `{ appControlsBoiler, believedOn, since, relayAvailable }` (`relayAvailable` since 2026-12-02, for the website's status page: false when the relay reads unavailable or unknown, null outside relay mode, absent from an older app), what the app has the boiler doing (since 2026-10-19; since 2026-10-31 `believedOn` is the state the boiler relay is kept in, before that a belief from fingerbot presses), and `batteries`: every replaceable battery `{ entityId, name, percent, area, deviceEntityIds }` for the UI's low-battery icons (since 2026-10-20). Since 2026-10-21 also each room's `waitingForOccupancyTrackIds`, and heater plugs carry the warm-up fields valves do; since 2026-10-31 each room's `thermometerSilentSince` (when its thermometer last reported, while it is silent and the zone gets no heat; null otherwise); since 2026-10-23 a valve going by another valve's warm-up rate carries `heatingRateFromEntityId`, and every valve carries `valveHealth` (`[{ kind, flagged, count, lastSeenAt, lastSeenDetail, fromTemperature, toTemperature, minutes, lastOkAt }]`, what the app has seen it do wrong). The shape is the shared `RoomStateDto`, so a field the deployed Functions build doesn't know is dropped on save: deploy Functions before or with the NetDaemon app. Each upload's `boiler` is also recorded in `boilerhistory` when it differs from the newest row there |
| GET | `boiler-history` | The boiler's on/off history (since 2026-10-21): `hours` (1–744, default 48) → `{ from, to, before, events: [{ at, on, appControlsBoiler, inferred }] }`, oldest first, with `before` the newest change before the window. Written by `SetRoomStates`, not by any endpoint; `inferred` rows were backfilled from the radiator valves by `tools/ha/boiler-history-backfill.cjs` |
| GET | `room-history` | Temperature history for one room over a date range. Each point carries `heatingActive` and, since 2026-11-03, `heatingFromBoiler` and `heatingFromElectric` (radiator valve or towel rail, and heater plug; null on older points, which did not say) |
| GET/POST | `heating-config` | Newer device/rule config model — **stored but not yet consumed** by the NetDaemon app |
| GET/POST | `house-details` | House name and occupancy |
| GET/POST | `room-shares`, POST `room-shares/revoke` | Owner side of the QR links (since 2026-10-19): list, get-or-create, and revoke-and-reissue the share token of a zone (`roomId=`) or a layout group (`groupId=`). House-ID keyed like everything else |
| GET | `guest/room?token=` | Guest side: `{ kind: 'zone'|'group', name, icon, lockedBy, zones: [{ name, icon, currentTemperature, targetTemperature, heatingActive }], override, limits }` — a group lists every zone in it at any depth. `lockedBy` names the group around the target whose boost is running (null otherwise); while it is set, `guest/override` and `guest/override/cancel` return **409** (`GuestOverride.LockedBy`). A group's `override` is only its own boost (tagged `boost.groupId`). **Token only — never takes or returns the house ID** |
| POST | `guest/override?token=`, `guest/override/cancel?token=` | Set or change (`{ temperature, durationMinutes }`, 16–24 °C, ≤ 360 min, enforced here) or cancel the boost on the token's zone or on every zone in its group; a new override replaces a running one. Saves the schedules blob and sends `schedules-changed`, like an owner save. Cannot touch schedules, other zones or anything else. Logic in the linked `App/Shared/Climate/GuestOverride.cs`, tested in `Backend/Tests/GuestOverrideTests.cs` |

**Security model.** Every endpoint is `AuthorizationLevel.Anonymous`; for owner endpoints the house ID is the
only credential, so anyone who has it can do everything. The QR links exist so a guest never needs it: a
share token (128 random bits) resolves server-side to one house and zone, and the `guest/*` endpoints can only
change that zone's boost. A guest who was never given the house ID cannot reach anything else.

`GetSchedules` has one behaviour worth knowing: rooms that exist in `room-states` but not
in the schedules blob are synthesized into the response with the default name
`Room {id}`.

### Energy and battery

| Method | Route | Function |
|---|---|---|
| GET | `battery-history` | Battery state history |
| POST | `battery-state` | Push a battery state sample |
| POST | `battery-history-backfill` | Request a backfill |
| POST | `battery-history-replace` | Replace a range |
| GET/POST | `battery-pricing` | Octopus price history. POST broadcasts `battery-pricing-changed` `{ date }` (since 2026-12-02; deploy this app first) |
| GET/POST | `battery-rules` | Battery zone rules: `{ rules: [...], defaultBehaviour, defaultAutoMinPercent }`. The last two (since 2026-12-02, **not yet deployed**) are what the battery does at times no zone covers: `"auto"` (the app's Auto planner, keeping at least `defaultAutoMinPercent`, 0–100) or `"selfUse"`. **Missing means Auto at 20%**, so a house that never chose (or whose blob has neither field) runs Auto in its gaps once its NetDaemon app has the setting. POST validates them (400 on any other behaviour or an out-of-range percentage) and, when a save carries neither field, as one from an older page does, keeps the stored values rather than resetting them (`Models/BatteryDefaultSettings.cs`); a GET with no blob returns neither. `Models/BatteryZoneRuleDto.cs` is a separate copy of the app's `Shared` DTO: **deploy this app first**, or a save drops the two fields. POST broadcasts `battery-rules-changed` |
| GET | `vpp-events` | Axle VPP grid events overlapping `from`–`to` (ISO 8601; default 31 days ago to 2 days ahead, at most 400 days): `{ events: [{ start, end, direction, optedOut, cancelled, firstSeen, updatedAt }] }` (since 2026-12-01) |
| POST | `vpp-events` | The NetDaemon app uploads each event it sees from Axle, `{ events: [...] }`; stored by start time, so a re-upload replaces |
| GET | `axle-status` | The house's app's Axle status: `{ publicKey, tokenSource, tokenSetAt, lastPollAt, lastPollOk, lastError, reportedAt, pendingToken }` (since 2026-12-01) |
| POST | `axle-status` | From the NetDaemon app, after each Axle poll; broadcasts `axle-status-changed` |
| POST | `axle-token` | From the website: `{ encryptedToken }`, the Axle token encrypted in the browser to the app's `publicKey` (RSA-OAEP SHA-256); `""` removes it. Stored only encrypted; broadcasts `axle-token-set` (no payload) |
| GET | `axle-token` | For the app: the stored `{ encryptedToken, setAt }`, or 204 |
| GET/POST | `battery-decisions` | What the battery controller told the inverter and why: `{ decisions: [{ at, state, cause, reason, zoneRuleId, vppEventStart, batteryPercent }] }`; GET takes `from`/`to` (≤ 40 days) and adds the decision in force at `from`. POST from the app broadcasts `battery-decisions-changed` |
| GET/POST | `battery-forecast-snapshots` | The prediction made for each local day, for the battery page's forecast-vs-actual recap (2026-12-02): `{ date: 'yyyy-MM-dd', madeAt, points: [<the 7-day projection's hourly points on that day>] }`. GET `?date=` gives one (204 if none), or `?from=&to=` (≤ 62 days) gives `{ snapshots: [...] }`. POST from the app stores a snapshot **only if none exists for that house and day** (200 `{ success, stored }`, `stored: false` when one was already there), validates the date, `madeAt` and 1–25 points, and prunes rows older than 60 days. No SignalR event. Table `batteryforecastsnapshots`; the DTO is in the shared `BatteryDecisionDto.cs`. **Deploy this app first** |
| GET/POST | `battery-health` | Battery health (2026-12-02, not yet deployed): one row per local day from the NetDaemon app, and the summary the battery page shows. GET `?houseId=` → `{ days: [{ date, chargedKwh, dischargedKwh, fullCycles, capacityKwh, socStartPercent, socEndPercent, source ("recorder" or "history"), lifetimeChargedKwh?, lifetimeDischargedKwh?, inverterStateOfHealthPercent?, samples: [{ direction, start, end, socFrom, socTo, kwh, hours, kwhPer100 }], madeAt }], summary }`; `&index=true` leaves the samples out (the app uses it to see which days it has), `&summary=false` leaves the summary out. The summary is **worked out per request** by `BatteryHealthSummarizer` (linked from `App/Shared/Energy`) with the house's `device-settings` battery fields (`batteryCapacityKwh`, `batteryUsableCapacityKwh`, `batteryWarrantyThroughputKwh`), so it follows a settings change at once and nothing in it knows any one battery; it is `null` with no days. POST from the app replaces one day (`UpsertEntity`, so the recorder's exact row replaces an earlier history-made one), validating the date, source, sensible energies and percentages, ≤ 24 samples per day, and `madeAt`. No SignalR event, no retention: **kept indefinitely**. Table `batteryhealthdays`; the DTOs are the shared `BatteryHealthDto.cs`. Needs the `BatterySettingsDto` copy in `Models/DeviceSettingsDto.cs` to carry the five new battery-health fields or a save from the website drops them. **Deploy this app first** |
| GET/POST | `battery-plan` | The controller's plan: for the next VPP event, `{ generatedAt, event, points: [{ at, reservePercent, holdPercent, reserveCapped }], eventExceedsBattery }` every 15 minutes to its start (since 2026-12-02 only outside Auto, drawn or default: **empty when the event starts in an Auto zone**, with gaps where Auto zones fall before it; `reserveCapped` = the reserve was cut to a full battery, `eventExceedsBattery` = the event alone is more than the battery holds; both on the linked `BatteryPlanDto`/`BatteryPlanPointDto`, stored as sent, so **deploy this app first** or an older build drops them on the next POST and the page reads them as false); and, with an Auto zone or the default Auto in the gaps (`defaultBehaviour` on `battery-rules`, Auto unless chosen otherwise), `slots: [{ at, hours, action, socPercent, solarKwh, loadKwh, importKwh, exportKwh, clippedKwh, reason }]` every half hour to the end of tomorrow; and, with or without an Auto zone, the 7-day `projection: [{ at, socPercent, socMidPercent (the charge at :30 when a slot ends there, else null: for drawing only, since 2026-12-02), actionFirstHalf/reasonFirstHalf/actionSecondHalf/reasonSecondHalf (the action that held longest before and after :30, for the planned-actions strip, since 2026-12-02), solarKwh, loadKwh, carKwh (the part of loadKwh that is the owner's expected car charging, since 2026-12-02), boostKwh (the part of loadKwh that is the owner's usage boosts, since 2026-12-02, also inside loadKwh), importKwh, exportKwh, clippedKwh, costPence, action, reason, vpp }]`, one point per UTC hour from now to the end of the seventh day after today (`BatteryProjectionPointDto`, linked from `Backend/App/Shared`; stored as sent, so **deploy this app first**, or an older build drops `projection` on the next POST) (204 if none); and, only while the inverter is locked or ignoring the battery's commands (2026-12-02), `inverter: { lockState, locked, ignoringCommands, wanted, reads, since }` (`InverterStatusDto`, also linked from `Backend/App/Shared` and stored as sent, so **deploy this app first** or an older build drops `inverter` on the next POST; absent/null when fine, and the app re-sends the plan once at the end of its first check after each start so a stale warning is cleared). POST from the app broadcasts `battery-plan-changed` |
| POST | `battery-scenario` | From the battery page's "What if?" panel: `{ loadFactor (0.5–2), solarFactor (0–1.5), exportAllowed }`, checked here (400 otherwise). Stores nothing: relays `battery-scenario-request` (with a new `requestId`, which it returns) to the NetDaemon app, which re-plans the 7 days with those inputs. `BatteryScenarioDto` is linked from `Backend/App/Shared`: deploy this app first |
| POST | `battery-scenario/result` | From the NetDaemon app: `{ requestId, ok, error, retry, generatedAt, projection: [BatteryProjectionPointDto] }` (up to 400 points), relayed as `battery-scenario-result` (each point written out by hand in camelCase, so the page reads it whatever the SignalR serialiser does) and not stored. The app always answers, with `ok: false` and a reason when it cannot, so the page's timeout means the app did not answer |
| GET | `energy-history` | One day of hourly energy data. Each hour also carries `vppExportKwh` (net kWh exported during Axle export events) and `vppEarningsPence` (that × 100p, an estimate), since 2026-12-01; older hours lack them |
| GET | `energy-history-range` | A date range |
| POST | `energy-history` | Push one hour |
| POST | `energy-history-replace` | Replace one day |
| POST | `energy-history-bulk-replace` | Replace many days |
| POST | `energy-history-backfill` | Request a backfill |
| POST | `power-monitor/start` | Begin a live power-monitoring session |
| POST | `power-monitor/snapshot` | Push a snapshot, fanned out over SignalR |

### Device setup

| Method | Route | Function |
|---|---|---|
| GET/POST | `entities` | The Home Assistant entity list, pushed by the hardware app so the UI can offer pickers |
| GET/POST | `device-settings` | Entity-ID mappings configured in the UI, plus `battery.usageBoosts` (since 2026-12-02, not yet deployed): the owner's one-off usage boosts, a list of `{ id, kwh, start, end }` (ISO 8601 instants) that the app adds to the forecast use of the half hours they cover, in the Auto plan and the 7-day projection, and counts as house draw for VPP events; stored as-is except that **ended boosts are dropped** (no history, owner 2026-12-02): `UsageBoostRetention.DropEnded` runs on every save, and on every GET, which writes the blob back (only if its ETag is unchanged) when it removed any; the app ignores an ended one anyway, and a field missing from `Models/DeviceSettingsDto.cs` (`UsageBoostDto`) is dropped on save, so **deploy this app first, then the NetDaemon app, then the website**. Plus `carCharger.expectedCharging` (since 2026-12-02): when the car is normally charged, a list of `{ id, days (the Days flags, Mon = 1 … Sun = 64), start "HH:mm", end "HH:mm" (local wall clock, next day when not later than the start), kw?, kwh? }` used only by the app's 7-day projection; stored as-is, and a field missing from `Models/DeviceSettingsDto.cs` (`ExpectedCarChargeDto`) is dropped on save. Plus `heating.boilerControlPath` — who runs the boiler (`0` the boiler thermostat, by hand, the default; `1` the app, through the boiler relay, which replaced the fingerbot on 2026-10-31 and kept its value). Also `heating.deviceRules` (since 2026-10-19): per-device heating rules keyed by entity ID, including each device's `preHeatMinutes`, `null` until first saved; stored as-is, evaluated only by the NetDaemon app. And `heating.zoneOccupancy` (since 2026-10-19): presence detector ids per zone canonical name, `null` until first saved. And `heating.areaPlacement` (since 2026-10-20): Home Assistant area name → `"room:{id}"` or `"group:{id}"`, where the UI shows that area's battery devices; presentation only, the app never reads it. Room states carry each zone's `occupancy` (its detectors and every one available) through the linked `RoomStateDto`. The rule types are the linked `App/Shared/Climate/DeviceRulesDto.cs`, but `Models/DeviceSettingsDto.cs` is a separate copy of the app's — a field missing from it is dropped on save, so deploy this app first |
| GET/POST | `device-batteries` | Daily battery level per **replaceable cell** — the coin cells and AAs in thermometers, TRVs, buttons and the boiler fingerbot. `GET` takes an optional `days` (default 30, max 365) and returns snapshots newest day first |

### 3D house view (since 2026-10-22)

This app only stores and relays; the NetDaemon app decides what may be controlled (`HouseDeviceRules`) and refuses
anything else, so a command this app accepts is not necessarily run.

| Method | Route | Function |
|---|---|---|
| GET | `house-devices` | The newest device snapshot (`HouseDevicesDto`, linked from `App/Shared`): every HA device with its entities' states, each entity's allowed `actions` and, when it may not be controlled, `controlledBy` (why). Since 2026-10-22 also `zigbee`: ZHA's neighbour tables as `{ nodes: [{ deviceId, role, available }], links: [{ from, to, lqi, relationship }] }` by device registry ID, read by the NetDaemon app (`ZigbeeMeshReader`, websocket `zha/devices`) with each snapshot, or null if ZHA couldn't be asked; the Zigbee hub is included as a device although it has no entities |
| POST | `house-devices` | From the NetDaemon app: stores a snapshot in `house-devices`, then sends `house-devices-changed` |
| POST | `house-devices/watch` | From the page, on opening and every 4 minutes: sends `house-devices-watch`, and the app streams states for the next 10 minutes |
| POST | `house-devices/states` | From the NetDaemon app: a batch of `{ entityId, state }` (at most 500), relayed as `house-device-states`, not stored |
| POST | `house-devices/command` | From the page: `{ entityId, action }`, action one of `turn_on`, `turn_off`, `toggle`, `press`. Relayed as `house-device-command` with a new `commandId`, which it returns |
| POST | `house-devices/command-result` | From the NetDaemon app: `{ commandId, entityId, ok, message }`, relayed as `house-device-command-result` |

`device-batteries` is not the SolaX home battery; that is `battery-history` above, pushed
every ten minutes. This one is about which cells need replacing. Two things it guarantees:

- **One row per device per day.** The row key is derived from the UTC date alone, so the
  app pushing more than once a day — it re-checks every four hours and on every restart —
  replaces that day's row instead of duplicating it.
- **`unavailable` is recorded as `isAvailable: false` with a null percent, never 0%.** A
  device that has fallen off the mesh has not reported a flat battery, and a run of
  unavailable days is the signal worth seeing. The boiler fingerbot is exactly this case.

### OTA updates

| Method | Route | Auth |
|---|---|---|
| GET | `app-release/latest` | Anonymous |
| GET | `app-release/desired` | Anonymous |
| POST | `app-release/desired` | **Function** |
| GET | `app-release/download` | Anonymous |
| POST | `app-release/upload` | **Function** |
| GET/POST | `app-release/running` | Anonymous |
| POST | `app-release/acknowledge` | Anonymous |

`app-release/running` also carries the NetDaemon add-on's `watchdog` (`true`/`false`) and `boot` (`auto`/`manual`),
as the app read them from the Home Assistant Supervisor: optional query parameters on the POST, returned (with
`version` and `reportedAt`) by the GET and sent in the `version-report` event. A report without them stores
nothing for them (the row is replaced), so an older app shows no watchdog on the website rather than a wrong
one. Backward compatible both ways, but **deploy the Functions app before the NetDaemon app**, or the new app's
report is stored without them.

**Deploying the "outside zones" battery setting** (2026-12-02): Functions first (it must know `defaultBehaviour` and
`defaultAutoMinPercent` on `battery-rules`, or a save from the page drops them), then the NetDaemon app on each house,
then the website. Until a house's app is updated it ignores the setting and keeps self-use in its gaps, while the page
(already updated) draws them as Auto: for that window the chart and the house disagree. Once a house's app has it, a
house with no saved choice (missing = Auto at 20%) runs Auto in every gap, Kevin's included, whatever its owner did.

### Health and real-time

| Method | Route | Function |
|---|---|---|
| GET/HEAD | `health` | Liveness |
| GET | `version` | The `DeploymentVersion` baked in at build time — use this to tell what is deployed |
| GET/POST | `signalr/negotiate` | SignalR handshake |
| POST | `signalr/add-to-group` | Join a house group |
| POST | `signalr/send-test-message` | Diagnostics |

### Timer triggers

| Function | Schedule | Does |
|---|---|---|
| `DailyHistorySimplify` | `0 30 1 * * *` | Thins stored history daily at 01:30 |
| `CleanupOldHistory` | `0 0 3 * * *` | Prunes old room history at 03:00 |

## Storage

One connection string, many containers and tables.

**Blob containers** — `schedules`, `room-states`, `house-details`, `entities`,
`device-settings`, `heating-config`, `battery-rules`, `app-releases`, `house-devices`.

Most are a single JSON blob per house, named `{houseId}.json`.

**Tables** — `batteryhistory`, `energypricehistory`, `energyhistory`, `roomhistory`,
`devicebatteryhistory`, `AppReleaseState`, `RoomShares` (PartitionKey house ID, RowKey share token, `RoomId`
for a zone or `GroupId` for a layout group, `CreatedAt`; one live token per zone or group; looked up by RowKey
for guests).

`devicebatteryhistory` is partitioned by `{houseId}_{entityId}` with an inverted-date row
key, so one device's history is a single partition scan and the newest day sorts first.

`boilerhistory` (since 2026-10-21) is partitioned by house ID with inverted ticks of the change's time as row key:
`At`, `On`, `AppControlsBoiler`, `Inferred`. One row per change of the app's belief or control path (a corrective
press, which keeps the belief, is not a change). Inferred rows are a backfill worked out from the radiator valves
(`tools/ha/boiler-history-backfill.cjs`, which never writes at or after the app's first own row and replaces its own
earlier rows on each `--apply`).

`vppevents` (since 2026-12-01) is partitioned by house ID with the event's UTC start as `yyyyMMddHHmmss` row key:
`Start`, `End`, `Direction`, `OptedOut`, `Cancelled`, `FirstSeen`, `UpdatedAt`. Axle's API shows only the current or
next event, so this table is the only history of them; the NetDaemon app reads it back at startup to price past hours.
The DTO is the shared `Backend/App/Shared/Energy/VppEventDto.cs`.

`batterydecisions` (since 2026-12-01) is partitioned by house ID with the decision's UTC time as
`yyyyMMddHHmmssfff` row key: one row per change of the battery's commanded state, with its `Cause` and `Reason`.
`batteryforecastsnapshots` (since 2026-12-02) is partitioned by house ID with the local date `yyyy-MM-dd` as row key
(so rows sort by day), one row per day: `MadeAt` and `PointsJson` (the hourly points as one JSON string, at most 25 of
them). The first row written for a day is kept (conditional add; a 409 is not an error). Built but never run against
real storage: only the app's side is tested.
`batteryhealthdays` (since 2026-12-02) is partitioned by house ID with the local date `yyyy-MM-dd` as row key: the day's numbers
as columns and its capacity samples as one `SamplesJson` string. Upserted (replace), never pruned. Never run against real
storage: the NetDaemon side was only tested with fakes and a replay, and the record mapping by a round-trip test.
**Deploy order for battery health: this app, then the NetDaemon app on each house, then the website.** This app first because it
links the DTOs and its `BatterySettingsDto` copy must know the new fields before the website saves them; the NetDaemon app
then finds `battery-health` to post to (an older Functions app answers 404, and the service retries every 15 minutes, up to 4
times, then waits for 03:00 the next day); the website last (an older Functions app answers its GET with 404, which it shows
as "no figures yet").
Blob containers `axle` (`{houseId}.json`: the app's Axle status and public key, and the website's token, encrypted to
that key; never in the clear) and `battery-plan` (`{houseId}.json`, the current VPP plan) are from the same day.

## SignalR

Clients join a group named `house-{houseId}` via `signalr/negotiate` and
`signalr/add-to-group`. Writes then broadcast a change event to that group, so the
frontend and the hardware app refresh without polling.

Events emitted by this project, in full:

| Event | Emitted by |
|---|---|
| `schedules-changed` | `SetSchedules` |
| `room-states-changed` | `SetRoomStates` |
| `heating-config-changed` | `SetHeatingConfig` |
| `device-settings-changed` | `SetDeviceSettings` |
| `battery-state-changed` | `SetBatteryState` |
| `battery-rules-changed` | `SetBatteryRules` |
| `battery-history-replaced` | `ReplaceBatteryHistory` |
| `backfill-battery-history` | `RequestBatteryHistoryBackfill` |
| `energy-history-changed` | `PostEnergyHour` |
| `energy-history-replaced` | `ReplaceEnergyHistory`, `BulkReplaceEnergyHistory` |
| `backfill-energy-history` | `RequestEnergyHistoryBackfill` |
| `vpp-events-changed` | `PostVppEvents`, when an event is new or changed |
| `axle-status-changed` | `SetAxleStatus` |
| `axle-token-set` | `SetAxleToken` (the app then fetches `axle-token`) |
| `battery-decisions-changed` | `PostBatteryDecisions` |
| `battery-plan-changed` | `SetBatteryPlan` |
| `battery-pricing-changed` | `SetBatteryPricing` (`{ date }`, since 2026-12-02: the app pushed that day's prices, e.g. a rate override began or ended; the battery page reloads them) |
| `battery-scenario-request` | `RequestBatteryScenario` (aimed at the **hardware app**) |
| `battery-scenario-result` | `PostBatteryScenarioResult` (aimed at the browser, matched by `requestId`) |
| `start-power-monitor` | `StartPowerMonitor` |
| `power-snapshot` | `PostPowerSnapshot` |
| `update-available` | `SetDesiredAppVersion` |
| `version-report` | `SetRunningAppVersion` |
| `house-devices-changed` | `SetHouseDevices` |
| `house-devices-watch` | `WatchHouseDevices` |
| `house-device-states` | `PostHouseDeviceStates` |
| `house-device-command` | `SendHouseDeviceCommand` |
| `house-device-command-result` | `PostHouseDeviceCommandResult` |

The `backfill-*`, `start-power-monitor`, `house-devices-watch`, `house-device-command` and `battery-scenario-request` events are commands aimed
at the **hardware app**, not the browser: the API has no Home Assistant access, so it asks the NetDaemon
app to do the work and push results back.
