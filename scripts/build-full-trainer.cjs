'use strict';
// Builds from saved normal Maker projects. Verification reads the finished file as data.
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const { execFileSync } = require('node:child_process');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');

const repository = path.resolve(__dirname, '..');
const artifacts = path.join(repository, 'artifacts');
const live = path.resolve(process.env.TRAINER_STUDIO_DATA_ROOT || path.join(process.env.LOCALAPPDATA, 'TrainerStudio'));
const packageRoot = path.resolve(process.env.TRAINER_STUDIO_PACKAGE_ROOT || path.join(artifacts, 'current'));
const host = process.env.TRAINER_STUDIO_MAKER_HOST_DIR || path.join(packageRoot, 'launcher/resources/host');
const template = path.join(packageRoot, 'builder-resources/portable');
const output = path.join(artifacts, 'TrainerStudio-Full-Trainer.exe');
const bundleId = '26d7488e-50d8-4a43-822d-e168c0a1a47c';
const guid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;
const sha = bytes => crypto.createHash('sha256').update(bytes).digest('hex');
// Preserve 64-bit recipe addresses across a detached JSON snapshot.
const readJson = file => JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, ''), (_key, value, context) =>
  typeof value === 'number' && !Number.isSafeInteger(value) ? JSON.rawJSON(context.source) : value);

function readRange(file, offset, length, consume) {
  const fd = fs.openSync(file, 'r'), buffer = Buffer.alloc(1024 * 1024);
  try {
    while (length > 0) {
      const count = fs.readSync(fd, buffer, 0, Math.min(length, buffer.length), offset);
      if (!count) throw Error('Unexpected end of ' + file);
      consume(buffer.subarray(0, count)); offset += count; length -= count;
    }
  } finally { fs.closeSync(fd); }
}

function hashFile(file, offset = 0, length = fs.statSync(file).size) {
  const hash = crypto.createHash('sha256');
  readRange(file, offset, length, chunk => hash.update(chunk));
  return hash.digest('hex');
}

function inside(directory, relative) {
  const name = relative.replaceAll('\\', '/');
  assert.ok(!path.isAbsolute(name) && !name.includes(':') &&
    name.split('/').every(part => part && part !== '.' && part !== '..'), 'Unsafe relative asset path: ' + relative);
  return path.join(directory, ...name.split('/'));
}

function verifiedCopy(source, destination, expectedHash) {
  fs.mkdirSync(path.dirname(destination), { recursive: true });
  fs.copyFileSync(source, destination, fs.constants.COPYFILE_EXCL);
  assert.equal(hashFile(destination), expectedHash.toLowerCase(), 'Saved asset changed: ' + source);
}

function activeDocument() {
  const document = readJson(path.join(live, 'profiles.json'));
  document.profiles = document.profiles.filter(p => !p.archived);
  assert.ok(document.profiles.length > 0, 'The normal Maker library has no active projects.');
  return document;
}

function snapshot(data) {
  const document = activeDocument(), fingerprint = sha(JSON.stringify(document));
  for (const project of document.profiles) {
    assert.match(project.id, guid);
    const projectRoot = path.join(data, 'assets', project.id);
    const reserved = [project.executablePath, project.launchExecutablePath, ...project.files.map(f => f.storedPath)];
    assert.ok(!reserved.filter(Boolean).some(p => path.resolve(p).toLowerCase() === output.toLowerCase()),
      'The output would overwrite a registered game or project file.');
    for (const file of project.files) {
      // Disabled runtime files are not touched by the normal exporter. Authoring
      // companions are used by Maker to retain matching symbols, but not shipped.
      if (!file.includeInNextBuild && !file.builderOnly) continue;
      assert.match(file.id, guid);
      const source = file.storedPath;
      const copy = inside(path.join(projectRoot, 'files', file.id), file.relativePath);
      verifiedCopy(source, copy, file.sha256);
      file.referenceAliases = [...new Set([...file.referenceAliases, source])].slice(-32);
      file.storedPath = copy;
    }
    if (project.iconPath) {
      const copy = path.join(projectRoot, 'icon' + path.extname(project.iconPath));
      verifiedCopy(project.iconPath, copy, hashFile(project.iconPath));
      project.iconPath = copy;
    }
    for (const adapter of project.adapters) {
      assert.match(adapter.id, guid);
      const from = adapter.assetRoot, to = path.join(projectRoot, 'adapters', adapter.id);
      for (const asset of adapter.assets)
        verifiedCopy(inside(from, asset.relativePath), inside(to, asset.relativePath), asset.sha256);
      adapter.assetRoot = to;
    }
  }
  fs.writeFileSync(path.join(data, 'profiles.json'), JSON.stringify(document), { flag: 'wx' });
  return { projects: document.profiles, fingerprint };
}

