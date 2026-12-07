'use strict';
// Preview in an isolated library, or update one project using revision-checked Maker RPCs.
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { execFileSync } = require('node:child_process');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');
const { readOptionBody, bindOption, helperClass } = require('./builtin-option-source.cjs');
const { matchingYomiPublication, updateYomiPublication } = require('./yomi-publication-replicas.cjs');

const repository = path.resolve(__dirname, '..');
const packageRoot = path.resolve(process.env.TRAINER_STUDIO_PACKAGE_ROOT || path.join(repository, 'artifacts', 'current'));
const hostDir = path.resolve(process.env.TRAINER_STUDIO_MAKER_HOST_DIR || path.join(packageRoot, 'launcher', 'resources', 'host'));
const games = {
  ror2: { title: 'Risk of Rain 2', folder: 'Risk of Rain 2', exe: 'Risk of Rain 2.exe', source: 'RiskOfRain2',
    marker: 'Risk of Rain 2_Data/Managed/RoR2.dll', manifests: ['survivor.json', 'inventory.json', 'run.json'], backup: 'risk-of-rain-2' },
  ksp: { title: 'Kerbal Space Program', folder: 'Kerbal Space Program', exe: 'KSP_x64.exe', source: 'KerbalSpaceProgram',
    marker: 'KSP_x64_Data/Managed/Assembly-CSharp.dll' },
  battleship: { title: "Hasbro's BATTLESHIP", folder: "Hasbro's BATTLESHIP", exe: 'Battleship.exe', source: 'HasbroBattleship',
    marker: 'Battleship_Data/Managed/Battleship.dll' },
  hitman: { title: 'Hitman WoA', folder: 'HITMAN 3', exe: 'Retail/HITMAN3.exe', source: 'HitmanWoA',
    marker: '../Runtime', runtime: 'HitmanGlacier', retirements: 'retired-controls.json', previousOptions: 'previous-options.json' },
  hunter: { title: 'theHunter: Call of the Wild', folder: 'theHunterCotW', exe: 'theHunterCotW_F.exe',
    source: 'TheHunterCotW', marker: 'archives_win64', runtime: 'TheHunterApex' },
  hustle: { title: 'Your Only Move Is HUSTLE', folder: 'YourOnlyMoveIsHUSTLE', exe: 'YourOnlyMoveIsHUSTLE.exe', source: 'YomiHustle',
    marker: 'YourOnlyMoveIsHUSTLE.pck', projectLauncher: 'YomiSession.exe', client: 'YomiMakerClient.dll',
    previousOptions: 'previous-options.json' }
};
const usage = 'node scripts/install-maker-trainer.cjs <ror2|ksp|battleship|hitman|hunter|hustle> [--exe "path/to/game.exe"] [--apply]';
const readJson = file => JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, ''));
const hash = bytes => crypto.createHash('sha256').update(bytes).digest('hex');
const samePath = (left, right) => path.resolve(left).toLowerCase() === path.resolve(right).toLowerCase();

function moduleId(source, script) {
  const digits = hash(source + '/' + script.replaceAll('\\', '/').toLowerCase()).slice(0, 32);
  return [digits.slice(0, 8), digits.slice(8, 12), digits.slice(12, 16), digits.slice(16, 20), digits.slice(20)].join('-');
}

// Retirement recognizes an exact distributed control, including shortcuts and inputs.
// Only line endings, object-key order, identity and generated compatibility metadata
// are excluded; edits to source, helper reference, name or settings preserve the control.
function retirementFingerprint(control) {
  function ordered(value) {
    if (Array.isArray(value)) return value.map(ordered);
    if (value && typeof value === 'object') return Object.fromEntries(Object.keys(value).sort().map(key => [key, ordered(value[key])]));
    return value;
  }
  const { id, updateCompatibility, ...content } = control;
  for (const field of ['script', 'disableScript']) if (typeof content[field] === 'string') content[field] = content[field].replaceAll('\r\n', '\n');
  return hash(JSON.stringify(ordered(content)));
}

