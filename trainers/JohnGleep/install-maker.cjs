'use strict';

// Installs through Maker's ordinary APIs. Never launches a game or activates a control.
// The target must be the companion's prepared cache copy: attachment matches the exact path.
// Portable "Locate game" must also select that prepared copy, not the Steam installation.
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const { WorkerBridge } = require('../../src/TrainerStudio.Launcher/bridge.cjs');

const root = path.resolve(__dirname, '../..');
const projectId = 'dfdb81b6-823f-4f3a-851b-b79c27d7dad4';
const marker = '// Trainer Studio JOHN GLEEP controls v1';
// Complete, normalized records captured before installation. Edited starters are preserved.
const starterFingerprints = new Map([
  ['6c58473f-c707-1fa7-2f66-43c0dbb1bb6d', 'e7b7e841db59de4395e803ae340de66cd7236e21dd3f895025221ed22070a6ee'],
  ['c471d0d6-73ef-4f0c-a747-3f56dae0b25c', 'fde4159775995eeae619a13fa89e374f3466c42fb797b3fde4720dae4043fab2']
]);
const usage = `Usage: node trainers/JohnGleep/install-maker.cjs [--build] [--cache-target path] [--host path]
  [--companion path] [--client path] [--data-root path] [--backup-dir path] [--output path]

The companion must first prepare its cached JohnGleep.exe. Its saved source configuration
locates the original game. --build also creates artifacts/JohnGleep-Trainer.exe.
On another computer, prepare the same session cache and select its JohnGleep.exe in Locate game.
`;

function canonical(value) {
  return Array.isArray(value) ? value.map(canonical) : value && typeof value === 'object'
    ? Object.fromEntries(Object.keys(value).sort().map(key => [key, canonical(value[key])])) : value;
}
const digest = value => crypto.createHash('sha256').update(value).digest('hex');
const fingerprint = value => digest(JSON.stringify(canonical(value)));
const samePath = (left, right) => path.resolve(left).toLowerCase() === path.resolve(right).toLowerCase();
const originalStarter = control => starterFingerprints.get(control.id) === fingerprint(control);
const writeJson = (file, value) => fs.writeFileSync(file, JSON.stringify(value, null, 2) + '\n', { flag: 'wx' });

