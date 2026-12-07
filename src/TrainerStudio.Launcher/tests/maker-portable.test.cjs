'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const { randomUUID } = require('node:crypto');
const tick = () => new Promise(resolve => setTimeout(resolve, 5));

function setup(t) {
  const dom = new JSDOM('<body></body>', { runScripts: 'outside-only' }); t.after(() => dom.window.close());
  const w = dom.window; w.structuredClone = structuredClone;
  const calls = [], profile = { id: randomUUID(), displayName: 'Game', controls: [{ name: 'Read config', script: 'AssetPath("config.json")' }], files: [
    { id: randomUUID(), relativePath: 'config.json', storedPath: 'C:/owned/config.json', size: 12, includeInNextBuild: true, referenceAliases: [] },
    { id: randomUUID(), relativePath: 'helper.pdb', size: 40, builderOnly: true, includeInNextBuild: false, referenceAliases: [] }
  ] };
  const archived = { id: randomUUID(), displayName: 'Archived game', archived: true, controls: [], files: [] };
  const settings = { bundleId: randomUUID(), projectIds: [profile.id, archived.id], outputPath: 'C:/out/Trainers.exe' };
  const ctx = { state: { library: { profiles: [profile, archived] } }, project: () => profile, prepareLeave: async () => true, log() {}, invalidateTool() {}, activateTool() {},
    api: { chooseFile: async () => null, saveFile: async () => null },
    el(tag, props = {}, ...children) { const node = w.document.createElement(tag); for (const [key, value] of Object.entries(props)) { if (key === 'class') node.className = value; else if (key.startsWith('on')) node.addEventListener(key.slice(2), value); else node[key] = value; } for (const child of children) if (child != null) node.append(child instanceof w.Node ? child : w.document.createTextNode(String(child))); return node; },
    call: async (method, data) => {
      calls.push({ method, data });
      if (method === 'maker.files.list') return structuredClone(profile.files);
      if (method === 'maker.files.include') { const file = profile.files.find(file => file.id === data.fileId); file.includeInNextBuild = data.included; return structuredClone(profile); }
      if (method === 'maker.build.settings') return structuredClone(settings);
      if (method === 'maker.build.saveSettings') return Object.assign(settings, structuredClone(data));
      if (method === 'maker.build.validate') return [];
      if (method === 'maker.build.create') return { exePath: data.outputPath, buildId: 'build-one', symbolsDirectory: 'C:/builder/build-one/symbols', diagnostics: [] };
      return { success: true };
    }
  };
  w.eval(fs.readFileSync(path.join(__dirname, '../maker/tools-portable.js'), 'utf8'));
  const open = id => { const tool = w.makerTools.find(tool => tool.id === id), node = tool.render(ctx); w.document.body.replaceChildren(node); return tool; };
  const button = text => [...w.document.querySelectorAll('button')].find(node => node.textContent === text);
  return { w, ctx, calls, profile, archived, settings, open, button };
}

test('file deselection retains owned files and keeps builder-only symbols out of runtime selection', async t => {
  const s = setup(t); s.open('files'); await tick();
  const boxes = [...s.w.document.querySelectorAll('tbody input')];
  assert.equal(boxes[0].checked, true); assert.equal(boxes[1].disabled, true); assert.equal(boxes[1].checked, false);
  boxes[0].click(); await tick();
  assert.equal(s.profile.files.length, 2); assert.equal(s.profile.files[0].storedPath, 'C:/owned/config.json');
  assert.equal(s.calls.find(call => call.method === 'maker.files.include').data.included, false);
  assert.match(s.w.document.body.textContent, /kept in Maker/);
});

