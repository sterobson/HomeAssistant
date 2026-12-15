# Querying the live Home Assistant instance

Reference for inspecting and debugging the real house from a dev machine. Written for an
agent: facts and recipes first, gotchas tabulated, device inventory last.

Everything here was verified against the live instance on **2026-10-17**.

## Connection

| Item | Value |
|---|---|
| Base URL from a dev machine | `http://homeassistant.local:8123` |
| Base URL from the HA host itself | `http://localhost:8123` |
| Token | `Backend/App/appsettings.secrets.development.json` → `HomeAssistant.Token` |
| Fallback token locations | `appsettings.secrets.all.json`, `appsettings.development.json` → `HomeAssistant.Token` or `HomeAssistantApiEndpoints.Token` |
| Auth header | `Authorization: Bearer <token>` |
| Hardware | Home Assistant Green; Zigbee via ZHA on a Sonoff Zigbee 3.0 USB Dongle Plus (ZBDongle-E) |
| Network | Wired: Ethernet (`end0`, `192.168.1.188`), the only interface; the Green has no Wi-Fi (read from the Supervisor's `/network/info`, 2026-10-24) |
| Scale | ~791 entities, 31 config entries, 20 battery sensors |

`appsettings.json` is committed and holds **placeholders** — a token containing
`insert_token_later_in_appsettings` or `<secret>` is not real. The secrets files are
git-ignored. **Never print, log, echo or commit the token value.**

Note the two hosts: `HomeAssistant.Host` is `localhost` because the NetDaemon app runs on
the HA box itself. From a dev machine use `homeassistant.local`.

```bash
# Smoke test, no credentials needed
curl -s -o /dev/null -w "%{http_code}\n" http://homeassistant.local:8123/
```

## What works on this instance

| Endpoint | Method | Status | Use |
|---|---|---|---|
| `/api/states` | GET | works | All entities with attributes. Start here |
| `/api/states/{entity_id}` | GET | works | One entity |
| `/api/history/period/{start}` | GET | works | Recorder history — **see gotcha 1** |
| `/api/config/config_entries/entry` | GET | works | Every integration + load state. High value |
| `/api/services/{domain}/{service}` | POST | works | Write. Physical effects — see Safety |
| `/api/error_log` | GET | **404** | Unavailable. Use the two below, or `system_log/list` over the websocket for warnings and errors with tracebacks |
| `/api/hassio/addons/{slug}/logs` | GET | works | An add-on's log as plain text, last 100 lines (`tools/ha/addon.cjs <slug> log`). Verified 2026-10-19; the same proxy refuses `/info` with 401 |
| `/api/hassio/core/logs` | GET | works | HA Core's own log, plain text, including debug lines after `logger.set_level` |
| `/api/config/config_entries/flow` | GET | **405** | Cannot enumerate the discovery queue over REST |

## Gotchas

These each produced a wrong conclusion during the October 2026 boiler investigation. Read
before trusting any timestamp or any HTTP 200.

**Since 2026-10-31 the boiler is switched by a relay whose state the app reads and re-asserts at every check**
(Device inventory → Boiler relay), so the gotchas about the fingerbot and the app's belief about the boiler (13, 18, 23,
24, 27, 30 and 31) no longer describe the running app. They are kept as history, and for what they say about Zigbee
commands, HA's answers and radiators in general.

**Add to this table.** If an API, timestamp or status code misleads you, append a numbered
row before you finish — that is how this list earns its keep.

