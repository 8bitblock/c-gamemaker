'use strict';
// Owned, non-running game fixtures; disposable Maker library. No installed game or user project is used.
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');
const { randomUUID, createHash } = require('node:crypto');
const { spawn } = require('node:child_process');
const { deflateSync } = require('node:zlib');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');
const root = path.resolve(__dirname, '..');
const packageRoot = path.resolve(process.argv[2] || path.join(root, 'artifacts/rebinding-20261114'));
const output = path.resolve(process.argv[3] || path.join(root, '.cache', 'engine-smoke-' + randomUUID()));
const host = packageRoot.toLowerCase().endsWith('.exe') ? packageRoot : path.join(packageRoot, 'launcher/resources/host/TrainerStudio.MakerHost.exe');
fs.mkdirSync(output, { recursive: true });
const hash = file => createHash('sha256').update(fs.readFileSync(file)).digest('hex');
const report = { packageRoot, output, host, checks: [], engines: [], success: false };
const u32 = value => { const b = Buffer.alloc(4); b.writeUInt32LE(value); return b; };
const u64 = value => { const b = Buffer.alloc(8); b.writeBigUInt64LE(BigInt(value)); return b; };
function rgssScripts(name) {
  const string = value => { const b = Buffer.from(value); assert.ok(b.length < 123); return Buffer.concat([Buffer.from([34, b.length + 5]), b]); };
  return Buffer.concat([Buffer.from([4, 8, 91, 6, 91, 8, 105, 12]), string(name), string(deflateSync('# owned fixture'))]);
}
function sourceVpk() {
  const entry = Buffer.alloc(18); entry.writeUInt16LE(0x7fff, 6); entry.writeUInt16LE(0xffff, 16);
  const tree = Buffer.concat([Buffer.from('nut\0scripts/vscripts\0player\0'), entry, Buffer.from([0, 0, 0])]);
  return Buffer.concat([u32(0x55aa1234), u32(1), u32(tree.length), tree]);
}
function godotPack(names) {
  const rows = names.map(name => { const raw = Buffer.from(name); const padded = Buffer.concat([raw, Buffer.alloc((4 - raw.length % 4) % 4)]);
    return Buffer.concat([u32(padded.length), padded, u64(0), u64(1), Buffer.alloc(16), u32(0)]); });
  const base = 100 + rows.reduce((sum, row) => sum + row.length, 0);
  return Buffer.concat([Buffer.from('GDPC'), u32(2), u32(4), u32(5), u32(1), u32(2), u64(base), Buffer.alloc(64), u32(rows.length), ...rows, Buffer.from([42])]);
}
function gameMakerArchive(name) {
  const text = Buffer.from(name);
  return Buffer.concat([Buffer.from('FORM'), u32(57 + text.length), Buffer.from('GEN8'), u32(4), u32(17),
    Buffer.from('OBJT'), u32(16), u32(2), u32(0), u32(40), u32(64),
    Buffer.from('STRG'), u32(13 + text.length), u32(1), u32(60), u32(text.length), text, Buffer.from([0])]);
}
function godotZip(names) {
  const local = [], central = [];
  let offset = 0;
  for (const value of names) {
    const name = Buffer.from(value, 'utf8'), data = Buffer.from(value === 'project.godot' ? 'config_version=5\n' : 'owned fixture\n');
    let crc = 0xffffffff;
    for (const byte of data) {
      crc ^= byte;
      for (let bit = 0; bit < 8; bit++) crc = (crc >>> 1) ^ ((crc & 1) ? 0xedb88320 : 0);
    }
    crc = (crc ^ 0xffffffff) >>> 0;
    const header = Buffer.alloc(30);
    header.writeUInt32LE(0x04034b50); header.writeUInt16LE(20, 4); header.writeUInt16LE(0x800, 6);
    header.writeUInt32LE(crc, 14); header.writeUInt32LE(data.length, 18); header.writeUInt32LE(data.length, 22);
    header.writeUInt16LE(name.length, 26);
    const record = Buffer.alloc(46);
    record.writeUInt32LE(0x02014b50); record.writeUInt16LE(20, 4); record.writeUInt16LE(20, 6); record.writeUInt16LE(0x800, 8);
    record.writeUInt32LE(crc, 16); record.writeUInt32LE(data.length, 20); record.writeUInt32LE(data.length, 24);
    record.writeUInt16LE(name.length, 28); record.writeUInt32LE(offset, 42);
    local.push(header, name, data); central.push(record, name);
    offset += header.length + name.length + data.length;
  }
  const directory = Buffer.concat(central), end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50); end.writeUInt16LE(names.length, 8); end.writeUInt16LE(names.length, 10);
  end.writeUInt32LE(directory.length, 12); end.writeUInt32LE(offset, 16);
  return Buffer.concat([...local, directory, end]);
}
function bridge(executable, data) {
  const old = process.env.TRAINER_STUDIO_DATA_ROOT;
  process.env.TRAINER_STUDIO_DATA_ROOT = data;
  try { return new WorkerBridge(executable, { requestTimeout: 180000 }); }
  finally { if (old === undefined) delete process.env.TRAINER_STUDIO_DATA_ROOT; else process.env.TRAINER_STUDIO_DATA_ROOT = old; }
}
async function offlineRun(maker, projectId, code, expected = 'completed') {
  const logs = [];
  let timer, listener, runId;
  const done = new Promise((resolve, reject) => {
    timer = setTimeout(() => reject(new Error('Offline script timed out')), 30000);
    listener = event => {
      if (event.name === 'script.state' && event.data.running) runId = event.data.runId;
      if (event.name === 'script.log' && event.data.runId === runId) logs.push(event.data);
      if (event.name === 'script.state' && !event.data.running && event.data.runId === runId) resolve(event.data);
    };
    maker.on('event', listener);
  });
  // Attach a handler immediately so a request failure cannot leave an unobserved timeout rejection.
  done.catch(() => {});
  try {
    const started = await maker.request('maker.run', { projectId, code, offline: true, timeoutSeconds: 15 });
    assert.equal(started.success, true);
    const outcome = await done;
    assert.ok(runId, 'Offline execution did not report a run identity');
    assert.equal(outcome.state, expected, JSON.stringify(outcome));
    return { outcome, logs };
  } finally { clearTimeout(timer); maker.off('event', listener); }
}
function command(executable, args, env = {}) {
  return new Promise((resolve, reject) => {
    const child = spawn(executable, args, { windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'], env: { ...process.env, ...env } });
    let stdout = '', stderr = '';
    child.stdout.on('data', b => stdout += b); child.stderr.on('data', b => stderr += b);
    child.on('error', reject); child.on('exit', code => code === 0 ? resolve(stdout) : reject(new Error(stderr || `Exit ${code}`)));
  });
}
async function main() {
  let maker;
  try {
    maker = bridge(host, path.join(output, 'library'));
    for (const fixture of [{ engine: 'Godot', label: 'Godot-PCK' }, { engine: 'GameMaker', label: 'GameMaker' },
      { engine: 'Godot', label: 'Godot-explicit-PCZ', explicitZip: true }, { engine: "Ren'Py", label: 'RenPy-loose' },
      { engine: 'Source', label: 'Source-VPK', category: 'Scripts', resourcePath: 'scripts/vscripts/player.nut' },
      { engine: 'Source 2', label: 'Source2-VPK', category: 'Scripts', resourcePath: 'scripts/vscripts/player.nut' },
      { engine: 'Unreal Engine', label: 'Unreal-loose', category: 'Maps', resourcePath: '/Game/Maps/Start' },
      { engine: 'RPG Maker XP', label: 'RGSS1', generation: 1, extension: '.rxdata', category: 'Scripts', resourcePath: 'Data/Scripts.rxdata#/0' },
      { engine: 'RPG Maker VX', label: 'RGSS2', generation: 2, extension: '.rvdata', category: 'Scripts', resourcePath: 'Data/Scripts.rvdata#/0' },
      { engine: 'RPG Maker VX Ace', label: 'RGSS3', generation: 3, extension: '.rvdata2', category: 'Scripts', resourcePath: 'Data/Scripts.rvdata2#/0' }]) {
      const { engine, label, explicitZip } = fixture;
      const gameDirectory = path.join(output, label); fs.mkdirSync(gameDirectory);
      const exe = path.join(gameDirectory, 'Fixture.exe');
      // An apphost without its managed companion is static native PE evidence, never executed here.
      fs.copyFileSync(host, exe);
      const write = (file, value) => { const dest = path.join(gameDirectory, file); fs.mkdirSync(path.dirname(dest), { recursive: true }); fs.writeFileSync(dest, value); };
      if (engine.startsWith('Source')) {
        write(engine === 'Source 2' ? 'engine2.dll' : 'engine.dll', fs.readFileSync(host));
        write('project/' + (engine === 'Source 2' ? 'gameinfo.gi' : 'gameinfo.txt'), 'GameInfo { FileSystem { SearchPaths { Game "|gameinfo_path|." } } }');
        write('project/pak01_dir.vpk', sourceVpk());
      } else if (engine === 'Unreal Engine') {
        write('Fixture.uproject', '{"FileVersion":3}');
        write('Content/Maps/Start.umap', 'owned metadata fixture');
        write('Content/Actors/Player.uasset', 'owned metadata fixture');
        write('Config/DefaultGame.ini', '[Game]\n');
      } else if (fixture.generation) {
        write('Game.ini', `[Game]\nLibrary=RGSS${fixture.generation}01.dll\nScripts=Data/Scripts${fixture.extension}\n`);
        write('Data/Scripts' + fixture.extension, rgssScripts('Game_Player'));
        write('Data/Map001' + fixture.extension, 'owned metadata fixture');
      } else if (engine === "Ren'Py") {
        for (const file of ['renpy/bootstrap.py', 'game/script.rpy', 'game/script.rpyc', 'game/images/Hero.webp',
          'game/audio/theme.ogg', 'game/archive.rpa', 'game/saves/ignored.rpy']) {
          const destination = path.join(gameDirectory, file);
          fs.mkdirSync(path.dirname(destination), { recursive: true });
          fs.writeFileSync(destination, Buffer.from([0xff, 0x00, 0xfe])); // Deliberately not executable/deserializable content.
        }
      } else {
        fs.writeFileSync(path.join(gameDirectory, engine === 'Godot' ? 'Fixture.pck' : 'data.win'), engine === 'Godot'
          ? godotPack(explicitZip ? ['levels/WrongDefault.tscn'] : ['levels/Main.tscn.remap', 'scripts/Player.gd.remap', 'shaders/Glow.gdshader']) : gameMakerArchive('obj_player'));
      }
      const profile = await maker.request('maker.createProject', { displayName: label + ' packaged check', executablePath: exe });
      if (explicitZip) {
        const workingDirectory = path.join(gameDirectory, 'working folder');
        fs.mkdirSync(path.join(workingDirectory, 'packs'), { recursive: true });
        fs.writeFileSync(path.join(workingDirectory, 'packs', 'selected project.pcz'),
          godotZip(['project.godot', 'levels/Selected.tscn.remap', 'scripts/ZipPlayer.gd', 'shaders/ZipGlow.gdshader']));
        await maker.request('maker.project.save', { projectId: profile.id, displayName: profile.displayName,
          executablePath: exe, launchExecutablePath: exe, launchArguments: '--headless --main-pack "packs/selected project.pcz"',
          workingDirectory, iconPath: profile.iconPath || '', sourceRoot: profile.sourceRoot || '',
          backend: profile.backend, monoEndpoint: profile.monoEndpoint });
      }
      const created = await maker.request('maker.helper', { projectId: profile.id, operationId: randomUUID() });
      assert.equal(created.helper.projectEngine, engine); assert.ok(created.helper.nativeProviderVersion >= 5);
      assert.match(created.starter.script, /game\.Resources\./);
      const compile = await maker.request('maker.compile', { projectId: profile.id, code: created.starter.script });
      assert.equal(compile.success, true, JSON.stringify(compile.diagnostics));
      const rows = await maker.request('maker.helper.members', { projectId: profile.id, kind: 'ProjectResource', limit: 100 });
      assert.ok(rows.items.length > 0 && rows.items.every(row => row.helperName.startsWith('game.Resources.')));
      if (explicitZip) {
        assert.equal(rows.total, 4);
        assert.ok(rows.items.some(row => row.member === 'Selected.tscn'));
        assert.ok(rows.items.every(row => !JSON.stringify(row).includes('WrongDefault')));
        assert.ok(created.helper.notes.some(note => note.includes('--main-pack')));
      }
      if (engine === "Ren'Py") {
        assert.equal(rows.total, 5);
        assert.ok(rows.items.some(row => row.helperName === 'game.Resources.Scripts.script_rpy'));
        assert.ok(rows.items.every(row => !JSON.stringify(row).includes('ignored.rpy')));
        assert.ok(created.helper.notes.some(note => note.includes('packed contents were not indexed')));
      }
      const completionCode = created.starter.script + '\ngame.Resources.';
      const completion = await maker.request('maker.complete', { projectId: profile.id, code: completionCode, position: completionCode.length });
      const category = fixture.category || (engine === 'Godot' ? 'Scenes' : engine === "Ren'Py" ? 'Scripts' : 'Objects');
      assert.ok(completion.items.some(item => item.text === category));
      const runnable = created.starter.script + (engine === "Ren'Py" ? '\nLog(game.Resources.Scripts.script_rpy.Location);' : '') +
        (fixture.resourcePath ? `\nvar resource = Inputs.Choice("resource", "${fixture.resourcePath}", new[] { "${fixture.resourcePath}" }, label: "Resource");\nLog(game.Project.GetByResourcePath(resource).ResourcePath);` : '');
      const ran = await offlineRun(maker, profile.id, runnable);
      assert.ok(ran.logs.length, 'Starter did not emit any output');
      const expectedValue = fixture.resourcePath || (engine === 'Godot' ? (explicitZip ? 'res://levels/Selected.tscn' : 'res://levels/Main.tscn')
        : engine === "Ren'Py" ? 'game/script.rpy' : 'Object asset ID: 1');
      assert.ok(ran.logs.some(log => log.message.includes(expectedValue)),
        'Starter did not return the expected project path or asset ID');
      await assert.rejects(maker.request('maker.run', { projectId: profile.id, code: 'Log("normal");' }), /attach/i);
      const denied = await offlineRun(maker, profile.id, 'Log(Api.Read<int>(0x1234));', 'failed');
      assert.match(denied.outcome.error || JSON.stringify(denied.outcome), /offline/i);
      const deniedDrawing = await offlineRun(maker, profile.id, 'Draw.BeginFrame(800, 600); Draw.Text(1, 1, "fixture"); Draw.Present();', 'failed');
      assert.match(deniedDrawing.outcome.error || JSON.stringify(deniedDrawing.outcome), /offline/i);
      const exported = path.join(output, label + '.trainer.zip');
      await maker.request('maker.project.export', { projectId: profile.id, path: exported });
      const imported = await maker.request('maker.project.import', { path: exported, executablePath: exe });
      await offlineRun(maker, imported.id, runnable);
      assert.equal((await maker.request('maker.helper', { projectId: profile.id, operationId: randomUUID() })).reused, true);
      report.engines.push({ engine, label, projectId: profile.id, artifactId: created.helper.artifactId,
        resourceCount: rows.total, logs: ran.logs, helper: created.helper, executableSha256: hash(exe) });
    }
    const status = await maker.request('maker.status');
    assert.ok(!status.target && !status.memory?.attached);
    report.checks.push('packaged generation, completion, offline path/ID execution, denied target reads and drawing, normal Run attachment requirement, export/import, cache reuse',
      'explicit Godot PCZ pack selected through saved launch arguments and working directory overrides the default PCK',
      'RenPy loose script and asset names with direct named script access, save-folder exclusion, and RPA contents explicitly unavailable',
      'Source/Source2 VPK paths, Unreal logical map paths and RGSS1/2/3 script sections selected by Inputs.Choice and looked up by GetByResourcePath');
    report.success = true;
    console.log(JSON.stringify({ success: true, output, engines: report.engines.map(({ engine, label, resourceCount }) => ({ engine, label, resourceCount })) }));
  } catch (error) { report.error = error.stack; throw error; }
  finally {
    if (maker) await maker.close();
    fs.writeFileSync(path.join(output, 'report.json'), JSON.stringify(report, null, 2));
  }
}
main().catch(error => { console.error(error); process.exitCode = 1; });
