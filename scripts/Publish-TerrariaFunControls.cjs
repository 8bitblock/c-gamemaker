'use strict';
// Superseded by consolidate-game-trainers.cjs, which owns the combined Terraria, Bloons TD6 and Barotrauma trainers.
if (!process.argv.includes("--legacy")) {
  console.error("Superseded by scripts/consolidate-game-trainers.cjs. Running this would revert the combined trainers; pass --legacy to run it anyway.");
  process.exit(1);
}
// Uses Maker's ordinary save, compile, publication, and portable-build operations.
// Does not attach to Terraria or activate any control.
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');
const root = path.resolve(__dirname, '..');
const projectId = '06ca4527-42c9-4cfd-b332-3daddd7a3868';
const output = path.join(root, 'artifacts', 'terraria-fun-controls-20261030');
const header = `#r "trainer-helper:88101183084363ae48fe011e158d54e3cc530716858b83d44e70f62f3af9589b"
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaBasicGame(Api);
var me = game.Player;

`;
const definitions = [];
const add = (name, body, off, description, extra = {}) => definitions.push({ name,
  kind: off ? 'ScriptToggle' : 'Script', script: header + body.trim() + '\n',
  disableScript: off ? header + off.trim() + '\n' : '', description, ...extra });
const clear = (...fields) => fields.map(field => `me.ClearAfter("ResetEffects", "${field}");`).join('\n');

add('inf jump', `// Release and press Jump again while airborne. Some mounts block extra jumps.
var jumping = me.After("ResetEffects");
jumping.hasJumpOption_Cloud = true;
jumping.canJumpAgain_Cloud = true;`, clear('hasJumpOption_Cloud', 'canJumpAgain_Cloud'),
  'Repeated air jumps; release and press Jump again. No Cloud accessory required.');
add('Movement boost', `var speed = Inputs.Slider<float>("speed", 2f, 1f, 5f, 0.1f);
var jump = Inputs.Slider<float>("jump_boost", 5f, 0f, 20f, 0.5f, "Jump boost");
var movement = me.After("ResetEffects");
movement.moveSpeed = speed;
movement.jumpSpeedBoost = jump;
movement.noFallDmg = true;`, clear('moveSpeed', 'jumpSpeedBoost', 'noFallDmg'),
  'Adjustable movement and jump height, with no fall damage. Equipment affects final speed.');
add('God mode', 'me.After("ResetEffects").creativeGodMode = true;',
  clear('creativeGodMode') + '\nif (!game.Types.Main.gameMenu)\n    me.creativeGodMode = false;',
  'Keeps the player god-mode flag enabled.');
add('Buff giver', `// Examples: 9 Spelunker, 11 Shine, 18 Gravitation, 104 Mining.
int id = Inputs.Number<int>("buff_id", 9, "Buff ID");
int seconds = Inputs.Number<int>("duration_seconds", 300, "Duration (seconds)");
if (id <= 0 || id >= game.Types.BuffID.Count)
    throw new InvalidOperationException("Enter a valid buff ID.");
seconds = Math.Max(1, Math.Min(seconds, 3600));
me.AddBuff(id, seconds * 60, false);`, null, 'Give a buff by ID for 1–3600 seconds.');
add('Teleport to cursor', `// Use the hotkey while pointing inside Terraria.
var mouse = game.Types.Main.get_MouseWorld();
int width = me.width;
int height = me.height;
var destination = new GameXnaVector2(mouse.X - width / 2f, mouse.Y - height / 2f);
if (destination.X < 16f || destination.Y < 16f ||
    destination.X + width > game.Types.Main.maxTilesX * 16f - 16f ||
    destination.Y + height > game.Types.Main.maxTilesY * 16f - 16f)
    throw new InvalidOperationException("Destination is outside the world.");
if (game.Types.Collision.SolidCollision(destination, width, height))
    throw new InvalidOperationException("Choose an open space.");
me.Teleport(destination, 1, 0);`, null, 'Ctrl+Shift+F4: teleport to an open space under the game cursor.', { hotkey: 'Ctrl+Shift+F4' });
add('Mining boost', `var boost = Inputs.Slider<float>("mining_boost", 2f, 1f, 3f, 0.1f, "Mining boost");
me.After("ResetEffects").pickSpeed = 1f / boost;`, clear('pickSpeed'),
  'Reduces mining delay. Tool power, equipment, and game speed limits still apply.');
