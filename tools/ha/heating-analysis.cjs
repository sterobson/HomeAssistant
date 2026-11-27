// Offline: reads only what heating-snapshot.cjs saved in analysis/heating/ (no Home Assistant needed), and answers
// "how is the boiler's flow temperature doing?" two ways:
//
//   1. DAILY: gas per day against how cold it was, so days and flow temperatures can be compared fairly.
//   2. WARM-UPS: how fast each room's radiators warmed it, with no electric heater on in that room.
//
//   node tools/ha/heating-analysis.cjs [--from 2026-11-17] [--to 2026-11-26] [--min 30] [--skip 15] [--episodes]
//                                      [--csv]   (also write analysis/heating/daily.csv and episodes.csv)
//
// DAILY, per UK local day:
//   gas        the owner's figure (analysis/heating/gas-daily-owner.json) or else HA's half-hours (about 0.4% lower).
//   heat gas   gas minus 9.4 kWh for hot water and cooking (August, no heating: 290 kWh / 31 days; owner). Winter hot
//              water probably takes a little more (colder mains water), so this slightly overstates heating.
//   off-gas    gas in half-hours with the relay off throughout: hot water and cooking only, a floor for that 9.4.
//   relay h    hours with switch.den_boiler_relay on. Relay on means the boiler may fire, not that it is firing: it
//              still cycles itself on its own flow temperature.
//   kW/relay h heat gas / relay hours: the boiler's average gas input while it was allowed to run.
//   out, in    mean outdoor temperature (weather.forecast_home: met.no's model for the house's location, not a sensor),
//              and the mean of the room thermometers (each time-weighted over the day, then averaged; the desk
//              thermometer is left out as it sits by a heater).
//   elec kWh   the four heater plugs' energy, from their power readings. It heats the house too, so a day with a lot of
//              it needs less gas.
//   gas/°C     heat gas / (in − out): kWh of gas per degree of inside-outside difference per day. This is the figure
//              to compare between flow temperatures: weather comes out of it, so if a lower flow temperature lets the
//              boiler condense more, it should fall. Expect it to move a few percent at most, against day-to-day noise
//              (wind, sun, doors, people, cooking), so compare a week or more at each setting, not single days.
//
// WARM-UPS: an episode is a stretch where, all at once,
//   - the relay is on;
//   - every radiator valve in the room is open: from its setpoint being at least 1.5 °C above the valve's own reading
//     (the app's rule since 2026-11-15, ValveOpenMargin) until it reads shut (setpoint below its reading);
//   - no electric heater in the same physical room has drawn over 50 W in the episode or the 15 minutes before it
//     (Bedroom 1's heater for Bedroom 1, Ruth's desk heater for the dining room, Ste's desk heater for the den, although
//     the desk has its own thermometer).
// The first --skip minutes (default 15) are dropped, as the radiator is still filling with hot water, and what is left
// must be at least --min minutes (default 30). The rate is a least-squares slope through the room thermometer's
// readings in that time (°C an hour). Rates depend on how cold the room was and on how many other radiators shared the
// boiler, so each episode records its start temperature, the outdoor temperature and the other valves open.
// The bathroom's towel rail has no valve, so its episodes are just the relay being on; showers warm that room, so read
// it with care. The hallway and kitchen have no radiator valves and are not included.
const fs = require('fs');
const path = require('path');
const { parseArgs, run } = require('./lib/ha.cjs');

const DIR = path.resolve(__dirname, '..', '..', 'analysis', 'heating');
const RAW = path.join(DIR, 'raw');
const MIN = 60 * 1000;
const HOUR = 60 * MIN;
const DHW_PER_DAY = 290 / 31;
const VALVE_OPEN_MARGIN = 1.5;
const HEATER_ON_WATTS = 50;
const HEATER_SETTLE = 15 * MIN;

