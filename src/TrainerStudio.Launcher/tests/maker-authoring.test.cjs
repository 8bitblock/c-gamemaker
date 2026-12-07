'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const { randomUUID } = require('node:crypto');
const source = fs.readFileSync(path.join(__dirname, '../maker/tools-authoring.js'), 'utf8');
const tick = () => new Promise(resolve => setTimeout(resolve, 0));

function workspace(overrides = {}) {
  const dom = new JSDOM('<!doctype html><body></body>', { runScripts: 'outside-only', url: 'https://maker.test/index.html' });
  const { window } = dom;
  window.structuredClone = structuredClone;
  window.crypto.randomUUID = randomUUID;
  const project = { id: randomUUID(), controls: [], helpers: [], adapters: [], sourceRoot: '', backend: 'Auto', ...overrides };
  const calls = [], drafts = [];
  const ctx = {
    project: () => project, state: {},
    el(tag, props = {}, ...children) {
      const node = window.document.createElement(tag);
      for (const [key, value] of Object.entries(props)) {
        if (key === 'class') node.className = value;
        else if (key.startsWith('on')) node.addEventListener(key.slice(2), value);
        else node[key] = value;
      }
      for (const child of children) if (child != null) node.append(child instanceof window.Node ? child : String(child));
      return node;
    },
    call: async (method, data) => {
      calls.push({ method, data });
      if (method === 'maker.authoring.context') return { helpers: project.helpers, adapters: project.adapters, templates: [], builtInTemplates: [] };
      if (method === 'maker.authoring.generate') return { id: randomUUID(), name: data.name, kind: 'Script', script: 'Log("generated");', disableScript: '' };
      return { success: true, message: 'Done' };
    },
    api: { chooseFolder: async () => null, chooseFile: async () => null },
    openDraft: (draft, saved) => drafts.push({ draft, saved }), refreshLibrary: async () => {}, activateTool() {}, log() {}
  };
  window.eval(source);
  const render = id => { const tool = window.makerTools.find(item => item.id === id); const root = tool.render(ctx); window.document.body.replaceChildren(root); return root; };
  const button = label => [...window.document.querySelectorAll('button')].find(node => node.textContent === label);
  const control = label => [...window.document.querySelectorAll('label')].find(node => node.firstElementChild?.textContent === label)?.querySelector('input, select, textarea');
  const change = (label, value, event = 'input') => { const node = control(label); assert.ok(node, `Missing field: ${label}`); node.value = value; node.dispatchEvent(new window.Event(event, { bubbles: true })); };
  return { dom, window, project, ctx, calls, drafts, render, button, control, change };
}

test('authoring tools render as separate Electron workspaces', async () => {
  const w = workspace();
  assert.deepEqual(Array.from(w.window.makerTools, item => item.id), ['composer', 'helpers', 'adapters', 'unity']);
  for (const id of ['composer', 'helpers', 'adapters', 'unity']) { assert.ok(w.render(id)); await tick(); }
  assert.ok(w.button('Inspect Unity installation'));
  w.dom.window.close();
});

test('Unity preparation updates the settings form before another save can overwrite the endpoint', async () => {
  const w = workspace({ backend: 'Auto', monoEndpoint: '127.0.0.1:10000' });
  let finish;
  w.ctx.call = async (method, data) => {
    w.calls.push({ method, data });
    if (method === 'maker.authoring.unity.prepare') {
      await new Promise(resolve => { finish = resolve; });
      w.project.backend = 'Mono'; w.project.monoEndpoint = '127.0.0.1:' + data.port;
    }
    return { success: true, message: 'Done' };
  };
  try {
    w.render('unity');
    w.change('Local port', '10444');
    w.button('Prepare Unity debugging').click();
    assert.ok(w.button('Save debugger settings').disabled);
    finish(); await tick();
    assert.equal(w.control('Backend').value, 'Mono');
    assert.equal(w.control('Mono endpoint').value, '127.0.0.1:10444');
    w.button('Save debugger settings').click(); await tick();
    assert.equal(w.calls.at(-1).data.monoEndpoint, '127.0.0.1:10444');
  } finally { w.dom.window.close(); }
});

