'use strict';
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { isDeepStrictEqual } = require('node:util');
const { execFileSync } = require('node:child_process');

const files = ['YomiMakerClient.dll', 'YomiSession.exe'];
const guid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;
const hash = data => crypto.createHash('sha256').update(data).digest('hex');

function distribution(p) {
  // These are the normal differences introduced by package import and by
  // publishing a copy. Keep every gameplay field, input, hotkey and setting.
  return { ...p, id: '', executablePath: path.resolve(p.executablePath).toLowerCase(),
    workingDirectory: p.workingDirectory ? path.resolve(p.workingDirectory).toLowerCase() : '',
    controls: p.controls.map(({ id, ...control }) => control),
    files: p.files.map(({ id, storedPath, referenceAliases, ...asset }) => asset) };
}

function checkedYomiFiles(data, p) {
  if (!guid.test(p.id) || p.launchExecutablePath !== 'project-file:YomiSession.exe' ||
      p.iconPath || p.adapters.length || !isDeepStrictEqual(p.files.map(f => f.relativePath).sort(), files)) return false;
  const owned = fs.realpathSync(path.join(data, 'published', p.id)).toLowerCase() + path.sep;
  return p.files.every(f => f.includeInNextBuild && !f.builderOnly &&
    Array.isArray(f.referenceAliases) && f.referenceAliases.every(alias => path.basename(alias).toLowerCase() === f.relativePath.toLowerCase()) &&
    fs.realpathSync(f.storedPath).toLowerCase().startsWith(owned) &&
    fs.statSync(f.storedPath).size === f.size &&
    hash(fs.readFileSync(f.storedPath)) === f.sha256.toLowerCase());
}

function matchingYomiPublication(data, canonicalId, replica) {
  if (!checkedYomiFiles(data, replica)) return null;
  for (const document of ['trainer.json', 'trainer.json.bak']) {
    // The previous snapshot also permits retry after the primary was updated
    // but an imported publication was locked before it could be refreshed.
    const file = path.join(data, 'published', canonicalId, document);
    if (!fs.existsSync(file)) continue;
    const reference = JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, '')).profile;
    if (isDeepStrictEqual(distribution(reference), distribution(replica)) && checkedYomiFiles(data, reference)) return reference;
  }
  return null;
}

function updateYomiPublication(data, current, replica, controls) {
  const { snapshot: old, matched } = replica;
  assert.ok(checkedYomiFiles(data, current.profile), 'Unexpected source assets for the published HUSTLE update.');
  const updated = structuredClone(old), byId = new Map(controls.map(c => [c.id, c]));
  updated.controls = old.controls.map((control, index) => {
    const released = byId.get(matched.controls[index].id);
    if (!released) return control;
    return { ...control, name: released.name, script: released.script, disableScript: released.disableScript, kind: released.kind,
      timeoutSeconds: released.timeoutSeconds, parameters: released.parameters, scriptDefinesInputs: released.scriptDefinesInputs };
  });
  // New distributed controls may be appended on a later upgrade. Existing
  // imported IDs (including those that differ from the stock IDs) always stay intact.
  for (const c of current.profile.controls)
    if (byId.has(c.id) && !matched.controls.some(previous => previous.id === c.id)) updated.controls.push(c);
  assert.equal(new Set(updated.controls.map(c => c.id)).size, updated.controls.length);
  const generation = crypto.randomUUID().replaceAll('-', '');
  const destination = path.join(data, 'published', old.id, 'files', generation);
  const sources = old.files.map(f => current.profile.files.find(source => source.relativePath === f.relativePath));
  updated.files = old.files.map((f, i) => ({ ...f, size: sources[i].size, sha256: sources[i].sha256,
    referenceAliases: [...new Set([...f.referenceAliases, f.storedPath])].slice(-32),
    storedPath: path.join(destination, f.relativePath) }));
  if (isDeepStrictEqual(distribution(old), distribution(updated))) return;

  const plan = { root: path.resolve(data), id: old.id, sourceId: current.profile.id, generation, expected: replica.sha256,
    assets: sources.map(f => ({ name: f.relativePath, source: f.storedPath, size: f.size, hash: f.sha256 })),
    document: JSON.stringify({ ...current, profile: updated }, null, 2) };
  const temp = fs.mkdtempSync(path.join(os.tmpdir(), 'yomi-published-update-'));
  const manifest = path.join(temp, 'plan.json');
  try {
    fs.writeFileSync(manifest, JSON.stringify(plan), { flag: 'wx' });
    execFileSync('powershell.exe', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File',
      path.join(__dirname, 'sync-yomi-publication.ps1'), '-Plan', manifest], { stdio: 'inherit', windowsHide: true });
    const installed = JSON.parse(fs.readFileSync(path.join(data, 'published', old.id, 'trainer.json'), 'utf8')).profile;
    assert.deepEqual(installed, updated);
    assert.ok(checkedYomiFiles(data, installed));
  } finally {
    if (fs.existsSync(manifest)) fs.unlinkSync(manifest);
    fs.rmdirSync(temp);
  }
}

module.exports = { matchingYomiPublication, updateYomiPublication };
