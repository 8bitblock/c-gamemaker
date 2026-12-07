'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');

const code = fs.readFileSync(path.join(__dirname, '../maker/tools-memory-debug.js'), 'utf8');
function create(invoke) {
  const dom = new JSDOM('<!doctype html><body></body>', { runScripts: 'outside-only' });
  const w = dom.window;
  w.eval(code);
  const profile = { id: 'project-one', executablePath: 'C:\\fixtures\\game.exe', controls: [] };
  const calls = [], drafts = [];
  const ctx = {
    el(tag, props = {}, ...children) {
      const node = w.document.createElement(tag);
      for (const [key, value] of Object.entries(props)) {
        if (key === 'class') node.className = value;
        else if (key.startsWith('on')) node.addEventListener(key.slice(2), value);
        else node[key] = value;
      }
      for (const child of children) if (child !== null && child !== undefined) node.append(child instanceof w.Node ? child : w.document.createTextNode(String(child)));
      return node;
    },
    project: () => profile, state: {}, log() {}, refreshLibrary: async () => {}, activateTool() {},
    openDraft: draft => drafts.push(draft), api: { chooseFile: async () => null },
    call: async (method, args) => { calls.push({ method, args }); return invoke(method, args); }
  };
  return { dom, w, ctx, calls, drafts, profile,
    render(id) { const tool = w.makerTools.find(item => item.id === id), view = tool.render(ctx); w.document.body.append(view); return { tool, view }; },
    button(text) { const found = [...w.document.querySelectorAll('button')].find(b => b.textContent === text); assert.ok(found, `button ${text}`); return found; }
  };
}
async function until(condition) {
  for (let count = 0; count < 100; count++) { if (condition()) return; await new Promise(resolve => setTimeout(resolve, 5)); }
  assert.fail('Timed out waiting for tool rendering.');
}

test('scanner uses explicit attachment identity and promotes a freshly checked result', async () => {
  const app = create(async method => {
    if (method === 'maker.status') return { projectId: 'project-one', memory: { attached: true, sessionId: 'session-one' } };
    if (method === 'maker.memory.modules') return { sessionId: 'session-one', items: [{ name: 'game.exe', path: 'C:\\fixtures\\game.exe' }] };
    if (method === 'maker.memory.scan') return { scanId: 'scan-one' };
    if (method === 'maker.memory.results') return { sessionId: 'session-one', scanId: 'scan-one', total: 1, running: false, truncated: false, items: [{ address: '0x7FFFA0000000', value: '9007199254740993', valueKind: 'UInt64' }] };
    if (method === 'maker.memory.promote') return { id: 'control-one', kind: 'Button', value: '9007199254740993' };
    throw new Error(`Unexpected method ${method}`);
  });
  try {
    app.render('memory');
    await until(() => app.calls.some(call => call.method === 'maker.memory.modules'));
    app.button('First scan').click();
    await until(() => [...app.w.document.querySelectorAll('button')].some(b => b.textContent === 'Select'));
    app.button('Select').click(); app.button('Create control').click();
    await until(() => app.drafts.length === 1);
    const promoted = app.calls.find(call => call.method === 'maker.memory.promote');
    assert.equal(promoted.args.sessionId, 'session-one');
    assert.equal(promoted.args.address, '0x7FFFA0000000');
    assert.equal(app.drafts[0].value, '9007199254740993');
    assert.ok(!app.calls.some(call => call.method === 'maker.memory.write'));
  } finally { app.dom.window.close(); }
});

