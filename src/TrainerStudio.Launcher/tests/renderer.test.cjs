'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const id = '8b778e4a-8173-4be1-94ed-29b365b7909e';
const controlId = '72b09079-91fd-42d7-a078-0ff038cf421b';
const settle = () => new Promise(resolve => setImmediate(resolve));
async function setup(options = {}) {
  const dom = new JSDOM(fs.readFileSync(path.join(__dirname, '../renderer/index.html'), 'utf8'), { runScripts: 'outside-only', url: 'file:///test/index.html' + (options.overlay ? `?overlay=1&trainer=${id}` : '') });
  // JSDOM does not provide the native dialog lifecycle. Preserve open/close and
  // close events so these checks exercise the renderer's actual event handlers.
  dom.window.HTMLDialogElement.prototype.showModal = function () { this.open = true; };
  dom.window.HTMLDialogElement.prototype.close = function (result = '') {
    if (!this.open) return;
    this.open = false; this.returnValue = result; this.dispatchEvent(new dom.window.Event('close'));
  };
  const state = { trainers: [{ id, name: 'Fixture trainer', controlCount: 1, publishedAt: '2026-10-25T10:00:00Z', running: [{ processId: 123, startTimeUtcTicks: '639285698118342513' }] }],
    controls: options.controls || [{ id: controlId, name: 'Freeze fixture', kind: 'Toggle', hotkey: 'Ctrl+F1', defaultHotkey: 'Ctrl+F1', value: '25' }], published: true, buildMatches: true, compatibleControlIds: [], runtime: options.overlay ? { trainerId: id, memory: { attached: true, processId: 123 }, controls: [] } : {}, calls: [], listener: null, poll: null, connectionFailed: false, statusHook: null, libraryHook: null, reconnectError: null,
    libraryRequests: 0, statusRequests: 0, opened: [], keybindEdits: [], keybindSaves: [], keybindError: null, overlayRequests: [], mainRequests: 0,
    overlayShortcut: { hotkey: 'Control+Shift+Space', defaultHotkey: 'Control+Shift+Space', customHotkey: false }, overlayShortcutSaves: [], motionDone: [], animations: [],
    overlayPreferences: options.overlayPreferences || { appearance: 'glass', lockToGame: false, revision: 0 }, overlayPreferenceSaves: [], overlayPreferenceError: null,
    overlayPreferenceReadHook: options.overlayPreferenceReadHook, overlayPreferenceSaveHook: null };
  dom.window.matchMedia = () => ({ matches: Boolean(options.reducedMotion) });
  if (options.animations) dom.window.HTMLElement.prototype.animate = function (frames, timing) {
    let finish, cancel;
    const finished = new Promise((resolve, reject) => { finish = resolve; cancel = () => reject(new Error('Animation cancelled')); });
    const animation = { frames, timing, finished, finish, cancel, cancelled: false };
    animation.cancel = () => { animation.cancelled = true; cancel(); };
    state.animations.push(animation);
    return animation;
  };
  const detach = async () => { state.calls.push('detach'); state.runtime = {}; state.listener({ name: 'launcher.detached', data: {} }); };
  dom.window.trainer = {
    library: async () => { state.libraryRequests++; return state.libraryHook ? state.libraryHook() : ({ trainers: structuredClone(state.trainers) }); },
    open: async selectedId => {
      state.opened.push(selectedId);
      const trainer = state.trainers.find(item => item.id === selectedId);
      if (!trainer) throw new Error('This game is no longer available.');
      return { id: selectedId, name: trainer.name, controls: structuredClone(state.controls), matches: trainer.running, buildMatches: state.buildMatches, published: state.published, usesHustleSession: Boolean(options.hustle), compatibleControlIds: [...state.compatibleControlIds], canAttachAfterUpdate: state.compatibleControlIds.length > 0, canLocateGame: Boolean(options.canLocateGame), executablePath: state.gamePath, overlayShortcut: structuredClone(state.overlayShortcut) };
    },
    status: async () => { state.statusRequests++; if (state.statusHook) return state.statusHook(); if (state.connectionFailed) throw new Error('Fixture connection ended'); return structuredClone(state.runtime); },
    reconnect: async () => {
      state.calls.push('reconnect');
      if (state.reconnectError) throw new Error(state.reconnectError);
      state.connectionFailed = false; state.runtime = {};
      state.listener({ name: 'launcher.connection', data: { connected: true } });
    },
    attach: async value => { state.calls.push(value); state.runtime = { trainerId: id, memory: { attached: true, processId: options.hustle ? value.processId : 123 }, controls: [] }; },
    hustleSession: async () => structuredClone(options.hustle?.current),
    startHustleSession: async value => { state.calls.push({ start: value }); options.hustle.current = options.hustle.ready; return structuredClone(options.hustle.ready); },
    detach, activate: async value => { state.calls.push(value); state.runtime.controls = [{ controlId: value.controlId, enabled: true }]; },
    disable: async value => { state.calls.push(value); state.runtime.controls = []; },
    launch: async () => { state.calls.push('launch'); }, maker: async value => { state.calls.push({ maker: value }); }, stopScript: async () => {},
    keybindEditing: async editing => { state.keybindEdits.push(editing); },
    setKeybind: async request => {
      state.keybindSaves.push(structuredClone(request));
      if (state.keybindError) throw new Error(state.keybindError);
      const control = state.controls.find(item => item.id === request.controlId);
      if (!control) throw new Error('Control no longer exists.');
      const defaultHotkey = control.defaultHotkey ?? control.hotkey ?? '';
      Object.assign(control, { defaultHotkey, hotkey: request.key === null ? defaultHotkey : request.key, customHotkey: request.key !== null });
      return { controls: structuredClone(state.controls) };
    },
    overlay: async (trainerId, visible, gameMenu, internalMenu) => {
      state.overlayRequests.push({ trainerId, visible, ...(gameMenu && { gameMenu, internalMenu }) }); return { visible };
    },
    setOverlayShortcut: async request => {
      state.overlayShortcutSaves.push(structuredClone(request));
      if (state.keybindError) throw new Error(state.keybindError);
      state.overlayShortcut = { ...state.overlayShortcut, hotkey: request.key === null ? state.overlayShortcut.defaultHotkey : request.key, customHotkey: request.key !== null };
      return structuredClone(state.overlayShortcut);
    },
    overlayMotionDone: async request => { state.motionDone.push(structuredClone(request)); },
    getOverlayPreferences: async () => state.overlayPreferenceReadHook ? state.overlayPreferenceReadHook() : structuredClone(state.overlayPreferences),
    setOverlayPreferences: async request => {
      state.overlayPreferenceSaves.push(structuredClone(request));
      if (state.overlayPreferenceError) throw new Error(state.overlayPreferenceError);
      if (state.overlayPreferenceSaveHook) return state.overlayPreferenceSaveHook(request);
      state.overlayPreferences = { ...state.overlayPreferences, ...request, revision: state.overlayPreferences.revision + 1 };
      state.listener({ name: 'launcher.overlayPreferences', data: structuredClone(state.overlayPreferences) });
      return structuredClone(state.overlayPreferences);
    },
    showMain: async () => { state.mainRequests++; },
    onEvent: callback => { state.listener = callback; }, minimize() {}, maximize() {}, close() {}
  };
  dom.window.setInterval = callback => { state.poll = callback; };
  for (const module of ['../shared/electui-materials.js', '../shared/drawing-settings.js', '../shared/hustle-session.js', 'notifications.js', 'search.js', 'overlay-styles.js']) dom.window.eval(fs.readFileSync(path.join(__dirname, '../renderer', module), 'utf8'));
  dom.window.eval(fs.readFileSync(path.join(__dirname, '../renderer/renderer.js'), 'utf8'));
  await settle(); await settle();
  return { dom, state, document: dom.window.document,
    click: async selector => { dom.window.document.querySelector(selector).click(); await settle(); await settle(); },
    chooseStyle: async appearance => {
      const select = dom.window.document.querySelector('#overlay-style'); select.value = appearance;
      select.dispatchEvent(new dom.window.Event('change', { bubbles: true })); await settle(); await settle();
    }
  };
}
test('HUSTLE restart asks first and attaches only to the newly verified game identity', async t => {
  const old = { state: 'unmanaged', processId: 123, startTimeUtcTicks: '639284523103285211', message: 'The game was launched without the trainer session.' };
  const ready = { state: 'ready', processId: 456, startTimeUtcTicks: '639284523103285999' };
  const h = await setup({ hustle: { current: old, ready } }); t.after(() => h.dom.window.close());
  await h.click('.game-card');
  assert.equal(h.document.querySelector('#launch').textContent, 'Restart HUSTLE and attach');
  assert.equal(h.document.querySelector('#attach').hidden, true);
  assert.match(h.document.querySelector('#hustle-session-note').textContent, /without the trainer session/);
  await h.click('#launch');
  assert.match(h.document.querySelector('#hustle-restart-dialog').textContent, /PID 123.*Save your progress/);
  await h.click('#hustle-restart-dialog button:first-child');
  assert.equal(h.state.calls.length, 0);
  await h.click('#launch'); await h.click('#hustle-restart-dialog button:last-child');
  assert.deepEqual(JSON.parse(JSON.stringify(h.state.calls)), [
    { start: { id, processId: old.processId, startTimeUtcTicks: old.startTimeUtcTicks, closeExisting: true } },
    { id, processId: ready.processId, startTimeUtcTicks: ready.startTimeUtcTicks }
  ]);
  assert.match(h.document.querySelector('#detail-status').textContent, /attached.*456/);
});

test('HUSTLE waits for an existing companion, launches a stopped session and directly attaches a ready one', async t => {
  for (const initial of ['starting', 'stopped', 'ready', 'multiple']) {
    const ready = { state: 'ready', processId: 888, startTimeUtcTicks: '639284523103285999' };
    const h = await setup({ hustle: { current: initial === 'ready' ? ready : { state: initial }, ready } }); t.after(() => h.dom.window.close());
    await h.click('.game-card'); await h.click('#launch');
    assert.equal(h.document.querySelector('#hustle-restart-dialog'), null);
    assert.equal(h.state.calls.filter(c => c.start).length, ['starting','stopped'].includes(initial) ? 1 : 0);
    assert.ok(h.state.calls.filter(c => c.start).every(c => Object.keys(c.start).join() === 'id'));
    assert.equal(h.state.calls.filter(c => c.processId === ready.processId).length, initial === 'multiple' ? 0 : 1);
  }
});

test('Locate game uses the selected trainer and refreshes its verified game path', async t => {
  const h = await setup({ canLocateGame: true }); t.after(() => h.dom.window.close());
  h.state.gamePath = 'C:\\old\\Game.exe';
  h.state.buildMatches = false;
  await h.click('.game-card');
  const locate = h.document.getElementById('locate-game');
  assert.equal(locate.hidden, false);
  assert.equal(locate.title, h.state.gamePath);
  assert.match(h.document.getElementById('build-warning').textContent, /Locate game/);
  h.dom.window.trainer.locateGame = async selected => {
    assert.equal(selected, id);
    h.state.gamePath = 'D:\\Steam library\\Game.exe';
    h.state.buildMatches = true;
    return true;
  };
  await h.click('#locate-game');
  assert.equal(locate.title, h.state.gamePath);
  const normal = await setup(); t.after(() => normal.dom.window.close());
  await normal.click('.game-card');
  assert.equal(normal.document.getElementById('locate-game').hidden, true);
});
test('Draw settings follow the attached session and keep a newer backend event over a delayed read', async t => {
  const h = await setup(); t.after(() => h.dom.window.close());
  await h.click('.game-card');
  const panel = h.document.getElementById('drawing-settings'), select = h.document.getElementById('drawing-mode');
  const status = h.document.getElementById('drawing-status'), sessionId = '55111111-1111-4111-8111-111111111111';
  assert.equal(panel.hidden, true);
  const received = [];
  let finishRead;
  h.dom.window.trainer.drawingMode = input => {
    received.push(structuredClone(input));
    if (input.mode === undefined) return new Promise(resolve => { finishRead = resolve; });
    if (input.mode === 'internal') return Promise.resolve({ sessionId, processId: 123, mode: 'internal', backend: 'waiting', message: 'Waiting for a DirectX 12 frame.' });
    return Promise.resolve({ sessionId, processId: 123, mode: input.mode, backend: 'desktop', message: 'Using the desktop overlay.' });
  };
  h.state.runtime = { trainerId: id, memory: { attached: true, processId: 123, sessionId }, controls: [] };
  h.state.poll(); await settle(); await settle();
  assert.equal(panel.hidden, false);
  assert.deepEqual(received, [{ id, sessionId }]);
  h.state.listener({ name: 'script.drawingStatus', data: { sessionId, processId: 123, mode: 'auto', backend: 'directx12', message: 'Drawing inside DirectX 12.' } });
  finishRead({ sessionId, processId: 123, mode: 'auto', backend: 'idle', message: '' }); await settle();
  assert.equal(status.textContent, 'Drawing inside DirectX 12.');
  select.value = 'desktop'; select.dispatchEvent(new h.dom.window.Event('change')); await settle();
  assert.deepEqual(received.at(-1), { id, sessionId, mode: 'desktop' });
  assert.equal(select.value, 'desktop'); assert.equal(status.textContent, 'Using the desktop overlay.');
  select.value = 'internal'; select.dispatchEvent(new h.dom.window.Event('change')); await settle();
  assert.deepEqual(received.at(-1), { id, sessionId, mode: 'internal' });
  assert.equal(select.value, 'internal'); assert.equal(status.textContent, 'Waiting for a DirectX 12 frame.');
  await h.click('#detach');
  h.state.listener({ name: 'script.drawingStatus', data: { sessionId, processId: 123, mode: 'desktop', backend: 'desktop', message: 'stale' } });
  assert.equal(panel.hidden, true); assert.equal(status.hidden, true);
});

test('the accessible style dropdown defaults to Glass and saves without activating a trainer', async () => {
  const h = await setup();
  try {
    await h.click('.game-card');
    const select = h.document.querySelector('#overlay-style');
    assert.equal(select.tagName, 'SELECT'); assert.equal(select.labels[0].textContent.includes('Overlay style'), true);
    assert.equal(select.value, 'glass'); assert.equal(select.disabled, false);
    assert.deepEqual([...select.options].map(option => [option.value, option.textContent]), [
      ['glass', 'Glass'], ['solid', 'Solid'], ['midnight', 'Aurora'], ['forest', 'Frost'], ['terminal', 'Hologram'], ['compact', 'Dock'],
      ['pearl', 'Pearl glass'], ['porcelain', 'Porcelain'], ['dark', 'Launcher dark'], ['light', 'Light'], ['instrument', 'Instrument'],
      ['aqua_flow', 'Aqua Flow'], ['frosted_quartz', 'Frosted Quartz'], ['liquid_chrome', 'Liquid Chrome'],
      ['molten_amber', 'Molten Amber'], ['gel_drop', 'Gel Drop'], ['bioluminescence', 'Bioluminescence'], ['soap_film', 'Soap Film'],
      ['lumen', 'Lumen'], ['tracer', 'Tracer'], ['blueprint', 'Blueprint'], ['halftone', 'Halftone'], ['contour', 'Contour']
    ]);
    await h.chooseStyle('solid');
    assert.deepEqual(h.state.overlayPreferenceSaves, [{ appearance: 'solid' }]);
    assert.equal(select.value, 'solid');
    assert.equal(h.document.body.classList.contains('overlay-solid'), false);
    await h.chooseStyle('glass');
    assert.equal(h.state.overlayPreferences.appearance, 'glass');
    assert.deepEqual(h.state.calls, []); assert.deepEqual(h.state.overlayRequests, []);
  } finally { h.dom.window.close(); }
});

