'use strict';
// Compile the shipped drawing examples through Maker and its script worker.
// The RPC allowlist deliberately excludes launch, attach, script execution and writes.
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const assert = require('node:assert/strict');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');

const root = path.resolve(__dirname, '..');
function option(name) {
  const index = process.argv.indexOf('--' + name);
  if (index < 0) return null;
  const value = process.argv[index + 1];
  if (!value || value.startsWith('--') || !path.isAbsolute(value)) throw new Error(`--${name} requires an absolute path.`);
  return path.resolve(value);
}
function hash(file) { return crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex'); }
function fileIdentity(file) {
  assert.ok(fs.statSync(file).isFile(), `Missing file: ${file}`);
  return { path: file, sha256: hash(file) };
}
function helperFromReport(file, assembly) {
  const report = JSON.parse(fs.readFileSync(file, 'utf8'));
  const directory = report.helper?.directory || report.directory;
  assert.ok(typeof directory === 'string' && path.isAbsolute(directory), `No helper directory in ${file}`);
  return path.join(directory, assembly + '.dll');
}

async function main() {
  const host = option('host') || path.join(root, 'src/TrainerStudio.MakerHost/bin/Debug/net10.0-windows/TrainerStudio.MakerHost.exe');
  const output = option('output') || path.join(root, 'artifacts/custom-drawing-20261104');
  const targets = [
    { key: 'unity-mono', runtime: 'UnityMono', gameType: 'RiskOfRain2Game',
      helper: option('mono-helper') || helperFromReport(path.join(root, 'artifacts/risk-of-rain-2-20261103/helper.json'), 'RiskOfRain2GameHelper') },
    { key: 'unity-il2cpp', runtime: 'UnityIl2Cpp', gameType: 'BloonsTD6ResourceWorkshopGame',
      helper: option('il2cpp-helper') || helperFromReport(path.join(root, 'artifacts/builtin-game-helpers-20261031/bloons-helper.json'), 'BloonsTD6ResourceWorkshopGameHelper') }
  ];
  const hostFiles = [host, path.join(path.dirname(host), 'TrainerStudio.MakerHost.dll'),
    path.join(path.dirname(host), 'TrainerStudio.Core.dll')].map(fileIdentity);
  const screenPath = path.join(root, 'trainers/Examples/Drawing/screen-space.csx');
  const worldPath = path.join(root, 'trainers/Examples/Drawing/unity-world-space.csx');
  const sourceFiles = [screenPath, worldPath].map(fileIdentity);
  for (const target of targets) target.helperIdentity = fileIdentity(target.helper);
  fs.mkdirSync(output, { recursive: true });
  const library = fs.mkdtempSync(path.join(output, 'drawing-compile-library-'));
  const report = { recordedUtc: new Date().toISOString(),
    scope: 'Compile-only verification of the drawing examples; isolated empty library; no game launch, attachment, execution or mutation.',
    host, hostFiles, sourceFiles, library, calls: [], results: [], diagnostics: [] };
  const previousRoot = process.env.TRAINER_STUDIO_DATA_ROOT;
  const previousWorker = process.env.TRAINERSTUDIO_SCRIPT_WORKER;
  let bridge;
  try {
    process.env.TRAINER_STUDIO_DATA_ROOT = library;
    // Let the selected Maker/broker resolve its matching worker, not an unrelated shell override.
    delete process.env.TRAINERSTUDIO_SCRIPT_WORKER;
    bridge = new WorkerBridge(host, { requestTimeout: 60000 });
  } finally {
    if (previousRoot === undefined) delete process.env.TRAINER_STUDIO_DATA_ROOT;
    else process.env.TRAINER_STUDIO_DATA_ROOT = previousRoot;
    if (previousWorker === undefined) delete process.env.TRAINERSTUDIO_SCRIPT_WORKER;
    else process.env.TRAINERSTUDIO_SCRIPT_WORKER = previousWorker;
  }
  bridge.on('diagnostic', message => { if (report.diagnostics.length < 64) report.diagnostics.push(String(message).slice(0, 4096)); });
  const allowed = new Set(['maker.compile', 'maker.status']);
  async function call(method, parameters = {}) {
    assert.ok(allowed.has(method), 'Unexpected action in compile verification: ' + method);
    report.calls.push(method);
    return bridge.request(method, parameters);
  }
  async function compile(key, code, extra = {}) {
    const sample = path.join(output, key + '-drawing.csx');
    fs.writeFileSync(sample, code);
    const compiled = await call('maker.compile', { code });
    report.results.push({ key, ...extra, sample: fileIdentity(sample), compiled });
    assert.equal(compiled.success, true, `${key}: ${JSON.stringify(compiled.diagnostics)}`);
    assert.deepEqual(compiled.diagnostics, [], `${key} should compile without diagnostics.`);
  }
  try {
    report.before = await call('maker.status');
    assert.ok(!report.before.target && !report.before.memory?.attached, 'Compilation must begin unattached.');
    await compile('screen-space', fs.readFileSync(screenPath, 'utf8'));
    const world = fs.readFileSync(worldPath, 'utf8');
    for (const target of targets) {
      const code = `#r ${JSON.stringify(target.helper.replaceAll('\\', '/'))}\n` +
        '// Helper declaration supplied by the compile verifier; the game is not called.\n' +
        `var game = new ${target.gameType}(Api);\n` + world;
      await compile(target.key, code, { runtime: target.runtime, gameType: target.gameType, helper: target.helperIdentity });
      assert.equal(hash(target.helper), target.helperIdentity.sha256, 'Compilation must not alter a helper.');
    }
    report.after = await call('maker.status');
    assert.ok(!report.after.target && !report.after.memory?.attached, 'Compilation must finish unattached.');
    report.success = true;
  } catch (error) {
    report.success = false; report.error = error.stack;
  } finally {
    try { await bridge.close(); }
    catch (error) { report.success = false; report.shutdownError = error.stack; }
    fs.writeFileSync(path.join(output, 'drawing-compile-results.json'), JSON.stringify(report, null, 2));
  }
  console.log(JSON.stringify({ success: report.success, results: report.results.map(result => ({ key: result.key, ...result.compiled })) }));
  if (!report.success) throw new Error(report.error || report.shutdownError || 'Drawing compilation failed.');
}
main().catch(error => { console.error(error.stack); process.exitCode = 1; });
