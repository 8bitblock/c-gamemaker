'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const { available, startMaker } = require('./helpers/maker-host.cjs');

function renderer(invoke) {
  const dom = new JSDOM('<body></body>', { runScripts: 'outside-only' });
  dom.window.structuredClone = structuredClone;
  dom.window.eval(fs.readFileSync(path.join(__dirname, '../maker/method-arguments.js'), 'utf8'));
  dom.window.eval(fs.readFileSync(path.join(__dirname, '../maker/tools-discovery.js'), 'utf8'));
  const ctx = {
    project: () => ({ id: 'project-a', helpers: [] }), state: {}, call: invoke,
    api: { chooseFile: async () => 'C:\\fixture.dll', saveFile: async () => null },
    refreshLibrary: async () => {}, openDraft: () => {}, activateTool: () => {},
    el(tag, props = {}, ...children) {
      const node = dom.window.document.createElement(tag);
      for (const [key, value] of Object.entries(props)) {
        if (key === 'class') node.className = value;
        else if (key.startsWith('on')) node.addEventListener(key.slice(2), value);
        else node[key] = value;
      }
      for (const child of children) if (child != null) node.append(child instanceof dom.window.Node ? child : dom.window.document.createTextNode(String(child)));
      return node;
    }
  };
  const render = id => { const root = dom.window.makerTools.find(tool => tool.id === id).render(ctx); dom.window.document.body.append(root); return root; };
  return { dom, ctx, render };
}
const settle = () => new Promise(resolve => setTimeout(resolve, 10));

test('Game API expands the selected signature and keeps parameter details with each overload', async t => {
  const entry = { name: 'Send', index: 2, fullName: 'Session', module: 'Game', signature: 'bool Send(int id = 0)',
    details: { parameters: [{ name: 'id', type: 'int', defaultValue: '0', optional: true }], returnType: 'bool' } };
  const { dom, render } = renderer(async (method, data) => {
    if (method === 'maker.discovery.scan') return { snapshotId: 'args', assemblies: [], types: 1, values: 0, collections: 0, warnings: [] };
    if (method === 'maker.discovery.search') {
      const items = data.category === 'methods' ? [entry] : [];
      return { snapshotId: 'args', offset: 0, total: items.length, items };
    }
    if (method === 'maker.discovery.type') return { ...entry, fields: 0, properties: 0, methods: 1 };
    if (method === 'maker.discovery.members') {
      assert.equal(data.category, 'methodDetails');
      return { snapshotId: 'args', offset: 0, total: 1, items: [{ ...entry, signature: 'bool Send()', details: { parameters: [], returnType: 'bool' } }] };
    }
    throw Error(method);
  });
  t.after(() => dom.window.close());
  const root = render('discovery');
  const click = text => [...root.querySelectorAll('button')].find(button => button.textContent === text).click();
  click('Discover'); await settle();
  const category = root.querySelector('select');
  category.value = 'methods'; category.dispatchEvent(new dom.window.Event('change')); await settle();
  const detail = root.querySelector('details.game-api-method');
  detail.open = true; await settle();
  assert.equal(detail.querySelector('.method-parameter-name').textContent, 'id');
  assert.equal(detail.querySelector('.method-parameter-default').textContent, 'Default 0');
  click('Inspect overloads'); await settle();
  const overload = [...root.querySelectorAll('details.game-api-method')].at(-1);
  overload.open = true; await settle();
  assert.match(overload.textContent, /No arguments/);
  assert.equal(overload.querySelector('.method-return code').textContent, 'bool');
});

test('discovery renders searchable values and creates a helper from the selected catalog identities', async () => {
  const requests = [];
  const { dom, render } = renderer(async (method, parameters) => {
    requests.push({ method, parameters });
    if (method === 'maker.discovery.scan') return { snapshotId: 'snapshot-a', assemblies: [], types: 1, values: 1, collections: 0, warnings: [] };
    if (method === 'maker.discovery.search') return { snapshotId: 'snapshot-a', offset: 0, total: 1, items: [{ id: 'value-a', displayPath: '<script>health</script>', valueKind: 'Int32', canWrite: true }] };
    if (method === 'maker.discovery.helper') return { definition: { fields: [{}] }, dllPath: 'C:\\helper.dll', control: {} };
    throw new Error(method);
  });
  const root = render('discovery');
  [...root.querySelectorAll('button')].find(button => button.textContent === 'Discover').click(); await settle();
  assert.equal(root.querySelectorAll('script').length, 0, 'metadata names remain text');
  const checkbox = root.querySelector('input[type=checkbox]'); checkbox.click();
  [...root.querySelectorAll('button')].find(button => button.textContent === 'Create selected helper').click(); await settle();
  const request = requests.find(item => item.method === 'maker.discovery.helper');
  assert.equal(request.parameters.projectId, 'project-a'); assert.equal(request.parameters.snapshotId, 'snapshot-a');
  assert.deepEqual([...request.parameters.candidateIds], ['value-a']);
  dom.window.close();
});

