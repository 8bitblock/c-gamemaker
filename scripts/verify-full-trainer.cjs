'use strict';

// Verify the controls a player actually receives, including both sides of each toggle.
// Run on the machine with the corresponding games installed.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { execFileSync } = require('node:child_process');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');
const { readOptionBody, bindOption } = require('./builtin-option-source.cjs');

const root = path.resolve(__dirname, '..');
const manifests = {
  'terraria.exe': ['Terraria.Basic/Builtin/controls.json'],
  'barotrauma.exe': ['Barotrauma.Extended/Builtin/controls.json'],
  'bloonstd6.exe': ['BloonsTD6/Builtin/Towers/controls.json', 'BloonsTD6/Builtin/Powers/controls.json'],
  'risk of rain 2.exe': ['survivor', 'inventory', 'run'].map(name => 'RiskOfRain2/Builtin/' + name + '.json'),
  'ksp_x64.exe': ['KerbalSpaceProgram/Builtin/controls.json'],
  'battleship.exe': ['HasbroBattleship/Builtin/controls.json'],
  'youronlymoveishustle.exe': ['YomiHustle/Builtin/controls.json'],
  'hitman3.exe': ['HitmanWoA/Builtin/controls.json'],
  'thehuntercotw_f.exe': ['TheHunterCotW/Builtin/controls.json']
};
const read = file => JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, ''), (_key, value, context) =>
  typeof value === 'number' && !Number.isSafeInteger(value) ? JSON.rawJSON(context.source) : value);
const normalize = code => code.replaceAll('\r\n', '\n').trim();

