'use strict';
// Included when MakerHost, TrainerWorker, DebugWorker, and MemoryFixture are built.
// Only a disposable repository-owned fixture is attached or modified.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { spawn } = require('node:child_process');
const { createInterface } = require('node:readline');
const { randomUUID } = require('node:crypto');
const { available: hostAvailable, startMaker, repository: root, host: hostPath, fixtureExecutable: fixturePath, worker } = require('./helpers/maker-host.cjs');
const available = hostAvailable && [fixturePath, hostPath, worker('memory', 'TrainerStudio.TrainerWorker'), worker('debug-x64', 'TrainerStudio.DebugWorker')].every(file => !!file && fs.existsSync(file));

async function startOwnedFixture(t) {
  const fixture = spawn(fixturePath, [], { windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] });
  const lines = createInterface({ input: fixture.stdout })[Symbol.asyncIterator]();
  const information = JSON.parse((await lines.next()).value);
  t.after(async () => {
    if (fixture.exitCode === null) {
      fixture.stdin.write('exit\n');
      await Promise.race([new Promise(resolve => fixture.once('exit', resolve)), new Promise(resolve => setTimeout(resolve, 3000))]);
    }
    if (fixture.exitCode === null) fixture.kill();
  });
  return { fixture, information, command: async text => { fixture.stdin.write(text + '\n'); return (await lines.next()).value; } };
}

async function eventually(read, expected) {
  let last;
  for (let attempt = 0; attempt < 100; attempt++) {
    last = await read(); if (last === expected) return;
    await new Promise(resolve => setTimeout(resolve, 20));
  }
  assert.equal(last, expected, 'The owned fixture did not reach the expected state.');
}

test('MakerHost inspects the live fields of a selected inventory row and rejects a changed key', { timeout: 90000, skip: !available }, async t => {
  const { request } = startMaker(t), { fixture, command } = await startOwnedFixture(t);
  const project = await request('maker.createProject', { displayName: 'Inventory fixture', executablePath: fixturePath });
  const attached = await request('maker.attach', { projectId: project.id, processId: fixture.pid });
  const scan = await request('maker.discovery.scan', { projectId: project.id });
  const scope = { projectId: project.id, snapshotId: scan.snapshotId };
  const paths = await request('maker.discovery.search', { ...scope, category: 'collections', query: 'Inventory Amount' });
  const inventory = paths.items.find(item => item.displayPath.endsWith('Inventory[choose item].Amount'));
  assert.ok(inventory);
  const keyIndex = inventory.keys.findIndex(key => key.field.name === 'Key');
  assert.ok(keyIndex >= 0);
  const browse = { ...scope, index: inventory.index, keyIndex, offset: 0 };
  const page = await request('maker.discovery.collection', browse);
  assert.equal(page.sessionId, attached.memory.sessionId);
  const inspect = { ...browse, fieldOffset: 0, expectedSessionId: page.sessionId, expectedKey: page.items[0].keyValue };
  const fields = await request('maker.discovery.collection', inspect);
  assert.equal(fields.runtimeType, page.items[0].runtimeType);
  assert.equal(fields.items.find(field => field.name === 'Amount').value, '10');
  assert.equal(fields.items.find(field => field.name === 'Key').value, '"alpha"');
  const objectPaths = await request('maker.discovery.search', { ...scope, category: 'collections', query: 'Journal' });
  const journal = objectPaths.items.find(item => item.displayPath.endsWith('Journal[choose item]'));
  assert.equal(journal.objectsOnly, true); assert.equal(journal.valueKind, null);
  const objects = { ...scope, index: journal.index, keyIndex: journal.keys.findIndex(key => key.field.name === 'Key'), offset: 0 };
  const entries = await request('maker.discovery.collection', objects);
  assert.equal(entries.items[0].value, null); assert.equal(entries.items[0].error, null); assert.equal(entries.items[1].isNull, true);
  const inspected = await request('maker.discovery.collection', { ...objects, expectedSessionId: entries.sessionId, expectedKey: 'intro', fieldOffset: 0 });
  assert.equal(inspected.items.find(field => field.name === 'Description').value, '"Read the map"');
  await assert.rejects(request('maker.discovery.bindCollection', { ...objects, itemIndex: 0, expectedSessionId: entries.sessionId, expectedKey: 'intro' }), /object inspection/i);
  await command('collection-reorder');
  await assert.rejects(request('maker.discovery.collection', inspect), /slot changed/i);
  assert.equal(await command('collection-amounts'), '22,11');
  const [bind, refreshed] = await Promise.allSettled([
    request('maker.discovery.bindCollection', { ...scope, index: inventory.index, itemIndex: 0, keyIndex,
      expectedKey: 'beta', expectedSessionId: page.sessionId }),
    request('maker.discovery.scan', { projectId: project.id })
  ]);
  assert.equal(refreshed.status, 'fulfilled');
  if (bind.status === 'rejected') assert.match(bind.reason.message, /catalog changed/i);
  else {
    const values = await request('maker.discovery.search', { projectId: project.id, snapshotId: refreshed.value.snapshotId,
      category: 'values', query: bind.value.candidate.displayPath });
    assert.equal(values.items.some(candidate => candidate.id === bind.value.candidate.id), false);
  }
});

