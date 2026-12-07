'use strict';
const { app, BrowserWindow, ipcMain, dialog, shell, globalShortcut, nativeImage, screen, clipboard } = require('electron');
const path = require('node:path');
const fs = require('node:fs');
const { pathToFileURL } = require('node:url');
const { spawn } = require('node:child_process');
const { WorkerBridge } = require('../bridge.cjs');
const { canonicalAccelerator } = require('../keybindings.cjs');
const { drawingMode, hustleStart, id: validProjectId } = require('../validation.cjs');
const { createDrawingOverlay } = require('../drawing-overlay.cjs');

// Maker has its own profile folder and single-instance lock, so it can run beside Trainer Launcher.
app.setName('Trainer Maker');
app.setPath('userData', process.env.TRAINER_STUDIO_DATA_ROOT ? path.join(process.env.TRAINER_STUDIO_DATA_ROOT, 'electron-maker') : path.join(app.getPath('appData'), 'trainer-maker'));

const METHODS = new Set(['maker.library', 'maker.reload', 'maker.createProject', 'maker.saveControl', 'maker.deleteControl',
  'maker.acceptBuild', 'maker.processes', 'maker.launch', 'maker.hustleSession', 'maker.startHustleSession', 'maker.helper', 'maker.publish', 'maker.status', 'maker.attach',
  'maker.detach', 'maker.compile', 'maker.run', 'maker.stop', 'maker.complete', 'maker.complete.description', 'maker.signatureHelp', 'maker.inputs.preview', 'maker.drawingMode',
  ...['current','cancel','members','reference','runtime.inspect','runtime.install','runtime.remove'].map(name => 'maker.helper.' + name),
  ...['snapshot','list','load'].map(name => 'maker.draft.' + name),
  ...['list','import','include'].map(name => 'maker.files.' + name),
  ...['settings','saveSettings','validate','create','cancel'].map(name => 'maker.build.' + name),
  ...['save','archive','restore','duplicate','export','import','readiness','unpublish','captureBackup','restoreBackup'].map(name => 'maker.project.' + name),
  ...['move','draftSave','draftLoad','draftDelete','validate','activate','disable','hotkey'].map(name => 'maker.control.' + name),
  ...['modules','scan','refine','cancel','results','read','write','resolve','moduleRecipe','pointerSearch','pointerRescan','pointerResults','pointerCancel','savePointers','promote'].map(name => 'maker.memory.' + name),
  ...['status','attach','launch','detach','pause','continue','step','threads','stack','locals','evaluate','children','modules','methods','source','preferences','savePreferences','breakpoints','setBreakpoint','methodBreakpoint','removeBreakpoint'].map(name => 'maker.debug.' + name),
  ...['scan','search','ids','gameData','networkMethods','networkBinding','type','members','read','collection','bindCollection','helper','saveHelper','library','cancel'].map(name => 'maker.discovery.' + name),
  ...['openManaged','managedTypes','managedMethods','document','exploreType','openNative','nativeItems','disassemble','nativeDraft','openIl2Cpp','il2CppTypes','il2CppType','export','cancel'].map(name => 'maker.recovery.' + name),
  ...['context','generate','saveTemplate','bindTemplate','helper.save','helper.build','helper.cancel','helper.control','debugSettings','unity.inspect','unity.prepare','unity.restore','cancel'].map(name => 'maker.authoring.' + name),
  ...['starter','save','build','export','buildSample','launchSample','stopSample','testSample','runSampleCommand','inspect','cancel'].map(name => 'maker.adapter.' + name)]);
const root = path.resolve(__dirname, '..', '..', '..');
const helperRoot = path.join(process.env.TRAINER_STUDIO_DATA_ROOT || path.join(process.env.LOCALAPPDATA || '', 'TrainerStudio'), 'helpers');
let window, bridge, closing = false, quitReady = false;
let drawing;
function drawingSurface() {
  return drawing ||= createDrawingOverlay({ BrowserWindow, screen, ipcMain,
    requestSnapshot: () => runtime().request('maker.gameWindow'),
    onError: error => send({ name: 'maker.log', data: 'Drawing overlay: ' + error.message }) });
}
let hotkeyGeneration = 0, rendererReady = false, rendererUnavailable = false;
const projectIcons = new Map();
let iconLibraryRequest;
function clearHotkeys() { hotkeyGeneration++; globalShortcut.unregisterAll(); }
function requestedProfile(argv) { const index = argv.indexOf('--profile'); return index >= 0 && /^[0-9a-f]{8}-[0-9a-f-]{27}$/i.test(argv[index + 1] || '') ? argv[index + 1] : null; }
let initialProject = requestedProfile(process.argv);

