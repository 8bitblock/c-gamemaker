'use strict';
// Real portable export -> changed owned game assembly -> packaged worker -> live Mono.
// Borrows only the Mono runtime from TRAINER_STUDIO_TEST_UNITY_MONO_GAME; never starts that game.
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');
const { spawn } = require('node:child_process');
const { randomUUID, createHash } = require('node:crypto');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');
const repository = path.resolve(__dirname, '..');
const release = path.resolve(process.argv[2] || path.join(repository, 'artifacts/current'));
const sourceGame = process.env.TRAINER_STUDIO_TEST_UNITY_MONO_GAME;
if (!sourceGame) throw new Error('Set TRAINER_STUDIO_TEST_UNITY_MONO_GAME to borrow an installed Unity Mono runtime read-only.');
const sourceRoot = path.dirname(sourceGame), mono = path.join(sourceRoot, 'MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll');
const managed = path.join(sourceRoot, path.basename(sourceGame, '.exe') + '_Data/Managed'), etc = path.join(sourceRoot, 'MonoBleedingEdge/etc');
assert.ok(fs.existsSync(mono) && fs.existsSync(managed));
const directory = path.join(repository, '.cache', 'portable-rebinding-' + randomUUID());
const gameRoot = path.join(directory, 'game'), gameManaged = path.join(gameRoot, 'FixtureGame_Data/Managed');
fs.mkdirSync(gameManaged, { recursive: true });
const game = path.join(gameRoot, 'FixtureGame.exe'), assembly = path.join(gameManaged, 'MonoAttachFixture.dll');
const ready = path.join(directory, 'ready'), makerData = path.join(directory, 'maker');
const delivery = path.join(directory, 'delivery'), exe = path.join(delivery, 'Rebinding Fixture.exe');
fs.mkdirSync(delivery);
fs.copyFileSync(path.join(repository, '.cache/mono-attach-fixture/MonoAttachFixtureHost.exe'), game);
const sourceDirectory = path.join(directory, 'source'); fs.mkdirSync(sourceDirectory);
const projectFile = path.join(sourceDirectory, 'MonoAttachFixture.csproj');
fs.copyFileSync(path.join(repository, 'tests/TrainerStudio.UnityRuntimeFixture/MonoAttach/Game/MonoAttachFixture.csproj'), projectFile);
const source = fs.readFileSync(path.join(repository, 'tests/TrainerStudio.UnityRuntimeFixture/MonoAttach/Game/Game.cs'), 'utf8');
const cleanEnvironment = { DOTNET_ROOT: path.join(directory, 'no-dotnet'), DOTNET_ROOT_X64: path.join(directory, 'no-dotnet'), DOTNET_MULTILEVEL_LOOKUP: '0', PATH: path.join(process.env.WINDIR, 'System32') };
const hash = file => createHash('sha256').update(fs.readFileSync(file)).digest('hex');
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
function bridge(executable, environment) {
  const previous = { ...process.env };
  try { Object.assign(process.env, environment); return new WorkerBridge(executable, { requestTimeout: 180000 }); }
  finally { for (const name of Object.keys(process.env)) if (!(name in previous)) delete process.env[name]; Object.assign(process.env, previous); }
}
function run(executable, args, environment = {}) {
  return new Promise((resolve, reject) => {
    const start = performance.now(), child = spawn(executable, args, { windowsHide: true, env: { ...process.env, ...environment }, stdio: ['ignore', 'pipe', 'pipe'] });
    let stdout = '', stderr = ''; child.stdout.on('data', v => stdout += v); child.stderr.on('data', v => stderr += v);
    child.once('error', reject); child.once('exit', code => code === 0 ? resolve({ stdout, milliseconds: performance.now() - start }) : reject(new Error(`${executable} exited ${code}: ${stdout}\n${stderr}`)));
  });
}
async function compile(code) {
  fs.writeFileSync(path.join(sourceDirectory, 'Game.cs'), code);
  await run('dotnet', ['build', projectFile, '-c', 'Release', '-o', gameManaged, '-v:quiet', '-nologo']);
}
async function stopFixture(fixture) {
  if (!fixture) return;
  fs.rmSync(ready, { force: true });
  const deadline = Date.now() + 5000;
  while (fixture.exitCode === null && Date.now() < deadline) await delay(50);
  if (fixture.exitCode === null) { fixture.kill(); await new Promise(resolve => fixture.once('exit', resolve)); }
}
async function activate(launcher, id, controlId) {
  let listener, timer;
  const completion = new Promise((resolve, reject) => {
    timer = setTimeout(() => reject(new Error('Packaged helper script timed out')), 30000);
    listener = event => { if (event.name === 'launcher.scriptRun' && !event.data.status.running) {
      event.data.status.state === 'completed' ? resolve() : reject(new Error(JSON.stringify(event.data.status)));
    } };
    launcher.on('event', listener);
  });
  try { await launcher.request('launcher.activate', { id, controlId }); await completion; }
  finally { clearTimeout(timer); launcher.off('event', listener); }
}
async function main() {
  let maker, launcher, fixture;
  const report = { directory, release, rounds: [], checks: [] };
  try {
    await compile(source); report.oldGameAssemblySha256 = hash(assembly);
    maker = bridge(path.join(release, 'launcher/resources/host/TrainerStudio.MakerHost.exe'), { ...cleanEnvironment, TRAINER_STUDIO_DATA_ROOT: makerData });
    const project = await maker.request('maker.createProject', { displayName: 'Rebinding fixture', executablePath: game });
    const helper = await maker.request('maker.helper', { projectId: project.id, operationId: randomUUID(), readableNames: true });
    assert.equal(helper.helper.runtime, 'UnityMono');
    const generatedHelperHash = hash(helper.helper.dllPath);
    const members = await maker.request('maker.helper.members', { projectId: project.id, type: 'Fixture.Game', limit: 100 });
    fs.writeFileSync(path.join(directory, 'helper-details.json'), JSON.stringify({ helper, members }, null, 2));
    const accessor = name => {
      const member = members.items.find(item => item.member === name && item.kind === 'Field');
      assert.ok(member?.available, `No generated field ${name}: ${JSON.stringify(members)}`);
      const found = member.helperSignature.match(/game\.(?:Types|Statics)\.[\w.]+/); assert.ok(found, member.helperSignature); return found[0];
    };
    const good = randomUUID(), bad = randomUUID();
    await maker.request('maker.saveControl', { projectId: project.id, control: { id: good, name: 'Compatible score', kind: 'Script', recipe: {}, script: helper.starter.script + `\n${accessor('Score')} = 77;\nLog("score=" + ${accessor('Score')});\nLog("greeting=" + ${accessor('Greeting')});` } });
    await maker.request('maker.saveControl', { projectId: project.id, control: { id: bad, name: 'Changed updates type', kind: 'Script', recipe: {}, script: helper.starter.script + `\nLog("BAD SCRIPT RAN");\n${accessor('Updates')} = 999;` } });
    await maker.request('maker.deleteControl', { projectId: project.id, controlId: helper.starter.id });
    const settings = await maker.request('maker.build.settings');
    const files = (await maker.request('maker.files.list', { projectId: project.id })).filter(file => file.includeInNextBuild && !file.builderOnly);
    const request = { ...settings, projectIds: [project.id], outputPath: exe, selectedFileIds: { [project.id]: files.map(file => file.id) } };
    assert.deepEqual(await maker.request('maker.build.validate', request), []);
    const built = await maker.request('maker.build.create', request); report.buildId = built.buildId;
    await maker.close(); maker = null;
    fs.renameSync(makerData, makerData + '-unavailable');
    // Both compatible token movement and an incompatible field type change in one update.
    await compile(source.replace('public static int Score = 7;', 'public static int Padding = 123;\n    public static int Score = 23;')
      .replace('public static int Updates;', 'public static long Updates;').replace('"hello"', '"updated"'));
    report.updatedGameAssemblySha256 = hash(assembly); assert.notEqual(report.updatedGameAssemblySha256, report.oldGameAssemblySha256);
    const extracted = JSON.parse((await run(exe, ['--verify-bundle'], cleanEnvironment)).stdout.trim());
    const published = JSON.parse(fs.readFileSync(path.join(extracted.dataDirectory, 'published', project.id, 'trainer.json'), 'utf8'));
    assert.equal(published.profile.controls.length, 2);
    assert.ok(published.profile.controls.every(control => control.runtimeRebinding?.bindings?.length > 0));
    fs.writeFileSync(path.join(directory, 'published-profile.json'), JSON.stringify(published, null, 2));
    // Discover the exported DLL from the portable manifest so no builder path is used.
    const exportedFiles = [];
    function walk(folder) { for (const entry of fs.readdirSync(folder, { withFileTypes: true })) { const file = path.join(folder, entry.name); if (entry.isDirectory()) walk(file); else exportedFiles.push(file); } }
    walk(path.join(extracted.dataDirectory, 'published', project.id));
    const helperDll = exportedFiles.find(file => path.basename(file) === path.basename(helper.helper.dllPath)); assert.ok(helperDll);
    const originalHelperHash = hash(helperDll); assert.equal(originalHelperHash, generatedHelperHash); report.helperSha256 = originalHelperHash;
    for (const changeExecutable of [false, true]) {
      if (changeExecutable) fs.appendFileSync(game, Buffer.from('owned fixture update'));
      fixture = spawn(game, [mono, managed, etc, assembly, ready], { windowsHide: true, cwd: gameRoot, stdio: 'ignore' });
      const deadline = Date.now() + 30000;
      while (!fs.existsSync(ready)) { assert.equal(fixture.exitCode, null, 'Owned Mono host exited'); assert.ok(Date.now() < deadline, 'Owned Mono host readiness timeout'); await delay(50); }
      launcher = bridge(path.join(extracted.runtimeDirectory, 'resources/host/TrainerStudio.LauncherHost.exe'), { ...cleanEnvironment, TRAINER_STUDIO_PORTABLE: '1', TRAINER_STUDIO_DATA_ROOT: extracted.dataDirectory, TRAINER_STUDIO_STATE_ROOT: path.join(directory, 'player-state-' + changeExecutable) });
      const detail = await launcher.request('launcher.open', { id: project.id });
      const match = detail.matches.find(item => item.processId === fixture.pid); assert.ok(match);
      const start = performance.now();
      await launcher.request('launcher.attach', { id: project.id, processId: fixture.pid, startTimeUtcTicks: match.startTimeUtcTicks });
      const attachMilliseconds = performance.now() - start;
      const status = await launcher.request('launcher.status');
      assert.equal(status.bindings.find(item => item.controlId === good)?.success, true, JSON.stringify(status));
      assert.equal(status.bindings.find(item => item.controlId === bad)?.success, false, JSON.stringify(status));
      await assert.rejects(launcher.request('launcher.activate', { id: project.id, controlId: bad }), /Updates|signature|member|resolve/i);
      const actionStart = performance.now(); await activate(launcher, project.id, good);
      const actionMilliseconds = performance.now() - actionStart;
      const after = await launcher.request('launcher.status');
      assert.ok(after.scriptLogs.some(log => log.message === 'score=77'), JSON.stringify(after));
      assert.ok(after.scriptLogs.some(log => log.message === 'greeting=updated'));
      assert.ok(!after.scriptLogs.some(log => log.message === 'BAD SCRIPT RAN'));
      assert.equal(hash(helperDll), originalHelperHash, 'Exported helper DLL must not be regenerated');
      report.rounds.push({ changeExecutable, buildMatchesBeforeAttach: detail.buildMatches, attachMilliseconds, actionMilliseconds, bindings: status.bindings });
      await launcher.close(); launcher = null; await stopFixture(fixture); fixture = null;
    }
    report.checks = ['packaged Maker generates original helper', 'portable builder records control dependencies', 'original Maker library unavailable', 'player runtime has no SDK on PATH', 'old helper reads and writes changed assembly with shifted metadata tokens', 'unchanged EXE with changed managed DLL is checked', 'changed EXE and managed DLL also rebind', 'incompatible control blocked before first script statement', 'compatible control remains usable', 'exported helper DLL hash unchanged across both updates'];
    fs.writeFileSync(path.join(directory, 'results.json'), JSON.stringify(report, null, 2)); console.log(JSON.stringify(report, null, 2));
  } finally { if (launcher) await launcher.close(); if (maker) await maker.close(); await stopFixture(fixture); }
}
main().catch(error => { console.error(error); process.exitCode = 1; });
