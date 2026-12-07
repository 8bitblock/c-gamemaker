'use strict';
// Export the saved Maker project and inspect the portable file without starting it.
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const { execFileSync } = require('node:child_process');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');

const root = path.resolve(__dirname, '..');
const artifacts = path.join(root, 'artifacts');
const host = process.env.TRAINER_STUDIO_MAKER_HOST_DIR || path.join(artifacts, 'current/launcher/resources/host');
const template = path.join(artifacts, 'current/builder-resources/portable');
const projectFolder = path.join(root, 'trainers/YomiHustle');
const launcher = 'project-file:YomiSession.exe';
const bundleId = '7d837e71-80cc-4eb6-839d-348dc212216e';
const sha = bytes => crypto.createHash('sha256').update(bytes).digest('hex');
const json = bytes => JSON.parse(bytes.toString('utf8').replace(/^\uFEFF/, ''), (_key, value, context) =>
  typeof value === 'number' && !Number.isSafeInteger(value) ? JSON.rawJSON(context.source) : value);

function snapshot(data) {
  const live = process.env.TRAINER_STUDIO_DATA_ROOT || path.join(process.env.LOCALAPPDATA, 'TrainerStudio');
  const document = json(fs.readFileSync(path.join(live, 'profiles.json')));
  const candidates = document.profiles.filter(p => !p.archived && p.launchExecutablePath === launcher &&
    path.basename(p.executablePath).toLowerCase() === 'youronlymoveishustle.exe');
  assert.equal(candidates.length, 1, 'Update the HUSTLE Maker project before exporting.');
  const profile = candidates[0];
  // Omit the retired factory ZIP from distribution while keeping the original in the user's library.
  profile.files = profile.files.filter(f => !(f.relativePath === 'TrainerStudioHustle.zip' && !f.includeInNextBuild &&
    f.sha256.toLowerCase() === '19551b244915e54b31ededa16d9aad8364921d945ef1f0f7a763caf4233d307d'));
  for (const file of profile.files) {
    assert.match(file.id, /^[a-f\d-]{36}$/i);
    const source = file.storedPath;
    const copy = path.join(data, 'project-files', file.id, path.basename(file.relativePath));
    fs.mkdirSync(path.dirname(copy), { recursive: true });
    fs.copyFileSync(source, copy);
    assert.equal(sha(fs.readFileSync(copy)), file.sha256.toLowerCase(), 'A saved project file changed: ' + file.relativePath);
    file.referenceAliases = [...new Set([...file.referenceAliases, source])].slice(-32);
    file.storedPath = copy;
  }
  fs.writeFileSync(path.join(data, 'profiles.json'), JSON.stringify({ ...document, profiles: [profile] }));
  return profile;
}

function zipEntry(archive, name) {
  return execFileSync('tar.exe', ['-xOf', archive, name], { windowsHide: true, maxBuffer: 130 * 1024 * 1024 });
}

function hashSegment(fd, offset, length) {
  const hash = crypto.createHash('sha256'), buffer = Buffer.alloc(1024 * 1024);
  while (length > 0) {
    const read = fs.readSync(fd, buffer, 0, Math.min(length, buffer.length), offset);
    if (!read) throw Error('Unexpected end of normal player bundle.');
    hash.update(buffer.subarray(0, read)); offset += read; length -= read;
  }
  return hash.digest('hex');
}

