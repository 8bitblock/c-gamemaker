'use strict';
// Rebuild existing portable deliveries without replacing their richer content with Maker drafts.
// The normal packaged Maker validates/compiles each detached snapshot. No game is started.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const { execFileSync } = require('node:child_process');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');
const repository = path.resolve(__dirname, '..');
const auditRoot = path.join(repository, 'artifacts/trainer-rebuild-20261115');
const packageRoot = path.join(repository, 'artifacts/rebinding-20261114');
const mode = process.argv[2];
assert.ok(['--prepare', '--build', '--verify-player', '--install'].includes(mode), 'Usage: node scripts/rebuild-exported-trainers.cjs --prepare|--build|--verify-player|--install');
const readJson = file => JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, ''), (_key, value, context) =>
  typeof value === 'number' && !Number.isSafeInteger(value) ? JSON.rawJSON(context.source) : value);
const writeJson = (file, value) => { fs.mkdirSync(path.dirname(file), { recursive: true }); fs.writeFileSync(file, JSON.stringify(value, null, 2)); };
function consume(file, offset, length, callback) {
  const fd = fs.openSync(file, 'r'), buffer = Buffer.alloc(1024 * 1024);
  try { while (length > 0) { const count = fs.readSync(fd, buffer, 0, Math.min(length, buffer.length), offset); assert.ok(count); callback(buffer.subarray(0, count)); offset += count; length -= count; } }
  finally { fs.closeSync(fd); }
}
function hash(file, offset = 0, length = fs.statSync(file).size) {
  const digest = crypto.createHash('sha256'); consume(file, offset, length, chunk => digest.update(chunk)); return digest.digest('hex');
}
function safeInside(root, relative) {
  const name = relative.replaceAll('\\', '/');
  assert.ok(!path.isAbsolute(name) && !name.includes(':') && !/[\x00-\x1f]/.test(name) && name.split('/').every(part => part && part !== '.' && part !== '..'), 'Unsafe bundle path: ' + relative);
  return path.join(root, ...name.split('/'));
}
function footer(file) {
  const bytes = Buffer.alloc(112), fd = fs.openSync(file, 'r'), size = fs.fstatSync(fd).size;
  try { assert.ok(size >= bytes.length); assert.equal(fs.readSync(fd, bytes, 0, bytes.length, size - bytes.length), bytes.length); } finally { fs.closeSync(fd); }
  assert.equal(bytes.toString('ascii', 0, 16), 'TRAINERBUNDLE01!'); assert.equal(bytes.readInt32LE(16), 1); assert.equal(bytes.readUInt32LE(108), 0);
  const [stub, runtime, content] = [20, 28, 36].map(offset => Number(bytes.readBigInt64LE(offset)));
  assert.ok([stub, runtime, content].every(length => Number.isSafeInteger(length) && length > 0) && stub + runtime + content + 112 === size);
  return { stub, runtime, content, runtimeSha256: bytes.subarray(44, 76).toString('hex'), contentSha256: bytes.subarray(76, 108).toString('hex'),
    buildId: crypto.createHash('sha256').update(bytes.subarray(44, 108)).digest('hex') };
}
function extractContent(file, directory) {
  const layout = footer(file), archive = directory + '.zip'; fs.mkdirSync(path.dirname(directory), { recursive: true });
  if (!fs.existsSync(archive)) {
    const output = fs.openSync(archive, 'wx');
    try { consume(file, layout.stub + layout.runtime, layout.content, chunk => { let position = 0; while (position < chunk.length) position += fs.writeSync(output, chunk, position, chunk.length - position); }); }
    finally { fs.closeSync(output); }
  }
  assert.equal(hash(archive), layout.contentSha256);
  if (!fs.existsSync(directory)) {
    const names = execFileSync('tar.exe', ['-tf', archive], { encoding: 'utf8', windowsHide: true }).trim().split(/\r?\n/);
    for (const name of names) safeInside(directory, name.replace(/\/$/, ''));
    fs.mkdirSync(directory); execFileSync('tar.exe', ['-xf', archive, '-C', directory], { windowsHide: true });
  }
  return { layout, manifest: readJson(path.join(directory, 'bundle.json')) };
}
function relocate(root, uri) { assert.ok(uri.startsWith('bundle:'), 'Expected a bundled asset: ' + uri); return safeInside(root, uri.slice(7)); }
function prepareSnapshot(group) {
  const { manifest } = extractContent(group.source, group.originalDirectory);
  assert.equal(manifest.bundleId, group.bundleId); assert.deepEqual(manifest.projectIds, group.projectIds);
  const original = manifest.projectIds.map(id => readJson(path.join(group.originalDirectory, 'documents', id + '.json')).profile);
  const profiles = original.map(profile => readJson(path.join(group.originalDirectory, 'documents', profile.id + '.json')).profile);
  for (const profile of profiles) {
    assert.equal(profile.archived, false, 'An exported project should remain active');
    if (profile.iconPath) profile.iconPath = relocate(group.originalDirectory, profile.iconPath);
    for (const file of profile.files) { file.storedPath = relocate(group.originalDirectory, file.storedPath); assert.equal(hash(file.storedPath), file.sha256.toLowerCase()); }
    for (const adapter of profile.adapters) adapter.assetRoot = relocate(group.originalDirectory, adapter.assetRoot);
  }
  writeJson(path.join(group.dataRoot, 'profiles.json'), { schemaVersion: 3, profiles });
  return { profiles, original };
}
function bridge(executable, environment) {
  const previous = { ...process.env };
  try { Object.assign(process.env, environment); return new WorkerBridge(executable, { requestTimeout: 30 * 60 * 1000 }); }
  finally { for (const key of Object.keys(process.env)) if (!(key in previous)) delete process.env[key]; Object.assign(process.env, previous); }
}
function assertPreserved(expected, actual, trail = '') {
  if (Array.isArray(expected)) { assert.ok(Array.isArray(actual), trail); assert.equal(actual.length, expected.length, trail); expected.forEach((item, index) => assertPreserved(item, actual[index], trail + '[' + index + ']')); }
  else if (expected !== null && typeof expected === 'object') {
    assert.ok(actual !== null && typeof actual === 'object', trail);
    for (const [key, value] of Object.entries(expected)) { if (key === 'runtimeRebinding') continue; assertPreserved(value, actual[key], trail + '.' + key); }
  } else assert.deepEqual(actual, expected, trail);
}
function verifyCandidate(group, original, template, built) {
  const extracted = path.join(group.work, 'candidate-content');
  const { manifest, layout } = extractContent(group.candidate, extracted);
  assert.equal(layout.buildId, built.buildId); assert.equal(layout.runtimeSha256, template.runtimeSha256.toLowerCase());
  assert.equal(hash(group.candidate, 0, layout.stub), template.stubSha256.toLowerCase());
  assert.equal(hash(group.candidate, layout.stub, layout.runtime), template.runtimeSha256.toLowerCase());
  assert.equal(manifest.bundleId, group.bundleId); assert.deepEqual(manifest.projectIds, group.projectIds);
  const projects = [];
  for (const profile of original) {
    const copy = readJson(path.join(extracted, 'documents', profile.id + '.json')).profile;
    for (const [key, value] of Object.entries(profile))
      if (!['controls', 'files', 'adapters', 'iconPath', 'sourceRoot'].includes(key)) assertPreserved(value, copy[key], profile.displayName + '.' + key);
    if (profile.iconPath) assert.equal(hash(relocate(extracted, copy.iconPath)), hash(relocate(group.originalDirectory, profile.iconPath)));
    else assert.equal(copy.iconPath, profile.iconPath);
    assertPreserved(profile.controls, copy.controls, profile.displayName + '.controls');
    assert.deepEqual(copy.files.map(file => file.id), profile.files.map(file => file.id));
    for (let index = 0; index < profile.files.length; index++) {
      const expected = profile.files[index], actual = copy.files[index];
      assert.equal(actual.relativePath, expected.relativePath); assert.equal(actual.sha256, expected.sha256); assert.equal(actual.size, expected.size);
      assert.equal(hash(relocate(extracted, actual.storedPath)), expected.sha256.toLowerCase());
    }
    assert.deepEqual(copy.adapters.map(adapter => adapter.id), profile.adapters.map(adapter => adapter.id));
    for (let index = 0; index < profile.adapters.length; index++) {
      const expected = profile.adapters[index], actual = copy.adapters[index];
      for (const [key, value] of Object.entries(expected)) if (key !== 'assetRoot') assertPreserved(value, actual[key], profile.displayName + '.adapter.' + key);
      assertPreserved(expected.commands, actual.commands); assert.deepEqual(actual.assets, expected.assets);
      for (const asset of actual.assets) assert.equal(hash(safeInside(relocate(extracted, actual.assetRoot), asset.relativePath)), asset.sha256.toLowerCase());
    }
    projects.push({ id: copy.id, name: copy.displayName, controls: copy.controls.length, eligible: copy.controls.filter(control => control.runtimeRebinding?.bindings?.length).length,
      eligibleControls: copy.controls.filter(control => control.runtimeRebinding?.bindings?.length).map(control => control.name),
      acceptedBuildControls: copy.controls.filter(control => !control.runtimeRebinding?.bindings?.length).map(control => control.name) });
  }
  return { buildId: layout.buildId, runtimeSha256: layout.runtimeSha256, sha256: hash(group.candidate), bytes: fs.statSync(group.candidate).size, projects,
    checks: ['same bundle and project identities', 'all original controls/scripts/inputs/hotkeys preserved', 'all bundled runtime asset hashes preserved', 'current player runtime and bootstrap hash', 'rebinding manifests generated by packaged Maker'] };
}
async function main() {
  const inventory = readJson(path.join(auditRoot, 'inventory.json'));
  const rows = process.argv.includes('--additional-only') ? inventory.additionalCopies : [...inventory.outputs, ...(inventory.additionalCopies || [])];
  assert.ok(rows?.length); assert.equal(new Set(rows.map(row => path.resolve(row.path).toLowerCase())).size, rows.length);
  const workRoot = path.join(auditRoot, 'work'); fs.mkdirSync(workRoot, { recursive: true });
  const groups = new Map();
  for (const row of rows) {
    const key = row.bundleId + '-' + row.contentSha256.slice(0, 12);
    if (!groups.has(key)) { const work = path.join(workRoot, key); groups.set(key, { key, source: row.path, bundleId: row.bundleId, projectIds: row.projectIds, work,
      originalDirectory: path.join(work, 'original-content'), dataRoot: path.join(work, 'maker'), candidate: path.join(work, 'Rebuilt Trainer.exe'), outputs: [] }); }
    groups.get(key).outputs.push(row);
  }
  const reportFile = path.join(auditRoot, mode === '--prepare' ? (process.argv.includes('--additional-only') ? 'preparation-additional.json' : 'preparation.json') : 'rebuild-report.json');
  const report = ['--install', '--verify-player'].includes(mode) ? readJson(reportFile) : { startedUtc: new Date().toISOString(), packageRoot, mode, groups: [] };
  if (mode === '--verify-player') {
    assert.equal(report.groups.length, groups.size);
    const extraction = readJson(path.join(auditRoot, 'ui-extraction.json'));
    const host = path.join(extraction.runtimeDirectory, 'resources/host/TrainerStudio.LauncherHost.exe');
    assert.equal(hash(host), hash(path.join(packageRoot, 'launcher/resources/host/TrainerStudio.LauncherHost.exe')));
    for (const group of report.groups) {
      assert.equal(hash(group.candidate), group.verification.sha256);
      const content = path.join(group.work, 'candidate-content'), data = path.join(content, 'data');
      const profiles = [];
      for (const id of group.projectIds) {
        const snapshot = readJson(path.join(content, 'documents', id + '.json')), profile = snapshot.profile;
        if (profile.iconPath) profile.iconPath = relocate(content, profile.iconPath);
        for (const file of profile.files) file.storedPath = relocate(content, file.storedPath);
        for (const adapter of profile.adapters) adapter.assetRoot = relocate(content, adapter.assetRoot);
        writeJson(path.join(data, 'published', id, 'trainer.json'), snapshot); profiles.push(profile);
      }
      const launcher = bridge(host, { TRAINER_STUDIO_PORTABLE: '1', TRAINER_STUDIO_DATA_ROOT: data, TRAINER_STUDIO_STATE_ROOT: path.join(group.work, 'player-state') });
      try {
        const library = await launcher.request('launcher.library');
        assert.deepEqual(library.warnings, [], JSON.stringify(library));
        assert.deepEqual([...library.trainers.map(item => item.id)].sort(), [...group.projectIds].sort());
        for (const profile of profiles) {
          const detail = await launcher.request('launcher.open', { id: profile.id });
          assert.equal(detail.published, true); assert.equal(detail.attached, false); assert.equal(detail.buildMatches, true);
          assert.deepEqual(detail.controls.map(control => [control.id, control.name, control.script, control.disableScript, control.hotkey]),
            profile.controls.map(control => [control.id, control.name, control.script, control.disableScript, control.hotkey]));
          for (const control of profile.controls.filter(control => control.runtimeRebinding?.bindings?.length))
            assert.ok(detail.compatibleControlIds.includes(control.id), 'Player rejected exported rebinding manifest: ' + control.name);
        }
        group.playerVerifiedUtc = new Date().toISOString();
        group.verification.checks.push('packaged Launcher loads every trainer and recognizes all rebinding manifests without attachment');
        writeJson(reportFile, report); console.log('Player verified: ' + path.basename(group.source));
      } finally { await launcher.close(); }
    }
    return;
  }
  if (mode === '--install') {
    assert.equal(report.groups.length, groups.size); assert.ok(report.groups.every(group => group.verification && group.playerVerifiedUtc));
    // Complete all source/candidate checks before replacing the first delivery.
    for (const group of report.groups) {
      assert.equal(hash(group.candidate), group.verification.sha256);
      for (const output of group.outputs) assert.ok([output.sha256, group.verification.sha256].includes(hash(output.path)), 'Original export changed: ' + output.path);
    }
    const backupRoot = path.join(auditRoot, 'previous'); fs.mkdirSync(backupRoot, { recursive: true });
    for (const group of report.groups) for (const output of group.outputs) {
      const backup = path.join(backupRoot, crypto.createHash('sha256').update(output.path.toLowerCase()).digest('hex').slice(0, 12) + '-' + path.basename(output.path));
      if (!fs.existsSync(backup)) { assert.equal(hash(output.path), output.sha256, 'Cannot recreate an original backup from a rebuilt EXE'); fs.copyFileSync(output.path, backup, fs.constants.COPYFILE_EXCL); }
      assert.equal(hash(backup), output.sha256); output.backup = backup;
    }
    writeJson(reportFile, report);
    for (const group of report.groups) for (const output of group.outputs) {
      if (hash(output.path) === group.verification.sha256) {
        output.installedSha256 = group.verification.sha256; output.installedUtc ||= new Date().toISOString(); writeJson(reportFile, report); continue;
      }
      const replacement = path.join(path.dirname(output.path), '.trainer-refresh-' + crypto.randomUUID() + '.tmp');
      fs.copyFileSync(group.candidate, replacement, fs.constants.COPYFILE_EXCL); assert.equal(hash(replacement), group.verification.sha256);
      assert.equal(hash(output.path), output.sha256, 'Original export changed before replacement');
      fs.renameSync(replacement, output.path);
      assert.equal(hash(output.path), group.verification.sha256); output.installedSha256 = group.verification.sha256; output.installedUtc = new Date().toISOString();
      writeJson(reportFile, report); console.log('Rebuilt: ' + output.path);
    }
    report.completedUtc = new Date().toISOString(); report.installedOutputs = rows.length; writeJson(reportFile, report); return;
  }
  const template = readJson(path.join(packageRoot, 'builder-resources/portable/template.json'));
  for (const group of groups.values()) {
    for (const output of group.outputs) assert.equal(hash(output.path), output.sha256, 'Original export changed: ' + output.path);
    const { profiles, original } = prepareSnapshot(group);
    const maker = bridge(path.join(packageRoot, 'launcher/resources/host/TrainerStudio.MakerHost.exe'), { TRAINER_STUDIO_DATA_ROOT: group.dataRoot });
    maker.on('event', event => { if (event.name === 'maker.build.progress') console.log(path.basename(group.source) + ': ' + event.data.message); });
    try {
      const request = { bundleId: group.bundleId, projectIds: group.projectIds, outputPath: group.candidate,
        selectedFileIds: Object.fromEntries(profiles.map(profile => [profile.id, profile.files.filter(file => file.includeInNextBuild && !file.builderOnly).map(file => file.id)])) };
      if (mode === '--prepare') {
        group.errors = await maker.request('maker.build.validate', request);
        console.log(path.basename(group.source) + ': ' + (group.errors.length ? group.errors.join('\n') : 'validated'));
      } else {
        assert.ok(!fs.existsSync(group.candidate), 'Candidate already exists; review the prior report before rebuilding it.');
        const start = performance.now(); group.built = await maker.request('maker.build.create', request); group.buildMilliseconds = performance.now() - start;
        group.verification = verifyCandidate(group, original, template, group.built);
        console.log(path.basename(group.source) + ': verified ' + group.verification.projects.reduce((sum, project) => sum + project.controls, 0) + ' controls');
      }
    } finally { await maker.close(); }
    report.groups.push(group); writeJson(reportFile, report);
  }
  report.completedUtc = new Date().toISOString(); writeJson(reportFile, report);
  if (mode === '--prepare' && report.groups.some(group => group.errors?.length)) process.exitCode = 1;
}
main().catch(error => { console.error(error.stack || error); process.exitCode = 1; });