test('sample command tester uses the launched catalog, browsed entity IDs and exact argument text', async () => {
  const adapter = { id: randomUUID(), name: 'Adapter', runtime: 'CoreClr', sources: [], commands: [] };
  const other = { ...adapter, id: randomUUID(), name: 'Second adapter' };
  const w = workspace({ adapters: [adapter, other] }), sessionId = randomUUID();
  const commands = [{ id: 'mark', name: 'Mark entity', arguments: [
    { key: 'entity', label: 'Entity', kind: 'Text', defaultValue: 'player' },
    { key: 'amount', label: 'Amount', kind: 'Integer', numericType: 'UInt64', defaultValue: '1' },
    { key: 'active', label: 'Active', kind: 'Boolean', defaultValue: '1' },
    { key: 'mode', label: 'Mode', kind: 'Choice', defaultValue: 'gold', choices: ['silver', 'gold'] }
  ] }];
  w.ctx.api.chooseFolder = async () => 'C:\\example';
  w.ctx.call = async (method, data) => {
    w.calls.push({ method, data });
    if (method === 'maker.adapter.launchSample') return { success: true, message: 'Ready', sampleSessionId: sessionId, commands };
    if (method === 'maker.adapter.inspect') return { success: true, message: 'Entities', entities: [{ id: 'entity-7', name: 'Marker', values: {} }] };
    return { success: true, message: 'Done', values: { applied: 'true' } };
  };
  w.render('adapters');
  w.button('Build example game').click(); await tick();
  w.button('Launch sample').click(); await tick();
  assert.equal(w.control('Active (Boolean)').value, 'true');
  w.change('Amount (UInt64)', '18446744073709551615');
  w.button('Live catalog / entities').click(); await tick();
  w.button('Browse entities').click(); await tick();
  w.change('Saved adapter', other.id, 'change');
  assert.equal(w.button('Run command on sample'), undefined);
  assert.equal(w.button('Stop sample'), undefined);
  assert.ok(w.button('Stop sample for Adapter'));
  w.change('Saved adapter', adapter.id, 'change');
  assert.equal(w.button('Launch sample').disabled, false);
  assert.equal(w.control('Amount (UInt64)').value, '18446744073709551615');
  const entity = w.control('Entity (Text)');
  assert.equal(entity.list.options[0].value, 'entity-7');
  w.change('Entity (Text)', 'entity-7');
  w.button('Run command on sample').click(); await tick();
  const requests = w.calls.filter(call => call.method === 'maker.adapter.runSampleCommand');
  assert.equal(requests.length, 1);
  assert.deepEqual(JSON.parse(JSON.stringify(requests[0].data)), { projectId: w.project.id, adapterId: adapter.id, sampleSessionId: sessionId, commandId: 'mark',
    arguments: { entity: 'entity-7', amount: '18446744073709551615', active: 'true', mode: 'gold' } });
  assert.match(w.window.document.body.textContent, /applied = true/);
  w.change('Saved adapter', other.id, 'change');
  w.button('Stop sample for Adapter').click(); await tick();
  w.change('Saved adapter', adapter.id, 'change');
  assert.equal(w.button('Run command on sample'), undefined);
  assert.deepEqual(JSON.parse(JSON.stringify(w.calls.find(call => call.method === 'maker.adapter.stopSample').data)),
    { projectId: w.project.id, adapterId: adapter.id, sampleSessionId: sessionId });
  w.dom.window.close();
});

test('composer keeps nested branch steps and input definitions in generated draft requests', async () => {
  const w = workspace(); w.render('composer'); await tick();
  w.button('+ Add step').click(); await tick();
  w.change('Step', 'If', 'change');
  w.button('Add inside').click(); await tick();
  w.button('Add else step').click(); await tick();
  w.button('+ Add input').click(); await tick();
  w.change('Key', 'amount');
  w.button('Generate and use action').click(); await tick();
  const request = w.calls.find(call => call.method === 'maker.authoring.generate').data;
  assert.equal(request.projectId, w.project.id);
  assert.equal(request.definition.onSteps[0].kind, 'If');
  assert.equal(request.definition.onSteps[0].steps.length, 1);
  assert.equal(request.definition.onSteps[0].elseSteps.length, 1);
  assert.equal(request.parameters[0].key, 'amount');
  assert.equal(w.drafts.length, 1);
  w.dom.window.close();
});

