'use strict';
const path = require('node:path');
const { pathToFileURL } = require('node:url');
const { randomUUID } = require('node:crypto');
const { normalizeFrame, LIMITS } = require('./drawing/frame.js');

const CHANNEL = 'trainer:drawing-frame';
const PAINTED_CHANNEL = 'trainer:drawing-painted';
const FRAME_INTERVAL = 34, SNAPSHOT_INTERVAL = 100, SNAPSHOT_DEADLINE = 250, HISTORY_LIMIT = 1024;
const guid = value => typeof value === 'string' && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value) && !/^0{8}-0{4}-0{4}-0{4}-0{12}$/.test(value);
const identity = value => `${value.sessionId.toLowerCase()}:${value.processId}`;
function validRect(value) {
  return value && ['x', 'y', 'width', 'height'].every(key => Number.isSafeInteger(value[key])) &&
    Math.abs(value.x) <= LIMITS.coordinate && Math.abs(value.y) <= LIMITS.coordinate && value.width > 0 && value.height > 0 && value.width <= LIMITS.viewport && value.height <= LIMITS.viewport;
}

// Rendering is deliberately a separate, noninteractive window. It receives only
// bounded drawing data and has no access to Maker/Launcher RPC or script APIs.
function createDrawingOverlay({ BrowserWindow, screen, ipcMain, requestSnapshot, onError = () => {} }) {
  if (typeof requestSnapshot !== 'function') throw new TypeError('A game-window snapshot provider is required.');
  if (!ipcMain || typeof ipcMain.on !== 'function' || typeof ipcMain.removeListener !== 'function') throw new TypeError('A drawing paint acknowledgement channel is required.');
  const rendererFile = path.join(__dirname, 'drawing', 'index.html'), rendererUrl = pathToFileURL(rendererFile).href;
  const frames = new Map(), history = new Map();
  let view = null, ready = false, disposed = false, timer = null, query = null, epoch = 0;
  let snapshot = null, snapshotAt = 0, nextSnapshotAt = 0, binding = null, processStarted = null;
  let dirty = false, revision = 0, sentAt = -Infinity, presented = false;
  let delivery = null, displayEpoch = 0;

  function report(error) { try { onError(error instanceof Error ? error : new Error(String(error))); } catch {} }
  function alive(window = view) { return window && !window.isDestroyed(); }
  function hide() {
    presented = false;
    if (frames.size) dirty = true;
    if (!alive()) return;
    try { view.hide(); } catch (error) { report(error); }
  }
  function remember(runId, record) {
    history.delete(runId); history.set(runId, record);
    // The host also fences terminal runs and attachments. Keep a bounded local
    // replay history rather than allowing a long-lived application to accumulate it.
    while (history.size > HISTORY_LIMIT) {
      const oldest = [...history.keys()].find(key => !frames.has(key));
      if (!oldest) break;
      history.delete(oldest);
    }
  }
  function cancelQuery() {
    epoch++; if (query) clearTimeout(query.deadline);
    query = null; snapshot = null; snapshotAt = 0; nextSnapshotAt = 0;
  }
  function stopTick() { if (timer !== null) clearTimeout(timer); timer = null; }
  function cancelDelivery() { if (delivery) clearTimeout(delivery.deadline); delivery = null; }
  function closeWindow() {
    const previous = view; view = null; ready = false; presented = false; cancelDelivery();
    if (alive(previous)) try { previous.destroy(); } catch (error) { report(error); }
  }
  function clear() {
    for (const [runId, record] of [...history]) remember(runId, { ...record, stopped: true });
    frames.clear(); dirty = false; binding = null; processStarted = null;
    displayEpoch++; stopTick(); cancelQuery(); hide(); closeWindow();
  }
  function dispose() {
    if (disposed) return;
    clear(); disposed = true;
    ipcMain.removeListener(PAINTED_CHANNEL, painted);
  }
  function stopRun(runId) {
    if (!guid(runId)) return false;
    const key = runId.toLowerCase(), previous = history.get(key);
    remember(key, { ...previous, stopped: true });
    const removed = frames.delete(key); dirty ||= removed;
    if (removed) { displayEpoch++; hide(); }
    if (!frames.size) { stopTick(); cancelQuery(); hide(); closeWindow(); }
    else schedule();
    return removed;
  }
  function removeExpired() {
    const now = Date.now();
    for (const [key, value] of frames) if (value.expiresAt <= now) { frames.delete(key); dirty = true; displayEpoch++; hide(); }
    if (!frames.size) { stopTick(); cancelQuery(); hide(); closeWindow(); return false; }
    return true;
  }
  function failWindow(window, error) {
    if (window !== view) return;
    clear(); view = null; ready = false;
    if (alive(window)) try { window.destroy(); } catch {}
    if (error) report(error);
  }
  function ensureWindow() {
    if (alive() || disposed) return;
    const window = new BrowserWindow({ width: 1, height: 1, show: false, title: 'Trainer drawing', frame: false,
      transparent: true, backgroundColor: '#00000000', hasShadow: false, roundedCorners: false,
      focusable: false, skipTaskbar: true, resizable: false, movable: false, minimizable: false, maximizable: false, fullscreenable: false,
      alwaysOnTop: true, webPreferences: { preload: path.join(__dirname, 'drawing', 'preload.cjs'),
        contextIsolation: true, nodeIntegration: false, sandbox: true, webSecurity: true, webviewTag: false,
        backgroundThrottling: false, spellcheck: false, partition: 'trainer-drawing' } });
    view = window; ready = false; presented = false;
    window.setIgnoreMouseEvents(true, { forward: true });
    window.setAlwaysOnTop(true, 'screen-saver');
    window.removeMenu();
    const contents = window.webContents;
    contents.setWindowOpenHandler(() => ({ action: 'deny' }));
    contents.on('will-navigate', event => event.preventDefault());
    contents.on('will-attach-webview', event => event.preventDefault());
    contents.session.setPermissionRequestHandler((_contents, _permission, callback) => callback(false));
    contents.session.setPermissionCheckHandler(() => false);
    contents.on('did-start-loading', () => { if (window === view) { ready = false; displayEpoch++; cancelDelivery(); hide(); } });
    const loaded = () => {
      if (disposed || window !== view || !alive(window)) return;
      const url = typeof contents.getURL === 'function' ? contents.getURL() : contents.mainFrame?.url;
      if (url !== rendererUrl) { failWindow(window, new Error('The drawing renderer navigated away from its local page.')); return; }
      if (ready) return;
      ready = true; dirty = true; schedule();
    };
    contents.on('did-finish-load', loaded);
    contents.on('render-process-gone', () => failWindow(window, new Error('The drawing renderer stopped.')));
    window.on('closed', () => { if (window === view) { clear(); view = null; ready = false; } });
    try { Promise.resolve(window.loadFile(rendererFile)).then(loaded, error => failWindow(window, error)); }
    catch (error) { failWindow(window, error); }
  }
  function eligible(value) {
    if (!value || !guid(value.sessionId) || !Number.isSafeInteger(value.processId) || value.processId <= 0 ||
        typeof value.startTimeUtcTicks !== 'string' || !/^[1-9][0-9]{0,18}$/.test(value.startTimeUtcTicks)) return false;
    const key = identity(value);
    if (binding !== null && binding !== key) return false;
    if (![...frames.values()].some(frame => identity(frame) === key)) return false;
    if (processStarted !== null && processStarted !== value.startTimeUtcTicks) return false;
    if (binding === null) {
      binding = key; processStarted = value.startTimeUtcTicks;
      for (const [runId, frame] of frames) if (identity(frame) !== key) { frames.delete(runId); dirty = true; }
    }
    return value.available === true && value.visible === true && value.foreground === true && value.minimized === false && validRect(value.clientRect);
  }
  function poll() {
    if (disposed || query || !frames.size || Date.now() < nextSnapshotAt) return;
    const request = { epoch, expired: false, deadline: null };
    query = request;
    request.deadline = setTimeout(() => {
      if (query !== request || epoch !== request.epoch) return;
      request.expired = true; snapshot = null; hide();
    }, SNAPSHOT_DEADLINE);
    Promise.resolve().then(requestSnapshot).then(value => {
      if (disposed || query !== request || epoch !== request.epoch || request.expired || !frames.size) return;
      snapshot = eligible(value) ? value : null;
      snapshotAt = Date.now();
      if (!snapshot) hide();
    }, error => {
      if (disposed || query !== request || epoch !== request.epoch) return;
      snapshot = null; hide(); report(error);
    }).finally(() => {
      clearTimeout(request.deadline);
      if (query !== request || epoch !== request.epoch) return;
      query = null; nextSnapshotAt = Date.now() + SNAPSHOT_INTERVAL; schedule();
    });
  }
  function publish() {
    if (!snapshot || Date.now() - snapshotAt > SNAPSHOT_DEADLINE || !eligible(snapshot)) { hide(); return; }
    try { ensureWindow(); } catch (error) { failWindow(view, error); return; }
    if (!alive() || !ready) return;
    try {
      const converted = typeof screen.screenToDipRect === 'function' ? screen.screenToDipRect(null, snapshot.clientRect) : snapshot.clientRect;
      const bounds = converted && Object.fromEntries(['x', 'y', 'width', 'height'].map(key => [key, Math.round(converted[key])]));
      if (!validRect(bounds)) { hide(); return; }
      const old = view.getBounds();
      if (['x', 'y', 'width', 'height'].some(key => old[key] !== bounds[key])) view.setBounds(bounds);
      if (dirty && !delivery && Date.now() - sentAt >= FRAME_INTERVAL) {
        const sending = { token: randomUUID(), epoch: displayEpoch, expired: false, expiresAt: Math.min(...[...frames.values()].map(value => value.expiresAt)), deadline: null };
        delivery = sending;
        sending.deadline = setTimeout(() => { if (delivery === sending) { sending.expired = true; hide(); } }, SNAPSHOT_DEADLINE);
        view.webContents.send(CHANNEL, { token: sending.token, revision: ++revision, frames: [...frames.values()].map(value => ({ ...value.frame, expiresAt: value.expiresAt })) });
        dirty = false; sentAt = Date.now();
      }
      if (!presented) return;
      // Reassert topmost without focus: a game may bring its own window above us.
      view.setAlwaysOnTop(true, 'screen-saver');
      view.showInactive();
      view.moveTop();
    } catch (error) { failWindow(view, error); }
  }
  function painted(event, value) {
    if (disposed || !alive() || !ready || !delivery || typeof value?.token !== 'string' || value.token !== delivery.token) return;
    const contents = view.webContents;
    if (event.sender !== contents || event.senderFrame !== contents.mainFrame || event.senderFrame?.url !== rendererUrl) return;
    const completed = delivery; cancelDelivery();
    if (!completed.expired && completed.epoch === displayEpoch && completed.expiresAt > Date.now()) presented = true;
    else dirty = true;
    if (frames.size) { publish(); schedule(); }
  }
  ipcMain.on(PAINTED_CHANNEL, painted);
  function tick() {
    timer = null;
    if (disposed || !removeExpired()) return;
    poll(); publish(); schedule();
  }
  function schedule() {
    if (disposed || timer !== null || !frames.size) return;
    const expires = Math.min(...[...frames.values()].map(value => value.expiresAt));
    timer = setTimeout(tick, Math.max(1, Math.min(FRAME_INTERVAL, expires - Date.now())));
    timer.unref?.();
  }
  function accept(update) {
    if (disposed) return false;
    try {
      if (!update || !guid(update.runId) || !guid(update.sessionId) || !Number.isSafeInteger(update.processId) || update.processId <= 0 ||
          !Number.isSafeInteger(update.sequence) || update.sequence <= 0) throw new TypeError('Invalid drawing identity or sequence.');
      const runId = update.runId.toLowerCase(), sessionId = update.sessionId.toLowerCase(), key = identity(update), previous = history.get(runId);
      if (binding !== null && key !== binding || previous?.stopped || previous && (update.sequence <= previous.sequence || previous.identity !== key)) return false;
      const frame = update.frame === null ? null : normalizeFrame(update.frame);
      if (frame?.commands.length && !frames.has(runId) && frames.size >= LIMITS.runs) throw new RangeError('Too many active drawing runs.');
      remember(runId, { sequence: update.sequence, identity: key, stopped: false });
      if (frame && frame.commands.length) frames.set(runId, { runId, sessionId, processId: update.processId, frame, expiresAt: Date.now() + frame.lifetimeMilliseconds });
      else if (frames.delete(runId)) { displayEpoch++; hide(); }
      dirty = true;
      if (!frames.size) { stopTick(); cancelQuery(); hide(); closeWindow(); }
      else { poll(); schedule(); }
      return true;
    } catch (error) { report(error); return false; }
  }
  return Object.freeze({ accept, clear, stopRun, dispose });
}
module.exports = { createDrawingOverlay, CHANNEL, PAINTED_CHANNEL };
