'use strict';
// Build the saved HITMAN project with Maker, then verify the self-contained bundle.
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const { execFileSync } = require('node:child_process');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');
const root = path.resolve(__dirname, '..');
const packageRoot = path.resolve(process.env.TRAINER_STUDIO_PACKAGE_ROOT || path.join(root, 'artifacts/current'));
const hostDir = path.resolve(process.env.TRAINER_STUDIO_MAKER_HOST_DIR || path.join(packageRoot, 'launcher/resources/host'));
const options = {};
for (let i = 2; i < process.argv.length; i += 2) {
  const key = process.argv[i];
  assert.ok(['--output', '--report', '--export'].includes(key) && process.argv[i + 1],
    'Usage: node scripts/build-hitman-trainer.cjs [--output trainer.exe] [--report report.json] [--export project.trainer.zip]');
  options[key.slice(2)] = process.argv[i + 1];
}
const output = path.resolve(options.output || path.join(root, 'artifacts/Hitman-WoA-Cheats.exe'));
const reportPath = path.resolve(options.report || path.join(root, 'artifacts/hitman-trainer-20261105/portable-report.json'));
const exportPath = path.resolve(options.export || path.join(root, 'trainers/HitmanWoA/Hitman-WoA.trainer.zip'));
const digest = file => crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex');

