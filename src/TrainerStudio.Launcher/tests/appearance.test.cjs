'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const sources = ['electui-materials.js', 'material-motion.js', 'appearance.js'].map(name =>
  fs.readFileSync(path.join(__dirname, '../shared', name), 'utf8'));
const featured = ['dark', 'light', 'instrument', 'aqua_flow', 'frosted_quartz', 'liquid_chrome', 'molten_amber', 'gel_drop', 'bioluminescence', 'soap_film', 'lumen', 'tracer', 'blueprint', 'halftone', 'contour'];
const key = 'trainer-studio-appearance-v1';
const preferences = value => ({ controlHeight: 40, shadowStrength: 1, buttonRounding: null, fieldRounding: null, warning: null, danger: null, ...value });
const plain = value => JSON.parse(JSON.stringify(value));

function setup(t, { stored, reducedMotion = false, storageFailure = false, overlay = false, overlayClass = false } = {}) {
  const dom = new JSDOM('<!doctype html><html><body><button data-open-appearance>Appearance</button><input id="search"><dialog id="other-dialog"></dialog></body></html>', {
    url: 'https://studio.test/' + (overlay ? '?overlay=1&trainer=fixture' : ''), runScripts: 'outside-only'
  });
  t.after(() => dom.window.close());
  const w = dom.window;
  if (stored !== undefined) w.localStorage.setItem(key, stored);
  const mediaListeners = [];
  const media = { matches: reducedMotion, addEventListener(name, listener) { assert.equal(name, 'change'); mediaListeners.push(listener); } };
  w.matchMedia = query => { assert.equal(query, '(prefers-reduced-motion: reduce)'); return media; };
  let now = 0, nextFrame = 0;
  const frames = new Map();
  w.performance.now = () => now;
  w.requestAnimationFrame = callback => { frames.set(++nextFrame, callback); return nextFrame; };
  w.cancelAnimationFrame = id => frames.delete(id);
  if (storageFailure) Object.defineProperty(w, 'localStorage', { get() { throw new w.DOMException('Storage unavailable', 'SecurityError'); } });
  w.HTMLDialogElement.prototype.showModal = function () { this.open = true; };
  w.HTMLDialogElement.prototype.close = function () { if (this.open) { this.open = false; this.dispatchEvent(new w.Event('close')); } };
  if (overlayClass) w.document.body.classList.add('overlay-mode');
  const events = []; w.addEventListener('studio-appearance-change', event => events.push(plain(event.detail)));
  for (const source of sources) w.eval(source);
  w.document.dispatchEvent(new w.Event('DOMContentLoaded'));
  return { w, api: w.StudioAppearance, root: w.document.documentElement, events, document: w.document,
    query: selector => w.document.querySelector(selector),
    tick(ms) { now += ms; const pending = [...frames.values()]; frames.clear(); pending.forEach(callback => callback(now)); },
    reduce(value) { media.matches = value; for (const listener of mediaListeners) listener({ matches: value }); },
    storage(value, eventKey = key) { w.dispatchEvent(new w.StorageEvent('storage', { key: eventKey, newValue: value })); } };
}

test('appearance defaults are ready before opening a dialog and valid changes survive restart', t => {
  const h = setup(t);
  assert.deepEqual(plain(h.api.get()), preferences({ preset: 'dark', animations: true, speed: 1 }));
  assert.equal(h.root.dataset.uiPreset, 'dark'); assert.equal(h.root.dataset.uiMotion, 'on');
  assert.equal(h.root.style.getPropertyValue('--ui-duration'), '160ms');
  assert.equal(Object.isFrozen(h.api.get()), true);
  assert.equal(h.api.set({ preset: 'porcelain', speed: 2 }), true);
  assert.deepEqual(h.events.at(-1), preferences({ preset: 'porcelain', animations: true, speed: 2 }));
  const restarted = setup(t, { stored: h.w.localStorage.getItem(key) });
  assert.equal(restarted.root.dataset.uiPreset, 'porcelain');
  assert.equal(restarted.root.style.getPropertyValue('--ui-duration'), '80ms');
  assert.equal(restarted.root.style.getPropertyValue('--ui-fast-duration'), '50ms');
});

