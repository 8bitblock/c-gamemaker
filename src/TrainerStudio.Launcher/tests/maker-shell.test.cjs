'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const { randomUUID } = require('node:crypto');
const directory = path.join(__dirname, '../maker');
const tick = () => new Promise(resolve => setTimeout(resolve, 10));
function setup(t, { initialProject = true, executablePath, networkBinding, hustle } = {}) {
  const dom = new JSDOM(fs.readFileSync(path.join(directory, 'index.html'), 'utf8'), { url: 'https://maker.test', runScripts: 'outside-only' });
  const w = dom.window; t.after(() => w.close()); w.structuredClone = structuredClone; w.crypto.randomUUID = randomUUID; w.confirm = () => true;
  w.HTMLDialogElement.prototype.showModal = function () { this.open = true; };
  w.HTMLDialogElement.prototype.close = function (value = '') { this.open = false; this.returnValue = value; this.dispatchEvent(new w.Event('close')); };
  const projects = ['First project', 'Second project'].map(displayName => ({ id: randomUUID(), displayName, executablePath: 'C:\\fixture.exe', launchExecutablePath: '', launchArguments: '', workingDirectory: '', iconPath: '', sourceRoot: '', backend: 'Auto', monoEndpoint: '127.0.0.1:10000', controls: [], helpers: [], adapters: [] }));
  const calls = [], backupSnapshotId = randomUUID(); let callback;
  if (executablePath) projects[0].executablePath = executablePath;
  if (hustle) { projects[0].executablePath = 'C:/games/YourOnlyMoveIsHUSTLE.exe'; projects[0].launchExecutablePath = 'project-file:YomiSession.exe'; }
  const buildSettings = { bundleId: randomUUID(), projectIds: [projects[0].id], outputPath: 'C:/out/Trainers.exe' };
  w.maker = { onEvent: fn => { callback = fn; }, initialProject: async () => initialProject ? projects[0].id : null, setHotkeys: async () => [], confirmClose: async value => calls.push({ method: 'confirmClose', value }),
    invoke: async (method, data) => {
      calls.push({ method, data });
      if (['maker.library', 'maker.reload'].includes(method)) return { profiles: structuredClone(projects) };
      if (method === 'maker.status') return { memory: null };
      if (method === 'maker.hustleSession' && hustle) return structuredClone(hustle.current);
      if (method === 'maker.startHustleSession' && hustle) { hustle.current = hustle.ready; return structuredClone(hustle.ready); }
      if (method === 'maker.attach' && hustle) return { projectId: data.projectId, memory: { attached: true, processId: data.processId, architecture: 'X64' }, target: { processId: data.processId }, buildAccepted: true };
      if (method === 'maker.discovery.networkBinding' && networkBinding) return networkBinding(data);
      if (method === 'maker.inputs.preview') return { parameters: data.parameters || [], scriptDefinesInputs: !!data.scriptDefinesInputs };
      if (method === 'maker.control.draftLoad') return null;
      if (method === 'maker.project.captureBackup') return { snapshotId: backupSnapshotId };
      if (method === 'maker.saveControl') { const p = projects.find(p => p.id === data.projectId); p.controls.push(structuredClone(data.control)); return structuredClone(p); }
      if (method === 'maker.authoring.context') return { helpers: [], adapters: [], templates: [], builtInTemplates: [] };
      if (method === 'maker.debug.preferences') return { breakpoints: [], watches: [] };
      if (method === 'maker.processes') return [];
      if (method === 'maker.build.settings') return structuredClone(buildSettings);
      if (method === 'maker.build.saveSettings') return Object.assign(buildSettings, structuredClone(data));
      if (method === 'maker.files.list') return [];
      if (method === 'maker.discovery.gameData') return { snapshotId: 'retail', total: 0, items: [], offset: 0, warnings: [], counts: {} };
      if (method === 'maker.discovery.networkMethods') return { provider: 'Unavailable', message: 'No method catalog.', methods: [], total: 0, offset: 0, limit: 50 };
      if (method === 'maker.debug.status') return { state: { status: 'Detached' }, capabilities: {} };
      return { success: true };
    }, chooseFile: async () => null, chooseFolder: async () => null };
  function model() {
    let value = '', version = 1, changed = () => {};
    return { setValue(v) { value = v; version++; changed(); }, getValue: () => value, getVersionId: () => version,
      getEOL: () => '\n', getOffsetAt: pos => pos.column - 1, onDidChangeContent: fn => { changed = fn; } };
  }
  class Range {
    constructor(sl, sc, el, ec) { Object.assign(this, { startLineNumber: sl, startColumn: sc, endLineNumber: el, endColumn: ec }); }
    getStartPosition() { return { lineNumber: this.startLineNumber, column: this.startColumn }; }
    getEndPosition() { return { lineNumber: this.endLineNumber, column: this.endColumn }; }
    equalsRange(other) { return Object.keys(this).every(key => this[key] === other[key]); }
  }
  const edits = [], snippet = { cancel() {}, insert(value) { edits.push(value); } };
  const editor = { updateOptions() {}, setModel(m) { this.model = m; }, getModel() { return this.model; },
    layout() {}, focus() {}, getContribution: id => id === 'snippetController2' ? snippet : null,
    getSelection() { return this.selection; }, selection: new Range(1, 1, 1, 1) };
  w.monaco = { Range, editor: { createModel: model, create: () => editor, defineTheme() {}, setModelMarkers() {} }, languages: { registerCompletionItemProvider() {}, registerSignatureHelpProvider() {}, CompletionItemKind: {} }, MarkerSeverity: {} };
  w.require = (_, done) => done(); w.require.config = () => {};
  for (const file of ['tools-memory-debug.js', 'method-arguments.js', 'network-snippet.js', 'tools-discovery.js', 'tools-authoring.js', 'tools-project.js', 'tools-portable.js', '../shared/drawing-settings.js', '../shared/hustle-session.js']) w.eval(fs.readFileSync(path.join(directory, file), 'utf8'));
  w.eval(fs.readFileSync(path.join(directory, 'maker.js'), 'utf8') + '\nwindow.__shell = {state,activateTool,openDraft,newControl,selectProject,collectDraft,saveControl,isDirty,showLibrary,renderLibrary,refreshLibraryProcesses,refreshStatus,toolContext,refreshScriptInputs,insertScriptInput,setTab,run,models:()=>models};');
  return { w, calls, projects, buildSettings, backupSnapshotId, editor, edits, api: w.__shell, event: value => callback(value), button: label => [...w.document.querySelectorAll('button')].find(node => node.textContent === label) };
}
const networkMethod = { system: 'Godot / HUSTLE', owner: 'Network', name: 'send_action',
  signature: 'send_action(action, data, extra, player_id)', source: 'Network.gd:697',
  parameters: ['action','data','extra','player_id'].map(name => ({ name })) };

function guardObservation(runId, key, label, value, timestamp = '2026-11-09T10:12:13.000Z') {
  return { name: 'script.observation', data: { key, label, value, subject: 'Multiplayer', timestamp, runId } };
}
function attachObservationFixture(s, sessionId = randomUUID()) {
  s.api.state.status = { projectId: s.projects[0].id, memory: { attached: true, sessionId, processId: 123 },
    target: { processId: 123, startTimeUtcTicks: '639284523103285211' } };
  return sessionId;
}
test('Maker renders all eight HUSTLE guard observations including the full prediction value', async t => {
  const s = setup(t, { hustle: { current: { state: 'ready', processId: 123, startTimeUtcTicks: '639284523103285211' } } });
  await tick(); attachObservationFixture(s);
  const runId = randomUUID(), prediction = 'Previewing the confirmed P2 move against your current selection. '.repeat(4).slice(0, 200);
  s.event({ name: 'script.state', data: { running: true, state: 'running', runId } });
  s.event(guardObservation(runId, 'yomi-turn-1', 'Turn', 'Earlier fighter inspection'));
  assert.equal(s.w.document.getElementById('output-pane').classList.contains('hustle-lock-results'), false);
  const cards = [['move','Opponent move','P2 locked Jump · tick 12'], ['position','Lock position','Stage X 20, Y 0'],
    ['prediction','Game prediction',prediction], ['aim','Move direction','up (X 0, Y -50)'], ['di','Directional influence','left'],
    ['target','Target at lock','No known target'], ['inputs','Move inputs','Height · Low'], ['options','Committed options','Options · Flip off']];
  for (const [key,label,value] of cards) s.event(guardObservation(runId, 'yomi-mp-' + key, label, value));
  s.event({ name: 'script.state', data: { running: false, state: 'completed', runId } });
  const rows = Array.from(s.w.document.querySelectorAll('#observations .observation'));
  assert.deepEqual(rows.map(row => row.querySelector('span').textContent), [...cards.map(card => card[1]), 'Turn']);
  assert.equal(rows[2].querySelector('b').textContent, prediction);
  assert.match(rows[2].title, /Multiplayer/);
  assert.ok(s.w.document.getElementById('output-pane').classList.contains('hustle-lock-results'));
  s.w.document.getElementById('clear-output').click();
  assert.equal(s.w.document.getElementById('output-pane').classList.contains('hustle-lock-results'), false);
});