async function main() {
  const maker = new WorkerBridge(path.join(hostDir, 'TrainerStudio.MakerHost.exe'), { requestTimeout: 600000 });
  let previous, built, project;
  try {
    const projects = (await maker.request('maker.reload')).profiles.filter(p => !p.archived && /[\\/]hitman3\.exe$/i.test(p.executablePath));
    assert.equal(projects.length, 1, 'Choose one active HITMAN project before building.');
    project = projects[0];
    previous = await maker.request('maker.build.settings');
    const files = project.files.filter(f => f.includeInNextBuild && !f.builderOnly).map(f => f.id);
    const request = { bundleId: '5abce7da-c14b-4501-a07d-d46bd7cb87cf', projectIds: [project.id], outputPath: output, selectedFileIds: { [project.id]: files } };
    assert.deepEqual(await maker.request('maker.build.validate', request), []);
    built = await maker.request('maker.build.create', request);
    const exported = await maker.request('maker.project.export', { projectId: project.id, path: exportPath });
    assert.ok(exported.success, exported.message || 'The editable HITMAN project could not be exported.');
  } finally {
    try { if (previous) await maker.request('maker.build.saveSettings', previous); }
    finally { await maker.close(); }
  }
  const extraction = JSON.parse(execFileSync(output, ['--verify-bundle'], { encoding: 'utf8', windowsHide: true, timeout: 180000 }).trim());
  const published = JSON.parse(fs.readFileSync(path.join(extraction.dataDirectory, 'published', project.id, 'trainer.json'), 'utf8').replace(/^\uFEFF/, ''));
  const scripts = control => [control.id, control.script, control.disableScript];
  assert.deepEqual(published.profile.controls.map(scripts), project.controls.map(scripts),
    'The extracted portable must contain the same per-option actions and Off scripts as Maker.');
  const relativeRuntime = 'resources/host/helper-runtime/attach/NativeGame/TrainerStudio.NativeGameRuntime.dll';
  const expectedRuntimeHash = digest(path.join(hostDir, 'helper-runtime/attach/NativeGame/TrainerStudio.NativeGameRuntime.dll'));
  assert.equal(digest(path.join(extraction.runtimeDirectory, relativeRuntime)), expectedRuntimeHash, 'The portable trainer must contain the current native runtime.');
  const graphics = 'helper-runtime/attach/InternalMenu/TrainerStudio.InternalMenu.dll';
  const rendererSha256 = digest(path.join(hostDir, graphics));
  assert.equal(digest(path.join(extraction.runtimeDirectory, 'resources/host', graphics)), rendererSha256,
    'The standalone ESP must use the same DirectX renderer as Maker.');
  const previousEnvironment = { ...process.env };
  let launcher;
  try {
    Object.assign(process.env, { TRAINER_STUDIO_PORTABLE: '1', TRAINER_STUDIO_DATA_ROOT: extraction.dataDirectory,
      TRAINER_STUDIO_STATE_ROOT: path.join(root, 'artifacts/hitman-trainer-20261105/portable-check-state') });
    launcher = new WorkerBridge(path.join(extraction.runtimeDirectory, 'resources/host/TrainerStudio.LauncherHost.exe'));
  } finally {
    for (const key of Object.keys(process.env)) if (!(key in previousEnvironment)) delete process.env[key];
    Object.assign(process.env, previousEnvironment);
  }
  try {
    const library = await launcher.request('launcher.library');
    assert.deepEqual(library.trainers.map(t => t.id), [project.id]);
    const detail = await launcher.request('launcher.open', { id: project.id });
    assert.equal(detail.buildMatches, true);
    const controlInputs = control => [control.id, control.name, control.scriptDefinesInputs, control.parameters];
    assert.deepEqual(detail.controls.map(controlInputs), project.controls.map(controlInputs), 'The portable controls and their saved inputs must match Maker.');
    const choiceMenus = detail.controls.flatMap(control => (control.parameters || []).filter(input => input.kind === 'Choice')
      .map(input => ({ control: control.name, input: input.key, options: input.choices.map(choice => choice.label), defaultValue: input.defaultValue })));
    const fireRate = detail.controls.find(control => control.name === 'Set fire rate')?.parameters?.find(input => input.key === 'percent');
    assert.ok(fireRate?.useSlider && fireRate.valueKind === 'Int32', 'The portable fire-rate control must render a numeric slider.');
    assert.deepEqual([fireRate.minimum, fireRate.maximum, fireRate.step].map(Number), [25, 500, 25], 'Unexpected fire-rate slider bounds.');
    const esp = detail.controls.find(control => control.name === 'NPC ESP');
    const espRange = esp?.parameters?.find(input => input.key === 'range');
    assert.ok(esp?.kind === 'Script' && espRange?.useSlider, 'The portable NPC ESP must expose its editable drawing script and range slider.');
    assert.deepEqual([espRange.minimum, espRange.maximum, espRange.defaultValue, espRange.step].map(Number), [5, 200, 75, 5]);
    const story = detail.controls.find(control => control.name === 'Mission stories');
    assert.ok(story?.parameters.some(input => input.key === 'slot' && input.useSlider && Number(input.defaultValue) === 0), 'Mission story listing must be available from the internal menu.');
    assert.deepEqual(story.parameters.find(input => input.key === 'action')?.choices?.map(choice => choice.label),
      ['Complete story', 'Unlock in notebook', 'Lock in notebook'], 'The player must expose the story actions.');
    const objectiveInput = detail.controls.find(control => control.name === 'Complete mission objective')
      ?.parameters.find(input => input.key === 'objective');
    assert.ok(objectiveInput?.kind === 'Identifier' && objectiveInput.defaultValue === '',
      'Mission objectives must accept a search or code and open the list with a blank input.');
    const report = { scope: 'Maker build, bundle verification, embedded-runtime hash and Launcher library/open checks; no attachment or game execution.',
      output, bytes: fs.statSync(output).size, sha256: digest(output), nativeRuntimeSha256: expectedRuntimeHash, rendererSha256,
      built, projectId: project.id, controls: detail.controls.map(c => c.name), choiceMenus, fireRate, espRange, objectiveInput, verifiedUtc: new Date().toISOString() };
    fs.mkdirSync(path.dirname(reportPath), { recursive: true });
    fs.writeFileSync(reportPath, JSON.stringify(report, null, 2));
    console.log('Verified standalone trainer: ' + output + ' (' + report.bytes + ' bytes)');
  } finally { await launcher.close(); }
}
main().catch(error => { console.error(error.stack || error); process.exitCode = 1; });