test('corrupt or unsupported saved preferences use defaults without overwriting the saved bytes', t => {
  for (const stored of ['{bad', 'null', '[]', '{}', JSON.stringify({ preset: 'dark', animations: true, speed: 1, extra: true }),
    JSON.stringify({ preset: 'unknown', animations: true, speed: 1 }), JSON.stringify({ preset: 'glass', animations: 'true', speed: 1 }),
    JSON.stringify({ preset: 'glass', animations: true, speed: .1 }), JSON.stringify({ preset: 'glass', animations: true, speed: 5 })]) {
    const h = setup(t, { stored });
    assert.deepEqual(plain(h.api.get()), preferences({ preset: 'dark', animations: true, speed: 1 }));
    assert.equal(h.w.localStorage.getItem(key), stored);
  }
});

test('invalid patches never change the active appearance, persisted settings, or change events', t => {
  const h = setup(t); h.api.set({ preset: 'instrument', speed: .25 });
  const before = h.w.localStorage.getItem(key), events = h.events.length;
  for (const value of [null, [], {}, { preset: 'missing' }, { animations: 1 }, { speed: '2' }, { speed: 0 }, { speed: 4.01 },
    { speed: Infinity }, { speed: NaN }, { extra: true }]) assert.equal(h.api.set(value), false);
  assert.equal(h.w.localStorage.getItem(key), before); assert.equal(h.events.length, events);
  assert.equal(h.root.dataset.uiPreset, 'instrument');
});

test('storage failures keep controls usable and report session-only changes', t => {
  const h = setup(t, { storageFailure: true });
  assert.equal(h.api.open(), true);
  h.query('[data-appearance-preset="frosted_quartz"]').click();
  assert.equal(h.root.dataset.uiPreset, 'frosted_quartz');
  assert.match(h.query('#appearance-status').textContent, /Applied for this window/);
  h.query('.appearance-done').click(); assert.equal(h.query('#appearance-dialog').open, false);
});

test('legacy appearance loads new control defaults without rewriting its stored record', t => {
  const stored = JSON.stringify({ preset: 'instrument', animations: false, speed: 2 });
  const h = setup(t, { stored });
  assert.deepEqual(plain(h.api.get()), preferences({ preset: 'instrument', animations: false, speed: 2 }));
  assert.equal(h.w.localStorage.getItem(key), stored);
  assert.equal(h.root.style.getPropertyValue('--ui-control-height'), '40px');
  assert.equal(h.root.style.getPropertyValue('--ui-button-rounding'), '');
});

test('density, depth, corner and status edits persist across presets, windows and reset', t => {
  const h = setup(t); h.api.open();
  h.query('[name=appearance-density][value="32"]').click();
  assert.equal(h.api.get().controlHeight, 32);
  for (const [key, value] of [['controlHeight', '53'], ['shadowStrength', '1.7'], ['buttonRounding', '18'], ['fieldRounding', '0'], ['danger', '#ab1234']]) {
    const input = h.query('#appearance-' + key); input.value = value; input.dispatchEvent(new h.w.Event('input'));
  }
  assert.equal(h.query('[name=appearance-density]:checked'), null);
  h.api.set({ preset: 'blueprint' });
  assert.equal(h.root.style.getPropertyValue('--ui-control-height'), '53px');
  assert.equal(h.root.style.getPropertyValue('--ui-shadow-strength'), '1.7');
  assert.equal(h.root.style.getPropertyValue('--ui-button-rounding'), '18px');
  assert.equal(h.root.style.getPropertyValue('--ui-field-rounding'), '0px');
  assert.equal(h.root.style.getPropertyValue('--ui-danger-override'), '#ab1234');
  const stored = h.w.localStorage.getItem(key);
  assert.deepEqual(plain(setup(t, { stored }).api.get()), plain(h.api.get()));
  const peer = setup(t); peer.storage(stored);
  assert.deepEqual(plain(peer.api.get()), plain(h.api.get()));
  h.query('#appearance-danger-reset').click();
  assert.equal(h.api.get().danger, null);
  assert.equal(h.root.style.getPropertyValue('--ui-danger-override'), '');
  h.query('.appearance-reset').click();
  assert.deepEqual(plain(h.api.get()), plain(h.api.defaults));
  assert.equal(h.root.style.getPropertyValue('--ui-button-rounding'), '');
  assert.equal(h.query('[name=appearance-density]:checked').value, '40');
});

