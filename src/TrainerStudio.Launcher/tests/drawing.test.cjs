'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const { EventEmitter } = require('node:events');
const { createRequire } = require('node:module');
const { pathToFileURL } = require('node:url');
const { normalizeFrame } = require('../drawing/frame.js');
const { createDrawingRenderer, normalizeRenderOptions, renderPreviewViewport } = require('../drawing/renderer.js');

const runId = '11111111-1111-1111-1111-111111111111', sessionId = '22222222-2222-2222-2222-222222222222';
const secondRun = '33333333-3333-3333-3333-333333333333', secondSession = '44444444-4444-4444-4444-444444444444';
const frame = () => ({ width: 1920, height: 1080, lifetimeMilliseconds: 500, commands: [{ kind: 'line', x: 0, y: 0, x2: 1920, y2: 1080 }] });
const update = (sequence = 1, changes = {}) => ({ runId, sessionId, processId: 123, sequence, frame: frame(), ...changes });
const snapshot = () => ({ sessionId, processId: 123, startTimeUtcTicks: '639285698118342513', available: true, visible: true, foreground: true, minimized: false, clientRect: { x: -1280, y: 100, width: 1920, height: 1080 } });
const deferred = () => { let resolve, reject; const promise = new Promise((yes, no) => { resolve = yes; reject = no; }); return { promise, resolve, reject }; };
async function flush() { for (let i = 0; i < 8; i++) await Promise.resolve(); }
function clock() {
  let time = 1000, nextId = 0;
  const timers = new Map();
  const schedule = (callback, delay = 0) => { const timer = { id: ++nextId, unref() {} }; timers.set(timer, { callback, at: time + Math.max(0, delay) }); return timer; };
  const cancel = id => timers.delete(id);
  async function advance(milliseconds) {
    const until = time + milliseconds;
    await flush();
    let turns = 0;
    while (true) {
      const next = [...timers].filter(([, item]) => item.at <= until).sort((a, b) => a[1].at - b[1].at)[0];
      if (!next) break;
      if (++turns > 10000) throw new Error('Drawing timers did not settle.');
      const [id, item] = next; timers.delete(id); time = item.at; item.callback(); await flush();
    }
    time = until; await flush();
  }
  return { now: () => time, schedule, cancel, advance, timers };
}
function harness({ scale = 1, request, loading, autoPaint = true } = {}) {
  const time = clock(), windows = [], errors = [], requests = [], conversions = [];
  const ipcMain = new EventEmitter();
  let current = snapshot();
  class Window extends EventEmitter {
    constructor(options) {
      super(); windows.push(this); this.options = options; this.visible = false; this.destroyed = false; this.messages = [];
      this.bounds = { x: 0, y: 0, width: options.width, height: options.height }; this.shown = 0;
      this.webContents = Object.assign(new EventEmitter(), {
        mainFrame: { url: '' }, getURL: () => this.url, send: (channel, value) => {
          this.messages.push({ channel, value });
          if (autoPaint) Promise.resolve().then(() => ipcMain.emit('trainer:drawing-painted', { sender: this.webContents, senderFrame: this.webContents.mainFrame }, { token: value.token }));
        },
        setWindowOpenHandler: value => { this.openHandler = value; },
        session: { setPermissionRequestHandler: value => { this.permissionRequest = value; }, setPermissionCheckHandler: value => { this.permissionCheck = value; } }
      });
    }
    isDestroyed() { return this.destroyed; }
    setIgnoreMouseEvents(value, options) { this.ignoresMouseEvents = value; this.mouseOptions = options; }
    setAlwaysOnTop(value, level) { this.alwaysOnTop = value; this.topLevel = level; }
    removeMenu() {}
    getBounds() { return this.bounds; }
    setBounds(bounds) { this.bounds = bounds; }
    showInactive() { this.visible = true; this.shown++; }
    moveTop() { this.raised = (this.raised || 0) + 1; }
    hide() { this.visible = false; }
    destroy() { this.destroyed = true; this.visible = false; this.emit('closed'); }
    async loadFile(file) { this.url = pathToFileURL(file).href; this.webContents.mainFrame.url = this.url; this.webContents.emit('did-start-loading'); if (loading) await loading; this.webContents.emit('did-finish-load'); }
  }
  const filename = path.join(__dirname, '..', 'drawing-overlay.cjs'), module = { exports: {} };
  class ClockDate extends Date { static now() { return time.now(); } }
  vm.runInNewContext(fs.readFileSync(filename, 'utf8'), { require: createRequire(filename), module, __dirname: path.dirname(filename),
    Date: ClockDate, setTimeout: time.schedule, clearTimeout: time.cancel }, { filename });
  const overlay = module.exports.createDrawingOverlay({ BrowserWindow: Window, ipcMain,
    screen: { screenToDipRect: (window, bounds) => { conversions.push({ window, bounds }); return Object.fromEntries(Object.entries(bounds).map(([key, value]) => [key, value / scale])); } },
    requestSnapshot: () => { requests.push(time.now()); return request ? request() : current; }, onError: error => errors.push(error.message) });
  return { overlay, windows, errors, requests, conversions, time, ipcMain, setSnapshot(value) { current = value; } };
}

