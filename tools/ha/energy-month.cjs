// Saves a month of the stored hourly energy history to a JSON file (owner, 2026-12-02), for the tariff what-if's opt-in
// replay test (Backend/Tests/TariffReplay.cs) and for looking at the data. Read-only: it only GETs the Functions app's
// energy-history endpoint, once per local day, and never prints the house ID.
//
//   node tools/ha/energy-month.cjs --month 2026-11 --out <file.json> [--house 1234567]
//
// Output: { month, days: { "yyyy-MM-dd": [ { hour, gridKwh, batteryKwh, solarKwh, houseKwh, importCostPence, exportCostPence,
// vppExportKwh, vppEarningsPence } ] } }. A day the API returned no hours for is present with an empty list, so a missing
// day is visible rather than skipped. Hours are local (Europe/London), as stored.
const fs = require('fs');
const path = require('path');
// No ./lib/ha.cjs: this reads no Home Assistant token and needs none.
function parseArgs(argv) {
  const out = {};
  for (let i = 0; i < argv.length; i++) {
    if (argv[i].startsWith('--')) out[argv[i].slice(2)] = argv[i + 1] && !argv[i + 1].startsWith('--') ? argv[++i] : true;
  }
  return out;
}

const API = 'https://homeassistant-prod-functions.azurewebsites.net/api';

function readHouseId() {
  const file = path.resolve(__dirname, '..', '..', 'Backend', 'App', 'appsettings.secrets.development.json');
  const match = fs.existsSync(file) ? fs.readFileSync(file, 'utf8').match(/"HouseId"\s*:\s*"([^"]+)"/) : null;
  return match ? match[1] : null;
}

async function getJson(url) {
  for (let attempt = 0; attempt < 3; attempt++) {
    const res = await fetch(url);
    if (res.ok) return res.json();
    if (res.status < 500) throw new Error(`${res.status} from ${url.split('?')[0]}`);
  }
  throw new Error(`failed: ${url.split('?')[0]}`);
}

async function main() {
  const args = parseArgs(process.argv.slice(2));
  const month = args.month && args.month !== true ? String(args.month) : null;
  const out = args.out && args.out !== true ? String(args.out) : null;
  if (!/^\d{4}-\d{2}$/.test(month || '') || !out) throw new Error('Usage: node tools/ha/energy-month.cjs --month 2026-11 --out file.json [--house id]');
  const house = args.house && args.house !== true ? String(args.house) : readHouseId();
  if (!house) throw new Error('No house ID: pass --house');

  const [year, mon] = month.split('-').map(Number);
  const dates = [];
  for (let d = new Date(Date.UTC(year, mon - 1, 1)); d.getUTCMonth() === mon - 1; d.setUTCDate(d.getUTCDate() + 1)) {
    dates.push(d.toISOString().slice(0, 10));
  }

  const days = {};
  const queue = [...dates];
  await Promise.all(Array.from({ length: 6 }, async () => {
    while (queue.length) {
      const date = queue.shift();
      const j = await getJson(`${API}/energy-history?houseId=${encodeURIComponent(house)}&date=${date}`);
      days[date] = j.points || [];
    }
  }));

  const ordered = {};
  for (const date of dates) ordered[date] = days[date];
  fs.writeFileSync(out, JSON.stringify({ month, days: ordered }));
  const hours = Object.values(ordered).reduce((n, p) => n + p.length, 0);
  console.log(`${month}: ${dates.length} days, ${hours} hours stored (a full month has ${dates.length * 24}); wrote ${out}`);
}

main().catch((e) => { console.error(e.message); process.exit(1); });