test('scanner invalidates selected values when its memory worker disconnects', async () => {
  const app = create(async method => {
    if (method === 'maker.status') return { projectId: 'project-one', memory: { attached: true, sessionId: 'session-one' } };
    if (method === 'maker.memory.modules') return { sessionId: 'session-one', items: [] };
    if (method === 'maker.memory.scan') return { scanId: 'scan-one' };
    if (method === 'maker.memory.results') return { sessionId: 'session-one', scanId: 'scan-one', total: 1, running: false, items: [{ address: '0x2000', value: '100', valueKind: 'Int32' }] };
    throw new Error(`Unexpected method ${method}`);
  });
  try {
    const { tool } = app.render('memory');
    await until(() => app.calls.some(call => call.method === 'maker.memory.modules'));
    app.button('First scan').click();
    await until(() => [...app.w.document.querySelectorAll('button')].some(b => b.textContent === 'Select'));
    app.button('Select').click(); tool.onEvent({ name: 'session.exited', data: { sessionId: 'session-one' } });
    app.button('Write selected').click(); await new Promise(resolve => setTimeout(resolve, 10));
    assert.ok(!app.calls.some(call => call.method === 'maker.memory.write'));
    assert.equal(app.w.document.querySelectorAll('tbody tr').length, 0);
  } finally { app.dom.window.close(); }
});

test('scanner captures pattern controls from a path and discards a capture after the selection changes', async () => {
  const items = [{ address: '0x2000', value: '17', valueKind: 'UInt64' }, { address: '0x3000', value: '23', valueKind: 'UInt64' }];
  const recipe = { kind: 'PointerChain', module: 'game.exe', offset: 128, pointerOffsets: [8] };
  let finishCapture;
  const app = create(async (method, args) => {
    if (method === 'maker.status') return { projectId: 'project-one', memory: { attached: true, sessionId: 'session-one' } };
    if (method === 'maker.memory.modules') return { sessionId: 'session-one', items: [] };
    if (method === 'maker.memory.scan') return { scanId: 'scan' };
    if (method === 'maker.memory.results') return { sessionId: 'session-one', scanId: 'scan', total: 2, items };
    if (method === 'maker.memory.pointerSearch') return { sessionId: 'session-one', searchId: 'paths' };
    if (method === 'maker.memory.pointerResults') return { sessionId: 'session-one', searchId: 'paths', targetAddress: items[0].address,
      state: 'completed', bytesScanned: 4096, total: 1, candidates: [{ recipe, address: items[0].address, description: 'game.exe+0x80', dereferences: 1 }] };
    if (method === 'maker.memory.promote') {
      assert.equal(args.address, items[0].address); assert.equal(args.valueKind, 'UInt64'); assert.equal(args.capturePattern, true);
      if (args.recipe) { assert.deepEqual(args.recipe, recipe); return { recipe: { kind: 'PatternPointerChain' } }; }
      return new Promise(resolve => { finishCapture = resolve; });
    }
    throw new Error(`Unexpected method ${method}`);
  });
  try {
    app.render('memory');
    await until(() => app.calls.some(call => call.method === 'maker.memory.modules'));
    app.button('First scan').click();
    await until(() => app.w.document.querySelectorAll('tbody tr').length === 2);
    app.button('Select').click(); app.button('Find paths').click();
    await until(() => app.w.document.body.textContent.includes('game.exe+0x80'));
    app.button('Use pattern').click();
    await until(() => app.drafts.length === 1);
    assert.equal(app.drafts[0].recipe.kind, 'PatternPointerChain');
    app.button('Create pattern control').click();
    await until(() => !!finishCapture);
    [...app.w.document.querySelectorAll('button')].filter(b => b.textContent === 'Select')[1].click();
    finishCapture({ recipe: { kind: 'Pattern' } });
    await until(() => !app.button('Create pattern control').disabled);
    assert.equal(app.drafts.length, 1);
  } finally { app.dom.window.close(); }
});