const ROOMS = [
  { name: 'Bedroom 1', thermometer: 'sensor.bedroom_1_climate_temperature', valves: ['climate.bedroom_1_radiator_thermostat'], heaters: ['sensor.bedroom_1_plug_heater_power'] },
  { name: 'Bedroom 2', thermometer: 'sensor.bedroom_2_climate_temperature', valves: ['climate.bedroom_2_radiator_thermostat'], heaters: [] },
  { name: 'Bedroom 3', thermometer: 'sensor.bedroom_3_climate_temperature', valves: ['climate.bedroom_3_radiator_thermostat'], heaters: [] },
  { name: 'Dining room', thermometer: 'sensor.diningroom_temperature', valves: ['climate.dining_room_radiator_thermostat'], heaters: ['sensor.dining_room_plug_heater_power'] },
  { name: 'Living room', thermometer: 'sensor.livingroom_climate_temperature', valves: ['climate.living_room_radiator_thermostat'], heaters: [] },
  { name: 'Den', thermometer: 'sensor.den_climate_temperature', valves: ['climate.den_radiator_1_thermostat', 'climate.den_radiator_2_thermostat'], heaters: ['sensor.games_room_plug_heater_power'] },
  { name: 'Bathroom (towel rail)', thermometer: 'sensor.bathroom_temperature', valves: [], heaters: [] },
];
const INDOOR = ['sensor.bedroom_1_climate_temperature', 'sensor.bedroom_2_climate_temperature', 'sensor.bedroom_3_climate_temperature',
  'sensor.diningroom_temperature', 'sensor.livingroom_climate_temperature', 'sensor.den_climate_temperature',
  'sensor.kitchen_temperature_and_humidity_temperature', 'sensor.hallway_climate_temperature', 'sensor.bathroom_temperature'];
const HEATER_POWER = ['sensor.bedroom_1_plug_heater_power', 'sensor.dining_room_plug_heater_power', 'sensor.games_room_plug_heater_power', 'sensor.kitchen_plug_heater_power'];
const ALL_VALVES = ROOMS.flatMap((r) => r.valves);

const readJson = (file) => JSON.parse(fs.readFileSync(file, 'utf8'));
const ms = (iso) => new Date(iso).getTime();
const ukDay = (t) => new Date(t).toLocaleDateString('en-CA', { timeZone: 'Europe/London' });
const ukTime = (t) => new Date(t).toLocaleString('en-GB', { timeZone: 'Europe/London', day: '2-digit', month: 'short', hour: '2-digit', minute: '2-digit' });
const median = (xs) => { const s = [...xs].sort((a, b) => a - b); const n = s.length; return n ? (n % 2 ? s[(n - 1) / 2] : (s[n / 2 - 1] + s[n / 2]) / 2) : NaN; };
const quartile = (xs, q) => { const s = [...xs].sort((a, b) => a - b); return s.length ? s[Math.min(s.length - 1, Math.round(q * (s.length - 1)))] : NaN; };
const f = (x, d = 1) => (Number.isFinite(x) ? x.toFixed(d) : '-');

// [[t, value]] numeric series from a raw file; non-numeric states (unavailable) become null.
function numeric(id, pick) {
  const file = path.join(RAW, `${id}.json`);
  if (!fs.existsSync(file)) return [];
  return readJson(file).map((r) => { const v = pick ? pick(r) : Number(r[1]); return [ms(r[0]), Number.isFinite(v) ? v : null]; });
}
const valueAt = (series, t) => { let v = null; for (const [time, value] of series) { if (time > t) break; v = value; } return v; };
const firstTime = (series) => (series.length ? series[0][0] : Infinity);