function verify(exe, archive, profile, work) {
  const { runtimeSha256, stubSha256 } = json(fs.readFileSync(path.join(template, 'template.json')));
  const fd = fs.openSync(exe, 'r'), size = fs.fstatSync(fd).size, footer = Buffer.alloc(112);
  const contentZip = path.join(work, 'verify-content.zip');
  try {
    assert.equal(fs.readSync(fd, footer, 0, footer.length, size - footer.length), footer.length);
    assert.equal(footer.toString('ascii', 0, 16), 'TRAINERBUNDLE01!');
    assert.equal(footer.readInt32LE(16), 1);
    const [stub, runtime, content] = [20, 28, 36].map(pos => Number(footer.readBigInt64LE(pos)));
    assert.equal(stub + runtime + content + footer.length, size);
    assert.equal(hashSegment(fd, 0, stub), stubSha256.toLowerCase());
    assert.equal(hashSegment(fd, stub, runtime), runtimeSha256.toLowerCase());
    assert.equal(footer.subarray(44, 76).toString('hex'), runtimeSha256.toLowerCase());
    const bytes = Buffer.alloc(content);
    assert.equal(fs.readSync(fd, bytes, 0, bytes.length, stub + runtime), bytes.length);
    assert.equal(sha(bytes), footer.subarray(76, 108).toString('hex'));
    fs.writeFileSync(contentZip, bytes);
  } finally { fs.closeSync(fd); }
  assert.deepEqual(json(zipEntry(contentZip, 'bundle.json')).projectIds, [profile.id]);
  const portable = json(zipEntry(contentZip, 'documents/' + profile.id + '.json')).profile;
  const editable = json(zipEntry(archive, 'project.json')).profile;
  for (const [copy, zip] of [[editable, archive], [portable, contentZip]]) {
    assert.equal(copy.launchExecutablePath, launcher);
    assert.deepEqual(copy.controls, profile.controls);
    for (const asset of ['YomiSession.exe', 'YomiMakerClient.dll']) {
      const file = copy.files.find(f => f.relativePath === asset);
      assert.ok(file?.includeInNextBuild && !file.builderOnly);
      assert.equal(sha(zipEntry(zip, file.storedPath.replace(/^bundle:/, ''))), file.sha256.toLowerCase());
    }
    assert.ok(!copy.files.some(f => f.relativePath === 'TrainerStudioHustle.zip' && f.includeInNextBuild));
  }
}

async function main() {
  const work = fs.mkdtempSync(path.join(artifacts, '.yomi-maker-build-'));
  let maker;
  try {
    const data = path.join(work, 'data');
    fs.mkdirSync(data);
    const profile = snapshot(data);
    process.env.TRAINER_STUDIO_DATA_ROOT = data;
    maker = new WorkerBridge(path.join(host, 'TrainerStudio.MakerHost.exe'), { requestTimeout: 600000 });
    const exe = path.join(work, 'Yomi-Hustle-Trainer.exe'), archive = path.join(work, 'Yomi-Hustle.trainer.zip');
    const selected = profile.files.filter(f => f.includeInNextBuild && !f.builderOnly).map(f => f.id);
    const request = { bundleId, projectIds: [profile.id], outputPath: exe, selectedFileIds: { [profile.id]: selected } };
    assert.deepEqual(await maker.request('maker.build.validate', request), []);
    await maker.request('maker.build.create', request);
    await maker.request('maker.project.export', { projectId: profile.id, path: archive });
    verify(exe, archive, profile, work);
    const projectZip = path.join(projectFolder, path.basename(archive));
    fs.renameSync(archive, projectZip);
    fs.renameSync(exe, path.join(artifacts, path.basename(exe)));
    const example = path.join(artifacts, 'current/trainers/YomiHustle');
    fs.mkdirSync(example, { recursive: true });
    fs.copyFileSync(projectZip, path.join(example, path.basename(archive)));
    fs.copyFileSync(path.join(projectFolder, 'README.md'), path.join(example, 'README.md'));
    console.log('Verified normal player and editable project with ' + profile.controls.length + ' controls.');
  } finally {
    if (maker) await maker.close();
    const owned = fs.realpathSync(work), parent = fs.realpathSync(artifacts);
    assert.equal(owned, path.join(parent, path.basename(work)), 'Unexpected staging directory during cleanup.');
    assert.ok(path.basename(owned).startsWith('.yomi-maker-build-'));
    fs.rmSync(owned, { recursive: true, force: true, maxRetries: 3, retryDelay: 200 });
  }
}
main().catch(error => { console.error(error.stack || error); process.exitCode = 1; });