test('a superseded pointer response cannot change the path offered for the replacement target', async () => {
  let finishFirst;
  const app = create(async (method, args) => {
    if (method === 'maker.status') return { projectId: 'project-one', memory: { attached: true, sessionId: 's' } };
    if (method === 'maker.memory.modules') return { sessionId: 's', items: [] };
    if (method === 'maker.memory.pointerSearch') return { sessionId: 's', searchId: 'old' };
    if (method === 'maker.memory.pointerRescan') return { sessionId: 's', searchId: 'new' };
    if (method === 'maker.memory.pointerResults') {
      const result = { sessionId: 's', searchId: args.searchId, state: 'completed', bytesScanned: 0, total: 1,
        candidates: [{ recipe: {}, description: args.searchId === 'old' ? 'Old candidate' : 'New candidate', dereferences: 1 }] };
      if (args.searchId === 'old') return new Promise(resolve => { finishFirst = () => resolve(result); });
      return result;
    }
    if (method === 'maker.memory.savePointers') return { message: 'Saved' };
    throw new Error(`Unexpected method ${method}`);
  });
  try {
    app.render('memory');
    await until(() => app.calls.some(call => call.method === 'maker.memory.modules'));
    const address = app.w.document.querySelector('input[placeholder="Selected address or 0x…"]');
    address.value = '0x2000'; app.button('Find paths').click(); await until(() => !!finishFirst);
    address.value = '0x3000'; app.button('Rescan saved paths').click();
    await until(() => app.w.document.body.textContent.includes('New candidate'));
    finishFirst();
    await until(() => !app.button('Find paths').disabled);
    assert.doesNotMatch(app.w.document.body.textContent, /Old candidate/);
    app.button('Save candidates').click();
    await until(() => app.calls.some(call => call.method === 'maker.memory.savePointers'));
    const saved = app.calls.find(call => call.method === 'maker.memory.savePointers').args;
    assert.equal(saved.address, '0x3000'); assert.equal(saved.searchId, 'new');
  } finally { app.dom.window.close(); }
});

test('debugger preserves selected thread when stepping and stops showing expired locals', async () => {
  const state = { status: 'Stopped', generation: 7, threadId: 44, processId: 100 };
  const app = create(async method => {
    if (method === 'maker.debug.preferences') return { watches: [], breakpoints: [], breakOnThrown: false };
    if (method === 'maker.processes') return [];
    if (method === 'maker.debug.breakpoints' || method === 'maker.debug.modules') return [];
    if (method === 'maker.debug.status') return { projectId: 'project-one', state };
    if (method === 'maker.debug.threads') return [{ id: 44, name: 'main', state: 'Stopped' }];
    if (method === 'maker.debug.stack') return [{ id: 88, method: 'Game.Update', methodToken: 0x06000001, ilOffset: 4 }];
    if (method === 'maker.debug.locals') return [{ name: 'health', type: 'int', value: '100' }];
    if (method === 'maker.debug.step') return { success: true };
    throw new Error(`Unexpected method ${method}`);
  });
  try {
    app.render('debugger');
    await until(() => app.w.document.body.textContent.includes('health'));
    app.button('Step over · F10').click();
    await until(() => app.calls.some(call => call.method === 'maker.debug.step'));
    const step = app.calls.find(call => call.method === 'maker.debug.step');
    assert.equal(step.args.threadId, 44); assert.equal(step.args.generation, 7);
    assert.ok(!app.w.document.body.textContent.includes('health'));
  } finally { app.dom.window.close(); }
});

test('debugger pages children under the selected value and preserves inspectable array paths', async () => {
  const app = create(async (method, args) => {
    if (method === 'maker.debug.preferences') return { watches: [], breakpoints: [], breakOnThrown: false };
    if (method === 'maker.processes' || method === 'maker.debug.breakpoints' || method === 'maker.debug.modules') return [];
    if (method === 'maker.debug.status') return { projectId: 'project-one', state: { status: 'Stopped', generation: 4, threadId: 7 } };
    if (method === 'maker.debug.threads') return [{ id: 7, name: 'main', state: 'Stopped' }];
    if (method === 'maker.debug.stack') return [{ id: 8, method: 'Game.Update', methodToken: 0x06000001, ilOffset: 0 }];
    if (method === 'maker.debug.locals') return [{ name: 'items', type: 'int[]', reference: 9, childCount: 101 }, { name: 'marker', value: '123' }];
    if (method === 'maker.debug.children') {
      assert.equal(args.reference, 9); assert.equal(args.generation, 4);
      return Array.from({ length: args.start === 0 ? 100 : 1 }, (_, i) => ({ name: `[${args.start + i}]`, value: String(args.start + i) }));
    }
    throw new Error(`Unexpected method ${method}`);
  });
  try {
    app.render('debugger');
    await until(() => app.w.document.body.textContent.includes('Expand (101)'));
    app.button('Expand (101)').click();
    await until(() => app.w.document.body.textContent.includes('items[99]'));
    app.button('Load more · items (100/101)').click();
    await until(() => app.w.document.body.textContent.includes('items[100]'));
    const names = [...app.w.document.querySelectorAll('tbody tr > td:first-child')].map(cell => cell.textContent);
    assert.equal(names[names.indexOf('items') + 101], 'items[100]');
    assert.equal(names[names.indexOf('items') + 102], 'marker');
    assert.deepEqual(app.calls.filter(call => call.method === 'maker.debug.children').map(call => call.args.start), [0, 100]);
    assert.ok(!app.w.document.body.textContent.includes('Load more · items'));
  } finally { app.dom.window.close(); }
});

