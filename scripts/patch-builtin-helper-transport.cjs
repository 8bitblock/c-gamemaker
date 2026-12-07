'use strict';
const fs=require('node:fs'),path=require('node:path'),{pathToFileURL}=require('node:url');
const root=path.resolve(__dirname,'..');
async function main(){
  const asar=await import(pathToFileURL(path.join(root,'src/TrainerStudio.Launcher/node_modules/@electron/asar/lib/asar.js')).href);
  const archive=path.join(root,'artifacts/current/launcher/resources/app.asar');
  const output=path.join(root,'artifacts/builtin-game-helpers-20261031');
  const source=fs.readFileSync(path.join(root,'src/TrainerStudio.Launcher/bridge.cjs'));
  if(asar.extractFile(archive,'bridge.cjs').equals(source)){console.log('Packaged transport already matches.');return;}
  const backup=path.join(output,'app-before-unicode.asar');
  if(fs.existsSync(backup))throw Error('Backup already exists; review previous patch before replacing.');
  fs.copyFileSync(archive,backup);
  const stage=fs.mkdtempSync(path.join(output,'transport-'));
  const app=path.join(stage,'app'),candidate=path.join(stage,'app.asar');
  asar.extractAll(archive,app);
  fs.writeFileSync(path.join(app,'bridge.cjs'),source);
  await asar.createPackage(app,candidate);
  const names=asar.listPackage(archive).map(n=>n.replace(/^[/\\]+/,''));
  let unchanged=0;
  for(const name of names){
    if(!('size' in asar.statFile(archive,name)))continue;
    if(name==='bridge.cjs')continue;
    if(!asar.extractFile(archive,name).equals(asar.extractFile(candidate,name)))throw Error('Unexpected changed entry '+name);
    unchanged++;
  }
  fs.copyFileSync(candidate,archive);
  console.log(JSON.stringify({changed:['bridge.cjs'],unchanged,backup}));
}
main().catch(error=>{console.error(error.stack);process.exitCode=1;});
