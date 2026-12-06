// Read-only. How long do a group of entities go without changing? The recorder stores changes, not reports, so a gap here is a gap in
// Home Assistant's `last_updated` for the group: the number to pick a "has gone quiet" limit from.
//
//   node tools/ha/entity-gaps.cjs <entity_id> [<entity_id> ...] [--over 180] [--days 10]
//
// Prints the median, 99th and 99.9th percentile and longest gap of the union of the entities' changes, and lists every gap over `--over`
// seconds (default 180), marking one that ends in an unknown/unavailable row. Used on 2026-12-06 for the Hypervolt charger
// (`sensor.hypervolt_grid_power`, `_house_power`, `_ct_power`, `_ev_power`, `sensor.hypervolt_charger_current`): see HOME-ASSISTANT.md gotcha 62.
// Recorder retention is ~10 days (gotcha 2), so `--days` above 10 gains nothing.
const { rest, parseArgs, run } = require('./lib/ha.cjs');

const stamp = (t) => new Date(t).toISOString().slice(5, 16).replace('T', ' ');

run(async () => {
  const args = parseArgs();
  const ids = args._;
  if (!ids.length) throw new Error('usage: entity-gaps.cjs <entity_id> [...] [--over 180] [--days 10]');
  const over = Number(args.over || 180);
  const days = Number(args.days || 10);

  const end = new Date();
  const start = new Date(end.getTime() - days * 24 * 3600 * 1000);
  const query = `filter_entity_id=${ids.join(',')}&end_time=${encodeURIComponent(end.toISOString())}&minimal_response&no_attributes`;
  const series = await rest('GET', `/history/period/${encodeURIComponent(start.toISOString())}?${query}`);

  const rows = [];
  for (const entity of series) {
    for (const r of entity) rows.push({ t: Date.parse(r.last_changed), bad: r.state === 'unknown' || r.state === 'unavailable' });
  }
  rows.sort((a, b) => a.t - b.t);
  if (rows.length < 2) throw new Error('fewer than two rows in the window');

  const gaps = [];
  for (let i = 1; i < rows.length; i++) gaps.push({ seconds: (rows[i].t - rows[i - 1].t) / 1000, from: rows[i - 1].t, to: rows[i].t, bad: rows[i].bad });
  const sorted = gaps.map((g) => g.seconds).sort((a, b) => a - b);
  const at = (p) => sorted[Math.floor(p * sorted.length)];
  console.log(`${rows.length} rows; gaps: median ${at(0.5)} s, p99 ${at(0.99)} s, p99.9 ${at(0.999)} s, longest ${(sorted[sorted.length - 1] / 60).toFixed(1)} min`);
  console.log(`gaps over ${over} s (UTC):`);
  for (const g of gaps.filter((x) => x.seconds > over)) {
    console.log(`  ${stamp(g.from)} -> ${stamp(g.to)}  ${(g.seconds / 60).toFixed(1)} min${g.bad ? '  (ends in unknown/unavailable)' : ''}`);
  }
});