test('debugger displays a source edit made after stack lookup as reference text', async () => {
  const sourceChecksum = 'AB'.repeat(32);
  const app = create(async (method, args) => {
    if (method === 'maker.debug.preferences') return { watches: [], breakpoints: [], breakOnThrown: false };
    if (method === 'maker.processes' || method === 'maker.debug.breakpoints' || method === 'maker.debug.modules') return [];
    if (method === 'maker.debug.status') return { projectId: 'project-one', state: { status: 'Stopped', generation: 4, threadId: 7 } };
    if (method === 'maker.debug.threads') return [{ id: 7, name: 'main', state: 'Stopped' }];
    if (method === 'maker.debug.stack') return [{ id: 8, method: 'Game.Update', methodToken: 0x06000001, ilOffset: 0,
      sourcePath: 'Game.cs', line: 2, sourceVerified: true, sourceChecksum }];
    if (method === 'maker.debug.locals') return [];
    if (method === 'maker.debug.source') {
      assert.equal(args.sourceChecksum, sourceChecksum);
      return { path: 'Game.cs', text: 'new contents\nline two', verified: false };
    }
    throw new Error(`Unexpected method ${method}`);
  });
  try {
    app.render('debugger');
    await until(() => app.w.document.body.textContent.includes('changed on disk · reference source'));
    assert.ok(!app.w.document.body.textContent.includes('checksum verified by debugger symbols'));
    assert.equal(app.w.document.querySelector('.code-editor').selectionStart, 0);
  } finally { app.dom.window.close(); }
});

test('debugger discards delayed locals from a previous paused generation', async () => {
  let resolveLocals;
  let debugState = { status: 'Stopped', generation: 1, threadId: 1, processId: 100 };
  const app = create(async method => {
    if (method === 'maker.debug.preferences') return { watches: [], breakpoints: [], breakOnThrown: false };
    if (method === 'maker.processes' || method === 'maker.debug.breakpoints' || method === 'maker.debug.modules') return [];
    if (method === 'maker.debug.status') return { projectId: 'project-one', state: debugState };
    if (method === 'maker.debug.threads') return [{ id: 1, name: 'main', state: 'Stopped' }];
    if (method === 'maker.debug.stack') return [{ id: 1, method: 'Game.Update', methodToken: 0x06000001, ilOffset: 0 }];
    if (method === 'maker.debug.locals') return new Promise(resolve => { resolveLocals = resolve; });
    throw new Error(`Unexpected method ${method}`);
  });
  try {
    const { tool } = app.render('debugger');
    await until(() => !!resolveLocals);
    debugState = { status: 'Running', generation: 2, processId: 100 };
    tool.onEvent({ name: 'debug.state', data: debugState });
    await until(() => app.w.document.querySelector('.debug-state').textContent === 'Running');
    resolveLocals([{ name: 'staleHealth', value: '100' }]);
    await new Promise(resolve => setTimeout(resolve, 10));
    assert.ok(!app.w.document.body.textContent.includes('staleHealth'));
  } finally { app.dom.window.close(); }
});

