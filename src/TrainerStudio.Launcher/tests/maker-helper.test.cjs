'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { randomUUID } = require('node:crypto');
const { JSDOM } = require('jsdom');

const directory = path.join(__dirname, '../maker');
const tick = () => new Promise(resolve => setTimeout(resolve, 10));
async function until(condition) { for (let attempt = 0; attempt < 100 && !condition(); attempt++) await tick(); assert.ok(condition(), 'operation completed'); }
function setup(t, invoke) {
  const dom = new JSDOM(fs.readFileSync(path.join(directory, 'index.html'), 'utf8'), { url: 'https://maker.test', runScripts: 'outside-only' });
  const w = dom.window; t.after(() => w.close()); w.structuredClone = structuredClone;
  w.confirm = () => { throw new Error('Helper preparation must not ask to discard edits.'); };
  w.HTMLDialogElement.prototype.showModal = function () { this.open = true; };
  w.HTMLDialogElement.prototype.close = function () { this.open = false; this.dispatchEvent(new w.Event('close')); };
  const projects = ['First game', 'Second game'].map(displayName => ({ id: randomUUID(), displayName, executablePath: 'C:\\fixture.exe', controls: [], helpers: [], adapters: [], files: [] }));
  const calls = [], editorState = { focused: 0 }; let event, completion;
  w.maker = { onEvent: handler => { event = handler; }, initialProject: async () => projects[0].id, setHotkeys: async () => [],
    invoke: async (method, data) => {
      calls.push({ method, data: structuredClone(data) });
      const custom = invoke?.(method, data, { projects, emit: value => event(value) });
      if (custom !== undefined) return await custom;
      if (method === 'maker.library') return { profiles: structuredClone(projects) };
      if (method === 'maker.status') return { memory: null };
      if (method === 'maker.control.draftLoad' || method === 'maker.helper.current') return null;
      if (method === 'maker.draft.list') return [];
      if (method === 'maker.draft.snapshot') return { snapshotId: randomUUID() };
      if (method === 'maker.complete') return { start: 0, length: 0, items: [] };
      return { success: true };
    } };
  function model() {
    let value = '', changed = () => {};
    return { setValue(text) { value = text; changed(); }, getValue: () => value, onDidChangeContent: callback => { changed = callback; },
      getPositionAt(offset) { const lines = value.slice(0, offset).split('\n'); return { lineNumber: lines.length, column: lines.at(-1).length + 1 }; },
      getOffsetAt(position) { return value.split('\n').slice(0, position.lineNumber - 1).reduce((n, line) => n + line.length + 1, 0) + position.column - 1; } };
  }
  w.monaco = { editor: { createModel: model, create: () => ({ updateOptions(value) { editorState.options = value; }, setModel() {}, layout() {}, focus() { editorState.focused++; }, setPosition(value) { editorState.position = value; } }), defineTheme() {}, setModelMarkers() {} },
    languages: { registerCompletionItemProvider(_, value) { completion = value; }, registerSignatureHelpProvider() {}, CompletionItemKind: { Field: 1 } }, MarkerSeverity: {} };
  w.require = (_, ready) => ready(); w.require.config = () => {};
  w.eval(fs.readFileSync(path.join(directory, 'method-arguments.js'), 'utf8'));
  w.eval(fs.readFileSync(path.join(directory, '../shared/drawing-settings.js'), 'utf8'));
  w.eval(fs.readFileSync(path.join(directory, 'maker.js'), 'utf8') + '\nwindow.__helper = {state,openDraft,newControl,isDirty,models:()=>models,blankControl,restoreHelper};');
  const s = { w, projects, calls, editorState, api: w.__helper, emit: value => event(value), completion: () => completion, button: id => w.document.getElementById(id) };
  return s;
}
function generated(data, projects, starterId = randomUUID()) {
  const script = '#r "trainer-helper:fixture-hash"\nvar game = new FixtureGame(Api);\n\n// Start coding here.\n';
  const starter = { id: starterId, name: 'Fixture · Starter', kind: 'Script', valueKind: 'Int32', recipe: {}, value: '100', minimum: 0, maximum: 100, step: 1, intervalMs: 100, hotkey: '', timeoutSeconds: 30, script, disableScript: '', parameters: [], updateCompatibility: null };
  const profile = structuredClone(projects.find(item => item.id === data.projectId)); profile.controls = [starter];
  return { projectId: data.projectId, operationId: data.operationId, profile, starter, helper: { projectId: data.projectId, artifactId: 'build-a', starterId, dllPath: 'C:\\helpers\\Game.dll', example: script, playerValues: 2, rootValues: 1, playerPath: 'Main.player', notes: [] }, reused: false, caretPosition: script.length };
}