// Time-weighted mean of a step series over [a, b), ignoring nulls and time before the first reading.
function meanOver(series, a, b) {
  let sum = 0, weight = 0;
  for (let i = 0; i < series.length; i++) {
    const [t, v] = series[i];
    const next = i + 1 < series.length ? series[i + 1][0] : b;
    const lo = Math.max(t, a), hi = Math.min(next, b);
    if (hi > lo && v !== null) { sum += v * (hi - lo); weight += hi - lo; }
  }
  return weight ? sum / weight : NaN;
}
// Intervals [a, b) where predicate(value) holds, from a step series, ending at `end`.
function intervals(series, predicate, end) {
  const out = [];
  let open = null;
  for (const [t, v] of series) {
    const on = v !== null && predicate(v);
    if (on && open === null) open = t;
    if (!on && open !== null) { out.push([open, t]); open = null; }
  }
  if (open !== null) out.push([open, end]);
  return out;
}
function intersect(a, b) {
  const out = [];
  let i = 0, j = 0;
  while (i < a.length && j < b.length) {
    const lo = Math.max(a[i][0], b[j][0]), hi = Math.min(a[i][1], b[j][1]);
    if (hi > lo) out.push([lo, hi]);
    if (a[i][1] < b[j][1]) i++; else j++;
  }
  return out;
}
const overlaps = (list, a, b) => list.some(([x, y]) => x < b && y > a);
const hoursIn = (list, a, b) => list.reduce((s, [x, y]) => s + Math.max(0, Math.min(y, b) - Math.max(x, a)), 0) / HOUR;

// A valve's open state at each recorded change: 1 open, 0 shut, null unknown. "In between" (setpoint within 1.5 of
// the valve's own reading but not below it) keeps whatever the valve last clearly was. A valve the app opened at its own
// reading + 5 drops into that band for a minute or so as its sensor warms, until the app re-sends (measured 2026-11-27:
// 108 such dips over 9 days, median 1 minute, and only once did one end in "shut"). Counting the band as "not open"
// cut warm-ups into pieces too short to use.
function valveSeries(id) {
  const file = path.join(RAW, `${id}.json`);
  if (!fs.existsSync(file)) return [];
  let last = null;
  return readJson(file).map((r) => {
    const a = r[2] || {};
    const set = Number(a.temperature), own = Number(a.current_temperature);
    if (r[1] === 'off') { last = 0; return [ms(r[0]), 0]; }
    if (r[1] === 'unavailable' || !Number.isFinite(set) || !Number.isFinite(own)) { last = null; return [ms(r[0]), null]; }
    if (set >= own + VALVE_OPEN_MARGIN) last = 1;
    else if (set < own) last = 0;
    return [ms(r[0]), last];
  });
}
// Least-squares slope (°C/h) of the readings in [a, b], with the value carried in at a as the first point.
function slope(series, a, b) {
  const pts = [];
  const carried = valueAt(series, a);
  if (carried !== null) pts.push([a, carried]);
  for (const [t, v] of series) if (t > a && t <= b && v !== null) pts.push([t, v]);
  if (pts.length < 2) return NaN;
  const mx = pts.reduce((s, p) => s + p[0], 0) / pts.length, my = pts.reduce((s, p) => s + p[1], 0) / pts.length;
  let num = 0, den = 0;
  for (const [x, y] of pts) { num += (x - mx) * (y - my); den += (x - mx) ** 2; }
  return den ? (num / den) * HOUR : NaN;
}