test('game menu keyboard actions use the displayed row, inputs and disabled state across mode changes', async () => {
  const second = 'd5678b7f-69f3-49aa-8e56-95b8110f7e8a';
  const h = await setup({ overlay: true, controls: [{ id: controlId, name: 'Action', kind: 'Button' },
    { id: second, name: 'Choose item', kind: 'ScriptToggle', parameters: [
      { key: 'item', label: 'Item', kind: 'Choice', valueKind: 'Int64', defaultValue: '9007199254740993', choices: [
        { label: 'First', value: '9007199254740993' }, { label: 'Second', value: '9007199254740995' }] },
      { key: 'rate', label: 'Fire rate', kind: 'Number', valueKind: 'Int32', defaultValue: '100', useSlider: true, minimum: '25', maximum: '500', step: '25' },
      { key: 'name', label: 'Name', kind: 'Text', defaultValue: 'original' }
    ] }] });
  try {
    const key = action => h.state.listener({ name: 'launcher.gameMenuKey', data: action, menuRequest: 41 });
    const textField = h.document.querySelector('.script-input input[type="text"]');
    textField.value = 'prepared in the floating overlay';
    h.state.listener({ name: 'launcher.gameMenuMode', data: true });
    assert.equal(textField.disabled, true); assert.equal(h.document.querySelector('#game-menu-help').hidden, false);
    h.state.listener({ name: 'launcher.gameMenuMode', data: 'internal' });
    assert.equal(h.document.body.classList.contains('internal-menu'), true);
    key('next');
    assert.equal(h.document.querySelector('.game-menu-selected h3').textContent, 'Choose item');
    key('increase'); key('field'); key('increase');
    assert.equal(h.document.querySelector('.game-menu-field input').value, '125');
    key('off'); await settle(); await settle();
    const activation = h.state.calls.at(-1);
    assert.equal(activation.controlId, second);
    assert.equal(activation.menuRequest, 41);
    assert.equal(activation.enabled, false);
    assert.deepEqual({ ...activation.inputs }, { item: '9007199254740995', rate: '125', name: 'prepared in the floating overlay' });
    h.state.runtime.memory.writesPaused = true; await h.state.poll(); await settle();
    const count = h.state.calls.length;
    key('activate'); await settle();
    assert.equal(h.state.calls.length, count);
    h.state.runtime.memory.writesPaused = false; await h.state.poll(); await settle();
    h.state.listener({ name: 'launcher.gameMenuMode', data: false });
    assert.equal(textField.disabled, false); assert.equal(textField.value, 'prepared in the floating overlay');
    assert.equal(h.document.body.classList.contains('internal-menu'), false);
    assert.equal(h.document.querySelector('#game-menu-help').hidden, true);
    key('activate'); await settle();
    assert.equal(h.state.calls.length, count);
  } finally { h.dom.window.close(); }
});

test('overlay restores persisted Solid and game-lock preferences and can switch back to Glass', async () => {
  const h = await setup({ overlay: true, overlayPreferences: { appearance: 'solid', lockToGame: true, revision: 8 } });
  try {
    assert.equal(h.document.body.classList.contains('overlay-solid'), true);
    assert.equal(h.document.body.classList.contains('overlay-locked'), true);
    assert.equal(h.document.querySelector('#overlay-lock-to-game').checked, true);
    await h.chooseStyle('glass');
    assert.equal(h.document.body.classList.contains('overlay-solid'), false);
    assert.equal(h.document.body.classList.contains('overlay-locked'), true);
    assert.equal(h.state.overlayPreferences.lockToGame, true);
    assert.deepEqual(h.state.calls, []);
  } finally { h.dom.window.close(); }
});

test('changing internal menu size saves the preference without activating a trainer control', async () => {
  const h = await setup();
  try {
    const size = h.document.querySelector('#internal-menu-size');
    assert.equal(size.value, 'wide');
    size.value = 'standard';
    size.dispatchEvent(new h.dom.window.Event('change'));
    await settle();
    assert.equal(h.state.overlayPreferences.menuSize, 'standard');
    assert.deepEqual(h.state.calls, []);
  } finally { h.dom.window.close(); }
});
test('Solid renders an opaque whole-client background and removes CSS blur', async () => {
  const h = await setup({ overlay: true });
  try {
    for (const file of ['style.css', 'overlay.css']) {
      const style = h.document.createElement('style'); style.textContent = fs.readFileSync(path.join(__dirname, '../renderer', file), 'utf8'); h.document.head.append(style);
    }
    await h.chooseStyle('solid');
    const body = h.dom.window.getComputedStyle(h.document.body);
    assert.equal(body.backgroundColor, 'rgb(38, 50, 68)');
    assert.equal(body.margin, '0px');
    assert.equal(h.dom.window.getComputedStyle(h.document.documentElement).backgroundColor, 'rgb(38, 50, 68)');
    assert.equal(h.dom.window.getComputedStyle(h.document.querySelector('dialog')).getPropertyValue('backdrop-filter'), 'none');
    await h.chooseStyle('glass');
    assert.equal(h.document.body.classList.contains('overlay-solid'), false);
    assert.notEqual(h.dom.window.getComputedStyle(h.document.body).margin, '0px');
  } finally { h.dom.window.close(); }
});

test('material styles restore as translucent panels and keep live controls in place', async () => {
  const styles = require('../renderer/overlay-styles.js');
  const h = await setup({ overlay: true, overlayPreferences: { appearance: 'midnight', lockToGame: true, revision: 8 } });
  try {
    for (const file of ['style.css', 'overlay.css']) {
      const style = h.document.createElement('style'); style.textContent = fs.readFileSync(path.join(__dirname, '../renderer', file), 'utf8'); h.document.head.append(style);
    }
    const control = h.document.querySelector('.control-row'), search = h.document.querySelector('#control-search');
    search.value = 'Freeze'; search.dispatchEvent(new h.dom.window.Event('input'));
    assert.equal(h.document.querySelector('#overlay-style').value, 'midnight');
    assert.equal(h.document.body.classList.contains('overlay-midnight'), true);
    for (const style of styles.filter(style => ['midnight', 'forest', 'terminal', 'compact'].includes(style.id))) {
      await h.chooseStyle(style.id);
      assert.equal(style.nativeGlass, true);
      assert.equal(h.dom.window.getComputedStyle(h.document.documentElement).backgroundColor, 'rgba(0, 0, 0, 0)');
      assert.notEqual(h.dom.window.getComputedStyle(h.document.body).margin, '0px');
      assert.equal(h.dom.window.getComputedStyle(h.document.querySelector('dialog')).getPropertyValue('backdrop-filter'), 'blur(28px)');
      assert.deepEqual(styles.filter(candidate => h.document.body.classList.contains('overlay-' + candidate.id)).map(candidate => candidate.id), [style.id]);
      assert.equal(h.document.body.classList.contains('overlay-opaque'), false);
      assert.equal(h.document.body.classList.contains('overlay-material'), true);
      assert.equal(h.document.body.classList.contains('overlay-locked'), true);
      assert.equal(h.document.querySelector('#overlay-style-description').textContent, style.description);
      assert.equal(h.document.querySelector('.control-row'), control); assert.equal(search.value, 'Freeze');
    }
    assert.equal(h.dom.window.getComputedStyle(control).minHeight, '66px');
    assert.equal(h.dom.window.getComputedStyle(control.querySelector('.keybind-button')).gridRow, '1');
    await h.chooseStyle('glass');
    assert.equal(h.document.body.classList.contains('overlay-opaque'), false);
    assert.equal(h.document.body.classList.contains('overlay-material'), false);
    assert.equal(h.dom.window.getComputedStyle(control).minHeight, '86px');
    assert.deepEqual(h.state.calls, []);
  } finally { h.dom.window.close(); }
});

test('style broadcasts keep the main and pop-out dropdowns synchronized without firing trainer actions', async () => {
  const main = await setup(), overlay = await setup({ overlay: true });
  try {
    await main.click('.game-card');
    for (const [index, appearance] of ['forest', 'terminal', 'compact', 'pearl', 'porcelain', 'instrument', 'aqua_flow', 'light', 'glass'].entries()) {
      for (const h of [main, overlay])
        h.state.listener({ name: 'launcher.overlayPreferences', data: { appearance, lockToGame: true, revision: index + 1 } });
      assert.equal(main.document.querySelector('#overlay-style').value, appearance);
      assert.equal(overlay.document.querySelector('#overlay-style').value, appearance);
      assert.equal(main.document.body.classList.contains('overlay-' + appearance), false);
      assert.equal(main.document.body.dataset.overlayMaterial, undefined);
      assert.equal(overlay.document.body.classList.contains('overlay-' + appearance), true);
    }
    assert.deepEqual(main.state.overlayPreferenceSaves, []); assert.deepEqual(overlay.state.overlayPreferenceSaves, []);
    assert.deepEqual(main.state.calls, []); assert.deepEqual(overlay.state.calls, []);
  } finally { main.dom.window.close(); overlay.dom.window.close(); }
});

test('ElectUI materials switch between pearl glass and opaque surfaces without rebuilding live controls', async () => {
  const h = await setup({ overlay: true, overlayPreferences: { appearance: 'pearl', lockToGame: true, revision: 4 } });
  try {
    for (const file of ['style.css', 'notifications.css', 'overlay.css']) {
      const style = h.document.createElement('style'); style.textContent = fs.readFileSync(path.join(__dirname, '../renderer', file), 'utf8'); h.document.head.append(style);
    }
    const row = h.document.querySelector('.control-row'), search = h.document.querySelector('#control-search');
    search.value = 'Freeze'; search.dispatchEvent(new h.dom.window.Event('input'));
    assert.equal(h.document.querySelector('#overlay-style').value, 'pearl');
    const styles = require('../renderer/overlay-styles.js');
    for (const [appearance, opaque, scheme, background] of [
      ['pearl', false, 'light', 'rgba(0, 0, 0, 0)'],
      ['porcelain', true, 'light', 'rgb(240, 237, 230)'],
      ['instrument', true, 'dark', 'rgb(31, 33, 36)']
    ]) {
      await h.chooseStyle(appearance);
      assert.equal(h.document.body.classList.contains('overlay-opaque'), opaque);
      assert.equal(h.document.body.classList.contains('overlay-material'), true);
      assert.equal(h.document.body.classList.contains('overlay-locked'), true);
      assert.deepEqual(styles.filter(style => h.document.body.classList.contains('overlay-' + style.id)).map(style => style.id), [appearance]);
      const computed = h.dom.window.getComputedStyle(h.document.body);
      assert.equal(computed.getPropertyValue('color-scheme'), scheme);
      assert.equal(computed.margin === '0px', opaque);
      assert.equal(h.dom.window.getComputedStyle(h.document.documentElement).backgroundColor, background);
      assert.equal(h.dom.window.getComputedStyle(h.document.querySelector('dialog')).getPropertyValue('backdrop-filter'), 'none');
      assert.equal(h.document.querySelector('.control-row'), row);
      assert.equal(search.value, 'Freeze');
    }
    await h.chooseStyle('glass');
    assert.equal(h.document.body.classList.contains('overlay-opaque'), false);
    assert.equal(h.document.body.classList.contains('overlay-material'), false);
    assert.equal(h.dom.window.getComputedStyle(h.document.querySelector('dialog')).getPropertyValue('backdrop-filter'), 'blur(28px)');
    assert.deepEqual(h.state.calls, []);
  } finally { h.dom.window.close(); }
});

test('ElectUI overlays apply the shared material palette, preserve focus and clear it on return to Glass', async () => {
  const h = await setup({ overlay: true, overlayPreferences: { appearance: 'aqua_flow', lockToGame: true, revision: 4 } });
  try {
    for (const file of ['style.css', 'overlay.css', '../shared/electui-materials.css']) {
      const sheet = h.document.createElement('style');
      sheet.textContent = fs.readFileSync(path.join(__dirname, '../renderer', file), 'utf8');
      h.document.head.append(sheet);
    }
    const body = h.document.body, row = h.document.querySelector('.control-row'), search = h.document.querySelector('#control-search');
    const styles = require('../renderer/overlay-styles.js');
    assert.equal(body.dataset.overlayMaterial, 'aqua_flow');
    search.focus();
    for (const style of styles.filter(style => style.family && !['pearl', 'porcelain', 'instrument'].includes(style.id))) {
      await h.chooseStyle(style.id);
      assert.equal(body.dataset.overlayMaterial, style.id);
      assert.equal(body.classList.contains('overlay-opaque'), !style.nativeGlass);
      assert.equal(body.classList.contains('overlay-locked'), true);
      assert.equal(h.document.querySelector('#overlay-style-description').textContent, style.description);
      assert.equal(h.dom.window.getComputedStyle(body).getPropertyValue('--material-background').trim().toLowerCase(), style.background.toLowerCase());
      assert.equal(h.document.querySelector('.control-row'), row);
      assert.equal(h.document.activeElement, search);
    }
    await h.chooseStyle('glass');
    assert.equal(body.dataset.overlayMaterial, undefined);
    assert.equal(h.dom.window.getComputedStyle(body).getPropertyValue('--material-background'), '');
    assert.deepEqual(h.state.calls, []);
  } finally { h.dom.window.close(); }
});

test('style and lock broadcasts update both controls even after the trainer connection ends', async () => {
  const h = await setup({ overlay: true });
  try {
    h.state.listener({ name: 'launcher.connection', data: { connected: false, message: 'Fixture disconnected' } });
    h.state.listener({ name: 'launcher.overlayPreferences', data: { appearance: 'solid', lockToGame: true, revision: 1 } });
    assert.equal(h.document.body.classList.contains('overlay-solid'), true);
    assert.equal(h.document.querySelector('#overlay-style').value, 'solid');
    assert.equal(h.document.querySelector('#overlay-lock-to-game').checked, true);
    h.state.listener({ name: 'launcher.overlayLockState', data: { locked: true, available: false, reason: 'Waiting for the attached game window' } });
    assert.match(h.document.querySelector('#overlay-preferences-status').textContent, /Waiting for/);
    h.state.listener({ name: 'launcher.overlayLockState', data: { locked: true, available: true, reason: '<img src=x> Following the game window' } });
    assert.equal(h.document.querySelector('#overlay-preferences-status img'), null);
    assert.match(h.document.querySelector('#overlay-preferences-status').textContent, /Following the game window/);
    h.state.listener({ name: 'launcher.overlayPreferences', data: { appearance: 'glass', lockToGame: false, revision: 2 } });
    assert.equal(h.document.querySelector('#overlay-preferences-status').textContent, '');
    assert.equal(h.document.body.classList.contains('overlay-locked'), false);
  } finally { h.dom.window.close(); }
});

test('failed style or lock saves retain the previous preference and keep controls usable', async () => {
  const h = await setup({ overlay: true });
  try {
    h.state.overlayPreferenceError = 'Settings file is read-only';
    await h.chooseStyle('solid');
    assert.equal(h.document.body.classList.contains('overlay-solid'), false);
    assert.equal(h.document.querySelector('#overlay-style').value, 'glass');
    const lock = h.document.querySelector('#overlay-lock-to-game'); lock.checked = true; lock.dispatchEvent(new h.dom.window.Event('change'));
    await settle(); await settle();
    assert.equal(lock.checked, false); assert.equal(lock.disabled, false);
    assert.match(h.document.querySelector('#overlay-preferences-status').textContent, /read-only/);
    h.state.overlayPreferenceError = null; await h.chooseStyle('solid');
    assert.equal(h.document.body.classList.contains('overlay-solid'), true);
    assert.equal(h.document.querySelector('#overlay-preferences-status').textContent, '');
  } finally { h.dom.window.close(); }
});

test('pending preference saves do not optimistically change the window and stale replies cannot undo a newer broadcast', async () => {
  const h = await setup({ overlay: true });
  try {
    let complete;
    h.state.overlayPreferenceSaveHook = () => new Promise(resolve => { complete = resolve; });
    await h.chooseStyle('solid');
    assert.equal(h.document.body.classList.contains('overlay-solid'), false);
    assert.equal(h.document.querySelector('#overlay-style').disabled, true);
    assert.equal(h.document.querySelector('#overlay-style').value, 'glass');
    assert.equal(h.document.querySelector('#overlay-lock-to-game').disabled, true);
    h.state.listener({ name: 'launcher.overlayPreferences', data: { appearance: 'glass', lockToGame: true, revision: 4 } });
    complete({ appearance: 'solid', lockToGame: false, revision: 1 }); await settle(); await settle();
    assert.equal(h.document.body.classList.contains('overlay-solid'), false);
    assert.equal(h.document.body.classList.contains('overlay-locked'), true);
    assert.equal(h.document.querySelector('#overlay-style').disabled, false);
    assert.equal(h.state.overlayPreferenceSaves.length, 1);
  } finally { h.dom.window.close(); }
});

test('a delayed initial preference load cannot overwrite the newer shared state', async () => {
  let complete;
  const pending = new Promise(resolve => { complete = resolve; });
  const h = await setup({ overlay: true, overlayPreferenceReadHook: () => pending });
  try {
    assert.equal(h.document.querySelector('#overlay-style').disabled, true);
    h.state.listener({ name: 'launcher.overlayPreferences', data: { appearance: 'solid', lockToGame: true, revision: 2 } });
    complete({ appearance: 'glass', lockToGame: false, revision: 0 }); await settle(); await settle();
    assert.equal(h.document.body.classList.contains('overlay-solid'), true);
    assert.equal(h.document.querySelector('#overlay-lock-to-game').checked, true);
    assert.equal(h.document.querySelector('#overlay-style').disabled, false);
  } finally { h.dom.window.close(); }
});

