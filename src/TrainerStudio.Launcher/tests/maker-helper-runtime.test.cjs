'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const { randomUUID } = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const { available, startMaker } = require('./helpers/maker-host.cjs');

test('interactive naming gets a separate helper and keeps a customized control pinned to its original DLL', { skip: !available, timeout: 120000 }, async t => {
  const { request, target } = startMaker(t);
  const { id: projectId } = await request('maker.createProject', { displayName: 'Naming fixture', executablePath: target });
  const build = (readableNames = false) => request('maker.helper', { projectId, operationId: randomUUID(), readableNames });
  const legacy = await build();
  const original = { ...legacy.starter, script: legacy.starter.script + '\nLog(game.Player.Health);' };
  await request('maker.saveControl', { projectId, control: original });

  const readable = await build(true);
  assert.equal(readable.helper.readableNames, true);
  assert.notEqual(readable.helper.artifactId, legacy.helper.artifactId);
  assert.equal(readable.profile.controls.find(item => item.id === original.id).script, original.script);
  const reference = code => request('maker.helper.reference', { projectId, code });
  const withInactiveReference = '#if false\n#r "trainer-helper:' + readable.helper.artifactId + '"\n#endif\n' + original.script;
  assert.equal((await reference(withInactiveReference)).artifactId, legacy.helper.artifactId);
  assert.equal((await reference(readable.starter.script)).artifactId, readable.helper.artifactId);
  const compile = code => request('maker.compile', { projectId, code });
  for (const code of [original.script, readable.starter.script + '\nLog(game.Player.Health);']) {
    const result = await compile(code);
    assert.ok(result.success, JSON.stringify(result.diagnostics));
  }
  const index = await request('maker.helper.members', { projectId, artifactId: readable.helper.artifactId, query: 'game.Player.Health' });
  assert.ok(index.items.some(item => item.accessPath === 'game.Player.Health'));
  assert.equal((await build(true)).reused, true);
  const rebuiltLegacy = await build();
  assert.equal(rebuiltLegacy.helper.artifactId, legacy.helper.artifactId);
});

test('a helper cache with a directory junction is refused even if the linked directory is empty', { skip: !available }, async t => {
  const { request, target, directory } = startMaker(t);
  const { id: projectId } = await request('maker.createProject', { displayName: 'Linked cache fixture', executablePath: target });
  const built = await request('maker.helper', { projectId, operationId: randomUUID() });
  const outside = path.join(directory, 'outside-cache');
  const junction = path.join(built.helper.directory, 'linked-folder');
  fs.mkdirSync(outside); fs.symlinkSync(outside, junction, 'junction');
  try {
    assert.equal(await request('maker.helper.current', { projectId }), null);
    await assert.rejects(request('maker.helper', { projectId, operationId: randomUUID() }), /filesystem links/);
    assert.deepEqual(fs.readdirSync(outside), []);
  } finally { fs.unlinkSync(junction); }
  assert.equal((await request('maker.helper.current', { projectId })).artifactId, built.helper.artifactId);
  const generated = fs.realpathSync(built.helper.directory);
  assert.ok(generated.startsWith(fs.realpathSync(directory) + path.sep));
  const backup = path.join(directory, 'original-helper-output');
  fs.renameSync(generated, backup);
  try {
    fs.symlinkSync(outside, generated, 'junction');
    try {
      await assert.rejects(request('maker.helper', { projectId, operationId: randomUUID() }), /filesystem links/);
      assert.deepEqual(fs.readdirSync(outside), [], 'Regeneration must refuse the junction before writing any output.');
    } finally { fs.unlinkSync(generated); }
  } finally { fs.renameSync(backup, generated); }
});