test('Maker drops stale HUSTLE prediction observations after exit and on another project', async t => {
  const s = setup(t); await tick();
  const sessionId = attachObservationFixture(s), runId = randomUUID();
  const update = guardObservation(runId, 'yomi-mp-prediction', 'Game prediction', 'Previewing Jump at tick 12.');
  s.event({ name: 'script.state', data: { running: true, state: 'running', runId } });
  s.event(update);
  assert.match(s.w.document.querySelector('#observations').textContent, /Previewing Jump/);
  s.event({ name: 'session.exited', data: { sessionId, processId: 123 } });
  s.event(update);
  assert.equal(s.w.document.querySelector('#observations').textContent, '');
  await tick();
  attachObservationFixture(s);
  const otherRun = randomUUID();
  s.event({ name: 'script.state', data: { running: true, state: 'running', runId: otherRun } });
  await s.api.selectProject(s.projects[1].id);
  s.event(guardObservation(otherRun, 'yomi-mp-prediction', 'Game prediction', 'Old game'));
  assert.equal(s.w.document.querySelector('#observations').textContent, '');
});

test('Maker rejects delayed script results while preserving the current attachment and its layout', async t => {
  const s = setup(t); await tick();
  const sessionId = attachObservationFixture(s), earlier = randomUUID(), current = randomUUID();
  const update = runId => guardObservation(runId, 'yomi-mp-prediction', 'Game prediction', runId === current ? 'Latest' : 'Earlier');
  const active = runId => s.event({ name: 'script.state', data: { running: true, state: 'running', runId } });
  const rows = s.w.document.getElementById('observations');
  active(earlier); s.event(update(earlier)); active(current); s.event(update(current)); s.event(update(earlier));
  s.event({ name: 'session.exited', data: { sessionId: randomUUID(), processId: 123 } });
  assert.match(rows.textContent, /Latest/);
  assert.equal(s.api.state.status.memory.sessionId, sessionId);
  assert.equal(s.w.document.getElementById('output-pane').classList.contains('hustle-lock-results'), false);
  s.event({ name: 'worker.disconnected', data: 'memory' });
  s.event(update(current));
  assert.equal(rows.textContent, '');
  await tick();
});

test('Maker HUSTLE restart confirms the existing game and then attaches only the new ready PID', async t => {
  const old = { state: 'unmanaged', processId: 111, startTimeUtcTicks: '639284523103285211', message: 'Use a trainer session to enable these controls.' };
  const ready = { state: 'ready', processId: 222, startTimeUtcTicks: '639284523103285999' };
  const s = setup(t, { hustle: { current: old, ready } });
  await tick();
  const d = s.w.document;
  assert.equal(d.querySelector('#attach').hidden, true);
  assert.equal(d.querySelector('#launch').textContent, 'Restart HUSTLE and attach');
  d.querySelector('#launch').click(); await tick();
  d.querySelector('#hustle-restart-dialog button:first-child').click(); await tick();
  assert.ok(!s.calls.some(c => c.method === 'maker.startHustleSession' || c.method === 'maker.attach'));
  d.querySelector('#launch').click(); await tick();
  d.querySelector('#hustle-restart-dialog button:last-child').click(); await tick();
  assert.deepEqual(JSON.parse(JSON.stringify(s.calls.filter(c => c.method === 'maker.startHustleSession' || c.method === 'maker.attach').map(c => c.data))), [
    { projectId: s.projects[0].id, processId: old.processId, startTimeUtcTicks: old.startTimeUtcTicks, closeExisting: true },
    { projectId: s.projects[0].id, processId: ready.processId, startTimeUtcTicks: ready.startTimeUtcTicks }
  ]);
  assert.match(d.querySelector('#status-text').textContent, /Attached.*222/);
  assert.ok(!s.calls.some(c => c.method === 'maker.launch' || c.method === 'maker.run'));
});

test('HUSTLE actions insert awaitable project calls with four editable arguments', async t => {
  for (const outbound of [false, true]) {
    const name = outbound ? 'send_action_to_opponent' : 'send_action';
    const target = 'new global::YomiPractice.Maker.Network(Api, AssetPath("YomiSession.exe")).' + name;
    const s = setup(t, { networkBinding: request => {
      assert.equal(request.sendToOpponent, outbound);
      return { kind: 'project', reference: '#r "YomiMakerClient.dll"', callTarget: target, parameters: networkMethod.parameters };
    } });
    await tick(); s.api.activateTool('network');
    assert.ok(await s.api.toolContext().insertNetworkMethod(networkMethod, () => true, outbound));
    const template = s.edits[0][0].template;
    assert.equal(template, '#r "YomiMakerClient.dll"\nawait ' + target + '(${1:action}, ${2:data}, ${3:extra}, ${4:player_id});$0');
    assert.ok(!s.calls.some(c => ['maker.run','maker.attach','maker.saveControl'].includes(c.method)));
  }
});

test('network insertion can open an unsaved script with one stop per argument', async t => {
  const s = setup(t, { networkBinding: () => ({ kind: 'reference', message: 'No C# helper exposes this RPC.' }) });
  await tick(); s.api.activateTool('network');
  const result = await s.api.toolContext().insertNetworkMethod(networkMethod, () => true);
  assert.equal(result, true);
  assert.equal(s.api.state.activeTool, 'studio');
  assert.equal(s.api.state.draft.name, 'send_action');
  assert.equal(s.api.state.saved, null);
  assert.equal(s.edits[0][0].template, '/* Network.send_action(${1:action}, ${2:data}, ${3:extra}, ${4:player_id}); */$0');
  assert.ok(!s.calls.some(x => ['maker.run', 'maker.saveControl', 'maker.attach'].includes(x.method)));
});

test('a bound insertion targets the selected Off-script range and includes its helper reference in the same snippet', async t => {
  const reference = '#r "trainer-helper:' + '4'.repeat(64) + '"';
  const s = setup(t, { networkBinding: () => ({ kind: 'helper', callTarget: 'new global::Game.Root(Api).Net.Send',
    reference, parameters: [{ name: 'id' }, { name: 'text', defaultValue: '"$}"' }] }) });
  await tick(); await s.api.newControl();
  const control = { ...s.api.state.draft, script: 'Log("keep this On script");', kind: 'ScriptToggle', disableScript: 'before SLOT after' };
  s.api.openDraft(control, control); s.api.setTab('off');
  s.editor.selection = new s.w.monaco.Range(1, 8, 1, 12);
  s.api.activateTool('network');
  assert.equal(await s.api.toolContext().insertNetworkMethod({ ...networkMethod, parameters: [{}, {}] }, () => true), true);
  assert.equal(s.api.state.tab, 'off');
  assert.equal(s.calls.find(c => c.method === 'maker.discovery.networkBinding').data.code, 'before  after');
  assert.equal(s.api.models().on.getValue(), control.script);
  assert.equal(s.edits[0].length, 2);
  assert.equal(s.edits[0][0].template, reference + '\n');
  assert.equal(s.edits[0][1].range, s.editor.selection);
  assert.equal(s.edits[0][1].template, 'new global::Game.Root(Api).Net.Send(${1:id}, ${2:"\\$\\}"});$0');
});

