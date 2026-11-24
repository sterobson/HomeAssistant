// Read-only. The stored run traces of one or more automations: when each run started, why it triggered, whether its
// conditions passed, and every step's result or error (a service call HA could not carry out shows its error here).
//
//   node tools/ha/automation-traces.cjs <automation.entity_id | automation id> [...] [--steps]
//
// HA keeps only the last few runs of each automation (5 by default, `stored_traces` in the automation), and loses them
// all on a restart, so read them soon after the event. --steps prints every step of each run, not just the summary.
// Written 2026-11-23 to see whether the den tall lamp's follow automations had really switched the lamp.
const { connect, parseArgs, run } = require('./lib/ha.cjs');

run(async () => {
  const args = parseArgs(['steps']);
  if (!args._.length) throw new Error('usage: automation-traces.cjs <automation.entity_id | id> [...] [--steps]');
  const ha = await connect();
  try {
    const entities = await ha.call({ type: 'config/entity_registry/list' });
    for (const name of args._) {
      // Traces are keyed by the automation's own id, which is the entity registry's unique_id.
      const entity = entities.find((e) => e.entity_id === name);
      const itemId = entity ? entity.unique_id : name.replace(/^automation\./, '');
      const list = await ha.call({ type: 'trace/list', domain: 'automation', item_id: itemId });
      console.log(`[${name}] ${list.length} stored run(s)`);
      for (const summary of list.sort((a, b) => a.timestamp.start.localeCompare(b.timestamp.start))) {
        const trace = await ha.call({ type: 'trace/get', domain: 'automation', item_id: itemId, run_id: summary.run_id });
        const trigger = trace.trigger || summary.trigger || '';
        const error = trace.error ? ` ERROR ${trace.error}` : '';
        console.log(`  ${summary.timestamp.start}  ${summary.state}/${summary.script_execution || ''}  ${trigger}${error}`);
        if (!args.steps) continue;
        for (const [stepPath, steps] of Object.entries(trace.trace || {})) {
          for (const step of steps) {
            const result = step.result ? JSON.stringify(step.result) : '';
            const stepError = step.error ? ` ERROR ${step.error}` : '';
            const changed = step.changed_variables && step.changed_variables.trigger
              ? ` from=${step.changed_variables.trigger.from_state?.state} to=${step.changed_variables.trigger.to_state?.state}`
              : '';
            console.log(`      ${step.timestamp}  ${stepPath}${changed}  ${result.slice(0, 300)}${stepError}`);
          }
        }
      }
    }
  } finally {
    ha.close();
  }
});