test('one click opens and focuses a generated starter offline without attaching or running', async t => {
  const s = setup(t, (method, data, ctx) => method === 'maker.helper' ? generated(data, ctx.projects) : undefined);
  await until(() => s.api.state.projectId);
  s.button('helper').click(); await until(() => !s.api.state.busy && s.api.state.draft);
  assert.equal(s.api.state.activeTool, 'studio'); assert.ok(s.editorState.focused > 0);
  assert.match(s.api.models().on.getValue(), /#r "trainer-helper:/);
  assert.equal(s.button('run').disabled, true); assert.equal(s.button('helper-progress').hidden, true);
  assert.equal(s.calls.filter(call => call.method === 'maker.helper').length, 1);
  assert.equal(s.calls.find(call => call.method === 'maker.helper').data.readableNames, true);
  assert.equal(s.calls.some(call => ['maker.attach', 'maker.launch', 'maker.run'].includes(call.method)), false);
});

for (const [runtime, access] of [
  ['HitmanGlacier', 'Trainer Studio loads its bundled native runtime on first use. No game SDK or mod loader is required.'],
  ['TheHunterApex', 'Attach the matching theHunter build before reading player components.'],
  ['ArmaReforgerEnfusion', 'The bundled native runtime reads the controlled player. No game SDK or mod loader is required.'],
  ['Native', 'Attach the matching executable before using verified memory recipes. No game SDK or mod loader is required.']
]) test(`${runtime} helper creation shows access requirements without starting the game`, async t => {
  const s = setup(t, (method, data, ctx) => {
    if (method !== 'maker.helper') return undefined;
    const result = generated(data, ctx.projects);
    Object.assign(result.helper, { runtime, playerPath: '', playerValues: 0, rootValues: 0,
      methodCount: 4, collectionCount: 1, accessInstructions: access });
    return result;
  });
  await until(() => s.api.state.projectId);
  s.button('helper').click(); await until(() => !s.api.state.busy && s.api.state.draft);
  const text = s.button('helper-card').textContent;
  assert.ok(text.includes(access));
  assert.doesNotMatch(text, /Static game values|Numeric and Boolean scalar fields on supported CLR/);
  assert.match(text, /4 methods/);
  if (runtime === 'Native') {
    assert.match(text, /General native catalog and memory recipes/);
    assert.match(text, /Save named values in Advanced → Custom helper recipes/);
    assert.doesNotMatch(text, /theHunter player|Local player:|Set up game access|Game-thread runtime setup/);
  }
  assert.equal(s.calls.some(call => ['maker.attach', 'maker.launch', 'maker.run', 'maker.helper.runtime.install'].includes(call.method)), false);
});

test('helper preparation snapshots incomplete On and Off edits before replacing the editor', async t => {
  const s = setup(t, (method, data, ctx) => method === 'maker.helper' ? generated(data, ctx.projects) : undefined);
  await until(() => s.api.state.projectId);
  const previous = s.api.blankControl('while ('); previous.kind = 'ScriptToggle'; previous.disableScript = 'Log(';
  s.api.openDraft(previous, null); s.button('control-name').value = 'My unfinished work'; s.button('control-timeout').value = '';
  s.button('helper').click(); await until(() => !s.api.state.busy && s.api.state.controlId !== previous.id);
  const snapshot = s.calls.find(call => call.method === 'maker.draft.snapshot').data;
  assert.equal(snapshot.identity.id, previous.id); assert.equal(snapshot.fields.script, 'while ('); assert.equal(snapshot.fields.disableScript, 'Log(');
  assert.equal(snapshot.fields['control-timeout'], ''); assert.equal(snapshot.fields['control-name'], 'My unfinished work');
  assert.equal(s.calls.find(call => call.method === 'maker.helper').data.protectedControlId, previous.id);
  assert.ok(s.calls.findIndex(call => call.method === 'maker.draft.snapshot') < s.calls.findIndex(call => call.method === 'maker.helper'));
});

test('failed draft preservation stops generation and leaves all existing edits open', async t => {
  const s = setup(t, method => method === 'maker.draft.snapshot' ? Promise.reject(new Error('Disk full')) : undefined);
  await until(() => s.api.state.projectId);
  const original = s.api.blankControl('unfinished('); s.api.openDraft(original, null);
  s.button('helper').click(); await until(() => !s.api.state.busy);
  assert.equal(s.api.models().on.getValue(), 'unfinished('); assert.equal(s.api.state.controlId, original.id);
  assert.equal(s.calls.some(call => call.method === 'maker.helper'), false);
  assert.match(s.button('toast').textContent, /Disk full/);
});

test('helper generation failure preserves the current helper and incomplete editor', async t => {
  const s = setup(t, (method, data) => {
    if (method === 'maker.helper.current') return { projectId: data.projectId, artifactId: 'previous', dllPath: 'C:\\helpers\\Previous.dll', example: '// Previous', playerValues: 1, rootValues: 0, notes: [] };
    if (method === 'maker.helper') return Promise.reject(new Error('Game files changed during generation'));
  });
  await until(() => s.api.state.helpers.size === 1);
  const previous = s.api.blankControl('unfinished('); s.api.openDraft(previous, null);
  s.button('helper').click(); await until(() => !s.api.state.busy);
  assert.equal(s.api.state.controlId, previous.id); assert.equal(s.api.models().on.getValue(), 'unfinished(');
  assert.equal(s.api.state.helpers.get(s.api.state.projectId).artifactId, 'previous');
  assert.equal(s.calls.some(call => call.method === 'maker.control.draftDelete'), false);
  assert.equal(s.calls.filter(call => call.method === 'maker.draft.snapshot').length, 1);
});

test('reusing a helper preserves a dirty active starter including raw form values', async t => {
  let result;
  const s = setup(t, (method, data, ctx) => method === 'maker.helper' ? { ...result, operationId: data.operationId, reused: true } : undefined);
  await until(() => s.api.state.projectId);
  result = generated({ projectId: s.projects[0].id, operationId: randomUUID() }, s.projects);
  s.api.state.library.profiles[0] = structuredClone(result.profile); s.api.openDraft(structuredClone(result.starter), result.starter);
  s.api.models().on.setValue('my unfinished change('); s.button('control-timeout').value = '';
  s.button('helper').click(); await until(() => !s.api.state.busy);
  assert.equal(s.api.models().on.getValue(), 'my unfinished change('); assert.equal(s.button('control-timeout').value, '');
  assert.equal(s.api.state.controlId, result.starter.id); assert.equal(s.api.isDirty(), true);
  assert.equal(s.calls.some(call => call.method === 'maker.control.draftDelete'), false);
});

test('cancel remains available and stale progress cannot change the current operation', async t => {
  let finish, request;
  const s = setup(t, (method, data, ctx) => {
    if (method === 'maker.helper') { request = data; ctx.emit({ name: 'maker.helper.progress', data: { ...data, stage: 'discovery', message: 'Reading metadata' } }); return new Promise(resolve => { finish = resolve; }); }
    if (method === 'maker.helper.cancel') { finish({ ...request, cancelled: true }); return { success: true }; }
  });
  await until(() => s.api.state.projectId);
  s.button('helper').click(); await until(() => finish);
  assert.equal(s.button('helper-cancel').disabled, false);
  s.emit({ name: 'maker.helper.progress', data: { ...request, operationId: randomUUID(), stage: 'saving', message: 'Wrong operation' } });
  assert.equal(s.button('helper-progress-text').textContent, 'Reading metadata');
  s.button('helper-cancel').click(); await until(() => !s.api.state.busy);
  assert.equal(s.api.state.draft, null); assert.equal(s.api.state.helpers.size, 0);
  assert.equal(s.calls.some(call => call.method === 'maker.helper.cancel'), true);
});

test('late progress cannot re-enable cancellation after helper saving starts', async t => {
  let finish, request;
  const s = setup(t, (method, data) => {
    if (method === 'maker.helper') { request = data; return new Promise(resolve => { finish = resolve; }); }
  });
  await until(() => s.api.state.projectId);
  s.button('helper').click(); await until(() => finish);
  s.emit({ name: 'maker.helper.progress', data: { ...request, stage: 'saving', message: 'Saving starter' } });
  s.emit({ name: 'maker.helper.progress', data: { ...request, stage: 'generate', message: 'Late old stage' } });
  assert.equal(s.button('helper-cancel').disabled, true); assert.equal(s.button('helper-progress-text').textContent, 'Saving starter');
  finish(generated(request, s.projects)); await until(() => !s.api.state.busy);
});

test('a restored helper supplies new scripts after restart without regenerating', async t => {
  const s = setup(t, (method, data) => method === 'maker.helper.current' ? { projectId: data.projectId, dllPath: 'C:\\helpers\\Game.dll', example: '#r "trainer-helper:fixture-hash"\n// restored', playerValues: 0, rootValues: 2, notes: [] } : undefined);
  await until(() => s.api.state.helpers.size === 1);
  await s.api.newControl();
  assert.match(s.api.models().on.getValue(), /restored/); assert.equal(s.calls.some(call => call.method === 'maker.helper'), false);
});

test('completion replies from the previous editor are discarded', async t => {
  let finish;
  const s = setup(t, method => method === 'maker.complete' ? new Promise(resolve => { finish = resolve; }) : undefined);
  await until(() => s.api.state.projectId); await s.api.newControl();
  s.api.models().on.setValue('game.');
  const result = s.completion().provideCompletionItems(s.api.models().on, { lineNumber: 1, column: 6 });
  s.api.models().on.setValue('other.'); finish({ start: 5, length: 0, items: [{ displayText: 'OldMember', text: 'OldMember', description: '' }] });
  assert.equal((await result).suggestions.length, 0);
});

test('Saved drafts resumes classic raw edits and snapshots the editor being replaced', async t => {
  const snapshotId = randomUUID(), controlId = randomUUID();
  const s = setup(t, (method, data) => {
    if (method === 'maker.draft.list') return [{ id: snapshotId, controlId, name: 'Classic unfinished action', savedAt: new Date().toISOString() }];
    if (method === 'maker.draft.load') return { profileId: data.projectId, identity: { id: controlId, name: 'Earlier name', kind: 'ScriptToggle', recipe: {}, parameters: [] },
      fields: { ControlName: 'Classic unfinished action', ScriptEditor: 'while (', ScriptOffEditor: 'Log(', ControlTimeout: 'unfinished' } };
  });
  await until(() => s.api.state.projectId);
  s.api.openDraft(s.api.blankControl('keep this too('), null);
  s.button('saved-drafts').click(); await until(() => s.button('workspace-dialog').open && !s.api.state.busy);
  [...s.w.document.querySelectorAll('button')].find(button => button.textContent === 'Resume previous edits').click();
  await until(() => s.api.state.controlId === controlId && !s.api.state.busy);
  assert.equal(s.api.models().on.getValue(), 'while ('); assert.equal(s.api.models().off.getValue(), 'Log(');
  assert.equal(s.button('control-name').value, 'Classic unfinished action'); assert.equal(s.button('control-timeout').value, 'unfinished');
  assert.equal(s.calls.find(call => call.method === 'maker.draft.snapshot').data.fields.script, 'keep this too(');
  const activeDraft = s.calls.filter(call => call.method === 'maker.control.draftSave').at(-1).data;
  assert.equal(activeDraft.identity.id, controlId); assert.equal(activeDraft.fields.script, 'while (');
  assert.equal(activeDraft.fields.disableScript, 'Log('); assert.equal(activeDraft.fields['control-timeout'], 'unfinished');
});

test('late helper results remain associated with their original project', async t => {
  let finish, request;
  const s = setup(t, (method, data) => {
    if (method === 'maker.helper') { request = data; return new Promise(resolve => { finish = resolve; }); }
  });
  await until(() => s.api.state.projectId);
  const original = s.api.state.projectId;
  s.button('helper').click(); await until(() => finish);
  // The normal UI blocks navigation while busy; still guard results if an external navigation changes ownership.
  s.api.state.projectId = s.projects[1].id; const other = s.api.blankControl('other project work'); s.api.openDraft(other, null);
  finish(generated(request, s.projects)); await until(() => !s.api.state.busy);
  assert.equal(s.api.state.projectId, s.projects[1].id); assert.equal(s.api.state.controlId, other.id);
  assert.equal(s.api.models().on.getValue(), 'other project work'); assert.equal(s.api.state.helpers.has(original), true);
  assert.equal(s.api.state.helpers.has(s.projects[1].id), false);
});

test('runtime setup previews file changes and only installs or removes on explicit actions', async t => {
  let installed = false;
  const setupInfo = () => ({ installed, canInstall: !installed, runtime: 'Barotrauma', componentVersion: '1.0', message: installed ? 'Installed for the next launch.' : 'Stop the game before installing.', changes: ['Create helper component <reviewed>.dll'] });
  const s = setup(t, (method, data) => {
    if (method === 'maker.helper.current') return { projectId: data.projectId, bindingId: 'fixture-binding', dllPath: 'C:\\helpers\\Game.dll', example: '// Helper', playerValues: 0, rootValues: 2, notes: [] };
    if (method === 'maker.helper.runtime.inspect') return setupInfo();
    if (method === 'maker.helper.runtime.install') { installed = true; return setupInfo(); }
    if (method === 'maker.helper.runtime.remove') { installed = false; return { success: true, message: 'Removed unchanged component files.' }; }
  });
  const button = label => [...s.w.document.querySelectorAll('button')].find(node => node.textContent === label);
  await until(() => s.api.state.helpers.size === 1);
  button('Set up game access').click(); await until(() => s.button('workspace-dialog').open && !s.api.state.busy);
  assert.match(s.button('workspace-dialog-content').textContent, /Create helper component <reviewed>\.dll/);
  assert.equal(s.calls.some(call => call.method === 'maker.helper.runtime.install'), false);
  button('Install component').click(); await until(() => installed && !s.api.state.busy);
  assert.equal(button('Remove component').disabled, false);
  button('Remove component').click(); await until(() => !installed && !s.api.state.busy);
  assert.equal(s.calls.filter(call => call.method === 'maker.helper.runtime.install').length, 1);
  assert.equal(s.calls.filter(call => call.method === 'maker.helper.runtime.remove').length, 1);
  assert.equal(s.calls.some(call => ['maker.attach', 'maker.run', 'maker.launch'].includes(call.method)), false);
});

for (const runtime of ['UnityIl2Cpp', 'UnityMono']) test(`${runtime} helpers show runtime details without install or remove actions`, async t => {
  const info = { installed: true, canInstall: false, runtime, componentVersion: 'Attached runtime', message: 'No setup is needed.', changes: ['Loads into the running game on first use.'] };
  const s = setup(t, (method, data) => {
    if (method === 'maker.helper.current') return { projectId: data.projectId, bindingId: 'fixture-binding', runtime, dllPath: 'C:\\helpers\\Game.dll', example: '// Helper', playerValues: 0, rootValues: 2, notes: [] };
    if (method === 'maker.helper.runtime.inspect') return info;
  });
  const button = label => [...s.w.document.querySelectorAll('button')].find(node => node.textContent === label);
  await until(() => s.api.state.helpers.size === 1);
  assert.equal(button('Set up game access'), undefined);
  button('Runtime details').click(); await until(() => s.button('workspace-dialog').open && !s.api.state.busy);
  assert.match(s.button('workspace-dialog-content').textContent, /No setup is needed/);
  assert.equal(button('Install component'), undefined);
  assert.equal(button('Remove component'), undefined);
  assert.equal(s.calls.some(call => ['maker.helper.runtime.install', 'maker.helper.runtime.remove'].includes(call.method)), false);
});

test('Helper inspector searches bounded pages and displays unsupported signatures as text', async t => {
  const s = setup(t, (method, data) => {
    if (method === 'maker.helper.current') return { projectId: data.projectId, dllPath: 'C:\\helpers\\Game.dll', example: '// Helper', playerValues: 1, rootValues: 2, notes: [] };
    if (method === 'maker.helper.members') return { total: data.query ? 1 : 150, offset: data.offset, limit: 100, items: data.query
      ? [{ type: 'Game.Player', member: 'Unsafe', signature: 'void Unsafe(void* pointer)', available: false, reason: 'Pointer parameters <unsupported>', module: 'Game.dll', metadataToken: 0x06000012, kind: 'Method' }]
      : Array.from({ length: data.offset ? 50 : 100 }, (_, index) => ({ type: 'Game.Player', member: 'Health' + (index + data.offset), signature: 'int Health', available: true, reason: '' })) };
  });
  const button = label => [...s.w.document.querySelectorAll('button')].find(node => node.textContent === label);
  await until(() => s.api.state.helpers.size === 1);
  s.button('inspect-helper').click(); await until(() => s.button('workspace-dialog').open && !s.api.state.busy);
  assert.equal(s.w.document.querySelectorAll('.helper-members tbody tr').length, 100);
  assert.equal(s.calls.find(call => call.method === 'maker.helper.members').data.limit, 100);
  button('Next').click(); await until(() => s.w.document.querySelectorAll('.helper-members tbody tr').length === 50);
  assert.equal(s.calls.filter(call => call.method === 'maker.helper.members').at(-1).data.offset, 100);
  s.w.document.querySelector('#workspace-dialog input[type=search]').value = 'unsupported'; button('Search').click();
  await until(() => s.w.document.querySelectorAll('.helper-members tbody tr').length === 1);
  const details = s.w.document.querySelector('.helper-member-details');
  assert.match(details.textContent, /Unavailable in helper/);
  assert.match(details.textContent, /Pointer parameters <unsupported>/);
  assert.match(details.textContent, /Game\.dll/); assert.match(details.textContent, /0x06000012/);
  assert.equal(details.querySelector('unsupported'), null);
  assert.equal(s.calls.some(call => ['maker.attach', 'maker.run', 'maker.launch'].includes(call.method)), false);
});

test('inspector copies the reference for the helper pinned in the open control', async t => {
  const pinned = 'a'.repeat(64), latest = 'b'.repeat(64);
  const s = setup(t, (method, data) => {
    if (method === 'maker.helper.current') return { projectId: data.projectId, artifactId: latest, dllPath: 'C:\\helpers\\Game.dll', example: '// Current helper' };
    if (method === 'maker.helper.reference') return { artifactId: data.code.includes(pinned) ? pinned : null };
    if (method === 'maker.helper.members') return { total: 0, items: [] };
  });
  await until(() => s.api.state.helpers.size === 1);
  const reference = '#r "trainer-helper:' + pinned + '"';
  s.api.openDraft(s.api.blankControl(reference), null);
  s.button('inspect-helper').click();
  await until(() => s.button('workspace-dialog').open && !s.api.state.busy);
  assert.equal(s.calls.find(call => call.method === 'maker.helper.members').data.artifactId, pinned);
  assert.equal(s.button('workspace-dialog-content').querySelector('details pre').textContent, reference);
});

test('Inspector distinguishes access paths, instance members and original names, and copies editable type aliases', async t => {
  const entries = [
    { type: 'Game.bzUPlayer', member: 'f3', signature: 'System.Int32', available: true, kind: 'Field', module: 'Game.dll', metadataToken: 0x04000001,
      helperName: 'Health', helperSignature: 'int game.Player.Health { get; }', accessPath: 'game.Player.Health', helperType: 'DemoSdk.Player', suggestedAlias: 'Player',
      alternatePaths: ['game.Statics.World.current_health'] },
    { type: 'Game.bzUPlayer', member: 'f7', signature: 'void f7()', available: true, kind: 'Method',
      helperName: 'Heal', helperSignature: 'void DemoSdk.Player.Heal()', receiverType: 'DemoSdk.Player', helperType: 'DemoSdk.Player' },
    { type: 'Native strings', member: 'bzUPlayer', signature: 'ASCII string', available: false, kind: 'NativeString', reason: 'Literal text only' }
  ];
  const s = setup(t, (method, data) => {
    if (method === 'maker.helper.current') return { projectId: data.projectId, artifactId: 'd'.repeat(64), dllPath: 'C:\\Game.dll', example: '// Helper', notes: [] };
    if (method === 'maker.helper.members') return { total: entries.length, items: entries };
  });
  const copied = []; s.w.maker.copyText = async value => { copied.push(value); };
  const button = label => [...s.w.document.querySelectorAll('#workspace-dialog button')].find(node => node.textContent === label);
  await until(() => s.api.state.helpers.size === 1);
  s.button('inspect-helper').click(); await until(() => s.w.document.querySelectorAll('.helper-members tbody tr').length === 3);
  const details = s.w.document.querySelector('.helper-member-details');
  const rows = [...s.w.document.querySelectorAll('.helper-members tbody tr')];
  assert.match(rows[0].textContent, /game\.Player\.Health/);
  assert.match(details.textContent, /Game\.bzUPlayer/); assert.match(details.textContent, /f3/); assert.match(details.textContent, /game\.Statics\.World\.current_health/);
  button('Copy access path').click();
  const alias = details.querySelector('input'); assert.equal(alias.value, 'Player');
  button('Copy type alias').click(); await tick();
  alias.value = 'class'; alias.dispatchEvent(new s.w.Event('input')); assert.equal(button('Copy type alias').disabled, true);
  alias.value = 'LocalPlayer'; alias.dispatchEvent(new s.w.Event('input')); button('Copy type alias').click(); await tick();
  rows[1].click(); assert.match(details.textContent, /Requires an instance of DemoSdk\.Player/);
  assert.equal(button('Copy access path'), undefined); button('Copy receiver type').click(); await tick();
  rows[2].click(); assert.equal(button('Copy type alias'), undefined); assert.equal(button('Copy access path'), undefined);
  button('Copy game name').click(); await tick();
  assert.deepEqual(copied, ['game.Player.Health', 'using Player = global::DemoSdk.Player;', 'using LocalPlayer = global::DemoSdk.Player;', 'DemoSdk.Player', 'bzUPlayer']);
});

test('Inspector filters the catalog, selects with the keyboard and copies the selected member', async t => {
  const members = [
    { type: 'Game.Player', member: 'Health', signature: 'int Health { get; set; }', available: true, reason: '', kind: 'Field', module: 'Game.dll', metadataToken: 0x04000001 },
    { type: 'Game.Player', member: 'Heal', signature: 'void Heal(int amount)', helperSignature: 'void game.Player.Heal(int arg0)', available: true, reason: '', kind: 'Method', module: 'Game.dll', metadataToken: 0x06000001 },
    { type: 'Game.World', member: 'HealAll', signature: 'void HealAll()', available: false, reason: 'Unsupported', kind: 'Method', module: 'Game.dll', metadataToken: 0x06000002 }
  ];
  const s = setup(t, (method, data) => {
    if (method === 'maker.helper.current') return { projectId: data.projectId, artifactId: 'f'.repeat(64), dllPath: 'C:\\Game.dll', example: '// Helper', notes: [] };
    if (method === 'maker.helper.members') {
      const items = members.filter(item => (!data.kind || data.kind === item.kind) && (data.available == null || data.available === item.available) && (!data.type || data.type === item.type));
      return { total: items.length, offset: data.offset, limit: 100, items, methodDetails: items.map(item =>
        item.member === 'Heal' ? { parameters: [{ name: 'arg0', type: 'int' }], returnType: 'void' } : null) };
    }
  });
  const copied = []; s.w.maker.copyText = async value => { copied.push(value); };
  const button = label => [...s.w.document.querySelectorAll('#workspace-dialog button')].find(node => node.textContent === label);
  await until(() => s.api.state.helpers.size === 1); await s.api.newControl();
  const original = s.api.models().on.getValue();
  s.button('inspect-helper').click(); await until(() => !s.api.state.busy && s.w.document.querySelectorAll('.helper-members tbody tr').length === 3);
  const first = s.w.document.querySelector('.helper-members tbody tr');
  first.focus(); first.dispatchEvent(new s.w.KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true }));
  assert.equal(s.w.document.querySelector('.helper-members tr.selected b').textContent, 'Heal');
  assert.equal(s.w.document.querySelector('.helper-member-details h3').textContent, 'Heal');
  assert.equal(s.w.document.querySelector('.helper-member-details .method-parameter-name').textContent, 'arg0');
  assert.equal(s.w.document.querySelector('.helper-member-details .method-return code').textContent, 'void');
  button('Copy name').click(); button('Copy signature').click(); button('Copy reference').click(); await tick();
  assert.deepEqual(copied, ['Heal', 'void game.Player.Heal(int arg0)', '#r "trainer-helper:' + 'f'.repeat(64) + '"']);
  const kind = s.w.document.querySelector('select[aria-label="Member kind"]');
  const available = s.w.document.querySelector('select[aria-label="Member availability"]');
  kind.value = 'Method'; kind.dispatchEvent(new s.w.Event('change')); await until(() => s.w.document.querySelectorAll('.helper-members tbody tr').length === 2);
  available.value = 'true'; available.dispatchEvent(new s.w.Event('change')); await until(() => s.w.document.querySelectorAll('.helper-members tbody tr').length === 1);
  button('Only this type').click(); await tick();
  const request = s.calls.filter(call => call.method === 'maker.helper.members').at(-1).data;
  assert.equal(request.kind, 'Method'); assert.equal(request.available, true); assert.equal(request.type, 'Game.Player'); assert.equal(request.offset, 0);
  assert.equal(request.artifactId, 'f'.repeat(64));
  button('Clear filters').click(); await until(() => s.w.document.querySelectorAll('.helper-members tbody tr').length === 3);
  assert.equal(kind.value, ''); assert.equal(available.value, '');
  const details = s.w.document.querySelector('.helper-member-details');
  details.dispatchEvent(new s.w.KeyboardEvent('keydown', { key: 'f', ctrlKey: true, bubbles: true }));
  assert.equal(s.w.document.activeElement.type, 'search');
  assert.equal(s.api.models().on.getValue(), original);
  assert.equal(s.calls.some(call => ['maker.attach', 'maker.run', 'maker.launch'].includes(call.method)), false);
});