test('drawing window is transparent, click-through, sandboxed and tracks physical client bounds through DPI conversion', async () => {
  const h = harness({ scale: 2 });
  assert.equal(h.overlay.accept(update()), true);
  await h.time.advance(70);
  const window = h.windows[0];
  assert.equal(window.visible, true);
  assert.equal(window.options.transparent, true);
  assert.equal(window.options.focusable, false);
  assert.equal(window.options.skipTaskbar, true);
  assert.equal(window.options.frame, false);
  assert.equal(window.options.webPreferences.sandbox, true);
  assert.equal(window.options.webPreferences.contextIsolation, true);
  assert.equal(window.options.webPreferences.nodeIntegration, false);
  assert.equal(window.ignoresMouseEvents, true);
  assert.equal(window.topLevel, 'screen-saver');
  assert.ok(window.raised > 0);
  assert.deepEqual(JSON.parse(JSON.stringify(window.bounds)), { x: -640, y: 50, width: 960, height: 540 });
  assert.equal(window.messages.at(-1).channel, 'trainer:drawing-frame');
  assert.equal(window.messages.at(-1).value.frames[0].width, 1920);
  assert.equal(h.conversions[0].window, null);
  assert.equal(window.openHandler().action, 'deny');
  let prevented = false, granted;
  window.webContents.emit('will-navigate', { preventDefault() { prevented = true; } });
  window.permissionRequest(null, 'media', value => { granted = value; });
  assert.equal(prevented, true); assert.equal(granted, false); assert.equal(window.permissionCheck(), false);
  h.overlay.dispose(); assert.equal(window.destroyed, true); assert.equal(h.time.timers.size, 0);
});

test('rapid frames coalesce and out-of-order sequences cannot replace the newest frame', async () => {
  const h = harness();
  for (let sequence = 1; sequence <= 200; sequence++) {
    const value = update(sequence); value.frame.commands[0].x = sequence; assert.equal(h.overlay.accept(value), true);
  }
  await h.time.advance(70);
  assert.equal(h.requests.length, 1);
  assert.equal(h.windows[0].messages.length, 1);
  assert.equal(h.windows[0].messages[0].value.frames[0].commands[0].x, 200);
  assert.equal(h.overlay.accept(update(199)), false);
  assert.equal(h.overlay.accept(update(200)), false);
  h.overlay.dispose();
});

