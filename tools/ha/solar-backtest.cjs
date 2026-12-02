// Backtest of next-day solar and house-use forecasts against what really happened (owner, 2026-12-01).
// Read-only. For each day D it builds the models from the days before D only and predicts D from the weather forecast
// as it stood the day before (Open-Meteo "previous runs", the day-ahead forecast), then scores them against the
// house's own hourly solar and use from the Functions energy history.
//
//   node tools/ha/solar-backtest.cjs [--house 1234567] [--from 2026-03-01] [--to 2026-11-30] [--out file.json]
//                                    [--dash dir] [--cache file | --no-cache] [--offline]
//
// Its raw inputs are kept in analysis/battery/history.json, so a second run fetches only new days. The location comes
// from HA zone.home and is sent only to Open-Meteo; it is never printed or stored. Hours are local (Europe/London),
// like the energy history.
const fs = require('fs');
const path = require('path');
const { rest, parseArgs, run } = require('./lib/ha.cjs');

const API = 'https://homeassistant-prod-functions.azurewebsites.net/api';
const TZ = 'Europe/London';
const WINDOW = 7;           // days of history each model uses
const DECAY = 0.8;          // yesterday weighs 1, the day before 0.8, then 0.64, ...
const LONG_WINDOW = 14;
const DEFAULT_CACHE = path.resolve(__dirname, '..', '..', 'analysis', 'battery', 'history.json');

function readHouseId() {
  const file = path.resolve(__dirname, '..', '..', 'Backend', 'App', 'appsettings.secrets.development.json');
  const match = fs.existsSync(file) ? fs.readFileSync(file, 'utf8').match(/"HouseId"\s*:\s*"([^"]+)"/) : null;
  return match ? match[1] : null;
}

const addDays = (date, n) => {
  const d = new Date(`${date}T12:00:00Z`);
  d.setUTCDate(d.getUTCDate() + n);
  return d.toISOString().slice(0, 10);
};

async function getJson(url) {
  for (let attempt = 0; attempt < 3; attempt++) {
    const res = await fetch(url);
    if (res.ok) return res.json();
    if (res.status < 500) throw new Error(`${res.status} from ${url.split('?')[0]}`);
  }
  throw new Error(`failed: ${url.split('?')[0]}`);
}

async function energyHistory(house, dates) {
  const out = {};
  const queue = [...dates];
  await Promise.all(Array.from({ length: 6 }, async () => {
    while (queue.length) {
      const date = queue.shift();
      const j = await getJson(`${API}/energy-history?houseId=${house}&date=${date}`);
      const solar = Array(24).fill(null);
      const use = Array(24).fill(null);
      for (const p of j.points || []) {
        solar[p.hour] = p.solarKwh;
        use[p.hour] = p.houseKwh;
      }
      out[date] = { solar, use };
    }
  }));
  return out;
}

async function weather(lat, lon, from, to) {
  const vars = 'shortwave_radiation,shortwave_radiation_previous_day1,cloud_cover,cloud_cover_previous_day1';
  const j = await getJson(`https://previous-runs-api.open-meteo.com/v1/forecast?latitude=${lat}&longitude=${lon}` +
    `&hourly=${vars}&start_date=${from}&end_date=${to}&timezone=${encodeURIComponent(TZ)}`);
  const out = {};
  j.hourly.time.forEach((t, i) => {
    const date = t.slice(0, 10);
    const hour = Number(t.slice(11, 13));
    out[date] ??= { rad: Array(24).fill(null), radFc: Array(24).fill(null), cloud: Array(24).fill(null), cloudFc: Array(24).fill(null) };
    out[date].rad[hour] = j.hourly.shortwave_radiation[i];
    out[date].radFc[hour] = j.hourly.shortwave_radiation_previous_day1[i];
    out[date].cloud[hour] = j.hourly.cloud_cover[i];
    out[date].cloudFc[hour] = j.hourly.cloud_cover_previous_day1[i];
  });
  return out;
}

const complete = (day) => day && day.solar.every((v) => v !== null) && day.use.every((v) => v !== null);

// The days before D with data, newest first, with their weights.
function history(energy, date, window) {
  const days = [];
  for (let k = 1; k <= window + 10 && days.length < window; k++) {
    const d = addDays(date, -k);
    if (complete(energy[d])) days.push({ date: d, weight: Math.pow(DECAY, days.length) });
  }
  return days;
}

const weightedAvg = (days, pick) => {
  let sum = 0;
  let w = 0;
  for (const d of days) {
    const v = pick(d);
    if (v === null || v === undefined) continue;
    sum += v * d.weight;
    w += d.weight;
  }
  return w > 0 ? sum / w : null;
};