test('malformed overlay state cannot change style or lock controls', async () => {
  const h = await setup({ overlay: true });
  try {
    for (const data of [{ appearance: 'other', lockToGame: true, revision: 1 }, { appearance: 'solid', lockToGame: 'true', revision: 1 }, { appearance: 'solid', lockToGame: true, revision: -1 }])
      h.state.listener({ name: 'launcher.overlayPreferences', data });
    assert.equal(h.document.body.classList.contains('overlay-solid'), false);
    assert.equal(h.document.querySelector('#overlay-lock-to-game').checked, false);
  } finally { h.dom.window.close(); }
});

test('a failed initial read cannot replace settings already confirmed by a shared update', async () => {
  let fail;
  const pending = new Promise((_, reject) => { fail = reject; });
  const h = await setup({ overlay: true, overlayPreferenceReadHook: () => pending });
  try {
    h.state.listener({ name: 'launcher.overlayPreferences', data: { appearance: 'solid', lockToGame: false, revision: 2 } });
    fail(new Error('Earlier read failed')); await settle(); await settle();
    assert.equal(h.document.body.classList.contains('overlay-solid'), true);
    assert.equal(h.document.querySelector('#overlay-style').disabled, false);
    assert.equal(h.document.querySelector('#overlay-preferences-status').textContent, '');
  } finally { h.dom.window.close(); }
});

test('published cards open real controls; attaching preserves process identity; toggles update', async () => {
  const h = await setup();
  try {
    await h.click('.game-card');
    assert.equal(h.document.querySelector('#detail-name').textContent, 'Fixture trainer');
    assert.equal(h.document.querySelector('.switch').disabled, true);
    await h.click('#attach');
    assert.equal(h.state.calls[0].startTimeUtcTicks, '639285698118342513');
    assert.equal(h.document.querySelector('.switch').disabled, false);
    await h.click('.switch');
    assert.equal(h.document.querySelector('.switch').getAttribute('aria-checked'), 'true');
    await h.click('.switch');
    assert.equal(h.document.querySelector('.switch').getAttribute('aria-checked'), 'false');
  } finally { h.dom.window.close(); }
});

test('connection loss cancels an attachment picker and leaves reconnect available', async () => {
  const h = await setup();
  try {
    h.state.trainers[0].running.push({ processId: 456, startTimeUtcTicks: '639285698118342514' });
    await h.click('.game-card'); await h.click('#attach');
    assert.equal(h.document.querySelector('#process-dialog').open, true);
    h.state.listener({ name: 'launcher.connection', data: { connected: false, message: 'Fixture connection ended' } });
    await settle(); await settle();
    assert.equal(h.document.querySelector('#process-dialog').open, false);
    assert.equal(h.document.querySelector('#reconnect').disabled, false);
    assert.deepEqual(h.state.calls, []);
    await h.click('#reconnect');
    assert.deepEqual(h.state.calls, ['reconnect']);
    assert.equal(h.document.querySelector('.switch').disabled, true);
  } finally { h.dom.window.close(); }
});

test('an attachment preflight finishing after connection loss cannot attach or report success', async () => {
  const h = await setup();
  try {
    await h.click('.game-card');
    const open = h.dom.window.trainer.open;
    let finishOpen;
    h.dom.window.trainer.open = requestedId => new Promise(resolve => { finishOpen = async () => resolve(await open(requestedId)); });
    await h.click('#attach');
    assert.equal(typeof finishOpen, 'function');
    h.state.listener({ name: 'launcher.connection', data: { connected: false, message: 'Fixture connection ended' } });
    await finishOpen(); await settle(); await settle();
    assert.deepEqual(h.state.calls, []);
    assert.equal(h.document.querySelector('#reconnect').disabled, false);
    assert.doesNotMatch(h.document.querySelector('#toast').textContent, /Trainer attached/);
  } finally { h.dom.window.close(); }
});

test('removing the selected game cancels its attachment picker without attaching another view', async () => {
  const h = await setup();
  try {
    h.state.trainers[0].running.push({ processId: 456, startTimeUtcTicks: '639285698118342514' });
    await h.click('.game-card');
    let finishLibrary;
    h.state.libraryHook = () => new Promise(resolve => { finishLibrary = resolve; });
    h.state.poll(); await settle();
    await h.click('#attach');
    assert.equal(h.document.querySelector('#process-dialog').open, true);
    finishLibrary({ trainers: [] }); await settle(); await settle();
    assert.equal(h.document.querySelector('#library-view').hidden, false);
    assert.equal(h.document.querySelector('#process-dialog').open, false);
    assert.deepEqual(h.state.calls, ['detach']);
  } finally { h.dom.window.close(); }
});

test('script input edits prepare the next activation without writing and preserve exact strings', async () => {
  const h = await setup();
  try {
    Object.assign(h.state.controls[0], { kind: 'ScriptToggle', parameters: [
      { key: 'amount', label: 'Amount', kind: 'Number', defaultValue: '18446744073709551615', useSlider: false },
      { key: 'enabled', label: 'Enabled', kind: 'Boolean', defaultValue: 'false' },
      { key: 'mode', label: 'Mode', kind: 'Choice', defaultValue: '2', choices: [{ label: 'Normal', value: '2' }, { label: 'Fast', value: '4' }] }
    ] });
    await h.click('.game-card'); await h.click('#attach');
    const before = h.state.calls.length;
    const input = h.document.querySelector('.script-input input[type=text]'); input.value = '18446744073709551614';
    input.dispatchEvent(new h.dom.window.Event('input'));
    h.document.querySelector('.script-input input[type=checkbox]').checked = true;
    h.document.querySelector('.script-input select').value = '4';
    assert.equal(h.state.calls.length, before);
    await h.click('.switch');
    assert.equal(h.state.calls.at(-1).inputs.amount, '18446744073709551614');
    assert.equal(h.state.calls.at(-1).inputs.enabled, 'true'); assert.equal(h.state.calls.at(-1).inputs.mode, '4');
    await h.click('.script-toggle-off'); assert.equal(h.state.calls.at(-1).enabled, false);
    assert.equal(h.state.calls.at(-1).inputs.amount, '18446744073709551614');
  } finally { h.dom.window.close(); }
});

test('script Boolean defaults use Core normalization for both on and explicit off actions', async () => {
  const h = await setup();
  try {
    Object.assign(h.state.controls[0], { kind: 'ScriptToggle', parameters: [
      { key: 'capitalized', label: 'Capitalized', kind: 'Boolean', defaultValue: ' TRUE ' },
      { key: 'numeric', label: 'Numeric', kind: 'Boolean', defaultValue: ' 1 ' },
      { key: 'disabled', label: 'Disabled', kind: 'Boolean', defaultValue: ' False ' }
    ] });
    await h.click('.game-card'); await h.click('#attach');
    assert.deepEqual([...h.document.querySelectorAll('.script-input input')].map(input => input.checked), [true, true, false]);
    await h.click('.switch');
    assert.deepEqual({ ...h.state.calls.at(-1).inputs }, { capitalized: 'true', numeric: 'true', disabled: 'false' });
    await h.click('.script-toggle-off');
    assert.equal(h.state.calls.at(-1).enabled, false);
    assert.deepEqual({ ...h.state.calls.at(-1).inputs }, { capitalized: 'true', numeric: 'true', disabled: 'false' });
  } finally { h.dom.window.close(); }
});

test('script choice defaults match typed numeric values without losing 64-bit precision', async () => {
  const h = await setup();
  try {
    Object.assign(h.state.controls[0], { kind: 'Script', parameters: [
      { key: 'integer', label: 'Integer', kind: 'Choice', valueKind: 'Int32', defaultValue: '1', choices: [{ label: 'One', value: '01' }, { label: 'Two', value: '2' }] },
      { key: 'large', label: 'Large', kind: 'Choice', valueKind: 'UInt64', defaultValue: '+018446744073709551615', choices: [{ label: 'Almost maximum', value: '18446744073709551614' }, { label: 'Maximum', value: '18446744073709551615' }] },
      { key: 'negative', label: 'Negative', kind: 'Choice', valueKind: 'Int64', defaultValue: ' -09223372036854775808 ', choices: [{ label: 'Minimum', value: '-9223372036854775808' }, { label: 'Next', value: '-9223372036854775807' }] },
      { key: 'single', label: 'Single', kind: 'Choice', valueKind: 'Float32', defaultValue: '0.10000000149011612', choices: [{ label: 'Tenth', value: '0.1' }, { label: 'Fifth', value: '0.2' }] },
      { key: 'double', label: 'Double', kind: 'Choice', valueKind: 'Float64', defaultValue: '1,000.00', choices: [{ label: 'One', value: '1' }, { label: 'Thousand', value: '1e3' }] },
      { key: 'zero', label: 'Zero', kind: 'Choice', valueKind: 'Float64', defaultValue: '-0.0', choices: [{ label: 'Positive', value: '0' }, { label: 'Negative', value: '-0' }] }
    ] });
    await h.click('.game-card'); await h.click('#attach');
    assert.deepEqual([...h.document.querySelectorAll('.script-input select')].map(input => input.selectedIndex), [0, 1, 0, 0, 1, 1]);
    await h.click('.control-action');
    assert.deepEqual({ ...h.state.calls.at(-1).inputs }, { integer: '01', large: '18446744073709551615', negative: '-9223372036854775808', single: '0.1', double: '1e3', zero: '-0' });
  } finally { h.dom.window.close(); }
});

test('text choice defaults preserve exact strings that look like numbers and transmit selected values', async () => {
  const h = await setup();
  try {
    Object.assign(h.state.controls[0], { kind: 'Script', parameters: [
      { key: 'mode', label: 'Mode', kind: 'Choice', textChoices: true, valueKind: 'Int32', defaultValue: '1', choices: [
        { label: 'Padded ID', value: '01' }, { label: 'Plain ID', value: '1' }, { label: 'Literal text', value: '<not markup>' }
      ] }
    ] });
    await h.click('.game-card'); await h.click('#attach');
    const choice = h.document.querySelector('.script-input select');
    assert.equal(choice.selectedIndex, 1);
    choice.value = '<not markup>';
    await h.click('.control-action');
    assert.equal(h.state.calls.at(-1).inputs.mode, '<not markup>');
    assert.equal(h.document.querySelector('not'), null);
  } finally { h.dom.window.close(); }
});

test('script sliders keep published defaults outside the HTML default range', async () => {
  const h = await setup();
  try {
    Object.assign(h.state.controls[0], { kind: 'Script', parameters: [
      { key: 'amount', label: 'Amount', kind: 'Number', defaultValue: '500', useSlider: true, minimum: '0', maximum: '1000', step: '10' },
      { key: 'negative', label: 'Negative', kind: 'Number', defaultValue: '-250', useSlider: true, minimum: '-1000', maximum: '0', step: '10' },
      { key: 'bounded', label: 'Bounded', kind: 'Number', defaultValue: '2500', useSlider: true, minimum: '1000', maximum: '10000', step: '500' }
    ] });
    await h.click('.game-card'); await h.click('#attach');
    assert.deepEqual([...h.document.querySelectorAll('.script-input output')].map(output => output.textContent), ['500', '-250', '2500']);
    await h.click('.control-action');
    assert.deepEqual({ ...h.state.calls.at(-1).inputs }, { amount: '500', negative: '-250', bounded: '2500' });
  } finally { h.dom.window.close(); }
});

test('game search dims nonmatches in place and leaves them selectable', async () => {
  const h = await setup();
  try {
    const otherId = '65d064cc-68fa-4210-a29a-ae9708343a5c';
    h.state.trainers.push({ ...h.state.trainers[0], id: otherId, name: 'Submarine adventure', running: [] });
    h.state.poll(); await settle(); await settle();
    const cards = [...h.document.querySelectorAll('.game-card')];
    const search = h.document.querySelector('#game-search');
    search.value = 'submarine'; search.dispatchEvent(new h.dom.window.Event('input'));
    assert.deepEqual([...h.document.querySelectorAll('.game-card')], cards);
    assert.equal(cards[0].classList.contains('is-dimmed'), true);
    assert.equal(cards[1].classList.contains('is-dimmed'), false);
    assert.equal(cards[0].hidden, false); assert.equal(cards[0].disabled, false);
    assert.match(h.document.querySelector('#library-match-count').textContent, /1 of 2 games/);
    await h.click(`[data-trainer-id="${id}"]`);
    assert.equal(h.document.querySelector('#detail-name').textContent, 'Fixture trainer');
  } finally { h.dom.window.close(); }
});

test('running filter dims stopped games and updates the same cards when process state changes', async () => {
  const h = await setup();
  try {
    const otherId = '65d064cc-68fa-4210-a29a-ae9708343a5c';
    h.state.trainers.push({ ...h.state.trainers[0], id: otherId, name: 'Second game', running: [] });
    h.state.poll(); await settle(); await settle();
    const cards = [...h.document.querySelectorAll('.game-card')];
    const filter = h.document.querySelector('#running-filter');
    filter.checked = true; filter.dispatchEvent(new h.dom.window.Event('change'));
    assert.equal(cards[0].classList.contains('is-dimmed'), false);
    assert.equal(cards[1].classList.contains('not-running'), true);
    h.state.trainers[1].running = h.state.trainers[0].running; h.state.trainers[0].running = [];
    h.state.poll(); await settle(); await settle();
    assert.deepEqual([...h.document.querySelectorAll('.game-card')], cards);
    assert.equal(cards[0].classList.contains('is-dimmed'), true);
    assert.equal(cards[1].classList.contains('is-dimmed'), false);
    filter.checked = false; filter.dispatchEvent(new h.dom.window.Event('change'));
    assert.ok(cards.every(card => !card.classList.contains('is-dimmed') && !card.hidden));
  } finally { h.dom.window.close(); }
});

test('library updates preserve existing cards and returning from a trainer focuses its own card', async () => {
  const h = await setup();
  try {
    const card = h.document.querySelector('.game-card');
    card.focus();
    Object.assign(h.state.trainers[0], { name: 'Renamed game', icon: 'data:image/png;base64,AA==' });
    h.state.trainers.unshift({ id: '65d064cc-68fa-4210-a29a-ae9708343a5c', name: 'Another game', running: [] });
    h.state.poll(); await settle();
    assert.equal(h.document.querySelectorAll('.game-card')[1], card);
    assert.equal(card.querySelector('h2').textContent, 'Renamed game');
    assert.equal(card.querySelector('img').getAttribute('src'), h.state.trainers[1].icon);
    assert.equal(h.document.activeElement, card);
    await h.click(`[data-trainer-id="${id}"]`);
    await h.click('#edit-maker');
    assert.deepEqual(h.state.calls.at(-1), { maker: id });
    await h.click('#back');
    assert.equal(h.document.activeElement, card);
  } finally { h.dom.window.close(); }
});

test('control search hides nonmatches without disabling an active control or changing its state', async () => {
  const h = await setup();
  try {
    h.state.controls.push({ id: 'd5678b7f-69f3-49aa-8e56-95b8110f7e8a', name: 'Refill supplies', kind: 'Button', hotkey: 'Alt+F8' });
    await h.click('.game-card'); await h.click('#attach'); await h.click('.switch');
    const rows = [...h.document.querySelectorAll('.control-row')];
    const search = h.document.querySelector('#control-search');
    const before = h.state.calls.length;
    search.value = 'supplies'; search.dispatchEvent(new h.dom.window.Event('input'));
    assert.equal(rows[0].hidden, true); assert.equal(rows[1].hidden, false);
    assert.equal(rows[0].querySelector('.switch').getAttribute('aria-checked'), 'true');
    assert.equal(h.state.calls.length, before);
    search.value = 'Alt+F8'; search.dispatchEvent(new h.dom.window.Event('input'));
    assert.equal(rows[1].hidden, false);
    search.value = 'nothing matches'; search.dispatchEvent(new h.dom.window.Event('input'));
    assert.equal(h.document.querySelector('#control-empty').hidden, false);
    search.value = ''; search.dispatchEvent(new h.dom.window.Event('input'));
    assert.ok(rows.every(row => !row.hidden));
    assert.equal(rows[0].querySelector('.switch').getAttribute('aria-checked'), 'true');
    assert.equal(h.document.querySelector('#control-match-count').textContent, '2 of 2');
  } finally { h.dom.window.close(); }
});