test('a changed draft or tab cannot receive an older network selection', async t => {
  let resolve;
  const s = setup(t, { networkBinding: () => new Promise(yes => { resolve = yes; }) });
  await tick(); await s.api.newControl(); s.api.activateTool('network');
  const insertion = s.api.toolContext().insertNetworkMethod(networkMethod, () => true);
  s.api.models().on.setValue('Log("new edit");');
  resolve({ kind: 'reference' });
  assert.equal(await insertion, false);
  assert.equal(s.edits.length, 0);
  assert.equal(s.api.models().on.getValue(), 'Log("new edit");');
  assert.equal(s.api.state.activeTool, 'network');
  await assert.rejects(s.api.toolContext().insertNetworkMethod({ ...networkMethod, parameters: null }, () => true), /unavailable/i);
  assert.equal(s.calls.filter(c => c.method === 'maker.discovery.networkBinding').length, 1);
});

test('an overloaded helper call retains its selected value type when the placeholder is replaced', async t => {
  const binding = { kind: 'helper', overloaded: true, callTarget: 'new global::Root(Api).Transport.Send',
    parameters: [{ name: 'id', type: 'uint' }, { name: 'buffer', type: 'byte[]', modifier: 'ref' }] };
  const s = setup(t, { networkBinding: () => binding });
  await tick(); s.api.activateTool('network');
  await s.api.toolContext().insertNetworkMethod({ ...networkMethod, parameters: [{}, {}] }, () => true);
  assert.equal(s.edits[0][0].template, 'new global::Root(Api).Transport.Send((uint)(${1:id}), ref ${2:buffer});$0');
});

test('the complete Maker workbench opens every tool inside Electron without classic UI', async t => {
  const s = setup(t); await tick();
  assert.equal(s.api.state.projectId, s.projects[0].id);
  assert.equal(s.w.document.querySelectorAll('#tool-nav button').length, 14);
  for (const id of ['project', 'studio', 'memory', 'debugger', 'discovery', 'network', 'ids', 'recovery', 'composer', 'helpers', 'adapters', 'unity', 'files', 'portable']) {
    const nav = s.w.document.querySelector(`[data-tool="${id}"]`);
    nav.click(); await tick();
    assert.equal(s.api.state.activeTool, id);
    assert.equal(nav.getAttribute('aria-current'), 'page');
    assert.equal(s.w.document.querySelectorAll('#tool-nav .active').length, 1);
    if (nav.closest('details')) assert.equal(nav.closest('details').open, true);
    assert.equal(s.w.document.getElementById('workshop-actions').hidden, id !== 'studio');
    assert.ok(s.w.document.getElementById('tool-title').textContent);
  }
  assert.equal(s.w.document.getElementById('classic'), null);
});

test('the workshop can change Draw output for an attached project and ignores another process status', async t => {
  const s = setup(t); await tick();
  const id = s.api.state.projectId, sessionId = randomUUID(), processId = 123;
  const memory = { attached: true, processId, sessionId, architecture: 'x64' };
  const original = s.w.maker.invoke, calls = [];
  s.w.maker.invoke = async (method, input) => {
    if (method === 'maker.status') return { projectId: id, target: { processId }, memory };
    if (method === 'maker.drawingMode') {
      calls.push(structuredClone(input));
      return { sessionId, processId, mode: input.mode || 'auto', renderer: input.renderer || 'auto', backend: 'idle', message: '' };
    }
    return original(method, input);
  };
  await s.api.refreshStatus(); await tick();
  const select = s.w.document.getElementById('drawing-mode'), status = s.w.document.getElementById('drawing-status');
  assert.deepEqual(calls, [{ id, sessionId }]); assert.equal(select.value, 'auto');
  const renderer = s.w.document.getElementById('internal-renderer');
  assert.deepEqual(Array.from(renderer.options, option => option.value), ['auto', 'directx9', 'directx11', 'directx12', 'opengl']);
  renderer.value = 'opengl'; renderer.dispatchEvent(new s.w.Event('change')); await tick();
  assert.deepEqual(calls.at(-1), { id, sessionId, renderer: 'opengl' }); assert.equal(renderer.value, 'opengl');
  select.value = 'desktop'; select.dispatchEvent(new s.w.Event('change')); await tick();
  assert.deepEqual(calls.at(-1), { id, sessionId, mode: 'desktop' });
  s.event({ name: 'script.drawingStatus', data: { mode: 'desktop', sessionId, processId, backend: 'desktop', message: 'Using desktop drawing.' } });
  s.event({ name: 'script.drawingStatus', data: { mode: 'auto', sessionId, processId: 456, backend: 'directx12', message: 'other game' } });
  assert.equal(status.textContent, 'Using desktop drawing.');
  assert.equal(select.value, 'desktop');
});

test('workshop ID lookup opens without discarding an unfinished script', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  s.api.models().on.setValue('Log("Unfinished");');
  s.w.document.getElementById('id-lookup').click(); await tick();
  assert.equal(s.api.state.activeTool, 'ids');
  assert.equal(s.api.models().on.getValue(), 'Log("Unfinished");');
  assert.equal(s.api.isDirty(), true);
  assert.equal(s.calls.some(call => call.method === 'maker.discovery.ids'), true);
});

test('Network methods opens for the active project from the overview and workshop and preserves a draft', async t => {
  const s = setup(t); await tick();
  const shortcut = s.w.document.getElementById('network-methods'), projectId = s.projects[0].id;
  assert.equal(shortcut.hidden, false);
  shortcut.click(); await tick();
  assert.equal(s.api.state.activeTool, 'network');
  assert.equal(s.w.document.querySelector('#tool-nav [data-tool="network"]').getAttribute('aria-current'), 'page');
  assert.equal(shortcut.hidden, true);
  assert.deepEqual(s.calls.filter(call => call.method === 'maker.discovery.networkMethods').map(call => call.data.projectId), [projectId]);
  assert.match(s.w.document.getElementById('tool-host').textContent, /No method catalog/);
  await s.api.newControl(); s.api.models().on.setValue('Log("Unfinished network test");');
  assert.equal(shortcut.hidden, false); shortcut.click(); await tick();
  assert.equal(s.api.models().on.getValue(), 'Log("Unfinished network test");');
  assert.equal(s.api.isDirty(), true);
  assert.equal(s.calls.some(call => ['maker.helper', 'maker.attach', 'maker.launch', 'maker.run'].includes(call.method)), false);
});

test('one click opens Arma data from the overview and workshop without a helper or attachment', async t => {
  const s = setup(t, { executablePath: 'C:\\Arma Reforger\\ArmaReforgerSteam.exe' }); await tick();
  const action = s.w.document.getElementById('id-lookup');
  assert.equal(action.hidden, false); assert.equal(action.textContent, 'Find Arma data');
  action.click(); await tick();
  assert.equal(s.w.document.getElementById('tool-title').textContent, 'Find Arma data');
  assert.equal(s.w.document.querySelector('[data-tool="ids"]').textContent, 'Find Arma data');
  assert.equal(s.calls.filter(item => item.method === 'maker.discovery.gameData').length, 1);
  assert.equal(s.calls.some(item => ['maker.helper', 'maker.attach', 'maker.discovery.ids'].includes(item.method)), false);
  await s.api.newControl(); s.api.models().on.setValue('Log("Keep this draft");');
  assert.equal(action.hidden, false); action.click(); await tick();
  assert.equal(s.api.models().on.getValue(), 'Log("Keep this draft");');
  assert.equal(s.api.isDirty(), true);
});

