import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { parseCSharpInputDeclarations } from './csharp-script-tools.ts';
import {
  discoverMembersFromProjectScripts,
  generateHelperSourcePreview,
  type CustomHelperDefinition
} from './authoring-codegen.ts';

export interface ScriptParameterChoice {
  value: string;
  label: string;
}

export interface ScriptParameter {
  key: string;
  label: string;
  kind: 'Number' | 'Text' | 'Boolean' | 'Choice';
  valueKind: string;
  defaultValue: string;
  minimum?: string;
  maximum?: string;
  step?: string;
  useSlider?: boolean;
  textChoices?: boolean;
  choices: ScriptParameterChoice[];
}

export interface ControlRecipe {
  kind: string;
  address: number | string;
  module: string;
  offset: number | string;
  pointerOffsets: Array<number | string>;
  pattern: string;
  patternOffset: number | string;
  patternRelative32: boolean;
  sessionId: string | null;
}

export interface StudioControl {
  id: string;
  slug: string;
  name: string;
  description: string;
  note: string;
  kind: 'Script' | 'ScriptToggle' | 'Button' | 'Toggle' | 'Slider' | 'Watch';
  valueKind: string;
  recipe: ControlRecipe;
  value: string;
  minimum: number;
  maximum: number;
  step: number;
  intervalMs: number;
  hotkey: string;
  defaultHotkey: string;
  customHotkey: boolean;
  script: string;
  disableScript: string;
  timeoutSeconds: number;
  parameters: ScriptParameter[];
  scriptDefinesInputs?: boolean;
  updateCompatibility: unknown;
}

export interface ProjectFileEntry {
  id: string;
  relativePath: string;
  size: number;
  sizeBytes: number;
  includeInNextBuild: boolean;
  builderOnly: boolean;
  referenceAliases?: string[];
  updatedAt: string;
  content: string;
}

export interface HelperMemberEntry {
  type: string;
  member: string;
  kind: string;
  module: string;
  metadataToken: number;
  available: boolean;
  accessPath?: string;
  helperName?: string;
  helperSignature?: string;
  signature: string;
  receiverType?: string;
  helperType?: string;
  suggestedAlias?: string;
  reason?: string;
}

export interface StudioHelperInfo {
  projectId: string;
  artifactId: string;
  bindingId: string;
  runtime: string;
  projectEngine?: string;
  projectResourceCount?: number;
  dllPath: string;
  directory: string;
  playerPath: string;
  playerValues: number;
  rootValues: number;
  methodCount: number;
  collectionCount: number;
  example: string;
  notes: string[];
  accessInstructions?: string;
  members: HelperMemberEntry[];
}

export interface StudioProjectProfile {
  id: string;
  gameKey: string;
  displayName: string;
  executablePath: string;
  launchExecutablePath: string;
  launchArguments: string;
  workingDirectory: string;
  sourceRoot: string;
  iconPath: string;
  iconDataUrl: string;
  runtimeLabel: string;
  runtimeKind: string;
  architecture: 'x64' | 'x86';
  setupGuide: string;
  archived: boolean;
  published: boolean;
  publishedAt: string | null;
  acceptedBuildSha256: string;
  currentBuildSha256: string;
  usesHustleSession: boolean;
  controls: StudioControl[];
  publishedControls: StudioControl[];
  helpers: CustomHelperDefinition[];
  adapters: Array<Record<string, unknown>>;
  files: ProjectFileEntry[];
  helperInfo: StudioHelperInfo & { generatedSource?: string };
}

interface RawCatalogMod {
  id: string;
  entry: {
    name: string;
    description?: string;
    script?: string;
    disableScript?: string;
    kind?: string;
    timeoutSeconds?: number;
    hotkey?: string;
  };
  manifest?: string;
  files?: string[];
  note?: string;
  parameters?: Array<{
    key: string;
    label?: string;
    kind?: string;
    valueKind?: string;
    defaultValue?: string;
    minimum?: string;
    maximum?: string;
    step?: string;
    useSlider?: boolean;
    textChoices?: boolean;
    choices?: Array<{ value: string; label: string }>;
  }>;
}

