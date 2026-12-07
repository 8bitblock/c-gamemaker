'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const { EventEmitter } = require('node:events');
const { pathToFileURL } = require('node:url');
const { canonicalAccelerator } = require('../keybindings.cjs');

const source = fs.readFileSync(path.join(__dirname, '../maker/main.cjs'), 'utf8');
const projectId = '11111111-1111-4111-8111-111111111111';
const controlId = '22222222-2222-4222-8222-222222222222';
const settle = () => new Promise(resolve => setImmediate(resolve));
function deferred() { let resolve; const promise = new Promise(complete => { resolve = complete; }); return { promise, resolve }; }

// Runs the actual Maker entry point and IPC handlers. No Electron window, backend,
// filesystem mutation, global shortcut, or game process is created by this harness.
async function createMaker({ packaged = true, env = {}, argv = [], request, close, reservedKeys = [], openResult, saveResult, messageResult, hasLock = true, rendererReady = true, iconFiles = new Map(), icons = new Map() } = {}) {
  const drawingCalls = [];
  const repository = path.resolve('maker-main-test-repository');
  const bundle = path.join(repository, 'artifacts', 'portable', 'launcher');
  const resourcesPath = path.join(bundle, 'resources');
  const sourceDirectory = packaged ? path.join(resourcesPath, 'app.asar', 'maker') : path.join(repository, 'src', 'TrainerStudio.Launcher', 'maker');
  const executable = path.join(bundle, 'Trainer Launcher.exe');
  const host = path.join(resourcesPath, 'host', 'TrainerStudio.MakerHost.exe');
  const helpers = path.join(env.TRAINER_STUDIO_DATA_ROOT || path.join(repository, 'localData', 'TrainerStudio'), 'helpers');
  const generatedFolder = path.join(helpers, 'fixture-helper');
  const existing = new Set([host, path.join(bundle, '..', 'TrainerStudio.exe'), generatedFolder]);
  const appPaths = new Map([['appData', path.join(repository, 'appData')], ['exe', executable]]);
  const handlers = new Map(), registered = new Map(), workers = [], calls = [], events = [], dialogs = [], revealed = [], spawned = [], lifecycle = [];
  const iconReads = [], iconStats = [], iconResizes = [], copied = [];
  function image(file) {
    const result = icons.get(file) || {};
    return {
      isEmpty: () => result.empty === true,
      resize(options) { iconResizes.push({ file, ...options }); return this; },
      toDataURL: () => result.data ?? 'data:image/png;base64,fixture'
    };
  }
  let mainWindow;
  const app = Object.assign(new EventEmitter(), {
    isPackaged: packaged, name: '', quitCount: 0,
    setName(name) { this.name = name; },
    getPath(name) { return appPaths.get(name); },
    setPath(name, value) { appPaths.set(name, value); },
    setAppUserModelId(value) { this.appUserModelId = value; },
    requestSingleInstanceLock: () => hasLock,
    whenReady: () => Promise.resolve(),
    async getFileIcon(file, options) {
      iconReads.push({ file, kind: 'executable', ...options }); await icons.get(file)?.wait;
      if (icons.get(file)?.error) throw icons.get(file).error;
      return image(file);
    },
    quit() { this.quitCount++; lifecycle.push('quit'); }
  });
  class MockWindow extends EventEmitter {
    constructor(options) {
      super(); mainWindow = this; this.options = options; this.destroyed = false; this.visible = false; this.minimized = false;
      this.webContents = Object.assign(new EventEmitter(), {
        mainFrame: { url: '' },
        send(channel, value) { events.push({ channel, value }); },
        setWindowOpenHandler(callback) { this.openHandler = callback; },
        session: { setPermissionRequestHandler(callback) { this.permissionHandler = callback; } }
      });
    }
    removeMenu() { this.menuRemoved = true; }
    isDestroyed() { return this.destroyed; }
    isMinimized() { return this.minimized; }
    restore() { this.minimized = false; this.restored = true; }
    focus() { this.focused = true; }
    show() { this.visible = true; }
    async loadFile(file) { this.webContents.mainFrame.url = pathToFileURL(file).href; this.emit('ready-to-show'); }
    close() {
      let prevented = false;
      this.emit('close', { preventDefault() { prevented = true; } });
      if (!prevented) this.destroyed = true;
      return prevented;
    }
  }
  class MockBridge extends EventEmitter {
    constructor(file, options) { super(); this.executable = file; this.options = options; this.closed = false; this.closeCount = 0; workers.push(this); }
    async request(method, parameters, timeout) { calls.push({ method, parameters, timeout: timeout ?? this.options.requestTimeout }); return request ? request(method, parameters) : { success: true, method }; }
    async close() {
      this.closeCount++; lifecycle.push('host.close.started');
      if (close) await close(this);
      this.closed = true; lifecycle.push('host.close.completed'); this.emit('disconnected', 'Closed by owner');
    }
  }
  const electron = {
    app, BrowserWindow: MockWindow,
    nativeImage: { createFromPath(file) { iconReads.push({ file, kind: 'custom' }); return image(file); } },
    clipboard: { async writeText(value) { copied.push(value); } },
    ipcMain: { handle: (name, callback) => handlers.set(name, callback) },
    dialog: {
      async showOpenDialog(owner, options) { dialogs.push({ kind: 'open', owner, options }); return openResult || { canceled: false, filePaths: [path.join(repository, 'selected.cs')] }; },
      async showSaveDialog(owner, options) { dialogs.push({ kind: 'save', owner, options }); return saveResult || { canceled: false, filePath: path.join(repository, 'saved.txt') }; },
      async showMessageBox(owner, options) { dialogs.push({ kind: 'message', owner, options }); return messageResult || { response: 0 }; }
    },
    shell: { showItemInFolder(folder) { revealed.push(folder); } },
    globalShortcut: {
      unregisterAll() { lifecycle.push('shortcuts.clear'); registered.clear(); },
      register(key, callback) { if (registered.has(key) || reservedKeys.includes(key)) return false; registered.set(key, callback); return true; }
    }
  };
  vm.runInNewContext(source, {
    __dirname: sourceDirectory,
    process: { resourcesPath, env: { LOCALAPPDATA: path.join(repository, 'localData'), ...env }, argv },
    require(name) {
      if (name === 'electron') return electron;
      if (name === '../bridge.cjs') return { WorkerBridge: MockBridge };
      if (name === '../keybindings.cjs') return { canonicalAccelerator };
      if (name === '../drawing-overlay.cjs') return { createDrawingOverlay(options) {
        drawingCalls.push({ method: 'create', options });
        return Object.fromEntries(['accept', 'clear', 'stopRun', 'dispose'].map(method => [method, data => drawingCalls.push({ method, data })]));
      } };
      if (name === 'node:fs') return { existsSync: file => existing.has(file), statSync: () => ({ mtimeMs: 0 }), promises: {
        async stat(file) {
          iconStats.push(file); const info = iconFiles.get(file); if (!info) throw new Error('File does not exist.');
          return { mtimeMs: 1, size: 100, isFile: () => !info.directory, ...info };
        }
      } };
      if (name === 'node:child_process') return { spawn(file, args, options) { spawned.push({ file, args, options }); return { unref() {} }; } };
      return require(name);
    }
  }, { filename: 'maker/main.cjs' });
  await settle();
  const event = () => ({ sender: mainWindow.webContents, senderFrame: mainWindow.webContents.mainFrame });
  if (rendererReady && mainWindow) await handlers.get('maker:ready')(event());
  return {
    app, appPaths, handlers, registered, workers, calls, events, dialogs, revealed, spawned, lifecycle, iconReads, iconStats, iconResizes, drawingCalls,
    repository, host, helpers, generatedFolder, sourceDirectory, copied,
    get window() { return mainWindow; },
    event,
    async invoke(name, value, sender = event()) { return handlers.get('maker:' + name)(sender, value); }
  };
}