test('publishing from the overview protects unfinished edits and locks project changes until completion', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  s.api.models().on.setValue('Log("Unfinished");');
  s.api.activateTool('project');
  s.w.confirm = () => false;
  s.button('Publish to Launcher').click(); await tick();
  assert.equal(s.calls.some(call => call.method === 'maker.publish'), false);
  assert.equal(s.api.isDirty(), true);
  const invoke = s.w.maker.invoke; let finish, published;
  s.w.maker.invoke = (method, data) => method === 'maker.publish'
    ? new Promise(resolve => { published = data; finish = resolve; }) : invoke(method, data);
  s.w.confirm = () => true;
  const publish = s.button('Publish to Launcher'); publish.click(); await tick();
  assert.equal(s.api.state.busy, true);
  assert.equal(published.projectId, s.projects[0].id);
  await s.api.selectProject(s.projects[1].id);
  assert.equal(s.api.state.projectId, s.projects[0].id);
  finish({ message: 'Published saved controls.' }); await tick();
  assert.equal(s.api.state.busy, false);
  assert.equal(publish.disabled, false);
  assert.equal(s.api.models().on.getValue(), 'Log("Unfinished");');
  assert.equal(s.api.isDirty(), true);
  assert.match(s.w.document.getElementById('tool-host').textContent, /Published saved controls/);
});

test('normal startup opens the project library and a card opens its overview', async t => {
  const s = setup(t, { initialProject: false }); await tick();
  const doc = s.w.document;
  assert.equal(s.api.state.projectId, null);
  assert.equal(doc.getElementById('welcome').hidden, false);
  assert.equal(doc.getElementById('workspace').hidden, true);
  assert.equal(doc.querySelectorAll('.project-tile').length, 2);
  assert.equal(s.calls.some(call => call.method === 'maker.control.draftLoad' || call.method === 'maker.attach'), false);
  doc.querySelector('.project-tile').click(); await tick();
  assert.equal(s.api.state.projectId, s.projects[0].id);
  assert.equal(s.api.state.activeTool, 'project');
  assert.equal(doc.getElementById('welcome').hidden, true);
  assert.equal(doc.getElementById('workspace').hidden, false);
});

test('project search and archive filtering preserve the full saved library', async t => {
  const s = setup(t, { initialProject: false }); await tick();
  const doc = s.w.document;
  s.api.state.library.profiles[1].archived = true; s.api.renderLibrary();
  assert.equal(doc.querySelectorAll('.project-tile').length, 1);
  const search = doc.getElementById('project-search'); search.value = 'SECOND'; search.dispatchEvent(new s.w.Event('input'));
  assert.equal(doc.querySelectorAll('.project-tile').length, 0);
  assert.match(doc.getElementById('library-empty-text').textContent, /No matching projects/);
  doc.getElementById('library-archived').checked = true; doc.getElementById('library-archived').dispatchEvent(new s.w.Event('change'));
  assert.equal(doc.querySelectorAll('.project-tile').length, 1);
  assert.equal(doc.querySelector('.project-tile').getAttribute('aria-label'), 'Restore Second project');
  assert.equal(s.api.state.library.profiles.length, 2);
  search.value = ''; search.dispatchEvent(new s.w.Event('input'));
  assert.equal(doc.querySelectorAll('.project-tile').length, 2);
});

test('returning to Projects retains unfinished code and changing project still asks', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  s.api.models().on.setValue('Log("Unfinished");');
  const controlId = s.api.state.controlId;
  s.api.showLibrary();
  assert.equal(s.w.document.getElementById('welcome').hidden, false);
  s.api.activateTool('studio');
  assert.equal(s.api.state.controlId, controlId);
  assert.equal(s.api.models().on.getValue(), 'Log("Unfinished");');
  assert.equal(s.api.isDirty(), true);
  s.api.showLibrary();
  const changing = s.api.selectProject(s.projects[1].id); await tick();
  s.button('Keep editing').click(); await changing;
  assert.equal(s.api.state.projectId, s.projects[0].id);
  assert.equal(s.api.state.libraryVisible, true);
  assert.equal(s.api.models().on.getValue(), 'Log("Unfinished");');
});

test('running badges ignore unrelated processes and preserve keyboard focus when they change', async t => {
  const s = setup(t, { initialProject: false }); await tick();
  Object.defineProperty(s.w.document, 'hidden', { value: false, configurable: true });
  let processes = [{ executablePath: 'C:\\unrelated.exe' }];
  const invoke = s.w.maker.invoke;
  s.w.maker.invoke = (method, data) => method === 'maker.processes' ? Promise.resolve(processes) : invoke(method, data);
  const first = s.w.document.querySelector('.project-tile'); first.focus();
  await s.api.refreshLibraryProcesses();
  assert.equal(s.w.document.activeElement, first);
  assert.equal(s.w.document.querySelector('.project-tile'), first);
  processes = [{ executablePath: 'c:/fixture.exe' }];
  await s.api.refreshLibraryProcesses();
  assert.equal(s.w.document.activeElement.dataset.projectId, s.projects[0].id);
  assert.match(s.w.document.activeElement.textContent, /Running/);
  assert.equal(s.calls.some(call => call.method === 'maker.attach'), false);
});

test('library reload retries failed icons and invalidates images at an unchanged path', async t => {
  const s = setup(t, { initialProject: false }); await tick();
  let count = 0, available = false;
  s.w.maker.projectIcon = async () => { count++; return available ? 'data:image/png;base64,YQ==' : null; };
  s.api.showLibrary(); await tick(); assert.equal(count, 2);
  available = true; s.api.showLibrary(); await tick(); assert.equal(count, 4);
  assert.equal(s.w.document.querySelectorAll('.project-art img').length, 2);
  s.api.showLibrary(); await tick(); assert.equal(count, 4);
  s.w.document.getElementById('reload').click(); await tick(); assert.equal(count, 6);
});

test('returning to the build screen reloads shared selections instead of reusing a stale project view', async t => {
  const s = setup(t); await tick(); s.api.activateTool('portable'); await tick();
  assert.equal(s.w.document.querySelector('[aria-label="Include First project"]').checked, true);
  s.api.activateTool('studio'); s.buildSettings.projectIds = [s.projects[1].id];
  s.api.activateTool('portable'); await tick();
  assert.equal(s.w.document.querySelector('[aria-label="Include First project"]').checked, false);
  assert.equal(s.w.document.querySelector('[aria-label="Include Second project"]').checked, true);
  s.api.state.portableBuilding = true; s.api.activateTool('files');
  assert.equal(s.api.state.activeTool, 'portable');
});
test('raw controls preserve 64-bit recipes and save through the common editor', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  const doc = s.w.document;
  s.api.openDraft({ ...s.api.collectDraft(), kind: 'Button' }, null);
  doc.getElementById('recipe-kind').value = 'ModuleOffset';
  doc.getElementById('recipe-module').value = 'Game.dll';
  doc.getElementById('recipe-offset').value = '0x20000000000001';
  doc.getElementById('control-kind').dispatchEvent(new s.w.Event('change'));
  assert.equal(doc.getElementById('recipe-editor').hidden, false);
  assert.equal(s.api.collectDraft().recipe.offset, '9007199254740993');
  await s.api.saveControl(); assert.equal(s.api.isDirty(), false);
  assert.equal(s.calls.find(call => call.method === 'maker.saveControl').data.control.kind, 'Button');
});

test('workshop offers only Run and Toggle and inserts editable one-line inputs above logic', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  const doc = s.w.document;
  assert.deepEqual(Array.from(doc.getElementById('control-kind').options, option => [option.value, option.textContent]), [['Script', 'Run'], ['ScriptToggle', 'Toggle']]);
  s.api.models().on.setValue('#r "game.dll"\nusing Game;\n\nLog("My logic");\n');
  doc.getElementById('insert-text-input').click();
  doc.getElementById('insert-slider-input').click();
  doc.getElementById('insert-number-input').click();
  doc.getElementById('insert-toggle-input').click();
  doc.getElementById('insert-choice-input').click();
  const source = s.api.models().on.getValue();
  assert.ok(source.startsWith('#r "game.dll"\nusing Game;\n\n'));
  assert.match(source, /var text = Inputs\.Text\("text", "", label: "Text"\);/);
  assert.match(source, /var amount = Inputs\.Slider\("amount", 100, 0, 1000, 1, label: "Amount"\);/);
  assert.match(source, /var amount2 = Inputs\.Number<int>\("amount2", 100, label: "Amount"\);/);
  assert.match(source, /var enabled = Inputs\.Toggle\("enabled", true, label: "Enabled"\);/);
  assert.match(source, /var mode = Inputs\.Choice\("mode", "Normal", new\[\] \{ "Normal", "Fast" \}, label: "Mode"\);/);
  assert.ok(source.endsWith('Log("My logic");\n'));
  assert.equal(source.split('\n').filter(line => line.includes('Inputs.')).length, 5);
  doc.getElementById('control-kind').value = 'ScriptToggle'; doc.getElementById('control-kind').dispatchEvent(new s.w.Event('change'));
  s.api.setTab('off'); doc.getElementById('insert-text-input').click();
  assert.match(s.api.models().off.getValue(), /var text2 = Inputs\.Text\("text2", "", label: "Text"\);/);
  assert.equal(s.api.models().on.getValue(), source);
});