test('invalid frames are rejected without consuming their sequence', async () => {
  const h = harness();
  for (const change of [
    value => { value.processId = -1; }, value => { value.runId = 'x'; }, value => { value.sequence = NaN; },
    value => { value.frame.width = 0; }, value => { value.frame.height = 32769; }, value => { value.frame.lifetimeMilliseconds = 2001; },
    value => { value.frame.commands[0].x = Infinity; }, value => { value.frame.commands[0].thickness = 0; },
    value => { value.frame.commands[0].fontSize = 129; }, value => { value.frame.commands[0].color = 'url(javascript:evil)'; },
    value => { value.frame.commands = Array(513).fill(value.frame.commands[0]); },
    value => { value.frame.commands = [{ kind: 'text', x: 0, y: 0, text: 'x'.repeat(257) }]; },
    value => { value.frame.commands = [{ kind: 'circle', x: 0, y: 0, radius: -1 }]; }
  ]) { const value = update(); change(value); assert.equal(h.overlay.accept(value), false); }
  assert.equal(h.overlay.accept(update()), true);
  await h.time.advance(70); assert.equal(h.windows[0].visible, true);
  assert.equal(normalizeFrame({ ...frame(), commands: [{ kind: 'box', x: 0, y: 0, width: 0, height: 0, color: '#12abcd80' }] }).commands[0].width, 0);
  h.overlay.dispose();
});

test('only the matching snapshot binds a session and foreign frames cannot replace an active binding', async () => {
  const h = harness();
  assert.equal(h.overlay.accept(update(1, { sessionId: secondSession, runId: secondRun })), true);
  assert.equal(h.overlay.accept(update()), true);
  await h.time.advance(70);
  assert.equal(h.windows[0].messages.at(-1).value.frames.length, 1);
  assert.equal(h.overlay.accept(update(2, { sessionId: secondSession, runId: secondRun })), false);
  h.setSnapshot({ ...snapshot(), sessionId: secondSession });
  await h.time.advance(150); assert.equal(h.windows[0].visible, false);
  h.overlay.dispose();
});

test('background, minimized, invisible and replaced process snapshots hide the window', async () => {
  for (const patch of [{ foreground: false }, { minimized: true }, { visible: false }, { available: false }, { processId: 999 }, { startTimeUtcTicks: '639285698118342514' }]) {
    const h = harness(); h.overlay.accept(update()); await h.time.advance(70);
    h.setSnapshot({ ...snapshot(), ...patch }); await h.time.advance(150);
    assert.equal(h.windows[0].visible, false, JSON.stringify(patch)); h.overlay.dispose();
  }
});

test('frames expire, clear preserves an active run, and terminal stop rejects later frames', async () => {
  const h = harness(); h.overlay.accept(update()); await h.time.advance(70);
  const window = h.windows[0];
  assert.equal(h.overlay.accept(update(2, { frame: null })), true); assert.equal(window.visible, false);
  assert.equal(h.overlay.accept(update(1)), false);
  assert.equal(h.overlay.accept(update(3)), true); await h.time.advance(70); assert.equal(h.windows.at(-1).visible, true);
  assert.equal(h.overlay.stopRun(runId), true); assert.equal(h.windows.at(-1).visible, false);
  assert.equal(h.overlay.accept(update(4)), false);
  assert.equal(h.overlay.accept(update(1, { runId: secondRun })), true); await h.time.advance(70);
  await h.time.advance(430); assert.equal(window.visible, false); assert.equal(h.time.timers.size, 0);
  h.overlay.dispose();
});

test('a stalled snapshot hides current drawings and a late response cannot revive cleared or disposed windows', async () => {
  const pending = deferred(); let count = 0;
  const h = harness({ request: () => ++count === 1 ? snapshot() : pending.promise });
  const value = update(); value.frame.lifetimeMilliseconds = 2000;
  h.overlay.accept(value); await h.time.advance(70); const window = h.windows[0]; assert.equal(window.visible, true);
  await h.time.advance(310); assert.equal(window.visible, false); assert.equal(h.requests.length, 2);
  h.overlay.clear(); pending.resolve(snapshot()); await flush(); await h.time.advance(100);
  assert.equal(window.visible, false); assert.equal(h.time.timers.size, 0);
  assert.equal(h.overlay.accept(update(2)), false);
  h.overlay.dispose(); assert.equal(h.overlay.accept(update(1, { runId: secondRun })), false);
});

