// The supervised first test of locking the car charger, which is how the app keeps the car out of a VPP export event or a joined
// Power Down (Backend/App/Services/Energy/Vpp/VppCarPause.cs, 2026-12-15). WRITES with --apply: it locks and then unlocks the real
// Hypervolt. Run it only with the owner watching, ideally with the car plugged in and not in the middle of a charge you want.
//
//   node tools/ha/charger-lock-test.cjs                              dry run: reads only, says what it would do
//   node tools/ha/charger-lock-test.cjs --apply [--seconds 90]       locks, watches, unlocks, reads back
//
// It sends what the app sends: switch.turn_on on the lock switch to lock, switch.turn_off to unlock (a `lock.*` entity gets
// lock.lock / lock.unlock). It never touches the charging switch, the charge mode or the inverter, and never unlocks a charger it did
// not lock itself: if the lock already reads on, it stops. On Ctrl+C or any failure it unlocks.
//
// What to watch for (the unproven parts, CLAUDE.md "Octopus Power Downs"): whether the lock reads on after the command (it answers
// through the Hypervolt's cloud, so allow 30 s); what the charging switch, the charger current and the charge mode do while it is
// locked (does a charge already running stop? does Super Eco still turn the charging switch on?); and what the charger does on unlock
// (does it start charging by itself? does Octopus mind?). Say what you saw in HOME-ASSISTANT.md.
const { rest, parseArgs, run } = require('./lib/ha.cjs');

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const time = () => new Date().toLocaleTimeString('en-GB');
const state = async (id) => (await rest('GET', `/states/${id}`)).state;
const safeState = async (id) => {
  try {
    return await state(id);
  } catch {
    return '(not found)';
  }
};

const LOCKED = ['on', 'locked'];
const UNLOCKED = ['off', 'unlocked'];

run(async () => {
  const args = parseArgs(['apply']);
  const seconds = Number(args.seconds ?? 90);
  if (!Number.isInteger(seconds) || seconds < 30 || seconds > 300) throw new Error('--seconds must be a whole number from 30 to 300');

  const E = {
    lock: String(args.lock ?? 'switch.hypervolt_lock_state'),
    charging: String(args.charging ?? 'switch.hypervolt_charging'),
    mode: String(args.mode ?? 'select.hypervolt_charge_mode'),
    plugged: String(args.plugged ?? 'binary_sensor.hypervolt_car_plugged'),
    current: String(args.current ?? 'sensor.hypervolt_charger_current'),
    carPower: 'sensor.hypervolt_ev_power',
  };
  const isLockDomain = E.lock.startsWith('lock.');
  const domain = isLockDomain ? 'lock' : 'switch';
  const lockService = isLockDomain ? 'lock' : 'turn_on';
  const unlockService = isLockDomain ? 'unlock' : 'turn_off';
  const send = (service) => rest('POST', `/services/${domain}/${service}`, { entity_id: E.lock });

  async function readings() {
    const names = Object.keys(E);
    const values = await Promise.all(names.map((n) => safeState(E[n])));
    return names.map((n, i) => `${n} ${values[i]}`).join(' | ');
  }

  console.log('Now:');
  for (const n of Object.keys(E)) console.log(`  ${E[n]} = ${await safeState(E[n])}`);

  const lockNow = await safeState(E.lock);
  const problems = [];
  if (!UNLOCKED.includes(lockNow)) problems.push(`the lock reads "${lockNow}", not unlocked (it is never unlocked by this script unless it locked it)`);

  console.log(`\nWould send: ${domain}.${lockService} on ${E.lock}, wait ${seconds} s reading the charger every 5 s, then ${domain}.${unlockService}, ` +
    'and read each back. Nothing else is written.');
  if (problems.length) console.log(`\nNot safe to start: ${problems.join('; ')}.`);
  if (!args.apply) {
    console.log('\nDry run: nothing was sent. Add --apply to run it.');
    return;
  }
  if (problems.length) throw new Error('Nothing was sent.');

  let stop = false;
  process.on('SIGINT', () => {
    console.log('\nCtrl+C: unlocking');
    stop = true;
  });

  let weLocked = false;
  try {
    await send(lockService);
    weLocked = true;
    console.log(`${time()} lock command sent`);

    // The Hypervolt answers through its cloud: look for the lock to read on for up to a minute.
    let confirmed = false;
    const sentAt = Date.now();
    while (!stop && Date.now() - sentAt < 60000) {
      await sleep(5000);
      const s = await safeState(E.lock);
      console.log(`${time()} ${await readings()}`);
      if (LOCKED.includes(s)) {
        confirmed = true;
        console.log(`${time()} the lock reads on ${Math.round((Date.now() - sentAt) / 1000)} s after the command`);
        break;
      }
    }
    if (!confirmed) console.log(`${time()} the lock never read on within 60 s: the app would treat that as no pause and not export`);

    const end = Date.now() + seconds * 1000;
    while (!stop && Date.now() < end) {
      await sleep(5000);
      const s = await safeState(E.lock);
      console.log(`${time()} ${await readings()}`);
      if (confirmed && UNLOCKED.includes(s)) {
        console.log(`${time()} someone unlocked it during the test; leaving it alone`);
        weLocked = false;
        break;
      }
    }
  } finally {
    if (weLocked) {
      console.log(`${time()} unlocking`);
      let unlocked = false;
      for (let attempt = 1; attempt <= 3 && !unlocked; attempt++) {
        try {
          await send(unlockService);
        } catch (e) {
          console.log(`${time()} unlock command failed: ${e.message || e}`);
        }
        for (let i = 0; i < 8 && !unlocked; i++) {
          await sleep(5000);
          console.log(`${time()} ${await readings()}`);
          unlocked = UNLOCKED.includes(await safeState(E.lock));
        }
      }
      if (unlocked) {
        console.log(`${time()} the lock reads unlocked. Watch the charging switch and the current for a minute: did it start a charge by itself?`);
      } else {
        console.log(`NOT CONFIRMED UNLOCKED. In Home Assistant turn "${E.lock}" off (or unlock the charger in the Hypervolt app) and check it reads off.`);
        process.exitCode = 1;
      }
    }
  }
});