test('General native inspector filters discovery symbols without exposing runtime setup', async t => {
  const s = setup(t, (method, data) => {
    if (method === 'maker.helper.current') return { projectId: data.projectId, artifactId: 'a'.repeat(64), runtime: 'Native',
      projectEngine: 'Godot', projectResourceCount: 28, dllPath: 'C:\\helpers\\NativeGame.dll', example: '// Helper', notes: [] };
    if (method === 'maker.helper.members') return { total: 1, offset: 0, limit: 100, items: [{ type: 'Native exports',
      member: 'CreateWorld', signature: 'Export RVA 0x1000', available: false, reason: 'Native signature and calling convention are unverified.', kind: 'NativeExport' }] };
  });
  await until(() => s.api.state.helpers.size === 1);
  assert.equal([...s.button('helper-card').querySelectorAll('button')].some(button => /setup|game access|Runtime details/i.test(button.textContent)), false);
  assert.match(s.button('helper-card').textContent, /Godot · 28 project resources/);
  s.button('inspect-helper').click(); await until(() => !s.api.state.busy && s.w.document.querySelector('.helper-members tr.selected'));
  const kind = s.w.document.querySelector('select[aria-label="Member kind"]');
  assert.ok([...kind.options].some(option => option.value === 'NativeType'));
  assert.equal(kind.value, 'ProjectResource');
  assert.equal(s.calls.find(call => call.method === 'maker.helper.members').data.kind, 'ProjectResource');
  kind.value = 'NativeExport'; kind.dispatchEvent(new s.w.Event('change')); await tick();
  assert.equal(s.calls.filter(call => call.method === 'maker.helper.members').at(-1).data.kind, 'NativeExport');
  assert.match(s.w.document.querySelector('.helper-member-details').textContent, /Unavailable in helper/);
  kind.value = 'ProjectResource'; kind.dispatchEvent(new s.w.Event('change')); await tick();
  assert.equal(s.calls.filter(call => call.method === 'maker.helper.members').at(-1).data.kind, 'ProjectResource');
  assert.equal(s.calls.some(call => ['maker.attach', 'maker.run', 'maker.launch', 'maker.helper.runtime.inspect', 'maker.helper.runtime.install'].includes(call.method)), false);
});

