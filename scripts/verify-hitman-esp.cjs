'use strict';
// Node runs the headless regression. Electron also renders an offscreen preview.
// The real ScriptWorker sees only this fixture's private pipe.
// The optional --source switch checks a changed option before exporting it from Maker.
const assert = require('node:assert/strict');
const { execFileSync } = require('node:child_process');
const { createHash, randomUUID } = require('node:crypto');
const { once } = require('node:events');
const fs = require('node:fs');
const net = require('node:net');
const path = require('node:path');
const { createInterface } = require('node:readline');
const { setTimeout: delay } = require('node:timers/promises');
const { app, BrowserWindow, ipcMain } = process.versions.electron ? require('electron') : {};
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');
const { readOptionBody, bindOption } = require('./builtin-option-source.cjs');

const root = path.resolve(__dirname, '..'), drawing = path.join(root, 'src/TrainerStudio.Launcher/drawing');
const trainer = path.join(root, 'trainers/HitmanWoA'), sourceRoot = path.join(trainer, 'Builtin');
const output = path.join(root, 'artifacts/hitman-esp-20261106');
const archive = path.join(trainer, 'Hitman-WoA.trainer.zip');
const packageRoot = path.resolve(process.env.TRAINER_STUDIO_PACKAGE_ROOT || path.join(root, 'artifacts/current'));
const workerExe = path.join(packageRoot, 'launcher/resources/host/workers/script/TrainerStudio.ScriptWorker.exe');
fs.mkdirSync(path.join(root, '.cache'), { recursive: true });
const scratch = fs.mkdtempSync(path.join(root, '.cache/hitman-esp-'));
if (app) {
  app.setPath('userData', path.join(scratch, 'electron'));
  app.disableHardwareAcceleration();
}
const hash = data => createHash('sha256').update(data).digest('hex');
const zipRead = name => execFileSync('tar.exe', ['-xOf', archive, name], { windowsHide: true, maxBuffer: 12 * 1024 * 1024 });
const profile = JSON.parse(zipRead('project.json')).profile;