function existing(paths) { return paths.find(file => file && fs.existsSync(file)); }
function newestBuild(project, executable) {
  return ['Debug', 'Release'].map(configuration => path.join(root, 'src', project, 'bin', configuration, 'net10.0-windows', executable))
    .filter(file => fs.existsSync(file)).map(file => {
      const assembly = file.replace(/\.exe$/i, '.dll');
      return { file, modified: fs.statSync(fs.existsSync(assembly) ? assembly : file).mtimeMs };
    })
    .sort((left, right) => right.modified - left.modified)[0]?.file;
}
function hostPath() {
  // Packaged beside the Launcher host so both share one .NET runtime and one set of workers.
  const packaged = path.join(process.resourcesPath, 'host', 'TrainerStudio.MakerHost.exe');
  return app.isPackaged ? existing([packaged]) : newestBuild('TrainerStudio.MakerHost', 'TrainerStudio.MakerHost.exe') || existing([packaged]);
}
function classicMakerPath() {
  return app.isPackaged ? existing([path.resolve(path.dirname(app.getPath('exe')), '..', 'TrainerStudio.exe')])
    : newestBuild('TrainerStudio.App', 'TrainerStudio.exe');
}
function send(event) { if (window && !window.isDestroyed()) window.webContents.send('maker:event', event); }
function runtime() {
  if (bridge && !bridge.closed) return bridge;
  const executable = hostPath();
  if (!executable) throw new Error('The Maker backend is missing. Build TrainerStudio.MakerHost or run scripts/publish.ps1.');
  // Helper generation reads every game assembly; allow longer than a trainer action.
  const connection = new WorkerBridge(executable, { requestTimeout: 180000 });
  bridge = connection;
  connection.on('event', event => {
    if (bridge !== connection || connection.closed) return;
    if (event.name === 'script.drawing') {
      if (!closing && rendererReady && !rendererUnavailable && event.data?.frame) drawingSurface().accept(event.data);
      else if (event.data?.frame === null) drawing?.accept(event.data);
      return;
    }
    if (event.name === 'script.state' && event.data?.running === false) drawing?.stopRun(event.data.runId);
    if (event.name === 'session.exited' || event.name === 'worker.disconnected' && event.data === 'memory') { clearHotkeys(); drawing?.clear(); }
    send(event);
  });
  connection.on('diagnostic', text => { if (bridge === connection) send({ name: 'maker.log', data: text }); });
  connection.on('disconnected', message => { if (bridge === connection) { clearHotkeys(); drawing?.clear(); send({ name: 'maker.disconnected', data: message }); } });
  return connection;
}
const pageUrl = pathToFileURL(path.join(__dirname, 'index.html')).href;
function trusted(event) {
  if (!window || window.isDestroyed() || event.sender !== window.webContents || event.senderFrame !== window.webContents.mainFrame ||
    event.senderFrame.url.split('?')[0] !== pageUrl) throw new Error('Untrusted sender.');
  return window;
}

async function iconLibrary() {
  const connection = runtime();
  if (iconLibraryRequest?.connection === connection) return iconLibraryRequest.promise;
  const pending = { connection, promise: connection.request('maker.library') };
  iconLibraryRequest = pending;
  try { return await pending.promise; }
  finally { if (iconLibraryRequest === pending) iconLibraryRequest = null; }
}
async function projectImage(file, executable = false) {
  if (typeof file !== 'string' || !file || !path.isAbsolute(file)) return null;
  if (!executable && !/\.(png|jpe?g|ico|bmp|gif|webp)$/i.test(file)) return null;
  try {
    const info = await fs.promises.stat(file);
    if (!info.isFile() || !executable && info.size > 8 * 1024 * 1024) return null;
    const key = `${executable ? 'exe' : 'image'}:${file}:${info.mtimeMs}:${info.size}`;
    if (projectIcons.has(key)) {
      const cached = projectIcons.get(key); projectIcons.delete(key); projectIcons.set(key, cached);
      return await cached;
    }
    const pending = (async () => {
      try {
        const image = executable ? await app.getFileIcon(file, { size: 'large' }) : nativeImage.createFromPath(file);
        if (image.isEmpty()) return null;
        const data = image.resize({ width: 128, height: 128, quality: 'best' }).toDataURL();
        return typeof data === 'string' && data.startsWith('data:image/png;base64,') && data.length <= 256 * 1024 ? data : null;
      } catch { return null; }
    })();
    projectIcons.set(key, pending);
    while (projectIcons.size > 200) projectIcons.delete(projectIcons.keys().next().value);
    const result = await pending;
    if (result === null && projectIcons.get(key) === pending) projectIcons.delete(key);
    return result;
  } catch { return null; }
}