for (const [engine, category, member, location, browse, suffix, copyLabel] of [
  ['Godot', 'Scripts', 'Player', 'res://actors/Player.gd.remap', 'Browse scenes and scripts', '.ResourcePath', 'path'],
  ['GameMaker', 'Objects', 'obj_player', 'data.win/OBJT/7', 'Browse objects and rooms', '.RequireId()', 'ID'],
  ['Source', 'Scripts', 'player_nut', 'tf/pak01_dir.vpk!/scripts/player.nut', 'Browse project resources', '.ResourcePath', 'path'],
  ['Source 2', 'Maps', 'arena_vmap_c', 'game/pak01_dir.vpk!/maps/arena.vmap_c', 'Browse project resources', '.ResourcePath', 'path'],
  ['Unreal Engine', 'Assets', 'Player_uasset', 'Game/Content/Player.uasset', 'Browse project resources', '.ResourcePath', 'path'],
  ['RPG Maker VX Ace', 'Scripts', 'Game_Player', 'Data/Scripts.rvdata2#/7', 'Browse project resources', '.ResourcePath', 'path']
]) test(`${engine} resource browsing provides exact C# lookups without changing the starter`, async t => {
  const resourceAccess = `game.Resources.${category}.${member}`;
  const s = setup(t, (method, data) => {
    if (method === 'maker.helper.current') return { projectId: data.projectId, artifactId: 'b'.repeat(64), runtime: 'Native',
      projectEngine: engine, projectResourceCount: 1, dllPath: 'C:\\helpers\\NativeGame.dll', example: '// My helper starter', notes: [] };
    if (method === 'maker.helper.members') return { total: 1, offset: 0, limit: 100, items: [{ type: `${engine} ${category.slice(0, -1)}`,
      member, signature: location, helperSignature: resourceAccess, helperName: resourceAccess, helperType: 'TrainerStudio.Core.EngineProjectEntry',
      available: true, reason: 'Offline project resource.', kind: 'ProjectResource' }] };
  });
  const copied = []; s.w.maker.copyText = async value => { copied.push(value); };
  const button = label => [...s.w.document.querySelectorAll('#workspace-dialog button')].find(node => node.textContent === label);
  await until(() => s.api.state.helpers.size === 1); await s.api.newControl();
  const original = s.api.models().on.getValue();
  assert.match(s.button('helper-card').textContent, /offline/);
  [...s.button('helper-card').querySelectorAll('button')].find(node => node.textContent === browse).click();
  await until(() => !s.api.state.busy && s.w.document.querySelector('.helper-members tr.selected'));
  assert.equal(s.calls.find(call => call.method === 'maker.helper.members').data.kind, 'ProjectResource');
  const details = s.w.document.querySelector('.helper-member-details');
  assert.match(details.textContent, /Project resource · available offline/);
  assert.match(details.textContent, /Packaged location/);
  assert.equal(details.textContent.includes(resourceAccess + suffix), true);
  assert.equal(button('Copy type alias'), undefined);
  assert.doesNotMatch(details.textContent, /Metadata token/);
  button(`Copy C# ${copyLabel}`).click(); await tick();
  assert.match(details.textContent, /Paste it below the game declaration/);
  button('Copy resource name').click(); await tick();
  button('Copy resource lookup').click(); await tick();
  assert.deepEqual(copied, [resourceAccess + suffix, member, resourceAccess]);
  button('Only this resource kind').click(); await tick();
  assert.equal(s.calls.filter(call => call.method === 'maker.helper.members').at(-1).data.type, `${engine} ${category.slice(0, -1)}`);
  assert.equal(s.api.models().on.getValue(), original);
  assert.equal(s.calls.some(call => ['maker.attach', 'maker.run', 'maker.launch'].includes(call.method)), false);
});

