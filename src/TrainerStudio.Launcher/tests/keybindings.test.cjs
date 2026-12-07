'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { KeybindingStore, canonicalAccelerator, DEFAULT_OVERLAY_HOTKEY } = require('../keybindings.cjs');

const trainerId = '8b778e4a-8173-4be1-94ed-29b365b7909e';
const healthId = '72b09079-91fd-42d7-a078-0ff038cf421b';
const moneyId = '65d064cc-68fa-4210-a29a-ae9708343a5c';
const controls = [
  { id: healthId, name: 'Health', hotkey: 'Ctrl+F1', kind: 'Toggle' },
  { id: moneyId, name: 'Money', hotkey: 'F2', kind: 'Button' }
];
async function fixture(run) {
  const root = await fs.promises.mkdtemp(path.join(os.tmpdir(), 'trainer-keybindings-'));
  const file = path.join(root, 'settings', 'keybindings.json');
  try { await run(new KeybindingStore({ file }), file, root); }
  finally { await fs.promises.rm(root, { recursive: true, force: true }); }
}

test('canonical accelerators use fixed modifier and key casing without widening supported keys', () => {
  assert.equal(canonicalAccelerator('shift + ctrl + alt + pageup'), 'Control+Alt+Shift+PageUp');
  assert.equal(canonicalAccelerator('f12'), 'F12');
  assert.equal(canonicalAccelerator('alt + a'), 'Alt+A');
  for (const invalid of ['Control+Ctrl+A', 'Meta+F1', 'F25', 'Ctrl++', '', null, 2, 'a'.repeat(81)])
    assert.equal(canonicalAccelerator(invalid), null);
});

test('custom assignments persist independently from published controls and survive reload', () => fixture(async (store, file) => {
  const initial = store.effectiveControls(trainerId, controls);
  assert.equal(initial[0].hotkey, 'Control+F1');
  assert.equal(initial[0].customHotkey, false);
  const updated = await store.set(trainerId, healthId, 'Shift+Ctrl+H', controls);
  assert.equal(updated[0].hotkey, 'Control+Shift+H');
  assert.equal(updated[0].defaultHotkey, 'Ctrl+F1');
  assert.equal(updated[0].customHotkey, true);
  assert.equal(controls[0].hotkey, 'Ctrl+F1');
  assert.equal(new KeybindingStore({ file }).effectiveControls(trainerId.toUpperCase(), controls)[0].hotkey, 'Control+Shift+H');
  const copy = store.getOverrides(trainerId); copy[healthId] = 'F9';
  assert.equal(store.getOverrides(trainerId)[healthId], 'Control+Shift+H');
}));

test('disable and reset distinguish no key from the current published default', () => fixture(async (store, file) => {
  const disabled = await store.set(trainerId, healthId, '', controls);
  assert.equal(disabled[0].hotkey, ''); assert.equal(disabled[0].customHotkey, true);
  assert.equal(new KeybindingStore({ file }).effectiveControls(trainerId, controls)[0].hotkey, '');
  const republished = controls.map(item => item.id === healthId ? { ...item, hotkey: 'Alt+F3' } : item);
  const reset = await store.set(trainerId, healthId, null, republished);
  assert.equal(reset[0].hotkey, 'Alt+F3'); assert.equal(reset[0].customHotkey, false);
  assert.deepEqual(store.getOverrides(trainerId), {});
}));

test('duplicate effective bindings use canonical aliases and rejected edits preserve saved bytes', () => fixture(async (store, file) => {
  await store.set(trainerId, moneyId, 'Shift+Ctrl+F3', controls);
  const previous = await fs.promises.readFile(file, 'utf8');
  await assert.rejects(store.set(trainerId, healthId, 'control+shift+f3', controls), /already assigned to Money/);
  assert.equal(await fs.promises.readFile(file, 'utf8'), previous);
  await assert.rejects(store.set(trainerId, moneyId, 'ctrl+f1', controls), /already assigned to Health/);
  await store.set(trainerId, healthId, '', controls);
  await store.set(trainerId, moneyId, 'ctrl+f1', controls);
  await assert.rejects(store.set(trainerId, healthId, null, controls), /already assigned to Money/);
}));

test('invalid input and controls outside the current trainer cannot create settings', () => fixture(async (store, file) => {
  await assert.rejects(store.set(trainerId, trainerId, 'F4', controls), /not in the current trainer/);
  for (const key of [undefined, {}, 7, 'Command+F1']) await assert.rejects(store.set(trainerId, healthId, key, controls), /Supported modifiers/);
  assert.equal(fs.existsSync(file), false);
}));