test('Maker routes drawing only to the canvas and clears it on terminal state, detach and renderer failure', async () => {
  const main = await createMaker();
  await main.invoke('invoke', { method: 'maker.status' });
  const worker = main.workers[0];
  const frame = { runId: controlId, frame: { commands: [] } };
  worker.emit('event', { name: 'script.drawing', data: frame });
  assert.deepEqual(main.drawingCalls.map(call => call.method), ['create', 'accept']);
  assert.equal(main.events.some(event => event.value.name === 'script.drawing'), false);
  await main.drawingCalls[0].options.requestSnapshot();
  assert.equal(main.calls.at(-1).method, 'maker.gameWindow');
  worker.emit('event', { name: 'script.state', data: { runId: controlId, running: false } });
  assert.equal(main.drawingCalls.at(-1).method, 'stopRun');
  assert.equal(main.drawingCalls.at(-1).data, controlId);
  await main.invoke('invoke', { method: 'maker.detach' });
  assert.equal(main.drawingCalls.at(-1).method, 'clear');
  main.window.webContents.emit('render-process-gone');
  assert.equal(main.drawingCalls.at(-1).method, 'clear');
  const count = main.drawingCalls.length;
  worker.emit('event', { name: 'script.drawing', data: frame });
  assert.equal(main.drawingCalls.length, count);
  main.app.emit('will-quit');
  assert.equal(main.drawingCalls.at(-1).method, 'dispose');
});

