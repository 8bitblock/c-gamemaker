'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.join(__dirname, 'helpers/maker-host.cjs'), 'utf8');
const repository = path.resolve(__dirname, '../../..');
const build = (category, project, configuration, extension = '.exe') => path.join(repository, category, project, 'bin', configuration, 'net10.0-windows', project + extension);

function select(environment, files) {
  const module = { exports: {} };
  vm.runInNewContext(source, {
    __dirname: path.join(__dirname, 'helpers'), module, process: { platform: 'win32', env: environment },
    require(name) {
      if (name === 'node:fs') return { existsSync: file => files.includes(file) };
      if (name === '../../bridge.cjs') return { WorkerBridge: class { constructor() { throw new Error('Selection must not start a worker.'); } } };
      return require(name);
    }
  });
  return module.exports;
}

test('published Maker tests use the explicit host and packaged workers even when Debug builds exist', () => {
  const host = path.join(repository, 'artifacts/maker-host/TrainerStudio.MakerHost.exe');
  const worker = path.join(path.dirname(host), 'workers/memory/TrainerStudio.TrainerWorker.exe');
  const selected = select({ TRAINER_STUDIO_TEST_MAKER_HOST: host, TRAINER_STUDIO_TEST_CONFIGURATION: 'Release' }, [
    host, worker, build('src', 'TrainerStudio.MakerHost', 'Debug'), build('src', 'TrainerStudio.TrainerWorker', 'Debug'),
    build('tests', 'TrainerStudio.MemoryFixture', 'Debug', '.dll'), build('tests', 'TrainerStudio.MemoryFixture', 'Release', '.dll')
  ]);
  assert.equal(selected.available, true);
  assert.equal(selected.host, host);
  assert.equal(selected.fixtureExecutable, build('tests', 'TrainerStudio.MemoryFixture', 'Release'));
  assert.equal(selected.worker('memory', 'TrainerStudio.TrainerWorker'), worker);
});

test('an explicit test configuration never borrows a Debug fixture or worker', () => {
  const host = path.join(repository, 'artifacts/maker-host/TrainerStudio.MakerHost.exe');
  const selected = select({ TRAINER_STUDIO_TEST_MAKER_HOST: host, TRAINER_STUDIO_TEST_CONFIGURATION: 'Release' }, [
    host, build('tests', 'TrainerStudio.MemoryFixture', 'Debug', '.dll'), build('src', 'TrainerStudio.DebugWorker', 'Debug')
  ]);
  assert.equal(selected.available, false);
  assert.equal(selected.fixtureExecutable, undefined);
  assert.equal(selected.worker('debug-x64', 'TrainerStudio.DebugWorker'), undefined);
});

test('a missing explicit published host does not fall back to a local build', () => {
  const host = path.join(repository, 'missing/TrainerStudio.MakerHost.exe');
  const selected = select({ TRAINER_STUDIO_TEST_MAKER_HOST: host }, [
    build('src', 'TrainerStudio.MakerHost', 'Debug'), build('tests', 'TrainerStudio.MemoryFixture', 'Debug', '.dll')
  ]);
  assert.equal(selected.host, host);
  assert.equal(selected.available, false);
});
