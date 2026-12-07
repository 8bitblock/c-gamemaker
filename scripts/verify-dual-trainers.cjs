'use strict';
// Read-only delivery check. Never launches, attaches to, or changes a game.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');

async function main() {
  const input = process.argv[2];
  if (!input || !path.isAbsolute(input)) throw new Error('Usage: node scripts/verify-dual-trainers.cjs <absolute trainers.json>');
  const summary = JSON.parse(fs.readFileSync(input, 'utf8').replace(/^\uFEFF/, ''));
  assert.equal(summary.applied, true, 'Install the trainers before checking their launcher publications.');
  process.env.TRAINER_STUDIO_DATA_ROOT = summary.dataRoot;
  const host = path.join(path.dirname(summary.launcher), 'resources/host/TrainerStudio.LauncherHost.exe');
  const bridge = new WorkerBridge(host);
  try {
    const library = await bridge.request('launcher.library');
    const trainers = [];
    for (const expected of [summary.bloons, summary.barotrauma]) {
      const tile = library.trainers.find(item => item.id === expected.id);
      assert.ok(tile?.published, `${expected.name} must be published in Launcher.`);
      const detail = await bridge.request('launcher.open', { id: expected.id });
      assert.equal(detail.buildMatches, true, `${expected.name} must match the installed game build.`);
      assert.equal(detail.attached, false, 'Verification must stay unattached.');
      assert.ok(detail.controls.length >= 15);
      assert.deepEqual(detail.controls.map(control => control.name), expected.controls);
      assert.ok(detail.controls.every(control => control.script.trim().length > 0));
      trainers.push({ id: detail.id, name: detail.name, controls: detail.controls.length,
        adjustableControls: detail.controls.filter(control => control.parameters.length > 0).length,
        buildMatches: detail.buildMatches });
    }
    const original = JSON.parse(fs.readFileSync(path.join(path.dirname(input), 'library-before.json'), 'utf8').replace(/^\uFEFF/, ''));
    const current = JSON.parse(fs.readFileSync(path.join(summary.dataRoot, 'profiles.json'), 'utf8').replace(/^\uFEFF/, ''));
    for (const profile of original.profiles) {
      assert.deepEqual(current.profiles.find(candidate => candidate.id === profile.id), profile,
        `Existing project ${profile.displayName} must remain unchanged.`);
    }
    const report = { trainers, preservedProjects: original.profiles.map(profile => ({ id: profile.id, name: profile.displayName })),
      warnings: library.warnings, liveActionsExecuted: false };
    fs.writeFileSync(path.join(path.dirname(input), 'launcher-verification.json'), JSON.stringify(report, null, 2), { flag: 'wx' });
    console.log(JSON.stringify(report, null, 2));
  } finally { await bridge.close(); }
}
main().catch(error => { console.error(error); process.exitCode = 1; });
