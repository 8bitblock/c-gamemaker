'use strict';
const { app, BrowserWindow, dialog, ipcMain, nativeImage, globalShortcut, screen, systemPreferences } = require('electron');
const path = require('node:path');
const fs = require('node:fs');
const os = require('node:os');
const { pathToFileURL } = require('node:url');
const { spawn } = require('node:child_process');
const { WorkerBridge } = require('./bridge.cjs');
const check = require('./validation.cjs');
const { readPackImage } = require('./image-pack.cjs');
const { KeybindingStore, canonicalAccelerator, DEFAULT_OVERLAY_HOTKEY } = require('./keybindings.cjs');
const { OverlayPreferencesStore, MENU_SIZES } = require('./overlay-preferences.cjs');
const overlayStyles = require('./renderer/overlay-styles.js');
const { validRect, anchorFor, lockedBounds, adjustedAnchor, matchesAttachment } = require('./overlay-lock.cjs');
const { createDrawingOverlay } = require('./drawing-overlay.cjs');
const { InternalMenu } = require('./internal-menu.cjs');

const portable = process.env.TRAINER_STUDIO_PORTABLE === '1';
if (portable) {
  const state = process.env.TRAINER_STUDIO_STATE_ROOT, data = process.env.TRAINER_STUDIO_DATA_ROOT;
  if (!state || !data || !path.isAbsolute(state) || !path.isAbsolute(data)) throw new Error('Open the built portable EXE to start this player.');
  app.setPath('userData', path.join(state, 'electron'));
}
const preferenceRoot = process.env.TRAINER_STUDIO_STATE_ROOT || process.env.TRAINER_STUDIO_DATA_ROOT || path.join(app.getPath('appData'), 'TrainerStudio');