test('MakerHost memory and debugger workflows preserve session identity on a disposable fixture', { timeout: 90000, skip: !available }, async t => {
  assert.ok(fs.existsSync(fixturePath), 'Build MemoryFixture before this integration check.');
  assert.ok(fs.existsSync(hostPath), 'Build MakerHost before this integration check.');
  const { bridge } = startMaker(t);
  const fixture = spawn(fixturePath, [], { windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] });
  const lines = createInterface({ input: fixture.stdout })[Symbol.asyncIterator]();
  try {
    const fixtureInfo = JSON.parse((await lines.next()).value);
    const profile = await bridge.request('maker.createProject', { displayName: 'Disposable integration fixture', executablePath: fixturePath });
    for (const method of ['read', 'write', 'scan', 'pointerSearch', 'promote'])
      await assert.rejects(bridge.request(`maker.memory.${method}`, { projectId: profile.id, address: '0x1000' }), /Attach this project's process/i);
    await assert.rejects(bridge.request('maker.debug.threads', { projectId: profile.id }), /Attach or launch this project/i);
    const attached = await bridge.request('maker.attach', { projectId: profile.id, processId: fixture.pid });
    const common = { projectId: profile.id, sessionId: attached.memory.sessionId };
    const address = `0x${BigInt(fixtureInfo.valueAddress).toString(16)}`;
    const catalog = await bridge.request('maker.memory.modules', common);
    const executable = catalog.items.find(item => item.name.toLowerCase() === path.basename(fixturePath).toLowerCase());
    const mapped = await bridge.request('maker.memory.moduleRecipe', { ...common, address: executable.address, valueKind: 'UInt16' });
    assert.equal(mapped.recipe.kind, 'ModuleOffset');
    assert.equal(BigInt(mapped.recipe.offset), 0n);
    assert.equal(mapped.value, '23117'); // MZ header at the fixture's image base
    await assert.rejects(bridge.request('maker.memory.moduleRecipe', { ...common, address }), /pointer path/i);
    await assert.rejects(bridge.request('maker.memory.moduleRecipe', { ...common, address: executable.address, sessionId: '00000000-0000-0000-0000-000000000001' }), /attachment changed/i);
    const helper = { className: 'FixtureHeader', fields: [{ name: 'ImageSignature', recipe: mapped.recipe, valueKind: 'UInt16' }] };
    const built = await bridge.request('maker.authoring.helper.build', { projectId: profile.id, helper });
    const events = require('node:events').on(bridge, 'event', { signal: AbortSignal.timeout(30000) });
    fs.unlinkSync(built.build.dllPath);
    let observed;
    try {
      await bridge.request('maker.run', { projectId: profile.id, code: built.starter.script });
      for await (const [event] of events) {
        if (event.name === 'script.observation' && event.data.label === 'ImageSignature') observed = event.data.value;
        if (event.name === 'script.state' && !event.data.running) {
          assert.equal(event.data.state, 'completed', event.data.error);
          break;
        }
      }
      assert.equal(observed, mapped.value, 'The linked typed helper must read the live image through its project-owned DLL.');
    } finally { await events.return(); }
    const read = await bridge.request('maker.memory.read', { ...common, address }); assert.equal(read.value, '100');
    await assert.rejects(bridge.request('maker.memory.write', { ...common, sessionId: '00000000-0000-0000-0000-000000000001', address, value: '999' }), /attachment changed/i);
    await bridge.request('maker.memory.write', { ...common, address, value: '177' });
    fixture.stdin.write('read\n'); assert.equal((await lines.next()).value, '177');
    await bridge.request('maker.memory.scan', { ...common, startAddress: `0x${BigInt(fixtureInfo.baseAddress).toString(16)}`,
      endAddress: `0x${(BigInt(fixtureInfo.baseAddress) + BigInt(fixtureInfo.length)).toString(16)}`, value: '177', maximumResults: 20 });
    let results;
    for (let attempt = 0; attempt < 100; attempt++) {
      results = await bridge.request('maker.memory.results', common);
      if (!results.running) break;
      await new Promise(resolve => setTimeout(resolve, 25));
    }
    assert.equal(results.running, false); assert.ok(results.items.some(item => item.address.toLowerCase() === address));
    const draft = await bridge.request('maker.memory.promote', { ...common, address });
    assert.equal(draft.value, '177'); assert.equal(draft.recipe.sessionId, common.sessionId);
    await bridge.request('maker.memory.cancel', common);

    const preferences = await bridge.request('maker.debug.preferences', { projectId: profile.id });
    assert.deepEqual(preferences.watches, []);
    await bridge.request('maker.debug.savePreferences', { projectId: profile.id, preferences: { ...preferences, watches: ['memory'], breakOnThrown: false } });
    assert.deepEqual((await bridge.request('maker.debug.preferences', { projectId: profile.id })).watches, ['memory']);
    const sourcePath = path.join(root, 'tests/TrainerStudio.MemoryFixture/Program.cs');
    await assert.rejects(bridge.request('maker.debug.source', { projectId: profile.id, path: fixturePath }), /source file/i);
    const source = await bridge.request('maker.debug.source', { projectId: profile.id, path: sourcePath });
    assert.match(source.text, /VirtualAlloc/);
    await bridge.request('maker.debug.setBreakpoint', { projectId: profile.id, path: sourcePath, line: 40 });
    const savedBreakpoints = await bridge.request('maker.debug.breakpoints', { projectId: profile.id }); assert.equal(savedBreakpoints.length, 1);
    const debug = await bridge.request('maker.debug.attach', { projectId: profile.id, processId: fixture.pid });
    assert.equal(debug.projectId, profile.id);
    const modules = await bridge.request('maker.debug.modules', { projectId: profile.id }); assert.ok(modules.length > 0);
    await bridge.request('maker.debug.pause', { projectId: profile.id });
    let status;
    for (let attempt = 0; attempt < 100; attempt++) {
      status = await bridge.request('maker.debug.status', { projectId: profile.id });
      if (status.state.status === 'Stopped') break;
      await new Promise(resolve => setTimeout(resolve, 25));
    }
    assert.equal(status.state.status, 'Stopped');
    const threads = await bridge.request('maker.debug.threads', { projectId: profile.id }); assert.ok(threads.length > 0);
    await assert.rejects(bridge.request('maker.debug.stack', { projectId: profile.id, threadId: threads[0].id, generation: -1 }), /expired/i);
    await assert.rejects(bridge.request('maker.debug.continue', { projectId: profile.id, generation: -1 }), /expired/i);
    const frames = await bridge.request('maker.debug.stack', { projectId: profile.id, threadId: threads[0].id, generation: status.state.generation });
    assert.ok(Array.isArray(frames));
    await bridge.request('maker.debug.detach', { projectId: profile.id });
    await bridge.request('maker.debug.removeBreakpoint', { projectId: profile.id, breakpointId: savedBreakpoints[0].id });
    assert.equal((await bridge.request('maker.debug.breakpoints', { projectId: profile.id })).length, 0);

    await bridge.request('maker.detach');
    const reattached = await bridge.request('maker.attach', { projectId: profile.id, processId: fixture.pid });
    assert.notEqual(reattached.memory.sessionId, common.sessionId);
    await assert.rejects(bridge.request('maker.memory.read', { ...common, address }), /attachment changed/i);
    await bridge.request('maker.detach');
  } finally {
    await bridge?.close();
    if (fixture.exitCode === null) { fixture.stdin.write('exit\n'); await Promise.race([new Promise(resolve => fixture.once('exit', resolve)), new Promise(resolve => setTimeout(resolve, 3000))]); }
    if (fixture.exitCode === null) fixture.kill();
  }
});

