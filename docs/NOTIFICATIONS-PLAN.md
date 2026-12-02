# Push notifications: the plan

Status: **proposal, for the owner to approve before any more is built.** Written 2026-12-02 on
`claude/push-notifications-23b879`, after merging `origin/main` (`9cc5eb1`).

## Where the work stands

- **Built and tested** (commits `5cb1247`, `d9912ec`): the Functions endpoints (subscribe, per-device choices, test, send, VAPID
  keys from app settings) and the NetDaemon decision code for five types (VPP announced, VPP starting soon, high import cost
  tonight, solar wasted, battery at its floor before the cheap rate). Backend tests pass. Never tried against a real push service.
- **Unfinished** (commit `6c887ff`): the website half (service worker, settings section). Written, never built, never run.
- This plan **adds, drops and merges** notifications relative to that build, and changes a few of its rules. Section
  "What changes in what is built" lists them.

## Summary

Fourteen types in five groups. "Decided in" says which program notices it: the NetDaemon app knows the house's state, but cannot
report its own death, so the offline alert is decided by a timer in the Functions app that runs every 6 hours.

| # | Type | Group | Default | Quiet hours | Decided in |
|---|---|---|---|---|---|
| 1 | VPP event announced | Energy | on | held | NetDaemon |
| 2 | VPP event cancelled | Energy | on | held | NetDaemon |
| 3 | VPP event starting soon | Energy | on | held, dropped if started | NetDaemon |
| 4 | VPP event result | Energy | on | held | NetDaemon |
| 5 | Inverter ignoring the battery's commands | Battery | on | **breaks through** while a charge is wanted | NetDaemon |
| 6 | Battery will run out before the cheap rate | Battery | on | held | NetDaemon |
| 7 | High import cost tonight | Battery | **off** | held | NetDaemon |
| 8 | Solar being wasted today | Battery | **off** | held | NetDaemon |
| 8b | Electricity prices are missing | Battery | on | held, **breaks through** when an import price is at fault | NetDaemon |
| 9 | The house app stopped reporting | System | on | held | **Functions timer** |
| 10 | A thermometer went silent | Heating | on | held | NetDaemon |
| 11 | A radiator valve fault | Heating | on | held | NetDaemon |
| 12 | The boiler relay is unavailable | Heating | on | held | NetDaemon |
| 13 | A device battery is low | Devices | on | held | NetDaemon |

"Held" means: nothing is sent during quiet hours; the same decision is made again each minute, so if it is still true when
quiet hours end it goes out then, and if it has stopped mattering it never does.

**Dropped or merged, and why:**

- *Didn't charge in the cheap window* is merged into **5**. The symptom (the battery was told to charge and its charge did not
  rise) and the cause the app can name (the inverter reverting commands, or reading `Locked`) are one problem, and two alerts
  for one night would be noise. One type, two triggers, one cooldown.
- *Locked inverter* is merged into **5** for the same reason.
- *Update applied* is dropped. The owner starts every update and sees it land; this week alone had many. An update that does
  **not** come back is the useful one, and it is part of **9**.
- *Add-on watchdog off* is dropped as a notification. It changes almost never, and the website already shows it in System
  configuration. If the app dies with the watchdog off, **9** reports that, and says the watchdog is off.
- *A boost about to end* is dropped. Every boost is started by a person, ending is predictable, and a notification per boost
  would double the interruptions of using the feature. Could come back as an opt-in later.

## Who gets them

There are **no accounts or members** in this system. A device is an installed browser with a random id and a label like
"iPhone" (the web app makes the label from the user agent); the house ID is the only credential. So "who" means *which devices
turned the type on*. Each device chooses for itself. The same defaults apply to every device, so the plan is:

- The owner enables every type they want on their own phone.
- Ruth and Ellie get nothing unless they install the web app and press Enable. If they do, the same list is offered to them,
  and the technical types (5, 9–13) are easy to switch off per device.
- No notification is ever sent to a guest (QR-link) device; that page has no notification setting.
- If wanted later, a device could be tied to a person (Ste, Ruth, Ellie, the names the presence phones already use) to give
  different defaults per person. Not proposed now: it needs a "who is this" step on every device.

## How a type is switched on or off, and where quiet hours are