test('out-of-range geometry and unsafe status colors never overwrite valid settings', t => {
  const h = setup(t); h.api.set({ shadowStrength: 0, controlHeight: 28, buttonRounding: 24 });
  const stored = h.w.localStorage.getItem(key);
  for (const patch of [{ controlHeight: 27 }, { controlHeight: 57 }, { controlHeight: '40' }, { shadowStrength: -1 },
    { shadowStrength: 2.1 }, { shadowStrength: NaN }, { fieldRounding: -1 }, { buttonRounding: 25 },
    { danger: 'red' }, { danger: '#abc' }, { warning: 'url(file://x)' }]) assert.equal(h.api.set(patch), false);
  assert.equal(h.w.localStorage.getItem(key), stored);
  h.storage(JSON.stringify({ ...JSON.parse(stored), controlHeight: 80 }));
  assert.equal(h.api.get().controlHeight, 28);
});

test('preset cards retain motion choices, expose selection, and restore focus on close', t => {
  const h = setup(t), trigger = h.query('[data-open-appearance]'); trigger.focus(); trigger.click();
  const dialog = h.query('#appearance-dialog'); assert.equal(dialog.open, true);
  assert.equal(dialog.getAttribute('aria-labelledby'), 'appearance-title');
  assert.equal(h.query('[aria-pressed="true"]').dataset.appearancePreset, 'dark');
  assert.equal(h.document.activeElement, h.query('[data-appearance-preset="dark"]'));
  const speed = h.query('#appearance-speed'); speed.value = '4'; speed.dispatchEvent(new h.w.Event('input', { bubbles: true }));
  assert.equal(h.query('#appearance-speed-value').textContent, '4\u00d7');
  assert.equal(h.root.style.getPropertyValue('--ui-duration'), '40ms');
  assert.deepEqual([...dialog.querySelectorAll('.appearance-family h3')].map(node => node.textContent), ['Essentials', 'Water & Glass', 'Metal & Resin', 'Optics', 'Light & Line']);
  assert.deepEqual([...dialog.querySelectorAll('[data-appearance-preset]')].map(node => node.dataset.appearancePreset), featured);
  assert.equal(h.query('[data-appearance-preset="dark"] .appearance-name').textContent, 'Launcher dark');
  for (const preset of featured) {
    h.query(`[data-appearance-preset="${preset}"]`).click();
    assert.equal(h.api.get().preset, preset); assert.equal(h.api.get().speed, 4);
    assert.equal(h.query('[aria-pressed="true"]').dataset.appearancePreset, preset);
    assert.equal(h.document.querySelectorAll('[data-appearance-preset][aria-pressed="true"]').length, 1);
    assert.equal(h.root.dataset.uiMaterial, h.query('[aria-pressed="true"]').dataset.uiMaterial);
  }
  h.query('.appearance-close').click(); assert.equal(h.document.activeElement, trigger);
});

