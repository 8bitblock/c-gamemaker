'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { isMakerMode } = require('../maker/mode.cjs');

test('the executable name or --maker selects Maker; everything else stays Launcher', () => {
  assert.equal(isMakerMode({ execPath: 'C:\\Apps\\launcher\\Trainer Maker.exe', argv: [] }), true);
  assert.equal(isMakerMode({ execPath: 'C:\\Apps\\launcher\\TRAINER MAKER.EXE', argv: [] }), true);
  assert.equal(isMakerMode({ execPath: 'C:\\dev\\electron.exe', argv: ['electron.exe', '.', '--maker'] }), true);
  assert.equal(isMakerMode({ execPath: 'C:\\Apps\\launcher\\Trainer Launcher.exe', argv: ['x', '--profile', 'abc'] }), false);
  assert.equal(isMakerMode({}), false);
  assert.equal(isMakerMode(undefined), false);
});

test('the package entry dispatches between the two apps and Maker only exposes its listed backend methods', () => {
  const manifest = JSON.parse(fs.readFileSync(path.join(__dirname, '..', 'package.json'), 'utf8'));
  assert.equal(manifest.main, 'index.cjs');
  assert.equal(manifest.dependencies['monaco-editor'], '0.57.0', 'pin the editor exactly');
  const main = fs.readFileSync(path.join(__dirname, '..', 'maker', 'main.cjs'), 'utf8');
  assert.match(main, /if \(!request \|\| typeof request\.method !== 'string' \|\| !METHODS\.has\(request\.method\)\)/);
  assert.match(main, /sandbox: true/); assert.match(main, /contextIsolation: true/); assert.match(main, /nodeIntegration: false/);
  const page = fs.readFileSync(path.join(__dirname, '..', 'maker', 'index.html'), 'utf8');
  assert.match(page, /default-src 'none'; script-src 'self';/, 'Maker scripts load only from the package');
});
