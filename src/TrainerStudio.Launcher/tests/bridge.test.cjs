'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const { once } = require('node:events');
const { WorkerBridge } = require('../bridge.cjs');

function fixture(body, options = {}) {
  const script = `const readline = require('node:readline'); const lines = readline.createInterface({ input: process.stdin }); lines.on('line', line => { const message = JSON.parse(line); ${body} });`;
  return new WorkerBridge(process.execPath, { args: ['-e', script], shutdownTimeout: 500, killTimeout: 2000, ...options });
}

test('Unicode source, names and paths use code-page-independent JSON on stdin', async () => {
  const bridge = fixture('process.stdout.write(JSON.stringify({ id: message.id, result: { ascii: [...line].every(c => c.charCodeAt(0) < 128), parameters: message.parameters } }) + "\\n");');
  const parameters = { name: 'God mode — current character', code: 'Log("café 🐒");', path: 'C:\\旅行\\helper.dll' };
  try {
    assert.deepEqual(await bridge.request('maker.saveControl', parameters), { ascii: true, parameters });
  } finally { await bridge.close(); }
});

test('a real host crash rejects outstanding requests and a replacement starts empty', async () => {
  const failed = fixture('process.exit(7);');
  const events = [];
  failed.on('event', event => events.push(event));
  await assert.rejects(failed.request('launcher.activate'), /connection ended/);
  await failed.close();
  assert.equal(failed.exited, true);
  assert.equal(failed.pending.size, 0);
  failed.receive(JSON.stringify({ event: 'control.state', data: { enabled: true } }));
  assert.equal(events.length, 0);
  const replacement = fixture('process.stdout.write(JSON.stringify({ id: message.id, result: { trainerId: null, controls: [] } }) + "\\n");');
  try {
    assert.deepEqual(await replacement.request('launcher.status'), { trainerId: null, controls: [] });
  } finally { await replacement.close(); }
});

test('timed-out mutations stop the host and discard late replies and events', async () => {
  const bridge = fixture('if (message.method === "ready") process.stdout.write(JSON.stringify({ id: message.id, result: true }) + "\\n"); else setTimeout(() => { process.stdout.write(JSON.stringify({ id: message.id, result: "late" }) + "\\n"); process.stdout.write(JSON.stringify({ event: "control.state", data: { enabled: true } }) + "\\n"); }, 150);');
  await bridge.request('ready');
  const events = [], disconnects = [];
  bridge.on('event', event => events.push(event));
  bridge.on('disconnected', message => disconnects.push(message));
  await assert.rejects(bridge.request('launcher.activate', {}, 50), /timed out/);
  await bridge.close();
  assert.equal(bridge.exited, true);
  assert.equal(bridge.pending.size, 0);
  assert.equal(disconnects.length, 1);
  assert.deepEqual(events, []);
  await assert.rejects(bridge.request('launcher.activate'), /connection is closed/);
});

test('unresponsive host is killed and exit is confirmed before close resolves', async () => {
  const stuck = new WorkerBridge(process.execPath, { args: ['-e', 'setInterval(() => {}, 1000); process.stdin.resume();'], shutdownTimeout: 50, killTimeout: 2000 });
  await once(stuck.child, 'spawn');
  const closing = stuck.close();
  assert.equal(stuck.close(), closing);
  await closing;
  assert.equal(stuck.exited, true);
  assert.equal(stuck.closed, true);
});

test('missing host executable fails cleanly and does not hang shutdown', async () => {
  const bridge = new WorkerBridge('Z:\\trainer-studio-missing-fixture\\host.exe', { shutdownTimeout: 100, killTimeout: 100 });
  await assert.rejects(bridge.request('launcher.status'), /ENOENT/);
  await bridge.close();
  assert.equal(bridge.exited, true);
});
