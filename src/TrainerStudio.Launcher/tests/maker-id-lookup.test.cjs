'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const source = fs.readFileSync(path.join(__dirname, '../maker/tools-discovery.js'), 'utf8');
const tick = () => new Promise(resolve => setTimeout(resolve, 10));
const coin = { value: '71', name: 'CopperCoin', displayName: 'Copper Coin', typeName: 'Terraria.ID.ItemID', module: 'Terraria.exe', isEnum: false };
function setup(t, rpc, tool = 'ids', executablePath = 'C:/fixture.exe') {
  const dom = new JSDOM('<!doctype html><body></body>', { runScripts: 'outside-only' });
  t.after(() => dom.window.close());
  const w = dom.window, calls = [], copied = [];
  let projectId = 'project-a';
  const ctx = {
    project: () => ({ id: projectId, executablePath }), api: { copyText: async value => copied.push(value) },
    call: async (method, parameters) => { calls.push({ method, parameters }); return rpc(method, parameters); },
    el(tag, props = {}, ...children) {
      const element = w.document.createElement(tag);
      for (const [key, value] of Object.entries(props)) {
        if (key === 'class') element.className = value;
        else if (key.startsWith('on')) element.addEventListener(key.slice(2), value);
        else element[key] = value;
      }
      for (const child of children) if (child != null) element.append(child instanceof w.Node ? child : String(child));
      return element;
    }
  };
  w.eval(source);
  const selected = w.makerTools.find(item => item.id === tool);
  const root = (selected.forProject?.(ctx.project()) || selected).render(ctx); w.document.body.append(root);
  return { w, root, ctx, calls, copied, switchProject: id => { projectId = id; },
    button: text => [...root.querySelectorAll('button')].find(item => item.textContent === text),
    input: label => [...root.querySelectorAll('label')].find(item => item.firstChild.textContent === label)?.querySelector('input,select') };
}

const armaExe = 'B:/SteamLibrary/Arma Reforger/ArmaReforgerSteam.exe';
const rifle = { kind: 'item', name: 'Rifle_M16A2.et', value: 'ABCDEF0123456789', path: 'Prefabs/Weapons/Rifle_M16A2.et', source: 'ArmaReforger', detail: '{ABCDEF0123456789}Prefabs/Weapons/Rifle_M16A2.et' };
const players = { kind: 'playerArray', name: 'GetPlayers', value: 'PlayerManager.GetPlayers', path: 'PlayerManager', source: 'ArmaReforgerSteam.exe', detail: 'GetPlayers(out array<int> players)' };
const gameDataPage = (items, offset = 0, total = items.length) => ({ snapshotId: 'retail-index', offset, total, items,
  counts: { items: 101, players: 3, resources: 104, bindings: 200, types: 4 }, warnings: [] });