function extractContent(exe, work) {
  const manifest = readJson(path.join(template, 'template.json'));
  const fd = fs.openSync(exe, 'r'), size = fs.fstatSync(fd).size, footer = Buffer.alloc(112);
  try { assert.equal(fs.readSync(fd, footer, 0, footer.length, size - footer.length), footer.length); }
  finally { fs.closeSync(fd); }
  assert.equal(footer.toString('ascii', 0, 16), 'TRAINERBUNDLE01!');
  assert.equal(footer.readInt32LE(16), 1); assert.equal(footer.readUInt32LE(108), 0);
  const [stub, runtime, content] = [20, 28, 36].map(p => Number(footer.readBigInt64LE(p)));
  assert.ok(stub > 1 && runtime > 0 && content > 0 && stub + runtime + content + footer.length === size);
  assert.equal(hashFile(exe, 0, stub), manifest.stubSha256.toLowerCase());
  assert.equal(hashFile(exe, stub, runtime), manifest.runtimeSha256.toLowerCase());
  assert.equal(footer.subarray(44, 76).toString('hex'), manifest.runtimeSha256.toLowerCase());
  const archive = path.join(work, 'verified-content.zip'), archiveFd = fs.openSync(archive, 'wx');
  const hash = crypto.createHash('sha256');
  try {
    readRange(exe, stub + runtime, content, chunk => {
      hash.update(chunk);
      let offset = 0;
      while (offset < chunk.length) offset += fs.writeSync(archiveFd, chunk, offset, chunk.length - offset);
    });
  } finally { fs.closeSync(archiveFd); }
  assert.equal(hash.digest('hex'), footer.subarray(76, 108).toString('hex'));
  const directory = path.join(work, 'verified-content');
  fs.mkdirSync(directory);
  execFileSync('tar.exe', ['-xf', archive, '-C', directory], { windowsHide: true });
  return { directory, buildId: sha(footer.subarray(44, 108)) };
}

function bundledPath(content, uri) {
  assert.ok(uri.startsWith('bundle:'), 'The exported asset is not bundle-relative: ' + uri);
  return inside(content, uri.slice(7));
}

