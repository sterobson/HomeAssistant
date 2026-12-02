// A stand-in for the house app, to look at the "Tariff what-if" page without the NetDaemon app (2026-12-02).
//
// It joins a house's SignalR group on the LOCAL Functions host exactly as the page does, waits for `tariff-whatif-request`, and answers by
// posting RECORDED messages to the Functions app's `tariff-whatif/result` endpoint (the real relay code), a couple of seconds apart, so the
// page shows its working, planning and ready states. The messages were recorded from the real TariffWhatIfService (the opt-in
// `TariffReplayRun.RecordTheServicesMessages` test, which runs it against Octopus's live public rates and a saved month of history), so
// the figures are real; only the route into the service is replaced.
//
//   node LocalEnv/tariff-whatif-standin.mjs <messages.json> <house id> [http://localhost:7459/api] [seconds between messages]
//
// Refuses anything but a localhost API. It sends nothing to Home Assistant and has no access to it.
import { createRequire } from 'node:module';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const require = createRequire(join(here, '..', 'Frontend', 'package.json'));
const signalR = require('@microsoft/signalr');

const [file, houseId, api = 'http://localhost:7459/api', gap = '2'] = process.argv.slice(2);
if (!file || !houseId) {
  console.error('Usage: node LocalEnv/tariff-whatif-standin.mjs <messages.json> <house id> [api] [seconds between messages]');
  process.exit(1);
}
if (!/^http:\/\/localhost[:/]/.test(api)) {
  console.error(`REFUSING: the API must be local, got ${api}`);
  process.exit(1);
}

const messages = JSON.parse(readFileSync(file, 'utf8'));
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

const negotiate = await (await fetch(`${api}/signalr/negotiate?houseId=${encodeURIComponent(houseId)}`, { method: 'POST' })).json();
const connection = new signalR.HubConnectionBuilder()
  .withUrl(negotiate.url, { accessTokenFactory: () => negotiate.accessToken })
  .withAutomaticReconnect()
  .configureLogging(signalR.LogLevel.Error)
  .build();

// Like the real service, a request that names `tariffs` gets those rows and the house's own (`current`), in the table's order; none means all.
// What the request carried is printed, so a field that the page or the Functions relay dropped is seen here and not guessed at.
const chosen = (request) => (Array.isArray(request.tariffs) && request.tariffs.length > 0 ? request.tariffs : null);

connection.on('tariff-whatif-request', async (request) => {
  const wanted = chosen(request);
  console.log(`request ${request.requestId}: month ${request.month}, region ${request.region ?? '(house)'}, export ${request.export}, tariffs ${wanted ? wanted.join(',') : '(all)'}; replaying ${messages.length} recorded messages`);
  for (const message of messages) {
    await sleep(Number(gap) * 1000);
    const body = { ...message, requestId: request.requestId };
    if (wanted && Array.isArray(message.tariffs)) {
      body.tariffs = message.tariffs.filter((t) => t.current || wanted.includes(t.id));
    }
    const res = await fetch(`${api}/tariff-whatif/result?houseId=${encodeURIComponent(houseId)}`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body),
    });
    console.log(`  posted (final ${message.final}, ${Array.isArray(body.tariffs) ? body.tariffs.length : 0} rows) -> ${res.status}`);
  }
});

const joinGroup = async (connectionId) => {
  await fetch(`${api}/signalr/add-to-group?houseId=${encodeURIComponent(houseId)}&connectionId=${encodeURIComponent(connectionId)}`, { method: 'POST' });
  console.log(`joined the group of house ${houseId} as ${connectionId}`);
};

// A reconnection is a new connection, which is in no group until it is added again (as the page does).
connection.onreconnected(joinGroup);
connection.onclose((error) => {
  console.error('connection closed', error ?? '');
  process.exit(1);
});

await connection.start();
await joinGroup(connection.connectionId);
console.log(`stand-in house app is listening for house ${houseId} on ${api}`);
