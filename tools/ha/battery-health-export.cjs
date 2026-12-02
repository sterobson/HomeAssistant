// Read-only. Saves the stored battery state-of-charge history and hourly battery energy from the Functions app, day by
// day, to one JSON file, for experiments and for the battery-health replay test (Backend/Tests/BatteryHealthReplay.cs).
//
//   node tools/ha/battery-health-export.cjs --out <file.json> [--house 1234567] [--from 2026-02-15] [--to <today>]
//
// Output: { house: "<redacted>", from, to, days: { "2026-11-02": { soc: [[isoUtc, percent], ...], energy: [kWh x 24] } } }.
// `energy[h]` is the net battery kWh of local hour h (positive = charging), as stored by EnergyHistoryPushService; null
// for an hour that was never stored. The house ID is read from the git-ignored secrets file, used only in the request
// URLs, and never printed or written out. Days older than 7 have been simplified by the Functions app (collinear
// points removed, at least one a clock hour), so their `soc` is a subset of the real changes.
const fs = require('fs');
const path = require('path');
const { parseArgs, run } = require('./lib/ha.cjs');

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
  const withEnergy = Object.values(sorted).filter((d) => d.energy.some((v) => v !== null)).length;
  console.log(`Saved ${dates.length} days to ${args.out}: ${withSoc} with SOC points, ${withEnergy} with battery energy.`);
});