test('older resource indexes keep their list lookup without offering single-resource expressions', async t => {
  const lookup = 'game.Project.Find("obj_player", kind: "Object")';
  const s = setup(t, (method, data) => {
    if (method === 'maker.helper.current') return { projectId: data.projectId, artifactId: 'c'.repeat(64), runtime: 'Native',
      projectEngine: 'GameMaker', projectResourceCount: 1, dllPath: 'C:\\helpers\\OldGame.dll', example: '// Older starter', notes: [] };
    if (method === 'maker.helper.members') return { total: 1, offset: 0, limit: 100, items: [{ type: 'GameMaker Object', member: 'obj_player',
      signature: 'data.win/OBJT/7', helperSignature: lookup, helperType: 'TrainerStudio.Core.EngineProjectEntry', available: true, kind: 'ProjectResource' }] };
  });
  const copied = []; s.w.maker.copyText = async value => { copied.push(value); };
  await until(() => s.api.state.helpers.size === 1);
  s.button('inspect-helper').click(); await until(() => !s.api.state.busy && s.w.document.querySelector('.helper-members tr.selected'));
  const buttons = [...s.w.document.querySelectorAll('.helper-member-details button')];
  assert.equal(buttons.some(node => node.textContent === 'Copy C# ID'), false);
  buttons.find(node => node.textContent === 'Copy resource lookup').click(); await tick();
  assert.deepEqual(copied, [lookup]);
});