test('build selections exclude archived games, respect unfinished edits, and expose EXE and symbols results', async t => {
  const s = setup(t); s.open('portable'); await tick();
  assert.equal(s.w.document.querySelector(`[aria-label="Include Archived game"]`), null);
  s.ctx.prepareLeave = async () => false; s.button('Build EXE').click(); await tick();
  assert.equal(s.calls.filter(call => call.method === 'maker.build.create').length, 0);
  s.ctx.prepareLeave = async () => true; s.button('Build EXE').click(); await tick();
  const request = s.calls.find(call => call.method === 'maker.build.create').data;
  assert.deepEqual(Array.from(request.projectIds), [s.profile.id]); assert.equal(request.bundleId, s.settings.bundleId);
  assert.deepEqual(Object.keys(request.selectedFileIds), [s.profile.id]);
  assert.deepEqual(Array.from(request.selectedFileIds[s.profile.id]), [s.profile.files[0].id]);
  assert.match(s.w.document.body.textContent, /C:\/builder\/build-one\/symbols/);
  assert.equal(s.button('Cancel build').disabled, true);
});

test('build progress and cancellation remain accessible while a build is pending', async t => {
  const s = setup(t); let finish; const original = s.ctx.call;
  s.ctx.call = async (method, data) => method === 'maker.build.create' ? new Promise(resolve => { finish = resolve; }) : original(method, data);
  const tool = s.open('portable'); await tick(); s.button('Build EXE').click(); await tick();
  assert.equal(s.button('Build EXE').disabled, true); assert.equal(s.button('Cancel build').disabled, false);
  tool.onEvent({ name: 'maker.build.progress', data: { message: 'Packing selected files' } });
  assert.match(s.w.document.body.textContent, /Packing selected files/);
  s.button('Cancel build').click(); await tick(); assert.ok(s.calls.some(call => call.method === 'maker.build.cancel'));
  finish({ exePath: 'complete.exe', buildId: 'one', symbolsDirectory: 'symbols' }); await tick();
  assert.equal(s.button('Build EXE').disabled, false);
});

test('cancelling while settings are saving never starts a backend build', async t => {
  const s = setup(t); let finishSave; const original = s.ctx.call;
  s.ctx.call = async (method, data) => method === 'maker.build.saveSettings' ? new Promise(resolve => { finishSave = resolve; }) : original(method, data);
  s.open('portable'); await tick(); s.button('Build EXE').click(); await tick();
  assert.equal(s.ctx.state.portableBuilding, true);
  s.button('Cancel build').click(); finishSave(s.settings); await tick();
  assert.equal(s.calls.some(call => call.method === 'maker.build.create'), false);
  assert.equal(s.ctx.state.portableBuilding, false);
  assert.match(s.w.document.body.textContent, /cancelled before packaging/);
});

test('build captures the latest file selection after pending file writes finish', async t => {
  const s = setup(t); let finishSelection; const original = s.ctx.call;
  s.ctx.call = async (method, data) => method === 'maker.files.include'
    ? new Promise(resolve => { finishSelection = async () => resolve(await original(method, data)); }) : original(method, data);
  s.open('portable'); await tick();
  s.w.document.querySelector(`[aria-label="Include config.json in next build"]`).click();
  s.button('Build EXE').click(); await tick();
  assert.equal(s.calls.some(call => call.method === 'maker.build.create'), false);
  await finishSelection(); await tick();
  const request = s.calls.find(call => call.method === 'maker.build.create').data;
  assert.deepEqual(Array.from(request.selectedFileIds[s.profile.id]), []);
  assert.equal(s.profile.files.length, 2);
});

test('build uses the saved output identity returned by the backend', async t => {
  const s = setup(t); const original = s.ctx.call, bundleId = randomUUID();
  s.ctx.call = async (method, data) => method === 'maker.build.saveSettings'
    ? { ...data, bundleId } : original(method, data);
  s.open('portable'); await tick(); s.button('Build EXE').click(); await tick();
  assert.equal(s.calls.find(call => call.method === 'maker.build.create').data.bundleId, bundleId);
});