test('concurrent edits serialize without losing other control assignments', () => fixture(async (store) => {
  await Promise.all([store.set(trainerId, healthId, 'F7', controls), store.set(trainerId, moneyId, 'F8', controls)]);
  assert.deepEqual(store.getOverrides(trainerId), { [healthId]: 'F7', [moneyId]: 'F8' });
  await assert.rejects(store.set(trainerId, healthId, 'F8', controls), /already assigned/);
  await store.set(trainerId, healthId, 'F9', controls);
  assert.equal(store.getOverrides(trainerId)[healthId], 'F9');
}));

test('overlay shortcut defaults preserve legacy files and custom assignments survive reload', () => fixture(async (store, file) => {
  assert.equal(DEFAULT_OVERLAY_HOTKEY, 'Control+Shift+Space');
  assert.deepEqual(store.getOverlayShortcut(), { hotkey: DEFAULT_OVERLAY_HOTKEY, defaultHotkey: DEFAULT_OVERLAY_HOTKEY, customHotkey: false });
  assert.equal(fs.existsSync(file), false);
  await store.set(trainerId, healthId, 'F7', controls);
  const previous = await fs.promises.readFile(file, 'utf8');
  assert.equal(store.getOverlayShortcut().hotkey, DEFAULT_OVERLAY_HOTKEY);
  assert.equal(await fs.promises.readFile(file, 'utf8'), previous);
  const updated = await store.setOverlayShortcut('shift + ctrl + f6');
  assert.deepEqual(updated, { hotkey: 'Control+Shift+F6', defaultHotkey: DEFAULT_OVERLAY_HOTKEY, customHotkey: true });
  assert.deepEqual(new KeybindingStore({ file }).getOverlayShortcut(), updated);
  assert.deepEqual(store.getOverrides(trainerId), { [healthId]: 'F7' });
}));

test('overlay shortcut can be disabled and reset without changing trainer assignments', () => fixture(async (store, file) => {
  await store.set(trainerId, healthId, 'F7', controls);
  const disabled = await store.setOverlayShortcut('');
  assert.equal(disabled.hotkey, ''); assert.equal(disabled.customHotkey, true);
  assert.equal(new KeybindingStore({ file }).getOverlayShortcut().hotkey, '');
  const reset = await store.setOverlayShortcut(null);
  assert.equal(reset.hotkey, DEFAULT_OVERLAY_HOTKEY); assert.equal(reset.customHotkey, false);
  assert.equal(Object.hasOwn(JSON.parse(await fs.promises.readFile(file, 'utf8')), 'overlayHotkey'), false);
  assert.deepEqual(store.getOverrides(trainerId), { [healthId]: 'F7' });
}));

test('overlay and trainer shortcut edits share a serialized write queue', () => fixture(async (store, file) => {
  await Promise.all([
    store.set(trainerId, healthId, 'F7', controls),
    store.setOverlayShortcut('Control+F9'),
    store.set(trainerId, moneyId, 'F8', controls)
  ]);
  const reloaded = new KeybindingStore({ file });
  assert.equal(reloaded.getOverlayShortcut().hotkey, 'Control+F9');
  assert.deepEqual(reloaded.getOverrides(trainerId), { [healthId]: 'F7', [moneyId]: 'F8' });
  await store.set(trainerId, healthId, null, controls);
  assert.equal(store.getOverlayShortcut().hotkey, 'Control+F9');
}));

test('invalid overlay shortcut edits preserve the saved document and allow later valid saves', () => fixture(async (store, file) => {
  await store.setOverlayShortcut('F8');
  const previous = await fs.promises.readFile(file, 'utf8');
  for (const key of [undefined, {}, 7, 'Meta+F1', 'F25', 'Control+Ctrl+F6']) {
    await assert.rejects(store.setOverlayShortcut(key), /Supported modifiers/);
    assert.equal(await fs.promises.readFile(file, 'utf8'), previous);
  }
  await store.setOverlayShortcut('F9');
  assert.equal(store.getOverlayShortcut().hotkey, 'F9');
}));

test('invalid saved overlay shortcuts fail closed without overwriting trainer preferences', () => fixture(async (store, file) => {
  await fs.promises.mkdir(path.dirname(file));
  for (const key of [null, {}, 7, 'F25', 'Control+Ctrl+F6']) {
    const contents = JSON.stringify({ schemaVersion: 1, trainers: { [trainerId]: { [healthId]: 'F7' } }, overlayHotkey: key });
    await fs.promises.writeFile(file, contents);
    assert.throws(() => store.getOverlayShortcut(), /invalid overlay shortcut/);
    await assert.rejects(store.setOverlayShortcut('F9'), /invalid overlay shortcut/);
    await assert.rejects(store.set(trainerId, moneyId, 'F8', controls), /invalid overlay shortcut/);
    assert.equal(await fs.promises.readFile(file, 'utf8'), contents);
  }
}));

