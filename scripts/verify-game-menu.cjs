'use strict';
// On an interactive Windows desktop, build TrainerStudio.LauncherHost, then run:
// <electron.exe> scripts/verify-game-menu.cjs
// Add --dx11 to exercise the real LauncherHost and injected renderer on a WARP game.
// --dx11 --background checks attach/detach and inactive input without taking focus.
// Optionally pass --package <portable folder> to use its app.asar, host and native DLL.
// Opens an owned game window, briefly uses the pointer and Ctrl+Shift shortcuts,
// and exercises the real Launcher main process, preload and renderer with a fixture broker.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { EventEmitter, once } = require('node:events');
const { execFileSync, spawn } = require('node:child_process');
const { createInterface } = require('node:readline');
const { createHash, randomUUID } = require('node:crypto');
const { app, BrowserWindow, screen, globalShortcut } = require('electron');

const root = path.resolve(__dirname, '..'), launcher = path.join(root, 'src/TrainerStudio.Launcher');
const cache = path.join(root, '.cache');
fs.mkdirSync(cache, { recursive: true });
const scratch = fs.mkdtempSync(path.join(cache, 'game-menu-focus-'));
const directx = process.argv.includes('--dx11');
const backgroundOnly = directx && process.argv.includes('--background');
const packageIndex = process.argv.indexOf('--package');
const resources = packageIndex >= 0 && path.resolve(process.argv[packageIndex + 1], 'launcher/resources');
if (resources) Object.defineProperty(process, 'resourcesPath', { value: resources });
const application = resources ? path.join(resources, 'app.asar') : launcher;
app.setPath('userData', path.join(scratch, 'electron'));
process.env.TRAINER_STUDIO_STATE_ROOT = scratch;
if (directx) process.env.TRAINER_STUDIO_DATA_ROOT = scratch;
app.disableHardwareAcceleration();

const id = randomUUID(), sessionId = randomUUID(), first = randomUUID(), second = randomUUID();
const checks = [], activations = [];
let latestWindow, latestFrame;
const pause = ms => new Promise(resolve => setTimeout(resolve, ms));
async function until(read, label, timeout = 5000) {
  const deadline = Date.now() + timeout;
  do {
    const result = await read();
    if (result) return result;
    await pause(25);
  } while (Date.now() < deadline);
  throw new Error('Timed out waiting for ' + label);
}

let game, replies, handle, start, attached = false, queue = Promise.resolve();
async function readReply() {
  const line = await replies.next();
  if (line.done || line.value.startsWith('error ')) throw new Error(line.value || 'The owned game window exited.');
  return line.value;
}
function command(line) {
  const result = queue.then(() => { game.stdin.write(line + '\n'); return readReply(); });
  queue = result.catch(() => {});
  return result;
}
async function gameWindow() {
  const [x, y, width, height, focused, deactivations] = (await command('window')).split(' ').map(Number);
  return { trainerId: id, sessionId, processId: game.pid, startTimeUtcTicks: start, windowId: handle,
    available: true, visible: true, minimized: false, foreground: focused === 1, clientRect: { x, y, width, height }, deactivations };
}
const controls = [{ id: first, name: 'Fixture action', kind: 'Button', value: '1' },
  { id: second, name: 'Fixture loadout', kind: 'ScriptToggle', parameters: [
    { key: 'item', label: 'Item', kind: 'Choice', valueKind: 'Int64', defaultValue: '9007199254740993',
      choices: [{ label: 'First item', value: '9007199254740993' }, { label: 'Second item', value: '9007199254740995' }] },
    { key: 'rate', label: 'Fire rate', kind: 'Number', valueKind: 'Int32', defaultValue: '100', useSlider: true, minimum: '25', maximum: '500', step: '25' }] }];
class FixtureBroker extends EventEmitter {
  async request(method, parameters) {
    const trainer = { id, name: 'Owned game window', controlCount: controls.length, running: [{ processId: game.pid, startTimeUtcTicks: start }] };
    switch (method) {
      case 'launcher.library': return { trainers: [trainer] };
      case 'launcher.open': return { ...trainer, matches: trainer.running, published: true, buildMatches: true, controls };
      case 'launcher.attach': attached = true; return { success: true };
      case 'launcher.status': return { trainerId: attached ? id : null, memory: { attached, sessionId, processId: game.pid }, controls: [] };
      case 'launcher.gameWindow': return gameWindow();
      case 'launcher.activate': activations.push(parameters); return { success: true };
      default: throw new Error('Unexpected broker request ' + method);
    }
  }
}