function loadOption() {
  const opt = JSON.parse(fs.readFileSync(path.join(sourceRoot, 'controls.json'))).find(row => row.name === 'NPC ESP');
  assert.ok(opt, 'The HITMAN manifest must include NPC ESP.');
  const saved = profile.controls.find(control => control.name === opt.name);
  const reference = (saved?.script || profile.controls.find(control => control.script?.includes('trainer-helper:'))?.script)
    ?.match(/^#r "trainer-helper:([a-f\d]{64})"/im)?.[1].toLowerCase();
  const dll = profile.files.find(file => file.sha256.toLowerCase() === reference && file.relativePath.endsWith('.dll'));
  assert.ok(dll, 'The editable trainer must include the generated HITMAN helper.');
  const bytes = zipRead(dll.storedPath);
  assert.equal(hash(bytes), dll.sha256.toLowerCase());
  const storedPath = path.join(scratch, 'HitmanWoAGameHelper.dll');
  fs.writeFileSync(storedPath, bytes);
  const starter = profile.files.find(file => file.relativePath === path.posix.join(path.posix.dirname(dll.relativePath), 'Example.csx'));
  assert.ok(starter, 'The editable trainer must include its generated helper example.');
  const code = bindOption(fs.readFileSync(path.join(sourceRoot, 'guard.csx'), 'utf8'), readOptionBody(sourceRoot, opt.script),
    { artifactId: dll.sha256.toLowerCase(), example: zipRead(starter.storedPath).toString('utf8'),
      inputs: [{ path: profile.executablePath, sha256: profile.expectedSha256 }] }, profile.executablePath);
  const sourceOnly = process.argv.includes('--source');
  if (!sourceOnly) assert.equal(saved?.script.replace(/\r\n/g, '\n'), code.replace(/\r\n/g, '\n'), 'Re-export the current ESP script from Maker.');
  const range = { key: 'range', kind: 'Number', label: 'Maximum distance (m)', valueKind: 'Int32',
    defaultValue: '75', minimum: '5', maximum: '200', step: '5', useSlider: true };
  return { code: sourceOnly ? code : saved.script, parameters: sourceOnly ? [range] : saved.parameters,
    assets: { strict: true, files: [{ ...dll, storedPath, referenceAliases: [] }] } };
}

const marker = (id, x, headY, y, distance) => ({ id, x, y, headX: x, headY, distance });
const wide = { aspect: 16 / 9, markers: [marker('A', .26, .26, .77, 12), marker('B', .58, .44, .7, 31),
  marker('C', .79, .43, .57, 69), marker('far', .45, .4, .55, 90), marker('offscreen', 1.4, .3, .6, 20)] };
const edge = { aspect: 4 / 3, markers: [marker('edge', 0, -.1, .25, 15)] };
const inset = { aspect: 16 / 9, viewport: { left: .1, right: .9, top: .2, bottom: .8 },
  markers: [marker('edge', .1, .1, .5, 25), marker('outside', .45, .1, .19, 10)] };
const waiting = { aspect: 1, markers: [], waiting: 'Waiting for the gameplay camera.' };
async function exercise(option) {
  const name = 'TrainerStudio.EspFixture.' + randomUUID(), authorization = randomUUID();
  let frames = [], readCount = 0, stopping = false, waitOnStop = false, brokerError;
  function reply(request) {
    assert.equal(request.authorizationId, authorization);
    if (request.method === 'drawing.present') { frames.push(request.drawing); return {}; }
    assert.equal(request.method, 'native.glacier', 'The ESP script may only read its projection snapshot and draw.');
    const read = request.glacier;
    assert.equal(read.operation, 'GetEntity'); assert.equal(read.entity.kind, 'Player'); assert.equal(read.property, 'trainer.NpcEsp');
    assert.equal(read.expectedSha256, profile.expectedSha256); assert.equal(read.expectedModule, 'HITMAN3.exe'); assert.equal(read.count, 32);
    const data = stopping ? (waitOnStop ? null : wide) : [wide, waiting, waiting, edge, inset, { aspect: 4 / 3, markers: [] }, null, null, wide][readCount++];
    if (data === null) return { glacier: { ready: true, confirmed: true, message: 'Waiting for a playable mission.' } };
    if (!data) return { error: 'Unsupported fixture build.' };
    return { glacier: { entity: { id: '0000000000000001', properties: { 'trainer.NpcEsp': { type: 'NpcEsp', data } } } } };
  }
  const server = net.createServer(socket => {
    createInterface({ input: socket }).on('line', line => {
      try { socket.write(JSON.stringify(reply(JSON.parse(line))) + '\n'); }
      catch (error) { brokerError = error; socket.write(JSON.stringify({ error: error.message }) + '\n'); }
    });
  });
  server.listen('\\\\.\\pipe\\' + name);
  await once(server, 'listening');
  const worker = new WorkerBridge(workerExe, { args: [name] });
  async function run(range) {
    const runId = randomUUID();
    await worker.request('script.run', { ...option, inputs: { range: String(range) }, runId, brokerAuthorizationId: authorization });
    return runId;
  }
  async function waitFor(check) {
    const end = Date.now() + 5000;
    while (Date.now() < end) { if (brokerError) throw brokerError; if (await check()) return; await delay(20); }
    throw Error('Timed out waiting for the ESP worker. ' + JSON.stringify(await worker.request('script.status')));
  }
  try {
    await run(75);
    await waitFor(async () => !(await worker.request('script.status')).running);
    const failure = await worker.request('script.status');
    assert.equal(failure.state, 'failed'); assert.match(failure.error, /unsupported fixture build/i);
    assert.equal(readCount, 10); assert.equal(frames.length, 8); assert.equal(frames[5], null, 'Mission loss clears the visible frame.');
    assert.deepEqual(frames[6], frames[0], 'The same run resumes drawing when the mission player returns.');
    assert.equal(frames[7], null, 'An unsupported build ends the run and clears the frame.');
    const [first, cameraLost, clipped, insetFrame, empty] = frames;
    assert.equal(cameraLost, null, 'Camera loss clears once until a new gameplay camera is available.');
    assert.deepEqual([first.width, first.height, first.lifetimeMilliseconds], [1280, 720, 350]);
    assert.deepEqual(first.commands.filter(c => c.kind === 'text').map(c => c.text), ['12 m', '31 m', '69 m']);
    const boxes = first.commands.filter(c => c.kind === 'box');
    assert.equal(boxes.length, 6); assert.equal(boxes[0].color, '#14221F'); assert.equal(boxes[1].color, '#7AF2B8');
    assert.ok(Math.abs(boxes[0].x + boxes[0].width / 2 - .26 * first.width) < .001);
    assert.ok(Math.abs(boxes[0].y - .26 * first.height) < .001);
    assert.ok(Math.abs(boxes[0].height - .51 * first.height) < .001);
    assert.deepEqual([clipped.width, clipped.height, clipped.commands[0].x, clipped.commands[0].y], [960, 720, 0, 0]);
    assert.equal(clipped.commands[0].height, 180); assert.deepEqual(empty.commands, []);
    assert.deepEqual([insetFrame.commands[0].x, insetFrame.commands[0].y, insetFrame.commands[0].height], [128, 144, 216]);
    assert.deepEqual(insetFrame.commands.filter(c => c.kind === 'text').map(c => [c.text, c.y]), [['25 m', 144]]);
    stopping = true; frames = [];
    await run(15); await waitFor(() => frames.length > 0);
    assert.deepEqual(frames[0].commands.filter(c => c.kind === 'text').map(c => c.text), ['12 m']);
    waitOnStop = true;
    await waitFor(() => frames.at(-1) === null);
    await worker.request('script.stop');
    await waitFor(async () => (await worker.request('script.status')).state === 'stopped');
    const countAtStop = frames.length;
    await delay(200); assert.equal(frames.length, countAtStop, 'A stopped run must not publish fresh frames.');
    return first;
  } finally { await worker.close(); await new Promise(resolve => server.close(resolve)); }
}

// Render the actual emitted frame through the shipped canvas, on a neutral background for legibility.
async function preview(frame) {
  const view = new BrowserWindow({ width: 960, height: 540, show: false, useContentSize: true,
    webPreferences: { preload: path.join(drawing, 'preload.cjs'), offscreen: true, backgroundThrottling: false, sandbox: true } });
  try {
    await view.loadFile(path.join(drawing, 'index.html'));
    const token = randomUUID();
    const receipt = once(ipcMain, 'trainer:drawing-painted', { signal: AbortSignal.timeout(4000) });
    view.webContents.send('trainer:drawing-frame', { token, revision: 1, frames: [{ ...frame, expiresAt: Date.now() + frame.lifetimeMilliseconds }] });
    const [event, ack] = await receipt;
    assert.equal(event.sender, view.webContents); assert.equal(ack.token, token); assert.equal(view.isVisible(), false);
    const url = await view.webContents.executeJavaScript(`(() => {
      const canvas = document.getElementById('drawing'), ctx = canvas.getContext('2d');
      if (!ctx.getImageData(0, 0, canvas.width, canvas.height).data.some((value, i) => i % 4 === 3 && value)) throw Error('Empty drawing');
      const sample = document.createElement('canvas'); sample.width = canvas.width; sample.height = canvas.height;
      const bg = sample.getContext('2d'); bg.fillStyle = '#192321'; bg.fillRect(0, 0, canvas.width, canvas.height); bg.drawImage(canvas, 0, 0);
      return sample.toDataURL('image/png');
    })()`);
    fs.writeFileSync(path.join(output, 'npc-esp-preview.png'), Buffer.from(url.split(',')[1], 'base64'));
  } finally { view.destroy(); }
}

async function main() {
  if (app) await app.whenReady();
  const option = loadOption(), frame = await exercise(option);
  console.log('Verified ESP geometry, range, empty frames, camera and mission restart recovery, unsupported builds and cancellation while waiting.');
  if (!app) return;
  fs.mkdirSync(output, { recursive: true }); await preview(frame);
  const report = { scope: 'Real Roslyn worker and offscreen drawing canvas with synthetic NPCs. No game attachment.',
    savedOption: !process.argv.includes('--source'), scriptSha256: hash(option.code), sceneLossClear: true, stop: true, frame };
  fs.writeFileSync(path.join(output, 'npc-esp-drawing.json'), JSON.stringify(report, null, 2) + '\n');
  console.log('Verified the drawing canvas preview.');
  app.exit(0);
}
main().catch(error => { console.error(error); if (app) app.exit(1); else process.exitCode = 1; });