test('an external edit during an overlay save is preserved and its temporary file is cleaned', () => fixture(async (store, file) => {
  await store.setOverlayShortcut('F8');
  const external = JSON.stringify({ schemaVersion: 1, trainers: { [trainerId]: { [healthId]: 'F7' } }, overlayHotkey: 'F10' });
  const mkdir = fs.promises.mkdir;
  fs.promises.mkdir = async (directory, options) => {
    if (directory === path.dirname(file)) await fs.promises.writeFile(file, external);
    return mkdir(directory, options);
  };
  try { await assert.rejects(store.setOverlayShortcut('F9'), /changed in another window or program/); }
  finally { fs.promises.mkdir = mkdir; }
  assert.equal(await fs.promises.readFile(file, 'utf8'), external);
  assert.deepEqual(await fs.promises.readdir(path.dirname(file)), ['keybindings.json']);
  await store.setOverlayShortcut('F11');
  assert.equal(store.getOverlayShortcut().hotkey, 'F11');
  assert.deepEqual(store.getOverrides(trainerId), { [healthId]: 'F7' });
}));

for (const [description, contents] of [
  ['malformed JSON', '{broken'],
  ['newer schema', JSON.stringify({ schemaVersion: 2, trainers: {} })],
  ['invalid saved key', JSON.stringify({ schemaVersion: 1, trainers: { [trainerId]: { [healthId]: 'F99' } } })],
  ['oversized file', ' '.repeat(256 * 1024 + 1)]
]) {
  test(`unreadable settings are preserved (${description})`, () => fixture(async (store, file) => {
    await fs.promises.mkdir(path.dirname(file)); await fs.promises.writeFile(file, contents);
    assert.throws(() => store.effectiveControls(trainerId, controls), /settings could not be read/);
    assert.throws(() => store.getOverlayShortcut(), /settings could not be read/);
    await assert.rejects(store.set(trainerId, healthId, 'F7', controls), /settings could not be read/);
    await assert.rejects(store.setOverlayShortcut('F9'), /settings could not be read/);
    assert.equal(await fs.promises.readFile(file, 'utf8'), contents);
  }));
}

test('read errors after an earlier successful load never overwrite the changed file', () => fixture(async (store, file) => {
  await store.set(trainerId, healthId, 'F7', controls);
  await fs.promises.writeFile(file, 'externally corrupted');
  await assert.rejects(store.set(trainerId, moneyId, 'F8', controls), /settings could not be read/);
  assert.equal(await fs.promises.readFile(file, 'utf8'), 'externally corrupted');
}));

test('failed storage leaves no applied assignment and later retries can succeed', () => fixture(async (store, file) => {
  await fs.promises.writeFile(path.dirname(file), 'blocked directory');
  await assert.rejects(store.set(trainerId, healthId, 'F7', controls));
  assert.equal(await fs.promises.readFile(path.dirname(file), 'utf8'), 'blocked directory');
  await fs.promises.unlink(path.dirname(file));
  const updated = await store.set(trainerId, healthId, 'F7', controls);
  assert.equal(updated[0].hotkey, 'F7');
  assert.deepEqual((await fs.promises.readdir(path.dirname(file))).sort(), ['keybindings.json']);
}));

test('a failed atomic replacement preserves saved bytes and cleans only its temporary file', () => fixture(async (store, file) => {
  await store.set(trainerId, healthId, 'F7', controls);
  const previous = await fs.promises.readFile(file, 'utf8');
  const rename = fs.promises.rename;
  fs.promises.rename = async (source, destination) => {
    if (destination === file) throw Object.assign(new Error('Fixture replacement denied'), { code: 'EACCES' });
    return rename(source, destination);
  };
  try { await assert.rejects(store.set(trainerId, moneyId, 'F8', controls), /replacement denied/); }
  finally { fs.promises.rename = rename; }
  assert.equal(await fs.promises.readFile(file, 'utf8'), previous);
  assert.deepEqual(store.getOverrides(trainerId), { [healthId]: 'F7' });
  assert.deepEqual(await fs.promises.readdir(path.dirname(file)), ['keybindings.json']);
  await store.set(trainerId, moneyId, 'F8', controls);
  assert.equal(store.getOverrides(trainerId)[moneyId], 'F8');
}));
