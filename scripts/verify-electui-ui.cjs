'use strict';
// Run with an installed Electron 45 electron.exe (including the repository's
// .cache/electui-20261103/electron copy if npm's binary has not been installed).
// Loads production HTML in hidden offscreen windows; the preload returns owned
// in-memory fixtures and never connects to a worker, game, or personal library.
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { app, BrowserWindow } = require('electron');
if (!app) throw new Error('Run this script with electron.exe, not node.exe.');
const root = path.resolve(__dirname, '..');
const option = name => { const at = process.argv.indexOf(name); return at < 0 ? null : process.argv[at + 1]; };
const source = path.join(root, 'src/TrainerStudio.Launcher');
const application = path.resolve(option('--app-root') || source);
const output = path.resolve(option('--output') || path.join(root, 'artifacts/ui-update-20261116/review'));
if (!output.startsWith(path.join(root, 'artifacts') + path.sep)) throw new Error('Output must be inside this workspace artifacts folder.');
const scratch = fs.mkdtempSync(path.join(os.tmpdir(), 'trainer-studio-electui-review-'));
app.setPath('userData', path.join(scratch, 'profile'));
app.disableHardwareAcceleration();
app.on('window-all-closed', () => {});
const pause = ms => new Promise(resolve => setTimeout(resolve, ms));
const checks = [], captures = [], consoleErrors = [];
let current;
function check(name, pass, details) { checks.push({ name, pass: Boolean(pass), ...(details === undefined ? {} : { details }) }); }
async function evaluate(fn, ...args) { return current.webContents.executeJavaScript(`(${fn.toString()})(...${JSON.stringify(args)})`); }
async function until(fn, label, timeout = 12000) {
  const end = Date.now() + timeout;
  do { if (await evaluate(fn)) return; await pause(40); } while (Date.now() < end);
  throw new Error('Timed out: ' + label);
}
async function capture(name) {
  await pause(90);
  const bitmap = await current.webContents.capturePage();
  if (bitmap.isEmpty()) throw new Error('Empty offscreen capture: ' + name);
  fs.writeFileSync(path.join(output, name + '.png'), bitmap.toPNG()); captures.push({ name, ...bitmap.getSize() });
}
async function open(surface, width = 1160, height = 850) {
  current?.destroy();
  current = new BrowserWindow({ show: false, frame: false, width, height, useContentSize: true,
    webPreferences: { preload: path.join(source, 'tests/fixtures/electui-visual-preload.cjs'), offscreen: true,
      contextIsolation: true, sandbox: false, nodeIntegration: false, backgroundThrottling: false } });
  current.webContents.on('console-message', event => {
    if (event.level === 'error') consoleErrors.push({ surface, message: event.message });
  });
  current.webContents.on('preload-error', (_event, _file, error) => consoleErrors.push({ surface, message: error.message }));
  current.webContents.setWindowOpenHandler(() => ({ action: 'deny' }));
  current.webContents.session.webRequest.onBeforeRequest((details, done) => done({ cancel: !/^(file:|data:|blob:|devtools:)/.test(details.url) }));
  await current.loadFile(path.join(application, surface === 'maker' ? 'maker/index.html' : 'renderer/index.html'),
    surface === 'overlay' ? { query: { overlay: '1', trainer: 'e1ec7000-0000-4000-8000-000000000001' } } : {});
  await until(surface === 'maker' ? () => document.querySelectorAll('.project-tile').length === 6 :
    surface === 'overlay' ? () => document.querySelectorAll('.control-row').length === 4 : () => document.querySelectorAll('.game-card').length === 6, surface + ' fixture content');
  check(surface + ': hidden offscreen window', !current.isVisible());
}
async function geometry(surface) {
  const result = await evaluate(() => {
    const button = document.querySelector('body.overlay-mode .control-row .button, #new-project, #launch, .appearance-trigger');
    const field = document.querySelector('#project-search, #control-search, #game-search');
    const style = node => { const cs = getComputedStyle(node), bounds = node.getBoundingClientRect(); return { height: bounds.height, minHeight: cs.minHeight, radius: cs.borderTopLeftRadius }; };
    return { button: button && style(button), field: field && style(field), width: innerWidth, scrollWidth: document.documentElement.scrollWidth };
  });
  check(surface + ': document fits viewport', result.scrollWidth <= result.width + 1, result);
  return result;
}
async function main() {
  fs.mkdirSync(output, { recursive: true });
  await app.whenReady();
  await open('launcher');
  const presets = await evaluate(() => StudioAppearance.presets.map(preset => preset.id));
  check('15 ElectUI presets', presets.length === 15, presets);
  const expected = { lumen: 'rgb(14, 15, 18)', tracer: 'rgb(16, 19, 24)', blueprint: 'rgb(20, 58, 107)', halftone: 'rgb(241, 235, 221)', contour: 'rgb(231, 236, 225)' };
  for (const preset of presets) {
    const sample = await evaluate(id => { StudioAppearance.set({ ...StudioAppearance.defaults, preset: id, animations: false });
      const card = document.querySelector('.game-card'), cs = getComputedStyle(card);
      return { preset: document.documentElement.dataset.uiPreset, background: getComputedStyle(document.body).backgroundColor,
        card: cs.backgroundColor, radius: cs.borderTopLeftRadius, text: cs.color, scheme: getComputedStyle(document.documentElement).colorScheme }; }, preset);
    check('launcher preset ' + preset, sample.preset === preset && (!expected[preset] || sample.background === expected[preset]), sample);
    await capture('launcher-' + preset);
  }
  await evaluate(() => { StudioAppearance.set({ preset: 'instrument' }); document.querySelector('.game-card').click(); });
  await until(() => document.querySelectorAll('.control-row').length === 4, 'trainer controls');
  await capture('launcher-controls-instrument');
  for (const controlHeight of [32, 40, 48]) {
    const value = await evaluate(height => { StudioAppearance.set({ controlHeight: height, buttonRounding: 18, fieldRounding: 11 });
      const b = getComputedStyle(document.querySelector('#launch')), field = getComputedStyle(document.querySelector('.script-input input:not([type=range])'));
      return { buttonMinHeight: b.minHeight, buttonRadius: b.borderTopLeftRadius, fieldMinHeight: field.minHeight, fieldRadius: field.borderTopLeftRadius }; }, controlHeight);
    check('density and separate corners ' + controlHeight, parseFloat(value.buttonMinHeight) === controlHeight && value.buttonRadius === '18px' && value.fieldRadius === '11px', value);
    const search = await evaluate(() => { const input = document.querySelector('#control-search'), wrapper = input.closest('.search-field');
      return { fieldHeight: input.getBoundingClientRect().height, wrapperHeight: wrapper.getBoundingClientRect().height, wrapperMinHeight: getComputedStyle(wrapper).minHeight }; });
    check('search wrapper owns density ' + controlHeight, parseFloat(search.wrapperMinHeight) === controlHeight && search.fieldHeight <= search.wrapperHeight && search.wrapperHeight < controlHeight + 4, search);
  }
  const square = await evaluate(() => { StudioAppearance.set({ buttonRounding: 0, fieldRounding: 0 });
    return { button: getComputedStyle(document.querySelector('#launch')).borderTopLeftRadius, field: getComputedStyle(document.querySelector('.script-input input:not([type=range])')).borderTopLeftRadius }; });
  check('explicit square corners', square.button === '0px' && square.field === '0px', square);
  for (const preset of ['glass', 'porcelain', 'aqua_flow']) {
    const shadows = await evaluate(id => { const read = () => ({ card: getComputedStyle(document.querySelector('.detail-icon')).boxShadow,
        button: getComputedStyle(document.querySelector('#attach')).boxShadow });
      StudioAppearance.set({ preset: id, shadowStrength: 1 }); const before = read(); StudioAppearance.set({ shadowStrength: 0 });
      return { before, after: read() }; }, preset);
    const visible = value => value !== 'none' && (value.match(/rgba?\([^)]+\)/g) || []).some(color => !/rgba\([^)]*, 0\)/.test(color));
    check('zero shadows ' + preset, visible(shadows.before.card) && !visible(shadows.after.card) && !visible(shadows.after.button), shadows);
  }
  await evaluate(() => { StudioAppearance.set({ preset: 'blueprint', controlHeight: 40, buttonRounding: null, fieldRounding: null }); StudioAppearance.open(document.querySelector('[data-open-appearance]')); });
  await capture('appearance-blueprint');
  const dialog = await evaluate(() => { const d = document.querySelector('#appearance-dialog'); return { open: d.open, presetCount: d.querySelectorAll('[data-appearance-preset]').length, density: d.querySelectorAll('[name=appearance-density]').length }; });
  check('Appearance exposes presets and density', dialog.open && dialog.presetCount === 15 && dialog.density === 3, dialog);
  await evaluate(() => { const dialog = document.querySelector('#appearance-dialog'); dialog.querySelector('.appearance-advanced').open = true; dialog.scrollTop = 0; });
  await capture('appearance-controls-expanded');
  current.setContentSize(460, 850); await pause(100);
  const narrowDialog = await evaluate(() => { const d = document.querySelector('#appearance-dialog'), b = d.getBoundingClientRect(); return { left: b.left, right: b.right, width: innerWidth, scrollWidth: d.scrollWidth, clientWidth: d.clientWidth }; });
  check('narrow Appearance fits', narrowDialog.left >= 0 && narrowDialog.right <= narrowDialog.width + 1 && narrowDialog.scrollWidth <= narrowDialog.clientWidth + 1, narrowDialog);
  await capture('appearance-narrow');
  await evaluate(() => StudioAppearance.close());
  await geometry('narrow launcher'); await capture('launcher-controls-narrow');
  current.setContentSize(1160, 850); await pause(100);
  for (const preset of Object.keys(expected)) {
    await evaluate(id => { StudioAppearance.set({ preset: id, animations: true }); window.dispatchEvent(new Event('focus'));
      const target = document.querySelector('#launch'), b = target.getBoundingClientRect();
      for (let i = 0; i < 5; i++) target.dispatchEvent(new PointerEvent('pointermove', { bubbles: true, pointerType: 'mouse', isPrimary: true, clientX: b.x + 15 + i * 12, clientY: b.y + b.height / 2 })); }, preset);
    await pause(100);
    const effect = await evaluate(() => { const sheet = document.querySelector('.electui-pointer-sheet'); return { active: !!sheet, count: sheet?.querySelectorAll('*').length || 0, pointerEvents: sheet && getComputedStyle(sheet).pointerEvents }; });
    check('pointer effect ' + preset, effect.active && effect.count > 0 && effect.pointerEvents === 'none', effect);
    await capture('pointer-' + preset);
    await evaluate(() => StudioAppearance.set({ animations: false })); await pause(40);
    check('motion-off clears ' + preset, await evaluate(() => !document.querySelector('.electui-pointer-sheet')));
  }
  await open('maker');
  for (const preset of ['instrument', 'blueprint', 'halftone', 'contour']) {
    await evaluate(id => StudioAppearance.set({ ...StudioAppearance.defaults, preset: id, animations: false }), preset);
    await geometry('maker ' + preset); await capture('maker-' + preset);
  }
  current.setContentSize(720, 850); await pause(100); await geometry('narrow maker'); await capture('maker-narrow');
  await open('overlay', 760, 900);
  for (const preset of ['instrument', 'lumen', 'blueprint', 'halftone', 'contour']) {
    await evaluate(id => { const select = document.querySelector('#overlay-style'); select.value = id; select.dispatchEvent(new Event('change', { bubbles: true })); }, preset);
    await pause(100);
    check('overlay preset ' + preset, await evaluate(id => document.body.dataset.overlayMaterial === id, preset));
    const corner = await evaluate(() => { const button = document.querySelector('.control-row .button, .control-row .switch'), field = document.querySelector('.script-input input:not([type=range])');
      return { expected: getComputedStyle(document.body).getPropertyValue('--overlay-radius').trim(), button: getComputedStyle(button).borderTopLeftRadius,
        field: getComputedStyle(field).borderTopLeftRadius, override: document.documentElement.style.getPropertyValue('--ui-button-rounding') }; });
    check('overlay inherits corners ' + preset, corner.override === '' && corner.field === corner.expected, corner);
    await geometry('overlay ' + preset); await capture('overlay-' + preset);
  }
  check('no renderer errors', consoleErrors.length === 0, consoleErrors);
}
main().catch(error => { check('smoke runner completed', false, error.stack); }).finally(async () => {
  current?.destroy();
  const report = { application, output, checks, captures, consoleErrors, passed: checks.every(value => value.pass), createdUtc: new Date().toISOString() };
  fs.mkdirSync(output, { recursive: true }); fs.writeFileSync(path.join(output, 'report.json'), JSON.stringify(report, null, 2));
  console.log(JSON.stringify({ passed: report.passed, checks: checks.length, captures: captures.length, failures: checks.filter(value => !value.pass), report: path.join(output, 'report.json') }, null, 2));
  // Only remove the explicitly created temporary fixture profile.
  if (path.dirname(scratch) === path.resolve(os.tmpdir()) && path.basename(scratch).startsWith('trainer-studio-electui-review-')) {
    try { fs.rmSync(scratch, { recursive: true, force: true }); } catch { /* Chromium may retain its cache handle until exit. */ }
  }
  app.exit(report.passed ? 0 : 1);
});