test('helper RPC prepares a saved offline starter, restores its manifest and reuses custom work', { skip: !available, timeout: 120000 }, async t => {
  const { request, target, bridge } = startMaker(t);
  const project = await request('maker.createProject', { displayName: 'Offline helper fixture', executablePath: target });
  const events = []; bridge.on('event', value => { if (value.name === 'maker.helper.progress') events.push(value.data); });
  const projectId = project.id, operationId = randomUUID();
  const result = await request('maker.helper', { projectId, operationId });
  assert.equal(result.projectId, projectId); assert.equal(result.operationId, operationId); assert.equal(result.cancelled, false);
  assert.equal(result.profile.controls.length, 1); assert.match(result.starter.script, /#r "trainer-helper:[0-9a-f]{64}"/);
  assert.ok(result.profile.files.some(file => file.relativePath.endsWith('.dll') && file.includeInNextBuild));
  assert.ok(events.length > 2); assert.ok(events.every(item => item.projectId === projectId && item.operationId === operationId));
  assert.equal((await request('maker.status')).memory, null, 'Offline generation never starts an attached game session.');
  const manifest = await request('maker.helper.current', { projectId });
  assert.equal(manifest.starterId, result.starter.id); assert.equal(manifest.artifactId, result.helper.artifactId);
  assert.ok(result.profile.files.some(file => file.relativePath.endsWith('/members.json') && file.builderOnly));
  const linkedExample = result.starter.script.replace(/^\/\/ Log\(/m, 'Log(');
  assert.notEqual(linkedExample, result.starter.script);
  const compiled = await request('maker.compile', { projectId, code: linkedExample });
  assert.equal(compiled.success, true, JSON.stringify(compiled.diagnostics));
  const alias = await request('maker.helper.members', { projectId, artifactId: manifest.artifactId, query: 'game.Player.Health', limit: 20 });
  assert.ok(alias.items.some(item => item.helperSignature === 'int game.Player.Health { get; set; }'));
  await assert.rejects(request('maker.helper.members', { projectId, artifactId: 'f'.repeat(64) }), /no saved member index/);
  const members = await request('maker.helper.members', { projectId, query: '', offset: 0, limit: 100 });
  assert.ok(members.total > 0); assert.ok(members.items.length > 0 && members.items.length <= 100);
  assert.ok(members.items.every(item => typeof item.signature === 'string' && typeof item.available === 'boolean' && typeof item.reason === 'string'));
  const selectedMember = members.items[0];
  const matchingMembers = await request('maker.helper.members', { projectId, query: selectedMember.type, limit: 100 });
  assert.ok(matchingMembers.total > 0); assert.ok(matchingMembers.items.some(item => item.type === selectedMember.type));
  await assert.rejects(request('maker.helper.members', { projectId, query: 'q'.repeat(257) }), /256 characters/);
  const code = result.starter.script + '\ngame.';
  const completion = await request('maker.complete', { projectId, code, position: code.length });
  assert.ok(completion.items.length, 'Registered helper properties are available to completion immediately.');
  assert.equal(typeof completion.isIncomplete, 'boolean');
  const suggestion = completion.items[0];
  assert.ok(suggestion.detailId, 'Helper suggestions carry a lazy documentation handle.');
  const description = await request('maker.complete.description', { detailId: suggestion.detailId });
  assert.equal(typeof description, 'string'); assert.ok(description.length > 0);
  assert.equal(await request('maker.complete.description', { detailId: 'expired' }), null);
  const custom = { ...result.starter, name: 'My custom helper action', script: result.starter.script + '\nLog("My work");' };
  await request('maker.saveControl', { projectId, control: custom });
  const reused = await request('maker.helper', { projectId, operationId: randomUUID() });
  assert.equal(reused.reused, true); assert.equal(reused.profile.controls.length, 1);
  assert.equal(reused.starter.id, custom.id); assert.equal(reused.starter.script, custom.script); assert.equal(reused.starter.name, custom.name);
});

test('helper cancellation is independently dispatched and preserves the saved project', { skip: !available, timeout: 120000 }, async t => {
  const { request, target, bridge } = startMaker(t);
  const project = await request('maker.createProject', { displayName: 'Cancelled helper', executablePath: target });
  const input = { projectId: project.id, operationId: randomUUID() };
  let cancel;
  bridge.on('event', value => {
    if (!cancel && value.name === 'maker.helper.progress' && value.data.operationId === input.operationId)
      cancel = request('maker.helper.cancel', input);
  });
  const result = await request('maker.helper', input);
  assert.equal((await cancel).success, true); assert.equal(result.cancelled, true);
  assert.equal((await request('maker.library')).profiles[0].controls.length, 0);
  assert.equal(await request('maker.helper.current', { projectId: project.id }), null);
  assert.equal((await request('maker.status')).memory, null);
});

test('a blocked helper manifest rolls the saved project back and keeps the previous starter', { skip: !available, timeout: 120000 }, async t => {
  const { request, target, directory } = startMaker(t);
  const project = await request('maker.createProject', { displayName: 'Manifest failure fixture', executablePath: target });
  const first = await request('maker.helper', { projectId: project.id, operationId: randomUUID() });
  const manifest = path.join(directory, 'data', 'helpers', project.id, 'current.json');
  const library = path.join(directory, 'data', 'profiles.json');
  const previousManifest = fs.readFileSync(manifest), previousLibrary = fs.readFileSync(library), previousBackup = fs.readFileSync(library + '.bak');
  fs.appendFileSync(target, '\nchanged fixture fingerprint\n');
  fs.chmodSync(manifest, 0o444);
  try {
    await assert.rejects(request('maker.helper', { projectId: project.id, operationId: randomUUID() }), /access|denied|permission/i);
  } finally { fs.chmodSync(manifest, 0o666); }
  assert.deepEqual(fs.readFileSync(library), previousLibrary);
  assert.deepEqual(fs.readFileSync(library + '.bak'), previousBackup);
  assert.deepEqual(fs.readFileSync(manifest), previousManifest);
  const saved = (await request('maker.library')).profiles.find(item => item.id === project.id);
  assert.deepEqual(saved.controls, first.profile.controls);
  assert.deepEqual(saved.files, first.profile.files);
});

test('snapshot RPC retains incomplete edits after the active draft is deleted', { skip: !available }, async t => {
  const { request, target } = startMaker(t);
  const project = await request('maker.createProject', { displayName: 'Draft helper', executablePath: target });
  const draft = { profileId: project.id, identity: { id: randomUUID(), name: 'Incomplete', kind: 'ScriptToggle', recipe: {} },
    fields: { 'control-name': 'Unfinished edits', script: 'Log(', disableScript: 'while (', 'control-timeout': '' } };
  const { snapshotId } = await request('maker.draft.snapshot', draft);
  await request('maker.control.draftDelete', { projectId: project.id });
  const snapshots = await request('maker.draft.list', { projectId: project.id });
  assert.equal(snapshots.length, 1); assert.equal(snapshots[0].name, 'Unfinished edits');
  const restored = await request('maker.draft.load', { projectId: project.id, snapshotId });
  assert.equal(restored.fields.ScriptEditor, 'Log('); assert.equal(restored.fields.ScriptOffEditor, 'while ('); assert.equal(restored.fields.ControlTimeout, '');
});
