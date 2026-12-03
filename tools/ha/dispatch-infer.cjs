// Infers, from a house's STORED HOURLY ENERGY HISTORY, when a smart-charge dispatch had the whole house billed at the night rate during the day
// (written 2026-12-03). It exists because Octopus keeps no dispatch history (the account's completedDispatches returns only the current window)
// and Home Assistant's recorder, which held the rate sensor's history, keeps about ten days. Output feeds `pricing-repair.cjs --dips`.
//
//   node tools/ha/dispatch-infer.cjs --energy a.json,b.json --periods periods.json [--from 2026-02-01 --to 2026-11-23] --out dips.json
//
// - `--energy`: files from `tools/ha/energy-month.cjs` (hour = local hour, gridKwh net, importCostPence, exportCostPence).
// - `--periods`: array of { from, to, dayPence, nightPence } (inclusive local dates): the plain day and night rate then, night 23:30-05:30 local.
// - Method: an hour with net import >= 0.25 kWh, a cost and no export cost has an implied price (importCostPence / gridKwh). Its position between the
//   day and night rate gives the share of the hour billed at night; an hour well above what the plain pattern says is a dispatch hour.
//   Adjacent dispatch hours merge into a window; a partly-night hour next to a window extends it by half an hour.
// - APPROXIMATE, and the page says so: the price is weighted by energy, and a car draws far more than the house, so the first and last hour of a
//   window look like whole hours when the dispatch covered half of them (the window can be up to 30 minutes too wide at each end). Hours with
//   less than 0.25 kWh of net import, or any export, say nothing and are never filled in. A dispatch inside the night window changes no price.
// - Read-only: it reads local files and writes only `--out`.
const fs = require('fs');

function parseArgs(argv) {
  const out = {};
  for (let i = 0; i < argv.length; i++) {
    if (argv[i].startsWith('--')) out[argv[i].slice(2)] = argv[i + 1] && !argv[i + 1].startsWith('--') ? argv[++i] : true;
  }
  return out;
}

const WHOLE = 0.6; // night share at or above which a day-priced hour is a dispatch hour
const PARTIAL = 0.3; // share at or above which an hour next to a window extends it by half an hour
const MIN_GRID_KWH = 0.25;

// Plain night halves of an hour [first half, second half] under the 23:30-05:30 window.
function plainNightHalves(hour) {
  if (hour >= 6 && hour <= 22) return [false, false];
  if (hour === 23) return [false, true];
  if (hour === 5) return [true, false];
  return [true, true];
}

function main() {
  const args = parseArgs(process.argv.slice(2));
  const periods = JSON.parse(fs.readFileSync(String(args.periods), 'utf8'));
  const from = args.from && args.from !== true ? args.from : '0000-00-00';
  const to = args.to && args.to !== true ? args.to : '9999-99-99';
  const days = {};
  for (const file of String(args.energy).split(',')) Object.assign(days, JSON.parse(fs.readFileSync(file, 'utf8')).days);

  const result = {};
  const stats = { daysWithWindows: 0, windows: 0, unclearHours: 0, daysWithNoEvidence: 0 };
  for (const date of Object.keys(days).sort()) {
    if (date < from || date > to) continue;
    const period = periods.find((p) => p.from <= date && date <= p.to);
    if (!period) continue;
    const spread = period.dayPence - period.nightPence;
    const byHour = new Map(days[date].map((h) => [h.hour, h]));
    // Decision per hour: 'whole', 'partial', 'none' or 'unknown'.
    const decision = new Array(24).fill('unknown');
    const share = new Array(24).fill(null);
    for (let hour = 0; hour < 24; hour++) {
      const h = byHour.get(hour);
      if (!h || h.gridKwh < MIN_GRID_KWH || !(h.importCostPence > 0) || (h.exportCostPence || 0) > 0.5) continue;
      // Hours 23 and 5 hold half night and half day, and the battery's night charge draws far more in the night half, so the energy-weighted price
      // always looks like night: they say nothing about a dispatch (seen: a false "05:30-06:00" window on every morning of 20 Oct - 23 Nov).
      if (hour === 23 || hour === 5) continue;
      const nightHalves = plainNightHalves(hour);
      const freeHalves = nightHalves.filter((n) => !n).length;
      if (freeHalves === 0) continue; // the whole hour is night already: no information
      const implied = h.importCostPence / h.gridKwh;
      // Share of the hour's energy billed at night, then the share beyond what the plain pattern gives.
      const observed = Math.min(1, Math.max(0, (period.dayPence - implied) / spread));
      const plain = nightHalves.filter((n) => n).length / 2;
      const beyond = (observed - plain) / (freeHalves / 2); // 0..1 of the free (day-priced) part of the hour
      share[hour] = beyond;
      decision[hour] = beyond >= WHOLE ? 'whole' : beyond >= PARTIAL ? 'partial' : 'none';
    }
    // Windows: [startMinute, endMinute) built from whole hours (an hour 23 or 5 only covers its free half).
    const windows = [];
    const freeRange = (hour) => {
      const [a, b] = plainNightHalves(hour);
      if (hour === 23) return [23 * 60, 23 * 60 + 30];
      if (hour === 5) return [5 * 60 + 30, 6 * 60];
      return a || b ? null : [hour * 60, hour * 60 + 60];
    };
    for (let hour = 0; hour < 24; hour++) {
      if (decision[hour] !== 'whole') continue;
      const r = freeRange(hour);
      if (r) windows.push([r[0], r[1]]);
    }
    windows.sort((x, y) => x[0] - y[0]);
    const merged = [];
    for (const w of windows) {
      const last = merged[merged.length - 1];
      if (last && w[0] <= last[1]) last[1] = Math.max(last[1], w[1]); else merged.push([...w]);
    }
    // Partial hours next to a window extend it by half an hour; others are unclear and left out.
    for (let hour = 0; hour < 24; hour++) {
      if (decision[hour] !== 'partial') continue;
      const r = freeRange(hour);
      if (!r) continue;
      const before = merged.find((w) => w[1] === r[0]);
      const after = merged.find((w) => w[0] === r[1]);
      if (before && !after) before[1] = r[0] + 30;
      else if (after && !before) after[0] = r[1] - 30;
      else stats.unclearHours++;
    }
    const finalWindows = merged.filter((w) => w[1] > w[0]);
    if (decision.every((d) => d === 'unknown')) stats.daysWithNoEvidence++;
    if (finalWindows.length) {
      result[date] = finalWindows;
      stats.daysWithWindows++;
      stats.windows += finalWindows.length;
    }
  }
  if (args.out && args.out !== true) fs.writeFileSync(String(args.out), JSON.stringify(result, null, 1));
  const clock = (m) => `${String(Math.floor(m / 60)).padStart(2, '0')}:${String(m % 60).padStart(2, '0')}`;
  for (const [date, w] of Object.entries(result)) console.log(date, w.map(([s, e]) => `${clock(s)}-${clock(e)}`).join(', '));
  console.log(JSON.stringify(stats));
}

main();