test('MakerHost saves a captured pattern control and resolves it in a restarted fixture', { timeout: 30000, skip: !available }, async t => {
  const { bridge } = startMaker(t);
  const first = await startOwnedFixture(t);
  const profile = await bridge.request('maker.createProject', { displayName: 'Pattern control fixture', executablePath: fixturePath });
  async function attach(fixture) {
    const attached = await bridge.request('maker.attach', { projectId: profile.id, processId: fixture.pid });
    const common = { projectId: profile.id, sessionId: attached.memory.sessionId };
    const catalog = await bridge.request('maker.memory.modules', common);
    const image = catalog.items.find(item => item.name.toLowerCase() === path.basename(fixturePath).toLowerCase());
    // This address is in the apphost's DOS stub, which is readable in both instances.
    return { common, address: '0x' + (BigInt(image.address) + 0x60n).toString(16) };
  }
  const original = await attach(first.fixture);
  const draft = await bridge.request('maker.memory.promote', { ...original.common, address: original.address, valueKind: 'UInt32', capturePattern: true });
  assert.equal(draft.recipe.kind, 'Pattern'); assert.equal(draft.recipe.sessionId, null);
  const sample = await bridge.request('maker.memory.read', { ...original.common, address: original.address, valueKind: 'UInt32' });
  assert.equal(draft.value, sample.value);
  assert.deepEqual(draft.recipe.pattern.split(' ').slice(draft.recipe.patternOffset, draft.recipe.patternOffset + 4), Array(4).fill('??'));
  await assert.rejects(bridge.request('maker.memory.promote', { ...original.common, address: '0x' + BigInt(first.information.valueAddress).toString(16),
    capturePattern: true }), /module-rooted pointer path/i);
  const saved = await bridge.request('maker.saveControl', { projectId: profile.id, control: { ...draft, name: 'Image field' } });
  const persisted = saved.controls.find(control => control.id === draft.id);
  await bridge.request('maker.detach');
  const exited = new Promise(resolve => first.fixture.once('exit', resolve));
  first.fixture.stdin.write('exit\n'); await exited;
  const second = await startOwnedFixture(t);
  const restarted = await attach(second.fixture);
  assert.notEqual(restarted.common.sessionId, original.common.sessionId);
  const resolved = await bridge.request('maker.memory.resolve', { ...restarted.common, recipe: persisted.recipe });
  assert.equal(BigInt(resolved.address), BigInt(restarted.address));
  const read = await bridge.request('maker.memory.read', { ...restarted.common, address: resolved.address, valueKind: persisted.valueKind });
  assert.equal(read.value, persisted.value);
  await bridge.request('maker.detach');
});