test('late renderer loading, reload and crashes do not resurrect invalidated drawings', async () => {
  const loading = deferred(), h = harness({ loading: loading.promise });
  h.overlay.accept(update()); await h.time.advance(35); const window = h.windows[0]; assert.equal(window.visible, false);
  h.overlay.clear(); loading.resolve(); await h.time.advance(70); assert.equal(window.visible, false);
  h.overlay.accept(update(1, { runId: secondRun })); await h.time.advance(70); const next = h.windows.at(-1); assert.equal(next.visible, true);
  next.webContents.emit('did-start-loading'); assert.equal(next.visible, false);
  next.webContents.emit('did-finish-load'); await h.time.advance(35); assert.equal(next.visible, true);
  next.webContents.emit('render-process-gone'); assert.equal(next.destroyed, true);
  assert.equal(h.overlay.accept(update(2, { runId: secondRun })), false);
  await h.time.advance(100); assert.equal(h.windows.length, 2); assert.equal(h.time.timers.size, 0);
  h.overlay.dispose();
});

function rendererHarness({ freezeAnimationFrames = false } = {}) {
  const time = clock(), calls = [], context = {}, paints = [];
  const animationFrames = new Map(); let nextAnimationFrame = 0;
  for (const name of ['setTransform', 'clearRect', 'beginPath', 'moveTo', 'lineTo', 'stroke', 'fillRect', 'strokeRect', 'arc', 'fill', 'fillText']) context[name] = (...args) => calls.push([name, ...args]);
  const canvas = { width: 300, height: 150, getContext: () => context, getBoundingClientRect: () => ({ width: 960, height: 540 }) };
  const renderer = createDrawingRenderer(canvas, { now: time.now,
    requestAnimationFrame: callback => { if (!freezeAnimationFrames) return time.schedule(callback, 16); const id = ++nextAnimationFrame; animationFrames.set(id, callback); return id; },
    cancelAnimationFrame: id => { if (freezeAnimationFrames) animationFrames.delete(id); else time.cancel(id); },
    setTimeout: time.schedule, clearTimeout: time.cancel, pixelRatio: () => 2, onPaint: token => paints.push(token) });
  return { time, calls, context, canvas, renderer, paints, animationFrames };
}

test('renderer maps the logical viewport to device pixels and draws primitives and literal text', async () => {
  const h = rendererHarness(); const value = frame();
  value.commands.push({ kind: 'box', x: 10, y: 20, width: 30, height: 40, filled: true },
    { kind: 'circle', x: 50, y: 60, radius: 10 }, { kind: 'text', x: 70, y: 80, text: '<img src=x onerror=alert(1)>', fontSize: 24 });
  assert.equal(h.renderer.accept({ token: runId, revision: 1, frames: [{ ...value, expiresAt: h.time.now() + 500 }] }), true);
  await h.time.advance(16);
  assert.equal(h.canvas.width, 1920); assert.equal(h.canvas.height, 1080);
  assert.ok(h.calls.some(call => JSON.stringify(call) === JSON.stringify(['setTransform', 1, 0, 0, 1, 0, 0])));
  assert.ok(h.calls.some(call => JSON.stringify(call) === JSON.stringify(['lineTo', 1920, 1080])));
  assert.ok(h.calls.some(call => JSON.stringify(call) === JSON.stringify(['fillRect', 10, 20, 30, 40])));
  assert.ok(h.calls.some(call => call[0] === 'arc' && call[3] === 10));
  assert.ok(h.calls.some(call => call[0] === 'fillText' && call[1] === '<img src=x onerror=alert(1)>'));
  assert.equal(h.context.textBaseline, 'top'); assert.match(h.context.font, /^24px /);
  assert.deepEqual(h.paints, [runId]);
  h.renderer.dispose();
});