test('build actions stay disabled until saved selections have loaded', async t => {
  const s = setup(t); let finish; const original = s.ctx.call;
  s.ctx.call = (method, data) => method === 'maker.build.settings' ? new Promise(resolve => { finish = resolve; }) : original(method, data);
  s.open('portable');
  assert.equal(s.button('Choose output').disabled, true);
  assert.equal(s.button('Build EXE').disabled, true);
  assert.equal(s.button('Validate build').disabled, true);
  assert.match(s.w.document.body.textContent, /Loading saved build selections/);
  await tick();
  finish(s.settings); await tick();
  assert.equal(s.button('Choose output').disabled, false);
  assert.equal(s.button('Build EXE').disabled, false);
  assert.equal(s.w.document.querySelector('[aria-label="Include helper.pdb in next build"]').disabled, true);
});

test('failed draft preparation reports its error and allows a later build retry', async t => {
  const s = setup(t); s.open('portable'); await tick();
  s.ctx.prepareLeave = async () => { throw new Error('Draft save failed.'); };
  s.button('Build EXE').click(); await tick();
  assert.match(s.w.document.body.textContent, /Draft save failed/);
  assert.equal(s.calls.some(call => call.method === 'maker.build.create'), false);
  assert.equal(s.button('Build EXE').disabled, false);
  s.ctx.prepareLeave = async () => true;
  s.button('Build EXE').click(); await tick();
  assert.ok(s.calls.some(call => call.method === 'maker.build.create'));
});

test('a build whose edit decision belongs to an abandoned view does not start', async t => {
  const s = setup(t); let finish;
  s.ctx.prepareLeave = () => new Promise(resolve => { finish = resolve; });
  s.open('portable'); await tick(); s.button('Build EXE').click(); await tick();
  s.open('files'); finish(true); await tick();
  assert.equal(s.calls.some(call => call.method === 'maker.build.create'), false);
  assert.notEqual(s.ctx.state.portableBuilding, true);
});

test('a build waits for an in-flight project-file import and includes the copied file', async t => {
  const s = setup(t); let finishImport; const original = s.ctx.call;
  const file = { id: randomUUID(), relativePath: 'new.json', size: 12, includeInNextBuild: true, referenceAliases: [] };
  s.ctx.api.chooseFile = async () => 'C:/source/new.json';
  s.ctx.call = (method, data) => method === 'maker.files.import' ? new Promise(resolve => {
    finishImport = () => { s.profile.files.push(file); resolve(structuredClone(s.profile)); };
  }) : original(method, data);
  s.open('files'); await tick(); s.button('Import file').click(); await tick();
  assert.equal(s.ctx.state.pendingFileWrites.size, 1);
  s.open('portable'); await tick(); s.button('Build EXE').click(); await tick();
  assert.equal(s.calls.some(call => call.method === 'maker.build.create'), false);
  finishImport(); await tick();
  const request = s.calls.find(call => call.method === 'maker.build.create').data;
  assert.ok(request.selectedFileIds[s.profile.id].includes(file.id));
  assert.equal(s.ctx.state.pendingFileWrites.size, 0);
});

test('a pending file import stays with its source project when another project opens the build screen', async t => {
  const s = setup(t); let finishImport; const original = s.ctx.call;
  const file = { id: randomUUID(), relativePath: 'first-game.json', size: 12, includeInNextBuild: true, referenceAliases: [] };
  s.ctx.api.chooseFile = async () => 'C:/source/first-game.json';
  s.ctx.call = (method, data) => method === 'maker.files.import' ? new Promise(resolve => {
    assert.equal(data.projectId, s.profile.id);
    finishImport = () => { s.profile.files.push(file); resolve(structuredClone(s.profile)); };
  }) : original(method, data);
  s.open('files'); await tick(); s.button('Import file').click(); await tick();
  s.archived.archived = false; s.ctx.project = () => s.archived;
  s.open('portable'); await tick(); s.button('Build EXE').click(); await tick();
  assert.equal(s.calls.some(call => call.method === 'maker.build.create'), false);
  finishImport(); await tick();
  const request = s.calls.find(call => call.method === 'maker.build.create').data;
  assert.ok(request.selectedFileIds[s.profile.id].includes(file.id));
  assert.deepEqual(Array.from(request.selectedFileIds[s.archived.id]), []);
  assert.equal(s.archived.files.length, 0);
});

