'use strict';
const fs = require('node:fs');
const path = require('node:path');
const { randomUUID } = require('node:crypto');
const check = require('./validation.cjs');

const MAX_FILE_BYTES = 256 * 1024;
const MAX_TRAINERS = 1000;
const MAX_BINDINGS = 5000;
const DEFAULT_OVERLAY_HOTKEY = 'Control+Shift+Space';
const modifierOrder = ['Control', 'Alt', 'Shift'];
const namedKeys = new Map(['Space', 'Home', 'End', 'Insert', 'Delete', 'PageUp', 'PageDown', 'Up', 'Down', 'Left', 'Right'].map(key => [key.toLowerCase(), key]));

function canonicalAccelerator(value) {
  if (typeof value !== 'string' || value.length > 80) return null;
  const parsed = check.accelerator(value);
  if (!parsed) return null;
  const parts = parsed.split('+');
  const key = parts.pop();
  const canonicalKey = namedKeys.get(key.toLowerCase()) || key.toUpperCase();
  return [...modifierOrder.filter(modifier => parts.includes(modifier)), canonicalKey].join('+');
}

function normalizedId(value) { return check.id(value).toLowerCase(); }
function object(value) { return value !== null && typeof value === 'object' && !Array.isArray(value); }
function invalidPreferences(reason) {
  return new Error(`Custom keybind settings could not be read: ${reason}. The file was preserved. Repair or remove the settings file before saving keybinds.`);
}
function emptyDocument() { return { schemaVersion: 1, trainers: {} }; }
function validateDocument(document) {
  if (!object(document) || document.schemaVersion !== 1 || !object(document.trainers)
    || Object.keys(document).some(key => !['schemaVersion', 'trainers', 'overlayHotkey'].includes(key)))
    throw invalidPreferences('unsupported or invalid settings format');
  const trainers = Object.entries(document.trainers);
  if (trainers.length > MAX_TRAINERS) throw invalidPreferences('too many trainers');
  const validated = emptyDocument();
  if (Object.hasOwn(document, 'overlayHotkey')) {
    const canonical = document.overlayHotkey === '' ? '' : canonicalAccelerator(document.overlayHotkey);
    if (canonical === null) throw invalidPreferences('invalid overlay shortcut');
    validated.overlayHotkey = canonical;
  }
  let bindingCount = 0;
  for (const [trainerId, bindings] of trainers) {
    let trainer;
    try { trainer = normalizedId(trainerId); } catch { throw invalidPreferences('invalid trainer identifier'); }
    if (!object(bindings) || Object.hasOwn(validated.trainers, trainer)) throw invalidPreferences('invalid or duplicate trainer entries');
    const values = {};
    for (const [controlId, key] of Object.entries(bindings)) {
      let control;
      try { control = normalizedId(controlId); } catch { throw invalidPreferences('invalid control identifier'); }
      const canonical = key === '' ? '' : canonicalAccelerator(key);
      if (canonical === null || Object.hasOwn(values, control)) throw invalidPreferences('invalid or duplicate control entries');
      if (++bindingCount > MAX_BINDINGS) throw invalidPreferences('too many keybinds');
      values[control] = canonical;
    }
    validated.trainers[trainer] = values;
  }
  return validated;
}

class KeybindingStore {
  constructor({ file }) {
    if (typeof file !== 'string' || !file.trim()) throw new TypeError('A keybind settings path is required.');
    this.file = path.resolve(file);
    this.writes = Promise.resolve();
  }

  read() {
    let bytes;
    try {
      const info = fs.lstatSync(this.file);
      if (!info.isFile() || info.size > MAX_FILE_BYTES) throw invalidPreferences('settings must be a regular file no larger than 256 KiB');
      bytes = fs.readFileSync(this.file);
    } catch (error) {
      if (error.code === 'ENOENT') return { document: emptyDocument(), bytes: null };
      throw error;
    }
    if (bytes.length > MAX_FILE_BYTES) throw invalidPreferences('settings exceed 256 KiB');
    let parsed;
    try { parsed = JSON.parse(bytes.toString('utf8')); } catch { throw invalidPreferences('invalid JSON'); }
    return { document: validateDocument(parsed), bytes };
  }

  getOverrides(trainerId) {
    const trainer = normalizedId(trainerId);
    return { ...(this.read().document.trainers[trainer] || {}) };
  }

  effectiveControls(trainerId, controls) {
    return this.decorate(controls, this.getOverrides(trainerId));
  }

  getOverlayShortcut() {
    return this.decorateOverlayShortcut(this.read().document);
  }