add('Ninja dash', 'me.After("ResetEffects").dashType = 1;', clear('dashType'),
  'Double-tap left or right for a Tabi-style dash; equipment may override its type.');
add('Water and lava exploration', `var exploration = me.After("ResetEffects");
exploration.waterWalk = true;
exploration.gills = true;
exploration.lavaImmune = true;
exploration.fireWalk = true;`, clear('waterWalk', 'gills', 'lavaImmune', 'fireWalk'),
  'Water walking, underwater breathing, lava immunity, and protection from burning blocks.');
add('Refill health and mana', `if (me.dead)
    throw new InvalidOperationException("Wait until your character is alive.");
me.statLife = me.statLifeMax2;
me.statMana = me.statManaMax2;`, null, 'Refill both to their current maximums while alive.');
add('Gold coins', `int amount = Inputs.Number<int>("gold_coins", 20, "Gold coins");
if (amount < 1 || amount > 10000)
    throw new InvalidOperationException("Enter 1 to 10000 gold coins.");
var source = me.GetItemSource_Misc(0);
while (amount > 0)
{
    Cancellation.ThrowIfCancellationRequested();
    int stack = Math.Min(amount, 100);
    me.QuickSpawnItem(source, 73, stack);
    amount -= stack;
}`, null, 'Spawn gold coins at your player for pickup.');
add('Infinite flight', `// Equip functional wings first; preserves their normal speed and behavior.
if (me.wingsLogic <= 0)
    throw new InvalidOperationException("Equip wings before enabling infinite flight.");
me.After("ResetEffects").wingTime = Math.Max(180f, (float)me.wingTimeMax);`,
  clear('wingTime') + `
if (!game.Types.Main.gameMenu)
    me.wingTime = Math.Max(0f, Math.Min(me.wingTime, (float)me.wingTimeMax));`,
  'Unlimited flight time for equipped wings. Hold Jump to fly; does not grant wings or mount flight.');
add('Gravity flip', 'me.After("ResetEffects").gravControl = true;',
  clear('gravControl') + '\nif (!game.Types.Main.gameMenu)\n    me.gravDir = 1f;',
  'Press Up to flip gravity. Off restores normal gravity direction.');
add('Loot magnet', `var magnet = me.After("ResetEffects");
magnet.treasureMagnet = true;
magnet.goldRing = true;
magnet.lifeMagnet = true;
magnet.manaMagnet = true;`, clear('treasureMagnet', 'goldRing', 'lifeMagnet', 'manaMagnet'),
  'Accessory-style pickup range boosts for items, coins, hearts, and mana stars.');
add('Random teleport', 'me.TeleportationPotion();', null,
  'Use the game’s Teleportation Potion destination routine without consuming a potion.');

