# Home Assistant scripts

Small Node scripts for inspecting and setting up the live Home Assistant instance from a dev
machine. Read [HOME-ASSISTANT.md](../../HOME-ASSISTANT.md) first: these scripts already apply its
gotchas, but the results still need interpreting with them in mind.

Run them from the repo root. They need Node 20+ and the `ws` package from `Frontend/node_modules`
(`cd Frontend && npm install` once). The token is read from the git-ignored
`Backend/App/appsettings.secrets*.json` files and is never printed. Set `HA_HOST` to override
`homeassistant.local:8123`.

| Script | Writes? | What it answers |
|---|---|---|
| `entity-history.cjs <entity_id> [...] [--hours 48]` | no | Current state plus real transitions from the recorder. Use it for "when did this really fail / come back", never `last_changed` |
| `entity-gaps.cjs <entity_id> [...] [--over 180] [--days 10]` | no | How long a group of entities goes without changing (median, p99, p99.9, longest, and every gap over `--over` seconds): the number to pick a "has gone quiet" limit from. Run on the Hypervolt's grid, house, CT and EV power and current for gotcha 62 (2026-12-06) |
| `dispatches.cjs` | no | Octopus Intelligent's `planned_dispatches` and `completed_dispatches` as HA's intelligent dispatching sensors hold them now (what the app's Auto plan reads), with each sensor's `last_updated`. The integration re-plans at about :28 and :58 each half hour, and cleared the planned list within 4 minutes of the car being unplugged (2026-12-04, 14:15 → 14:19:28). Completed dispatches carry negative `charge_in_kwh` |
| `octoplus.cjs` | no | Octoplus Power Down and Saving Session events as HA holds them (offered, and the last five joined), the weekend Happy Hour slots, hours to spend and Power Down baselines, and the inverter's export limit with the range the number accepts. After a session is announced, its id appearing under joined is the only proof it was joined. Joins and books nothing and writes nothing; account and meter numbers are not printed |
| `remote-export-test.cjs [--watts 1000] [--seconds 120]` | no (dry run) | What the supervised remote-control export would send, the entities' values now, and whether it is safe to start (use mode Smart Schedule, not locked, remote control off, battery 30 to 95%) |
| `remote-export-test.cjs --apply [--watts 1000] [--seconds 120]` | **yes (moves energy)** | **Only with the owner watching; never run yet.** Discharges the battery to the grid by SolaX remote control ("Enabled Grid Control") as the app's trimmed export would, prints grid power and the remote control sensors every 5 s, then switches remote control off and reads it back (also on Ctrl+C; the autorepeat is the test's length, so it ends by itself if the script dies). Never writes the export limit or the use mode. HOME-ASSISTANT.md gotcha 66 |
| `charger-lock-test.cjs [--seconds 90]` | no (dry run) | What locking the Hypervolt would do: the lock (`switch.hypervolt_lock_state`), charging switch, charge mode, plug sensor and current as they read now, and whether it is safe to start (the lock must read off: the script never unlocks a charger it did not lock). Reads only |
| `charger-lock-test.cjs --apply [--seconds 90]` | **yes (the real charger)** | **Only with the owner watching; never run yet.** Locks the charger the way the app does for a VPP export event or a joined Power Down, prints the lock, charging switch, mode and current every 5 s for the test's length, then unlocks and reads it back (also on Ctrl+C, and it retries the unlock three times). Never touches the charging switch, the charge mode or the inverter. Answers the unproven parts in CLAUDE.md "The car charger is locked for a VPP export event": does the lock read on within 30 s, does a running charge stop, does Super Eco still turn the charging switch on, and what does the charger do on unlock |
| `solar-backtest.cjs [--from 2026-03-01] [--to …] [--out f.json] [--dash dir] [--offline]` | no | Backtest of next-day solar and house-use forecasts (2026-12-01): each day predicted only from the days before it and Open-Meteo's day-ahead forecast as it stood then ("previous runs" API), scored against the Functions energy history. Prints each model's error; `--dash` writes the files behind the "Solar forecast backtest" dashboard. Its raw inputs (hourly solar and use, sunlight and cloud as observed and as forecast the day before) are kept in **`analysis/battery/history.json`**, committed so experiments always have them (owner, 2026-12-02): a run fetches only days the file lacks plus the last two, and `--offline` uses the file alone. To replay the planner: `--offline --out f.json`, then `AUTO_REPLAY_INPUT=f.json dotnet test Backend/Tests --filter AutoReplay` (see `Backend/Tests/AutoReplay.cs`). Sends `zone.home`'s location to Open-Meteo, never prints or stores it. First run: last week + radiation forecast 5.0 kWh/day error, last week alone 7.0, perfect weather 3.65; house use without the car ±2.9 kWh/day |
| `battery-health-export.cjs --out <file.json> [--from 2026-01-01] [--recorder-out <file.json>]` | no | Saves the Functions app's stored battery state-of-charge history and hourly battery energy, day by day, to one JSON file (the house ID is read from the secrets file and never printed or written). The stored battery energy is zero for every hour before 2026-02-28 on the owner's house (the sensor was not recorded), so `--from` earlier only adds empty days. `--recorder-out` also saves HA's own battery power and charge readings for the last 9.5 days, for the `RecorderPathAgainstStoredHistory` replay test, which checks the recorder path against the stored history. Input for `Backend/Tests/BatteryHealthReplay.cs` (`BATTERY_HEALTH_REPLAY_INPUT=file.json BATTERY_HEALTH_REPLAY_OUTPUT=out.json dotnet test Backend/Tests --filter BatteryHealthReplay --logger "console;verbosity=detailed"`), which runs the app's real backfill over it and prints the health summary. Days older than 7 were simplified by the Functions app (collinear points removed, at least one an hour). Written 2026-12-02; 291 days from 2026-02-15 |
| `energy-month.cjs --month 2026-11 --out <file.json> [--house <id>]` | no (GETs only) | A month of the stored hourly energy history, every field, one local day per key (a day with no hours is present and empty, so a gap is visible). Needs no HA token. Input for the opt-in `Backend/Tests/TariffReplayRun.cs`. Note: the dev secrets file lists several `HouseId`s, some commented out; the first match is used, so pass `--house` for another |
| `pricing-repair.cjs --from <day> --to <day> [--import-tariff <code> --export-tariff <code>] [--all]` | no (dry run) | Rebuilds a house's stored `battery-pricing` for past days from Octopus's **public** rate API and compares each day with what is stored (`same`, `would write`, or `kept` where a stored day with several points differs, probably dispatch dips, unless `--all`). Built for the flat days the old month price backfill wrote (HOME-ASSISTANT.md gotcha 55). Without both tariff codes it reads them from HA's Octopus rate events; with both it needs no HA token (`HOUSE_ID` in the environment replaces the secrets file). Four-rate tariffs (IOG-SMB-*) get the night rate 23:30-05:30 London. Run it over days stored correctly first: it must say `same`. Written 2026-12-03 |
| `pricing-repair.cjs --from <day> --to <day> --apply --i-mean-production` | **yes (production)** | The same, posting each rebuilt day to the Functions app (one POST per day replaces it and tells open pages). Never writes today or later. Dispatch dips on a repaired day are lost |
| `pricing-repair.cjs --from <day> --to <day> --periods <file.json> [--dips <file.json>]` | no (dry run) | The same for a range that spans tariff changes: `--periods` is an array of `{ from, to, import, export, exportPence? }` (inclusive local dates; `exportPence` fixes the export price where the public record disagrees with what the house recorded), `--dips` is `{ "yyyy-mm-dd": [[startMinute, endMinute]] }` from `dispatch-infer.cjs`. **A day with 0 or 1 stored points, or a price of 0, is rebuilt; every other day is repaired, not rebuilt: `mergeDay` keeps each stored minute that is the public price or a dispatch dip and corrects only the rest (a lost night window, a 0 export), so recorded dips are never wiped** (owner, 2026-12-03). `--all` rebuilds regardless. Inferred dips are only added to rebuilt days and are printed as approximate |
| `dispatch-infer.cjs --energy a.json,b.json --periods p.json --out dips.json` | no (reads files) | Infers daytime smart-charge windows (whole house billed at the night rate) from stored hourly costs from `energy-month.cjs`, because Octopus keeps no dispatch history (`completedDispatches` returns only the current window) and the recorder keeps ~10 days. **Approximate**: precision is high but recall low (hours with no grid import say nothing, hours 23 and 5 are skipped, edges can be 30 minutes wide), checked against days stored correctly. Written 2026-12-03 |
| `pricing-repair.cjs --clear --from <day> --to <day> [--apply --i-mean-production]` | no / **yes (production)** | Days after today + 2 (the hourly push rewrites those) stored as one flat point (the old backfill wrote the rest of the month): empties them so the page repeats the daily pattern again. Dry run unless `--apply` |
| `find-entities.cjs <regex>` | no | Entities whose ID **or friendly name** matches, with state and `last_updated` |
| `router-devices.cjs [regex]` | no | Everything the router lists as online (`sensor.mesh_online_devices` → `devices`: name, router id, MAC, IP, Velop unit), the list the app's phone detectors read, plus the HA device trackers. Use it when a phone reads "away" while it is on the Wi-Fi: a phone whose id from `PresenceService.cs` is missing from this list has probably taken a new random address. Written 2026-11-11 |
| `velop-track.cjs` | no | Which router devices the Linksys Velop integration tracks and each one's tracker entity |
| `velop-track.cjs --swap <old-id> <new-id> --entity <device_tracker.x> --name "..." --apply` | **yes** | Swaps one tracked router device for another (without `--apply`, a dry run) after a phone takes a new random Wi-Fi address: changes the integration's options (it reloads, and every Velop tracker reads `unknown` for a while), then names the new tracker as the old one was. The options flow has five steps and saves only at the last. How Ellie's tracker was moved to her new entry, 2026-11-11 |
| `trv-status.cjs` | no | Whether each radiator TRV is heating or idle, with its setpoint and its own onboard reading |
| `trv-shut-leaks.cjs` | no | Each TRV's spells of its own sensor climbing 2 °C or more while its valve was shut (idle, not just after heating), from the recorder: hot water getting past a shut valve. Found den radiator 2, 2026-10-23 |
| `trv-calibration.cjs` | no | Each TRVZB's valve opening/closing degree and calibration limit voltages over ZHA. Slow (battery TRVs answer when they wake; a few minutes for all seven). A TRV that shuts properly reads closing > opening voltage |
| `list-devices.cjs [--model] [--name] [--area]` | no | Devices from the registry: manufacturer, model, area, and every entity with its live state, entity name and disabled flag |
| `list-devices.cjs --areas` | no | Area IDs, for `pair-zigbee.cjs --area` |
| `pair-zigbee.cjs --plan <device_id> --prefix ...` | no | Dry run: the renames a device would get under a naming scheme, and any clashes |
| `pair-zigbee.cjs --model ... --name ... --prefix ...` | **yes** | Opens the ZHA join window, waits for a new device of that model, then names the device and all its entities |
| `rename-device.cjs <device_id> --name ... --prefix ... [--platform wiz]` | no | Dry run: the renames an existing device would get, which entities of *other* integrations it leaves alone, and any clashes. Renames ZHA entities unless `--platform` names the device's own integration (`wiz` for a WiZ bulb; how the den tall lamp was named, 2026-10-23) |
| `rename-device.cjs <device_id> ... --apply` | **yes** | Renames an existing device and its own entities the house way (how the living room TV plug was renamed, 2026-10-19). Check what refers to the old IDs first — HOME-ASSISTANT.md gotcha 16 |
| `plug-startup.cjs <select entity_id>` | no | A smart plug's start-up behaviour (what it does when power returns after a cut) and the options it offers |
| `plug-startup.cjs <select entity_id> --set On` | **yes** | Changes it and reads it back. Moves nothing now; only the next power cut. The entity is `select.*_start_up_behaviour` or `*_power_on_behaviour`, depending on how ZHA named it. How the den sideboard lamp plug was set to On, 2026-10-23 |
| `ota-update.cjs <update entity_id>` | no | A ZHA firmware update's versions and progress, plus what the device itself says it runs (the entity shows the old version for minutes after an update; HOME-ASSISTANT.md gotcha 34). Asks the device, so it waits up to 90 s for a sleeping one |
| `ota-update.cjs <update entity_id> --watch` | no | Follows an update that is already running until it finishes or stops |
| `ota-update.cjs <update entity_id> --install` | **yes** | Starts the firmware update and follows it. A battery device stops part-way and resumes on the next `--install`, so run it again after a "STOPPED", with its button pressed every 10 to 15 s. Updated the den multi button, 2026-11-06 |
| `put-automation.cjs --delete <id> --backup <file.json>` | **yes** | Saves an automation's config to a file, then deletes it from HA |
| `put-automation.cjs --check <file.json> [...]` | no | Whether each automation in `automations/` matches what HA has (key order ignored) |
| `put-automation.cjs <file.json> [...]` | **yes** | Creates or replaces those automations through HA's config API (the UI editor's), then reads them back |
| `automation-traces.cjs <automation.x> [...] [--steps]` | no | The stored run traces of automations: each run's trigger, whether its conditions passed, and with `--steps` every step's result or error (a service call HA could not carry out shows its error). HA keeps only the last 5 runs of each and loses them on a restart, and an automation triggered by a power sensor uses them up fast: the den sideboard plug's 4↔5 W flicker triggers both tall-lamp follow automations every few seconds, so their traces cover only the last minute or so of lamp use. Written 2026-11-23 |
| `who-changed.cjs <entity_id> [--hours 6]` | no | Each state change from HA's logbook with its cause: a user ("Supervisor" is the NetDaemon app; your account also covers these scripts, which use your token), an automation or script, or no context (the device reported it by itself) |
| `addon.cjs <slug>` | no | An add-on's state and version, through the Supervisor over the websocket (REST `/api/hassio` refuses the token for this) |
| `addon.cjs <slug> info` | no | The same plus `boot`, `watchdog`, `hostname`, `hassio_api` and `hassio_role`, and nothing else (the full answer includes the add-on's options, which can hold secrets). `c6a2317c_netdaemon6` read `watchdog: true` on 2026-12-02 |
| `zigbee-mesh.cjs [--json]` | no | The Zigbee mesh from ZHA's neighbour tables: each router plug's link quality to the coordinator (both ways) and its best router neighbours, and each battery device's parent router with that link's LQI. Offline devices show when they were last seen |
| `zigbee-mesh-compare.mjs <old.json> <new.json>` | no | Two saved `zigbee-mesh.cjs --json` dumps side by side: each device's weakest link on its best path to the hub, before and after, using the 3D view's route calculation. One dump is a snapshot and LQI moves between reads, so differences of about 10 are noise |
| `failed-commands.cjs <addon.log> <date of its last line> [first day]` | no | From a saved NetDaemon add-on log (`addon.cjs c6a2317c_netdaemon6 log --from 100000 --lines 100000 > addon.log`): Zigbee commands HA did not carry out, per day and device, beside how many valve and boiler moves were logged that day, since a busy day fails more. Counts **both** ways they are reported, `did not respond` and `timed out`; since about 2026-11-01 only the second appears, so a search for the first alone wrongly shows none. Retries each count |
| `addon.cjs <slug> log [regex] [--lines 80] [--from 100]` | no | The add-on's log, optionally only lines matching the regex. The Supervisor returns 100 journal lines unless asked for more; `--from 40000` reached back about two days across restarts (2026-10-21). REST `/api/hassio/addons/<slug>/logs` serves this one, while the websocket fails on it. `c6a2317c_netdaemon6 log "Boiler turned"` shows the app's boiler decisions and why |
| `boiler-history-backfill.cjs --house <id> [--days 7] [--runs] [--why]` | no | Dry run: when the boiler evidently ran over the last days, worked out from the radiator valves' own sensors climbing fast (hot water) and an open valve cooling (boiler off); `--why` shows the valves behind each run |
| `boiler-history-backfill.cjs --house <id> --apply` | **yes (Azure)** | Writes those runs, marked inferred, into the Functions app's `boilerhistory` table in the production storage account (connection string read from the production Function app with `az`, never printed), replacing any earlier inferred rows and stopping at the app's first own row. Done for 14–21 Oct 2026 |
| `heating-snapshot.cjs [--hours 264]` | no (writes only to `analysis/heating/raw/` in this repo) | Saves the recorder's history of the boiler relay, radiator valves (setpoint, own reading, action), room thermometers, heater plugs and their power, the weather, and the gas meter's half-hours (`charges` on the "previous accumulative consumption" sensor). Each run merges with the last, so the dataset outlives the ~10-day recorder. **Run it at least weekly** while the flow temperature analysis is going on (`analysis/heating/README.md`) |
| `heating-analysis.cjs [--from <day>] [--to <day>] [--min 30] [--skip 15] [--episodes] [--csv]` | no (offline; `--csv` writes `analysis/heating/*.csv`) | Reads only that saved data. Per UK day: gas, heating gas (minus 9.4 kWh/day for hot water), relay hours, gas input while the relay was on, outdoor and indoor means, electric heater kWh, and gas per °C-day. Then each room's radiator-only warm-up rates (relay on, every valve in the room open by the 1.5 °C rule, no electric heater in that physical room), grouped by the flow temperature in `analysis/heating/flow-temperature-log.json`. Uses the relay itself, unlike `warmup-history.cjs` |
| `warmup-history.cjs [--hours 240] [--min 30] [--heater-min 5] [--only valves\|heaters] [--runs]` | no | An **estimate** of how fast each radiator valve has warmed its room (°C an hour, averaged over its last 5 warm-ups), from the recorder. The history never recorded when the boiler was on, so it reads each episode from the valve's own temperature sensor (it climbs when hot water arrives, peaks, falls when the boiler goes off). Rough: good for order of magnitude and comparing radiators; the app's live measurement (`WarmUpRates`) replaces it. `--runs` lists each episode; `--seed Backend/App/warm-up-seed.json` writes them as the estimates the app ships and merges with its own measurements, merged into the file (entries it did not measure are kept). Heater plugs too since 2026-10-21: a run is the plug on until it switches off, 5+ minutes |
| `valve-coast.cjs [--hours 240] [--only <regex>]` | no | Each time the app shut a radiator valve, how far its room thermometer climbed afterwards (the room's coast), per valve, from the recorder. Showed on 2026-10-27 that Bedroom 3 coasts at most +0.2 °C, so its bigger overshoots happen with the valve open (HOME-ASSISTANT.md gotcha 30) |
| `boiler-runs.cjs [--hours 240] [--runs] [--coast] [--batch] [--window 60]` | no | The boiler relay's runs against the valves and room thermometers: run lengths and gaps, how far each room climbs after the relay goes off (coast), and how many runs started for a room that was only a little under target in the run before (what "batching" would save). Targets are not in the recorder, so the batching figures are a rough estimate; read the header. Run on 2026-11-14 (70 runs, 4–13 Nov): coast median +0.2 °C, batching would fold in ~2 runs |
| `hacs.cjs <regex>` | no | HACS repositories matching a name: id, category, installed and latest version |
| `hacs.cjs --download <owner/repo>` | **yes** | Downloads a HACS repository's latest release into `/config` (how the Dreame vacuum integration was installed, 2026-10-19). An integration then needs `restart-core.cjs`, and adding it is a config flow in the HA UI |
| `restart-core.cjs` | **yes** | Checks the config, refuses if it is invalid, restarts HA Core and waits until it reports `RUNNING` (about 1–2 minutes). Devices keep their state; rewrites every `last_changed` (gotcha 3) |
| `valve-exercise.cjs` | **yes** | Runs the heating's monthly valve exercise now (normally 08:00 on the 1st) by firing the HA event the NetDaemon app listens for: boiler on, every TRV flipped, back after 2½ min, boiler back to normal at 5 min; skipped if the boiler is already on. HA answers 200 even if the app is not listening, so read the TRVs back with `trv-status.cjs` |
| `addon.cjs <slug> restart` | **yes** | Restarts the add-on and waits for it to report `started`. `c6a2317c_netdaemon6` stops and restarts the heating app (how the 2026-10-19 deploy restarted it); `core_samba` is the config share |

## Automations kept here

[automations/](automations/) holds automations created from this repo, one JSON file each, in
exactly the shape HA stores them, with a readable `id`. The repo copy is meant to be the source:
`put-automation.cjs` overwrites HA's version. If one is edited in the HA UI, copy it back (the
`--check` run shows which have drifted). Older automations made in the UI (porch light, light
tree, washing machine and so on) are not here.

| File | Does |
|---|---|
| `den_motion_lights_off_when_tv_on.json` | Den TV plug ≥ 30 W for 5 s → motion lights plug off |
| `den_motion_lights_on_when_tv_off.json` | Den TV plug < 30 W for 5 s → motion lights plug on |

| `living_room_motion_lights_off_when_tv_on.json` | Living room TV plug ≥ 30 W for 5 s → living room motion lights plug off |
| `living_room_motion_lights_on_when_tv_off.json` | Living room TV plug under 5 W for 5 s → living room motion lights plug on |
| `den_tall_lamp_on_with_sideboard_lamp.json` | Sideboard lamp plug goes from under 1 W to 1 W or more → den tall lamp (WiZ) on |
| `den_tall_lamp_off_with_sideboard_lamp.json` | Sideboard lamp plug goes from 1 W or more to 0 W → den tall lamp off |
| `den_multibutton_tall_lamp.json` | Den multi button 1: single click switches the den tall lamp off, or on in the default white (2700 K, 75 %), double steps its brightness, triple steps its colour |
| `den_multibutton_tall_lamp_long_press.json` | Den multi button 1, long press: start the tall lamp's colour cycle, or (if it is running) stop it and set 2700 K at 75 % |
| `den_multibutton_tall_lamp_colour_cycle.json` | The runner: one lap of every hue a minute until another click, the lamp going off or unavailable, a change of hue, or 3 hours (then sets 2700 K at 75 %) |
| `dining_room_desk_night_time_notifies_if_plug_is_on.json` | 21:00: phone notification and spoken warning naming each desk plug that is on and drawing 30 W or less (a desk over 30 W is in use); nothing if none. Was made in the HA editor |
| `den_tall_lamp_default_white_on_power_on.json` | Den tall lamp goes from off or unavailable to on → set 2700 K at 75 % (not while the colour cycle runs) |
| `den_multibutton_sideboard_lamp_restart.json` | Den multi button 2, single click: sideboard lamp plug off, 5 s, on |
| `den_multibutton_christmas_tree.json` | Den multi button 3, single click: toggles the Christmas tree plug (the app brings the bookshelf and Lego village with it) |
| `christmas_tree_off_with_den_tall_lamp.json` | Den tall lamp on → off: Christmas tree plug off (and so the bookshelf and Lego village) |

Both motion-lights pairs also re-check on HA start, on `automation_reloaded` and when the lights plug comes back from
`unavailable`, guarded by a condition that repeats the threshold. The tall-lamp pair deliberately does not: it fires only on a
change between two real readings (never to or from `unavailable`), so the tall lamp can still be switched by hand.

Prefer entity-based triggers (`numeric_state`, `state`, `template`) over the UI's device triggers,
which reference opaque registry IDs and can't be read without a lookup. Threshold triggers fire on a
*crossing*, never on creation and never while a value stays on one side, so an automation that
should hold a state needs start/reload re-check triggers plus a condition, as the den pair has.
Saving through `put-automation.cjs` reloads automations, which fires those re-checks, so a save can
switch things.

## Examples

```bash
# Did the fingerbot really come back after its battery change?
node tools/ha/entity-history.cjs switch.tz3210_j4pdtz9v_ts0001 sensor.tz3210_j4pdtz9v_ts0001_battery --hours 72

# Every room thermometer, with how each is named
node tools/ha/list-devices.cjs --model SNZB-02

# Pair a new room thermometer (how the den one was added on 2026-10-19)
node tools/ha/pair-zigbee.cjs --model SNZB-02D --name "Den - Climate" --area games_room --prefix den_climate --label Den

# Check it afterwards
node tools/ha/list-devices.cjs --name "Den - Climate"
```

## Pairing and naming

`pair-zigbee.cjs` copies the naming used on the bedroom thermometers:

| Device | Device name | Entity IDs | `--label` |
|---|---|---|---|
| Room thermometer (SNZB-02D) | `{Room} - Climate` | `{room}_climate_*` | `{Room}`, set on the temperature and humidity sensors |
| Radiator valve (TRVZB) | `{Room} - Radiator` (add ` 1` / ` 2` when a room has two) | `{room}_radiator_*` | none |
| Smart plug (S60ZBTPG) | `{Room} - Plug - {Purpose}` | `{room}_plug_{purpose}_*`, main switch `switch.{room}_plug_{purpose}_switch` (`--main-suffix switch`) | none |

Every entity becomes `{domain}.{prefix}_{snake_case(original name)}`, e.g.
`sensor.den_climate_temperature`. A device's main entity (a plug's on/off switch) has no name of its
own, so it becomes `{domain}.{prefix}`, plus `_{--main-suffix}` if given. The plug pattern is taken
from the heater and bookshelf plugs. Older plugs (`Bedroom3LampPlug`, `switch.sonoff_s60zbtpg_2`,
the desk plugs) predate it and are not worth copying. Before pairing, dry-run the scheme against an existing device of
the same model (`list-devices.cjs` gives you its `device_id`); that shows the exact entity list and
any target IDs already taken.