interface RawCatalogGame {
  id: string;
  name: string;
  runtime: string;
  setup: string;
  icon?: string;
  mods: RawCatalogMod[];
}

interface RawCatalogData {
  games: RawCatalogGame[];
  files: Record<string, string>;
}

interface GamePresetMeta {
  executablePath: string;
  launchExecutablePath?: string;
  workingDirectory: string;
  runtimeKind: string;
  architecture: 'x64' | 'x86';
  playerPath: string;
  projectEngine?: string;
  usesHustleSession?: boolean;
  helperClass: string;
  sampleMembers: Array<{ member: string; kind: string; type: string; accessPath: string; signature: string }>;
}

const GAME_PRESETS: Record<string, GamePresetMeta> = {
  terraria: {
    executablePath: 'C:\\Games\\Steam\\steamapps\\common\\Terraria\\Terraria.exe',
    workingDirectory: 'C:\\Games\\Steam\\steamapps\\common\\Terraria',
    runtimeKind: 'ClrFramework',
    architecture: 'x64',
    playerPath: 'Terraria.Main.player[Terraria.Main.myPlayer]',
    helperClass: 'TerrariaGame',
    sampleMembers: [
      { member: 'statLife', kind: 'Field', type: 'Terraria.Player', accessPath: 'me.statLife', signature: 'int Terraria.Player.statLife' },
      { member: 'statLifeMax', kind: 'Field', type: 'Terraria.Player', accessPath: 'me.statLifeMax', signature: 'int Terraria.Player.statLifeMax' },
      { member: 'statLifeMax2', kind: 'Field', type: 'Terraria.Player', accessPath: 'me.statLifeMax2', signature: 'int Terraria.Player.statLifeMax2' },
      { member: 'statMana', kind: 'Field', type: 'Terraria.Player', accessPath: 'me.statMana', signature: 'int Terraria.Player.statMana' },
      { member: 'tileRangeX', kind: 'Field', type: 'Terraria.Player', accessPath: 'me.tileRangeX', signature: 'int Terraria.Player.tileRangeX' },
      { member: 'inventory', kind: 'Collection', type: 'Terraria.Player', accessPath: 'me.inventory', signature: 'Item[] Terraria.Player.inventory' },
      { member: 'dayTime', kind: 'Field', type: 'Terraria.Main', accessPath: 'game.Types.Main.dayTime', signature: 'static bool Terraria.Main.dayTime' }
    ]
  },
  bloons: {
    executablePath: 'C:\\Games\\Steam\\steamapps\\common\\BloonsTD6\\BloonsTD6.exe',
    workingDirectory: 'C:\\Games\\Steam\\steamapps\\common\\BloonsTD6',
    runtimeKind: 'UnityIl2Cpp',
    architecture: 'x64',
    playerPath: 'Il2CppAssets.Scripts.Unity.UI_New.InGame.InGame.instance',
    helperClass: 'BloonsGame',
    sampleMembers: [
      { member: 'GetCash', kind: 'Method', type: 'InGame', accessPath: 'game.InGame.GetCash()', signature: 'double InGame.GetCash()' },
      { member: 'AddCash', kind: 'Method', type: 'InGame', accessPath: 'game.InGame.AddCash(double amount)', signature: 'void InGame.AddCash(double amount)' },
      { member: 'GetHealth', kind: 'Method', type: 'InGame', accessPath: 'game.InGame.GetHealth()', signature: 'float InGame.GetHealth()' },
      { member: 'SetHealth', kind: 'Method', type: 'InGame', accessPath: 'game.InGame.SetHealth(float value)', signature: 'void InGame.SetHealth(float value)' },
      { member: 'Towers', kind: 'Collection', type: 'UnityToSimulation', accessPath: 'game.Bridge.GetAllTowers()', signature: 'Il2CppList<TowerToSimulation> GetAllTowers()' }
    ]
  },
  barotrauma: {
    executablePath: 'C:\\Games\\Steam\\steamapps\\common\\Barotrauma\\Barotrauma.exe',
    workingDirectory: 'C:\\Games\\Steam\\steamapps\\common\\Barotrauma',
    runtimeKind: 'Barotrauma',
    architecture: 'x64',
    playerPath: 'Barotrauma.Character.Controlled',
    helperClass: 'BarotraumaGame',
    sampleMembers: [
      { member: 'Vitality', kind: 'Field', type: 'Barotrauma.Character', accessPath: 'me.Vitality', signature: 'float Barotrauma.Character.Vitality' },
      { member: 'Oxygen', kind: 'Field', type: 'Barotrauma.Character', accessPath: 'me.Oxygen', signature: 'float Barotrauma.Character.Oxygen' },
      { member: 'Inventory', kind: 'Collection', type: 'Barotrauma.Character', accessPath: 'me.Inventory.AllItems', signature: 'IEnumerable<Item> CharacterInventory.AllItems' },
      { member: 'Wallet', kind: 'Field', type: 'Barotrauma.CampaignMode', accessPath: 'game.Campaign.Wallet.Balance', signature: 'int Wallet.Balance' }
    ]
  },
  ror2: {
    executablePath: 'C:\\Games\\Steam\\steamapps\\common\\Risk of Rain 2\\Risk of Rain 2.exe',
    workingDirectory: 'C:\\Games\\Steam\\steamapps\\common\\Risk of Rain 2',
    runtimeKind: 'UnityMono',
    architecture: 'x64',
    playerPath: 'RoR2.LocalUserManager.GetFirstLocalUser().cachedBody',
    helperClass: 'RiskOfRain2Game',
    sampleMembers: [
      { member: 'money', kind: 'Field', type: 'RoR2.CharacterMaster', accessPath: 'me.Master.money', signature: 'uint RoR2.CharacterMaster.money' },
      { member: 'health', kind: 'Field', type: 'RoR2.HealthComponent', accessPath: 'me.HealthComponent.health', signature: 'float RoR2.HealthComponent.health' },
      { member: 'FullHeal', kind: 'Method', type: 'RoR2.HealthComponent', accessPath: 'me.HealthComponent.FullHeal()', signature: 'float RoR2.HealthComponent.FullHeal()' },
      { member: 'inventory', kind: 'Collection', type: 'RoR2.CharacterMaster', accessPath: 'me.Master.inventory', signature: 'Inventory RoR2.CharacterMaster.inventory' }
    ]
  },
  ksp: {
    executablePath: 'C:\\Games\\Steam\\steamapps\\common\\Kerbal Space Program\\KSP_x64.exe',
    workingDirectory: 'C:\\Games\\Steam\\steamapps\\common\\Kerbal Space Program',
    runtimeKind: 'UnityMono',
    architecture: 'x64',
    playerPath: 'FlightGlobals.ActiveVessel',
    helperClass: 'KspGame',
    sampleMembers: [
      { member: 'altitude', kind: 'Field', type: 'Vessel', accessPath: 'game.ActiveVessel.altitude', signature: 'double Vessel.altitude' },
      { member: 'obt_velocity', kind: 'Field', type: 'Vessel', accessPath: 'game.ActiveVessel.obt_velocity', signature: 'Vector3d Vessel.obt_velocity' },
      { member: 'InfinitePropellant', kind: 'Field', type: 'CheatOptions', accessPath: 'game.CheatOptions.InfinitePropellant', signature: 'static bool CheatOptions.InfinitePropellant' },
      { member: 'Parts', kind: 'Collection', type: 'Vessel', accessPath: 'game.ActiveVessel.parts', signature: 'List<Part> Vessel.parts' }
    ]
  },
  battleship: {
    executablePath: 'C:\\Games\\Steam\\steamapps\\common\\BATTLESHIP\\Battleship.exe',
    workingDirectory: 'C:\\Games\\Steam\\steamapps\\common\\BATTLESHIP',
    runtimeKind: 'UnityMono',
    architecture: 'x86',
    playerPath: 'Battleship.MatchController.Instance',
    helperClass: 'BattleshipGame',
    sampleMembers: [
      { member: 'CurrentTurn', kind: 'Field', type: 'MatchController', accessPath: 'game.Match.CurrentTurn', signature: 'PlayerId MatchController.CurrentTurn' },
      { member: 'OpponentBoard', kind: 'Collection', type: 'BoardState', accessPath: 'game.Match.OpponentBoard.Cells', signature: 'GridCell[] BoardState.Cells' }
    ]
  },
  hustle: {
    executablePath: 'C:\\Games\\Steam\\steamapps\\common\\Your Only Move Is HUSTLE\\YourOnlyMoveIsHUSTLE.exe',
    launchExecutablePath: 'project-file:yomisession.exe',
    workingDirectory: 'C:\\Games\\Steam\\steamapps\\common\\Your Only Move Is HUSTLE',
    runtimeKind: 'Native',
    projectEngine: 'Godot',
    architecture: 'x64',
    playerPath: 'res://BattleStage.tscn',
    usesHustleSession: true,
    helperClass: 'HustleGame',
    sampleMembers: [
      { member: 'BattleStage.tscn', kind: 'ProjectResource', type: 'Godot Scene', accessPath: 'game.Resources.BattleStage', signature: 'res://Scenes/BattleStage.tscn' },
      { member: 'Fighter.gd', kind: 'ProjectResource', type: 'Godot Script', accessPath: 'game.Resources.FighterScript', signature: 'res://fighter/Fighter.gd' }
    ]
  },
  hitman: {
    executablePath: 'C:\\Games\\Steam\\steamapps\\common\\HITMAN 3\\Retail\\HITMAN3.exe',
    workingDirectory: 'C:\\Games\\Steam\\steamapps\\common\\HITMAN 3\\Retail',
    runtimeKind: 'HitmanGlacier',
    architecture: 'x64',
    playerPath: 'Glacier.HeroPlayer',
    helperClass: 'HitmanGlacierGame',
    sampleMembers: [
      { member: 'm_fHitPoints', kind: 'Property', type: 'ZHM5MainCharacter', accessPath: 'game.Player.GetProperty("m_fHitPoints")', signature: 'float ZHM5MainCharacter.m_fHitPoints' },
      { member: 'trainer.MissionStories', kind: 'Property', type: 'ZStoryManager', accessPath: 'game.Mission.Stories', signature: 'StoryEntry[] ZStoryManager.Stories' },
      { member: 'trainer.MissionItems', kind: 'Object', type: 'ZInventory', accessPath: 'game.Player.Inventory', signature: 'ItemEntry[] ZInventory.Items' }
    ]
  },
  hunter: {
    executablePath: 'C:\\Games\\Steam\\steamapps\\common\\theHunterCotW\\theHunterCotW_F.exe',
    workingDirectory: 'C:\\Games\\Steam\\steamapps\\common\\theHunterCotW',
    runtimeKind: 'TheHunterApex',
    architecture: 'x64',
    playerPath: 'Apex.LocalPlayerCharacter',
    helperClass: 'HunterApexGame',
    sampleMembers: [
      { member: 'CurrentHealth', kind: 'Field', type: 'CPlayerDamageComponent', accessPath: 'game.Player.Damage.CurrentHealth', signature: 'float CPlayerDamageComponent.CurrentHealth' },
      { member: 'WorldPosition', kind: 'Object', type: 'CCharacterTransform', accessPath: 'game.Player.Transform.WorldPosition', signature: 'Vec3 CCharacterTransform.WorldPosition' }
    ]
  }
};