test('Maker owns a separate userData directory and creates a sandboxed workbench window', async () => {
  const main = await createMaker();
  assert.equal(main.app.name, 'Trainer Maker');
  assert.equal(main.appPaths.get('userData'), path.join(main.repository, 'appData', 'trainer-maker'));
  assert.equal(main.app.appUserModelId, 'TrainerStudio.Maker');
  assert.equal(main.window.options.webPreferences.contextIsolation, true);
  assert.equal(main.window.options.webPreferences.nodeIntegration, false);
  assert.equal(main.window.options.webPreferences.sandbox, true);
  assert.equal(main.window.options.webPreferences.webSecurity, true);
  assert.equal(main.window.options.webPreferences.preload, path.join(main.sourceDirectory, 'preload.cjs'));
  assert.equal(main.window.options.icon, path.join(main.sourceDirectory, 'icon.png'));
  assert.equal(main.window.webContents.openHandler({ url: 'https://untrusted.example/' }).action, 'deny');
  let navigated = false; main.window.webContents.emit('will-navigate', { preventDefault() { navigated = true; } }); assert.equal(navigated, true);
  let granted; main.window.webContents.session.permissionHandler({}, 'camera', value => { granted = value; }); assert.equal(granted, false);
  assert.equal(main.workers.length, 0, 'Opening the Maker does not attach or start its worker before a request.');
  const isolated = await createMaker({ env: { TRAINER_STUDIO_DATA_ROOT: path.join(main.repository, 'isolated') } });
  assert.equal(isolated.appPaths.get('userData'), path.join(main.repository, 'isolated', 'electron-maker'));
});

test('Maker validates the Draw mode request and releases an attached host on editor crash', async () => {
  const main = await createMaker();
  const parameters = { id: projectId, sessionId: controlId, mode: 'desktop' };
  await assert.rejects(main.invoke('invoke', { method: 'maker.drawingMode', parameters: { ...parameters, mode: 'file' } }), /drawing/);
  assert.equal(main.workers.length, 0);
  await main.invoke('invoke', { method: 'maker.drawingMode', parameters });
  assert.deepEqual(main.calls.at(-1).parameters, parameters);
  main.window.webContents.emit('render-process-gone');
  assert.equal(main.calls.at(-1).method, 'maker.detach');
});

test('Maker RPC allowlist rejects unknown and malformed actions before starting a backend', async () => {
  const main = await createMaker();
  for (const request of [undefined, null, {}, { method: 42 }, { method: 'memory.write' }, { method: 'maker.memory.arbitrary' }, { method: 'launcher.attach' }, { method: 'maker.debug.breakpoints.deleteAll' }])
    await assert.rejects(main.invoke('invoke', request), /Unknown Maker action/);
  assert.equal(main.calls.length, 0); assert.equal(main.workers.length, 0);
});

test('Maker forwards script input preview through the trusted RPC bridge', async () => {
  const main = await createMaker();
  const parameters = { code: 'var name = Inputs.Text("name", "");', scriptDefinesInputs: true };
  await main.invoke('invoke', { method: 'maker.inputs.preview', parameters });
  assert.equal(main.calls.length, 1);
  assert.equal(main.calls[0].method, 'maker.inputs.preview');
  assert.deepEqual(main.calls[0].parameters, parameters);
});