test('composer switches dropdowns to exact text choices and clears numeric constraints', async () => {
  const w = workspace();
  try {
    w.render('composer'); await tick();
    w.button('+ Add input').click();
    w.change('Minimum', '0'); w.change('Maximum', '10'); w.change('Step', '1');
    w.change('Input kind', 'Choice', 'change');
    const textChoices = w.control('Use text choice values');
    assert.ok(textChoices);
    textChoices.checked = true;
    textChoices.dispatchEvent(new w.window.Event('input', { bubbles: true }));
    assert.equal(w.control('Minimum'), undefined);
    assert.equal(w.control('Value type'), undefined);
    w.change('Key', 'mode'); w.change('Default', '01');
    w.button('Add choice').click();
    w.change('Choice label', 'Padded ID'); w.change('Choice value', '01');
    w.button('Generate and use action').click(); await tick();
    const parameter = w.calls.find(call => call.method === 'maker.authoring.generate').data.parameters[0];
    assert.equal(parameter.textChoices, true);
    assert.equal(parameter.defaultValue, '01');
    assert.deepEqual([parameter.minimum, parameter.maximum, parameter.step], ['', '', '']);
    assert.deepEqual(JSON.parse(JSON.stringify(parameter.choices)), [{ label: 'Padded ID', value: '01' }]);
    w.change('Input kind', 'Number', 'change');
    assert.ok(w.control('Value type'));
    w.button('Generate and use action').click(); await tick();
    assert.equal(w.calls.filter(call => call.method === 'maker.authoring.generate').at(-1).data.parameters[0].textChoices, false);
  } finally { w.dom.window.close(); }
});

test('helper recipes preserve exact signed 64-bit offsets and reject malformed integers before saving', async () => {
  const w = workspace(); w.render('helpers');
  w.button('+ Add value').click(); await tick();
  w.change('Recipe', 'PointerChain', 'change');
  w.change('Module name', 'Game.exe');
  w.change('Module offset (decimal or 0x)', '0x20000000000001');
  w.change('Pointer offsets, comma-separated', '-0X20000000000001, 16');
  w.button('Save helper').click(); await tick();
  const request = w.calls.find(call => call.method === 'maker.authoring.helper.save').data;
  assert.equal(request.helper.fields[0].recipe.offset, '9007199254740993');
  assert.deepEqual(Array.from(request.helper.fields[0].recipe.pointerOffsets), ['-9007199254740993', '16']);
  const count = w.calls.length;
  w.change('Module offset (decimal or 0x)', '0xNaN');
  w.button('Save helper').click(); await tick();
  assert.equal(w.calls.length, count);
  assert.match(w.window.document.body.textContent, /Offsets must be decimal/);
  w.change('Module offset (decimal or 0x)', '9223372036854775808');
  w.button('Save helper').click(); await tick();
  assert.equal(w.calls.length, count);
  assert.match(w.window.document.body.textContent, /signed 64-bit/);
  w.dom.window.close();
});

test('changing a pointer recipe to a byte pattern drops obsolete offsets before saving', async () => {
  const w = workspace(); w.render('helpers');
  w.button('+ Add value').click();
  w.change('Recipe', 'PointerChain', 'change');
  w.change('Module name', 'Game.exe');
  w.change('Module offset (decimal or 0x)', '0x40');
  w.change('Pointer offsets, comma-separated', '8, -16');
  w.change('Recipe', 'Pattern', 'change');
  w.change('Byte pattern', '11 22 33 44 ?? ?? ?? ?? 55 66 77 88 99 AA BB CC DD EE FF 00');
  w.change('Pattern result offset', '4');
  w.button('Save helper').click(); await tick();
  const recipe = w.calls.find(call => call.method === 'maker.authoring.helper.save').data.helper.fields[0].recipe;
  assert.equal(BigInt(recipe.offset), 0n);
  assert.equal(recipe.pointerOffsets.length, 0);
  assert.equal(BigInt(recipe.patternOffset), 4n);
  assert.equal(recipe.patternRelative32, false);
  w.dom.window.close();
});

