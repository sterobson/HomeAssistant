# Boiler flow temperature analysis

Started 2026-11-27. The owner wants to find the best flow temperature for the boiler, changing one thing at a time and
comparing. This folder keeps the data, because the HA recorder forgets after about 10 days.

| File | What |
|---|---|
| `raw/` | Saved history, written by `tools/ha/heating-snapshot.cjs`, which merges each run with the last. **Run it at least weekly**, or days are lost. Gas half-hours start 2026-11-16; everything else starts early on 2026-11-17. |
| `gas-daily-owner.json` | The owner's daily gas figures (kWh), which take precedence over HA's half-hours. Add new days here when the owner gives them. |
| `flow-temperature-log.json` | Every flow temperature change: **when** (UTC) and the new value. Add an entry each time it changes. |
| `daily.csv`, `episodes.csv` | Output of `node tools/ha/heating-analysis.cjs --csv`. Regenerate them, don't edit them. |

How each figure is worked out is described in the header of `tools/ha/heating-analysis.cjs`.

## Baseline: 49 °C flow, 18–25 Nov 2026 (8 full days)

Computed 2026-11-27. This is the baseline, not the best setting.

### Gas

- **Weather-adjusted gas:** 4.99 kWh of heating gas per °C-day of inside–outside difference. This is the main figure to
  compare against other settings.
  - "Heating gas" is the day's gas minus 9.4 kWh for hot water and cooking: August's 290 kWh ÷ 31 days, with no heating.
  - Single days ranged from 4.07 to 5.90, which is how noisy one day is. The day after a cold day reads high (22nd,
    24th), because the house is still recovering.
  - Including the electric heaters' energy it was 5.32 kWh per °C-day. The 18th's low gas figure, 4.07, coincides with
    8.9 kWh of electric heat.
  - The inside temperature is the mean of the room thermometers, 17.6–18.3 °C a day. The outdoor temperature is met.no's
    forecast model for the house, not a measurement; it averaged 0.0–6.4 °C a day.
- **Straight-line fit:** heating gas ≈ 19.1 + 3.66 × (inside − outside) kWh a day, which is about 63 kWh at a 12 °C
  difference and 78 kWh at 16 °C. When the next setting has a week or more of days, compare it at the same differences.
  With only 8 days this line is rough.
- **Boiler gas input while it can run:** 4.65 kW, the gas in half-hours with the relay on throughout, over 115 hours.
  Daily figures were 4.4–4.8 kW, and 5.2 kW on the 18th. It includes any hot water drawn in those half-hours. The boiler
  holds its flow temperature, so this is roughly what the radiators can give out at 49 °C. Expect it to fall as the flow
  temperature falls, with the relay then on for longer.
- **The relay was on 19–21 hours a day** on the cold days (21, 22 and 24 Nov). That alone doesn't mean the radiators are
  flat out, because the relay is on while any one room calls. Watch it as the flow temperature drops, alongside the
  long slow warm-ups below.
- **Gas with the relay off** was mostly 0–1 kWh a day, but 7–8 kWh on the 18th and 23rd. Most hot water is used while
  the relay is on, so the 9.4 kWh/day allowance can't be checked from this data.

### Radiator warm-ups at 49 °C

These are rates while the relay was on, every valve in the room was open and no electric heater was on in that room.
The first 15 minutes of each run are dropped, and at least 30 minutes must remain.

| Room | Runs | Median °C/h (quartiles) | Median start °C | Median outdoor °C |
|---|---|---|---|---|
| Bedroom 1 | 7 | 0.42 (0.40–0.69) | 16.6 | 4.3 |
| Bedroom 2 | 21 | 0.78 (0.58–1.00) | 17.6 | 3.9 |
| Bedroom 3 | 32 | 0.69 (0.63–1.32) | 16.7 | 2.8 |
| Dining room | 15 | 0.45 (0.30–0.61) | 17.7 | 3.9 |
| Living room | 25 | 0.54 (0.39–0.84) | 17.3 | 3.8 |
| Den (both radiators) | 11 | 0.47 (0.42–0.55) | 17.8 | 4.1 |
| Bathroom (towel rail) | 26 | 0.27 (0.05–0.63) | 17.8 | 4.2 |

- The bathroom's figures also include showers.
- Bedroom 3 also had 74 runs too short to use, from its overnight short-cycling (HOME-ASSISTANT.md gotcha 37).
- The spread is wide because a run that starts well below target climbs faster than one that starts near it, so
  compare medians at similar start and outdoor temperatures, not single runs.
- **The morning warm-ups are the clearest sign of what 49 °C can do.** The living room took 4½–5½ hours to go from 16 to
  17.7 °C (21 and 22 Nov, −2 and 2 °C outside). The den took 9 hours to go from 16.8 to 19.2 °C (22 Nov). The dining
  room held 18.5–18.7 °C for 9½ hours with its valve open (24 Nov), meaning its radiator only just matched the room's
  heat loss. If a lower flow temperature makes these longer, or leaves rooms short of target, it is too low for that
  weather.
