// Rebuilds a house's stored battery price slots (the Functions app's `battery-pricing`) for past days from Octopus's PUBLIC rate API
// (written 2026-12-03). Built to repair what the old month price backfill did (HOME-ASSISTANT.md gotcha 55): it posted every day it had
// no history for as ONE flat price, so a stored day with a single point is the damage's signature. Dry run unless you say otherwise.
//
//   node tools/ha/pricing-repair.cjs --clear --from 2026-12-06 --to 2026-12-31 [--apply --i-mean-production]   (clears flat FUTURE days, see below)
//   node tools/ha/pricing-repair.cjs --from 2026-11-01 --to 2026-11-22 [--house <id>] [--import-tariff E-1R-IOG-SMB-FIX-12M-26-10-01-F]
//                                    [--export-tariff E-1R-OUTGOING-VAR-24-10-26-F] [--all] [--apply --i-mean-production]
//
// - Tariff codes default to the `tariff_code` attribute of Home Assistant's Octopus rate events (needs the HA token, like the other
//   scripts); pass both to avoid HA, which is the way to repair a house whose Home Assistant you cannot reach. The tariff you give applies
//   to EVERY day in the range: a range that spans a tariff change needs one run per tariff. A day before the tariff's first rate is skipped.
// - Four-rate EV tariffs (Intelligent Octopus Go, IOG-SMB-*) publish only an open-ended day and night rate; the night rate is applied
//   23:30-05:30 local, as `FourRateTariff` in the app does. Other tariffs are read from `standard-unit-rates`.
// - What it can NOT restore: smart-charge dispatch dips. A day the sensor recorded with a 7.6p dispatch window in the middle of the day is
//   rebuilt as the plain day/night pattern. A day that was already stored correctly is therefore left alone unless `--all`: by default only
//   a day with 0 or 1 stored points is rebuilt.
// - Never prints the house ID. `--apply` writes (one POST per day, which replaces that day and tells open pages); it also needs
//   `--i-mean-production`. Days from today on are never written.
// - To trust it, run it first over days that are stored correctly (it must say "same" for each): see HOME-ASSISTANT.md gotcha 55.
const fs = require('fs');
const path = require('path');

const API = 'https://homeassistant-prod-functions.azurewebsites.net/api';
const OCTOPUS = 'https://api.octopus.energy/v1';

function parseArgs(argv) {
  const out = {};
  for (let i = 0; i < argv.length; i++) {
    if (argv[i].startsWith('--')) out[argv[i].slice(2)] = argv[i + 1] && !argv[i + 1].startsWith('--') ? argv[++i] : true;
  }
  return out;
}

function readHouseId() {
  if (process.env.HOUSE_ID) return process.env.HOUSE_ID; // for a checkout with no secrets file, e.g. a worktree
  const file = path.resolve(__dirname, '..', '..', 'Backend', 'App', 'appsettings.secrets.development.json');
  const match = fs.existsSync(file) ? fs.readFileSync(file, 'utf8').match(/"HouseId"\s*:\s*"([^"]+)"/) : null;
  return match ? match[1] : null;
}

async function getJson(url) {
  // Octopus's public API answers 410/429/5xx for a request that works a moment later (HOME-ASSISTANT.md gotcha 46).
  for (let attempt = 0; attempt < 5; attempt++) {
    const res = await fetch(url);
    if (res.ok) return res.json();
    if (res.status === 404) return null;
    await new Promise((r) => setTimeout(r, 400 * (attempt + 1)));
  }
  throw new Error(`failed: ${url.split('?')[0]}`);
}

async function pagedRates(product, tariff, kind, fromIso, toIso) {
  let url = `${OCTOPUS}/products/${product}/electricity-tariffs/${tariff}/${kind}/?period_from=${fromIso}&period_to=${toIso}&page_size=1500`;
  const results = [];
  while (url) {
    const j = await getJson(url);
    if (!j) return results;
    results.push(...j.results);
    url = j.next;
  }
  return results.map((r) => ({
    from: r.valid_from ? Date.parse(r.valid_from) : -Infinity,
    to: r.valid_to ? Date.parse(r.valid_to) : Infinity,
    pence: r.value_inc_vat,
  }));
}

// Europe/London: UTC+1 from 01:00 UTC on the last Sunday of March to 01:00 UTC on the last Sunday of October.
function lastSundayUtc(year, month) {
  const d = new Date(Date.UTC(year, month + 1, 0, 1, 0, 0));
  d.setUTCDate(d.getUTCDate() - d.getUTCDay());
  return d.getTime();
}
function londonOffsetMs(utcMs) {
  const y = new Date(utcMs).getUTCFullYear();
  return utcMs >= lastSundayUtc(y, 2) && utcMs < lastSundayUtc(y, 9) ? 3600000 : 0;
}
function londonMidnightUtc(dateStr) {
  const [y, m, d] = dateStr.split('-').map(Number);
  const asUtc = Date.UTC(y, m - 1, d);
  return asUtc - londonOffsetMs(asUtc - 3600000);
}