test('a live recipe conversion stays bound to its attachment and the field being edited', async () => {
  const w = workspace();
  let complete;
  w.ctx.call = (method, data) => { w.calls.push({ method, data }); return new Promise(resolve => { complete = resolve; }); };
  const sessionId = randomUUID();
  w.ctx.state.status = { projectId: w.project.id, memory: { attached: true, sessionId } };
  w.render('helpers'); w.button('+ Add value').click();
  w.change('Live address', '0x123456789ABC');
  w.button('Convert to module offset').click();
  assert.equal(w.calls[0].data.sessionId, sessionId);
  assert.equal(w.calls[0].data.address, '0x123456789ABC');
  w.change('Module name', 'newer edit');
  const result = { recipe: { kind: 'ModuleOffset', module: 'Fixture.exe', offset: '64', pointerOffsets: [] }, sessionId, value: '20' };
  complete(result); await tick();
  assert.equal(w.control('Module name').value, 'newer edit');
  w.button('Convert to module offset').click(); complete(result); await tick();
  assert.equal(w.control('Module name').value, 'Fixture.exe');
  assert.equal(w.control('Module offset (decimal or 0x)').value, '64');
  w.change('Live address', '1234');
  w.ctx.state.status.memory.sessionId = randomUUID();
  w.button('Convert to module offset').click(); await tick();
  assert.equal(w.calls.length, 2);
  assert.match(w.window.document.body.textContent, /from that session/);
  w.dom.window.close();
});

test('building a custom DLL offers the exact portable directive and opens a fresh linked draft on request', async () => {
  const w = workspace(), reference = 'trainer-helper:' + 'a'.repeat(64);
  const starter = { id: randomUUID(), name: 'Custom helper', script: `#r "${reference}"\nnew GameHelper(Api).InspectAll();` };
  w.ctx.call = async () => ({ build: { dllPath: 'GameHelper.dll' }, reference, starter });
  w.render('helpers'); w.button('Build helper DLL').click(); await tick();
  assert.equal(w.control('Script reference').value, `#r "${reference}"`);
  assert.equal(w.drafts.length, 0);
  w.button('Open linked starter').click(); await tick();
  w.button('Open linked starter').click(); await tick();
  assert.equal(w.drafts[0].draft.script, starter.script);
  assert.notEqual(w.drafts[1].draft.id, w.drafts[0].draft.id);
  w.dom.window.close();
});

test('Cancel build addresses the current helper operation and is unavailable after it finishes', async () => {
  const w = workspace(); let finish;
  w.ctx.call = (method, data) => {
    w.calls.push({ method, data });
    return method === 'maker.authoring.helper.build' ? new Promise((_, reject) => { finish = reject; }) : Promise.resolve({ success: true });
  };
  w.render('helpers');
  assert.equal(w.button('Cancel build').disabled, true);
  w.button('Build helper DLL').click();
  assert.equal(w.button('Build helper DLL').disabled, true);
  const operationId = w.calls[0].data.operationId;
  assert.match(operationId, /^[0-9a-f-]{36}$/);
  w.render('helpers');  // Reopening the project replaces its view while the build can still be queued.
  w.button('Cancel build').click(); await tick();
  assert.equal(w.calls[1].method, 'maker.authoring.helper.cancel');
  assert.deepEqual({ ...w.calls[1].data }, { projectId: w.project.id, operationId });
  finish(new Error('The operation was canceled.')); await tick();
  assert.equal(w.button('Cancel build').disabled, true);
  assert.equal(w.button('Build helper DLL').disabled, false);
  w.dom.window.close();
});

