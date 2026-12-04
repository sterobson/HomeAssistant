# Axle Energy VPP: research notes

Researched 2026-11-26 and 27 for the owner, who asked whether to join Axle Energy's virtual power plant with the home
battery and whether `BatteryControlService` could support it. **On 2026-11-27 the owner signed up with Axle, but joining is
blocked on an inverter firmware upgrade (see the section near the end). No code has been changed.**
The owner wants to stay on Intelligent Octopus Go (IOG), so the open question was whether IOG allows it (answered
"yes" by the owner on 2026-12-02, as was Self Dispatch for SolaX; see the 2026-12-01 section at the end). Everything
below comes from the vendors' own pages, third-party guides and forums, as fetched on those dates. Re-check them before
acting, since terms and prices change.

## What Axle offers

- **Pay:** £1 per kWh *exported* during a "grid event", measured at the smart meter. No baseline is described. It comes
  on top of the export tariff: the same kWh still earns Outgoing Octopus's 12p, because Axle "doesn't buy your export".
  There is a guaranteed minimum of £10 a month, though Axle's pages word it as both "credit the difference" and "pool
  earnings across the VPP", and one installer says it may have an end date. Credits arrive 2–3 days after each event,
  and the withdrawal minimum is £10.
- **Events:** 3–6 a month, "usually 1 hour" (one Axle page says 1–2 hours). Axle emails the day before. The pages
  give no time of day and no maximum. You can opt out of any event, with no penalty stated.
- **"Short notice" events** are a separate opt-in, with at least 2 hours' notice. They go through the national Demand
  Flexibility Service (DFS), and opting in registers your export MPAN with NESO under Axle. Axle itself says to keep
  them **off** on IOG, and off if you do Octopus Saving Sessions (each meter can have only one DFS provider).
- **Modes:** "Events only" is the default for SolaX. Axle's "Optimiser" is for Fox ESS and GivEnergy only. A
  "Self-Dispatch" mode, where Axle calls the event and your own automation (e.g. Home Assistant) exports, is described
  by third-party guides; Axle's own SolaX page does not mention it. Axle still needs the inverter connected for metering.
- **Earnings seen:** one FoxESS owner (myenergy.expert) made £37.56 from 8 events in about 6 weeks, £3.11–£8.65 per
  event. Axle publishes no average. A rough estimate for this house is £10–£50 a month.

## Fit with this house's hardware

- The inverter is a **SolaX X1-IES-8.0kW** (HA device registry), which is on Axle's supported list (X1-IES 2.5–8 kW).
  Eligibility depends on the inverter and dongle, not the battery.
- Axle joins **through the SolaXCloud app**, not Axle's website, and needs the inverter online in SolaXCloud.
- It needs a newer SolaX dongle, with a serial starting **SS, SN, SM, XW or XS** (others, e.g. SV, need replacing).
  **The dongle's serial has not been checked.** HA talks to the inverter through `solax_modbus` (the wills106
  integration); whether that runs through the dongle or a separate RS485 link wasn't established either.
- During an event SolaXCloud "sets your inverter to discharge at the power you chose for the length of the event, then
  puts it back to your usual mode" (Axle). One installer says the restore "occasionally fails and needs a manual reset".
  **Which SolaX mode or register it uses is not stated:** the `Manual Mode` / `Force Discharge` work mode, or the
  remote-control (VPP) mode registers that `solax_modbus` also exposes (`select.solax_inverter_remotecontrol_*`).

## What `Backend/App` would need

Read from the code, 2026-11-26.

**As it stands, the app would cancel every event.** `BatteryControlService.SetBatteryState` re-asserts the state it
wants whenever:

- the inverter's use mode changes (`OnBatteryUseModeChanged`), so a cloud-commanded discharge would be undone within
  seconds;
- the battery percentage changes;
- the periodic 10-minute check runs;
- the car charger's current changes;
- the rules change.

It also writes `number.solax_inverter_battery_charge_max_current` on every pass. If Axle uses the remote-control
registers rather than the work mode, the app might not notice, but that is unknown.

To take part, it would need:

1. **A stand-down during events.** Axle has no API, webhook or calendar for homeowners, only the email. So an event has
   to reach the app another way: a one-off "Axle event" entry in the battery page, or a switch in HA. While it is on,
   and for about 30 minutes after it, so Axle's restore can finish, the app leaves the inverter alone. A fallback is to
   detect a mode the app didn't command and back off, but that is riskier.