test('a project change while awaiting the edit decision cancels the old build request', async t => {
  const s = setup(t); let finish;
  s.ctx.prepareLeave = () => new Promise(resolve => { finish = resolve; });
  s.open('portable'); await tick(); s.button('Build EXE').click(); await tick();
  s.ctx.project = () => s.archived;
  finish(true); await tick();
  assert.equal(s.calls.some(call => call.method === 'maker.build.create'), false);
  assert.notEqual(s.ctx.state.portableBuilding, true);
});

test('a file selection reply preserves newer project settings, controls and unrelated files', async t => {
  const s = setup(t); let finish; const original = s.ctx.call;
  s.ctx.call = (method, data) => method === 'maker.files.include' ? new Promise(resolve => { finish = resolve; }) : original(method, data);
  s.open('files'); await tick();
  s.w.document.querySelector('[aria-label="Include config.json in next build"]').click(); await tick();
  const stale = structuredClone(s.profile); stale.files[0].includeInNextBuild = false;
  const latest = structuredClone(s.profile); latest.displayName = 'Renamed while saving'; latest.controls.push({ name: 'New control' });
  latest.files.push({ id: randomUUID(), relativePath: 'later.json', includeInNextBuild: true });
  s.ctx.state.library.profiles[0] = latest;
  finish(stale); await tick();
  assert.equal(s.ctx.state.library.profiles[0], latest);
  assert.equal(latest.displayName, 'Renamed while saving');
  assert.equal(latest.controls.length, 2);
  assert.equal(latest.files.length, 3);
  assert.equal(latest.files[0].includeInNextBuild, false);
});

test('file changes for the same project serialize across a recreated view', async t => {
  const s = setup(t); const original = s.ctx.call, pending = [];
  s.ctx.call = (method, data) => method === 'maker.files.include' ? new Promise(resolve => {
    pending.push(async () => resolve(await original(method, data)));
  }) : original(method, data);
  s.open('files'); await tick();
  s.w.document.querySelector('[aria-label="Include config.json in next build"]').click(); await tick();
  s.open('portable'); await tick();
  s.w.document.querySelector('[aria-label="Include config.json in next build"]').click(); await tick();
  assert.equal(pending.length, 1);
  await pending[0](); await tick();
  assert.equal(pending.length, 2);
  await pending[1](); await tick();
  assert.equal(s.ctx.state.library.profiles[0].files[0].includeInNextBuild, false);
  assert.equal(s.ctx.state.pendingFileWrites.size, 0);
});

test('overlapping file refreshes retain the newest response', async t => {
  const s = setup(t); const original = s.ctx.call, pending = [];
  s.ctx.call = (method, data) => method === 'maker.files.list' ? new Promise(resolve => pending.push(resolve)) : original(method, data);
  s.open('files'); await tick(); s.button('Refresh').click(); await tick();
  const newer = structuredClone(s.profile.files); newer[0].includeInNextBuild = false;
  const older = structuredClone(s.profile.files);
  pending[1](newer); await tick(); pending[0](older); await tick();
  assert.equal(s.ctx.state.library.profiles[0].files[0].includeInNextBuild, false);
  assert.equal(s.w.document.querySelector('[aria-label="Include config.json in next build"]').checked, false);
});

test('a file refresh started before a selection change cannot undo the saved selection', async t => {
  const s = setup(t); s.open('files'); await tick();
  const original = s.ctx.call, older = structuredClone(s.profile.files); let finish;
  s.ctx.call = (method, data) => method === 'maker.files.list' ? new Promise(resolve => { finish = resolve; }) : original(method, data);
  s.button('Refresh').click(); await tick();
  s.w.document.querySelector('[aria-label="Include config.json in next build"]').click(); await tick();
  finish(older); await tick();
  assert.equal(s.ctx.state.library.profiles[0].files[0].includeInNextBuild, false);
  assert.equal(s.w.document.querySelector('[aria-label="Include config.json in next build"]').checked, false);
});

