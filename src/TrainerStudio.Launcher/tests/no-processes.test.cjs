'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
require('./helpers/no-processes.cjs');
const childProcess = require('node:child_process');

test('isolated-test guard rejects every subprocess API before launch', async () => {
  for (const name of ['spawn', 'spawnSync', 'exec', 'execSync', 'execFile', 'execFileSync', 'fork']) {
    assert.throws(() => childProcess[name]('unused-test-command'), /Process launch blocked in isolated tests/);
  }
  const imported = await import('node:child_process');
  assert.throws(() => imported.spawn('unused-test-command'), /Process launch blocked in isolated tests/);
});
