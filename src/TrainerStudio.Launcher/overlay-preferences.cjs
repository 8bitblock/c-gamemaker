'use strict';
const fs = require('node:fs');
const path = require('node:path');
const { randomUUID } = require('node:crypto');
const OVERLAY_STYLES = require('./renderer/overlay-styles.js');

const MAX_FILE_BYTES = 16 * 1024;
const MENU_SIZES = {
  compact: { width: 440, height: 480 },
  standard: { width: 540, height: 600 },
  wide: { width: 640, height: 600 }
};
const DEFAULT_OVERLAY_PREFERENCES = Object.freeze({ appearance: 'glass', lockToGame: false, menuSize: 'wide', revision: 0 });
const object = value => value !== null && typeof value === 'object' && !Array.isArray(value);
const appearance = value => OVERLAY_STYLES.some(style => style.id === value);
function invalid(reason) {
  return new Error(`Overlay settings could not be read: ${reason}. The settings file was preserved. Repair or remove it before saving overlay settings.`);
}
function validateOverlayPreferencePatch(value) {
  if (!object(value) || Object.keys(value).length === 0 || Object.keys(value).some(key => !['appearance', 'lockToGame', 'menuSize'].includes(key)))
    throw new TypeError('Choose an overlay style, internal menu size or lock-to-game setting.');
  const patch = {};
  if (Object.hasOwn(value, 'menuSize')) {
    if (typeof value.menuSize !== 'string' || !Object.hasOwn(MENU_SIZES, value.menuSize)) throw new TypeError('Choose an available internal menu size.');
    patch.menuSize = value.menuSize;
  }
  if (Object.hasOwn(value, 'appearance')) {
    if (!appearance(value.appearance)) throw new TypeError('Overlay style must be one of the available styles.');
    patch.appearance = value.appearance;
  }
  if (Object.hasOwn(value, 'lockToGame')) {
    if (typeof value.lockToGame !== 'boolean') throw new TypeError('Lock to game must be enabled or disabled.');
    patch.lockToGame = value.lockToGame;
  }
  return Object.freeze(patch);
}
function validateDocument(document) {
  if (!object(document) || document.schemaVersion !== 1 || Object.keys(document).some(key => !['schemaVersion', 'appearance', 'lockToGame', 'menuSize', 'revision'].includes(key)) ||
      (Object.hasOwn(document, 'menuSize') && (typeof document.menuSize !== 'string' || !Object.hasOwn(MENU_SIZES, document.menuSize))) ||
      !appearance(document.appearance) || typeof document.lockToGame !== 'boolean' || !Number.isSafeInteger(document.revision) || document.revision < 0)
    throw invalid('unsupported or invalid settings format');
  return { schemaVersion: 1, ...DEFAULT_OVERLAY_PREFERENCES, ...document };
}
function snapshot(document) {
  return Object.freeze({ appearance: document.appearance, lockToGame: document.lockToGame, menuSize: document.menuSize, revision: document.revision });
}
class OverlayPreferencesStore {
  constructor({ file }) {
    if (typeof file !== 'string' || !file.trim()) throw new TypeError('An overlay settings path is required.');
    this.file = path.resolve(file);
    this.writes = Promise.resolve();
  }
  read() {
    let bytes;
    try {
      const info = fs.lstatSync(this.file);
      if (!info.isFile() || info.size > MAX_FILE_BYTES) throw invalid('settings must be a regular file no larger than 16 KiB');
      bytes = fs.readFileSync(this.file);
    } catch (error) {
      if (error.code === 'ENOENT') return { document: { schemaVersion: 1, ...DEFAULT_OVERLAY_PREFERENCES }, bytes: null };
      throw error;
    }
    if (bytes.length > MAX_FILE_BYTES) throw invalid('settings exceed 16 KiB');
    let document;
    try { document = JSON.parse(bytes.toString('utf8')); } catch { throw invalid('invalid JSON'); }
    return { document: validateDocument(document), bytes };
  }
  get() { return snapshot(this.read().document); }
  set(value) {
    let patch;
    try { patch = validateOverlayPreferencePatch(value); } catch (error) { return Promise.reject(error); }
    const result = this.writes.then(() => this.apply(patch));
    this.writes = result.catch(() => {});
    return result;
  }
  async apply(patch) {
    const before = this.read();
    if (Object.entries(patch).every(([key, value]) => before.document[key] === value)) return snapshot(before.document);
    if (before.document.revision === Number.MAX_SAFE_INTEGER) throw new Error('Overlay settings reached their revision limit. The existing settings were preserved.');
    const candidate = validateDocument({ ...before.document, ...patch, revision: before.document.revision + 1 });
    const bytes = Buffer.from(JSON.stringify(candidate, null, 2) + '\n');
    await fs.promises.mkdir(path.dirname(this.file), { recursive: true });
    const temporary = this.file + '.' + randomUUID() + '.tmp';
    let created = false;
    try {
      const file = await fs.promises.open(temporary, 'wx', 0o600); created = true;
      try { await file.writeFile(bytes); await file.sync(); } finally { await file.close(); }
      const current = this.read();
      if ((before.bytes === null) !== (current.bytes === null) || before.bytes !== null && !before.bytes.equals(current.bytes))
        throw new Error('Overlay settings changed in another window or program. Read the current settings and try again.');
      await fs.promises.rename(temporary, this.file);
      return snapshot(candidate);
    } finally {
      if (created) await fs.promises.rm(temporary, { force: true }).catch(() => {});
    }
  }
}

module.exports = { OverlayPreferencesStore, validateOverlayPreferencePatch, DEFAULT_OVERLAY_PREFERENCES, MENU_SIZES };