function rateAt(rates, ms) {
  const r = rates.find((x) => x.from <= ms && x.to > ms);
  return r ? r.pence : null;
}

// A four-rate tariff's rate at an instant: night 23:30-05:30 London, else day.
function fourRateAt(day, night, ms) {
  const wall = new Date(ms + londonOffsetMs(ms));
  const minute = wall.getUTCHours() * 60 + wall.getUTCMinutes();
  return rateAt(minute >= 23 * 60 + 30 || minute < 5 * 60 + 30 ? night : day, ms);
}

async function tariffSource(code, allowFourRate, fromIso, toIso) {
  const product = code.split('-').slice(2, -1).join('-');
  const standard = await pagedRates(product, code, 'standard-unit-rates', fromIso, toIso);
  if (standard.length > 0 || !allowFourRate) return { at: (ms) => rateAt(standard, ms), first: Math.min(...standard.map((r) => r.from), Infinity) };
  const day = await pagedRates(product, code, 'day-unit-rates', fromIso, toIso);
  const night = await pagedRates(product, code, 'night-unit-rates', fromIso, toIso);
  if (!day.length || !night.length) return { at: () => null, first: Infinity };
  return { at: (ms) => fourRateAt(day, night, ms), first: Math.max(Math.min(...day.map((r) => r.from)), Math.min(...night.map((r) => r.from))) };
}

// The slots the app would store for a day: minute 0, then a slot at each wall-clock minute either price changes; null where unknown.
// `dips` are [startMinute, endMinute) windows of the day (local wall clock) in which the house was billed at the night rate because a
// smart-charge dispatch was running; public rates cannot know them, so they come from `--dips` (inferred, see tools/ha/dispatch-infer.cjs).
function buildDay(dateStr, imp, exp, dips = []) {
  const startUtc = londonMidnightUtc(dateStr);
  const slots = [];
  let prevI = null;
  let prevE = null;
  const nightPence = dips.length ? imp.at(startUtc + 2 * 3600000) : null; // 02:00 is inside every night window
  for (let t = startUtc; t < startUtc + 24 * 3600000 + 3600000; t += 60000) {
    const wallMinute = Math.round((t + londonOffsetMs(t) - (startUtc + londonOffsetMs(startUtc))) / 60000);
    if (wallMinute >= 1440) break;
    let i = imp.at(t);
    if (i !== null && nightPence !== null && dips.some(([s, e]) => wallMinute >= s && wallMinute < e)) i = Math.min(i, nightPence);
    let e = exp.at(t);
    if (i === null || e === null) return null; // not priced throughout: leave the day alone
    i = Math.round(i * 100000) / 100000;
    e = Math.round(e * 100000) / 100000;
    if (slots.length === 0 || ((i !== prevI || e !== prevE) && wallMinute > slots[slots.length - 1].TimeMinutes)) slots.push({ TimeMinutes: wallMinute, ImportPrice: i, ExportPrice: e });
    prevI = i;
    prevE = e;
  }
  return slots;
}

// A stored day's price at each minute of the day (the price of the latest point at or before it), from API points ({ timeMinutes, importPrice, exportPrice })
// or from built slots ({ TimeMinutes, ... }).
function perMinute(points, importKey, exportKey, timeKey) {
  const sorted = [...points].sort((a, b) => a[timeKey] - b[timeKey]);
  const imp = new Array(1440);
  const exp = new Array(1440);
  let k = -1;
  for (let m = 0; m < 1440; m++) {
    while (k + 1 < sorted.length && sorted[k + 1][timeKey] <= m) k++;
    imp[m] = k >= 0 ? sorted[k][importKey] : sorted[0][importKey];
    exp[m] = k >= 0 ? sorted[k][exportKey] : sorted[0][exportKey];
  }
  return { imp, exp };
}

