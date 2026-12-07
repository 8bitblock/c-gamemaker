'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { OverlayPreferencesStore, validateOverlayPreferencePatch, DEFAULT_OVERLAY_PREFERENCES } = require('../overlay-preferences.cjs');

function fixture(t) {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'trainer-overlay-preferences-'));
  t.after(() => {
    const owned = path.resolve(directory);
    assert.equal(path.dirname(owned), path.resolve(os.tmpdir())); assert.match(path.basename(owned), /^trainer-overlay-preferences-/);
    fs.rmSync(owned, { recursive: true, force: true });
  });
  const file = path.join(directory, 'overlay.json');
  return { file, directory, store: new OverlayPreferencesStore({ file }) };
}
test('overlay defaults retain Glass, return immutable snapshots, and persist Solid across restart', async t => {
  const h = fixture(t);
  assert.deepEqual(h.store.get(), { appearance: 'glass', lockToGame: false, menuSize: 'wide', revision: 0 });
  assert.equal(Object.isFrozen(h.store.get()), true); assert.equal(Object.isFrozen(DEFAULT_OVERLAY_PREFERENCES), true);
  assert.equal(fs.existsSync(h.file), false);
  assert.deepEqual(await h.store.set({ appearance: 'solid' }), { appearance: 'solid', lockToGame: false, menuSize: 'wide', revision: 1 });
  assert.deepEqual(new OverlayPreferencesStore({ file: h.file }).get(), { appearance: 'solid', lockToGame: false, menuSize: 'wide', revision: 1 });
  const bytes = fs.readFileSync(h.file);
  assert.equal((await h.store.set({ appearance: 'solid' })).revision, 1);
  assert.deepEqual(fs.readFileSync(h.file), bytes);
});
test('queued patches from both windows retain style and lock independently', async t => {
  const h = fixture(t); const patch = { appearance: 'solid' };
  const style = h.store.set(patch); patch.appearance = 'glass';
  const lock = h.store.set({ lockToGame: true });
  assert.equal((await style).appearance, 'solid');
  assert.deepEqual(await lock, { appearance: 'solid', lockToGame: true, menuSize: 'wide', revision: 2 });
  assert.deepEqual(await h.store.set({ appearance: 'glass' }), { appearance: 'glass', lockToGame: true, menuSize: 'wide', revision: 3 });
  assert.deepEqual(await h.store.set({ lockToGame: false }), { appearance: 'glass', lockToGame: false, menuSize: 'wide', revision: 4 });
});
test('old preferences acquire the wide menu and a smaller size persists independently', async t => {
  const h = fixture(t);
  fs.writeFileSync(h.file, JSON.stringify({ schemaVersion: 1, appearance: 'solid', lockToGame: true, revision: 4 }));
  assert.equal(h.store.get().menuSize, 'wide');
  const saved = await h.store.set({ menuSize: 'compact' });
  assert.deepEqual(saved, { appearance: 'solid', lockToGame: true, menuSize: 'compact', revision: 5 });
  assert.deepEqual(new OverlayPreferencesStore({ file: h.file }).get(), saved);
  await assert.rejects(h.store.set({ menuSize: '__proto__' }), /menu size/);
  assert.deepEqual(h.store.get(), saved);
});
test('every style persists across restarts without changing the saved game lock', async t => {
  const h = fixture(t); await h.store.set({ lockToGame: true });
  for (const { id: appearance } of require('../renderer/overlay-styles.js')) {
    const saved = await h.store.set({ appearance });
    assert.equal(saved.appearance, appearance); assert.equal(saved.lockToGame, true);
    assert.deepEqual(new OverlayPreferencesStore({ file: h.file }).get(), saved);
  }
});
test('invalid preference mutations never overwrite the saved choice', async t => {
  const h = fixture(t); await h.store.set({ appearance: 'solid' }); const bytes = fs.readFileSync(h.file);
  for (const value of [null, [], {}, { appearance: 'transparent' }, { appearance: 'Solid' }, { appearance: null }, { lockToGame: 1 }, { revision: 7 }, { appearance: 'glass', extra: true }])
    await assert.rejects(h.store.set(value), /Overlay style|Lock to game|Choose an overlay/);
  assert.deepEqual(fs.readFileSync(h.file), bytes);
  assert.equal(Object.isFrozen(validateOverlayPreferencePatch({ appearance: 'glass', lockToGame: false })), true);
  assert.equal((await h.store.set({ lockToGame: true })).lockToGame, true);
});
test('malformed, newer, and oversized overlay documents are preserved', async t => {
  const h = fixture(t);
  for (const contents of ['{broken', JSON.stringify({ schemaVersion: 2, appearance: 'solid', lockToGame: false, revision: 1 }),
    JSON.stringify({ schemaVersion: 1, appearance: 'glass', lockToGame: 'false', revision: 1 }),
    JSON.stringify({ schemaVersion: 1, appearance: 'glass', lockToGame: false, revision: -1 }),
    JSON.stringify({ schemaVersion: 1, appearance: 'glass', lockToGame: false, revision: 1, extra: true }), ' '.repeat(16 * 1024 + 1)]) {
    fs.writeFileSync(h.file, contents);
    assert.throws(() => h.store.get(), /preserved/);
    await assert.rejects(h.store.set({ appearance: 'solid' }), /preserved/);
    assert.equal(fs.readFileSync(h.file, 'utf8'), contents);
  }
});
test('non-file settings targets and exhausted revisions cannot be replaced', async t => {
  const h = fixture(t); fs.mkdirSync(h.file);
  await assert.rejects(h.store.set({ appearance: 'solid' }), /regular file/);
  assert.equal(fs.statSync(h.file).isDirectory(), true); fs.rmdirSync(h.file);
  fs.writeFileSync(h.file, JSON.stringify({ schemaVersion: 1, appearance: 'glass', lockToGame: false, revision: Number.MAX_SAFE_INTEGER }));
  await assert.rejects(h.store.set({ appearance: 'solid' }), /revision limit/);
  assert.equal(h.store.get().appearance, 'glass');
});
test('an external edit during atomic save is preserved and temporary files are removed', async t => {
  const h = fixture(t); await h.store.set({ appearance: 'solid' });
  let reads = 0;
  class ConflictingStore extends OverlayPreferencesStore {
    read() {
      if (++reads === 2) fs.writeFileSync(this.file, JSON.stringify({ schemaVersion: 1, appearance: 'glass', lockToGame: true, revision: 2 }));
      return super.read();
    }
  }
  const conflicting = new ConflictingStore({ file: h.file });
  await assert.rejects(conflicting.set({ lockToGame: true }), /changed in another window/);
  assert.deepEqual(h.store.get(), { appearance: 'glass', lockToGame: true, menuSize: 'wide', revision: 2 });
  assert.deepEqual(fs.readdirSync(h.directory), ['overlay.json']);
});
