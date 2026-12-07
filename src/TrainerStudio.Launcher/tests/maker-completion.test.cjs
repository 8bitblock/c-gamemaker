'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../maker/maker.js'), 'utf8');
const providerSource = source.slice(source.indexOf('function createScriptCompletionProvider()'), source.indexOf('function startEditor()'));
function signatureSetup(invoke) {
  const state = { projectId: 'alpha', controlId: 'a' };
  const calls = [];
  const provider = vm.runInNewContext(providerSource + '\ncreateScriptSignatureProvider()', { state, call(method, data, options) {
    calls.push({ method, data, options }); return invoke();
  } });
  let version = 1;
  const model = { getValue: () => 'Hit(1, )', getVersionId: () => version, getOffsetAt: p => p.column - 1 };
  const help = (context = {}, token = {}) => provider.provideSignatureHelp(model, { column: 8 }, token, context);
  return { provider, help, calls, state, edit() { version++; } };
}

const signatures = () => ({ activeSignature: 0, activeParameter: 1,
  signatures: [{ label: 'Hit(int x, int y)', activeParameter: 1, parameters: [{ label: [4, 9] }, { label: [11, 16] }] },
    { label: 'Hit(params int[] xy)', activeParameter: 0, parameters: [{ label: [4, 19] }] }] });

test('parameter hints use the live model position, native triggers and per-overload parameter offsets', async () => {
  const s = signatureSetup(signatures);
  assert.deepEqual([...s.provider.signatureHelpTriggerCharacters], ['(', ',']);
  assert.ok(s.provider.signatureHelpRetriggerCharacters.includes(')'));
  const help = await s.help();
  assert.equal(s.calls[0].method, 'maker.signatureHelp');
  assert.equal(s.calls[0].data.position, 7);
  assert.equal(s.calls[0].data.projectId, 'alpha');
  assert.equal(s.calls[0].data.code, 'Hit(1, )');
  assert.equal(help.value.activeParameter, 1);
  assert.equal(typeof help.dispose, 'function');
  help.value.activeSignature = 1; // User selected the second overload with the keyboard.
  const retrigger = await s.help({ isRetrigger: true, activeSignatureHelp: help.value });
  assert.equal(retrigger.value.activeSignature, 1);
  assert.equal(retrigger.value.activeParameter, 0);
});

test('cancelled and superseded signature help cannot replace the current call or control', async () => {
  const pending = [];
  const s = signatureSetup(() => new Promise(resolve => pending.push(resolve)));
  assert.equal(await s.help({}, { isCancellationRequested: true }), null);
  const first = s.help(), second = s.help();
  pending[1](signatures()); pending[0](signatures());
  assert.ok(await second); assert.equal(await first, null);
  const edited = s.help(); s.edit(); pending[2](signatures()); assert.equal(await edited, null);
  const moved = s.help(); s.state.controlId = 'b'; pending[3](signatures()); assert.equal(await moved, null);
  const closed = s.help(); pending[4](null); assert.equal(await closed, null);
});
function setup(invoke) {
  const state = { projectId: 'project-a', controlId: 'control-a' }, calls = [];
  const provider = vm.runInNewContext(providerSource + '\ncreateScriptCompletionProvider()', {
    state, monaco: { languages: { CompletionItemKind: { Field: 1 } } },
    call: async (method, data) => { calls.push({ method, data }); return await invoke(method, data); }
  });
  let value = 'game.Heal', version = 1, disposed = false;
  const model = {
    getValue: () => value, getVersionId: () => version, isDisposed: () => disposed,
    setValue(text) { value = text; version++; }, dispose() { disposed = true; },
    getOffsetAt: p => p.column - 1, getPositionAt: offset => ({ lineNumber: 1, column: offset + 1 })
  };
  const complete = (token = {}, column = 8) => provider.provideCompletionItems(model, { lineNumber: 1, column }, {}, token);
  return { provider, state, calls, model, complete };
}
const result = (isIncomplete = false) => ({ start: 5, length: 4, isIncomplete,
  items: [{ text: 'Health', displayText: 'Health', insertionText: 'Health', description: 'Health', detailId: 'snapshot:1' }] });

test('completion shows names immediately and resolves only the selected detail', async () => {
  const s = setup(method => method === 'maker.complete' ? result() : 'int Player.Health');
  const list = await s.complete();
  assert.equal(list.incomplete, false, 'Monaco can filter a complete list without another backend request');
  assert.equal(s.calls.length, 1);
  const item = list.suggestions[0];
  assert.equal(item.detail, 'Health');
  assert.equal(item.range.startColumn, 6); assert.equal(item.range.endColumn, 10, 'replace the existing identifier tail');
  assert.equal(await s.provider.resolveCompletionItem(item, {}), item);
  assert.equal(item.detail, 'int Player.Health');
  assert.equal(s.calls[1].method, 'maker.complete.description');
  assert.equal(s.calls[1].data.detailId, 'snapshot:1');
  await s.provider.resolveCompletionItem(item, {});
  assert.equal(s.calls.length, 2, 'resolved documentation is reused');
});

test('capped completion remains incomplete so narrower prefixes can find omitted members', async () => {
  const s = setup(() => result(true));
  assert.equal((await s.complete()).incomplete, true);
});

test('cancelled requests do not send work and cancelled replies do not show suggestions', async () => {
  let finish;
  const s = setup(() => new Promise(resolve => { finish = resolve; }));
  assert.equal((await s.complete({ isCancellationRequested: true })).suggestions.length, 0);
  assert.equal(s.calls.length, 0);
  const token = { isCancellationRequested: false }, pending = s.complete(token);
  token.isCancellationRequested = true; finish(result());
  assert.equal((await pending).suggestions.length, 0);
});

test('superseded replies and undo back to the same source cannot revive stale suggestions', async () => {
  const finishes = [];
  const s = setup(() => new Promise(resolve => finishes.push(resolve)));
  const older = s.complete(), newer = s.complete();
  finishes[1](result()); assert.equal((await newer).suggestions.length, 1);
  finishes[0](result()); assert.equal((await older).suggestions.length, 0);
  const edited = s.complete(); s.model.setValue('game.Other'); s.model.setValue('game.Heal');
  finishes[2](result()); assert.equal((await edited).suggestions.length, 0);
});

test('changing control or disposing the model discards pending results', async () => {
  let finish;
  const s = setup(() => new Promise(resolve => { finish = resolve; }));
  const pending = s.complete(); s.state.controlId = 'control-b'; finish(result());
  assert.equal((await pending).suggestions.length, 0);
  const disposed = s.complete(); s.model.dispose(); finish(result());
  assert.equal((await disposed).suggestions.length, 0);
});

test('optional detail failures and project changes keep insertion text intact', async () => {
  const s = setup(method => { if (method === 'maker.complete') return result(); throw new Error('Expired snapshot'); });
  const item = (await s.complete()).suggestions[0];
  await s.provider.resolveCompletionItem(item, {});
  assert.equal(item.insertText, 'Health'); assert.equal(item.detail, 'Health');
  s.state.projectId = 'project-b';
  await s.provider.resolveCompletionItem(item, {});
  assert.equal(s.calls.length, 2, 'old project details are not requested');
});