async function run() {
  assert.equal(process.platform, 'win32');
  const compiler = path.join(process.env.SystemRoot, 'Microsoft.NET/Framework64/v4.0.30319/csc.exe');
  const executable = path.join(scratch, 'GameMenuWindow.exe');
  execFileSync(compiler, ['/nologo', '/target:exe', '/platform:x64', '/reference:System.Windows.Forms.dll,System.Drawing.dll',
    '/out:' + executable, path.join(launcher, 'tests/fixtures/GameMenuWindow.cs'), path.join(launcher, 'tests/fixtures/DirectX11Window.cs')], { windowsHide: true });
  game = spawn(executable, [String(process.pid), ...(directx ? ['dx11'] : []), ...(backgroundOnly ? ['background'] : [])],
    { stdio: ['pipe', 'pipe', 'inherit'], windowsHide: true });
  replies = createInterface({ input: game.stdout })[Symbol.asyncIterator]();
  const ready = (await readReply()).split(' ');
  assert.equal(ready[0], 'ready'); [, handle, start] = ready;
  let before;
  if (!backgroundOnly) {
    await command('focus');
    before = await until(async () => { const state = await gameWindow(); return state.foreground && state; }, 'owned game foreground');
  }

  const bridgePath = require.resolve(path.join(application, 'bridge.cjs'));
  if (directx) {
    const RealBroker = require(bridgePath).WorkerBridge;
    require.cache[bridgePath].exports = { WorkerBridge: class extends RealBroker {
      async request(method, ...args) {
        const result = await super.request(method, ...args);
        if (method === 'launcher.gameWindow') latestWindow = result;
        if (method === 'launcher.internalMenuFrame') latestFrame = { ...result, sentVisible: args[0].visible };
        return result;
      }
    } };
    const folder = path.join(scratch, 'published', id);
    fs.mkdirSync(folder, { recursive: true });
    fs.writeFileSync(path.join(folder, 'trainer.json'), JSON.stringify({ schemaVersion: 1, publishedAt: new Date().toISOString(),
      profile: { id, displayName: 'DirectX menu fixture', executablePath: executable,
        expectedSha256: createHash('sha256').update(fs.readFileSync(executable)).digest('hex'),
        controls: [{ id: first, name: 'Record activation', kind: 'Script', script: 'Log("Internal menu activated");' }] } }));
  } else {
    require.cache[bridgePath] = { id: bridgePath, filename: bridgePath, loaded: true, exports: { WorkerBridge: FixtureBroker } };
  }
  // Keep the library window loaded without displaying it in front of the game fixture.
  app.once('browser-window-created', (_event, library) => { library.show = () => {}; });
  require(path.join(application, 'main.cjs'));
  await app.whenReady();
  const library = await until(() => BrowserWindow.getAllWindows()[0], 'Launcher');
  await until(() => library.webContents.executeJavaScript('!!window.trainer && !!document.getElementById("cards")'), 'preload and renderer');
  await library.webContents.executeJavaScript(`window.trainer.attach({id:${JSON.stringify(id)}})`);
  if (directx) {
    if (!backgroundOnly) await until(async () => Number(await command('colors')) === 1, 'plain game frame');
    await library.webContents.executeJavaScript(`window.trainer.onEvent(event => {
      if (event.name === 'launcher.internalMenuStatus') window.fixtureMenuStatus = event.data.message;
    }); window.trainer.overlay(${JSON.stringify(id)}, true, true, true)`);
    const menu = await until(() => BrowserWindow.getAllWindows().find(view => view !== library), 'hidden menu renderer');
    if (backgroundOnly) {
      try { await until(() => latestFrame?.sentVisible === false && latestFrame.status === 0, 'real background renderer response'); }
      catch (error) { throw new Error(error.message + '. ' + await library.webContents.executeJavaScript('window.fixtureMenuStatus') +
        ' ' + JSON.stringify({ latestWindow, latestFrame })); }
      assert.equal(menu.isVisible(), false);
      assert.equal(latestWindow.foreground, false);
      assert.equal(globalShortcut.isRegistered('Control+Shift+Enter'), false);
      await library.webContents.executeJavaScript('window.trainer.detach()');
      checks.push('Real game attachment, renderer injection and detach succeeded with the background fixture; menu and action shortcuts stayed hidden');
      return;
    }
    await command('focus'); // The player's normal next step after opening the menu in Launcher.
    try { await until(() => globalShortcut.isRegistered('Control+Shift+Enter'), 'acknowledged DX11 presentation', 12000); }
    catch (error) { throw new Error(error.message + '. ' + await library.webContents.executeJavaScript('window.fixtureMenuStatus') +
      ' ' + JSON.stringify({ latestWindow, latestFrame, fixture: await command('window'), foreground: await command('foreground') })); }
    assert.equal(menu.isVisible(), false);
    await until(async () => Number(await command('colors')) > 25, 'menu pixels in the game client');
    checks.push('Attached to a running WARP game and displayed the trainer in DirectX 11 while the Electron panel stayed hidden');
    await command('key 13');
    await until(async () => (await library.webContents.executeJavaScript('window.trainer.status()')).scriptLogs
      ?.some(entry => entry.message === 'Internal menu activated'), 'script from game menu keyboard input', 12000);
    checks.push('Physical Ctrl+Shift+Enter executed the published script with the game in front');
    await library.webContents.executeJavaScript('window.trainer.detach()');
    await until(async () => Number(await command('colors')) === 1, 'game-only frames after detach');
    assert.equal(globalShortcut.isRegistered('Control+Shift+Enter'), false);
    checks.push('Detach removed menu pixels and released the input shortcuts');
    return;
  }
  await library.webContents.executeJavaScript(`window.trainer.overlay(${JSON.stringify(id)}, true, true)`);
  const menu = await until(() => BrowserWindow.getAllWindows().find(view => view !== library && view.isVisible()), 'visible game menu');
  const inspect = code => menu.webContents.executeJavaScript(code);
  await until(() => inspect('document.body.classList.contains("game-menu") && document.querySelector(".control-action")?.disabled === false'), 'menu control');
  await pause(250); // Let the opening animation finish before measuring the click.
  assert.equal(menu.isFocusable(), false);
  const point = await inspect(`(() => { const button = document.querySelector('.control-action');
    button.scrollIntoView({block:'nearest'}); const r = button.getBoundingClientRect(); return {x:r.x+r.width/2,y:r.y+r.height/2}; })()`);
  const bounds = menu.getContentBounds();
  const pixel = screen.dipToScreenPoint({ x: Math.round(bounds.x + point.x), y: Math.round(bounds.y + point.y) });
  await command(`click ${menu.getNativeWindowHandle().readBigUInt64LE()} ${pixel.x} ${pixel.y}`);
  await until(() => activations[0]?.controlId === first, 'physical click activation');
  checks.push('First mouse click activated the displayed control');
  for (const key of ['Down', 'Right', 'Tab', 'Delete', 'Enter'])
    assert.ok(globalShortcut.isRegistered('Control+Shift+' + key), 'The fixture menu needs Ctrl+Shift+' + key);
  await command('key 40'); // Down
  await until(() => inspect('document.querySelector(".game-menu-selected h3")?.textContent === "Fixture loadout"'), 'keyboard selection');
  await command('key 39'); // Right selects the second item
  await command('key 9');  // Tab selects the slider
  await command('key 39');
  await until(() => inspect('document.querySelector(".game-menu-field input")?.value === "125"'), 'slider adjustment');
  await command('key 46'); // Delete runs Off from unknown state
  await until(() => activations.length === 2, 'explicit Off');
  assert.equal(activations[1].controlId, second); assert.equal(activations[1].enabled, false);
  assert.deepEqual({ ...activations[1].inputs }, { item: '9007199254740995', rate: '125' });
  checks.push('Keyboard selected an exact 64-bit choice, adjusted the second input and ran Off from unknown');
  await until(() => inspect('document.querySelector(".game-menu-selected .switch")?.disabled === false'), 'ready control');
  await command('key 13'); // Enter runs On
  await until(() => activations.length === 3, 'keyboard activation');
  assert.equal(activations[2].enabled, true); assert.equal(activations[2].controlId, second);
  const after = await gameWindow();
  assert.equal(after.foreground, true); assert.equal(after.deactivations, before.deactivations);
  checks.push('Game window kept foreground and recorded zero deactivations during mouse and keyboard use');
  await library.webContents.executeJavaScript(`window.trainer.overlay(${JSON.stringify(id)}, false)`);
  assert.equal(globalShortcut.isRegistered('Control+Shift+Enter'), false);
  checks.push('Hiding the menu released its navigation shortcuts');
}

let finished = false;
async function finish(error) {
  if (finished) return;
  finished = true;
  if (game && game.exitCode === null) {
    const exited = once(game, 'exit');
    await Promise.race([command('exit').catch(() => {}).then(() => exited), pause(800)]);
    if (game.exitCode === null) game.kill();
  }
  const report = { electron: process.versions.electron, checks, error: error?.message || null };
  const file = path.join(scratch, 'result.json');
  fs.writeFileSync(file, JSON.stringify(report, null, 2) + '\n');
  console.log(JSON.stringify({ ...report, file }, null, 2)); app.exit(error ? 1 : 0);
}
const timer = setTimeout(() => void finish(new Error('Foreground smoke timed out.')), directx ? 65000 : 30000);
void run().then(() => finish(), finish).finally(() => clearTimeout(timer));