run(async () => {
  const args = parseArgs();
  const minMinutes = Number(args.min || 30);
  const skip = Number(args.skip || 15) * MIN;
  const now = Date.now();

  const relay = numeric('switch.den_boiler_relay', (r) => (r[1] === 'on' ? 1 : r[1] === 'off' ? 0 : NaN));
  const relayOn = intervals(relay, (v) => v === 1, now);
  const dataStart = firstTime(relay);
  const weather = numeric('weather.forecast_home', (r) => Number(r[2] && r[2].temperature));
  const gasHalfHours = Object.entries(readJson(path.join(RAW, 'gas-half-hours.json'))).map(([k, v]) => [ms(k), v]);
  const owner = readJson(path.join(DIR, 'gas-daily-owner.json')).days;
  const flowLog = readJson(path.join(DIR, 'flow-temperature-log.json')).map((e) => ({ ...e, t: ms(e.from) }));
  const flowAt = (t) => { let v = null; for (const e of flowLog) if (e.t <= t) v = e.flowCelsius; return v; };
  const indoor = Object.fromEntries(INDOOR.map((id) => [id, numeric(id)]));
  const heaterPower = Object.fromEntries(HEATER_POWER.map((id) => [id, numeric(id)]));
  const valves = Object.fromEntries(ALL_VALVES.map((id) => [id, valveSeries(id)]));

  // ---------- DAILY ----------
  const days = [...new Set([...Object.keys(owner), ...gasHalfHours.map(([t]) => ukDay(t))])].sort()
    .filter((d) => (!args.from || d >= args.from) && (!args.to || d <= args.to));
  const daily = [];
  for (const d of days) {
    const a = ms(`${d}T00:00:00Z`) - (new Date(`${d}T12:00:00Z`).toLocaleString('en-GB', { timeZone: 'Europe/London', hour: '2-digit', hour12: false }) === '12' ? 0 : HOUR);
    const b = a + 24 * HOUR;
    const halfHours = gasHalfHours.filter(([t]) => t >= a && t < b);
    const haGas = halfHours.reduce((s, [, v]) => s + v, 0);
    const gas = owner[d] ?? (halfHours.length === 48 ? haGas : NaN);
    const covered = dataStart <= a;
    const offHalfHours = covered ? halfHours.filter(([t]) => !overlaps(relayOn, t, t + 30 * MIN)) : [];
    const offGas = offHalfHours.reduce((s, [, v]) => s + v, 0);
    const onHalfHours = covered ? halfHours.filter(([t]) => hoursIn(relayOn, t, t + 30 * MIN) >= 0.5 - 1e-9) : [];
    const kwRelayOnThroughout = onHalfHours.length ? onHalfHours.reduce((s, [, v]) => s + v, 0) / (onHalfHours.length / 2) : NaN;
    const relayHours = covered ? hoursIn(relayOn, a, b) : NaN;
    const out = covered ? meanOver(weather, a, b) : NaN;
    const ins = INDOOR.map((id) => meanOver(indoor[id], a, b)).filter(Number.isFinite);
    const inside = covered && ins.length >= INDOOR.length - 1 ? ins.reduce((s, v) => s + v, 0) / ins.length : NaN;
    let elec = 0;
    for (const id of HEATER_POWER) elec += meanOver(heaterPower[id].map(([t, v]) => [t, v ?? 0]), a, b) * 24 / 1000 || 0;
    const heatGas = gas - DHW_PER_DAY;
    daily.push({
      day: d, flow: flowAt(a + 12 * HOUR), gas, haGas, heatGas, offGas, offHours: offHalfHours.length / 2, relayHours,
      kwPerRelayHour: heatGas / relayHours, kwRelayOnThroughout, onHours: onHalfHours.length / 2, out, inside, elec: covered ? elec : NaN,
      gasPerDegree: Number.isFinite(inside) && Number.isFinite(out) ? heatGas / (inside - out) : NaN,
      gasElecPerDegree: Number.isFinite(inside) && Number.isFinite(out) && covered ? (heatGas + elec) / (inside - out) : NaN,
      partial: !covered,
    });
  }
  console.log('DAILY (UK local days; "partial" = the snapshot does not cover the whole day, so only gas is shown)');
  console.log('day         flow  gas    heat gas  off-gas (h)    relay h  kW/relay h  kW on-only (h)  out   in    in-out  elec kWh  gas/°C  +elec/°C');
  for (const r of daily) {
    console.log(`${r.day}  ${f(r.flow, 0).padStart(3)}  ${f(r.gas, 2).padStart(5)}  ${f(r.heatGas).padStart(8)}  ${r.partial ? '      -      ' : `${f(r.offGas).padStart(5)} (${f(r.offHours).padStart(4)})`}  ${f(r.relayHours).padStart(7)}  ${f(r.kwPerRelayHour, 2).padStart(10)}  ${r.partial ? '       -      ' : `${f(r.kwRelayOnThroughout, 2).padStart(5)} (${f(r.onHours).padStart(4)})`}  ${f(r.out).padStart(4)}  ${f(r.inside).padStart(4)}  ${f(r.inside - r.out).padStart(6)}  ${f(r.elec).padStart(8)}  ${f(r.gasPerDegree, 2).padStart(6)}  ${f(r.gasElecPerDegree, 2).padStart(8)}${r.partial ? '  partial' : ''}`);
  }
  // A straight-line fit of heating gas against the inside-outside difference, so a milder or colder spell at one setting
  // is compared like for like: the gas a setting would have used at the same difference.
  const fit = (rs) => {
    const xs = rs.map((r) => r.inside - r.out), ys = rs.map((r) => r.heatGas);
    const mx = xs.reduce((s, v) => s + v, 0) / xs.length, my = ys.reduce((s, v) => s + v, 0) / ys.length;
    let num = 0, den = 0;
    xs.forEach((x, i) => { num += (x - mx) * (ys[i] - my); den += (x - mx) ** 2; });
    const b = den ? num / den : NaN;
    return { slope: b, intercept: my - b * mx, at: (x) => my - b * mx + b * x };
  };
  const full = daily.filter((r) => !r.partial && Number.isFinite(r.gasPerDegree));
  if (full.length) {
    const flows = [...new Set(full.map((r) => r.flow))];
    for (const fl of flows) {
      const rs = full.filter((r) => r.flow === fl);
      const sumGas = rs.reduce((s, r) => s + r.heatGas, 0), sumDeg = rs.reduce((s, r) => s + (r.inside - r.out), 0);
      console.log(`flow ${fl} °C: ${rs.length} full days, heat gas ${f(sumGas, 0)} kWh over ${f(sumDeg, 0)} degree-days = ${f(sumGas / sumDeg, 2)} kWh per °C-day` +
        ` (daily range ${f(Math.min(...rs.map((r) => r.gasPerDegree)), 2)}–${f(Math.max(...rs.map((r) => r.gasPerDegree)), 2)}), mean kW while relay on ${f(rs.reduce((s, r) => s + r.heatGas, 0) / rs.reduce((s, r) => s + r.relayHours, 0), 2)}`);
      const sumElec = rs.reduce((s, r) => s + r.elec, 0);
      const onGas = rs.reduce((s, r) => s + r.kwRelayOnThroughout * r.onHours, 0), onHours = rs.reduce((s, r) => s + r.onHours, 0);
      const line = fit(rs);
      console.log(`  with electric heat: ${f((sumGas + sumElec) / sumDeg, 2)} kWh per °C-day; gas input in half-hours with the relay on throughout: ${f(onGas / onHours, 2)} kW over ${f(onHours, 0)} h` +
        (rs.length >= 3 ? `; fit: heat gas = ${f(line.intercept, 1)} + ${f(line.slope, 2)} × (in − out), i.e. ${f(line.at(12), 0)} kWh at 12 °C difference, ${f(line.at(16), 0)} at 16` : ''));
    }
  }

  // ---------- WARM-UPS ----------
  const episodes = [];
  const excluded = {};
  const exclude = (room, why) => { excluded[room] = excluded[room] || {}; excluded[room][why] = (excluded[room][why] || 0) + 1; };
  for (const room of ROOMS) {
    const thermo = numeric(room.thermometer);
    let candidate = relayOn;
    for (const v of room.valves) candidate = intersect(candidate, intervals(valves[v], (x) => x === 1, now));
    const heaterOn = room.heaters.flatMap((h) => intervals(heaterPower[h], (w) => w > HEATER_ON_WATTS, now));
    for (const [a0, b] of candidate) {
      if (args.from && ukDay(a0) < args.from) continue;
      if (args.to && ukDay(a0) > args.to) continue;
      if (b - a0 < (skip + minMinutes * MIN)) { exclude(room.name, `shorter than ${skip / MIN}+${minMinutes} min`); continue; }
      if (overlaps(heaterOn, a0 - HEATER_SETTLE, b)) { exclude(room.name, 'electric heater on'); continue; }
      const a = a0 + skip;
      const rate = slope(thermo, a, b);
      if (!Number.isFinite(rate)) { exclude(room.name, 'too few thermometer readings'); continue; }
      const others = ALL_VALVES.filter((v) => !room.valves.includes(v));
      const othersOpen = others.filter((v) => valueAt(valves[v], (a + b) / 2) === 1).length;
      episodes.push({
        room: room.name, start: a0, minutes: (b - a) / MIN, rate, startTemp: valueAt(thermo, a0), endTemp: valueAt(thermo, b),
        out: meanOver(weather, a, b), othersOpen, flow: flowAt(a0),
      });
    }
  }
  console.log(`\nWARM-UPS: relay on and the room's valves open, no electric heater in the room; first ${skip / MIN} min dropped, at least ${minMinutes} min left`);
  console.log('room                    flow  n   median °C/h  (quartiles)     median start °C  median out °C  median other valves open  excluded');
  for (const room of ROOMS) {
    for (const fl of [...new Set(episodes.filter((e) => e.room === room.name).map((e) => e.flow))]) {
      const es = episodes.filter((e) => e.room === room.name && e.flow === fl);
      const rates = es.map((e) => e.rate);
      const ex = Object.entries(excluded[room.name] || {}).map(([k, v]) => `${v} ${k}`).join(', ');
      console.log(`${room.name.padEnd(22)}  ${String(fl).padStart(3)}  ${String(es.length).padStart(2)}  ${f(median(rates), 2).padStart(11)}  (${f(quartile(rates, 0.25), 2)}–${f(quartile(rates, 0.75), 2)})`.padEnd(64) +
        `  ${f(median(es.map((e) => e.startTemp))).padStart(15)}  ${f(median(es.map((e) => e.out))).padStart(13)}  ${f(median(es.map((e) => e.othersOpen)), 0).padStart(24)}  ${ex}`);
    }
    if (!episodes.some((e) => e.room === room.name)) console.log(`${room.name.padEnd(22)}  no usable episodes; excluded: ${Object.entries(excluded[room.name] || {}).map(([k, v]) => `${v} ${k}`).join(', ') || 'none found'}`);
  }
  if (args.episodes) {
    console.log('\nroom                    start            min    °C/h   start→end °C   out °C  other valves open');
    for (const e of episodes.sort((x, y) => x.room.localeCompare(y.room) || x.start - y.start)) {
      console.log(`${e.room.padEnd(22)}  ${ukTime(e.start)}  ${f(e.minutes, 0).padStart(4)}  ${f(e.rate, 2).padStart(6)}   ${f(e.startTemp)}→${f(e.endTemp)}       ${f(e.out).padStart(4)}   ${e.othersOpen}`);
    }
  }
  if (args.csv) {
    const dailyCsv = ['day,flow_c,gas_kwh,ha_gas_kwh,heat_gas_kwh,relay_off_gas_kwh,relay_off_hours,relay_hours,kw_per_relay_hour,outdoor_c,indoor_c,heater_kwh,gas_kwh_per_degree_day,partial',
      ...daily.map((r) => [r.day, r.flow, f(r.gas, 2), f(r.haGas, 2), f(r.heatGas, 2), f(r.offGas, 2), f(r.offHours, 1), f(r.relayHours, 2), f(r.kwPerRelayHour, 3), f(r.out, 2), f(r.inside, 2), f(r.elec, 2), f(r.gasPerDegree, 3), r.partial].join(','))];
    fs.writeFileSync(path.join(DIR, 'daily.csv'), dailyCsv.join('\n') + '\n');
    const epCsv = ['room,start_utc,flow_c,minutes,rate_c_per_h,start_c,end_c,outdoor_c,other_valves_open',
      ...episodes.map((e) => [e.room, new Date(e.start).toISOString(), e.flow, f(e.minutes, 0), f(e.rate, 3), f(e.startTemp), f(e.endTemp), f(e.out, 1), e.othersOpen].join(','))];
    fs.writeFileSync(path.join(DIR, 'episodes.csv'), epCsv.join('\n') + '\n');
    console.log(`\nwrote ${path.join(DIR, 'daily.csv')} and episodes.csv`);
  }
});