test('editing a different control preserves the next hotkey direction of an applied script toggle', { timeout: 30000, skip: !available }, async t => {
  const { request } = startMaker(t);
  const { fixture, information, command } = await startOwnedFixture(t);
  const profile = await request('maker.createProject', { displayName: 'Toggle editing fixture', executablePath: fixturePath });
  const projectId = profile.id;
  const toggle = { id: randomUUID(), name: 'Toggle', kind: 'ScriptToggle',
    script: `Write<int>(${information.valueAddress}UL, 501);`, disableScript: `Write<int>(${information.valueAddress}UL, 502);` };
  await request('maker.saveControl', { projectId, control: toggle });
  await request('maker.attach', { projectId, processId: fixture.pid });
  await request('maker.control.hotkey', { projectId, controlId: toggle.id });
  await eventually(async () => (await request('maker.status')).controls.some(item => item.controlId === toggle.id && item.stateKnown && item.enabled), true);
  assert.equal(await command('read'), '501');
  await request('maker.saveControl', { projectId, control: { id: randomUUID(), name: 'Other', kind: 'Script', script: 'Log("Other");' } });
  await request('maker.control.hotkey', { projectId, controlId: toggle.id });
  await eventually(() => command('read'), '502');
  await request('maker.detach');
});

test('editing or deleting a saved active freeze stops its previous writes before acknowledging the change', { timeout: 30000, skip: !available }, async t => {
  const { bridge } = startMaker(t);
  const { fixture, information, command } = await startOwnedFixture(t);
  const profile = await bridge.request('maker.createProject', { displayName: 'Freeze mutation fixture', executablePath: fixturePath });
  const attached = await bridge.request('maker.attach', { projectId: profile.id, processId: fixture.pid });
  const common = { projectId: profile.id, sessionId: attached.memory.sessionId };
  const address = `0x${BigInt(information.valueAddress).toString(16)}`;
  const draft = await bridge.request('maker.memory.promote', { ...common, address });
  const freeze = { ...draft, name: 'Fixture freeze', kind: 'Toggle', value: '501', intervalMs: 30 };
  await bridge.request('maker.saveControl', { projectId: profile.id, control: freeze });
  assert.equal((await bridge.request('maker.control.activate', { projectId: profile.id, controlId: freeze.id })).enabled, true);
  await eventually(() => command('read'), '501');

  const edited = await bridge.request('maker.saveControl', { projectId: profile.id, control: { ...freeze, name: 'Edited fixture freeze', value: '502' } });
  assert.equal(edited.controls.find(control => control.id === freeze.id).value, '502');
  assert.equal(await command('set 777'), 'ok');
  await new Promise(resolve => setTimeout(resolve, 180));
  assert.equal(await command('read'), '777', 'Saving must cancel the old freeze and must not activate the edited control.');

  await bridge.request('maker.control.activate', { projectId: profile.id, controlId: freeze.id });
  await eventually(() => command('read'), '502');
  const deleted = await bridge.request('maker.deleteControl', { projectId: profile.id, controlId: freeze.id });
  assert.ok(!deleted.controls.some(control => control.id === freeze.id));
  assert.equal(await command('set 888'), 'ok');
  await new Promise(resolve => setTimeout(resolve, 180));
  assert.equal(await command('read'), '888', 'Deleting a saved freeze must await cancellation of its background writes.');
  const status = await bridge.request('maker.status');
  assert.ok(!(status.controls || []).some(control => control.controlId === freeze.id && control.enabled));
  await bridge.request('maker.detach');
});

