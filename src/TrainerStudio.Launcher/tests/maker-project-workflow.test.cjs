'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const tick = () => new Promise(resolve => setImmediate(resolve));

function setup(t) {
  const dom = new JSDOM('<body></body>', { runScripts: 'outside-only' }); t.after(() => dom.window.close());
  const w = dom.window; w.structuredClone = structuredClone; w.confirm = () => true;
  const profile = { id: 'project-one', displayName: 'Game', controls: [], helpers: [], adapters: [] };
  const calls = [];
  const ctx = {
    project: () => profile, state: {}, prepareLeave: async () => true, refreshLibrary: async () => {},
    api: { saveFile: async () => { calls.push({ method: 'choose-export' }); return 'C:/out/Game.zip'; } },
    el(tag, props = {}, ...children) {
      const node = w.document.createElement(tag);
      for (const [key, value] of Object.entries(props)) {
        if (key === 'class') node.className = value;
        else if (key.startsWith('on')) node.addEventListener(key.slice(2), value);
        else node[key] = value;
      }
      for (const child of children) if (child != null) node.append(child instanceof w.Node ? child : w.document.createTextNode(String(child)));
      return node;
    },
    call: async (method, data) => { calls.push({ method, data }); return { displayName: 'Game copy', message: 'Exported' }; }
  };
  w.eval(fs.readFileSync(path.join(__dirname, '../maker/tools-project.js'), 'utf8'));
  w.document.body.append(w.makerTools[0].render(ctx));
  return { w, ctx, calls, button: label => [...w.document.querySelectorAll('button')].find(node => node.textContent === label) };
}

for (const [label, method] of [['Duplicate project', 'maker.project.duplicate'], ['Export package', 'maker.project.export'], ['Archive game', 'maker.project.archive']]) {
  test(`${label} waits for unfinished edits and honours Keep editing`, async t => {
    const s = setup(t); let resolve;
    s.ctx.prepareLeave = () => new Promise(done => { resolve = done; });
    s.button(label).click(); await tick();
    assert.equal(s.calls.length, 0);
    assert.equal(s.button(label).disabled, true);
    resolve(false); await tick();
    assert.equal(s.calls.length, 0);
    assert.equal(s.button(label).disabled, false);

    s.ctx.prepareLeave = async () => { s.calls.push({ method: 'saved-edits' }); return true; };
    s.button(label).click(); await tick();
    assert.equal(s.calls[0].method, 'saved-edits');
    assert.equal(s.calls.at(-1).method, method);
    assert.equal(s.calls.at(-1).data.projectId, 'project-one');
  });

  test(`${label} cancels when a different project supersedes the edit decision`, async t => {
    const s = setup(t); let resolve;
    s.ctx.prepareLeave = () => new Promise(done => { resolve = done; });
    s.button(label).click();
    s.ctx.project = () => ({ id: 'project-two' });
    resolve(true); await tick();
    assert.equal(s.calls.length, 0);
  });
}

test('Export package cancels if project selection changes while choosing a destination', async t => {
  const s = setup(t); let resolve;
  s.ctx.api.saveFile = () => new Promise(done => { resolve = done; });
  s.button('Export package').click(); await tick();
  s.ctx.project = () => ({ id: 'project-two' });
  resolve('C:/out/Game.zip'); await tick();
  assert.equal(s.calls.length, 0);
});

test('saving visible project settings preserves newer debugger settings from another tool', async t => {
  const s = setup(t);
  const updated = { ...s.ctx.project(), sourceRoot: 'C:/new-sources', backend: 'Mono', monoEndpoint: '127.0.0.1:5678' };
  s.ctx.project = () => updated;
  const name = [...s.w.document.querySelectorAll('label')].find(node => node.firstChild.textContent === 'Project name').querySelector('input');
  name.value = 'Renamed game';
  s.button('Save project settings').click(); await tick();
  const request = s.calls.find(call => call.method === 'maker.project.save').data;
  assert.equal(request.displayName, 'Renamed game');
  assert.equal(request.sourceRoot, updated.sourceRoot);
  assert.equal(request.backend, updated.backend);
  assert.equal(request.monoEndpoint, updated.monoEndpoint);
});

test('export does not run after its project overview becomes hidden', async t => {
  const s = setup(t); let finish;
  s.ctx.api.saveFile = () => new Promise(resolve => { finish = resolve; });
  s.button('Export package').click(); await tick();
  s.w.document.body.firstElementChild.hidden = true;
  finish('C:/out/old-view.zip'); await tick();
  assert.equal(s.calls.some(call => call.method === 'maker.project.export'), false);
});

test('an abandoned backup capture does not prompt for edits or restore another view', async t => {
  const s = setup(t); let finish; const original = s.ctx.call;
  s.ctx.call = (method, data) => method === 'maker.project.captureBackup' ? new Promise(resolve => { finish = resolve; }) : original(method, data);
  s.ctx.prepareLeave = async () => { s.calls.push({ method: 'prepareLeave' }); return true; };
  s.button('Restore library backup').click(); await tick();
  s.w.document.body.firstElementChild.hidden = true;
  finish({ snapshotId: 'captured' }); await tick();
  assert.equal(s.calls.length, 0);
});
