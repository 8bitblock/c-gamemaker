'use strict';
const fs = require('node:fs/promises');
const path = require('node:path');
const { pathToFileURL } = require('node:url');

// Package only the player application. There is no editor, Monaco, or npm dependency in this ASAR.
(async () => {
  const [source, staging, destination] = process.argv.slice(2).map(value => path.resolve(value));
  if (!source || !staging || !destination) throw new Error('Expected Launcher source, a new staging folder, and destination app.asar.');
  await fs.mkdir(staging, { recursive: false });
  const original = JSON.parse(await fs.readFile(path.join(source, 'package.json'), 'utf8'));
  await fs.writeFile(path.join(staging, 'package.json'), JSON.stringify({ name: 'trainer-portable-player', version: original.version,
    description: 'Portable Trainer Launcher', main: 'portable-entry.cjs', author: original.author, license: original.license }));
  for (const name of await fs.readdir(source)) if (name.endsWith('.cjs')) await fs.copyFile(path.join(source, name), path.join(staging, name));
  await fs.cp(path.join(source, 'renderer'), path.join(staging, 'renderer'), { recursive: true });
  await fs.cp(path.join(source, 'shared'), path.join(staging, 'shared'), { recursive: true });
  await fs.cp(path.join(source, 'drawing'), path.join(staging, 'drawing'), { recursive: true });
  await fs.writeFile(path.join(staging, 'portable-entry.cjs'), `'use strict';\nif (process.env.TRAINER_STUDIO_PORTABLE === '1') require('./main.cjs');\nelse { const { app, dialog } = require('electron'); app.whenReady().then(() => { dialog.showErrorBox('Trainer Launcher', 'Open the built portable EXE to start this player.'); app.quit(); }); }\n`);
  const asar = await import(pathToFileURL(path.join(source, 'node_modules', '@electron', 'asar', 'lib', 'asar.js')).href);
  await asar.createPackage(staging, destination);
})().catch(error => { process.stderr.write(error.stack + '\n'); process.exitCode = 1; });