2. **Going into each event full.** An event kWh is worth £1 + 12p, not 12p. On an event day the app would charge to
   100% at the 7.6p night rate and skip the evening export before the event. The battery is normally run down to about
   30% by 23:30 on purpose (see the owner's notes); events probably fall in the evening peak.
3. **If Self-Dispatch is available for SolaX:** a one-off export zone at the event time, at full power. The zone engine
   (`BatteryZoneResolver`) only has recurring rules today, so this would add date-specific zones.

## The blocker: Intelligent Octopus Go

- **Octopus's help article** "Can I sign my home battery up to a third-party service like Axle Energy while I'm on
  Intelligent Octopus Go?" answers "Unfortunately, no". The reason given is that the market can't track who controls
  what, and a second provider controlling the battery clashes with Octopus managing the EV. It offers two alternatives:
  switch to Octopus Go (no smart EV charging, but you're free to use Axle), or Octopus's **Charge Pack**. Charge Pack
  pays at least £12 a month, with Octopus controlling the battery, and is not stackable with other optimisers. It lists
  SolaX only as "coming soon" (Charge Pack blog, 14 Aug 2026). The help article cites no contract clause.
- **The contract:** Smart Tariffs T&Cs, IOG section 2.3, **version 2.7, 11 Nov 2026**.
  - **Clause 2.3.1.9 f:** "Not enter your Premises into any third party schemes that enter you into a Demand Response
    Service". It covers the whole premises, not just the charger, and the penalty is: "If we become aware that you have
    joined a third party scheme, we have the right to remove you from Intelligent Octopus Go." No back-billing is
    mentioned. Being switched to a standard tariff is the general eligibility outcome (2.3.1.5 and 2.3.1.6).
  - **Clause 2.3.1.9 d and e** give Octopus exclusive Demand Response rights over your "Low Carbon Technology". Clause 1.7
    defines that as including a "battery system", but only devices "we control under one of our smart tariffs", so it
    is unclear whether it reaches a battery Octopus doesn't control.
  - **Clause 1.7** defines "Demand Response Services" as a **closed list** of procured services: Balancing Mechanism,
    Capacity Market, Demand Flexibility Service, Transmission Constraint Management Services and Distribution Constraint
    Management Services.
  - There is **no duty to tell Octopus** about other schemes. Octopus does take half-hourly smart meter readings
    (clause 1.5), so an hour of heavy export at an unusual time, a few times a month, would be easy to spot.
- **Axle's position:** its tariffs help article says, about IOG and Intelligent Flux, "check the Octopus tariff's terms
  and conditions as they may prohibit you signing up to another flexibility provider". It also says "Intelligent
  Octopus Go doesn't allow DFS so keep short notice events off". It says standard events "aren't part of DFS" and
  "taking part doesn't register your meter for DFS". **It does not say which market standard events are sold into.**
  If that is the Balancing Mechanism or a network congestion service, they fall inside Octopus's list.
- **First-hand reports** of anyone using Axle while on IOG: **none found.** A GivEnergy forum thread raised the question,
  and one user there noted you can't be with two DFS providers at once. The thread body did not load, so its replies
  weren't read. The MoneySavingExpert IOG battery thread is about EV charges draining batteries and doesn't mention Axle.

## Where it was left

The risk is losing IOG, which is worth more than Axle's £10–£50 a month. The recommended next step is to ask Octopus
in writing whether Axle's standard events count as a Demand Response Service under clause 2.3.1.9 f, for a battery
Octopus doesn't control, and to ask Axle which market its standard events are sold into. Not hiding it from Octopus
was the advice given. Only once a written yes exists is it worth building the stand-down and event-day charging above.

## 2026-11-27: signed up, blocked on firmware

The owner set up an account with Axle (axle.energy). Joining the VPP in the SolaXCloud app was refused because "the
inverter needs a firmware upgrade". From HA: firmware "DSP 6 ARM 14.6" (serial in HA's device registry, left out of this public repo). HA polls the inverter
over Modbus TCP through the same SolaX Wi-Fi dongle that carries the cloud link (HOME-ASSISTANT.md → SolaX inverter).

- **Who can upgrade:** SolaX's remote upgrade guide (V1.1, June 2026) says only installer or agent accounts can manage
  upgrades. An end user must ask their installer, or ask SolaX directly, with the inverter's serial and the dongle
  online. Remote upgrade permission is granted by signing the "SolaX Cloud Remote Upgrade Declaration", requested from
  info@solaxpower.com. The other route is a USB upgrade, with files from SolaX support. Either way the inverter
  restarts.
- **Before the upgrade:** update `solax_modbus` (2026.01.2 → 2026.11.04, so it knows newer firmware), and take an HA
  backup.
- **During the upgrade:** the battery app keeps writing to the inverter over the same dongle. Pausing it for the
  upgrade window is a precaution. No report of Modbus polling breaking a SolaX upgrade was found.
- **Afterwards, check:** that `solax_modbus` still reads and writes (the battery page, and a mode change read back); the
  export limit and CT/meter settings (SolaX's own UK article lists these as things to re-check after an update); and
  that the work modes the app uses still exist.
- **Not found:** any report of a SolaX or dongle firmware update breaking local Modbus TCP.
- **Still unchanged:** the IOG clause above, and the app undoing Axle's commands. Nothing in `Backend/App` stands down
  for events yet.

**Doing the export ourselves (researched 2026-11-27, after the owner asked whether the SolaX link is needed at all).**

- **Home Assistant has an official Axle Energy integration**, added in HA 2026.10. This instance runs 2026.10.2. It is
  read-only cloud polling, every 10 minutes, and per Axle's feed exposes:
  - Participation (opted in or out);
  - Event in progress (on/off);
  - Event type (import or export);
  - Event start and Event end;
  - a calendar holding the current or next event.

  The token comes from the Axle account: Account Settings → Home Assistant → Generate Token. HA's page says it is
  available "in Events Only mode"; Axle's page says "Events Only and Self Dispatch modes". This removes the "no API"
  problem above. The app can read the event's times a day ahead, charge to full beforehand, and stand down or export
  during it.
- **"Self Dispatch" exists by name** on Axle's Home Assistant page, and Axle's CTO announced a "grid services only" sign-up
  (FoxESS forum, 21 Nov 2025) that keeps your own optimiser (HA, Predbat). **No page says it is offered for SolaX, or that it
  avoids connecting the inverter.** Axle's grid page says it "connects to your inverter", and sign-up needs a supported
  brand plus a smart meter and bill. Payment is £1/kWh exported in the event window, from the smart meter's readings,
  so the money doesn't depend on who commands the export.
- **The question for Axle:** can a SolaX X1-IES join in Self Dispatch (or grid services only) mode, with Home Assistant
  doing the export, and does that still need the SolaXCloud link and so the firmware upgrade? Not yet asked.

## 2026-12-01: built, with our battery code doing the export

The owner decided to go ahead, with the battery code controlling the battery during events ("Self Dispatch") and the
app polling Axle itself rather than through HA's integration. What was learnt on the way:

- **The API** (read from HA's integration and its library `aioaxlevpp` 0.2.0): `GET https://api.axle.energy/vpp/home-assistant/event`,
  `Authorization: Bearer <token>`. Body: `start_time`, `end_time`, `import_export`, `updated_at` and optional
  `opted_out`; no event id and no power figure. No event is `null`, `{}` or those fields null; what the live API
  actually returns for "no event" has not been seen. Only the current or next event is shown.
- **Import events:** the API can describe them, but no first-hand report of one was found (Predbat's maintainer,
  2026-04-14: supported "but I haven't yet seen a session"; FoxESS and BuildHub users report only exports). How they
  would be paid is unknown. The battery code draws them and does nothing else.
- **Pay is on net export** in the event window (FoxESS forum reports): energy imported during it counts against.
- **Measured from the recorder, 14 days to 2026-12-01:** grid export peaks at ~3.7 kW (the inverter's export limit,
  3680 W, binds even while the battery discharges at 8.4 kW). So a 1-hour event uses about 24% of the 20.4 kWh battery
  plus house load. The inverter's self-use floor was 20% (`number.solax_inverter_selfuse_discharge_min_soc`); lowered to 15% on 2026-12-04.
- **Answered 2026-12-02 (owner, both "yes"; how they found out was not recorded):** Axle does offer Self Dispatch for
  this SolaX inverter, and the owner can take part while staying on Intelligent Octopus Go. This supersedes the IOG
  blocker section above, which is kept as the research trail. Still to do: the owner generates the token in the Axle
  account and enters it on the website. How it is built: CLAUDE.md → "Battery: Axle VPP events".

## Sources

- Axle: [SolaX VPP](https://vpp.axle.energy/batteries/solax), [Optimised mode](https://vpp.axle.energy/optimised),
  [compatible brands](https://help.axle.energy/en/articles/10228482), [tariffs, DFS and Saving Sessions](https://help.axle.energy/en/articles/10192962)
- Octopus: [Axle while on IOG](https://octopus.energy/help-and-faqs/articles/can-i-sign-my-home-battery-up-to-a-third-party-service-like-axle-energy-while-i-m-on-intelligent-octopus-go/),
  [Smart Tariffs T&Cs](https://octopus.energy/policies/smart-tariffs-terms-and-condition/),
  [Charge Pack FAQ](https://octopus.energy/help-and-faqs/articles/charge-pack/),
  [How Charge Pack works](https://octopus.energy/blog/how-charge-pack-works/)
- SolaX: [SolaXCloud remote upgrade guidance V1.1](https://kb.solaxpower.com/solution/detail/8af1b1c89a298dea019a5c54b2d0107f),
  [USB firmware update](https://solax-technical.zendesk.com/hc/en-us/articles/14090376054543-Firmware-Update-Guide-for-SolaX-Inverters-Using-USB),
  [export limiting after firmware updates (UK)](https://www.solaxpower.com/blogs/export-limiting-after-firmware-updates-uk-solar-owners.html)
- Third party: [The Eco Supermarket SolaX + Axle guide](https://theecosupermarket.co.uk/2026/10/13/solax-axle-energy-vpp-guide/),
  [myenergy.expert review](https://myenergy.expert/guides/axle-energy-review),
  [Clearline: Axle explained](https://clearlinehomeenergy.co.uk/blog/axle-energy-explained),
  [switchtooctopus.co.uk: Intelligent Go](https://switchtooctopus.co.uk/tariffs/intelligent-go/),
  [GivEnergy forum thread](https://community-beta.givenergy.cloud/t/new-way-to-get-paid-for-your-home-battery-axle-energy/5198),
  [MoneySavingExpert IOG and batteries](https://forums.moneysavingexpert.com/discussion/6650502/intelligent-octopus-go-and-home-batteries)
