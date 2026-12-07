'use strict';
// Exercises Maker's actual Create helper DLL RPC against two installed games in a fresh library.
// This script never launches, attaches to, or sends operations to either game.
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const assert = require('node:assert/strict');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');

function option(name, required = true) {
  const index = process.argv.indexOf('--' + name);
  const value = index < 0 ? null : process.argv[index + 1];
  if (!value || value.startsWith('--')) {
    if (required) throw new Error(`Provide --${name} with an absolute path.`);
    return null;
  }
  if (!path.isAbsolute(value)) throw new Error(`--${name} must be an absolute path.`);
  return path.resolve(value);
}
function hash(file) { return crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex'); }

async function main() {
  const host = option('host');
  const rustRuntime = option('rust-runtime', false);
  const targets = [
    { key: 'hitman', name: 'HITMAN Native Verification', runtime: 'HitmanGlacier', exe: option('hitman'), query: 'SignalInput' },
    { key: 'hunter', name: 'theHunter Native Verification', runtime: 'TheHunterApex', exe: option('hunter'), query: 'HealTo' }
  ];
  const output = option('output', false) || path.resolve(__dirname, '../artifacts/native-helper-verification');
  for (const file of [host, ...targets.map(target => target.exe)]) assert.ok(fs.statSync(file).isFile(), file);
  fs.mkdirSync(output, { recursive: true });
  const data = fs.mkdtempSync(path.join(output, 'library-'));
  const previousData = process.env.TRAINER_STUDIO_DATA_ROOT;
  process.env.TRAINER_STUDIO_DATA_ROOT = data;
  const bridge = new WorkerBridge(host, { requestTimeout: 180000, args: rustRuntime ? ['--runtime', rustRuntime] : [] });
  if (previousData === undefined) delete process.env.TRAINER_STUDIO_DATA_ROOT;
  else process.env.TRAINER_STUDIO_DATA_ROOT = previousData;
  const report = { scope: 'Offline helper creation only; isolated library; no game launch, attachment, injection or writes.',
    host, hostSha256: hash(host),
    hostAssemblySha256: rustRuntime ? hash(host) : hash(path.join(path.dirname(host), 'TrainerStudio.MakerHost.dll')),
    coreAssemblySha256: hash(path.join(rustRuntime ? path.join(rustRuntime, 'compiler') : path.dirname(host), 'TrainerStudio.Core.dll')),
    data, results: [], calls: [] };
  const allowed = new Set(['maker.createProject', 'maker.helper', 'maker.helper.current', 'maker.helper.members',
    'maker.complete', 'maker.compile', 'maker.project.export', 'maker.project.import', 'maker.status']);
  async function call(method, parameters = {}) {
    assert.ok(allowed.has(method), 'Unexpected action in offline verification: ' + method);
    report.calls.push(method);
    return await bridge.request(method, parameters);
  }
  bridge.on('diagnostic', value => process.stderr.write(value));
  try {
    for (const target of targets) {
      const before = hash(target.exe);
      const profile = await call('maker.createProject', { displayName: target.name, executablePath: target.exe });
      const created = await call('maker.helper', { projectId: profile.id, operationId: crypto.randomUUID() });
      assert.equal(created.cancelled, false);
      assert.equal(created.helper.runtime, target.runtime);
      const component = created.helper.inputs.find(input => path.basename(input.path) === 'TrainerStudio.NativeGameRuntime.dll');
      assert.ok(component, 'Bundled native runtime is missing from helper fingerprint inputs');
      const nativeRuntimeSha256 = hash(component.path);
      assert.equal(nativeRuntimeSha256, component.sha256.toLowerCase());
      if (target.key === 'hitman') {
        assert.equal(created.helper.nativeProviderVersion, 2);
        assert.match(created.helper.accessInstructions, /No game SDK/);
        assert.doesNotMatch(created.helper.accessInstructions, /requires a compatible ZHMModSDK/);
      }
      if (target.key === 'hunter') {
        assert.equal(created.helper.nativeProviderVersion, 2);
        const fields = await call('maker.helper.members', { projectId: profile.id, query: 'game.Player.Character.Health', kind: 'Field', available: true });
        assert.ok(fields.items.some(row => row.helperName === 'game.Player.Character.Health' && row.type.endsWith('Character')));
        const types = await call('maker.helper.members', { projectId: profile.id, query: 'CAnimalGroup', kind: 'NativeType', available: false });
        assert.ok(types.items.some(row => row.member === 'CAnimalGroup' && !row.available && !row.helperName));
      }
      assert.ok(fs.statSync(created.helper.dllPath).size > 0);
      assert.match(created.starter.script, /#r "trainer-helper:[0-9a-f]{64}"/);
      assert.ok(created.profile.files.some(file => file.relativePath.endsWith('.pdb')));
      assert.ok(created.profile.files.some(file => file.relativePath.endsWith('.cs')));
      const compiled = await call('maker.compile', { projectId: profile.id, code: created.starter.script });
      assert.equal(compiled.success, true, JSON.stringify(compiled.diagnostics));
      const code = created.starter.script + '\ngame.';
      const completion = await call('maker.complete', { projectId: profile.id, code, position: code.length });
      assert.ok(completion.items.some(item => item.text === 'Player'), 'Player completion missing');
      const members = await call('maker.helper.members', { projectId: profile.id, query: target.query, offset: 0, limit: 100 });
      assert.ok(members.total > 0, 'Expected native helper members missing');
      assert.ok(members.items.some(item => item.available), 'Qualified native operation is not advertised as available');
      const unrelated = await call('maker.helper.members', { projectId: profile.id, query: target.key === 'hitman' ? 'HealTo' : 'SignalInput', available: true });
      assert.equal(unrelated.total, 0, 'Another game’s API leaked into the helper index');
      const writeCalls = target.key === 'hitman'
        ? 'game.Player.Set("observedStringProperty", "fixture");\ngame.Player.Set("observedVectorProperty", new GlacierVector3(1, 2, 3));\ngame.Player.Set("observedColorProperty", new GlacierColorRgba(1, .5, 0, 1));\nvar listedPins = game.Player.InputPins;\nvar dispatchedPin = game.Player.SignalInput("observedPin");\nLog(dispatchedPin.DispatchCompleted);'
        : 'var healedPlayer = game.Player.HealTo((short)100);\nvar restoredPlayer = game.Player.RestoreHealth();\nLog(restoredPlayer.Health);';
      // Compile these calls only. This RPC allowlist deliberately contains no script-run operation.
      const writeCompile = await call('maker.compile', { projectId: profile.id, code: created.starter.script + '\n' + writeCalls });
      assert.equal(writeCompile.success, true, JSON.stringify(writeCompile.diagnostics));
      const playerCode = created.starter.script + '\ngame.Player.';
      const playerCompletion = await call('maker.complete', { projectId: profile.id, code: playerCode, position: playerCode.length });
      const expectedCompletions = target.key === 'hitman' ? ['InputPins', 'SignalInput', 'SignalOutput'] : ['HealTo', 'RestoreHealth'];
      for (const name of expectedCompletions) assert.ok(playerCompletion.items.some(item => item.text === name), name + ' completion missing');
      const reused = await call('maker.helper', { projectId: profile.id, operationId: crypto.randomUUID() });
      assert.equal(reused.reused, true);
      assert.equal(reused.helper.artifactId, created.helper.artifactId);
      const archive = path.join(output, target.key + '.trainer.zip');
      await call('maker.project.export', { projectId: profile.id, path: archive });
      const imported = await call('maker.project.import', { path: archive, executablePath: target.exe });
      const importedCompile = await call('maker.compile', { projectId: imported.id, code: created.starter.script });
      assert.equal(importedCompile.success, true, JSON.stringify(importedCompile.diagnostics));
      const status = await call('maker.status');
      assert.ok(!status.memory?.attached && !status.target, 'Offline creation unexpectedly attached to a game');
      assert.equal(hash(target.exe), before, 'The game executable changed during offline verification');
      const result = { key: target.key, executable: target.exe, sha256: before, runtime: created.helper.runtime,
        artifactId: created.helper.artifactId, dllPath: created.helper.dllPath, sourceDirectory: created.helper.directory,
        compiled: true, writeApiCompiled: true, completion: completion.items.map(item => item.text),
        writeCompletion: expectedCompletions, memberTotal: members.total,
        reused: true, exportImportCompiled: true, accessInstructions: created.helper.accessInstructions,
        notes: created.helper.notes, projectId: profile.id, nativeRuntimeSha256 };
      report.results.push(result);
      fs.writeFileSync(path.join(output, target.key + '-helper.json'), JSON.stringify(created, null, 2));
      console.log(JSON.stringify({ key: target.key, runtime: result.runtime, artifactId: result.artifactId, reused: true, exportImportCompiled: true }));
    }
    report.success = true;
  } catch (error) {
    report.success = false;
    report.error = error.stack;
    throw error;
  } finally {
    await bridge.close();
    fs.writeFileSync(path.join(output, 'verification.json'), JSON.stringify(report, null, 2));
  }
}
main().catch(error => { console.error(error.stack); process.exitCode = 1; });
