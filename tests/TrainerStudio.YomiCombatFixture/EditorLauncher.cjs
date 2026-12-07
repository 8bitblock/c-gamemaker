'use strict';
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const { setTimeout: delay } = require('node:timers/promises');
const { WorkerBridge } = require('../../src/TrainerStudio.Launcher/bridge.cjs');
const root = path.resolve(__dirname, '../..');
const [runFolder, mode, argument] = process.argv.slice(2);
if (!runFolder || !['start', 'launch', 'open', 'attach'].includes(mode)) throw Error('Use EditorLauncher.cjs <prepared run folder> start <editable ZIP> | launch | open [seat] | attach.');
const run = path.resolve(runFolder);
const host = path.join(root, 'artifacts/current/launcher/resources/host');
const store = path.join(run, 'maker-data');
const stateFile = path.join(run, 'publication.json');
const gamePath = path.join(run, 'game/YourOnlyMoveIsHUSTLE.exe');
const hash = name => crypto.createHash('sha256').update(fs.readFileSync(name)).digest('hex');
Object.assign(process.env, {
  APPDATA: path.join(run, 'roaming'), LOCALAPPDATA: path.join(run, 'local'),
  TEMP: path.join(run, 'local/Temp'), TMP: path.join(run, 'local/Temp'),
  TRAINER_STUDIO_PORTABLE: '1', TRAINER_STUDIO_DATA_ROOT: store,
  TRAINER_STUDIO_STATE_ROOT: path.join(run, 'state'), YOMI_EDITOR_TRIAL: run.replaceAll('\\', '/')
});

async function main() {
  let project;
  if (mode === 'start') {
    assert.ok(argument, 'Supply the editable project containing the shipping companion and editor action.');
    const sourceArchive = path.resolve(argument);
    const archive = path.join(run, 'tested-project.trainer.zip');
    fs.copyFileSync(sourceArchive, archive, fs.constants.COPYFILE_EXCL);
    const maker = new WorkerBridge(path.join(host,'TrainerStudio.MakerHost.exe'),{requestTimeout:150000});
    try {
      const profile = await maker.request('maker.project.import',{path:archive,executablePath:gamePath});
      const action = profile.controls.find(c => c.name === 'Edit combat boxes and timing (singleplayer)');
      assert.ok(action?.script.includes('combat-open'), 'Expected the production combat editor control in this package.');
      assert.equal(hash(gamePath), '9cb277ae5c9d1c89058426270cdc0c58e22a4d9b148ac3aebf1fe20b50a62bfd');
      await maker.request('maker.acceptBuild',{projectId:profile.id});
      const published = await maker.request('maker.publish',{projectId:profile.id});
      assert.ok(published.success,published.message);
      const asset = profile.files.find(f => f.relativePath.toLowerCase() === 'yomisession.exe');
      const client = profile.files.find(f => path.basename(f.relativePath).toLowerCase() === 'yomimakerclient.dll');
      assert.ok(asset && client);
      project = {id:profile.id,archive,archiveSha256:hash(archive),actionId:action.id,actionName:action.name,
        actionSha256:crypto.createHash('sha256').update(action.script).digest('hex'),parameters:action.parameters,
        companion:asset.storedPath,companionSha256:hash(asset.storedPath),client:client.storedPath,clientSha256:hash(client.storedPath)};
      fs.writeFileSync(stateFile,JSON.stringify(project,null,2));
    } finally {await maker.close();}
  } else {
    project = JSON.parse(fs.readFileSync(stateFile,'utf8'));
  }
  const launcher = new WorkerBridge(path.join(host,'TrainerStudio.LauncherHost.exe'),{requestTimeout:120000});
  const events = [];
  launcher.on('event', e=>events.push(e));
  try {
    if (mode === 'start' || mode === 'launch') {
      const launched = await launcher.request('launcher.launch',{id:project.id});
      assert.ok(launched.success,launched.message);
    }
    const view = await launcher.request('launcher.open',{id:project.id});
    assert.ok(view.buildMatches && view.matches.length===1,'A single matching private stock game is required.');
    const {processId,startTimeUtcTicks} = view.matches[0];
    const attached = await launcher.request('launcher.attach',{id:project.id,processId,startTimeUtcTicks});
    assert.ok(attached.memory?.attached);
    fs.writeFileSync(path.join(run,'target.json'),JSON.stringify({processId,startTimeUtcTicks,gamePath},null,2));
    if (mode==='open') {
      const seat = Number(argument||1);
      assert.ok(seat===1||seat===2);
      const inputKey = project.parameters[0]?.key || 'side';
      const request = {id:project.id,controlId:project.actionId,inputs:{[inputKey]:String(seat)}};
      await launcher.request('launcher.activate',request);
      const deadline=Date.now()+65000;
      let done;
      while(!done && Date.now()<deadline) {
        await delay(50);
        done=events.find(e=>e.name==='launcher.scriptRun' && e.data.status && /^(completed|failed|stopped|cancelled)$/.test(e.data.status.state));
      }
      const receipt={utc:new Date().toISOString(),processId,request,events:events.filter(e=>['launcher.scriptLog','launcher.scriptObservation'].includes(e.name)),status:done?.data.status};
      fs.appendFileSync(path.join(run,'action-receipts.jsonl'),JSON.stringify(receipt)+'\n');
      assert.equal(receipt.status?.state,'completed',JSON.stringify(receipt));
    }
    console.log(JSON.stringify({mode,processId,project:project.id,attached:true,companion:project.companion}));
  } finally {await launcher.close();}
}
main().catch(e=>{console.error(e);process.exitCode=1;});
