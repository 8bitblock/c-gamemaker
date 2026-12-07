'use strict';
// Maker's own Barotrauma startup helper. This path does not use or install BepInEx.
const fs=require('node:fs'),path=require('node:path');
const {WorkerBridge}=require('../src/TrainerStudio.Launcher/bridge.cjs');
const root=path.resolve(__dirname,'..'),projectId='63ea5119-e5ec-4d0c-bd15-bb27a14219c1';
async function main(){
  const bridge=new WorkerBridge(path.join(root,'artifacts/current/launcher/resources/host/TrainerStudio.MakerHost.exe'),{requestTimeout:120000});
  try{
    const before=await bridge.request('maker.helper.runtime.inspect',{projectId});
    if(before.runtime!=='Barotrauma'||!before.canInstall)throw Error(before.message);
    const result=await bridge.request('maker.helper.runtime.install',{projectId});
    console.log(JSON.stringify(result));
    fs.writeFileSync(path.join(root,'artifacts/builtin-game-helpers-20261031/barotrauma-runtime-setup.json'),JSON.stringify(result,null,2));
    if(!result.installed)throw Error('Maker did not report installed runtime.');
    const library=await bridge.request('maker.library');
    const profile=(library.profiles??library).find(p=>p.id===projectId);
    await bridge.request('maker.project.save',{projectId,displayName:profile.displayName,
      executablePath:profile.executablePath,launchExecutablePath:profile.executablePath,launchArguments:'',
      workingDirectory:path.dirname(profile.executablePath),iconPath:profile.iconPath,sourceRoot:profile.sourceRoot,
      backend:profile.backend,monoEndpoint:profile.monoEndpoint});
    console.log(JSON.stringify(await bridge.request('maker.launch',{projectId})));
  }finally{await bridge.close();}
}
main().then(()=>process.exit(0)).catch(error=>{console.error(error.stack);process.exit(1);});
