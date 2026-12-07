'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { parseArgs } = require('node:util');
const { setTimeout: delay } = require('node:timers/promises');
const { WorkerBridge } = require('../../../src/TrainerStudio.Launcher/bridge.cjs');
const { until, withWorld } = require('./loopback.cjs');

const repo = path.resolve(__dirname, '../../..');
const trainerId = '06ca4527-42c9-4cfd-b332-3daddd7a3868';
const readJson = file => JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, ''));

function stagePublication(source, root, target) {
  const document = readJson(source), profile = document.profile;
  assert.equal(profile.id, trainerId, 'Select the published Terraria trainer');
  const library = path.join(root, 'test-library');
  const destination = path.join(library, 'published', trainerId);
  fs.mkdirSync(destination, { recursive: true });
  for (const file of profile.files) {
    const relative = path.relative(path.dirname(source), file.storedPath);
    assert.ok(!relative.startsWith('..' + path.sep) && !path.isAbsolute(relative), 'Asset is outside the publication');
    const copy = path.join(destination, relative);
    fs.mkdirSync(path.dirname(copy), { recursive: true });
    fs.copyFileSync(file.storedPath, copy);
    file.storedPath = copy;
  }
  if (profile.iconPath) {
    const copy = path.join(destination, path.basename(profile.iconPath));
    fs.copyFileSync(profile.iconPath, copy);
    profile.iconPath = copy;
  }
  profile.executablePath = profile.launchExecutablePath = target;
  profile.workingDirectory = path.dirname(target);
  fs.writeFileSync(path.join(destination, 'trainer.json'), JSON.stringify(document));
  return library;
}