function retirementPlan(existingControls, activeModules, retirementEntries) {
  const active = new Set(activeModules.map(item => item.id));
  const candidates = new Map(retirementEntries.filter(item => !active.has(item.id)).map(item => [item.id, item]));
  const retire = [], preserve = [];
  for (const control of existingControls) {
    const entry = candidates.get(control.id);
    if (!entry) continue;
    (entry.fingerprints.includes(retirementFingerprint(control)) ? retire : preserve).push(control);
  }
  return { retire, preserve };
}

// Compare what this installer replaces. Shortcut and other project-local settings
// travel with the control. Only the selected helper's own generated binding can vary.
function distributedOptionFingerprint(control, helper, className = helperClass(helper)) {
  function normalize(code) {
    if (!code || !helper?.artifactId || !className) return code || '';
    return code.replace('#r "trainer-helper:' + helper.artifactId + '"', '#r "trainer-helper:{{HELPER}}"')
      .replace('var game = new ' + className + '(Api);', 'var game = new {{GAME_CLASS}}(Api);');
  }
  return retirementFingerprint({ name: control.name, kind: control.kind, script: normalize(control.script),
    disableScript: normalize(control.disableScript), timeoutSeconds: control.timeoutSeconds,
    scriptDefinesInputs: control.scriptDefinesInputs, parameters: control.parameters });
}

// Import gives controls fresh IDs. Prior names locate customized copies too:
// the ordinary full-fingerprint check below preserves their scripts and inputs.
function matchImportedModules(spec, existingControls) {
  const knownIds = new Set(spec.modules.map(item => item.id));
  return spec.modules.map(item => {
    if (!spec.previousOptions || existingControls.some(c => c.id === item.id)) return item;
    const names = [item.name, ...(spec.previousOptions.previousNames?.[item.script] || [])].map(name => name.toLowerCase());
    const candidates = existingControls.filter(c => !knownIds.has(c.id) && names.includes(c.name.toLowerCase()));
    if (candidates.length === 0) return item;
    if (candidates.length === 1) return { ...item, id: candidates[0].id };
    const released = spec.previousOptions.controls[item.script] || [];
    const exact = candidates.filter(c => released.includes(distributedOptionFingerprint(c)));
    if (exact.length !== 1) throw Error('Multiple imported controls match ' + item.name + '. Resolve their names in Maker before updating.');
    return { ...item, id: exact[0].id };
  });
}

function gamePath(game, explicit) {
  if (explicit) return fs.realpathSync(explicit);
  const roots = new Set();
  if (process.env['ProgramFiles(x86)']) roots.add(path.join(process.env['ProgramFiles(x86)'], 'Steam'));
  try {
    const result = execFileSync('reg.exe', ['query', 'HKCU\\Software\\Valve\\Steam', '/v', 'SteamPath'], { encoding: 'utf8', windowsHide: true, stdio: ['ignore', 'pipe', 'ignore'] });
    const location = result.match(/SteamPath\s+REG_SZ\s+(.+)/i);
    if (location) roots.add(location[1].trim());
  } catch { /* Explicit paths and the standard Steam install are also supported. */ }
  for (const root of [...roots]) {
    const vdf = path.join(root, 'steamapps', 'libraryfolders.vdf');
    if (fs.existsSync(vdf)) for (const entry of fs.readFileSync(vdf, 'utf8').matchAll(/"path"\s+"([^"]+)"/g))
      roots.add(entry[1].replaceAll('\\\\', '\\'));
  }
  const found = [...roots].map(root => path.join(root, 'steamapps', 'common', game.folder, game.exe))
    .filter(file => fs.existsSync(file)).map(file => fs.realpathSync(file));
  const unique = [...new Map(found.map(file => [file.toLowerCase(), file])).values()];
  if (unique.length !== 1) throw Error('Choose an installed game with --exe. ' + usage);
  return unique[0];
}