test('cancel stays available while recovery is running and stale results do not populate a switched project', async () => {
  let resolve, cancelled = false;
  const { dom, ctx, render } = renderer((method) => {
    if (method === 'maker.recovery.openManaged') return new Promise(complete => { resolve = complete; });
    if (method === 'maker.recovery.cancel') { cancelled = true; return Promise.resolve({ success: true }); }
    return Promise.resolve({ items: [], total: 0, offset: 0 });
  });
  const root = render('recovery');
  [...root.querySelectorAll('button')].find(button => button.textContent === 'Open').click(); await settle();
  const cancel = [...root.querySelectorAll('button')].find(button => button.textContent === 'Cancel operation');
  assert.equal(cancel.disabled, false); cancel.click(); await settle(); assert.equal(cancelled, true);
  ctx.project = () => ({ id: 'another-project' });
  resolve({ snapshotId: 'old', module: 'OldModule.dll', types: 5, warnings: [] }); await settle();
  assert.doesNotMatch(root.textContent, /OldModule\.dll/);
  dom.window.close();
});

test('inserting a method prepares a fresh managed project once and preserves the control list', { skip: !available, timeout: 120000 }, async t => {
  const { request, directory, target, nativeTarget } = startMaker(t);
  const game = path.join(directory, 'game'), managed = path.join(game, 'NetworkTest_Data', 'Managed');
  fs.mkdirSync(managed, { recursive: true });
  const exe = path.join(game, 'NetworkTest.exe');
  fs.copyFileSync(nativeTarget, exe);
  fs.copyFileSync(target, path.join(managed, path.basename(target)));
  const profile = await request('maker.createProject', { displayName: 'Network binding fixture', executablePath: exe });
  const projectId = profile.id;
  const page = await request('maker.discovery.networkMethods', { projectId, query: 'ManagedFixtureState Initialize' });
  const method = page.methods.find(m => m.name === 'Initialize');
  assert.ok(method, page.message);
  const { system, owner, name, signature, source } = method;
  const bind = code => request('maker.discovery.networkBinding', { projectId, system, owner, name, signature, source, code });
  const first = await bind('');
  assert.equal(first.kind, 'helper', first.message);
  assert.equal(first.projectFilesChanged, true);
  const code = first.reference + '\n' + first.callTarget + '();';
  assert.equal((await request('maker.compile', { projectId, code })).success, true);
  const second = await bind(code);
  assert.equal(second.projectFilesChanged, false);
  assert.equal(second.reference, null);
  const updated = (await request('maker.library', {})).profiles.find(p => p.id === projectId);
  assert.deepEqual(updated.controls, profile.controls);
  assert.ok(updated.files.some(f => f.includeInNextBuild && f.relativePath.endsWith('.runtime.json')));

  fs.renameSync(path.join(managed, path.basename(target)), path.join(managed, 'UpdatedFixture.dll'));
  const revised = await request('maker.discovery.networkMethods', { projectId, query: 'ManagedFixtureState Initialize', refresh: true });
  const moved = revised.methods.find(m => m.name === 'Initialize' && m.source.includes('UpdatedFixture.dll'));
  assert.ok(moved, revised.message);
  const rebind = code => request('maker.discovery.networkBinding', { projectId, system: moved.system, owner: moved.owner,
    name: moved.name, signature: moved.signature, source: moved.source, code });
  const original = await rebind(code);
  assert.equal(original.kind, 'reference');
  assert.equal(original.projectFilesChanged, false);
  const regenerated = await rebind('');
  assert.equal(regenerated.kind, 'helper', regenerated.message);
  assert.equal(regenerated.projectFilesChanged, true);
  assert.notEqual(regenerated.artifactId, first.artifactId);
  const refreshed = (await request('maker.library', {})).profiles.find(p => p.id === projectId);
  assert.deepEqual(refreshed.controls, profile.controls);
  assert.ok(refreshed.files.some(f => f.sha256.toLowerCase() === first.artifactId.toLowerCase()));
});