test('a saved retired theme opens the curated picker with an accessible focus target', t => {
  for (const preset of ['vivid', 'glass', 'porcelain']) {
    const stored = JSON.stringify({ preset, animations: true, speed: .5 });
    const h = setup(t, { stored }); h.api.open();
    assert.equal(h.api.get().preset, preset);
    assert.equal(h.w.localStorage.getItem(key), stored);
    assert.equal(h.query('#appearance-legacy').hidden, false);
    assert.match(h.query('#appearance-legacy').textContent, new RegExp(preset, 'i'));
    assert.equal(h.document.activeElement.dataset.appearancePreset, 'dark');
    assert.equal(h.query('[data-appearance-preset][aria-pressed="true"]'), null);
    h.query('[data-appearance-preset="gel_drop"]').click();
    assert.equal(h.query('#appearance-legacy').hidden, true);
    assert.equal(h.api.get().speed, .5);
    assert.equal(h.root.classList.contains('ui-preset-' + preset), false);
    assert.equal(setup(t, { stored: h.w.localStorage.getItem(key) }).root.dataset.uiPreset, 'gel_drop');
  }
});

test('system reduced motion overrides feedback without replacing saved motion preferences', t => {
  const h = setup(t, { stored: JSON.stringify({ preset: 'vivid', animations: true, speed: .5 }), reducedMotion: true });
  assert.equal(h.root.dataset.uiMotion, 'off'); assert.equal(h.root.style.getPropertyValue('--ui-duration'), '0ms');
  assert.equal(h.query('#appearance-speed').disabled, true);
  assert.match(h.query('#appearance-motion-note').textContent, /system requests reduced motion/);
  assert.deepEqual(plain(h.api.get()), preferences({ preset: 'vivid', animations: true, speed: .5 }));
  h.reduce(false); assert.equal(h.root.dataset.uiMotion, 'on'); assert.equal(h.root.style.getPropertyValue('--ui-duration'), '320ms');
  h.query('#appearance-animations').click();
  assert.equal(h.api.get().animations, false); assert.equal(h.root.dataset.uiMotion, 'off');
  h.reduce(true); h.reduce(false); assert.equal(h.root.dataset.uiMotion, 'off');
  h.query('.appearance-reset').click();
  assert.deepEqual(plain(h.api.get()), preferences({ preset: 'dark', animations: true, speed: 1 }));
  assert.equal(h.query('#appearance-speed').disabled, false);
});

test('the modal contains app shortcuts but preserves range input keyboard defaults', t => {
  const h = setup(t); let appShortcuts = 0;
  h.document.addEventListener('keydown', () => { appShortcuts++; }); h.api.open();
  const input = h.query('#appearance-speed');
  const keydown = new h.w.KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true, cancelable: true });
  input.dispatchEvent(keydown);
  assert.equal(keydown.defaultPrevented, false); assert.equal(appShortcuts, 0);
  input.dispatchEvent(new h.w.KeyboardEvent('keydown', { key: 'k', ctrlKey: true, bubbles: true }));
  assert.equal(appShortcuts, 0);
  h.api.close(); h.query('#other-dialog').showModal();
  assert.equal(h.api.open(), false); assert.equal(h.query('#appearance-dialog').open, false);
});

test('storage events synchronize valid preferences, reject corrupt updates, and reset deleted preferences', t => {
  const h = setup(t);
  h.storage(JSON.stringify({ preset: 'glass', animations: false, speed: 3 }));
  assert.deepEqual(plain(h.api.get()), preferences({ preset: 'glass', animations: false, speed: 3 }));
  assert.equal(h.root.dataset.uiMotion, 'off'); assert.equal(h.query('#appearance-animations').checked, false);
  h.storage('{bad'); h.storage(JSON.stringify({ preset: 'light', animations: true, speed: 1 }), 'unrelated');
  assert.equal(h.api.get().preset, 'glass');
  h.storage(null); assert.deepEqual(plain(h.api.get()), preferences({ preset: 'dark', animations: true, speed: 1 }));
});

