'use strict';
// Used only by scripts/verify-electui-ui.cjs. Every request stays in this renderer.
const { contextBridge } = require('electron');
const clone = value => JSON.parse(JSON.stringify(value));
const names = ['Terraria', 'Bloons TD 6', 'Risk of Rain 2', 'Barotrauma', 'HITMAN World of Assassination', 'theHunter: Call of the Wild'];
const id = index => `e1ec7000-0000-4000-8000-${String(index + 1).padStart(12, '0')}`;
const controls = [
  { id: id(20), name: 'Health protection', kind: 'Toggle', hotkey: 'Ctrl+F1', value: '100' },
  { id: id(21), name: 'Movement speed', kind: 'Slider', hotkey: 'Ctrl+F2', minimum: 1, maximum: 5, step: .25, value: '1.5' },
  { id: id(22), name: 'Give selected item', kind: 'Script', hotkey: 'Ctrl+F3', parameters: [
    { key: 'item', label: 'Item', kind: 'Choice', defaultValue: '1', choices: [{ label: 'Healing potion', value: '1' }, { label: 'Torch', value: '2' }] },
    { key: 'count', label: 'Amount', kind: 'Number', valueKind: 'Int32', defaultValue: '25' }
  ] },
  { id: id(23), name: 'Time of day', kind: 'Script', hotkey: 'Ctrl+F4', parameters: [
    { key: 'hour', label: 'Hour', kind: 'Number', valueKind: 'Int32', defaultValue: '8', minimum: 0, maximum: 24, step: 1, useSlider: true }
  ] }
];
const profiles = names.map((displayName, index) => ({ id: id(index), displayName,
  executablePath: `C:\\VisualFixture\\Game${index}.exe`, launchExecutablePath: '', launchArguments: '', workingDirectory: '',
  iconPath: '', sourceRoot: '', backend: 'Auto', monoEndpoint: '127.0.0.1:10000', controls: clone(controls), helpers: [], adapters: [] }));
const trainers = profiles.map((profile, index) => ({ id: profile.id, name: profile.displayName, controlCount: controls.length,
  publishedAt: '2026-11-16T00:00:00Z', running: index === 0 ? [{ processId: 1234, startTimeUtcTicks: '639356256000000000' }] : [] }));
let selected = id(0), listener = () => {}, appearance = { appearance: 'instrument', lockToGame: false, menuSize: 'wide', revision: 0 };
const runtime = () => ({ trainerId: selected, memory: { attached: true, processId: 1234, sessionId: id(40), startTimeUtcTicks: '639356256000000000' },
  controls: [{ controlId: id(20), enabled: true }], script: { running: false } });
const noop = async () => {};
contextBridge.exposeInMainWorld('trainer', {
  library: async () => ({ trainers: clone(trainers) }),
  open: async selectedId => { selected = selectedId; const trainer = trainers.find(item => item.id === selectedId); return { ...clone(trainer), controls: clone(controls), matches: clone(trainer.running), buildMatches: true, published: true }; },
  status: async () => clone(runtime()), onEvent: fn => { listener = fn; },
  getOverlayPreferences: async () => clone(appearance),
  setOverlayPreferences: async update => { appearance = { ...appearance, ...update, revision: appearance.revision + 1 }; listener({ name: 'launcher.overlayPreferences', data: clone(appearance) }); return clone(appearance); },
  getDrawingPreferences: async () => ({ mode: 'desktop', renderer: 'auto' }), getDrawingStatus: async () => ({ message: 'Visual review fixture' }),
  reconnect: noop, attach: noop, detach: noop, activate: noop, disable: noop, launch: noop, maker: noop, stopScript: noop,
  keybindEditing: noop, overlayMotionDone: noop, showMain: noop, minimize: noop, maximize: noop, close: noop,
  overlay: async () => ({ visible: false }),
  setOverlayShortcut: async () => ({ hotkey: 'Control+Shift+Space', defaultHotkey: 'Control+Shift+Space', customHotkey: false })
});
contextBridge.exposeInMainWorld('maker', {
  onEvent: noop, initialProject: async () => null, setHotkeys: async () => [], confirmClose: noop, ready: noop,
  chooseFile: async () => null, chooseFolder: async () => null, projectIcon: async () => null,
  invoke: async (method, data) => {
    if (['maker.library', 'maker.reload'].includes(method)) return { profiles: clone(profiles) };
    if (method === 'maker.status') return { memory: null };
    if (method === 'maker.processes') return [];
    if (method === 'maker.control.draftLoad') return null;
    if (method === 'maker.authoring.context') return { helpers: [], adapters: [], templates: [], builtInTemplates: [] };
    if (method === 'maker.debug.preferences') return { breakpoints: [], watches: [] };
    if (method === 'maker.debug.status') return { state: { status: 'Detached' }, capabilities: {} };
    if (method === 'maker.files.list') return [];
    if (method === 'maker.project.captureBackup') return { snapshotId: id(50) };
    if (method === 'maker.inputs.preview') return { parameters: data?.parameters || [], scriptDefinesInputs: !!data?.scriptDefinesInputs };
    if (method === 'maker.build.settings') return { bundleId: id(51), projectIds: [id(0)], outputPath: 'C:/VisualFixture/Trainer.exe' };
    throw new Error('Visual fixture does not implement ' + method);
  }
});