// Keeps what is real in a stored day and repairs only what cannot be: at each minute the stored import price stands if it is the public price or
// a dispatch dip (the day's cheapest price where the public pattern is dearer); otherwise the public price replaces it (a night window the old
// backfill lost, a first day cut short). A stored export of 0 or less is replaced by the public export price; any other stored export stands.
// Never removes a point of the stored day that is real; the result is the stored day with the wrong minutes corrected.
function mergeDay(stored, plain) {
  const s = perMinute(stored, 'importPrice', 'exportPrice', 'timeMinutes');
  const p = perMinute(plain, 'ImportPrice', 'ExportPrice', 'TimeMinutes');
  const cheapest = Math.min(...p.imp);
  const slots = [];
  let prevI = null;
  let prevE = null;
  for (let m = 0; m < 1440; m++) {
    const isPublic = Math.abs(s.imp[m] - p.imp[m]) < 0.01;
    const isDip = Math.abs(s.imp[m] - cheapest) < 0.01 && p.imp[m] > cheapest + 0.01;
    const keep = isPublic || isDip;
    const i = Math.round((keep ? s.imp[m] : p.imp[m]) * 100000) / 100000;
    // Where the import minute is being corrected the stored export belongs to the same wrong stretch (Flux's export windows follow its import windows).
    const e = Math.round((keep && s.exp[m] > 0 ? s.exp[m] : p.exp[m]) * 100000) / 100000;
    if (slots.length === 0 || i !== prevI || e !== prevE) slots.push({ TimeMinutes: m, ImportPrice: i, ExportPrice: e });
    prevI = i;
    prevE = e;
  }
  return slots;
}

function describe(points, imp = 'importPrice', exp = 'exportPrice') {
  return points.map((p) => `${p.timeMinutes ?? p.TimeMinutes}:${(+p[imp]).toFixed(2)}/${(+p[exp]).toFixed(2)}`).join(' ');
}