test('scanner readback stays on the written address when another result is selected', async () => {
  let finishWrite;
  const items = [
    { address: '0x2000', value: '100', valueKind: 'Int32' },
    { address: '0x3000', value: '200', valueKind: 'Int32' }
  ];
  const app = create(async (method, args) => {
    if (method === 'maker.status') return { projectId: 'project-one', memory: { attached: true, sessionId: 'session-one' } };
    if (method === 'maker.memory.modules') return { sessionId: 'session-one', items: [] };
    if (method === 'maker.memory.scan') return { scanId: 'scan-one' };
    if (method === 'maker.memory.results') return { sessionId: 'session-one', scanId: 'scan-one', total: 2, running: false, items };
    if (method === 'maker.memory.write') return new Promise(resolve => { finishWrite = resolve; });
    if (method === 'maker.memory.read') return { address: args.address, value: '123', valueKind: 'Int32', sessionId: 'session-one' };
    throw new Error(`Unexpected method ${method}`);
  });
  try {
    app.render('memory');
    await until(() => app.calls.some(call => call.method === 'maker.memory.modules'));
    app.button('First scan').click();
    await until(() => [...app.w.document.querySelectorAll('button')].some(b => b.textContent === 'Select'));
    const select = [...app.w.document.querySelectorAll('button')].filter(b => b.textContent === 'Select');
    select[0].click();
    app.button('Write selected').click();
    await until(() => !!finishWrite);
    select[1].click();
    finishWrite({ success: true });
    await until(() => !app.button('Write selected').disabled);
    const read = app.calls.find(call => call.method === 'maker.memory.read');
    assert.equal(read.args.address, '0x2000', 'verify the address that received the write');
    assert.equal(app.w.document.querySelector('tr.selected').dataset.address, '0x3000', 'preserve the newer selection');
    assert.match(app.w.document.body.textContent, /0x3000 · Int32 · last read 200/);
  } finally { app.dom.window.close(); }
});

test('scanner pagination keeps the last-page button disabled after its request completes', async () => {
  const app = create(async (method, args) => {
    if (method === 'maker.status') return { projectId: 'project-one', memory: { attached: true, sessionId: 'session-one' } };
    if (method === 'maker.memory.modules') return { sessionId: 'session-one', items: [] };
    if (method === 'maker.memory.scan') return { scanId: 'scan-one' };
    if (method === 'maker.memory.results') return { sessionId: 'session-one', scanId: 'scan-one', total: 101, running: false,
      items: Array.from({ length: args.offset ? 1 : 100 }, (_, i) => ({ address: '0x' + (8192 + args.offset + i).toString(16), value: '100', valueKind: 'Int32' })) };
    throw new Error(`Unexpected method ${method}`);
  });
  try {
    app.render('memory');
    await until(() => app.calls.some(call => call.method === 'maker.memory.modules'));
    app.button('First scan').click();
    await until(() => !app.button('Next →').disabled);
    app.button('Next →').click();
    await until(() => app.w.document.body.textContent.includes('101–101 of 101'));
    assert.equal(app.button('Next →').disabled, true);
    app.button('← Previous').click();
    await until(() => app.w.document.body.textContent.includes('1–100 of 101'));
    assert.equal(app.button('← Previous').disabled, true);
  } finally { app.dom.window.close(); }
});