- **Per device, per type.** Settings menu → Notifications has a switch for each type, grouped as in the table, plus a switch
  per group. A choice is saved to the Functions app against that device (`pushsubscriptions`), and the server filters, so a
  device that turned a type off is never sent it, even if the app decides to send.
- **Defaults live in one place.** Each type has a default (on or off, column above). A device that has never chosen gets the
  default. A type added in future arrives with its own default, so nothing new starts buzzing phones that never asked.
- **Quiet hours are per house**, set in the same Notifications section (start, end, on or off; default 23:00 to 07:00,
  crossing midnight is fine) and saved in the house's device settings, because the NetDaemon app has to read them to decide.
  Per-device quiet hours would need the Functions app to hold and apply them; possible, not proposed.
- **House-wide numbers** (the import cost threshold, the low-battery level) sit beside quiet hours.
- **One exception** to quiet hours: type 5 breaks through, only while the battery was told to charge. The cost of 1–2 December
  was a whole night's charge, and an alert at 23:45 can still save it; an alert at 07:00 cannot. Without that exception the
  alert is useless for the case it exists for. This is the owner's call (open decision A).
- **A global cap**: at most 6 notifications an hour, and 2 of the same type an hour. The excess is dropped and logged, not
  queued. A bug that decided "send" every minute would otherwise empty the phone's patience in an evening.

## The notifications

Each entry: purpose; what triggers it and what the app reads; example text; how often at most; default; who; quiet hours.
"Per event" and similar keys are de-duplication keys, remembered across restarts in `notifications-sent.json` and recorded
only after the Functions app accepted the send.

### Energy (Axle VPP)

**1. VPP event announced** (`vppAnnounced`, built)
- *Purpose:* know an Axle grid event is coming, a day ahead, so the battery can be left alone.
- *Trigger:* an event in `VppEventService` that is not cancelled, not opted out, has not started and is more than 30 minutes
  away. Reads `IVppEventSource.EventsBetween` and, for the sentence about charge, the projection.
- *Text:* "VPP event announced. Axle has announced an export event, Thu 3 Dec 17:00 to 18:00 (1 hour). The battery is predicted
  to be at 63% when it starts."
- *At most:* once per event start time. If Axle moves it, that is a new event and one new alert.
- *Default:* on. *Who:* every device that has it on. *Quiet hours:* held.
- Note: Axle's API shows only the next event, so the app learns of the *second* of two events only once the first is over.

**2. VPP event cancelled** (`vppCancelled`, new)
- *Purpose:* an announced event is withdrawn, so the earlier alert is not left standing as true.
- *Trigger:* an event we already sent an announcement for becomes `cancelled` in `VppEventService.ApplyPoll`, before it starts
  (the app marks it when Axle stops showing it). Reads the stored events.
- *Text:* "VPP event cancelled. The Axle event on Thu 3 Dec 17:00 to 18:00 is no longer announced. The battery is back on its
  normal rules."
- *At most:* once per event. If it reappears and is withdrawn again: no second alert. Never sent for an event we never announced.
- *Default:* on. *Who:* as 1. *Quiet hours:* held, dropped once the event's start has passed.

**3. VPP event starting soon** (`vppStartingSoon`, built)
- *Purpose:* the last chance to see the battery is where it should be.
- *Trigger:* an event, not opted out, starting within 30 minutes. Reads the events and the projection's predicted charge at the
  start. Does not also send type 1 for an event first seen inside that window.
- *Text:* "VPP event starting soon. The export event starts at 17:00 (in 20 min) and runs until 18:00. The battery is predicted
  to be at 63% when it starts."
- *At most:* once per event start. *Default:* on. *Who:* as 1. *Quiet hours:* held, and never sent once it has started.

**4. VPP event result** (`vppResult`, new)
- *Purpose:* what the event paid.
- *Trigger:* after an event ended and the energy history has the hours it touched (written hourly by
  `EnergyHistoryPushService`, so up to about an hour after it ends). Sums `vppExportKwh` and `vppEarningsPence` over those hours.
- *Text:* "VPP event finished. About 3.2 kWh was exported, roughly £3.20 from Axle. It is an estimate from the inverter's
  readings, not Axle's figure."
- *At most:* once per event. If the event was opted out or exported nothing, say so once ("no energy was exported") instead of
  staying silent, because silence looks like a missing alert. *Default:* on. *Who:* as 1. *Quiet hours:* held, valid for a day.

### Battery and inverter