test('search shortcuts focus the current view and Escape or Clear restores all controls without activation', async t => {
  const h = await setup(); t.after(() => h.dom.window.close());
  const key = value => h.document.dispatchEvent(new h.dom.window.KeyboardEvent('keydown', { key: value, ctrlKey: true, bubbles: true, cancelable: true }));
  key('k'); assert.equal(h.document.activeElement.id, 'game-search');
  await h.click('.game-card');
  const search = h.document.getElementById('control-search');
  search.value = 'missing'; search.dispatchEvent(new h.dom.window.Event('input'));
  key('f'); assert.equal(h.document.activeElement, search);
  assert.equal(search.selectionStart, 0); assert.equal(search.selectionEnd, search.value.length);
  assert.equal(h.document.querySelector('.control-row').hidden, true);
  assert.equal(h.document.getElementById('control-search-clear').hidden, false);
  search.dispatchEvent(new h.dom.window.KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
  assert.equal(search.value, ''); assert.equal(h.document.querySelector('.control-row').hidden, false);
  search.value = 'missing'; search.dispatchEvent(new h.dom.window.Event('input'));
  await h.click('#control-search-clear');
  assert.equal(search.value, ''); assert.equal(h.document.querySelector('.control-row').hidden, false);
  assert.equal(h.document.getElementById('control-search-clear').hidden, true);
  assert.deepEqual(h.state.calls, []);
});

test('desktop and internal game menus retain search and navigate only matching controls', async t => {
  const second = 'd5678b7f-69f3-49aa-8e56-95b8110f7e8a', third = '051bba09-cd1a-4afd-9e7a-b858abcedc61';
  const h = await setup({ overlay: true, controls: [
    { id: controlId, name: 'Health refill', kind: 'Button' },
    { id: second, name: 'God mode', kind: 'Button' },
    { id: third, name: 'Health boost', kind: 'Button' }
  ] }); t.after(() => h.dom.window.close());
  const search = h.document.getElementById('control-search');
  const key = action => h.state.listener({ name: 'launcher.gameMenuKey', data: action, menuRequest: 22 });
  search.value = 'health'; search.dispatchEvent(new h.dom.window.Event('input'));
  for (const mode of [true, 'internal']) {
    h.state.listener({ name: 'launcher.gameMenuMode', data: mode });
    assert.equal(search.readOnly, true);
    assert.equal(h.document.getElementById('control-search-bar').hidden, false);
    assert.equal(h.document.getElementById('control-search-edit').hidden, false);
    assert.equal(h.document.querySelectorAll('.control-row[hidden]').length, 1);
    assert.equal(h.document.querySelector('.game-menu-selected h3').textContent, 'Health refill');
    key('next'); assert.equal(h.document.querySelector('.game-menu-selected h3').textContent, 'Health boost');
    key('next'); assert.equal(h.document.querySelector('.game-menu-selected h3').textContent, 'Health refill');
    key('previous'); assert.equal(h.document.querySelector('.game-menu-selected h3').textContent, 'Health boost');
    key('activate'); await settle(); await settle();
    assert.equal(h.state.calls.at(-1).controlId, third);
    search.value = 'no match'; search.dispatchEvent(new h.dom.window.Event('input'));
    const calls = h.state.calls.length;
    key('next'); key('activate'); key('off'); await settle();
    assert.equal(h.document.querySelector('.game-menu-selected'), null); assert.equal(h.state.calls.length, calls);
    await h.click('#control-search-clear');
    assert.equal(h.document.querySelectorAll('.control-row[hidden]').length, 0);
    search.value = 'health'; search.dispatchEvent(new h.dom.window.Event('input'));
  }
});

test('game-menu Search opens text entry in the floating overlay and preserves the query', async t => {
  const h = await setup({ overlay: true }); t.after(() => h.dom.window.close());
  const search = h.document.getElementById('control-search');
  search.value = 'freeze'; search.dispatchEvent(new h.dom.window.Event('input'));
  h.dom.window.trainer.overlay = async (trainerId, visible, gameMenu, internalMenu) => {
    h.state.overlayRequests.push({ trainerId, visible, gameMenu, internalMenu });
    h.state.listener({ name: 'launcher.gameMenuMode', data: gameMenu });
    return { visible };
  };
  for (const mode of [true, 'internal']) {
    h.state.listener({ name: 'launcher.gameMenuMode', data: mode });
    if (mode === true) await h.click('#control-search-edit');
    else { h.state.listener({ name: 'launcher.gameMenuKey', data: 'search', menuRequest: 22 }); await settle(); await settle(); }
    assert.deepEqual(h.state.overlayRequests.at(-1), { trainerId: id, visible: true, gameMenu: false, internalMenu: false });
    assert.equal(search.value, 'freeze'); assert.equal(search.readOnly, false);
    assert.equal(h.document.activeElement, search);
    assert.equal(h.document.getElementById('control-search-edit').hidden, true);
    assert.deepEqual(h.state.calls, []);
  }
});

test('keybind capture pauses hotkeys, saves the pressed combination, updates its label and resumes', async () => {
  const h = await setup();
  try {
    await h.click('.game-card'); await h.click('#attach');
    const before = h.state.calls.length;
    await h.click('.keybind-button');
    assert.deepEqual(h.state.keybindEdits, [true]);
    assert.equal(h.document.querySelector('#keybind-dialog').open, true);
    const capture = h.document.querySelector('#keybind-input');
    capture.dispatchEvent(new h.dom.window.KeyboardEvent('keydown', { key: 'F7', ctrlKey: true, shiftKey: true, bubbles: true, cancelable: true }));
    assert.equal(capture.value, 'Control+Shift+F7');
    await h.click('#keybind-save');
    assert.deepEqual(h.state.keybindSaves, [{ id, controlId, key: 'Control+Shift+F7' }]);
    assert.deepEqual(h.state.keybindEdits, [true, false]);
    assert.equal(h.document.querySelector('#keybind-dialog').open, false);
    assert.equal(h.document.querySelector('.keybind-button').textContent, 'Control+Shift+F7');
    assert.equal(h.document.querySelector('.keybind-button').classList.contains('custom'), true);
    assert.equal(h.state.calls.length, before);
  } finally { h.dom.window.close(); }
});

test('shifted number keys can be saved and found with either spelling of Control', async () => {
  const h = await setup();
  try {
    await h.click('.game-card'); await h.click('.keybind-button');
    h.document.querySelector('#keybind-input').dispatchEvent(new h.dom.window.KeyboardEvent('keydown',
      { key: '%', code: 'Digit5', ctrlKey: true, shiftKey: true, bubbles: true, cancelable: true }));
    await h.click('#keybind-save');
    assert.equal(h.state.keybindSaves[0].key, 'Control+Shift+5');
    const search = h.document.querySelector('#control-search');
    for (const query of ['ctrl+shift+5', 'Control Shift 5']) {
      search.value = query; search.dispatchEvent(new h.dom.window.Event('input'));
      assert.equal(h.document.querySelector('.control-row').hidden, false);
    }
  } finally { h.dom.window.close(); }
});

test('a failed keybind save keeps the dialog and pause active until cancel', async () => {
  const h = await setup();
  try {
    await h.click('.game-card'); await h.click('.keybind-button');
    h.state.keybindError = 'That shortcut is already assigned to Refill supplies.';
    await h.click('#keybind-save');
    assert.equal(h.document.querySelector('#keybind-dialog').open, true);
    assert.deepEqual(h.state.keybindEdits, [true]);
    assert.equal(h.document.querySelector('#keybind-error').hidden, false);
    assert.match(h.document.querySelector('#keybind-error').textContent, /already assigned/);
    assert.equal(h.document.querySelector('#keybind-save').disabled, false);
    assert.equal(h.document.querySelector('.keybind-button').textContent, 'Ctrl+F1');
    await h.click('#keybind-cancel');
    assert.equal(h.document.querySelector('#keybind-dialog').open, false);
    assert.deepEqual(h.state.keybindEdits, [true, false]);
  } finally { h.dom.window.close(); }
});

for (const [action, expectedKey, expectedLabel] of [['reset', null, 'Ctrl+F1'], ['disable', '', 'Set shortcut']]) {
  test(`keybind ${action} saves its distinct override without changing the published default`, async () => {
    const h = await setup();
    try {
      Object.assign(h.state.controls[0], { hotkey: 'Alt+F4', customHotkey: true });
      await h.click('.game-card'); await h.click('.keybind-button');
      await h.click('#keybind-' + action); await h.click('#keybind-save');
      assert.equal(h.state.keybindSaves[0].key, expectedKey);
      assert.equal(h.state.controls[0].defaultHotkey, 'Ctrl+F1');
      assert.equal(h.document.querySelector('.keybind-button').textContent, expectedLabel);
      assert.deepEqual(h.state.keybindEdits, [true, false]);
    } finally { h.dom.window.close(); }
  });
}

test('cancelling a captured shortcut resumes hotkeys without saving', async () => {
  const h = await setup();
  try {
    await h.click('.game-card'); await h.click('.keybind-button');
    h.document.querySelector('#keybind-input').dispatchEvent(new h.dom.window.KeyboardEvent('keydown', { key: 'h', ctrlKey: true, bubbles: true, cancelable: true }));
    h.document.querySelector('#keybind-dialog').dispatchEvent(new h.dom.window.Event('cancel', { cancelable: true }));
    await settle(); await settle();
    assert.equal(h.document.querySelector('#keybind-dialog').open, false);
    assert.deepEqual(h.state.keybindEdits, [true, false]);
    assert.deepEqual(h.state.keybindSaves, []);
    assert.equal(h.document.querySelector('.keybind-button').textContent, 'Ctrl+F1');
  } finally { h.dom.window.close(); }
});

test('connection loss dismisses a shortcut dialog so reconnect remains reachable', async () => {
  const h = await setup();
  try {
    await h.click('.game-card'); await h.click('.keybind-button');
    assert.equal(h.document.querySelector('#keybind-dialog').open, true);
    h.state.listener({ name: 'launcher.connection', data: { connected: false, message: 'Fixture connection ended' } });
    await settle(); await settle();
    assert.equal(h.document.querySelector('#keybind-dialog').open, false);
    assert.deepEqual(h.state.keybindEdits, [true, false]);
    assert.equal(h.document.querySelector('.keybind-button').disabled, true);
    assert.equal(h.document.querySelector('#reconnect').disabled, false);
    await h.click('#reconnect'); await h.click('.keybind-button');
    assert.equal(h.document.querySelector('#keybind-dialog').open, true);
    assert.deepEqual(h.state.keybindEdits, [true, false, true]);
  } finally { h.dom.window.close(); }
});

test('a pending shortcut capture after connection loss cannot reopen its modal', async () => {
  const h = await setup();
  try {
    await h.click('.game-card');
    let finishPause;
    h.dom.window.trainer.keybindEditing = async editing => {
      h.state.keybindEdits.push(editing);
      if (editing) await new Promise(resolve => { finishPause = resolve; });
    };
    await h.click('.keybind-button');
    assert.equal(typeof finishPause, 'function');
    h.state.listener({ name: 'launcher.connection', data: { connected: false, message: 'Fixture connection ended' } });
    finishPause(); await settle(); await settle();
    assert.equal(h.document.querySelector('#keybind-dialog').open, false);
    assert.deepEqual(h.state.keybindEdits, [true, false]);
    assert.deepEqual(h.state.keybindSaves, []);
  } finally { h.dom.window.close(); }
});

test('republishing dismisses a shortcut dialog for the previous control', async () => {
  const h = await setup();
  try {
    await h.click('.game-card'); await h.click('.keybind-button');
    h.state.trainers[0].publishedAt = '2026-10-29T10:00:00Z';
    h.state.controls = [{ id: 'd5678b7f-69f3-49aa-8e56-95b8110f7e8a', name: 'New published action', kind: 'Button', hotkey: 'F2' }];
    h.state.poll(); await settle(); await settle();
    assert.equal(h.document.querySelector('.control-copy h3').textContent, 'New published action');
    assert.equal(h.document.querySelector('#keybind-dialog').open, false);
    assert.deepEqual(h.state.keybindEdits, [true, false]);
    await h.click('.keybind-button');
    assert.equal(h.document.querySelector('#keybind-title').textContent, 'New published action');
    assert.equal(h.document.querySelector('#keybind-input').value, 'F2');
  } finally { h.dom.window.close(); }
});

test('a retired shortcut capture cannot overwrite a newer recorder in the same view', async () => {
  const h = await setup({ overlay: true });
  try {
    const editing = h.dom.window.trainer.keybindEditing;
    let finishPause;
    h.dom.window.trainer.keybindEditing = async value => {
      await editing(value);
      if (value && !finishPause) await new Promise(resolve => { finishPause = resolve; });
    };
    await h.click('#overlay-shortcut');
    h.state.listener({ name: 'launcher.overlayMotion', data: { token: 1, visible: false, animate: false } });
    await settle();
    h.state.listener({ name: 'launcher.overlayMotion', data: { token: 2, visible: true, animate: false } });
    await h.click('.keybind-button');
    const capture = h.document.querySelector('#keybind-input');
    capture.dispatchEvent(new h.dom.window.KeyboardEvent('keydown', { key: 'F8', altKey: true, bubbles: true, cancelable: true }));
    finishPause(); await settle(); await settle();
    assert.equal(h.document.querySelector('#keybind-dialog').open, true);
    assert.equal(h.document.querySelector('#keybind-title').textContent, 'Freeze fixture');
    assert.equal(capture.value, 'Alt+F8');
    assert.deepEqual(h.state.keybindEdits, [true, false, true]);
    await h.click('#keybind-save');
    assert.deepEqual(h.state.keybindSaves, [{ id, controlId, key: 'Alt+F8' }]);
    assert.deepEqual(h.state.overlayShortcutSaves, []);
  } finally { h.dom.window.close(); }
});

test('runtime feedback appears as distinct success and failure notifications with replay suppression', async () => {
  const h = await setup();
  try {
    const success = { name: 'launcher.feedback', data: { kind: 'success', message: 'Freeze enabled.', key: 'apply-1' } };
    h.state.listener(success); h.state.listener(success);
    assert.equal(h.document.querySelectorAll('.notification-success').length, 1);
    assert.equal(h.document.querySelector('.notification-success .notification-message').textContent, 'Freeze enabled.');
    h.state.listener({ name: 'launcher.feedback', data: { kind: 'error', message: '<b>Process exited.</b>', key: 'apply-2' } });
    const failure = h.document.querySelector('.notification-error');
    assert.equal(failure.getAttribute('role'), 'alert');
    assert.equal(failure.querySelector('.notification-message').textContent, '<b>Process exited.</b>');
    assert.equal(failure.querySelector('b'), null);
  } finally { h.dom.window.close(); }
});

test('script success appears only after completion and terminal replay cannot notify twice', async () => {
  const h = await setupScript();
  try {
    for (const dismiss of h.document.querySelectorAll('.notification-dismiss')) dismiss.click();
    emitScript(h, 'launcher.scriptRun', run({ status: { running: true, state: 'starting' } }));
    emitScript(h, 'launcher.scriptRun', run({ revision: 2 }));
    assert.equal(h.document.querySelectorAll('.notification-success').length, 0);
    const completed = run({ revision: 3, status: { running: false, state: 'completed' } });
    emitScript(h, 'launcher.scriptRun', completed);
    assert.equal(h.document.querySelectorAll('.notification-success').length, 1);
    assert.match(h.document.querySelector('.notification-message').textContent, /Inspect status completed/);
    emitScript(h, 'launcher.scriptRun', completed);
    h.state.poll(); await settle(); await settle();
    assert.equal(h.document.querySelectorAll('.notification-success').length, 1);
    h.document.querySelector('.notification-dismiss').click();
    emitScript(h, 'launcher.scriptRun', { ...completed, revision: 4 });
    assert.equal(h.document.querySelectorAll('.notification-card').length, 0);
    emitScript(h, 'launcher.scriptRun', run({ runId: otherRunId, revision: 5, status: { running: false, state: 'failed', error: 'No active character.' } }));
    assert.equal(h.document.querySelectorAll('.notification-error').length, 1);
    assert.equal(h.document.querySelectorAll('.notification-success').length, 0);
  } finally { h.dom.window.close(); }
});

test('overlay initializes its bound trainer without browsing or attaching another process', async () => {
  const h = await setup({ overlay: true });
  try {
    assert.equal(h.document.body.classList.contains('overlay-mode'), true);
    assert.equal(h.document.querySelector('#detail-name').textContent, 'Fixture trainer');
    assert.equal(h.document.querySelector('#library-view').hidden, true);
    assert.equal(h.state.libraryRequests, 0);
    assert.deepEqual(h.state.opened, [id]);
    assert.deepEqual(h.state.calls, []);
    assert.equal(h.document.querySelector('.switch').disabled, false);
    await h.click('.switch');
    assert.deepEqual(structuredClone(h.state.calls), [{ id, controlId }]);
    h.state.poll(); await settle(); await settle();
    assert.equal(h.state.libraryRequests, 0);
    await h.click('#show-launcher');
    assert.equal(h.state.mainRequests, 1);
  } finally { h.dom.window.close(); }
});

test('overlay shortcut capture saves separately from trainer controls and updates both labels', async () => {
  const h = await setup();
  try {
    await h.click('.game-card');
    assert.match(h.document.querySelector('#overlay-keybind').textContent, /Ctrl Shift Space/);
    await h.click('#overlay-keybind');
    assert.equal(h.document.querySelector('#keybind-title').textContent, 'Show / hide overlay');
    const capture = h.document.querySelector('#keybind-input');
    capture.dispatchEvent(new h.dom.window.KeyboardEvent('keydown', { key: 'F10', ctrlKey: true, bubbles: true, cancelable: true }));
    await h.click('#keybind-save');
    assert.deepEqual(h.state.overlayShortcutSaves, [{ id, key: 'Control+F10' }]);
    assert.deepEqual(h.state.keybindSaves, []);
    assert.deepEqual(h.state.keybindEdits, [true, false]);
    assert.equal(h.document.querySelector('#overlay-shortcut').textContent, 'Ctrl F10');
    assert.equal(h.document.querySelector('#overlay-keybind').textContent, 'Overlay shortcut · Ctrl F10');
    assert.equal(h.document.querySelector('#overlay-keybind').classList.contains('custom'), true);
    h.state.listener({ name: 'launcher.overlayShortcut', data: { hotkey: 'Alt+F9', defaultHotkey: 'Control+Shift+Space', customHotkey: true } });
    assert.equal(h.document.querySelector('#overlay-shortcut').textContent, 'Alt F9');
    assert.match(h.document.querySelector('#overlay-keybind').getAttribute('aria-label'), /Alt\+F9/);
  } finally { h.dom.window.close(); }
});

test('overlay shortcut conflict stays inline with shortcuts paused until cancelled', async () => {
  const h = await setup({ overlay: true });
  try {
    await h.click('#overlay-shortcut');
    h.state.keybindError = 'Control+Shift+Space is already assigned to Freeze fixture.';
    await h.click('#keybind-save');
    assert.equal(h.document.querySelector('#keybind-dialog').open, true);
    assert.match(h.document.querySelector('#keybind-error').textContent, /already assigned/);
    assert.deepEqual(h.state.keybindEdits, [true]);
    assert.equal(h.document.querySelector('#overlay-shortcut').textContent, 'Ctrl Shift Space');
    await h.click('#keybind-cancel');
    assert.deepEqual(h.state.keybindEdits, [true, false]);
  } finally { h.dom.window.close(); }
});

for (const [action, key, label] of [['reset', null, 'Ctrl Shift Space'], ['disable', '', 'Set shortcut']]) {
  test(`overlay shortcut ${action} preserves the distinct preference operation`, async () => {
    const h = await setup({ overlay: true });
    try {
      await h.click('#overlay-shortcut'); await h.click('#keybind-' + action); await h.click('#keybind-save');
      assert.deepEqual(h.state.overlayShortcutSaves, [{ id, key }]);
      assert.equal(h.document.querySelector('#overlay-shortcut').textContent, label);
      assert.equal(h.document.querySelector('.keybind-button').textContent, 'Ctrl+F1');
    } finally { h.dom.window.close(); }
  });
}

test('interrupted overlay motion acknowledges only the latest request after completion', async () => {
  const h = await setup({ overlay: true, animations: true });
  try {
    h.state.listener({ name: 'launcher.overlayMotion', data: { token: 1, visible: false, animate: true } });
    assert.equal(h.state.animations[0].timing.duration, 150);
    assert.equal(h.document.body.inert, true);
    assert.deepEqual(h.state.motionDone, []);
    h.state.listener({ name: 'launcher.overlayMotion', data: { token: 2, visible: true, animate: true } });
    assert.equal(h.state.animations[0].cancelled, true);
    assert.equal(h.state.animations[1].timing.duration, 200);
    assert.equal(h.document.body.inert, false);
    h.state.animations[1].finish(); await settle();
    assert.deepEqual(h.state.motionDone, [{ token: 2, visible: true }]);
    assert.equal(h.document.body.style.opacity, '1');
    assert.equal(h.document.body.classList.contains('overlay-motion-managed'), true);
    h.state.listener({ name: 'launcher.overlayMotion', data: { token: 1, visible: false, animate: true } });
    assert.equal(h.state.animations.length, 2);
    assert.equal(h.document.body.inert, false);
  } finally { h.dom.window.close(); }
});

for (const reducedMotion of [false, true]) {
  test(`overlay respects ${reducedMotion ? 'renderer reduced motion' : 'native animation opt-out'} and preserves control state`, async () => {
    const h = await setup({ overlay: true, animations: true, reducedMotion });
    try {
      const rows = [...h.document.querySelectorAll('.control-row')];
      const search = h.document.querySelector('#control-search'); search.value = 'Freeze';
      search.dispatchEvent(new h.dom.window.Event('input'));
      h.state.listener({ name: 'launcher.overlayMotion', data: { token: 1, visible: false, animate: reducedMotion } });
      await settle();
      assert.equal(h.state.animations.length, 0);
      assert.equal(h.document.body.style.opacity, '0');
      h.state.listener({ name: 'launcher.overlayMotion', data: { token: 2, visible: true, animate: reducedMotion } });
      await settle();
      assert.deepEqual(h.state.motionDone, [{ token: 1, visible: false }, { token: 2, visible: true }]);
      assert.equal(search.value, 'Freeze');
      assert.deepEqual([...h.document.querySelectorAll('.control-row')], rows);
      assert.deepEqual(h.state.calls, []);
      assert.equal(h.document.body.style.opacity, '1');
    } finally { h.dom.window.close(); }
  });
}

test('hiding the overlay dismisses shortcut capture and releases paused hotkeys', async () => {
  const h = await setup({ overlay: true });
  try {
    await h.click('#overlay-shortcut');
    h.state.listener({ name: 'launcher.overlayMotion', data: { token: 1, visible: false, animate: false } });
    await settle();
    assert.equal(h.document.querySelector('#keybind-dialog').open, false);
    assert.deepEqual(h.state.keybindEdits, [true, false]);
    assert.deepEqual(h.state.overlayShortcutSaves, []);
  } finally { h.dom.window.close(); }
});

test('losing the locked game window cancels the overlay recorder even during its initial IPC request', async () => {
  const h = await setup({ overlay: true });
  try {
    let confirm;
    h.dom.window.trainer.keybindEditing = async editing => {
      h.state.keybindEdits.push(editing);
      if (editing) await new Promise(resolve => { confirm = resolve; });
    };
    await h.click('#overlay-shortcut');
    h.state.listener({ name: 'launcher.cancelKeybind' });
    confirm(); await settle();
    assert.equal(h.document.querySelector('#keybind-dialog').open, false);
    assert.deepEqual(h.state.keybindEdits, [true, false]);
  } finally { h.dom.window.close(); }
});

test('a save rejected after hiding cannot reopen an unpaused shortcut recorder', async () => {
  const h = await setup({ overlay: true });
  try {
    let rejectSave;
    h.dom.window.trainer.setOverlayShortcut = () => new Promise((_, reject) => { rejectSave = reject; });
    await h.click('#overlay-shortcut'); await h.click('#keybind-save');
    assert.equal(h.document.querySelector('#keybind-dialog').open, true);
    h.state.listener({ name: 'launcher.overlayMotion', data: { token: 1, visible: false, animate: false } });
    assert.equal(h.document.querySelector('#keybind-dialog').open, false, 'hide removes capture even before saving settles');
    rejectSave(new Error('That shortcut is already in use.')); await settle(); await settle();
    assert.deepEqual(h.state.keybindEdits, [true, false]);
    h.state.listener({ name: 'launcher.overlayMotion', data: { token: 2, visible: true, animate: false } });
    await settle();
    assert.equal(h.document.querySelector('#keybind-dialog').open, false);
    assert.equal(h.document.querySelector('#keybind-save').disabled, false);
    assert.match(h.document.querySelector('.notification-error').textContent, /already in use/);
    await h.click('#overlay-shortcut');
    assert.equal(h.document.querySelector('#keybind-dialog').open, true);
    assert.deepEqual(h.state.keybindEdits, [true, false, true]);
  } finally { h.dom.window.close(); }
});

test('overlay button reflects visibility and hides without detaching', async () => {
  const h = await setup();
  try {
    await h.click('.game-card'); await h.click('#attach');
    await h.click('#toggle-overlay');
    assert.equal(h.document.querySelector('#toggle-overlay').textContent, 'Hide overlay');
    await h.click('#toggle-overlay');
    assert.deepEqual(h.state.overlayRequests, [{ trainerId: id, visible: true }, { trainerId: id, visible: false }]);
    assert.equal(h.document.querySelector('#toggle-overlay').textContent, 'Open overlay ↗');
    assert.equal(h.state.calls.includes('detach'), false);
  } finally { h.dom.window.close(); }
});

test('Launcher offers the internal renderer after attachment, shows its status and can switch directly to the desktop menu', async () => {
  const h = await setup();
  try {
    await h.click('.game-card');
    assert.equal(h.document.querySelector('#open-internal-menu').disabled, true);
    await h.click('#attach'); await h.click('#open-internal-menu');
    assert.equal(h.document.querySelector('#open-internal-menu').getAttribute('aria-pressed'), 'true');
    assert.equal(h.document.querySelector('#open-game-menu').getAttribute('aria-pressed'), 'false');
    h.state.listener({ name: 'launcher.internalMenuStatus', data: { trainerId: id, message: 'Waiting for DirectX 12.' } });
    assert.equal(h.document.querySelector('#internal-menu-status').hidden, false);
    assert.equal(h.document.querySelector('#internal-menu-status').textContent, 'Waiting for DirectX 12.');
    await h.click('#open-game-menu');
    assert.deepEqual(h.state.overlayRequests, [
      { trainerId: id, visible: true, gameMenu: true, internalMenu: true },
      { trainerId: id, visible: true, gameMenu: true, internalMenu: false }
    ]);
    h.state.listener({ name: 'launcher.overlay', data: { visible: true, gameMenu: true } });
    assert.equal(h.document.querySelector('#internal-menu-status').hidden, true);
    assert.equal(h.document.querySelector('#open-internal-menu').getAttribute('aria-pressed'), 'false');
  } finally { h.dom.window.close(); }
});

test('changed builds expose field checks and enable only eligible controls', async () => {
  const h = await setup();
  try {
    const legacyId = '85ee858f-79ea-40dd-8cc6-695f0bbecda0';
    h.state.buildMatches = false;
    h.state.compatibleControlIds = [controlId];
    h.state.controls.push({ id: legacyId, name: 'Old fixed offset', kind: 'Button', value: '50' });
    await h.click('.game-card');
    assert.equal(h.document.querySelector('#attach').disabled, false);
    assert.equal(h.document.querySelector('#build-warning').hidden, false);
    assert.match(h.document.querySelector('#build-warning').textContent, /refresh their game bindings automatically/);
    await h.click('#attach');
    assert.equal(h.document.querySelector('.switch').disabled, false);
    assert.equal(h.document.querySelector('.control-action').disabled, true);
    assert.match(h.document.querySelectorAll('.control-subtitle')[0].textContent, /field check before use/);
    assert.match(h.document.querySelectorAll('.control-subtitle')[1].textContent, /review in Maker/);
    await h.click('.switch');
    assert.equal(h.document.querySelector('.switch').getAttribute('aria-checked'), 'true');
    await h.click('.switch');
    assert.equal(h.document.querySelector('.switch').getAttribute('aria-checked'), 'false');
  } finally { h.dom.window.close(); }
});

test('binding failures disable only their control even when the executable build still matches', async () => {
  const otherId = '85ee858f-79ea-40dd-8cc6-695f0bbecda0';
  const h = await setup({ controls: [
    { id: controlId, name: 'Changed member', kind: 'Script' },
    { id: otherId, name: 'Verified member', kind: 'Script' }
  ] });
  try {
    await h.click('.game-card');
    await h.click('#attach');
    h.state.runtime.bindings = [
      { controlId, success: false, message: 'Player.Health changed type.', elapsedMilliseconds: 25 },
      { controlId: otherId, success: true, message: 'Existing helper reused.', elapsedMilliseconds: 120 }
    ];
    await h.state.poll(); await settle();
    const buttons = h.document.querySelectorAll('.control-action');
    assert.equal(buttons[0].disabled, true);
    assert.equal(buttons[1].disabled, false);
    const labels = h.document.querySelectorAll('.control-subtitle');
    assert.match(labels[0].textContent, /Player.Health changed type/);
    assert.match(labels[1].textContent, /bindings verified \(0.12 s\)/);
    assert.equal(labels[0].classList.contains('error'), true);
  } finally { h.dom.window.close(); }
});

test('changed build without eligible controls cannot attach and scripts stay disabled', async () => {
  const h = await setup();
  try {
    h.state.buildMatches = false;
    h.state.controls = [{ id: controlId, name: 'Edited helper', kind: 'Script' }];
    await h.click('.game-card');
    assert.equal(h.document.querySelector('#attach').disabled, true);
    assert.equal(h.document.querySelector('.control-action').disabled, true);
    assert.match(h.document.querySelector('.control-subtitle').textContent, /review in Maker/);
  } finally { h.dom.window.close(); }
});
test('republishing replaces stale controls and detaches before using the new revision', async () => {
  const h = await setup();
  try {
    await h.click('.game-card'); await h.click('#attach');
    h.state.trainers[0].publishedAt = '2026-10-26T10:00:00Z';
    h.state.controls = [{ id: 'd5678b7f-69f3-49aa-8e56-95b8110f7e8a', name: 'New published action', kind: 'Button' }];
    h.state.poll(); await settle(); await settle(); await settle();
    assert.ok(h.state.calls.includes('detach'));
    assert.equal(h.document.querySelector('.control-copy h3').textContent, 'New published action');
    assert.equal(h.document.querySelector('.control-action').disabled, true);
  } finally { h.dom.window.close(); }
});

for (const nextView of ['library', 'another trainer']) {
  test(`a delayed republish reload cannot replace navigation to ${nextView}`, async () => {
    const h = await setup();
    try {
      const otherId = '65d064cc-68fa-4210-a29a-ae9708343a5c';
      h.state.trainers.push({ ...h.state.trainers[0], id: otherId, name: 'Other trainer' });
      await h.click('.game-card'); await h.click('#attach');
      const open = h.dom.window.trainer.open;
      let finishReload;
      h.dom.window.trainer.open = requestedId => requestedId === id
        ? new Promise(resolve => { finishReload = async () => resolve(await open(requestedId)); })
        : open(requestedId);
      h.state.trainers[0].publishedAt = '2026-10-27T10:00:00Z';
      h.state.poll(); await settle(); await settle();
      assert.equal(typeof finishReload, 'function');
      await h.click('#back');
      if (nextView === 'another trainer') await h.click(`[data-trainer-id="${otherId}"]`);
      const focus = h.document.activeElement;
      const message = h.document.querySelector('#toast').textContent;
      await finishReload(); await settle(); await settle();
      assert.equal(h.document.querySelector('#library-view').hidden, nextView !== 'library');
      assert.equal(h.document.querySelector('#detail-view').hidden, nextView === 'library');
      if (nextView === 'another trainer') assert.equal(h.document.querySelector('#detail-name').textContent, 'Other trainer');
      assert.equal(h.document.activeElement, focus);
      assert.equal(h.document.querySelector('#toast').textContent, message);
    } finally { h.dom.window.close(); }
  });
}

for (const changedPublication of ['removed', 'republished']) {
  test(`a delayed ${changedPublication} detach cannot continue after navigation changes`, async () => {
    const h = await setup();
    try {
      const otherId = '65d064cc-68fa-4210-a29a-ae9708343a5c';
      h.state.trainers.push({ ...h.state.trainers[0], id: otherId, name: 'Other trainer' });
      await h.click('.game-card'); await h.click('#attach');
      const detach = h.dom.window.trainer.detach, open = h.dom.window.trainer.open;
      let finishDetach;
      const opened = [];
      h.dom.window.trainer.detach = async () => { await detach(); await new Promise(resolve => { finishDetach = resolve; }); };
      h.dom.window.trainer.open = requestedId => { opened.push(requestedId); return open(requestedId); };
      if (changedPublication === 'removed') h.state.trainers.shift();
      else h.state.trainers[0].publishedAt = '2026-10-27T10:00:00Z';
      h.state.poll(); await settle(); await settle();
      assert.equal(typeof finishDetach, 'function');
      await h.click('#back'); await h.click(`[data-trainer-id="${otherId}"]`);
      const message = h.document.querySelector('#toast').textContent;
      finishDetach(); await settle(); await settle();
      assert.deepEqual(opened, [otherId]);
      assert.equal(h.document.querySelector('#detail-view').hidden, false);
      assert.equal(h.document.querySelector('#detail-name').textContent, 'Other trainer');
      assert.equal(h.document.querySelector('#toast').textContent, message);
    } finally { h.dom.window.close(); }
  });
}

test('connection loss while a republish detach is pending prevents another open request', async () => {
  const h = await setup();
  try {
    await h.click('.game-card'); await h.click('#attach');
    const detach = h.dom.window.trainer.detach, open = h.dom.window.trainer.open;
    let finishDetach;
    const opened = [];
    h.dom.window.trainer.detach = async () => { await detach(); await new Promise(resolve => { finishDetach = resolve; }); };
    h.dom.window.trainer.open = requestedId => { opened.push(requestedId); return open(requestedId); };
    h.state.trainers[0].publishedAt = '2026-10-27T10:00:00Z';
    h.state.poll(); await settle(); await settle();
    h.state.listener({ name: 'launcher.connection', data: { connected: false, message: 'Fixture connection ended' } });
    finishDetach(); await settle(); await settle();
    assert.deepEqual(opened, []);
    assert.equal(h.document.querySelector('#connection-error').hidden, false);
    assert.equal(h.document.querySelector('.switch').disabled, true);
    assert.doesNotMatch(h.document.querySelector('#toast').textContent, /Trainer updated/);
  } finally { h.dom.window.close(); }
});

test('a library response started on an earlier view cannot remove a newer selection', async () => {
  const h = await setup();
  try {
    const otherId = '65d064cc-68fa-4210-a29a-ae9708343a5c';
    h.state.trainers.push({ ...h.state.trainers[0], id: otherId, name: 'Other trainer' });
    h.state.poll(); await settle(); await settle();
    await h.click('.game-card'); await h.click('#attach');
    let finishLibrary;
    h.state.libraryHook = () => new Promise(resolve => { finishLibrary = resolve; });
    h.state.poll(); await settle();
    await h.click('#back'); await h.click(`[data-trainer-id="${otherId}"]`);
    const before = h.state.calls.length;
    finishLibrary({ trainers: [structuredClone(h.state.trainers[0])] }); await settle(); await settle();
    assert.deepEqual(h.state.calls.slice(before), []);
    assert.equal(h.document.querySelector('#detail-view').hidden, false);
    assert.equal(h.document.querySelector('#detail-name').textContent, 'Other trainer');
    assert.doesNotMatch(h.document.querySelector('#toast').textContent, /removed/);
  } finally { h.dom.window.close(); }
});

test('a delayed reload status response cannot move focus back from the library', async () => {
  const h = await setup();
  try {
    await h.click('.game-card'); await h.click('#attach');
    const open = h.dom.window.trainer.open;
    let finishStatus;
    h.dom.window.trainer.open = async requestedId => {
      const detail = await open(requestedId);
      h.state.statusHook = () => {
        h.state.statusHook = null;
        return new Promise(resolve => { finishStatus = resolve; });
      };
      return detail;
    };
    h.state.trainers[0].publishedAt = '2026-10-27T10:00:00Z';
    h.state.poll(); await settle(); await settle();
    assert.equal(typeof finishStatus, 'function');
    await h.click('#back');
    const focus = h.document.activeElement;
    const message = h.document.querySelector('#toast').textContent;
    finishStatus({}); await settle(); await settle();
    assert.equal(h.document.querySelector('#library-view').hidden, false);
    assert.equal(h.document.activeElement, focus);
    assert.equal(h.document.querySelector('#toast').textContent, message);
  } finally { h.dom.window.close(); }
});
test('async script errors are visible and game exit clears active controls', async () => {
  const h = await setup();
  try {
    await h.click('.game-card'); await h.click('#attach'); await h.click('.switch');
    h.state.listener({ name: 'script.state', data: { running: false, state: 'failed', error: 'Fixture script failed' } });
    assert.equal(h.document.querySelector('#toast').textContent, 'Fixture script failed');
    h.state.listener({ name: 'session.exited', data: {} });
    assert.equal(h.document.querySelector('.switch').getAttribute('aria-checked'), 'false');
    assert.equal(h.document.querySelector('.switch').disabled, true);
  } finally { h.dom.window.close(); }
});
test('trainer names and control names are text, never injected HTML', async () => {
  const h = await setup();
  try {
    h.state.trainers[0].name = '<img src=x onerror=alert(1)>';
    h.state.controls[0].name = '<script>window.bad=true</script>';
    h.state.poll(); await settle(); await settle();
    assert.equal(h.document.querySelector('.game-card h2').textContent, h.state.trainers[0].name);
    assert.equal(h.document.querySelector('.game-card h2 img'), null);
    await h.click('.game-card');
    assert.equal(h.document.querySelector('.control-copy h3 script'), null);
    assert.equal(h.dom.window.bad, undefined);
  } finally { h.dom.window.close(); }
});
test('saved games remain visible before publishing and can open Maker without exposing controls', async () => {
  const h = await setup();
  try {
    h.state.published = false; h.state.controls = [];
    h.state.trainers[0].published = false; h.state.trainers[0].publishedAt = null;
    h.state.poll(); await settle(); await settle();
    assert.equal(h.document.querySelector('.game-card h2').textContent, 'Fixture trainer');
    await h.click('.game-card');
    assert.equal(h.document.querySelector('#attach').hidden, true);
    assert.equal(h.document.querySelector('#unpublished-note').hidden, false);
    assert.equal(h.document.querySelectorAll('.control-row').length, 0);
    await h.click('#launch');
    assert.ok(h.state.calls.includes('launch'));
    await h.click('#edit-maker');
    assert.equal(h.state.calls.at(-1).maker, id);
    await h.click('#back');
    assert.equal(h.document.querySelector('#library-view').hidden, false);
    assert.equal(h.document.querySelector('.game-card h2').textContent, 'Fixture trainer');
  } finally { h.dom.window.close(); }
});

test('connection failure exposes reconnect and recovery requires an explicit fresh attachment', async () => {
  const h = await setup();
  try {
    await h.click('.game-card'); await h.click('#attach'); await h.click('.switch');
    h.state.connectionFailed = true;
    h.state.listener({ name: 'launcher.connection', data: { connected: false, message: 'Fixture connection ended' } });
    assert.equal(h.document.querySelector('#connection-error').hidden, false);
    assert.equal(h.document.querySelector('.switch').disabled, true);
    assert.equal(h.document.querySelector('.switch').getAttribute('aria-checked'), 'false');
    const before = h.state.calls.length;
    await h.click('#reconnect');
    assert.deepEqual(h.state.calls.slice(before), ['reconnect']);
    assert.equal(h.document.querySelector('#connection-error').hidden, true);
    assert.equal(h.document.querySelector('.switch').disabled, true);
    assert.equal(h.document.querySelector('#attach').disabled, false);
    await h.click('#attach');
    assert.equal(h.document.querySelector('.switch').disabled, false);
    assert.equal(h.document.querySelector('.switch').getAttribute('aria-checked'), 'false');
  } finally { h.dom.window.close(); }
});

test('twenty overlapping refresh polls share a single status request', async () => {
  const h = await setup();
  try {
    await h.click('.game-card'); await h.click('#attach');
    let resolve;
    h.state.statusHook = () => new Promise(complete => { resolve = complete; });
    const before = h.state.statusRequests;
    for (let index = 0; index < 20; index++) h.state.poll();
    await settle();
    assert.equal(h.state.statusRequests - before, 1);
    h.state.statusHook = null;
    resolve(structuredClone(h.state.runtime)); await settle();
    h.state.poll(); await settle();
    assert.equal(h.state.statusRequests - before, 2);
  } finally { h.dom.window.close(); }
});

test('watch revisions preserve newer observations across late snapshots, acknowledgements and stops', async () => {
  const h = await setup();
  try {
    h.state.controls[0].kind = 'Watch';
    await h.click('.game-card'); await h.click('#attach');
    const old = structuredClone(h.state.runtime);
    let resolve;
    h.state.statusHook = () => new Promise(complete => { resolve = complete; });
    h.state.poll(); await settle();
    const emit = state => h.state.listener({ name: 'control.state', data: { controlId, ...state } });
    emit({ enabled: true, value: '42', revision: 2 });
    h.state.statusHook = null;
    resolve(old); await settle();
    assert.match(h.document.querySelector('.control-subtitle').textContent, /42/);
    emit({ enabled: true, value: '100', revision: 1 });
    assert.match(h.document.querySelector('.control-subtitle').textContent, /42/);
    emit({ enabled: false, error: 'Read failed', revision: 3 });
    emit({ enabled: true, value: '42', revision: 2 });
    assert.match(h.document.querySelector('.control-subtitle').textContent, /Read failed/);
    assert.equal(h.document.querySelector('.switch').getAttribute('aria-checked'), 'false');
    await h.click('#detach'); await h.click('#attach');
    emit({ enabled: true, value: '7', revision: 1 });
    assert.match(h.document.querySelector('.control-subtitle').textContent, /7/);
  } finally { h.dom.window.close(); }
});

test('an action finishing during a pending poll requests one fresh status and rejects the old state', async () => {
  const h = await setup();
  try {
    await h.click('.game-card'); await h.click('#attach');
    const old = structuredClone(h.state.runtime);
    let resolve;
    h.state.statusHook = () => new Promise(complete => { resolve = complete; });
    h.state.poll(); await settle();
    const before = h.state.statusRequests;
    await h.click('.switch');
    assert.equal(h.state.statusRequests, before);
    h.state.statusHook = null;
    resolve(old); await settle(); await settle();
    assert.equal(h.state.statusRequests, before + 1);
    assert.equal(h.document.querySelector('.switch').getAttribute('aria-checked'), 'true');
  } finally { h.dom.window.close(); }
});

for (const next of ['reattachment', 'completed action']) {
  test(`a delayed status rejection cannot invalidate ${next}`, async () => {
    const h = await setup();
    try {
      await h.click('.game-card'); await h.click('#attach');
      let reject;
      h.state.statusHook = () => new Promise((_, fail) => { reject = fail; });
      h.state.poll(); await settle();
      h.state.statusHook = null;
      if (next === 'reattachment') { await h.click('#detach'); await h.click('#attach'); }
      else await h.click('.switch');
      reject(new Error('Earlier status request timed out')); await settle(); await settle();
      assert.equal(h.document.querySelector('#connection-error').hidden, true);
      assert.equal(h.document.querySelector('.switch').disabled, false);
      assert.equal(h.document.querySelector('#detach').hidden, false);
      if (next === 'completed action') assert.equal(h.document.querySelector('.switch').getAttribute('aria-checked'), 'true');
    } finally { h.dom.window.close(); }
  });
}

test('a status response from the failed connection cannot revive controls after reconnecting', async () => {
  const h = await setup();
  try {
    await h.click('.game-card'); await h.click('#attach'); await h.click('.switch');
    const stale = structuredClone(h.state.runtime);
    let resolve;
    h.state.statusHook = () => new Promise(complete => { resolve = complete; });
    h.state.poll(); await settle();
    h.state.statusHook = null;
    h.state.listener({ name: 'launcher.connection', data: { connected: false, message: 'Fixture connection ended' } });
    await h.click('#reconnect');
    resolve(stale); await settle();
    assert.equal(h.document.querySelector('.switch').disabled, true);
    assert.equal(h.document.querySelector('.switch').getAttribute('aria-checked'), 'false');
  } finally { h.dom.window.close(); }
});

test('failed reconnect keeps recovery available without enabling controls', async () => {
  const h = await setup();
  try {
    await h.click('.game-card');
    h.state.listener({ name: 'launcher.connection', data: { connected: false, message: 'Fixture connection ended' } });
    h.state.reconnectError = 'Previous runtime could not be stopped';
    await h.click('#reconnect');
    assert.equal(h.document.querySelector('#connection-error').hidden, false);
    assert.equal(h.document.querySelector('#connection-error-message').textContent, h.state.reconnectError);
    assert.equal(h.document.querySelector('#reconnect').disabled, false);
    assert.equal(h.document.querySelector('.switch').disabled, true);
  } finally { h.dom.window.close(); }
});

test('a stale library response cannot remove or detach the freshly reconnected trainer', async () => {
  const h = await setup();
  try {
    await h.click('.game-card'); await h.click('#attach');
    let resolve;
    h.state.libraryHook = () => new Promise(complete => { resolve = complete; });
    h.state.poll(); await settle();
    h.state.libraryHook = null;
    h.state.listener({ name: 'launcher.connection', data: { connected: false, message: 'Fixture connection ended' } });
    await h.click('#reconnect'); await h.click('#attach');
    const before = h.state.calls.length;
    resolve({ trainers: [] }); await settle();
    assert.deepEqual(h.state.calls.slice(before), []);
    assert.equal(h.document.querySelector('#detail-view').hidden, false);
    assert.equal(h.document.querySelector('.switch').disabled, false);
    assert.equal(h.document.querySelector('.game-card h2').textContent, 'Fixture trainer');
  } finally { h.dom.window.close(); }
});

const runId = 'bbbbbbbb-1111-2222-3333-444444444444';
const otherRunId = 'cccccccc-1111-2222-3333-444444444444';
const timestamp = '2026-10-26T10:00:00Z';
function run(overrides = {}) { return { runId, trainerId: id, controlId, controlName: 'Inspect status', startedAt: timestamp, status: { running: true, state: 'running' }, revision: 1, generation: 1, ...overrides }; }
function log(sequence = 1, message = 'Fixture result', overrides = {}) { return { runId, trainerId: id, controlId, controlName: 'Inspect status', timestamp, sequence, message, revision: sequence + 1, generation: 1, ...overrides }; }
function observation(value, overrides = {}) { return { runId, trainerId: id, controlId, controlName: 'Inspect status', timestamp, key: 'god-mode', label: 'God mode', value, subject: 'Character: Fixture captain', revision: 2, generation: 1, ...overrides }; }
async function setupScript() {
  const h = await setup();
  h.state.controls = [{ id: controlId, name: 'Inspect status', kind: 'Script' }];
  await h.click('.game-card'); await h.click('#attach');
  Object.assign(h.state.runtime, { scriptRevision: 0, scriptGeneration: 1, scriptLogs: [], scriptObservations: [] });
  return h;
}
function emitScript(h, name, data) {
  h.state.runtime.scriptRevision = Math.max(h.state.runtime.scriptRevision || 0, data.revision);
  h.state.runtime.scriptGeneration = data.generation;
  if (name === 'launcher.scriptRun') { h.state.runtime.scriptRun = structuredClone(data); h.state.runtime.script = structuredClone(data.status); }
  if (name === 'launcher.scriptLog') h.state.runtime.scriptLogs.push(structuredClone(data));
  if (name === 'launcher.scriptObservation') h.state.runtime.scriptObservations = [...h.state.runtime.scriptObservations.filter(item => item.key !== data.key), structuredClone(data)];
  h.state.listener({ name, data });
}

function emitToggle(h, state, revision, generation = 1, operationRunId = runId) {
  h.state.runtime.controls = [structuredClone(state)];
  h.state.runtime.scriptRevision = revision;
  h.state.runtime.scriptGeneration = generation;
  h.state.listener({ name: 'launcher.controlState', data: { runId: operationRunId, trainerId: id, state, revision, generation } });
}

test('internal mission story picker lists current names and applies the selected slot and checkbox', async t => {
  const controls = [{ id: controlId, kind: 'Script', name: 'Mission story unlocks', script: 'const string prefix = "hitman.story.";',
    parameters: [{ key: 'slot', label: 'Story number', kind: 'Number', useSlider: true, minimum: '0', maximum: '77', step: '1', defaultValue: '0' },
      { key: 'unlocked', label: 'Unlocked for this run', kind: 'Boolean', defaultValue: 'true' }] }];
  const h = await setup({ overlay: true, controls }); t.after(() => h.dom.window.close());
  Object.assign(h.state.runtime, { scriptGeneration: 1, scriptObservations: [], scriptLogs: [] });
  h.state.listener({ name: 'launcher.gameMenuMode', data: 'internal' });
  const key = action => h.state.listener({ name: 'launcher.gameMenuKey', data: action, menuRequest: 17 });
  const picker = h.document.querySelector('.script-input select');
  assert.equal(picker.value, '0');
  key('activate'); await settle(); await settle();
  assert.equal(h.state.calls.at(-1).inputs.slot, '0');
  emitScript(h, 'launcher.scriptRun', run());
  const report = (key, label, value, revision, extra = {}) => emitScript(h, 'launcher.scriptObservation', observation(value, { key, label, revision, subject: null, ...extra }));
  report('hitman.story.1', 'Unavailable story', 'Unavailable', 2);
  report('hitman.story.2', 'A Silver Tongue', 'Locked', 3);
  assert.equal(picker.options.length, 1, 'Partial lists cannot be selected.');
  report('hitman.stories', 'Mission stories', '2', 4);
  emitScript(h, 'launcher.scriptRun', run({ revision: 5, status: { running: false, state: 'completed' } }));
  assert.deepEqual(Array.from(picker.options, o => o.textContent), ['List or refresh mission stories', 'Unavailable story · Unavailable', 'A Silver Tongue · Locked']);
  key('increase');
  assert.equal(picker.value, '2'); assert.equal(h.document.querySelector('.script-input input[type=checkbox]').checked, false);
  key('field'); key('increase'); key('activate'); await settle(); await settle();
  assert.deepEqual({ ...h.state.calls.at(-1).inputs }, { slot: '2', unlocked: 'true' });
  report('hitman.story.2', 'A Silver Tongue', 'Unlocked', 6, { runId: otherRunId, subject: 'Applied' });
  assert.equal(picker.selectedOptions[0].textContent, 'A Silver Tongue · Unlocked');
  h.state.listener({ name: 'launcher.detached', data: { scriptGeneration: 2 } });
  assert.equal(picker.value, '0'); assert.equal(picker.options.length, 1);
});

test('mission story tiles show each story image and state and select the clicked story', async t => {
  const controls = [{ id: controlId, kind: 'Script', name: 'Mission stories', script: 'const string prefix = "hitman.story.";',
    parameters: [{ key: 'slot', label: 'Story number', kind: 'Number', useSlider: true, minimum: '0', maximum: '142', step: '1', defaultValue: '0' },
      { key: 'action', label: 'Action', kind: 'Choice', valueKind: 'Int32', defaultValue: '1',
        choices: [{ label: 'Complete story', value: '1' }, { label: 'Unlock in notebook', value: '2' }, { label: 'Lock in notebook', value: '3' }] }] }];
  const h = await setup({ overlay: true, controls }); t.after(() => h.dom.window.close());
  const requested = [];
  h.dom.window.trainer.image = async (pack, key) => { requested.push([pack, key]); return key === '00471174872626f8' ? 'data:image/jpeg;base64,/9j/' : null; };
  Object.assign(h.state.runtime, { scriptGeneration: 1, scriptObservations: [], scriptLogs: [] });
  const grid = h.document.querySelector('.story-grid'), picker = h.document.querySelector('.script-input select');
  assert.ok(grid?.hidden, 'the grid waits for a complete story list');
  emitScript(h, 'launcher.scriptRun', run());
  const report = (key, label, value, revision, subject = null, extra = {}) =>
    emitScript(h, 'launcher.scriptObservation', observation(value, { key, label, revision, subject, ...extra }));
  report('hitman.story.1', 'Playing with Fire', 'Locked', 2, 'tile:00471174872626F8');
  report('hitman.story.2', 'Lights Out', 'Completed', 3, 'tile:0000000000000001');
  report('hitman.story.3', 'A Quick Break', 'Failed', 4);
  report('hitman.stories', 'Mission stories', '3', 5);
  emitScript(h, 'launcher.scriptRun', run({ revision: 6, status: { running: false, state: 'completed' } }));
  await settle(); await settle();
  const tiles = Array.from(grid.querySelectorAll('.story-tile'));
  assert.equal(grid.hidden, false);
  assert.deepEqual(tiles.map(tile => tile.getAttribute('aria-label')), ['Playing with Fire: Locked', 'Lights Out: Completed', 'A Quick Break: Failed']);
  assert.deepEqual(tiles.map(tile => tile.querySelector('.story-tile-badge').textContent), ['Locked', '✓ Completed', '✕ Failed']);
  assert.deepEqual(tiles.map(tile => tile.disabled), [false, true, true], 'finished and failed stories cannot be chosen again');
  assert.deepEqual(requested, [['hitman-story-tiles', '00471174872626f8'], ['hitman-story-tiles', '0000000000000001']]);
  assert.equal(tiles[0].querySelector('img')?.src, 'data:image/jpeg;base64,/9j/', 'a packed tile shows its image');
  assert.equal(tiles[1].querySelector('img'), null, 'a key missing from the pack keeps the plain tile');
  tiles[1].click(); assert.equal(picker.value, '0', 'a completed tile is not selectable');
  const callsBefore = h.state.calls.length;
  tiles[0].click();
  assert.equal(picker.value, '1'); assert.ok(tiles[0].classList.contains('selected') && !tiles[2].classList.contains('selected'));
  assert.equal(tiles[0].querySelector('.story-tile-badge').textContent, 'Click again to complete', 'the first click only arms the tile');
  assert.equal(h.state.calls.length, callsBefore, 'one click never completes a story');
  tiles[0].click(); await settle(); await settle();
  assert.deepEqual({ ...h.state.calls.at(-1).inputs }, { slot: '1', action: '1' }, 'the second click runs Complete story for that tile');
  assert.equal(h.document.querySelectorAll('.script-input select')[1].value, '1', 'the form keeps its own action');
  report('hitman.story.1', 'Playing with Fire', 'Completed', 7, 'Applied', { runId: otherRunId });
  const updated = grid.querySelector('.story-tile');
  assert.equal(updated.getAttribute('aria-label'), 'Playing with Fire: Completed');
  await settle();
  assert.equal(updated.querySelector('img')?.src, 'data:image/jpeg;base64,/9j/', 'an applied row keeps the image from its list row');
});

test('challenge tiles show one category with ticks, counters and menu images', async t => {
  const controls = [{ id: controlId, kind: 'Script', name: 'View mission challenges', script: 'ReportState("hitman.challenge." + number, name, state);',
    parameters: [{ key: 'category', label: 'Category', kind: 'Choice', valueKind: 'Int32', defaultValue: '1',
      choices: [{ label: 'Signature kills', value: '1' }, { label: 'Discovery', value: '2' }] },
      { key: 'challenge', label: 'Challenge to complete', kind: 'Number', valueKind: 'Int32', defaultValue: '0', minimum: '0', maximum: '60', step: '1' }] }];
  const h = await setup({ overlay: true, controls }); t.after(() => h.dom.window.close());
  const requested = [];
  h.dom.window.trainer.image = async (pack, key) => { requested.push([pack, key]); return key === 'challenges.paris.speech.jpg' ? 'data:image/jpeg;base64,/9j/' : null; };
  Object.assign(h.state.runtime, { scriptGeneration: 1, scriptObservations: [], scriptLogs: [] });
  const grid = h.document.querySelector('.challenge-grid'), title = h.document.querySelector('.tile-grid-title');
  assert.ok(grid?.hidden && title?.hidden, 'the grid waits for a category');
  emitScript(h, 'launcher.scriptRun', run());
  const report = (key, label, value, revision, subject = null) =>
    emitScript(h, 'launcher.scriptObservation', observation(value, { key, label, revision, subject }));
  report('hitman.challenge.1', 'Speechless', 'Completed', 2, 'ctile:challenges.paris.speech.jpg');
  report('hitman.challenge.2', 'Versatile Assassin', '1/5', 3, 'ctile:challenges.paris.versatile.jpg');
  report('hitman.challenge.3', 'Mission Story - Lights Out', 'Incomplete', 4, 'ctile:../outside;complete');
  report('hitman.challenges', 'Signature kills', '3', 5, '1 of 3 completed');
  emitScript(h, 'launcher.scriptRun', run({ revision: 6, status: { running: false, state: 'completed' } }));
  await settle(); await settle();
  const tiles = Array.from(grid.querySelectorAll('.challenge-tile'));
  assert.equal(grid.hidden, false); assert.equal(title.textContent, 'Signature kills · 1 of 3 completed');
  assert.deepEqual(tiles.map(tile => tile.getAttribute('aria-label')),
    ['Speechless: Completed', 'Versatile Assassin: 1/5', 'Mission Story - Lights Out: Incomplete']);
  assert.deepEqual(tiles.map(tile => tile.querySelector('.story-tile-badge').textContent), ['✓ Completed', '1/5', 'Incomplete']);
  assert.deepEqual(tiles.map(tile => tile.classList.contains('completed')), [true, false, false]);
  assert.deepEqual(tiles.map(tile => tile.classList.contains('completable')), [false, false, false],
    'a malformed tile key disables completion as well as the image');
  assert.deepEqual(requested, [['hitman-challenge-tiles', 'challenges.paris.speech.jpg'], ['hitman-challenge-tiles', 'challenges.paris.versatile.jpg']],
    'only well-formed tile keys reach the image pack');
  assert.equal(tiles[0].querySelector('img')?.src, 'data:image/jpeg;base64,/9j/');
  const results = h.document.getElementById('script-results')?.textContent || '';
  assert.ok(!results.includes('Versatile Assassin'), 'individual challenge tiles are not repeated in the results list');
  emitScript(h, 'launcher.scriptRun', run({ runId: otherRunId, revision: 7 }));
  emitScript(h, 'launcher.scriptObservation', observation('Incomplete', { runId: otherRunId, key: 'hitman.challenge.1', label: 'Mission Story - Lights Out', revision: 8, subject: 'ctile:challenges.paris.lights.jpg;complete' }));
  emitScript(h, 'launcher.scriptObservation', observation('1/5', { runId: otherRunId, key: 'hitman.challenge.2', label: 'Versatile Assassin', revision: 9, subject: 'ctile:challenges.paris.versatile.jpg' }));
  emitScript(h, 'launcher.scriptObservation', observation('2', { runId: otherRunId, key: 'hitman.challenges', label: 'Feats', revision: 10, subject: '0 of 2 completed' }));
  emitScript(h, 'launcher.scriptRun', run({ runId: otherRunId, revision: 11, status: { running: false, state: 'completed' } }));
  await settle(); await settle();
  const [story, feat] = grid.querySelectorAll('.challenge-tile');
  assert.ok(story.classList.contains('completable') && !feat.classList.contains('completable'));
  const callsBefore = h.state.calls.length;
  feat.click(); await settle();
  assert.equal(h.state.calls.length, callsBefore, 'a challenge the server decides never runs the control');
  assert.match(h.document.body.textContent, /can.t be completed from the trainer/);
  story.click(); await settle();
  assert.equal(h.state.calls.length, callsBefore, 'the first click only arms a completable challenge');
  assert.equal(story.querySelector('.story-tile-badge').textContent, 'Click again to complete');
  story.click(); await settle(); await settle();
  assert.deepEqual({ ...h.state.calls.at(-1).inputs }, { category: '1', challenge: '1' }, 'the second click runs the control for that tile');
  h.state.listener({ name: 'launcher.detached', data: { scriptGeneration: 2 } });
  await settle();
  assert.ok(grid.hidden && grid.children.length === 0, 'detaching clears the mission-specific tiles');
});

test('mission item tiles show the mission items with images and give one on click', async t => {
  const controls = [{ id: controlId, kind: 'Script', name: 'Mission items', script: 'ReportState("hitman.item." + number, Name(row), state, "itile:" + Id(row));',
    parameters: [{ key: 'item', label: 'Item to give', kind: 'Number', valueKind: 'Int32', defaultValue: '0', minimum: '0', maximum: '60', step: '1' }] }];
  const h = await setup({ overlay: true, controls }); t.after(() => h.dom.window.close());
  const requested = [];
  const dongle = '55d34557-5b46-422f-84ce-7bb13cfcef96', phone = '48f0f3c6-da62-4f49-a17a-f6096fd951b4';
  h.dom.window.trainer.image = async (pack, key) => { requested.push([pack, key]); return key === dongle ? 'data:image/jpeg;base64,/9j/' : null; };
  Object.assign(h.state.runtime, { scriptGeneration: 1, scriptObservations: [], scriptLogs: [] });
  const grid = h.document.querySelector('.item-grid'), title = h.document.querySelector('.tile-grid-title');
  assert.ok(grid?.hidden && title?.hidden, 'the grid waits for the list');
  emitScript(h, 'launcher.scriptRun', run());
  const report = (key, label, value, revision, subject = null) =>
    emitScript(h, 'launcher.scriptObservation', observation(value, { key, label, revision, subject }));
  report('hitman.item.1', 'Auction Password Dongle', 'Available', 2, 'itile:' + dongle);
  report('hitman.item.2', 'Helmuts Phone', 'In inventory', 3, 'itile:' + phone);
  report('hitman.item.3', 'Odd Item', 'Available', 4, 'itile:../outside');
  report('hitman.items', 'Mission items', '3', 5, '3 items in this mission');
  emitScript(h, 'launcher.scriptRun', run({ revision: 6, status: { running: false, state: 'completed' } }));
  await settle(); await settle();
  const tiles = Array.from(grid.querySelectorAll('.item-tile'));
  assert.equal(grid.hidden, false);
  assert.equal(title.textContent, 'Mission items · 3 items in this mission · click one to give it to 47');
  assert.deepEqual(tiles.map(tile => tile.querySelector('.story-tile-badge').textContent), ['Give', '✓ In inventory', 'Give']);
  assert.deepEqual(tiles.map(tile => tile.classList.contains('carried')), [false, true, false]);
  assert.deepEqual(requested, [['hitman-item-tiles', dongle], ['hitman-item-tiles', phone]], 'only repository IDs reach the item image pack');
  assert.equal(tiles[0].querySelector('img')?.src, 'data:image/jpeg;base64,/9j/');
  const results = h.document.getElementById('script-results')?.textContent || '';
  assert.ok(!results.includes('Helmuts Phone'), 'individual item tiles are not repeated in the results list');
  const callsBefore = h.state.calls.length;
  tiles[1].click(); await settle(); await settle();
  assert.equal(h.state.calls.length, callsBefore + 1, 'one click gives the item');
  assert.deepEqual({ ...h.state.calls.at(-1).inputs }, { item: '2' }, 'the click runs the control for that tile');
  h.state.listener({ name: 'launcher.detached', data: { scriptGeneration: 2 } });
  await settle();
  assert.ok(grid.hidden && grid.children.length === 0, 'detaching clears the mission-specific item tiles');
});

test('script toggles remain unknown while applying and commit only the completed on or off action', async () => {
  const h = await setup();
  try {
    h.state.controls = [{ id: controlId, name: 'God mode', kind: 'ScriptToggle' }];
    await h.click('.game-card'); await h.click('#attach');
    Object.assign(h.state.runtime, { scriptRevision: 0, scriptGeneration: 1, scriptLogs: [], scriptObservations: [] });
    assert.match(h.document.querySelector('.control-subtitle').textContent, /Unknown/);
    assert.equal(h.document.querySelector('.script-toggle-off').hidden, false);
    h.dom.window.trainer.activate = async value => {
      h.state.calls.push(value);
      emitScript(h, 'launcher.scriptRun', run({ toggleEnabled: value.enabled }));
      emitToggle(h, { controlId, enabled: false, stateKnown: false, busy: true }, 1);
    };
    await h.click('.switch');
    assert.equal(h.state.calls.at(-1).enabled, true);
    assert.equal(h.document.querySelector('.switch').getAttribute('aria-checked'), 'false');
    assert.equal(h.document.querySelector('.switch').disabled, true);
    assert.match(h.document.querySelector('.control-subtitle').textContent, /Applying on · state unknown/);
    assert.equal(h.document.querySelector('.control-subtitle').classList.contains('active'), false);
    emitScript(h, 'launcher.scriptRun', run({ toggleEnabled: true, revision: 2, status: { running: false, state: 'completed' } }));
    emitToggle(h, { controlId, enabled: true, stateKnown: true, busy: false, appliedAt: timestamp }, 2);
    assert.equal(h.document.querySelector('.switch').getAttribute('aria-checked'), 'true');
    assert.match(h.document.querySelector('.control-subtitle').textContent, /Last applied: On/);
    assert.equal(h.document.querySelector('.script-toggle-off').hidden, true);
    h.dom.window.trainer.activate = async value => { h.state.calls.push(value); };
    await h.click('.switch');
    assert.equal(h.state.calls.at(-1).enabled, false);
  } finally { h.dom.window.close(); }
});

test('failed script toggles show unknown and retain an explicit off action without accepting old session events', async () => {
  const h = await setup();
  try {
    h.state.controls = [{ id: controlId, name: 'God mode', kind: 'ScriptToggle' }];
    await h.click('.game-card'); await h.click('#attach');
    Object.assign(h.state.runtime, { scriptRevision: 0, scriptGeneration: 2, scriptLogs: [], scriptObservations: [] });
    emitScript(h, 'launcher.scriptRun', run({ toggleEnabled: false, generation: 2, revision: 3, status: { running: false, state: 'failed', error: 'Partial off failure' } }));
    emitToggle(h, { controlId, enabled: true, stateKnown: false, busy: false, error: 'Partial off failure', appliedAt: timestamp }, 3, 2);
    assert.equal(h.document.querySelector('.switch').getAttribute('aria-checked'), 'false');
    assert.match(h.document.querySelector('.control-subtitle').textContent, /Unknown.*Partial off failure/);
    h.dom.window.trainer.activate = async value => { h.state.calls.push(value); };
    await h.click('.script-toggle-off');
    assert.equal(h.state.calls.at(-1).enabled, false);
    h.state.listener({ name: 'launcher.controlState', data: { runId, trainerId: id, state: { controlId, enabled: true, stateKnown: true }, revision: 999, generation: 1 } });
    assert.equal(h.document.querySelector('.switch').getAttribute('aria-checked'), 'false');
    await h.click('#detach');
    assert.match(h.document.querySelector('.control-subtitle').textContent, /Unknown/);
    assert.equal(h.document.querySelector('.script-toggle-off').disabled, true);
  } finally { h.dom.window.close(); }
});

test('an off script keeps changed-build gating even when its last applied state was on', async () => {
  const h = await setup();
  try {
    h.state.controls = [{ id: controlId, name: 'Custom toggle', kind: 'ScriptToggle' }];
    h.state.buildMatches = false;
    h.state.compatibleControlIds = ['d5678b7f-69f3-49aa-8e56-95b8110f7e8a'];
    await h.click('.game-card'); await h.click('#attach');
    emitToggle(h, { controlId, enabled: true, stateKnown: true, busy: false, appliedAt: timestamp }, 1);
    assert.equal(h.document.querySelector('.switch').getAttribute('aria-checked'), 'true');
    assert.equal(h.document.querySelector('.switch').disabled, true);
    assert.match(h.document.querySelector('.control-subtitle').textContent, /review in Maker/);
  } finally { h.dom.window.close(); }
});

test('script output opens above controls, preserves plain text, and supports copy and clear without replay', async () => {
  const h = await setupScript();
  try {
    let copied;
    Object.defineProperty(h.dom.window.navigator, 'clipboard', { value: { writeText: async text => { copied = text; } }, configurable: true });
    emitScript(h, 'launcher.scriptRun', run());
    emitScript(h, 'launcher.scriptLog', log(1, '<img src=x onerror=alert(1)> God mode: OFF'));
    emitScript(h, 'launcher.scriptRun', run({ revision: 3, status: { running: false, state: 'completed' } }));
    assert.equal(h.document.querySelector('#script-results').open, true);
    assert.ok(h.document.querySelector('#script-feedback').compareDocumentPosition(h.document.querySelector('#controls')) & h.dom.window.Node.DOCUMENT_POSITION_FOLLOWING);
    assert.equal(h.document.querySelector('#script-log img'), null);
    assert.match(h.document.querySelector('#script-log').textContent, /Inspect status/);
    assert.match(h.document.querySelector('#script-log').textContent, /God mode: OFF/);
    assert.equal(h.document.querySelector('.control-subtitle').textContent, 'Completed');
    assert.equal(h.document.querySelectorAll('.script-observation').length, 0);
    await h.click('#copy-script-log');
    assert.match(copied, /Inspect status/); assert.match(copied, /<img src=x/);
    h.dom.window.navigator.clipboard.writeText = async () => { throw new Error('Clipboard unavailable'); };
    await h.click('#copy-script-log');
    assert.match(h.document.querySelector('#toast').textContent, /select and copy/);
    await h.click('#clear-script-log');
    h.state.poll(); await settle(); await settle();
    assert.equal(h.document.querySelectorAll('.script-log-entry').length, 0);
    assert.equal(h.document.querySelector('#script-log-empty').textContent, 'Log cleared.');
    emitScript(h, 'launcher.scriptLog', log(2, 'New output', { revision: 4 }));
    assert.equal(h.document.querySelectorAll('.script-log-entry').length, 1);
    assert.match(h.document.querySelector('#script-log').textContent, /New output/);
  } finally { h.dom.window.close(); }
});

test('completed scripts without output report completion without inventing game state', async () => {
  const h = await setupScript();
  try {
    emitScript(h, 'launcher.scriptRun', run({ controlName: 'Enable god mode', status: { running: false, state: 'completed' } }));
    assert.equal(h.document.querySelector('.control-subtitle').textContent, 'Completed');
    assert.equal(h.document.querySelector('#script-log-empty').textContent, 'Completed without log output.');
    assert.equal(h.document.querySelectorAll('.script-observation').length, 0);
    assert.equal(h.document.querySelector('#script-results').open, true);
  } finally { h.dom.window.close(); }
});

test('script exceptions remain visible in the results panel and on the correct control', async () => {
  const h = await setupScript();
  try {
    emitScript(h, 'launcher.scriptRun', run({ status: { running: false, state: 'failed', error: 'No controlled character <script>bad()</script>' } }));
    assert.equal(h.document.querySelector('#script-result-label').textContent, 'Failed');
    assert.match(h.document.querySelector('#script-run-error').textContent, /No controlled character/);
    assert.equal(h.document.querySelector('#script-run-error script'), null);
    assert.match(h.document.querySelector('.control-subtitle').textContent, /^Failed/);
    assert.equal(h.document.querySelector('#script-results').open, true);
  } finally { h.dom.window.close(); }
});

test('activation rejection is retained as a failed script result', async () => {
  const h = await setupScript();
  try {
    h.dom.window.trainer.activate = async () => { throw new Error('Script compilation failed'); };
    await h.click('.control-action');
    assert.match(h.document.querySelector('#script-run-error').textContent, /compilation failed/);
    assert.match(h.document.querySelector('.control-subtitle').textContent, /^Failed/);
  } finally { h.dom.window.close(); }
});

test('actual observations survive completion and follow newer revisions despite clock rollback', async () => {
  const h = await setupScript();
  try {
    emitScript(h, 'launcher.scriptRun', run());
    emitScript(h, 'launcher.scriptObservation', observation('ON'));
    assert.match(h.document.querySelector('.script-observation').textContent, /God mode: ON/);
    assert.match(h.document.querySelector('.script-observation').textContent, /Fixture captain/);
    assert.match(h.document.querySelector('.script-observation').textContent, /Last checked/);
    emitScript(h, 'launcher.scriptRun', run({ revision: 3, status: { running: false, state: 'completed' } }));
    assert.match(h.document.querySelector('.script-observation').textContent, /God mode: ON/);
    emitScript(h, 'launcher.scriptRun', run({ runId: otherRunId, controlName: 'Disable god mode', startedAt: '2026-10-26T09:59:00Z', revision: 4 }));
    emitScript(h, 'launcher.scriptObservation', observation('OFF', { runId: otherRunId, timestamp: '2026-10-26T09:59:01Z', revision: 5 }));
    emitScript(h, 'launcher.scriptRun', run({ runId: otherRunId, controlName: 'Disable god mode', startedAt: '2026-10-26T09:59:00Z', revision: 6, status: { running: false, state: 'completed' } }));
    assert.match(h.document.querySelector('.script-observation').textContent, /God mode: OFF/);
    assert.match(h.document.querySelector('#script-run-summary').textContent, /Disable god mode/);
    assert.equal(h.document.querySelector('.script-observation').classList.contains('stale'), false);
  } finally { h.dom.window.close(); }
});

test('older polls and cross-trainer events cannot replace newer observed state', async () => {
  const h = await setupScript();
  try {
    emitScript(h, 'launcher.scriptRun', run());
    const stale = structuredClone(h.state.runtime);
    stale.scriptObservations = [observation('OFF', { revision: 1 })];
    let resolve;
    h.state.statusHook = () => new Promise(complete => { resolve = complete; });
    h.state.poll(); await settle();
    h.state.statusHook = null;
    emitScript(h, 'launcher.scriptObservation', observation('ON', { revision: 3 }));
    h.state.listener({ name: 'launcher.scriptObservation', data: observation('WRONG TRAINER', { trainerId: 'dddddddd-1111-2222-3333-444444444444', revision: 99 }) });
    resolve(stale); await settle();
    assert.match(h.document.querySelector('.script-observation').textContent, /God mode: ON/);
    assert.doesNotMatch(h.document.querySelector('.script-observation').textContent, /WRONG TRAINER|God mode: OFF/);
  } finally { h.dom.window.close(); }
});

test('detach and reconnect leave observations explicitly unverified until a new check', async () => {
  const h = await setupScript();
  try {
    emitScript(h, 'launcher.scriptRun', run());
    emitScript(h, 'launcher.scriptObservation', observation('ON'));
    h.state.runtime = {};
    h.state.listener({ name: 'launcher.detached', data: { scriptRevision: 3, scriptGeneration: 2 } });
    assert.match(h.document.querySelector('.script-observation').textContent, /Not verified/);
    await h.click('#attach');
    h.state.listener({ name: 'launcher.scriptObservation', data: observation('OFF', { revision: 2, generation: 1 }) });
    assert.match(h.document.querySelector('.script-observation').textContent, /Last known: ON/);
    assert.match(h.document.querySelector('.script-observation').textContent, /Not verified/);
    h.state.listener({ name: 'launcher.connection', data: { connected: false, message: 'Connection ended' } });
    await h.click('#reconnect'); await h.click('#attach');
    assert.match(h.document.querySelector('.script-observation').textContent, /Not verified/);
    Object.assign(h.state.runtime, { scriptRevision: 0, scriptGeneration: 1, scriptLogs: [], scriptObservations: [] });
    emitScript(h, 'launcher.scriptRun', run({ runId: otherRunId, revision: 1, generation: 1 }));
    emitScript(h, 'launcher.scriptObservation', observation('OFF', { runId: otherRunId, revision: 2, generation: 1 }));
    assert.match(h.document.querySelector('.script-observation').textContent, /God mode: OFF/);
    assert.doesNotMatch(h.document.querySelector('.script-observation').textContent, /Not verified/);
  } finally { h.dom.window.close(); }
});

test('status replay renders bounded log history without duplicate entries or reopening unchanged results', async () => {
  const h = await setupScript();
  try {
    h.state.runtime.scriptRun = run({ revision: 300, status: { running: false, state: 'completed' } });
    h.state.runtime.scriptRevision = 300;
    h.state.runtime.scriptLogs = Array.from({ length: 260 }, (_, index) => log(index + 1, index === 259 ? 'x'.repeat(5000) : `Output ${index + 1}`));
    h.state.poll(); await settle(); await settle();
    assert.equal(h.document.querySelectorAll('.script-log-entry').length, 200);
    assert.equal(h.document.querySelector('.script-log-message').textContent, 'Output 61');
    assert.equal(h.document.querySelectorAll('.script-log-message')[199].textContent.length, 4096);
    assert.equal(h.document.querySelector('#script-log-limit').hidden, false);
    h.document.querySelector('#script-results').open = false;
    h.state.poll(); await settle(); await settle();
    assert.equal(h.document.querySelectorAll('.script-log-entry').length, 200);
    assert.equal(h.document.querySelector('#script-results').open, false);
    assert.equal(h.document.querySelector('#copy-script-log').disabled, true);
  } finally { h.dom.window.close(); }
});

test('backfilled script logs preserve existing rows, their order and a reader’s scroll position', async () => {
  const h = await setupScript();
  try {
    emitScript(h, 'launcher.scriptRun', run());
    emitScript(h, 'launcher.scriptLog', log(1, 'First'));
    emitScript(h, 'launcher.scriptLog', log(3, 'Third'));
    const list = h.document.querySelector('#script-log');
    const [first, third] = list.children;
    Object.defineProperties(list, { scrollHeight: { get: () => list.children.length * 100 }, clientHeight: { value: 100 } });
    list.scrollTop = 20;
    h.state.runtime.scriptLogs.push(log(2, 'Second'));
    h.state.poll(); await settle();
    assert.equal(list.children[0], first); assert.equal(list.children[2], third);
    assert.deepEqual([...list.querySelectorAll('pre')].map(line => line.textContent), ['First', 'Second', 'Third']);
    assert.equal(list.scrollTop, 20);
    list.scrollTop = list.scrollHeight - list.clientHeight;
    emitScript(h, 'launcher.scriptLog', log(4, 'Fourth'));
    assert.equal(list.scrollTop, list.scrollHeight);
  } finally { h.dom.window.close(); }
});

test('all 64 reported values survive a status replay and the least recently updated value expires first', async () => {
  const h = await setupScript();
  try {
    emitScript(h, 'launcher.scriptRun', run());
    h.state.runtime.scriptObservations = Array.from({ length: 64 }, (_, index) => observation('ON', { key: 'field-' + index, revision: index + 2 }));
    h.state.runtime.scriptRevision = 65;
    h.state.poll(); await settle();
    assert.equal(h.document.querySelectorAll('.script-observation').length, 64);
    h.document.querySelector('#script-results').open = false;
    h.state.poll(); await settle();
    assert.equal(h.document.querySelector('#script-results').open, false);
    const original = h.document.querySelector('[data-observation-key="field-0"]');
    const stringify = h.dom.window.JSON.stringify;
    let observationListCopies = 0;
    h.dom.window.JSON.stringify = (data, ...args) => {
      if (Array.isArray(data) && data.some(entry => entry?.key === 'field-0')) observationListCopies++;
      return stringify(data, ...args);
    };
    emitScript(h, 'launcher.scriptLog', log(1, 'Streaming output', { revision: 66 }));
    assert.equal(observationListCopies, 0, 'new log lines must not serialize all reported values');
    assert.equal(h.document.querySelector('[data-observation-key="field-0"]'), original);
    h.dom.window.JSON.stringify = stringify;
    emitScript(h, 'launcher.scriptObservation', observation('OFF', { key: 'field-0', revision: 67 }));
    emitScript(h, 'launcher.scriptObservation', observation('ON', { key: 'field-64', revision: 68 }));
    assert.equal(h.document.querySelectorAll('.script-observation').length, 64);
    assert.match(h.document.querySelector('[data-observation-key="field-0"]').textContent, /OFF/);
    assert.equal(h.document.querySelector('[data-observation-key="field-1"]'), null);
  } finally { h.dom.window.close(); }
});

test('a failed later run invalidates the previous ON reading and replay cannot restore verification', async () => {
  const h = await setupScript();
  try {
    emitScript(h, 'launcher.scriptRun', run());
    emitScript(h, 'launcher.scriptObservation', observation('ON'));
    emitScript(h, 'launcher.scriptRun', run({ revision: 3, status: { running: false, state: 'completed' } }));
    emitScript(h, 'launcher.scriptRun', run({ runId: otherRunId, controlName: 'Disable god mode', revision: 4 }));
    assert.equal(h.document.querySelector('.script-observation h3').textContent, 'God mode: Not verified');
    emitScript(h, 'launcher.scriptRun', run({ runId: otherRunId, controlName: 'Disable god mode', revision: 5, status: { running: false, state: 'failed', error: 'Character changed before readback' } }));
    h.state.poll(); await settle(); await settle();
    assert.equal(h.document.querySelector('.script-observation h3').textContent, 'God mode: Not verified');
    assert.match(h.document.querySelector('.script-observation').textContent, /Last known: ON/);
    assert.doesNotMatch(h.document.querySelector('.script-observation').textContent, /Reattach/);
    assert.match(h.document.querySelector('#script-run-error').textContent, /before readback/);
  } finally { h.dom.window.close(); }
});

for (const terminal of ['failed', 'stopped', 'timedOut']) {
  test(`an observation emitted before a ${terminal} result stays unverified through replay`, async () => {
    const h = await setupScript();
    try {
      emitScript(h, 'launcher.scriptRun', run());
      emitScript(h, 'launcher.scriptObservation', observation('ON'));
      emitScript(h, 'launcher.scriptRun', run({ revision: 3, status: { running: false, state: terminal } }));
      h.state.poll(); await settle(); await settle();
      assert.equal(h.document.querySelector('.script-observation h3').textContent, 'God mode: Not verified');
      assert.match(h.document.querySelector('.script-observation').textContent, /Last known: ON/);
    } finally { h.dom.window.close(); }
  });
}

test('legacy raw script states cannot revive an earlier run or show stale errors after versioned events', async () => {
  const h = await setupScript();
  try {
    emitScript(h, 'launcher.scriptRun', run({ status: { running: false, state: 'completed' } }));
    h.state.listener({ name: 'script.state', data: { running: true, state: 'running', runId } });
    assert.equal(h.document.querySelector('.control-subtitle').textContent, 'Completed');
    assert.equal(h.document.querySelector('#script-state').hidden, true);
    h.state.runtime = {};
    h.state.listener({ name: 'launcher.detached', data: { scriptRevision: 2, scriptGeneration: 2 } });
    await h.click('#attach');
    Object.assign(h.state.runtime, { scriptRevision: 2, scriptGeneration: 3, scriptLogs: [], scriptObservations: [] });
    emitScript(h, 'launcher.scriptRun', run({ runId: otherRunId, revision: 3, generation: 3 }));
    h.state.listener({ name: 'script.state', data: { running: false, state: 'failed', runId, error: 'Stale previous error' } });
    assert.equal(h.document.querySelector('.control-subtitle').textContent, 'Running');
    assert.equal(h.document.querySelector('#script-state').hidden, false);
    assert.doesNotMatch(h.document.querySelector('#toast').textContent, /Stale previous error/);
    assert.equal(h.document.querySelector('#script-run-error').hidden, true);
  } finally { h.dom.window.close(); }
});