async function checks(fixture, publication, launcher) {
  const { root, pid, target, probe } = fixture;
  const old = process.env.TRAINER_STUDIO_DATA_ROOT;
  let bridge;
  try {
    process.env.TRAINER_STUDIO_DATA_ROOT = stagePublication(publication, root, target);
    bridge = new WorkerBridge(launcher, { requestTimeout: 120000 });
  } finally {
    if (old === undefined) delete process.env.TRAINER_STUDIO_DATA_ROOT;
    else process.env.TRAINER_STUDIO_DATA_ROOT = old;
  }
  const events = [], results = [];
  bridge.on('event', event => { if (event.name === 'launcher.scriptRun') events.push(event.data); });
  function record(name, evidence) {
    results.push({ name, evidence });
    console.log('PASS', name, JSON.stringify(evidence));
  }
  try {
    const detail = await bridge.request('launcher.open', { id: trainerId });
    assert.ok(detail.buildMatches, 'The publication requires another game build');
    const client = detail.matches.find(m => m.processId === pid && path.resolve(m.executablePath) === target);
    assert.ok(client, 'Launcher did not find the owned client');
    await bridge.request('launcher.attach', { id: trainerId, processId: pid, startTimeUtcTicks: client.startTimeUtcTicks });

    const exercised = new Set();
    async function activate(name, enabled, expect = 'completed', inputs = {}) {
      const control = detail.controls.find(c => c.name === name);
      assert.ok(control, 'Missing published control ' + name);
      const start = events.length;
      await bridge.request('launcher.activate', { id: trainerId, controlId: control.id, enabled, inputs });
      const done = await until(() => events.slice(start).find(e => e.controlId === control.id && e.status.running === false),
        name + ' did not finish', 1000 * (control.timeoutSeconds || 60) + 15000);
      assert.equal(done.status.state, expect, name + ' ' + (done.status.error || ''));
      exercised.add(name);
      await delay(200);
      return done.status;
    }

    if (fixture.singlePlayer) {
      const before = await probe('client', 'sample');
      assert.equal(before.mode, 0);
      await activate('Skip to next dawn/dusk');
      const after = await until(async () => {
        const p = await probe('client', 'sample');
        return p.day !== before.day && p;
      }, 'Terraria did not advance to the next time phase');
      record('Skip to next dawn/dusk in single-player', { wasDaytime: before.day, daytime: after.day, time: after.time });
      await bridge.request('launcher.detach');
      return results;
    }

    async function mine(distance) {
      const p = await probe('client', 'sample');
      const x = Math.floor(p.x / 16) + distance, y = Math.floor(p.y / 16) - 1;
      await probe('server', 'seed', x, y);
      await until(async () => (await probe('client', 'tile', x, y)).present, 'The fixture dirt block did not reach the client');
      const clientResult = await probe('client', 'mine', x, y);
      await until(async () => (await probe('server', 'tile', x, y)).present === clientResult.after,
        'The server disagrees with the client about the mined block');
      return clientResult;
    }

    await activate('Inspect player');
    const local = await probe('client', 'sample'), remote = await probe('server', 'sample');
    assert.equal(local.mode, 1);
    assert.equal(remote.mode, 2);
    assert.equal(local.name, remote.name);
    assert.equal(local.whoAmI, remote.whoAmI);
    record('Inspect player on a joined connection', { slot: local.whoAmI, serverConnection: remote.connected });

    const injured = await probe('client', 'drain');
    assert.ok(injured.life < injured.lifeMax && injured.mana < injured.manaMax);
    await activate('Refill health and mana');
    const refill = await until(async () => {
      const p = await probe('server', 'sample');
      return p.life === p.lifeMax && p.mana === p.manaMax && p;
    }, 'The dedicated server did not receive both refills');
    record('Refill health and mana', { serverLife: refill.life, serverMana: refill.mana });

    for (const [name, cmd, check] of [
      ['God mode', 'damage', value => value.lost === 0],
      ['Ninja dash', 'dash', value => Math.abs(value.speed) > 1],
      ['Infinite flight', 'flight', value => value.wingTime > value.wingTimeMax]
    ]) {
      const off = await probe('client', cmd);
      assert.equal(check(off), false, name + ' was active at baseline');
      await activate(name, true);
      const on = await probe('client', cmd);
      assert.equal(check(on), true, name + ' did not affect the native player action');
      await activate(name, false);
      const cleared = await probe('client', cmd);
      assert.equal(check(cleared), false, name + ' did not turn off');
      record(name, { off, on, cleared });
    }

    const far = await mine(8);
    assert.equal(far.inRange, false, 'Unexpected normal reach');
    await activate('Range ext', true);
    const reached = await mine(8);
    assert.ok(reached.inRange && !reached.after);
    await activate('Range ext', false);
    assert.equal((await mine(8)).inRange, false);
    record('Range ext', { before: far, on: reached, serverConfirmed: true });

    const normal = await mine(2);
    assert.ok(normal.inRange && !normal.after && normal.delay > 0, 'Normal pick did not break the block');
    await activate('Mining boost', true);
    const fast = await mine(2);
    assert.ok(fast.inRange && !fast.after && fast.delay < normal.delay, 'Mining delay did not decrease');
    await activate('Mining boost', false);
    assert.equal((await mine(2)).delay, normal.delay);
    record('Mining boost', { normalDelay: normal.delay, boostedDelay: fast.delay, serverConfirmed: true });

    for (const [name, key] of [['Heal to full', 'life'], ['Refill mana', 'mana']]) {
      const depleted = await probe('client', 'drain');
      assert.ok(depleted[key] < depleted[key + 'Max']);
      await activate(name);
      const full = await until(async () => {
        const p = await probe('server', 'sample');
        return p[key] === p[key + 'Max'] && p[key];
      }, name + ' did not reach the server');
      record(name, { before: depleted[key], server: full });
    }

    // Pass non-default values through Launcher, then read the resulting values on both peers.
    for (const [name, key, inputs, increment] of [
      ['Add max life', 'baseLife', { amount: '10' }, 10],
      ['mana add', 'baseMana', { amount: '10' }, 10],
      ['item giver', 'stars', { ID: '75', amount: '7' }, 7],
      ['Gold coins', 'copper', { gold_coins: '3' }, 30000]
    ]) {
      const before = (await probe('client', 'sample'))[key];
      await activate(name, undefined, 'completed', inputs);
      const expected = before + increment;
      for (const peer of ['client', 'server'])
        await until(async () => (await probe(peer, 'sample'))[key] === expected, name + ' did not reach ' + peer);
      record(name, { before, clientAndServer: expected });
    }

    await activate('Buff giver', undefined, 'completed', { buff_id: '104', duration_seconds: '45' });
    await until(async () => (await probe('client', 'sample')).miningBuff && (await probe('server', 'sample')).miningBuff,
      'The Mining buff did not reach the joined client and server');
    record('Buff giver', { miningBuff: true, serverConfirmed: true });

    await probe('client', 'remove-wings');
    for (const [name, command, check] of [
      ['inf jump', 'jump', value => value.velocity < 0],
      ['Movement boost', 'abilities', value => value.moveSpeed >= 2 && value.jumpSpeedBoost >= 5 && value.noFallDmg],
      ['Water and lava exploration', 'abilities', value => value.waterWalk && value.gills && value.lavaImmune && value.fireWalk],
      ['Gravity flip', 'abilities', value => value.gravControl],
      ['Loot magnet', 'abilities', value => value.itemReach > 100 && value.coinReach > value.itemReach]
    ]) {
      const off = await probe('client', command);
      assert.equal(check(off), false, name + ' was active at baseline');
      await activate(name, true);
      const on = await probe('client', command);
      assert.ok(check(on), name + ' did not take effect');
      await activate(name, false);
      const cleared = await probe('client', command);
      assert.equal(check(cleared), false, name + ' did not turn off');
      record(name, { off, on, cleared });
    }

    const oldSlot = (await probe('client', 'sample')).loadout;
    const newSlot = oldSlot % 3 + 1;
    await activate('Switch equipment loadout', undefined, 'completed', { loadout: String(newSlot) });
    await until(async () => (await probe('server', 'sample')).loadout === newSlot, 'Loadout did not reach the server');
    record('Switch equipment loadout', { oldSlot, newSlot });

    const origin = await probe('client', 'sample');
    const cx = Math.floor(origin.x / 16) + 10, cy = Math.floor(origin.y / 16) - 4;
    const destination = { x: cx * 16 + 8, y: cy * 16 + 8 };
    await probe('client', 'aim', destination.x, destination.y);
    try {
      await probe('server', 'seed', cx, cy);
      const aimedAt = async blocked => {
        const aim = await probe('client', 'cursor');
        return Math.abs(aim.x - destination.x) < 2 && Math.abs(aim.y - destination.y) < 2 && aim.blocked === blocked;
      };
      await until(() => aimedAt(true), 'The solid cursor destination did not reach the client');
      const solid = await activate('Teleport to cursor', undefined, 'failed');
      assert.match(solid.error, /open space/i);
      await probe('server', 'clear-space', cx, cy);
      await until(() => aimedAt(false), 'The cursor destination did not clear');
      await activate('Teleport to cursor');
      await until(async () => Math.abs((await probe('server', 'sample')).x - destination.x) < 3,
        'The cursor teleport did not reach the server');
      record('Teleport to cursor', { solidRefused: true, destination, serverX: (await probe('server', 'sample')).x });
    } finally { await probe('client', 'release-aim'); }

    const beforeTeleport = await probe('server', 'sample');
    await activate('Random teleport');
    const teleported = await until(async () => {
      const server = await probe('server', 'sample'), client = await probe('client', 'sample');
      return Math.hypot(server.x - beforeTeleport.x, server.y - beforeTeleport.y) > 64 &&
        Math.abs(server.x - client.x) < 16 && server;
    }, 'A random teleport did not reach both processes');
    record('Random teleport', { from: [beforeTeleport.x, beforeTeleport.y], to: [teleported.x, teleported.y] });
    await activate('Recall with return portal');
    const recalled = await until(async () => {
      const server = await probe('server', 'sample'), client = await probe('client', 'sample');
      return server.returnPoint && server.homePortal && server.returnPoint === client.returnPoint &&
        server.homePortal === client.homePortal && Math.abs(server.x - client.x) < 16 && server;
    }, 'The server or the client is missing the return portals');
    record('Recall with return portal', { returnPoint: recalled.returnPoint, homePortal: recalled.homePortal });

    const blocked = await activate('Skip to next dawn/dusk', undefined, 'failed');
    assert.match(blocked.error, /single.player|server|host/i);
    record('World time stays under server control', { message: blocked.error });
    const manifest = readJson(path.join(__dirname, '../Builtin/controls.json'));
    assert.deepEqual([...exercised].sort(), manifest.map(c => c.name).sort(), 'A shipped control has no joined-client check');
    await bridge.request('launcher.detach');
    return results;
  } finally { await bridge.close(); }
}