test('renderer coalesces updates, ignores old revisions and expires frames without another host message', async () => {
  const h = rendererHarness();
  for (let revision = 1; revision <= 100; revision++) h.renderer.accept({ token: runId, revision, frames: [{ ...frame(), expiresAt: h.time.now() + 50 }] });
  assert.equal(h.time.timers.size, 2);
  assert.equal(h.renderer.accept({ revision: 99, frames: [] }), false);
  await h.time.advance(16); assert.equal(h.calls.filter(call => call[0] === 'lineTo').length, 1);
  await h.time.advance(50); assert.equal(h.calls.filter(call => call[0] === 'clearRect').length, 2);
  assert.equal(h.calls.filter(call => call[0] === 'lineTo').length, 1); assert.equal(h.time.timers.size, 0);
  assert.equal(h.renderer.accept({ revision: 101, frames: [{ ...frame(), expiresAt: h.time.now() + 2001 }] }), false);
  h.renderer.dispose(); assert.equal(h.renderer.accept({ revision: 102, frames: [] }), false);
});

test('a hidden renderer paints and acknowledges even while Chromium suspends animation frames', async () => {
  const h = rendererHarness({ freezeAnimationFrames: true });
  assert.equal(h.renderer.accept({ token: runId, revision: 1, frames: [{ ...frame(), expiresAt: h.time.now() + 500 }] }), true);
  await h.time.advance(33); assert.equal(h.paints.length, 0); assert.equal(h.animationFrames.size, 1);
  await h.time.advance(1);
  assert.equal(h.calls.filter(call => call[0] === 'lineTo').length, 1);
  assert.deepEqual(h.paints, [runId]); assert.equal(h.animationFrames.size, 0);
  h.renderer.dispose(); assert.equal(h.time.timers.size, 0);
});

test('drawing preload exposes only frame subscription and a narrow paint receipt without forwarding IPC events', () => {
  const filename = path.join(__dirname, '..', 'drawing', 'preload.cjs'); let api, listener, received; const sent = [];
  vm.runInNewContext(fs.readFileSync(filename, 'utf8'), { require: name => {
    assert.equal(name, 'electron'); return { contextBridge: { exposeInMainWorld: (key, value) => { assert.equal(key, 'trainerDrawing'); api = value; } },
      ipcRenderer: { on: (key, callback) => { assert.equal(key, 'trainer:drawing-frame'); listener = callback; }, send: (channel, value) => sent.push({ channel, value }) } };
  } }, { filename });
  assert.deepEqual(Object.keys(api), ['painted', 'onFrame']);
  listener({ privileged: true }, { revision: 1, frames: [] });
  const release = api.onFrame(value => { received = value; });
  assert.equal(received.revision, 1); assert.equal(received.privileged, undefined);
  release(); listener({}, { revision: 2, frames: [] }); assert.equal(received.revision, 1);
  api.painted('bad'); assert.equal(sent.length, 0);
  api.painted(runId); assert.equal(sent[0].channel, 'trainer:drawing-painted'); assert.equal(sent[0].value.token, runId);
});

test('a slow renderer has one in-flight message and only the newest pending frame; spoofed and stale receipts are ignored', async () => {
  const h = harness({ autoPaint: false }); h.overlay.accept(update()); await h.time.advance(70);
  const window = h.windows[0], first = window.messages[0].value;
  assert.equal(window.visible, false); assert.equal(window.messages.length, 1);
  for (let sequence = 2; sequence <= 100; sequence++) { const value = update(sequence); value.frame.commands[0].x = sequence; h.overlay.accept(value); }
  await h.time.advance(70); assert.equal(window.messages.length, 1);
  h.ipcMain.emit('trainer:drawing-painted', { sender: {}, senderFrame: window.webContents.mainFrame }, { token: first.token });
  h.ipcMain.emit('trainer:drawing-painted', { sender: window.webContents, senderFrame: { url: window.url } }, { token: first.token });
  assert.equal(window.messages.length, 1); assert.equal(window.visible, false);
  const sender = { sender: window.webContents, senderFrame: window.webContents.mainFrame };
  h.ipcMain.emit('trainer:drawing-painted', sender, { token: first.token });
  assert.equal(window.messages.length, 2); assert.equal(window.messages[1].value.frames[0].commands[0].x, 100);
  h.ipcMain.emit('trainer:drawing-painted', sender, { token: first.token });
  await h.time.advance(260); assert.equal(window.visible, false); assert.equal(window.messages.length, 2);
  h.overlay.dispose(); assert.equal(h.ipcMain.listenerCount('trainer:drawing-painted'), 0); assert.equal(h.time.timers.size, 0);
});

