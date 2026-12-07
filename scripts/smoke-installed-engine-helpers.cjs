'use strict';
// Read-only installed-game metadata; all projects/helpers use a fresh disposable Maker library.
// Usage: node scripts/smoke-installed-engine-helpers.cjs <package-or-host> <output> <gmod.exe> <FPSAimTrainer-Win64-Shipping.exe>
// No launch/attach/runtime-install RPC is permitted in this harness.
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');
const { randomUUID, createHash } = require('node:crypto');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');

assert.equal(process.argv.length, 6,
  'Usage: node scripts/smoke-installed-engine-helpers.cjs <package-or-host> <output> <gmod.exe> <FPSAimTrainer-Win64-Shipping.exe>');
const [packageRoot, output, gmod, fps] = process.argv.slice(2).map(value => path.resolve(value));
const host = packageRoot.toLowerCase().endsWith('.exe') ? packageRoot
  : path.join(packageRoot, 'launcher/resources/host/TrainerStudio.MakerHost.exe');
const library = path.join(output, 'library-' + randomUUID());
for (const file of [host, gmod, fps]) assert.ok(fs.statSync(file).isFile(), 'Missing executable: ' + file);
fs.mkdirSync(output, { recursive: true });
const report = {
  startedAt: new Date().toISOString(), host, library,
  mode: 'Installed files inspected read-only. Disposable projects only. No game launch, attachment, runtime installation or user-library access.',
  checks: [], games: [], success: false
};
const allowedMethods = new Set(['maker.status', 'maker.library', 'maker.createProject', 'maker.project.save',
  'maker.helper', 'maker.helper.members', 'maker.compile', 'maker.complete', 'maker.run']);
const saveReport = () => fs.writeFileSync(path.join(output, 'report.json'), JSON.stringify(report, null, 2));
const hash = file => new Promise((resolve, reject) => {
  const digest = createHash('sha256'), stream = fs.createReadStream(file);
  stream.on('data', bytes => digest.update(bytes)); stream.on('error', reject);
  stream.on('end', () => resolve(digest.digest('hex')));
});

function createBridge() {
  const previous = process.env.TRAINER_STUDIO_DATA_ROOT;
  process.env.TRAINER_STUDIO_DATA_ROOT = library;
  try { return new WorkerBridge(host, { requestTimeout: 600000 }); }
  finally {
    if (previous === undefined) delete process.env.TRAINER_STUDIO_DATA_ROOT;
    else process.env.TRAINER_STUDIO_DATA_ROOT = previous;
  }
}

function sourceWorkingDirectory(executable) {
  let directory = path.dirname(executable);
  for (let i = 0; i < 5; i++) {
    if (fs.existsSync(path.join(directory, 'garrysmod', 'gameinfo.txt'))) return directory;
    const parent = path.dirname(directory);
    if (parent === directory) break;
    directory = parent;
  }
  throw new Error('The selected Garry\'s Mod executable has no nearby garrysmod/gameinfo.txt.');
}

function outputSizes(directory) {
  const files = [], pending = [directory];
  while (pending.length) {
    const folder = pending.pop();
    for (const entry of fs.readdirSync(folder, { withFileTypes: true })) {
      assert.ok(!entry.isSymbolicLink(), 'Unexpected link in generated helper');
      const file = path.join(folder, entry.name);
      if (entry.isDirectory()) pending.push(file);
      else if (entry.isFile()) files.push({ file: path.relative(directory, file), bytes: fs.statSync(file).size });
    }
  }
  return { fileCount: files.length, totalBytes: files.reduce((sum, file) => sum + file.bytes, 0),
    largest: files.sort((a, b) => b.bytes - a.bytes).slice(0, 5) };
}