test('checking a pointer recipe reads the resolved address read-only and discards a changed attachment', async () => {
  const w = workspace(), sessionId = randomUUID();
  w.ctx.state.status = { projectId: w.project.id, memory: { attached: true, sessionId } };
  w.render('helpers'); w.button('+ Add value').click();
  w.change('Recipe', 'PointerChain', 'change');
  w.change('Module name', 'Fixture.exe'); w.change('Pointer offsets, comma-separated', '0x40, -0X8');
  let complete;
  w.ctx.call = async (method, data) => {
    w.calls.push({ method, data });
    if (method === 'maker.memory.resolve') return new Promise(resolve => { complete = resolve; });
    assert.equal(method, 'maker.memory.read');
    assert.equal(data.address, '0xABC');
    return { address: data.address, sessionId, value: '21' };
  };
  w.button('Read current value').click(); complete({ address: '0xABC', sessionId }); await tick();
  assert.deepEqual(Array.from(w.calls[0].data.recipe.pointerOffsets), ['64', '-8']);
  assert.match(w.window.document.body.textContent, /Value = 21 at 0xABC/);
  w.button('Read current value').click();
  w.ctx.state.status.memory.sessionId = randomUUID();
  complete({ address: '0xAAA', sessionId }); await tick();
  assert.equal(w.calls.length, 3);
  w.dom.window.close();
});

test('adapter build responses cannot replace source edited while compilation was pending', async () => {
  const adapter = { id: randomUUID(), name: 'Test', runtime: 'CoreClr', sources: [{ name: 'Test.cs', content: 'before' }], commands: [], launchEnabled: false };
  const w = workspace({ adapters: [adapter] });
  let complete;
  w.ctx.call = (method, data) => { w.calls.push({ method, data }); return new Promise(resolve => { complete = resolve; }); };
  w.render('adapters');
  w.button('Build adapter').click(); await tick();
  w.change('Editable source', 'newer edit');
  complete({ adapter: structuredClone(adapter), diagnostics: [] }); await tick();
  assert.equal(w.control('Editable source').value, 'newer edit');
  assert.equal(w.calls[0].data.adapter.sources[0].content, 'before');
  w.dom.window.close();
});

test('switching project during generation prevents a stale result from opening in another project', async () => {
  const w = workspace(); w.render('composer'); await tick();
  let complete;
  w.ctx.call = () => new Promise(resolve => { complete = resolve; });
  w.button('Generate and use action').click(); await tick();
  w.project.id = randomUUID();
  complete({ id: randomUUID(), name: 'Stale', script: '' }); await tick();
  assert.equal(w.drafts.length, 0);
  w.dom.window.close();
});

test('composer compiles both toggle scripts with their project context', async () => {
  const w = workspace(); w.render('composer'); await tick();
  const invoke = w.ctx.call;
  w.ctx.call = async (method, data) => {
    if (method === 'maker.authoring.generate') return { id: randomUUID(), kind: 'ScriptToggle', script: 'Log("On");', disableScript: 'Log("Off");' };
    return invoke(method, data);
  };
  w.button('Generate and use action').click(); await tick();
  const compiled = w.calls.filter(call => call.method === 'maker.compile');
  assert.equal(compiled.length, 2);
  assert.ok(compiled.every(call => call.data.projectId === w.project.id));
  assert.deepEqual(compiled.map(call => call.data.code), ['Log("On");', 'Log("Off");']);
  w.dom.window.close();
});

test('composer waits for the editor decision and does not announce a cancelled handoff', async () => {
  const w = workspace(); w.render('composer'); await tick();
  let complete;
  w.ctx.openDraft = () => new Promise(resolve => { complete = resolve; });
  const generate = w.button('Generate and use action'); generate.click(); await tick();
  assert.equal(generate.disabled, true);
  assert.doesNotMatch(w.window.document.body.textContent, /Draft generated and compiled/);
  complete(false); await tick();
  assert.equal(generate.disabled, false);
  assert.doesNotMatch(w.window.document.body.textContent, /Draft generated and compiled/);
  w.dom.window.close();
});

test('composer reports a failed draft handoff in its workspace', async () => {
  const w = workspace(); w.render('composer'); await tick();
  w.ctx.openDraft = async () => { throw new Error('Draft storage is unavailable'); };
  w.button('Generate and use action').click(); await tick();
  assert.match(w.window.document.body.textContent, /Draft storage is unavailable/);
  assert.doesNotMatch(w.window.document.body.textContent, /Draft generated and compiled/);
  w.dom.window.close();
});

