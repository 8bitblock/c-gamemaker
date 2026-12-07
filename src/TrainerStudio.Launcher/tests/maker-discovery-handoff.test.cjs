'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');

// This harness evaluates the renderer with mocked RPCs. It never starts a host.
const source = fs.readFileSync(path.join(__dirname, '../maker/tools-discovery.js'), 'utf8');
const argumentSource = fs.readFileSync(path.join(__dirname, '../maker/method-arguments.js'), 'utf8');
const tick = () => new Promise(resolve => setTimeout(resolve, 0));

function workspace(t, openDraft) {
  const dom = new JSDOM('<!doctype html><body></body>', { runScripts: 'outside-only' });
  t.after(() => dom.window.close());
  const { window } = dom;
  window.structuredClone = structuredClone;
  const control = { id: 'control-a', name: 'Inspection', kind: 'Script', script: 'Log("Inspect");' };
  const ctx = {
    project: () => ({ id: 'project-a', helpers: [] }), state: {},
    call: async method => {
      if (method === 'maker.discovery.helper') return { definition: { fields: [{}] }, dllPath: 'C:\\helper.dll', control };
      if (method === 'maker.recovery.nativeDraft') return control;
      throw new Error('Unexpected RPC: ' + method);
    },
    api: {}, refreshLibrary: async () => {}, openDraft, activateTool() {},
    el(tag, props = {}, ...children) {
      const node = window.document.createElement(tag);
      for (const [key, value] of Object.entries(props)) {
        if (key === 'class') node.className = value;
        else if (key.startsWith('on')) node.addEventListener(key.slice(2), value);
        else node[key] = value;
      }
      for (const child of children) if (child != null) node.append(child instanceof window.Node ? child : String(child));
      return node;
    }
  };
  window.eval(argumentSource); window.eval(source);
  const render = id => { const root = window.makerTools.find(tool => tool.id === id).render(ctx); window.document.body.replaceChildren(root); return root; };
  const button = label => [...window.document.querySelectorAll('button')].find(node => node.textContent === label);
  return { window, ctx, render, button, control };
}

test('network methods shows evidence and signatures, pages results, and searches for a typed name', async t => {
  const requests = [], entry = { system: 'RPC', owner: 'Net.Player', name: '<Update>', signature: 'void <Update>(int value)',
    evidenceKind: 'declared', evidence: 'ClientRpc attribute', source: 'Fixture.dll' };
  const w = workspace(t);
  w.ctx.call = async (method, parameters) => {
    assert.equal(method, 'maker.discovery.networkMethods'); requests.push(parameters);
    const page = { provider: 'Managed metadata', message: 'Read from the assembly.', limit: 50, offset: parameters.offset };
    if (!parameters.query) {
      const count = parameters.offset ? 1 : 50;
      return { ...page, total: 51, methods: Array.from({ length: count }, (_, i) => i ? { ...entry, name: 'Send' + i, evidenceKind: i === 1 ? 'verified' : 'indicator' } : entry) };
    }
    return { ...page, total: 1, methods: [{ ...entry, name: 'send_account_update', signature: 'send_account_update(id)',
      evidenceKind: 'metadata', evidence: 'Matched method name' }] };
  };
  const root = w.render('network'), button = w.button;
  await tick();
  assert.equal(requests[0].projectId, 'project-a'); assert.equal(requests[0].query, '');
  assert.equal(root.querySelectorAll('.network-results tbody tr').length, 50); assert.match(root.textContent, /1–50 of 51/);
  assert.match(root.textContent, /void <Update>\(int value\)/); assert.equal(root.querySelector('update'), null);
  for (const label of ['Net.Player', 'Network declaration', 'Network indicator', 'Verified script behavior', 'ClientRpc attribute', 'Fixture.dll'])
    assert.ok(root.textContent.includes(label), label);
  assert.equal(button('Previous').disabled, true);
  button('Next').click(); await tick();
  assert.equal(requests.at(-1).offset, 50); assert.match(root.textContent, /51–51 of 51/);
  assert.equal(button('Next').disabled, true);
  button('Previous').click(); await tick();
  assert.equal(requests.at(-1).offset, 0);
  const search = root.querySelector('input'); search.value = '  send_account_update  ';
  search.dispatchEvent(new w.window.Event('input'));
  assert.equal(root.querySelector('tbody'), null);
  search.dispatchEvent(new w.window.KeyboardEvent('keydown', { key: 'Enter' })); await tick();
  assert.equal(requests.at(-1).query, 'send_account_update'); assert.equal(requests.at(-1).offset, 0);
  assert.match(root.textContent, /Method metadata only/); assert.match(root.textContent, /send_account_update\(id\)/);
  button('Refresh catalog').click(); await tick();
  assert.equal(requests.at(-1).refresh, true); assert.equal(requests.at(-1).query, 'send_account_update');
});

