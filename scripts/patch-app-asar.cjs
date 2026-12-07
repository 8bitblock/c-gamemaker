'use strict';
// Replaces named Launcher source files inside an existing app.asar and verifies every packaged source file.
// Prefix a name with + to add a new source file; it must not already exist in the archive.
// node scripts/patch-app-asar.cjs <app.asar> <relative source file | +new source file>...
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { pathToFileURL } = require('node:url');
(async () => {
  const [archive, ...files] = process.argv.slice(2);
  if (!archive || files.length === 0) throw new Error('Usage: patch-app-asar.cjs <app.asar> <relative source file>...');
  const source = path.resolve(__dirname, '..', 'src', 'TrainerStudio.Launcher');
  const asar = await import(pathToFileURL(path.join(source, 'node_modules', '@electron', 'asar', 'lib', 'asar.js')).href);
  const run = fs.mkdtempSync(path.join(os.tmpdir(), 'trainer-studio-asar-'));
  try {
    const staged = path.join(run, 'app');
    asar.extractAll(archive, staged);
    for (const name of files) {
      const added = name.startsWith('+'), relative = added ? name.slice(1) : name;
      const target = path.join(staged, relative);
      if (added && fs.existsSync(target)) throw new Error('The archive already has ' + relative);
      if (!added && !fs.existsSync(target)) throw new Error('The archive has no ' + relative);
      fs.copyFileSync(path.join(source, relative), target);
    }
    const packaged = path.join(run, 'app.asar');
    await asar.createPackage(staged, packaged);
    let checked = 0;
    for (const name of asar.listPackage(packaged)) {
      const relative = name.replace(/^[/\\]+/, '');
      if (relative.startsWith('node_modules') || !/\.(cjs|js|html|css)$/.test(relative)) continue;
      const original = path.join(source, relative);
      if (!fs.existsSync(original) || !fs.statSync(original).isFile()) continue;
      if (!fs.readFileSync(original).equals(asar.extractFile(packaged, relative))) throw new Error('Source mismatch: ' + relative);
      checked++;
    }
    fs.copyFileSync(packaged, archive);
    console.log(JSON.stringify({ archive, replaced: files, verifiedSourceFiles: checked }));
  } finally { fs.rmSync(run, { recursive: true, force: true }); }
})().catch(error => { console.error(error); process.exitCode = 1; });
