// Read-only. Octopus Intelligent's planned and completed dispatches, as Home Assistant's intelligent dispatching
// sensors hold them right now (the attributes the NetDaemon app's Auto plan reads through OctopusDispatches).
//
//   node tools/ha/dispatches.cjs
//
// Each sensor's last_updated tells you when the integration last refreshed it.
const { rest, run } = require('./lib/ha.cjs');

run(async () => {
  const states = await rest('GET', '/states');
  const sensors = states.filter((s) => /^binary_sensor\.octopus_energy_.*_intelligent_dispatching$/.test(s.entity_id));
  for (const s of sensors) {
    console.log(`${s.entity_id}: ${s.state} (last_updated ${s.last_updated})`);
    const a = s.attributes || {};
    for (const key of ['planned_dispatches', 'completed_dispatches']) {
      const list = Array.isArray(a[key]) ? a[key] : [];
      console.log(`  ${key}: ${list.length}`);
      for (const d of list) {
        console.log(`    ${d.start} -> ${d.end}  ${d.charge_in_kwh ?? ''} kWh  ${d.source ?? ''}`);
      }
    }
    const other = Object.keys(a).filter((k) => !['planned_dispatches', 'completed_dispatches', 'friendly_name', 'icon'].includes(k));
    if (other.length) console.log(`  other attributes: ${other.join(', ')}`);
  }
  if (!sensors.length) console.log('No intelligent dispatching sensors found');
});