test('Maker rejects foreign windows, child frames, navigated pages, and destroyed senders', async () => {
  const main = await createMaker();
  const valid = main.event();
  for (const sender of [
    { sender: {}, senderFrame: valid.senderFrame },
    { sender: valid.sender, senderFrame: { url: valid.senderFrame.url } },
    { sender: valid.sender, senderFrame: { url: 'https://untrusted.example/' } }
  ]) {
    await assert.rejects(main.invoke('invoke', { method: 'maker.memory.write', parameters: { projectId } }, sender), /Untrusted sender/);
    await assert.rejects(main.invoke('chooseFile', {}, sender), /Untrusted sender/);
    await assert.rejects(main.invoke('setHotkeys', { controls: [] }, sender), /Untrusted sender/);
    await assert.rejects(main.invoke('confirmClose', true, sender), /Untrusted sender/);
    await assert.rejects(main.invoke('ready', undefined, sender), /Untrusted sender/);
    await assert.rejects(main.invoke('projectIcon', projectId, sender), /Untrusted sender/);
  }
  const originalUrl = main.window.webContents.mainFrame.url;
  main.window.webContents.mainFrame.url = 'file:///some-other-page.html';
  await assert.rejects(main.invoke('invoke', { method: 'maker.library' }), /Untrusted sender/);
  main.window.webContents.mainFrame.url = originalUrl; main.window.destroyed = true;
  await assert.rejects(main.invoke('invoke', { method: 'maker.library' }, valid), /Untrusted sender/);
  assert.equal(main.calls.length, 0); assert.equal(main.dialogs.length, 0); assert.equal(main.workers.length, 0);
  assert.equal(main.iconStats.length, 0);
});

test('project icons resolve a saved project ID and reject renderer paths before touching files', async () => {
  const executable = path.resolve('icons-fixture/game.exe'), custom = path.resolve('icons-fixture/game.png');
  const main = await createMaker({ iconFiles: new Map([[executable, {}], [custom, {}]]),
    request: () => ({ profiles: [{ id: projectId, executablePath: executable, iconPath: custom }] }) });
  for (const invalid of [null, undefined, executable, {}, { projectId, iconPath: custom }, '11111111-1111-4111-8111-11111111111z'])
    await assert.rejects(main.invoke('projectIcon', invalid), /valid project/);
  assert.equal(main.workers.length, 0); assert.equal(main.iconStats.length, 0);
  assert.equal(await main.invoke('projectIcon', controlId), null); assert.equal(main.iconStats.length, 0);
  assert.equal(await main.invoke('projectIcon', projectId.toUpperCase()), 'data:image/png;base64,fixture');
  assert.deepEqual(main.iconReads, [{ file: custom, kind: 'custom' }]);
  assert.deepEqual(main.iconResizes, [{ file: custom, width: 128, height: 128, quality: 'best' }]);
  assert.ok(main.calls.every(call => call.method === 'maker.library'));
});

test('project icons fall back to executable artwork when custom images are missing, oversized, empty, or unsupported', async () => {
  const executable = path.resolve('icons-fixture/game.exe'), custom = path.resolve('icons-fixture/game.png');
  for (const [name, info, result, suffix] of [
    ['missing', null, {}, '.png'], ['oversized', { size: 8 * 1024 * 1024 + 1 }, {}, '.png'],
    ['directory', { directory: true }, {}, '.png'], ['empty', {}, { empty: true }, '.png'],
    ['unsupported', {}, {}, '.cs'], ['invalid output', {}, { data: 'file:///private/file' }, '.png']
  ]) {
    const source = custom.replace(/\.png$/, suffix), files = new Map([[executable, { size: 200 * 1024 * 1024 }]]);
    if (info) files.set(source, info);
    const main = await createMaker({ iconFiles: files, icons: new Map([[source, result]]),
      request: () => ({ profiles: [{ id: projectId, executablePath: executable, iconPath: source }] }) });
    assert.equal(await main.invoke('projectIcon', projectId), 'data:image/png;base64,fixture', name);
    assert.equal(main.iconReads.at(-1).file, executable, name); assert.equal(main.iconReads.at(-1).kind, 'executable', name);
    if (['missing', 'oversized', 'directory', 'unsupported'].includes(name)) assert.equal(main.iconReads.length, 1, name);
  }
  const missing = await createMaker({ request: () => ({ profiles: [{ id: projectId, executablePath: executable, iconPath: '' }] }) });
  assert.equal(await missing.invoke('projectIcon', projectId), null);
});