test('script input preview preserves entered values while logic changes and removes deleted declarations', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  const text = { key: 'name', label: 'Name', kind: 'Identifier', defaultValue: 'Player', useSlider: false, choices: [] };
  const slider = { key: 'amount', label: 'Amount', kind: 'Number', valueKind: 'Int32', defaultValue: '500', minimum: '0', maximum: '1000', step: '10', useSlider: true, choices: [] };
  const invoke = s.w.maker.invoke;
  s.w.maker.invoke = (method, data) => method === 'maker.inputs.preview'
    ? Promise.resolve({ parameters: data.code.includes('Inputs.') ? [text, slider] : [], scriptDefinesInputs: true }) : invoke(method, data);
  s.api.models().on.setValue('var name = Inputs.Text("name", "Player");\nvar amount = Inputs.Slider("amount", 500, 0, 1000, 10);');
  await s.api.refreshScriptInputs({ required: true });
  const doc = s.w.document;
  assert.equal(doc.querySelector('[data-parameter="amount"]').value, '500');
  doc.querySelector('[data-parameter="name"]').value = 'Edited player';
  doc.querySelector('[data-parameter="amount"]').value = '700';
  s.api.models().on.setValue(s.api.models().on.getValue() + '\nLog(name);');
  await s.api.refreshScriptInputs({ required: true });
  assert.equal(doc.querySelector('[data-parameter="name"]').value, 'Edited player');
  assert.equal(doc.querySelector('[data-parameter="amount"]').value, '700');
  assert.equal(doc.querySelector('#parameter-inputs output').textContent, '700');
  s.api.models().on.setValue('Log("No inputs");');
  await s.api.refreshScriptInputs({ required: true });
  assert.equal(doc.querySelectorAll('[data-parameter]').length, 0);
  assert.equal(s.api.collectDraft().parameters.length, 0);
  assert.equal(s.api.collectDraft().scriptDefinesInputs, true);
});

test('input insertion stays outside conditional code and preserves reference and import headers', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  const prefix = '#r "game.dll"\n#if UNUSED\n#if NESTED\nusing Optional;\n#endif\nLog("Disabled");\n#endif\nusing Game;\n';
  s.api.models().on.setValue(prefix + 'Log("Logic");\n');
  s.w.document.getElementById('insert-text-input').click();
  assert.equal(s.api.models().on.getValue(), prefix + 'var text = Inputs.Text("text", "", label: "Text");\nLog("Logic");\n');
  s.api.models().on.setValue('#r "game.dll"\n#if UNFINISHED\n');
  s.w.document.getElementById('insert-text-input').click();
  assert.equal(s.api.models().on.getValue(), '#r "game.dll"\nvar text = Inputs.Text("text", "", label: "Text");\n#if UNFINISHED\n');
});

test('input preview shares both toggle scripts and run waits for current inputs', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  s.w.document.getElementById('control-kind').value = 'ScriptToggle';
  s.api.models().on.setValue('Log("On");');
  s.api.models().off.setValue('var amount = Inputs.Slider("amount", 250, 200, 500, 5);');
  const parameter = { key: 'amount', label: 'Amount', kind: 'Number', valueKind: 'Int32', defaultValue: '250', minimum: '200', maximum: '500', step: '5', useSlider: true, choices: [] };
  const invoke = s.w.maker.invoke, previews = []; let finish;
  s.w.maker.invoke = (method, data) => {
    if (method === 'maker.inputs.preview') { previews.push(data); return new Promise(resolve => { finish = resolve; }); }
    return invoke(method, data);
  };
  const running = s.api.run(); await tick();
  assert.equal(s.calls.some(call => call.method === 'maker.run'), false);
  assert.equal(previews[0].code, 'Log("On");');
  assert.match(previews[0].disableCode, /Inputs\.Slider/);
  finish({ parameters: [parameter], scriptDefinesInputs: true }); await running;
  assert.equal(s.calls.find(call => call.method === 'maker.run').data.inputs.amount, '250');
  s.w.document.querySelector('[data-parameter="amount"]').value = '300';
  s.api.setTab('off'); await s.api.run();
  const request = s.calls.filter(call => call.method === 'maker.run').at(-1).data;
  assert.match(request.code, /Inputs\.Slider/); assert.equal(request.inputs.amount, '300');
});

test('stale input previews cannot replace newer edits or another control', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  const invoke = s.w.maker.invoke, pending = [];
  s.w.maker.invoke = (method, data) => method === 'maker.inputs.preview' ? new Promise(resolve => pending.push(resolve)) : invoke(method, data);
  s.api.models().on.setValue('var text = Inputs.Text("old", "");');
  const old = s.api.refreshScriptInputs();
  s.api.models().on.setValue('var text = Inputs.Text("new", "");');
  const fresh = s.api.refreshScriptInputs();
  const definition = key => ({ key, label: key, kind: 'Identifier', defaultValue: '', useSlider: false, choices: [] });
  pending[1]({ parameters: [definition('new')], scriptDefinesInputs: true }); await fresh;
  pending[0]({ parameters: [definition('old')], scriptDefinesInputs: true }); await old;
  assert.ok(s.w.document.querySelector('[data-parameter="new"]')); assert.equal(s.w.document.querySelector('[data-parameter="old"]'), null);
  s.api.models().on.setValue('var text = Inputs.Text("stale", "");');
  const switched = s.api.refreshScriptInputs();
  s.api.openDraft({ ...s.api.collectDraft(), id: randomUUID(), script: 'Log("Different");', parameters: [] }, null);
  pending[2]({ parameters: [definition('stale')], scriptDefinesInputs: true }); await switched;
  assert.equal(s.w.document.querySelectorAll('[data-parameter]').length, 0);
});