// Kasten & Czeplak: share of clear-sky radiation left at a given cloud cover.
const cloudFactor = (c) => 1 - 0.75 * Math.pow(c / 100, 3.4);

function predictSolar(energy, wx, date) {
  const days = history(energy, date, WINDOW);
  const longDays = history(energy, date, LONG_WINDOW);
  if (days.length < 3 || !wx[date]) return null;
  const best = Array.from({ length: 24 }, (_, h) => Math.max(0, ...longDays.map((d) => energy[d.date].solar[h])));
  const models = { baseline: [], radiation: [], radiationLong: [], cloud: [], perfect: [] };
  for (let h = 0; h < 24; h++) {
    const base = weightedAvg(days, (d) => energy[d.date].solar[h]);
    models.baseline.push(base);

    // Solar per unit of radiation at this hour over the window (orientation, shading and sun angle all included),
    // times the radiation forecast for D. A dark hour has no ratio to speak of: keep the baseline.
    const ratio = (window, radToday) => {
      const s = weightedAvg(window, (d) => energy[d.date].solar[h]);
      const r = weightedAvg(window, (d) => wx[d.date]?.rad[h]);
      if (r === null || r < 15 || radToday === null) return base;
      return Math.min(best[h] * 1.1 + 0.05, s / r * radToday);
    };
    models.radiation.push(ratio(days, wx[date].radFc[h]));
    models.radiationLong.push(ratio(longDays, wx[date].radFc[h]));
    models.perfect.push(ratio(days, wx[date].rad[h]));

    // The best hour lately is roughly a clear sky; scale it by the forecast cloud.
    const c = wx[date].cloudFc[h];
    models.cloud.push(c === null ? base : best[h] * cloudFactor(c));
  }
  return models;
}

// The stored "house" figure includes the car, whose 6-7 kW sessions (~39 kWh a time) swamp the house's own use and
// are planned by Octopus, not by us. The energy history holds no car figure, so here an hour over 3 kWh is taken to be
// the car and counted as an ordinary 0.6 kWh hour. The app subtracts the charger's own power instead.
const CAR_HOUR_KWH = 3;
const exCar = (v) => (v > CAR_HOUR_KWH ? 0.6 : v);

function predictUse(energy, date, withoutCar) {
  const days = history(energy, date, WINDOW);
  if (days.length < 3) return null;
  return Array.from({ length: 24 }, (_, h) => weightedAvg(days, (d) => {
    const v = energy[d.date].use[h];
    return withoutCar ? exCar(v) : v;
  }));
}

const sum = (a) => a.reduce((s, v) => s + (v || 0), 0);
const r2 = (v) => (v === null || v === undefined ? null : Math.round(v * 100) / 100);

// --dash <dir>: the results as {rows, meta} JSON files for the backtest dashboard, each carrying this script's text.
function writeDashboardFiles(dir, result, from, to) {
  fs.mkdirSync(dir, { recursive: true });
  const meta = [
    { label: 'solar-backtest.cjs', value: fs.readFileSync(__filename, 'utf8'), type: 'code', lang: 'javascript' },
    { label: 'Input', value: `Hourly solar and house kWh from the Functions energy history; Open-Meteo day-ahead forecasts (previous runs); ${from} to ${to}` },
  ];
  const write = (name, rows) => fs.writeFileSync(path.join(dir, `${name}.json`), JSON.stringify({ rows, meta }));
  const labels = {
    baseline: 'Last week only', radiation: 'Last week + radiation forecast', radiationLong: 'Two weeks + radiation forecast',
    cloud: 'Best recent hour × cloud forecast', perfect: 'With perfect weather foresight',
  };
  write('scores', Object.entries(result.overall).map(([model, s]) => ({
    model, label: labels[model], dailyErrorKwh: r2(s.dailyMaeKwh), hourlyErrorKwh: r2(s.hourlyMaeKwh), biasKwh: r2(s.biasKwh),
  })));
  write('monthly', Object.entries(result.byMonth).map(([month, v]) => ({
    month, days: v.days, solarPerDay: r2(v.solarPerDay),
    baseline: r2(v.models.baseline.dailyMaeKwh), radiation: r2(v.models.radiation.dailyMaeKwh),
    cloud: r2(v.models.cloud.dailyMaeKwh), perfect: r2(v.models.perfect.dailyMaeKwh),
    usePerDay: r2(v.useExCarPerDay), useError: r2(v.useExCarDailyMaeKwh),
  })));
  write('daily', result.rows.map((r) => ({
    date: r.date, actual: r2(r.solarActual), baseline: r2(r.solar_baseline), radiation: r2(r.solar_radiation),
    cloud: r2(r.solar_cloud), perfect: r2(r.solar_perfect), cloudForecast: r2(r.cloudForecastDaytime),
    useActual: r2(r.useActualExCar), usePredicted: r2(r.usePredictedExCar),
  })));

  // Three days worth looking at hour by hour: where the forecast helped most, where it missed most, and a recent one.
  const gain = (r) => Math.abs(r.solar_baseline - r.solarActual) - Math.abs(r.solar_radiation - r.solarActual);
  const miss = (r) => Math.abs(r.solar_radiation - r.solarActual);
  const pick = (score) => [...result.rows].sort((a, b) => score(b) - score(a))[0].date;
  const recent = [...result.rows].reverse().find((r) => r.solarActual > 3)?.date || result.rows[result.rows.length - 1].date;
  const examples = [
    { date: pick(gain), label: 'Forecast helped most' },
    { date: pick(miss), label: 'Forecast missed most' },
    { date: recent, label: 'A recent day' },
  ];
  const rows = [];
  for (const ex of examples) {
    const h = result.hourly[ex.date];
    for (let hour = 0; hour < 24; hour++) {
      rows.push({
        day: ex.date, label: ex.label, hour, actual: r2(h.solarActual[hour]), radiation: r2(h.solar.radiation[hour]),
        baseline: r2(h.solar.baseline[hour]), cloudForecast: h.cloudFc?.[hour] ?? null,
      });
    }
  }
  write('examples', rows);
}