function stableId(name) {
  const hex = digest(projectId + '\nJohnGleep built-in\n' + name).slice(0, 32);
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

function optionsFrom(args) {
  const values = {};
  const names = new Set(['cache-target', 'host', 'companion', 'client', 'data-root', 'backup-dir', 'output']);
  for (let index = 0; index < args.length; index++) {
    if (args[index] === '--help') return { help: true };
    if (args[index] === '--build') { values.build = true; continue; }
    const name = args[index].slice(2);
    if (!args[index].startsWith('--') || !names.has(name) || !args[index + 1] || args[index + 1].startsWith('--'))
      throw new Error(usage);
    if (Object.hasOwn(values, name)) throw new Error('Duplicate option: --' + name);
    values[name] = args[++index];
  }
  if (values.output && !values.build) throw new Error('--output requires --build.');
  if (!process.env.LOCALAPPDATA && (!values['cache-target'] || !values['data-root']))
    throw new Error('LOCALAPPDATA is unavailable. Supply --cache-target and --data-root.');
  const local = process.env.LOCALAPPDATA || root;
  const hostDirectory = process.env.TRAINER_STUDIO_MAKER_HOST_DIR || path.join(
    process.env.TRAINER_STUDIO_PACKAGE_ROOT || path.join(root, 'artifacts/rebinding-20261114'), 'launcher/resources/host');
  return {
    build: !!values.build,
    cacheTarget: path.resolve(values['cache-target'] || path.join(local, 'TrainerStudio/JohnGleep/session/JohnGleep.exe')),
    dataRoot: path.resolve(values['data-root'] || process.env.TRAINER_STUDIO_DATA_ROOT || path.join(local, 'TrainerStudio')),
    host: path.resolve(values.host || process.env.TRAINER_STUDIO_INSTALL_MAKER_HOST || path.join(hostDirectory, 'TrainerStudio.MakerHost.exe')),
    companion: path.resolve(values.companion || path.join(__dirname, 'MakerCompanion/bin/Release/net48/JohnGleepSession.exe')),
    client: path.resolve(values.client || path.join(__dirname, 'MakerClient/bin/Release/net10.0-windows/JohnGleepMakerClient.dll')),
    backupDirectory: path.resolve(values['backup-dir'] || path.join(root, 'artifacts/john-gleep-20261115')),
    output: path.resolve(values.output || path.join(root, 'artifacts/JohnGleep-Trainer.exe'))
  };
}

function createControls(targetHash) {
  assert.match(targetHash, /^[a-f0-9]{64}$/i, 'The cached game needs a SHA-256 fingerprint.');
  const source = (action, amount = '0', declaration = '') => `#r "JohnGleepMakerClient.dll"
${marker}
Cancellation.ThrowIfCancellationRequested();
${declaration ? declaration + '\n' : ''}var target = NativeTarget(new NativeTargetRequest("JohnGleep.exe", "${targetHash.toUpperCase()}"));
var session = new global::JohnGleep.Maker.JohnGleepClient(target.ProcessId, AssetPath("JohnGleepSession.exe"));
var reply = await session.SendAsync("${action}", ${amount}, Cancellation);
Log(reply);
ReportState("john-gleep", "JOHN GLEEP", reply.Length > 200 ? reply.Substring(0, 200) : reply);
`;
  const control = (name, script, disableScript = '') => ({
    id: stableId(name), name, kind: disableScript ? 'ScriptToggle' : 'Script',
    recipe: {}, script, disableScript, hotkey: '', timeoutSeconds: 30,
    scriptDefinesInputs: true, parameters: []
  });
  return [
    control('UFO invulnerability', source('invuln-on'), source('invuln-off')),
    control('Game speed', source('speed', 'percent', 'int percent = Inputs.Slider<int>("percent", 100, 10, 300, 1, "Game speed (%)");')),
    control('Add credits', source('credits', 'amount', 'int amount = Inputs.Slider<int>("amount", 10000, 1, 1000000, 1, "Credits to add");')),
    control('Add peg coins', source('peg-coins', 'amount', 'int amount = Inputs.Slider<int>("amount", 100, 1, 10000, 1, "Peg coins to add");')),
    control('Read status', source('status'))
  ];
}

function checkExistingControls(project, controls) {
  for (const planned of controls) {
    const previous = project.controls.find(control => control.id === planned.id);
    if (!previous) continue;
    // A rerun may retain user settings, but never overwrite a customized script or reused identity.
    if (previous.name !== planned.name || previous.kind !== planned.kind || previous.script !== planned.script ||
        (previous.disableScript || '') !== planned.disableScript || !previous.script.includes(marker))
      throw new Error('Preserved customized control: ' + previous.name + '. Review its existing identity before reinstalling.');
  }
}

async function install(options) {
  for (const [label, file] of [['Maker host', options.host], ['Prepared session game', options.cacheTarget],
    ['Session companion', options.companion], ['Maker client', options.client]])
    assert.ok(fs.statSync(file, { throwIfNoEntry: false })?.isFile(), label + ' does not exist: ' + file);
  assert.equal(path.basename(options.cacheTarget).toLowerCase(), 'johngleep.exe', 'Select the prepared JohnGleep.exe.');
  const targetHash = digest(fs.readFileSync(options.cacheTarget));
  const controls = createControls(targetHash);
  const assets = [
    { name: 'JohnGleepSession.exe', path: options.companion },
    { name: 'JohnGleepMakerClient.dll', path: options.client }
  ].map(asset => ({ ...asset, sha256: digest(fs.readFileSync(asset.path)) }));
  const originalDataRoot = process.env.TRAINER_STUDIO_DATA_ROOT;
  let maker;
  try {
    process.env.TRAINER_STUDIO_DATA_ROOT = options.dataRoot;
    maker = new WorkerBridge(options.host, { requestTimeout: 600000 });
  } finally {
    if (originalDataRoot === undefined) delete process.env.TRAINER_STUDIO_DATA_ROOT;
    else process.env.TRAINER_STUDIO_DATA_ROOT = originalDataRoot;
  }
  maker.on('diagnostic', message => console.error(message.trim()));
  maker.on('event', event => { if (event.name === 'maker.build.progress') console.log(event.data.message); });
  let backup, oldBuildSettings;
  const report = { projectId, cacheTarget: options.cacheTarget, targetSha256: targetHash,
    installedControls: [], removedStarters: [], preservedControls: [], assets: [], published: false,
    liveActionsExecuted: false, portableLocationNote: 'Attach to the prepared session cache JohnGleep.exe. On another computer, prepare its cache first and select that copy in Locate game; selecting the original Steam executable does not select the trainer session.' };
  try {
    const before = await maker.request('maker.reload');
    let project = before.profiles.find(item => item.id === projectId);
    assert.ok(project && !project.archived, 'The existing JOHN GLEEP project must be active in Maker.');
    assert.ok(!project.adapters.some(adapter => adapter.launchEnabled), 'An existing launch adapter must be reviewed before adding the session launcher.');
    checkExistingControls(project, controls);
    const plannedIds = new Set(controls.map(control => control.id));
    const protectedControls = project.controls.filter(control => !originalStarter(control) && !plannedIds.has(control.id));
    report.preservedControls = protectedControls.map(control => ({ id: control.id, name: control.name }));

    backup = path.join(options.backupDirectory, 'install-' + new Date().toISOString().replace(/[:.]/g, '-') + '-' + crypto.randomUUID().slice(0, 8));
    fs.mkdirSync(backup, { recursive: true });
    writeJson(path.join(backup, 'library-before.json'), before);
    writeJson(path.join(backup, 'project-before.json'), project);
    writeJson(path.join(backup, 'planned-controls.json'), controls);
    report.backupDirectory = backup;
    const exported = await maker.request('maker.project.export', { projectId, path: path.join(backup, 'project-before.trainer.zip') });
    assert.ok(exported.success, exported.message || 'The existing project backup failed.');
    console.log('Backed up the existing project: ' + backup);

    for (const asset of assets) {
      let file = project.files.find(item => item.relativePath.toLowerCase() === asset.name.toLowerCase());
      if (!file || file.sha256.toLowerCase() !== asset.sha256 || file.builderOnly) {
        project = await maker.request('maker.files.import', { projectId, path: asset.path, relativePath: asset.name, builderOnly: false });
        file = project.files.find(item => item.relativePath.toLowerCase() === asset.name.toLowerCase());
      }
      assert.ok(file && !file.builderOnly, 'The runtime asset was not registered: ' + asset.name);
      if (!file.includeInNextBuild) project = await maker.request('maker.files.include', { projectId, fileId: file.id, included: true });
      report.assets.push({ relativePath: asset.name, sha256: asset.sha256, fileId: file.id });
    }

    // Compile every replacement side before removing either starter. Compile does not execute.
    for (const control of controls) {
      const previous = project.controls.find(item => item.id === control.id);
      if (previous) { control.hotkey = previous.hotkey; control.timeoutSeconds = previous.timeoutSeconds; }
      const inputs = await maker.request('maker.inputs.preview', { code: control.script, disableCode: control.disableScript, scriptDefinesInputs: true });
      assert.equal(inputs.scriptDefinesInputs, true, 'Maker did not recognize script-owned inputs.');
      control.parameters = inputs.parameters;
      for (const code of [control.script, control.disableScript].filter(Boolean)) {
        const compiled = await maker.request('maker.compile', { projectId, code });
        assert.ok(compiled.success, control.name + ': ' + JSON.stringify(compiled.diagnostics));
      }
    }

    project = (await maker.request('maker.reload')).profiles.find(item => item.id === projectId);
    checkExistingControls(project, controls);
    await maker.request('maker.project.save', { projectId, displayName: project.displayName,
      executablePath: options.cacheTarget, launchExecutablePath: 'project-file:JohnGleepSession.exe',
      launchArguments: '', workingDirectory: path.dirname(options.cacheTarget), iconPath: project.iconPath,
      sourceRoot: project.sourceRoot, backend: project.backend, monoEndpoint: project.monoEndpoint });
    await maker.request('maker.acceptBuild', { projectId });
    for (const control of controls) {
      await maker.request('maker.saveControl', { projectId, control });
      report.installedControls.push({ id: control.id, name: control.name });
    }
    project = (await maker.request('maker.reload')).profiles.find(item => item.id === projectId);
    for (const control of project.controls.filter(originalStarter)) {
      await maker.request('maker.deleteControl', { projectId, controlId: control.id });
      report.removedStarters.push({ id: control.id, name: control.name });
    }
    const publication = await maker.request('maker.publish', { projectId });
    assert.ok(publication.success, publication.message || 'Publication failed.');
    report.published = true;

    const after = await maker.request('maker.reload');
    project = after.profiles.find(item => item.id === projectId);
    assert.equal(project.archived, false, 'JOHN GLEEP must remain visible in Maker.');
    assert.ok(samePath(project.executablePath, options.cacheTarget), 'Maker must attach to the cached game.');
    assert.equal(project.expectedSha256.toLowerCase(), targetHash);
    for (const control of controls) {
      const saved = project.controls.find(item => item.id === control.id);
      for (const key of ['name', 'kind', 'script', 'disableScript', 'scriptDefinesInputs', 'parameters'])
        assert.deepEqual(saved?.[key], control[key], 'Saved control differs: ' + control.name + ' / ' + key);
    }
    for (const control of protectedControls)
      assert.deepEqual(project.controls.find(item => item.id === control.id), control, 'An unexpected user control changed: ' + control.name);
    for (const other of before.profiles.filter(item => item.id !== projectId))
      assert.deepEqual(after.profiles.find(item => item.id === other.id), other, 'An unrelated project changed: ' + other.displayName);
    writeJson(path.join(backup, 'project-after.json'), project);

    if (options.build) {
      oldBuildSettings = await maker.request('maker.build.settings');
      writeJson(path.join(backup, 'portable-settings-before.json'), oldBuildSettings);
      if (fs.existsSync(options.output)) fs.copyFileSync(options.output, path.join(backup, 'portable-before.exe'), fs.constants.COPYFILE_EXCL);
      fs.mkdirSync(path.dirname(options.output), { recursive: true });
      const request = { bundleId: stableId('Portable bundle'), projectIds: [projectId], outputPath: options.output,
        selectedFileIds: { [projectId]: project.files.filter(file => file.includeInNextBuild && !file.builderOnly).map(file => file.id) } };
      assert.deepEqual(await maker.request('maker.build.validate', request), [], 'The portable trainer did not validate.');
      report.build = await maker.request('maker.build.create', request, 1800000);
    }
    console.log('Installed and published five JOHN GLEEP controls in Trainer Maker.');
    console.log(report.portableLocationNote);
    if (report.build) console.log('Built: ' + report.build.exePath);
    return report;
  } catch (error) {
    report.error = error.stack || String(error);
    throw error;
  } finally {
    try {
      if (oldBuildSettings) await maker.request('maker.build.saveSettings', oldBuildSettings);
    } finally {
      try { await maker.close(); }
      finally { if (backup) writeJson(path.join(backup, 'install-report.json'), report); }
    }
  }
}

async function main() {
  const options = optionsFrom(process.argv.slice(2));
  if (options.help) { console.log(usage); return; }
  await install(options);
}

module.exports = { createControls, optionsFrom, originalStarter, fingerprint, stableId };
if (require.main === module) main().catch(error => { console.error(error.stack || error); process.exitCode = 1; });