test('MakerHost discovery and recovery use real metadata, preserve helper output, and reject stale snapshots', { skip: !available, timeout: 120000 }, async t => {
  const { request, directory, target, nativeTarget } = startMaker(t);
  const profile = await request('maker.createProject', { displayName: 'Offline discovery fixture', executablePath: target });
  const projectId = profile.id;
  const scan = await request('maker.discovery.scan', { projectId });
  assert.ok(scan.types > 0); assert.ok(scan.values > 0); assert.ok(scan.assemblies.some(assembly => assembly.module === 'TrainerStudio.MemoryFixture.dll'));
  const fixtureTypes = await request('maker.discovery.search', { projectId, snapshotId: scan.snapshotId, category: 'types', query: 'ManagedFixtureState' });
  const methods = await request('maker.discovery.members', { projectId, snapshotId: scan.snapshotId, category: 'methods', index: fixtureTypes.items[0].index, query: 'static System.Void ReorderInventory' });
  assert.deepEqual(methods.items, ['static System.Void ReorderInventory()']);
  const crossType = await request('maker.discovery.search', { projectId, snapshotId: scan.snapshotId, category: 'methods', query: 'ManagedFixtureState ReorderInventory' });
  assert.equal(crossType.total, 1);
  assert.equal(crossType.items[0].index, fixtureTypes.items[0].index);
  assert.equal(crossType.items[0].signature, methods.items[0]);
  const values = await request('maker.discovery.search', { projectId, snapshotId: scan.snapshotId, category: 'values', query: 'Money' });
  assert.ok(values.items.length > 0);
  await assert.rejects(request('maker.discovery.read', { projectId, snapshotId: scan.snapshotId, candidateId: values.items[0].id }), /Attach this project's game/);
  const helper = await request('maker.discovery.helper', { projectId, snapshotId: scan.snapshotId, candidateIds: [values.items[0].id], className: 'FixtureValues' });
  assert.ok(fs.existsSync(helper.dllPath)); assert.match(helper.control.script, /FixtureValues/);
  const library = await request('maker.library'); assert.equal(library.profiles[0].helpers.length, 1);
  const managed = await request('maker.recovery.openManaged', { projectId, path: target });
  await assert.rejects(request('maker.discovery.search', { projectId, snapshotId: scan.snapshotId }), /catalog changed/);
  const types = await request('maker.recovery.managedTypes', { projectId, snapshotId: managed.snapshotId, query: 'ManagedFixtureState' });
  assert.ok(types.items.length);
  const type = types.items[0];
  const across = await request('maker.recovery.managedMethods', { projectId, snapshotId: managed.snapshotId, category: 'allMethods', query: 'ManagedFixtureState ReorderInventory' });
  assert.equal(across.total, 1);
  assert.equal(across.items[0].fullName, type.fullName);
  const qualified = await request('maker.recovery.managedMethods', { projectId, snapshotId: managed.snapshotId, category: 'allMethods', query: type.fullName + '.ReorderInventory' });
  assert.deepEqual(qualified.items, across.items);
  const overload = await request('maker.recovery.managedMethods', { projectId, snapshotId: managed.snapshotId, category: 'allMethods', query: 'WaitForDebugEvent(' });
  const waitMethod = overload.items.find(method => method.displayName.startsWith('WaitForDebugEvent('));
  assert.ok(waitMethod);
  const pastedSignature = await request('maker.recovery.managedMethods', { projectId, snapshotId: managed.snapshotId, category: 'allMethods', query: waitMethod.fullName + '.' + waitMethod.displayName });
  assert.ok(pastedSignature.items.some(method => method.metadataToken === waitMethod.metadataToken));
  const il = await request('maker.recovery.document', { projectId, snapshotId: managed.snapshotId, metadataToken: across.items[0].metadataToken, language: 'IL' });
  assert.equal(il.memberName, 'ReorderInventory');
  assert.match(il.text, /\.method/);
  const recovered = await request('maker.recovery.document', { projectId, snapshotId: managed.snapshotId, metadataToken: type.metadataToken, language: 'CSharp' });
  assert.match(recovered.text, /ManagedFixtureState/);
  const destination = path.join(directory, 'Recovered.cs');
  await request('maker.recovery.export', { projectId, snapshotId: managed.snapshotId, path: destination, documentId: recovered.documentId });
  assert.equal(fs.readFileSync(destination, 'utf8'), recovered.text);
  await assert.rejects(request('maker.recovery.export', { projectId, snapshotId: managed.snapshotId, path: path.join(directory, 'Rejected.exe'), documentId: recovered.documentId }), /Export recovered documents/);
  await assert.rejects(request('maker.recovery.export', { projectId, snapshotId: managed.snapshotId, path: destination }), /document changed/);
  if (fs.existsSync(nativeTarget)) {
    const native = await request('maker.recovery.openNative', { projectId, path: nativeTarget });
    assert.ok(native.sections > 0);
    const hexRva = '0x' + native.entryPointRva.toString(16).padStart(8, '0');
    const byAddress = await request('maker.recovery.nativeItems', { projectId, snapshotId: native.snapshotId, category: 'functions', query: hexRva });
    assert.ok(byAddress.items.some(row => row.rva === native.entryPointRva));
    const assembly = await request('maker.recovery.disassemble', { projectId, snapshotId: native.snapshotId, rva: '0x' + native.entryPointRva.toString(16), byteCount: 64 });
    assert.match(assembly.text, /Native x86\/x64 assembly/);
    await assert.rejects(request('maker.recovery.nativeDraft', { projectId, snapshotId: native.snapshotId, rva: '0x' + native.entryPointRva.toString(16) }), /data section/);
  }
});