test('project icon requests share in-flight work and invalidate cached artwork when the saved path or file changes', async () => {
  const executable = path.resolve('icons-fixture/game.exe'), custom = path.resolve('icons-fixture/replacement.png');
  const gate = deferred(), files = new Map([[executable, {}], [custom, {}]]);
  const profile = { id: projectId, executablePath: executable, iconPath: '' };
  const main = await createMaker({ iconFiles: files, icons: new Map([[executable, { wait: gate.promise }], [custom, { data: 'data:image/png;base64,replacement' }]]),
    request: () => ({ profiles: [profile] }) });
  const first = main.invoke('projectIcon', projectId), second = main.invoke('projectIcon', projectId);
  await settle(); assert.equal(main.calls.length, 1); assert.equal(main.iconReads.length, 1);
  gate.resolve(); assert.deepEqual(await Promise.all([first, second]), ['data:image/png;base64,fixture', 'data:image/png;base64,fixture']);
  await main.invoke('projectIcon', projectId); assert.equal(main.iconReads.length, 1);
  files.set(executable, { mtimeMs: 2 }); await main.invoke('projectIcon', projectId); assert.equal(main.iconReads.length, 2);
  profile.iconPath = custom;
  assert.equal(await main.invoke('projectIcon', projectId), 'data:image/png;base64,replacement');
  assert.equal(main.iconReads.at(-1).file, custom);
});

test('transient executable icon failures are retried without changing the saved path or file timestamp', async () => {
  const executable = path.resolve('icons-fixture/game.exe');
  const icons = new Map([[executable, { error: new Error('The operating system icon service is temporarily unavailable.') }]]);
  const main = await createMaker({ iconFiles: new Map([[executable, {}]]), icons,
    request: () => ({ profiles: [{ id: projectId, executablePath: executable, iconPath: '' }] }) });
  assert.equal(await main.invoke('projectIcon', projectId), null);
  icons.set(executable, { data: 'data:image/png;base64,recovered' });
  assert.equal(await main.invoke('projectIcon', projectId), 'data:image/png;base64,recovered');
  assert.equal(main.iconReads.length, 2);
  assert.equal(await main.invoke('projectIcon', projectId), 'data:image/png;base64,recovered');
  assert.equal(main.iconReads.length, 2, 'Successful retry remains cached.');
});

test('project icon cache is bounded and the preload exposes only a project ID request', async () => {
  const files = new Map(), profile = { id: projectId, executablePath: '', iconPath: '' };
  const main = await createMaker({ iconFiles: files, request: () => ({ profiles: [profile] }) });
  for (let i = 0; i <= 200; i++) {
    profile.executablePath = path.resolve(`icons-fixture/game-${i}.exe`); files.set(profile.executablePath, {});
    await main.invoke('projectIcon', projectId);
  }
  profile.executablePath = path.resolve('icons-fixture/game-0.exe');
  await main.invoke('projectIcon', projectId); assert.equal(main.iconReads.length, 202);
  let exposed; const sent = [];
  vm.runInNewContext(fs.readFileSync(path.join(__dirname, '../maker/preload.cjs'), 'utf8'), {
    require: () => ({ contextBridge: { exposeInMainWorld(name, api) { assert.equal(name, 'maker'); exposed = api; } },
      ipcRenderer: { invoke: (...args) => { sent.push(args); return Promise.resolve(null); } } })
  });
  await exposed.projectIcon(projectId);
  assert.deepEqual(sent, [['maker:projectIcon', projectId]]);
});

