'use strict';
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { WorkerBridge } = require('../../bridge.cjs');
const repository = path.resolve(__dirname, '../../../..');
const configurations = process.env.TRAINER_STUDIO_TEST_CONFIGURATION ? [process.env.TRAINER_STUDIO_TEST_CONFIGURATION] : ['Debug', 'Release'];
const built = (category, project, extension = '.exe') => configurations.map(configuration =>
  path.join(repository, category, project, 'bin', configuration, 'net10.0-windows', project + extension)).find(fs.existsSync);
const host = process.env.TRAINER_STUDIO_TEST_MAKER_HOST
  ? path.resolve(process.env.TRAINER_STUDIO_TEST_MAKER_HOST)
  : built('src', 'TrainerStudio.MakerHost');
const fixture = built('tests', 'TrainerStudio.MemoryFixture', '.dll');
const fixtureExecutable = fixture && path.join(path.dirname(fixture), 'TrainerStudio.MemoryFixture.exe');
function worker(folder, project) {
  const packaged = host && path.join(path.dirname(host), 'workers', folder, project + '.exe');
  return packaged && fs.existsSync(packaged) ? packaged : built('src', project);
}
const available = process.platform === 'win32' && !!host && fs.existsSync(host) && !!fixture;
function startMaker(t) {
  if (!available) throw new Error('Build MakerHost and MemoryFixture before running Maker integration tests.');
  const prefix = path.join(os.tmpdir(), 'trainer-maker-rpc-');
  const directory = fs.mkdtempSync(prefix), targetDirectory = path.join(directory, 'fixture');
  fs.mkdirSync(targetDirectory);
  const target = path.join(targetDirectory, path.basename(fixture)); fs.copyFileSync(fixture, target);
  const nativeSource = path.join(path.dirname(fixture), 'TrainerStudio.MemoryFixture.exe');
  const nativeTarget = path.join(targetDirectory, 'TrainerStudio.MemoryFixture.exe');
  if (fs.existsSync(nativeSource)) fs.copyFileSync(nativeSource, nativeTarget);
  const previous = process.env.TRAINER_STUDIO_DATA_ROOT;
  let bridge;
  try {
    process.env.TRAINER_STUDIO_DATA_ROOT = path.join(directory, 'data');
    bridge = new WorkerBridge(host, { requestTimeout: 120000 });
  } finally {
    if (previous === undefined) delete process.env.TRAINER_STUDIO_DATA_ROOT; else process.env.TRAINER_STUDIO_DATA_ROOT = previous;
  }
  t.after(async () => {
    await bridge.close();
    const resolved = path.resolve(directory);
    if (!resolved.startsWith(path.resolve(prefix)) || path.dirname(resolved) !== path.resolve(os.tmpdir())) throw new Error('Refusing to remove a non-test directory.');
    fs.rmSync(resolved, { recursive: true, force: true });
  });
  return { bridge, directory, target, nativeTarget, request: (method, parameters) => bridge.request(method, parameters) };
}
module.exports = { available, startMaker, repository, host, fixtureExecutable, worker };