async function main() {
  const args = parseArgs(process.argv.slice(2));
  const from = args.from && args.from !== true ? args.from : null;
  const to = args.to && args.to !== true ? args.to : from;
  if (!/^\d{4}-\d{2}-\d{2}$/.test(from || '') || !/^\d{4}-\d{2}-\d{2}$/.test(to || '')) {
    throw new Error('Usage: node tools/ha/pricing-repair.cjs --from yyyy-mm-dd --to yyyy-mm-dd [--house id] [--import-tariff code --export-tariff code] [--all] [--apply --i-mean-production]');
  }
  const apply = args.apply === true;
  if (apply && args['i-mean-production'] !== true) throw new Error('--apply needs --i-mean-production: this writes the production Functions app');
  const house = args.house && args.house !== true ? String(args.house) : readHouseId();
  if (!house) throw new Error('No house ID: pass --house');

  if (args.clear === true) {
    // Days after the hourly push's reach (today + 2) stored as one flat point (what the old backfill wrote for the rest of the month): the page reads a stored day as
    // real, so these hide the "assumed" pattern. Posting an empty list clears the day; the hourly push rewrites today, tomorrow and the day after.
    // The hourly push (ElectricityRatePushService) rewrites every day from today to now + 48 h, so today and the next two days.
    const ownedUntil = new Date(Date.now() + londonOffsetMs(Date.now()) + 2 * 86400000).toISOString().slice(0, 10);
    let cleared = 0;
    for (let d = new Date(from + 'T00:00:00Z'); d <= new Date(to + 'T00:00:00Z'); d.setUTCDate(d.getUTCDate() + 1)) {
      const date = d.toISOString().slice(0, 10);
      if (date <= ownedUntil) { console.log(date, 'skipped: today and the next two days belong to the hourly push'); continue; }
      const stored = (await getJson(`${API}/battery-pricing?houseId=${encodeURIComponent(house)}&date=${date}`))?.points ?? [];
      if (stored.length !== 1) { console.log(date, `kept: ${stored.length} stored points`); continue; }
      console.log(date, apply ? 'CLEARING' : 'would clear', `[${describe(stored)}]`);
      cleared++;
      if (apply) {
        const res = await fetch(`${API}/battery-pricing?houseId=${encodeURIComponent(house)}&date=${date}`, {
          method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '[]',
        });
        if (!res.ok) throw new Error(`POST ${date} -> ${res.status}`);
      }
    }
    console.log(JSON.stringify({ cleared }));
    return;
  }

  // Tariff periods: either one tariff for the whole range (--import-tariff/--export-tariff), or --periods <file.json>, an array of
  // { from, to, import, export } with inclusive local dates, for a range that spans tariff changes (the account's agreements).
  let periods = null;
  if (args.periods && args.periods !== true) {
    periods = JSON.parse(fs.readFileSync(String(args.periods), 'utf8'));
  } else {
    let importTariff = args['import-tariff'] && args['import-tariff'] !== true ? String(args['import-tariff']) : null;
    let exportTariff = args['export-tariff'] && args['export-tariff'] !== true ? String(args['export-tariff']) : null;
    if (!importTariff || !exportTariff) {
      const { rest } = require('./lib/ha.cjs'); // needs the HA token; only when a tariff code was not given
      const states = await rest('GET', '/states');
      const events = states.filter((s) => s.entity_id.startsWith('event.octopus_energy_electricity_') && s.entity_id.endsWith('_current_day_rates'));
      importTariff ??= events.find((e) => !e.entity_id.includes('_export_'))?.attributes.tariff_code;
      exportTariff ??= events.find((e) => e.entity_id.includes('_export_'))?.attributes.tariff_code;
    }
    if (!importTariff || !exportTariff) throw new Error('Could not find the tariff codes: pass --import-tariff and --export-tariff');
    periods = [{ from, to, import: importTariff, export: exportTariff }];
  }
  // Dispatch dips: { "yyyy-mm-dd": [[startMinute, endMinute], ...] }, local wall clock; inferred, so reported as approximate.
  const dipsByDate = args.dips && args.dips !== true ? JSON.parse(fs.readFileSync(String(args.dips), 'utf8')) : {};
  console.log(`${periods.map((p) => `${p.from}..${p.to}: ${p.import} / ${p.export}`).join('; ')}; ${apply ? 'APPLY' : 'dry run'}${args.all ? ', all days' : ', only days stored with 0 or 1 point'}`);

  const rangeFrom = new Date(londonMidnightUtc(from) - 2 * 86400000).toISOString().replace(/\.\d+Z/, 'Z');
  const rangeTo = new Date(londonMidnightUtc(to) + 3 * 86400000).toISOString().replace(/\.\d+Z/, 'Z');
  const sourceCache = new Map();
  const sourcesFor = async (p) => {
    const key = `${p.import}|${p.export}|${p.exportPence ?? ''}`;
    // `exportPence` fixes the export price for a period, where the public record disagrees with what the house recorded (see the owner's February).
    if (!sourceCache.has(key)) {
      sourceCache.set(key, {
        imp: await tariffSource(p.import, true, rangeFrom, rangeTo),
        exp: p.exportPence != null ? { at: () => p.exportPence, first: -Infinity } : await tariffSource(p.export, false, rangeFrom, rangeTo),
      });
    }
    return sourceCache.get(key);
  };

  const todayLondon = new Date(Date.now() + londonOffsetMs(Date.now())).toISOString().slice(0, 10);
  const counts = { same: 0, rebuilt: 0, kept: 0, skipped: 0 };
  for (let d = new Date(from + 'T00:00:00Z'); d <= new Date(to + 'T00:00:00Z'); d.setUTCDate(d.getUTCDate() + 1)) {
    const date = d.toISOString().slice(0, 10);
    if (date >= todayLondon) { console.log(date, 'skipped: today or later is never written'); counts.skipped++; continue; }
    const period = periods.find((p) => p.from <= date && date <= p.to);
    if (!period) { console.log(date, 'skipped: no tariff period covers this day'); counts.skipped++; continue; }
    const { imp, exp } = await sourcesFor(period);
    const dips = dipsByDate[date] ?? [];
    const plain = buildDay(date, imp, exp);
    if (!plain) { console.log(date, 'skipped: the tariff has no rate for the whole day'); counts.skipped++; continue; }
    const stored = (await getJson(`${API}/battery-pricing?houseId=${encodeURIComponent(house)}&date=${date}`))?.points ?? [];
    // What to write. A day the old backfill flattened (0 or 1 stored point), or one with a price of 0 in it, tells us nothing, so it is rebuilt from the
    // public rates plus any inferred dips. Any other day keeps everything real in it: `mergeDay` changes only the minutes whose stored price cannot be
    // right, so a smart-charge dip the sensor recorded survives (owner, 2026-12-03: good historic data is never wiped). `--all` rebuilds regardless.
    const uninformative = stored.length <= 1 || stored.some((s) => !(s.importPrice > 0));
    const rebuilt = args.all || uninformative ? buildDay(date, imp, exp, dips) : mergeDay(stored, plain);
    const withDips = (args.all || uninformative) && dips.length > 0;
    const sameAsStored = stored.length === rebuilt.length
      && stored.every((s, i) => s.timeMinutes === rebuilt[i].TimeMinutes
        && Math.abs(s.importPrice - rebuilt[i].ImportPrice) < 0.01 && Math.abs(s.exportPrice - rebuilt[i].ExportPrice) < 0.01);
    if (sameAsStored) { console.log(date, 'same as stored'); counts.same++; continue; }
    console.log(date, apply ? 'WRITING' : 'would write', args.all || uninformative ? '(rebuilt)' : '(repaired: kept the stored dips)', withDips ? '(approximate: inferred dispatch window)' : '', `stored [${describe(stored)}] -> [${describe(rebuilt, 'ImportPrice', 'ExportPrice')}]`);
    counts.rebuilt++;
    if (apply) {
      const res = await fetch(`${API}/battery-pricing?houseId=${encodeURIComponent(house)}&date=${date}`, {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(rebuilt),
      });
      if (!res.ok) throw new Error(`POST ${date} -> ${res.status}`);
    }
  }
  console.log(JSON.stringify(counts));
}

main().catch((e) => { console.error(e.message); process.exit(1); });
