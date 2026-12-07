'use strict';
// Exercise the exported C# action and its name-picker messages through the real
// script worker. Only the Glacier replies are supplied by the local fixture.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const net = require('node:net');
const os = require('node:os');
const { createHash, randomUUID } = require('node:crypto');
const { execFileSync } = require('node:child_process');
const { createInterface } = require('node:readline');
const { once } = require('node:events');
const { setTimeout: delay } = require('node:timers/promises');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');

async function main() {
  const root = path.resolve(__dirname, '..');
  const pkg = path.resolve(process.env.TRAINER_STUDIO_PACKAGE_ROOT || path.join(root, 'artifacts/current'));
  const archive = path.join(pkg, 'trainers/HitmanWoA/Hitman-WoA.trainer.zip');
  const entry = name => execFileSync('tar.exe', ['-xOf', archive, name], { windowsHide: true, maxBuffer: 12 * 1024 * 1024 });
  const project = JSON.parse(entry('project.json')).profile;
  const control = project.controls.find(row => row.name === 'Mission stories');
  const reference = control?.script.match(/^#r "trainer-helper:([a-f\d]{64})"$/im)?.[1].toLowerCase();
  const dll = project.files.find(file => file.sha256.toLowerCase() === reference && file.relativePath.endsWith('.dll'));
  assert.ok(dll, 'Exported story script must reference a bundled helper');
  const helper = entry(dll.storedPath);
  assert.equal(createHash('sha256').update(helper).digest('hex'), reference);

  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'woa-story-check-'));
  const storedPath = path.join(dir, path.basename(dll.relativePath));
  const auth = randomUUID(), pipe = 'woa-story-check-' + randomUUID();
  const rows = [{ name: 'Means, Motive And Opportunity', unlocked: false }, { name: 'A Private Meeting', unlocked: true }];
  const sockets = new Set(), operations = [], reports = [];
  const server = net.createServer(socket => {
    sockets.add(socket);
    socket.once('close', () => sockets.delete(socket));
    createInterface({ input: socket }).on('line', line => {
      try {
        const request = JSON.parse(line), glacier = request.glacier;
        assert.equal(request.authorizationId, auth);
        assert.equal(request.method, 'native.glacier');
        assert.equal(glacier.expectedSha256, project.expectedSha256);
        assert.equal(glacier.property, 'trainer.MissionStories');
        operations.push(glacier.operation);
        let data = rows;
        if (glacier.operation !== 'GetEntity') {
          assert.equal(glacier.operation, 'SetProperty');
          assert.equal(glacier.value.slot, 1);
          if (glacier.value.action !== undefined) {
            assert.deepEqual(Object.keys(glacier.value).sort(), ['action', 'slot']);
            assert.equal(glacier.value.action, 'complete');
            data = { ...rows[0], completed: true, alreadyCompleted: Boolean(rows[0].completed), signalObserved: true };
            rows[0].completed = true;
          } else {
            assert.equal(typeof glacier.value.unlocked, 'boolean');
            rows[0].unlocked = glacier.value.unlocked;
            data = rows[0];
          }
        }
        const entity = { id: '0000000000000001', source: 'native', sceneGeneration: '0000000000000002',
          properties: { [glacier.property]: { type: 'MissionStories', data } } };
        socket.write(JSON.stringify({ glacier: { ready: true, confirmed: true, entity } }) + '\n');
      } catch (error) { socket.write(JSON.stringify({ error: error.message }) + '\n'); }
    });
  });
  let worker;
  try {
    fs.writeFileSync(storedPath, helper);
    server.listen('\\\\.\\pipe\\' + pipe); await once(server, 'listening');
    worker = new WorkerBridge(path.join(pkg, 'launcher/resources/host/workers/script/TrainerStudio.ScriptWorker.exe'), { args: [pipe] });
    worker.on('event', e => { if (e.name === 'script.observation') reports.push(e.data); });
    // Actions: 1 completes, 2 unlocks and 3 locks the story in the notebook.
    for (const [slot, action] of [[0, 1], [1, 2], [1, 3], [1, 1], [0, 1]]) {
      const runId = randomUUID();
      await worker.request('script.run', { code: control.script, parameters: control.parameters, inputs: { slot: String(slot), action: String(action) },
        assets: { strict: true, files: [{ ...dll, storedPath, referenceAliases: [] }] }, runId, brokerAuthorizationId: auth });
      const deadline = Date.now() + 30000;
      let status;
      do { await delay(50); status = await worker.request('script.status'); } while (status.running && Date.now() < deadline);
      assert.equal(status.state, 'completed', JSON.stringify(status));
      const report = key => reports.find(e => e.runId === runId && e.key === key);
      assert.equal(report('hitman.story.1')?.label, rows[0].name);
      assert.equal(report('hitman.story.1')?.value, rows[0].completed ? 'Completed' : rows[0].unlocked ? 'Unlocked' : 'Locked');
      if (!slot) {
        assert.equal(report('hitman.stories')?.value, '2');
        assert.equal(report('hitman.story.2')?.label, rows[1].name);
      } else assert.equal(report('hitman.story.1')?.subject, 'Applied');
    }
    assert.deepEqual(operations, ['GetEntity', 'SetProperty', 'SetProperty', 'SetProperty', 'GetEntity']);
    console.log('Verified named list, unlock, relock and completion in the exported story control.');
  } finally {
    if (worker) await worker.close();
    for (const socket of sockets) socket.destroy();
    if (server.listening) await new Promise(resolve => server.close(resolve));
    if (fs.existsSync(storedPath)) fs.unlinkSync(storedPath);
    fs.rmdirSync(dir);
  }
}
main().catch(error => { console.error(error); process.exitCode = 1; });
