'use strict';
// Run against a release directory. Only owned fixtures and an isolated Maker library are used.
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');
const { spawn } = require('node:child_process');
const { randomUUID } = require('node:crypto');
const { createInterface } = require('node:readline');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');
const repository = path.resolve(__dirname, '..'), release = path.resolve(process.argv[2] || path.join(repository, 'artifacts/current'));
const directory = path.join(repository, '.cache', 'portable-smoke-' + randomUUID());
fs.mkdirSync(directory, { recursive: true });
const makerData = path.join(directory, 'maker'), delivery = path.join(directory, 'delivery'); fs.mkdirSync(delivery);
const exe = path.join(delivery, 'Fixture Trainers.exe');
const fixtureSource = path.join(repository, 'tests/TrainerStudio.MemoryFixture/bin/Release/net10.0-windows');
const authorInstall = path.join(directory, 'author-install'), recipientInstall = path.join(directory, 'recipient-install');
fs.cpSync(fixtureSource, authorInstall, { recursive: true });
const fixturePath = path.join(authorInstall, 'TrainerStudio.MemoryFixture.exe');
const cleanEnvironment = { DOTNET_ROOT: path.join(directory, 'no-dotnet'), DOTNET_ROOT_X64: path.join(directory, 'no-dotnet'), DOTNET_MULTILEVEL_LOOKUP: '0', PATH: path.join(process.env.WINDIR, 'System32') };
function bridge(executable, environment) {
  const previous = { ...process.env };
  try { Object.assign(process.env, environment); return new WorkerBridge(executable, { requestTimeout: 600000 }); }
  finally { for (const name of Object.keys(process.env)) if (!(name in previous)) delete process.env[name]; Object.assign(process.env, previous); }
}
function run(executable, args, environment) {
  return new Promise((resolve, reject) => {
    const start = performance.now(); const child = spawn(executable, args, { windowsHide: true, env: { ...process.env, ...environment }, stdio: ['ignore', 'pipe', 'pipe'] });
    let stdout = '', stderr = ''; child.stdout.on('data', value => stdout += value); child.stderr.on('data', value => stderr += value);
    child.once('error', reject); child.once('exit', code => code === 0 ? resolve({ stdout, stderr, milliseconds: performance.now() - start }) : reject(new Error(`${executable} exited ${code}: ${stderr}`)));
  });
}
async function main() {
  let maker, launcher, fixture;
  const metrics = { directory, release };
  try {
    maker = bridge(path.join(release, 'launcher/resources/host/TrainerStudio.MakerHost.exe'), { ...cleanEnvironment, TRAINER_STUDIO_DATA_ROOT: makerData });
    const project = await maker.request('maker.createProject', { displayName: 'Portable fixture', executablePath: fixturePath });
    const omitted = await maker.request('maker.createProject', { displayName: 'Not selected', executablePath: fixturePath });
    const loadedSource = path.join(directory, 'loaded.csx'), selectedText = path.join(directory, 'selected.txt'), uncheckedText = path.join(directory, 'unchecked.txt');
    fs.writeFileSync(loadedSource, 'int PortableValue = 7;'); fs.writeFileSync(selectedText, 'bundled content'); fs.writeFileSync(uncheckedText, 'do not bundle');
    for (const file of [loadedSource, selectedText, uncheckedText]) await maker.request('maker.files.import', { projectId: project.id, path: file });
    const files = await maker.request('maker.files.list', { projectId: project.id });
    await maker.request('maker.files.include', { projectId: project.id, fileId: files.find(file => file.relativePath === 'unchecked.txt').id, included: false });
    const controlId = randomUUID();
    await maker.request('maker.saveControl', { projectId: project.id, control: { id: controlId, name: 'Read bundled file', kind: 'Script', recipe: {}, script: '#load "' + loadedSource.replaceAll('\\', '/') + '"\nvar show = Inputs.Toggle("show", true);\nint repeated = 0;\nawait Repeat(3, 1, () => { repeated++; });\nif (!await WaitUntil(() => repeated == 3, 1000, 10)) throw new Exception("Repeat did not complete");\nif (show) Log(System.IO.File.ReadAllText(AssetPath("selected.txt")) + " " + PortableValue);' } });
    fs.unlinkSync(loadedSource); fs.unlinkSync(selectedText); fs.unlinkSync(uncheckedText);
    const settings = await maker.request('maker.build.settings');
    const selectedFiles = (await maker.request('maker.files.list', { projectId: project.id })).filter(file => file.includeInNextBuild && !file.builderOnly).map(file => file.id);
    const request = { ...settings, projectIds: [project.id], outputPath: exe, selectedFileIds: { [project.id]: selectedFiles } };
    assert.deepEqual(await maker.request('maker.build.validate', request), []);
    const started = performance.now(); const built = await maker.request('maker.build.create', request); metrics.buildMilliseconds = performance.now() - started;
    assert.ok(fs.existsSync(path.join(built.symbolsDirectory, 'TrainerStudio.PortableBootstrap.pdb')));
    assert.deepEqual(fs.readdirSync(delivery), ['Fixture Trainers.exe']);
    await maker.close(); maker = null;
    // The player must not resolve a script or data file back into the builder's catalog.
    fs.renameSync(makerData, makerData + '-unavailable');
    // Simulate sharing with another installation: neither the author path nor the builder catalog remains available.
    fs.renameSync(authorInstall, recipientInstall);
    const cold = await run(exe, ['--verify-bundle'], cleanEnvironment), extracted = JSON.parse(cold.stdout.trim());
    const warm = await run(exe, ['--verify-bundle'], cleanEnvironment), reused = JSON.parse(warm.stdout.trim());
    assert.equal(reused.directory, extracted.directory); metrics.coldExtractionMilliseconds = cold.milliseconds; metrics.warmCacheMilliseconds = warm.milliseconds;
    assert.equal(fs.existsSync(path.join(extracted.directory, 'data/published', omitted.id)), false);
    assert.equal(fs.existsSync(path.join(extracted.directory, 'data/published', project.id, 'files/unchecked.txt')), false);
    assert.equal(fs.existsSync(path.join(extracted.directory, 'data/published', project.id, 'files/selected.txt')), true);
    const published = JSON.parse(fs.readFileSync(path.join(extracted.dataDirectory, 'published', project.id, 'trainer.json'), 'utf8'));
    assert.equal(path.isAbsolute(published.profile.executablePath), false);
    launcher = bridge(path.join(extracted.runtimeDirectory, 'resources/host/TrainerStudio.LauncherHost.exe'), { ...cleanEnvironment, TRAINER_STUDIO_PORTABLE: '1', TRAINER_STUDIO_DATA_ROOT: extracted.dataDirectory, TRAINER_STUDIO_STATE_ROOT: path.join(directory, 'player-state') });
    const library = await launcher.request('launcher.library'); assert.deepEqual(library.trainers.map(item => item.id), [project.id]);
    fixture = spawn(path.join(recipientInstall, 'TrainerStudio.MemoryFixture.exe'), [], { windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] });
    const identity = await new Promise((resolve, reject) => { const lines = createInterface({ input: fixture.stdout }); lines.once('line', line => { lines.close(); resolve(JSON.parse(line)); }); fixture.once('error', reject); });
    const detail = await launcher.request('launcher.open', { id: project.id });
    const match = detail.matches.find(item => item.processId === identity.processId); assert.ok(match);
    await launcher.request('launcher.attach', { id: project.id, processId: identity.processId, startTimeUtcTicks: match.startTimeUtcTicks });
    const latencies = [];
    for (let iteration = 0; iteration < 20; iteration++) {
      let listener, timer;
      const completion = new Promise((resolve, reject) => {
        timer = setTimeout(() => reject(new Error('Packaged script timed out')), 30000);
        listener = event => { if (event.name === 'launcher.scriptRun' && !event.data.status.running) { event.data.status.state === 'completed' ? resolve() : reject(new Error(JSON.stringify(event.data.status))); } };
        launcher.on('event', listener);
      });
      const start = performance.now();
      try { await launcher.request('launcher.activate', { id: project.id, controlId }); await completion; latencies.push(performance.now() - start); }
      finally { clearTimeout(timer); launcher.off('event', listener); }
    }
    const status = await launcher.request('launcher.status'); assert.ok(status.scriptLogs.some(log => log.message === 'bundled content 7'));
    metrics.firstActionMilliseconds = latencies[0]; metrics.repeatActionMedianMilliseconds = [...latencies.slice(1)].sort((a, b) => a - b)[9];
    const cpuCommand = '$all=@(Get-CimInstance Win32_Process); $ids=@(' + launcher.child.pid + '); do { $more=@($all | Where-Object { $_.ParentProcessId -in $ids -and $_.ProcessId -notin $ids } | ForEach-Object ProcessId); $ids+= $more } while($more.Count -gt 0); $before=(Get-Process -Id $ids -ErrorAction Stop | Measure-Object -Property CPU -Sum).Sum; Start-Sleep -Seconds 3; $after=(Get-Process -Id $ids -ErrorAction Stop | Measure-Object -Property CPU -Sum).Sum; [Console]::WriteLine((($after-$before)*1000).ToString([Globalization.CultureInfo]::InvariantCulture))';
    const idle = await run(path.join(process.env.WINDIR, 'System32/WindowsPowerShell/v1.0/powershell.exe'), ['-NoProfile', '-NonInteractive', '-Command', cpuCommand], {});
    metrics.idleBackendCpuMillisecondsOver3s = Number(idle.stdout.trim());
    metrics.exeBytes = fs.statSync(exe).size; metrics.buildId = built.buildId; metrics.cachedDirectory = extracted.directory;
    metrics.checks = ['single EXE delivery', 'runtime without PATH SDK', 'selected games only', 'unchecked files absent', 'original sources unavailable', 'builder catalog unavailable', 'author game path unavailable', 'portable executable identity', 'rediscovered relocated running fixture', 'checkbox default, Repeat and WaitUntil executed', 'warm cache reused', '20 attached fixture script actions', 'matching bootstrap PDB retained'];
    fs.writeFileSync(path.join(directory, 'smoke-results.json'), JSON.stringify(metrics, null, 2)); console.log(JSON.stringify(metrics, null, 2));
  } finally {
    if (launcher) await launcher.close(); if (maker) await maker.close();
    if (fixture) { fixture.stdin.end('exit\n'); await new Promise(resolve => { if (fixture.exitCode !== null) resolve(); else { const timer = setTimeout(() => { fixture.kill(); resolve(); }, 5000); fixture.once('exit', () => { clearTimeout(timer); resolve(); }); } }); }
  }
}
main().catch(error => { console.error(error); process.exitCode = 1; });