test('invalid input declarations clear obsolete widgets and block execution', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  const invoke = s.w.maker.invoke;
  s.w.maker.invoke = (method, data) => method === 'maker.inputs.preview' ? Promise.reject(new Error('Slider maximum must exceed minimum.')) : invoke(method, data);
  s.api.models().on.setValue('var amount = Inputs.Slider("amount", 1, 10, 0, 1);');
  await assert.rejects(s.api.run(), /Slider maximum/);
  assert.equal(s.calls.some(call => call.method === 'maker.run'), false);
  assert.equal(s.w.document.getElementById('script-input-error').hidden, false);
  assert.match(s.w.document.getElementById('script-input-error').textContent, /Slider maximum/);
  assert.equal(s.w.document.querySelectorAll('[data-parameter]').length, 0);
});
test('Run offline preserves unsaved scripts, selected inputs, deadline, output and Stop without attaching', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  const doc = s.w.document, input = { key: 'search', label: 'Search', kind: 'Identifier', defaultValue: 'player', useSlider: false, choices: [] };
  s.api.openDraft({ ...s.api.collectDraft(), name: 'Try resource search', kind: 'ScriptToggle', parameters: [input],
    script: 'Log("Keep my On script");', disableScript: 'Log(Inputs.Text("search", "player"));' }, null);
  s.api.setTab('off');
  doc.getElementById('control-timeout').value = '45';
  doc.querySelector('[data-parameter="search"]').value = 'boss';
  const before = s.api.collectDraft(), invoke = s.w.maker.invoke; let finish;
  s.w.maker.invoke = (method, data) => {
    if (method === 'maker.run') {
      s.calls.push({ method, data });
      return new Promise(resolve => { finish = resolve; });
    }
    return invoke(method, data);
  };
  assert.equal(doc.getElementById('run').disabled, true);
  assert.equal(doc.getElementById('run-offline').disabled, false);
  doc.getElementById('run-offline').click(); await tick();
  const request = s.calls.find(call => call.method === 'maker.run').data;
  assert.equal(request.offline, true); assert.equal(request.projectId, s.projects[0].id);
  assert.equal(request.code, before.disableScript); assert.equal(request.timeoutSeconds, 45);
  assert.equal(request.inputs.search, 'boss'); assert.equal(request.parameters[0].key, 'search');
  assert.equal(doc.getElementById('run-offline').disabled, true);
  assert.equal(doc.getElementById('stop').disabled, false);
  s.event({ name: 'script.log', data: { message: 'boss resource result' } });
  doc.getElementById('stop').click(); await tick();
  assert.equal(s.calls.filter(call => call.method === 'maker.stop').length, 1);
  finish({ success: true, message: 'Offline script started.' }); await tick();
  s.event({ name: 'script.state', data: { running: false, state: 'stopped' } });
  assert.match(doc.getElementById('output').textContent, /boss resource result/);
  assert.match(doc.getElementById('output').textContent, /Running offline "Try resource search" \(Off script\)/);
  assert.match(doc.getElementById('output').textContent, /Script stopped/);
  assert.equal(s.api.models().on.getValue(), before.script); assert.equal(s.api.models().off.getValue(), before.disableScript);
  assert.equal(doc.querySelector('[data-parameter="search"]').value, 'boss');
  assert.equal(s.api.isDirty(), true);
  assert.equal(doc.getElementById('run').disabled, true); assert.equal(doc.getElementById('run-offline').disabled, false);
  assert.equal(s.calls.some(call => ['maker.attach', 'maker.launch', 'maker.saveControl'].includes(call.method)), false);

  // Explicit offline use never changes the regular Run request into an offline run.
  s.w.maker.invoke = invoke;
  await s.api.run();
  assert.equal(s.calls.filter(call => call.method === 'maker.run').at(-1).data.offline, undefined);
});

test('Run offline stops at compilation errors and stays hidden for memory controls', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  const invoke = s.w.maker.invoke;
  s.w.maker.invoke = (method, data) => method === 'maker.compile'
    ? Promise.resolve({ success: false, diagnostics: [{ severity: 'Error', message: 'Incomplete script', line: 1, column: 1 }] }) : invoke(method, data);
  s.api.models().on.setValue('Log(');
  s.w.document.getElementById('run-offline').click(); await tick();
  assert.equal(s.calls.some(call => call.method === 'maker.run'), false);
  assert.match(s.w.document.getElementById('diagnostics').textContent, /Incomplete script/);
  assert.equal(s.api.models().on.getValue(), 'Log(');
  s.api.openDraft({ ...s.api.collectDraft(), kind: 'Button' }, null);
  assert.equal(s.w.document.getElementById('run-offline').hidden, true);
});

test('offline ReportState follows the requested project and actual run and rejects late events', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  const draft = s.api.collectDraft(); s.api.openDraft(draft, draft);
  const invoke = s.w.maker.invoke, runs = [];
  s.w.maker.invoke = async (method, data) => {
    if (method !== 'maker.run') return invoke(method, data);
    s.calls.push({ method, data });
    const started = { running: true, state: 'running', offline: true, projectId: data.projectId, operationId: data.operationId, runId: randomUUID() };
    runs.push(started); s.event({ name: 'script.state', data: started });
    return { success: true };
  };
  const rows = s.w.document.getElementById('observations');
  const report = (run, value) => s.event(guardObservation(run.runId, 'catalog-count', 'Resources', value));
  await s.api.run({ offline: true });
  const first = runs[0]; assert.match(first.operationId, /^[a-f\d-]{36}$/);
  report(first, '12 scenes'); assert.match(rows.textContent, /12 scenes/);
  const unrelated = { ...first, operationId: randomUUID(), runId: randomUUID() };
  s.event({ name: 'script.state', data: unrelated }); report(unrelated, 'Wrong operation');
  assert.doesNotMatch(rows.textContent, /Wrong operation/);
  s.event({ name: 'script.state', data: { ...first, running: false, state: 'completed' } });
  report(first, 'After completion'); assert.match(rows.textContent, /12 scenes/); assert.doesNotMatch(rows.textContent, /After completion/);
  await s.api.run({ offline: true });
  const second = runs[1]; report(second, '21 objects');
  s.event({ name: 'script.state', data: first }); report(first, 'Old run');
  assert.match(rows.textContent, /21 objects/); assert.doesNotMatch(rows.textContent, /Old run/);
  await s.api.selectProject(s.projects[1].id);
  s.event({ name: 'script.state', data: second }); report(second, 'Old project');
  assert.equal(rows.textContent, '');
  await s.api.selectProject(s.projects[0].id);
  s.event({ name: 'script.state', data: second }); report(second, 'Resurrected run');
  assert.equal(rows.textContent, '');
});

test('offline observations are revoked by failed starts and attachment changes', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  const invoke = s.w.maker.invoke, rows = s.w.document.getElementById('observations'); let fail = true, started;
  s.w.maker.invoke = async (method, data) => {
    if (method !== 'maker.run') return invoke(method, data);
    started = { running: true, state: 'starting', offline: true, projectId: data.projectId, operationId: data.operationId, runId: randomUUID() };
    s.event({ name: 'script.state', data: started });
    return fail ? { success: false, message: 'Offline start failed' } : { success: true };
  };
  await assert.rejects(s.api.run({ offline: true }), /Offline start failed/);
  s.event({ name: 'script.state', data: { ...started, state: 'running' } });
  s.event(guardObservation(started.runId, 'catalog-count', 'Resources', 'Failed run'));
  assert.equal(rows.textContent, '');
  fail = false; await s.api.run({ offline: true });
  s.event(guardObservation(started.runId, 'catalog-count', 'Resources', 'Valid offline run'));
  assert.match(rows.textContent, /Valid offline run/);
  const status = { projectId: s.projects[0].id, memory: { attached: true, sessionId: randomUUID(), processId: 123 }, target: { processId: 123 } };
  const offlineInvoke = s.w.maker.invoke;
  s.w.maker.invoke = (method, data) => method === 'maker.status' ? Promise.resolve(status) : offlineInvoke(method, data);
  await s.api.refreshStatus();
  s.event({ name: 'script.state', data: { ...started, state: 'running' } });
  s.event(guardObservation(started.runId, 'catalog-count', 'Resources', 'After attaching'));
  assert.equal(rows.textContent, '');
});

test('project navigation supports cancel and save without dropping the open draft', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  s.w.document.getElementById('control-name').value = 'Preserve me';
  let switching = s.api.selectProject(s.projects[1].id); await tick(); s.button('Keep editing').click(); await switching;
  assert.equal(s.api.state.projectId, s.projects[0].id);
  switching = s.api.selectProject(s.projects[1].id); await tick(); s.button('Save changes').click(); await switching;
  assert.equal(s.api.state.projectId, s.projects[1].id);
  assert.equal(s.projects[0].controls[0].name, 'Preserve me');
});

test('a generated control cannot cross projects while sharing an unfinished-editor decision', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  const context = s.api.toolContext();
  const generated = { ...structuredClone(s.api.state.draft), id: randomUUID(), name: 'Generated for first project' };
  const switching = s.api.selectProject(s.projects[1].id); await tick();
  const opening = context.openDraft(generated, null);
  s.button('Discard changes').click();
  await switching;
  assert.equal(await opening, false);
  assert.equal(s.api.state.projectId, s.projects[1].id);
  assert.equal(s.api.state.draft, null);
  assert.equal(await context.openDraft(generated, null), false);
});