test('restoring the library backup detaches memory and debugger, resumes the fixture, and leaves freezes stopped', { timeout: 30000, skip: !available }, async t => {
  const { bridge, directory } = startMaker(t);
  const { fixture, information, command } = await startOwnedFixture(t);
  const profile = await bridge.request('maker.createProject', { displayName: 'Backup restore fixture', executablePath: fixturePath });
  const attached = await bridge.request('maker.attach', { projectId: profile.id, processId: fixture.pid });
  const common = { projectId: profile.id, sessionId: attached.memory.sessionId };
  const address = `0x${BigInt(information.valueAddress).toString(16)}`;
  const draft = await bridge.request('maker.memory.promote', { ...common, address });
  const freeze = { ...draft, name: 'Backup freeze', kind: 'Toggle', value: '601', intervalMs: 30 };
  await bridge.request('maker.saveControl', { projectId: profile.id, control: freeze });
  const afterBackup = { ...draft, id: '12345678-1234-4234-8234-123456789abc', name: 'Created after backup' };
  await bridge.request('maker.saveControl', { projectId: profile.id, control: afterBackup });
  await bridge.request('maker.control.activate', { projectId: profile.id, controlId: freeze.id });
  await eventually(() => command('read'), '601');
  await bridge.request('maker.debug.attach', { projectId: profile.id, processId: fixture.pid });
  await bridge.request('maker.debug.pause', { projectId: profile.id });
  await eventually(async () => (await bridge.request('maker.debug.status', { projectId: profile.id })).state.status, 'Stopped');

  const restored = await bridge.request('maker.project.restoreBackup');
  const restoredProfile = restored.profiles.find(item => item.id === profile.id);
  assert.ok(restoredProfile.controls.some(control => control.id === freeze.id));
  assert.ok(!restoredProfile.controls.some(control => control.id === afterBackup.id), 'The prior library snapshot should replace current saved controls.');
  const status = await bridge.request('maker.status');
  assert.equal(status.projectId, null); assert.ok(!status.memory?.attached);
  assert.ok(!(status.controls || []).some(control => control.enabled));
  const debug = await bridge.request('maker.debug.status', { projectId: profile.id });
  assert.equal(debug.projectId, null); assert.equal(debug.state.status, 'Detached');
  await assert.rejects(bridge.request('maker.memory.read', { ...common, address }), /Attach this project's process/i);
  await assert.rejects(bridge.request('maker.debug.threads', { projectId: profile.id }), /Attach or launch this project/i);
  assert.equal(await command('set 999'), 'ok', 'Restoring must resume the debuggee instead of leaving it stopped.');
  await new Promise(resolve => setTimeout(resolve, 180));
  assert.equal(await command('read'), '999', 'A restored freeze definition must remain inactive.');
  assert.ok(fs.readdirSync(path.join(directory, 'data')).some(name => name.startsWith('profiles.before-restore.')),
    'Recovery preserves the replaced current library.');
});