test('network methods shares an initial scan, drops superseded replies, and explains empty or unavailable catalogs', async t => {
  let release, projectId = 'project-a', queries = [];
  const page = { provider: 'Managed metadata', methods: [], total: 0, offset: 0, limit: 50, message: 'Scanned Fixture.dll.' };
  const w = workspace(t);
  w.ctx.call = (method, parameters) => {
    assert.equal(method, 'maker.discovery.networkMethods'); queries.push(parameters.query);
    if (queries.length === 1 || parameters.query === 'late') return new Promise(resolve => { release = resolve; });
    if (parameters.query === 'unavailable') return Promise.resolve({ ...page, provider: 'Unavailable', message: 'No readable symbols in this project.' });
    if (parameters.query === 'fail') return Promise.reject(new Error('Fixture is unreadable.'));
    return Promise.resolve(page);
  };
  w.ctx.project = () => ({ id: projectId, executablePath: projectId + '.exe' });
  const root = w.render('network'), search = root.querySelector('input'), status = root.querySelector('[role=status]');
  const enter = value => { search.value = value; search.dispatchEvent(new w.window.KeyboardEvent('keydown', { key: 'Enter' })); };
  await tick(); enter('discard-me'); enter('needle'); await tick();
  assert.deepEqual(queries, ['']); release({ ...page, message: 'Superseded result' }); await tick();
  assert.deepEqual(queries, ['', 'needle']); assert.doesNotMatch(root.textContent, /Superseded/);
  assert.match(root.textContent, /No matches for “needle”/); assert.match(status.textContent, /Fixture\.dll/);
  enter(''); await tick(); assert.match(root.textContent, /No indexed network matches/);
  enter('unavailable'); await tick(); assert.match(status.textContent, /No readable symbols/); assert.doesNotMatch(status.textContent, /Try part/);
  enter('fail'); await tick(); assert.equal(status.textContent, 'Fixture is unreadable.');
  enter('late'); await tick(); projectId = 'project-b'; release({ ...page, message: 'Previous project reply' }); await tick();
  assert.doesNotMatch(root.textContent, /Previous project reply/);
});

