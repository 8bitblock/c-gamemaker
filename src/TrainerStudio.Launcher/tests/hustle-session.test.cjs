'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const code = fs.readFileSync(path.join(__dirname, '../shared/hustle-session.js'), 'utf8');
const settle = () => new Promise(resolve => setImmediate(resolve));
function pending() {
  let resolve;
  const promise = new Promise(done => { resolve = done; });
  return { promise, resolve };
}
function connector(t, callbacks) {
  const dom = new JSDOM('', { runScripts: 'outside-only' }); t.after(() => dom.window.close());
  dom.window.eval(code);
  return dom.window.createHustleSession({ changed() {}, ...callbacks });
}
const ready = { state: 'ready', processId: 91, startTimeUtcTicks: '639284523103285211' };

test('a delayed pre-connect HUSTLE status cannot replace a verified ready game', async t => {
  const first = pending(), attached = []; let reads = 0;
  const controller = connector(t, { inspect: () => ++reads === 1 ? first.promise : ready,
    start: () => { throw new Error('Unexpected restart'); }, attach: (id, process) => attached.push([id, process.processId]) });
  controller.select('A'); await settle();
  await controller.connect();
  first.resolve({ state: 'stopped' }); await settle();
  assert.deepEqual(attached, [['A', 91]]);
  assert.equal(controller.readyFor(91, ready.startTimeUtcTicks), true);
  assert.equal(controller.readyFor(91, '639284523103285212'), false);
});

test('opening another project during a HUSTLE startup discards late attachment', async t => {
  const waiting = pending(); const attachments = [];
  const controller = connector(t, { inspect: id => id === 'A' ? { state: 'starting' } : { state: 'stopped' },
    start: () => waiting.promise, attach: id => attachments.push(id) });
  controller.select('A'); await settle();
  const action = controller.connect(); await settle();
  controller.select('B'); waiting.resolve(ready); await action; await settle();
  assert.deepEqual(attachments, []);
  assert.equal(controller.status, 'HUSTLE is closed');
});