function verifySource(profile, control, directory, name, relative) {
  if (!relative) {
    assert.ok(!control[name], control.name + ': unexpected ' + name);
    return;
  }
  const guardPath = path.join(directory, 'guard.csx');
  let expected;
  if (fs.existsSync(guardPath)) {
    const artifactId = control[name].match(/#r "trainer-helper:([a-f0-9]{64})"/i)?.[1];
    const helper = artifactId && { artifactId, example: control[name],
      inputs: [{ path: profile.executablePath, sha256: profile.expectedSha256 }] };
    expected = bindOption(fs.readFileSync(guardPath, 'utf8'), readOptionBody(directory, relative), helper, profile.executablePath);
  } else {
    expected = fs.readFileSync(path.join(directory, relative), 'utf8');
  }
  assert.ok(normalize(control[name]) === normalize(expected), control.name + ': shipped ' + name + ' differs from source');
}

async function main() {
  assert.ok(process.argv.length <= 4, 'Usage: node scripts/verify-full-trainer.cjs [player.exe] [report.json]');
  const player = path.resolve(process.argv[2] || path.join(root, 'artifacts/TrainerStudio-Full-Trainer.exe'));
  const reportPath = process.argv[3] && path.resolve(process.argv[3]);
  assert.notEqual(reportPath?.toLowerCase(), player.toLowerCase(), 'Choose a report path that preserves the player executable');
  const extracted = JSON.parse(execFileSync(player, ['--verify-bundle'], { encoding: 'utf8', windowsHide: true, timeout: 240000 }));
  const scratch = fs.mkdtempSync(path.join(os.tmpdir(), 'trainer-release-review-'));
  let launcher, maker;
  try {
    const published = path.join(extracted.dataDirectory, 'published');
    const profiles = fs.readdirSync(published).map(id => read(path.join(published, id, 'trainer.json')).profile);
    const gameKey = profile => path.basename(profile.executablePath).toLowerCase();
    assert.deepEqual(profiles.map(gameKey).sort(), Object.keys(manifests).sort(), 'Unexpected games in the full trainer');
    process.env.TRAINER_STUDIO_PORTABLE = '1';
    process.env.TRAINER_STUDIO_DATA_ROOT = extracted.dataDirectory;
    process.env.TRAINER_STUDIO_STATE_ROOT = path.join(scratch, 'state');
    launcher = new WorkerBridge(path.join(extracted.runtimeDirectory, 'resources/host/TrainerStudio.LauncherHost.exe'));
    const library = await launcher.request('launcher.library');
    assert.deepEqual(library.warnings, []);
    assert.deepEqual(library.trainers.map(row => row.id).sort(), profiles.map(row => row.id).sort());

    delete process.env.TRAINER_STUDIO_PORTABLE;
    process.env.TRAINER_STUDIO_DATA_ROOT = scratch;
    fs.writeFileSync(path.join(scratch, 'profiles.json'), JSON.stringify({ schemaVersion: 1, profiles }));
    const makerHost = path.join(root, 'artifacts/current/launcher/resources/host/TrainerStudio.MakerHost.exe');
    maker = new WorkerBridge(makerHost, { requestTimeout: 180000 });
    const games = [];
    let actions = 0, forms = 0;
    for (const profile of profiles) {
      const detail = await launcher.request('launcher.open', { id: profile.id });
      assert.ok(detail.buildMatches, profile.displayName + ' does not match the installed executable');
      const controls = detail.controls;
      assert.equal(new Set(controls.map(c => c.id)).size, controls.length, profile.displayName + ': duplicate control ID');
      const names = [];
      for (const file of manifests[gameKey(profile)]) {
        const manifest = path.join(root, 'trainers', file);
        for (const spec of read(manifest)) {
          const control = controls.find(c => c.name === spec.name);
          assert.ok(control, profile.displayName + ': missing ' + spec.name);
          verifySource(profile, control, path.dirname(manifest), 'script', spec.script);
          verifySource(profile, control, path.dirname(manifest), 'disableScript', spec.disableScript);
          names.push(spec.name);
        }
      }
      if (['risk of rain 2.exe', 'hitman3.exe'].includes(gameKey(profile))) names.push(profile.displayName + ' · Helper starter');
      assert.deepEqual(controls.map(c => c.name).sort(), names.sort(), profile.displayName + ': unexpected options');
      const options = [];
      let sides = 0;
      for (const control of controls) {
        assert.ok(control.script?.trim(), control.name + ': missing script');
        for (const code of [control.script, control.disableScript].filter(Boolean)) {
          const compiled = await maker.request('maker.compile', { projectId: profile.id, code });
          assert.ok(compiled.success, control.name + ': ' + JSON.stringify(compiled.diagnostics));
          sides++;
        }
        const inputs = await maker.request('maker.inputs.preview', { code: control.script, disableCode: control.disableScript,
          scriptDefinesInputs: control.scriptDefinesInputs, parameters: control.parameters });
        assert.ok(inputs.success !== false, control.name + ': invalid input form');
        assert.deepEqual(inputs.parameters, control.parameters, control.name + ': saved inputs differ from the preview');
        options.push({ name: control.name, compiled: control.disableScript ? ['On', 'Off'] : ['Run'],
          inputs: inputs.parameters.map(p => p.key) });
      }
      forms += controls.length;
      actions += sides;
      games.push({ game: profile.displayName, installedBuildMatches: true, options });
      console.log(profile.displayName + ': ' + controls.length + ' controls, ' + sides + ' compiled scripts');
    }
    if (reportPath) {
      const report = { buildId: extracted.buildId, controls: forms, scripts: actions,
        verification: 'Opened each installed game entry, matched built-in scripts to source, compiled the shipped actions and previewed their inputs.', games };
      fs.writeFileSync(reportPath, JSON.stringify(report, null, 2) + '\n');
    }
    console.log('Verified ' + forms + ' published controls and input forms, ' + actions + ' scripts, build ' + extracted.buildId);
  } finally {
    await Promise.all([launcher?.close(), maker?.close()]);
    assert.equal(path.dirname(scratch), os.tmpdir());
    fs.rmSync(scratch, { recursive: true, force: true, maxRetries: 3, retryDelay: 200 });
  }
}

main().catch(error => { console.error(error); process.exitCode = 1; });