test('Maker forwards tool RPC parameters exactly and reuses the packaged backend', async () => {
  const main = await createMaker({ request: (method, parameters) => ({ method, echo: parameters }) });
  for (const method of ['maker.library', 'maker.project.save', 'maker.project.captureBackup', 'maker.project.restoreBackup', 'maker.control.activate', 'maker.memory.scan', 'maker.memory.pointerCancel',
    'maker.debug.stack', 'maker.debug.methodBreakpoint', 'maker.discovery.bindCollection', 'maker.discovery.gameData', 'maker.discovery.networkMethods', 'maker.discovery.networkBinding', 'maker.recovery.openIl2Cpp',
    'maker.authoring.generate', 'maker.authoring.unity.prepare', 'maker.adapter.buildSample']) {
    const parameters = { projectId, sessionId: 'session-identity', address: '0x7FFFA0000000', value: '9007199254740993', nested: { enabled: false } };
    const result = await main.invoke('invoke', { method, parameters });
    assert.equal(result.method, method); assert.equal(result.echo, parameters);
    assert.equal(main.calls.at(-1).parameters, parameters);
  }
  assert.equal(main.workers.length, 1); assert.equal(main.workers[0].executable, main.host);
  for (const parameters of [null, [], 'not an object']) {
    await main.invoke('invoke', { method: 'maker.status', parameters });
    assert.equal(Object.keys(main.calls.at(-1).parameters).length, 0);
  }
  const worker = main.workers[0]; worker.emit('event', { name: 'scan.progress', data: { scanId: 'one' } });
  assert.equal(main.events.at(-1).channel, 'maker:event'); assert.equal(main.events.at(-1).value.name, 'scan.progress');
});

test('Maker copies only bounded plain text from its trusted renderer', async () => {
  const main = await createMaker();
  const reference = '{0123456789ABCDEF}Prefabs/Weapons/Rifle.et';
  await main.invoke('copyText', reference);
  for (const invalid of ['', null, {}, 'x'.repeat(16385)])
    await assert.rejects(main.invoke('copyText', invalid), /text value/);
  await assert.rejects(main.invoke('copyText', 'spoofed', { ...main.event(), senderFrame: {} }), /Untrusted/);
  assert.deepEqual(main.copied, [reference]);
});

test('Maker file pickers return cancellation and bound filters without filesystem access', async () => {
  const main = await createMaker({ openResult: { canceled: true, filePaths: [path.resolve('ignored.exe')] }, saveResult: { canceled: true, filePath: path.resolve('ignored.txt') } });
  assert.equal(await main.invoke('chooseExecutable'), null);
  assert.equal(await main.invoke('chooseFolder'), null);
  assert.equal(await main.invoke('chooseFile', { title: 'x'.repeat(150), extensions: ['cs', '*.exe', '../exe', 12, 'txt'] }), null);
  assert.equal(await main.invoke('saveFile', { title: 'Save source', defaultPath: 'example.cs', extensions: ['cs'] }), null);
  const picker = main.dialogs.find(item => item.options.title.length === 120);
  assert.ok(picker); assert.deepEqual(Array.from(picker.options.filters[0].extensions), ['cs', 'txt']);
  assert.equal(main.dialogs.at(-1).options.defaultPath, 'example.cs');
  assert.ok(main.dialogs.every(item => item.owner === main.window));
  assert.equal(main.workers.length, 0);
  const selected = await createMaker();
  assert.equal(await selected.invoke('chooseFile', {}), path.join(selected.repository, 'selected.cs'));
  assert.equal(await selected.invoke('saveFile', {}), path.join(selected.repository, 'saved.txt'));
});

test('initial and second-instance project requests reach the existing Maker window', async () => {
  const main = await createMaker({ argv: ['electron.exe', '--maker', '--profile', projectId] });
  assert.equal(await main.invoke('initialProject'), projectId);
  main.window.minimized = true;
  main.app.emit('second-instance', {}, ['electron.exe', '--profile', controlId]);
  assert.equal(main.window.restored, true); assert.equal(main.window.focused, true);
  assert.equal(await main.invoke('initialProject'), controlId);
  assert.equal(main.events.at(-1).value.name, 'maker.openProject'); assert.equal(main.events.at(-1).value.data, controlId);
  const eventCount = main.events.length;
  main.app.emit('second-instance', {}, ['electron.exe', '--profile', '../invalid']);
  assert.equal(await main.invoke('initialProject'), null); assert.equal(main.events.length, eventCount);
  assert.equal(main.workers.length, 0);
});