function readModules(game) {
  const source = path.join(repository, 'trainers', game.source, 'Builtin');
  const guard = fs.readFileSync(path.join(source, 'guard.csx'), 'utf8').trimEnd();
  const reference = game.client || 'trainer-helper:{{HELPER}}';
  assert.deepEqual((guard.match(/^\s*#r\s+"[^"]+"/gm) || []).map(line => line.trim()), [`#r "${reference}"`], 'Unexpected helper reference in guard.csx.');
  const names = new Set(), ids = new Set(), modules = [];
  for (const manifest of game.manifests || ['controls.json']) {
    const entries = readJson(path.join(source, manifest));
    assert.ok(Array.isArray(entries) && entries.length, 'Empty manifest ' + manifest);
    for (const entry of entries) {
      assert.ok(typeof entry.name === 'string' && entry.name.trim() && typeof entry.script === 'string', 'Invalid module in ' + manifest);
      const id = moduleId(game.source, entry.script);
      assert.ok(!names.has(entry.name.toLowerCase()) && !ids.has(id), 'Duplicate module ' + entry.name);
      names.add(entry.name.toLowerCase()); ids.add(id);
      modules.push({ ...entry, id, body: readOptionBody(source, entry.script), offBody: entry.disableScript ? readOptionBody(source, entry.disableScript) : '' });
    }
  }
  const retirements = [];
  if (game.retirements) {
    const document = readJson(path.join(source, game.retirements));
    assert.ok(document.schemaVersion === 1 && Array.isArray(document.controls) && document.controls.length <= 100, 'Invalid retirement manifest.');
    const retiredIds = new Set();
    for (const entry of document.controls) {
      assert.ok(typeof entry.script === 'string', 'A retirement entry needs its original script path.');
      const file = path.resolve(source, entry.script), id = moduleId(game.source, entry.script);
      assert.ok(file.startsWith(source + path.sep) && path.extname(file) === '.csx' && !retiredIds.has(id), 'Invalid or duplicate retired script path.');
      assert.ok(Array.isArray(entry.fingerprints) && entry.fingerprints.length > 0 && entry.fingerprints.every(value => /^[a-f\d]{64}$/.test(value)), 'Retirement requires exact original fingerprints.');
      retiredIds.add(id); retirements.push({ ...entry, id });
    }
  }
  const previousOptions = game.previousOptions ? readJson(path.join(source, game.previousOptions)) : null;
  return { modules, guard, retirements, previousOptions };
}

function publications(data) {
  const directory = path.join(data, 'published');
  const current = new Map();
  if (fs.existsSync(directory)) for (const entry of fs.readdirSync(directory, { withFileTypes: true })) {
    const file = path.join(directory, entry.name, 'trainer.json');
    if (entry.isDirectory() && fs.existsSync(file)) current.set(entry.name, hash(fs.readFileSync(file)));
  }
  return current;
}

function backUp(game, data, previous, existing, replicas) {
  const dir = path.join(data, 'backups', game.backup || game.source, new Date().toISOString().replaceAll(':', '-') + '-' + crypto.randomUUID());
  const files = ['profiles.json', 'profiles.json.bak', ...[...previous.keys()].map(id => path.join('published', id, 'trainer.json'))];
  if (existing) files.push(path.join('helpers', existing.id, 'current.json'), path.join('published', existing.id, 'trainer.json.bak'));
  for (const { snapshot } of replicas) files.push(path.join('published', snapshot.id, 'trainer.json.bak'));
  fs.mkdirSync(dir, { recursive: true });
  for (const relative of files) {
    const from = path.join(data, relative), to = path.join(dir, relative);
    if (!fs.existsSync(from)) continue;
    fs.mkdirSync(path.dirname(to), { recursive: true });
    fs.copyFileSync(from, to, fs.constants.COPYFILE_EXCL);
  }
  console.log('Backup: ' + dir);
  return dir;
}

// Compiles project assets without starting the session companion or the game.
function buildYomiAssets(game) {
  const source = path.join(repository, 'trainers', game.source);
  const output = path.join(repository, 'artifacts', 'yomi-maker');
  fs.mkdirSync(output, { recursive: true });
  execFileSync('dotnet', ['build', path.join(source, 'MakerClient', 'YomiMakerClient.csproj'), '-c', 'Release',
    '-o', output, '--nologo', '-v', 'quiet'], { stdio: 'inherit', windowsHide: true });
  execFileSync('powershell.exe', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', path.join(source, 'MakerCompanion', 'Build.ps1'),
    '-OutputPath', path.join(output, game.projectLauncher)], { stdio: 'inherit', windowsHide: true });
  return [game.projectLauncher, game.client].map(name => ({ name, path: path.join(output, name) }));
}

async function registerYomiAssets(call, project, assets) {
  for (const asset of assets) {
    let file = project.files.find(entry => entry.relativePath.toLowerCase() === asset.name.toLowerCase());
    if (!file || file.sha256.toLowerCase() !== hash(fs.readFileSync(asset.path))) {
      const imported = await call('files.import', { projectId: project.id, path: asset.path, relativePath: asset.name });
      file = imported.files.find(entry => entry.relativePath === asset.name);
    }
    if (!file.includeInNextBuild) await call('files.include', { projectId: project.id, fileId: file.id, included: true });
  }
}

// Match Maker's own starter fingerprint. Keep the original .NET string escapes and number
// tokens when removing the pretty-print whitespace, so a user's edited starter is never removed.
function originalStarter(data, projectId, helper) {
  const raw = JSON.parse(fs.readFileSync(path.join(data, 'profiles.json'), 'utf8').replace(/^\uFEFF/, ''),
    (_key, value, context) => context.source === undefined ? value : JSON.rawJSON(context.source));
  const profile = raw.profiles.find(p => JSON.parse(p.id.rawJSON) === projectId);
  const starter = profile?.controls.find(c => JSON.parse(c.id.rawJSON) === helper.starterId);
  return starter && hash(JSON.stringify(starter)) === helper.starterFingerprint.toLowerCase();
}

async function install(game, data, exe, spec, apply) {
  const { title } = game;
  const previousPublications = publications(data);
  const maker = new WorkerBridge(process.env.TRAINER_STUDIO_INSTALL_MAKER_HOST || path.join(hostDir, 'TrainerStudio.MakerHost.exe'), { requestTimeout: 600000 });
  const call = (method, args) => maker.request('maker.' + method, args);
  let projectId, saved, retiredIds = new Set();
  const replicas = [];
  const controls = [];
  try {
    const before = (await call('reload')).profiles;
    const related = p => samePath(p.executablePath, exe) || p.displayName.toLowerCase() === title.toLowerCase();
    const matches = before.filter(related), existing = matches[0];
    const restorePublishedProject = existing?.archived && game.projectLauncher && previousPublications.has(existing.id);
    if (matches.length > 1 || existing && (existing.archived && !restorePublishedProject || !samePath(existing.executablePath, exe)))
      throw Error('Multiple installations, an archived project, or a target-path conflict was found. Resolve the project in Maker first.');
    const modules = matchImportedModules(spec, existing?.controls || []);
    const retirement = retirementPlan(existing?.controls || [], modules, spec.retirements || []);
    retiredIds = new Set(retirement.retire.map(control => control.id));
    for (const id of previousPublications.keys()) {
      const snapshot = readJson(path.join(data, 'published', id, 'trainer.json')).profile;
      if (!related(snapshot) || id === existing?.id) continue;
      // An imported copy can leave an independently named publication ID after
      // its authoring record is removed. Keep that copy current only if its
      // complete published gameplay and settings match the saved distribution.
      const matched = game.projectLauncher && existing && id === snapshot.id && !before.some(project => project.id === id) &&
        matchingYomiPublication(data, existing.id, snapshot);
      if (!matched) throw Error('An existing publication has no matching active Maker project. Restore it before installing.');
      replicas.push({ snapshot, matched, sha256: previousPublications.get(id) });
    }
    for (const entry of modules) {
      if (existing?.controls.some(c => c.id !== entry.id && !retiredIds.has(c.id) && c.name.toLowerCase() === entry.name.toLowerCase()))
        throw Error('An existing custom control already uses the name ' + entry.name + '. Rename it in Maker first.');
    }
    if (restorePublishedProject) {
      assert.equal(existing.expectedSha256?.toLowerCase(), hash(fs.readFileSync(exe)), 'The archived project targets a different game build.');
    } else if (existing) {
      const readiness = await call('project.readiness', { projectId: existing.id });
      if (!readiness.buildStatus.startsWith('Accepted build matches')) throw Error(readiness.buildStatus);
    }
    const backupDirectory = apply || retirement.retire.length ? backUp(game, data, previousPublications, existing, replicas) : null;
    let project = existing ?? await call('createProject', { displayName: title, executablePath: exe });
    if (restorePublishedProject) project = await call('project.restore', { projectId: project.id });
    projectId = project.id;
    const previousHelper = spec.previousOptions && existing && !game.projectLauncher ? await call('helper.current', { projectId }) : null;
    let generated;
    if (game.projectLauncher) {
      await registerYomiAssets(call, project, spec.assets);
    } else {
      const runtime = game.runtime || 'UnityMono';
      console.log('Preparing the generated ' + (runtime === 'UnityMono' ? 'Unity Mono' : runtime) + ' helper for ' + exe);
      generated = await call('helper', { projectId, operationId: crypto.randomUUID(), readableNames: false });
      const helper = generated.helper;
      assert.ok(!generated.cancelled && helper?.runtime === runtime && /^[a-f\d]{64}$/i.test(helper.artifactId), 'Maker did not generate the expected ' + runtime + ' helper.');
    }
    for (const item of modules) {
      const source = body => bindOption(spec.guard, body, generated?.helper, exe);
      const script = source(item.body), disableScript = item.offBody ? source(item.offBody) : '';
      for (const code of [script, disableScript].filter(Boolean)) {
        const result = await call('compile', { projectId, code });
        if (!result.success) throw Error(item.name + ': ' + JSON.stringify(result.diagnostics));
      }
      // Choice lists use Maker's saved parameter definitions; other modules declare inputs in their script.
      const scriptDefinesInputs = item.parameters === undefined;
      const inputs = await call('inputs.preview', { code: script, disableCode: disableScript, scriptDefinesInputs, parameters: item.parameters });
      if (inputs.success === false) throw Error(item.name + ': ' + JSON.stringify(inputs));
      assert.equal(inputs.scriptDefinesInputs, scriptDefinesInputs, item.name + ': choose either saved parameters or script declarations.');
      const previous = project.controls.find(c => c.id === item.id);
      const replacement = { ...previous, id: item.id, name: item.name, kind: disableScript ? 'ScriptToggle' : 'Script',
        script, disableScript, timeoutSeconds: item.timeoutSeconds ?? 60, hotkey: previous?.hotkey ?? item.hotkey ?? '',
        scriptDefinesInputs, parameters: inputs.parameters };
      if (spec.previousOptions && previous) {
        const binding = previousHelper || generated?.helper;
        const current = distributedOptionFingerprint(previous, binding);
        const known = [distributedOptionFingerprint(replacement, generated?.helper)].concat(spec.previousOptions.controls[item.script] || []);
        // A regenerated helper can coexist with an older stock control after an import
        // or interrupted upgrade. Only normalize helper identities shipped with the trainer.
        const releasedIds = [spec.previousOptions.artifactId, ...(spec.previousOptions.additionalArtifactIds || [])];
        if (!known.includes(current) && !releasedIds.some(artifactId =>
          known.includes(distributedOptionFingerprint(previous, { artifactId }, spec.previousOptions.gameClass)))) {
          console.log('Preserved customized option: ' + previous.name);
          continue;
        }
      }
      controls.push(replacement);
    }
    console.log('Compiled all ' + spec.modules.length + ' controls.');
    if (retirement.preserve.length) console.log('Preserved customized retired controls: ' + retirement.preserve.map(control => control.name).join(', '));
    if (retirement.retire.length) {
      // Keep a restorable package with its helper assets as well as the exact retired
      // records. Nothing is deleted until all replacement controls have compiled.
      const exported = await call('project.export', { projectId, path: path.join(backupDirectory, 'project-before-retirement.trainer.zip') });
      if (!exported.success) throw Error(exported.message);
      fs.writeFileSync(path.join(backupDirectory, 'retired-controls.json'), JSON.stringify({ schemaVersion: 1, projectId,
        capturedUtc: new Date().toISOString(), controls: retirement.retire }, null, 2) + '\n', { flag: 'wx' });
      for (const control of retirement.retire) await call('deleteControl', { projectId, controlId: control.id });
      console.log('Retired unchanged controls: ' + retirement.retire.map(control => control.name).join(', '));
    }
    for (const control of controls) await call('saveControl', { projectId, control });
    const helper = generated?.helper, starterId = helper?.starterId;
    const removeStarter = !!helper && generated.starter?.script === helper.example &&
      (!project.controls.some(c => c.id === starterId) || originalStarter(data, projectId, helper));
    if (removeStarter) await call('deleteControl', { projectId, controlId: starterId });
    for (const file of generated?.profile.files || []) {
      if (!file.builderOnly && !file.includeInNextBuild && file.relativePath.startsWith('helpers/' + helper.artifactId + '/'))
        await call('files.include', { projectId, fileId: file.id, included: true });
    }
    if (game.projectLauncher) {
      const launchPath = 'project-file:' + game.projectLauncher;
      if (project.launchExecutablePath !== launchPath || project.launchArguments)
        await call('project.save', { ...project, projectId, launchExecutablePath: launchPath, launchArguments: '' });
      // Retain the original distribution ZIP in the editable project but omit it from player builds.
      const legacy = project.files.find(file => file.relativePath === 'TrainerStudioHustle.zip' &&
        file.sha256.toLowerCase() === '19551b244915e54b31ededa16d9aad8364921d945ef1f0f7a763caf4233d307d');
      if (legacy?.includeInNextBuild) await call('files.include', { projectId, fileId: legacy.id, included: false });
    }
    const after = (await call('reload')).profiles;
    assert.deepEqual(after.filter(p => p.id !== projectId), before.filter(p => p.id !== projectId), 'Another Maker project changed during installation.');
    saved = after.find(p => p.id === projectId);
    const moduleIds = new Set(controls.map(c => c.id));
    const custom = project.controls.filter(c => !moduleIds.has(c.id) && !retiredIds.has(c.id) && !(removeStarter && c.id === starterId));
    assert.deepEqual(saved.controls.filter(c => !moduleIds.has(c.id)), custom, 'A custom control changed during installation.');
    assert.equal(saved.controls.length, custom.length + controls.length);
    assert.ok(saved.controls.every(control => !retiredIds.has(control.id)), 'A retired control remained in Maker.');
    const readiness = await call('project.readiness', { projectId });
    if (!readiness.canPublish) throw Error(readiness.blocker);
    if (readiness.changes !== 'Project settings unchanged · 0 control change(s)') {
      const result = await call('publish', { projectId });
      if (!result.success) throw Error(result.message);
    }
  } finally { await maker.close(); }

  if (replicas.length) {
    const snapshot = readJson(path.join(data, 'published', projectId, 'trainer.json'));
    for (const replica of replicas) updateYomiPublication(data, snapshot, replica, controls);
  }
  const owned = new Set([projectId, ...replicas.map(replica => replica.snapshot.id)]);
  const afterPublications = publications(data);
  assert.deepEqual([...afterPublications].filter(([id]) => !owned.has(id)).sort(), [...previousPublications].filter(([id]) => !owned.has(id)).sort(), 'An unrelated publication changed during installation.');
  if (game.projectLauncher) {
    const snapshot = readJson(path.join(data, 'published', projectId, 'trainer.json')).profile;
    assert.deepEqual(snapshot.controls.map(c => [c.id, c.script, c.parameters]), saved.controls.map(c => [c.id, c.script, c.parameters]));
    assert.equal(snapshot.launchExecutablePath, 'project-file:' + game.projectLauncher);
    for (const asset of spec.assets) assert.ok(snapshot.files.some(f => f.relativePath === asset.name &&
      f.sha256.toLowerCase() === hash(fs.readFileSync(asset.path))), 'Publication lacks ' + asset.name);
    console.log((apply ? 'Installed' : 'Isolated preview verified') + ': ' + saved.displayName + ', ' + saved.controls.length + ' controls, project ' + projectId);
    return;
  }
  const launcher = new WorkerBridge(path.join(hostDir, 'TrainerStudio.LauncherHost.exe'), { requestTimeout: 180000 });
  try {
    const library = await launcher.request('launcher.library');
    assert.ok(library.trainers.some(trainer => trainer.id === projectId && trainer.published), 'Publication is missing from Launcher.');
    const detail = await launcher.request('launcher.open', { id: projectId });
    assert.ok(detail.buildMatches, 'Launcher rejected the target build.');
    assert.deepEqual(detail.controls.map(c => [c.id, c.name]), saved.controls.map(c => [c.id, c.name]), 'Launcher differs from the saved Maker controls.');
    assert.ok(detail.controls.every(control => !retiredIds.has(control.id)), 'A retired control remained in Launcher.');
    console.log((apply ? 'Installed' : 'Isolated preview verified') + ': ' + detail.name + ', ' + detail.controls.length + ' controls, project ' + projectId);
  } finally { await launcher.close(); }
}

async function run(key, args) {
  const game = games[key];
  if (!game) throw Error(usage);
  let exe, apply = false;
  if (args.length === 1 && args[0] === '--help') { console.log(usage); return; }
  for (let i = 0; i < args.length; i++) {
    if (args[i] === '--apply') apply = true;
    else if (args[i] === '--exe' && args[i + 1] && !args[i + 1].startsWith('--')) exe = args[++i];
    else throw Error(usage);
  }
  exe = gamePath(game, exe);
  const gameDir = path.dirname(exe);
  if (path.basename(exe).toLowerCase() !== path.basename(game.exe).toLowerCase() || !fs.statSync(exe).isFile() ||
      !fs.existsSync(path.join(gameDir, game.marker)) || (!game.projectLauncher && (game.runtime || 'UnityMono') === 'UnityMono' && fs.existsSync(path.join(gameDir, 'GameAssembly.dll'))))
    throw Error('Choose the supported ' + game.title + ' executable next to its game data.');
  const spec = readModules(game);
  if (game.projectLauncher) {
    assert.equal(hash(fs.readFileSync(exe)), '9cb277ae5c9d1c89058426270cdc0c58e22a4d9b148ac3aebf1fe20b50a62bfd', 'Unsupported HUSTLE executable.');
    assert.equal(hash(fs.readFileSync(path.join(gameDir, game.marker))), '9466f7e4fefb3232ce99847df2d096e28dc14dcaf963ea9b111b935516bbf566', 'Unsupported HUSTLE game pack.');
    spec.assets = buildYomiAssets(game);
  }
  const defaultData = path.join(process.env.LOCALAPPDATA, 'TrainerStudio');
  const liveData = path.resolve(process.env.TRAINER_STUDIO_DATA_ROOT || defaultData);
  if (apply) {
    if (key === 'ror2' && samePath(liveData, defaultData)) {
      const processes = execFileSync('tasklist.exe', ['/FO', 'CSV', '/NH'], { encoding: 'utf8', windowsHide: true });
      if (/^"(?:Trainer (?:Maker|Launcher)|TrainerStudio(?:\.(?:LauncherHost|MakerHost))?)\.exe"/mi.test(processes))
        throw Error('Close Maker and Launcher before updating their shared project library.');
    }
    await install(game, liveData, exe, spec, true);
    return;
  }
  const temp = fs.realpathSync(os.tmpdir());
  const preview = fs.mkdtempSync(path.join(temp, 'trainer-maker-preview-'));
  try {
    process.env.TRAINER_STUDIO_DATA_ROOT = preview;
    await install(game, preview, exe, spec, false);
  } finally {
    const target = fs.realpathSync(preview);
    assert.ok(samePath(target, preview) && samePath(path.dirname(target), temp) && path.basename(target).startsWith('trainer-maker-preview-'), 'Unexpected preview cleanup path.');
    fs.rmSync(target, { recursive: true, force: true, maxRetries: 3, retryDelay: 200 });
  }
}
module.exports = { run, retirementFingerprint, retirementPlan, moduleId, distributedOptionFingerprint, matchImportedModules };
if (require.main === module) run(process.argv[2], process.argv.slice(3)).catch(error => { console.error(error.stack || error); process.exitCode = 1; });