test('theHunter inspector lets authors filter its own RTTI evidence', async t => {
  const s = setup(t, (method, data) => {
    if (method === 'maker.helper.current') return { projectId: data.projectId, artifactId: 'a'.repeat(64),
      runtime: 'TheHunterApex', dllPath: 'C:\\helpers\\Hunter.dll', example: '// Helper', notes: [] };
    if (method === 'maker.helper.members') return { total: 1, offset: 0, limit: 100, items: [
      { type: 'Apex RTTI', member: 'CAnimalGroup', signature: 'Native type name', available: false, reason: 'Game RTTI diagnostic string.', kind: 'NativeType' }
    ] };
  });
  await until(() => s.api.state.helpers.size === 1);
  s.button('inspect-helper').click();
  await until(() => s.w.document.querySelector('.helper-members tr.selected'));
  const kind = s.w.document.querySelector('select[aria-label="Member kind"]');
  assert.ok([...kind.options].some(option => option.value === 'Object'));
  kind.value = 'NativeType'; kind.dispatchEvent(new s.w.Event('change')); await tick();
  assert.equal(s.calls.filter(call => call.method === 'maker.helper.members').at(-1).data.kind, 'NativeType');
  assert.match(s.w.document.querySelector('.helper-member-details').textContent, /CAnimalGroup/);
});