test('declining a close request preserves the worker, registered shortcuts, and window', async () => {
  const main = await createMaker();
  await main.invoke('invoke', { method: 'maker.library' });
  await main.invoke('setHotkeys', { projectId, controls: [{ id: controlId, hotkey: 'Ctrl+F1' }] });
  assert.equal(await main.invoke('confirmClose', true), false, 'An unsolicited approval cannot close the Maker.');
  assert.equal(main.window.close(), true); assert.equal(main.window.destroyed, false);
  assert.equal(main.events.at(-1).value.name, 'maker.closeRequested');
  const eventCount = main.events.length; main.window.close(); assert.equal(main.events.length, eventCount, 'Repeated close events do not open duplicate prompts.');
  assert.equal(await main.invoke('confirmClose', false), false);
  assert.equal(main.workers[0].closed, false); assert.equal(main.workers[0].closeCount, 0); assert.equal(main.app.quitCount, 0);
  assert.equal(main.registered.size, 1); assert.equal(main.window.destroyed, false);
  main.window.close(); assert.equal(main.events.length, eventCount + 1, 'Declining allows a later close request.');
});

test('accepting a close request waits for backend teardown before quitting', async () => {
  const pending = deferred();
  const main = await createMaker({ close: () => pending.promise });
  await main.invoke('invoke', { method: 'maker.library' });
  await main.invoke('setHotkeys', { projectId, controls: [{ id: controlId, hotkey: 'Ctrl+F1' }] });
  main.window.close();
  const closing = main.invoke('confirmClose', true); await settle();
  assert.equal(main.workers[0].closeCount, 1); assert.equal(main.app.quitCount, 0); assert.equal(main.registered.size, 0);
  pending.resolve(); assert.equal(await closing, true);
  assert.equal(main.workers[0].closed, true); assert.equal(main.app.quitCount, 1);
  assert.ok(main.lifecycle.indexOf('host.close.completed') < main.lifecycle.indexOf('quit'));
  assert.equal(main.window.close(), false, 'The final native close proceeds after teardown.');
});

test('closing before renderer readiness offers a native keep-open decision and can recover', async () => {
  const main = await createMaker({ rendererReady: false, messageResult: { response: 0 } });
  await main.invoke('invoke', { method: 'maker.library' });
  assert.equal(main.window.close(), true); await settle();
  assert.equal(main.dialogs.length, 1); assert.equal(main.dialogs[0].kind, 'message');
  assert.equal(main.dialogs[0].options.defaultId, 0); assert.equal(main.dialogs[0].options.cancelId, 0);
  assert.equal(main.app.quitCount, 0); assert.equal(main.workers[0].closeCount, 0);
  assert.equal(main.events.length, 0, 'The startup fallback does not wait for an uninitialized renderer.');
  await main.invoke('ready'); main.window.close();
  assert.equal(main.events.at(-1).value.name, 'maker.closeRequested');
});

test('a crashed renderer can close through the native fallback after backend teardown', async () => {
  const pending = deferred();
  const main = await createMaker({ messageResult: { response: 1 }, close: () => pending.promise });
  await main.invoke('invoke', { method: 'maker.library' });
  await main.invoke('setHotkeys', { projectId, controls: [{ id: controlId, hotkey: 'Ctrl+F1' }] });
  main.window.webContents.emit('render-process-gone', {}, { reason: 'crashed' });
  assert.equal(main.registered.size, 0);
  main.window.close(); await settle();
  assert.equal(main.dialogs.at(-1).kind, 'message'); assert.equal(main.workers[0].closeCount, 1); assert.equal(main.app.quitCount, 0);
  pending.resolve(); await settle();
  assert.equal(main.workers[0].closed, true); assert.equal(main.app.quitCount, 1);
  assert.ok(main.lifecycle.indexOf('host.close.completed') < main.lifecycle.indexOf('quit'));
});

test('an unresponsive renderer uses native confirmation and returns to normal after recovery', async () => {
  const main = await createMaker({ messageResult: { response: 0 } });
  main.window.emit('unresponsive'); main.window.close(); await settle();
  assert.equal(main.dialogs.at(-1).kind, 'message'); assert.equal(main.events.length, 0);
  main.window.emit('responsive'); main.window.close();
  assert.equal(main.events.at(-1).value.name, 'maker.closeRequested');
});

