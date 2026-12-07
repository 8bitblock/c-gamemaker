'use strict';
const guid = /^[a-f\d]{8}-[a-f\d]{4}-[a-f\d]{4}-[a-f\d]{4}-[a-f\d]{12}$/i;
function id(value) {
  if (typeof value !== 'string' || !guid.test(value)) throw new Error('Select a published trainer.');
  return value;
}
function selection(value) { return { id: id(value?.id) }; }
function drawingMode(value) {
  const result = selection(value);
  if (typeof value.sessionId !== 'string' || !guid.test(value.sessionId)) throw new Error('Select the current game attachment.');
  result.sessionId = value.sessionId;
  if (value.mode !== undefined) {
    if (!['auto', 'internal', 'desktop'].includes(value.mode)) throw new Error('Choose automatic drawing, in-game drawing or the desktop overlay.');
    result.mode = value.mode;
  }
  if (value.renderer !== undefined) {
    if (!['auto', 'directx9', 'directx11', 'directx12', 'opengl'].includes(value.renderer)) throw new Error('Choose a supported internal renderer.');
    result.renderer = value.renderer;
  }
  return result;
}
function attachment(value) {
  const result = selection(value);
  if (value.processId !== undefined) {
    if (!Number.isSafeInteger(value.processId) || value.processId <= 0) throw new Error('Invalid process selection.');
    if (typeof value.startTimeUtcTicks !== 'string' || !/^\d{1,19}$/.test(value.startTimeUtcTicks)) throw new Error('Refresh the process list before attaching.');
    result.processId = value.processId; result.startTimeUtcTicks = value.startTimeUtcTicks;
  }
  return result;
}
function hustleStart(value) {
  const result = attachment(value);
  if (value.closeExisting !== undefined && typeof value.closeExisting !== 'boolean') throw new Error('Confirm the HUSTLE restart first.');
  if ((value.processId !== undefined || value.startTimeUtcTicks !== undefined || value.closeExisting) &&
      (!result.processId || value.closeExisting !== true)) throw new Error('Confirm the specific HUSTLE process before restarting.');
  if (value.closeExisting) result.closeExisting = true;
  return result;
}
function control(value) {
  const result = { ...selection(value), controlId: id(value?.controlId) };
  if (value.value !== undefined) {
    if (typeof value.value !== 'string' || value.value.length > 100) throw new Error('Invalid control value.');
    result.value = value.value;
  }
  if (value.enabled !== undefined) {
    if (typeof value.enabled !== 'boolean') throw new Error('Invalid script toggle state.');
    result.enabled = value.enabled;
  }
  if (value.inputs !== undefined) {
    if (!value.inputs || typeof value.inputs !== 'object' || Array.isArray(value.inputs) || Object.keys(value.inputs).length > 32) throw new Error('Invalid script inputs.');
    result.inputs = Object.create(null);
    for (const [key, input] of Object.entries(value.inputs)) {
      if (!/^[A-Za-z_][A-Za-z0-9_]{0,63}$/.test(key) || typeof input !== 'string' || input.length > 512) throw new Error('Invalid script input.');
      result.inputs[key] = input;
    }
  }
  return result;
}
function accelerator(value) {
  if (typeof value !== 'string' || !value.trim()) return null;
  const parts = value.trim().split('+').map(x => x.trim());
  if (parts.length > 5 || parts.some(x => !x)) return null;
  const modifiers = { ctrl: 'Control', control: 'Control', alt: 'Alt', shift: 'Shift' };
  const key = parts.pop();
  const prefix = parts.map(x => modifiers[x.toLowerCase()]);
  if (prefix.some(x => !x) || new Set(prefix).size !== prefix.length || !/^(F([1-9]|1[0-9]|2[0-4])|[A-Z0-9]|Space|Home|End|Insert|Delete|PageUp|PageDown|Up|Down|Left|Right)$/i.test(key)) return null;
  return [...prefix, key.length === 1 ? key.toUpperCase() : key].join('+');
}
function overlayPreferences(value) { return require('./overlay-preferences.cjs').validateOverlayPreferencePatch(value); }
// Local image packs live in the player's TrainerStudio data folder; names and keys never form paths.
function imageRequest(value) {
  const pack = value?.pack, key = value?.key;
  if (typeof pack !== 'string' || !/^[a-z0-9][a-z0-9-]{0,62}$/.test(pack)) throw new Error('Invalid image pack.');
  if (typeof key !== 'string' || !/^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$/.test(key)) throw new Error('Invalid image key.');
  return { pack, key };
}
module.exports = { id, selection, attachment, hustleStart, control, accelerator, overlayPreferences, drawingMode, imageRequest };
