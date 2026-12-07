'use strict';
// A real, offscreen WARP game and packaged hosts. This fixture never requests
// focus, opens a trainer menu, starts HITMAN, or changes the user's library.
// node scripts/verify-directx-drawing.cjs [packaged host folder] [--player]
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { randomUUID, createHash } = require('node:crypto');
const { spawn, execFileSync } = require('node:child_process');
const { createInterface } = require('node:readline');
const { setTimeout: delay } = require('node:timers/promises');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');

const root = path.resolve(__dirname, '..');
const folders = process.argv.slice(2).filter(arg => arg !== '--player');
assert.ok(folders.length <= 1, 'Expected at most one packaged host folder.');
const host = path.resolve(folders[0] || path.join(root, 'artifacts/current/launcher/resources/host'));
fs.mkdirSync(path.join(root, '.cache'), { recursive: true });
const scratch = fs.mkdtempSync(path.join(root, '.cache/dx-draw-smoke-'));
process.env.TRAINER_STUDIO_DATA_ROOT = scratch;
process.env.TRAINER_STUDIO_STATE_ROOT = scratch;
const executable = path.join(scratch, 'DrawGame.exe');
const code = 'while (true) { Cancellation.ThrowIfCancellationRequested(); Draw.BeginFrame(1280, 720); ' +
  'Draw.Box(80, 90, 50, 100, "#7AF2B8", 2); Draw.Text(80, 72, "12 m", "#FFFFFF", 15); Draw.Present(350); await Delay(100); }';

async function until(check, label) {
  const end = Date.now() + 12000;
  do { if (await check()) return; await delay(80); } while (Date.now() < end);
  throw new Error('Timed out waiting for ' + label);
}
async function exercise(app) {
  const game = spawn(executable, [String(process.pid), 'dx11', 'background'], { stdio: ['pipe', 'pipe', 'inherit'], windowsHide: true });
  const lines = createInterface({ input: game.stdout })[Symbol.asyncIterator]();
  const reply = async () => {
    const next = await lines.next();
    if (next.done) throw Error('The owned game closed.');
    return next.value;
  };
  const command = async text => { game.stdin.write(text + '\n'); return reply(); };
  const maker = app === 'maker';
  const bridge = new WorkerBridge(path.join(host, maker ? 'TrainerStudio.MakerHost.exe' : 'TrainerStudio.LauncherHost.exe'));
  const call = (method, args) => bridge.request(app + '.' + method, args);
  const controlId = randomUUID();
  let observedDesktopFrame = false;
  bridge.on('event', event => {
    if (event.name === 'script.drawing' && event.data?.frame?.commands?.some(c => c.text === '12 m')) observedDesktopFrame = true;
  });
  try {
    const [ready, , ticks] = (await reply()).split(' ');
    assert.equal(ready, 'ready');
    let id;
    if (maker) id = (await call('createProject', { displayName: 'Draw smoke', executablePath: executable })).id;
    else {
      id = randomUUID();
      const folder = path.join(scratch, 'published', id);
      fs.mkdirSync(folder, { recursive: true });
      fs.writeFileSync(path.join(folder, 'trainer.json'), JSON.stringify({ schemaVersion: 1, publishedAt: new Date().toISOString(),
        profile: { id, displayName: 'Draw smoke', executablePath: executable,
          expectedSha256: createHash('sha256').update(fs.readFileSync(executable)).digest('hex'),
          controls: [{ id: controlId, name: 'Draw boxes', kind: 'Script', script: code, timeoutSeconds: 45 }] } }));
    }
    const status = await call('attach', { [maker ? 'projectId' : 'id']: id, processId: game.pid, startTimeUtcTicks: ticks });
    const identity = { id, sessionId: status.memory.sessionId };
    assert.equal((await call('drawingMode', identity)).mode, 'auto');
    await call('drawingMode', { ...identity, mode: 'desktop' });
    if (maker) await call('run', { projectId: id, code, timeoutSeconds: 45 });
    else await call('activate', { id, controlId });
    await until(() => observedDesktopFrame, app + ' desktop Draw frame');
    assert.equal(await command('renderer-loaded'), 'no');
    await call('drawingMode', { ...identity, mode: 'auto' });
    await until(async () => await command('renderer-loaded') === 'yes', app + ' script-only DirectX renderer');
    assert.equal((await call('gameWindow')).foreground, false);
    assert.ok(!['directx11', 'directx12'].includes((await call('drawingMode', identity)).backend));
    await call(maker ? 'stop' : 'stopScript');
    await until(async () => (await call('drawingMode', identity)).backend === 'idle', app + ' cleared drawing');
    await call('detach');
    console.log(app + ': desktop and automatic routing, real script-only attachment, background suppression, Stop and detach passed.');
  } finally {
    try { await bridge.close(); } finally { game.stdin.end('exit\n'); }
  }
}

(async () => {
  const source = path.join(root, 'src/TrainerStudio.Launcher/tests/fixtures');
  execFileSync(path.join(process.env.SystemRoot, 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'), [
    '/nologo', '/target:exe', '/platform:x64', '/reference:System.Windows.Forms.dll,System.Drawing.dll',
    '/out:' + executable, path.join(source, 'GameMenuWindow.cs'), path.join(source, 'DirectX11Window.cs')
  ], { windowsHide: true });
  if (!process.argv.includes('--player')) await exercise('maker');
  await exercise('launcher');
})().catch(error => { console.error(error); process.exitCode = 1; });
