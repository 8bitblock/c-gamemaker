'use strict';
// Run with Electron, not Node. Uses only an owned overlay and a synthetic
// attached-window snapshot; no game, library, launcher or Maker host is opened.
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const { app, BrowserWindow, screen, ipcMain } = require('electron');
const root = path.resolve(__dirname, '..');
function option(name, fallback) {
  const index = process.argv.indexOf('--' + name);
  if (index < 0) return fallback;
  const value = process.argv[index + 1];
  assert.ok(value && path.isAbsolute(value), `--${name} requires an absolute path.`);
  return path.resolve(value);
}
const modulePath = option('module', path.join(root, 'src/TrainerStudio.Launcher/drawing-overlay.cjs'));
const { createDrawingOverlay } = require(modulePath);
const output = option('output', path.join(root, 'artifacts/custom-drawing-20261104'));
fs.mkdirSync(output, { recursive: true });
const userData = fs.mkdtempSync(path.join(output, 'electron-smoke-'));
app.setPath('userData', userData);
app.setPath('sessionData', path.join(userData, 'session'));
app.disableHardwareAcceleration();
const report = { recordedUtc: new Date().toISOString(), scope: 'Owned Electron overlay with synthetic attached-window snapshot and real preload, canvas renderer and IPC. No game launch, attachment, injection or user library access.',
  modulePath, moduleSha256: crypto.createHash('sha256').update(fs.readFileSync(modulePath)).digest('hex'), executable: process.execPath,
  electron: process.versions.electron, processId: process.pid, userData, checks: {}, errors: [], rendererWarnings: [], rendererIpc: [] };
const windows = [];
let overlay, refresh = null, sequence = 0, finished = false;
const timeout = setTimeout(() => finish(new Error('Drawing smoke exceeded 20 seconds.')), 20000);
app.on('window-all-closed', () => {});

async function until(check, label, timeoutMs = 4000) {
  const start = Date.now();
  while (Date.now() - start < timeoutMs) {
    if (await check()) return;
    await new Promise(resolve => setTimeout(resolve, 20));
  }
  throw new Error('Timed out: ' + label);
}
function OwnedWindow(options) {
  const window = new BrowserWindow(options), entry = { window, options, ignoreMouse: [] };
  windows.push(entry);
  const ignore = window.setIgnoreMouseEvents.bind(window);
  window.setIgnoreMouseEvents = (value, detail) => { entry.ignoreMouse.push({ value, detail }); return ignore(value, detail); };
  window.webContents.on('ipc-message', (_event, channel, ...args) => {
    if (channel.startsWith('trainer:drawing')) report.rendererIpc.push({ channel, args });
  });
  window.webContents.on('console-message', event => {
    if (event.level === 'error') report.errors.push({ source: 'renderer', message: event.message });
    else if (event.level === 'warning') report.rendererWarnings.push(event.message);
  });
  return window;
}

