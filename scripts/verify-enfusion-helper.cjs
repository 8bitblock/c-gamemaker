'use strict';
// Offline end-to-end Maker check. Only 1.8.0.13 predates the standalone catalog API.
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const assert = require('node:assert/strict');
const { execFileSync } = require('node:child_process');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');
function option(name) {
  const index = process.argv.indexOf('--' + name);
  const value = index < 0 ? null : process.argv[index + 1];
  assert.ok(value && path.isAbsolute(value), `Supply --${name} with an absolute path.`);
  return path.resolve(value);
}
function hash(file) { return crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex'); }

// An optional exported project exercises the upgrade path using only a disposable library.
async function verifyProjectUpgrade(call, archive, executable, executableSha256) {
  const archiveSha256 = hash(archive);
  const previous = await call('maker.project.import', { path: archive, executablePath: executable });
  const oldStarter = previous.controls.find(control => /#r "trainer-helper:[0-9a-f]{64}"/i.test(control.script));
  assert.ok(oldStarter, 'The previous project needs a saved helper starter.');
  const previousArtifact = /#r "trainer-helper:([0-9a-f]{64})"/i.exec(oldStarter.script)[1].toLowerCase();
  const regenerated = await call('maker.helper', { projectId: previous.id, operationId: crypto.randomUUID(), protectedControlId: oldStarter.id });
  assert.equal(regenerated.reused, false, 'The old helper was reused on the updated executable.');
  assert.equal(regenerated.helper.runtime, 'ArmaReforgerEnfusion');
  assert.notEqual(regenerated.helper.artifactId, previousArtifact);
  const selected = regenerated.helper.inputs.find(input => path.relative(executable, input.path) === '');
  assert.equal(selected?.sha256.toLowerCase(), executableSha256);
  for (const control of previous.controls) {
    const restored = regenerated.profile.controls.find(item => item.id === control.id);
    assert.deepEqual(restored, control, 'A saved control changed while upgrading the imported project.');
  }
  const oldDll = regenerated.profile.files.find(file => file.sha256.toLowerCase() === previousArtifact);
  assert.ok(oldDll, 'Regeneration lost the previous helper.');
  assert.equal(hash(oldDll.storedPath), previousArtifact);
  for (const code of [oldStarter.script, regenerated.starter.script]) {
    const compiled = await call('maker.compile', { projectId: previous.id, code });
    assert.equal(compiled.success, true, JSON.stringify(compiled.diagnostics));
  }
  assert.equal(hash(archive), archiveSha256);
  return { archiveSha256, previousArtifact, regeneratedArtifact: regenerated.helper.artifactId, preservedControls: previous.controls.length };
}

async function main() {
  const host = option('host'), executable = option('game'), output = option('output');
  const rustRuntime = process.argv.includes('--rust-runtime') ? option('rust-runtime') : null;
  const previousArchive = process.argv.includes('--previous-project') ? option('previous-project') : null;
  const archive = path.join(output, 'arma-reforger.trainer.zip');
  if (previousArchive) {
    const existing = fs.realpathSync.native(previousArchive);
    assert.ok(!fs.existsSync(archive) || path.relative(existing, fs.realpathSync.native(archive)) !== '',
      'Choose a separate output directory to preserve the previous project archive.');
  }
  const executableSha256 = hash(executable);
  const legacyPlayerOnly = executableSha256 === '1d221a990fa16c78fe02f685a7ba1330be115ca93cd3b641e67e5d3f1b40d9c9';
  const core = path.join(rustRuntime ? path.join(rustRuntime, 'compiler') : path.dirname(host), 'TrainerStudio.Core.dll');
  fs.mkdirSync(output, { recursive: true });
  const library = fs.mkdtempSync(path.join(output, 'library-'));
  const report = { recordedUtc: new Date().toISOString(),
    scope: 'Offline Maker workflow. The updated catalog is queried in an isolated process after export/import. No game is launched or attached.',
    expectedMode: legacyPlayerOnly ? 'player' : 'player-and-catalog',
    host, executable, executableSha256, hostSha256: hash(host),
    hostAssemblySha256: rustRuntime ? hash(host) : hash(path.join(path.dirname(host), 'TrainerStudio.MakerHost.dll')),
    coreAssemblySha256: hash(core),
    library, calls: [], progress: [], diagnostics: [] };
  const previous = process.env.TRAINER_STUDIO_DATA_ROOT;
  process.env.TRAINER_STUDIO_DATA_ROOT = library;
  const bridge = new WorkerBridge(host, { requestTimeout: 180000, args: rustRuntime ? ['--runtime', rustRuntime] : [] });
  if (previous === undefined) delete process.env.TRAINER_STUDIO_DATA_ROOT;
  else process.env.TRAINER_STUDIO_DATA_ROOT = previous;
  const started = performance.now();
  bridge.on('event', event => {
    if (event.name === 'maker.helper.progress') report.progress.push({ elapsedMs: Math.round(performance.now() - started), ...event.data });
  });
  bridge.on('diagnostic', value => report.diagnostics.push(value));
  const allowed = new Set(['maker.createProject', 'maker.helper', 'maker.helper.current', 'maker.helper.members',
    'maker.compile', 'maker.complete', 'maker.project.export', 'maker.project.import', 'maker.status']);
  async function call(method, parameters = {}) {
    assert.ok(allowed.has(method), method);
    report.calls.push(method);
    return bridge.request(method, parameters);
  }
  try {
    const profile = await call('maker.createProject', { displayName: 'Arma Reforger', executablePath: executable });
    const generationStarted = performance.now();
    const created = await call('maker.helper', { projectId: profile.id, operationId: crypto.randomUUID() });
    report.generationElapsedMs = Math.round(performance.now() - generationStarted);
    assert.equal(created.cancelled, false);
    assert.equal(created.helper.runtime, 'ArmaReforgerEnfusion');
    assert.equal(created.reused, false, 'The new project must generate its own helper.');
    assert.ok(created.helper.nativeProviderVersion >= (legacyPlayerOnly ? 1 : 2));
    const gameInput = created.helper.inputs.find(input => path.relative(executable, input.path) === '');
    assert.equal(gameInput?.sha256.toLowerCase(), report.executableSha256, 'The helper fingerprint must include this exact executable.');
    const artifactId = created.helper.artifactId;
    assert.equal(hash(created.helper.dllPath), artifactId, 'Generated DLL differs from its artifact ID.');
    assert.ok(created.starter.script.includes(`#r "trainer-helper:${artifactId}"`), 'Starter references a different artifact.');
    const component = created.helper.inputs.find(input => path.basename(input.path).toLowerCase() === 'trainerstudio.nativegameruntime.dll');
    const componentManifest = created.helper.inputs.find(input => path.basename(input.path).toLowerCase() === 'components.json');
    assert.ok(component && componentManifest, 'Runtime DLL or manifest absent from player helper inputs.');
    report.nativeRuntimeSha256 = hash(component.path);
    assert.equal(report.nativeRuntimeSha256, component.sha256.toLowerCase());
    assert.equal(hash(componentManifest.path), componentManifest.sha256.toLowerCase());
    assert.equal(created.helper.playerValues, 3);
    assert.ok(created.profile.files.some(file => file.relativePath.endsWith('.pdb')));
    assert.ok(created.profile.files.some(file => file.relativePath.endsWith('.cs')));
    const compiled = await call('maker.compile', { projectId: profile.id, code: created.starter.script });
    assert.equal(compiled.success, true, JSON.stringify(compiled.diagnostics));
    const typedLines = [
      'EnfusionPlayerSnapshot verifiedSample = game.ReadPlayer();',
      'Log(verifiedSample.PlayerId); Log(verifiedSample.Name); Log(verifiedSample.Origin.X);',
      'Log(game.Player.Origin.Z); var verifiedDescription = game.Describe();'
    ];
    if (!legacyPlayerOnly) typedLines.push(
      'var verifiedCatalog = new ArmaReforgerCatalog();',
      'int verifiedTypes = verifiedCatalog.TypeCount, verifiedBindings = verifiedCatalog.BindingCount;',
      'var verifiedType = verifiedCatalog.FindTypes("IEntity", 0, 1)[0];',
      'var verifiedBinding = verifiedCatalog.FindBindings("IEntity.GetOrigin", 0, 1)[0];',
      'Log(verifiedType.Name); Log(verifiedBinding.DeclaringType); Log(verifiedBinding.WrapperRva);'
    );
    const typedCode = created.starter.script + '\n' + typedLines.join('\n');
    const typedCompile = await call('maker.compile', { projectId: profile.id, code: typedCode });
    assert.equal(typedCompile.success, true, JSON.stringify(typedCompile.diagnostics));
    async function completion(receiver, expected) {
      const code = typedCode + '\n' + receiver + '.';
      const result = await call('maker.complete', { projectId: profile.id, code, position: code.length });
      const names = result.items.map(item => item.text);
      for (const name of expected) assert.ok(names.includes(name), receiver + '.' + name + ' missing from completion');
      return names;
    }
    const completedNames = await completion('game.Player', ['PlayerId', 'Name', 'Origin']);
    assert.ok(!completedNames.includes('SetOrigin'), 'An unqualified native binding became a callable helper method');
    const denied = await call('maker.compile', { projectId: profile.id, code: created.starter.script + '\ngame.Player.SetOrigin(default);' });
    assert.equal(denied.success, false, 'A discovered engine setter compiled as a callable player operation.');
    assert.ok(denied.diagnostics.some(item => item.severity === 'Error' && item.message.includes('SetOrigin')), JSON.stringify(denied.diagnostics));
    if (!legacyPlayerOnly) report.catalogCompletion = await completion('verifiedCatalog', ['TypeCount', 'BindingCount', 'FindTypes', 'FindBindings']);
    function members(filter = {}) {
      return call('maker.helper.members', { projectId: profile.id, artifactId, offset: 0, limit: 1, ...filter });
    }
    for (const method of legacyPlayerOnly ? ['ReadPlayer'] : ['ReadPlayer', 'FindTypes', 'FindBindings']) {
      const available = await members({ available: true, kind: 'Method', query: method, limit: 100 });
      assert.ok(available.items.some(item => item.member === method), method + ' missing from available members');
    }
    const discovered = await members({ type: 'IEntity', kind: 'NativeBinding', query: 'GetOrigin', limit: 100 });
    assert.ok(discovered.items.some(item => item.member === 'GetOrigin' && !item.available), 'IEntity.GetOrigin registration missing');
    assert.equal((await members({ kind: 'NativeBinding', available: true })).total, 0, 'A discovered native binding is advertised as callable.');
    const bindings = await members({ kind: 'NativeBinding' });
    assert.ok(bindings.total > 0, 'No native registrations recovered.');
    const catalog = await members();
    const current = await call('maker.helper.current', { projectId: profile.id });
    assert.equal(current?.artifactId, artifactId, 'The verified generated DLL is not the current helper.');
    const reused = await call('maker.helper', { projectId: profile.id, operationId: crypto.randomUUID() });
    assert.equal(reused.reused, true);
    assert.equal(reused.helper.artifactId, created.helper.artifactId);
    await call('maker.project.export', { projectId: profile.id, path: archive });
    const imported = await call('maker.project.import', { path: archive, executablePath: executable });
    const portable = imported.files.find(file => file.relativePath.toLowerCase().endsWith('.dll') && file.sha256.toLowerCase() === artifactId);
    assert.ok(portable, 'Imported project is missing the generated DLL.');
    assert.equal(hash(portable.storedPath), artifactId, 'Imported DLL differs from the generated artifact.');
    const importedCompile = await call('maker.compile', { projectId: imported.id, code: typedCode });
    assert.equal(importedCompile.success, true, JSON.stringify(importedCompile.diagnostics));
    if (!legacyPlayerOnly) {
      const playerId = await members({ type: 'PlayerController', kind: 'NativeBinding', query: 'GetPlayerId', limit: 100 });
      assert.ok(playerId.items.some(item => item.member === 'GetPlayerId' && !item.available), 'PlayerController.GetPlayerId registration missing.');
      const probe = execFileSync('pwsh', ['-NoProfile', '-NonInteractive', '-File', path.join(__dirname, 'verify-enfusion-catalog.ps1'),
        '-Core', core, '-Helper', portable.storedPath, '-Executable', executable],
        { encoding: 'utf8', windowsHide: true, timeout: 30000 });
      report.catalogSearch = JSON.parse(probe);
      assert.equal(report.catalogSearch.executableSha256.toLowerCase(), report.executableSha256, 'Embedded evidence describes another build.');
      assert.equal(report.catalogSearch.bindingCount, bindings.total, 'Inspector and portable catalog registration counts differ.');
      const types = await members({ kind: 'NativeType' });
      assert.equal(report.catalogSearch.typeCount, types.total, 'Inspector and portable catalog type counts differ.');
    }
    if (previousArchive) report.projectUpgrade = await verifyProjectUpgrade(call, previousArchive, executable, executableSha256);
    const status = await call('maker.status');
    assert.ok(!status.memory?.attached && !status.target, 'Offline creation unexpectedly attached to a game');
    assert.equal(hash(executable), report.executableSha256, 'Executable changed during verification');
    Object.assign(report, { success: true, runtime: created.helper.runtime, artifactId: created.helper.artifactId,
      compiled: true, typedApiCompiled: true, completion: completedNames, memberTotal: catalog.total, nativeBindingCount: bindings.total,
      unqualifiedBinding: discovered.items, reused: true, exportImportCompiled: true,
      helper: created.helper, executableUnchanged: true });
    fs.writeFileSync(path.join(output, 'helper.json'), JSON.stringify(created, null, 2));
    console.log(JSON.stringify({ success: true, generationElapsedMs: report.generationElapsedMs,
      mode: report.expectedMode, artifactId: report.artifactId, memberTotal: report.memberTotal, nativeBindingCount: bindings.total,
      catalogSearch: report.catalogSearch, projectUpgrade: report.projectUpgrade, typedApiCompiled: true, reused: true, exportImportCompiled: true }));
  } catch (error) {
    report.success = false;
    report.error = error.stack;
    throw error;
  } finally {
    try { await bridge.close(); }
    finally {
      report.elapsedMs = Math.round(performance.now() - started);
      fs.writeFileSync(path.join(output, 'verification.json'), JSON.stringify(report, null, 2) + '\n');
    }
  }
}
main().catch(error => { console.error(error.stack); process.exitCode = 1; });