When pairing for real: start the script **first**, then put the device into pairing mode. A battery device can join and then
sleep through its interview, leaving a device with no entities (HOME-ASSISTANT.md gotcha 22): the script waits up to 10 minutes
for the first ones and says to press the device's button. To start over, `zha.remove` (service, with the device's `ieee`) drops the
half-paired device. A
brand-new SNZB-02D joins as soon as it is powered on; a TRVZB needs the button sequence in
HOME-ASSISTANT.md → Radiator TRVs. The window is 254 s, ZHA's maximum. The script ignores any other
model that joins in that time, waits for the entity count to stop changing before renaming, and stops
without renaming anything if a target ID is taken.

For a smart plug, **ask the owner what its start-up behaviour should be** (what it does when power comes back after a cut)
before pairing it or repurposing it (owner, 2026-10-23). S60ZBTPGs ship with Off, which is wrong for most lights. Set the
answer with `plug-startup.cjs` and read it back.

What it does not do: bind the new entity into `Backend/App`. For that, run `dotnet nd-codegen`, add it
to `NamedEntities.cs`, and if it feeds heating, update the room arms in `HeatingControlService` and
`RoomZoneBindingTests`. Then record the device in HOME-ASSISTANT.md → Device inventory.

## Reading the output

- `entity-history.cjs` collapses repeated states, so each line is a change. The first line for an
  entity can be dated at the window's start rather than at a real event: the recorder reports the
  state *as of* the start time. Widen `--hours` if the first line matters. Retention is ~10 days.
- `last_updated` from `find-entities.cjs` is reset by HA restarts and integration reloads. Many
  entities sharing one timestamp means a restart, not an incident (gotchas 3 and 4).
- Config entities (`_identify`, `_comfort_*`, `_firmware`, `_offset`) sit at `unknown` by nature
  (gotcha 7).

## Adding a script

Put shared connection code in `lib/ha.cjs` (`rest`, `connect`, `snapshot`, `parseArgs`, `run`) and
naming rules in `lib/naming.cjs` (renames only the device's own `zha` entities, never ones another
integration such as the Octopus cost tracker attached to it). Start
the file with a comment saying whether it writes, add a row to the table above, and mark anything that
changes the house **yes** there. Anything that moves hardware asks first; see HOME-ASSISTANT.md →
Safety.