const { values } = parseArgs({ options: {
  world: { type: 'string' }, player: { type: 'string' }, game: { type: 'string' },
  publication: { type: 'string' }, launcher: { type: 'string' }, output: { type: 'string' }, help: { type: 'boolean' }
} });
if (values.help || !values.world || !values.player) {
  console.log('node run.cjs --world <classic.wld> --player <classic.plr> [--game <Steam Terraria folder>] [--publication <trainer.json>] [--launcher <LauncherHost.exe>] [--output <report.json>]');
  process.exitCode = values.help ? 0 : 2;
} else {
  const game = values.game || path.join(process.env['ProgramFiles(x86)'], 'Steam/steamapps/common/Terraria');
  const publication = values.publication || path.join(process.env.LOCALAPPDATA, 'TrainerStudio/published', trainerId, 'trainer.json');
  const launcher = values.launcher || path.join(repo, 'artifacts/current/launcher/resources/host/TrainerStudio.LauncherHost.exe');
  (async () => {
    const run = singlePlayer => withWorld(path.resolve(game), path.resolve(values.world), path.resolve(values.player),
      singlePlayer, fixture => checks(fixture, path.resolve(publication), path.resolve(launcher)));
    const results = [...await run(false), ...await run(true)];
    if (values.output) fs.writeFileSync(values.output, JSON.stringify({ game: 'Terraria 1.4.5.8', results }, null, 2) + '\n');
  })().catch(error => { console.error(error); process.exitCode = 1; });
}
