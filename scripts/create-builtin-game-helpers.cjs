'use strict';
// Superseded by consolidate-game-trainers.cjs, which owns the combined Terraria, Bloons TD6 and Barotrauma trainers.
if (!process.argv.includes("--legacy")) {
  console.error("Superseded by scripts/consolidate-game-trainers.cjs. Running this would revert the combined trainers; pass --legacy to run it anyway.");
  process.exit(1);
}
// Uses the exact same RPC as Maker's Create helper DLL button.
// Cached authoring bindings are verified locally; this does not install a game runtime.
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');
const root = path.resolve(__dirname, '..');
const data = path.join(process.env.LOCALAPPDATA, 'TrainerStudio');
const output = path.join(root, 'artifacts/builtin-game-helpers-20261031');
const bloons = '4d927eac-e9f3-4f55-8d03-1282c84c7019';
const barotrauma = '63ea5119-e5ec-4d0c-bd15-bb27a14219c1';
const key = '156057fdc4f4a0c1ae999a117fc0ea1cc593ef0d6e6904abdf29f08237c67af9';
function verify(folder) {
  const manifest = JSON.parse(fs.readFileSync(path.join(folder, 'bindings.json'), 'utf8'));
  if (manifest.key !== key) throw Error('Unexpected binding identity');
  for (const entry of manifest.files) {
    const file = path.resolve(folder, entry.relativePath);
    if (!file.startsWith(path.resolve(folder) + path.sep)) throw Error('Invalid cache path');
    const hash = crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex');
    if (hash.toUpperCase() !== entry.sha256.toUpperCase()) throw Error('Changed cache file: ' + file);
  }
  return manifest.files.length;
}
(async () => {
  fs.mkdirSync(output, { recursive: true });
  const backup = path.join(output, 'library-before.json');
  if (!fs.existsSync(backup)) fs.copyFileSync(path.join(data, 'profiles.json'), backup);
  const cached = path.join(root, '.cache/btd6-one-click-qualification/helpers/a3a45d86-5473-4c27-a0bf-c0439028f03a/il2cpp-bindings', key);
  const target = path.join(data, 'helpers', bloons, 'il2cpp-bindings', key);
  console.log('Verified ' + verify(cached) + ' cached authoring files. No download required.');
  if (!fs.existsSync(target)) fs.cpSync(cached, target, { recursive: true, errorOnExist: true });
  verify(target);
  const bridge = new WorkerBridge(path.join(root, 'artifacts/current/launcher/resources/host/TrainerStudio.MakerHost.exe'), {requestTimeout: 1800000});
  bridge.on('event', event => {
    if (event.name === 'maker.helper.progress') console.log(JSON.stringify(event));
  });
  bridge.on('diagnostic', value => console.error(value));
  try {
    for (const [name, projectId] of [['bloons', bloons], ['barotrauma', barotrauma]]) {
      console.log('Creating built-in helper: ' + name);
      const result = await bridge.request('maker.helper', {projectId, operationId: crypto.randomUUID()});
      fs.writeFileSync(path.join(output, name + '-helper.json'), JSON.stringify(result, null, 2));
      console.log(JSON.stringify({name, cancelled: result.cancelled, artifactId: result.helper?.artifactId, directory: result.helper?.directory}));
      const readiness = await bridge.request('maker.helper.runtime.inspect', {projectId});
      fs.writeFileSync(path.join(output, name + '-runtime-readiness.json'), JSON.stringify(readiness, null, 2));
      console.log(JSON.stringify({name, readiness}));
    }
  } finally { await bridge.close(); }
})().catch(error => { console.error(error.stack); process.exitCode = 1; });