test('floating overlays retain their separate appearance settings and receive no app theme', t => {
  for (const options of [{ overlay: true }, { overlayClass: true }]) {
    const h = setup(t, { ...options, stored: JSON.stringify({ preset: 'porcelain', animations: false, speed: 4 }) });
    assert.equal(h.api, undefined); assert.equal(h.root.dataset.uiPreset, undefined);
    assert.equal(h.query('#appearance-dialog'), null); assert.equal(h.events.length, 0);
    assert.equal(h.root.dataset.uiMotion, 'off');
    h.document.body.dataset.overlayMaterial = 'gel_drop';
    h.storage(JSON.stringify({ preset: 'light', animations: true, speed: 2 }));
    assert.equal(h.root.dataset.uiMotion, 'on');
    assert.equal(h.root.style.getPropertyValue('--ui-duration'), '80ms');
    assert.equal(h.document.body.dataset.overlayMaterial, 'gel_drop');
  }
});

test('Aqua Flow paints separate primary presses at the field coordinates without touching input or child nodes', t => {
  const h = setup(t);
  const field = h.document.createElement('label'), input = h.query('#search');
  field.className = 'search-field'; h.document.body.append(field); field.append(input);
  field.getBoundingClientRect = () => ({ left: 20, top: 30, width: 100, height: 50 });
  input.value = 'local trainer'; input.focus(); input.setSelectionRange(1, 5);
  const press = (options = {}) => new h.w.PointerEvent('pointerdown', {
    bubbles: true, cancelable: true, clientX: 45, clientY: 40, button: 0, isPrimary: true, ...options
  });
  const ink = () => field.style.getPropertyValue('--aqua-crests');
  input.dispatchEvent(press()); h.tick(0); assert.equal(ink(), '');
  h.api.set({ preset: 'aqua_flow', speed: 4 });
  for (const options of [{ button: 1 }, { isPrimary: false }, { clientX: 121 }]) input.dispatchEvent(press(options));
  h.tick(0); assert.equal(ink(), '');
  const event = press(); assert.equal(input.dispatchEvent(event), true); assert.equal(event.defaultPrevented, false);
  h.tick(0); assert.match(ink(), /circle at 25\.00% 20\.00%/);
  const initial = ink(); h.tick(35); assert.notEqual(ink(), initial);
  input.dispatchEvent(press({ clientX: 75 })); h.tick(0);
  assert.match(ink(), /circle at 55\.00% 20\.00%/); assert.match(ink(), /circle at 25\.00% 20\.00%/);
  assert.deepEqual([...field.children], [input]); assert.equal(h.document.activeElement, input);
  assert.deepEqual([input.selectionStart, input.selectionEnd], [1, 5]);
  h.tick(190); assert.doesNotMatch(ink(), /circle at 25\.00%/); assert.match(ink(), /circle at 55\.00%/);
  h.tick(35); assert.equal(ink(), ''); assert.equal(field.classList.contains('aqua-wave-host'), false);
});

test('overlay water caps live waves, clears them when motion is disabled, and ignores other materials', t => {
  const h = setup(t, { overlay: true });
  const button = h.query('[data-open-appearance]'); button.getBoundingClientRect = () => ({ left: 0, top: 0, height: 50, width: 100 });
  const ink = () => button.style.getPropertyValue('--aqua-crests');
  const press = x => button.dispatchEvent(new h.w.PointerEvent('pointerdown', { bubbles: true, isPrimary: true, button: 0, clientX: x, clientY: 20 }));
  h.document.body.dataset.overlayMaterial = 'aqua_flow';
  for (let x = 1; x <= 9; x++) press(x);
  h.tick(0); assert.equal((ink().match(/radial-gradient/g) || []).length, 8);
  assert.doesNotMatch(ink(), /circle at 1\.00%/); assert.match(ink(), /circle at 9\.00%/);
  h.reduce(true); h.tick(5); assert.equal(ink(), '');
  press(10); h.tick(20); assert.equal(ink(), '');
  h.reduce(false); h.storage(JSON.stringify({ preset: 'dark', animations: false, speed: 1 }));
  press(11); h.tick(20); assert.equal(ink(), '');
  h.storage(null); press(12); h.tick(0); assert.match(ink(), /circle at 12\.00%/);
  h.document.body.dataset.overlayMaterial = 'frosted_quartz'; h.tick(5); assert.equal(ink(), '');
  press(13); h.tick(25); assert.equal(ink(), '');
});