ipcMain.handle('maker:projectIcon', async (event, projectId) => {
  trusted(event);
  if (typeof projectId !== 'string' || !/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(projectId)) throw new Error('Choose a valid project.');
  const library = await iconLibrary();
  const profile = library?.profiles?.find(item => typeof item?.id === 'string' && item.id.toLowerCase() === projectId.toLowerCase());
  if (!profile) return null;
  // Resolve only saved project paths; the renderer never supplies a file to read.
  return await projectImage(profile.iconPath) ?? await projectImage(profile.executablePath, true);
});

ipcMain.handle('maker:copyText', async (event, text) => {
  trusted(event);
  if (typeof text !== 'string' || !text.length || text.length > 16384) throw new Error('Choose a text value of up to 16,384 characters to copy.');
  await clipboard.writeText(text);
});

ipcMain.handle('maker:invoke', async (event, request) => {
  trusted(event);
  if (!request || typeof request.method !== 'string' || !METHODS.has(request.method)) throw new Error('Unknown Maker action.');
  const parameters = request.parameters && typeof request.parameters === 'object' && !Array.isArray(request.parameters) ? request.parameters : {};
  let value = request.method === 'maker.drawingMode' ? drawingMode(parameters) : parameters;
  if (request.method === 'maker.hustleSession') value = { projectId: validProjectId(parameters.projectId) };
  if (request.method === 'maker.startHustleSession') {
    const { id, ...options } = hustleStart({ ...parameters, id: parameters.projectId });
    value = { projectId: id, ...options };
  }
  const timeout = request.method === 'maker.startHustleSession' ? 150_000 : ['maker.helper', 'maker.helper.runtime.install', 'maker.discovery.networkMethods', 'maker.discovery.networkBinding'].includes(request.method) ? 15 * 60 * 1000
    : request.method.startsWith('maker.build.') && ['create', 'validate'].includes(request.method.split('.').pop()) ? 30 * 60 * 1000 : undefined;
  if (['maker.attach', 'maker.detach'].includes(request.method)) drawing?.clear();
  return runtime().request(request.method, value, timeout);
});
ipcMain.handle('maker:chooseExecutable', async event => {
  const result = await dialog.showOpenDialog(trusted(event), { title: 'Choose the game executable', properties: ['openFile'],
    filters: [{ name: 'Programs', extensions: ['exe', 'dll'] }] });
  return result.canceled ? null : result.filePaths[0];
});
function pickerOptions(options, save = false) {
  const title = typeof options?.title === 'string' ? options.title.slice(0, 120) : 'Choose file';
  const extensions = Array.isArray(options?.extensions) ? options.extensions.filter(item => typeof item === 'string' && /^[a-z0-9]{1,12}$/i.test(item)).slice(0, 16) : [];
  return { title, ...(extensions.length ? { filters: [{ name: 'Files', extensions }] } : {}),
    ...(save && typeof options?.defaultPath === 'string' ? { defaultPath: options.defaultPath } : {}) };
}
ipcMain.handle('maker:chooseFile', async (event, options) => { const result = await dialog.showOpenDialog(trusted(event), { ...pickerOptions(options), properties: ['openFile'] }); return result.canceled ? null : result.filePaths[0]; });
ipcMain.handle('maker:saveFile', async (event, options) => { const result = await dialog.showSaveDialog(trusted(event), pickerOptions(options, true)); return result.canceled ? null : result.filePath; });
ipcMain.handle('maker:chooseFolder', async event => { const result = await dialog.showOpenDialog(trusted(event), { title: 'Choose folder', properties: ['openDirectory', 'createDirectory'] }); return result.canceled ? null : result.filePaths[0]; });
ipcMain.handle('maker:initialProject', event => { trusted(event); return initialProject; });
ipcMain.handle('maker:ready', event => { trusted(event); rendererReady = true; return true; });
ipcMain.handle('maker:setHotkeys', (event, value) => {
  trusted(event); clearHotkeys(); const generation = hotkeyGeneration;
  const issues = [];
  if (!value || !Array.isArray(value.controls)) return issues;
  for (const control of value.controls.slice(0, 1000)) {
    if (!control.hotkey) continue;
    const key = canonicalAccelerator(control.hotkey);
    if (!key || !globalShortcut.register(key, () => { if (generation === hotkeyGeneration && !closing) send({ name: 'maker.hotkey', data: { projectId: value.projectId, controlId: control.id } }); })) issues.push(`Shortcut ${control.hotkey} is invalid, duplicated, or in use.`);
  }
  return issues;
});
ipcMain.handle('maker:confirmClose', async (event, allowed) => {
  trusted(event);
  if (!closing) return false;
  if (allowed !== true) { closing = false; return false; }
  clearHotkeys();
  drawing?.dispose();
  try { if (bridge && !bridge.closed) await bridge.close(); }
  finally { quitReady = true; app.quit(); }
  return true;
});
ipcMain.handle('maker:showFolder', async (event, folder) => {
  trusted(event);
  // Only folders Maker generated: never an arbitrary renderer-supplied path.
  const full = path.resolve(String(folder || ''));
  if (!full.toLowerCase().startsWith(path.resolve(helperRoot).toLowerCase() + path.sep) || !fs.existsSync(full)) throw new Error('That folder is not a generated helper.');
  shell.showItemInFolder(full);
  return true;
});
ipcMain.handle('maker:openClassic', async (event, projectId) => {
  trusted(event);
  const executable = classicMakerPath();
  if (!executable) throw new Error('Classic Maker (TrainerStudio.exe) was not found next to this app.');
  const id = typeof projectId === 'string' && /^[0-9a-f-]{36}$/i.test(projectId) ? ['--profile', projectId] : [];
  spawn(executable, id, { detached: true, stdio: 'ignore' }).unref();
  return true;
});