let window, bridge, reconnecting, closing = false, quitReady = false, activeId, attachmentEpoch = 0;
let drawing;
function drawingSurface() {
  return drawing ||= createDrawingOverlay({ BrowserWindow, screen, ipcMain,
    requestSnapshot: () => runtime().request('launcher.gameWindow'),
    onError: error => send({ name: 'launcher.error', data: 'Drawing overlay: ' + error.message }) });
}
let overlayWindow, overlayTrainerId, keybindings, activeDetail, shortcutVersion = 0;
let overlayDesired = false, overlayRequest = 0, overlayMotion = 0, overlayTimer, overlayLoading;
let gameMenu = false, internalMenu = false, preferredGameMenu = null, internalSession, beforeInternalBounds;
let internalTransitions = Promise.resolve(), refreshInternalMenu;
let shortcutWrites = Promise.resolve();
let overlayPreferences, currentOverlayPreferences, overlayTrackTimer, overlayTrackDeadline, overlayTrackGeneration = 0;
let overlayAnchor, overlayAttachment, overlayProcessIdentity, overlayLockAvailable = false, overlayLockStatus = '';
// The last game client rectangle (DIP) and whether the user is dragging/resizing the locked panel.
let overlayClient, overlayAdjusting = null, overlayAdjustTimer;
// Where each trainer's locked panel sat in its game, kept while Launcher runs so reopening restores it.
const lockedAnchors = new Map();
const FOLLOWING_REASON = 'Following the game window. Drag the title bar to move it.';
function preferenceStore() {
  return overlayPreferences ||= new OverlayPreferencesStore({ file: path.join(preferenceRoot, 'launcher-overlay.json') });
}
function overlaySettings() { return currentOverlayPreferences ||= preferenceStore().get(); }
function followsGame() { return gameMenu || overlaySettings().lockToGame; }
function foregroundAttachment(snapshot) {
  return overlayAttachment && matchesAttachment(snapshot, overlayAttachment) && snapshot.available && snapshot.visible &&
    snapshot.foreground && !snapshot.minimized && validRect(snapshot.clientRect) &&
    overlayProcessIdentity === `${snapshot.processId}:${snapshot.startTimeUtcTicks}`;
}
// Register navigation only while the game menu is actually on the foreground game.
// Trainer-assigned shortcuts take priority. Never unregister another control's key.
let menuKeys = null, controlShortcutsReady = false;
function releaseMenuKeys() {
  if (menuKeys) for (const key of menuKeys) globalShortcut.unregister(key);
  menuKeys = null;
}
function menuDisplayed(view) { return internalMenu ? Boolean(internalSession && overlayLockAvailable) : view.isVisible(); }
function enableMenuKeys(view) {
  if (menuKeys || !gameMenu || !controlShortcutsReady || keybindEditors.size || !menuDisplayed(view)) return;
  const keys = menuKeys = new Set();
  const unavailable = [];
  const actions = { Up: 'previous', Down: 'next', Tab: 'field', Left: 'decrease', Right: 'increase', Enter: 'activate', Delete: 'off', F: 'search' };
  for (const [suffix, action] of Object.entries(actions)) {
    const key = 'Control+Shift+' + suffix;
    if (!globalShortcut.isRegistered(key) && globalShortcut.register(key, () => {
      // Forward selection and activation in Windows message order. The activation
      // IPC handler rechecks the actual foreground and session before execution.
      if (keys === menuKeys && gameMenu && overlayDesired && overlayLockAvailable && view === overlayWindow && menuDisplayed(view)) {
        view.webContents.send('launcher:event', { name: 'launcher.gameMenuKey', data: action, menuRequest: overlayRequest });
        refreshInternalMenu?.();
      }
    })) keys.add(key);
    else unavailable.push(key.replace('Control', 'Ctrl'));
  }
  view.webContents.send('launcher:event', { name: 'launcher.gameMenuUnavailableKeys', data: unavailable });
}
// Electron's default 'floating' level places the window directly below the Windows
// taskbar. A focused borderless-fullscreen game demotes the taskbar beneath itself, so
// that level drops the overlay behind the game. 'screen-saver' is plain HWND_TOPMOST.
const OVERLAY_TOPMOST_LEVEL = 'screen-saver';
function keepOverlayOnTop(view) { view.setAlwaysOnTop(true, OVERLAY_TOPMOST_LEVEL); }
function stopOverlayTracking(keepInternal = false) {
  releaseMenuKeys();
  overlayTrackGeneration++; clearTimeout(overlayTrackTimer); clearTimeout(overlayTrackDeadline); clearTimeout(overlayAdjustTimer);
  overlayTrackTimer = overlayTrackDeadline = overlayAdjustTimer = null; overlayLockAvailable = false; overlayAdjusting = null;
  refreshInternalMenu = null;
  if (internalSession) {
    if (keepInternal && internalSession.lease) {
      const retained = internalSession;
      void retained.pause().catch(() => { if (internalSession === retained && retained.paused) stopOverlayTracking(); });
      return;
    }
    const stopped = internalSession.stop();
    internalSession = null;
    internalTransitions = Promise.allSettled([internalTransitions, stopped]);
  }
}
function rememberAnchor(anchor) {
  overlayAnchor = anchor;
  if (anchor && overlayTrainerId) lockedAnchors.set(overlayTrainerId, anchor);
}
// A locked panel can still be dragged or resized. Following pauses while the user holds
// it, then the panel is measured again from the game's edges when they let go.
function beginOverlayAdjust(view, resizing) {
  if (view !== overlayWindow || view.isDestroyed() || internalMenu || !followsGame()) return;
  overlayAdjusting = { resized: Boolean(overlayAdjusting?.resized || resizing) };
  clearTimeout(overlayAdjustTimer);
  // Windows ends a drag with 'moved' or 'resized'. Never stop following if that is lost.
  overlayAdjustTimer = setTimeout(() => finishOverlayAdjust(view), 3000);
}
function finishOverlayAdjust(view) {
  const adjusting = overlayAdjusting;
  if (!adjusting || view !== overlayWindow || view.isDestroyed()) return;
  overlayAdjusting = null; clearTimeout(overlayAdjustTimer); overlayAdjustTimer = null;
  if (!followsGame()) return;
  // Before the first game-window reading, measure the dropped panel on the next poll instead.
  if (overlayClient) rememberAnchor(adjustedAnchor(overlayAnchor, view.getBounds(), overlayClient, adjusting.resized));
  else overlayAnchor = null;
}
function lockStatus(available, reason) {
  const locked = overlaySettings().lockToGame;
  const key = `${locked}|${available}|${reason}`;
  if (key === overlayLockStatus) return;
  overlayLockStatus = key;
  send({ name: 'launcher.overlayLockState', data: { locked, available, reason } });
}
function suppressLockedOverlay(view, reason) {
  if (view !== overlayWindow || view.isDestroyed()) return;
  releaseMenuKeys();
  overlayLockAvailable = false; overlayMotion++; clearTimeout(overlayTimer);
  view.setIgnoreMouseEvents(true); view.setAlwaysOnTop(false); view.setOpacity(0); view.hide();
  if (keybindEditors.has(view.webContents)) {
    view.webContents.send('launcher:event', { name: 'launcher.cancelKeybind' });
    releaseOverlayEditor(view.webContents);
  }
  lockStatus(false, reason);
}
function sizeInternalMenu(view) {
  const area = screen.getDisplayMatching(beforeInternalBounds).workArea;
  const preferred = MENU_SIZES[overlaySettings().menuSize];
  const width = Math.min(preferred.width, area.width), height = Math.min(preferred.height, area.height);
  view.setBounds({ width, height,
    x: Math.max(area.x, Math.min(beforeInternalBounds.x, area.x + area.width - width)),
    y: Math.max(area.y, Math.min(beforeInternalBounds.y, area.y + area.height - height)) });
}
function applyOverlayAppearance(view) {
  const style = overlayStyles.find(style => style.id === overlaySettings().appearance) || overlayStyles[0];
  const glass = !internalMenu && style.nativeGlass && process.platform === 'win32' && Number(os.release().split('.')[2]) >= 22621;
  if (process.platform === 'win32') view.setBackgroundMaterial(glass ? 'acrylic' : 'none');
  view.setBackgroundColor(glass ? '#00000000' : internalMenu && style.nativeGlass ? '#1c2635' : style.background);
}
async function configureInternalMenu(view) {
  const attachment = overlayAttachment, request = overlayRequest, connection = runtime();
  const reuse = internalSession?.lease && internalSession.connection === connection && internalSession.identity.id === attachment.trainerId &&
    internalSession.identity.sessionId === attachment.sessionId;
  stopOverlayTracking(reuse);
  const session = internalSession ||= new InternalMenu(connection, attachment.trainerId, attachment.sessionId);
  session.resume();
  const current = () => session === internalSession && request === overlayRequest && view === overlayWindow && !view.isDestroyed() && overlayDesired;
  let lastMessage = '', problem = '', waitingSince = 0;
  function state(ready, message) {
    overlayLockAvailable = ready;
    if (ready) enableMenuKeys(view); else releaseMenuKeys();
    if (message !== lastMessage) {
      lastMessage = message;
      window.webContents.send('launcher:event', { name: 'launcher.internalMenuStatus', data: { trainerId: attachment.trainerId, message } });
    }
  }
  const fallback = 'Choose Open desktop menu for windowed or borderless play.';
  function failed(error) {
    if (!current()) return;
    hideOverlay(false);
    state(false, (error.message || String(error)) + ' ' + fallback);
  }
  // Keep the real controls and their current inputs. The hidden HWND never
  // competes with the game for focus or contributes to desktop composition.
  view.hide(); view.setIgnoreMouseEvents(true); view.setAlwaysOnTop(false); view.setOpacity(1);
  if (view.isMaximized()) view.unmaximize();
  beforeInternalBounds ||= view.getBounds();
  view.setMinimumSize(1, 1);
  sizeInternalMenu(view);
  overlayProcessIdentity = null;
  state(false, 'Connecting the internal menu to the attached game…');
  const started = internalTransitions.then(() => { if (current() && !reuse) return session.start(); });
  internalTransitions = started.catch(() => {});
  try { await started; }
  catch (error) { failed(error); return; }
  if (!current()) return;
  let polling = false, pending = false;
  function schedule(delay) { clearTimeout(overlayTrackTimer); overlayTrackTimer = setTimeout(poll, delay); }
  refreshInternalMenu = () => { if (polling) pending = true; else schedule(32); };
  async function poll() {
    if (!current()) return;
    polling = true; pending = false;
    overlayTrackDeadline = setTimeout(() => { if (current()) state(false, problem || 'Waiting for the game window.'); }, 1000);
    try {
      const snapshot = await connection.request('launcher.gameWindow');
      if (!current()) return;
      if (matchesAttachment(snapshot, attachment)) overlayProcessIdentity ||= `${snapshot.processId}:${snapshot.startTimeUtcTicks}`;
      const foreground = Boolean(foregroundAttachment(snapshot));
      if (!foreground) {
        waitingSince = 0;
        state(false, problem || 'Switch back to the attached game to show the internal menu.');
      }
      const reply = await session.frame(view, foreground);
      if (!current() || !foreground) return;
      const renderer = ({ 1: 'OpenGL', 9: 'DirectX 9 / 9Ex', 11: 'DirectX 11', 12: 'DirectX 12' })[reply?.status];
      if (renderer && reply.visible) {
        problem = ''; waitingSince = 0;
        state(true, `Drawing the menu inside the game with ${renderer}. Hold Ctrl+Shift to use the menu keys.`);
      } else {
        waitingSince ||= Date.now();
        if (reply?.status === -2) problem = 'Waiting for the DirectX 12 command queue. Change the game display mode or choose Open desktop menu.';
        else if (reply?.status < 0) problem = 'This game surface cannot draw the internal menu. ' + fallback;
        else if (Date.now() - waitingSince >= 6000) problem = (reply?.capturePending ? 'Launcher is waiting for its menu capture. ' : `Waiting for the game to present with ${reply?.renderer || 'DirectX or OpenGL'}. `) + fallback;
        state(false, problem || 'Waiting for the game to draw its first menu frame…');
      }
    } catch (error) { failed(error); }
    finally {
      polling = false;
      if (current()) { clearTimeout(overlayTrackDeadline); schedule(pending ? 32 : 300); }
    }
  }
  void poll();
}
function configureOverlayLock(view, resetAnchor = false, initialAnchor = null, focusWhenShown = false) {
  stopOverlayTracking();
  const showTrackedOverlay = () => { const focus = focusWhenShown; focusWhenShown = false; animateOverlay(view, true, focus); };
  const preferredSize = overlayAnchor;
  if (resetAnchor) { overlayAnchor = initialAnchor; overlayProcessIdentity = null; overlayClient = null; }
  const locked = followsGame();
  if (locked && view.isMaximized()) view.unmaximize();
  // Locked panels stay movable and resizable: dragging places them relative to the game.
  view.setMovable(true); view.setResizable(true); view.setMaximizable(!locked);
  const area = screen.getDisplayMatching(view.getBounds()).workArea;
  view.setMinimumSize(locked ? 1 : Math.min(440, area.width), locked ? 1 : Math.min(400, area.height));
  if (!locked) {
    if (preferredSize) {
      // A small game client may have temporarily shrunk the panel. Restore its
      // chosen size on unlock and keep native minimum-size expansion on screen.
      const current = view.getBounds();
      const width = Math.min(area.width, Math.max(440, preferredSize.width));
      const height = Math.min(area.height, Math.max(400, preferredSize.height));
      view.setBounds({ width, height,
        x: Math.max(area.x, Math.min(current.x, area.x + area.width - width)),
        y: Math.max(area.y, Math.min(current.y, area.y + area.height - height)) });
    }
    keepOverlayOnTop(view); lockStatus(true, 'Overlay can be moved and resized');
    if (overlayDesired && !overlayLoading) showTrackedOverlay();
    return;
  }
  if (!view.isVisible()) suppressLockedOverlay(view, 'Waiting for the attached game window');
  else { view.setAlwaysOnTop(false); lockStatus(false, 'Finding the game window'); }
  if (!overlayDesired || overlayLoading) return;
  const generation = overlayTrackGeneration, epoch = attachmentEpoch;
  const current = () => generation === overlayTrackGeneration && epoch === attachmentEpoch && view === overlayWindow &&
    !view.isDestroyed() && overlayDesired && followsGame();
  async function poll() {
    if (!current()) return;
    // A queued/busy runtime must not leave a stale topmost overlay over unrelated applications.
    overlayTrackDeadline = setTimeout(() => { if (current()) suppressLockedOverlay(view, 'Waiting for the game window'); }, 1000);
    try {
      const snapshot = await runtime().request('launcher.gameWindow');
      if (!current()) return;
      clearTimeout(overlayTrackDeadline);
      if (!matchesAttachment(snapshot, overlayAttachment)) { suppressLockedOverlay(view, 'Waiting for the attached game window'); return; }
      const identity = `${snapshot.processId}:${snapshot.startTimeUtcTicks}`;
      if (overlayProcessIdentity && overlayProcessIdentity !== identity) { suppressLockedOverlay(view, 'The game process changed; attach again'); return; }
      overlayProcessIdentity = identity;
      if (snapshot.minimized) { suppressLockedOverlay(view, 'Game is minimized'); return; }
      if (!snapshot.available || !snapshot.visible || !validRect(snapshot.clientRect)) { suppressLockedOverlay(view, 'Waiting for the game window'); return; }
      if (!snapshot.foreground && (gameMenu || !view.isFocused() && !overlayAdjusting)) { suppressLockedOverlay(view, 'Switch back to the game to show the overlay'); return; }
      const client = process.platform === 'win32' ? screen.screenToDipRect(null, snapshot.clientRect) : snapshot.clientRect;
      overlayClient = client;
      if (!overlayAnchor) rememberAnchor(anchorFor(view.getBounds(), client));
      // Leave the panel where the user is holding it; it is measured again on release.
      if (overlayAdjusting) { overlayLockAvailable = true; lockStatus(true, 'Release to place the overlay in the game window'); return; }
      const bounds = lockedBounds(overlayAnchor, client, screen.getDisplayMatching(client).workArea);
      if (!bounds) { suppressLockedOverlay(view, 'The game window is outside the screen'); return; }
      const previous = view.getBounds();
      if (['x', 'y', 'width', 'height'].some(key => previous[key] !== bounds[key])) view.setBounds(bounds);
      const wasAvailable = overlayLockAvailable; overlayLockAvailable = true;
      keepOverlayOnTop(view); lockStatus(true, FOLLOWING_REASON);
      if (!wasAvailable || !view.isVisible()) showTrackedOverlay();
      if (gameMenu && snapshot.foreground) enableMenuKeys(view);
      // On Windows, repeating setAlwaysOnTop(true) does not reorder an already
      // topmost window after a game raises itself. Raise without taking focus;
      // leave the overlay's native dropdowns alone while it is being used.
      if (snapshot.foreground && !view.isFocused()) view.moveTop();
    } catch { if (current()) suppressLockedOverlay(view, 'Waiting for the attached game window'); }
    finally {
      if (current()) { clearTimeout(overlayTrackDeadline); overlayTrackTimer = setTimeout(poll, 100); }
    }
  }
  void poll();
}
function writeShortcut(action) {
  const pending = shortcutWrites.then(action);
  shortcutWrites = pending.catch(() => {});
  return pending;
}
const keybindEditors = new Set();
async function endKeybindEditing(contents) {
  if (keybindEditors.delete(contents) && !keybindEditors.size && activeId && !closing) await registerHotkeys(activeId);
}
function releaseOverlayEditor(contents) {
  void endKeybindEditing(contents).catch(error => send({ name: 'launcher.error', data: error.message }));
}
const rendererFile = path.join(__dirname, 'renderer', 'index.html');
function bindingStore() {
  return keybindings ||= new KeybindingStore({ file: path.join(preferenceRoot, 'launcher-keybindings.json') });
}
function withBindings(id, detail) {
  try { return { ...detail, portable, controls: bindingStore().effectiveControls(id, detail.controls), overlayShortcut: bindingStore().getOverlayShortcut() }; }
  catch (error) { return { ...detail, portable, keybindingError: error.message }; }
}
const iconCache = new Map();
const root = path.resolve(__dirname, '..', '..');
function existing(paths) { return paths.find(file => fs.existsSync(file)); }
function newestBuild(project, executable) {
  return ['Debug', 'Release'].map(configuration => path.join(root, 'src', project, 'bin', configuration, 'net10.0-windows', executable))
    .filter(file => fs.existsSync(file)).map(file => {
      const assembly = file.replace(/\.exe$/i, '.dll');
      return { file, modified: fs.statSync(fs.existsSync(assembly) ? assembly : file).mtimeMs };
    }).sort((left, right) => right.modified - left.modified)[0]?.file;
}
function repositoryRoot() {
  for (let current = path.dirname(app.getPath('exe')); ; current = path.dirname(current)) {
    if (fs.existsSync(path.join(current, 'TrainerStudio.sln'))) return current;
    if (current === path.dirname(current)) return null;
  }
}
function clearAttachment() { activeId = null; activeDetail = null; preferredGameMenu = null; attachmentEpoch++; shortcutVersion++; globalShortcut.unregisterAll(); closeOverlay(); drawing?.clear(); }
function hostPath() {
  const packaged = path.join(process.resourcesPath, 'host', 'TrainerStudio.LauncherHost.exe');
  if (app.isPackaged) return existing([packaged]);
  return newestBuild('TrainerStudio.LauncherHost', 'TrainerStudio.LauncherHost.exe') || existing([
    path.join(root, 'artifacts', 'launcher-host', 'TrainerStudio.LauncherHost.exe'), packaged
  ]);
}
function makerPath() {
  return app.getPath('exe');
}
function send(event) { for (const view of [window, overlayWindow]) if (view && !view.isDestroyed()) view.webContents.send('launcher:event', event); }
function sendOverlayOpened() {
  send({ name: 'launcher.overlay', data: { visible: true, gameMenu, internalMenu, preferInternal: preferredGameMenu === 'internal', trainerId: overlayTrainerId } });
}
function closeOverlay() {
  stopOverlayTracking(); beforeInternalBounds = overlayAnchor = overlayAttachment = overlayProcessIdentity = overlayClient = null;
  overlayRequest++; overlayMotion++; clearTimeout(overlayTimer); overlayDesired = false; overlayLoading = null;
  const previous = overlayWindow;
  overlayWindow = null; overlayTrainerId = null;
  if (previous && !previous.isDestroyed()) previous.close();
  send({ name: 'launcher.overlay', data: { visible: false } });
}
function finishOverlayMotion(view, token, visible) {
  if (view !== overlayWindow || view.isDestroyed() || token !== overlayMotion || visible !== overlayDesired) return;
  clearTimeout(overlayTimer);
  view.setOpacity(visible ? 1 : 0);
  if (!visible) view.hide();
}
function animateOverlay(view, visible, focus = true) {
  if (visible && followsGame() && !overlayLockAvailable) return;
  clearTimeout(overlayTimer);
  const token = ++overlayMotion;
  const settings = systemPreferences.getAnimationSettings();
  const animate = settings.prefersReducedMotion !== true && settings.shouldRenderRichAnimation !== false;
  const duration = animate ? (visible ? 200 : 150) : 0;
  const from = view.isVisible() ? view.getOpacity() : 0;
  view.setIgnoreMouseEvents(!visible);
  if (visible) { view.setOpacity(from); if (view.isMinimized()) view.restore(); if (focus && !gameMenu) { view.show(); view.focus(); } else view.showInactive(); }
  view.webContents.send('launcher:event', { name: 'launcher.overlayMotion', data: { visible, token, animate } });
  const started = Date.now();
  function step() {
    if (view !== overlayWindow || view.isDestroyed() || token !== overlayMotion) return;
    const progress = duration ? Math.min(1, (Date.now() - started) / duration) : 1;
    const eased = visible ? 1 - (1 - progress) ** 3 : progress ** 3;
    view.setOpacity(from + ((visible ? 1 : 0) - from) * eased);
    if (progress === 1) finishOverlayMotion(view, token, visible);
    else overlayTimer = setTimeout(step, 16);
  }
  step();
  if (visible) sendOverlayOpened();
  else send({ name: 'launcher.overlay', data: { visible: false } });
}
function hideOverlay(keepInternal = true) {
  stopOverlayTracking(keepInternal && internalMenu);
  overlayDesired = false; overlayRequest++;
  const view = overlayWindow;
  if (view && !view.isDestroyed()) {
    if (!overlayLoading && !internalMenu) animateOverlay(view, false);
    releaseOverlayEditor(view.webContents);
  }
  send({ name: 'launcher.overlay', data: { visible: false } });
  return { visible: false };
}
function secureWindow(view) {
  view.removeMenu();
  view.webContents.setWindowOpenHandler(() => ({ action: 'deny' }));
  view.webContents.on('will-navigate', event => event.preventDefault());
  view.webContents.session.setPermissionRequestHandler((_, __, callback) => callback(false));
  view.webContents.session.setPermissionCheckHandler(() => false);
}
async function showOverlay(id, mode = 'floating') {
  if (internalSession) stopOverlayTracking(true);
  const epoch = attachmentEpoch, request = ++overlayRequest;
  overlayDesired = true;
  let status;
  try { status = await runtime().request('launcher.status'); }
  catch (error) { if (request === overlayRequest) hideOverlay(false); throw error; }
  if (request !== overlayRequest) return { visible: overlayDesired };
  if (epoch !== attachmentEpoch || activeId !== id || status.trainerId !== id || !status.memory?.attached)
    { hideOverlay(false); throw new Error('Attach this trainer before opening its overlay.'); }
  overlayAttachment = { trainerId: id, sessionId: status.memory.sessionId, processId: status.memory.processId };
  // A shortcut from outside Launcher must never move focus away from the game.
  const woaShortcut = mode === 'shortcut' && path.win32.basename(activeDetail?.executablePath || '').toLowerCase() === 'hitman3.exe';
  if (mode === 'shortcut') {
    mode = preferredGameMenu || (window.isFocused() ? 'floating' : 'game');
    if (!preferredGameMenu && mode === 'game' && woaShortcut) {
      const snapshot = await runtime().request('launcher.gameWindow').catch(() => null);
      if (request !== overlayRequest || epoch !== attachmentEpoch) return { visible: overlayDesired };
      if (matchesAttachment(snapshot, overlayAttachment) && snapshot.foreground && snapshot.visible && !snapshot.minimized) mode = 'internal';
    }
  }
  const useInternal = mode === 'internal', useMenu = useInternal || mode === 'game';
  // A hotkey pressed over another window can stage a desktop panel. Let WOA
  // take its internal path on the next press over the game unless explicitly overridden.
  if (useMenu && (!woaShortcut || mode === 'internal')) preferredGameMenu = mode;
  if (overlayWindow && !overlayWindow.isDestroyed()) {
    const view = overlayWindow;
    if (overlayLoading) await overlayLoading;
    if (view === overlayWindow && request === overlayRequest && epoch === attachmentEpoch) {
      const changedMode = gameMenu !== useMenu || internalMenu !== useInternal;
      if (changedMode) {
        stopOverlayTracking(); overlayMotion++; clearTimeout(overlayTimer);
        gameMenu = useMenu; internalMenu = useInternal;
        view.hide();
        if (!internalMenu && beforeInternalBounds) { view.setBounds(beforeInternalBounds); beforeInternalBounds = null; }
        applyOverlayAppearance(view);
        view.setFocusable(!gameMenu);
        view.setSkipTaskbar(gameMenu);
        view.webContents.send('launcher:event', { name: 'launcher.gameMenuMode', data: internalMenu ? 'internal' : gameMenu });
      }
      sendOverlayOpened();
      if (internalMenu) await configureInternalMenu(view);
      else if (followsGame() || changedMode) configureOverlayLock(view, changedMode, lockedAnchors.get(id) || null, changedMode && !gameMenu);
      else animateOverlay(view, true);
    }
    return { visible: overlayDesired };
  }
  gameMenu = useMenu; internalMenu = useInternal;
  // The Launcher can arm the menu before its game comes to the foreground.
  overlayTrainerId = id; sendOverlayOpened();
  const area = screen.getDisplayNearestPoint(screen.getCursorScreenPoint()).workArea;
  const width = Math.min(580, area.width), height = Math.min(700, area.height);
  // Native acrylic preserves normal resizing; layered transparent windows do not.
  const preferences = overlaySettings();
  const style = overlayStyles.find(style => style.id === preferences.appearance) || overlayStyles[0];
  const glass = !internalMenu && style.nativeGlass && process.platform === 'win32' && Number(os.release().split('.')[2]) >= 22621;
  const view = new BrowserWindow({ width, height, minWidth: Math.min(440, area.width), minHeight: Math.min(400, area.height),
    x: area.x + Math.max(0, area.width - width - 20), y: area.y + Math.min(60, Math.max(0, area.height - height)),
    // The constructor option always uses the below-taskbar level; apply ours after creation.
    title: 'Trainer overlay', frame: false, alwaysOnTop: false, focusable: !gameMenu, skipTaskbar: gameMenu, show: false,
    roundedCorners: true, ...(glass ? { backgroundMaterial: 'acrylic' } : { backgroundColor: style.background }),
    webPreferences: { preload: path.join(__dirname, 'preload.cjs'), contextIsolation: true, nodeIntegration: false, sandbox: true, webSecurity: true, backgroundThrottling: false }
  });
  overlayWindow = view; overlayTrainerId = id;
  if (process.platform === 'win32') {
    // Chromium eats the initial button-down for a nonactivating HWND. Deliver
    // that press to this WebContents; Windows still delivers the matching release.
    view.hookWindowMessage(0x21, (_wParam, lParam) => { // WM_MOUSEACTIVATE
      if (!gameMenu || !overlayDesired || !overlayLockAvailable || view !== overlayWindow || !view.isVisible()) return;
      if (lParam.readUInt16LE(0) !== 1 || lParam.readUInt16LE(2) !== 0x201) return; // HTCLIENT, WM_LBUTTONDOWN
      const cursor = screen.getCursorScreenPoint(), bounds = view.getContentBounds();
      const x = cursor.x - bounds.x, y = cursor.y - bounds.y;
      if (x >= 0 && x < bounds.width && y >= 0 && y < bounds.height)
        view.webContents.sendInputEvent({ type: 'mouseDown', button: 'left', clickCount: 1, x, y });
    });
  }
  if (!followsGame()) keepOverlayOnTop(view);
  applyOverlayAppearance(view);
  const contents = view.webContents;
  secureWindow(view);
  view.on('closed', () => {
    if (overlayWindow === view) {
      stopOverlayTracking(); beforeInternalBounds = overlayAnchor = overlayAttachment = overlayProcessIdentity = overlayClient = null;
      overlayRequest++; overlayMotion++; clearTimeout(overlayTimer); overlayDesired = false; overlayLoading = null;
      overlayWindow = null; overlayTrainerId = null; send({ name: 'launcher.overlay', data: { visible: false } });
    }
    releaseOverlayEditor(contents);
  });
  view.webContents.on('render-process-gone', () => { if (overlayWindow === view) closeOverlay(); });
  view.on('will-move', () => beginOverlayAdjust(view, false));
  view.on('will-resize', () => beginOverlayAdjust(view, true));
  for (const name of ['moved', 'resized']) view.on(name, () => finishOverlayAdjust(view));
  const loading = view.loadFile(rendererFile, { query: { overlay: '1', trainer: id, gameMenu: gameMenu ? '1' : '0', internalMenu: internalMenu ? '1' : '0', preferInternal: preferredGameMenu === 'internal' ? '1' : '0' } });
  overlayLoading = loading;
  try { await loading; }
  catch (error) { if (overlayWindow === view) closeOverlay(); throw error; }
  finally { if (overlayLoading === loading) overlayLoading = null; }
  if (overlayWindow !== view || epoch !== attachmentEpoch || request !== overlayRequest) return { visible: overlayDesired };
  if (internalMenu) await configureInternalMenu(view);
  else if (followsGame()) configureOverlayLock(view, true, lockedAnchors.get(id) || null);
  else animateOverlay(view, true);
  return { visible: overlayDesired };
}
function runtime() {
  if (reconnecting) throw new Error('The trainer connection is restarting. Wait before attaching.');
  if (bridge) return bridge;
  return startRuntime();
}
function startRuntime() {
  const executable = hostPath();
  if (!executable) throw new Error('The trainer runtime is missing. Build with scripts/publish.ps1.');
  const connection = new WorkerBridge(executable);
  bridge = connection;
  connection.on('event', event => {
    if (bridge !== connection || connection.closed) return;
    if (event.name === 'script.drawing') {
      if (!closing && activeId && event.data?.frame) drawingSurface().accept(event.data);
      else if (event.data?.frame === null) drawing?.accept(event.data);
      return; // Frames go only to the dedicated canvas, never the controls/history renderer.
    }
    if (event.name === 'script.state' && event.data?.running === false) drawing?.stopRun(event.data.runId);
    if (['session.exited', 'worker.disconnected', 'launcher.detached'].includes(event.name)) clearAttachment();
    send(event);
  });
  connection.on('disconnected', message => {
    if (bridge !== connection) return;
    clearAttachment(); send({ name: 'launcher.connection', data: { connected: false, message } });
  });
  connection.on('diagnostic', message => { if (bridge === connection) send({ name: 'launcher.diagnostic', data: message }); });
  return connection;
}
function trusted(event) {
  const view = [window, overlayWindow].find(view => view && !view.isDestroyed() && event.sender === view.webContents);
  if (!view || event.senderFrame !== view.webContents.mainFrame || event.senderFrame.url.split('?')[0] !== pathToFileURL(rendererFile).href) throw new Error('Untrusted launcher request.');
  return view;
}
function handle(name, validate, action) {
  ipcMain.handle('launcher:' + name, async (event, input) => {
    const view = trusted(event);
    const value = validate ? validate(input) : undefined;
    if (view === overlayWindow && (!['open', 'status', 'activate', 'disable', 'stopScript', 'keybind', 'keybindEditing', 'overlay', 'overlayShortcut', 'overlayMotionDone', 'showMain', 'overlayPreferences', 'setOverlayPreferences', 'image'].includes(name) || (value?.id && value.id !== overlayTrainerId))) throw new Error('This overlay only controls its attached trainer.');
    const menuAction = ['activate', 'disable', 'stopScript'].includes(name);
    // The same WebContents is reused for floating, desktop and internal menus.
    // A key delivered late must still belong to the opening that issued it.
    if (menuAction && (input?.menuRequest !== undefined || view === overlayWindow && internalMenu) &&
        (view !== overlayWindow || !gameMenu || !overlayDesired || input?.menuRequest !== overlayRequest))
      throw new Error('Return to the attached game to use its menu.');
    if (view === overlayWindow && gameMenu && menuAction) {
      const request = overlayRequest;
      const snapshot = await runtime().request('launcher.gameWindow');
      if (view !== overlayWindow || request !== overlayRequest || !gameMenu || !overlayDesired ||
          !overlayLockAvailable || !menuDisplayed(view) || !foregroundAttachment(snapshot))
        throw new Error('Return to the attached game to use its menu.');
    }
    return action ? action(value, event) : runtime().request('launcher.' + name, value);
  });
}
async function icon(file) {
  if (!file) return null;
  try {
    const info = await fs.promises.stat(file);
    const key = file + ':' + info.mtimeMs;
    if (iconCache.has(key)) return iconCache.get(key);
    if (info.size > 8 * 1024 * 1024 && !file.toLowerCase().endsWith('.exe')) return null;
    const image = file.toLowerCase().endsWith('.exe') ? await app.getFileIcon(file, { size: 'large' }) : nativeImage.createFromPath(file);
    const data = image.isEmpty() ? null : image.resize({ width: 128, height: 128, quality: 'best' }).toDataURL();
    if (iconCache.size > 200) iconCache.clear();
    iconCache.set(key, data); return data;
  } catch { return null; }
}
// Image packs are local caches built from the player's own game files (see image-pack.cjs).
const imagePackRoot = path.join(process.env.LOCALAPPDATA || app.getPath('appData'), 'TrainerStudio', 'image-packs');
const packImage = ({ pack, key }) => readPackImage(imagePackRoot, pack, key);
async function registerHotkeys(id) {
  controlShortcutsReady = false;
  releaseMenuKeys();
  globalShortcut.unregisterAll();
  const epoch = attachmentEpoch, version = ++shortcutVersion;
  const detail = withBindings(id, await runtime().request('launcher.open', { id }));
  if (epoch !== attachmentEpoch || version !== shortcutVersion) return;
  const status = await runtime().request('launcher.status');
  if (epoch !== attachmentEpoch || version !== shortcutVersion) return;
  if (!status.memory?.attached || status.trainerId !== id) { clearAttachment(); return; }
  activeId = id; activeDetail = detail;
  if (detail.keybindingError) { send({ name: 'launcher.error', data: detail.keybindingError + ' Hotkeys are paused; on-screen controls are available.' }); return; }
  if (keybindEditors.size) return;
  const overlayKey = detail.overlayShortcut.hotkey;
  if (overlayKey && !globalShortcut.register(overlayKey, async () => {
    if (activeId !== id || epoch !== attachmentEpoch || version !== shortcutVersion || keybindEditors.size) return;
    try { if (overlayDesired) hideOverlay(); else await showOverlay(id, 'shortcut'); }
    catch (error) { send({ name: 'launcher.error', data: error.message }); }
  })) send({ name: 'launcher.error', data: `Overlay shortcut ${overlayKey} is unavailable. Choose another shortcut beside Open overlay.` });
  for (const control of detail.controls) {
    if (!control.hotkey) continue;
    if (detail.buildMatches === false && !detail.compatibleControlIds?.includes(control.id)) continue;
    if ((status.bindings || detail.bindings || []).some(binding => binding.controlId === control.id && binding.success === false)) continue;
    const key = check.accelerator(control.hotkey);
    if (!key || !globalShortcut.register(key, async () => {
      if (activeId !== id || epoch !== attachmentEpoch || version !== shortcutVersion || keybindEditors.size) return;
      try { await runControl('activate', { id, controlId: control.id }); }
      catch (error) { send({ name: 'launcher.error', data: error.message }); }
    })) send({ name: 'launcher.error', data: `Hotkey ${control.hotkey} for ${control.name} is unavailable. Use its on-screen control.` });
  }
  controlShortcutsReady = true;
}
async function runControl(method, value) {
  const epoch = attachmentEpoch;
  const result = await runtime().request('launcher.' + method, value);
  if (result?.error || result?.success === false) throw new Error(result.error || result.message || 'The control could not be applied.');
  const control = activeDetail?.controls.find(control => control.id === value.controlId);
  if (epoch === attachmentEpoch && activeId === value.id && control && !['Script', 'ScriptToggle'].includes(control.kind))
    send({ name: 'launcher.feedback', data: { kind: 'success', message: `${control.name}: ${method === 'disable' || result?.enabled === false && ['Toggle', 'Watch'].includes(control.kind) ? 'turned off' : ['Toggle', 'Watch'].includes(control.kind) ? 'enabled' : 'applied'}.` } });
  return result;
}
handle('library', null, async () => {
  const library = await runtime().request('launcher.library');
  library.portable = portable;
  library.trainers = await Promise.all(library.trainers.map(async item => ({ ...item, icon: await icon(item.iconPath || item.executablePath) })));
  return library;
});
handle('open', check.selection, async value => withBindings(value.id, await runtime().request('launcher.open', value)));
handle('locateGame', check.selection, async value => {
  const trainer = await runtime().request('launcher.open', value);
  if (!trainer.canLocateGame || trainer.attached) throw new Error('Select a detached trainer to locate its game.');
  const name = path.basename(trainer.executablePath);
  const choice = await dialog.showOpenDialog(window, {
    title: 'Locate ' + name, properties: ['openFile'], filters: [{ name: 'Game executable', extensions: ['exe'] }],
    defaultPath: fs.existsSync(trainer.executablePath) ? trainer.executablePath : name
  });
  if (choice.canceled || !choice.filePaths.length) return false;
  await runtime().request('launcher.locate', { id: value.id, executablePath: choice.filePaths[0] });
  return true;
});
handle('drawingMode', check.drawingMode);
handle('overlayPreferences', null, () => overlaySettings());
handle('setOverlayPreferences', check.overlayPreferences, async value => {
  const updated = await preferenceStore().set(value);
  const before = overlaySettings();
  if (updated.revision < before.revision) return before;
  currentOverlayPreferences = updated;
  send({ name: 'launcher.overlayPreferences', data: updated });
  if (overlayWindow && !overlayWindow.isDestroyed()) {
    applyOverlayAppearance(overlayWindow);
    if (internalMenu && beforeInternalBounds && before.menuSize !== updated.menuSize) {
      sizeInternalMenu(overlayWindow);
      refreshInternalMenu?.();
    }
    if (!gameMenu && before.lockToGame !== updated.lockToGame) configureOverlayLock(overlayWindow, true);
  }
  return updated;
});
handle('launch', check.selection);
handle('hustleSession', check.selection);
handle('startHustleSession', check.hustleStart, value => runtime().request('launcher.startHustleSession', value, 150_000));
handle('attach', check.attachment, async value => {
  const result = await runtime().request('launcher.attach', value);
  await registerHotkeys(value.id); return result;
});
handle('activate', check.control, value => runControl('activate', value));
handle('disable', check.control, value => runControl('disable', value));
handle('keybind', value => {
  const selected = { ...check.selection(value), controlId: check.id(value?.controlId) };
  if (value.key !== null && (typeof value.key !== 'string' || value.key.length > 80)) throw new Error('Choose a valid keyboard shortcut.');
  return { ...selected, key: value.key };
}, value => writeShortcut(async () => {
  const detail = await runtime().request('launcher.open', { id: value.id });
  const control = detail.controls.find(control => control.id === value.controlId);
  if (!control) throw new Error('This control is no longer in the trainer.');
  const candidate = value.key === null ? control.hotkey : value.key;
  const key = candidate ? canonicalAccelerator(candidate) : null;
  if (key && key === bindingStore().getOverlayShortcut().hotkey) throw new Error(`${key} is assigned to Show / hide overlay. Choose another shortcut.`);
  if (key && !globalShortcut.isRegistered(key)) {
    if (!globalShortcut.register(key, () => {})) throw new Error(`Shortcut ${key} is already in use by another app. Choose a different shortcut.`);
    globalShortcut.unregister(key);
  }
  await bindingStore().set(value.id, value.controlId, value.key, detail.controls);
  if (activeId === value.id) await registerHotkeys(value.id);
  const updated = withBindings(value.id, await runtime().request('launcher.open', { id: value.id }));
  send({ name: 'launcher.keybindings', data: { trainerId: value.id, controls: updated.controls } });
  return updated;
}));
handle('overlayShortcut', value => {
  const selected = check.selection(value);
  if (value.key !== null && (typeof value.key !== 'string' || value.key.length > 80)) throw new Error('Choose a valid keyboard shortcut.');
  return { ...selected, key: value.key };
}, value => writeShortcut(async () => {
  const key = value.key === null ? DEFAULT_OVERLAY_HOTKEY : value.key === '' ? '' : canonicalAccelerator(value.key);
  if (key === null) throw new Error('Choose a valid keyboard shortcut.');
  const detail = await runtime().request('launcher.open', { id: value.id });
  const controls = bindingStore().effectiveControls(value.id, detail.controls);
  const conflict = [...controls, ...(activeId !== value.id ? activeDetail?.controls || [] : [])]
    .find(control => key && canonicalAccelerator(control.hotkey) === key);
  if (conflict) throw new Error(`${key} is already assigned to ${conflict.name || 'a trainer control'}. Choose another shortcut.`);
  if (key && !globalShortcut.isRegistered(key)) {
    if (!globalShortcut.register(key, () => {})) throw new Error(`Shortcut ${key} is already in use by another app. Choose a different shortcut.`);
    globalShortcut.unregister(key);
  }
  const updated = await bindingStore().setOverlayShortcut(value.key);
  if (activeId) await registerHotkeys(activeId);
  send({ name: 'launcher.overlayShortcut', data: updated });
  return updated;
}));
handle('keybindEditing', value => {
  if (typeof value?.editing !== 'boolean') throw new Error('Invalid shortcut editor state.');
  return value;
}, async (value, event) => {
  if (value.editing) {
    if (overlayWindow && event.sender === overlayWindow.webContents && (!overlayDesired || !overlayWindow.isVisible())) throw new Error('Show the overlay before changing its shortcut.');
    if (gameMenu && event.sender === overlayWindow?.webContents) throw new Error('Edit keyboard shortcuts in Launcher or the floating overlay.');
    releaseMenuKeys(); keybindEditors.add(event.sender); shortcutVersion++; globalShortcut.unregisterAll();
  }
  else await endKeybindEditing(event.sender);
  return { success: true };
});
handle('overlay', value => {
  if (typeof value?.visible !== 'boolean' || value.gameMenu !== undefined && typeof value.gameMenu !== 'boolean' ||
      value.internalMenu !== undefined && (typeof value.internalMenu !== 'boolean' || value.internalMenu && !value.gameMenu)) throw new Error('Invalid overlay state.');
  return { ...check.selection(value), visible: value.visible, mode: value.internalMenu ? 'internal' : value.gameMenu ? 'game' : 'floating' };
}, value => value.visible ? showOverlay(value.id, value.mode) : hideOverlay());
handle('overlayMotionDone', value => {
  if (!Number.isSafeInteger(value?.token) || value.token < 0 || typeof value.visible !== 'boolean') throw new Error('Invalid overlay animation.');
  return value;
}, (value, event) => {
  if (!overlayWindow || overlayWindow.isDestroyed() || event.sender !== overlayWindow.webContents) throw new Error('Only the overlay can complete its animation.');
  finishOverlayMotion(overlayWindow, value.token, value.visible);
  return { success: true };
});
handle('image', check.imageRequest, packImage);
handle('showMain', null, () => { if (window.isMinimized()) window.restore(); window.show(); window.focus(); return { success: true }; });
handle('status', null, async () => {
  const epoch = attachmentEpoch;
  const status = await runtime().request('launcher.status');
  if (epoch === attachmentEpoch && activeId && (!status.memory?.attached || status.trainerId !== activeId)) clearAttachment();
  return status;
});
handle('stopScript');
handle('reconnect', null, () => {
  if (reconnecting) return reconnecting;
  clearAttachment();
  reconnecting = (async () => {
    if (bridge) await bridge.close();
    if (closing) throw new Error('The launcher is closing.');
    bridge = null;
    const connection = startRuntime();
    const status = await connection.request('launcher.status');
    send({ name: 'launcher.connection', data: { connected: true } });
    return status;
  })().finally(() => { reconnecting = null; });
  return reconnecting;
});
handle('detach', null, async () => {
  clearAttachment();
  return runtime().request('launcher.detach');
});
handle('maker', value => value?.id ? check.selection(value) : {}, async value => {
  if (portable) throw new Error('Edit this build in the separate Trainer Maker application.');
  const executable = makerPath();
  if (!executable) throw new Error('The Electron Maker executable could not be located.');
  // Handoff releases freezes and process ownership before opening the authoring app.
  if (bridge && !bridge.closed) await bridge.request('launcher.detach');
  clearAttachment();
  await new Promise((resolve, reject) => {
    const args = [...(app.isPackaged ? [] : [__dirname]), '--maker', ...(value.id ? ['--profile', value.id] : [])];
    const child = spawn(executable, args, { detached: true, stdio: 'ignore', windowsHide: false });
    child.once('error', reject); child.once('spawn', () => { child.unref(); resolve(); });
  });
  return { success: true };
});
for (const name of ['minimize', 'maximize', 'close']) ipcMain.on('window:' + name, event => {
  const view = trusted(event);
  if (view === overlayWindow && followsGame()) {
    if (name === 'minimize') { hideOverlay(); return; }
    if (name === 'maximize') return;
  }
  if (name === 'minimize') view.minimize();
  else if (name === 'maximize') view.isMaximized() ? view.unmaximize() : view.maximize();
  else view.close();
});