test('network selection shows the chosen overload’s argument metadata and distinguishes zero from unavailable', async t => {
  const w = workspace(t);
  const send = { name: 'send_account_update', owner: 'AccountChannel', signature: 'send_account_update(id, payload)',
    source: 'Account.cs', evidenceKind: 'verified', evidence: 'Routes account updates.', system: 'Fixture',
    parameters: [{ name: 'id', type: 'Game.AccountId' }, { name: 'payload', type: 'Dictionary<string, int>', defaultValue: 'null', optional: true }],
    returnType: 'System.Boolean' };
  const zero = { ...send, signature: 'send_account_update()', parameters: [], returnType: 'System.Void' };
  const unknown = { ...send, name: 'send', signature: 'Signature unavailable', parameters: null, returnType: null, source: 'Native IAT' };
  w.ctx.call = async () => ({ provider: 'Fixture', methods: [send, zero, unknown], total: 3, offset: 0, limit: 50 });
  const root = w.render('network'); await tick();
  const rows = [...root.querySelectorAll('.network-results tbody tr')], details = root.querySelector('.network-method-detail');
  const key = (node, value, flags = {}) => node.dispatchEvent(new w.window.KeyboardEvent('keydown', { key: value, bubbles: true, ...flags }));
  assert.equal(rows[0].getAttribute('aria-selected'), 'true');
  assert.deepEqual(rows.map(row => row.cells[1].textContent), ['2', '0', 'Unavailable']);
  for (const field of ['Game.AccountId', 'Dictionary<string, int>', 'null', 'System.Boolean', 'Account.cs']) assert.ok(details.textContent.includes(field), field);
  const query = root.querySelector('input'); query.focus(); key(query, 'ArrowDown');
  assert.equal(w.window.document.activeElement, rows[0]);
  key(rows[0], 'ArrowDown');
  assert.equal(w.window.document.activeElement, rows[1]); assert.equal(rows[0].tabIndex, -1); assert.equal(rows[1].tabIndex, 0);
  assert.match(details.textContent, /No (?:arguments|parameters)/i); assert.match(details.textContent, /System\.Void/);
  assert.doesNotMatch(details.textContent, /payload|Game\.AccountId/);
  key(rows[1], 'End');
  assert.match(details.textContent, /unavailable/i); assert.match(details.textContent, /Native IAT/);
  assert.doesNotMatch(details.textContent, /System\.Void|No (?:arguments|parameters)/i);
  key(rows[2], 'Home'); assert.match(details.textContent, /Game\.AccountId/);
  rows[2].click(); assert.equal(rows[2].getAttribute('aria-selected'), 'true'); assert.match(details.textContent, /Native IAT/);
  key(rows[2], 'f', { ctrlKey: true }); assert.equal(w.window.document.activeElement, query);
});

test('network paging clears stale details and keeps keyboard selection on the new page', async t => {
  const w = workspace(t);
  const entry = { name: 'First', signature: 'First()', owner: 'Fixture', source: 'First.dll', parameters: [], returnType: 'void' };
  const page = { provider: 'Fixture', methods: [entry], total: 2, offset: 0, limit: 1 };
  let finish;
  w.ctx.call = async (_method, data) => data.offset ? new Promise(resolve => { finish = resolve; }) : page;
  const root = w.render('network'); await tick();
  const details = root.querySelector('.network-method-detail'), first = root.querySelector('.network-results tbody tr');
  first.focus(); first.dispatchEvent(new w.window.KeyboardEvent('keydown', { key: 'ArrowRight', altKey: true, bubbles: true }));
  await tick();
  assert.equal(details.textContent, '');
  first.click(); assert.equal(details.textContent, '');
  finish({ ...page, offset: 1, methods: [{ ...entry, name: 'Second', signature: 'Second()', source: 'Second.dll' }] });
  await tick();
  const second = root.querySelector('.network-results tbody tr');
  assert.equal(w.window.document.activeElement, second); assert.equal(second.getAttribute('aria-selected'), 'true');
  assert.match(details.textContent, /Second\.dll/); assert.doesNotMatch(details.textContent, /First\.dll/);
  const query = root.querySelector('input'); query.value = 'missing'; query.dispatchEvent(new w.window.Event('input'));
  second.click(); assert.equal(details.textContent, ''); assert.equal(root.querySelector('.network-browser').hidden, true);
});

test('HUSTLE send_action offers separate local and outbound insertion choices', async t => {
  const w = workspace(t), selections = [];
  const method = { name: 'send_action', owner: 'Network', signature: 'send_action(action, data, extra, player_id)',
    hasOutboundVariant: true, parameters: ['action','data','extra','player_id'].map(name => ({name})) };
  w.ctx.call = async () => ({ provider: 'HUSTLE stock scripts', methods: [method], total: 1, offset: 0, limit: 50 });
  w.ctx.insertNetworkMethod = async (selected, current, outbound) => {
    assert.equal(selected, method);
    assert.ok(current()); selections.push(outbound); return true;
  };
  const root = w.render('network'); await tick();
  const choice = root.querySelector('select[aria-label="HUSTLE call to insert"]');
  assert.match(choice.selectedOptions[0].textContent, /send_action — call locally/);
  w.button('Insert into script').click(); await tick();
  choice.value = 'outbound';
  assert.match(choice.selectedOptions[0].textContent, /send_action_to_opponent/);
  w.button('Insert into script').click(); await tick();
  assert.deepEqual(selections, [false, true]);
});

