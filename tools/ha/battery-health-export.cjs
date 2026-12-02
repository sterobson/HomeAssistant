// Read-only. Saves the stored battery state-of-charge history and hourly battery energy from the Functions app, day by
// day, to one JSON file, for experiments and for the battery-health replay test (Backend/Tests/BatteryHealthReplay.cs).
//
//   node tools/ha/battery-health-export.cjs --out <file.json> [--house 1234567] [--from 2026-02-15] [--to <today>]
//                                           [--recorder-out <file.json>]
//
// --recorder-out also reads Home Assistant's recorder (the last 9.5 days of the house's battery power and charge sensors, named in
// its device settings) into a second file, for the replay test that checks the recorder path against the stored history.
//
// Output: { house: "<redacted>", from, to, days: { "2026-11-02": { soc: [[isoUtc, percent], ...], energy: [kWh x 24] } } }.
// `energy[h]` is the net battery kWh of local hour h (positive = charging), as stored by EnergyHistoryPushService; null
// for an hour that was never stored. The house ID is read from the git-ignored secrets file, used only in the request
// URLs, and never printed or written out. Days older than 7 have been simplified by the Functions app (collinear
// points removed, at least one a clock hour), so their `soc` is a subset of the real changes.
const fs = require('fs');
const path = require('path');
const { rest, parseArgs, run } = require('./lib/ha.cjs');

const API = 'https://homeassistant-prod-functions.azurewebsites.net/api';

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

run(async () => {
  const args = parseArgs([]);
  const house = args.house || readHouseId();
  if (!house) throw new Error('No house ID: pass --house or set HouseId in appsettings.secrets.development.json');
  if (!args.out) throw new Error('Pass --out <file.json>');
  const today = new Date().toISOString().slice(0, 10);
  const from = args.from || '2026-02-15';
  const to = args.to || today;

  const dates = [];
  for (let d = from; d <= to; d = addDays(d, 1)) dates.push(d);

  const days = {};
  const queue = [...dates];
  await Promise.all(Array.from({ length: 6 }, async () => {
    while (queue.length) {
      const date = queue.shift();
      const [battery, energy] = await Promise.all([
        getJson(`${API}/battery-history?houseId=${house}&date=${date}`),
        getJson(`${API}/energy-history?houseId=${house}&date=${date}`),
      ]);
      const hours = Array(24).fill(null);
      for (const p of energy.points || []) hours[p.hour] = p.batteryKwh;
      days[date] = {
        soc: (battery.points || []).map((p) => [new Date(p.timestamp).toISOString(), p.batteryPercent]),
        energy: hours,
      };
    }
  }));

  const sorted = Object.fromEntries(Object.entries(days).sort(([a], [b]) => a.localeCompare(b)));
  fs.writeFileSync(path.resolve(args.out), JSON.stringify({ house: 'redacted', from, to, days: sorted }));
  const withSoc = Object.values(sorted).filter((d) => d.soc.length > 0).length;
  const withEnergy = Object.values(sorted).filter((d) => d.energy.some((v) => v !== null && v !== 0)).length;
  console.log(`Saved ${dates.length} days to ${args.out}: ${withSoc} with SOC points, ${withEnergy} with battery energy that is not zero.`);

  // Optionally the recorder's own readings for the last days, to check the exact path against the stored hourly history
  if (args['recorder-out']) {
    const settings = await getJson(`${API}/device-settings?houseId=${house}`);
    const powerId = (settings.realtimePower && settings.realtimePower.batteryPowerSensorId) || (settings.battery && settings.battery.totalBatteryPowerChargeSensorId);
    const socId = settings.battery && settings.battery.batteryChargePercentSensorId;
    if (!powerId || !socId) throw new Error('The house has no battery power or charge sensor in its device settings');
    const end = new Date();
    const start = new Date(end.getTime() - 9.5 * 86400e3);
    const fetchSeries = async (entity) => {
      const rows = await rest('GET', `/history/period/${start.toISOString()}?filter_entity_id=${entity}&end_time=${encodeURIComponent(end.toISOString())}&minimal_response&no_attributes`);
      return (rows[0] || [])
        .map((r) => [new Date(r.last_changed || r.last_updated).toISOString(), Number(r.state)])
        .filter((r) => Number.isFinite(r[1]));
    };
    const recorder = { from: start.toISOString(), to: end.toISOString(), power: await fetchSeries(powerId), soc: await fetchSeries(socId) };
    fs.writeFileSync(path.resolve(args['recorder-out']), JSON.stringify(recorder));
    console.log(`Saved the recorder's ${recorder.power.length} power and ${recorder.soc.length} charge readings to ${args['recorder-out']}.`);
  }
});