test('Inspector drops superseded searches during debounce and ignores replies after closing', async t => {
  const pending = new Map();
  const result = member => ({ total: 1, offset: 0, limit: 100, items: [{ type: 'Game.Player', member, signature: 'int ' + member, available: true, reason: '', kind: 'Field' }] });
  const s = setup(t, (method, data) => {
    if (method === 'maker.helper.current') return { projectId: data.projectId, artifactId: 'current', dllPath: 'C:\\Game.dll', example: '// Helper', notes: [] };
    if (method === 'maker.helper.members') return data.query ? new Promise((resolve, reject) => pending.set(data.query, { resolve, reject })) : result('Initial');
  });
  const button = label => [...s.w.document.querySelectorAll('#workspace-dialog button')].find(node => node.textContent === label);
  await until(() => s.api.state.helpers.size === 1);
  s.button('inspect-helper').click(); await until(() => !s.api.state.busy && s.w.document.querySelector('.helper-members tr.selected'));
  const query = s.w.document.querySelector('#workspace-dialog input[type=search]');
  query.value = 'old'; button('Search').click(); await until(() => pending.has('old'));
  query.value = 'new'; query.dispatchEvent(new s.w.Event('input'));
  pending.get('old').resolve(result('Stale')); await tick();
  assert.equal(s.w.document.querySelector('.helper-members tbody').textContent, '');
  await until(() => pending.has('new')); pending.get('new').resolve(result('Current'));
  await until(() => s.w.document.querySelector('.helper-member-details h3')?.textContent === 'Current');
  query.value = 'closed'; button('Search').click(); await until(() => pending.has('closed'));
  s.button('workspace-dialog').close(); pending.get('closed').reject(new Error('Late failure')); await tick();
  assert.equal(s.button('workspace-dialog').open, false); assert.doesNotMatch(s.button('toast').textContent, /Late failure/);
  s.button('inspect-helper').click(); await until(() => !s.api.state.busy && s.w.document.querySelector('.helper-member-details h3')?.textContent === 'Initial');
});

