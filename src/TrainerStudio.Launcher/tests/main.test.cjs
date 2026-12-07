'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const { EventEmitter } = require('node:events');
const { pathToFileURL } = require('node:url');

const source = fs.readFileSync(path.join(__dirname, '..', 'main.cjs'), 'utf8');
const trainerId = '11111111-1111-1111-1111-111111111111';
const controlId = '22222222-2222-2222-2222-222222222222';
const overlayHotkey = 'Control+Shift+Space';
const detail = { controls: [{ id: controlId, name: 'Health', hotkey: 'Ctrl+F1' }] };
const sessionId = '44444444-4444-4444-4444-444444444444';
const attachedStatus = { memory: { attached: true, sessionId, processId: 123 }, trainerId };
const gameWindow = { trainerId, sessionId, processId: 123, startTimeUtcTicks: '639285698118342513',
  available: true, visible: true, minimized: false, foreground: true, windowId: 'F0', clientRect: { x: 100, y: 100, width: 1200, height: 800 } };
const settle = () => new Promise(resolve => setImmediate(resolve));

function deferred() {
  let resolve;
  const promise = new Promise(complete => { resolve = complete; });
  return { promise, resolve };
}

// Exercise the real IPC handlers and lifecycle listeners without starting Electron,
// a worker, or a game. Filesystem existence is restricted to the supplied layout.
async function createMain({ request, close, capture, packaged = false, builds = {}, reservedKeys = [], keybindingError = '', platform = 'win32', osRelease = '10.0.22621', animations = false, overlayLoad, savedOverlayShortcut, savedOverlayPreferences, scale = 1, portable = false, workArea = { x: 0, y: 0, width: 1920, height: 1080 } } = {}) {
  const drawingCalls = [];
  const repository = path.resolve('launcher-main-test-repository');
  const appPaths = new Map(), instanceRequests = [];
  const portableState = path.join(repository, 'portable-state');
  const bundle = path.join(repository, 'artifacts', 'launcher', 'Trainer Launcher-win32-x64');
  const sourceDirectory = packaged ? path.join(bundle, 'resources', 'app.asar') : path.join(repository, 'src', 'TrainerStudio.Launcher');
  const executable = packaged ? path.join(bundle, 'Trainer Launcher.exe') : path.join(repository, 'node_modules', 'electron', 'dist', 'electron.exe');
  const resourcesPath = path.join(bundle, 'resources');
  const makerExecutable = executable;
  const existingFiles = new Set([
    path.join(repository, 'TrainerStudio.sln'), makerExecutable,
    path.join(resourcesPath, 'host', 'TrainerStudio.LauncherHost.exe')
  ]);
  const modified = new Map();
  const buildPaths = {};
  for (const [kind, project, executable] of [['host', 'TrainerStudio.LauncherHost', 'TrainerStudio.LauncherHost.exe'], ['maker', 'TrainerStudio.App', 'TrainerStudio.exe']]) {
    buildPaths[kind] = {};
    for (const [configuration, timestamp] of Object.entries(builds[kind] || {})) {
      const file = path.join(repository, 'src', project, 'bin', configuration, 'net10.0-windows', executable);
      const assembly = file.replace(/\.exe$/, '.dll');
      buildPaths[kind][configuration] = file;
      existingFiles.add(file); existingFiles.add(assembly); modified.set(assembly, timestamp);
    }
  }
  const handlers = new Map();
  const windowHandlers = new Map();
  const registered = new Map();
  const registrations = [];
  const calls = [];
  const spawned = [];
  const workers = [], events = [];
  const windows = [], keybindingWrites = [], keybindingFiles = [], overlayShortcutWrites = [];
  const contentsByWindow = new WeakMap();
  const overrides = new Map();
  let customOverlayShortcut = savedOverlayShortcut;
  let overlayPreferences = { ...require('../overlay-preferences.cjs').DEFAULT_OVERLAY_PREFERENCES, ...savedOverlayPreferences };
  let clock = 1000, nextTimerId = 0;
  const timers = new Map();
  function schedule(callback, delay = 0, interval = false) {
    const timer = { id: ++nextTimerId, unref() { return this; } };
    timers.set(timer, { callback, at: clock + Math.max(0, delay), interval: interval ? Math.max(1, delay) : 0 });
    return timer;
  }
  function cancel(timer) { timers.delete(timer); }
  async function advance(milliseconds) {
    const deadline = clock + milliseconds;
    let turns = 0;
    while (true) {
      const next = [...timers].filter(([, timer]) => timer.at <= deadline).sort((left, right) => left[1].at - right[1].at)[0];
      if (!next) break;
      if (++turns > 10000) throw new Error('Animation timers did not settle.');
      const [handle, timer] = next;
      clock = timer.at;
      if (timer.interval) timer.at += timer.interval; else timers.delete(handle);
      timer.callback();
      await Promise.resolve();
    }
    clock = deadline;
    await settle();
  }
  class TestDate extends Date { static now() { return clock; } }
  let mainWindow, worker;

  class MockWindow extends EventEmitter {
    constructor(options) {
      super();
      mainWindow ||= this;
      windows.push(this);
      this.options = options;
      this.bounds = { x: options.x || 0, y: options.y || 0, width: options.width, height: options.height };
      this.alwaysOnTop = !!options.alwaysOnTop;
      this.destroyed = false; this.visible = false; this.minimized = false; this.maximized = false; this.focused = false;
      this.opacity = 1; this.events = []; this.ignoresMouseEvents = false;
      contentsByWindow.set(this, Object.assign(new EventEmitter(), {
        mainFrame: { url: '' },
        capturePage: capture,
        send: (_, event) => { this.events.push(event); events.push(event); }, setWindowOpenHandler() {},
        session: { setPermissionRequestHandler() {}, setPermissionCheckHandler() {} }
      }));
    }
    get webContents() {
      if (this.destroyed) throw new Error('Object has been destroyed');
      return contentsByWindow.get(this);
    }
    removeMenu() {}
    isDestroyed() { return this.destroyed; }
    isVisible() { return this.visible; }
    isMinimized() { return this.minimized; }
    isMaximized() { return this.maximized; }
    isFocused() { return this.focused; }
    setFocusable(value) { this.options.focusable = value; }
    setSkipTaskbar(value) { this.options.skipTaskbar = value; }
    hookWindowMessage(message, callback) { this.messageHooks ||= new Map(); this.messageHooks.set(message, callback); }
    getBounds() { return { ...this.bounds }; }
    setBounds(value) { this.bounds = { ...value }; }
    setMovable(value) { this.movable = value; }
    setResizable(value) { this.resizable = value; }
    setMaximizable(value) { this.maximizable = value; }
    setMinimumSize(width, height) {
      this.minimumSize = [width, height];
      this.bounds.width = Math.max(width, this.bounds.width);
      this.bounds.height = Math.max(height, this.bounds.height);
    }
    setAlwaysOnTop(value, level = 'floating') { this.alwaysOnTop = value; this.topmostLevel = value ? level : undefined; }
    moveTop() { this.raised = (this.raised || 0) + 1; }
    setBackgroundMaterial(value) { this.material = value; }
    setBackgroundColor(value) { this.backgroundColor = value; }
    show() { this.visible = true; }
    showInactive() { this.visible = true; }
    hide() { this.visible = false; this.focused = false; }
    setOpacity(value) { if (this.destroyed) throw new Error('Object has been destroyed'); this.opacity = value; }
    getOpacity() { if (this.destroyed) throw new Error('Object has been destroyed'); return this.opacity; }
    setIgnoreMouseEvents(value) { this.ignoresMouseEvents = value; }
    focus() { for (const view of windows) view.focused = view === this; }
    minimize() { this.minimized = true; }
    restore() { this.minimized = false; }
    maximize() { this.maximized = true; }
    unmaximize() { this.maximized = false; }
    close() {
      let prevented = false;
      this.emit('close', { preventDefault() { prevented = true; } });
      if (prevented) return;
      this.destroyed = true; this.visible = false;
      this.emit('closed');
    }
    async loadFile(file, options) {
      const url = pathToFileURL(file);
      for (const [name, value] of Object.entries(options?.query || {})) url.searchParams.set(name, value);
      this.webContents.mainFrame.url = url.href;
      if (options?.query?.overlay && overlayLoad) await overlayLoad;
      this.emit('ready-to-show');
    }
  }
  const { canonicalAccelerator } = require('../keybindings.cjs');
  class MockKeybindingStore {
    constructor({ file }) { keybindingFiles.push(file); }
    getOverlayShortcut() {
      if (keybindingError) throw new Error(keybindingError);
      return { hotkey: customOverlayShortcut === undefined ? overlayHotkey : customOverlayShortcut,
        defaultHotkey: overlayHotkey, customHotkey: customOverlayShortcut !== undefined };
    }
    async setOverlayShortcut(key) {
      if (keybindingError) throw new Error(keybindingError);
      const canonical = key === null || key === '' ? key : canonicalAccelerator(key);
      if (canonical === null && key !== null) throw new Error('Choose a valid keybind.');
      customOverlayShortcut = canonical === null ? undefined : canonical;
      overlayShortcutWrites.push(key);
      return this.getOverlayShortcut();
    }
    effectiveControls(id, controls) {
      if (keybindingError) throw new Error(keybindingError);
      return controls.map(control => {
        const saved = overrides.get(id) || new Map();
        return { ...control, defaultHotkey: control.hotkey || '', customHotkey: saved.has(control.id),
          hotkey: saved.has(control.id) ? saved.get(control.id) : canonicalAccelerator(control.hotkey) || control.hotkey || '' };
      });
    }
    async set(id, controlId, key, controls) {
      if (keybindingError) throw new Error(keybindingError);
      if (!controls.some(control => control.id === controlId)) throw new Error('That control is not in the current trainer.');
      const value = key === null || key === '' ? key : canonicalAccelerator(key);
      if (value === null && key !== null) throw new Error('Choose a valid keybind.');
      const saved = overrides.get(id) || new Map();
      if (value === null) saved.delete(controlId); else saved.set(controlId, value);
      overrides.set(id, saved); keybindingWrites.push({ id, controlId, key: value });
      return this.effectiveControls(id, controls);
    }
  }
  class MockBridge extends EventEmitter {
    constructor(executable) { super(); worker = this; workers.push(this); this.executable = executable; this.closed = false; }
    async request(method, parameters) {
      calls.push({ method, parameters });
      if (request) {
        const result = request(method, parameters);
        if (result !== undefined) return result;
      }
      if (method === 'launcher.open') return detail;
      if (method === 'launcher.status') return attachedStatus;
      if (method === 'launcher.gameWindow') return gameWindow;
      return { success: true };
    }
    async close() {
      this.closed = true;
      this.emit('disconnected', 'Trainer connection closed.');
      if (close) await close(this);
    }
  }
  class MockOverlayPreferencesStore {
    get() { return Object.freeze({ ...overlayPreferences }); }
    async set(value) { overlayPreferences = { ...overlayPreferences, ...require('../overlay-preferences.cjs').validateOverlayPreferencePatch(value), revision: overlayPreferences.revision + 1 }; return this.get(); }
  }
  const app = Object.assign(new EventEmitter(), {
    isPackaged: packaged,
    getPath: name => name === 'appData' ? path.join(repository, 'appData') : executable,
    setPath: (name, value) => appPaths.set(name, value),
    requestSingleInstanceLock: value => { instanceRequests.push(value); return true; },
    whenReady: () => Promise.resolve(),
    setAppUserModelId() {}, quit() {}
  });
  const electron = {
    app, BrowserWindow: MockWindow, nativeImage: {},
    ipcMain: { handle: (name, callback) => handlers.set(name, callback), on: (name, callback) => windowHandlers.set(name, callback) },
    screen: { getCursorScreenPoint: () => ({ x: 200, y: 200 }), getDisplayNearestPoint: () => ({ workArea }),
      getDisplayMatching: () => ({ workArea }),
      screenToDipRect: (_, rect) => Object.fromEntries(Object.entries(rect).map(([key, value]) => [key, Math.round(value / scale)])) },
    systemPreferences: { getAnimationSettings: () => ({ shouldRenderRichAnimation: animations, prefersReducedMotion: !animations }) },
    globalShortcut: {
      unregisterAll: () => registered.clear(),
      unregister: key => registered.delete(key),
      // Electron reports only shortcuts owned by this app here. Keys owned by
      // another program are discovered when registration returns false.
      isRegistered: key => registered.has(key),
      register(key, callback) { registrations.push(key); if (registered.has(key) || reservedKeys.includes(key)) return false; registered.set(key, callback); return true; }
    }
  };
  vm.runInNewContext(source, {
    __dirname: sourceDirectory,
    process: { resourcesPath, env: portable ? { TRAINER_STUDIO_PORTABLE: '1', TRAINER_STUDIO_BUILD_ID: 'build-a', TRAINER_STUDIO_DATA_ROOT: path.join(repository, 'selected-build'), TRAINER_STUDIO_STATE_ROOT: portableState } : {}, platform },
    Date: TestDate, performance: { now: () => clock },
    setTimeout: (callback, delay) => schedule(callback, delay), clearTimeout: cancel,
    setInterval: (callback, delay) => schedule(callback, delay, true), clearInterval: cancel,
    require(name) {
      if (name === 'electron') return electron;
      if (name === 'node:fs') return { existsSync: file => existingFiles.has(file), statSync: file => ({ mtimeMs: modified.get(file) || 0 }) };
      if (name === 'node:os') return { release: () => osRelease };
      if (name === './bridge.cjs') return { WorkerBridge: MockBridge };
      if (name === './validation.cjs') return require('../validation.cjs');
      if (name === './image-pack.cjs') return require('../image-pack.cjs');
      if (name === './keybindings.cjs') return { KeybindingStore: MockKeybindingStore, canonicalAccelerator, DEFAULT_OVERLAY_HOTKEY: overlayHotkey };
      if (name === './overlay-preferences.cjs') return { ...require('../overlay-preferences.cjs'), OverlayPreferencesStore: MockOverlayPreferencesStore };
      if (name === './overlay-lock.cjs') return require('../overlay-lock.cjs');
      if (name === './internal-menu.cjs') return require('../internal-menu.cjs');
      if (name === './drawing-overlay.cjs') return { createDrawingOverlay(options) {
        drawingCalls.push({ method: 'create', options });
        return Object.fromEntries(['accept', 'clear', 'stopRun', 'dispose'].map(method => [method, data => drawingCalls.push({ method, data })]));
      } };
      if (name === './renderer/overlay-styles.js') return require('../renderer/overlay-styles.js');
      if (name === 'node:child_process') return {
        spawn(file, args, options) {
          spawned.push({ file, args: [...args], options });
          const child = Object.assign(new EventEmitter(), { unref() {} });
          queueMicrotask(() => child.emit('spawn'));
          return child;
        }
      };
      return require(name);
    }
  }, { filename: 'main.cjs' });
  await Promise.resolve();
  return {
    calls, registered, registrations, spawned, makerExecutable, buildPaths, workers, events, resourcesPath, windows, keybindingWrites, keybindingFiles, overlayShortcutWrites, advance, app, appPaths, instanceRequests, portableState, drawingCalls,
    get worker() { return worker; },
    get mainWindow() { return mainWindow; },
    invokeFrom(view, name, parameters, frame) {
      // IPC already in flight retains its sender even after its window closes.
      // Use that captured identity to test the production trust check itself.
      const contents = contentsByWindow.get(view);
      return handlers.get('launcher:' + name)({ sender: contents, senderFrame: frame || contents.mainFrame }, parameters);
    },
    windowAction(view, name) { return windowHandlers.get('window:' + name)({ sender: view.webContents, senderFrame: view.webContents.mainFrame }); },
    invoke(name, parameters) {
      return handlers.get('launcher:' + name)({ sender: mainWindow.webContents, senderFrame: mainWindow.webContents.mainFrame }, parameters);
    }
  };
}

