'use strict';
// Superseded by consolidate-game-trainers.cjs, which owns the combined Terraria, Bloons TD6 and Barotrauma trainers.
if (!process.argv.includes("--legacy")) {
  console.error("Superseded by scripts/consolidate-game-trainers.cjs. Running this would revert the combined trainers; pass --legacy to run it anyway.");
  process.exit(1);
}
// Saves helper-backed modules through Maker's normal APIs. --apply also publishes.
// Never installs a game loader or invokes a gameplay action.
const fs=require('node:fs'), path=require('node:path'), crypto=require('node:crypto'), assert=require('node:assert/strict');
const {WorkerBridge}=require('../src/TrainerStudio.Launcher/bridge.cjs');
const root=path.resolve(__dirname,'..');
const output=path.join(root,'artifacts/builtin-game-helpers-20261031');
const data=path.join(process.env.LOCALAPPDATA,'TrainerStudio');
const read=file=>JSON.parse(fs.readFileSync(file,'utf8').replace(/^\uFEFF/,''));
// Bloons TD6 modules use the regenerated helper; install them with scripts/install-bloons-workshop.cjs.
const projects=[
  {key:'barotrauma',id:'63ea5119-e5ec-4d0c-bd15-bb27a14219c1',name:'Barotrauma - Expedition Workshop',manifests:['trainers/Barotrauma.Extended/Builtin/controls.json']}
];
function stableId(project,name){const h=crypto.createHash('sha256').update(project+'\n'+name).digest('hex').slice(0,32);return `${h.slice(0,8)}-${h.slice(8,12)}-${h.slice(12,16)}-${h.slice(16,20)}-${h.slice(20)}`;}
async function main(){
  const apply=process.argv.includes('--apply');
  const baseline=read(path.join(output,'library-before.json'));
  const bridge=new WorkerBridge(path.join(root,'artifacts/current/launcher/resources/host/TrainerStudio.MakerHost.exe'),{requestTimeout:180000});
  const report={applied:false,projects:[],liveActionsExecuted:false};
  try{
    const library=await bridge.request('maker.library');
    const profiles=library.profiles??library;
    // Compile both complete replacements before saving either one.
    for(const spec of projects){
      const helper=read(path.join(output,spec.key+'-helper.json')).helper;
      const profile=profiles.find(p=>p.id===spec.id);
      if(!profile)throw Error('Missing Maker project '+spec.id);
      const controls=[],names=new Set();
      for(const relative of spec.manifests){
        const manifest=path.join(root,relative);
        for(const item of read(manifest)){
          if(names.has(item.name))throw Error('Duplicate module '+item.name);
          names.add(item.name);
          const script=fs.readFileSync(path.resolve(path.dirname(manifest),item.script),'utf8');
          const disableScript=item.disableScript?fs.readFileSync(path.resolve(path.dirname(manifest),item.disableScript),'utf8'):'';
          for(const code of [script,...(disableScript?[disableScript]:[])]){
            if(!code.includes('trainer-helper:'+helper.artifactId))throw Error('Module does not reference current generated helper: '+item.name);
            if(/BloonsTD6\.Workshop|Barotrauma\.ExtendedClient|new ProtectedBtdMatch/.test(code))throw Error('Non-builtin route in '+item.name);
            const result=await bridge.request('maker.compile',{projectId:spec.id,code});
            if(!result.success)throw Error(item.name+': '+JSON.stringify(result.diagnostics));
          }
          const inputs=await bridge.request('maker.inputs.preview',{code:script,disableCode:disableScript,scriptDefinesInputs:true});
          const id=stableId(spec.id,item.name);
          const previous=profile.controls.find(c=>c.id===id);
          controls.push({id,name:item.name,kind:disableScript?'ScriptToggle':'Script',script,disableScript,
            timeoutSeconds:item.timeoutSeconds??60,hotkey:previous?.hotkey??item.hotkey??'',
            scriptDefinesInputs:true,parameters:inputs.parameters??[]});
          console.log('Compiled: '+item.name);
        }
      }
      if(controls.length<15)throw Error(spec.name+' must have at least 15 actual action modules.');
      const readiness=await bridge.request('maker.helper.runtime.inspect',{projectId:spec.id});
      fs.writeFileSync(path.join(output,spec.key+'-runtime-readiness.json'),JSON.stringify(readiness,null,2));
      report.projects.push({id:spec.id,name:spec.name,moduleCount:controls.length,helper:helper.artifactId,controls:controls.map(c=>({id:c.id,name:c.name,hotkey:c.hotkey})),readiness});
      spec.prepared={profile,controls,helper};
    }
    if(apply){
      const backup=path.join(output,'library-before-modules.json');
      if(!fs.existsSync(backup))fs.copyFileSync(path.join(data,'profiles.json'),backup);
      for(const spec of projects){
        const {profile,controls,helper}=spec.prepared;
        for(const control of controls)await bridge.request('maker.saveControl',{projectId:spec.id,control});
        // Remove only the exact, unchanged controls from the old generated package.
        const old=baseline.profiles.find(p=>p.id===spec.id);
        for(const obsolete of old?.controls??[]){
          const current=profile.controls.find(c=>c.id===obsolete.id);
          if(current&&JSON.stringify(current)===JSON.stringify(obsolete))await bridge.request('maker.deleteControl',{projectId:spec.id,controlId:obsolete.id});
        }
        // Once real modules exist, omit the unchanged empty starter from the trainer controls.
        const starter=profile.controls.find(c=>c.id===helper.starterId);
        if(starter?.script===helper.example)await bridge.request('maker.deleteControl',{projectId:spec.id,controlId:starter.id});
        await bridge.request('maker.project.save',{projectId:spec.id,displayName:spec.name,
          executablePath:profile.executablePath,launchExecutablePath:profile.executablePath,launchArguments:'',
          workingDirectory:path.dirname(profile.executablePath),iconPath:profile.iconPath,sourceRoot:profile.sourceRoot,
          backend:profile.backend,monoEndpoint:profile.monoEndpoint});
        const published=await bridge.request('maker.publish',{projectId:spec.id});
        if(!published.success)throw Error(published.message);
        console.log(published.message);
      }
      const current=await bridge.request('maker.reload');
      for(const old of baseline.profiles.filter(p=>!projects.some(s=>s.id===p.id)))assert.deepEqual((current.profiles??current).find(p=>p.id===old.id),old,'Unrelated project changed');
      for(const spec of projects){
        const saved=(current.profiles??current).find(p=>p.id===spec.id);
        assert.equal(saved.archived,false,'Project must remain visible in Maker');
        for(const expected of spec.prepared.controls){
          const actual=saved.controls.find(c=>c.id===expected.id);
          assert.ok(actual,'Saved module is missing: '+expected.name);
          for(const field of ['name','kind','script','disableScript','hotkey','parameters','scriptDefinesInputs'])assert.deepEqual(actual[field],expected[field],expected.name+': saved '+field+' differs');
        }
      }
      report.applied=true;
    }
    fs.writeFileSync(path.join(output,apply?'module-delivery.json':'module-preview.json'),JSON.stringify(report,null,2));
    console.log(JSON.stringify({applied:report.applied,projects:report.projects.map(p=>({name:p.name,modules:p.moduleCount})),liveActionsExecuted:false}));
  }finally{await bridge.close();}
}
main().catch(error=>{console.error(error.stack);process.exitCode=1;});
