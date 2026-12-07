'use strict';
// Compile every declared module through Maker using its registered generated helper.
const fs = require('node:fs');
const path = require('node:path');
const {WorkerBridge} = require('../src/TrainerStudio.Launcher/bridge.cjs');
const root = path.resolve(__dirname, '..');
const output = path.join(root, 'artifacts/builtin-game-helpers-20261031');
function read(file) { return JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, '')); }
async function main() {
  const [projectId, ...manifests] = process.argv.slice(2);
  if (!projectId || !manifests.length) throw Error('Usage: node scripts/compile-builtin-modules.cjs <projectId> <controls.json> ...');
  const bridge = new WorkerBridge(path.join(root, 'artifacts/current/launcher/resources/host/TrainerStudio.MakerHost.exe'), {requestTimeout:120000});
  const results = [];
  try {
    for (const manifest of manifests) for (const control of read(manifest)) {
      for (const side of ['script', 'disableScript']) {
        if (!control[side]) continue;
        const file = path.resolve(path.dirname(manifest), control[side]);
        const code = fs.readFileSync(file, 'utf8');
        const result = await bridge.request('maker.compile', {projectId, code});
        results.push({name:control.name, side, file, ...result});
        console.log(JSON.stringify({name:control.name, side, ...result}));
      }
    }
    fs.writeFileSync(path.join(output, projectId + '-compilation.json'), JSON.stringify(results, null, 2));
    if (results.some(r=>!r.success)) process.exitCode=1;
    console.log('Compiled ' + results.filter(r=>r.success).length + '/' + results.length + ' scripts through Maker.');
  } finally {await bridge.close();}
}
main().catch(error=>{console.error(error.stack);process.exitCode=1;});