test('drawing uses its own surface and attached-game snapshot, clears on stop/detach and ignores old workers', async () => {
  const main = await createMain();
  await main.invoke('attach', { id: trainerId });
  const frame = { runId: controlId, sessionId, processId: 123, sequence: 1, frame: { commands: [] } };
  main.worker.emit('event', { name: 'script.drawing', data: frame });
  assert.deepEqual(main.drawingCalls.map(call => call.method), ['create', 'accept']);
  assert.equal(main.events.some(event => event.name === 'script.drawing'), false, 'frames never go to the controls renderer');
  await main.drawingCalls[0].options.requestSnapshot();
  assert.equal(main.calls.at(-1).method, 'launcher.gameWindow');
  main.worker.emit('event', { name: 'script.state', data: { runId: controlId, running: false } });
  assert.equal(main.drawingCalls.at(-1).method, 'stopRun');
  assert.equal(main.drawingCalls.at(-1).data, controlId);
  main.worker.emit('event', { name: 'launcher.detached', data: {} });
  assert.equal(main.drawingCalls.at(-1).method, 'clear');
  const count = main.drawingCalls.length;
  main.worker.emit('event', { name: 'script.drawing', data: frame });
  assert.equal(main.drawingCalls.length, count);
  main.app.emit('will-quit');
  assert.equal(main.drawingCalls.at(-1).method, 'dispose');
});

test('Launcher sends Draw mode changes only from the library and only for a valid session choice', async () => {
  const main = await createMain();
  const input = { id: trainerId, sessionId, mode: 'auto', renderer: 'opengl' };
  await assert.rejects(main.invoke('drawingMode', { ...input, sessionId: null }), /attachment/);
  await assert.rejects(main.invoke('drawingMode', { ...input, mode: 'force' }), /drawing/);
  await assert.rejects(main.invoke('drawingMode', { ...input, renderer: 'force' }), /renderer/);
  await main.invoke('drawingMode', input);
  assert.deepEqual(main.calls.at(-1), { method: 'launcher.drawingMode', parameters: input });
  await main.invoke('attach', { id: trainerId }); await main.invoke('overlay', { id: trainerId, visible: true });
  await assert.rejects(main.invokeFrom(main.windows.at(-1), 'drawingMode', input), /only controls/);
});

test('portable player separates preferences and single-instance state and blocks Maker handoff', async () => {
  const main = await createMain({ portable: true, packaged: true });
  assert.equal(main.appPaths.get('userData'), path.join(main.portableState, 'electron'));
  assert.equal(main.instanceRequests[0].portableBuildId, 'build-a');
  const opened = await main.invoke('open', { id: trainerId });
  assert.equal(opened.portable, true);
  assert.equal(main.keybindingFiles[0], path.join(main.portableState, 'launcher-keybindings.json'));
  await assert.rejects(main.invoke('maker', { id: trainerId }), /separate Trainer Maker/);
  assert.equal(main.spawned.length, 0);
  assert.equal(main.calls.some(call => call.method === 'launcher.detach'), false);
  main.app.emit('second-instance', {}, [], '', { portableBuildId: 'build-b' });
  assert.ok(main.events.some(event => event.name === 'launcher.notice' && /newer EXE/.test(event.data.message)));
});

test('changed builds register hotkeys only for controls eligible for automatic checks', async () => {
  const legacyId = '33333333-3333-3333-3333-333333333333';
  const instance = await createMain({ request: method => method === 'launcher.open' ? {
    buildMatches: false, canAttachAfterUpdate: true, compatibleControlIds: [controlId],
    controls: [...detail.controls, { id: legacyId, name: 'Old offset', hotkey: 'Ctrl+F2' }]
  } : undefined });
  await instance.invoke('attach', { id: trainerId, processId: 123, startTimeUtcTicks: '123' });
  assert.deepEqual([...instance.registrations].sort(), ['Control+F1', overlayHotkey].sort());
});

for (const stage of ['launcher.open', 'launcher.status']) {
  for (const event of ['launcher.detached', 'session.exited']) {
    test(`${event} while awaiting ${stage} cannot register stale hotkeys`, async () => {
      const entered = deferred();
      const blocked = deferred();
      const main = await createMain({ request(method) {
        if (method === stage) { entered.resolve(); return blocked.promise; }
      } });
      const attaching = main.invoke('attach', { id: trainerId });
      await entered.promise;
      main.worker.emit('event', { name: event, data: {} });
      // Even a stale successful response cannot resurrect the canceled attachment.
      blocked.resolve(stage === 'launcher.open' ? detail : attachedStatus);
      await attaching;
      assert.deepEqual(main.registrations, []);
      assert.equal(main.registered.size, 0);
    });
  }
}