**5. Inverter ignoring the battery's commands** (`inverterIgnoringCommands`, new)
- *Purpose:* never again lose a night's charge unseen (1–2 December: `Locked` after a firmware update, 2,938 reverted writes,
  nothing in any log anyone reads; HOME-ASSISTANT.md gotcha 40).
- *Trigger, either of:* (a) `BatteryWriteGuard` confirms an outage: a command was sent, read back 30 s later and found
  reverted, with no command holding since; (b) `select.solax_inverter_lock_state` reads `Locked`; (c) the slow check: the
  controller has wanted `ForceCharging` for 20 minutes and the battery's charge has not risen by a point, with neither of the
  above explaining it. Reads `BatteryWriteGuard.InOutage`, `IHomeBattery.LockState`, `CurrentChargePercent` and the commanded
  state.
- *Text:* "The inverter is ignoring the battery. It reverted Force charge within 30 seconds and its lock state is Locked.
  Unlock it in Home Assistant or the SolaX app." (Without the guard's reading: "The battery was told to charge 20 minutes ago
  and its charge has not risen. Check the inverter.")
- *At most:* once per outage, a reminder every 6 hours while it lasts, and **one** follow-up when it clears ("The inverter is
  obeying the battery again") only if an alert was sent. Triggers (a), (b) and (c) share one key, so one night is one alert.
- *Default:* on. *Who:* the owner's phone, in practice; others can turn it off.
- *Quiet hours:* **breaks through while a charge is wanted**; otherwise held (open decision A).

**6. Battery will run out before the cheap rate** (`batteryFloorBeforeCheap`, built)
- *Purpose:* warns that the evening will be spent importing at the peak rate.
- *Trigger:* in the next 24 h a half hour at or under the floor +1.5 points **while importing at a non-cheap rate**, with at least
  0.5 kWh imported before a cheap slot starts. The usual evening run-down is deliberately not enough: it would fire daily. Reads
  the projection's slots (prices, import, charge) and `MinDischargePercent` (an Auto zone's own target is not read, a known gap).
- *Text:* "Battery will run flat before the cheap rate. The battery is predicted to reach its floor (20%) at 22:00. The house
  would then import about 1.8 kWh at the peak rate (£0.63) until the cheap rate starts at 23:30."
- *At most:* once per local day of the floor time. *Default:* on. *Who:* as 1. *Quiet hours:* held.

**7. High import cost tonight** (`importCostHigh`, built)
- *Purpose:* an expensive evening is coming; time to shift use.
- *Trigger:* between 12:00 and 23:00, the projection's imports for 17:00 to midnight, at each slot's import price, are at or over
  the owner's threshold. Counts imports only; export income is ignored.
- *Text:* "High import cost tonight. Tonight's grid import is predicted to cost about £2.10 (6.0 kWh between 17:00 and midnight).
  Your threshold is £1.00."
- *At most:* once per local day. *Quiet hours:* held.
- *Default:* **off.** In December, at 35.6p, three kWh of evening import is already £1.07, so the built default of 100p would fire
  most days and be switched off in a week. Proposed: off until chosen, and when switched on the threshold starts at £2.00. The
  threshold is per house.

**8. Solar being wasted today** (`solarWasted`, built)
- *Purpose:* the battery will be full and export is at its limit, so sun is going to waste.
- *Trigger:* at least 2 kWh of the projection's `clippedKwh` in today's remaining slots.
- *Text:* "Solar going to waste. About 4.0 kWh of solar is predicted to be wasted today, between 13:00 and 15:00: the battery
  will be full and export is at its limit."
- *At most:* once per local day. *Quiet hours:* held.
- *Default:* **off.** It only happens in summer, and what the owner can do about it is minor (run something heavy). Kept because
  it costs nothing to offer, but the owner has not asked for it, so it should not buzz anyone unasked.