  decorateOverlayShortcut(document) {
    const customHotkey = Object.hasOwn(document, 'overlayHotkey');
    return { hotkey: customHotkey ? document.overlayHotkey : DEFAULT_OVERLAY_HOTKEY,
      defaultHotkey: DEFAULT_OVERLAY_HOTKEY, customHotkey };
  }

  decorate(controls, overrides) {
    if (!Array.isArray(controls)) throw new TypeError('Current trainer controls are required.');
    return controls.map(control => {
      const id = normalizedId(control?.id);
      const defaultHotkey = typeof control.hotkey === 'string' ? control.hotkey.trim() : '';
      const customHotkey = Object.hasOwn(overrides, id);
      const hotkey = customHotkey ? overrides[id] : canonicalAccelerator(defaultHotkey) || defaultHotkey;
      return { ...control, hotkey, defaultHotkey, customHotkey };
    });
  }

  set(trainerId, controlId, key, controls) {
    // Serial writes ensure two UI windows cannot lose each other's changes.
    const result = this.writes.then(() => this.apply(trainerId, controlId, key, controls));
    this.writes = result.catch(() => {});
    return result;
  }

  setOverlayShortcut(key) {
    const result = this.writes.then(() => this.applyOverlayShortcut(key));
    this.writes = result.catch(() => {});
    return result;
  }

  async applyOverlayShortcut(key) {
    const binding = key === null || key === '' ? key : canonicalAccelerator(key);
    if (key !== null && binding === null)
      throw new Error('Use a key such as F6 or Control+Shift+H. Supported modifiers are Control, Alt, and Shift.');
    const before = this.read();
    const candidate = structuredClone(before.document);
    if (binding === null) delete candidate.overlayHotkey; else candidate.overlayHotkey = binding;
    await this.writeDocument(before, candidate);
    return this.decorateOverlayShortcut(candidate);
  }

  async apply(trainerId, controlId, key, controls) {
    const trainer = normalizedId(trainerId), control = normalizedId(controlId);
    if (!Array.isArray(controls) || !controls.some(item => normalizedId(item?.id) === control))
      throw new Error('That control is not in the current trainer. Refresh it before assigning a keybind.');
    const binding = key === null || key === '' ? key : canonicalAccelerator(key);
    if (key !== null && binding === null)
      throw new Error('Use a key such as F6 or Control+Shift+H. Supported modifiers are Control, Alt, and Shift.');

    const before = this.read();
    const candidate = structuredClone(before.document);
    const overrides = { ...(candidate.trainers[trainer] || {}) };
    if (binding === null) delete overrides[control]; else overrides[control] = binding;
    if (Object.keys(overrides).length) candidate.trainers[trainer] = overrides; else delete candidate.trainers[trainer];
    const effective = this.decorate(controls, overrides);
    const selected = effective.find(item => normalizedId(item.id) === control);
    const selectedKey = canonicalAccelerator(selected.hotkey);
    // Only reject a conflict involving the edited control. Existing duplicate
    // defaults must not prevent users from fixing a different keybind.
    if (selectedKey) {
      const duplicate = effective.find(item => normalizedId(item.id) !== control && canonicalAccelerator(item.hotkey) === selectedKey);
      if (duplicate) throw new Error(`${selectedKey} is already assigned to ${duplicate.name || 'another control'}. Choose another key or remove that assignment first.`);
    }
    await this.writeDocument(before, candidate);
    return effective;
  }

  async writeDocument(before, candidate) {
    validateDocument(candidate);
    const bytes = Buffer.from(JSON.stringify(candidate, null, 2) + '\n');
    if (bytes.length > MAX_FILE_BYTES) throw new Error('Custom keybind settings are full. Remove unused custom assignments before adding more.');

    await fs.promises.mkdir(path.dirname(this.file), { recursive: true });
    const temporary = this.file + '.' + randomUUID() + '.tmp';
    let created = false;
    try {
      const handle = await fs.promises.open(temporary, 'wx', 0o600);
      created = true;
      try { await handle.writeFile(bytes); await handle.sync(); } finally { await handle.close(); }
      const current = this.read();
      if ((before.bytes === null) !== (current.bytes === null) || before.bytes !== null && !before.bytes.equals(current.bytes))
        throw new Error('Custom keybind settings changed in another window or program. Refresh the trainer and try again.');
      await fs.promises.rename(temporary, this.file);
    } finally {
      if (created) await fs.promises.rm(temporary, { force: true }).catch(() => {});
    }
  }
}

module.exports = { KeybindingStore, canonicalAccelerator, DEFAULT_OVERLAY_HOTKEY };
