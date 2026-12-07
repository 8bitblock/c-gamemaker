'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { readPackImage, writePack } = require('../image-pack.cjs');

test('image packs return bounded data URLs for known keys only', async t => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'image-pack-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const first = Buffer.from([0xff, 0xd8, 0xff, 0xe0, 1, 2, 3]), second = Buffer.from([0xff, 0xd8, 0xff, 0xdb, 9]);
  writePack(path.join(root, 'tiles.pack'), 'image/jpeg', [['00471174872626f8', first], ['0000000000000001', second]]);
  assert.equal(await readPackImage(root, 'tiles', '00471174872626f8'), 'data:image/jpeg;base64,' + first.toString('base64'));
  assert.equal(await readPackImage(root, 'tiles', '0000000000000001'), 'data:image/jpeg;base64,' + second.toString('base64'));
  assert.equal(await readPackImage(root, 'tiles', 'missing'), null, 'unknown keys have no image');
  assert.equal(await readPackImage(root, 'tiles', 'constructor'), null, 'prototype names are not entries');
  assert.equal(await readPackImage(root, 'absent', '00471174872626f8'), null, 'a missing pack falls back to plain tiles');
});

test('damaged or hostile packs never read outside their data', async t => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'image-pack-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const pack = (name, mime, entries, data = Buffer.alloc(4)) => {
    const index = Buffer.from(JSON.stringify({ mime, entries })), head = Buffer.alloc(12);
    head.write('TSIMGPK1', 0, 'latin1'); head.writeUInt32LE(index.length, 8);
    fs.writeFileSync(path.join(root, name + '.pack'), Buffer.concat([head, index, data]));
  };
  pack('outside', 'image/jpeg', { a: [2, 100] });
  pack('negative', 'image/jpeg', { a: [-1, 2] });
  pack('fraction', 'image/jpeg', { a: [0.5, 2] });
  pack('svg', 'image/svg+xml', { a: [0, 4] });
  fs.writeFileSync(path.join(root, 'magic.pack'), Buffer.from('NOTAPACK0000'));
  for (const name of ['outside', 'negative', 'fraction', 'svg', 'magic']) assert.equal(await readPackImage(root, name, 'a'), null, name);
  pack('valid', 'image/png', { a: [1, 2] }, Buffer.from([0, 7, 8, 0]));
  assert.equal(await readPackImage(root, 'valid', 'a'), 'data:image/png;base64,' + Buffer.from([7, 8]).toString('base64'));
});