test('Arma data opens directly, pages by snapshot and copies resource IDs, references and player definitions', async t => {
  const s = setup(t, async (method, data) => {
    assert.equal(method, 'maker.discovery.gameData');
    return data.category === 'players' ? gameDataPage([players]) : gameDataPage([rifle], data.offset, 102);
  }, 'ids', armaExe);
  await tick();
  assert.deepEqual({ ...s.calls[0].parameters }, { projectId: 'project-a', query: '', category: 'all', offset: 0 });
  assert.match(s.root.textContent, /Rifle_M16A2\.et/);
  assert.equal(s.button('Previous').disabled, true);
  s.button('Copy ID').click(); s.button('Copy reference').click(); await tick();
  assert.deepEqual(s.copied, [rifle.value, rifle.detail]);
  s.button('Next').click(); await tick();
  assert.equal(s.calls.at(-1).parameters.offset, 100); assert.equal(s.calls.at(-1).parameters.snapshotId, 'retail-index');
  assert.equal(s.button('Next').disabled, true);
  s.root.querySelector('[data-category="players"]').click(); await tick();
  assert.equal(s.calls.at(-1).parameters.category, 'players'); assert.equal(s.calls.at(-1).parameters.offset, 0);
  assert.match(s.root.textContent, /Player array definition/); assert.match(s.root.textContent, /GetPlayers\(out array<int>/);
  assert.equal(s.root.querySelector('int'), null); assert.equal(s.button('Copy ID'), undefined);
  s.button('Copy symbol').click(); await tick(); assert.equal(s.copied.at(-1), players.value);
});

test('typing during Arma indexing shares one scan, rejects stale pages and ignores another project', async t => {
  let finishIndex;
  const waiting = new Map();
  const s = setup(t, async (_method, data) => {
    if (!data.snapshotId) return new Promise(resolve => { finishIndex = resolve; });
    return new Promise(resolve => waiting.set(data.query, resolve));
  }, 'ids', armaExe);
  const input = s.root.querySelector('[type=search]');
  const enter = text => { input.value = text; input.dispatchEvent(new s.w.KeyboardEvent('keydown', { key: 'Enter' })); };
  enter('old'); enter('rifle');
  assert.equal(s.calls.length, 1); assert.equal(s.button('Reindex files').disabled, true);
  finishIndex(gameDataPage([])); await tick();
  assert.equal(s.calls.length, 2); assert.equal(s.calls.at(-1).parameters.query, 'rifle');
  input.value = 'newer'; input.dispatchEvent(new s.w.Event('input'));
  waiting.get('rifle')(gameDataPage([rifle])); await new Promise(resolve => setTimeout(resolve, 240));
  assert.equal(s.calls.at(-1).parameters.query, 'newer'); assert.doesNotMatch(s.root.textContent, /Rifle_M16A2/);
  waiting.get('newer')({ ...gameDataPage([]), warnings: ['Skipped package'] }); await tick();
  assert.match(s.root.textContent, /No results/); assert.match(s.root.textContent, /Skipped package/);
  enter('elsewhere'); await tick(); s.switchProject('project-b');
  waiting.get('elsewhere')(gameDataPage([players])); await tick();
  assert.doesNotMatch(s.root.textContent, /PlayerManager\.GetPlayers/);
});

test('Arma index errors are shown and reindexing starts a fresh snapshot', async t => {
  let attempts = 0;
  const s = setup(t, async (_method, data) => {
    assert.equal(data.snapshotId, undefined);
    if (!attempts++) throw new Error('Missing resource catalogue.');
    return gameDataPage([rifle]);
  }, 'ids', armaExe);
  await tick();
  assert.match(s.root.textContent, /Missing resource catalogue/);
  s.button('Reindex files').click(); await tick();
  assert.equal(attempts, 2); assert.match(s.root.textContent, /Rifle_M16A2/);
});

test('ID lookup searches offline metadata, pages with its snapshot and copies raw IDs or symbols', async t => {
  const s = setup(t, async (method, data) => {
    assert.equal(method, 'maker.discovery.ids');
    return { snapshotId: 'snapshot-a', offset: data.offset, total: 101, items: [coin], warnings: [], truncated: false };
  });
  await tick();
  assert.deepEqual({ ...s.calls[0].parameters }, { projectId: 'project-a', snapshotId: null, query: '', offset: 0 });
  assert.match(s.root.textContent, /Copper Coin/); assert.match(s.root.textContent, /Terraria.ID.ItemID/);
  s.input('Number, name or category').value = 'ItemID 71';
  s.button('Search').click(); await tick();
  assert.equal(s.calls.at(-1).parameters.query, 'ItemID 71');
  assert.equal(s.calls.at(-1).parameters.snapshotId, 'snapshot-a');
  s.button('Next').click(); await tick(); assert.equal(s.calls.at(-1).parameters.offset, 100);
  s.button('Previous').click(); await tick(); assert.equal(s.calls.at(-1).parameters.offset, 0);
  s.button('Copy ID').click(); await tick(); s.button('Copy symbol').click(); await tick();
  assert.deepEqual(s.copied, ['71', 'Terraria.ID.ItemID.CopperCoin']);
  assert.equal(s.calls.some(call => /attach|read|collection/.test(call.method)), false);
});

test('lookup explains unknown IDs and partial catalogs and renders metadata as text', async t => {
  let empty = false;
  const s = setup(t, async () => ({ snapshotId: 'snapshot-a', offset: 0, total: empty ? 0 : 1,
    items: empty ? [] : [{ ...coin, displayName: '<img src=x onerror=alert(1)>' }], warnings: ['Skipped unsupported assembly'], truncated: true }));
  await tick();
  assert.match(s.root.textContent, /Partial catalog/); assert.match(s.root.textContent, /Skipped unsupported assembly/);
  assert.equal(s.root.querySelector('img'), null);
  assert.match(s.root.textContent, /<img src=x onerror=alert\(1\)>/);
  empty = true; s.input('Number, name or category').value = '99999';
  s.input('Number, name or category').dispatchEvent(new s.w.KeyboardEvent('keydown', { key: 'Enter' })); await tick();
  assert.match(s.root.textContent, /No matching numeric IDs/);
  assert.match(s.root.textContent, /Runtime and modded IDs/);
  assert.equal(s.button('Copy ID'), undefined);
});

test('lookup rejects stale selections, reloads a new catalog and ignores results after switching projects', async t => {
  let stale = false, finish;
  const s = setup(t, async (method, data) => {
    if (method === 'maker.discovery.scan') { stale = false; return { snapshotId: 'snapshot-b' }; }
    if (stale) throw new Error('The inspection catalog changed. Refresh this view before using its selection.');
    if (data.query === 'pending') return new Promise(resolve => { finish = resolve; });
    return { snapshotId: data.snapshotId || 'snapshot-a', offset: 0, total: 1, items: [coin] };
  });
  await tick(); stale = true; s.button('Search').click(); await tick();
  assert.match(s.root.querySelector('[role=status]').textContent, /catalog changed/);
  assert.equal(s.button('Copy ID'), undefined);
  s.button('Reload catalog').click(); await tick();
  assert.equal(s.calls.at(-1).parameters.snapshotId, 'snapshot-b');
  assert.match(s.root.textContent, /Copper Coin/);
  s.input('Number, name or category').value = 'pending'; s.button('Search').click(); await tick();
  s.switchProject('project-b'); finish({ snapshotId: 'wrong-project', offset: 0, total: 1, items: [{ ...coin, displayName: 'Wrong project' }] }); await tick();
  assert.doesNotMatch(s.root.textContent, /Wrong project/);
  assert.match(s.root.querySelector('[role=status]').textContent, /Selection changed/);
});

test('inventory meanings supplement raw values and binding retains the exact raw key', async t => {
  const s = setup(t, async (method, data) => {
    if (method === 'maker.discovery.scan') return { snapshotId: 'snapshot-a', assemblies: [], types: 1, values: 0, collections: 1 };
    if (method === 'maker.discovery.search') return { snapshotId: 'snapshot-a', offset: 0, total: data.category === 'collections' ? 1 : 0,
      items: data.category === 'collections' ? [{ index: 0, displayPath: 'Player.inventory[].type', valueKind: 'Int32', keys: [{ field: { name: 'type' } }] }] : [] };
    if (method === 'maker.discovery.collection' && data.fieldOffset === 0) return { count: 2, offset: 0, runtimeType: 'Terraria.Item',
      items: [{ name: 'type', declaringType: 'Terraria.Item', fieldType: 'System.Int32', value: '71', meaning: 'Copper Coin' },
        { name: 'Mode', declaringType: 'Terraria.Item', fieldType: 'Game.Mode', enumModule: 'Shared.dll', value: '1', meaning: 'External' }] };
    if (method === 'maker.discovery.collection') return { count: 1, offset: 0, sessionId: 'session-a', items: [{ index: 0, value: '71', keyValue: '71', runtimeType: 'Terraria.Item', valueMeaning: 'Copper Coin', keyMeaning: 'Copper Coin' }] };
    if (method === 'maker.discovery.bindCollection') return { candidate: { id: 'candidate-a', displayPath: 'Player.inventory[0].type' }, value: { value: '71', meaning: 'Copper Coin' } };
    throw new Error(method);
  }, 'discovery');
  s.button('Discover').click(); await tick();
  s.input('Browse').value = 'collections'; s.input('Browse').dispatchEvent(new s.w.Event('change')); await tick();
  s.button('Browse').click(); await tick(); s.button('Browse items').click(); await tick();
  assert.match(s.root.textContent, /71 — Copper Coin/);
  s.button('Inspect fields').click(); await tick();
  assert.equal(s.calls.at(-1).parameters.expectedKey, '71'); assert.equal(s.calls.at(-1).parameters.expectedSessionId, 'session-a');
  assert.match(s.root.textContent, /System.Int32/); assert.match(s.root.textContent, /1–2 of 2 fields/);
  assert.match(s.root.textContent, /Game\.Mode · Shared\.dll/); assert.match(s.root.textContent, /1 — External/);
  s.button('Add value').click(); await tick();
  assert.equal(s.calls.at(-1).parameters.expectedKey, '71');
  assert.equal(s.calls.at(-1).parameters.expectedSessionId, 'session-a');
  assert.match(s.root.querySelector('[role=status]').textContent, /71 — Copper Coin/);
});

test('object-only collections expose their readable fields without offering scalar binding', async t => {
  const s = setup(t, async (method, data) => {
    if (method === 'maker.discovery.scan') return { snapshotId: 'catalog', assemblies: [], types: 1, values: 0, collections: 1 };
    if (method === 'maker.discovery.search') return { snapshotId: 'catalog', offset: 0, total: data.category === 'collections' ? 1 : 0,
      items: data.category === 'collections' ? [{ index: 0, displayPath: 'Globals.Journal[choose item]', objectsOnly: true, keys: [] }] : [] };
    if (method === 'maker.discovery.collection' && data.fieldOffset === 0) return { count: 1, offset: 0, runtimeType: 'Entry',
      items: [{ name: 'Description', declaringType: 'Entry', fieldType: 'System.String', value: '"Read the map"' }] };
    if (method === 'maker.discovery.collection') return { count: 1, offset: 0, sessionId: 's', items: [{ index: 0, runtimeType: 'Entry', value: null }] };
    throw new Error(method);
  }, 'discovery');
  s.button('Discover').click(); await tick();
  s.input('Browse').value = 'collections'; s.input('Browse').dispatchEvent(new s.w.Event('change')); await tick();
  assert.match(s.root.textContent, /Object fields/);
  s.button('Browse').click(); await tick(); s.button('Browse items').click(); await tick();
  assert.equal(s.button('Add value'), undefined);
  s.button('Inspect fields').click(); await tick();
  assert.match(s.root.textContent, /Read the map/);
  assert.ok(!s.calls.some(call => call.method === 'maker.discovery.bindCollection'));
});

test('cached inventory selections keep their own catalog after another tool refreshes it', async t => {
  const s = setup(t, async (method, data) => {
    if (method === 'maker.discovery.scan') return { snapshotId: 'original', assemblies: [], types: 1, values: 0, collections: 1 };
    if (method === 'maker.discovery.search') return { snapshotId: 'original', offset: 0, total: data.category === 'collections' ? 1 : 0,
      items: data.category === 'collections' ? [{ index: 0, displayPath: 'Items[].Value', keys: [] }] : [] };
    if (method === 'maker.discovery.ids') return { snapshotId: 'newer', offset: 0, total: 0, items: [] };
    if (method === 'maker.discovery.collection') throw new Error('Catalog changed; refresh the selection.');
  }, 'discovery');
  s.button('Discover').click(); await tick();
  s.input('Browse').value = 'collections'; s.input('Browse').dispatchEvent(new s.w.Event('change')); await tick();
  s.button('Browse').click(); await tick();
  s.root.remove();
  const ids = s.w.makerTools.find(tool => tool.id === 'ids').render(s.ctx);
  s.w.document.body.append(ids); await tick();
  ids.remove(); s.w.document.body.append(s.root);
  s.button('Browse items').click(); await tick();
  assert.equal(s.calls.at(-1).parameters.snapshotId, 'original');
  assert.match(s.root.querySelector('[role=status]').textContent, /Catalog changed/);
});