test('helper progress shows the current step, finished steps and elapsed time without moving backwards', async t => {
  let finish, request;
  const s = setup(t, (method, data) => {
    if (method === 'maker.helper') { request = data; return new Promise(resolve => { finish = resolve; }); }
  });
  await until(() => s.api.state.projectId);
  s.button('helper').click(); await until(() => finish);
  s.emit({ name: 'maker.helper.progress', data: { ...request, stage: 'generate', message: 'Generating and compiling the typed helper…' } });
  assert.equal(s.button('helper-progress-step').textContent, 'Step 3 of 5 · Compile the helper');
  assert.deepEqual([...s.w.document.querySelectorAll('#helper-progress-steps span')].map(node => node.className), ['done', 'done', 'current', '', '']);
  assert.match(s.button('helper-progress-time').textContent, /^\d+ s$/);
  assert.equal(s.button('helper-progress-hint').hidden, true, 'the long-compile hint waits until compilation is actually slow');
  s.emit({ name: 'maker.helper.progress', data: { ...request, stage: 'discover', message: 'Late discovery' } });
  assert.match(s.button('helper-progress-step').textContent, /^Step 3 of 5/, 'late stages never move the step backwards');
  finish(generated(request, s.projects)); await until(() => !s.api.state.busy);
  assert.equal(s.button('helper-progress').hidden, true);
  assert.ok([...s.w.document.querySelectorAll('#output div')].some(node => /Ready to code: .* in \d+ s\./.test(node.textContent)));
});
