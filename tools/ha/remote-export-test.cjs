// The supervised first test of exporting by the SolaX remote control ("Enabled Grid Control", mode 1).
// WRITES with --apply: it makes the real inverter discharge the battery to the grid. Run it only with the owner watching.
//
//   node tools/ha/remote-export-test.cjs                                    dry run: reads only, says what it would do
//   node tools/ha/remote-export-test.cjs --apply [--watts 1000] [--seconds 120]
//
// It sends what the app sends (Backend/App/Devices/Batteries/SolaxRemoteExport.cs): active power negative for export, reactive
// power 0, a 30 s duration on the inverter, and the inverter left in self-use underneath. The one difference: the autorepeat is
// the length of the test, so Home Assistant ends the export by itself even if this script is killed. At the end, and on Ctrl+C,
// it sets the mode to Disabled, presses the trigger and reads back. It never touches the export limit or the use mode.
//
// What to watch for (HOME-ASSISTANT.md gotcha 66): whether the grid meter settles near the number asked for; that power control
// reads "Enabled Power Control" while it runs and "Disabled" afterwards; that the inverter goes back to self-use. Do not run it
// with the battery nearly full (reports of oscillation after disabling at 98 % and over) or nearly empty (remote control is not
// held to the minimum charge).
const { rest, parseArgs, run } = require('./lib/ha.cjs');

const E = {
  mode: 'select.solax_inverter_remotecontrol_power_control_mode_1',
  setType: 'select.solax_inverter_remotecontrol_set_type_mode_1_9',
  active: 'number.solax_inverter_remotecontrol_active_power_mode_1',
  reactive: 'number.solax_inverter_remotecontrol_reactive_power_mode_1',
  duration: 'number.solax_inverter_remotecontrol_duration_mode_1_8',
  autorepeat: 'number.solax_inverter_remotecontrol_autorepeat_duration_mode_1_9',
  timeout: 'number.solax_inverter_remotecontrol_timeout_mode_1_9',
  trigger: 'button.solax_inverter_remotecontrol_trigger_mode_1_7',
  powerControl: 'sensor.solax_inverter_modbus_power_control',
  remaining: 'sensor.solax_inverter_remotecontrol_autorepeat_remaining',
  target: 'sensor.solax_inverter_active_power_target',
  grid: 'sensor.solax_inverter_measured_power', // positive is export
  houseLoad: 'sensor.solax_inverter_house_load',
  soc: 'sensor.solax_inverter_battery_capacity',
  runMode: 'sensor.solax_inverter_run_mode',
  useMode: 'select.solax_inverter_charger_use_mode',
  lock: 'select.solax_inverter_lock_state',
  limit: 'number.solax_inverter_export_control_user_limit', // read only
};
const GRID_CONTROL = 'Enabled Grid Control';
const DURATION_SECONDS = 30;

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const time = () => new Date().toLocaleTimeString('en-GB');
const state = async (id) => (await rest('GET', `/states/${id}`)).state;
const call = (domain, service, id, data = {}) => rest('POST', `/services/${domain}/${service}`, { entity_id: id, ...data });
const select = (id, option) => call('select', 'select_option', id, { option });
const setNumber = (id, value) => call('number', 'set_value', id, { value });
const press = () => call('button', 'press', E.trigger);

async function readings() {
  const names = ['grid', 'powerControl', 'target', 'remaining', 'houseLoad', 'soc', 'runMode'];
  const values = await Promise.all(names.map((n) => state(E[n]).catch(() => '?')));
  const r = Object.fromEntries(names.map((n, i) => [n, values[i]]));
  return `grid export ${r.grid} W | power control ${r.powerControl} | target ${r.target} W | autorepeat left ${r.remaining} s | ` +
    `house ${r.houseLoad} W | battery ${r.soc} % | run mode ${r.runMode}`;
}

// The press sends whatever the select holds, so it is only made once the select reads Disabled.
async function disable() {
  const deadline = Date.now() + 120000;
  while (Date.now() < deadline) {
    try {
      await select(E.mode, 'Disabled');
      if ((await state(E.mode)) !== 'Disabled') throw new Error('the select did not take Disabled');
      await setNumber(E.autorepeat, 0);
      await press();
      for (let i = 0; i < 6; i++) {
        await sleep(5000);
        console.log(`${time()} ${await readings()}`);
        if ((await state(E.powerControl)) === 'Disabled' && !(Number(await state(E.remaining)) > 0)) return true;
      }
    } catch (e) {
      console.log(`${time()} disabling failed, trying again: ${e.message || e}`);
      await sleep(5000);
    }
  }
  return false;
}