async function offlineRun(maker, request, projectId, code) {
  const logs = [];
  let runId, listener, timer;
  const done = new Promise((resolve, reject) => {
    timer = setTimeout(() => reject(new Error('Offline starter timed out')), 60000);
    listener = event => {
      if (event.name === 'script.state' && event.data.running) runId = event.data.runId;
      if (event.name === 'script.log' && event.data.runId === runId) logs.push(event.data.message);
      if (event.name === 'script.state' && !event.data.running && event.data.runId === runId) resolve(event.data);
    };
    maker.on('event', listener);
  });
  done.catch(() => {});
  try {
    const started = await request('maker.run', { projectId, code, offline: true, timeoutSeconds: 30 });
    assert.equal(started.success, true, JSON.stringify(started));
    const outcome = await done;
    assert.ok(runId, 'Offline starter did not report a run ID');
    assert.equal(outcome.state, 'completed', JSON.stringify(outcome));
    return { state: outcome.state, runId, logs };
  } finally { clearTimeout(timer); maker.off('event', listener); }
}

async function main() {
  let maker;
  try {
    report.packageHashes = {};
    for (const name of ['TrainerStudio.MakerHost.exe', 'TrainerStudio.MakerHost.dll', 'TrainerStudio.Core.dll']) {
      const file = path.join(path.dirname(host), name);
      if (fs.existsSync(file)) report.packageHashes[name] = await hash(file);
    }
    maker = createBridge();
    const request = (method, parameters = {}) => {
      assert.ok(allowedMethods.has(method), 'Unexpected RPC: ' + method);
      if (method === 'maker.run') assert.equal(parameters.offline, true, 'Every run must be offline');
      return maker.request(method, parameters);
    };
    maker.on('diagnostic', message => console.error(message.trim()));
    const lastStages = new Map();
    maker.on('event', event => {
      if (event.name !== 'maker.helper.progress') return;
      const { projectId, stage, message } = event.data;
      if (lastStages.get(projectId) === stage) return;
      lastStages.set(projectId, stage);
      console.log('[helper] ' + stage + ': ' + message);
    });
    const initial = await request('maker.library');
    assert.equal(initial.profiles.length, 0, 'The smoke library must be new and empty');

    for (const game of [
      { label: 'GarrysMod', executable: gmod, engine: 'Source', group: 'Scripts',
        query: 'gamemodes/base/entities/effects/base.lua',
        location: 'garrysmod/gamemodes/base/entities/effects/base.lua',
        resourcePath: 'gamemodes/base/entities/effects/base.lua',
        launchArguments: '-game garrysmod', workingDirectory: sourceWorkingDirectory(gmod) },
      { label: 'FPSAimTrainer', executable: fps, engine: 'Unreal Engine', group: 'Maps',
        query: 'Content/Application/Maps/FrontEnd.umap',
        location: 'Content/Paks/FPSAimTrainer-WindowsNoEditor.pak!/FPSAimTrainer/Content/Application/Maps/FrontEnd.umap',
        resourcePath: '/Game/Application/Maps/FrontEnd' }
    ]) {
      console.log('[start] ' + game.label);
      const began = performance.now();
      const item = { label: game.label, executable: game.executable, expectedEngine: game.engine, checks: [] };
      report.games.push(item); saveReport();
      let profile = await request('maker.createProject', { displayName: game.label + ' installed smoke', executablePath: game.executable });
      item.projectId = profile.id;
      if (game.launchArguments) {
        await request('maker.project.save', { projectId: profile.id, displayName: profile.displayName,
          executablePath: game.executable, launchExecutablePath: game.executable, launchArguments: game.launchArguments,
          workingDirectory: game.workingDirectory, iconPath: profile.iconPath || '', sourceRoot: profile.sourceRoot || '',
          backend: profile.backend, monoEndpoint: profile.monoEndpoint });
      }
      const generating = performance.now();
      const created = await request('maker.helper', { projectId: profile.id, operationId: randomUUID() });
      item.generationMs = Math.round(performance.now() - generating);
      assert.equal(created.helper.projectEngine, game.engine);
      assert.ok(created.helper.nativeProviderVersion >= 5);
      assert.ok(created.helper.projectResourceCount >= 1000, 'Installed game should exercise a large catalog');
      assert.match(created.starter.script, /game\.Resources\./);
      item.engine = created.helper.projectEngine;
      item.artifactId = created.helper.artifactId;
      item.resourceCount = created.helper.projectResourceCount;
      const helperRelative = path.relative(library, created.helper.directory);
      assert.ok(helperRelative && !path.isAbsolute(helperRelative) && helperRelative !== '..' && !helperRelative.startsWith('..' + path.sep),
        'Generated helper must stay in the disposable library');
      item.generatedFiles = outputSizes(created.helper.directory);
      item.catalogNotes = created.helper.notes.filter(note => /directory|budget|offline|project|index|mount|encrypt|unreal|source|package/i.test(note)).slice(0, 20);
      item.checks.push('Complete helper DLL generated and committed'); saveReport();

      const compile = await request('maker.compile', { projectId: profile.id, code: created.starter.script });
      assert.equal(compile.success, true, JSON.stringify(compile.diagnostics));
      item.checks.push('Generated starter compiles');
      const rows = await request('maker.helper.members', { projectId: profile.id, kind: 'ProjectResource', limit: 20 });
      assert.equal(rows.total, item.resourceCount);
      assert.ok(rows.items.every(row => row.helperName.startsWith('game.Resources.')));
      const selected = await request('maker.helper.members', { projectId: profile.id, query: game.query, kind: 'ProjectResource', limit: 100 });
      const row = selected.items.find(entry => entry.signature === game.location);
      assert.ok(row, 'Expected installed resource missing: ' + game.location);
      assert.match(row.helperName, /^game\.Resources\./);
      item.namedResource = { expression: row.helperName, location: game.location, resourcePath: game.resourcePath };

      const completionCode = created.starter.script + '\ngame.Resources.';
      const completion = await request('maker.complete', { projectId: profile.id, code: completionCode, position: completionCode.length });
      assert.ok(completion.items.some(entry => entry.text === game.group), 'Resource category completion missing');
      item.completionCategories = completion.items.map(entry => entry.text).filter(text => !text.includes('(')).slice(0, 30);
      item.checks.push('Large catalog indexed and game.Resources. completion available');

      const runnable = created.starter.script + `
var smokeResource = ${row.helperName};
if (game.Project.Engine != ${JSON.stringify(game.engine)}) throw new System.Exception("Unexpected engine");
if (game.Project.Entries.Count != ${item.resourceCount}) throw new System.Exception("Unexpected catalog count");
if (smokeResource.Location != ${JSON.stringify(game.location)}) throw new System.Exception("Unexpected stored location");
if (smokeResource.ResourcePath != ${JSON.stringify(game.resourcePath)}) throw new System.Exception("Unexpected engine path");
if (game.Project.GetByLocation(smokeResource.Location).ResourcePath != smokeResource.ResourcePath) throw new System.Exception("Location lookup mismatch");
Log("SMOKE_RESOURCE " + smokeResource.ResourcePath);
Log("SMOKE_COUNT " + game.Project.Entries.Count);
`;
      const ran = await offlineRun(maker, request, profile.id, runnable);
      assert.ok(ran.logs.includes('SMOKE_RESOURCE ' + game.resourcePath));
      assert.ok(ran.logs.includes('SMOKE_COUNT ' + item.resourceCount));
      item.offline = { state: ran.state, logs: ran.logs.slice(-8) };
      item.checks.push('Starter and named-resource lookup run offline with exact engine/count/path assertions');
      const status = await request('maker.status');
      assert.ok(!status.target && !status.memory?.attached);
      item.elapsedMs = Math.round(performance.now() - began);
      item.success = true;
      saveReport();
      console.log('[passed] ' + game.label + ': ' + item.resourceCount + ' resources in ' + item.elapsedMs + ' ms');
    }
    const final = await request('maker.library');
    assert.equal(final.profiles.length, 2);
    report.checks.push('Exactly two disposable projects; installed executables were never launched or attached',
      'Packaged Maker RPC generated complete real-game helpers, compiled starters, completed resource categories and ran named lookups offline');
    report.success = true;
  } catch (error) { report.error = error.stack; throw error; }
  finally {
    try { if (maker) await maker.close(); }
    catch (error) { report.success = false; report.error = error.stack; throw error; }
    finally { report.finishedAt = new Date().toISOString(); saveReport(); }
  }
  console.log(JSON.stringify({ success: true, report: path.join(output, 'report.json'),
    games: report.games.map(({ label, resourceCount, generationMs, elapsedMs }) => ({ label, resourceCount, generationMs, elapsedMs })) }));
}
main().catch(error => { console.error(error); process.exitCode = 1; });