**8b. Electricity prices are missing** (`pricesMissing`, added 2026-12-02 at the owner's request: "a notification if we don't have
import or export prices, so they are zero, or null, or NaN")
- *Purpose:* the battery plans from import and export prices. With none, or rubbish ones, it cannot plan the cheap-window charge.
- *Where it is decided:* in the NetDaemon app, from the prices the battery controller is planning with
  (`BatteryControlService`'s cached slots for today and tomorrow, which are Octopus's rates after `FallbackElectricityRatesReader`
  has used Home Assistant's rates where Octopus's REST returned nothing). A fetch that finds nothing leaves no slots; a slot with
  a rate missing on one side is priced **0**, so "missing" and "zero" arrive looking alike. Each house's app knows its own tariff.
- *Trigger* (pure, `PriceHealth`), for the rest of today and, from 17:00, tomorrow, **continuously for 15 minutes**:
  - no slots at all (today; tomorrow once due: an hour past when Agile publishes, and fixed tariffs have them long before);
  - nothing covering now, or tomorrow's first price starting after 00:30;
  - a price that is NaN or infinite, or impossible (over 200p/kWh or below -100p);
  - every price on a side zero or below for the rest of the day (2 hours or more left, or it proves nothing);
  - an **exact** zero held for 2 hours or more in a row.
- *What is NOT a problem:* Octopus Agile genuinely goes to zero and below. An isolated zero, a few negative slots, or a whole
  night of -3p are real prices and never flagged: **negative prices are genuine**; an exact 0.00 held for hours is what a missing
  rate looks like. (Tested with each case.)
- *Not covered:* the live import-rate *sensor* in Home Assistant reading unavailable (HOME-ASSISTANT.md gotcha 36) while Octopus's
  REST rates are fine: that spoils the energy-history costs (0p), not what the battery plans with, and the app cannot tell "not
  configured" from "unavailable" there.
- *Text:* "Electricity prices are missing. There are no import or export prices for tomorrow yet. The battery can't plan the cheap
  window until they are back." (Up to three problems are listed, then "and N more". With only the export side at fault the last
  sentence is "The battery plans with what it has until they are back.")
- *At most:* once per outage, a reminder every 12 hours while it lasts, one "Prices are back" message when it clears.
- *Default:* on. *Who:* as 1. *Quiet hours:* held, **except** when an import price is at fault, which breaks through: without
  import prices the overnight cheap-window charge cannot be planned, and that is what can still be fixed at night. The 15-minute
  wait keeps a failed fetch that mends itself from waking anyone.

### System

**9. The house app stopped reporting** (`appOffline`, new)
- *Purpose:* the NetDaemon app is the heating, the battery and the notifications, and when it stops nothing says so. It also
  covers an update that did not come back.
- *Trigger:* decided in a **new timer in the Functions app, every 6 hours** (owner, 2026-12-02: not critical), because the
  NetDaemon app cannot report its own death. Cron `0 30 1,7,13,19 * * *` (UTC), chosen so the first run after quiet hours end
  is 07:30 and so no run is wasted just before them. At each run it reads the newest heartbeat the app already writes: the
  battery history push (at most every 10 minutes) and the room states' `LastUpdated` (every evaluation pass). Not
  `app-release/running`, which itself reports only every 6 hours. Offline when neither has changed in the last 30 minutes (an
  over-the-air restart and a Home Assistant restart both come back inside that, so a restart at the moment of a run does not
  alarm). Also offline: an update requested through the website that the app has still not reported running an hour later.
- *What a 6-hour timer means:* an outage is noticed at the next run, so **up to 6 hours late**, and up to about 12 hours when
  it starts just after the 19:30 run and the 01:30 run falls in quiet hours. An outage that starts and ends between two runs
  is never seen, which is acceptable here: the point is an app that stays down. The run also reads the house's quiet hours
  from its device settings in the Functions app's own storage, so it can hold an alert the same way the NetDaemon app does.
- *Text:* "The house app stopped reporting. Nothing has been heard from it since 14:05, so heating and battery control may not
  be running. The add-on watchdog is off." (the last sentence only when the last report said so; the time is the last
  heartbeat, so the message is true whenever it is read)
- *At most:* once per outage, a reminder once a day (every fourth run) while it lasts, and one follow-up at the first run after
  it is back. Sent from the Functions app directly; no NetDaemon involved, and no de-dup file on the house host (its state is
  one row in Table storage).
- *Default:* on. *Who:* the owner's devices. *Quiet hours:* held (so an overnight outage is told at 07:30). Open decision C: because
  a dead app means no heating, the owner may want it to break through; with a 6-hour timer there is little point.
- Needs: a timer trigger (the Functions app has two, both daily) and the Functions app being up; if Azure itself is down there is
  nothing to send with anyway.

### Heating