test('a single leave decision cannot open two competing generated controls', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  const context = s.api.toolContext(), original = structuredClone(s.api.state.draft);
  const first = { ...original, id: randomUUID(), name: 'First result' };
  const second = { ...original, id: randomUUID(), name: 'Second result' };
  const openingFirst = context.openDraft(first, null); await tick();
  const openingSecond = context.openDraft(second, null);
  s.button('Discard changes').click();
  const outcomes = await Promise.all([openingFirst, openingSecond]);
  assert.equal(outcomes.filter(Boolean).length, 1);
  assert.equal(s.api.state.controlId, outcomes[0] ? first.id : second.id);
});
test('project navigation still recovers its saved draft when the editor has not changed', async t => {
  const s = setup(t); await tick();
  const invoke = s.w.maker.invoke;
  const identity = { id: randomUUID(), name: 'Recovered control', kind: 'ScriptToggle', recipe: {}, parameters: [] };
  s.w.maker.invoke = (method, data) => method === 'maker.control.draftLoad'
    ? Promise.resolve({ profileId: data.projectId, identity, fields: { script: 'Log("Recovered On");', disableScript: 'Log("Recovered Off");' } }) : invoke(method, data);
  await s.api.selectProject(s.projects[1].id);
  assert.equal(s.api.state.controlId, identity.id);
  assert.equal(s.api.models().on.getValue(), 'Log("Recovered On");');
  assert.equal(s.api.models().off.getValue(), 'Log("Recovered Off");');
  assert.equal(s.api.isDirty(), true);
});

test('a late recovered draft cannot replace a control opened while project navigation finishes', async t => {
  const s = setup(t); await tick();
  const invoke = s.w.maker.invoke;
  let finish;
  s.w.maker.invoke = (method, data) => method === 'maker.control.draftLoad'
    ? new Promise(resolve => { finish = resolve; }) : invoke(method, data);
  const switching = s.api.selectProject(s.projects[1].id); await tick();
  await s.api.newControl();
  const controlId = s.api.state.controlId;
  s.api.models().on.setValue('Log("New edits");');
  let prompted = false; s.w.confirm = () => { prompted = true; return true; };
  finish({ profileId: s.projects[1].id, identity: { ...structuredClone(s.api.state.draft), id: randomUUID() }, fields: { script: 'Log("Old draft");' } });
  await switching;
  assert.equal(prompted, false);
  assert.equal(s.api.state.controlId, controlId);
  assert.equal(s.api.models().on.getValue(), 'Log("New edits");');
});

test('returning to a project ignores an earlier pending draft load for that same project', async t => {
  const s = setup(t); await tick();
  const invoke = s.w.maker.invoke, loads = [];
  s.w.maker.invoke = (method, data) => method === 'maker.control.draftLoad' && data.projectId === s.projects[1].id
    ? new Promise(resolve => { loads.push(resolve); }) : invoke(method, data);
  const firstVisit = s.api.selectProject(s.projects[1].id); await tick();
  await s.api.selectProject(s.projects[0].id);
  const secondVisit = s.api.selectProject(s.projects[1].id); await tick();
  loads[1](null); await secondVisit;
  let prompted = false; s.w.confirm = () => { prompted = true; return true; };
  loads[0]({ profileId: s.projects[1].id, identity: { id: randomUUID(), kind: 'Script', recipe: {} }, fields: { script: 'Log("Stale draft");' } });
  await firstVisit;
  assert.equal(prompted, false);
  assert.equal(s.api.state.draft, null);
});

test('restoring a library backup honors Keep editing before replacing the library', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  s.api.models().on.setValue('Log("Keep my edits");');
  s.api.activateTool('project'); s.button('Restore library backup').click(); await tick();
  assert.equal(s.calls.filter(call => call.method === 'maker.project.captureBackup').length, 1);
  assert.equal(s.calls.some(call => call.method === 'maker.project.restoreBackup'), false);
  assert.ok(s.button('Keep editing'));
  s.button('Keep editing').click(); await tick();
  assert.equal(s.calls.some(call => call.method === 'maker.project.restoreBackup'), false);
  assert.equal(s.api.models().on.getValue(), 'Log("Keep my edits");');
  assert.equal(s.api.isDirty(), true);
});

for (const decision of ['Save changes', 'Discard changes']) test(`restoring a backup uses the snapshot captured before ${decision.toLowerCase()}`, async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  s.w.document.getElementById('control-name').value = 'My unfinished control';
  s.api.activateTool('project'); s.button('Restore library backup').click(); await tick();
  assert.equal(s.calls.some(call => call.method === 'maker.project.restoreBackup'), false);
  s.button(decision).click(); await tick();
  const capture = s.calls.findIndex(call => call.method === 'maker.project.captureBackup');
  const restore = s.calls.findIndex(call => call.method === 'maker.project.restoreBackup');
  assert.ok(capture >= 0 && restore > capture);
  assert.equal(s.calls[restore].data.snapshotId, s.backupSnapshotId);
  assert.equal(s.api.state.controlId, null);
  assert.equal(s.api.state.draft, null);
  assert.equal(s.api.state.saved, null);
  assert.equal(s.w.document.getElementById('editor-ui').hidden, true);
  if (decision === 'Save changes') {
    const save = s.calls.findIndex(call => call.method === 'maker.saveControl');
    assert.ok(save > capture && save < restore);
    assert.equal(s.projects[0].controls[0].name, 'My unfinished control');
  } else {
    assert.equal(s.calls.some(call => call.method === 'maker.saveControl'), false);
    assert.ok(s.calls.findIndex(call => call.method === 'maker.control.draftDelete') > capture);
  }
});

test('a failed backup restore keeps the current editor available', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  s.api.models().on.setValue('Log("Keep after failure");');
  const controlId = s.api.state.controlId, invoke = s.w.maker.invoke;
  s.w.maker.invoke = (method, data) => method === 'maker.project.restoreBackup'
    ? Promise.reject(new Error('Restore failed')) : invoke(method, data);
  s.api.activateTool('project'); s.button('Restore library backup').click(); await tick();
  s.button('Discard changes').click(); await tick();
  assert.equal(s.api.state.controlId, controlId);
  assert.equal(s.api.models().on.getValue(), 'Log("Keep after failure");');
  assert.equal(s.api.isDirty(), true);
  assert.match(s.w.document.getElementById('tool-host').textContent, /Restore failed/);
});

test('busy operations prevent selecting another project and close freezes editing only after consent', async t => {
  const s = setup(t); await tick(); s.api.state.busy = true;
  await s.api.selectProject(s.projects[1].id); assert.equal(s.api.state.projectId, s.projects[0].id);
  s.event({ name: 'maker.closeRequested' }); await tick(); assert.equal(s.calls.at(-1).value, false);
  s.api.state.busy = false; s.event({ name: 'maker.closeRequested' }); await tick();
  assert.equal(s.calls.at(-1).value, true); assert.equal(s.w.document.body.inert, true);
});

test('F5 continues the debugger without also running the hidden trainer script', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  s.api.state.status = { projectId: s.projects[0].id, memory: { attached: true, architecture: 'x64' }, target: { processId: 123 } };
  const invoke = s.w.maker.invoke;
  s.w.maker.invoke = async (method, data) => {
    if (method === 'maker.debug.status') return { projectId: s.projects[0].id, state: { status: 'Stopped', generation: 1 }, capabilities: { stepping: true } };
    if (['maker.debug.breakpoints', 'maker.debug.modules', 'maker.debug.threads'].includes(method)) return [];
    return invoke(method, data);
  };
  s.api.activateTool('debugger'); await tick();
  assert.equal(s.button('Continue · F5').disabled, false);
  s.w.document.querySelector('.debugger-workspace').dispatchEvent(new s.w.KeyboardEvent('keydown', { key: 'F5', bubbles: true, cancelable: true }));
  await tick();
  assert.equal(s.calls.filter(call => call.method === 'maker.debug.continue').length, 1);
  assert.equal(s.calls.some(call => call.method === 'maker.compile' || call.method === 'maker.run'), false);
});

