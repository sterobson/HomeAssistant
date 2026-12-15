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
- Optional, for push notifications: `VapidPublicKey`, `VapidPrivateKey`, `VapidSubject` (see Push notifications below;
  without them the rest of the API works and the push endpoints answer "not set up"), and `PushSendKey`, the **master
  secret** each house's send key is derived from (without it `push-send` answers 503, `push-key` 404, and the NetDaemon app
  sends nothing)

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
| POST | `battery-history-replace` | Save a day built from the recorder. **Merges** by default: stored points the new ones repeat or contradict are deleted, the rest (the app's ten-minute readings) are kept (`BatteryHistoryMerge`; gotcha 57). `?mode=replace` deletes every stored point of the day first. Answers `{ success, pointCount, keptStoredCount, deletedStoredCount, merged }` |
| GET/POST | `battery-pricing` | Octopus price history. POST broadcasts `battery-pricing-changed` `{ date }` (since 2026-12-02; deploy this app first). `date` is any string: the NetDaemon app also stores a day's published rates, while a live override is on it, under `{date}-published` (nothing here knows; the page repeats those, not the override, on future days) |
| GET/POST | `battery-rules` | Battery zone rules: `{ rules: [...], defaultBehaviour, defaultAutoMinPercent }`. The last two (since 2026-12-02, **not yet deployed**) are what the battery does at times no zone covers: `"auto"` (the app's Auto planner, keeping at least `defaultAutoMinPercent`, 0–100) or `"selfUse"`. **Missing means Auto at 20%**, so a house that never chose (or whose blob has neither field) runs Auto in its gaps once its NetDaemon app has the setting. POST validates them (400 on any other behaviour or an out-of-range percentage) and, when a save carries neither field, as one from an older page does, keeps the stored values rather than resetting them (`Models/BatteryDefaultSettings.cs`); a GET with no blob returns neither. `Models/BatteryZoneRuleDto.cs` is a separate copy of the app's `Shared` DTO: **deploy this app first**, or a save drops the two fields. **"Aim no higher than"** (2026-12-14, **not yet deployed**): each Auto rule may carry `maxPercent` and the blob `defaultAutoMaxPercent` (the level for the gaps), integers 0-100; **missing or 100 means no limit**, and a level at or under the zone's target is treated as none by the app. POST rejects (400) a value outside 0-100 and, when a save omits `defaultAutoMaxPercent`, keeps the stored one (`BatteryDefaultSettings`); an older page that omits a rule's `maxPercent` simply stores it unset. Both are on the Functions copy of `BatteryZoneRuleDto` as well, so **deploy this app first** or a save drops them. POST broadcasts `battery-rules-changed` |
| GET | `vpp-events` | Axle VPP grid events overlapping `from`–`to` (ISO 8601; default 31 days ago to 2 days ahead, at most 400 days): `{ events: [{ start, end, direction, optedOut, cancelled, firstSeen, updatedAt }] }` (since 2026-12-01) |
| POST | `vpp-events` | The NetDaemon app uploads each event it sees from Axle, `{ events: [...] }`; stored by start time, so a re-upload replaces |
| GET | `axle-status` | The house's app's Axle status: `{ publicKey, tokenSource, tokenSetAt, lastPollAt, lastPollOk, lastError, reportedAt, pendingToken }` (since 2026-12-01) |
| POST | `axle-status` | From the NetDaemon app, after each Axle poll; broadcasts `axle-status-changed`, and `push-key-changed` when its `publicKey` is new or changed. Also carries `pushKeySource` (`web`, `settings`, `none`) |
| POST | `axle-token` | From the website: `{ encryptedToken }`, the Axle token encrypted in the browser to the app's `publicKey` (RSA-OAEP SHA-256); `""` removes it. Stored only encrypted; broadcasts `axle-token-set` (no payload) |
| GET | `axle-token` | For the app: the stored `{ encryptedToken, setAt }`, or 204 |
| GET/POST | `battery-decisions` | What the battery controller told the inverter and why: `{ decisions: [{ at, state, cause, reason, zoneRuleId, vppEventStart, batteryPercent }] }`; GET takes `from`/`to` (≤ 40 days) and adds the decision in force at `from`. POST from the app broadcasts `battery-decisions-changed` |
| GET/POST | `battery-forecast-snapshots` | The prediction made for each local day, for the battery page's forecast-vs-actual recap (2026-12-02): `{ date: 'yyyy-MM-dd', madeAt, points: [<the 7-day projection's hourly points on that day>] }`. GET `?date=` gives one (204 if none), or `?from=&to=` (≤ 62 days) gives `{ snapshots: [...] }`. POST from the app stores a snapshot **only if none exists for that house and day** (200 `{ success, stored }`, `stored: false` when one was already there), validates the date, `madeAt` and 1–25 points, and prunes rows older than 60 days. No SignalR event. Since 2026-12-10 the POST may carry `sunlight: { fetchedAt, latitude, longitude, from, wm2: [...] }`, the Open-Meteo hours the day's solar was forecast from (from a week before it was made to the end of the day; at most 384). It is stored if it reads sensibly (a bad one is dropped, the prediction is still kept). GET returns it only for `?date=…&sunlight=true`, and **never the location**: the house ID is the only credential, so read the location from table storage. Table `batteryforecastsnapshots`; the DTOs are in the shared `BatteryDecisionDto.cs`. **Deploy this app first**: an older one drops the field, and the first write for a day is the one kept |
| GET/POST | `battery-health` | Battery health (2026-12-02, not yet deployed): one row per local day from the NetDaemon app, and the summary the battery page shows. GET `?houseId=` → `{ days: [{ date, chargedKwh, dischargedKwh, fullCycles, capacityKwh, socStartPercent, socEndPercent, source ("recorder" or "history"), lifetimeChargedKwh?, lifetimeDischargedKwh?, inverterStateOfHealthPercent?, samples: [{ direction, start, end, socFrom, socTo, kwh, hours, kwhPer100 }], madeAt }], summary }`; `&index=true` leaves the samples out (the app uses it to see which days it has), `&summary=false` leaves the summary out. The summary is **worked out per request** by `BatteryHealthSummarizer` (linked from `App/Shared/Energy`) with the house's `device-settings` battery fields (`batteryCapacityKwh`, `batteryUsableCapacityKwh`, `batteryWarrantyThroughputKwh`), so it follows a settings change at once and nothing in it knows any one battery; it is `null` with no days. POST from the app replaces one day (`UpsertEntity`, so the recorder's exact row replaces an earlier history-made one), validating the date, source, sensible energies and percentages, ≤ 24 samples per day, and `madeAt`. No SignalR event, no retention: **kept indefinitely**. Table `batteryhealthdays`; the DTOs are the shared `BatteryHealthDto.cs`. Needs the `BatterySettingsDto` copy in `Models/DeviceSettingsDto.cs` to carry the five new battery-health fields or a save from the website drops them. **Deploy this app first** |
| GET/POST | `battery-plan` | The controller's plan: for the next VPP event, `{ generatedAt, event, points: [{ at, reservePercent, holdPercent, reserveCapped }], eventExceedsBattery }` every 15 minutes to its start (since 2026-12-02 only outside Auto, drawn or default: **empty when the event starts in an Auto zone**, with gaps where Auto zones fall before it; `reserveCapped` = the reserve was cut to a full battery, `eventExceedsBattery` = the event alone is more than the battery holds; both on the linked `BatteryPlanDto`/`BatteryPlanPointDto`, stored as sent, so **deploy this app first** or an older build drops them on the next POST and the page reads them as false); and, with an Auto zone or the default Auto in the gaps (`defaultBehaviour` on `battery-rules`, Auto unless chosen otherwise), `slots: [{ at, hours, action, socPercent, solarKwh, loadKwh, importKwh, exportKwh, clippedKwh, reason }]` every half hour to the end of tomorrow; and, with or without an Auto zone, the 7-day `projection: [{ at, socPercent, socMidPercent (the charge at :30 when a slot ends there, else null: for drawing only, since 2026-12-02), actionFirstHalf/reasonFirstHalf/actionSecondHalf/reasonSecondHalf (the action that held longest before and after :30, for the planned-actions strip, since 2026-12-02), solarKwh, loadKwh, carKwh (the part of loadKwh that is the owner's expected car charging, since 2026-12-02), boostKwh (the part of loadKwh that is the owner's usage boosts, since 2026-12-02, also inside loadKwh), importKwh, exportKwh, clippedKwh, costPence, action, reason, vpp }]`, one point per UTC hour from now to the end of the seventh day after today (`BatteryProjectionPointDto`, linked from `Backend/App/Shared`; stored as sent, so **deploy this app first**, or an older build drops `projection` on the next POST) (204 if none); and, only while the inverter is locked or ignoring the battery's commands (2026-12-02), `inverter: { lockState, locked, ignoringCommands, wanted, reads, since }` (`InverterStatusDto`, also linked from `Backend/App/Shared` and stored as sent, so **deploy this app first** or an older build drops `inverter` on the next POST; absent/null when fine, and the app re-sends the plan once at the end of its first check after each start so a stale warning is cleared). and `tuning` (2026-12-02: the factors the planner's forecasts are tuned by and the error behind them, `ForecastTuningDto` in `Backend/App/Shared/Energy/ForecastTuningDto.cs`, linked into this project like the others and stored as sent, so **deploy this app first** or an older build drops `tuning` on the next POST; null before the NetDaemon app has reported one, which is about once a day and when the owner flips a switch); and `dispatchPrices: [{ start, end, importPence }]` (2026-12-03, `DispatchPriceDto` on the linked `BatteryPlanDto`, stored as sent, so **deploy this app first** or an older build drops `dispatchPrices` on the next POST: the stretches in the next 7 days that a planned Octopus smart charge makes the plan price below the published rate, for the battery page's dashed "planned car charge" line; `[]` when none); and `sessions: [{ kind ("powerDown"|"powerUp"|"happyHour"), start, end, pointsPerKwh, joined }]` (2026-12-08, not yet deployed, `OctoplusSessionDto` on the linked `BatteryPlanDto`, stored as sent, so **deploy this app first** or an older build drops `sessions` on the next POST: the Octoplus sessions the battery page draws as pink bands; `[]` when none). POST from the app broadcasts `battery-plan-changed` |
| POST | `battery-scenario` | From the battery page's "What if?" panel: `{ loadFactor (0.5–2), solarFactor (0–1.5), exportAllowed }`, checked here (400 otherwise). Stores nothing: relays `battery-scenario-request` (with a new `requestId`, which it returns) to the NetDaemon app, which re-plans the 7 days with those inputs. `BatteryScenarioDto` is linked from `Backend/App/Shared`: deploy this app first |
| POST | `battery-scenario/result` | From the NetDaemon app: `{ requestId, ok, error, retry, generatedAt, projection: [BatteryProjectionPointDto] }` (up to 400 points), relayed as `battery-scenario-result` (each point written out by hand in camelCase, so the page reads it whatever the SignalR serialiser does) and not stored. The app always answers, with `ok: false` and a reason when it cannot, so the page's timeout means the app did not answer |
| POST | `tariff-whatif` | From the battery page's "Tariff what-if" panel (2026-12-02): `{ month: 'yyyy-MM', region?: 'A'-'P', export: 'outgoing' | 'fixed', tariffs?: ['iog'|'go'|'flux'|'agile'|'cosy'|'tracker'|'flexible', ...] }`, checked here (400 otherwise: `tariffs` must be known ids, each once; none or an empty list means all). Stores nothing: relays `tariff-whatif-request` (with a new `requestId`, which it returns, and every field written out by hand, `tariffs` included) to the NetDaemon app, which prices that month on those Octopus tariffs (and the house's own). `TariffWhatIfDto` is linked from `Backend/App/Shared`: **deploy this app first** |
| POST | `tariff-whatif/result` | From the NetDaemon app: `TariffWhatIfResultDto` (`requestId, ok, error, retry, final, month, region, data, actual, tariffs[], notes[]`, up to 20 tariffs), relayed as `tariff-whatif-result` in camelCase and not stored. The app sends several per request, each with everything known so far (repriced figures first, then each tariff's planned figure), the last with `final: true`; it always answers, with `ok: false` and a reason when it cannot |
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
| GET/POST | `device-settings` | Entity-ID mappings configured in the UI, plus `carCharger.expectedCharging` (since 2026-12-02): when the car is normally charged, a list of `{ id, days (the Days flags, Mon = 1 … Sun = 64), start "HH:mm", end "HH:mm" (local wall clock, next day when not later than the start), kw?, kwh? }` used only by the app's 7-day projection; stored as-is, and a field missing from `Models/DeviceSettingsDto.cs` (`ExpectedCarChargeDto`) is dropped on save. Plus `heating.boilerControlPath` — who runs the boiler (`0` the boiler thermostat, by hand, the default; `1` the app, through the boiler relay, which replaced the fingerbot on 2026-10-31 and kept its value). Also `heating.deviceRules` (since 2026-10-19): per-device heating rules keyed by entity ID, including each device's `preHeatMinutes`, `null` until first saved; stored as-is, evaluated only by the NetDaemon app. And `heating.zoneOccupancy` (since 2026-10-19): presence detector ids per zone canonical name, `null` until first saved. And `heating.areaPlacement` (since 2026-10-20): Home Assistant area name → `"room:{id}"` or `"group:{id}"`, where the UI shows that area's battery devices; presentation only, the app never reads it. And `notifications` (since 2026-12-02): house-wide push settings the NetDaemon app reads, `{ quietHoursEnabled, quietHoursStart, quietHoursEnd, importCostThresholdPence }` (`null` until first saved: quiet 23:00–07:00, 200p; the Functions timer reads the quiet hours too); which types each device receives is stored per device, see Push notifications below. Room states carry each zone's `occupancy` (its detectors and every one available) through the linked `RoomStateDto`. The rule types are the linked `App/Shared/Climate/DeviceRulesDto.cs`, but `Models/DeviceSettingsDto.cs` is a separate copy of the app's — a field missing from it is dropped on save, so deploy this app first |
| GET/POST | `device-settings` | Entity-ID mappings configured in the UI, plus `battery.usageBoosts` (since 2026-12-02, not yet deployed): the owner's one-off usage boosts, a list of `{ id, kwh, start, end, name? }` (ISO 8601 instants; a usage entry is "planned usage" to the owner since 2026-12-14 and may carry an optional **`name`**, see below) that the app adds to the forecast use of the half hours they cover, in the Auto plan and the 7-day projection, and counts as house draw for VPP events; stored as-is except that **a `name` is tidied on every POST** (`UsageBoostRetention.NormalizeNames`, via the shared `UsageBoostName.Normalize`: trimmed, empty or white space becomes none, **a name longer than 20 characters is cut to 20, never rejected**, so a save cannot fail over it; the 20 are counted as code points and an emoji is never split; built 2026-12-14, not deployed; a GET does not rewrite names; the `UsageBoostDto` copy in `Models/DeviceSettingsDto.cs` must carry `Name` or a save drops it, so deploy this app before the NetDaemon app and the website) and that **expired entries are dropped** (**since 2026-12-15, not deployed: an entry is kept for a year after it ends, for every kind, owner's request; before then an ended one was dropped at once**): `UsageBoostRetention.DropExpired` (was `DropEnded`) removes the entries that ended more than 365 days ago, and any whose times cannot be read, on every save, and on every GET, which writes the blob back (only if its ETag is unchanged) when it removed any; **so the list GET returns now holds up to a year of ended entries, and a client must ignore the ended ones itself** (the app does); an entry may start any distance ahead (up to 366 days is planned for; nothing here refuses a far one); the app ignores an ended one anyway, and a field missing from `Models/DeviceSettingsDto.cs` (`UsageBoostDto`) is dropped on save, so **deploy this app first, then the NetDaemon app, then the website**. The same list holds the other kinds of **battery boost** (since 2026-12-02, not yet deployed): each entry has an optional `kind` (`usage`, the default when missing, so older entries are unchanged; or `charge`, `hold`, `discharge`, `noExport`, the action boosts that take over the battery and win over zones, Auto and VPP events; or, since 2026-12-15 (not deployed), `level`: `{ id, kind: "level", start, end, created, targetPercent, chargeUp, dischargeDown, hold, noExport, name? }`, the one battery action with a target level and four `bool?` flags, **missing meaning false**, at least one set, `targetPercent` required unless only `hold` and/or `noExport` are set; the app, not this one, interprets them) and, for the action kinds, `targetPercent?` and `created` (they use no `kwh`); stored as-is, and **`UsageBoostRetention` drops expired ones of any kind** (one call on save and on GET). A field missing from `Models/DeviceSettingsDto.cs` (`UsageBoostDto`: `kind`, `targetPercent`, `created`, `chargeUp`, `dischargeDown`, `hold`, `noExport`) is dropped on save, so deploy this app first. No new endpoint or event: a change reaches the app through `device-settings-changed`. Plus `battery.powerDownEnabled`, `battery.powerDownSavingSessions` and `battery.powerDownExportTrim` (since 2026-12-08, not yet deployed): bools, for joining Octopus Power Downs and the export trim around them (the first two on unless `false`; the trim, which uses the inverter's remote control, off unless `true`); stored as-is, and missing from `Models/DeviceSettingsDto.cs` they are dropped on save (deploy this app first). Plus `battery.happyHourBooking` (same day, not yet deployed): a bool, on unless `false`, whether the app books Octoplus weekend Happy Hours; the same rule. Plus `carCharger.chargeFromWastedSolar` (since 2026-12-14, not yet deployed): a bool, on unless `false`, whether the app switches the car charger on (only while its mode is already Super Eco: owner, "surplus only, never import"; the vendor describes Eco as solar with a grid top-up, not verified on this unit) to take solar the Auto plan predicts would be wasted; stored as-is, and missing from `Models/DeviceSettingsDto.cs` (`CarChargerSettingsDto`) it is dropped on save (deploy this app first, then the NetDaemon app, then the website). Plus `battery.forecastTuning` (since 2026-12-02, not yet deployed): a bool, on unless `false`, whether the planner tunes its house-use forecast from how wrong it has been, and `battery.forecastTuningSolar`, a bool, off unless `true`, whether it tunes solar too; both stored as-is, and missing from `Models/DeviceSettingsDto.cs` they are dropped on save (deploy this app first). Plus `carCharger.expectedCharging` (since 2026-12-02): when the car is normally charged, a list of `{ id, days (the Days flags, Mon = 1 … Sun = 64), start "HH:mm", end "HH:mm" (local wall clock, next day when not later than the start), kw?, kwh? }` used only by the app's 7-day projection; stored as-is, and a field missing from `Models/DeviceSettingsDto.cs` (`ExpectedCarChargeDto`) is dropped on save. Plus `heating.boilerControlPath` — who runs the boiler (`0` the boiler thermostat, by hand, the default; `1` the app, through the boiler relay, which replaced the fingerbot on 2026-10-31 and kept its value). Also `heating.deviceRules` (since 2026-10-19): per-device heating rules keyed by entity ID, including each device's `preHeatMinutes`, `null` until first saved; stored as-is, evaluated only by the NetDaemon app. And `heating.zoneOccupancy` (since 2026-10-19): presence detector ids per zone canonical name, `null` until first saved. And `heating.areaPlacement` (since 2026-10-20): Home Assistant area name → `"room:{id}"` or `"group:{id}"`, where the UI shows that area's battery devices; presentation only, the app never reads it. Room states carry each zone's `occupancy` (its detectors and every one available) through the linked `RoomStateDto`. The rule types are the linked `App/Shared/Climate/DeviceRulesDto.cs`, but `Models/DeviceSettingsDto.cs` is a separate copy of the app's — a field missing from it is dropped on save, so deploy this app first |
| GET/POST | `device-batteries` | Daily battery level per **replaceable cell** — the coin cells and AAs in thermometers, TRVs, buttons and the boiler fingerbot. `GET` takes an optional `days` (default 30, max 365) and returns snapshots newest day first |

### Push notifications (built 2026-12-02, not yet deployed)

Web Push to the installed web app. The browser subscribes a device; the NetDaemon app decides when something is worth
telling the owner and asks `push-send`, which delivers it to every device of the house that has not turned that type off.
Like everything here the house ID keys subscribing a device and choosing what it receives, so **anyone with it can
subscribe devices**. Sending needs the house's own **send key** (below), which one house's app cannot use for another
house; but **anyone with a house ID can still obtain that house's key** (`push-key`, below), so the house ID remains the
credential. Types and their ids are the shared `Backend/App/Shared/Notifications/PushNotificationDtos.cs`
(14 of them, plus `test`, which is reserved for the test button and is always delivered to the device that asked).
`deviceId` is a GUID the web app makes up once per browser install.

**The 14 types**, in the order the web app lists them. A type with no stored choice takes its **default**
(`NotificationTypes.DefaultOn`): on, except `importCostHigh` and `solarWasted`, which a device must turn on. So a type added
later reaches a device that never chose it only if it is on by default, and never buzzes one that did not ask for an
opt-in type. (This replaces the first version, in which a type with no choice counted as on.)

| Group | Ids (default on unless marked off) |
|---|---|
| Energy (Axle VPP) | `vppAnnounced`, `vppCancelled`, `vppStartingSoon`, `vppResult` |
| Battery and inverter | `inverterIgnoringCommands`, `batteryFloorBeforeCheap`, `importCostHigh` (**off**), `solarWasted` (**off**), `pricesMissing` |
| System | `appOffline` |
| Heating | `thermometerSilent`, `valveFault`, `boilerRelayUnavailable` |
| Devices | `deviceBatteryLow` |

| Method | Route | Function |
|---|---|---|
| GET | `push-config` | `{ configured, publicKey }`: whether the VAPID keys are set (below), and the public key a browser subscribes with. Needs no `houseId` |
| GET | `push-subscription?houseId&deviceId` | `{ subscribed, preferences: { types: { id: bool } } }`. Never returns the endpoint or keys |
| POST | `push-subscription?houseId` | `{ deviceId, label, subscription: { endpoint, keys: { p256dh, auth } }, preferences }`: subscribe or replace a device. The endpoint must be `https`; at most 20 devices per house (409 beyond that) |
| DELETE | `push-subscription?houseId&deviceId` | Forget a device (200 even if it was not subscribed) |
| POST | `push-preferences?houseId` | `{ deviceId, preferences }`: replace a device's choices; 404 if it is not subscribed. A type with no entry takes its default (above) |
| POST | `push-test?houseId` | `{ deviceId }`: a test notification to that one device, ignoring its choices. **At most one a minute per device**: a second inside that is 429 `{ error, retryAfterSeconds }` with a `Retry-After` header (the time of the last one is `LastTestAt` on the subscription row, written before the send, conditionally on the row being unchanged so two clicks at once cannot both pass, and carried over by a re-subscribe so subscribing again cannot dodge it). 404 not subscribed; 410 and the subscription deleted if the push service says it is gone; 503 not set up |
| GET | `push-key?houseId` | `{ encryptedKey }`: **this house's** send key (below) encrypted (RSA-OAEP SHA-256, base64) to the public key the house's app last reported in `axle-status`. 404 `no-public-key` when the app has not reported a usable one (missing, malformed, too small or over 2048 characters: anyone with the house ID can post `axle-status`, so a bad key is a 404, never a 500), 404 `push-send-key-not-configured` when `PushSendKey` is unset. Never returns the key, the master or anything else in the clear; only the app holding the private key can read it |
| POST | `push-send?houseId` | From the NetDaemon app, **with this house's send key in header `X-Push-Send-Key`**: `{ type, title, body, url?, tag?, ttlSeconds?, urgency? }` → `{ sent, skipped, removed, failed }`. `skipped` = devices that turned the type off. A 404 or 410 from a push service deletes that subscription (`removed`). 503 `{ error: "push-send-key-not-configured" }` when the `PushSendKey` setting is unset or empty (it fails closed: never "open when unset"); 401 `{ error: "invalid push send key" }` when the header is missing, **another house's key, or the master key** (checked straight after `houseId`, before anything else, in constant time); 503 `{ error: "push-not-configured" }` when the VAPID keys are not set, so the app does not count it as sent; 502 if every device failed. `url` must be a path starting with `/`. 200 with `sent: 0` when no device wants it. Only this endpoint needs the key: subscribe, preferences, delete, test and config stay keyed by the house ID |

**The send key is per house** (owner, 2026-12-02: a second user cannot edit files on his Home Assistant host, and one key
shared by every host would let any one of them push to every house). `PushSendKey` (the app setting: 32 or more random
bytes, base64; never committed, never logged, never in the website, read from the environment on each request) is only the
**master secret**. A house's key is `HMAC-SHA256(PushSendKey, "push-send:" + houseId)`, base64
(`Services/PushSendKeys.cs`: `Derive`, `Check`, `EncryptFor`, with the unit tests in `Backend/Tests/PushKeyTests.cs`), worked
out on every request from the house ID the request names, so nothing per house is stored, and rotating `PushSendKey`
changes every house's key at once (each house's app notices on its next send or within 30 minutes, below). The old global key
no longer authorises sending: there was no transition period, because push was never deployed.

**Delivery to the house's app** reuses the Axle token's pattern in the other direction. The app's RSA-4096 public key is in
`axle-status`; `push-key` returns the house key encrypted to it; the app decrypts it with its private key and keeps it in
memory and in `push-key.json` in its local cache folder. `SetAxleStatus` sends the SignalR event `push-key-changed` (no
payload) **only when the reported public key is new or different from the stored one** (`PushSendKeys.ShouldAnnounce`): the
app reports after every poll and every key it receives, so an event on each post would loop for ever. The app also fetches at
start-up, when its connection returns, every 30 minutes, and (rate-limited to one in five minutes) when a send finds no key or
is refused 401, because a `PushSendKey` set or rotated after the app started is announced by nothing. The app reports where
its key came from (`web`, `settings`, `none`) as `pushKeySource` on `axle-status`; the status page shows it.

**What this protects, and what it does not.** It protects against one house's key being used for another house: a key leaked
from, or typed into, one host cannot make another house's phones buzz, and the master never leaves this app. It does **not**
make the house ID any less of a credential: anyone who has a house ID can POST an `axle-status` with a public key they
hold, then GET `push-key` and decrypt that house's key (the same exposure as the Axle token, and the same one-line fix when
real authentication arrives). Until then "the house ID alone cannot make the phones buzz" is **not** true.
The timer below sends from inside this app and needs no key. Until `PushSendKey` is set, `push-send` answers 503, `push-key`
404, and the NetDaemon app sends nothing.

**The app-offline timer** (`AppOfflineFunctions`, type `appOffline`) is described under Timer triggers.

**Deploy order:** this Functions app first (it has the endpoints, the shared DTOs, the key check and the timer, and it links
`AxleStatusDto`, whose new `pushKeySource` an older build would drop on save), then set `PushSendKey` (and the VAPID settings)
on it, then deploy the NetDaemon app (no file on the host: it is delivered its key), then the frontend. A NetDaemon app
deployed before `PushSendKey` is set here has no key (`pushKeySource: none`, an amber row on the status page) and fetches it
within 30 minutes of the setting existing. The timer starts working on the
first run after the deploy, and needs only the VAPID settings.

**App settings** (none is ever committed). `PushSendKey`: the send key above. And all three of the following, or push
reports "not set up": `VapidPublicKey` and `VapidPrivateKey`
(URL-safe base64, as `npx web-push generate-vapid-keys` prints them) and `VapidSubject`, a `mailto:` or `https:` URL the
push services (Apple, Google, Mozilla) may use to reach the sender: the owner's own, set in the Function app's
configuration. How to make and set them is in [DEPLOYMENT.md](../../DEPLOYMENT.md#web-push-vapid-keys). Changing the
public key invalidates every existing subscription (browsers refuse to push with a different key), so devices must enable
again.

Delivery uses `Lib.Net.Http.WebPush` (payload encrypted as `aes128gcm`, VAPID authentication). The payload is
`{ title, body, tag, url, type }`; the service worker always shows something, since iOS revokes a subscription that
receives a silent push. **Not verified against a real push service from this repo** (no VAPID keys and no device were
available when it was written): the first real test is the "Send test notification" button after deploying.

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
| POST | `app-release/progress` | Anonymous |
| GET | `app-release/update-status` | Anonymous |

**Update progress (2026-12-03, not yet deployed).** The website's "Update now" used to be believed: `POST desired` answered
`success` whatever happened to the signal (the send swallowed every error), and the page showed "Update signal sent" for ever.
Now each request is written to its own row, `update/{houseId}` in `AppReleaseState`, apart from the desired row because the
app clears that one (acknowledges) just before it restarts: `{ Value (version), RequestedAt, SignalSent, SignalError, Stage,
StageAt, Detail }`.

- `POST desired` writes the desired row and the request row (stage `requested`), sends `update-available`, and records whether
  the messaging service **accepted** it (`SignalRService.TrySendMessageToGroupAsync`; accepted is not received). It answers
  `{ success, version, requestedAt, signalSent }`.
- `POST progress?houseId&version&stage&detail` is the house app saying how far it has got: `received`, `downloading`,
  `applying`, `restarting` or `failed` (with a reason, 300 characters at most). Anonymous because the app holds no function key.
  It only counts for the request it names (`recorded: false` otherwise, e.g. an update set by hand) and never moves an update
  that is already `running` backwards. Sends `update-progress { version, stage, stageAt, detail }` to the house group.
- `POST running` for exactly the requested version marks the request `running` itself (also sends `update-progress`): the
  proof is the app's own report of the new version, not its claim to be restarting.
- `GET update-status?houseId` answers everything the settings menu needs in one go, with the server's clock (`serverTime`) so the
  page judges "not acknowledged yet" against it: `{ serverTime, latest, desired, running: { version, reportedAt, watchdog, boot,
  filesReplaced, diskVersion }, update: { version, requestedAt, signalSent, signalError, stage, stageAt, detail } | null }`.
- `running` also carries `filesReplaced` (a query parameter on the POST; stored only when set, so each report replaces it) and
  `diskVersion`: the app noticed the files it runs from were replaced while it was running, and what is on disk now (see
  DEPLOYMENT.md, "A deploy that copies over a running add-on"). The `version-report` event carries both.
- The event payloads are written out as explicit fields (never a `JsonElement`, which SignalR does not serialise).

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
| `AppOfflineCheck` | `0 30 1,7,13,19 * * *` (UTC, every 6 hours) | Tells the owner when a house's NetDaemon app has stopped reporting (push type `appOffline`). See below |

**`AppOfflineCheck`** (`AppOfflineFunctions.cs`; all the decisions are the pure `Services/AppOfflineDecider.cs`, pinned by
`Backend/Tests/AppOfflineDeciderTests.cs`). The app cannot report its own death, so each run looks at the signs of life it
leaves in storage, for every house that has at least one push subscription (`PushSubscriptionStorageService.GetHouseIdsAsync`,
a projection query of the partition key). With the VAPID keys unset it does nothing (logged at debug); one house failing is
logged with its ID and does not stop the others; nothing is ever thrown out of the timer.
- **Heartbeat** = the later of the newest `batteryhistory` row (the app pushes at least every 10 minutes; one one-row query
  for each of today's and yesterday's London dates and today's UTC date, since the partition is the app's local date, reading
  `RecordedAt` only) and the `room-states` blob's last-modified time (a properties call, no download; the app uploads every
  evaluation pass). Not `app-release/running`, which reports only every 6 hours.
- **Offline** when the heartbeat is more than 30 minutes old (an over-the-air or Home Assistant restart comes back inside
  that), **or** an update requested through the website is still not reported running an hour after the request. The request
  time is the `house` row's storage timestamp in `AppReleaseState`. **Limit:** the app clears that row (acknowledges) as soon
  as it has unpacked an update, just before it restarts, so an app that unpacks an update and then fails to come back is
  caught by the 30-minute heartbeat rule, not by this one; this one catches an update the app never picked up or never
  unpacked. A house that has **never** left a heartbeat never alarms.
- **State** is one row per house in `appofflinestate` (`OutageStartedAt`, `LastNotifiedAt`, `NotifiedCount`, and
  `PendingFollowUp`, which the brief did not list: see below). **One alarm** when an outage is first seen, **a reminder** 23.5
  hours after the last notification (every fourth run; the half hour absorbs timer jitter), and **one follow-up** ("The house
  app is reporting again") when it ends, only if at least one notification went out for the outage.
- **Quiet hours** are the house's own (`device-settings` → `notifications`, defaults 23:00–07:00) on the London clock, so
  they follow summer time. During them an alarm or reminder is *held*: the outage is recorded but `LastNotifiedAt` and the
  count are not, so the first run outside quiet hours sends it (an outage seen at 01:30 is told at 07:30). A follow-up that
  falls in quiet hours is held too: the outage is closed and `PendingFollowUp` is set, so the next run outside them sends it
  (dropped if the app goes down again first, since the new alarm replaces it). An outage that ends before anything was sent is
  closed silently.
- **Delivery** goes to each device that wants `appOffline` (on by default), through `PushSender`, deleting subscriptions
  the push service reports gone. If every device refuses, the outage is kept but not marked as notified, so the next run tries
  again. Tag `appOffline` (the follow-up replaces the alarm on the device), url `/`, TTL 6 hours. The text gives the time of
  the last heartbeat on the London clock (with "yesterday" or the date when it was not today), not "N hours ago", so it is
  true whenever it is read.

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

`pushsubscriptions` (since 2026-12-02) is partitioned by house ID with the device's GUID (lower-case, no braces) as row
key: `Endpoint`, `P256dh`, `Auth` (the push service address and keys: treat as secrets, never returned by any GET),
`Label`, `PreferencesJson` (`{ "types": { id: bool } }`), `CreatedAt`, `UpdatedAt`, `LastTestAt` (the test button's rate
limit; absent on rows from before 2026-12-02 and until a test is sent).

`appofflinestate` (since 2026-12-02) is partitioned by house ID with the single row key `state`: `OutageStartedAt`,
`LastNotifiedAt`, `NotifiedCount`, `PendingFollowUp`. The app-offline timer's only memory; a house with nothing to remember
has no row (it is deleted when an outage closes with nothing owed).

`batterydecisions` (since 2026-12-01) is partitioned by house ID with the decision's UTC time as
`yyyyMMddHHmmssfff` row key: one row per change of the battery's commanded state, with its `Cause` and `Reason`.
`batteryforecastsnapshots` (since 2026-12-02) is partitioned by house ID with the local date `yyyy-MM-dd` as row key
(so rows sort by day), one row per day: `MadeAt` and `PointsJson` (the hourly points as one JSON string, at most 25 of
them), and since 2026-12-10 `SunlightJson` (the sunlight forecast behind the day's solar and where it was fetched for;
absent from rows made before, and when the app had no forecast). The first row written for a day is kept (conditional add;
a 409 is not an error). `SunlightJson` has not been written to real storage yet.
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
| `push-key-changed` | `SetAxleStatus`, only when the reported public key is new or changed (the app then fetches `push-key`) |
| `battery-decisions-changed` | `PostBatteryDecisions` |
| `battery-plan-changed` | `SetBatteryPlan` |
| `battery-pricing-changed` | `SetBatteryPricing` (`{ date }`, since 2026-12-02: the app pushed that day's prices, e.g. a rate override began or ended; the battery page reloads them) |
| `battery-scenario-request` | `RequestBatteryScenario` (aimed at the **hardware app**) |
| `battery-scenario-result` | `PostBatteryScenarioResult` (aimed at the browser, matched by `requestId`) |
| `tariff-whatif-request` | `RequestTariffWhatIf` (aimed at the **hardware app**) |
| `tariff-whatif-result` | `PostTariffWhatIfResult` (aimed at the browser, matched by `requestId`; several per request) |
| `start-power-monitor` | `StartPowerMonitor` |
| `power-snapshot` | `PostPowerSnapshot` |
| `update-available` | `SetDesiredAppVersion` (to the house app: `{ version }`) |
| `update-progress` | `ReportAppUpdateProgress`, `SetRunningAppVersion` (to the browser: `{ version, stage, stageAt, detail }`) |
| `version-report` | `SetRunningAppVersion` (`{ version, watchdog, boot, filesReplaced, diskVersion }`) |
| `house-devices-changed` | `SetHouseDevices` |
| `house-devices-watch` | `WatchHouseDevices` |
| `house-device-states` | `PostHouseDeviceStates` |
| `house-device-command` | `SendHouseDeviceCommand` |
| `house-device-command-result` | `PostHouseDeviceCommandResult` |

The `backfill-*`, `start-power-monitor`, `house-devices-watch`, `house-device-command` and `battery-scenario-request` and `tariff-whatif-request` events are commands aimed
at the **hardware app**, not the browser: the API has no Home Assistant access, so it asks the NetDaemon
app to do the work and push results back.