**10. A thermometer went silent** (`thermometerSilent`, new)
- *Purpose:* a silent thermometer switches its zone's heating off (since 2026-10-31), so a dead battery means a cold room.
- *Trigger:* `ThermometerReports` finds a room thermometer silent for over 90 minutes; the room state carries
  `thermometerSilentSince`. Several silent at once (a Zigbee coordinator problem) are one alert listing the rooms.
- *Text:* "A thermometer has gone silent. Bedroom 3 has not reported for 90 minutes, so its heating is off. Check its battery."
- *At most:* once per room per silent episode, a reminder after 24 hours. *Default:* on. *Quiet hours:* held.

**11. A radiator valve fault** (`valveFault`, new)
- *Purpose:* a valve that leaks when shut, or stays cold when open (`ValveHealthMonitor`), found once in ten days of history.
- *Trigger:* a new finding on a valve, from `valveHealth` in the room state.
- *Text:* "Valve fault. Den radiator 2 is letting hot water through while shut."
- *At most:* once per valve per finding; a finding that clears and returns is a new one. *Default:* on. *Quiet hours:* held.

**12. The boiler relay is unavailable** (`boilerRelayUnavailable`, new)
- *Purpose:* in relay mode nothing else can fire the boiler, so an unreachable relay means no heat.
- *Trigger:* in relay mode (`heating.boilerControlPath` = 1), `switch.den_boiler_relay` reads `unavailable` for 10 minutes (the app
  already logs it once per outage).
- *Text:* "The boiler relay is unavailable. The app cannot switch the boiler, so there may be no heating."
- *At most:* once per outage, plus one follow-up when it is back. *Default:* on. *Quiet hours:* held.

### Devices

**13. A device battery is low** (`deviceBatteryLow`, new)
- *Purpose:* replace coin cells and AAs before a sensor or valve dies.
- *Trigger:* when `DeviceBatteryApp` records a replaceable cell's daily level at or under 20% on two consecutive days (one low
  reading is often a glitch). Reads the daily snapshot. Several newly low in a day are one alert.
- *Text:* "A device battery is low. Den - Multibutton (CR2450) is at 15%."
- *At most:* once per device until it climbs back over 30% (replaced), then it can alert again. *Default:* on. *Quiet hours:* held.

## iPhone

- iPhone and iPad allow web push only for a web app **installed to the Home Screen**, on iOS or iPadOS 16.4 or later. In a plain
  Safari tab there is no permission prompt at all, so the Enable button stays off and the page says why ("Add this app to the
  Home Screen first: Share, then Add to Home Screen").
- The permission must be asked **after a tap**: the Enable button calls the request itself, as the first thing it does. A prompt
  at page load is refused by iOS and cannot be retried until the app is reinstalled.
- If it is turned off in iOS (Settings, Notifications, the app), the page cannot undo that; it detects "denied" and says where
  to turn it back on.
- Every push **must show a notification**. iOS cancels a subscription that receives silent pushes, so the worker always shows
  something, even for a malformed message. A test notification button is the proof the whole chain works.
- Removing and re-adding the app makes a new subscription; the old one is deleted when the push service answers 404 or 410.
- Focus and Do Not Disturb silence the phone as usual; quiet hours here are separate and only hold what the house sends.
- Android and desktop Chrome work from a tab or an installed app, with no install step.

## The service worker

The website has **no service worker today**. Push needs one, because the browser hands a push to a worker, not to the page. What
adding one changes, and what it deliberately does not:

- **Proposed: a push-only worker.** It handles `push` and `notificationclick` and nothing else. **No `fetch` handler, no
  caches.** A worker with no fetch handler is never asked about a request, so it cannot cache anything: no old build served from
  a cache, no offline mode, no change to how the page loads. That is why the chart-diagnostic work and the PWA notes in
  `Frontend/README.md` (which assume no worker, for instance "the page is blank while the bundle loads") stay true.
- **If anyone later adds caching or offline,** that is the point where an old build can be served after a deploy. It would then
  need its own plan: cache keyed to the build, a reload prompt on update, a kill switch. Not part of this.
- **Updating the worker itself:** the browser re-fetches `sw.js` on navigation and checks for changes, but a stale HTTP cache
  can delay it. The site's Static Web Apps config should serve `/sw.js` with `Cache-Control: no-cache`; the navigation fallback
  is otherwise unchanged and `/sw.js` is a real file so it is not rewritten to `index.html`.
- **A way out:** if it ever misbehaves, ship an `sw.js` that unregisters itself; every browser picks that up at its next visit.
- **Registration** is from the Notifications section, only when push is supported, never on the guest QR page, and never
  from `main.js`. Registered at the site's base path (the GitHub Pages build lives under a sub-path).
- It needs HTTPS; production is, and `localhost` is allowed for development.

## Where the keys live

- **VAPID private key, and the contact address (`VapidSubject`):** Function app settings on `homeassistant-prod-functions` only,
  set once by the owner (`DEPLOYMENT.md` has the commands). Never in the repo, never in the website, never in the NetDaemon
  app. `local.settings.json` is git-ignored and unused here.
- **VAPID public key:** public by design. The website fetches it at run time from `GET /api/push-config`; it is not baked into
  the bundle, so rotating it needs no frontend build. Rotating it invalidates every device's subscription (they must press
  Enable again).