test('shortcut registration reports invalid, duplicate, and unavailable combinations', async () => {
  const main = await createMaker({ reservedKeys: ['Control+F2'] });
  const issues = await main.invoke('setHotkeys', { projectId, controls: [
    { id: controlId, hotkey: 'Ctrl+Shift+F1' }, { id: 'duplicate', hotkey: 'Shift+Ctrl+F1' },
    { id: 'invalid', hotkey: 'DefinitelyNotAKey' }, { id: 'reserved', hotkey: 'Ctrl+F2' }, { id: 'unbound', hotkey: '' }
  ] });
  assert.equal(issues.length, 3); assert.ok(issues.every(message => /invalid, duplicated, or in use/.test(message)));
  assert.deepEqual([...main.registered.keys()], ['Control+Shift+F1']);
  main.registered.get('Control+Shift+F1')();
  assert.equal(main.events.at(-1).value.name, 'maker.hotkey');
  assert.equal(main.events.at(-1).value.data.projectId, projectId); assert.equal(main.events.at(-1).value.data.controlId, controlId);
  assert.equal(main.calls.length, 0, 'A shortcut requests a renderer action and does not execute a backend action by itself.');
  await main.invoke('setHotkeys', { projectId, controls: [] }); assert.equal(main.registered.size, 0);
});

test('backend disconnects remove Maker shortcuts and stale worker events cannot leak into a replacement', async () => {
  const main = await createMaker();
  await main.invoke('invoke', { method: 'maker.library' });
  await main.invoke('setHotkeys', { projectId, controls: [{ id: controlId, hotkey: 'Ctrl+F1' }] });
  const first = main.workers[0]; first.closed = true; first.emit('disconnected', 'Transport lost');
  assert.equal(main.registered.size, 0); assert.equal(main.events.at(-1).value.name, 'maker.disconnected');
  await main.invoke('invoke', { method: 'maker.library' }); assert.equal(main.workers.length, 2);
  const count = main.events.length;
  first.emit('event', { name: 'control.state', data: { enabled: true } }); first.emit('diagnostic', 'stale'); first.emit('disconnected', 'late');
  assert.equal(main.events.length, count);
});

test('queued shortcut callbacks cannot act after changing projects or losing the backend', async () => {
  const main = await createMaker();
  await main.invoke('invoke', { method: 'maker.library' });
  await main.invoke('setHotkeys', { projectId, controls: [{ id: controlId, hotkey: 'Ctrl+F1' }] });
  const previousProjectShortcut = main.registered.get('Control+F1');
  await main.invoke('setHotkeys', { projectId: controlId, controls: [{ id: projectId, hotkey: 'Ctrl+F1' }] });
  let eventCount = main.events.length;
  previousProjectShortcut();
  assert.equal(main.events.length, eventCount, 'Unregistering must invalidate callbacks already queued by the operating system.');
  const currentShortcut = main.registered.get('Control+F1'); currentShortcut();
  assert.equal(main.events.at(-1).value.data.projectId, controlId);
  main.workers[0].closed = true; main.workers[0].emit('disconnected', 'Transport lost');
  eventCount = main.events.length; currentShortcut();
  assert.equal(main.events.length, eventCount, 'A lost backend must invalidate callbacks captured before disconnect.');
});

test('show-folder only reveals generated helper children and rejects sibling-prefix and traversal paths', async () => {
  const main = await createMaker();
  assert.equal(await main.invoke('showFolder', main.generatedFolder), true); assert.equal(main.revealed[0], main.generatedFolder);
  for (const folder of [main.helpers, path.join(main.helpers, '..'), main.helpers + '-unrelated', path.join(main.repository, 'secret')])
    await assert.rejects(main.invoke('showFolder', folder), /not a generated helper/);
  assert.equal(main.revealed.length, 1);
});

test('helper builds and runtime installation receive bounded preparation time without delaying cancellation', async () => {
  const main = await createMaker();
  for (const method of ['maker.helper', 'maker.helper.runtime.install']) {
    await main.invoke('invoke', { method, parameters: { projectId } });
    assert.equal(main.calls.at(-1).timeout, 15 * 60 * 1000);
  }
  for (const method of ['maker.helper.cancel', 'maker.helper.current', 'maker.complete', 'maker.signatureHelp', 'maker.helper.runtime.inspect']) {
    await main.invoke('invoke', { method, parameters: { projectId } });
    assert.equal(main.calls.at(-1).timeout, 180000);
  }
  await main.invoke('invoke', { method: 'maker.build.create', parameters: { projectId } });
  assert.equal(main.calls.at(-1).timeout, 30 * 60 * 1000);
});
