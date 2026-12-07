'use strict';
// Read-only runtime probe using the installed games and Maker's normal attach/run APIs.
const fs=require('node:fs'), path=require('node:path');
const {WorkerBridge}=require('../src/TrainerStudio.Launcher/bridge.cjs');
const root=path.resolve(__dirname,'..');
const output=path.join(root,'artifacts/builtin-game-helpers-20261031');
async function main(){
  const bridge=new WorkerBridge(path.join(root,'artifacts/current/launcher/resources/host/TrainerStudio.MakerHost.exe'),{requestTimeout:120000});
  const report=[];
  const barRuntime=process.argv.includes('--bar-runtime');
  try{
    const targets=barRuntime ? [['barotrauma','Log("Game-thread method connected; multiplayer: " + (game.Types.GameMain.get_NetworkMember() != null)); Log("Session loaded: " + (game.Types.GameMain.get_GameSession() != null));']] : [
      ['barotrauma','Log("Read-only FPS flag: " + game.Types.GameMain.ShowFPS);'],
      ['bloons','var match = game.Types.InGame.instance; Log(match == null ? "No match loaded." : "Match reference read.");']
    ];
    for(const [name,body] of targets){
      const helper=JSON.parse(fs.readFileSync(path.join(output,name+'-helper.json'),'utf8')).helper;
      const code=helper.example+'\n'+body;
      const compile=await bridge.request('maker.compile',{projectId:helper.projectId,code});
      if(!compile.success){report.push({name,compile});continue;}
      const attach=await bridge.request('maker.attach',{projectId:helper.projectId});
      const events=[];
      let finish, timer;
      const completed=new Promise(resolve=>{finish=resolve;timer=setTimeout(()=>resolve({timeout:true}),45000);});
      const listener=event=>{
        events.push(event);
        if(event.name==='script.state'&&!event.data.running&&event.data.state!=='idle') finish(event.data);
      };
      bridge.on('event',listener);
      const started=await bridge.request('maker.run',{projectId:helper.projectId,code,timeoutSeconds:30});
      const result=await completed;
      clearTimeout(timer);bridge.off('event',listener);
      report.push({name,compile,attach,started,result,events});
      console.log(JSON.stringify({name,target:attach.target,result,events}));
      await bridge.request('maker.detach');
    }
  }finally{fs.writeFileSync(path.join(output,barRuntime?'barotrauma-runtime-probe.json':'live-readonly-probes.json'),JSON.stringify(report,null,2));await bridge.close();}
}
main().catch(error=>{console.error(error.stack);process.exitCode=1;});