function verify(exe, work, projects, built, expectedBundleId = bundleId) {
  const { directory, buildId } = extractContent(exe, work);
  assert.equal(buildId, built.buildId);
  const manifest = readJson(path.join(directory, 'bundle.json'));
  assert.equal(manifest.bundleId, expectedBundleId);
  assert.deepEqual(manifest.projectIds, projects.map(p => p.id));
  const totals = { controls: 0, assets: 0, assetBytes: 0 };
  for (const original of projects) {
    const copy = readJson(path.join(directory, 'documents', original.id + '.json')).profile;
    for (const key of ['id', 'displayName', 'executablePath', 'expectedSha256', 'launchExecutablePath', 'launchArguments', 'workingDirectory'])
      assert.equal(copy[key], original[key], original.displayName + ': ' + key);
    // The exporter deliberately discards any previous live memory session ID.
    const controls = original.controls.map(control => ({ ...control, recipe: { ...control.recipe, sessionId: null } }));
    assert.deepEqual(copy.controls, controls, 'Control settings or code changed for ' + original.displayName);
    const selected = original.files.filter(file => file.includeInNextBuild && !file.builderOnly);
    assert.deepEqual(copy.files.map(f => f.id), selected.map(f => f.id), 'Wrong runtime files: ' + original.displayName);
    for (let i = 0; i < selected.length; ++i) {
      const file = copy.files[i], expected = selected[i], actual = bundledPath(directory, file.storedPath);
      assert.equal(file.relativePath, expected.relativePath);
      assert.equal(file.sha256.toLowerCase(), expected.sha256.toLowerCase());
      assert.equal(hashFile(actual), expected.sha256.toLowerCase());
      assert.equal(fs.statSync(actual).size, expected.size);
      totals.assetBytes += expected.size;
    }
    if (original.iconPath) assert.equal(hashFile(bundledPath(directory, copy.iconPath)), hashFile(original.iconPath));
    assert.deepEqual(copy.adapters.map(a => a.id), original.adapters.map(a => a.id));
    for (let i = 0; i < original.adapters.length; ++i) {
      const adapter = copy.adapters[i], expected = original.adapters[i];
      assert.deepEqual(adapter.commands, expected.commands);
      assert.deepEqual(adapter.assets, expected.assets.filter(a => path.extname(a.relativePath).toLowerCase() !== '.pdb'));
      for (const asset of adapter.assets)
        assert.equal(hashFile(inside(bundledPath(directory, adapter.assetRoot), asset.relativePath)), asset.sha256.toLowerCase());
    }
    totals.controls += controls.length; totals.assets += selected.length;
    console.log('Verified ' + original.displayName + ': ' + controls.length + ' controls, ' + selected.length + ' runtime files.');
  }
  return { buildId, ...totals };
}

async function main() {
  const args = process.argv.slice(2);
  assert.ok(!args.length || args.length === 1 && args[0] === '--validate-only',
    'Usage: node scripts/build-full-trainer.cjs [--validate-only]');
  const work = fs.mkdtempSync(path.join(artifacts, '.full-trainer-build-'));
  let maker;
  try {
    const data = path.join(work, 'data');
    fs.mkdirSync(data);
    const { projects, fingerprint } = snapshot(data);
    process.env.TRAINER_STUDIO_DATA_ROOT = data;
    maker = new WorkerBridge(path.join(host, 'TrainerStudio.MakerHost.exe'), { requestTimeout: 30 * 60 * 1000 });
    maker.on('event', event => { if (event.name === 'maker.build.progress') console.log(event.data.message); });
    const exe = path.join(work, 'candidate.exe');
    const request = { bundleId, projectIds: projects.map(p => p.id), outputPath: exe, selectedFileIds:
      Object.fromEntries(projects.map(p => [p.id, p.files.filter(f => f.includeInNextBuild && !f.builderOnly).map(f => f.id)])) };
    if (args.includes('--validate-only')) {
      const errors = await maker.request('maker.build.validate', request);
      if (errors.length) throw Error(errors.join('\n'));
      console.log('Normal Maker validated all ' + projects.length + ' projects. No player was built or run.');
      return;
    }
    // BuildAsync validates and compiles all selected controls before it writes anything.
    const built = await maker.request('maker.build.create', request);
    const report = verify(exe, work, projects, built);
    assert.equal(sha(JSON.stringify(activeDocument())), fingerprint, 'The active library changed during export. Rebuild from its new snapshot.');
    const bytes = fs.statSync(exe).size, sha256 = hashFile(exe);
    fs.renameSync(exe, output);
    console.log(JSON.stringify({ output, bundleId, projects: projects.length, bytes, sha256, ...report }, null, 2));
  } finally {
    if (maker) await maker.close();
    const owned = fs.realpathSync(work), parent = fs.realpathSync(artifacts);
    assert.ok(owned === path.join(parent, path.basename(work)) && path.basename(work).startsWith('.full-trainer-build-'));
    fs.rmSync(owned, { recursive: true, force: true, maxRetries: 3, retryDelay: 200 });
  }
}

module.exports = { verify };
if (require.main === module) main().catch(error => { console.error(error.stack || error); process.exitCode = 1; });