if (!app.requestSingleInstanceLock(portable ? { portableBuildId: process.env.TRAINER_STUDIO_BUILD_ID } : undefined)) app.quit();
else {
  app.on('second-instance', (_event, _argv, _directory, additionalData) => {
    if (window) { if (window.isMinimized()) window.restore(); window.show(); window.focus(); }
    if (portable && additionalData?.portableBuildId && additionalData.portableBuildId !== process.env.TRAINER_STUDIO_BUILD_ID)
      send({ name: 'launcher.notice', data: { message: 'A different build of this trainer was opened. Close this Trainer Launcher, then open the newer EXE to use its updated games and files.' } });
  });
  app.whenReady().then(async () => {
    app.setAppUserModelId('TrainerStudio.Launcher');
    const area = screen.getDisplayNearestPoint(screen.getCursorScreenPoint()).workArea;
    const width = Math.min(1440, area.width), height = Math.min(900, area.height);
    window = new BrowserWindow({ width, height, minWidth: Math.min(760, area.width), minHeight: Math.min(580, area.height),
      x: area.x + Math.floor((area.width - width) / 2), y: area.y + Math.floor((area.height - height) / 2),
      title: 'Trainer Launcher', frame: false, backgroundColor: '#1c1c1c', show: false,
      webPreferences: { preload: path.join(__dirname, 'preload.cjs'), contextIsolation: true, nodeIntegration: false, sandbox: true, webSecurity: true }
    });
    secureWindow(window);
    window.webContents.on('render-process-gone', () => { keybindEditors.delete(window.webContents); if (bridge && !bridge.closed) void bridge.request('launcher.detach').catch(() => {}); clearAttachment(); });
    window.once('ready-to-show', () => window.show());
    window.on('close', event => {
      if (quitReady) return;
      event.preventDefault();
      if (closing) return;
      closing = true; globalShortcut.unregisterAll(); closeOverlay(); drawing?.dispose();
      void (async () => {
        try { if (bridge) await bridge.close(); }
        catch (error) { send({ name: 'launcher.error', data: error.message }); }
        finally { quitReady = true; app.quit(); }
      })();
    });
    await window.loadFile(path.join(__dirname, 'renderer', 'index.html'));
  });
  app.on('window-all-closed', () => app.quit());
  app.on('will-quit', () => drawing?.dispose());
}