test('composer keeps newer edits when an earlier generation request finishes', async () => {
  const w = workspace(); w.render('composer'); await tick();
  const invoke = w.ctx.call; let complete;
  w.ctx.call = (method, data) => method === 'maker.authoring.generate'
    ? new Promise(resolve => { complete = resolve; }) : invoke(method, data);
  w.button('Generate and use action').click(); await tick();
  w.change('Action name', 'Latest action');
  complete({ id: randomUUID(), name: 'Earlier action', kind: 'Script', script: '' }); await tick();
  assert.equal(w.drafts.length, 0);
  assert.equal(w.control('Action name').value, 'Latest action');
  assert.match(w.window.document.body.textContent, /action changed while generation was running/);
  w.dom.window.close();
});

test('composer does not report compilation success when a failure has no diagnostics', async () => {
  const w = workspace(); w.render('composer'); await tick();
  const invoke = w.ctx.call;
  w.ctx.call = (method, data) => method === 'maker.compile' ? Promise.resolve({ success: false, diagnostics: [] }) : invoke(method, data);
  w.button('Generate and use action').click(); await tick();
  assert.equal(w.drafts.length, 1);
  assert.match(w.window.document.body.textContent, /compilation failed/);
  assert.doesNotMatch(w.window.document.body.textContent, /Draft generated and compiled/);
  w.dom.window.close();
});

test('helper generation waits for and reports editor handoff failures', async () => {
  const w = workspace(); w.render('helpers');
  let fail;
  w.ctx.openDraft = () => new Promise((resolve, reject) => { fail = reject; });
  const create = w.button('Create control draft'); create.click(); await tick();
  assert.equal(create.disabled, true);
  fail(new Error('Could not preserve the previous draft')); await tick();
  assert.equal(create.disabled, false);
  assert.match(w.window.document.body.textContent, /Could not preserve the previous draft/);
  w.dom.window.close();
});

test('composer and adapter drafts recover after restart and remain scoped to their project', async () => {
  const projectId = randomUUID();
  const adapter = { id: randomUUID(), name: 'Draft', runtime: 'CoreClr', sources: [{ name: 'Draft.cs', content: 'initial' }], commands: [], launchEnabled: false };
  const w = workspace({ id: projectId, adapters: [adapter] });
  w.render('composer'); await tick(); w.change('Action name', 'Unfinished action');
  w.button('+ Add step').click(); await tick();
  w.render('adapters'); w.change('Editable source', 'unfinished source');
  assert.equal(w.window.makerAuthoringDrafts.persistAll(), true);
  const entries = Object.entries(w.window.localStorage);
  const restarted = workspace({ id: projectId, adapters: [adapter] });
  for (const [key, value] of entries) restarted.window.localStorage.setItem(key, value);
  restarted.render('composer'); await tick();
  assert.equal(restarted.control('Action name').value, 'Unfinished action');
  assert.ok(restarted.control('Step'));
  restarted.render('adapters');
  assert.equal(restarted.control('Editable source').value, 'unfinished source');
  restarted.project.id = randomUUID(); restarted.render('composer'); await tick();
  assert.equal(restarted.control('Action name').value, 'New visual action');
  restarted.dom.window.close(); w.dom.window.close();
});

test('changing an If step to Repeat asks before deleting its Else branch', async () => {
  const w = workspace(); w.render('composer'); await tick();
  w.button('+ Add step').click(); await tick(); w.change('Step', 'If', 'change');
  w.button('Add else step').click(); await tick();
  let prompted = false;
  w.window.confirm = () => { prompted = true; return false; };
  w.change('Step', 'Repeat', 'change');
  assert.equal(prompted, true);
  assert.equal(w.control('Step').value, 'If');
  w.button('Generate and use action').click(); await tick();
  const definition = w.calls.find(call => call.method === 'maker.authoring.generate').data.definition;
  assert.equal(definition.onSteps[0].kind, 'If');
  assert.equal(definition.onSteps[0].elseSteps.length, 1);
  w.dom.window.close();
});