test('an automatically bound instance method lets the author choose between verified receiver paths', async t => {
  const w = workspace(t), paths = [];
  const method = { name: 'send_account_update', owner: 'Account', parameters: [{ name: 'revision' }] };
  w.ctx.call = async () => ({ provider: 'Managed metadata', methods: [method], total: 1, offset: 0, limit: 50 });
  w.ctx.insertNetworkMethod = async (_, current, outbound, path) => {
    assert.ok(current()); assert.equal(outbound, false); paths.push(path);
    return path ? true : { kind: 'receiver', receiverChoices: ['game.Host.Account', 'game.Peer.Account'], message: 'Choose an account.' };
  };
  const root = w.render('network'); await tick();
  w.button('Insert into script').click(); await tick();
  const select = root.querySelector('select[aria-label="Game object to call"]');
  assert.equal(select.closest('label').hidden, false); assert.equal(select.value, '');
  select.value = 'game.Peer.Account';
  w.button('Insert into script').click(); await tick();
  assert.deepEqual(paths, [null, 'game.Peer.Account']);
});

test('network insertion hands the exact selected overload to the editor without running it', async t => {
  const w = workspace(t), requests = [], edits = [];
  const method = { name: 'Send', owner: 'Account', signature: 'Send(id)', parameters: [{ name: 'id', type: 'int' }] };
  const zero = { ...method, signature: 'Send()', parameters: [] };
  const unknown = { ...method, signature: 'Signature unavailable', parameters: null };
  w.ctx.call = async (rpc, request) => {
    requests.push(rpc); return { provider: 'Fixture', methods: [method, zero, unknown], total: 3, offset: 0, limit: request.limit };
  };
  w.ctx.insertNetworkMethod = async (selected, stillSelected) => {
    assert.ok(stillSelected()); edits.push(selected); return true;
  };
  const root = w.render('network'); await tick();
  const rows = root.querySelectorAll('.network-results tbody tr'), feedback = () => root.querySelector('#network-insert-feedback').textContent;
  assert.equal(edits.length, 0); assert.equal(w.ctx.state.draft, undefined);
  rows[1].click(); w.button('Insert into script').click(); await tick();
  assert.equal(edits[0], zero); assert.match(feedback(), /Inserted into the script/);
  rows[2].click(); const unavailable = w.button('Insert into script'); assert.equal(unavailable.disabled, true);
  assert.match(feedback(), /recorded argument list/); unavailable.click(); assert.equal(edits.length, 1);
  rows[0].click();
  w.ctx.insertNetworkMethod = async () => { throw new Error('Select an editable C# script in the workshop.'); };
  w.button('Insert into script').click(); await tick();
  assert.match(feedback(), /Select an editable C# script/); assert.equal(w.button('Insert into script').disabled, false);
  assert.deepEqual(requests, ['maker.discovery.networkMethods']);
});

test('pending network insertion rejects stale selections, hidden views, changed projects and duplicate clicks', async t => {
  const w = workspace(t);
  let project = 'project-a', checks = [], finish;
  const first = { name: 'First', signature: 'First()', parameters: [] };
  const second = { ...first, name: 'Second', signature: 'Second()' };
  w.ctx.project = () => ({ id: project, executablePath: project + '.exe' });
  w.ctx.call = async () => ({ provider: 'Fixture', methods: [first, second], total: 2, offset: 0, limit: 50 });
  w.ctx.insertNetworkMethod = (_method, stillSelected) => {
    checks.push(stillSelected);
    return new Promise(resolve => { finish = () => resolve(stillSelected()); });
  };
  const root = w.render('network'); await tick();
  const rows = root.querySelectorAll('.network-results tbody tr'), insert = () => w.button('Insert into script');
  const stale = insert(); stale.click(); stale.click(); assert.equal(checks.length, 1); assert.equal(checks[0](), true);
  rows[1].click(); assert.equal(insert().disabled, true); assert.equal(checks[0](), false);
  finish(); await tick(); assert.equal(insert().disabled, false); assert.equal(root.querySelector('#network-insert-feedback').textContent, '');
  stale.click(); assert.equal(checks.length, 1);
  insert().click(); root.hidden = true; assert.equal(checks[1](), false);
  finish(); await tick(); root.hidden = false; assert.match(root.querySelector('#network-insert-feedback').textContent, /canceled/);
  insert().click(); project = 'project-b'; assert.equal(checks[2](), false); finish(); await tick();
  insert().click(); assert.equal(checks.length, 3);
  project = 'project-a'; insert().click(); const query = root.querySelector('input');
  query.value = 'changed'; query.dispatchEvent(new w.window.Event('input')); assert.equal(checks[3](), false);
  finish(); await tick(); assert.equal(root.querySelector('#network-insert-feedback'), null);
});

test('opening another assembly retires the previous recovered metadata selection', async t => {
  const w = workspace(t, async () => true), calls = [];
  let assembly = 'First.dll';
  w.ctx.call = async (method, data) => {
    calls.push({ method, data });
    if (method === 'maker.recovery.openManaged') return { snapshotId: assembly, module: assembly, types: 1, warnings: [] };
    if (method === 'maker.recovery.managedTypes') return { snapshotId: assembly, offset: 0, total: 1, items: [{ fullName: assembly + '.State', methodCount: 0, metadataToken: 33554433 }] };
    if (method === 'maker.recovery.managedMethods') return { snapshotId: assembly, offset: 0, total: 0, items: [] };
    if (method === 'maker.recovery.document') return { documentId: assembly, typeFullName: assembly + '.State', text: 'Recovered ' + assembly };
    throw new Error('Unexpected RPC: ' + method);
  };
  const root = w.render('recovery');
  w.button('Open').click(); await tick();
  w.button('Select type').click(); await tick();
  assert.equal(calls.filter(call => call.method === 'maker.recovery.document').length, 1);
  assembly = 'Second.dll'; w.button('Open').click(); await tick();
  assert.equal(root.querySelector('.recovered-source').textContent, '');
  const language = [...root.querySelectorAll('label')].find(node => node.firstChild.textContent === 'Recovered text').querySelector('select');
  language.value = 'IL'; language.dispatchEvent(new w.window.Event('change')); await tick();
  assert.equal(calls.filter(call => call.method === 'maker.recovery.document').length, 1, 'choose a type from the new assembly before recovering it');
  assert.equal(root.querySelector('.recovered-source').textContent, '');
});

test('a failed first page for a replacement assembly leaves no previous tokens available', async t => {
  const w = workspace(t, async () => true);
  let snapshot = 'original';
  w.ctx.call = async method => {
    if (method === 'maker.recovery.openManaged') return { snapshotId: snapshot, module: snapshot, types: 1 };
    if (method === 'maker.recovery.managedTypes' && snapshot === 'original')
      return { snapshotId: snapshot, offset: 0, total: 1, items: [{ fullName: 'OldType', methodCount: 0, metadataToken: 1 }] };
    throw new Error('Catalog page unavailable');
  };
  const root = w.render('recovery');
  w.button('Open').click(); await tick();
  assert.ok(w.button('Select type'));
  snapshot = 'replacement'; w.button('Open').click(); await tick();
  assert.match(root.querySelector('[role=status]').textContent, /Catalog page unavailable/);
  assert.equal(w.button('Select type'), undefined);
  assert.doesNotMatch(root.textContent, /OldType|1–1 of 1/);
});

test('cached recovery rows retain the catalog that supplied their metadata tokens', async t => {
  const w = workspace(t, async () => true);
  let snapshot = 'first', readFrom;
  w.ctx.call = async (method, args) => {
    if (method === 'maker.recovery.openManaged') return { snapshotId: snapshot, module: snapshot, types: 1 };
    if (method === 'maker.recovery.managedTypes') return { snapshotId: snapshot, offset: 0, total: 1, items: [{ fullName: 'Actor', methodCount: 1, metadataToken: 12 }] };
    if (method === 'maker.recovery.managedMethods') { readFrom = args.snapshotId; throw new Error('The inspection catalog changed'); }
    throw new Error(method);
  };
  const original = w.render('recovery');
  w.button('Open').click(); await tick();
  snapshot = 'replacement'; w.render('recovery'); await tick();
  w.button('Open').click(); await tick();
  w.window.document.body.replaceChildren(original);
  w.button('Select type').click(); await tick();
  assert.equal(readFrom, 'first');
  assert.match(original.querySelector('[role=status]').textContent, /catalog changed/);
});

test('assembly-wide recovery opens the selected overload and keeps its export format if a language switch fails', async t => {
  const w = workspace(t, async () => true), calls = [];
  w.ctx.call = async (method, data) => {
    calls.push({ method, data });
    if (method === 'maker.recovery.openManaged') return { snapshotId: 'asm', module: 'Game.dll', types: 1, warnings: [] };
    if (method === 'maker.recovery.managedTypes') return { offset: 0, total: 0, items: [] };
    if (method === 'maker.recovery.managedMethods') return { offset: 0, total: 1, items: [{ fullName: 'Game.Actor', displayName: 'Heal(int)', metadataToken: 123, hasBody: true }] };
    if (method === 'maker.recovery.document' && data.language === 'CSharp') return { documentId: 'doc', text: 'void Heal(int hp) {}', warnings: ['Missing dependency'] };
    throw new Error('IL unavailable');
  };
  const root = w.render('recovery');
  const select = label => [...root.querySelectorAll('label')].find(node => node.firstChild.textContent === label).querySelector('select');
  w.button('Open').click(); await tick();
  const category = select('Managed catalog'); category.value = 'allMethods'; category.dispatchEvent(new w.window.Event('change')); await tick();
  assert.equal(calls.at(-1).data.category, 'allMethods');
  assert.match(root.textContent, /Game\.ActorHeal\(int\)/);
  w.button('Recover').click(); await tick();
  assert.equal(calls.at(-1).data.metadataToken, 123);
  assert.match(root.querySelector('[role=status]').textContent, /Missing dependency/);
  const language = select('Recovered text'); language.value = 'IL'; language.dispatchEvent(new w.window.Event('change')); await tick();
  assert.match(root.querySelector('[role=status]').textContent, /IL unavailable/);
  let suggested;
  w.ctx.api.saveFile = async options => { suggested = options.defaultPath; return null; };
  w.button('Export document…').click(); await tick();
  assert.equal(suggested, 'Recovered.cs');
});

for (const tool of ['discovery', 'recovery']) {
  async function prepare(t, openDraft) {
    const w = workspace(t, openDraft), root = w.render(tool);
    if (tool === 'discovery') { w.button('Create selected helper').click(); await tick(); }
    else {
      const mode = root.querySelector('select'); mode.value = 'native';
      mode.dispatchEvent(new w.window.Event('change'));
    }
    return { ...w, root, action: w.button(tool === 'discovery' ? 'Open inspection control' : 'Create memory draft') };
  }

  test(`${tool} waits for an editor decision and describes a cancelled handoff`, async t => {
    let complete;
    const w = await prepare(t, () => new Promise(resolve => { complete = resolve; }));
    w.action.click(); await tick();
    assert.equal(w.root.dataset.working, 'true');
    assert.equal(w.action.disabled, true);
    complete(false); await tick();
    assert.equal(w.root.dataset.working, 'false');
    assert.equal(w.action.disabled, false);
    assert.match(w.root.querySelector('[role=status]').textContent, /draft was not opened/);
  });

  test(`${tool} reports editor handoff failures without an unhandled rejection`, async t => {
    const w = await prepare(t, async () => { throw new Error('Could not save the open draft'); });
    w.action.click(); await tick();
    assert.equal(w.root.dataset.working, 'false');
    assert.equal(w.action.disabled, false);
    assert.match(w.root.querySelector('[role=status]').textContent, /Could not save the open draft/);
  });
}