- **The NetDaemon app holds no VAPID keys.** It only asks the Functions app to send, with its house's send key (below), which the
  Functions app delivers to it (2026-12-02: no file on the host is needed).
- **No new secret goes into the website bundle.** `VITE_FUNCTION_KEY` already ends up in the bundle, which is a known problem,
  and nothing here adds to it.
- **Open decision B, a send key:** as built, `push-send` is open to anyone with the house ID, like every endpoint, so anyone with
  the ID could make the owner's phones buzz. Proposed: `push-send` and the server-side timer require a separate `PushSendKey`
  (a Function app setting, also in the NetDaemon app's `appsettings.secrets.*`, sent as a header), never in the website. The
  subscribe, choices, delete and test endpoints stay keyed by the house ID, with the test button limited to once a minute per
  device. **As built, and changed on 2026-12-02:** `PushSendKey` is only a master secret held by the Functions app; each house
  has its own key, `HMAC-SHA256(PushSendKey, "push-send:" + houseId)`, which the Functions app delivers to that house's app
  encrypted to the app's public key (`push-key`), so no one edits a file on a Home Assistant host (a second user cannot). One
  house's key cannot push to another's phones; but anyone with a house ID can still obtain that house's key, so the house ID
  alone *can* still make that house's phones buzz. See the Functions README.
- **What a push contains:** a title and a sentence of text, encrypted to the device, passing through Apple's, Google's or
  Mozilla's servers (they see that something was sent, not what). No house ID, no addresses, nothing the example texts above
  do not show.

## What changes in what is built

1. **Per-type defaults** replace "no choice means on". A shared table gives each type its default; 7 and 8 are off. (Today
   every type counts as on for a device that has never chosen.)
2. **Cooldowns and reminders** per type as written above, and "follow-up when it clears" for 5, 9 and 12. Today a key is sent
   once, ever.
3. **Eight new types** (2, 4, 5, 9, 10, 11, 12, 13) and their decision tests, using the same pure-decider pattern.
4. **A Functions timer, every 6 hours,** for type 9, with its own de-dup stored in the Functions table storage.
5. **A global cap** (6 an hour, 2 per type an hour) in the NetDaemon service.
6. **A bypass flag** on type 5 (and the owner's choice for 9).
7. **The send key** (decision B), and a rate limit on the test button.
8. **The import threshold default** moves from 100p to £2.00 and the type becomes opt-in.
9. **The website half is finished and checked**, not just written: build, Vitest, the browser at 375x812 and desktop against a
   stub API, then a real iPhone as the proof.
10. **Docs** (`CLAUDE.md`, `Frontend/README.md`, the Functions README) updated for all of it.

## Decisions for the owner

- **A.** Should type 5 (the inverter ignoring the battery) break through quiet hours while a charge is wanted? *Recommended: yes.*
- **B.** Add the separate send key, so the house ID alone cannot send notifications? *Recommended: yes.*
- **C.** Should 9 (the house app stopped reporting) break through quiet hours as well? *Recommended: no, with a 6-hour timer 07:30 is soon enough, but it
  is the owner's call.*
- **D.** Keep 7 (import cost) and 8 (solar wasted) off by default? *Recommended: yes.*
- **E.** (Timer settled: every 6 hours.) Is a 30-minute silence at a run the right limit for the app being offline, and 90 minutes for a thermometer (the app's own limit)?
- **F.** Anyone besides the owner who should get notifications? Nothing is built for that beyond each device choosing.