if (!app.requestSingleInstanceLock()) app.quit();
else {
  app.on('second-instance', (_, argv) => { initialProject = requestedProfile(argv); if (window) { if (window.isMinimized()) window.restore(); window.focus(); if (initialProject) send({ name: 'maker.openProject', data: initialProject }); } });
  app.whenReady().then(async () => {
    app.setAppUserModelId('TrainerStudio.Maker');
    window = new BrowserWindow({ width: 1440, height: 900, minWidth: 980, minHeight: 640, title: 'Trainer Maker',
      backgroundColor: '#1c1c1c', icon: path.join(__dirname, 'icon.png'), show: false, autoHideMenuBar: true,
      webPreferences: { preload: path.join(__dirname, 'preload.cjs'), contextIsolation: true, nodeIntegration: false, sandbox: true, webSecurity: true } });
    window.removeMenu();
    window.webContents.setWindowOpenHandler(() => ({ action: 'deny' }));
    window.webContents.on('will-navigate', event => event.preventDefault());
    window.webContents.on('render-process-gone', () => {
      rendererUnavailable = true; closing = false; clearHotkeys(); drawing?.clear();
      // In-game frames can outlive the desktop window. Release the host's
      // attachment when the editor process that owned it has exited.
      if (bridge && !bridge.closed) void bridge.request('maker.detach').catch(() => {});
    });
    window.on('unresponsive', () => { rendererUnavailable = true; closing = false; });
    window.on('responsive', () => { rendererUnavailable = false; });
    window.webContents.session.setPermissionRequestHandler((_, __, callback) => callback(false));
    window.once('ready-to-show', () => window.show());
    window.on('close', event => {
      if (quitReady) return;
      event.preventDefault();
      if (closing) return;
      closing = true;
      if (!rendererReady || rendererUnavailable) {
        void (async () => {
          const choice = await dialog.showMessageBox(window, { type: 'question', title: 'Close Trainer Maker?', message: 'The workspace is still loading or is not responding.', detail: 'Close it now? Previously recovered drafts will be available next time; recent edits may not have been saved.', buttons: ['Keep open', 'Close Maker'], defaultId: 0, cancelId: 0 });
          if (choice.response !== 1) { closing = false; return; }
          clearHotkeys();
          drawing?.dispose();
          try { if (bridge && !bridge.closed) await bridge.close(); } finally { quitReady = true; app.quit(); }
        })();
        return;
      }
      send({ name: 'maker.closeRequested', data: null });
    });
    await window.loadFile(path.join(__dirname, 'index.html'));
  });
  app.on('window-all-closed', () => app.quit());
  app.on('will-quit', clearHotkeys);
  app.on('will-quit', () => drawing?.dispose());
}