test('confirmed attachment registers hotkeys and detach invalidates captured callbacks', async () => {
  const main = await createMain();
  await main.invoke('attach', { id: trainerId });
  assert.deepEqual([...main.registrations].sort(), ['Control+F1', overlayHotkey].sort());
  const shortcut = main.registered.get('Control+F1');
  await shortcut();
  const activation = main.calls.find(call => call.method === 'launcher.activate');
  assert.equal(activation.parameters.id, trainerId);
  assert.equal(activation.parameters.controlId, controlId);
  main.worker.emit('event', { name: 'launcher.detached', data: {} });
  assert.equal(main.registered.size, 0);
  await shortcut();
  assert.equal(main.calls.filter(call => call.method === 'launcher.activate').length, 1);
});

for (const [name, status] of [
  ['detached target', { memory: { attached: false }, trainerId }],
  ['different trainer', { memory: { attached: true }, trainerId: controlId }]
]) {
  test(`attachment status for ${name} prevents hotkey registration without an event`, async () => {
    const main = await createMain({ request: method => method === 'launcher.status' ? status : undefined });
    await main.invoke('attach', { id: trainerId });
    assert.deepEqual(main.registrations, []);
  });
}

test('packaged launcher opens the Electron Maker and forwards the selected project', async () => {
  const main = await createMain({ packaged: true });
  await main.invoke('maker', { id: trainerId });
  assert.equal(main.spawned.length, 1);
  assert.equal(main.spawned[0].file, main.makerExecutable);
  assert.deepEqual(main.spawned[0].args, ['--maker', '--profile', trainerId]);
});

test('reconnect waits for failed host cleanup, clears hotkeys, and ignores stale host events', async () => {
  const blocked = deferred();
  const main = await createMain({ close: () => blocked.promise });
  await main.invoke('attach', { id: trainerId });
  const old = main.worker;
  old.closed = true; old.emit('disconnected', 'Fixture host ended.');
  assert.equal(main.registered.size, 0);
  const reconnect = main.invoke('reconnect');
  const duplicate = main.invoke('reconnect');
  await Promise.resolve();
  assert.equal(main.workers.length, 1);
  blocked.resolve(); await reconnect; await duplicate;
  assert.equal(main.workers.length, 2);
  assert.equal(main.registered.size, 0);
  assert.equal(main.calls.filter(call => call.method === 'launcher.attach').length, 1);
  assert.equal(main.calls.filter(call => call.method === 'launcher.activate').length, 0);
  const eventCount = main.events.length;
  old.emit('event', { name: 'control.state', data: { enabled: true } });
  old.emit('disconnected', 'Late failure');
  assert.equal(main.events.length, eventCount);
  assert.equal(main.events.at(-1).data.connected, true);
});

test('reconnect refuses to replace a host whose exit cannot be confirmed', async () => {
  const main = await createMain({ close: async () => { throw new Error('Previous host is still running'); } });
  await main.invoke('status');
  await assert.rejects(main.invoke('reconnect'), /Previous host is still running/);
  assert.equal(main.workers.length, 1);
  assert.equal(main.registered.size, 0);
});

test('development launcher selects the newest source assemblies before published artifacts', async () => {
  const main = await createMain({ builds: { host: { Debug: 10, Release: 20 }, maker: { Debug: 30, Release: 20 } } });
  await main.invoke('status');
  assert.equal(main.worker.executable, main.buildPaths.host.Release);
  await main.invoke('maker', { id: trainerId });
  assert.equal(main.spawned[0].file, main.makerExecutable);
  assert.equal(main.spawned[0].args[1], '--maker');
});

test('packaged launcher keeps its packaged host even when newer source builds exist', async () => {
  const main = await createMain({ packaged: true, builds: { host: { Debug: 100 }, maker: { Debug: 100 } } });
  await main.invoke('status');
  assert.equal(main.worker.executable, path.join(main.resourcesPath, 'host', 'TrainerStudio.LauncherHost.exe'));
  await main.invoke('maker', { id: trainerId });
  assert.equal(main.spawned[0].file, main.makerExecutable);
});

test('overlay requires a confirmed matching attachment and rechecks the runtime before opening', async () => {
  let status = attachedStatus;
  const main = await createMain({ request: method => method === 'launcher.status' ? status : undefined });
  await assert.rejects(main.invoke('overlay', { id: trainerId, visible: true }), /Attach this trainer/);
  assert.equal(main.windows.length, 1);
  await main.invoke('attach', { id: trainerId });
  status = { trainerId, memory: { attached: false } };
  await assert.rejects(main.invoke('overlay', { id: trainerId, visible: true }), /Attach this trainer/);
  assert.equal(main.windows.length, 1);
  status = attachedStatus;
  const opened = await main.invoke('overlay', { id: trainerId, visible: true });
  assert.equal(opened.visible, true);
  const overlay = main.windows[1];
  assert.equal(overlay.alwaysOnTop, true);
  assert.equal(overlay.topmostLevel, 'screen-saver', 'the default floating level sits below the taskbar and behind fullscreen games');
  assert.equal(overlay.options.backgroundMaterial, 'acrylic');
  assert.equal(overlay.options.backgroundColor, undefined, 'an explicit color would mask the native material');
  assert.notEqual(overlay.options.transparent, true, 'layered transparent windows cannot reliably resize');
  assert.notEqual(overlay.options.resizable, false);
  assert.equal(overlay.options.roundedCorners, true);
  assert.equal(overlay.options.webPreferences.sandbox, true);
  assert.equal(overlay.options.webPreferences.nodeIntegration, false);
  assert.equal(overlay.visible, true);
  const url = new URL(overlay.webContents.mainFrame.url);
  assert.equal(url.searchParams.get('overlay'), '1');
  assert.equal(url.searchParams.get('trainer'), trainerId);
  await main.invoke('overlay', { id: trainerId, visible: true });
  assert.equal(main.windows.length, 2); assert.equal(overlay.focused, true);
});

