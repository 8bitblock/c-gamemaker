'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const check = require('../validation.cjs');
const id = '8b778e4a-8173-4be1-94ed-29b365b7909e';

test('drawing renderer selection supports Direct3D 9/9Ex alongside DX11, DX12 and OpenGL', () => {
  for (const renderer of ['auto', 'directx9', 'directx11', 'directx12', 'opengl']) {
    const input = { id, sessionId: id, renderer };
    assert.deepEqual(check.drawingMode(input), input);
  }
  for (const renderer of ['directx10', 'vulkan', '', 9])
    assert.throws(() => check.drawingMode({ id, sessionId: id, renderer }));
});
test('only trainer identifiers cross the renderer boundary', () => {
  assert.deepEqual(check.selection({ id, executable: 'bad.exe', script: 'arbitrary code' }), { id });
  for (const value of ['../secrets', null, '', 4]) assert.throws(() => check.selection({ id: value }));
});
test('HUSTLE restart requires explicit confirmation bound to an exact PID and start time', () => {
  const target = { processId: 72, startTimeUtcTicks: '639284523103285211' };
  assert.deepEqual(check.hustleStart({ id, unwanted: 'ignore' }), { id });
  assert.deepEqual(check.hustleStart({ id, ...target, closeExisting: true, executable: 'ignore.exe' }), { id, ...target, closeExisting: true });
  for (const value of [{ id, ...target }, { id, closeExisting: true }, { id, startTimeUtcTicks: target.startTimeUtcTicks },
    { id, ...target, closeExisting: 'yes' }, { id, closeExisting: true, processId: 2, startTimeUtcTicks: 639284523103285200 }])
    assert.throws(() => check.hustleStart(value));
});
test('process identities retain exact 64-bit start times', () => {
  const startTimeUtcTicks = '639285698118342513';
  assert.deepEqual(check.attachment({ id, processId: 123, startTimeUtcTicks }), { id, processId: 123, startTimeUtcTicks });
  assert.throws(() => check.attachment({ id, processId: 123, startTimeUtcTicks: Number(startTimeUtcTicks) }));
  assert.throws(() => check.attachment({ id, processId: -1, startTimeUtcTicks }));
});
test('control requests cannot supply executable recipes or scripts', () => {
  assert.deepEqual(check.control({ id, controlId: id, value: '12.5', recipe: { address: 44 }, script: 'code' }), { id, controlId: id, value: '12.5' });
  assert.throws(() => check.control({ id, controlId: id, value: 'x'.repeat(101) }));
});

test('script toggle requests accept only a boolean desired state', () => {
  assert.deepEqual(check.control({ id, controlId: id, enabled: false, disableScript: 'bad code' }), { id, controlId: id, enabled: false });
  assert.deepEqual(check.control({ id, controlId: id, enabled: true }), { id, controlId: id, enabled: true });
  for (const enabled of ['true', 1, null, {}]) assert.throws(() => check.control({ id, controlId: id, enabled }));
});
test('hotkeys normalize supported modifiers and reject unknown sequences', () => {
  assert.equal(check.accelerator('Ctrl+Shift+F1'), 'Control+Shift+F1');
  assert.equal(check.accelerator('alt + a'), 'Alt+A');
  assert.equal(check.accelerator('Control+Control+F1'), null);
  assert.equal(check.accelerator('Command+F1'), null);
  assert.equal(check.accelerator('F999'), null);
});

test('script inputs retain 64-bit strings and cannot carry definitions or executable source', () => {
  const request = check.control({ id, controlId: id, inputs: { amount: '18446744073709551615', item: '\"; throw new Error();' }, parameters: [{ key: 'bad' }], script: 'bad' });
  assert.equal(request.inputs.amount, '18446744073709551615');
  assert.equal(request.inputs.item, '\"; throw new Error();');
  assert.equal(request.parameters, undefined); assert.equal(request.script, undefined);
  for (const inputs of [null, [], { amount: 18446744073709551615 }, { 'bad key': '1' }, { amount: 'x'.repeat(513) }])
    assert.throws(() => check.control({ id, controlId: id, inputs }));
});

test('image requests name a local pack and key that can never form a path', () => {
  assert.deepEqual(check.imageRequest({ pack: 'hitman-story-tiles', key: '00471174872626f8', extra: 1 }), { pack: 'hitman-story-tiles', key: '00471174872626f8' });
  for (const value of [null, {}, { pack: '../x', key: 'a' }, { pack: 'Tiles', key: 'a' }, { pack: 'tiles', key: '../a' }, { pack: 'tiles', key: 'a/b' },
    { pack: 'tiles', key: 'a\b' }, { pack: 'tiles', key: '' }, { pack: 'tiles', key: 'x'.repeat(129) }, { pack: 'tiles', key: 1 }])
    assert.throws(() => check.imageRequest(value));
});