export function deterministicUuid(seed: string): string {
  const hash = crypto.createHash('sha256').update(seed).digest();
  const bytes = Uint8Array.from(hash.subarray(0, 16));
  bytes[6] = (bytes[6] & 0x0f) | 0x40;
  bytes[8] = (bytes[8] & 0x3f) | 0x80;
  const hex = Array.from(bytes, b => b.toString(16).padStart(2, '0')).join('');
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20, 32)}`;
}

export function deterministicSha256(seed: string): string {
  return crypto.createHash('sha256').update(seed).digest('hex');
}

function defaultRecipe(): ControlRecipe {
  return {
    kind: 'Absolute',
    address: 0,
    module: '',
    offset: 0,
    pointerOffsets: [],
    pattern: '',
    patternOffset: 0,
    patternRelative32: false,
    sessionId: null
  };
}

function resolveCatalogScript(
  files: Record<string, string>,
  manifestPath: string | undefined,
  relativeScriptPath: string | undefined,
  fallbackFiles: string[] | undefined,
  isDisable = false
): string {
  if (!relativeScriptPath) return '';
  if (manifestPath) {
    const dir = path.posix.dirname(manifestPath);
    const candidate = path.posix.normalize(path.posix.join(dir, relativeScriptPath));
    if (typeof files[candidate] === 'string') return files[candidate];
  }
  if (typeof files[relativeScriptPath] === 'string') return files[relativeScriptPath];
  if (Array.isArray(fallbackFiles)) {
    const base = path.posix.basename(relativeScriptPath);
    const matched = fallbackFiles.find(item => path.posix.basename(item) === base);
    if (matched && typeof files[matched] === 'string') return files[matched];
    if (!isDisable && fallbackFiles[0] && typeof files[fallbackFiles[0]] === 'string') {
      return files[fallbackFiles[0]];
    }
  }
  return '';
}

function normalizeParameterKind(kind: string | undefined, choicesCount: number): ScriptParameter['kind'] {
  if (choicesCount > 0 || kind === 'Choice') return 'Choice';
  if (kind === 'Boolean') return 'Boolean';
  if (kind === 'Number') return 'Number';
  return 'Text';
}

function hasInlineInputDeclaration(code: string): boolean {
  return /\bInputs\s*\.\s*(?:Text|Number|Slider|Toggle|Choice)\b/.test(code);
}

let cachedProfiles: StudioProjectProfile[] | null = null;

export function loadSeedCatalogProfiles(guideHtmlPath?: string): StudioProjectProfile[] {
  if (cachedProfiles && !guideHtmlPath) {
    return structuredClone(cachedProfiles);
  }
  const resolvedPath = guideHtmlPath || path.resolve(process.cwd(), 'docs/trainer-module-guide.html');
  const html = fs.readFileSync(resolvedPath, 'utf8');
  const match = html.match(/<script id="catalog" type="application\/json">([\s\S]*?)<\/script>/);
  if (!match) {
    throw new Error(`Could not locate #catalog JSON in ${resolvedPath}`);
  }
  const raw: RawCatalogData = JSON.parse(match[1]);
  const publishedTimestamp = '2026-04-15T12:00:00.000Z';

  const profiles: StudioProjectProfile[] = raw.games.map(game => {
    const preset = GAME_PRESETS[game.id] || {
      executablePath: `C:\\Games\\${game.name}\\${game.id}.exe`,
      workingDirectory: `C:\\Games\\${game.name}`,
      runtimeKind: 'Native',
      architecture: 'x64' as const,
      playerPath: 'game.Player',
      helperClass: 'TrainerGame',
      sampleMembers: []
    };
    const projectId = deterministicUuid(`trainer-studio:project:${game.id}`);
    const buildSha = deterministicSha256(`trainer-studio:build:${game.id}`);
    let extractedHelperId = '';

    const controls: StudioControl[] = game.mods.map(mod => {
      const script = resolveCatalogScript(raw.files, mod.manifest, mod.entry.script, mod.files, false);
      const disableScript = resolveCatalogScript(raw.files, mod.manifest, mod.entry.disableScript, mod.files, true);
      if (!extractedHelperId) {
        const helperMatch = script.match(/#r\s+"trainer-helper:([0-9a-f]{64})"/i);
        if (helperMatch) extractedHelperId = helperMatch[1].toLowerCase();
      }
      const rawParameters: ScriptParameter[] = (mod.parameters || []).map(param => {
        const choices = (param.choices || []).map(c => ({ value: String(c.value), label: String(c.label) }));
        const normalizedKind = normalizeParameterKind(param.kind, choices.length);
        const entry: ScriptParameter = {
          key: param.key,
          label: param.label || param.key,
          kind: normalizedKind,
          valueKind: param.valueKind || 'String',
          defaultValue: String(param.defaultValue ?? ''),
          ...(param.minimum !== undefined ? { minimum: String(param.minimum) } : {}),
          ...(param.maximum !== undefined ? { maximum: String(param.maximum) } : {}),
          ...(param.step !== undefined ? { step: String(param.step) } : {}),
          ...(normalizedKind === 'Number' ? { useSlider: Boolean(param.useSlider) } : {}),
          ...(normalizedKind === 'Choice'
            ? { textChoices: param.textChoices ?? (param.valueKind === 'String') }
            : {}),
          choices
        };
        return entry;
      });
      const kind = (mod.entry.kind === 'ScriptToggle' ? 'ScriptToggle' : 'Script') as StudioControl['kind'];
      const hotkey = mod.entry.hotkey || '';
      const rawDefinesInputs = hasInlineInputDeclaration(script) || hasInlineInputDeclaration(disableScript);
      let parameters = rawParameters;
      let definesInputs = rawDefinesInputs;
      try {
        const preview = parseCSharpInputDeclarations(script, disableScript, rawParameters, false);
        if (preview.scriptDefinesInputs) {
          parameters = preview.parameters;
          definesInputs = true;
        }
      } catch {
        // Fall back to catalog manifest parameters if a custom helper overload isn't inline-parsed
      }

      return {
        id: deterministicUuid(`trainer-studio:control:${game.id}:${mod.id}`),
        slug: mod.id,
        name: mod.entry.name,
        description: mod.entry.description || '',
        note: mod.note || '',
        kind,
        valueKind: 'Int32',
        recipe: defaultRecipe(),
        value: '100',
        minimum: 0,
        maximum: 100,
        step: 1,
        intervalMs: 100,
        hotkey,
        defaultHotkey: hotkey,
        customHotkey: false,
        script,
        disableScript,
        timeoutSeconds: mod.entry.timeoutSeconds || 30,
        parameters,
        ...(definesInputs ? { scriptDefinesInputs: true } : {}),
        updateCompatibility: null
      };
    });

    const artifactId = extractedHelperId || deterministicSha256(`trainer-studio:helper:${game.id}`);
    const firstManifest = game.mods.find(m => m.manifest)?.manifest || `trainers/${game.id}/Builtin/controls.json`;
    const trainerPrefix = firstManifest.split('/').slice(0, 2).join('/') + '/';
    const matchingFiles: ProjectFileEntry[] = Object.entries(raw.files)
      .filter(([fileKey]) => fileKey.startsWith(trainerPrefix))
      .map(([fileKey, content]) => {
        const relativePath = fileKey.slice(trainerPrefix.length);
        const sizeBytes = Buffer.byteLength(content, 'utf8');
        return {
          id: deterministicUuid(`trainer-studio:file:${projectId}:${relativePath}`),
          relativePath,
          size: sizeBytes,
          sizeBytes,
          includeInNextBuild: true,
          builderOnly: false,
          updatedAt: publishedTimestamp,
          content
        };
      });

    const membersJsonContent = JSON.stringify(preset.sampleMembers, null, 2);
    const membersSize = Buffer.byteLength(membersJsonContent, 'utf8');
    const membersRelPath = `helpers/${artifactId}/members.json`;
    matchingFiles.push({
      id: deterministicUuid(`trainer-studio:file:${projectId}:${membersRelPath}`),
      relativePath: membersRelPath,
      size: membersSize,
      sizeBytes: membersSize,
      includeInNextBuild: false,
      builderOnly: true,
      updatedAt: publishedTimestamp,
      content: membersJsonContent
    });

    const helperMembers: HelperMemberEntry[] = preset.sampleMembers.map((m, idx) => ({
      type: m.type,
      member: m.member,
      kind: m.kind,
      module: path.win32.basename(preset.executablePath),
      metadataToken: 0x04000100 + idx,
      available: true,
      accessPath: m.accessPath,
      helperName: m.accessPath,
      helperSignature: m.signature,
      signature: m.signature,
      helperType: `TrainerHelper.${preset.helperClass}`,
      suggestedAlias: m.type.split('.').pop() || 'Player',
      reason: 'Verified against the qualified game build.'
    }));

    const exampleScript = [
      `#r "trainer-helper:${artifactId}"`,
      'Cancellation.ThrowIfCancellationRequested();',
      `// Starter generated for ${game.name} (${game.runtime})`,
      `var note = Inputs.Text("note", "${game.name} check", label: "Inspection label");`,
      `Log($"Checked {note} on ${game.name}.");`,
      `ReportState("${game.id}.starter", "Helper status", "Ready", "${game.name}");`,
      ''
    ].join('\n');

    const helperInfo: StudioHelperInfo = {
      projectId,
      artifactId,
      bindingId: deterministicUuid(`trainer-studio:binding:${game.id}`),
      runtime: preset.runtimeKind,
      projectEngine: preset.projectEngine,
      projectResourceCount: preset.projectEngine ? 148 : undefined,
      dllPath: `${preset.workingDirectory}\\.trainer-studio\\helpers\\${artifactId.slice(0, 12)}\\TrainerHelper.${preset.helperClass}.dll`,
      directory: `${preset.workingDirectory}\\.trainer-studio\\helpers\\${artifactId.slice(0, 12)}`,
      playerPath: preset.playerPath,
      playerValues: 24 + controls.length,
      rootValues: 18,
      methodCount: 42 + controls.length,
      collectionCount: 9,
      example: exampleScript,
      notes: [
        game.setup,
        `Target runtime: ${game.runtime} (${preset.architecture}).`
      ],
      members: helperMembers
    };

    const seedCustomHelper: CustomHelperDefinition = {
      id: deterministicUuid(`trainer-studio:helper-entry:${game.id}`),
      className: preset.helperClass,
      name: `${preset.helperClass}.dll`,
      runtime: preset.runtimeKind,
      artifactId,
      fields: preset.sampleMembers
        .filter(m => ['Field', 'Property'].includes(m.kind))
        .map((m, idx) => ({
          id: deterministicUuid(`trainer-studio:helper-field:${game.id}:${m.member}`),
          name: m.member,
          valueKind: m.signature.startsWith('float')
            ? 'Float32'
            : m.signature.startsWith('double')
              ? 'Float64'
              : m.signature.startsWith('uint')
                ? 'UInt32'
                : 'Int32',
          minimum: '',
          maximum: '',
          managed: {
            displayPath: m.accessPath,
            rootType: m.type,
            isBoolean: m.signature.includes('bool ')
          },
          recipe: {
            kind: 'ModuleOffset',
            address: '0',
            module: path.win32.basename(preset.executablePath),
            offset: `0x${(0x1040 + idx * 0x18).toString(16).toUpperCase()}`,
            pointerOffsets: [],
            pattern: '',
            patternOffset: '0',
            patternRelative32: false,
            sessionId: null
          }
        }))
    };

    const draftProfile: StudioProjectProfile = {
      id: projectId,
      gameKey: game.id,
      displayName: game.name,
      executablePath: preset.executablePath,
      launchExecutablePath: preset.launchExecutablePath || '',
      launchArguments: '',
      workingDirectory: preset.workingDirectory,
      sourceRoot: trainerPrefix.replace(/\/$/, ''),
      iconPath: '',
      iconDataUrl: game.icon || '',
      runtimeLabel: game.runtime,
      runtimeKind: preset.runtimeKind,
      architecture: preset.architecture,
      setupGuide: game.setup,
      archived: false,
      published: true,
      publishedAt: publishedTimestamp,
      acceptedBuildSha256: buildSha,
      currentBuildSha256: buildSha,
      usesHustleSession: Boolean(preset.usesHustleSession),
      controls,
      publishedControls: structuredClone(controls),
      helpers: [seedCustomHelper],
      adapters: [],
      files: matchingFiles,
      helperInfo
    };

    // Enrich helper members with real game API accesses discovered across the game's built-in C# modules
    const enrichedMembers = discoverMembersFromProjectScripts(draftProfile, helperMembers, [seedCustomHelper]);
    draftProfile.helperInfo.members = enrichedMembers;
    draftProfile.helperInfo.playerValues = Math.max(
      enrichedMembers.filter(m => ['Field', 'Property'].includes(m.kind)).length,
      helperMembers.length
    );
    draftProfile.helperInfo.methodCount = enrichedMembers.filter(m => m.kind === 'Method').length;
    draftProfile.helperInfo.collectionCount = enrichedMembers.filter(m => m.kind === 'Collection').length;
    draftProfile.helperInfo.generatedSource = generateHelperSourcePreview(draftProfile, draftProfile.helperInfo);

    return draftProfile;
  });

  if (!guideHtmlPath) {
    cachedProfiles = structuredClone(profiles);
  }
  return profiles;
}