| # | Symptom | Cause | Do instead |
|---|---|---|---|
| 1 | History returns 0 rows, or *fewer* rows for a wider window | `/api/history/period/{start}` defaults to **start + 1 day**. A 45-day start fetches day 45 only. **`/api/logbook/{start}` does the same**: `who-changed.cjs --hours 130` listed only the first day's changes until it passed `end_time` (found 2026-11-23) | Always pass `end_time=<now ISO>`, to the logbook too |
| 2 | History empty beyond ~10 days | Recorder retention is **~10 days**; older rows are purged | Probe the edge with a chatty entity before concluding "never reported" |
| 3 | `last_changed` says the device broke today when it broke days ago | `last_changed` / `last_reported` / `last_updated` are **rewritten on HA restart and on config-entry reload** | Get the real date from recorder history, never the state object |
| 4 | Hundreds of entities share one `last_updated` minute | HA restarted | Bucket `last_updated[:16]` and count. A 500-entity spike is a restart, not an incident |
| 5 | Service call returns HTTP 200 but nothing happened | HA accepts calls for unreachable devices. `switch.toggle` on an unavailable entity returns **200 with 0 changed entities** | Always read the entity state back afterwards |
| 6 | Device looks "off" but is dead | `unavailable` is not `off` — and `CustomSwitchEntity.IsOn()` returns false for both | Test `state == "unavailable"` explicitly |
| 7 | A device group looks broken but its sensors are fine | Config/diagnostic sub-entities (`_identify`, `_comfort_*`, `_firmware`, `_offset`) sit `unknown` by nature and inflate "down" counts | Check the specific entity, never a device-prefix group count |
| 8 | A Zigbee device vanished and isn't in the discovery queue | ZHA devices join via the coordinator's pairing mode, not HA discovery | Look for new ZHA entities; check **Settings → Devices → ZHA → _device_ → Last seen** |
| 9 | Unfamiliar entity IDs like `tz3210_j4pdtz9v_ts0001` | ZHA names entities from `manufacturer_model` when the device has no name | Identify devices by `friendly_name` |
| 10 | Entity ID names the wrong room | Entity IDs are **not** renamed when a device is renamed. `sensor.bedroom_3_temperature_and_humidity_battery` is physically the **bathroom** sensor | `friendly_name` is authoritative; entity-ID prefixes are not |
| 11 | Duplicate-looking entities with `_2` / `_3` suffixes | Genuine additional devices of the same model. Only the *unrenamed* entities keep the model prefix, so `sonoff_snzb_02d_battery_2` and `_3` belong to devices whose temperature entities are named `sensor.livingroom_climate_temperature` and `sensor.diningroom_temperature`. Counting model-prefixed entity IDs **undercounts** the fleet — there are 7 SNZB-02Ds, not 3 | Disambiguate by `friendly_name`; get the real model from the device registry (recipe below) |
| 12 | A device the C# app uses has no entity ID in the code | Buttons are bound by **IEEE address**, not entity ID (`new SonoffButton(ha, "d4:48:67:...")`) | Grep for `SonoffButton` as well as entity-ID literals when auditing coverage |
| 13 | The boiler is clearly running (or clearly isn't) and it contradicts everything the app did | The boiler has **two exclusive control paths** — the fingerbot, or a boiler thermostat (portable, normally in the kitchen) — selected by a **physical switch HA cannot read**, and in boiler-thermostat mode the boiler's button is **dead**, so fingerbot presses are no-ops. **As of 2026-10-17 the switch is on the boiler thermostat.** Since 2026-10-17 the app is *told* which path it is on, by the `heating.boilerControlPath` device setting (**Settings → Boiler control** on the heating page), and it defaults to the boiler thermostat, so out of the box it does not touch the boiler at all | Never infer the control path from HA — no entity exposes it, and the setting is a statement of belief, not a reading. Check the setting *and* ask which way the switch is set before diagnosing any heating behaviour, and treat radiator warmth as evidence the boiler fired, not that the app caused it |
| 14 | A configured entity ID reads nothing, with no error anywhere | `new NumericSensorEntity(ha, id)` succeeds for an entity that does not exist. It never throws, never logs, and its state-change subscription simply never fires. The "not configured" warning in `OctopusElectricityMeter` only covers an *empty* setting, not a dead one | Check device-settings entity IDs against `/api/states` rather than assuming a configured ID is a live one. `dotnet nd-codegen` is a good canary: entities vanishing from the generated file means they vanished from HA |
| 15 | Something "follows" the living room lamp, but minutes late | The lamp (`light.living_room_lamp`, a WiZ Wi-Fi bulb) is switched by cutting its power at the wall, which tells HA nothing. HA only sees it go `unavailable` after the bulb stops answering its polls, and after an HA restart with the lamp off its WiZ config entry sits in `setup_retry`, whose retry interval keeps growing — so "lamp came back on" can wait for the next retry. Measured 2026-10-19 (owner switched on, then off a few seconds later): HA saw **on** within a few seconds (bulb boot + Wi-Fi join, with the WiZ entry `loaded`) but **off ~60 s late**; the light tree automations then followed each within ~0.1 s, so the whole delay is detection | Measure lamp lag against a known flip time before blaming an automation. Ways to speed up "off", not done (owner happy to live with it): a Zigbee button driving the bulb instead of cutting its power (instant both ways); a Zigbee plug under the lamp, only if the switch is on the lamp rather than the socket; or pinging the bulb every few seconds (~5–10 s, needs a fixed IP) |
| 16 | Renaming an entity might silently orphan whatever tracks it | Some integrations store a target *entity ID*. The Octopus cost tracker does (`target_entity_id`) — but on 2026-10-19 it **followed** a registry rename live (`loving_room_charging_dock_summation_delivered` → `living_room_plug_tv_summation_delivered`). Whether that survives an HA restart was not checked | Before renaming, search states' attributes and automation configs for the old ID (`tools/ha/rename-device.cjs` leaves other integrations' entities alone, but cannot see what *refers* to them). After the next HA restart, check the tracker's `target_entity_id` |
| 17 | The NetDaemon app forgets what it saved after an add-on restart | The Supervisor recreates an add-on's container on restart, so anything the app writes outside `/data` (or the mapped `/config`) is gone. Seen 2026-10-19: the boiler belief saved in the user profile was lost, the app assumed the boiler was off, and it never pressed it off. Inferred from the app's behaviour (it skipped a press it would otherwise have made). The add-on log can be read after all (`tools/ha/addon.cjs c6a2317c_netdaemon6 log`), but only the last 100 lines of the current run | The app's caches go in `/data/HomeAssistant` when it runs as an add-on (`LocalStorageFolder`). Anything else that must survive a restart belongs there too |
| 18 | The boiler fingerbot changed state with nobody pressing it | At 13:17:08 BST on 2026-10-19 `switch.tz3210_j4pdtz9v_ts0001` went `on` with **no context** in the logbook (no user, automation or service call: the device reported it). Either someone touched the fingerbot's own button or it sent a spurious report. The app counts any change it did not command as a press, flipped its belief and pressed 21 s later. If the report was spurious, that press really toggled the boiler | Run `tools/ha/who-changed.cjs switch.tz3210_j4pdtz9v_ts0001` before trusting any fingerbot change: "Supervisor" is the app, a named user is a person or a script on their token, and no context is the device. If uncommanded reports recur, the outside-press rule needs rethinking |
| 19 | The Dreame Vacuum login form says only "Could not login, check the credentials." | The form hides the cloud's answer. The real one is in HA's system log (websocket `system_log/list`, logger `custom_components.dreame_vacuum.dreame.protocol`). On 2026-10-19 it was `user password not match` with `maxAttempts 5` and a `remains` count, so the account and region were right, only the password was wrong, and **each failed submit spends one of five attempts** before the account is locked. The account had been created with Google sign-in, which the integration cannot use, so a password had to be set in the Dreamehome app first | Read the system log after the first failure instead of retrying the form. Test the password in the Dreamehome app itself before submitting it again |
| 20 | The phones' trackers say "home" all day, even when they are miles away | Home Assistant is only reachable on the home network (no external URL, Home Assistant Cloud not logged in; read from `/api/config` and `cloud/status`, 2026-10-19). Away from the Wi-Fi a phone's Companion app cannot reach it, so it sends nothing and the tracker keeps its last state, "home". Ste's and Ruth's trackers said "home" for all 10 days of history while the owner confirmed both phones were out many times; every one of their ~1,300 position reports was within ~150 m of home. Ellie's and Kevin's phones have location off as well ("unknown") | Do not use `device_tracker.*` or `person.*` for presence until remote access exists (Home Assistant Cloud, a VPN such as Tailscale, or router-based presence). Check a tracker's history for any "not_home" before trusting it |
| 21 | A "power ≥ X W for the last 5 s" check flaps a heater on and off every few seconds | `/api/history/period` runs behind live state by the recorder's commit interval: measured 2026-10-20 with the app's own query shape (second-truncated window ending now), the newest row was 4–6 s old in about half of 12 probes while `/api/states` already held the newer value. So a 5-second window cannot see its own last few seconds. Separately, a plug that is switched off kept its last power reading **on 2026-10-19 and 20** (Ruth's desk plug showed a stale 32 W, yesterday 43 W, until it came back on; the heater plug likewise 1,875 W), so a state change to "on" was judged against that old number. **That is no longer what the plugs do:** read from the recorder on 2026-11-06, every switch-off in the last three days (Ruth's desk plug 2026-11-03 18:49 and 11-05 15:05, the dining heater plug 11-05 14:56 and 11-06 15:21) shows the power at 0 W within 10 ms of the switch going off, and every heater plug reads 0 W while off. What changed between is not known (the plugs are all on firmware `0x00001002`, so not that), and the code still requires the plug to be on, which costs nothing. On 2026-10-20 at 12:00 BST Ruth's desk plug was switched on and its load pulsed (~450 W for ~4 s, ~5–12 W for ~5 s). `IsDrawingSteadily` was fooled by the lag after each rise and the heater plug went on/off five times in 2 minutes (11:00:03 to 11:02:22 UTC; every switch matched a `Ruth's desk turned on/off` re-evaluation 6 s after a 30 W crossing) | Never build a short-window "steady for N s" rule on the history API. Fixed 2026-10-20: the three "for 5 seconds" presence detectors (Ruth's desk, den TV on now, living room TV) use `SustainedCondition`, which notes from live readings when a condition last became true; use it for any new rule of that kind. A 5-minute look-back on history is fine, since a few seconds of lag does not matter there. To inspect a flap: `who-changed.cjs` for the plug's switch, `entity-history.cjs` for the power sensor, and line the 6 s re-evaluation delay up against the 30 W crossings. **Still happens once per switch-on with the fix, because the dips are real:** on 2026-10-22, read from the recorder, Ruth's desk plug drew ~930–960 W just after it was switched on, 57–105 W for the next ~10 s, then one reading of 26–28 W (and at 07:35 UTC it then went 25 W ↔ 400–570 W every 5 s for 30 s). Each time the heater went on 5 s into the draw, off 6 s after the first dip, and on again once the draw had held ≥ 30 W for 5 s (07:34:48 / 07:35:03 / 07:35:39 and 13:44:02 / 13:44:17 / 13:44:22 UTC). `SustainedCondition` reported the load correctly; the "no hold" detector simply ended on any reading under 30 W. Fixed the same day (owner): once in use, Ruth's desk stays in use until the draw has been under 30 W for 15 s (`LatchedCondition`), and heating re-checks 16 s after a drop. Not deployed when written, and still not on 2026-10-23: switched on at 14:23:31 BST, the plug read 25 W once at 14:23:52 and 24 W once at 14:24:12, and the heater went off at 14:23:58 and 14:24:18, 6 s after each (the old delay), on build `20261022055140`. Check the running build before assuming a fix in this repo is live. The hold went live at 17:50 BST that day (version `20261023165001`) |
| 22 | A newly paired battery thermometer shows up as a device with no entities, and removing it is not in the usual place | On 2026-10-20 a SNZB-02D (the hallway one) joined ZHA with a device in the registry but **no entities**; `zha/devices` showed it with endpoints and quirk but an empty entity list, so nothing created `sensor.*_temperature`. It had gone back to sleep before ZHA finished its interview. A first attempt, plus a ZHA reconfigure (`zha/devices/reconfigure`), did not help. The second pairing sat at 0 entities for 4 minutes of button presses and then produced all 14 on its own (read from the registry; no ZHA reload was needed). Removing the broken device: `config/device_registry/remove_config_entry` fails ("Config entry does not support device removal") and `zha/devices/remove` does not exist. The service **`zha.remove` with the device's `ieee`** worked (it left the registry entry gone) | `pair-zigbee.cjs` now waits up to 10 minutes for the first entities (it used to accept 0 and rename only the device, leaving generic entity names) and says to press the device's button. To discard a half-paired device: call `zha.remove` with its IEEE, reset the device (hold its button ~5 s) and pair again. Removing a device does not forget its name: the re-joined one came back as `hallway_hall_climate_*` from the registry and was renamed again |
| 23 | The heating page says "Boiler off since …" but the boiler has been running for hours | The boiler state shown is the app's **belief**, kept by counting presses, so one press too many or too few inverts it until someone notices. On 2026-10-20 the 15-minute turn-on check (then `TurnOnWaitMinutes`, ≥ 1.0 °C rise on a TRV's own sensor) failed when the boiler had in fact fired: at 14:47 BST the dining radiator was +0.5 °C and went on to rise 4.8 °C; at 18:20 Bedroom 3 was +0.1 °C, with its first rise at 18:33, 28 min after the press. It also counted the dining valve, which that same pass had just shut. Each failure caused a **corrective press**, which toggled a boiler that had been right all along. After the 19:02 "off" the boiler ran all night while the app showed it off. Nothing noticed, because the turn-off check watched only Bedroom 3, whose valve was left open at 22.5 °C ("valves wait for the boiler") and so regulated itself, falling 22.0 → 21.5 °C between cycles, which the check read as "PASSED". Read from the add-on log, the fingerbot's logbook and TRV history on 2026-10-21. The press counts from 18:05 do not fully add up either (three presses from a running boiler should leave it off), so at least one press HA acknowledged probably did not toggle the boiler; which one is unknown. **Fixed in code 2026-10-21 (not deployed when written):** the check now watches only valves that are open *after* the pressing pass; a turn-on passes on a 1 °C rise seen at any check and fails only if none has come within 60 min (`TurnOnDeadlineMinutes`); a turn-off fails only if an open TRV heats up again after settling (1 °C off its low and back to its turn-off reading, as Bedroom 3's cycling would have shown), and a falling or steady reading no longer decides anything. Anything weaker clears the check without a press. Tests replay all three cases; see CLAUDE.md → "A failed verification presses the boiler" | Before trusting "Boiler on/off", check that some open TRV's onboard reading rises and falls (`trv-status.cjs`, TRV history), and look for `verification FAILED` / `state mismatch` in `addon.cjs c6a2317c_netdaemon6 log … --from 40000`. To bring them back in line, press the **boiler's own button by hand**, which the app cannot see. Pressing the fingerbot from HA or a script while the app runs does not help: the app counts it as an outside press and flips its belief along with the boiler, so they stay inverted. **Remotely:** `tools/ha/realign-boiler.cjs --apply` stops the add-on, presses the fingerbot once and starts it again, so the app never sees the press (done 2026-10-21 22:40 BST: fingerbot on → off, the app came back believing off) |
| 24 | The heating page says "Boiler on since …" but the fingerbot never moved | On 2026-10-21 at 21:01:16 BST the app decided to turn the boiler on (den in use) and sent `switch.turn_on` to the fingerbot. Zigbee did not deliver it: HA answered the websocket call with an **error**, `home_assistant_error: Failed to send request: device did not respond`, 17 s later (so over the websocket a ZHA failure is *not* a silent 200, unlike REST). Both den TRV commands in the same burst failed the same way and got through on the next pass 57 s later. But NetDaemon's `TurnOn()` is fire-and-forget: the error only reaches the add-on log as `NetDaemon.Client.IHomeAssistantConnection: Failed command (call_service)`, and `PressBoilerFingerbot` had already returned true, so the belief and the UI went to ON and the press was never retried. The switch stayed `off` with no state write since the previous evening (read from the add-on log, `entity-history.cjs` and the state's `last_reported`). Worse, while the belief is wrong the app's next "off" reads the fingerbot as off, sends `turn_on`, and so **turns the boiler on** while believing it off. That is exactly what happened at 21:58:40: the fingerbot moved to `on` 2 s after the app's "Boiler turned OFF". The turn-on verification needs 60 min before it fails (`TurnOnDeadlineMinutes`), so it is no quick net for this. Why the commands were not delivered was not established; zigpy logs `ZIGBEE_DELIVERY_FAILED` for several other devices at the same period, and the fingerbot and den TRVs route through games room plugs | **Not fixed by the 2026-10-21 deploy, which waited for nothing:** NetDaemon's `CallServiceAsync` extension it used does not wait for HA's answer either, so overnight a failed and a timed-out command were again only logged, and "Boiler turned ON" was logged at 02:42:17, 20 s before HA's timeout for that press (`did not get response in timely fashion`), on 2026-10-22. Its tests used a fake that threw. **Fixed again 2026-10-22, tested against NetDaemon's real client:** every service call the app makes now waits for HA's answer (`ServiceCallRetrier`, wrapping `IHaContext` in `Services/ServiceCallRetries.cs`) and an error is retried after 30 s, 1, 2, 5, 10 and 15 min, unless a newer command to the same entity has been sent since. The fingerbot is the exception, since a retried press that had landed after all would be a second press: its presses are sent once and confirmed (`TurnOnConfirmedAsync`), a failed press leaves the belief alone, and the boiler is decided again 1 then 2 min later, then by the 5-minute recheck. Its log line is "The boiler fingerbot press failed". If the fingerbot moves later anyway, the outside-press watcher counts it and flips the belief to match. To check by hand: after a "Boiler turned ON/OFF" line, the fingerbot's state should have changed within seconds |
| 25 | A "TV on" threshold on a plug's power either flaps while someone watches, or fires when nobody is there | A TV's draw follows the picture, and its standby is not flat. Den TV, read from the plug's recorder history on 2026-10-22: about 4 W in standby, but 35–80 W on its own at night (about 40 W for a minute or two most hours, 55–80 W for 35 minutes around 3 am, cause unknown: nobody knows if anyone was watching); watching YouTube, anywhere from 73 to 160 W, changing every reading; a single reading of 185 W the evening before. The ranges overlap, so no single threshold separates them: 30 W made the den "in use" at night and started the boiler, and 100 W flipped the den motion lights six times in two minutes. The plug reports every ~5 s, so an automation's "for 5 s" is about one reading and smooths nothing | Use two thresholds (on at a high one, off only below a low one) rather than one, and read a draw over minutes before choosing them. Den TV: on at ≥ 100 W, off at ≤ 30 W, in both the app (`PowerLatch`) and the motion-lights automations |
| 26 | A device just added to HA is missing from the 3D house view, though the page's list was rebuilt a moment ago | The view's device list (`HouseDevicesService.ReadDevices`) comes from NetDaemon's registry (`IHaRegistry.Devices`), which in the running app did not include a device added after it started. Seen 2026-10-23 with the den tall lamp on the LocalEnv stack: added and named in HA at about 12:45 BST, still absent from a list rebuilt at 12:52, while the lamp's state read fine from HA. The guard proxy passes events through, so it is not the cause. Not established whether NetDaemon refreshes on some registry changes, or only at startup | Restart the NetDaemon app after adding a device you want in the 3D view (production: `addon.cjs c6a2317c_netdaemon6 restart`), or check `house-devices` for it before assuming it is there |
| 27 | The heating page says "Boiler off" but the radiators say it is running, and no verification ever catches it | Seen 2026-10-23: the app pressed the boiler on at 14:23 BST, and pressed it off at 14:36:58 when no room was calling. HA answered "The operation has timed out", so the app kept its belief (on); 11 s later the fingerbot reported it had moved, which the app took as a press **outside the app** and flipped its belief to off. The boiler kept running: Bedroom 3's open valve climbed 17.3 → 21 °C from 14:37 to 15:28 and den radiator 2 (shut) 20 → 27 °C. No turn-off verification was armed, for two reasons found in the code afterwards: it only watched valves that had been open with the boiler on for 30 minutes (`RadiatorSettledMinutes`), and at 14:37 Bedroom 3's had been for 14; and an outside press called the verification's `Reset`, which wiped that valve history anyway, so a movement to "off" could never have armed one. The skip was logged at Debug only. So any turn-off within half an hour of a turn-on, and any belief flipped to "off" by a fingerbot movement, went unchecked. Resolved at 15:53 with `realign-boiler.cjs --apply` (one press with the app stopped), and the owner confirmed at the boiler that it went off, which also confirms it had been running since 14:23 | Read den radiator 2's own sensor (a high-20s plateau means the boiler is on), then `realign-boiler.cjs`. **Fixed 2026-10-23, live since 17:30 BST that day (NetDaemon `20261023162858`):** every open valve is watched at a turn-off, one with under 30 minutes of hot water judged only by climbing to a new high; a fingerbot movement keeps the valve history; a movement within 50 s of a press HA called failed, the way that press asked, is taken as the app's own press ("landed after all" in the add-on log); and a turn-off that cannot be checked is logged. Later the same day (owner), for turn-ons and turn-offs alike: every press has a valve to check against (one is opened if none is open, and one is held open with its setpoint 2 °C clear of its reading until the check ends: the warmest radiator for a turn-off, the coldest for a turn-on), and a corrective press that did not work is pressed again, up to 5 in a row, each waiting longer after its failed check (0, 5, 15, 30, 60 min), then an HA persistent notification. See CLAUDE.md → Heating |
| 28 | A lamp that is visibly on reads 0.0 W and 0.0 A on its Sonoff plug | The S60ZBTPG measures power in **whole watts** (`ac_power_divisor` 1) and current in steps of 0.01 A (about 2 W at 230 V), so anything under 1 W reads exactly 0. Seen 2026-10-23 on the den sideboard lamp at its lowest setting: 0 W, read from the plug itself rather than HA's last report, while 9 W at full. A plug can therefore not tell a very dim lamp from an off one | Before building a "lamp on" threshold, read the load at its lowest setting directly from the plug (electrical measurement cluster `0x0B04`, attribute `active_power` `0x050B`, through `zha/devices/clusters/attributes/value`). Anything that reads 0 there cannot be detected |
| 29 | A radiator warms with the boiler's heating off | Owner, 2026-10-24: running hot water (a shower) also sends hot water round the heating. Measured from 10 days of recorder history (2026-10-14 to 24): with the boiler evidently off (no open radiator rising in the 45 min before, no fingerbot movement from 1 h before to 2 h after, outside the known-wrong periods of gotchas 23, 24 and 27; the app's belief was not trusted), Bedroom 3's radiator, valve open, rose 1.0–2.5 °C on its TRV's own sensor after 5 of 15 showers (bathroom humidity +8 %RH within 20 min), peaking 38–89 min after the humidity began to rise, and never by 1 °C in 185 comparable windows without a shower. No shut valve's radiator responded; Bedroom 3 was the only valve open in most windows, so whether others would is unknown. All 5 were before 19 Oct 08:03, while the fingerbot was unavailable and the kitchen thermostat ran the boiler; in 4 showers since, with a valve open and the app running the boiler, nothing rose more than 0.5 °C. So it is not consistent, the thermostat firing during those showers is not ruled out, and the cause is not established (a passing diverter valve in a combi is a guess) | A radiator rising after a shower is not proof that the boiler's heating is on, nor after a turn-off that it is still running. Since 15:02 GMT on 2026-10-28 (NetDaemon `20261028150144`) the boiler verification allows for it: for 90 minutes from a rise of 8 points within 20 minutes in this sensor, a warming radiator decides nothing (`ShowerDetector`). Check `sensor.bathroom_humidity` before reading a rise that way. A controlled test (shower run with the boiler confirmed off and a valve open, TRVs followed for 90 min) would settle whether it still happens |
| 30 | A small room overshoots its target by a degree or more, though shutting its valve barely does | Read from recorder history and the add-on log, 2026-10-27. **The coast after a shut is small:** over 10 days (17–27 Oct), after the app shut a valve the room thermometer rose at most +0.2 °C in Bedroom 3 (30 shuts, mostly +0.0), Bedroom 1 +0.2 and the living room +0.4; den +0.2 typical, +0.8 at most; the dining room is the exception, +0.4 typical and up to +1.6 (its desk heater and the kitchen also warm it). **The big overshoots come while the valve is open with the boiler believed off:** valves are left where they are when the boiler goes off, and the turn-off check holds the *warmest* radiator open with 2 °C of headroom, which is usually Bedroom 3's (small room, so its radiator runs hottest). Any hot water that then arrives goes there. On 2026-10-27 the 06:38 turn-off was real (Bedroom 3's room, valve held open at setpoint 27.5, rose only 20.1 → 20.3 °C in the next 24 min against ~2 °C an hour while heating), but at 07:09 the check **failed falsely** on the dining radiator: its valve had opened at 06:24 for pre-heat, so it had had hot water for only minutes, and its TRV kept catching up for half an hour (19.0 → 21.5 °C, each 0.5 °C step slower: 4, 4, 4, 6, 10 min), which the "under 30 min of hot water: a new high 1 °C above the turn-off reading" rule reads as a running boiler. The corrective press turned the stopped boiler back on; Bedroom 3 climbed at ~1.3 °C an hour to 21.1 °C (target by then 18) until the next check failed, correctly, and pressed it off at 07:44. A shower ran 06:50–07:44 (gotcha 29), which may have added to it | Before blaming a room for coasting, look at whether its valve was shut or held open (`opened … and held open so the boiler turn-off can be checked` in the add-on log) and at `Boiler verification FAILED` followed by a corrective press. A radiator whose TRV rises in ever slower steps after a turn-off is coasting, not being fed. **The false failure is fixed** (live since 15:02 GMT on 2026-10-28, NetDaemon `20261028150144`): "still climbing" now needs a degree above the radiator's highest reading by the end of settling, the first check after it included |
| 31 | The app pressed the boiler twice within a minute and left it running | 2026-10-28, from the add-on log, the fingerbot's logbook and TRV history; the double press was seen by the owner. **12:49:32** a corrective press (`turn_on`) got "The operation has timed out". `PressToCorrectAsync` then set the belief to what the check had said (on), so at **12:50:04** the 5-minute recheck, finding no room calling, pressed "off". The fingerbot reported **one** movement (12:50:04, no context) for the **two** physical presses, so one press landed without ever reporting, and the 50 s late-landing window could not help (a new press also cancels it). The same shape at 12:12–12:13: `turn_on` "device did not respond", then the 1-minute retry pressed again and the fingerbot moved; after the 12:16 "off" (timed out, moved 9 s later) den radiator 2 climbed 20 → 25 °C and the open dining radiator 20 → 22.5 °C until 12:50, which fits the 12:12 press having landed silently (three presses: on, off, on). No shower explains that climb (gotcha 29): `sensor.bathroom_humidity` stayed at 74–75 % from 12:07 to 13:07; hot water drawn at another tap would not show there. **A press HA reports as failed can land, with or without the fingerbot reporting it, and a reported movement does not prove the boiler was pressed (above, 2026-10-22).** That 12:13–12:16 run was itself a short cycle: the dining room zone was in use (Ruth's desk plug on), which starts the boiler for any calling room, here 0.3 °C short; Ruth's desk fan heater switched on in the same minute and took the shared thermometer 19.7 → 20.1 °C in 4 minutes, so the zone stopped calling and the boiler was pressed off 3 minutes after on. 3 of the 5 presses that hour were reported failed | No press may follow one whose outcome is unknown until the radiators have shown what the boiler is doing; neither HA's answer nor the fingerbot's state settles it. **Fixed 2026-10-28, live since 15:02 GMT that day (NetDaemon `20261028150144`):** every press sent counts whatever HA answers, one in doubt holds back every other press until the fingerbot reports it or its radiator check is over, and presses are at least 10 minutes apart (CLAUDE.md → Heating). Before that, after any `timed out` / `did not respond` on the fingerbot, check den radiator 2 and any open TRV before trusting the heating page |
| 32 | A room thermometer goes silent, still looks fine, and the heater runs on | 2026-10-31, read from the recorder and `zha/devices`: Ste's desk thermometer (`sensor.sonoff_snzb_02d_temperature`, "Games Room - Desk - Climate", SNZB-02D) last reported at **12:57:51 GMT** (19.2 °C). At 16:19 ZHA still had it `available: true`, with no LQI or RSSI and that `last_seen`, while every other SNZB-02D in the house had been seen within 30 minutes, and its battery still read 100 %. HA keeps the last value and marks a silent battery device unavailable only after hours, so the app read 19.2 °C for over three hours and kept the desk heater on from 15:03 while the owner measured 22.2 °C at the desk. The entity's `last_changed`/`last_reported` read 13:14:26, an HA restart (gotcha 3), not a report | A battery device's state says nothing about whether it is still reporting. Compare its ZHA `last_seen` with others of its kind (`zha/devices`), not its state, `last_changed` or `last_reported` (a working room thermometer can go 8 hours without a change of value, measured over 10 days to 2026-10-31; and at 17:35 that day Bedroom 1's and the hallway's `last_reported` were 223 and 229 minutes old while ZHA had heard from both within 7 minutes, so HA does not write a repeat report of the same value either). `last_seen` has no time zone. Sampled once a minute for an hour that evening, ZHA heard from every room thermometer at least every 32 minutes (the den's; most within 15). **Handled in code since 2026-10-31** (live 18:48 GMT that day, NetDaemon `20261031184734`): a room thermometer ZHA has not heard from for 90 minutes makes its zone's temperature unknown, and the zone gets no heat (CLAUDE.md → Heating). To wake one: press its button, or take the CR2450 out and put it back. Ste's desk thermometer came back at 16:21 the same day |
| 33 | The SNZB-01M multi button does not send the commands the SNZB-01P buttons do | 2026-11-06, read from `zha_event`s while the owner pressed each button of Den - Multibutton: `command` is **`single`, `double`, `triple` or `hold`**, and the **button is the `endpoint_id` (1 to 4)**, with no `toggle`/`on`/`off` as on the SNZB-01P. A press of a button also sends extra level-control events (`step` with `step_mode` 0 or 1, and `stop`), always on endpoint 1, which must be ignored: during a hold they come in bursts, and a single click on button 3 was followed by one | `SonoffButton` in `NamedEntities.cs` matches only `toggle`/`on`/`off` by IEEE, so it will never fire for this device: it needs its own class that matches `command` and `endpoint_id`. Match on `single`/`double`/`triple`/`hold` and the endpoint, nothing else. Not yet confirmed: `triple` was only seen on button 4 (on buttons 1 to 3 the second attempt registered as `double`, possibly clicked too slowly), and no release event follows `hold`. **After the update to `0x00001100` (17:39 UTC the same day, read from `zha_event`s):** `single` and `double` still arrive on all four endpoints and `hold` on all four, but the `step` and `stop` events now arrive on the endpoint of the button held, no longer always on endpoint 1 (the new binding support), so a match on `command` and `endpoint_id` is still right and the `step`/`stop` events must still be ignored. `triple` was seen only on button 2 in that test. A long press that seems dead may just be too long: three `hold`s on button 1 arrived at 17:48 after two listener windows heard nothing, which the owner put down to pressing too long (not confirmed) |
| 34 | A Zigbee firmware update of a battery device keeps failing part-way, and when it ends Home Assistant still shows the old version | 2026-11-06, the Den - Multibutton (SNZB-01M, `0x00001005` to `0x00001100`, about 193 KB). The first install call timed out within seconds (`TimeoutError`: the device was asleep). Started with the button being pressed, it ran at roughly 0.5 to 1.1 % a minute and **stopped by itself four times**, at about 51 %, 90 %, 91 % and 96 % (one with `Status.TIMEOUT`); every install after a stop **resumed from where it stopped** (51.5 %, 90.4 %, 96.75 %), and the fifth went from 96.75 % to 100 % in about 4 minutes with the owner pressing a button every 10 to 15 s. About 2½ hours in all. The install service call blocks until the update ends, and Node's fetch dropped it after 5 minutes (`fetch failed`) while HA carried on. At 100 % the update entity went unavailable for about 7 s and returned **still showing the old version** (device registry too); the device itself answered `0x00001100` when asked (OTA cluster `0x0019`, attribute `0x0002`, `zha/devices/clusters/attributes/value`), and HA's own version caught up about 3 minutes later, after the button was pressed | Run `node tools/ha/ota-update.cjs <update entity> --install`, which fires the call without waiting and follows the entity; a "STOPPED" is not a failure, run it again, with the device awake (press its button every 10 to 15 s). Judge success by asking the device, not the entity (`ota-update.cjs <entity>` with no flag does, and prints both). Don't click the button for other reasons during a transfer (unproven, but the stops may have followed the owner's tests). Plugs and valves are mains or router devices and may behave differently; none has been updated yet (17 plugs `0x00001002` to `0x00002103`, 7 TRVs to `0x00001404` are on offer; the plug image's only changelog line is a metering fix for loads under 110 W, which could move the presence thresholds, so update one plug first and re-read its power) |
| 35 | A phone reads "away" while it is on the Wi-Fi, because the router lists it under a new id | 2026-11-11: Ellie's phone (Galaxy A56) left the router's online list under `Android_17YGONY5` (`0461c717-…`) at about 00:45 UTC and came back as `Android_U5X6Z9YZ` (`ddefda79-…`), a random-address change. Her detector (`ellie-phone-home`) read away all morning with her home; so did her Velop tracker. The router listing her old entry as offline still carries its name and id but **no MAC**, and the phone's *hardware* MAC (About phone → Status) is never the one the router sees: only Wi-Fi → the network → Advanced shows the per-network address, which is what matches `devices[].mac`. **A router reboot (about 17:00 UTC the evening before) was not the cause**: her old entry came back after it and stayed for seven hours. Found by comparing the router's `devices` list with the id in `PresenceService.cs`; the phone's own settings confirmed the match. | `PresenceService.EllePhoneRouterId`, the Linksys Velop tracked list (`tools/ha/velop-track.cjs`), `tools/ha/router-devices.cjs`. Fix: update the id and redeploy the app; setting the phone's MAC privacy to "Use device MAC" for the network would stop it recurring. The Velop options flow has five steps and saves only at the last, so a "walk and abort" of it is not read-only: finishing the loop saved the change (2026-11-11, by accident, with every later step on its own default) |
| 36 | The energy history charts show 0p import and export cost for hours that plainly moved energy, and every `octopus_energy` entity reads `unavailable` | Read 2026-11-12 from the add-on log, the config entries and the core log. HA Core restarted uncleanly at **17:31 UTC on 2026-11-10** ("could not validate that the sqlite3 database … was shutdown cleanly") while the network was still coming up: MG SAIC got a 500, Hypervolt `ConfigEntryNotReady`, and the Octopus entry died with `ClientConnectorDNSError: DNS server returned general failure` reaching `api.octopus.energy`. That is not a retryable error, so the main entry (`A-98D9D332`) sat in **`setup_error`** for good (the two cost-tracker entries are `setup_retry`, "Account has not been setup"), and every rate sensor stayed `unavailable` until someone reloads the entry. `EnergyHistoryPushService` and the backfill price each hour from **those sensors' recorder history** (`ElectricityRateSensorId`, `ExportRateSensorId`), with no fallback to the REST rates the battery planner uses, so an empty history is stored as **0p, not as missing**: the first hour that visibly lost its cost is 19:00 to 20:00 UTC on 10 Nov (grid −0.111 kWh, 0.00p; the hour before moved nothing), shown as `Pushed energy hour … importCost=0.00p` in the log, and the 23:00 hour imported 2.229 kWh at 0.00p. The month price-slot backfill (`BatteryHistoryBackfillService`, ran 17:35 on 10 Nov, two minutes after the sensors dropped) read `unavailable` the same way and wrote a **0p slot at 17:33 into 2026-11-10's `battery-pricing`**, losing the 23:30 night switch. **Fixed 2026-11-12:** the entry was reloaded (`POST /api/config/config_entries/entry/<id>/reload`; loaded in 5 s, rates back at once), the 32 affected hours (10 Nov 19:00 to 12 Nov 12:00 UTC) were re-priced in production from the recorder's power history with the day/night schedule the sensors showed before the outage (7.6p night 23:30 to 05:30, 35.6164p day, 12p export; read from their history, then validated by re-pricing 9 Nov and matching all 24 stored hours to the penny), changing only the two cost fields through `energy-history-replace` (import 0p to 259.86p, export 0p to 193.81p), and 10 Nov's price slots were restored to the other days' pattern. In code, `EnergyRateHistoryReader` now reads the rate sensors as text, keeps numeric stretches, fills any `unavailable` or empty stretch from Octopus's published rates (`OctopusReader` now caches a week back, was one day, or it could not reach the gap) and reports what even Octopus cannot price; the hourly push and both backfills skip such an hour with a warning rather than store 0p. Pinned by `EnergyRateHistoryReaderTests`. **Deployed 14:32 GMT on 2026-11-12** (NetDaemon `20261112143133`; its startup backfill then re-priced the last 6 days to the same figures, and the add-on log shows the reader filling the gap from Octopus). Not committed when deployed. Look at `config_entries/get` with `domain: octopus_energy` (state `setup_error`) before suspecting the app; the same DNS failure at boot is why the import entities were lost on 17 Oct (above) |
| 37 | The boiler runs for 17 minutes, stops, and starts again an hour later, all night, with only Bedroom 3's valve open | Read from recorder history and the production schedules and device-settings blobs, 2026-11-14 (`tools/ha/boiler-runs.cjs`, 70 runs 4–13 Nov; 29 under 25 min). **Not a fault.** Bedroom 3's occupancy is Ellie's phone on the Wi-Fi (`heating.zoneOccupancy`), so overnight the room is "in use" and its 18 °C track (23:00, "house occupied + room in use") applies instead of the 17 °C "not in use" one at 00:00. A room that is in use starts the boiler on its own, without the 3 °C total. The relay then follows the room's own band exactly: **on within a second of the thermometer reading 17.7, off within a second of 18.1** (10, 12 and 13 Nov nights; target 18.0, on at ≤ 17.8, off at ≥ 18.0). The thermometer reads in 0.2 °C steps (17.7, 17.9, 18.1), so the band is two steps wide. A small room heats 0.4 °C in about 17 min and loses it in about 55–65 min, a duty cycle near 25 %, so a night of 8.5 h has 5–7 starts. Coast is no help to a tighter stop: after a relay-off, rooms with an open valve rose a median +0.2 °C (Bedroom 3 +0.0, 34 samples) | To see why a room started the boiler, check its occupancy in the device settings (`zoneOccupancy`) and which track its conditions select, before suspecting the boiler logic. The boiler now calls until target + 0.2 (owner's choice, 2026-11-14; see CLAUDE.md "Calling for heat"), which should cut such a night's starts by about a fifth: check with `tools/ha/boiler-runs.cjs` once it has run for a few nights. A minimum off time would do nothing here (the off periods are already 50–67 min) |
| 38 | Every `octopus_energy_gas_*_current_*` consumption and cost sensor reads `unknown`, so there seems to be no gas usage in HA | Read from the HA API, 2026-11-14. The gas meter's usage is only in `sensor.octopus_energy_gas_e6s12951182562_1902909205_previous_accumulative_consumption_kwh`: its state is the previous day's total and its `charges` attribute holds that day's half hours (`start`, `end`, `consumption_kwh`, `consumption_m3`). The recorder keeps one row per day, so ~10 days of half hours are available. Against the boiler relay (5–12 Nov): about 4.3–4.8 kW of gas while the relay is on, 40–77 kWh a day, and little gas with the relay off (hot water, ~0–10 kWh a day, one bath-sized 9.6 kWh half hour). The tariff then was gas 7.92p/kWh + 28.8p a day; electricity 7.6p 23:30–05:30, 35.6p otherwise, export 12p (read from the rate entities) | Read the `charges` attribute of the previous-day sensor for gas, not the `current_*` sensors |
| 39 | A radiator valve the app believes is open sits idle for hours while its room calls for heat | Read from recorder history (TRV `temperature`/`hvac_action`/`current_temperature` attributes), 2026-11-15. Den radiator 1 was shut at 20:53 on 2026-11-14 by setting 18 °C, 5 °C under its own reading of 23.3 °C. Overnight its reading fell to 17.3 °C, below that setpoint, so when the den called for heat from 02:07 the app's valve check (`TargetTemperature >= CurrentTemperature`, in `HeatingControlService`'s valve switch and `IsValveOpen`) counted it as already open and sent nothing. The TRV itself, 0.7 °C under its setpoint, reported `idle` and did not heat. Radiator 2 was opened properly (reading + 5) and did the work alone, with the den still at 17.6 °C at 07:00 after 5 hours. **A shut setpoint drifts into "open" once the room cools 5 °C, and the TRV does not open for a small gap.** Ten days of recorder history for all seven TRVs: heating 100% of the time with the setpoint ≥ 1 °C above the reading, 62% at 0.5–1 °C, 8% at 0–0.5 °C, never below it (`trv-status.cjs` shows the live view). Radiator 1 was opened by hand at 07:13 GMT (setpoint 22.5) and reported `heating` within 5 s | Read a valve's `hvac_action` as well as its setpoint. Fixed 2026-11-15, live since 07:21 GMT that day (NetDaemon `20261115072031`, commit `4fe1c7a`): a valve counts as open only at setpoint ≥ reading + 1.5 °C (`ValveOpenMargin`), as shut below its reading, and in between is sent whichever it should be |
| 40 | The battery never charges overnight although the app logs `ForceCharging` decisions all night; the use-mode select flips between `Smart Schedule` and `Manual Mode` every ~15 s, and `select.solax_inverter_lock_state` reads `Locked` | Read from the recorder and logbook, 2026-12-02. `lock_state` went `Locked` at 13:33:33 UTC on 2026-12-01 ("no context, device reported it"; the owner updated the inverter's firmware at about 13:30, the owner's account). From then on every `select.select_option` on the use-mode and manual-mode selects returned success, the entity showed the new option for about 13 s, and the inverter's next poll reverted it (logbook: "Stop Charge and Discharge <- no context"). The app, which writes whenever wanted ≠ current and re-ran on every use-mode change, wrote again 1-3 s after each revert: 2,938 reverts from 22:01 to 05:30, SOC 47% at 22:00 to 33% at 05:30 (28% by 07:30), grid import 0 W all night, nothing in the log. **Confirmed by test the same morning:** with `lock_state` set to "Unlocked - Advanced" (08:1x UTC on 2026-12-02, by a session at the owner's request) and the add-on stopped, "Manual Mode" plus "Force Charge" held for 2 minutes and the battery charged at about 5.9 kW; both were then put back. No refused-write log was ever found, and the firmware update setting the lock is the owner's account, not observed. A service call's HTTP 200 says nothing here, as in gotcha 5 | Read the state back, never the status code. Since 2026-12-02 (merged to `main`, not yet deployed at the time of writing) `BatteryWriteGuard` reads the mode back 30 s after each command, warns once per outage ("The inverter reverted the battery mode: wanted X, reads Y"), and backs the same command off for 1 minute, doubling to 10; it also warns when `lock_state` reads `Locked`, and the battery page shows a warning for either. Check `select.solax_inverter_lock_state` first when the battery ignores its schedule; unlocking is done in HA or the SolaX app, never by the NetDaemon app |
| 41 | The battery page predicted charging for half an hour after a 30-minute smart-charge dispatch had ended | Read from the live `battery-plan`, the Octopus sensors and the add-on log, 2026-12-02. `planned_dispatches` held one dispatch, 10:30 to 11:00, and HA's `current_day_rates` event priced only 10:30-11:00 at 7.6p (`is_intelligent_adjusted: true`; the rate sensor's `start`/`end` agreed). But Octopus's REST endpoint publishes the IOG tariff as three blocks with no knowledge of dispatches, so when the rate sensor dropped to 7.6p at 10:30:02 the app found no published boundary there ("not aligned") and fell back to a **60-minute override**: log "Applied rate override 7.6p/kWh: override minutes 630-690". The Auto plan therefore saw 11:00-11:30 at 7.6p, charged 22.4% to 34% in it ("Charging at 7.6p for use from 11:30 at 35.6p") and the page drew the peak at 12:00. Checked live at 11:00: the sensor changed to 35.6p, the log shows "Applied rate override 35.6164p/kWh: override minutes 660-1410" at 11:00:02 and the battery went ForceCharging to Stopped at 11:00:03, so no charge was ever bought at the day rate: the cost was a wrong forecast, not money. Separately an hourly point per hour then drew a charge that stopped at 11:30 as a climb to 12:00 | A rate the live sensor switches to lasts as long as HA's half hours say, not the sensor's own half hour: a multi-slot dispatch leaves the sensor at one value and sends no change at each boundary. Fixed in code 2026-12-02 (committed, **not deployed**: the live app keeps guessing 60 minutes until it is): `PriceAnalysis.DetermineOverrideEndMinutes` scans HA's rates (`IElectricityRatesReader.GetDispatchAwareImportRatesAsync`) for the end of the run at that rate, both in `BatteryControlService.ReactToRateChangeAsync` and in `ElectricityRatePushService`; the 60-minute guess remains only when HA has no matching half hour. Each projection hour also carries `socMidPercent` so a charge that stops at :30 is drawn so, and its halves' actions (`actionFirstHalf` etc.) so the strip is cut at :30 (the hour's single `action` tied and the earlier, charge, won) |
| 42 | The battery fell from 29% to 10% between 06:52 and 09:03 on 2026-12-02, below the Auto zone's 20% floor, while the app commanded nothing | Read from the recorder, logbook, add-on log and `battery-decisions`, 2026-12-02. `sensor.solax_inverter_battery_capacity` 29% at 06:52, 20% at 07:47:51, 16% at 07:59:54, 10% at 09:03:43, then flat at 10% until the 10:30 dispatch charge. `select.solax_inverter_charger_use_mode` read `Smart Schedule` (the app's `NormalTOU`, self-use) from 06:52 except the tests at 08:03-08:05 and 08:12-08:14 (Manual Mode + Force Charge, SOC +1% over those 2 minutes) and the app's own 10:30:07 ForceCharging; `select.solax_inverter_manual_mode_select` read `Stop Charge and Discharge` outside them. The add-on log has **no "Battery state changed" line between the 05:30 end of the night's reverted ForceCharging and 10:30:06**, and `battery-decisions` holds no record before 10:30:06 (nothing was sent). So the discharge was the inverter's own self-use covering the house (energy history: hour 7 battery −1.35 kWh, hour 8 −1.13 kWh against house use of 1.35 kWh each). `number.solax_inverter_selfuse_discharge_min_soc` read 20% throughout (no state change in the recorder) and `feedin_discharge_min_soc` 10%, so the inverter went through a configured self-use floor of 20% and stopped at 10%, which equals the Feed-in floor (and may be the battery's own hardware floor; not checked), and is not the app's. It was already below 20% (07:47) before the lock was cleared (08:00:19), the Axle token (08:22) or any of this morning's rule changes; the previous ten days all bottomed at 29-37% at about 23:30, when the cheap-rate charge starts, so the floor was never tested. The one setting that moved on the day of the firmware update is `selfuse_nightcharge_upper_soc` (30%, changed 13:52 UTC on 2026-12-01, the firmware time, by the integration's read); the min-SOC entity's own `last_changed` is the HA start on 2026-11-10 and so says nothing about when it was last read | The app's floor ("Auto, keeps at least N%") is a planning constraint, not a control: the app never writes a minimum SOC and relies on the inverter's own self-use floor, so an inverter that lets the battery through it (a firmware update on 2026-12-01 is the only change known) leaves the app with no protection, and at 09:28 the new Auto plan, with the battery at 10% and 35.6p to pay, waited for the 7.6p dispatch at 10:30 rather than buying at the day rate. Not established: whether the register really holds 20 (the HA entity may be stale) or the inverter now ignores it; read the min SOC on the inverter or in the SolaX app, and treat a battery below the Auto floor as the inverter's fault, not the app's, until that is known. No code bug was found in this path |
| 43 | There seem to be no lifetime battery energy counters and no battery state of health in HA, though the inverter has them | Read from the device/entity registry, 2026-12-02 (`list-devices.cjs --name "SolaX Inverter"`). The `solax_modbus` integration creates them but **disables them by default** ("disabled by integration", no state, so `/api/states` and `find-entities.cjs` never show them): `sensor.solax_inverter_battery_input_energy_total`, `..._battery_output_energy_total`, `..._battery_state_of_health`, `..._bms_battery_capacity`, `..._remaining_battery_capacity`, `..._chargeable_battery_capacity`, `..._battery_voltage_cell_difference`, `..._e_charge_total`, `..._grid_import_total`, `..._grid_export_total`. What *is* enabled is only the `*_today` counters (`battery_input_energy_today`, `battery_output_energy_today`: reset daily, kWh) and `sensor.solax_inverter_battery_total_capacity`, which reads **0 %** and is not a state of health. Whether the inverter really exposes values for the disabled ones (they may read 0 or unknown on this firmware) was **not tested**: enabling an entity is a write to HA's registry and was not done | Look at the registry (`disabled_by`), not only the states, before concluding an inverter does not report something. To use them the owner enables them in HA (Settings → Devices → SolaX Inverter → entities → show disabled), then reads them back; the NetDaemon app's battery health reads whichever of them has a number and ignores the rest (CLAUDE.md → Battery health) |
| 44 | The battery's percentage and its energy disagree: on discharge a percent costs far less energy than on charge, and the same percent costs different amounts on different evenings | Read from the recorder, 2026-12-02. On the owner's 4 × TP-HS50E (20.4 kWh nominal) a clean charge costs about **21 kWh per 100 %** (middle half 20.0–21.8, 297 swings of ≥ 30 points) and a clean discharge delivers about **17.7** (16.1–19.6, 282 swings), steady month to month. Battery power is **not** under-reading: it equals V × I at the battery (`battery_1_voltage_charge` × `battery_1_current_charge`, 2026-11-29 16:20–18:30), the implied house load (solar + import − export − battery) is plausible, and the integrated power matches the inverter's `*_today` counters to ~1 % over 9 days. The BMS percentage is non-conservative on discharge: on 2026-11-29 16:45–18:02 it fell 81→47 % on 3.4 kWh (about 10 kWh/100 %) and at 17:00–17:12 3 % on 0.1 kWh, and charging that night put 22 % back on for 4.5 kWh (20 kWh/100 %). Charging above ~93 % costs 33 kWh/100 % (the BMS tapers and balances), so a swing is only usable between about 12 % and 93 %. Energy round trip, by contrast, is steady near 91–92 % (277 days from 2026-02-28, battery terminals); the per-percent ratio (0.85) and the energy ratio (0.92) differ, so the loss is not the same thing | Do not take kWh ÷ Δ% from one hour, or from discharge, as a capacity. Use large (≥ 30 points), steady, trimmed swings, keep charge and discharge apart, and judge by trend (`BatteryHealthCalculator`). The planner counts a percent as 0.204 kWh and discharge at 0.95, which is 19.4 kWh per 100 % against the 17.7 measured here, so on discharge it probably overestimates what a percent delivers (not followed up) |
| 45 | A state-of-charge history shows 0 % stretches that are not real | `HistoryService.GetEntityNumericHistory` turns any state it cannot parse, including `unavailable` and `unknown`, into **0** (read from the code, 2026-12-02; not seen to bite on the battery). For power that is harmless (0 W), for a percentage or a counter it is a false reading, and a lifetime counter that reads 0 means "not counting" | Read such entities with `GetEntityTextHistory` and parse them yourself, skipping non-numbers (as `BatteryHealthService` does) |
| 46 | Octopus's public REST API answers **410 Gone** (and a page of valid JSON a moment later) for roughly 1 request in 5; Agile Outgoing's standing charge has `valid_from: null`; Flexible Octopus lists one rate **per payment method** (a `payment_method` on each record, and the tariff key is `varying`, not `direct_debit_monthly`); Intelligent Go's tariff is under `four_rate_ev_electricity_tariffs` with no `standard-unit-rates`; the Tracker is in no product list | Read from the live public API on 2026-12-02 while building the tariff what-if: the same URL failed with 410 and then returned 200 from curl and node alike, with no change in headers. `/v1/products/?available_at=<instant>` lists what could be taken at that time (so a past month gets the versions of that time: at 2026-11-01 Intelligent Go was `IOG-SMB-FIX-12M-26-10-27` at 7.9p night / 37.2p day, the house's own `IOG-SMB-FIX-12M-26-10-01` no longer listed). The house's tariff code is in the `tariff_code` (rate events) or `tariff` (current-rate sensors) attribute of its `octopus_energy_electricity_*` entities, import and `_export_` apart: `E-1R-IOG-SMB-FIX-12M-26-10-01-F` and `E-1R-OUTGOING-VAR-24-10-26-F` (region F, export 12p flat). Never the account API. `OctopusTariffClient` retries 410/429/5xx, tolerates a null `valid_from`, picks direct debit | A client that gives up on the first 410 reports a tariff as "not offered"; one that reads a missing rate as 0p prices it free |
| 47 | The battery page's day chart lost this morning's drop in import price (a smart-charge dispatch, 10:30 to 11:00) after the add-on restarted, though the sensor had really been at 7.6p | Read from the recorder, the add-on log and the stored prices, 2026-12-02. The sensor (`sensor.octopus_energy_electricity_*_current_rate`) went 35.6164p to 7.6p at 10:30:02 and back at 11:00:02 (and again 12:00:04 to 12:30:04), all in the recorder; the app logged "Sensor rate (7.6p/kWh) differs from Octopus rate … pushing override" at 10:30:02. The add-on restarted at 15:18:50 and its first push (15:19:00) stored today's **published** rates, three IOG blocks with no dispatch, over the day's stored prices; production then held exactly `00:00 7.6, 05:30 35.6164, 23:30 7.6` for 1, 2 and 3 December, and no `{date}-published` copy. `ElectricityRatePushService` kept the day's overrides only in memory, and a rate sensor reports changes, not a history, so nothing told the fresh process there had been any. The recorder is the memory that survives: the push now rebuilds today's overrides from the import-rate sensor's history (`EnergyRateHistoryReader`, which fills any unavailable stretch from the published rates so a down sensor is never an override) before the first push of the day. A restart in the middle of a dispatch is judged the same way. Anything that again keeps the day's overrides, or the controller's own `_activeOverride`, only in memory has the same hole | Never assume a value the app learned from a *change* survives a restart: re-derive it from the recorder. Compare the stored day (`GET battery-pricing?houseId=…&date=…`) with the sensor's history (`entity-history.cjs`) to see whether a dip was lost |
| 48 | The battery page showed **0p export** (and the app sent a "prices missing" push at 21:15 UTC) on the evening of 2026-12-02, then showed the real 12p again an hour later, so the same day looked right in the morning. Kevin's house reported the same | Read from the add-on log and the stored prices on 2026-12-03. The app's Octopus reader (`OctopusReader`) refreshes its rates every 30 minutes with two calls, import and export. At 20:59:34 UTC the export call failed (the log line `Refreshed rates: 3 import, 0 export rates` is the only trace: the reader logs nothing). It then **replaced its good export rates with an empty set and kept it for 30 minutes**, and every consumer priced the missing side as 0 (`importRate?.RateIncVat ?? 0` in `PricingSlot.FromEnergyRatesExact`). **Read:** the controller held 0p export from 20:59 to 21:39 (the log's `0 export rates` line, then the "prices missing" push at 21:15 and its "prices are back" at 21:40). **Inferred from timing, not seen in the table:** the hourly push logged at 21:29:33 (one second before the reader's cache was due to expire, at log resolution) went out on the same empty cache, so it stored 0p export for that day, the next and the one after, and, because that day had overrides, also in its `-published` copy (which the page repeats onto assumed days), until the 22:29 push overwrote it. The same line shows it at 14:38 on 2026-12-02 right after a start (`48 import, 0 export`), so a **cold start** is as exposed. Octopus's public API answers 410 for roughly 1 request in 5 (gotcha 46) and the reader had no retry. The stored rows cannot show it afterwards: each push upserts the same row keys and the table's `Timestamp` is that of the **last** write, so a corrected day carries no trace of the zeros. Kevin's house runs the same code (same version, `20261202182909`), but his logs are not reachable from here, so that it was the same failure is inferred, not seen | Read the add-on log for `Refreshed rates: .* 0 export` and `pricesMissing` before blaming the page or the Functions app. Since 2026-12-03 (built, not deployed): a fetch that fails or returns nothing keeps the rates held for the same tariff and is asked again after 5 minutes (410/429/5xx are retried 300 ms and 600 ms later first, the account call included); the controller asks again after 5 minutes while it has no price slots, and `AutoPlanService` makes no plan from no prices (`PriceAt` answers (0, 0) for an empty list, which would have planned against free power); `PricingSlot.FromEnergyRatesExact` carries the last known rate of a side and leaves a slot out while a side has none (never 0); a day with no slots is not pushed and a push that had to leave today out is tried again in 5 minutes; the month backfill leaves a day out when either side has no history at all (**only then**: a side with some history but none for that day was still stretched flat over it, and the backfill rewrote the whole month; fixed 2026-12-03, gotcha 55); `ApplyRateOverride` builds nothing from no slots; the page treats a stored day whose export (or import) is 0 in every point as having no prices (`hasUsablePrices`), for an older app that still pushes one. **A house with no export tariff now gets no price slots, pushes or backfill at all** (a day needs both sides), and warns about it. Test fixtures that want a price on one side only must now give the other side a rate too |
| 49 | A house on Octopus **Flux** showed a flat price for tomorrow and every day after, and the battery plan bought at the 25.6p day rate at 20:00 and at odd times all week, with no sun | Read from production storage and Octopus's public API, 2026-12-03 (Kevin's house; his app `20261202182909`). Octopus publishes Flux rates only to **02:00 the next morning**: at 07:00 on 3 December `standard-unit-rates` ended with one record, 19:00 to 02:00 on 4 December. So "tomorrow" was a single record, `FromEnergyRatesExact` made it one slot at minute 0 that ran to midnight, the stored 4 December had one row (25.6271p import, 10.6377p export) against five on 3 December (00:00 25.6, 02:00 15.5, 05:00 25.6, 16:00 35.8, 19:00 25.6), and `PriceAt` then repeated that flat day on each later day. The planner saw no cheap window and no peak ahead, so it priced "charge now" as the cheapest time ("Charging at 25.6p, the cheapest time ahead") and projected charging at 09:00, 11:00, 13:00 and 15:00 on later days. Intelligent Octopus Go is synthesised three days ahead, so the owner's house never showed it. The app now fills only the unpublished part of a day from the previous day's pattern (`PricingSlot.UncoveredFrom` / `CompleteFromPreviousDay`), for the controller and for the stored prices | Never treat the last rate Octopus returned as the rate for the rest of the day: look at where its `valid_to` is. An open-ended rate (`valid_to` null) covers the day. Compare the stored day (`GET battery-pricing?houseId=…&date=…`) with the public rates for the tariff to see how far Octopus had published |
| 50 | Setting a room thermometer's "Comfort temperature min" fails with HTTP 500 `Failed to send request: device did not respond`, and six of the nine read `unknown` | Tried by hand, 2026-12-03: the SNZB-02D is a sleeping battery device that hears a write only when it wakes. On Bedroom 2's, the first `number.set_value` failed after 16 s; the next, 40 s later, took in 6.5 s and the entity then read 19.0. The `unknown` ones had simply never been read or written since pairing (Bedroom 1's, the den's and the hallway's read 19.0, the factory value) | **Send the write in the moment after the thermometer reports.** Retrying on a timer does not work well: the app's first version (08:42–09:14 that day) sent through the retry layer (30 s, 1, 2, 5… minutes), and most writes failed after 16 s each, five times running for some, keeping ZHA waiting. Writes sent within about a second of a ZHA `last_seen` change took in 0.3–0.4 s, 3 out of 3 (a test script, that morning), and the app now sends on a change of the thermometer's temperature or humidity: the living room's took 2 s after its 09:24:38 report. Not every report-time write takes (the dining room's at 09:22 did not), so the next report is the retry. `unknown` on one of its settings means "never read", not "unsupported" |
| 51 | In SolaX **Feedin Priority** the inverter **imported to charge the battery** and **did not discharge it for the house**: 6.7 kWh bought at 35.6p between 07:00 and 10:40 on 2026-12-03, with the plan believing it was importing nothing | Read from the recorder (`sensor.solax_inverter_grid_import`, `_house_load`, `_pv_power_total`, `_total_battery_power_charge`, `_battery_capacity`) and `battery-decisions`, 2026-12-03; the mode was commanded by the Auto plan ("Sending solar to the grid first", cause `auto`) at 07:00:58, 08:04:16 and 08:47:25. **Grid charging:** 07:00:58-07:31 imported 1.04 kWh with PV 0.00 kWh and the battery took 0.94 kWh; 08:04-08:20 imported 1.79 kWh (PV 0.00), battery +1.22 kWh; 08:47-09:20 imported 3.28 kWh (peak 8.3 kW), battery +2.69 kWh (SOC 87 to 99%), PV 0.64 kWh against a house of 1.29 kWh. Total 4.84 kWh into the battery at 35.6p, about £1.72; the battery was exported at 12p in the force-discharge windows between (2.55 kWh). **No discharge for the house:** from 09:20, SOC 99-100% and the battery at 0 W, the house imported 0.59 kWh in 80 minutes while exporting 0.93 kWh (load spikes of 2.5-3.1 kW against 1-2 kW of sun); at 10:40 it read load 2,440 W, sun 1,070 W, import 1,370 W, battery 0 W. In self-use (05:30-06:50) the same battery covered the house with 0 W import. **Cause not verified:** the all-day charge period (`charger_start_time_1` 00:00, `charger_end_time_1` 23:59, period 2 disabled) with `feedin_nightcharge_upper_soc` 100% is the likely mechanism, but HA exposes no enable for period 1 and nothing was written to test it (owner declined a settings change). The grid charging was seen at 87-98% and the no-discharge only at 99-100%, so neither is proven at other charge levels | Do not command Feedin Priority below a full battery, or when the house may use more than the sun. The planner now models it that way (`AutoPlanner`, FeedIn case) and `FeedInGate` refuses it below 99% or without live readings showing the sun 300 W above the house. To see what it did to a day, integrate import and battery charge over the intervals between `battery-decisions` rows in that state |
| 52 | A battery decision was stored with state `"2"` and logged as "Battery state changed from 4 to 2" | `battery-decisions` row at 2026-12-03T08:20:36Z (FeedInPriority to ForceDischarging, reason "Exporting at 12.0p...") and the add-on log line at the same second; every other row that day, before and after, has the enum's name, and the code path (`RecordDecision`, the log call) only ever passed `state.ToString()`, which gives names. The cause was **not found**; the app restarted at 08:35, 08:41 and 09:14 for updates, so an update swap in progress is possible but not shown | `BatteryControlService.StateName` now writes the names explicitly for the decision record and the log, so they cannot depend on whatever happened. If a number appears in a decision again, look at what else was running at that second |
| 53 | **An Octopus smart-charge dispatch for the car can cover a whole VPP export event, and then the event earns about nothing.** On 2026-12-03 the intelligent dispatching sensor's `planned_dispatches` held 12:30-16:00 (23.1 kWh, `source: SMART`, `charge_point_power_in_kw` 7.4) and 19:00-21:00 (13.2 kWh), the car drew 6.3 kW (`sensor.hypervolt_ev_power`) and the house 1.3 kW, and an Axle export event ran 15:00-16:00 | Read from the live sensor at 12:42 UTC. The Hypervolt integration mirrors Octopus's schedule into `time.hypervolt_schedule_session_N_*` and `switch.hypervolt_charging` was on. The inverter discharges at most 8 kW, so with car and house taking about 7.7 kW the net export is under 0.5 kW (about 50p of bonus against about £4.10 at the 3.68 kW limit with the car paused). Importing while the dispatch runs is billed at the cheap rate, so the car costs little; what it costs is the event | The battery controller discharges in an event whatever the car says (`ApplyVppPlan`), so nothing in the app stops this. The Auto plan holds in such slots (a charging car is never fed from the battery in the plan) and, since 2026-12-03, its reason says the car is why. The app pauses the car for the event itself once the car pause (CLAUDE.md, not deployed) is live. Pausing the charger for the event (`switch.hypervolt_charging` off at the start, on at the end) is the owner's call, a write, and Octopus's smart control may turn it back on |
| 54 | `switch.hypervolt_charging` is not a switch the owner flips: **the Hypervolt integration turns it on at the start of each Octopus dispatch and off at its end**, a few seconds after the boundary | Its recorder history 2026-11-29 to 12-03: on at 15:42 and off at 16:00:02 (29 Nov), on at 19:00:04 and off at 00:00:06, on 04:00:04 and off 04:30:04, on 05:00:03 and off 05:30:03, on 10:30:03 and off 11:00:03 (2 Dec), on 12:00:03 and 12:29:14, and on at 12:03:26 on 3 Dec, held through the 12:30 and later segments of one dispatch; `select.hypervolt_charge_mode` flips Boost and Super Eco in step. The charging current follows within seconds (0 to 27 A in 15 s) | Anything that turns it off for a while must not "put it back" blindly after a dispatch has ended: that starts a charge at the day rate. (`CarChargerVppPause` did exactly that guard until 2026-12-15; it now **locks `switch.hypervolt_lock_state` instead of switching this off**, see gotcha 59, and still puts back only an old record made by the switch, by the same rule.) What Octopus does when the switch is off at a dispatch boundary is **not verified**. **Since the dispatch ended at 05:40 on 2026-12-15 this switch has read off with the car plugged in on Super Eco** (read from the recorder, 2026-12-15): off is the normal state between dispatches, not a sign of no car |
| 55 | After every restart the add-on logs `No electricity import rates available for 2026-10-31 … to 2026-11-23 05:30:04Z: Octopus REST returned none and Home Assistant has no octopus_energy import rate events`, and the battery page shows a **flat import price** (no night window, no Flux windows) for most of every past month, and one flat price for the days still to come | Read 2026-12-03. The warning is the symptom; the cause is the **month price backfill** (`BatteryHistoryBackfillService`, run for each of the last 7 days on every start-up and for any date the page asks for). It queried the rate sensors' recorder history for the **whole month of that date** and posted every day of the month, today excepted. The recorder keeps about ten days (the import sensor's history began at 23 Nov 05:30:04), `OctopusReader` caches only a week (`CacheDaysBack`, and HA's `previous/current/next_day_rates` events hold only yesterday to tomorrow), so nothing could price 1-22 November; `EnergyRateHistoryReader` asked anyway (hence the warning), reported the stretch in `Unpriced`, and the backfill **threw `Unpriced` away and kept only `Entries`**. `FindRateAtTime` then answered "the first rate I have" for a day older than every entry, so the day was posted as **one point at that first rate**: 1-22 Nov at 35.62p all day on the owner's house (stored `battery-pricing` had 1 point, not 3), 25.63p on Kevin's (not the Flux windows), and 23 Nov missing its 00:00-05:30 night. **Not new and not from the gotcha 48 change**: the code is from 2026-02-15, and the stored prices show every month back to February 2026 flat outside its last ~10 days on both houses (a start-up in each month, each flattening whatever the recorder had lost since; a few days of 0p from older bugs too: owner 31 Aug import, Kevin 19-20 Mar). It also wrote **every later day of the month**: 4-31 Dec held 7.6p, the rate (a dispatch) the sensor showed at the 13:44 restart, which the page reads as real prices for those days instead of repeating the daily pattern. Octopus's public API has the rates the whole time (`IOG-SMB-FIX-12M-26-10-01-F` day-unit-rates 35.6164p and night-unit-rates 7.6p, both open-ended from 2026-09-30T23:00Z; no `standard-unit-rates`); the app just never asks beyond a week. The hourly energy-history costs are **not** affected (read from the code 2026-12-03: `EnergyHistoryPushService` and `EnergyHistoryBackfillService` price each hour from `EnergyRateHistoryReader` and skip an hour it cannot price, `HasUnpricedEnergy`, over a window of at most 7 days, inside the recorder), and nothing reads stored past-day prices except the battery page's day chart, its next-7-days overview and the status page (today and tomorrow), not the planner. **Fixed 2026-12-03 (built, committed, not deployed):** `BackfillPricingAsync` prices only the requested day, only if it has ended and **both** sides are `IsPricedThroughout` it (so no extrapolation and no day at all outside the history, and not the partly covered day), asks the reader only for that day ±24 h, and leaves anything else as stored; pinned by `PricingBackfillTests`. **The damage already stored is not repaired by the app**: `tools/ha/pricing-repair.cjs` rebuilds past days from Octopus's public rates (dry run first; on days stored correctly it reproduced the stored prices except where a smart-charge dispatch had begun the night rate early, 29 Oct 22:30 and 24 Nov 23:00, which public rates cannot know), and `--clear` empties the flat future days after the hourly push's reach (today + 2). The `standard-unit-rates` path (Flux) was checked on Kevin's house: with `E-1R-FLUX-IMPORT-23-02-14-F` and `E-1R-FLUX-EXPORT-23-02-14-F` (region F, found by trying every region) all 9 stored days 24 Nov to 2 Dec came back `same`, and no other region did. **Dispatch dips on a repaired day are lost for good**: the sensor history that held them is purged. **Deploy the app to each house before repairing**: until then every restart flattens another day the recorder has lost, and rewrites the repair | A period the history cannot see is left alone, never filled with the nearest rate. Read a stored day's `battery-pricing` for 1 point (it should have 3 on IOG, 5 on Flux) before trusting it; look for `Left the stored prices for … as they are` in the log, which is the fix working. **A second rule, added the same day at the owner's insistence ("historic data that's verified to be good shouldn't be wiped"): a backfill never replaces a stored day with less** (`StoredHistoryRules`, pinned by `PricingBackfillTests`). Before posting a day's prices the backfill reads what is stored (`GET battery-pricing`) and replaces it only if it is empty, holds a price of 0, or the rebuilt day has at least as many points (a stored day's extra points are dispatch dips or cheap windows the rebuilt day cannot see); before `battery-history-replace`, which deletes every point of the day first, it reads the stored times and replaces only if the recorder-built day reaches back to the stored day's start (30 min tolerance); a read that fails replaces nothing. Audit of production 2026-12-03 (read-only, table `Timestamp` = last write, house IDs not printed): **only `energypricehistory` was damaged**; `energyhistory` (hourly kWh and costs) and `batteryhistory` for 31 Oct to 23 Nov are complete on both houses, written when the days were live, and the energy upsert is per hour so it could not remove an hour. 1-22 Nov (and every month back to February, see above) are the flat days; the owner's 23 Nov lost its 00:00-05:30 night, Kevin's lost his 02:00-05:00 window. **Tariff history behind the repair (read 2026-12-03 from the owner's Octopus account API and public rates; Kevin's inferred):** owner agreements `INTELLI-FIX-12M-25-08-29-F` 10 Oct 2025 to 27 Aug 2026, `IOG-SMB-FIX-12M-25-08-29-F` 27 Aug to 10 Oct, `IOG-SMB-FIX-12M-26-10-01-F` from 10 Oct; export `OUTGOING-VAR-24-10-26-F` from 25 Nov 2025 (public record says 15p until 1 Mar 2026 and 12p after, but the live-stored 27-28 Feb read 12p). **What the house recorded does not match those dates**: the hourly costs show the INTELLI night rate 3.49p until 1 Oct, 3.33p from 2 Oct to at least 13 Oct and 7.6p from 18 Oct, so the sensor (and every cost and stored price the app wrote) followed the rates, not the agreement dates; the repair uses what was recorded (INTELLI to 13 Oct, `IOG-SMB-26-10-01` from 14 Oct, a guess for 14-17 Oct where nothing was recorded). INTELLI itself changed rate on 1 Apr (29.88/7.00 to 26.38/3.49) and 1 Oct (to 25.12/3.327). Kevin is on Flux (`E-1R-FLUX-IMPORT-23-02-14-F` / `E-1R-FLUX-EXPORT-23-02-14-F`, region F) throughout: the hour-of-day price shape in his hourly costs is Flux every month from March, and the days the app stored live from 17-19 Feb match the public Flux rates; nothing is known before 17 Feb. **Octopus keeps no dispatch history**: `completedDispatches` takes only an account number and returned just the current window (4 entries from 12:00 on 3 Dec), and the recorder purges the sensor after ~10 days, so past dispatch dips can only be inferred from hourly costs (`tools/ha/dispatch-infer.cjs`: checked against the ~22 days stored with a recorded dip it found about a third of them, and what it flagged overlapped a real dip each time but is only good to the hour). Hourly import costs can't show a dispatch where the house imported under 0.25 kWh, which is most daytime hours on a house with solar and a battery |
| 56 | **Copying a new build over the running NetDaemon add-on corrupts that process, and nothing says so.** The deploy tool's `hardware` task copies to `\\homeassistant.local\config\netdaemon6` without stopping the add-on; the running process has `HomeAssistant.dll` mapped, so from the copy on, any method it has not run yet (the `update-available` handler), type load or log call fails with `System.BadImageFormatException: Index not found (0x80131124)`, `Bad IL range`, `Bad binary signature` or `Unable to get nested type properties`. SignalR's client swallows a handler's exception and the logger fails too, so the log shows only `Exception in observer.OnNext ... An error occurred while writing to logger(s)` (from 12:03:26 on 2026-12-03, until the restart at 12:14:46) or nothing at all, and the process dies with an unhandled `BadImageFormatException` when stopped. Read from the add-on log 2026-12-03 (13:39 and 16:08 presses of "Update now" did nothing; the signals at 08:41 and 09:14 worked on processes started from untouched files). Stop the add-on before copying, or update from the website (a folder swap, then a restart). The app now warns after 30 s when it notices (`filesReplaced`). |
| 57 | **Every backfill (every restart of the app) deleted the day's ten-minute battery readings, so the page showed a gap of up to an hour.** The app stores the charge when it changes and every 10 minutes while it does not (`BatteryHistoryPushService.MaxPushInterval`), but Home Assistant's recorder holds only the **changes**. `BatteryHistoryBackfillService` rebuilds today and the six days before from the recorder at every start-up, and the Functions `battery-history-replace` used to delete every stored point of the day and write the recorder's. Seen 2026-12-03: Supervisor restart at 17:35:50 UTC, the app reloaded its apps in the same process ("Finished loading applications" 17:36:30), the backfill ran for 7 days from 17:36:40, and the stored day went from 16:45:33 (51%) to 17:45:46 (read from `GET battery-history`: nothing between). The reading the new instance pushed at about 17:36:30 was deleted too, at 17:37:09. The charge sat at 51% the whole hour, so the recorder had no point in it, and the chart drew a straight line to the next one. Every earlier restart did the same by the code's logic (not checked day by day). **Fixed** (built, not deployed): the endpoint now merges (`BatteryHistoryMerge`): a stored point is deleted only when the recorder's replacement repeats it (same level within 10 s) or contradicts it (fits neither the level the recorder held then nor the line between its neighbours); `?mode=replace` keeps the old delete-everything behaviour for repairing a bad day. **It cannot restore days already wiped**: the recorder never had those readings. `DailyHistorySimplifyFunction` thins only the house named `blount` (a constant), not the owner's house: the stored 2026-11-20 of the owner's house has 263 points, which is unthinned; for a house it does thin, a backfill of a day it has thinned merges the recorder's points with the hourly ones it kept, a union that does not grow on repeats (the endpoint upserts by time) |
| 58 | **After Home Assistant's connection drops, NetDaemon unloads every app and loads new ones in the same process, and the old instances' background loops, SignalR handlers and timer kept running beside the new ones.** Seen from 17:36 UTC on 2026-12-03 (the reload in 57): stored battery readings in pairs about 45 s apart, each pair 10 minutes after the last, then, once a charge change reset the new instance's timer, two interleaved 10-minute series for the rest of the day; the hourly energy push ran twice every hour (`Pushed energy hour N` logged twice); the 03:00 battery health pass twice; the app-update status report on two six-hourly clocks (`:10` and `:36`); and the `Battery zone rules updated via SignalR` line on two hourly clocks (`:10` from the instance that started at 16:10, `:37` from the new one), the old instance's rules timer re-arming itself. Scheduler jobs (`SchedulePeriodic`) and Home Assistant subscriptions **do** stop on a reload (the hourly price push and the entity push ran once); what survived: `Task.Run`/`Task.Delay` loops that watched only the process-wide `ShutdownToken`, `System.Threading.Timer`, and **handlers on the shared `SignalRConnectionService`, which were never removed**. NetDaemon's disposed context still reads state (its cache is shared), but it refuses commands only through NetDaemon's own `CallService`: **our `RetryingHaContext` sent through the shared retrier and the runner's live connection, so a ghost could have moved hardware.** What the evidence shows: the boiler relay logbook since the reload is six changes, each matching a logged decision; the inverter's mode selects likewise (every `Battery state changed` was triggered by the new instance); no `relay reads`/`reverted` warnings. One unexplained pass: at 06:52:24-25 on 2026-12-04 a `SignalR schedules updated` pass turned den radiator 1 off and, a second later, on at the same temperatures (18.1 against 18), the signature of two instances with different hysteresis memory; not proven, since valve setpoints are not in the logbook. **Fixed** (built, not deployed): `IGracefulShutdownService` is now scoped (`AppScopeShutdownService`: cancelled by a process shutdown or by the instance's scope being disposed), `ISignalRConnectionService` is scoped (`AppScopedSignalRConnection`: takes off what the instance registered when disposed), the rules timer checks the token, and `RetryingHaContext` sends nothing after it is disposed. NetDaemon waits only 3 s for an unload, so disposal only cancels. Singletons that need the process-wide ones (`PushKeyService`) get the concrete classes. A real NetDaemon app model unload is shown to dispose scoped services (`WhenNetDaemonUnloadsAnApp_ItsScopedServicesAreDisposed`). Also: a failed battery push used to retry at once, in a tight loop, because the last-push time was not updated; it now waits a minute |
| 59 | **The Hypervolt in Super Eco (and Eco) charges the car from whatever its CT sees going out to the grid, and it cannot tell the battery's forced export from solar surplus.** Seen 2026-12-04 13:31-14:15 on the owner's house: with Auto force-exporting 3.68 kW at 12p by day and the car plugged in, the charger switch came on (device-reported, no HA context) within seconds of each export start, current rose, the controller saw the car (> 1 A), stopped the battery or charged it, the export vanished, and the car stopped 4-10 s later; then the plan exported again. Gaps between a switch-off and the next switch-on: 6 s, 8 s, 25 s, 65 s, 1½ min, and 7 min twice (not explained). Every switch-on had the inverter in Force Discharge and 3.6-3.7 kW to the grid; the Hypervolt's own sensors read it as `generation_power` 3530 W / `grid_power` -3530 W (no solar CT). With no app running (13:41:35-13:42:15) the car ramped to 25.7 A and the export fell from 3.67 to 2.0 kW: left alone, Super Eco feeds the car from the battery. Before that day the switch came on only in Boost (an Octopus slot): 24 Nov-2 Dec had no Super Eco switch-on during a forced export. Switch-on to current above 1 A took 8-43 s (the switch rises at 0.1-0.5 A first). Each loop also cost money when the planner answered the start with a grid charge (12.7 kW import at 35.6p at 13:42:22; 6.4 kWh in the 12:00-12:30 dispatch was genuine). **Fixed** (built, tested with fakes, not deployed; never tried on the real charger): the Auto plan offers no export or feed-in first while the car is plugged in and its mode follows surplus (`binary_sensor.hypervolt_car_plugged`, `select.hypervolt_charge_mode`: Eco and Super Eco follow it, Boost and unknown do not), outside a VPP export event, and `CarChargeDamper` (10 s on, 30 s off) stops the controller reacting to a car that flickers. The plugged and mode entities are named in device settings `carCharger` (`chargerPluggedSensorId`, `chargeModeSelectId`), else the Hypervolt's own if HA has them. Not fixed by that: a VPP export event still exports into a Super Eco car. **The pause for an event or a joined Power Down is now a lock, not a switched-off charger (owner, 2026-12-15, built and tested with fakes, not deployed, never tried on the charger): a charger switched off does not stay off in Super Eco (the switch came on by itself within seconds of the export, with the switch off beforehand), so the app locks `switch.hypervolt_lock_state` (on is locked; it exists, and read off, unchanged, for the 10 days before 2026-12-15). Unproven: that a locked charger stops following an export and stops a charge already running; what it does on unlock. `tools/ha/charger-lock-test.cjs` tests it by hand** | An export that the car's charger follows is not an export. Read the charger's mode and plug before believing a planned export |
| 60 | **Octopus re-plans the smart-charge dispatches roughly every 30 minutes, at about :28 and :58, and a daytime window announced one half hour is usually gone the next.** `binary_sensor.octopus_energy_*_intelligent_dispatching` attributes read 2026-12-04: 11:58 had 12:00-13:00, 14:00-14:30, 17:00-18:30, 19:00-20:00, 20:30-21:00; 12:28 cut today to 12:00-12:30 and moved the rest overnight; 12:58 had nothing by day; 13:28 announced 14:30-15:00, 15:30-18:00 (16.5 kWh), 18:30-19:00, 20:00-20:30; 13:58 had 15:00-15:30, 16:30-17:00, 17:30-18:30, 19:00-20:00, 23:00-23:30. Of everything announced that day only 12:00-12:30 happened (completed 2.16 kWh). 3 Dec: planned 12:04-16:00 at 12:05, completed 12:00-14:00 plus 13:30-14:00 at 0.47 kWh. A planner that prices an announced window at the night rate and acts on it (export now at 12p to buy back at 7.6p) is betting: about +3.6p a kWh if it happens, about -27p if it does not (12p earned, 35.6p ÷ 0.95 to replace at the evening peak). The page also showed windows for 15 minutes after Octopus had cleared them (Home Assistant cleared them 0.5 s after the plan that priced them was published). **Changed** (built, tested with fakes, not deployed): a planned dispatch prices a slot cheap only once it has started or starts within 30 minutes (`AutoPlanService.DispatchCheapLead`); the car is still treated as charging in any slot a dispatch covers, and the page still marks far dispatches but at the price the slot really has; and the controller re-plans and republishes at once when the dispatching sensor's planned windows change (`HypervoltPro3.PlannedDispatchesChanged`) | Never trust a dispatch more than ~30 minutes ahead. `tools/ha/dispatches.cjs` shows what Octopus has planned and completed |
| 61 | **A battery held at 100% drifts to 99% within about an hour, and Force Charge at 99% draws 0 W while the inverter obeys.** Seen on the nights of 2026-12-04/05 and 05/06 on the owner's house (recorder, add-on log and `who-changed` read 2026-12-06): charged to 100% by 02:00, held `Stopped` (the charge fell to 99% at 03:08 and 02:45), then at 05:01:25 the Auto plan sent ForceCharging to top up the "0.2 kWh of room" in the last 7.6p slot (`AutoPlanner` counted only exactly 20.4 kWh as full). The inverter took the command (`select.solax_inverter_manual_mode_select` went to `Force Charge`, lock state `Unlocked - Advanced` throughout, no revert) but the battery drew **0 W for 29 minutes** until the app's own switch to self-use at 05:30; the house ran on grid import at 7.6p either way. That is the 99% point of gotcha 51 (3.2 kW at 97%, about 0 at 99%) measured under Force Charge rather than Feed-in Priority. The `ChargeWatch` read "99% then, 99% now" after 20 minutes as an inverter fault and pushed "Inverter ignoring the battery" at 05:21:56 on 5 and 6 December (bypassing quiet hours), with a wrong "obeying again" held to 07:00. On 4 December the top-up began at 05:16, under 20 minutes before the switch, so nothing fired. The slow drift from 100% is **unexplained**: about 125 W more load than grid import was seen while held (an inverter standby draw or a sensor offset, not chased). **Changed** (built, tested with fakes, not deployed): the planner offers no "charge" at 98.5% of capacity or more (`ChargeTaper.FullForChargingPercent`) and its feed-in model no longer grid-charges there (it had been the same top-up under another name), the not-charging alert is silent when the charge began at 97% or more (`ChargeTaper.NoStallAlertFromPercent`), and that alert is now "Battery not charging" under its own episode (`inverter-charge`), with no "obeying again" when it ends. **Unmeasured:** whether Force Charge at 98% charges, and what the BMS does between 97% and 99% under Force Charge | Never judge a charge by the percentage alone near the top: the last points take next to nothing. A stall alert means something only below about 97% |
| 62 | **An offline Hypervolt leaves every one of its entities at its last value, with the integration still `loaded`, so a frozen reading looks valid.** Seen 2026-12-06 on the owner's house: the charger lost its cloud link at 13:13 and Home Assistant logged `custom_components.hypervolt_charger.hypervolt_api_client` "sync.apply failed: Device is offline" 149 times; `sensor.hypervolt_charger_current` (27.7 A), `ev_power` (6322 W), `session_energy` (4645 Wh), `ct_power`, `grid_power`, `house_power` and `switch.hypervolt_charging` (on) then had **no recorder row at all** until the owner reloaded the integration at 16:57:41, when every one went `unknown` | Read from the recorder, the state objects and the add-on log on 2026-12-06 (read-only). **The car itself kept charging until 16:00**: the meter drew 6.6 to 8.6 kW from 12:31 (the house-load sensor read 6.6-8.6 kW), the import rate sensor read 7.6p and the dispatching flag was on until 16:00, and the Hypervolt's own schedule sessions (`time.hypervolt_schedule_session_1/2_*`) were 12:30-13:00 and 13:00-16:00, although Octopus's `completed_dispatches` lists only 12:30-13:30 (4.48 kWh), so **do not take the dispatch list as what the car drew**. From 16:00 the house drew 0.3-0.6 kW (one 2.5 kW spike at 16:20) while the charger still read 27.7 A, and the app held the battery `Stopped` (12:30:29 until 16:58:11; the 15:21-15:38 ForceCharging at 7.6p, 96% to 100% at 3.3 kW on top of the car's 6.6 kW, was priced from the dispatching flag and the 7.6p rate, both on until 16:00, not from the frozen current; **whether Octopus really billed 13:30-16:00 at 7.6p is not verified**, since its `completed_dispatches` stops at 13:30 and its planned list read none from 12:39). Cost of the wrong hold, 16:00 to 16:58: 0.577 kWh imported, 20.6p at 35.6p, with the battery on 99% (integrated from `sensor.solax_inverter_grid_import`). **How often the sensors really change** (recorder, 2026-11-26 to 12-06): the union of grid, house, CT and EV power and current has a median gap under 2 s and a 99.9th-percentile gap of 12 s (grid_power alone 3-4 s median, 9 s at p99); the only gaps over 3 minutes were the charger's real outages: 3.1 min at 13:09 on 6 Dec just before this one, then 46.6, 12.6, 52.5, 12.8, 176, 50.6, 232.3 and 224.4 minutes. Voltage, session energy, the switch, the plug sensor and the mode can hold one value for hours or days and prove nothing about freshness. **Topology:** the car is behind the inverter's meter. Over 794 minutes of charging with a claim of 2 kW or more (current x 230 V), the house load the app computes (solar + import - export - battery charge, `FeedInGate.HouseLoadW`) was 1.01 times the claim at the 1st percentile and 1.07 at the median; it fell under a third of the claim for 0.8 minutes in total outside this incident, in stretches of 10 to 20 s at the start or end of a session. NetDaemon 25.46 has no `last_reported`, only `LastUpdated`, which moves on a changed value or attribute | `HypervoltPro3.LastReportedAt` is the newest `LastUpdated` among the fast sensors that hold a value, and `CarReadingGuard` (built and tested with fakes, **not deployed**, never tried on the real charger) treats the current as old after **5 minutes** without one. An old reading is **not** "not charging": the car charged for 2 h 47 min after the link died, so while the meter still shows a load that fits the last claim (once this run of the app has seen it agree) the battery stays held, and with no meter reading or a claim under 2 kW it is released at once. A fresh claim of 2 kW or more that the load stays under a third of for 2 minutes is ignored as well. **Disbelief is sticky**: an ignored reading counts again only when the meter shows 90% of the claim for 30 s (or the claim falls under 2 kW from a charger that is reporting), because a house load that merely climbs back over a third of it, like the 2.5 kW oven at 16:20, is not the car. Plug, mode and switch read as unknown while the charger is quiet. The decision and the log say why. Checked against the other silences (2026-12-06, recorder 29 Nov to 6 Dec, stored `battery-decisions` from 2 Dec): of 14 silences of 20 minutes or more in voltage, CT power and house power together, nine had `grid_power` still changing (hundreds to 2,214 changes), so the charger was reporting and the union of five sensors is not stale; five were whole-charger silences (29 Nov 07:52-08:44 and 08:57-11:53 UTC, 1 Dec 15:11-16:01 and 16:01-19:54, and 6 Dec). In the four before 6 Dec the current was 0 A, the house load averaged 615-825 W (no car draw), and no frozen claim could hold the battery; the stored decisions, which start 2 Dec, show no hold inside any silence from 2 Dec to 5 Dec, and none exist for 29 Nov and 1 Dec, so a hold from a planned-dispatch car slot on those two days is unchecked. Only 6 Dec began with a claim (27.7 A) and a hold (206 minutes of the 224). The three-sensor definition would have called the charger offline in nine silences where it was reporting. Known limits: a stale hold lasts through any sustained house load over a third of the claim (about 2.1 kW) from the moment the car stops; an app restart (a deploy included) during a stale but charging spell loses the meter latch and releases the battery into the car; on a house whose car is not behind the meter a coincidental 30 s of matching load would latch the meter. Not covered: what `LastUpdated` shows after a Home Assistant restart while the charger is offline (its entities then probably start `unavailable` and are skipped), the car energy the planner takes out of use (`ReadCarKwhAsync` integrates the recorder's current, so 16:00-16:57 on 6 Dec counts about 6 kWh of car that did not happen), and a status-page row or notification for a silent charger. Never decide from a charger entity's value alone, and never read its `last_changed` as "when it last spoke" (gotcha 3) |
| 63 | **The SolaX export-limit number reads 3680 W but only accepts 0 to 2500, so it cannot be written to its own value.** `number.solax_inverter_export_control_user_limit` (read 2026-12-08): state 3680, `min` 0, `max` 2500, `step` 100. solax_modbus 2026.01.2 declares 2500 for this inverter (X1-IES Gen5 is not among its exceptions), and Home Assistant 2026.2.2 refuses `number.set_value` outside `min`..`max` (`ServiceValidationError`, out_of_range; read from its source, not tried here). The disabled entity `number.solax_inverter_config_max_export` (600 to 60000) is what raises that maximum when enabled and set. The integration also shows a written value at once, before the inverter has taken it | Check an entity's `max` attribute before lowering a number you must put back. Judge a write after the next 15 s poll, not at once. The app never writes this number or `config_max_export` (owner, 2026-12-08): it holds a trimmed export by remote control instead (gotcha 66) |
| 64 | **The two Octoplus event entities are one list, and a session leaves `available_events` the moment it is joined or starts.** Octopus Energy integration 19.2.1, source read 2026-12-08 from `config/custom_components/octopus_energy`: `..._octoplus_power_down_events` subclasses the saving session entity, both join services run the same mutation, and `available_events` holds only unjoined future events for the account's region. `joined_events` entries have no `code` and may have `octopoints_per_kwh` null. Refresh is every 15 minutes, and within about a minute of a successful join; a failed join raises an error. The join services take `event_code`, targeting an event entity | Remember sessions yourself if you need past ones that were not joined, and confirm a join by its id in `joined_events` |
| 65 | **The "weekend Happy Hours" sensor is not a token count, and the power-up entity mixes unlike things.** Octopus Energy integration 19.2.1 (source read 2026-12-08): `sensor.octopus_energy_*_octoplus_weekend_happy_hours` is `int(tokenBalance / 2)`, so it assumes two tokens an hour though Octopus may charge more on some weekends. On `event.octopus_energy_*_octoplus_power_up_events`, `events` holds the public free electricity sessions (with a `code`) **and** the account's joined power-ups (`code` null, `id` the joined `eventId`); `available_events` holds both `TURN_UP` and `WEEKEND_HAPPY_HOUR` offers that have a capacity status, with `availability` but no type. Nothing was offered and nothing joined when read, so a booked entry has not been seen. **There is no service to join a Power Up** (the integration's services as registered on the house, read 2026-12-08: join saving session, join power down, join weekend happy hour, redeem points): it is opted into on Octopus's side, and the app can only plan one that shows as joined. | Read the sensor as bookable hours. Take only code-less entries as the account's own. Expect a booking to be refused. `join_octoplus_weekend_happy_hour_event` (`event_code`) must target the power-up entity. `node tools/ha/octoplus.cjs` shows all of it, read-only. |
| 66 | **SolaX remote control (solax_modbus 2026.01.2, the version installed): what its entities really do.** Read from its source ([plugin_solax.py](https://github.com/wills106/homeassistant-solax-modbus/blob/2026.01.2/custom_components/solax_modbus/plugin_solax.py)) and [mode 1 document](https://github.com/wills106/homeassistant-solax-modbus/blob/2026.01.2/docs/solax-mode1-modbus-power-control.md) on 2026-12-08; **none of it tried on this inverter**. (1) In "Enabled Grid Control" a **negative** active power is export and positive is import; the integration subtracts the house load and writes the result as "Enabled Power Control", which is what `sensor.solax_inverter_modbus_power_control` then reads (`active_power_target` shows the adjusted figure). `measured_power` is positive for export. The `mode_8_9` select offers the same option names with the **opposite sign**. (2) The numbers and selects are held in Home Assistant and sent only when `button..._trigger_mode_1_7` is pressed; they survive restarts, all are sent (the reactive power read -1200 var here until set to 0), and changing one while a loop runs changes the command. (3) `autorepeat_duration` is a loop in Home Assistant that re-sends on every poll (15 s); at 0 the command is cancelled at the next poll. When it runs out, one Disabled write is sent and not confirmed. A Home Assistant restart loses the loop and sends nothing: only the inverter's own `duration` (default 20 s; the document asks for at least the poll plus 5 s) ends it, after which the document says the inverter returns to its use mode. (4) There is no minimum-charge clamp. Writes can be lost without an error. `autorepeat_remaining` is only Home Assistant's timer. (5) Not established: what `timeout` does, how it behaves with Manual mode / Force Discharge, whether the lock state matters. Oscillation after disabling at about 98% and over is reported (the project's issue 1658) | Send everything, then the trigger, last. Read back `modbus_power_control` and the grid meter, not the numbers you set. Leave the inverter in self-use underneath. Test with `tools/ha/remote-export-test.cjs` before relying on it |
| 67 | **A house's Home Assistant can still have the default home location, central Amsterdam, and nothing complains.** The app asks Open-Meteo about `zone.home`, so its solar is forecast from the weather there. Seen on the second house on 2026-12-10, about 440 km out. Its solar over 5–10 December was forecast at less than half of what it made (7.0 against 15.0 kWh), **very likely because of this**: rebuilding those forecasts from what Open-Meteo had forecast the day before (`previous-runs-api.open-meteo.com`, `shortwave_radiation_previous_day1`, city centres) gave 8.7 kWh for Amsterdam and 17.2 for York, and the owner's own forecasts for 5–9 December were about right (17.6 against 17.3 kWh). Rebuilding from the ordinary forecast endpoint afterwards cannot tell: it returns the weather as it turned out. The location was established without access to that Home Assistant: the app uploads sensor states, and the Sun integration's `sensor.sun_next_*` times (dawn, rising, noon, setting, dusk, midnight) are computed from the home location, so solving them for latitude and longitude gives it back (root-mean-square 21 s; it fits central Amsterdam to about 1 km, and the same method puts the owner's house where it is). Not seen from `zone.home` itself | When one house's solar forecast is far worse than another's, check its home location first (Settings → System → General). The forecast snapshots record the location each day's sunlight was fetched for (`batteryforecastsnapshots` → `SunlightJson`) |
| 68 | **"Stale = unknown = no car" let a forced export drain 7 kWh into a plugged-in car, and the export guard's inputs go null exactly when the charger is offline.** Seen 2026-12-14 on the owner's house (GMT; figures as read from the recorder by the session that investigated, not re-read by the one that fixed it). The Hypervolt, in Super Eco, was plugged in at 13:43 (`binary_sensor.hypervolt_car_plugged` on, changed 13:43; `select.hypervolt_charge_mode` Super Eco) and lost its cloud link at 13:47 (gotcha 62 again). `HypervoltPro3.IsPluggedIn` and `ChargeMode` read null while the charger is stale (`CarReadingGuard`, 5 minutes), and `CarSurplusMode.AbsorbsExport` treated null as "no car", so none of gotcha 59's defences fired. The Auto plan force-exported at 16:17 from 85% ("Exporting at 12.0p: it can be bought back at 7.6p from 23:30"; every decision that afternoon also said "the car charger has not reported since 13:47, so its reading is ignored"). At 16:17:30 the grid meter (`sensor.solax_inverter_measured_power`, positive = export) read 3687 W; by 16:20 `sensor.solax_inverter_house_load` had gone from about 450 W to 7460 W and the export had fallen to 545 W; over 16:20-16:40 and 17:00-17:20 the load stayed at 7.2-7.5 kW and the export at 0.4-0.8 kW (a second export 16:57-17:18 covered a joined Power Down, 17:00-18:00); in self-use from 17:18 the car went on charging from the battery until about 17:30. About 7 kWh left the battery (85% to 39% by 18:00) for a planned 2.4 kWh export, the house imported about 1.7 kWh at 35.6p that evening and the Power Down earned almost nothing. **Two holes:** (1) a quiet charger's plug state and mode were read as null, and for this guard null meant "no car", although a plug state and a mode change rarely and Home Assistant still held the right answer; (2) nothing watched whether an export reached the grid, so a guard that missed the car (or a load that is not the car) went unnoticed. The Hypervolt's own VPP pause could not have helped either: `CarChargerVppPause` needs `IsSwitchOn` to read on, which is null while stale, and a "turn off" to an offline charger cannot be heard or read back. The remote-control trim's own check (`SolaxRemoteExport.Taking`, grid meter under half of the trimmed power on two looks at least 15 s apart, the first 45 s after the start) reads the same symptom as "the inverter did not take the remote control" and falls back to the ordinary full-limit Force Discharge for 30 minutes (`FailedFor`), which a car following surplus diverts just the same. **Changed** (built, tested with fakes, not deployed; never tried on the real charger): the export guard (`BatteryControlService.ReadCarAbsorbsExport`, and so `AutoPlanRequest.CarAbsorbsExport`) reads `ICarCharger.LastKnownIsPluggedIn` / `LastKnownChargeMode`, what Home Assistant holds whether or not the charger is reporting, when the live reads are null; and `ExportDiversionGuard` stops an Auto export whose grid share is under half of what was sent while the house load is 2 kW over what it was just before, after 60 s in force and 15 s confirmed, then holds Auto exports off for 60 minutes (doubling to 4 h for repeats within 12 h) | A quiet charger's plug state and mode are the last ones Home Assistant holds: use them, never null, wherever "would this go into the car" is asked. Judging an export means comparing the grid meter with what was sent, not only reading the car. `tools/ha/entity-history.cjs` on `sensor.solax_inverter_measured_power` and `sensor.solax_inverter_house_load` shows a diverted export as export falling while load rises by about the car's draw |

## Recipes

**Scripts first.** [tools/ha/](tools/ha/README.md) has tested Node scripts for the common jobs, which
already apply the gotchas above: `entity-history.cjs` (real transitions, with `end_time` always set),
`find-entities.cjs` (matches friendly names too), `list-devices.cjs` (the registry: model, area,
entity names, live state), `pair-zigbee.cjs` (ZHA join plus house-style renames) and
`put-automation.cjs` (HA automations from `tools/ha/automations/*.json`). Only the last two write. Reach for them before writing ad-hoc queries, and add a script there if you find yourself
writing the same query twice.

### Are the entities this repo depends on actually alive?

The single most useful check. Extract every entity ID bound in
`Backend/App/apps/NamedEntities.cs`, compare against `/api/states`, and remember gotcha 12
— buttons won't appear in an entity-ID scan.

Baseline as of 2026-10-17: **40 entity IDs bound, 31 healthy.** The expected-offline set is
the MG car (cloud, `setup_error`), seasonal plugs (`switch.christmas_tree`,
`switch.lego_village`), two WiZ lamps, and `switch.kitchen_plug_heater_switch`
(deliberately unplugged). Anything else being down is new.

### What hardware is this entity actually on?

`/api/states` does not expose manufacturer or model, and entity IDs lie after a rename
(gotchas 10 and 11). The device registry is authoritative:
`node tools/ha/list-devices.cjs --model SNZB-02` reads it over the WebSocket API. Without the
script, `POST /api/template`
reaches it — this works on the instance and is the only reliable way to group devices by
hardware type:

```jinja
{{ device_attr('sensor.bathroom_temperature', 'manufacturer') }}
{{ device_attr('sensor.bathroom_temperature', 'model') }}
```

Iterate over a filtered set to fingerprint the whole fleet at once:

```jinja
{%- for e in states.sensor
      | selectattr('attributes.device_class', 'defined')
      | selectattr('attributes.device_class', 'eq', 'temperature')
      | map(attribute='entity_id') | list -%}
{{ e }} | {{ device_attr(e, 'model') }} | {{ state_attr(e, 'friendly_name') }}
{% endfor -%}
```

Do this before buying batteries or assuming two devices are the same type.

### When did a device really stop reporting?

`node tools/ha/entity-history.cjs <entity_id> --hours 240` does all of this. By hand:

```
GET /api/history/period/{iso_start}?filter_entity_id={entity_id}&end_time={iso_now}
```

Collapse consecutive identical states to get transitions. The recorder writes only on
state *change*, so a device that stays `unavailable` across an HA restart produces no new
row — which is exactly why gotcha 3 bites.

### Which integrations are broken?

```
GET /api/config/config_entries/entry
```

Each entry carries `domain`, `title`, `entry_id`, `state`. Anything not `loaded` is a
problem: `setup_retry` keeps retrying (often just a powered-off device), `setup_error` has
given up and needs a reload or re-auth. Reload one with:

```
POST /api/services/homeassistant/reload_config_entry   {"entry_id": "<entry_id>"}
```

`{"entity_id": "<any entity on it>"}` works when you don't have the entry ID. A reload
re-creates that integration's entities, resetting their timestamps (gotcha 3) and briefly
showing them unavailable.

**Do not reload the `zha` entry** to chase one Zigbee device — it drops every Zigbee device
in the house, heating sensors included, and will not revive a flat battery.

Cloud integrations (`octopus_energy`, `mg_saic`, `hypervolt_charger`, and `solax_modbus`, which is local Modbus TCP to
the SolaX Wi-Fi dongle but has been seen to fail the same way) go
`setup_error` after an internet outage and **do not self-heal**. Octopus feeds
`ElectricityRatePushService` and battery pricing, so stale rates are a real consequence.

### What is actually deployed?

Never infer from git — pushed is not deployed.

```bash
curl -s https://homeassistant-prod-functions.azurewebsites.net/api/version
```

Returns `<timestamp>-<sha>`; the SHA is the deployed commit. See [DEPLOYMENT.md](DEPLOYMENT.md).

## Device inventory

Physical notes that aren't recoverable from code or the API. Battery levels are a
**2026-10-17 snapshot** — re-query rather than trusting these numbers.

### The NetDaemon add-on

`c6a2317c_netdaemon6` (container hostname `c6a2317c-netdaemon6`): `boot: auto`, **`watchdog: true`** since
2026-12-02, when the owner approved turning it on (read back from the Supervisor with
`node tools/ha/addon.cjs c6a2317c_netdaemon6 info`; it had been off, so a crashed app stayed down). `hassio_api: true`,
`hassio_role: default`, `auto_update: false`. Whether the watchdog restarts the app after a clean exit
(code 0), as an OTA update leaves it, is not established, so the app restarts its own add-on after an update
(DEPLOYMENT.md → OTA update). The app reports the watchdog and boot settings to the website.

### Battery replacement by device type

Neither battery type nor tooling is exposed over the API, and they are what you most want
to know before walking upstairs. Models below come from the device registry (authoritative
— see the recipe above); battery types are marked by how they were established.

**Fill this in as you go.** Whenever a device is opened, record its battery and the tools
needed, and upgrade its † to ✔︎. A row marked `unrecorded` means nobody has looked yet —
that is a gap to close, not a dead end.

| Device type | Battery | Tools | Count | Devices |
|---|---|---|---|---|
| Tuya **TS0001** fingerbot (`_TZ3210_j4pdtz9v`) | **CR2** ✔︎ | **None — toolless** ✔︎ | 1 | Boiler-Fingerbot |
| SONOFF **SNZB-02D** temp/humidity | **CR2450** ✔︎ | **Small Phillips** ✔︎ | 9 | Every room thermometer — bedrooms 1/2/3, dining, living, kitchen, games room desk, den (added 2026-10-19), hallway (added 2026-10-20; nine counted in `zha/devices`, 2026-12-03). The screen's snowflake shows below the ZHA setting "Comfort temperature min" (`number.*_comfort_temperature_min`), which the heating app sets to the zone's target − 0.2 °C (since 2026-12-03; CLAUDE.md → heating notes) |
| eWeLink **SNZB-01P** button | **CR2477** ✔︎ (owner, 2026-11-19, in the Dining Room Desk button) | unrecorded | 4 | Dining Room Desk, Games Room Desk, Dining Bookshelf, Christmas Tree |
| SONOFF **SNZB-01M** 4-button remote | **CR2477** (owner, 2026-11-06) | unrecorded | 1 | Den - Multibutton (paired 2026-11-06, IEEE `a4:c1:38:10:a1:af:ff:ff`, updated that evening from firmware `0x00001005` to `0x00001100` / 1.1.0; gotcha 33 for its events, gotcha 34 for the update) |
| eWeLink **SNZB-02P** temp/humidity | **CR2477** † | unrecorded | 1 | Bathroom — **not** an SNZB-02D, do not fit a CR2450 |
| SONOFF **TRVZB** radiator valve | **3 × AA** (LR6 alkaline) † | unrecorded | 7 | Bedrooms 1/2/3, dining, living, den (radiators 1 and 2, added 2026-10-18, fresh batteries) |
| eWeLink **SNZB-03P** motion | unrecorded | unrecorded | 2 | Porch, Motion-Sensor-02 |
| SONOFF **SNZB-05P** flood | unrecorded | unrecorded | 1 | Kitchen flood detector |

✔︎ verified by hand on the actual device.
† from the manufacturer's published spec, not yet confirmed on these units — check the cell
before buying in quantity.

**CR2477 covers six devices** (four buttons, the den multi button and the bathroom sensor) and **CR2450 covers
eight** (every other room thermometer), so two coin-cell types plus AAs and a single CR2
stock the whole house.

### Batteries, lowest first

These levels are now also **recorded daily**, so the trend is no longer something you have
to catch by hand: `DeviceBatteryApp` pushes every replaceable cell's level to
`POST /api/device-batteries`, and `GET /api/device-batteries?houseId=&days=N` reads it back
newest day first. That exists because the fingerbot's cell died on 2026-10-08 and nothing
noticed for nine days.

Two things to know when reading that data. A sensor that is `unavailable` is stored with a
null percent and `isAvailable: false`, **never 0%** — a device off the mesh has not reported
a flat battery (gotcha 6 again), and a run of unavailable days is itself the finding. And
the selection is `sensor` domain, `device_class=battery`, entity ID ending `_battery` or
`_battery_N`: that trailing number is load-bearing, because the living room and dining room
thermometers are `_battery_2` and `_battery_3` (gotcha 11), and it is what keeps phones, the
car and the SolaX home battery — all of which also carry `device_class=battery` — out of a
list meant for cells someone has to replace. As of 2026-10-19 it selects 24 devices (21 on
2026-10-17, plus the two den radiators and the den thermometer), which matches the inventory
above exactly — counted by applying `DeviceBatteryPushService.IsReplaceableBatterySensor`'s
rules to a live `GET /api/states`.

| Level | Device | Battery entity | Used by the C# app as |
|---|---|---|---|
| **1.0** (unverified) | Boiler-Fingerbot | `sensor.tz3210_j4pdtz9v_ts0001_battery` | `BoilerFingerbot` |
| **22%** | Dining Room – Desk – Button | `sensor.ewelink_snzb_01p_battery` | `DiningRoomDeskButton` |
| 94% | Bedroom 3 – Radiator (TRV) | `sensor.bedroom_3_radiator_battery` | `Bedroom3RadiatorThermostat` |
| 95% | Bedroom 1 / 2, Dining, Living – Radiator (TRVs) | `sensor.*_radiator_battery` | `*RadiatorThermostat` |
| 100% | Bedroom 1 / 2 / 3 – Climate | `sensor.bedroom_*_climate_battery` | `Bedroom*Temperature` |
| 100% | Games Room – Desk – Climate | `sensor.sonoff_snzb_02d_battery` | `GamesRoomDeskTemperature` |
| 100% | Living Room – Climate | `sensor.sonoff_snzb_02d_battery_2` | `LivingRoomClimateTemperature` |
| 100% | Dining Room – Climate | `sensor.sonoff_snzb_02d_battery_3` | `DiningRoomClimateTemperature` |
| 100% | Den – Climate (new 2026-10-19) | `sensor.den_climate_battery` | `DenClimateTemperature` |
| 100% | Hallway – Climate (new 2026-10-20) | `sensor.hallway_climate_battery` | `HallwayClimateTemperature` |
| 100% | Den – Radiator 1 / 2 (TRVs, new 2026-10-18) | `sensor.den_radiator_*_battery` | `DenRadiator*Thermostat` |
| 100% | Kitchen temperature and humidity | `sensor.kitchen_temperature_and_humidity_battery` | `KitchenTemperature` |
| 100% | Bathroom – Climate | `sensor.bedroom_3_temperature_and_humidity_battery` | `UpstairsBathroomTemperature` (gotcha 10) |
| 100% | Games Room Desk / Dining Bookshelf / Christmas Tree – Buttons | `sensor.*_button_battery` | `*Button` (bound by IEEE) |
| 100% | Porch motion, Motion-Sensor-02 | `sensor.ewelink_snzb_03p_battery`, `sensor.motion_sensor_02_battery` | `PorchMotionSensor` |
| 100% | Kitchen flood detector | `sensor.sonoff_snzb_05p_battery` | not used |

### Per-device notes

**Router: Linksys MX5500 Velop AX** (mesh), the default gateway at `192.168.1.1`, firmware 1.1.7.216940
(2026-07-09). Read from the router on 2026-10-19: its JNAP API (`POST /JNAP/` with an `X-JNAP-Action` header)
answers `core/GetDeviceInfo` without a login, but the connected-devices list (`devicelist/GetDevices`) needs the
admin password. Home Assistant has discovered it over UPnP as "Linksys10796" (a pending, un-set-up `upnp` flow,
which gives traffic stats only, not devices). The phone trackers are useless while HA is only reachable at home
(gotcha 20), so this is the candidate for presence: the community **Linksys Velop** integration
(`uvjim/linksys_velop`, HACS custom repository, maintained) has device trackers for chosen Wi-Fi devices.

**Installed 2026-10-19; working since HA Core was upgraded on 2026-10-20** (integration 2026.10.1 on HA
2026.10.2). The trackers update every ~10 s with the phone's IP, and away is declared 180 s after a phone drops
off (`consider_home`). History, from HA's system log and states:
- **On HA 2026.2.2 it could not work.** Release 2026.10.1 does not load there (it uses
  `SensorDeviceClass.UPTIME`, which that HA lacks, though its `hacs.json` claims HA 2026.1 is enough), and
  under 2026.9.1 the entities were written only when the entry loaded, never on later polls, so trackers were
  stuck at whatever was true at load. A config entry created by a newer release fails with `migration_error`
  under an older one; downgrading means deleting and re-adding it (the owner types the router password).
- The router's node status sensors (`binary_sensor.router_status`, `child_node_1_status`, `child_node_2_status`)
  crashed in `pyvelop` (`super(type, obj): obj (instance of NodeAdapterInfo) is not an instance ...`) under
  2026.9.1 and starved the trackers, so they were **disabled** in the entity registry. Still disabled; not
  re-tested on 2026.10.1.
- **Phones appear under random names.** Android phones use a random Wi-Fi address per network and show up as
  `Android_XXXXXXXX`. **Ellie's phone (Samsung Galaxy A56, SM-A566B) is now `Android_U5X6Z9YZ`**, router id
  `ddefda79-f4a1-44b1-998d-8f829ce2269e`, Wi-Fi MAC `B2:6D:B6:6C:0D:0F` on the CTHULU network (read from the phone's own
  Wi-Fi settings by Ellie, 2026-11-11). **Her address changed once already:** she was `Android_17YGONY5` (found by its IP,
  192.168.1.253 on 2026-10-19; router id `0461c717-bf51-4b13-b17a-f58c2e0cada0`, tracked as
  `device_tracker.android_17ygony5`, read `home` 2026-10-20) until about 00:45 UTC on 2026-11-11, when that entry left the online
  list for good and her detector read "away" all morning while she was home. The router rebooting at about 17:00 UTC the
  evening before was *not* the cause: her old entry came back after it and stayed for seven hours. The phone's own
  *hardware* MAC (About phone → Status, `A0:1B:9E:61:41:1A`) is never seen by the router; only the per-network address
  under Wi-Fi → the network → Advanced is. `tools/ha/router-devices.cjs` lists the online devices to find the new entry,
  and the integration's tracker followed the old one, so `device_tracker.ellie_phone_wifi` read `not_home`. **Swapped to the
  new entry on 2026-11-11** with `tools/ha/velop-track.cjs --swap`; it kept the entity ID and name, and has read `unknown`
  since (the integration's per-device query returns nothing for a phone on a secondary Velop unit, which she is: Child node 2).
  The heating app never reads these trackers. The
  entries named `Ste-s-A54` and `Ruth-s-A55` (also tracked) were not online while both phones were at home, so
  they are probably stale entries from before the random addresses, and the phones' current entries are
  unknown. Find each by the IP the phone shows in its Wi-Fi settings, as for Ellie's.
- Everything the router sees online is in `sensor.mesh_online_devices` → `devices` (name, router id, IP, which
  Velop unit). **Use this, not the trackers, for presence:** on 2026-10-20 Ste's phone (router name "unknown",
  MAC `A2:10:03:4A:15:87`, id `ce8b9c19-dd29-4250-8b90-6fccf8cef4b9`, IP 192.168.1.129 per the phone) was in
  this list on Child node 1 with no IP, while its tracker stayed `unknown` for good: the trackers' per-device
  query returns no connection data for phones on a secondary unit. Ellie's tracker works only while she is on the
  main router. The NetDaemon app's phone detectors read this list. Trackers kept, renamed
  `device_tracker.ste_phone_wifi` and `device_tracker.ellie_phone_wifi`. **Ruth's phone (Samsung Galaxy A55,
  SM-A556E) is `Android_SBFUAFP4`**, router id `ec6744ee-6707-4f8d-8fa4-6de13650bdb7`, MAC `8E:60:52:EE:88:75`,
  192.168.1.22, tracked as `device_tracker.ruth_phone_wifi` since 2026-10-20 (read `home`). Found without
  touching her phone: it was the only device to come online after she woke, minutes after her HA app reported in
  for the first time since the night; not confirmed from the phone itself. The stale `Ruth-s-A55` entry (on the
  router's offline list) is no longer tracked. **Ruth's phone goes into flight mode overnight** (owner,
  2026-10-20), so it is off the Wi-Fi while she sleeps and her phone detector reads "away" at night.
  "Android_304051d4d2134f188932394429bf9c2e" (192.168.1.26) was online while her phone was in flight mode, so it
  is not hers; not identified.

**HA Core upgrade, 2026-10-20: 2026.2.2 → 2026.10.2.** A full backup was taken first (slug `9066c98e`, 281 MB,
on the host and copied to `C:\Users\stero\HomeAssistantBackups\9066c98e.tar`, hash-checked); restoring it puts
back 2026.2.2 with every add-on. Only Core and Linksys Velop were updated; the OS (17.1), the add-ons (NetDaemon
26.3.0 must match what the app is built against) and the other HACS integrations (SolaX, Hypervolt, MG) were
left on their old versions, which all loaded. Compared with a snapshot taken before: no entity disappeared, none
that worked became unavailable, no errors in the system log; ZHA gained ~50 entities (TRV boost/timer controls,
plug LED switches) that nothing uses. The NetDaemon app reconnected by itself within about a minute and resumed
from its saved boiler belief.

**Zigbee mesh** (read from ZHA's neighbour tables on 2026-10-20 with `tools/ha/zigbee-mesh.cjs`; LQI 0–255).
The coordinator is a SONOFF ZBDongle-E in the living room; the 15 routers are the smart plugs. Strong near the
hub and upstairs (bedroom 3 plugs relay most of upstairs). **The den is the weak spot:** its four plugs reach the
hub at only 41–73 and none hears it directly; den traffic leaves via the kitchen heater plug (60 to the hub). The
**boiler fingerbot's parent is the games room desk plug**, so boiler control depends on that weak path. The
washing machine plug is barely heard (10). The porch sensor's last parent was the bedroom 3 lamp plug; there is no
router near the porch. **"Bookcase Light Strip" is a dead router** (not seen since 2026-08-10) still in ZHA;
remove it or power it. Bedroom 2 and the bathroom have no router of their own. Most useful addition: a mains
Zigbee plug between the den and the living room (the hallway has no sockets; see the den re-read below); another
near the front door for the porch sensor. A fifth den plug, the sideboard lamp's, joined on 2026-10-23; it is in
the 2026-10-24 re-read below. Where the sideboard stands in the den is not recorded.

**Den re-read 2026-10-21 ~23:05 BST** (same script, plus each den router's full neighbour table and HA's system
log). Unchanged in shape. *Inside* the den the links are good: the four plugs hear each other at 138–201, and every
battery device's link to its parent is fair to strong (Den - Radiator 1 221, Games Room desk climate 173, desk
button 172, Den - Radiator 2 156, Den - Climate 129; the weakest is the **fingerbot, 106, to the games room desk
plug**). Everything except the fingerbot (both den TRVs, both thermometers, the desk button) hangs off the
**games room heater plug**. The way *out* of the den is the problem: the hub hears the den plugs at 46–65 and none of them lists the hub;
the best exit is the kitchen heater plug (104–138 from the den), whose own link is 98 hub→plug but only **31
plug→hub**; the next is the dining bookshelf plug (61–85 from the den, 176/113 to the hub). Failures since
2026-10-20 (add-on log): `device did not respond` on the den TRVs (12:30 and 21:01, each in a burst with other
TRVs), the fingerbot (21:01, gotcha 24), the games room desk plug (09:28) and also the **dining** TRV twice, so not
only den devices fail; zigpy's `ZIGBEE_DELIVERY_FAILED` hit 33 times over the same period across five devices, two
of them in the den. The failures come in bursts of several commands to sleepy devices at once, which a weak
backhaul makes worse. The fix stands: a mains router between the den and the hub. **The hallway has no sockets**
(owner, 2026-10-21), so a plug there is out; the options are the living room's wall nearest the hallway, moving the
Zigbee dongle that way on a USB extension, or an always-powered in-wall switch module (needs a neutral) on a
hallway light.
`zha/devices`' own `lqi`/`rssi` per device are no use for this: all ten den devices read 180 / −55 dBm (or close),
which looks like the coordinator's reading of the last hop into it, not each device's own link (inferred from the
identical values; not confirmed in ZHA's source). Use the neighbour tables.

**Re-read 2026-10-24 ~16:15 BST**, the day after two plugs joined (den sideboard lamp, living room motion lights).
**Neither improved the way out of the den.** The sideboard plug is inside the den (games room heater 187, desk plug
175) and leaves the same way as the others (kitchen heater 102/111; the hub hears it at 59, it does not list the hub).
The living room motion lights plug sits on the hub's side (light tree 200, Bedroom 1 heater 149, hub 177/108), and
the den plugs hear it at 0–24, so it is no bridge. The hub now hears the den plugs at 59–103 (TV 103, the best yet)
and none lists it; the kitchen heater plug reads 118/49 (98/31 on the 21st). One snapshot each, and LQI moves
between reads, so treat those small rises as noise. The fingerbot is still on the games room desk plug (116). Failed
commands in the NetDaemon log (`did not respond` / `timed out`, including retries): 6 from 08:34 to 17:50 on the
23rd, none from then to 02:38, and **32 from 02:38 to 16:51 on the 24th**: Bedroom 3 TRV 9, den radiator 2 9,
fingerbot 5, den radiator 1 3, living room TRV 3, games room heater plug 2, Bedroom 2 TRV 1. Not like for like
(a colder day, more commands), but no sign of improvement, and Bedroom 3's and the living room's failures mean the
den's backhaul is not the whole story. The fix still stands: a router on the den side of the living room, or the
dongle moved that way.

**Re-read 2026-11-02 ~14:40 GMT**, two days after the boiler relay replaced the fingerbot (`tools/ha/zigbee-mesh.cjs`,
compared with the 21 October dump by `zigbee-mesh-compare.mjs`). **Signal has not improved; failed commands have.**
Each device's weakest link on its best path to the hub averages 108 against 116 (14 better, 27 worse), and the den 111
against 122, which is within what LQI moves between reads. The den still leaves by the kitchen heater plug (den 141,
then dining bookshelf 113, desk plug 175, light tree 173, hub 142). The hub hears the four original den plugs at
41–70 (46–65 on the 21st). **Den - Boiler relay is the first den device to hear the hub back** (78/82; it is a
router, in the boiler cupboard), which is a second way out, though weaker than the one in use. The sideboard plug
reads 33. Battery devices have changed parents, several for the worse: **dining TRV 42 on the Bedroom 1 heater plug**
(132 on the dining bookshelf plug), **living room TRV 59 on the Bedroom 3 lamp plug** (120 on the light tree),
Bedroom 2 TRV 73 (117), bathroom thermometer 58, Bedroom 1 thermometer 61. One improved a lot: Bedroom 3 TRV 101 on the
lamp plug (42 on the shelf plug). Failed Zigbee commands (`failed-commands.cjs`; retries count, moves are the logged
valve and boiler changes): 22–30 October 252 in 390 moves (0.65 a move, 0.56 without the fingerbot), 1 November to
14:30 on the 2nd 14 in 89 (0.16), none of them on the relay. That is two days, and no fewer moves. The cause is not
established: the signal figures don't explain it, and the 31 October deploy also removed the fingerbot's presses and the
valve-holding around them, so fewer commands may be colliding. The fingerbot is still paired and answering (last seen
that afternoon, on the relay at 140), and "Bookcase Light Strip" is still a dead router in ZHA.

**Re-read 2026-11-14 ~17:30 GMT**, a day after the 3 s command pacing (`CommandPacer`) went live (`zigbee-mesh.cjs`,
and `failed-commands.cjs` on a log reaching back to 22 October). **No command has been lost**: the log has no "Giving
up", and the boiler relay has never failed a command. Since the pacing deploy (21:11 on the 13th) 13 attempts failed, on
TRVs only, and every one went through on its first retry (9 commands; a re-sent command can fail more than once
before its retry). Failed attempts per logged valve/boiler move: 0.21–0.44 a day on 8–13 November (159 in 515), 0.21 on
the 14th to 17:28 (9 in 43). One day, so not yet a measured improvement. Failures still come in pairs a few seconds
apart (22:26 on the 13th, 17:27 on the 14th), and Bedroom 3's TRV fails most (17 on the 13th) on a strong link (137
to the Bedroom 3 shelf plug), so it is the number of commands, not its signal. Signal: the den's way out is the best
yet (kitchen heater plug 140/77 to the hub, against 118/49 on 24 October); the hub still hears the den plugs at only
52–107 and none lists it; the relay's own link to the hub fell to 32/37 (78/82 on 2 November), which does not matter
while it routes through the den plugs (231/215). Battery links that were weak on 2 November are mostly better (dining
TRV 136, living room TRV 119, bathroom thermometer 109); the weakest now are Bedroom 2's TRV (76, on the Bedroom 1
heater plug), Bedroom 1's thermometer (77), the kitchen thermometer (77) and the den thermometer (82). The washing machine
plug is still barely heard (79/15), "Bookcase Light Strip" is still a dead router, and the old fingerbot is still
paired (parent: the relay, 183).

**House layout as the mesh shows it** (drawn from the same tables, 2026-10-21; the owner said it was right apart
from left and right being swapped, and on 2026-10-22 that the den runs all the way to the back wall, both corrected
here; room sizes, doors and the rooms without a plug are still guesses). Ground floor, seen from the front: the
den/games room down the whole left side, front to back; then the hallway (with the stairs and the cupboard under
them) and porch, with the kitchen behind the hallway; then the living room (hub) at the front right with the dining
room behind it. The den reaches the rest by radio mainly through the kitchen heater plug, which is why its links
to the hub are so weak. First floor: Bedroom 1 directly over the living room (its heater plug and the
hub hear each other at 182–190), Bedroom 3 at the front over the hallway and porch, Bedroom 2 over the dining
room, and the bathroom (least certain) over the kitchen. Nothing heard over the den. Interactive plan:
https://claude.ai/artifact/XbaeYg9sZ5XAZE8VBmQSQv (private to the owner). The web app's 3D view draws the same plan
from `Frontend/src/utils/houseModel.js`, which is the copy to correct when more is learnt about the house.

**WiZ lamps.** Five Wi-Fi bulbs (the desk lamp and porch light both report WiZ app `homeId` 12642957 over UDP
`getSystemConfig` on port 38899, read 2026-10-23; the others were off): Games room desk lamp, Lamperion
Bane of Shadows (Bedroom 2), Porch light, Living room lamp and, **since 2026-10-23, the Den tall lamp**
(`light.den_tall_lamp`, model SHRGB, MAC `98:77:d5:18:12:e0`, 192.168.1.223 by DHCP, area Games Room, i.e. the
den). The owner plans more than one den lamp, so "tall" is part of the name. A new bulb is invisible to HA until it
has been added in the WiZ phone app, which puts it on the Wi-Fi: before that HA's WiZ discovery finds nothing and the
bulb is not in the router's list. Once it is on, HA discovers it by itself within a minute or so, as a pending `wiz`
flow (`config_entries/flow/progress`). Confirm that flow, then name it with `rename-device.cjs --platform wiz`
(tools/ha). It is a tall standing lamp in the den's front left corner, between the TV and the sofa (owner), and is
placed there in the 3D view's `DEVICE_SPOTS`. The view only shows it once the NetDaemon app has been restarted since
the lamp was added (gotcha 26).

**Where things are** (owner, 2026-10-22; drawn in the 3D view, with every device below at a fixed spot in
`DEVICE_SPOTS`). Laminate floors throughout (planks running front to back), off-white walls, grey carpet on the
stairs, wooden four-panel internal doors (the hallway to living room one slides). The den is **9 m long and 3.6 m
across** at its widest, which sets the model's scale; its sofa is a DFS Euphoria corner sofa in duck egg (short end
along the front wall against radiator 2, long side running back towards the middle, facing the TV), its TV 65", the
living room's 49"; the living room sofas are a purply red. The kitchen worktops and breakfast bar are white marble.
The hallway's radiator is at the kitchen end of its right wall, and the kitchen door opens into the hallway. *Den:* Ste's corner desk in the back left corner (desk plug, button,
thermometer, WiZ lamp and heater plug there), window in the back wall with a back door to its right, the **boiler
in a cupboard in the back right corner** (so the fingerbot is there, though HA gives it no area), a toilet next to it
along the right wall, Den radiator 1 on the toilet's wall and radiator 2 on the front wall, TV on the left wall
towards the front, a door near the front of the front wall, and a door to the kitchen next to the stairs. *Kitchen:*
doors from the hallway and (near the front) to the dining room, window at the back, worktops in a U (sink under the
window, hob on the left wall, then the built-in oven and fridge), a breakfast bar from the middle of the right wall,
and the heater, a **small portable unit on the front wall**. *Dining room:* back door at the left of the back wall,
window the rest of it, table and six chairs in the middle, Ruth's corner desk in the front left corner, her desk
heater on the right wall pointing at the desk, the radiator on the left wall. *Living room:* open to the dining room
along the right half of its back wall, TV on the left of the back wall, the stick lights in the middle of it, the
**Zigbee hub in the front right corner**, window and radiator on the front wall with a sofa in front, another sofa
on the right wall. *Hallway:* a radiator on the right wall that nothing controls, and the front door to the porch.
*Porch:* open at the front; the porch light is left of the front door. Not described yet, so only placed by guess
or on a grid: the dehumidifier plug (put next to the desk heater's plug, since the two hear each other at 255), the
door from the hallway to the living room if there is one, and everything upstairs.

**Porch motion detector** — eWeLink SNZB-03P, `binary_sensor.ewelink_snzb_03p_occupancy` (drives the porch
light automation). **Drops off Zigbee repeatedly**, read from recorder history on 2026-10-20: unavailable spells
on 15, 16 (twice), 17 and 18 October, from seconds to two hours, each ending by itself, and again from 04:19 BST
on 20 October. Its battery read 100% each time just before, so a weak link from outside the house is the more
likely cause than the cell. While unavailable it sees no motion at all (gotcha 6). Fixes if it persists: a mains
Zigbee device nearer the porch to act as a repeater, or re-pairing. Last motion before the 20 October outage:
22:15 BST on the 19th.

**Boiler relay** — `switch.den_boiler_relay`, device "Den - Boiler relay" (SONOFF MINI-ZBD, a mains-powered Zigbee
dry-contact relay, so a router with no battery), area Games Room (the den, where the boiler cupboard is). Bought by the
owner to replace the fingerbot with an on/off input that reports its state: switching it "off" twice is harmless,
where every fingerbot command is a press of a toggle (gotcha 31). Paired 2026-10-31 15:02 GMT with
`pair-zigbee.cjs`; start-up behaviour set to **PreviousValue** (owner's choice: after a power cut it comes back as it
was), read back from `select.den_boiler_relay_power_on_behaviour`. It also has an external switch input (S1/S2) set to
"Edge trigger", which toggles the relay on every change of a switch wired there, and `_detach_relay` (off). **Wired to
the boiler and replacing the fingerbot since 2026-10-31** (owner: connected, tested by switching it on from HA at
15:31 GMT, read back on 1 s later, and the boiler ran; and nothing else can make the boiler fire). The app drives it in
`Relay` mode (`boilerControlPath: 1`) and puts it back to the state it wants at every evaluation pass (CLAUDE.md →
Heating). Its state is a reading of the relay, not of the boiler: a relay that reads on with the boiler cold means
the boiler, not the relay, is at fault.

**Boiler fingerbot (retired 2026-10-31)** — replaced by the boiler relay above; the app no longer uses it. What
follows is its history. `switch.tz3210_j4pdtz9v_ts0001`, friendly name `Boiler-Fingerbot`.
Tuya TS0001 (`_TZ3210_j4pdtz9v`) on ZHA. Takes a **CR2 battery**, and replacing it is
**toolless** — the case opens by hand. It is a *momentary
button pusher*, so one switch toggle equals one physical press of the boiler's button, and
it reports **no feedback at all** — `_boilerOn` in `HeatingControlService` is a belief, not
a reading. Exposes `_up_movement`, `_down_movement`, `_sustain_time`, `_mode`, `_reverse`
and `_touch_control` for arm calibration. Died 2026-10-08 17:25 UTC and went unnoticed for
nine days because of gotchas 5 and 6.

**Back online 2026-10-19** after the owner fitted a new CR2 (told to us; the cell itself is not
observable). Read from the HA recorder: `switch.tz3210_j4pdtz9v_ts0001` went `unavailable` →
`off` at 08:03:22 local on 2026-10-19, after ten days unavailable, with the same entity ID, so
nothing in `NamedEntities.cs` needs changing. Its battery sensor reads **`1.0`**, which is
unverified — it may be 1% (nonsense for a fresh cell) or a 0–1 fraction/raw value; check it
against the daily `device-batteries` snapshot before trusting or alerting on it. A press has
**not** been tested, and the app still does not drive the boiler (control path is a setting, see
below), so "active" here means *reporting to HA*, not *controlling the boiler*.

**The boiler has two control paths, and the fingerbot is only one of them** (established by
the owner, 2026-10-17). The boiler can be driven either by the fingerbot pressing its
button, or by the **boiler thermostat**: the boiler's own temperature- and time-based
thermostat, a **portable unit that normally lives in the kitchen** (owner, 2026-10-19; older notes
called it the "external" or "kitchen scheduler"). A **physical switch at the boiler** chooses
between them. That switch is not a
Zigbee device, not an entity, and not readable from HA in any form, and neither is the
boiler thermostat: an `/api/states` sweep on 2026-10-17 found the **only** `climate.*`
entities to be the five radiator TRVs and the car — there is no wall-thermostat entity, so
HA cannot see the mode, the programme, or the setpoint.

**In boiler-thermostat mode the boiler's physical button is dead**, so a fingerbot press does
*nothing at all* — it is not an override, it is a no-op. The two paths are exclusive, not
additive.

**As of 2026-10-17 the switch is set to the boiler thermostat**, and has been for the
period covering the fingerbot's death. So:

> **Since 2026-10-17 the app knows which path it is on, because someone tells it.** The
> `heating.boilerControlPath` field in the **device-settings** blob (a number: 0 = boiler
> thermostat, the default, or 1 = fingerbot) gates every boiler action in `HeatingControlService`: in
> boiler-thermostat mode it makes no fingerbot call, holds no `_boilerOn` belief, runs no
> verification and issues no corrective press, while valves and heater plugs carry on
> unchanged. Change it in the web UI under **Settings → Boiler control** on the heating page;
> the change reaches the app over the existing `device-settings-changed` SignalR event. It is
> still only a claim about the house — **nothing can verify it against the physical switch**,
> so if someone flips the switch and not the setting, the app is wrong again and silent about
> it. Set it to `fingerbot` only after the switch at the boiler has actually been moved.

**2026-10-19, confirmed by the owner by hand:** a single `switch.turn_on` on the fingerbot
(`switch.tz3210_j4pdtz9v_ts0001`) physically pressed the boiler button and the boiler responded. So
the boiler's switch was on the **fingerbot** path at that moment, no longer the boiler thermostat as
on 2026-10-17. Nobody checked what `heating.boilerControlPath` was set to; if it is still
0 (boiler thermostat) the app is not driving a boiler that can now be driven. HA kept the switch at
`on` afterwards and never reverted it (read back from the recorder later that morning), so the
fingerbot's HA state **latches**: each on/off change is one press, and the state says nothing about
the boiler. The app relies on that to spot presses made outside it. Whether a `turn_off` also
physically presses has not been watched. The owner chose to leave it as it was.

**A change of the fingerbot's state does not prove the boiler was pressed** (owner, 2026-10-22). At 02:42 BST on
2026-10-22 the app's `turn_on` got no answer from HA within 20 s, the switch reported `on` by itself 32 s later (no
context in the logbook), and the boiler never fired: two open den valves and later an open Bedroom 3 valve all kept
cooling for three hours (read from TRV history). So the state is at best "the command reached the fingerbot", not
"the button was pressed", and certainly not what the boiler is doing. Only radiators warming or cooling behind open
valves say whether the boiler runs. Anything that reads a press from this switch (the app's outside-press watcher,
`tools/ha/realign-boiler.cjs`) is reading a claim, not a fact.

- **`Backend/App` is not currently heating this house.** Every boiler decision
  `HeatingControlService` made in this period was discarded by a dead button — and since
  2026-10-17 it no longer makes them, because the control-path setting defaults to the
  boiler thermostat. The boiler thermostat plus the TRVs' own regulation is what has
  actually kept the house warm. The app's boiler control only becomes real again when
  someone physically flips the switch at the boiler **and** sets the control path to
  `fingerbot`.
- The dead fingerbot therefore cost nothing in comfort, and the CR2 is **not** urgent — it
  is a prerequisite for *returning* control to the app, not a repair of a house that is
  currently broken.
- `BoilerVerificationService` is actively misleading in this mode, both ways. It verifies a
  turn-on by looking for a ≥ threshold rise in TRV `CurrentTemperature`, and a turn-off by
  looking for a fall after a settling period. A coincidental boiler-thermostat burn passes a
  turn-on that never happened; such a burn during a turn-off window fails a turn-off
  that did. On failure `HeatingControlService` **presses the fingerbot again** to "correct"
  the mismatch ([HeatingControlService.cs](Backend/App/Services/Climate/HeatingControlService.cs)) —
  a press that can never work, against a button that cannot respond, costing mechanical
  wear and CR2 life for nothing. **Gated since 2026-10-17**: in boiler-thermostat mode
  verification is not run at all and the corrective press cannot be issued, and the
  pending verification is discarded on entering that mode so it cannot resurface later.
- Radiator warmth is evidence that *the boiler fired*, never evidence that *the app made it
  fire*.

Still unrecorded: how the switch is labelled and which way is which, the make/model of the
boiler thermostat, and its programme. Worth capturing next time someone is at the boiler —
without them, nobody can tell from this repo whether the app is live.

**Games room desk climate** — `sensor.sonoff_snzb_02d_temperature`, a Sonoff SNZB-02D.
Battery replaced 2026-10-17 after dropping to 5%. Worth watching regardless of level,
because it is the `games desk` zone's **only** temperature source: when it dies
`GetCurrentTemperatureForRoom("games desk")` returns null, `EvaluateSchedule` hits its
`currentTemperature == null` early return, and Ste's desk heater silently stops being
controlled — no error, no alert. (The `den` zone read it too until 2026-10-19; it now has
its own thermometer, below.) The same holds for every room's thermometer. It is one of **eight** identical SNZB-02Ds (gotcha 11), so
a CR2450 and a small Phillips screwdriver cover every room thermometer in the house except
the bathroom.

**Den climate** — `sensor.den_climate_temperature` / `_humidity` / `_battery`, device "Den - Climate", a
Sonoff SNZB-02D in the **Games Room** area (there is no Den area; the den radiators are there too). Paired
2026-10-19: joined ~90 s after the ZHA join window opened, as soon as it was powered on (a new unit needed no
button press), with `tools/ha/pair-zigbee.cjs` (the example in its README is this exact run). First readings: 20.8 °C / 55.2 %, against 21.4 °C at Ste's desk at the same moment. It
measures the whole den, unlike the desk thermometer, and since 2026-10-19 it is what the `den` zone reads
(`DenClimateTemperature` in `NamedEntities.cs`), so it drives both den radiator valves; the `games desk` zone
keeps the desk thermometer. Deployed 2026-10-19 (app `20261019112544`) and verified from production: the den
zone's room state read 19.2 °C, matching `sensor.den_climate_temperature`, while Ste's desk read 21.6 °C. If it dies the den is simply not controlled; the desk
thermometer is **not** used as a fallback. Named the way Bedrooms 2 and 3 are: every entity renamed to
`den_climate_*` and the temperature/humidity entities named after the room. RSSI/LQI are disabled by the
integration, as on every other unit.

**Hallway climate** — `sensor.hallway_climate_temperature` / `_humidity` / `_battery`, device "Hallway - Climate", a Sonoff
SNZB-02D in the **Hallway** area, paired 2026-10-20 with `tools/ha/pair-zigbee.cjs`. Its first reading was 25.7 °C / 50.1 % with the
battery at 100%. It was awkward to pair: see gotcha 22. In `Backend/App` it is `HallwayClimateTemperature`, read by the
`hallway` zone, which is a thermometer only (no switches, so no boost, schedules or share link). That zone also needs a room
named "Hallway" in the schedules blob and a place in the layout (the heating page cannot add rooms): see CLAUDE.md → Heating.

**Radiator TRVs** — `climate.{room}_radiator_thermostat` in bedrooms 1–3, dining and living
rooms, plus `climate.den_radiator_1_thermostat` and `climate.den_radiator_2_thermostat` (paired 2026-10-18, named "Den - Radiator 1/2", in the Games
Room area; wired into `Backend/App` as the `den` zone). Battery powered, 94–95%
(the den ones 100%, new). Expose `hvac_action`, `child_lock`, `open_window`,
`local_temperature_offset` and `external_temperature_sensor_value`. **Nothing in this repo
writes the external-temperature registers**, so a TRV's own reading is independent of the
room thermometer — bedroom 1 read 17.8 °C at the room sensor and 16.4 °C at the TRV
simultaneously on 2026-10-17. Schedules and the UI use the room sensor; boiler verification
uses the TRV.

**Den radiator 2's own sensor tracks the boiler even with its valve shut** (read from the recorder, 2026-10-20/21).
With `hvac_action` idle and its setpoint at 17 °C it climbed from about 22 to 27 °C over two hours after the boiler came
on at 14:41 BST on the 20th, held at 27.2–27.7 °C all night while the boiler ran, and began falling (about 0.5 °C every
7–10 minutes) at 05:29 on the 21st, minutes after the owner switched the boiler off by hand. Either the valve passes
water when shut or the sensor sits by the flow pipe. That makes it the clearest single sign of whether the boiler is
running: a plateau in the high 20s means on, a steady fall means off. The other TRVs only show the boiler while their
valve is open. **It is the valve, not the sensor's position** (owner, 2026-10-23): the radiator itself was hot with its
valve shut (setpoint 17 °C, `idle` since 09:35) while radiator 1, also shut, was cold. Same in the recorder that
morning: radiator 2 climbed 22.1 → 25.6 °C while idle as the boiler ran 08:34–09:10, while radiator 1 only fell. Not
known whether the TRV's pin does not close the valve fully or the valve body leaks. Both den TRVs read
`valve_closing_degree` 100 and `valve_opening_degree` 100 (Sonoff cluster 0xFC11, read over ZHA's websocket on
2026-10-23; the HA entities are disabled), so it is not that setting. Their calibration readings differ: radiator 1
closing/opening limit voltage 2584/2195, radiator 2 2394/2512 (meaning not established). The owner suspects a bad
travel calibration. Pressing the button 3 times on a fitted, working TRV did **not** re-run it (owner, 2026-10-23).
Sonoff's TRVZB help page (help.sonoff.tech/docs/trvzb, read 2026-10-23) has the valve learnt only after power-on:
batteries out and back in, wait for the icon to stop flashing, fit it to the valve, short-press the middle button,
"Ad" flashes for about 5 s, then it shows the temperature. Do not hold the button while putting the batteries in
(factory reset, "FA", unpairs it). Its errors F2/F3 mean the travel came out too wide or too small. **"LC" on the
display is the child lock**, which holding the middle button about 3 s toggles, after which the buttons do nothing;
it went on while the owner was pressing on 2026-10-23 and was turned off from HA (`switch.den_radiator_2_child_lock`).
**Relearnt at about 16:20 BST on 2026-10-23** by that power-on sequence ("Ad" shown); it stayed paired. Its limit
voltages then read closing/opening 2542/2147, the same way round as radiator 1's (2584/2195) instead of reversed.
Whether it now stops the water is to be judged at the next boiler run with its valve shut: its sensor should stay near
the room's temperature rather than climb into the high 20s. **It does not, at least not always** (read from the recorder
and the app's boiler history, 2026-10-25). In the two boiler runs since the relearn with its valve shut throughout:
02:39–03:57 BST on the 24th it stayed at 18.3 °C (setpoint 17, `idle`; Bedroom 3's open radiator rose 5 °C, so the boiler
ran); but 20:26–21:21 BST that evening it climbed 19.9 → 26.5 °C, starting 10 minutes into the run and peaking 2 minutes
after it, while reporting `idle` with its setpoint at 19.5 the whole time, so the shut command had landed. Radiator 1,
also shut and `idle`, did not move, and bathroom humidity was flat, so it was the boiler's heating, not hot water drawn
(gotcha 29). The app's valve-health monitor flagged it ("leaks when shut"). So the relearn did not cure it, and the
reversed limit voltages were a symptom at most. Not established why it held in one run and not the other: in the
leaking run its setpoint was only 0.4 °C below its reading (shut at 16:26 at reading − 5, then the radiator cooled almost
to it), against 1.3 °C in the clean run, but a TRV merely regulating would have closed again once 7 °C above its
setpoint. A sticking valve pin or a worn valve seat is the likely cause, and the next step is physical: take the head
off, check that the pin springs back freely, and feel the radiator during a run with the valve shut.

**A quick check for a badly calibrated TRV** (all seven read 2026-10-23, after radiator 2's relearn): every TRV that
shuts properly has `valve_closing_limit_voltage` well above `valve_opening_limit_voltage` (closing/opening, mV: living
room 2983/1721, bedroom 1 3056/1973, bedroom 2 3117/1816, bedroom 3 2783/2031, dining 2494/1660, den 1 2584/2195,
den 2 2542/2147). Den radiator 2 was the only one the other way round (2394/2512), and the only one whose own sensor
climbed 2 °C or more while its valve was shut in the 10 days of recorder history (four times; the others never). One
case, so a correlation rather than a rule. All seven have both degrees at 100.

**The NetDaemon app now watches for both faults** (deployed 17:50 BST on 2026-10-23, starting with no findings): a valve letting water through
while shut, and one staying cold while open, flagged on the heating page with a "Valve" badge and explained in the
zone's Devices list (CLAUDE.md → Heating, `ValveHealthMonitor`). `tools/ha/trv-shut-leaks.cjs` asks the recorder the
first question directly, for the last 10 days. Battery TRVs answer attribute reads slowly; several timed out at the first try.

**Pairing a new TRVZB** (procedure confirmed by hand on 2026-10-18, two units): the display shows "F5" (it can
look like "FS") until the TRV is on a radiator valve — that only means it is not installed on a valve yet, it
is not a fault. Then: (1) install it on the valve; (2) press the button 3 times to activate it; (3) turn the
dial all the way to "OF"; (4) long-press the button (~3 s) until the Zigbee icon flashes — pairing mode, which
times out after about 3 minutes; (5) have ZHA's join window open at that moment (`zha.permit`, `duration` up to
254 s; its 200 response proves nothing, so watch for the device to appear). "In" on the display is the
installation/adaptation state. Afterwards rename the device and its entities together (device `{Room} -
Radiator`, entities `{room}_radiator_*`), or the entities stay `sonoff_trvzb_*`.
[`tools/ha/pair-zigbee.cjs`](tools/ha/README.md) opens the join window and does the renaming
(`--model TRVZB --name "{Room} - Radiator" --prefix {room}_radiator`); it was first used on the den
thermometer, not yet on a TRV, so dry-run it with `--plan` against an existing radiator first.

**Plug start-up behaviour** (what a Sonoff plug does when power returns after a cut; read from HA on
2026-10-23 with `list-devices.cjs`, changed with `plug-startup.cjs`). **On**: the den sideboard lamp, both motion lights plugs (den and
living room), the living room TV, the washing machine, and `Bedroom3LampPlug` (the Bedroom 3 lamp,
set to On by the owner on 2026-10-23 and read back), and the den TV (set to On by the owner on 2026-11-01 and
read back). Every other S60ZBTPG is **Off**, the heater plugs included.
The two TP-Link plugs (Christmas tree, Lego village) offer no such setting in HA.

**Living room plugs** — three Sonoff S60ZBTPGs. The TV and stick lights plugs are the living room's
**presence sensors** in `Backend/App` (see CLAUDE.md → presence); the motion lights plug is not:

| Device | Switch | Feeds | Presence rule |
|---|---|---|---|
| Living Room - Plug - TV | `switch.living_room_plug_tv_switch` | the living room TV | `sensor.living_room_plug_tv_power` ≥ 30 W for the whole last 5 s (the switch is not read) |
| LivingRoomLightTreePlug (the owner calls them the **stick lights**) | `switch.livingroomlighttreeplug` | the stick lights | switched on |
| Living Room - Plug - Motion lights | `switch.living_room_plug_motion_lights_switch` | the living room's motion-sensing lights (owner, 2026-10-23) | none: not referenced by `Backend/App` |

**The living room motion lights follow the TV** (owner, 2026-10-23), like the den's, through
`automation.living_room_motion_lights_off_when_tv_is_on` (TV plug ≥ 30 W for 5 s → lights plug off) and
`automation.living_room_motion_lights_on_when_tv_is_off` (TV plug under 5 W for 5 s → lights plug on), both from
[tools/ha/automations/](tools/ha/automations/), with the den pair's re-checks on HA start, automation reload and
the lights plug coming back from `unavailable`. The thresholds come from the TV plug's recorder history,
2026-10-19 to 23: 0 W in standby, 34–91 W while on, dips to 21 W of at most 5 s, and never 30 s or more between
5 and 30 W. So unlike the den TV (gotcha 25), one threshold near the bottom would probably have done, and the
two thresholds are a margin. The lights plug starts up **On** (owner; set with `plug-startup.cjs` and read back),
so the lights work after a power cut until the TV is switched on. Created 2026-10-23 23:13 BST, with the TV off and
the lights plug on, which matched. Neither has yet been seen to fire. The plug was paired at 22:48 that evening,
meant for the den's stand-up lamp. It sat unnamed until it was moved here and renamed with `rename-device.cjs`.

A second **"Living Room - Plug - TV"** device (`d1bb2953bd765b18c3d4a12c7dd2653a`) has no entities: a leftover
registry entry, not a plug. The real one is `291798e85dcf946c2040f2708bd16f91`.

The TV plug was the **charging dock** plug under the TV until 2026-10-19, when it was repurposed and renamed
with `tools/ha/rename-device.cjs` (it was "Living room plug - charging dock", entities misspelt
`loving_room_charging_dock_*`). Its "Living room charging dock completion" automation, which sent a
"charging complete" notification to Ste's phone, was deleted the same day. The Octopus cost tracker
"octopus_home_mini" is attached to this device and now costs the TV (gotcha 16). Its start-up behaviour is
**On**. The stick lights plug is not renamed and follows the WiZ lamp via the automations "Living room light
tree on" (lamp power > 1 W, or back from `unavailable`) and "… off" (lamp turned off, `unavailable`, or 23:00) —
hence the lag in gotcha 15.

**Den plugs** — three Sonoff S60ZBTPGs in the **Games Room** area, all paired with
`tools/ha/pair-zigbee.cjs`. The first two (2026-10-19) each joined within 30 s of being plugged in. The
sideboard lamp plug (2026-10-23) did not: its first-power-up pairing had ended before the join window
opened, so it joined only after its button was held until the LED flashed, about a minute later.

| Device | Switch | Feeds |
|---|---|---|
| Den - Plug - TV | `switch.den_plug_tv_switch` | the den TV |
| Den - Plug - Motion lights | `switch.den_plug_motion_lights_switch` | the den's motion-sensitive lights, which have their **own built-in motion sensor** (owner, 2026-10-19). HA cannot see that sensor; it can only cut the lights' power |
| Den - Plug - Sideboard lamp | `switch.den_plug_sideboard_lamp_switch` | the den sideboard lamp (owner, 2026-10-23), a dimmable lamp: **9 W at its highest** setting, and **under 1 W at its lowest**, so that setting reads 0 W (gotcha 28). Both read from the plug itself, 2026-10-23. Not referenced by `Backend/App`. Its power drives the den tall lamp (below) |

Mains powered, with the usual `_power`, `_current`, `_voltage` and `_summation_delivered` sensors.
All three shipped with start-up behaviour **Off**. At the owner's request on 2026-10-23, the **sideboard lamp**
and **motion lights** plugs were set to **On** with `tools/ha/plug-startup.cjs` (both read back as On), so after a
power cut those come back on by themselves. The **TV plug** stayed Off until the owner asked for it to be **On** on
2026-11-01 (set with `plug-startup.cjs` and read back as On), so after a power cut the TV gets power again by
itself. The sideboard plug read off straight after pairing and was switched on at 22:46 BST. Over a
minute later its power still read 0.0 W and its voltage `unknown`, so the readings did not show whether the lamp lit.

The TV plug is also the den's **presence sensor** in `Backend/App`
(`DenTvPlugPower` only — the switch is not read; in use at ≥ 30 W within 5 minutes, see `PresenceService`), so
den schedules can be set for occupied or unoccupied. The motion lights plug is not referenced by
`Backend/App`. ZHA reused the same temporary
entity IDs (`sonoff_s60zbtpg_3`, `_11`) for the second plug once the first had been renamed, so a
default entity ID does not identify a device; the device ID does. It did so again on 2026-10-23: the sideboard
plug and the living room motion lights plug both joined as `switch.sonoff_s60zbtpg_3`.

**The 9 pm desk warning** (`automation.dining_room_desk_night_time_notifies_if_plug_is_on`, created in the HA editor and kept
in [tools/ha/automations/](tools/ha/automations/) since 2026-11-09): at 21:00 each day it notifies the owner's phone
(`notify.mobile_app_sm_a546b`) and speaks on `media_player.dining_room` about each desk plug (dining room desk,
games room desk) that is on and drawing **30 W or less**; a desk drawing more is in use and left out (owner,
2026-11-09), the messages name the desks left on, and nothing is sent when there are none. Before that it fired
whenever either plug was on, and its phone text always said the dining room desk. Only the message wording and the
list were rendered on HA with made-up states; it had not yet run at 21:00 in its new form. There is no morning
version.

**The den multi button** (SNZB-01M, `Den - Multibutton`, paired 2026-11-06) drives automations from
[tools/ha/automations/](tools/ha/automations/), triggered by its `zha_event`s (gotcha 33). **Button 1**
(`automation.den_multibutton_tall_lamp`): single click switches `light.den_tall_lamp` off if it is on, and on in the default white (2700 K at 75 %) if it is not, since a plain toggle (the first version) brought it back in whatever colour it was last left in, seen 2026-11-06 17:19 when it came back blue after the colour cycle; double click steps its
brightness 25, 50, 75, 100 % and back to 25; triple click steps its colour through warm white (2700 K), then hues 0, 30,
60, 120, 180, 240 and 285 at full saturation, and back to warm white. On an off lamp the double and triple clicks turn it
on at the first step. HA has no "cycle", so the next step is worked out from the lamp's current brightness or nearest
hue; the templates were rendered on HA with made-up lamp states for every branch (2026-11-06), but the real bulb's
reported hue after a colour is set was not yet seen. **Button 2** (`automation.den_multibutton_restart_sideboard_lamp`):
single click switches the sideboard plug off, waits 5 s and switches it on. Because the tall lamp follows the sideboard
lamp's power (below), the tall lamp goes off with it. It used to come back on: the plug reported 5 W the instant it
was switched on (seen 14:18:01 UTC on 2026-11-06, with the next reading, 0 W, 41 s later), although the owner says the
sideboard lamp comes back **off** after a power cut, so `den_tall_lamp_on_with_sideboard_lamp` now ignores a power rise
within 10 s of the plug being switched on (changed 2026-11-06; the condition was rendered on HA with made-up values,
not yet seen on the real plug). Whether that 5 W was a start-up spike or a stale value is not known. The same
class of click on the C# side is `SonoffMultiButton` (double, triple, hold; one instance per button), not yet used.
**Button 3** (`automation.den_multibutton_christmas_tree`, owner, 2026-11-28): single click toggles `switch.christmas_tree`.
**The Christmas tree is independent of the dining bookshelf and the Lego village since 2026-12-14** (owner): the NetDaemon
app no longer keeps them in step with it, and its late-night check never switches the tree. The app switches the tree only
from its own SNZB-01P Christmas button (single press toggles the plug; double and long presses do nothing, `DiningRoomLight.cs`).
Button 4 is unused.
**The Christmas tree is in the den for Christmas 2026** (owner, 2026-11-28), next to the tall lamp. Its plug (TP-Link HS100)
was moved to HA's Games Room area (the den) that day, and the 3D view's `DEVICE_SPOTS` puts it in the den too (the old
living room spot is in a comment there). Move both back if it returns to the living room. The SNZB-01P button is still
named "Living Room - Christmas Tree - Button".
**It goes off with the tall lamp** (`automation.christmas_tree_off_with_den_tall_lamp`, owner, 2026-11-28): when
`light.den_tall_lamp` goes from on to off, `switch.christmas_tree` is switched off. (Until 2026-12-14 the app also took the
bookshelf and Lego village off with it; it no longer does.) Only on to off counts, not the lamp going unavailable. The tall lamp also goes off with the
sideboard lamp and on a button 2 restart, so those switch the tree off too. Nothing turns the tree on with the lamp.
**The tall lamp comes on white whatever its last colour** (owner, 2026-11-06,
`automation.den_tall_lamp_default_white_on_power_on`): whenever `light.den_tall_lamp` goes from off or unavailable to on,
by any route, it is set to 2700 K at 75 %. It is skipped while the colour cycle runs and when the lamp already is that
white. The bulb first comes on in its old colour, so a brief flash of it is expected, and a Wi-Fi drop and return
resets a colour chosen meanwhile. Because of it, double and triple clicks on an off lamp only switch it on in white.
The conditions were rendered on HA with made-up values; the automation had not yet been seen firing. Before it, a
plain toggle brought the lamp back blue after the colour cycle (seen 17:19 UTC the same day).

**Long press on button 1** (written 2026-11-06, `automation.den_multibutton_tall_lamp_long_press` and its runner
`automation.den_multibutton_tall_lamp_colour_cycle`): the first starts a slow colour cycle of the tall lamp, every hue
at full saturation, 3° every half second (one lap a minute), from its current hue; the second long press stops it and
sets 2700 K at 75 % (the owner's default white; nothing recorded one before). It also stops on any other click of button
1, when the lamp is switched off or goes unavailable (a power cut), or when its reported hue is more than 25° from the
one sent (a change from the WiZ app); a brightness change alone does not stop it. **After 3 hours it ends by itself**
(owner, 2026-11-06, to bound the recorder rows) and, if the lamp is still on, sets the default white 2700 K at 75 %,
unlike the other endings, which leave the lamp as it is; only the templates were checked on HA (2 h 59 min no, 3 h 1 min
yes), not a real 3-hour run. The WiZ integration has no
transition support (`supported_features` 4, effects only), so each step is its own command and the lamp's state is
written every half second while it runs, about 7,200 recorder rows an hour. The two automations tell "running" from the
runner's `current` attribute, with no helper, and the runner has no condition on its trigger because in `restart` mode a
trigger whose condition fails would not cancel the run. The templates were rendered on HA with made-up values; the
cycle itself had not yet been run on the real bulb. Buttons 3 and 4, and double, triple and long on button 2, have nothing assigned.

**The den tall lamp follows the sideboard lamp** (owner, 2026-10-23), through two HA automations created from
[tools/ha/automations/](tools/ha/automations/): `automation.den_tall_lamp_on_with_sideboard_lamp` turns
`light.den_tall_lamp` on when the sideboard plug's power goes from under 1 W to 1 W or more, and
`automation.den_tall_lamp_off_with_sideboard_lamp` turns it off when the power drops from 1 W or more to 0 W. The owner
asked for "on at the lamp's lowest setting", which the plug cannot see (gotcha 28), and chose 1 W / 0 W knowing that.
So at the lowest setting the tall lamp is not switched on, and dimming the sideboard lamp to its lowest turns the tall
lamp off. Unlike the motion-lights pair, these fire only on a change between two real readings, with no re-check on
HA start or reload, so the tall lamp can still be switched on its own without being forced back. Created 2026-10-23
21:55 BST (read back as matching the repo files). **Seen working** the same evening: from 22:55 to 23:01 BST the
tall lamp went off and on four times each, every change attributed to these automations by `who-changed.cjs`.
At the time the sideboard lamp read 4 W. The den's two WiZ bulbs (tall lamp, games room desk lamp) each have a
`sensor.*_power` that reads `unknown` even while they are on, so they report no power. The den motion lights plug
read 0 W for three days, either the lights idling under 1 W (gotcha 28) or never lighting.
**Checked 2026-11-23 after two reports from the owner** (the tall lamp did not come on with the sideboard lamp "a
couple of days ago", and did not go off with it on the evening of the 22nd): over the 10 days of recorder history
(13–23 November) the plug reported 21 rises from 0 W and 22 falls to 0 W, and the tall lamp followed every one, by
the recorder, the logbook's causes and the automation traces (no step errors). The WiZ core log has no error for the
tall lamp's bulb (`1812E0`, 192.168.1.223) since 31 October, and the bulb's own `getPilot` answer agreed with HA. The
only two rises not followed were the tall lamp already on and then switched off by a single click of the multi
button's button 1, 1 s and 9 s after the sideboard lamp came on (22:06:23 UTC on the 20th, 17:41:11 UTC on the
22nd). The likely cause of both reports is unconfirmed: the sideboard lamp at its lowest setting reads 0 W, so
switching it on or off there leaves no trace and moves nothing (gotcha 28). Waiting on the owner for the setting used.

**The motion lights follow the TV**, through two HA automations (not `Backend/App`), created
2026-10-19 from [tools/ha/automations/](tools/ha/automations/):

- `automation.den_motion_lights_off_when_tv_is_on`: TV plug power **≥ 30 W for 5 s** → lights plug off.
- `automation.den_motion_lights_on_when_tv_is_off`: TV plug power **under 30 W for more than 5 s** →
  lights plug on. An `unavailable` power reading counts as neither.

The 30 W triggers fire on a *crossing*, not a level, so on their own they would leave the lights in
the wrong state after anything that skips a crossing (a power cut, after which the lights plug starts up On
since 2026-10-23 and the TV plug On since 2026-11-01; or an HA restart mid-change). So both automations also **re-check on HA start, on automation reload, and
when the lights plug comes back from `unavailable`**, and both carry a condition repeating their
threshold, so whichever trigger fires they act only if the TV's power is really on that side of 30 W.

Observed 2026-10-19, read from automation traces:

- The ≥ 30 W path works on the real TV: the TV plug was switched on at 07:37:27 UTC, the power read
  35 W two seconds later, and the off automation ran at 07:37:34.
- The reload re-check works: the on automation ran on `automation_reloaded` and stopped at its
  condition, because the TV was at 45 W.
- A `switch.turn_off` to the lights plug once failed with **"Failed to send request: device did not
  respond"** while both plugs showed `available` and good LQI moments later. HA automations do not
  retry, so a single lost Zigbee command leaves the lights in the wrong state until the next trigger.
- **The TV drew a steady 35–45 W for about two minutes after its plug came on, then dropped to
  4 W** (07:37:29–07:39:38 UTC, then 4 W from 07:39:41). The owner was surprised by the 40 W, so
  it was probably the TV powering up after its plug was switched on rather than being watched; that
  is unconfirmed. The 4 W it settled at is presumably standby, comfortably under 30 W.
- The < 30 W path works on the real TV: the on automation ran at 07:39:46, 5 s after the drop, and
  the lights plug turned on. So the full off → on cycle has been seen working.
- Consequence: **switching the TV plug on by itself cuts the motion lights' power for about two
  minutes**, since that start-up draw crosses 30 W.

**Heater plugs** — `switch.{room}_plug_heater_switch` in bedroom 1, dining room, games room
and kitchen. **Mains powered**, each with `_power`, `_current`, `_voltage` and
`_summation_delivered` sensors. The power sensors are not yet bound in `NamedEntities.cs`
despite being useful for detecting electric-heat contribution. The kitchen one is
deliberately unplugged, so its `unavailable` is expected, not a fault.

**Upstairs bathroom towel rail** — a heated towel rail on the boiler's circuit with **no valve and no switch**
(told to us by the owner, 2026-10-20): it is hot whenever the boiler runs and cannot be turned on or off on its own,
and there is nothing for it in Home Assistant. Its only reading is the room thermometer
(`sensor.bathroom_temperature`, an SNZB-02P). Since 2026-10-20 the app treats it as a radiator that is always open
(`TowelRail` in `Backend/App/Services/Climate`), so the bathroom can be scheduled and boosted and calls for the
boiler like a valve room. The flip side: it is also hot whenever the boiler runs for any other room.

**Octopus electricity — no import tariff is visible to anything (open fault, found and
investigated 2026-10-17).** `device-settings → battery.electricityRateSensorId` points at
`sensor.octopus_energy_electricity_24j0494691_1591015382045_current_rate`, which no longer
exists. Established from the entity/device registries over the WebSocket API, the system log,
and recorder history:

- **The import meter is absent from HA entirely**, not merely unavailable. The device
  registry lists "Electricity Meter Export" and "Gas Meter" but no import meter, and the
  entity registry has no `octopus_energy` entries for MPAN `1591015382045`. The one stray
  entity (`..._current_accumulative_consumption_cost`) belongs to HA's *Energy dashboard*
  (`platform=energy`, a `grid_cost` helper), not the integration.
- **The import data stopped updating on 9 Oct 2026.** Export and gas rate events tick every
  15 minutes (96/day) right through to now; the import ones stop after 9 Oct. The rate sat
  frozen at 0.03327 for 8 days, the standing charge went `unknown` at 23:00:01 UTC on 9 Oct
  (**00:00 BST on 10 Oct**, which looks like an agreement boundary), and at 06:10 on 17 Oct
  everything went `unavailable`, then the entities were removed at 14:15:45.
- **The installed integration can no longer read the account.** It is v17.1.1 (v19.2.1
  exists) and `custom_components.octopus_energy.api_client` logs HTTP 400 from Octopus's
  GraphQL API on every refresh: `Cannot query field 'octoHeatPumpControllerEuids' on type
  'Query'`, plus `savingSessions` and `greenerNightsForecast`. Octopus has changed its schema
  under it. At 14:15 it started "using cached account information", and the cache has no
  active import agreement.
- Separately, the 06:10 restart failed integration setup with a DNS error reaching
  `api.octopus.energy` (`DNS server returned general failure`). That explains the 8-hour gap
  in export/gas data but is not why the import meter is gone.

**Root cause (read from the integration's cached account, HA diagnostics, 2026-10-17):**
the import meter's agreement was `E-1R-INTELLI-FIX-12M-25-08-29-F` (Intelligent Octopus Go,
12-month fixed), valid **until 2026-10-09T23:00:00Z — midnight BST on 10 Oct**, exactly where
the rate froze and the standing charge went `unknown`. The cache holds no later agreement,
because the integration could not refresh the account (the GraphQL 400 above). So: the fixed
term ended, Octopus will have started a new agreement, and v17.1.1 never learned of it.
Read this yourself with
`GET /api/diagnostics/config_entry/<octopus account entry id>` → `data.account` — it shows
agreements and tariff codes without needing the Octopus token, and `data.using_cached_account_data`
says whether it is stale.

**Fix applied 2026-10-17:** the integration was updated v17.1.1 → **v19.2.1** by calling
`update.install` on `update.octopus_energy_update` (HACS), read back to confirm. **Takes effect
only after a Home Assistant restart.** v18/v19 remove the target-rate sensors, the saving-
session and free-electricity binary sensors and the greener-nights sensors; nothing in this
repo or in the 16 UI-defined automations/scripts/scenes uses them. Requires HA ≥ 2025.11.0
(this instance: 2026.2.2).

**Restarted and verified 2026-10-17.** HA came back in 77 s and the import meter returned with
its full entity set, live: `current_rate` 0.356164 (35.6p peak), `next_rate` 0.076 (7.6p off-peak),
standing charge 0.607. The account refresh now succeeds and shows the new agreement
**`E-1R-IOG-SMB-FIX-12M-26-10-01-F`** (valid 2026-10-09 → 2027-10-09; the account had also moved
from `INTELLI-FIX` to `IOG-SMB-FIX-12M-25-08-29` on 2026-08-26). The entity ID is **unchanged**
(`..._1591015382045_current_rate`), so `battery.electricityRateSensorId` needed no repointing.

**REST pricing now prices the four-rate tariffs; HA is the safety net (code written 2026-10-17, not
yet deployed, unverified against the live account — see below).** `OctopusReader` used to call only the
public `…/products/{product}/electricity-tariffs/{tariff}/standard-unit-rates/` endpoint, which returns
**18 rates for the old `INTELLI-FIX` tariff but 0 for both `IOG-SMB-FIX` tariffs** (and the new product
publishes no tariffs in the public product listing at all). An empty result used to fall through to a
default `EnergyRate` of 0, which is why `battery-pricing` stores `importPrice` 0 for 17–19 Oct and why
`BatteryControlService` had no usable import rates.

**What supplies what, import.** In order, per call:

1. **`OctopusReader` → `standard-unit-rates`.** Unchanged; still the whole story for INTELLI-FIX and any
   ordinary tariff (the time-bounded records are passed through as-is).
2. **`OctopusReader` → `day-unit-rates` + `night-unit-rates`, when (1) is empty or errors.** The
   open-ended day and night records are synthesised into time-bounded ones over the cache window
   (`FourRateTariff.Synthesise`), with the night rate applied **23:30–05:30 local time**, evaluated in
   `TimeZoneInfo.Local` so it follows BST/GMT (the 24/25 Oct night is seven hours long, 22:30Z–05:30Z).
   The window is the single constant `FourRateTariff.NightWindowStart/End`, taken from the product
   description — the API does not state it, so if Octopus changes the product this is where to look.
   Records also split wherever the day or night rate itself changes. **Import only**: export passes
   `allowFourRate: false` and is exactly as before. Tests: `FourRateTariffTests`, built from hand-written
   JSON modelled on the real responses (the real account cannot be queried locally — placeholders in
   `appsettings.json`). It has not been run against the live account; the first deployed refresh should
   show the `Refreshed rates: N import …` log line with a non-zero count and the stored pricing leaving 0.
3. **`HomeAssistantImportRates`, when REST (1)+(2) return nothing.** See next paragraph.

**Why REST stays ahead of HA now that it works (decided 2026-10-17; the order was not changed).**
REST's day/night rates are dispatch-blind; HA's events may reflect dispatches, so HA looks like the better
source. It isn't the one to prefer, because dispatches reach battery control through a different path:
`BatteryControlService.ReactToRateChangeAsync` fires on every change of the HA import-rate sensor
(`OnCurrentRatePerKwhChanged`), overlays the live sensor price on the cached rates until the next
published boundary (aligned with a REST boundary, e.g. the 23:30 switch) or, for an unaligned change such
as a dispatch, for 60 minutes, and re-applies it across rate refreshes. That is the same mechanism
that handled dispatches on INTELLI-FIX, whose REST rates were equally dispatch-blind, so this is no
regression. What it does **not** give is *forward* visibility: a planned dispatch is unknown until the
sensor flips, and a dispatch longer than 60 minutes reverts to the REST rate until the sensor next
changes. HA's events are not a clear fix (integration bugs #1884, #1892, #1898, #1901 on IOG dispatch
sensors). If that gap matters, merge HA's cheap slots into REST's in `FallbackElectricityRatesReader`
rather than swapping the order. (This also means the override depends on the sensor being healthy —
it is, since the 2026-10-17 restart.)

What supplies import rates when REST has nothing: `IElectricityRatesReader` is registered as
`FallbackElectricityRatesReader`, which asks `OctopusReader` first and, **only for import and only
when REST returns nothing**, reads `HomeAssistantImportRates` — the integration's
`event.octopus_energy_electricity_<serial>_<mpan>_{previous,current,next}_day_rates` entities
(import meter found by entity-ID pattern; the `_export_` ones are excluded). Each event's `rates`
attribute is a list of `{start, end, value_inc_vat, is_capped}` — read from the live
`current_day_rates` event 2026-10-17: 48 half-hourly slots per event, ISO timestamps with a `+01:00`
offset, `value_inc_vat` in **GBP/kWh** (0.076 / 0.356164), so the app multiplies by 100 to get
p/kWh. The events carry no ex-VAT figure; `RateExcVat` is derived as inc ÷ 1.05 (nothing reads it).
Coverage is yesterday–tomorrow only. Export is untouched (still REST, 12p via `OUTGOING-VAR-24-10-26`).
If REST *and* HA both come back empty the reader logs one warning ("No electricity import rates
available …") and re-arms it once rates return, instead of silently pricing at 0. That warning is the
signal that the integration is down or renamed its events. Tests: `ImportRatesFallbackTests`.

**Deployed 2026-10-17 (Functions `2026.10.17.20.24-338b011`, app `20261017192754`).** Verified from
production afterwards: `battery-pricing` for today shows 7.6p / 35.6164p slots (00:00, 05:30, 23:30) instead of
0, and the first daily battery snapshot arrived (21 devices, the dead fingerbot unavailable rather than 0%).
**Observed, then self-corrected:** at 20:34 BST tomorrow and the day after were each a single flat
35.6164p slot rather than three. By 05:07 the next morning both had their three slots (a watcher polling only
while the dev PC was awake saw it flat at 20:43 and fixed at 05:07, so the exact correcting push is not known). The reader and slot builder are proven correct for all three days
(`EachOfTodayTomorrowAndTheDayAfter_GetsTheCheapNightSlots`, `FourRateMultiDayTests`). The likely writer is
`ElectricityRatePushService.HandleRateChangeAsync` (the live-sensor override), which rewrites a whole future
day as one point at the sensor's rate when it thinks an override runs past midnight; it fires at app start,
before REST has loaded. That is a hypothesis: if the hourly push has not corrected it, look there. Battery
*planning* is unaffected either way, since `BatteryControlService` reads rates from the reader, not from the
stored pricing.

**Why REST returned zero (researched 2026-10-17, all verified against Octopus's public API; since
addressed by `FourRateTariff` above).** The
new Intelligent Octopus Go products (`IOG-SMB-*`) are **four-rate EV tariffs**: in the product record
the tariffs sit under `four_rate_ev_electricity_tariffs`, not `single_register_electricity_tariffs`,
and the `standard-unit-rates` link is dropped. The rates are published instead as **single open-ended
records** from `day-unit-rates/` (35.6164p), `night-unit-rates/` (7.6p) and `standing-charges/`
(60.7016p), plus EV-device peak/off-peak variants (same values), all identical to what the HA sensors
show. The old `INTELLI-FIX` tariff encoded the cheap window by *slicing* `standard-unit-rates` into
time-bounded records (22:30Z–04:30Z, i.e. 23:30–05:30 BST), which is all `OctopusReader` knows how to read.
**The API does not say when the night rate applies** — only the product description ("23:30 - 05:30
every night") does — so any REST implementation has to hard-code the window; the HA integration does
the same. Smart-charge dispatch windows are not in the REST data at all.
Corroborated by the integration's own tracker: issue #1708 ("Intelligent Octopus Go new 6-hour cap tariff
structure is not handled, causing rates to stop updating"), fixed in integration v18.3.3 (EV-device rates
deferred). Open integration bugs on IOG off-peak/dispatch sensors as of this date, worth reading before
trusting them for dispatch-aware decisions: #1884, #1892, #1898, #1901.
Both the 26 Aug–9 Oct product (`IOG-SMB-FIX-12M-25-08-29`: 25.1214p / 3.327p from 5 Jul) and the current
one are four-rate, so the app's REST path has been blind to the *account's* real product since 26 Aug;
it kept looking right through 9 Oct only because the older `INTELLI-FIX` product happens to publish
identical numbers. The step from 26.37747/3.49335 to 25.1214/3.327 is in INTELLI-FIX's own published
history (both pairs appear in its records), not a VAT artefact.

**The committed `Backend/App/appsettings.json` holds 8-character placeholders for the Octopus
`AccountId` and `Token`** — the real ones live with the deployed app on the HA host, which is
not reachable from the dev machine. So `OctopusReader` cannot be exercised locally: a 404 from
`/v1/accounts/<placeholder>/` is expected and means nothing.

**The battery logic reads this in two places, so it is not just a dashboard problem.**
`BatteryControlService` plans from the REST `OctopusReader` (account REST endpoint, not
GraphQL) *and* uses the HA sensor as a live override (`ReactToRateChangeAsync`) to catch
smart-charge windows. (When this was written the sensor half was dead, so the override never fired;
it has been live since the 2026-10-17 restart.) The stored
pricing suggests the REST half is also returning nothing for import: `battery-pricing` holds
one flat slot per day, `importPrice` 3.327 for 10–16 Oct, then **0 for 17, 18 and 19 Oct**,
and 18/19 are future days that could only have come from the REST reader. 3.327 is the
frozen sensor value, not a real rate; the genuine peak rate was 25.1214p.

(An earlier note here guessed the stored rates went VAT-exclusive on 1 Oct. That was wrong: Octopus's
REST `value_inc_vat` for the old tariff is exactly 25.1214 / 3.327, so those were inc-VAT; the 5% step
is simply two different tariffs.)

**SolaX inverter: X1-IES-8.0kW, Gen5, firmware "DSP 6 ARM 14.6"** (serial in HA's device registry, left out of this public repo; read from HA's device
registry, 2026-11-27). HA reaches it through `solax_modbus` (wills106, HACS; 2026.01.2 installed, 2026.11.04 available
that day) over **Modbus TCP to `192.168.1.194:502`**, polled every 15 s. The router lists that address as a Wi-Fi
"espressif" device (MAC `D0:CF:13:48:DA:C4`), so it is the SolaX Wi-Fi dongle itself, not a separate RS485 adapter.
The dongle also carries the inverter's SolaXCloud link, so **one dongle serves both HA and the cloud**. Its model and
serial (which Axle needs to start SS, SN, SM, XW or XS) are not visible from HA; they are on the dongle's label and in
the SolaXCloud app. On 2026-11-27 the SolaXCloud app told the owner the inverter needs a firmware upgrade before it can
join Axle's VPP. SolaX's remote upgrade guide (V1.1, June 2026) says only installer or agent accounts can run upgrades.
An end user must ask their installer, or ask SolaX to do it remotely. That needs the device online in SolaXCloud, and
may need the "SolaX Cloud Remote Upgrade Declaration", requested from info@solaxpower.com. A USB upgrade with files
from SolaX support is the other route. Upgrades restart the inverter, and SolaX's UK export-limiting article lists
export settings to re-check after a firmware update. See [AXLE-VPP-RESEARCH.md](AXLE-VPP-RESEARCH.md).

**What the battery and panels can do** (read from the recorder and the stored energy history, 2026-12-01; the battery
code's constants are set from these):
- **Export limit:** `number.solax_inverter_export_control_user_limit` is 3680 W (but accepts at most 2500: gotcha 63). It binds: in 14 days of November, grid
  export never went above about 3.7 kW, even with the battery discharging at 8.4 kW (the car took the rest).
- **Self-use floor:** `number.solax_inverter_selfuse_discharge_min_soc` is **15%** since 16:06 GMT on 2026-12-04 (set by the owner's request through `number.set_value`, read back as `15.0` within 3 s; it was 20% from 2026-11-10), to match the Auto zones' Never below. The battery is 20.4 kWh (device settings). Before that change: Read again, read-only, on 2026-12-04 with the other minimums: `feedin_discharge_min_soc` 10%, `backup_discharge_min_soc` 30%, `selfuse_nightcharge_upper_soc` 30%; the self-use one's `last_updated` is still 2026-11-10. **The app never reads or writes any of them.** The Auto plan's soft target (CLAUDE.md "The target is soft") plans dips below 20% down to Never below (15%), which can only happen if the inverter lets the battery through its own 20%, as gotcha 42 shows it did on 2026-12-02 (down to 10%, though the register read 20); if the owner lowers it deliberately, do not set it under Never below.
- **Battery health** (2026-12-02): four SolaX TP-HS50E modules, 20.4 kWh nominal, about 19.69 usable (the owner's figures; the
  warranty is 70 % after 63.6 MWh or 10 years, rated 6,000 cycles). The Functions app's stored `batteryKwh` is **0 for every hour before
  2026-02-28** (stored as 24 zero hours a day back to December 2025) although the state of charge swung 20 to 100 % daily from at
  least 2026-02-14: the battery energy sensor was not being recorded, so the battery is older than the figures. The inverter's
  lifetime counters and state of health are disabled in HA (gotcha 43); the battery's percentage is not linear in energy,
  differently on charge and discharge (gotcha 44). First measured (278 days from 2026-02-28): round trip 91.7 % at the battery,
  240 full cycles, and a stable capacity estimate with no trend. Everything is in the battery page's "Battery health" section and CLAUDE.md → Battery health.
- **Panels in summer:** up to 6.4 kWh of solar in an hour (21 June 2026), so on sunny days export sat pinned at 3.7 kW
  from 06:00 to 19:00 and the battery took the rest. Daily solar averaged 43 kWh in July and 7 kWh in November.
  The array's size and orientation are not recorded anywhere.
- **House use:** without the car, about 12.5 kWh a day (Mar–Nov 2026); the car's sessions add ~39 kWh each.

**Car charging: Octopus plans a fixed amount, not "to the target"** (read from the recorder, 2026-11-24, after
the owner reported the car "did not charge to 100%" overnight on Sunday 22 Nov). The Hypervolt Home 3 Pro is
in activation mode `Octopus`, so Octopus Intelligent decides when it charges. It does this by switching
`select.hypervolt_charge_mode` between `Boost` and `Super Eco` at each slot's start and end; the device reports
these changes itself, and nothing in `Backend/App` commands the charger (`HypervoltPro3` only reads its
current). The Octopus device is `…_000000068fe8` (`…_00000005f18d` is a dead duplicate, `unavailable`). Its
`intelligent_charge_target` reads **70%** and its target time **05:30**; the `last_changed` of 12 Nov is only
the reload after the 10 Nov outage (gotcha 3), and the Octopus app is where these are set. The
`intelligent_dispatching` sensor's attributes hold the plan (`planned_dispatches`, `completed_dispatches`,
each with `charge_in_kwh`). Read them with `significant_changes_only=0` and attributes included.
**On 15 Nov, 22 Nov and 23 Nov the first plan after plug-in totalled the same 39.33 kWh**, whatever the car's
level. Octopus cannot see that level: the provider is `HYPERVOLT`, `vehicle_battery_size_in_kwh` is null and
`intelligent_state_of_charge` is unknown. The MG SAIC integration, which would show it, has been
`unavailable` since 10 Nov.
**The charger can lose its cloud link and keep charging** (2026-12-06, gotcha 62): from 13:13 to 16:57 every Hypervolt entity sat at its
last value with the integration `loaded`, and the car drew 6.6 kW until 16:00 on its own schedule. `sensor.hypervolt_grid_power`,
`house_power`, `ct_power` and `ev_power` (with the current) change every few seconds while it is online and are what the app
uses to tell it has gone quiet; the plug, mode and switch entities do not.
On 22 Nov Octopus re-planned through the night but kept that total. The charger delivered 38.7 kWh: 19:00–00:00
GMT at 6.3 kW, then 04:30–05:30, easing to a steady 5.85 kW in the last half hour. It stopped at 05:30:04 with
the car still drawing 5.85 kW, so the car was not full. **The plan ran out, not the car.** How full the car ends
up depends on how empty it was.
The tariff's 6-hour cap (`intelligent_charge_cap_hours`) is not a hard stop: on 15–16 Nov it reached 13.
On 23 Nov the car was plugged in 15:27–19:02 GMT and drew nothing: the charger reported it unplugged at 19:02
(no context, so the device itself), and Octopus dropped the plan at 19:14. The charger's CT current of 28–31 A
overnight was the home battery charging (12.5 kWh by 05:30), not the car.

**Buttons** — four Sonoff/eWeLink buttons bound by IEEE address, not entity ID (gotcha 12):
living room Christmas tree (named for the living room; the tree is in the den for Christmas 2026), dining room desk,
dining room bookshelf, games room desk.
Driven through `zha_event` with `toggle` / `on` / `off` commands mapped to single, double
and long press.

**Bathroom** — `sensor.bathroom_temperature` and `sensor.bathroom_humidity`. An eWeLink
**SNZB-02P**, the only room thermometer that is *not* an SNZB-02D, so its battery and
tooling are unrecorded — don't assume CR2450. The device's other entities still carry a
stale `bedroom_3_temperature_and_humidity_*` prefix from a rename (gotcha 10). There is
**no TRV in the bathroom**, so it cannot act as a witness for boiler verification. Its
humidity sensor is the obvious shower detector if confounder filtering is ever implemented.

**Bedroom 1 clock — retired, not broken.** A Tuya "Temperature and Humidity Sensor with
Clock Function" is still physically in bedroom 1, but **is no longer used as a
thermometer**. Both its entities, `sensor.clock_temperature_and_humidity_temperature` and
`_humidity`, read `unavailable` and that is the **expected state — do not investigate it
as a fault**. It is not bound in `NamedEntities.cs` and nothing reads it. It is the **bedroom clock** (owner,
2026-11-12), and the Tuya integration behind it (account `rcsa04@gmail.com`, no Tuya/Smart Life app on the owner's phone) had
been in `setup_error` ("Authentication failed. Please re-authenticate") with a repair notice open since 2026-08-28. Re-authenticating
needs the Tuya user code and a QR scan from that app, so on 2026-11-12 the config entry was **disabled, not deleted**
(`config_entries/disable`, read back as `not_loaded` / `disabled_by: user`; the repair notice went with it). To bring the clock
back, re-enable the entry in Settings → Devices & services → Tuya and re-authenticate.

Two traps here. Its friendly name is also **"Bedroom 1"**, so it collides with the real
sensor in any list sorted by name — the one the app actually reads is
`sensor.bedroom_1_climate_temperature` (SNZB-02D). And its `last_reported` shows this
morning's HA restart rather than a genuine report, which is gotcha 3 in miniature: a
recent timestamp on an `unavailable` entity means nothing.

**Robot vacuum: Dreame X50 Ultra Complete.** Owned (owner, 2026-10-19); until that day nothing in HA
knew about it. HA has no core Dreame integration; the community HACS one,
[Tasshack/dreame-vacuum](https://github.com/Tasshack/dreame-vacuum), lists the X50 Ultra Complete as
supported (`dreame.vacuum.r2532*` and `r2538*`, per its supported-devices page). **v2.0.2 was
installed through HACS on 2026-10-19** (`hacs.cjs`, then `restart-core.cjs`; HA 2026.2.2), domain
`dreame_vacuum`. Its config flow first asks for the account type (`dreame`, `mi`, `mova`, `trouver`,
`local`); the owner logs in themselves.
Its per-room entities (cleaning mode, suction, wetness, repeats) need a **cloud** login, not the
local-only mode, and its `vacuum_clean_segment` service ignores the suction and repeats it is given
while the robot's "customized cleaning" is switched on.

## Safety

Reads (`/api/states`, `/api/history/...`, `/api/config/config_entries/entry`) are free —
use them freely.

Writes via `/api/services/...` move real hardware in someone's home. Boiler, heaters and
valves affect comfort, gas use and safety.

- Ask before any write, and state the physical effect first.
- One fingerbot toggle equals **one press of the boiler's physical button**.
- A fingerbot press is not the only thing driving the boiler, and right now it is not
  driving it at all. A physical switch at the boiler chooses between the fingerbot and the
  boiler thermostat (gotcha 13); HA cannot read it, and **as of 2026-10-17 it is set to
  the boiler thermostat, which leaves the boiler's button dead**. (`Backend/App` is now gated on
  the `heating.boilerControlPath` device setting and leaves the boiler alone by default,
  but that gate does not apply to a service call you make by hand.) So a press you make may do
  literally nothing, and heat you observe afterwards is probably not yours. Say that
  rather than reporting a press as "boiler now on".
- Read the state back afterwards and report what actually changed, not what the HTTP
  status implied.
- Never sign out, change credentials, or touch anything the task does not need.
