'use strict';
// Restores the Bloons TD6 project in Maker if only its publication remains,
// regenerates its helper with the current generator, saves the built-in modules and publishes them.
// Close Trainer Maker and Trainer Launcher first. This never starts, attaches to or changes the game.
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const { execFileSync } = require('node:child_process');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');

const root = path.resolve(__dirname, '..');
const data = process.env.TRAINER_STUDIO_DATA_ROOT || path.join(process.env.LOCALAPPDATA, 'TrainerStudio');
const output = path.join(root, 'artifacts', 'bloons-attached-runtime-20261031');
const projectId = '4d927eac-e9f3-4f55-8d03-1282c84c7019';
const projectName = 'Bloons TD6';
// The modules reference this exact helper; regeneration must reproduce it.
const helperArtifact = '17137b155871a229c279fa368dcc739ede479b05f9f94fe12e5908fc6cc4cb36';
const bindingKey = '156057fdc4f4a0c1ae999a117fc0ea1cc593ef0d6e6904abdf29f08237c67af9';
const bindingCache = path.join(root, '.cache', 'btd6-one-click-qualification', 'helpers', 'a3a45d86-5473-4c27-a0bf-c0439028f03a', 'il2cpp-bindings', bindingKey);
const manifests = ['trainers/BloonsTD6/Builtin/Towers/controls.json', 'trainers/BloonsTD6/Builtin/Powers/controls.json'];
const read = file => JSON.parse(fs.readFileSync(file, 'utf8').replace(/^﻿/, ''));
const sha256 = file => crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex').toUpperCase();
const inside = (parent, child) => path.resolve(child).toLowerCase().startsWith(path.resolve(parent).toLowerCase() + path.sep);
function stableId(project, name) { const h = crypto.createHash('sha256').update(project + '\n' + name).digest('hex').slice(0, 32); return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`; }
function writeAtomic(file, text) { const temporary = file + '.' + crypto.randomUUID() + '.tmp'; fs.writeFileSync(temporary, text); fs.renameSync(temporary, file); }
function verifyCache(folder) {
  const manifest = read(path.join(folder, 'bindings.json'));
  assert.equal(manifest.key, bindingKey, 'Unexpected IL2CPP binding identity.');
  for (const entry of manifest.files) {
    const file = path.resolve(folder, entry.relativePath);
    assert.ok(inside(folder, file), 'Invalid IL2CPP cache path.');
    assert.equal(sha256(file), entry.sha256.toUpperCase(), 'Changed IL2CPP cache file: ' + file);
  }
  return manifest.files.length;
}

async function main() {
  const running = execFileSync('tasklist', ['/FO', 'CSV', '/NH'], { encoding: 'utf8' });
  for (const name of ['Trainer Launcher.exe', 'TrainerStudio.exe', 'TrainerStudio.MakerHost.exe', 'TrainerStudio.LauncherHost.exe'])
    if (running.includes('"' + name + '"')) throw new Error('Close Trainer Maker and Trainer Launcher before installing (' + name + ' is running).');
  fs.mkdirSync(output, { recursive: true });
  const profilesPath = path.join(data, 'profiles.json');
  const publicationPath = path.join(data, 'published', projectId, 'trainer.json');
  for (const [source, target] of [[profilesPath, 'library-before.json'], [publicationPath, 'publication-before.json']])
    if (fs.existsSync(source) && !fs.existsSync(path.join(output, target))) fs.copyFileSync(source, path.join(output, target));
  const before = read(profilesPath);
  const report = { dataRoot: data, restoredProject: false, helper: null, controls: [], excludedFiles: [], published: false, liveActionsExecuted: false };

  if (!before.profiles.some(profile => profile.id === projectId)) {
    // Only the Launcher publication remains. Rebuild the Maker project from it and point
    // each file back at Maker's own hash-verified copy where that copy still exists.
    const snapshot = read(publicationPath).profile;
    assert.equal(snapshot.id, projectId);
    const store = path.join(data, 'project-files');
    for (const file of snapshot.files) {
      const original = (file.referenceAliases || []).find(alias => inside(store, alias) && fs.existsSync(alias) && sha256(alias) === file.sha256.toUpperCase());
      if (!original) continue;
      file.referenceAliases = file.referenceAliases.filter(alias => alias !== original).concat(file.storedPath);
      file.storedPath = original;
    }
    writeAtomic(profilesPath, JSON.stringify({ ...before, profiles: [...before.profiles, snapshot] }, null, 2));
    report.restoredProject = true;
  }

  const cacheTarget = path.join(data, 'helpers', projectId, 'il2cpp-bindings', bindingKey);
  console.log('Verified ' + verifyCache(bindingCache) + ' cached IL2CPP authoring files.');
  if (!fs.existsSync(cacheTarget)) fs.cpSync(bindingCache, cacheTarget, { recursive: true, errorOnExist: true });
  verifyCache(cacheTarget);

  const bridge = new WorkerBridge(path.join(root, 'artifacts', 'current', 'launcher', 'resources', 'host', 'TrainerStudio.MakerHost.exe'), { requestTimeout: 3600000 });
  bridge.on('diagnostic', value => console.error(String(value).slice(0, 400)));
  try {
    const generated = await bridge.request('maker.helper', { projectId, operationId: crypto.randomUUID() });
    assert.equal(generated.cancelled, false, 'Helper generation was cancelled.');
    report.helper = { artifactId: generated.helper.artifactId, bindingId: generated.helper.bindingId, notes: generated.helper.notes };
    assert.equal(generated.helper.artifactId, helperArtifact, 'The regenerated helper differs from the one the modules reference. Update the module #r lines first.');
    let profile = (await bridge.request('maker.reload')).profiles.find(item => item.id === projectId);
    const names = new Set();
    for (const relative of manifests) {
      const manifest = path.join(root, relative);
      for (const item of read(manifest)) {
        assert.ok(!names.has(item.name), 'Duplicate module ' + item.name); names.add(item.name);
        const script = fs.readFileSync(path.resolve(path.dirname(manifest), item.script), 'utf8');
        const disableScript = item.disableScript ? fs.readFileSync(path.resolve(path.dirname(manifest), item.disableScript), 'utf8') : '';
        for (const code of [script, ...(disableScript ? [disableScript] : [])]) {
          assert.ok(code.includes('trainer-helper:' + helperArtifact), 'Module does not reference the current helper: ' + item.name);
          const result = await bridge.request('maker.compile', { projectId, code });
          if (!result.success) throw new Error(item.name + ': ' + JSON.stringify(result.diagnostics));
        }
        const inputs = await bridge.request('maker.inputs.preview', { code: script, disableCode: disableScript, scriptDefinesInputs: true });
        const id = stableId(projectId, item.name);
        const previous = profile.controls.find(control => control.id === id);
        await bridge.request('maker.saveControl', { projectId, control: { id, name: item.name, kind: disableScript ? 'ScriptToggle' : 'Script', script, disableScript,
          timeoutSeconds: item.timeoutSeconds ?? 60, hotkey: previous?.hotkey ?? item.hotkey ?? '', scriptDefinesInputs: true, parameters: inputs.parameters ?? [] } });
        report.controls.push({ id, name: item.name });
        console.log('Saved ' + item.name);
      }
    }
    profile = (await bridge.request('maker.reload')).profiles.find(item => item.id === projectId);
    // The generated starter is only an editing aid once real modules exist.
    const starter = profile.controls.find(control => control.id === generated.helper.starterId);
    if (starter && starter.script === generated.helper.example) await bridge.request('maker.deleteControl', { projectId, controlId: starter.id });
    // Keep earlier helpers in Maker but leave them out of the published trainer.
    for (const file of profile.files.filter(file => file.includeInNextBuild && file.relativePath.startsWith('helpers/') && !file.relativePath.startsWith('helpers/' + helperArtifact + '/'))) {
      await bridge.request('maker.files.include', { projectId, fileId: file.id, included: false });
      report.excludedFiles.push(file.relativePath);
    }
    await bridge.request('maker.project.save', { projectId, displayName: projectName, executablePath: profile.executablePath, launchExecutablePath: profile.executablePath,
      launchArguments: '', workingDirectory: path.dirname(profile.executablePath), iconPath: profile.iconPath, sourceRoot: profile.sourceRoot,
      backend: profile.backend, monoEndpoint: profile.monoEndpoint });
    const published = await bridge.request('maker.publish', { projectId });
    if (!published.success) throw new Error(published.message);
    report.published = true;

    const after = await bridge.request('maker.reload');
    const saved = after.profiles.find(item => item.id === projectId);
    assert.equal(saved.archived, false, 'The project must stay visible in Maker.');
    assert.deepEqual(saved.controls.map(control => control.name).sort(), [...names].sort(), 'Maker must hold exactly the built-in modules.');
    // Compare with the library captured before the first run, which may predate the restored project.
    const original = read(path.join(output, 'library-before.json'));
    for (const other of original.profiles.filter(item => item.id !== projectId))
      assert.deepEqual(after.profiles.find(item => item.id === other.id), other, 'Unrelated project changed: ' + other.displayName);
    const publication = read(publicationPath).profile;
    assert.deepEqual(publication.controls.map(control => control.name).sort(), [...names].sort(), 'The publication must hold exactly the built-in modules.');
    assert.ok(publication.files.every(file => file.relativePath.startsWith('helpers/' + helperArtifact + '/')), 'The publication must only ship the current helper.');
    report.publication = { controls: publication.controls.length, files: publication.files.map(file => file.relativePath) };
  } finally { await bridge.close(); }
  fs.writeFileSync(path.join(output, 'install-report.json'), JSON.stringify(report, null, 2));
  console.log(JSON.stringify({ restoredProject: report.restoredProject, helper: report.helper?.artifactId, controls: report.controls.length, excluded: report.excludedFiles.length, published: report.published }));
}
main().catch(error => { console.error(error.stack || error); process.exitCode = 1; });