test('an abandoned file view cannot overwrite file state used by the build screen', async t => {
  const s = setup(t); const original = s.ctx.call, older = structuredClone(s.profile.files); let finish;
  s.ctx.call = (method, data) => method === 'maker.files.list' ? new Promise(resolve => { finish = resolve; }) : original(method, data);
  s.open('files'); await tick();
  s.profile.files[0].includeInNextBuild = false;
  s.open('portable'); await tick(); finish(older); await tick();
  s.button('Build EXE').click(); await tick();
  const request = s.calls.find(call => call.method === 'maker.build.create').data;
  assert.deepEqual(Array.from(request.selectedFileIds[s.profile.id]), []);
});

test('reopening the build screen waits for its previous selection save', async t => {
  const s = setup(t); const original = s.ctx.call; let finish;
  s.ctx.call = (method, data) => method === 'maker.build.saveSettings' ? new Promise(resolve => {
    finish = async () => resolve(await original(method, data));
  }) : original(method, data);
  s.open('portable'); await tick();
  s.w.document.querySelector('[aria-label="Include Game"]').click(); await tick();
  const initialReads = s.calls.filter(call => call.method === 'maker.build.settings').length;
  s.open('portable'); await tick();
  assert.equal(s.calls.filter(call => call.method === 'maker.build.settings').length, initialReads);
  assert.equal(s.button('Build EXE').disabled, true);
  await finish(); await tick();
  assert.equal(s.w.document.querySelector('[aria-label="Include Game"]').checked, false);
  assert.equal(s.button('Build EXE').disabled, false);
});

test('an import picker cannot mutate its project after the files tool is hidden', async t => {
  const s = setup(t); let finish;
  s.ctx.api.chooseFile = () => new Promise(resolve => { finish = resolve; });
  s.open('files'); await tick(); s.button('Import file').click();
  s.w.document.body.firstElementChild.hidden = true;
  finish('C:/source/new.json'); await tick();
  assert.equal(s.calls.some(call => call.method === 'maker.files.import'), false);
});

test('an abandoned output picker cannot replace the saved build destination', async t => {
  const s = setup(t); let finish;
  s.ctx.api.saveFile = () => new Promise(resolve => { finish = resolve; });
  s.open('portable'); await tick(); s.button('Choose output').click();
  assert.equal(s.button('Build EXE').disabled, true);
  s.open('files'); finish('C:/out/abandoned.exe'); await tick();
  assert.equal(s.calls.some(call => call.method === 'maker.build.saveSettings'), false);
  assert.equal(s.settings.outputPath, 'C:/out/Trainers.exe');
});

test('a completed build waits for its cancellation reply before enabling a new build', async t => {
  const s = setup(t); const original = s.ctx.call; let finishBuild, finishCancel;
  s.ctx.call = (method, data) => method === 'maker.build.create' ? new Promise(resolve => { finishBuild = resolve; })
    : method === 'maker.build.cancel' ? new Promise(resolve => { finishCancel = resolve; }) : original(method, data);
  const tool = s.open('portable'); await tick(); s.button('Build EXE').click(); await tick();
  s.button('Cancel build').click(); finishBuild({ exePath: 'complete.exe', buildId: 'one', symbolsDirectory: 'symbols' }); await tick();
  assert.equal(s.button('Build EXE').disabled, true);
  assert.equal(s.button('Cancel build').disabled, true);
  assert.equal(s.ctx.state.portableBuilding, true);
  const completed = s.w.document.querySelector('[data-build-progress]').textContent;
  tool.onEvent({ name: 'maker.build.progress', data: { message: 'Delayed progress while cancellation settles' } });
  assert.equal(s.w.document.querySelector('[data-build-progress]').textContent, completed);
  finishCancel({ success: true }); await tick();
  assert.equal(s.button('Build EXE').disabled, false);
  const result = s.w.document.querySelector('[data-build-progress]').textContent;
  tool.onEvent({ name: 'maker.build.progress', data: { message: 'Delayed progress from completed build' } });
  assert.equal(s.w.document.querySelector('[data-build-progress]').textContent, result);
});