async function main() {
  fs.mkdirSync(output, { recursive: true });
  const bridge = new WorkerBridge(path.join(root, 'artifacts/current/launcher/resources/host/TrainerStudio.MakerHost.exe'),
    { requestTimeout: 120000 });
  bridge.on('event', event => {
    if (event.name === 'maker.build.progress') console.log('Build:', JSON.stringify(event.data));
  });
  try {
    const library = await bridge.request('maker.library');
    const profile = library.profiles.find(item => item.id === projectId);
    if (!profile) throw new Error('The expected Terraria project was not found.');
    const backup = path.join(output, 'backup-' + new Date().toISOString().replace(/[:.]/g, '-'));
    fs.mkdirSync(backup);
    fs.writeFileSync(path.join(backup, 'library.json'), JSON.stringify(library, null, 2));
    const controls = definitions.map(definition => {
      const existing = profile.controls.find(control => control.name === definition.name);
      const { description, ...values } = definition;
      return { ...existing, id: existing?.id || crypto.randomUUID(), timeoutSeconds: 30,
        hotkey: existing?.hotkey || '', ...values, scriptDefinesInputs: true, parameters: [] };
    });
    const updatedIds = new Set(controls.map(control => control.id));
    const candidate = profile.controls.filter(control => !updatedIds.has(control.id)).concat(controls);
    let compiled = 0;
    for (const control of candidate) {
      if (!['Script', 'ScriptToggle'].includes(control.kind)) continue;
      for (const [side, code] of [['On/Run', control.script], ...(control.kind === 'ScriptToggle' ? [['Off', control.disableScript]] : [])]) {
        const result = await bridge.request('maker.compile', { projectId, code });
        if (!result.success) throw new Error(`${control.name} ${side}: ${JSON.stringify(result.diagnostics)}`);
        compiled++;
      }
    }
    for (const control of controls) {
      const preview = await bridge.request('maker.inputs.preview', {
        code: control.script, disableCode: control.disableScript, scriptDefinesInputs: true
      });
      if (preview.success === false) throw new Error(`${control.name} inputs: ${JSON.stringify(preview)}`);
      const stem = control.name.replace(/[^a-z0-9]+/gi, '-').toLowerCase();
      fs.writeFileSync(path.join(output, stem + (control.kind === 'ScriptToggle' ? '.on.csx' : '.csx')), control.script);
      if (control.kind === 'ScriptToggle') fs.writeFileSync(path.join(output, stem + '.off.csx'), control.disableScript);
    }
    console.log(`Compiled ${compiled} scripts; ${controls.length} controls prepared for saving.`);
    fs.writeFileSync(path.join(output, 'controls.json'), JSON.stringify(controls, null, 2));
    for (const control of controls) {
      await bridge.request('maker.saveControl', { projectId, control });
      console.log('Saved:', control.name);
    }
    const publication = await bridge.request('maker.publish', { projectId });
    if (!publication.success) throw new Error(JSON.stringify(publication));
    console.log(publication.message);
    const settings = await bridge.request('maker.build.settings');
    if (settings.projectIds.length !== 1 || settings.projectIds[0] !== projectId ||
        path.basename(settings.outputPath).toLowerCase() !== 'gamebreaker.exe')
      throw new Error('Portable selection changed; refusing to replace an unrelated trainer.');
    fs.writeFileSync(path.join(backup, 'portable-settings.json'), JSON.stringify(settings, null, 2));
    // The saved portable selection can predate a newer helper. Include the
    // project's already-selected runtime assets, preserving existing selections.
    settings.selectedFileIds[projectId] = [...new Set([
      ...(settings.selectedFileIds[projectId] || []),
      ...profile.files.filter(file => file.includeInNextBuild && !file.builderOnly).map(file => file.id)
    ])];
    const errors = await bridge.request('maker.build.validate', settings);
    if (errors.length) throw new Error(errors.join('\n'));
    if (fs.existsSync(settings.outputPath))
      fs.copyFileSync(settings.outputPath, path.join(backup, 'gamebreaker.exe'), fs.constants.COPYFILE_EXCL);
    const build = await bridge.request('maker.build.create', settings, 300000);
    const saved = (await bridge.request('maker.reload')).profiles.find(item => item.id === projectId);
    for (const control of controls) {
      const actual = saved.controls.find(item => item.id === control.id);
      if (actual.script !== control.script || actual.disableScript !== control.disableScript || actual.kind !== control.kind)
        throw new Error(`Saved control verification failed: ${control.name}`);
    }
    const report = { projectId, compiledScripts: compiled, changedControls: controls.length,
      totalControls: saved.controls.length, backup, publication, build,
      controls: controls.map(control => ({ name: control.name, kind: control.kind, id: control.id })),
      validation: 'Compiled and published; no controls activated and no in-game behavior tested.' };
    fs.writeFileSync(path.join(output, 'result.json'), JSON.stringify(report, null, 2));
    fs.writeFileSync(path.join(output, 'README.md'), '# Terraria controls\n\n' +
      '- All On/Off and Run scripts compiled in the installed MakerHost; no game actions were executed.\n' +
      definitions.map(control => `- **${control.name}** (${control.kind === 'ScriptToggle' ? 'Toggle' : 'Run'}): ${control.description}`).join('\n') + '\n');
    console.log(JSON.stringify(report, null, 2));
  } finally { await bridge.close(); }
}
main().catch(error => { console.error(error.stack); process.exitCode = 1; });