run(async () => {
  const args = parseArgs(['apply']);
  const watts = Number(args.watts ?? 1000);
  const seconds = Number(args.seconds ?? 120);
  if (!Number.isInteger(watts) || watts < 100 || watts > 3000) throw new Error('--watts must be a whole number from 100 to 3000');
  if (!Number.isInteger(seconds) || seconds < 30 || seconds > 600) throw new Error('--seconds must be a whole number from 30 to 600');

  const names = Object.keys(E).filter((n) => n !== 'trigger');
  const values = await Promise.all(names.map((n) => state(E[n])));
  const now = Object.fromEntries(names.map((n, i) => [n, values[i]]));
  console.log('Now:');
  for (const n of names) console.log(`  ${E[n]} = ${now[n]}`);

  const problems = [];
  if (now.lock === 'Locked' || ['unavailable', 'unknown'].includes(now.lock)) problems.push(`lock state is "${now.lock}"`);
  if (now.useMode !== 'Smart Schedule') problems.push(`the use mode is "${now.useMode}", not Smart Schedule (the mode the app keeps underneath)`);
  if (now.mode !== 'Disabled' || now.powerControl !== 'Disabled') problems.push('remote control is already on');
  if (!(Number(now.soc) >= 30 && Number(now.soc) <= 95)) problems.push(`the battery is at ${now.soc} %, outside 30 to 95`);
  if (!(Number(now.limit) >= watts)) problems.push(`the export limit reads ${now.limit} W, under the ${watts} W asked for`);

  console.log(`\nWould send: ${E.mode} = ${GRID_CONTROL}, set type Set, active power ${-watts} W (negative is export), ` +
    `reactive 0, duration ${DURATION_SECONDS} s, autorepeat ${seconds} s, timeout 0, then press the trigger.`);
  console.log(`That discharges about ${((watts * seconds) / 3600000).toFixed(3)} kWh more than the house needs, to the grid.`);

  if (problems.length) console.log(`\nNot safe to start: ${problems.join('; ')}.`);
  if (!args.apply) {
    console.log('\nDry run: nothing was sent. Add --apply to run it.');
    return;
  }
  if (problems.length) throw new Error('Nothing was sent.');

  console.log('\nThe app may change the use mode during the test if its plan changes: watch the run mode.');

  let stop = false;
  process.on('SIGINT', () => {
    console.log('\nCtrl+C: switching remote control off');
    stop = true;
  });

  let disabled = false;
  try {
    await select(E.mode, GRID_CONTROL);
    await select(E.setType, 'Set');
    await setNumber(E.active, -watts);
    await setNumber(E.reactive, 0);
    await setNumber(E.duration, DURATION_SECONDS);
    await setNumber(E.autorepeat, seconds);
    await setNumber(E.timeout, 0);

    // Everything the press will send is read back first.
    const wanted = [[E.mode, GRID_CONTROL], [E.setType, 'Set'], [E.active, -watts], [E.reactive, 0],
      [E.duration, DURATION_SECONDS], [E.autorepeat, seconds], [E.timeout, 0]];
    for (const [id, value] of wanted) {
      const got = await state(id);
      if (typeof value === 'number' ? Number(got) !== value : got !== value) throw new Error(`${id} reads "${got}", not "${value}"`);
    }

    if (!stop) {
      await press();
      console.log(`${time()} trigger pressed`);
    }

    const end = Date.now() + seconds * 1000;
    while (!stop && Date.now() < end) {
      await sleep(5000);
      console.log(`${time()} ${await readings()}`);
    }
  } finally {
    console.log(`${time()} switching remote control off`);
    disabled = await disable();
    if (disabled) {
      console.log(`${time()} remote control reads Disabled. Check the run mode goes back to self-use.`);
    } else {
      console.log('NOT CONFIRMED OFF. In Home Assistant set "Remotecontrol Power Control (mode 1)" to Disabled and press ' +
        '"Remotecontrol Trigger (mode 1-7)", then check "Modbus Power Control" reads Disabled.');
      process.exitCode = 1;
    }
  }
});