test('workshop shortcuts ignore hidden views, dialogs, repeated and already handled keys', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  s.api.state.status = { projectId: s.projects[0].id, memory: { attached: true, architecture: 'x64' }, target: { processId: 123 } };
  const press = (key, options = {}, handled = false) => {
    const event = new s.w.KeyboardEvent('keydown', { key, bubbles: true, cancelable: true, ...options });
    if (handled) event.preventDefault();
    s.w.dispatchEvent(event);
  };
  s.api.activateTool('composer'); press('s', { ctrlKey: true }); press('F5');
  s.api.showLibrary(); press('F5');
  s.api.activateTool('studio');
  press('F5', {}, true); press('F5', { repeat: true }); press('F5', { shiftKey: true });
  const dialog = s.w.document.getElementById('workspace-dialog'); dialog.showModal();
  press('F5'); press('s', { ctrlKey: true }); dialog.close();
  const scriptDraft = s.api.collectDraft();
  s.api.openDraft({ ...scriptDraft, kind: 'Button' }, null); press('F5');
  await tick();
  assert.equal(s.calls.some(call => ['maker.saveControl', 'maker.compile', 'maker.run'].includes(call.method)), false);
  s.api.openDraft(scriptDraft, null);
  press('F5'); await tick();
  assert.equal(s.calls.filter(call => call.method === 'maker.run').length, 1);
  press('s', { ctrlKey: true }); await tick();
  assert.equal(s.calls.filter(call => call.method === 'maker.saveControl').length, 1);
});

test('attachment process picker can be cancelled without attaching or leaving Maker busy', async t => {
  const s = setup(t); await tick();
  const invoke = s.w.maker.invoke;
  s.w.maker.invoke = (method, data) => method === 'maker.processes' ? Promise.resolve([1, 2].map(processId => ({
    processId, executablePath: s.projects[0].executablePath, name: 'Fixture', architecture: 'x64', startTimeUtcTicks: String(processId)
  }))) : invoke(method, data);
  s.w.document.getElementById('attach').click(); await tick();
  const dialog = s.w.document.getElementById('workspace-dialog');
  assert.equal(dialog.open, true); assert.equal(s.api.state.busy, true);
  assert.equal(s.w.document.getElementById('workspace-dialog-close').disabled, false);
  const escape = new s.w.Event('cancel', { cancelable: true }); dialog.dispatchEvent(escape);
  assert.equal(escape.defaultPrevented, false);
  s.w.document.getElementById('workspace-dialog-close').click(); await tick();
  assert.equal(dialog.open, false); assert.equal(s.api.state.busy, false);
  assert.equal(s.calls.some(call => call.method === 'maker.attach'), false);
});

test('backend disconnect dismisses pending attachment selection and invalidates observations', async t => {
  const s = setup(t); await tick();
  const invoke = s.w.maker.invoke;
  s.w.maker.invoke = (method, data) => method === 'maker.processes' ? Promise.resolve([1, 2].map(processId => ({
    processId, executablePath: s.projects[0].executablePath, name: 'Fixture', architecture: 'x64', startTimeUtcTicks: String(processId)
  }))) : invoke(method, data);
  s.api.state.observations.set('stale', { label: 'Last action', value: 'On' });
  s.w.document.getElementById('attach').click(); await tick();
  s.event({ name: 'maker.disconnected', data: 'Disconnected' }); await tick();
  assert.equal(s.w.document.getElementById('workspace-dialog').open, false);
  assert.equal(s.api.state.busy, false);
  assert.equal(s.api.state.observations.size, 0);
  assert.equal(s.calls.some(call => call.method === 'maker.attach'), false);
});

test('late status cannot restore an attachment or enable Run after backend disconnect', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  const invoke = s.w.maker.invoke; let finish;
  s.w.maker.invoke = (method, data) => method === 'maker.status' ? new Promise(resolve => { finish = resolve; }) : invoke(method, data);
  const pending = s.api.refreshStatus();
  s.event({ name: 'maker.disconnected', data: 'Disconnected' });
  finish({ projectId: s.projects[0].id, target: { processId: 123 }, memory: { attached: true, architecture: 'x64' } });
  await pending;
  assert.equal(s.api.state.status, null);
  assert.equal(s.w.document.getElementById('run').disabled, true);
});

test('failed library reload retains the editor after the user agrees to discard', async t => {
  const s = setup(t); await tick(); await s.api.newControl();
  s.api.models().on.setValue('Log("Recover after reload fails");');
  const controlId = s.api.state.controlId, invoke = s.w.maker.invoke;
  s.w.maker.invoke = (method, data) => method === 'maker.reload' ? Promise.reject(new Error('Library locked')) : invoke(method, data);
  s.api.showLibrary(); s.w.document.getElementById('reload').click(); await tick();
  s.button('Discard changes').click(); await tick();
  assert.equal(s.api.state.controlId, controlId);
  assert.equal(s.api.isDirty(), true);
  assert.equal(s.api.models().on.getValue(), 'Log("Recover after reload fails");');
  assert.match(s.w.document.getElementById('toast').textContent, /Library locked/);
});

test('creating a project permits only one submission until the save completes', async t => {
  const s = setup(t, { initialProject: false }); await tick();
  let finish, submissions = 0;
  const invoke = s.w.maker.invoke;
  s.w.maker.invoke = (method, data) => method === 'maker.createProject'
    ? (submissions++, new Promise(resolve => { finish = resolve; })) : invoke(method, data);
  const doc = s.w.document;
  doc.getElementById('new-project').click();
  doc.getElementById('project-dialog-name').value = 'New game'; doc.getElementById('project-dialog-path').value = 'C:/new.exe';
  doc.getElementById('project-dialog-create').click(); doc.getElementById('project-dialog-create').click();
  assert.equal(submissions, 1);
  assert.equal(doc.getElementById('project-dialog-name').disabled, true);
  assert.equal(doc.getElementById('project-dialog-cancel').disabled, true);
  s.event({ name: 'maker.closeRequested' }); await tick();
  assert.equal(s.calls.findLast(call => call.method === 'confirmClose').value, false);
  finish({ ...s.projects[0], id: randomUUID(), displayName: 'New game' }); await tick();
  assert.equal(doc.getElementById('project-dialog').open, false);
  assert.equal(doc.getElementById('project-dialog-create').disabled, false);
});

test('project creation failure retains the form and allows retry', async t => {
  const s = setup(t, { initialProject: false }); await tick();
  const invoke = s.w.maker.invoke; let attempts = 0;
  s.w.maker.invoke = (method, data) => {
    if (method !== 'maker.createProject') return invoke(method, data);
    if (++attempts === 1) return Promise.reject(new Error('Library is locked'));
    return Promise.resolve({ ...s.projects[0], id: randomUUID(), displayName: data.displayName });
  };
  const doc = s.w.document;
  doc.getElementById('new-project').click(); doc.getElementById('project-dialog-name').value = 'Retry me';
  doc.getElementById('project-dialog-path').value = 'C:/game.exe';
  doc.getElementById('project-dialog-create').click(); await tick();
  assert.equal(doc.getElementById('project-dialog').open, true);
  assert.match(doc.getElementById('project-dialog-error').textContent, /Library is locked/);
  assert.equal(doc.getElementById('project-dialog-name').value, 'Retry me');
  assert.equal(doc.getElementById('project-dialog-create').disabled, false);
  doc.getElementById('project-dialog-create').click(); await tick();
  assert.equal(attempts, 2); assert.equal(doc.getElementById('project-dialog').open, false);
});

test('project executable picker ignores an old dialog and reports picker failures', async t => {
  const s = setup(t, { initialProject: false }); await tick();
  const doc = s.w.document; let finish;
  s.w.maker.chooseExecutable = () => new Promise(resolve => { finish = resolve; });
  doc.getElementById('new-project').click(); doc.getElementById('project-dialog-browse').click();
  doc.getElementById('project-dialog-cancel').click(); doc.getElementById('new-project').click();
  finish('C:/old.exe'); await tick();
  assert.equal(doc.getElementById('project-dialog-path').value, '');
  s.w.maker.chooseExecutable = async () => { throw new Error('Picker unavailable'); };
  doc.getElementById('project-dialog-browse').click(); await tick();
  assert.match(doc.getElementById('project-dialog-error').textContent, /Picker unavailable/);
});