test('a template binding reply preserves action edits made while it was loading', async () => {
  const w = workspace(), templateId = randomUUID();
  const definition = { schemaVersion: 1, isToggle: false, customCode: false, fields: [], onSteps: [], offSteps: [] };
  w.window.confirm = () => true;
  let complete;
  w.ctx.call = (method) => method === 'maker.authoring.context'
    ? Promise.resolve({ helpers: [], adapters: [], builtInTemplates: [], templates: [{ id: templateId, name: 'Template', definition }] })
    : new Promise(resolve => { complete = resolve; });
  w.render('composer'); await tick();
  w.change('Start from template', templateId, 'change');
  w.button('Use these bindings').click(); await tick();
  w.change('Action name', 'Latest action');
  complete({ name: 'Template', definition, parameters: [], timeoutSeconds: 30 }); await tick();
  assert.equal(w.control('Action name').value, 'Latest action');
  assert.match(w.window.document.body.textContent, /action changed while the template was loading/);
  w.dom.window.close();
});

test('a new adapter starter reply preserves source edited while it was loading', async () => {
  const adapter = { id: randomUUID(), name: 'Existing adapter', runtime: 'CoreClr', sources: [{ name: 'Game.cs', content: 'before' }], commands: [], launchEnabled: false };
  const w = workspace({ adapters: [adapter] });
  w.window.confirm = () => true;
  let complete;
  w.ctx.call = () => new Promise(resolve => { complete = resolve; });
  w.render('adapters'); w.button('+ New .NET').click(); await tick();
  w.change('Editable source', 'latest source');
  complete({ ...structuredClone(adapter), id: randomUUID(), name: 'New starter' }); await tick();
  assert.equal(w.control('Editable source').value, 'latest source');
  assert.equal(w.control('Adapter name').value, 'Existing adapter');
  assert.match(w.window.document.body.textContent, /adapter changed while the starter was loading/);
  w.dom.window.close();
});

test('unfinished adapter JSON survives tab changes and local draft recovery', async () => {
  const projectId = randomUUID(), adapter = { id: randomUUID(), name: 'Draft', runtime: 'CoreClr', sources: [], commands: [], launchEnabled: false };
  const w = workspace({ id: projectId, adapters: [adapter] });
  w.render('adapters'); w.button('Command catalog').click(); await tick();
  const raw = '[\n  {"id":"unfinished",';
  w.change('Commands', raw);
  w.button('Source files').click(); await tick(); w.button('Command catalog').click(); await tick();
  assert.equal(w.control('Commands').value, raw);
  w.button('Apply JSON').click(); await tick();
  assert.equal(w.control('Commands').value, raw);
  assert.equal(w.window.makerAuthoringDrafts.persistAll(), true);
  const restarted = workspace({ id: projectId, adapters: [adapter] });
  for (const [key, value] of Object.entries(w.window.localStorage)) restarted.window.localStorage.setItem(key, value);
  restarted.render('adapters');
  assert.equal(restarted.control('Commands').value, raw);
  restarted.dom.window.close(); w.dom.window.close();
});

test('adapter JSON is marked as unsaved until applied and reaches the next save', async () => {
  const adapters = ['First', 'Second'].map(name => ({ id: randomUUID(), name, runtime: 'CoreClr', sources: [], commands: [], launchEnabled: false }));
  const w = workspace({ adapters });
  w.render('adapters'); w.button('Command catalog').click(); await tick();
  const commands = [{ id: 'inspect', name: 'Inspect', arguments: [], results: [] }];
  w.change('Commands', JSON.stringify(commands));
  let prompted = false; w.window.confirm = () => { prompted = true; return false; };
  w.change('Saved adapter', adapters[1].id, 'change');
  assert.equal(prompted, true);
  assert.equal(w.control('Adapter name').value, 'First');
  w.button('Apply JSON').click(); await tick();
  w.ctx.call = async (method, data) => { w.calls.push({ method, data }); return { adapter: data.adapter }; };
  w.button('Save adapter').click(); await tick();
  assert.deepEqual(JSON.parse(JSON.stringify(w.calls.find(call => call.method === 'maker.adapter.save').data.adapter.commands)), commands);
  assert.equal(JSON.parse(w.window.localStorage.getItem(`trainer-maker.authoring.v1.adapters.${w.project.id}`)).draft.commandJson, null);
  w.dom.window.close();
});