test('scanner does not follow a delayed write into a replacement attachment', async () => {
  let finishWrite, sessionId = 'session-one';
  const app = create(async (method, args) => {
    if (method === 'maker.status') return { projectId: 'project-one', memory: { attached: true, sessionId } };
    if (method === 'maker.memory.modules') return { sessionId, items: [] };
    if (method === 'maker.memory.scan') return { scanId: 'scan-one' };
    if (method === 'maker.memory.results') return { sessionId, scanId: 'scan-one', total: 1, running: false,
      items: [{ address: '0x2000', value: '100', valueKind: 'Int32' }] };
    if (method === 'maker.memory.write') return new Promise(resolve => { finishWrite = resolve; });
    if (method === 'maker.memory.read') return { address: args.address, value: '123', valueKind: 'Int32', sessionId };
    throw new Error(`Unexpected method ${method}`);
  });
  try {
    const { tool } = app.render('memory');
    await until(() => app.calls.some(call => call.method === 'maker.memory.modules'));
    app.button('First scan').click();
    await until(() => [...app.w.document.querySelectorAll('button')].some(b => b.textContent === 'Select'));
    app.button('Select').click(); app.button('Write selected').click();
    await until(() => !!finishWrite);
    tool.onEvent({ name: 'session.exited', data: { sessionId } });
    sessionId = 'session-two'; app.button('Refresh modules').click();
    await until(() => app.calls.some(call => call.method === 'maker.memory.modules' && call.args.sessionId === sessionId));
    finishWrite({ success: true });
    await until(() => !app.button('Write selected').disabled);
    assert.ok(!app.calls.some(call => call.method === 'maker.memory.read'), 'a completed old write cannot inspect the new process');
    assert.doesNotMatch(app.w.document.body.textContent, /Read back/);
  } finally { app.dom.window.close(); }
});

test('scanner waits for the editor decision and does not announce a cancelled draft', async () => {
  let decide;
  const messages = [];
  const app = create(async method => {
    if (method === 'maker.status') return { projectId: 'project-one', memory: { attached: true, sessionId: 'session-one' } };
    if (method === 'maker.memory.modules') return { sessionId: 'session-one', items: [] };
    if (method === 'maker.memory.scan') return { scanId: 'scan-one' };
    if (method === 'maker.memory.results') return { sessionId: 'session-one', scanId: 'scan-one', total: 1, running: false,
      items: [{ address: '0x2000', value: '100', valueKind: 'Int32' }] };
    if (method === 'maker.memory.promote') return { id: 'draft', kind: 'Button' };
    throw new Error(`Unexpected method ${method}`);
  });
  try {
    app.ctx.openDraft = () => new Promise(resolve => { decide = resolve; });
    app.ctx.log = text => messages.push(text);
    app.render('memory');
    await until(() => app.calls.some(call => call.method === 'maker.memory.modules'));
    app.button('First scan').click();
    await until(() => [...app.w.document.querySelectorAll('button')].some(b => b.textContent === 'Select'));
    app.button('Select').click(); app.button('Create control').click();
    await until(() => !!decide);
    assert.equal(app.button('Create control').disabled, true);
    decide(false);
    await until(() => !app.button('Create control').disabled);
    assert.deepEqual(messages, []);
  } finally { app.dom.window.close(); }
});

test('debugger continue stays disabled when a running event arrives before its reply', async () => {
  let finishContinue;
  let debugState = { status: 'Stopped', generation: 1, processId: 100 };
  const app = create(async method => {
    if (method === 'maker.debug.preferences') return { watches: [], breakpoints: [], breakOnThrown: false };
    if (['maker.processes', 'maker.debug.breakpoints', 'maker.debug.modules', 'maker.debug.threads'].includes(method)) return [];
    if (method === 'maker.debug.status') return { projectId: 'project-one', state: debugState };
    if (method === 'maker.debug.continue') return new Promise(resolve => { finishContinue = resolve; });
    throw new Error(`Unexpected method ${method}`);
  });
  try {
    const { tool } = app.render('debugger');
    await until(() => !app.button('Continue · F5').disabled);
    app.button('Continue · F5').click();
    await until(() => !!finishContinue);
    debugState = { status: 'Running', generation: 2, processId: 100 };
    tool.onEvent({ name: 'debug.state', data: debugState });
    await until(() => app.w.document.querySelector('.debug-state').textContent === 'Running');
    finishContinue({ success: true });
    await new Promise(resolve => setTimeout(resolve, 10));
    assert.equal(app.button('Continue · F5').disabled, true);
    assert.equal(app.button('Pause · F6').disabled, false);
  } finally { app.dom.window.close(); }
});