test('enhanced primitives validate cleanly and render with live options (opacity, scale, espStyle, outlines, grid)', () => {
  const normalized = normalizeFrame({
    width: 640,
    height: 360,
    lifetimeMilliseconds: 1200,
    commands: [
      { kind: 'cornerBox', x: 100, y: 80, width: 60, height: 110, color: '#EF4444', thickness: 2, cornerLength: 14, outline: true },
      { kind: 'healthBar', x: 92, y: 80, width: 5, height: 110, current: 75, max: 100, color: '#22C55E' },
      { kind: 'progressBar', x: 16, y: 16, width: 160, height: 12, current: 60, max: 100, color: '#38BDF8', text: 'Shield' },
      { kind: 'crosshair', x: 320, y: 180, size: 10, gap: 4, color: '#22C55E', outline: true },
      { kind: 'polygon', points: [{ x: 10, y: 10 }, { x: 40, y: 10 }, { x: 25, y: 40 }], color: '#FACC15', filled: true, opacity: 0.7 }
    ]
  });
  assert.ok(normalized);
  assert.equal(normalized.commands.length, 5);
  assert.equal(normalized.commands[2].kind, 'progressBar');
  assert.equal(normalized.commands[4].kind, 'polygon');

  const opts = normalizeRenderOptions({ opacity: 0.65, scale: 1.5, espStyle: 'minimal', outlines: false, showGrid: false, fpsCap: 30 });
  assert.deepEqual(opts, { opacity: 0.65, scale: 1.5, espStyle: 'minimal', outlines: false, showGrid: false, fpsCap: 30 });
  assert.deepEqual(normalizeRenderOptions({ opacity: 99, scale: 0.1, espStyle: 'unknown', fpsCap: 999 }), {
    opacity: 1, scale: 0.75, espStyle: 'auto', outlines: true, showGrid: true, fpsCap: 60
  });

  const calls = [];
  const ctx = {
    globalAlpha: 1,
    save() { calls.push(['save']); },
    restore() { calls.push(['restore']); },
    setTransform(...a) { calls.push(['setTransform', ...a]); },
    clearRect(...a) { calls.push(['clearRect', ...a]); },
    createLinearGradient() { return { addColorStop() {} }; },
    createRadialGradient() { return { addColorStop() {} }; },
    beginPath() { calls.push(['beginPath']); },
    closePath() { calls.push(['closePath']); },
    moveTo(...a) { calls.push(['moveTo', ...a]); },
    lineTo(...a) { calls.push(['lineTo', ...a]); },
    stroke() { calls.push(['stroke']); },
    fill() { calls.push(['fill']); },
    fillRect(...a) { calls.push(['fillRect', ...a]); },
    strokeRect(...a) { calls.push(['strokeRect', ...a]); },
    arc(...a) { calls.push(['arc', ...a]); },
    fillText(...a) { calls.push(['fillText', ...a]); },
    measureText(t) { return { width: String(t).length * 7 }; }
  };
  const canvas = { width: 640, height: 360, getContext: () => ctx };
  const stats = renderPreviewViewport(canvas, normalized, opts);
  assert.equal(stats.commands, 5);
  assert.equal(typeof stats.elapsedMs, 'number');
  assert.ok(calls.some(c => c[0] === 'fillText' && c[1] === 'Shield'));
  assert.ok(calls.some(c => c[0] === 'closePath'));
  assert.equal(ctx.globalAlpha, 1);

  // Full box style converts cornerBox into strokeRect
  calls.length = 0;
  renderPreviewViewport(canvas, {
    width: 640, height: 360, lifetimeMilliseconds: 500,
    commands: [{ kind: 'cornerBox', x: 50, y: 50, width: 40, height: 80, color: '#EF4444' }]
  }, { espStyle: 'box', outlines: false, showGrid: false });
  assert.ok(calls.some(c => c[0] === 'strokeRect' && c[1] === 50 && c[2] === 50 && c[3] === 40 && c[4] === 80));
});

