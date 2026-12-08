// Read-only. Octoplus Power Down and Saving Session events as Home Assistant holds them, and the inverter's export limit with
// the range it accepts. Use it after a session is announced to see whether the app's join took (the id appears in joined_events).
// Joins nothing and writes nothing. Account numbers in entity ids are not printed.
//
//   node tools/ha/octoplus.cjs
const { rest, run } = require('./lib/ha.cjs');

const redact = (id) => String(id).replace(/_a_[0-9a-f]{8}_/i, '_a_XXXX_');

run(async () => {
  const states = await rest('GET', '/states');
  const events = states.filter((s) => /^event\.octopus_energy_.*_octoplus_(power_down|saving_session)_events$/.test(s.entity_id));
  for (const e of events) {
    const a = e.attributes || {};
    console.log(`${redact(e.entity_id)} (region ${a.account_region_id}, last_updated ${e.last_updated})`);
    for (const [name, list] of [['available', a.available_events || []], ['joined, last 5', (a.joined_events || []).slice(-5)]]) {
      console.log(`  ${name}: ${list.length}`);
      for (const x of list) {
        const regions = (x.target_regions || []).join(',') || 'all';
        console.log(`    id ${x.id} ${x.code || ''} ${x.start} -> ${x.end}  ${x.octopoints_per_kwh ?? '?'} points/kWh  regions ${regions}`);
      }
    }
  }
  if (!events.length) console.log('No Octoplus event entities found');

  for (const s of states.filter((x) => /^number\..*export_control_user_limit$|^number\..*config_max_export$/.test(x.entity_id))) {
    const a = s.attributes || {};
    console.log(`${s.entity_id}: ${s.state} (accepts ${a.min} to ${a.max}, step ${a.step})`);
  }
});