test('overlay uses an opaque fallback when Windows acrylic is unavailable', async () => {
  for (const environment of [
    { platform: 'win32', osRelease: '10.0.19045' },
    { platform: 'win32', osRelease: '10.0.22000' },
    { platform: 'linux', osRelease: '6.12.22621' }
  ]) {
    const main = await createMain(environment);
    await main.invoke('attach', { id: trainerId });
    await main.invoke('overlay', { id: trainerId, visible: true });
    const overlay = main.windows[1];
    assert.notEqual(overlay.options.backgroundMaterial, 'acrylic', JSON.stringify(environment));
    assert.match(overlay.options.backgroundColor, /^#[0-9a-f]{6}$/i, 'fallback must stay opaque for legible controls');
    assert.notEqual(overlay.options.transparent, true);
    assert.notEqual(overlay.options.resizable, false);
    assert.equal(overlay.visible, true);
  }
});

test('detachment during an overlay attachment check prevents creation', async () => {
  let statusWait;
  const main = await createMain({ request: method => method === 'launcher.status' && statusWait ? statusWait.promise : undefined });
  await main.invoke('attach', { id: trainerId });
  statusWait = deferred();
  const opening = main.invoke('overlay', { id: trainerId, visible: true });
  main.worker.emit('event', { name: 'launcher.detached', data: {} });
  statusWait.resolve(attachedStatus);
  assert.equal((await opening).visible, false);
  assert.equal(main.windows.length, 1);
});

test('overlay can inspect and control only its attached trainer through its trusted main frame', async () => {
  const main = await createMain();
  await main.invoke('attach', { id: trainerId });
  await main.invoke('overlay', { id: trainerId, visible: true });
  const overlay = main.windows[1];
  const before = main.calls.length;
  await main.invokeFrom(overlay, 'status');
  await main.invokeFrom(overlay, 'open', { id: trainerId });
  await main.invokeFrom(overlay, 'activate', { id: trainerId, controlId });
  await main.invokeFrom(overlay, 'disable', { id: trainerId, controlId });
  assert.deepEqual(main.calls.slice(before).map(call => call.method), ['launcher.status', 'launcher.open', 'launcher.activate', 'launcher.disable']);
  const requests = main.calls.length;
  for (const [name, parameters] of [
    ['library', undefined], ['attach', { id: trainerId }], ['launch', { id: trainerId }],
    ['open', { id: controlId }], ['activate', { id: controlId, controlId }],
    ['keybind', { id: controlId, controlId, key: 'F8' }]
  ]) await assert.rejects(main.invokeFrom(overlay, name, parameters), /only controls its attached trainer/);
  await assert.rejects(main.invokeFrom(overlay, 'status', undefined, { url: overlay.webContents.mainFrame.url }), /Untrusted/);
  const legitimateUrl = overlay.webContents.mainFrame.url;
  overlay.webContents.mainFrame.url = 'https://example.invalid/';
  await assert.rejects(main.invokeFrom(overlay, 'status'), /Untrusted/);
  overlay.webContents.mainFrame.url = legitimateUrl;
  assert.equal(main.calls.length, requests);
});

test('user overlay close cleans up after native destruction and keeps its trainer attached', async () => {
  const main = await createMain();
  await main.invoke('attach', { id: trainerId });
  await main.invoke('overlay', { id: trainerId, visible: true });
  const overlay = main.windows[1];
  main.mainWindow.minimize();
  await main.invokeFrom(overlay, 'showMain');
  assert.equal(main.mainWindow.isMinimized(), false);
  assert.equal(main.mainWindow.visible, true); assert.equal(main.mainWindow.focused, true);
  const before = main.calls.length;
  assert.doesNotThrow(() => main.windowAction(overlay, 'close'));
  assert.equal(overlay.isDestroyed(), true);
  assert.throws(() => overlay.webContents, /Object has been destroyed/);
  assert.equal(main.mainWindow.isDestroyed(), false);
  assert.equal(main.calls.slice(before).some(call => call.method === 'launcher.detach'), false);
  assert.equal(main.registered.has('Control+F1'), true);
  assert.equal(main.events.at(-1).name, 'launcher.overlay');
  assert.equal(main.events.at(-1).data.visible, false);
  await assert.rejects(main.invokeFrom(overlay, 'activate', { id: trainerId, controlId }), /Untrusted/);
});

for (const eventName of ['session.exited', 'worker.disconnected', 'launcher.detached']) {
  test(`${eventName} closes the overlay and rejects commands from its former renderer`, async () => {
    const main = await createMain();
    await main.invoke('attach', { id: trainerId });
    await main.invoke('overlay', { id: trainerId, visible: true });
    const overlay = main.windows[1];
    main.worker.emit('event', { name: eventName, data: {} });
    assert.equal(overlay.isDestroyed(), true);
    assert.equal(main.registered.size, 0);
    await assert.rejects(main.invokeFrom(overlay, 'status'), /Untrusted/);
  });
}

test('custom keybind handler applies personal settings to later opens and invalidates old callbacks', async () => {
  const main = await createMain();
  await main.invoke('attach', { id: trainerId });
  const original = main.registered.get('Control+F1');
  const changed = await main.invoke('keybind', { id: trainerId, controlId, key: 'shift+ctrl+f6' });
  assert.equal(changed.controls[0].hotkey, 'Control+Shift+F6');
  assert.equal(changed.controls[0].customHotkey, true);
  assert.equal(changed.controls[0].defaultHotkey, 'Ctrl+F1');
  assert.equal(main.registered.has('Control+Shift+F6'), true);
  assert.equal(main.registered.has('Control+F1'), false);
  assert.deepEqual(main.keybindingWrites, [{ id: trainerId, controlId, key: 'Control+Shift+F6' }]);
  assert.match(main.keybindingFiles[0], /TrainerStudio[\\/]launcher-keybindings\.json$/);
  assert.equal((await main.invoke('open', { id: trainerId })).controls[0].hotkey, 'Control+Shift+F6');
  const before = main.calls.length;
  await original();
  assert.equal(main.calls.length, before);
  await main.registered.get('Control+Shift+F6')();
  assert.equal(main.calls.at(-1).method, 'launcher.activate');
  await main.invoke('keybind', { id: trainerId, controlId, key: '' });
  assert.deepEqual([...main.registered.keys()], [overlayHotkey]);
  assert.equal((await main.invoke('open', { id: trainerId })).controls[0].hotkey, '');
  await main.invoke('keybind', { id: trainerId, controlId, key: null });
  assert.equal(main.registered.has('Control+F1'), true);
  assert.equal((await main.invoke('open', { id: trainerId })).controls[0].customHotkey, false);
});

test('shortcut capture suspends every global callback until editing ends', async () => {
  const main = await createMain();
  await main.invoke('attach', { id: trainerId });
  const original = main.registered.get('Control+F1');
  await main.invoke('keybindEditing', { editing: true });
  assert.equal(main.registered.size, 0);
  const before = main.calls.length;
  await original(); assert.equal(main.calls.length, before);
  await main.invoke('keybindEditing', { editing: false });
  assert.equal(main.registered.has('Control+F1'), true);
  const resumed = main.registered.get('Control+F1');
  assert.notEqual(resumed, original);
  const after = main.calls.length;
  await original(); assert.equal(main.calls.length, after);
  await resumed(); assert.equal(main.calls.at(-1).method, 'launcher.activate');
});

test('closing an overlay shortcut editor uses captured contents to restore shortcuts after destruction', async () => {
  const main = await createMain();
  await main.invoke('attach', { id: trainerId });
  await main.invoke('overlay', { id: trainerId, visible: true });
  const overlay = main.windows[1];
  await main.invokeFrom(overlay, 'keybindEditing', { editing: true });
  assert.equal(main.registered.size, 0);
  const before = main.calls.length;
  assert.doesNotThrow(() => main.windowAction(overlay, 'close'));
  assert.throws(() => overlay.webContents, /Object has been destroyed/);
  await settle();
  assert.equal(main.registered.has('Control+F1'), true);
  assert.equal(main.calls.slice(before).some(call => call.method === 'launcher.detach'), false);
});

test('two shortcut editors keep global shortcuts suspended until both close', async () => {
  const main = await createMain();
  await main.invoke('attach', { id: trainerId });
  await main.invoke('overlay', { id: trainerId, visible: true });
  const overlay = main.windows[1];
  await main.invoke('keybindEditing', { editing: true });
  await main.invokeFrom(overlay, 'keybindEditing', { editing: true });
  await main.invoke('keybindEditing', { editing: false });
  assert.equal(main.registered.size, 0);
  main.windowAction(overlay, 'close');
  await settle();
  assert.equal(main.registered.has('Control+F1'), true);
});

test('an unavailable OS shortcut is rejected before saving or replacing the current binding', async () => {
  const main = await createMain({ reservedKeys: ['Control+F9'] });
  await main.invoke('attach', { id: trainerId });
  const original = main.registered.get('Control+F1');
  await assert.rejects(main.invoke('keybind', { id: trainerId, controlId, key: 'ctrl+f9' }), /already in use by another app/);
  assert.deepEqual(main.keybindingWrites, []);
  assert.equal(main.registered.get('Control+F1'), original);
  assert.equal(main.registered.has('Control+F9'), false);
  assert.equal(main.events.some(event => event.name === 'launcher.keybindings'), false);
  assert.equal((await main.invoke('open', { id: trainerId })).controls[0].hotkey, 'Control+F1');
});

test('unreadable keybind preferences never revive defaults and keep on-screen controls available', async () => {
  const main = await createMain({ keybindingError: 'Custom keybind settings could not be read. The file was preserved.' });
  await main.invoke('attach', { id: trainerId });
  assert.equal(main.registered.size, 0);
  assert.deepEqual(main.registrations, []);
  const opened = await main.invoke('open', { id: trainerId });
  assert.match(opened.keybindingError, /file was preserved/);
  assert.equal(opened.controls[0].id, controlId);
  assert.match(main.events.find(event => event.name === 'launcher.error').data, /Hotkeys are paused/);
  await main.invoke('activate', { id: trainerId, controlId });
  assert.equal(main.calls.at(-1).method, 'launcher.activate');
  await main.invoke('keybindEditing', { editing: true });
  await main.invoke('keybindEditing', { editing: false });
  assert.equal(main.registered.size, 0);
  await assert.rejects(main.invoke('keybind', { id: trainerId, controlId, key: 'F8' }), /file was preserved/);
  assert.deepEqual(main.keybindingWrites, []);
  assert.equal(main.registered.size, 0);
});

test('an old status response cannot clear a newer attachment, its hotkeys, or its overlay', async () => {
  const otherId = '33333333-3333-3333-3333-333333333333';
  let currentTrainer = trainerId, pendingStatus = null;
  const main = await createMain({ request(method, parameters) {
    if (method === 'launcher.attach') { currentTrainer = parameters.id; return { success: true }; }
    if (method === 'launcher.status') {
      if (pendingStatus) { const pending = pendingStatus; pendingStatus = null; return pending.promise; }
      return { trainerId: currentTrainer, memory: { attached: true } };
    }
  } });
  await main.invoke('attach', { id: trainerId });
  const oldStatus = deferred(); pendingStatus = oldStatus;
  const polling = main.invoke('status');
  await main.invoke('detach');
  await main.invoke('attach', { id: otherId });
  await main.invoke('overlay', { id: otherId, visible: true });
  const overlay = main.windows[1];
  const shortcut = main.registered.get('Control+F1');
  oldStatus.resolve({ trainerId, memory: { attached: false } });
  await polling;
  assert.equal(main.registered.get('Control+F1'), shortcut);
  assert.equal(overlay.isDestroyed(), false);
  await shortcut();
  assert.equal(main.calls.at(-1).method, 'launcher.activate');
  assert.equal(main.calls.at(-1).parameters.id, otherId);
});

function lastOverlayMotion(overlay) {
  return overlay.events.findLast(event => event.name === 'launcher.overlayMotion')?.data;
}

test('the global overlay shortcut shows, hides, and reuses the attached menu', async () => {
  const main = await createMain();
  await main.invoke('attach', { id: trainerId });
  const toggle = main.registered.get(overlayHotkey);
  assert.equal(typeof toggle, 'function');
  await toggle(); await settle();
  const overlay = main.windows[1];
  assert.equal(overlay.visible, true);
  const originalContents = overlay.webContents;
  await toggle(); await settle();
  assert.equal(overlay.visible, false);
  assert.equal(overlay.destroyed, false);
  assert.equal(overlay.webContents, originalContents);
  assert.equal(main.calls.some(call => call.method === 'launcher.detach'), false);
  await toggle(); await settle();
  assert.equal(overlay.visible, true);
  assert.equal(overlay.ignoresMouseEvents, false);
  assert.equal(main.windows.length, 2);
  assert.equal(main.registered.has('Control+F1'), true);
});

test('game menu consumes clicks without focus and releases only its own shortcuts when the game leaves foreground', async () => {
  let snapshot = { ...gameWindow };
  const next = 'Control+Shift+Down', apply = 'Control+Shift+Enter';
  const main = await createMain({ request(method) {
    if (method === 'launcher.gameWindow') return snapshot;
    if (method === 'launcher.open') return { controls: [{ ...detail.controls[0], hotkey: 'Ctrl+Shift+Down' }] };
  } });
  await main.invoke('attach', { id: trainerId });
  const trainerShortcut = main.registered.get(next);
  await main.invoke('overlay', { id: trainerId, visible: true, gameMenu: true }); await settle();
  const menu = main.windows[1], trigger = main.registered.get(apply);
  assert.equal(menu.options.focusable, false);
  assert.equal(menu.focused, false);
  assert.equal(main.registered.get(next), trainerShortcut);
  assert.equal(menu.events.at(-1).data.includes('Ctrl+Shift+Down'), true);
  const search = main.registered.get('Control+Shift+F');
  assert.equal(typeof search, 'function'); search();
  assert.equal(menu.events.at(-1).name, 'launcher.gameMenuKey');
  assert.equal(menu.events.at(-1).data, 'search');
  assert.equal(main.calls.some(call => call.method === 'launcher.activate'), false);
  const input = [];
  menu.getContentBounds = () => ({ x: 100, y: 120, width: 300, height: 250 });
  menu.webContents.sendInputEvent = event => input.push({ ...event });
  const message = Buffer.alloc(8);
  message.writeUInt16LE(1); message.writeUInt16LE(0x201, 2);
  const mouseActivate = menu.messageHooks.get(0x21);
  mouseActivate(null, message);
  assert.deepEqual(input, [{ type: 'mouseDown', button: 'left', clickCount: 1, x: 100, y: 80 }]);
  // Neither a non-client title bar click nor a right-click should run a control.
  message.writeUInt16LE(2); mouseActivate(null, message);
  message.writeUInt16LE(1); message.writeUInt16LE(0x204, 2); mouseActivate(null, message);
  assert.equal(input.length, 1);
  trigger();
  assert.equal(menu.events.at(-1).data, 'activate');
  await main.invokeFrom(menu, 'activate', { id: trainerId, controlId });
  snapshot = { ...snapshot, foreground: false };
  await assert.rejects(main.invokeFrom(menu, 'activate', { id: trainerId, controlId }), /Return to the attached game/);
  assert.equal(main.calls.filter(call => call.method === 'launcher.activate').length, 1);
  await main.advance(100);
  assert.equal(menu.visible, false); assert.equal(main.registered.has(apply), false);
  assert.equal(main.registered.has('Control+Shift+F'), false);
  assert.equal(main.registered.get(next), trainerShortcut);
  const count = menu.events.length; trigger(); assert.equal(menu.events.length, count);
  snapshot = { ...gameWindow }; await main.advance(100);
  assert.equal(menu.visible, true); assert.equal(menu.focused, false); assert.equal(main.registered.has(apply), true);
  await main.invoke('overlay', { id: trainerId, visible: true });
  assert.equal(main.windows[1], menu); assert.equal(menu.options.focusable, true); assert.equal(main.registered.has(apply), false);
  assert.equal(menu.focused, true);
  assert.equal(main.registered.has('Control+Shift+F'), false);
  assert.equal(main.registered.get(next), trainerShortcut);
});

test('a pending game menu click cannot execute after hide, even if the foreground check finishes successfully', async () => {
  let snapshot = gameWindow;
  const main = await createMain({ request: method => method === 'launcher.gameWindow' ? snapshot : undefined });
  await main.invoke('attach', { id: trainerId });
  await main.invoke('overlay', { id: trainerId, visible: true, gameMenu: true }); await settle();
  const delayed = deferred(); snapshot = delayed.promise;
  const activation = main.invokeFrom(main.windows[1], 'activate', { id: trainerId, controlId });
  await main.invoke('overlay', { id: trainerId, visible: false });
  delayed.resolve(gameWindow); await assert.rejects(activation, /Return to the attached game/);
  assert.equal(main.calls.some(call => call.method === 'launcher.activate'), false);
});

test('opening a locked floating search takes focus once and later game tracking does not steal it', async () => {
  let snapshot = { ...gameWindow };
  const main = await createMain({ savedOverlayPreferences: { lockToGame: true },
    request: method => method === 'launcher.gameWindow' ? snapshot : undefined });
  await main.invoke('attach', { id: trainerId });
  await main.invoke('overlay', { id: trainerId, visible: true, gameMenu: true }); await settle();
  const menu = main.windows[1]; assert.equal(menu.focused, false);
  await main.invokeFrom(menu, 'overlay', { id: trainerId, visible: true }); await settle();
  assert.equal(menu.focused, true); assert.equal(menu.visible, true);
  menu.focused = false; snapshot = { ...gameWindow, foreground: false };
  await main.advance(100); assert.equal(menu.visible, false);
  snapshot = { ...gameWindow };
  await main.advance(100); assert.equal(menu.visible, true); assert.equal(menu.focused, false);
});

function captureImage(value, width = 20, height = 12) {
  return { isEmpty: () => false, getSize: () => ({ width, height }),
    resize: size => ({ toBitmap: options => {
      assert.equal(options.scaleFactor, 1);
      return Buffer.alloc(size.width * size.height * 4, value);
    } }) };
}
const internalRequest = { id: trainerId, visible: true, gameMenu: true, internalMenu: true };
const leaseId = '55555555-5555-5555-5555-555555555555';

test('the foreground WOA shortcut uses internal rendering and honors an explicit desktop menu choice', async () => {
  let foreground = false;
  const main = await createMain({
    capture: () => captureImage(1, 640, 600),
    request(method) {
      if (method === 'launcher.open') return { ...detail, executablePath: 'D:\\Hitman\\Retail\\HITMAN3.exe' };
      if (method === 'launcher.gameWindow') return { ...gameWindow, foreground };
      if (method === 'launcher.internalMenuStart') return { success: true, token: leaseId };
      if (method === 'launcher.internalMenuFrame') return { status: 12, visible: true };
    }
  });
  await main.invoke('attach', { id: trainerId });
  await main.registered.get(overlayHotkey)(); await settle();
  assert.equal(main.calls.some(call => call.method === 'launcher.internalMenuStart'), false);
  await main.registered.get(overlayHotkey)();
  foreground = true;
  await main.registered.get(overlayHotkey)(); await settle();
  assert.equal(main.calls.filter(call => call.method === 'launcher.internalMenuStart').length, 1);
  assert.equal(main.windows[1].isVisible(), false);
  await main.invoke('overlay', { id: trainerId, visible: true, gameMenu: true });
  await main.registered.get(overlayHotkey)();
  await main.registered.get(overlayHotkey)(); await settle();
  assert.equal(main.calls.filter(call => call.method === 'launcher.internalMenuStart').length, 1);
  assert.equal(main.windows[1].isVisible(), true);
});

test('the wider Launcher fits the work area on a small secondary display', async () => {
  const roomy = await createMain();
  assert.deepEqual(roomy.windows[0].getBounds(), { x: 240, y: 90, width: 1440, height: 900 });
  const workArea = { x: -720, y: 60, width: 720, height: 560 };
  const small = await createMain({ workArea });
  assert.deepEqual(small.windows[0].getBounds(), workArea);
  assert.deepEqual([small.windows[0].options.minWidth, small.windows[0].options.minHeight], [720, 560]);
});

test('internal menu streams changed pixels from its hidden page and enables inputs only for a confirmed foreground draw', async () => {
  let value = 1, snapshot = gameWindow, nativeStatus = 0;
  const frames = [];
  const main = await createMain({
    capture(rect, options) {
      assert.equal(rect, undefined); assert.deepEqual(options, { stayHidden: true, stayAwake: true });
      return captureImage(value, 960, 900);
    },
    request(method, data) {
      if (method === 'launcher.gameWindow') return snapshot;
      if (method === 'launcher.internalMenuStart') return { success: true, token: leaseId };
      if (method === 'launcher.internalMenuFrame') { frames.push(data); return { status: nativeStatus, visible: data.visible }; }
    }
  });
  await assert.rejects(main.invoke('overlay', internalRequest), /Attach this trainer/);
  assert.equal(main.calls.some(call => call.method === 'launcher.internalMenuStart'), false);
  await main.invoke('attach', { id: trainerId });
  await main.invoke('overlay', internalRequest); await settle();
  const menu = main.windows[1], key = 'Control+Shift+Enter';
  assert.equal(menu.bounds.width, 640);
  await main.invoke('setOverlayPreferences', { menuSize: 'compact' });
  assert.deepEqual([menu.bounds.width, menu.bounds.height], [440, 480]);
  assert.equal(menu.isVisible(), false); assert.equal(menu.alwaysOnTop, false); assert.equal(menu.options.focusable, false);
  assert.equal(main.registered.has(key), false);
  assert.equal(frames[0].width, 640); assert.equal(frames[0].height, 600);
  assert.equal(Buffer.from(frames[0].pixels, 'base64').length, 640 * 600 * 4);
  assert.deepEqual([frames[0].id, frames[0].sessionId, frames[0].token], [trainerId, sessionId, leaseId]);
  await assert.rejects(main.invokeFrom(menu, 'activate', { id: trainerId, controlId }), /Return to the attached game/);
  nativeStatus = 11; await main.advance(300);
  assert.equal(frames.at(-1).pixels, undefined); assert.equal(main.registered.has(key), true);
  main.registered.get(key)();
  assert.equal(menu.events.at(-1).data, 'activate');
  const activation = { id: trainerId, controlId, menuRequest: menu.events.at(-1).menuRequest };
  value = 2; await main.advance(32);
  assert.equal(Buffer.from(frames.at(-1).pixels, 'base64')[0], 2);
  await main.invokeFrom(menu, 'activate', activation);
  assert.equal(main.calls.at(-1).parameters.menuRequest, undefined);
  snapshot = { ...gameWindow, foreground: false };
  await assert.rejects(main.invokeFrom(menu, 'activate', activation), /Return to the attached game/);
  await main.advance(300);
  assert.equal(frames.at(-1).visible, false); assert.equal(frames.at(-1).pixels, undefined); assert.equal(main.registered.has(key), false);
  snapshot = gameWindow; nativeStatus = 12; await main.advance(300);
  assert.ok(frames.at(-1).pixels); assert.equal(main.registered.has(key), true);
  assert.ok(main.events.some(event => event.name === 'launcher.internalMenuStatus' && event.data.message.includes('DirectX 12')));
  nativeStatus = 1; await main.advance(300);
  assert.equal(main.registered.has(key), true);
  assert.ok(main.events.some(event => event.name === 'launcher.internalMenuStatus' && event.data.message.includes('OpenGL')));
  await main.registered.get(overlayHotkey)(); await settle();
  const stops = () => main.calls.filter(call => call.method === 'launcher.internalMenuStop');
  assert.equal(stops().length, 0); assert.equal(frames.at(-1).visible, false); assert.equal(main.registered.has(key), false);
  await main.registered.get(overlayHotkey)(); await settle();
  assert.equal(menu.isVisible(), false); assert.equal(frames.at(-1).token, leaseId); assert.ok(frames.at(-1).pixels); assert.equal(main.registered.has(key), true);
  assert.equal(main.calls.filter(call => call.method === 'launcher.internalMenuStart').length, 1);
  await assert.rejects(main.invokeFrom(menu, 'activate', activation), /Return to the attached game/);
  await main.invoke('overlay', { id: trainerId, gameMenu: true, visible: true }); await settle();
  assert.equal(stops().at(-1).parameters.token, leaseId); assert.equal(main.windows.length, 2); assert.equal(menu.isVisible(), true);
  await main.invoke('overlay', { id: trainerId, visible: true });
  assert.deepEqual([menu.bounds.width, menu.bounds.height], [580, 700]);
  // The old renderer queued this action while the game held focus. It reaches
  // IPC after the same browser window became the interactive floating editor.
  await assert.rejects(main.invokeFrom(menu, 'activate', activation), /Return to the attached game/);
  assert.equal(main.calls.filter(call => call.method === 'launcher.activate').length, 1);
  await main.invokeFrom(menu, 'activate', { id: trainerId, controlId });
});

test('internal menu keeps probing after a waiting swap chain, explains fallback, and recovers from a transient first capture failure', async () => {
  const frames = []; let first = true, status = 0;
  const main = await createMain({ capture() {
    if (first) { first = false; throw new Error('UnknownVizError'); }
    return captureImage(2);
  }, request(method, data) {
    if (method === 'launcher.internalMenuStart') return { success: true, token: leaseId };
    if (method === 'launcher.internalMenuFrame') { frames.push(data); return { status, visible: data.visible }; }
  } });
  await main.invoke('attach', { id: trainerId });
  await main.invoke('overlay', internalRequest); await settle();
  assert.equal(frames[0].visible, false); assert.equal(frames[0].pixels, undefined);
  for (let poll = 0; poll < 21; poll++) await main.advance(300);
  assert.ok(frames[1].pixels); assert.equal(frames.at(-1).pixels, undefined);
  const messages = () => main.events.filter(event => event.name === 'launcher.internalMenuStatus').map(event => event.data.message);
  assert.match(messages().at(-1), /Open desktop menu/);
  status = -2; await main.advance(300);
  assert.match(messages().at(-1), /DirectX 12 command queue/);
  assert.equal(main.registered.has('Control+Shift+Enter'), false);
  status = 12; await main.advance(300);
  assert.equal(main.registered.has('Control+Shift+Enter'), true); assert.match(messages().at(-1), /Drawing.*DirectX 12/);
  await main.invoke('detach');
  assert.equal(main.calls.at(-2).method, 'launcher.internalMenuStop');
});

test('a retired internal-menu start is stopped before a replacement starts and an in-flight capture cannot republish after hiding', async () => {
  const first = deferred(), startedCapture = deferred(), captured = deferred();
  const leases = [leaseId, '66666666-6666-6666-6666-666666666666']; let index = 0;
  const main = await createMain({ capture() { startedCapture.resolve(); return captured.promise; }, request(method) {
    if (method === 'launcher.internalMenuStart') return ++index === 1 ? first.promise : { success: true, token: leases[1] };
  } });
  await main.invoke('attach', { id: trainerId });
  const opening = main.invoke('overlay', internalRequest); await settle();
  await main.invoke('overlay', { id: trainerId, visible: false });
  const replacement = main.invoke('overlay', internalRequest); await settle();
  assert.equal(index, 1);
  first.resolve({ success: true, token: leases[0] });
  await opening; await replacement; await startedCapture.promise;
  await main.invoke('overlay', { id: trainerId, visible: false });
  captured.resolve(captureImage(3)); await settle();
  const frames = main.calls.filter(call => call.method === 'launcher.internalMenuFrame');
  assert.equal(frames.length, 1); assert.equal(frames[0].parameters.visible, false); assert.equal(frames[0].parameters.pixels, undefined);
  await main.invoke('detach'); await settle();
  const operations = main.calls.filter(call => call.method.startsWith('launcher.internalMenu')).map(call => [call.method, call.parameters.token]);
  assert.deepEqual(operations, [['launcher.internalMenuStart', undefined], ['launcher.internalMenuStop', leases[0]],
    ['launcher.internalMenuStart', undefined], ['launcher.internalMenuFrame', leases[1]], ['launcher.internalMenuStop', leases[1]]]);
  assert.equal(main.registered.has('Control+Shift+Enter'), false);
});

test('a reversed hide animation rejects its stale completion and keeps the menu usable', async () => {
  const main = await createMain({ animations: true });
  await main.invoke('attach', { id: trainerId });
  await main.invoke('overlay', { id: trainerId, visible: true });
  const overlay = main.windows[1];
  await main.advance(300);
  assert.equal(overlay.opacity, 1);
  await main.invoke('overlay', { id: trainerId, visible: false });
  const hiding = lastOverlayMotion(overlay);
  assert.equal(hiding.visible, false);
  assert.equal(hiding.animate, true);
  assert.equal(overlay.ignoresMouseEvents, true);
  await main.advance(32);
  assert.ok(overlay.opacity > 0 && overlay.opacity < 1, 'native fade should be in progress');
  await main.invoke('overlay', { id: trainerId, visible: true });
  const showing = lastOverlayMotion(overlay);
  assert.notEqual(showing.token, hiding.token);
  await main.invokeFrom(overlay, 'overlayMotionDone', { token: hiding.token, visible: false });
  await main.advance(400);
  assert.equal(overlay.visible, true);
  assert.equal(overlay.opacity, 1);
  assert.equal(overlay.ignoresMouseEvents, false);
  assert.equal(main.windows.length, 2);
});

test('hide animation completes without a renderer acknowledgement and respects reduced motion', async () => {
  for (const animations of [false, true]) {
    const main = await createMain({ animations });
    await main.invoke('attach', { id: trainerId });
    await main.invoke('overlay', { id: trainerId, visible: true });
    const overlay = main.windows[1];
    await main.advance(300);
    assert.equal(lastOverlayMotion(overlay).animate, animations);
    await main.invoke('overlay', { id: trainerId, visible: false });
    if (!animations) assert.equal(overlay.visible, false, 'reduced motion should hide without a delay');
    await main.advance(1000);
    assert.equal(overlay.visible, false);
    assert.equal(overlay.destroyed, false);
    assert.equal(overlay.opacity, 0);
  }
});

test('only the current overlay can acknowledge its animation', async () => {
  const main = await createMain({ animations: true });
  await main.invoke('attach', { id: trainerId });
  await main.invoke('overlay', { id: trainerId, visible: true });
  const overlay = main.windows[1];
  const motion = lastOverlayMotion(overlay);
  await assert.rejects(main.invoke('overlayMotionDone', { token: motion.token, visible: motion.visible }), /overlay/i);
  await main.invokeFrom(overlay, 'overlayMotionDone', { token: motion.token, visible: motion.visible });
  assert.equal(overlay.visible, true);
  assert.equal(overlay.opacity, 1);
});

test('a pending initial overlay can be hidden before its page finishes loading', async () => {
  const load = deferred();
  const main = await createMain({ overlayLoad: load.promise });
  await main.invoke('attach', { id: trainerId });
  const showing = main.invoke('overlay', { id: trainerId, visible: true });
  await settle();
  assert.equal(main.windows.length, 2);
  const overlay = main.windows[1];
  await main.invoke('overlay', { id: trainerId, visible: false });
  load.resolve(); await showing;
  assert.equal(overlay.visible, false);
  await main.invoke('overlay', { id: trainerId, visible: true });
  assert.equal(overlay.visible, true);
  assert.equal(main.windows.length, 2);
});

test('detachment cancels overlay fades and captured toggle callbacks', async () => {
  const main = await createMain({ animations: true });
  await main.invoke('attach', { id: trainerId });
  const toggle = main.registered.get(overlayHotkey);
  await toggle(); await settle();
  const overlay = main.windows[1];
  await main.advance(32);
  main.worker.emit('event', { name: 'session.exited', data: {} });
  assert.equal(overlay.destroyed, true);
  await main.advance(1000);
  await toggle(); await settle();
  assert.equal(main.windows.length, 2);
  assert.equal(main.registered.size, 0);
});

test('saved overlay shortcuts replace earlier callbacks and support disable and reset', async () => {
  const main = await createMain();
  await main.invoke('attach', { id: trainerId });
  const original = main.registered.get(overlayHotkey);
  const saved = await main.invoke('overlayShortcut', { id: trainerId, key: 'ctrl+shift+f10' });
  assert.equal(saved.hotkey, 'Control+Shift+F10');
  assert.equal(saved.defaultHotkey, overlayHotkey);
  assert.equal(saved.customHotkey, true);
  assert.equal(main.registered.has(overlayHotkey), false);
  assert.equal(main.registered.has('Control+Shift+F10'), true);
  assert.equal((await main.invoke('open', { id: trainerId })).overlayShortcut.hotkey, saved.hotkey);
  assert.equal(main.events.findLast(event => event.name === 'launcher.overlayShortcut').data.hotkey, saved.hotkey);
  await original(); await settle();
  assert.equal(main.windows.length, 1);
  await main.invoke('overlayShortcut', { id: trainerId, key: '' });
  assert.deepEqual([...main.registered.keys()], ['Control+F1']);
  await main.invoke('overlayShortcut', { id: trainerId, key: null });
  assert.equal(main.registered.has(overlayHotkey), true);
  assert.equal((await main.invoke('open', { id: trainerId })).overlayShortcut.customHotkey, false);
});

test('overlay shortcut conflicts reject changes before saving or replacing a usable binding', async () => {
  const main = await createMain({ reservedKeys: ['Control+F9'] });
  await main.invoke('attach', { id: trainerId });
  const original = main.registered.get(overlayHotkey);
  await assert.rejects(main.invoke('overlayShortcut', { id: trainerId, key: 'ctrl+f1' }), /assigned|control|conflict/i);
  await assert.rejects(main.invoke('overlayShortcut', { id: trainerId, key: 'ctrl+f9' }), /another app|unavailable|in use/i);
  assert.equal(main.overlayShortcutWrites.length, 0);
  assert.equal(main.registered.get(overlayHotkey), original);
  await assert.rejects(main.invoke('keybind', { id: trainerId, controlId, key: overlayHotkey }), /overlay/i);
  assert.equal(main.keybindingWrites.length, 0);
});

test('overlay shortcut capture never toggles the menu and resumes only after all editors close', async () => {
  const main = await createMain();
  await main.invoke('attach', { id: trainerId });
  const original = main.registered.get(overlayHotkey);
  await main.invoke('keybindEditing', { editing: true });
  assert.equal(main.registered.has(overlayHotkey), false);
  await original(); await settle();
  assert.equal(main.windows.length, 1);
  await main.invoke('overlayShortcut', { id: trainerId, key: 'Control+F8' });
  assert.equal(main.registered.size, 0);
  await main.invoke('keybindEditing', { editing: false });
  assert.equal(main.registered.has('Control+F8'), true);
  await main.registered.get('Control+F8')(); await settle();
  assert.equal(main.windows[1].visible, true);
});

test('concurrent initial show requests create only one overlay window', async () => {
  const load = deferred();
  const main = await createMain({ overlayLoad: load.promise });
  await main.invoke('attach', { id: trainerId });
  const first = main.invoke('overlay', { id: trainerId, visible: true });
  await settle();
  const second = main.invoke('overlay', { id: trainerId, visible: true });
  await settle();
  assert.equal(main.windows.length, 2);
  load.resolve(); await Promise.all([first, second]);
  assert.equal(main.windows[1].visible, true);
});

test('hiding during the initial status request prevents a late menu from appearing', async () => {
  let statusWait;
  const main = await createMain({ request: method => method === 'launcher.status' && statusWait ? statusWait.promise : undefined });
  await main.invoke('attach', { id: trainerId });
  statusWait = deferred();
  const showing = main.invoke('overlay', { id: trainerId, visible: true });
  await settle();
  await main.invoke('overlay', { id: trainerId, visible: false });
  statusWait.resolve(attachedStatus);
  await showing;
  assert.equal(main.windows.length, 1);
});

test('hiding a shortcut editor releases only that overlay suspension', async () => {
  const main = await createMain();
  await main.invoke('attach', { id: trainerId });
  await main.invoke('overlay', { id: trainerId, visible: true });
  const overlay = main.windows[1];
  await main.invoke('keybindEditing', { editing: true });
  await main.invokeFrom(overlay, 'keybindEditing', { editing: true });
  await main.invoke('overlay', { id: trainerId, visible: false });
  await settle();
  assert.equal(overlay.visible, false);
  assert.equal(main.registered.size, 0, 'the main window is still recording a shortcut');
  await main.invoke('keybindEditing', { editing: false });
  assert.equal(main.registered.has(overlayHotkey), true);
  await main.registered.get(overlayHotkey)(); await settle();
  assert.equal(overlay.visible, true);
});

test('a locked overlay releases shortcut capture when its game minimizes and rejects late capture while hidden', async () => {
  let snapshot = gameWindow;
  const main = await createMain({ savedOverlayPreferences: { lockToGame: true },
    request: method => method === 'launcher.gameWindow' ? snapshot : undefined });
  await main.invoke('attach', { id: trainerId });
  await main.invoke('overlay', { id: trainerId, visible: true }); await settle();
  const overlay = main.windows[1];
  await main.invokeFrom(overlay, 'keybindEditing', { editing: true });
  assert.equal(main.registered.size, 0);
  snapshot = { ...gameWindow, minimized: true };
  await main.advance(250);
  assert.equal(overlay.visible, false);
  assert.equal(overlay.events.filter(event => event.name === 'launcher.cancelKeybind').length, 1);
  assert.equal(main.registered.has(overlayHotkey), true);
  await assert.rejects(main.invokeFrom(overlay, 'keybindEditing', { editing: true }), /show the overlay/i);
  const callback = main.registered.get(overlayHotkey);
  await main.invokeFrom(overlay, 'keybindEditing', { editing: false });
  assert.equal(main.registered.get(overlayHotkey), callback, 'late acknowledgement keeps the restored shortcut registered');
});

test('a shortcut assigned from another trainer cannot conflict with the attached trainer', async () => {
  const otherId = '33333333-3333-3333-3333-333333333333';
  const main = await createMain({ request: (method, parameters) => method === 'launcher.open' && parameters.id === otherId ? {
    controls: [{ id: controlId, name: 'Other trainer control', hotkey: 'Control+F2' }]
  } : undefined });
  await main.invoke('attach', { id: trainerId });
  await assert.rejects(main.invoke('overlayShortcut', { id: otherId, key: 'Control+F1' }), /assigned|control|conflict/i);
  await assert.rejects(main.invoke('overlayShortcut', { id: otherId, key: 'Control+F2' }), /assigned|control|conflict/i);
  assert.equal(main.overlayShortcutWrites.length, 0);
  assert.equal(main.registered.has(overlayHotkey), true);
});

test('locked overlay follows physical game bounds with DPI conversion and stays movable but not maximizable', async () => {
  let snapshot = { ...gameWindow, clientRect: { x: 400, y: 200, width: 2400, height: 1600 } };
  const instance = await createMain({ savedOverlayPreferences: { lockToGame: true }, scale: 2,
    request: method => method === 'launcher.gameWindow' ? snapshot : undefined });
  await instance.invoke('attach', { id: trainerId });
  await instance.invoke('overlay', { id: trainerId, visible: true }); await settle();
  const overlay = instance.windows[1];
  assert.equal(overlay.visible, true); assert.equal(overlay.focused, false);
  assert.equal(overlay.movable, true); assert.equal(overlay.resizable, true); assert.equal(overlay.maximizable, false);
  assert.equal(overlay.alwaysOnTop, true); assert.deepEqual(overlay.minimumSize, [1, 1]);
  assert.equal(overlay.topmostLevel, 'screen-saver', 'a locked overlay must stay above the taskbar band while the game is focused');
  await instance.advance(250); assert.equal(overlay.topmostLevel, 'screen-saver', 'polling must not fall back to the floating level');
  const before = overlay.getBounds();
  snapshot = { ...snapshot, clientRect: { ...snapshot.clientRect, x: 800, y: 600 } };
  await instance.advance(250);
  assert.equal(overlay.bounds.x, before.x + 200); assert.equal(overlay.bounds.y, before.y + 200);
  instance.windowAction(overlay, 'maximize');
  assert.equal(overlay.maximized, false);
  snapshot = { ...snapshot, clientRect: { x: 100, y: 100, width: 600, height: 400 } };
  await instance.advance(250);
  assert.deepEqual(overlay.getBounds(), { x: 50, y: 50, width: 300, height: 200 });
  snapshot = { ...snapshot, clientRect: { x: 200, y: 200, width: 2400, height: 1600 } };
  await instance.advance(250); assert.equal(overlay.bounds.width, 580); assert.equal(overlay.bounds.height, 700);
});

test('locked overlay hides for minimize/background and returns without stealing game focus', async () => {
  let snapshot = { ...gameWindow };
  const instance = await createMain({ savedOverlayPreferences: { lockToGame: true },
    request: method => method === 'launcher.gameWindow' ? snapshot : undefined });
  await instance.invoke('attach', { id: trainerId }); await instance.invoke('overlay', { id: trainerId, visible: true }); await settle();
  const overlay = instance.windows[1];
  snapshot = { ...snapshot, minimized: true }; await instance.advance(250);
  assert.equal(overlay.visible, false); assert.equal(overlay.alwaysOnTop, false);
  snapshot = { ...snapshot, minimized: false }; await instance.advance(250);
  assert.equal(overlay.visible, true); assert.equal(overlay.focused, false);
  overlay.focus(); snapshot = { ...snapshot, foreground: false }; await instance.advance(250);
  assert.equal(overlay.visible, true, 'interacting with the overlay keeps it usable');
  instance.mainWindow.focus(); await instance.advance(250);
  assert.equal(overlay.visible, false); assert.equal(overlay.alwaysOnTop, false);
  snapshot = { ...snapshot, foreground: true }; await instance.advance(250);
  assert.equal(overlay.visible, true); assert.equal(overlay.focused, false);
  assert.ok(instance.events.some(event => event.name === 'launcher.overlayLockState' && event.data.reason === 'Game is minimized'));
});

test('locked overlay reasserts its stacking position without taking focus or covering its dropdown', async () => {
  let snapshot = { ...gameWindow };
  const instance = await createMain({ savedOverlayPreferences: { lockToGame: true },
    request: method => method === 'launcher.gameWindow' ? snapshot : undefined });
  await instance.invoke('attach', { id: trainerId });
  await instance.invoke('overlay', { id: trainerId, visible: true }); await settle();
  const overlay = instance.windows[1];
  const raised = overlay.raised;
  await instance.advance(100);
  assert.equal(overlay.raised, raised + 1, 'already-topmost overlays must be raised again after the game');
  assert.equal(overlay.focused, false);
  overlay.focus();
  await instance.advance(100);
  assert.equal(overlay.raised, raised + 1, 'do not reorder a focused overlay above its own native dropdown');
  instance.mainWindow.focus(); snapshot = { ...snapshot, foreground: false };
  await instance.advance(100);
  assert.equal(overlay.raised, raised + 1); assert.equal(overlay.visible, false);
  snapshot = { ...snapshot, foreground: true };
  await instance.advance(100);
  assert.equal(overlay.raised, raised + 2); assert.equal(overlay.visible, true); assert.equal(overlay.focused, false);
});

test('stale target identities and slow window queries suppress a locked overlay without starting duplicate polls', async () => {
  let snapshot = { ...gameWindow }, waiting;
  const instance = await createMain({ savedOverlayPreferences: { lockToGame: true },
    request: method => method === 'launcher.gameWindow' ? waiting?.promise || snapshot : undefined });
  await instance.invoke('attach', { id: trainerId }); await instance.invoke('overlay', { id: trainerId, visible: true }); await settle();
  const overlay = instance.windows[1];
  snapshot = { ...snapshot, startTimeUtcTicks: '639285698118342514' }; await instance.advance(250);
  assert.equal(overlay.visible, false);
  snapshot = { ...gameWindow }; await instance.advance(250); assert.equal(overlay.visible, true);
  waiting = deferred(); await instance.advance(250);
  const calls = instance.calls.filter(call => call.method === 'launcher.gameWindow').length;
  await instance.advance(1250);
  assert.equal(overlay.visible, false); assert.equal(overlay.alwaysOnTop, false);
  assert.equal(instance.calls.filter(call => call.method === 'launcher.gameWindow').length, calls);
  waiting.resolve({ ...gameWindow }); waiting = null; await settle();
  assert.equal(overlay.visible, true);
  snapshot = { ...snapshot, sessionId: '55555555-5555-5555-5555-555555555555' }; await instance.advance(250);
  assert.equal(overlay.visible, false);
});

test('pending lock snapshots cannot reopen a detached or user-hidden overlay and polling stops', async () => {
  const pending = deferred();
  const instance = await createMain({ savedOverlayPreferences: { lockToGame: true },
    request: method => method === 'launcher.gameWindow' ? pending.promise : undefined });
  await instance.invoke('attach', { id: trainerId }); await instance.invoke('overlay', { id: trainerId, visible: true });
  const overlay = instance.windows[1];
  await instance.invoke('overlay', { id: trainerId, visible: false });
  pending.resolve(gameWindow); await settle(); await instance.advance(2000);
  assert.equal(overlay.visible, false);
  assert.equal(instance.calls.filter(call => call.method === 'launcher.gameWindow').length, 1);
  await instance.invoke('detach'); await instance.advance(2000);
  assert.equal(overlay.destroyed, true);
  assert.equal(instance.calls.filter(call => call.method === 'launcher.gameWindow').length, 1);
});

test('persisted appearance and lock preferences apply native behavior and can be changed from the overlay', async () => {
  const instance = await createMain({ savedOverlayPreferences: { appearance: 'solid', lockToGame: true, revision: 7 } });
  assert.equal((await instance.invoke('overlayPreferences')).appearance, 'solid');
  await instance.invoke('attach', { id: trainerId }); await instance.invoke('overlay', { id: trainerId, visible: true }); await settle();
  const overlay = instance.windows[1];
  assert.equal(overlay.options.backgroundColor, '#263244'); assert.equal(overlay.material, 'none'); assert.equal(overlay.backgroundColor, '#263244');
  await instance.invokeFrom(overlay, 'setOverlayPreferences', { appearance: 'glass', lockToGame: false });
  assert.equal(overlay.material, 'acrylic'); assert.equal(overlay.backgroundColor, '#00000000');
  assert.equal(overlay.movable, true); assert.equal(overlay.resizable, true); assert.equal(overlay.maximizable, true);
  assert.deepEqual(overlay.minimumSize, [440, 400]);
  const calls = instance.calls.filter(call => call.method === 'launcher.gameWindow').length;
  await instance.advance(1000); assert.equal(instance.calls.filter(call => call.method === 'launcher.gameWindow').length, calls);
  await assert.rejects(instance.invokeFrom(overlay, 'setOverlayPreferences', { lockToGame: 'true' }), /enabled or disabled/);
  await assert.rejects(instance.invokeFrom(overlay, 'setOverlayPreferences', { appearance: 'solid', processId: 456 }), /overlay style/);
  assert.ok(instance.events.some(event => event.name === 'launcher.overlayPreferences' && event.data.revision === 8));
});

test('locking an existing maximized overlay restores its movable bounds before anchoring', async () => {
  const instance = await createMain();
  await instance.invoke('attach', { id: trainerId }); await instance.invoke('overlay', { id: trainerId, visible: true });
  const overlay = instance.windows[1]; overlay.maximize();
  await instance.invokeFrom(overlay, 'setOverlayPreferences', { lockToGame: true }); await settle();
  assert.equal(overlay.maximized, false); assert.equal(overlay.maximizable, false); assert.equal(overlay.visible, true);
});

test('unlocking a panel shrunk near a screen edge restores its preferred size fully on screen', async () => {
  let snapshot = { ...gameWindow };
  const instance = await createMain({ savedOverlayPreferences: { lockToGame: true },
    request: method => method === 'launcher.gameWindow' ? snapshot : undefined });
  await instance.invoke('attach', { id: trainerId });
  await instance.invoke('overlay', { id: trainerId, visible: true }); await settle();
  const overlay = instance.windows[1];
  snapshot = { ...snapshot, clientRect: { x: 1700, y: 900, width: 200, height: 160 } };
  await instance.advance(100);
  assert.deepEqual(overlay.getBounds(), { x: 1700, y: 900, width: 200, height: 160 });
  await instance.invokeFrom(overlay, 'setOverlayPreferences', { lockToGame: false });
  assert.deepEqual(overlay.getBounds(), { x: 1340, y: 380, width: 580, height: 700 });
  assert.equal(overlay.movable, true); assert.equal(overlay.resizable, true);
});

test('every material style uses acrylic when supported and a matching fallback elsewhere', async () => {
  const styles = require('../renderer/overlay-styles.js');
  for (const osRelease of ['10.0.22621', '10.0.19045']) for (const style of styles) {
    const acrylic = style.nativeGlass && osRelease === '10.0.22621';
    const instance = await createMain({ osRelease, savedOverlayPreferences: { appearance: style.id } });
    await instance.invoke('attach', { id: trainerId });
    await instance.invoke('overlay', { id: trainerId, visible: true });
    const overlay = instance.windows[1];
    assert.equal(overlay.options.backgroundColor, acrylic ? undefined : style.background, style.id);
    assert.equal(overlay.material, acrylic ? 'acrylic' : 'none');
    assert.equal(overlay.backgroundColor, acrylic ? '#00000000' : style.background);
    await instance.invokeFrom(overlay, 'setOverlayPreferences', { appearance: 'solid' });
    assert.equal(overlay.material, 'none');
    await instance.invokeFrom(overlay, 'setOverlayPreferences', { appearance: style.id });
    assert.equal(overlay.material, acrylic ? 'acrylic' : 'none');
    assert.equal(overlay.backgroundColor, acrylic ? '#00000000' : style.background);
    assert.equal(instance.windows.length, 2, 'style changes keep the same overlay and trainer');
  }
});

test('a late window query cannot revive an overlay after the attached game exits', async () => {
  const pending = deferred();
  const instance = await createMain({ savedOverlayPreferences: { lockToGame: true },
    request: method => method === 'launcher.gameWindow' ? pending.promise : undefined });
  await instance.invoke('attach', { id: trainerId }); await instance.invoke('overlay', { id: trainerId, visible: true });
  const overlay = instance.windows[1];
  instance.worker.emit('event', { name: 'session.exited', data: {} });
  pending.resolve(gameWindow); await settle(); await instance.advance(2000);
  assert.equal(overlay.destroyed, true); assert.equal(overlay.visible, false);
  assert.equal(instance.calls.filter(call => call.method === 'launcher.gameWindow').length, 1);
});

test('dragging or resizing a locked overlay pauses following, re-anchors it to the game edges and survives reopening', async () => {
  let snapshot = { ...gameWindow, clientRect: { x: 100, y: 100, width: 1600, height: 900 } };
  const instance = await createMain({ savedOverlayPreferences: { lockToGame: true },
    request: method => method === 'launcher.gameWindow' ? snapshot : undefined });
  await instance.invoke('attach', { id: trainerId });
  await instance.invoke('overlay', { id: trainerId, visible: true }); await settle();
  const overlay = instance.windows[1];
  assert.deepEqual(overlay.getBounds(), { x: 1120, y: 100, width: 580, height: 700 }, 'a new panel docks to the top right of the game');
  let prevented = 0;
  overlay.focus(); overlay.emit('will-move', { preventDefault() { prevented++; } });
  overlay.setBounds({ x: 160, y: 280, width: 580, height: 700 });
  await instance.advance(300);
  assert.equal(prevented, 0, 'locked panels can be dragged');
  assert.deepEqual(overlay.getBounds(), { x: 160, y: 280, width: 580, height: 700 }, 'following must not fight the drag');
  assert.ok(instance.events.some(event => event.name === 'launcher.overlayLockState' && /Release to place/.test(event.data.reason)));
  overlay.emit('moved');
  snapshot = { ...snapshot, clientRect: { x: 100, y: 100, width: 1800, height: 960 } };
  await instance.advance(250);
  assert.deepEqual(overlay.getBounds(), { x: 160, y: 340, width: 580, height: 700 }, 'the panel stays 60 px from the left and 20 px from the bottom');
  overlay.emit('will-resize', { preventDefault() { prevented++; } });
  overlay.setBounds({ x: 160, y: 540, width: 300, height: 100 });
  overlay.emit('resized'); await instance.advance(250);
  assert.deepEqual(overlay.getBounds(), { x: 160, y: 440, width: 300, height: 200 }, 'resizing keeps the bottom edge and the locked minimum height');
  assert.equal(prevented, 0);
  instance.windowAction(overlay, 'close');
  await instance.invoke('overlay', { id: trainerId, visible: true }); await settle();
  const reopened = instance.windows[2];
  assert.notEqual(reopened, overlay);
  assert.deepEqual(reopened.getBounds(), { x: 160, y: 440, width: 300, height: 200 }, 'reopening restores the locked place');
});

test('a locked drag whose end is never reported resumes following after a short delay', async () => {
  let snapshot = { ...gameWindow, clientRect: { x: 100, y: 100, width: 1600, height: 900 } };
  const instance = await createMain({ savedOverlayPreferences: { lockToGame: true },
    request: method => method === 'launcher.gameWindow' ? snapshot : undefined });
  await instance.invoke('attach', { id: trainerId });
  await instance.invoke('overlay', { id: trainerId, visible: true }); await settle();
  const overlay = instance.windows[1];
  overlay.focus(); overlay.emit('will-move', { preventDefault() {} });
  overlay.setBounds({ x: 300, y: 200, width: 580, height: 700 });
  await instance.advance(3500);
  snapshot = { ...snapshot, clientRect: { x: 200, y: 150, width: 1600, height: 900 } };
  await instance.advance(250);
  assert.deepEqual(overlay.getBounds(), { x: 400, y: 250, width: 580, height: 700 }, 'the dropped place is kept and follows the game again');
});

test('unlocked overlays ignore move events and never start locked tracking', async () => {
  const instance = await createMain();
  await instance.invoke('attach', { id: trainerId });
  await instance.invoke('overlay', { id: trainerId, visible: true }); await settle();
  const overlay = instance.windows[1];
  overlay.emit('will-move', { preventDefault() { throw new Error('unlocked moves must not be blocked'); } });
  overlay.setBounds({ x: 10, y: 20, width: 600, height: 500 }); overlay.emit('moved');
  await instance.advance(1000);
  assert.deepEqual(overlay.getBounds(), { x: 10, y: 20, width: 600, height: 500 });
  assert.equal(instance.calls.filter(call => call.method === 'launcher.gameWindow').length, 0);
});

test('a locked panel dropped before the first game-window reading is measured from where it was dropped', async () => {
  let pending = null;
  const snapshot = { ...gameWindow, clientRect: { x: 100, y: 100, width: 1600, height: 900 } };
  const instance = await createMain({ savedOverlayPreferences: { lockToGame: true },
    request: method => method === 'launcher.gameWindow' ? pending?.promise || snapshot : undefined });
  await instance.invoke('attach', { id: trainerId });
  await instance.invoke('overlay', { id: trainerId, visible: true }); await settle();
  assert.deepEqual(instance.windows[1].getBounds(), { x: 1120, y: 100, width: 580, height: 700 }, 'a remembered top-right spot');
  instance.windowAction(instance.windows[1], 'close');
  pending = deferred();
  await instance.invoke('overlay', { id: trainerId, visible: true });
  const overlay = instance.windows[2];
  overlay.focus(); overlay.emit('will-move', { preventDefault() {} });
  overlay.setBounds({ x: 200, y: 300, width: 580, height: 600 }); overlay.emit('moved');
  const reading = pending; pending = null; reading.resolve(snapshot); await settle(); await instance.advance(250);
  assert.deepEqual(overlay.getBounds(), { x: 200, y: 300, width: 580, height: 600 }, 'the drop replaces the remembered spot');
});
