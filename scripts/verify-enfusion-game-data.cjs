'use strict';
// Smoke the installed Reforger 1.9 data through the same project-scoped RPC as the Maker buttons.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');

function option(flag) {
  const index = process.argv.indexOf('--' + flag);
  const value = index < 0 ? '' : process.argv[index + 1];
  assert.ok(path.isAbsolute(value), 'Supply an absolute --' + flag + ' path.');
  return path.resolve(value);
}

async function main() {
  const host = option('host'), game = option('game'), output = option('output');
  const rustRuntime = process.argv.includes('--rust-runtime') ? option('rust-runtime') : null;
  fs.mkdirSync(output, { recursive: true });
  const data = fs.mkdtempSync(path.join(output, 'library-'));
  const before = process.env.TRAINER_STUDIO_DATA_ROOT;
  process.env.TRAINER_STUDIO_DATA_ROOT = data;
  let bridge;
  try { bridge = new WorkerBridge(host, { requestTimeout: 120000, args: rustRuntime ? ['--runtime', rustRuntime] : [] }); }
  finally { if (before === undefined) delete process.env.TRAINER_STUDIO_DATA_ROOT; else process.env.TRAINER_STUDIO_DATA_ROOT = before; }
  try {
    const project = await bridge.request('maker.createProject', { displayName: 'Arma Reforger', executablePath: game });
    const search = (params = {}) => bridge.request('maker.discovery.gameData', { projectId: project.id, ...params });
    const start = performance.now();
    const catalog = await search();
    const elapsedMs = Math.round(performance.now() - start);
    const snapshotId = catalog.snapshotId;
    assert.ok(snapshotId);
    assert.deepEqual(catalog.warnings, []);
    assert.equal(catalog.total, Object.values(catalog.counts).reduce((a, b) => a + b, 0));
    assert.equal(catalog.items.length, 100);
    const second = await search({ snapshotId, offset: 100 });
    assert.equal(second.snapshotId, snapshotId);
    assert.equal(second.offset, 100);
    const find = (category, query) => search({ snapshotId, category, query });
    const checks = [
      ['M16-A2', '3E413771E1834D2F', 'Prefabs/Weapons/Rifles/M16/Rifle_M16A2.et'],
      ['AK-74', 'FA5C25BF66A53DCF', 'Prefabs/Weapons/Rifles/AK74/Rifle_AK74.et'],
      ['FieldDressing_US_01', 'A81F501D3EF6F38E', 'Prefabs/Items/Medicine/FieldDressing_01/FieldDressing_US_01.et'],
    ];
    for (const [name, guid, asset] of checks) {
      const canonical = '{' + guid + '}' + asset;
      for (const term of [name, guid.toLowerCase(), canonical]) {
        const page = await find('items', term);
        assert.ok(page.items.some(r => r.kind === 'item' && r.path === asset && r.value === guid &&
          r.detail === canonical && r.source === 'data'), 'Missing installed item for ' + term);
      }
    }
    const players = await find('players', 'player arrays');
    assert.equal(players.total, 3);
    assert.deepEqual(players.items.map(r => r.value).sort(),
      ['PlayerManager.GetAllPlayers', 'PlayerManager.GetDisconnectedPlayers', 'PlayerManager.GetPlayers']);
    for (const row of players.items) assert.ok(row.kind === 'playerArray' && row.detail.includes('array<int>') && row.source === 'ArmaReforgerSteam.exe');
    assert.ok((await find('types','PlayerManager')).items.some(r => r.name === 'PlayerManager'));
    assert.ok((await find('bindings','PlayerController.GetPlayerId')).items.some(r => r.value === 'PlayerController.GetPlayerId'));
    assert.ok((await find('resources','')).total > 0);
    assert.equal((await find('all','ZZZ_no_such_arma_resource_9802')).total, 0);
    const refreshed = await search();
    assert.notEqual(refreshed.snapshotId, snapshotId);
    await assert.rejects(search({ snapshotId }), /snapshot|catalog changed/i);
    const status = await bridge.request('maker.status', {});
    assert.ok(!status.target && !status.memory?.attached);
    const report = {success: true, host, game, elapsedMs, counts: catalog.counts, total: catalog.total, rosterDefinitions: players.items,
      testedResources: checks.map(([, guid, asset]) => '{' + guid + '}' + asset), cachedPaging: true, staleSnapshotRejected: true, offline: true};
    fs.writeFileSync(path.join(output, 'verification.json'), JSON.stringify(report, null, 2) + '\n');
    console.log(JSON.stringify(report));
  } finally { await bridge.close(); }
}
main().catch(error => { console.error(error.stack); process.exitCode = 1; });
