'use strict';
const fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
const {WorkerBridge}=require('../src/TrainerStudio.Launcher/bridge.cjs');
const root=path.resolve(__dirname,'..'),output=path.join(root,'artifacts/builtin-game-helpers-20261031');
const read=file=>JSON.parse(fs.readFileSync(file,'utf8').replace(/^\uFEFF/,''));
async function main(){
  const delivery=read(path.join(output,'module-delivery.json'));
  const maker=new WorkerBridge(path.join(root,'artifacts/current/launcher/resources/host/TrainerStudio.MakerHost.exe'),{requestTimeout:180000});
  const launcher=new WorkerBridge(path.join(root,'artifacts/current/launcher/resources/host/TrainerStudio.LauncherHost.exe'),{requestTimeout:180000});
  try{
    let library=await maker.request('maker.library');
    // Remove only an unchanged auto-generated example, never a user's edited starter.
    // Bloons TD6 moved to its regenerated helper; scripts/verify-bloons-launcher.cjs checks it.
    for(const name of ['barotrauma']){
      const helper=read(path.join(output,name+'-helper.json')).helper;
      const profile=(library.profiles??library).find(p=>p.id===helper.projectId);
      const starter=profile.controls.find(c=>c.id===helper.starterId);
      if(starter?.script===helper.example){
        await maker.request('maker.deleteControl',{projectId:profile.id,controlId:starter.id});
        const result=await maker.request('maker.publish',{projectId:profile.id});
        assert.equal(result.success,true);
      }
    }
    library=await maker.request('maker.reload');
    const tiles=await launcher.request('launcher.library');
    const projects=[];
    for(const expected of delivery.projects.filter(project=>project.id!=='4d927eac-e9f3-4f55-8d03-1282c84c7019')){
      const author=(library.profiles??library).find(p=>p.id===expected.id);
      const tile=tiles.trainers.find(t=>t.id===expected.id);
      assert.ok(tile?.published);assert.equal(author.archived,false);
      const player=await launcher.request('launcher.open',{id:expected.id});
      assert.equal(player.buildMatches,true);assert.equal(player.attached,false);
      assert.equal(author.controls.length,expected.moduleCount);assert.equal(player.controls.length,expected.moduleCount);
      for(const module of expected.controls){
        const saved=author.controls.find(c=>c.id===module.id),published=player.controls.find(c=>c.id===module.id);
        assert.ok(saved);assert.ok(published);assert.equal(saved.name,module.name);assert.equal(published.script,saved.script);
        assert.deepEqual(published.parameters,saved.parameters);
        assert.ok(saved.script.includes('trainer-helper:'+expected.helper));
      }
      projects.push({id:expected.id,name:author.displayName,modules:author.controls.length,helper:expected.helper,buildMatches:true,visibleInMaker:true,published:true});
    }
    const baseline=read(path.join(output,'library-before.json'));
    for(const old of baseline.profiles.filter(p=>!delivery.projects.some(x=>x.id===p.id)))assert.deepEqual((library.profiles??library).find(p=>p.id===old.id),old);
    const processes=await maker.request('maker.processes');
    const games=processes.filter(p=>['BloonsTD6','Barotrauma'].includes(p.name)).map(p=>({name:p.name,path:p.executablePath,pid:p.processId}));
    const report={projects,games,preservedProjects:baseline.profiles.filter(p=>!delivery.projects.some(x=>x.id===p.id)).map(p=>p.displayName),warnings:tiles.warnings,gameplayEffectsTested:false};
    fs.writeFileSync(path.join(output,'final-verification.json'),JSON.stringify(report,null,2));
    console.log(JSON.stringify(report,null,2));
  }finally{await maker.close();await launcher.close();}
}
main().catch(error=>{console.error(error.stack);process.exitCode=1;});