run(async () => {
  const args = parseArgs();
  const house = args.house && args.house !== true ? String(args.house) : readHouseId();
  if (!house) throw new Error('No house ID: pass --house');
  const from = args.from && args.from !== true ? args.from : '2026-03-01';
  const yesterday = new Date(Date.now() - 86400000).toISOString().slice(0, 10);
  const to = args.to && args.to !== true ? args.to : yesterday;

  const dates = [];
  for (let d = addDays(from, -LONG_WINDOW); d <= to; d = addDays(d, 1)) dates.push(d);

  // The raw inputs are kept in analysis/battery/history.json (committed, owner 2026-12-02) so experiments need no
  // network: only days missing from it, and the last two (which may have been read before they were complete), are
  // fetched. --no-cache reads everything afresh and leaves the file alone.
  const cachePath = args.cache && args.cache !== true ? args.cache : DEFAULT_CACHE;
  const useCache = !args['no-cache'];
  const cache = useCache && fs.existsSync(cachePath) ? JSON.parse(fs.readFileSync(cachePath, 'utf8')) : { energy: {}, weather: {} };
  const today = new Date().toISOString().slice(0, 10);
  const fresh = (d) => d < addDays(today, -2);
  // --offline: the history file only, no network at all.
  const offline = !!args.offline;
  const needEnergy = offline ? [] : dates.filter((d) => !(cache.energy[d] && complete(cache.energy[d]) && fresh(d)));
  const needWeather = offline ? [] : dates.filter((d) => !(cache.weather[d] && cache.weather[d].radFc.every((v) => v !== null) && fresh(d)));
  console.error(`${dates.length} days: fetching ${needEnergy.length} of energy history and ${needWeather.length} of weather`);

  if (needEnergy.length > 0) {
    Object.assign(cache.energy, await energyHistory(house, needEnergy));
  }

  if (needWeather.length > 0) {
    const zone = await rest('GET', '/states/zone.home');
    const lat = Number(zone.attributes.latitude).toFixed(2);
    const lon = Number(zone.attributes.longitude).toFixed(2);
    if (!Number(lat) && !Number(lon)) throw new Error('zone.home has no location: no weather to test against');
    Object.assign(cache.weather, await weather(lat, lon, needWeather[0], needWeather[needWeather.length - 1]));
  }

  if (useCache && (needEnergy.length > 0 || needWeather.length > 0)) {
    // One day per line, so a commit's diff shows just the days added.
    const section = (o) => Object.keys(o).sort().map((k) => `    ${JSON.stringify(k)}: ${JSON.stringify(o[k])}`).join(',\n');
    const about = 'Hourly solar and house use (kWh, car included, local hours) from the Functions energy history, and Open-Meteo ' +
      'sunlight (W/m²) and cloud cover (%) for the house: rad/cloud as observed (latest run), radFc/cloudFc as forecast the day before. ' +
      'Written by tools/ha/solar-backtest.cjs; no location is stored.';
    fs.mkdirSync(path.dirname(cachePath), { recursive: true });
    fs.writeFileSync(cachePath,
      `{\n  "about": ${JSON.stringify(about)},\n  "energy": {\n${section(cache.energy)}\n  },\n  "weather": {\n${section(cache.weather)}\n  }\n}\n`);
  }

  const energy = cache.energy;
  const wx = cache.weather;

  const rows = [];
  const hourly = {};
  for (let d = from; d <= to; d = addDays(d, 1)) {
    if (!complete(energy[d])) continue;
    const solar = predictSolar(energy, wx, d);
    const use = predictUse(energy, d, false);
    const useExCar = predictUse(energy, d, true);
    if (!solar || !use) continue;
    const actual = energy[d];
    const actualExCar = actual.use.map(exCar);
    const row = { date: d, solarActual: sum(actual.solar), useActual: sum(actual.use), usePredicted: sum(use),
      useActualExCar: sum(actualExCar), usePredictedExCar: sum(useExCar),
      useHourlyAbsErrExCar: useExCar.reduce((s, v, h) => s + Math.abs(v - actualExCar[h]), 0) };
    for (const [name, values] of Object.entries(solar)) {
      row[`solar_${name}`] = sum(values);
      row[`solarHourlyAbsErr_${name}`] = values.reduce((s, v, h) => s + Math.abs((v || 0) - actual.solar[h]), 0);
    }
    row.useHourlyAbsErr = use.reduce((s, v, h) => s + Math.abs((v || 0) - actual.use[h]), 0);
    row.cloudForecastDaytime = (() => {
      const c = wx[d]?.cloudFc.slice(9, 17).filter((v) => v !== null) || [];
      return c.length ? sum(c) / c.length : null;
    })();
    rows.push(row);
    hourly[d] = { solarActual: actual.solar, useActual: actual.use, usePredicted: use, useActualExCar: actualExCar, usePredictedExCar: useExCar, solar, cloudFc: wx[d]?.cloudFc, cloud: wx[d]?.cloud, radFc: wx[d]?.radFc, rad: wx[d]?.rad };
  }

  const models = ['baseline', 'radiation', 'radiationLong', 'cloud', 'perfect'];
  const score = (subset) => Object.fromEntries(models.map((m) => [m, {
    dailyMaeKwh: sum(subset.map((r) => Math.abs(r[`solar_${m}`] - r.solarActual))) / subset.length,
    hourlyMaeKwh: sum(subset.map((r) => r[`solarHourlyAbsErr_${m}`])) / subset.length / 24,
    biasKwh: sum(subset.map((r) => r[`solar_${m}`] - r.solarActual)) / subset.length,
  }]));
  const months = [...new Set(rows.map((r) => r.date.slice(0, 7)))];
  const result = {
    house: 'redacted', from, to, days: rows.length,
    overall: score(rows),
    byMonth: Object.fromEntries(months.map((m) => {
      const subset = rows.filter((r) => r.date.startsWith(m));
      return [m, { days: subset.length, solarPerDay: sum(subset.map((r) => r.solarActual)) / subset.length, models: score(subset),
        useDailyMaeKwh: sum(subset.map((r) => Math.abs(r.usePredicted - r.useActual))) / subset.length,
        useHourlyMaeKwh: sum(subset.map((r) => r.useHourlyAbsErr)) / subset.length / 24,
        usePerDay: sum(subset.map((r) => r.useActual)) / subset.length,
        useExCarPerDay: sum(subset.map((r) => r.useActualExCar)) / subset.length,
        useExCarDailyMaeKwh: sum(subset.map((r) => Math.abs(r.usePredictedExCar - r.useActualExCar))) / subset.length,
        useExCarHourlyMaeKwh: sum(subset.map((r) => r.useHourlyAbsErrExCar)) / subset.length / 24 }];
    })),
    rows,
    hourly,
  };

  const out = args.out && args.out !== true ? args.out : null;
  if (out) fs.writeFileSync(out, JSON.stringify(result));
  const dashDir = args.dash && args.dash !== true ? args.dash : null;
  if (dashDir) writeDashboardFiles(dashDir, result, from, to);
  console.log(`${rows.length} days scored, ${from} to ${to}`);
  for (const m of models) {
    const s = result.overall[m];
    console.log(`  ${m.padEnd(14)} daily error ${s.dailyMaeKwh.toFixed(2)} kWh, hourly ${s.hourlyMaeKwh.toFixed(3)} kWh, bias ${s.biasKwh.toFixed(2)}`);
  }
  for (const [m, v] of Object.entries(result.byMonth)) {
    console.log(`  ${m}: ${v.days} d, solar ${v.solarPerDay.toFixed(1)}/d, base ${v.models.baseline.dailyMaeKwh.toFixed(1)}, rad ${v.models.radiation.dailyMaeKwh.toFixed(1)}, ` +
      `cloud ${v.models.cloud.dailyMaeKwh.toFixed(1)}, perfect ${v.models.perfect.dailyMaeKwh.toFixed(1)} | use ${v.usePerDay.toFixed(1)}/d err ${v.useDailyMaeKwh.toFixed(1)}`);
  }
});
