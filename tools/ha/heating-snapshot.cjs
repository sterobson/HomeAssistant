// Read-only against Home Assistant. Copies the recorder's history of everything the heating analysis needs into
// analysis/heating/raw/ in this repo, merging with what earlier runs saved, so the dataset outlives the recorder's
// ~10-day retention (HOME-ASSISTANT.md gotcha 2). Run it at least once a week, or older days are lost for good.
//
//   node tools/ha/heating-snapshot.cjs [--hours 264]
//
// It saves:
//   raw/<entity_id>.json       [[last_updated ISO, state, {kept attributes}?], ...] per entity, sorted and de-duplicated.
//                              Radiator valves keep temperature (setpoint), current_temperature (the TRV's own sensor) and
//                              hvac_action; the weather keeps temperature, humidity and wind speed.
//   raw/gas-half-hours.json    { "<start ISO>": kWh } from the Octopus gas sensor's `charges` attribute. Each day's
//                              half-hours appear on the "previous accumulative consumption" sensor, the day after, once
//                              the meter's readings reach Octopus.
// The history query always passes end_time (gotcha 1) and significant_changes_only=0, so attribute-only changes (a valve's
// setpoint moving while its state stays "heat") are kept. Writes only to analysis/heating/raw/.
const fs = require('fs');
const path = require('path');
const { rest, parseArgs, run } = require('./lib/ha.cjs');

const RAW = path.resolve(__dirname, '..', '..', 'analysis', 'heating', 'raw');
const GAS = 'sensor.octopus_energy_gas_e6s12951182562_1902909205_previous_accumulative_consumption_kwh';
const KEEP = {
  climate: ['temperature', 'current_temperature', 'hvac_action'],
  weather: ['temperature', 'humidity', 'wind_speed'],
};
const ENTITIES = [
  'switch.den_boiler_relay',
  'climate.bedroom_1_radiator_thermostat', 'climate.bedroom_2_radiator_thermostat', 'climate.bedroom_3_radiator_thermostat',
  'climate.dining_room_radiator_thermostat', 'climate.living_room_radiator_thermostat',
  'climate.den_radiator_1_thermostat', 'climate.den_radiator_2_thermostat',
  'sensor.bedroom_1_climate_temperature', 'sensor.bedroom_2_climate_temperature', 'sensor.bedroom_3_climate_temperature',
  'sensor.diningroom_temperature', 'sensor.livingroom_climate_temperature', 'sensor.den_climate_temperature',
  'sensor.sonoff_snzb_02d_temperature', 'sensor.kitchen_temperature_and_humidity_temperature',
  'sensor.hallway_climate_temperature', 'sensor.bathroom_temperature',
  'switch.bedroom_1_plug_heater_switch', 'switch.dining_room_plug_heater_switch',
  'switch.games_room_plug_heater_switch', 'switch.kitchen_plug_heater_switch',
  'sensor.bedroom_1_plug_heater_power', 'sensor.dining_room_plug_heater_power',
  'sensor.games_room_plug_heater_power', 'sensor.kitchen_plug_heater_power',
  'weather.forecast_home',
  GAS,
];

const readJson = (file, fallback) => (fs.existsSync(file) ? JSON.parse(fs.readFileSync(file, 'utf8')) : fallback);
const fileFor = (id) => path.join(RAW, `${id}.json`);

run(async () => {
  const args = parseArgs();
  const hours = Number(args.hours || 264);
  const end = new Date();
  const start = new Date(end.getTime() - hours * 3600 * 1000);
  fs.mkdirSync(RAW, { recursive: true });

  const gasPath = path.join(RAW, 'gas-half-hours.json');
  const gas = readJson(gasPath, {});
  const gasBefore = Object.keys(gas).length;

  for (const id of ENTITIES) {
    const query = `filter_entity_id=${id}&end_time=${encodeURIComponent(end.toISOString())}&significant_changes_only=0`;
    const series = await rest('GET', `/history/period/${encodeURIComponent(start.toISOString())}?${query}`);
    const rows = series[0] || [];
    const keep = KEEP[id.split('.')[0]];
    const fresh = rows.map((r) => {
      if (!keep) return [r.last_updated, r.state];
      const kept = {};
      for (const k of keep) if (r.attributes && r.attributes[k] !== undefined) kept[k] = r.attributes[k];
      return [r.last_updated, r.state, kept];
    });
    if (id === GAS) {
      for (const r of rows) for (const c of (r.attributes && r.attributes.charges) || []) gas[new Date(c.start).toISOString()] = c.consumption_kwh;
    }
    // The first row of a history window is the state at the window's start, stamped with the start, not a real change:
    // keep it only if nothing saved earlier covers that moment.
    const saved = readJson(fileFor(id), []);
    const byTime = new Map(saved.map((row) => [row[0], row]));
    const earliestSaved = saved.length ? saved[0][0] : null;
    fresh.forEach((row, i) => {
      if (i === 0 && earliestSaved && earliestSaved <= row[0]) return;
      byTime.set(row[0], row);
    });
    const merged = [...byTime.values()].sort((a, b) => (a[0] < b[0] ? -1 : 1));
    fs.writeFileSync(fileFor(id), JSON.stringify(merged));
    console.log(`${id}: ${rows.length} rows fetched, ${merged.length} saved, from ${merged[0] ? merged[0][0].slice(0, 16) : '-'}`);
  }

  const sorted = Object.fromEntries(Object.entries(gas).sort(([a], [b]) => (a < b ? -1 : 1)));
  fs.writeFileSync(gasPath, JSON.stringify(sorted, null, 1));
  const days = [...new Set(Object.keys(sorted).map((k) => k.slice(0, 10)))];
  console.log(`gas: ${Object.keys(sorted).length} half-hours saved (${Object.keys(sorted).length - gasBefore} new), days ${days.join(', ')}`);
});
