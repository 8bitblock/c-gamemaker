'use strict';
// Checks the published Bloons TD6 trainer through the real LauncherHost.
// Read-only by default. Run --live in a paused Bloons TD6 single-player match for repeatable balances.
// It inspects the match, sets cash to 5,000, adds 1,000, sets 300 lives and checks the balances through Trainer Launcher.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');

const root = path.resolve(__dirname, '..');
const projectId = '4d927eac-e9f3-4f55-8d03-1282c84c7019';
const output = path.join(root, 'artifacts', 'bloons-attached-runtime-20261031');
const live = process.argv.includes('--live');

function verifyControls(published) {
  const modules = [];
  const normalize = code => code.replaceAll('\r\n', '\n').trimEnd();
  for (const group of ['Towers', 'Powers']) {
    const folder = path.join(root, 'trainers', 'BloonsTD6', 'Builtin', group);
    const manifest = JSON.parse(fs.readFileSync(path.join(folder, 'controls.json'), 'utf8'));
    assert.ok(Array.isArray(manifest) && manifest.length, 'Missing ' + group + ' options.');
    const readScript = file => normalize(fs.readFileSync(path.join(folder, file), 'utf8'));
    for (const item of manifest) {
      const controls = published.filter(control => control.name === item.name);
      assert.equal(controls.length, 1, 'Expected one published ' + item.name);
      assert.equal(controls[0].kind, item.kind, item.name + ' kind');
      assert.ok(normalize(controls[0].script) === readScript(item.script), item.name + ' has different action code.');
      const off = item.disableScript ? readScript(item.disableScript) : '';
      assert.ok(normalize(controls[0].disableScript || '') === off, item.name + ' has different disable code.');
      modules.push(item.name);
    }
  }
  assert.equal(new Set(modules).size, modules.length, 'Duplicate option in the Bloons manifests.');
  return modules;
}

async function main() {
  const bridge = new WorkerBridge(path.join(root, 'artifacts', 'current', 'launcher', 'resources', 'host', 'TrainerStudio.LauncherHost.exe'), { requestTimeout: 180000 });
  const events = [];
  bridge.on('event', event => { if (event.name.startsWith('launcher.script')) events.push(event); });
  const report = { live, trainer: null, actions: [] };
  try {
    const library = await bridge.request('launcher.library');
    assert.ok(library.trainers.find(item => item.id === projectId)?.published, 'The Bloons trainer must be published.');
    const detail = await bridge.request('launcher.open', { id: projectId });
    assert.equal(detail.buildMatches, true, 'The publication must match the installed game build.');
    const verifiedControls = verifyControls(detail.controls);
    report.trainer = { name: detail.name, controls: detail.controls.length, buildMatches: detail.buildMatches, verifiedControls };
    if (live) {
      const attached = await bridge.request('launcher.attach', { id: projectId });
      report.trainer.processId = attached.target?.processId ?? attached.processId;
      for (const [name, inputs] of [['Inspect Match', {}], ['Set Match Cash', { cash: '5000' }], ['Add Match Cash', { amount: '1000' }], ['Set Match Lives', { lives: '300' }], ['Inspect Match', {}]]) {
        const control = detail.controls.find(item => item.name === name);
        const start = events.length;
        const activated = await bridge.request('launcher.activate', { id: projectId, controlId: control.id, inputs });
        assert.ok(activated.success, activated.message || name + ' was not started.');
        const deadline = Date.now() + 90000;
        let finished;
        while (!finished && Date.now() < deadline) {
          finished = events.slice(start).find(event => event.name === 'launcher.scriptRun' &&
            event.data.controlId === control.id && event.data.status.running === false)?.data;
          if (!finished) await new Promise(resolve => setTimeout(resolve, 200));
        }
        const runEvents = events.slice(start).filter(event => event.data?.runId === finished?.runId);
        const logs = runEvents.filter(event => event.name === 'launcher.scriptLog').map(event => event.data.message);
        const state = finished?.status?.state ?? finished?.state ?? 'timeout';
        report.actions.push({ name, state, error: finished?.status?.error ?? finished?.error ?? null, logs });
        assert.equal(state, 'completed', name + ' did not complete: ' + JSON.stringify(finished));
        if (name === 'Inspect Match' && report.actions.length > 1) {
          const observations = new Map(runEvents.filter(event => event.name === 'launcher.scriptObservation')
            .map(event => [event.data.key, event.data.value]));
          assert.equal(observations.get('btd6.cash'), '6000', 'Final match cash');
          assert.equal(observations.get('btd6.lives'), '300', 'Final match lives');
        }
      }
      await bridge.request('launcher.detach');
    }
  } finally { await bridge.close(); }
  fs.mkdirSync(output, { recursive: true });
  fs.writeFileSync(path.join(output, live ? 'launcher-live.json' : 'launcher-check.json'), JSON.stringify(report, null, 2));
  console.log(JSON.stringify(report, null, 2));
}
main().catch(error => { console.error(error.stack || error); process.exitCode = 1; });