async function main() {
  await app.whenReady();
  const work = screen.getPrimaryDisplay().workArea;
  const bounds = { x: work.x + 20, y: work.y + 20, width: Math.min(640, work.width - 40), height: Math.min(360, work.height - 40) };
  const clientRect = screen.dipToScreenRect(null, bounds);
  const runId = crypto.randomUUID(), sessionId = crypto.randomUUID();
  let foreground = true;
  const snapshot = { sessionId, processId: process.pid, startTimeUtcTicks: (BigInt(Date.now()) * 10000n + 621355968000000000n).toString(),
    available: true, visible: true, minimized: false, clientRect };
  const frame = { width: 640, height: 360, lifetimeMilliseconds: 2000, commands: [
    { kind: 'text', x: 40, y: 22, text: 'TRAINER DRAWING', color: '#FFE680', fontSize: 20 },
    { kind: 'line', x: 40, y: 70, x2: 260, y2: 70, color: '#FF0000', thickness: 4 },
    { kind: 'box', x: 40, y: 110, width: 160, height: 90, color: '#00FF00', thickness: 4 },
    { kind: 'circle', x: 340, y: 155, radius: 40, color: '#0000FF', filled: true },
    { kind: 'box', x: 440, y: 110, width: 120, height: 90, color: '#FF00FF80', filled: true },
    { kind: 'text', x: 40, y: 250, text: 'Camera / FOV  +  custom drawing', color: '#FFFFFF', fontSize: 24 }
  ] };
  overlay = createDrawingOverlay({ BrowserWindow: OwnedWindow, screen, ipcMain,
    requestSnapshot: async () => ({ ...snapshot, foreground }), onError: error => report.errors.push({ source: 'overlay', message: error.message }) });
  function present(value = frame) { return overlay.accept({ runId, sessionId, processId: process.pid, sequence: ++sequence, frame: value }); }
  assert.equal(windows.length, 0); assert.equal(present(), true);
  refresh = setInterval(() => present(), 150);
  await until(() => windows[0]?.window.isVisible(), 'overlay visible');
  const { window, options, ignoreMouse } = windows[0];
  const inspect = `(() => {
    const canvas = document.getElementById('drawing'), context = canvas.getContext('2d');
    const width = canvas.width, height = canvas.height;
    if (width < 2 || height < 2) return null;
    const pixel = (x, y) => Array.from(context.getImageData(Math.min(width - 1, Math.floor(x / 640 * width)), Math.min(height - 1, Math.floor(y / 360 * height)), 1, 1).data);
    const text = context.getImageData(Math.floor(40 / 640 * width), Math.floor(250 / 360 * height), Math.floor(550 / 640 * width), Math.floor(35 / 360 * height)).data;
    let textPixels = 0; for (let index = 3; index < text.length; index += 4) if (text[index] > 100) textPixels++;
    return { width, height, ratio: devicePixelRatio, background: pixel(10, 10), line: pixel(100, 70), box: pixel(40, 150), boxInside: pixel(90, 150), circle: pixel(340, 155), translucent: pixel(480, 140), textPixels };
  })()`;
  let pixels;
  await until(async () => { pixels = await window.webContents.executeJavaScript(inspect); return pixels?.line[3] > 200 && pixels?.textPixels > 20; }, 'real canvas paint');
  assert.ok(report.rendererIpc.some(entry => entry.channel === 'trainer:drawing-painted'), 'Real renderer paint acknowledgement was not received.');
  assert.deepEqual(pixels.background, [0, 0, 0, 0]);
  assert.deepEqual(pixels.line, [255, 0, 0, 255]);
  assert.deepEqual(pixels.box, [0, 255, 0, 255]);
  assert.deepEqual(pixels.boxInside, [0, 0, 0, 0]);
  assert.deepEqual(pixels.circle, [0, 0, 255, 255]);
  assert.ok(pixels.translucent[0] > 250 && pixels.translucent[1] === 0 && pixels.translucent[2] > 250 && Math.abs(pixels.translucent[3] - 128) <= 1);
  assert.ok(pixels.textPixels > 20);
  assert.equal(options.transparent, true); assert.equal(options.focusable, false); assert.equal(options.skipTaskbar, true);
  assert.equal(window.isFocusable(), false); assert.equal(window.isFocused(), false); assert.equal(window.isAlwaysOnTop(), true);
  assert.ok(ignoreMouse.some(entry => entry.value === true && entry.detail?.forward === true));
  const preferences = window.webContents.getLastWebPreferences();
  assert.equal(preferences.contextIsolation, true); assert.equal(preferences.sandbox, true); assert.equal(preferences.nodeIntegration, false);
  const capture = await window.webContents.capturePage(undefined, { stayHidden: true });
  assert.equal(capture.isEmpty(), false);
  report.preview = path.join(output, 'drawing-preview.png');
  fs.writeFileSync(report.preview, capture.toPNG());
  report.pixels = pixels; report.captureSize = capture.getSize(); report.windowBounds = window.getBounds(); report.snapshotClientRect = clientRect;
  report.checks.primitivesAndTransparency = true; report.checks.noninteractiveWindow = true; report.checks.sandboxedRenderer = true;
  report.checks.realPaintAcknowledgement = true;
  foreground = false;
  await until(() => !window.isVisible(), 'background snapshot hides overlay', 1500);
  report.checks.hiddenWhenBackground = true;
  foreground = true;
  await until(() => window.isVisible(), 'foreground snapshot restores overlay', 1500);
  report.checks.restoredWhenForeground = true;
  clearInterval(refresh); refresh = null;
  assert.equal(present(null), true);
  await until(() => window.isDestroyed() || !window.isVisible(), 'clear hides overlay', 1000);
  report.checks.clearHides = true;
  assert.equal(present({ ...frame, lifetimeMilliseconds: 1000 }), true);
  await until(() => windows.at(-1)?.window !== window && windows.at(-1).window.isVisible(), 'short-lived frame visible', 1500);
  const expiring = windows.at(-1).window;
  await until(() => expiring.isDestroyed() || !expiring.isVisible(), 'expired frame hidden', 1500);
  report.checks.expiryHides = true;
  overlay.dispose(); overlay = null;
  assert.ok(windows.every(entry => entry.window.isDestroyed())); assert.equal(BrowserWindow.getAllWindows().length, 0);
  report.checks.ownedWindowDestroyed = true;
  assert.deepEqual(report.errors, []);
  finish();
}
function finish(error) {
  if (finished) return;
  finished = true; clearTimeout(timeout); if (refresh !== null) clearInterval(refresh);
  if (overlay) try { overlay.dispose(); } catch (cleanupError) { report.errors.push({ source: 'cleanup', message: cleanupError.message }); }
  for (const { window } of windows) if (!window.isDestroyed()) try { window.destroy(); } catch {}
  report.success = !error; report.completedUtc = new Date().toISOString();
  if (error) report.error = error.stack || String(error);
  fs.writeFileSync(path.join(output, 'drawing-smoke-report.json'), JSON.stringify(report, null, 2));
  console.log(JSON.stringify({ success: report.success, checks: report.checks, error: report.error, preview: report.preview }));
  app.exit(error ? 1 : 0);
}
process.on('uncaughtException', finish);
process.on('unhandledRejection', finish);
main().catch(async error => {
  report.rendererDiagnostics = [];
  for (const { window } of windows) {
    if (window.isDestroyed()) continue;
    try {
      report.rendererDiagnostics.push({ visible: window.isVisible(), url: window.webContents.getURL(),
        page: await window.webContents.executeJavaScript(`({ ready: document.readyState, visibility: document.visibilityState, bridge: Object.keys(window.trainerDrawing || {}), schema: typeof window.DrawingFrame, canvas: { width: document.getElementById('drawing')?.width, height: document.getElementById('drawing')?.height, bounds: document.getElementById('drawing')?.getBoundingClientRect().toJSON() }, scripts: [...document.scripts].map(s => s.src) })`) });
    } catch (inspection) { report.rendererDiagnostics.push({ error: inspection.message }); }
  }
  finish(error);
});
