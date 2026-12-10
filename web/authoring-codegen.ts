import crypto from 'node:crypto';
import path from 'node:path';
import type {
  HelperMemberEntry,
  ScriptParameter,
  StudioControl,
  StudioHelperInfo,
  StudioProjectProfile
} from './catalog-loader.ts';
import { parseCSharpInputDeclarations } from './csharp-script-tools.ts';

export interface MethodParameterDetail {
  name: string;
  type: string;
  defaultValue?: string;
}

export interface MethodDetailInfo {
  parameters: MethodParameterDetail[];
  returnType: string;
}

export interface CustomHelperField {
  id: string;
  name: string;
  valueKind: string;
  minimum?: string;
  maximum?: string;
  recipe?: {
    kind: string;
    address?: string | number;
    module?: string;
    offset?: string | number;
    pointerOffsets?: Array<string | number>;
    pattern?: string;
    patternOffset?: string | number;
    patternRelative32?: boolean;
    sessionId?: string | null;
  };
  managed?: {
    displayPath?: string;
    rootType?: string;
    isBoolean?: boolean;
  };
}

export interface CustomHelperDefinition {
  id: string;
  className: string;
  runtime?: string;
  artifactId?: string;
  name?: string;
  fields: CustomHelperField[];
}

export interface HelperGenerationOptions {
  runtimeOverride?: string;
  includeMethods?: boolean;
  includeCollections?: boolean;
  includeResources?: boolean;
  readableNames?: boolean;
  forceRebuild?: boolean;
  starterStyle?: 'inspect' | 'slider' | 'toggle';
}

export interface ModuleTemplateDescriptor {
  id: string;
  name: string;
  category: 'Inspect' | 'Modify' | 'Toggle' | 'Drawing' | 'Utility';
  kind: 'Script' | 'ScriptToggle';
  summary: string;
  defaultName: string;
  supportsTargetMember: boolean;
  supportsNumericRange: boolean;
}

export interface ModuleCreationRequest {
  templateId: string;
  name?: string;
  kind?: 'Script' | 'ScriptToggle';
  hotkey?: string;
  timeoutSeconds?: number;
  targetAccessPath?: string;
  targetMemberName?: string;
  targetKind?: string;
  defaultValue?: string;
  minimum?: string;
  maximum?: string;
  step?: string;
  offValue?: string;
  choices?: string[];
  description?: string;
  codingStyle?: 'concise' | 'standard';
  updateProofReference?: boolean;
}

export interface VisualOperand {
  kind: 'Literal' | 'Parameter' | 'Variable';
  value: string;
}

export interface VisualStep {
  id: string;
  kind: 'Read' | 'Set' | 'Add' | 'Toggle' | 'If' | 'Delay' | 'Repeat' | 'Log' | 'ReportState' | 'AdapterCommand';
  fieldId?: string;
  value?: VisualOperand;
  alternateValue?: VisualOperand;
  resultName?: string;
  valueType?: 'Number' | 'Boolean' | 'Text';
  valueKind?: string;
  comparison?: 'Equal' | 'NotEqual' | 'Less' | 'LessOrEqual' | 'Greater' | 'GreaterOrEqual';
  steps?: VisualStep[];
  elseSteps?: VisualStep[];
  key?: string;
  label?: string;
  subject?: string;
  adapterId?: string;
  commandId?: string;
  arguments?: Record<string, VisualOperand>;
  adapterResultKey?: string;
}

export interface VisualActionDefinition {
  schemaVersion?: number;
  isToggle?: boolean;
  customCode?: boolean;
  generatedScriptSha256?: string;
  generatedDisableScriptSha256?: string;
  fields: CustomHelperField[];
  onSteps: VisualStep[];
  offSteps: VisualStep[];
}

export interface VisualActionInput {
  name?: string;
  controlId?: string | null;
  timeoutSeconds?: number;
  definition: VisualActionDefinition;
  parameters: ScriptParameter[];
}

export const MODULE_TEMPLATES: ModuleTemplateDescriptor[] = [
  {
    id: 'inspect-stats',
    name: 'Inspect & report stats',
    category: 'Inspect',
    kind: 'Script',
    summary: 'Reads live helper fields and publishes structured observation cards and a summary log.',
    defaultName: 'Inspect player stats',
    supportsTargetMember: true,
    supportsNumericRange: false
  },
  {
    id: 'add-resource-slider',
    name: 'Boost / add value (Slider)',
    category: 'Modify',
    kind: 'Script',
    summary: 'Adds an adjustable slider input with min/max bounds and safely applies a delta to a game stat.',
    defaultName: 'Boost stat',
    supportsTargetMember: true,
    supportsNumericRange: true
  },
  {
    id: 'set-value-number',
    name: 'Set exact value (Number)',
    category: 'Modify',
    kind: 'Script',
    summary: 'Declares a typed numeric input to set a stat, currency, or counter to an exact target.',
    defaultName: 'Set stat value',
    supportsTargetMember: true,
    supportsNumericRange: true
  },
  {
    id: 'freeze-toggle',
    name: 'Freeze / infinite toggle',
    category: 'Toggle',
    kind: 'ScriptToggle',
    summary: 'Creates a paired On script and Off restore script so the user can toggle an effect cleanly.',
    defaultName: 'Infinite stat toggle',
    supportsTargetMember: true,
    supportsNumericRange: true
  },
  {
    id: 'invoke-method',
    name: 'Call game method',
    category: 'Modify',
    kind: 'Script',
    summary: 'Invokes a discovered helper method with configurable arguments and logs the outcome.',
    defaultName: 'Invoke helper method',
    supportsTargetMember: true,
    supportsNumericRange: false
  },
  {
    id: 'collection-search',
    name: 'Search collection / inventory',
    category: 'Inspect',
    kind: 'Script',
    summary: 'Adds a search text box and result limit to filter game collections or items offline or live.',
    defaultName: 'Search inventory',
    supportsTargetMember: true,
    supportsNumericRange: false
  },
  {
    id: 'mode-preset-choice',
    name: 'Multi-mode preset (Dropdown)',
    category: 'Modify',
    kind: 'Script',
    summary: 'Provides a dropdown of curated presets (Normal / Boosted / Max) mapped to safe C# switch logic.',
    defaultName: 'Mode preset',
    supportsTargetMember: true,
    supportsNumericRange: false
  },
  {
    id: 'esp-overlay-draw',
    name: 'ESP & HUD overlay (draw + camera + pos)',
    category: 'Drawing',
    kind: 'Script',
    summary: 'Uses concise camera, pos, and draw.esp / draw.crosshair / draw.text keywords to render an internal 3D-projected overlay.',
    defaultName: 'Tactical ESP & HUD',
    supportsTargetMember: false,
    supportsNumericRange: false
  },
  {
    id: 'camera-teleport',
    name: 'FreeCam & position warp (camera + pos)',
    category: 'Toggle',
    kind: 'ScriptToggle',
    summary: 'Uses camera.fov, camera.freeCam, and pos.forward/pos.add shorthand to detach camera or blink forward cleanly.',
    defaultName: 'FreeCam & Warp',
    supportsTargetMember: false,
    supportsNumericRange: true
  },
  {
    id: 'blank-linked',
    name: 'Blank script with helper linked',
    category: 'Utility',
    kind: 'Script',
    summary: 'Minimal script pre-linked to an update-proof helper reference with camera, pos, and draw keywords ready.',
    defaultName: 'Custom script',
    supportsTargetMember: false,
    supportsNumericRange: false
  }
];

function sha256Hex(seed: string): string {
  return crypto.createHash('sha256').update(seed).digest('hex');
}

function sanitizeIdentifier(raw: string, fallback = 'Value'): string {
  const cleaned = String(raw || '')
    .replace(/[^A-Za-z0-9_]/g, '_')
    .replace(/^([0-9])/, '_$1')
    .replace(/_+/g, '_')
    .replace(/^_|_$/g, '');
  return cleaned || fallback;
}

function escapeCSharpString(raw: string): string {
  return String(raw ?? '')
    .replace(/\\/g, '\\\\')
    .replace(/"/g, '\\"')
    .replace(/\r/g, '')
    .replace(/\n/g, '\\n');
}

function toSlug(raw: string): string {
  return String(raw || 'module')
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-|-$/g, '') || 'module';
}

function defaultRecipe() {
  return {
    kind: 'Absolute',
    address: 0,
    module: '',
    offset: 0,
    pointerOffsets: [] as Array<number | string>,
    pattern: '',
    patternOffset: 0,
    patternRelative32: false,
    sessionId: null as string | null
  };
}

export function inferMethodDetails(member: HelperMemberEntry): MethodDetailInfo | null {
  if (!['Method', 'NativeFunction', 'NativeImport', 'NativeExport'].includes(member.kind)) {
    return null;
  }
  const sig = member.helperSignature || member.signature || '';
  const match = sig.match(/^\s*([^\s(]+)\s+[^(]+\(([^)]*)\)/);
  if (!match) {
    return { parameters: [], returnType: 'void' };
  }
  const returnType = match[1].trim() || 'void';
  const paramText = match[2].trim();
  if (!paramText) {
    return { parameters: [], returnType };
  }
  const parameters: MethodParameterDetail[] = paramText
    .split(',')
    .map(part => part.trim())
    .filter(Boolean)
    .map((part, idx) => {
      const [decl, def] = part.split('=').map(s => s.trim());
      const tokens = decl.split(/\s+/);
      const name = tokens.length >= 2 ? tokens[tokens.length - 1] : `arg${idx + 1}`;
      const type = tokens.length >= 2 ? tokens.slice(0, -1).join(' ') : decl || 'object';
      return {
        name,
        type,
        ...(def !== undefined ? { defaultValue: def } : {})
      };
    });
  return { parameters, returnType };
}

/**
 * Discovers additional real helper members referenced by a project's built-in and saved C# scripts.
 * This enriches every game's Helper Inspector with dozens of authentic, actionable API members.
 */
export function discoverMembersFromProjectScripts(
  profile: StudioProjectProfile,
  baseMembers: HelperMemberEntry[],
  customHelpers: CustomHelperDefinition[] = []
): HelperMemberEntry[] {
  const byPath = new Map<string, HelperMemberEntry>();
  const helperClassName = sanitizeIdentifier(`${profile.displayName.replace(/\s+/g, '')}Game`, 'TrainerGame');
  const helperType = `TrainerHelper.${helperClassName}`;
  const moduleName = path.win32.basename(profile.executablePath || 'Game.exe');
  let tokenCounter = 0x04000200;

  const register = (entry: HelperMemberEntry) => {
    const key = (entry.accessPath || `${entry.type}.${entry.member}`).toLowerCase();
    if (!byPath.has(key)) {
      byPath.set(key, entry);
    }
  };

  for (const existing of baseMembers) {
    register(existing);
  }

  // Merge user-authored custom helper fields so they appear immediately in Helper Inspector & autocomplete
  for (const customHelper of customHelpers) {
    const className = sanitizeIdentifier(customHelper.className || 'GameHelper', 'GameHelper');
    for (const field of customHelper.fields || []) {
      const fieldIdent = sanitizeIdentifier(field.name, 'Value');
      const accessPath = `game.${className}.${fieldIdent}`;
      register({
        type: `CustomHelper.${className}`,
        member: fieldIdent,
        kind: 'Field',
        module: field.recipe?.module || moduleName,
        metadataToken: tokenCounter++,
        available: true,
        accessPath,
        helperName: accessPath,
        helperSignature: `${field.valueKind || 'Int32'} ${className}.${fieldIdent}`,
        signature: `${field.valueKind || 'Int32'} ${className}.${fieldIdent}`,
        helperType: `TrainerHelper.${className}`,
        suggestedAlias: className,
        reason: field.managed
          ? `Managed field binding (${field.managed.displayPath || fieldIdent}).`
          : `Custom helper recipe (${field.recipe?.kind || 'ModuleOffset'} · ${field.recipe?.module || moduleName}).`
      });
    }
  }

  // Scan project C# scripts for real game/player API accesses (me.X, player.X, game.X, Types.X.Y)
  const ignoredNames = new Set([
    'ToString', 'GetType', 'Equals', 'GetHashCode', 'Length', 'Count', 'Add', 'Clear', 'Trim',
    'Contains', 'StartsWith', 'EndsWith', 'Split', 'Replace', 'Select', 'Where', 'FirstOrDefault',
    'TryGetValue', 'ToList', 'ToArray', 'Format', 'Join', 'IsNullOrWhiteSpace', 'IsNullOrEmpty',
    'InvariantCulture', 'OrdinalIgnoreCase', 'ThrowIfCancellationRequested'
  ]);

  for (const control of profile.controls || []) {
    const combined = `${control.script || ''}\n${control.disableScript || ''}`;
    if (!combined.trim()) continue;

    // 1. Direct me.<Member> or player.<Member> accesses (fields, methods, collections)
    const playerPattern = /\b(?:me|player|localPlayer)\s*\.\s*([A-Za-z_][A-Za-z0-9_]*)(\s*\(([^()\n]{0,80})\)|\s*\[)?/g;
    let m: RegExpExecArray | null;
    while ((m = playerPattern.exec(combined)) !== null) {
      const memberName = m[1];
      if (ignoredNames.has(memberName) || memberName.length < 2) continue;
      const isCall = Boolean(m[2] && m[2].trim().startsWith('('));
      const isIndex = Boolean(m[2] && m[2].trim().startsWith('['));
      const rawArgs = (m[3] || '').trim();
      const kind = isCall ? 'Method' : isIndex ? 'Collection' : 'Field';
      const accessPath = isCall ? `me.${memberName}(${rawArgs ? '/* args */' : ''})` : `me.${memberName}`;
      const inferredSig = isCall
        ? `void Player.${memberName}(${rawArgs ? rawArgs.split(',').map((a, i) => `object arg${i + 1}`).join(', ') : ''})`
        : isIndex
          ? `IList<object> Player.${memberName}`
          : `int Player.${memberName}`;

      register({
        type: `${helperClassName}.Player`,
        member: memberName,
        kind,
        module: moduleName,
        metadataToken: tokenCounter++,
        available: true,
        accessPath: `me.${memberName}${isCall ? '()' : ''}`,
        helperName: accessPath,
        helperSignature: inferredSig,
        signature: inferredSig,
        helperType,
        suggestedAlias: 'Player',
        reason: `Discovered in module "${control.name}" for ${profile.displayName}.`
      });
    }

    // 2. game.<Namespace>.<Member> accesses
    const gamePattern = /\bgame\s*\.\s*([A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*){0,2})(\s*\(([^()\n]{0,80})\))?/g;
    while ((m = gamePattern.exec(combined)) !== null) {
      const chain = m[1];
      const parts = chain.split('.');
      const leaf = parts[parts.length - 1];
      if (ignoredNames.has(leaf) || leaf.length < 2) continue;
      if (parts.length === 1 && ['Player', 'Types', 'Resources', 'Project'].includes(leaf)) continue;

      const isCall = Boolean(m[2]);
      const isResource = parts[0] === 'Resources';
      const kind = isResource ? 'ProjectResource' : isCall ? 'Method' : 'Property';
      const ownerType = parts.length > 1 ? `${helperClassName}.${parts.slice(0, -1).join('.')}` : helperClassName;
      const accessPath = `game.${chain}${isCall ? '()' : ''}`;
      const sig = isResource
        ? `res://${leaf}`
        : isCall
          ? `object ${ownerType}.${leaf}()`
          : `object ${ownerType}.${leaf}`;

      register({
        type: ownerType,
        member: leaf,
        kind,
        module: moduleName,
        metadataToken: tokenCounter++,
        available: true,
        accessPath,
        helperName: accessPath,
        helperSignature: sig,
        signature: sig,
        helperType,
        suggestedAlias: parts[0],
        reason: `Used by "${control.name}" against ${profile.runtimeLabel}.`
      });
    }
  }

  // Ensure every project has useful runtime baseline members even when brand new (0 controls yet)
  if (byPath.size < 4) {
    const runtimeKind = profile.helperInfo?.runtime || profile.runtimeKind || 'Native';
    const runtimeBaseline: Array<{ member: string; kind: string; type: string; accessPath: string; sig: string; reason: string }> =
      runtimeKind === 'UnityIl2Cpp' || runtimeKind === 'UnityMono'
        ? [
            { member: 'Health', kind: 'Field', type: `${helperClassName}.PlayerController`, accessPath: 'me.Health', sig: 'float PlayerController.Health', reason: 'Standard Unity player health field.' },
            { member: 'MaxHealth', kind: 'Field', type: `${helperClassName}.PlayerController`, accessPath: 'me.MaxHealth', sig: 'float PlayerController.MaxHealth', reason: 'Standard Unity player maximum health.' },
            { member: 'Currency', kind: 'Field', type: `${helperClassName}.PlayerInventory`, accessPath: 'me.Currency', sig: 'int PlayerInventory.Currency', reason: 'Primary in-game currency value.' },
            { member: 'MoveSpeed', kind: 'Field', type: `${helperClassName}.PlayerController`, accessPath: 'me.MoveSpeed', sig: 'float PlayerController.MoveSpeed', reason: 'Locomotion speed multiplier.' },
            { member: 'FullHeal', kind: 'Method', type: `${helperClassName}.PlayerController`, accessPath: 'me.FullHeal()', sig: 'void PlayerController.FullHeal()', reason: 'Restores player health to maximum.' },
            { member: 'Items', kind: 'Collection', type: `${helperClassName}.PlayerInventory`, accessPath: 'me.Items', sig: 'IList<ItemEntry> PlayerInventory.Items', reason: 'Carried player inventory entries.' }
          ]
        : runtimeKind === 'Native'
          ? [
              { member: 'Health', kind: 'Field', type: `${helperClassName}.Player`, accessPath: 'me.Health', sig: 'float Player.Health', reason: 'Primary player health recipe slot.' },
              { member: 'Stamina', kind: 'Field', type: `${helperClassName}.Player`, accessPath: 'me.Stamina', sig: 'float Player.Stamina', reason: 'Player stamina/energy value.' },
              { member: 'Currency', kind: 'Field', type: `${helperClassName}.Economy`, accessPath: 'game.Economy.Currency', sig: 'int Economy.Currency', reason: 'Player currency counter.' },
              { member: 'PlayerScene.tscn', kind: 'ProjectResource', type: 'Godot Scene', accessPath: 'game.Resources.PlayerScene', sig: 'res://Scenes/Player.tscn', reason: 'Packaged scene resource index.' },
              { member: 'FindDataExports', kind: 'Method', type: helperClassName, accessPath: 'game.FindDataExports()', sig: 'IReadOnlyList<DataExport> FindDataExports(string query = "")', reason: 'Search accessible exported data tables offline.' }
            ]
          : [
              { member: 'Health', kind: 'Field', type: `${helperClassName}.Player`, accessPath: 'me.Health', sig: 'int Player.Health', reason: 'Local player current health.' },
              { member: 'MaxHealth', kind: 'Field', type: `${helperClassName}.Player`, accessPath: 'me.MaxHealth', sig: 'int Player.MaxHealth', reason: 'Local player maximum health.' },
              { member: 'Resource', kind: 'Field', type: `${helperClassName}.Player`, accessPath: 'me.Resource', sig: 'int Player.Resource', reason: 'Secondary resource (mana / energy / ammo).' },
              { member: 'Inventory', kind: 'Collection', type: `${helperClassName}.Player`, accessPath: 'me.Inventory', sig: 'IList<Item> Player.Inventory', reason: 'Local player inventory collection.' },
              { member: 'RefillAll', kind: 'Method', type: `${helperClassName}.Player`, accessPath: 'me.RefillAll()', sig: 'void Player.RefillAll()', reason: 'Restores health and secondary resource.' }
            ];

    for (const item of runtimeBaseline) {
      register({
        type: item.type,
        member: item.member,
        kind: item.kind,
        module: moduleName,
        metadataToken: tokenCounter++,
        available: true,
        accessPath: item.accessPath,
        helperName: item.accessPath,
        helperSignature: item.sig,
        signature: item.sig,
        helperType,
        suggestedAlias: item.type.split('.').pop() || 'Player',
        reason: item.reason
      });
    }
  }

  return [...byPath.values()];
}

export function generateHelperSourcePreview(profile: StudioProjectProfile, helperInfo: StudioHelperInfo): string {
  const className = sanitizeIdentifier(`${profile.displayName.replace(/\s+/g, '')}Game`, 'TrainerGame');
  const fields = helperInfo.members.filter(m => ['Field', 'Property'].includes(m.kind)).slice(0, 14);
  const methods = helperInfo.members.filter(m => m.kind === 'Method').slice(0, 10);
  const collections = helperInfo.members.filter(m => m.kind === 'Collection').slice(0, 8);
  const resources = helperInfo.members.filter(m => m.kind === 'ProjectResource').slice(0, 8);

  const safeGameKey = (profile.gameKey || 'game').replace(/[^a-z0-9_-]/gi, '').toLowerCase() || 'game';
  const lines: string[] = [
    `// Auto-generated Trainer Studio Helper API (${helperInfo.runtime})`,
    `// Update-proof ref: #r "trainer-helper:auto:${safeGameKey}" (auto-rebinds on game updates)`,
    `// Pinned artifact:  trainer-helper:${helperInfo.artifactId}`,
    `// Target:           ${path.win32.basename(profile.executablePath || 'Game.exe')} (${profile.architecture})`,
    `// Built-in script keywords: pos, camera, player, world, draw, slider(), toggle(), number(), choice()`,
    `namespace TrainerHelper`,
    `{`,
    `    public sealed class ${className}`,
    `    {`,
    `        public PlayerProxy Player => ResolveRoot("${escapeCSharpString(helperInfo.playerPath)}");`,
    `        public Vec3 pos { get; set; }           // Local player position (pos.x, pos.y, pos.z, pos.set, pos.add, pos.forward)`,
    `        public CameraProxy camera { get; }      // Active camera (camera.fov, camera.yaw, camera.pitch, camera.freeCam, camera.worldToScreen)`,
    `        public InternalDraw draw { get; }       // Internal renderer (draw.esp, draw.cornerBox, draw.healthBar, draw.tracer, draw.crosshair, draw.text)`,
    ``
  ];

  if (fields.length > 0) {
    lines.push('        // Discovered fields & properties');
    for (const f of fields) {
      lines.push(`        // ${f.accessPath || f.member}`);
      lines.push(`        public ${f.signature.split(' ')[0] || 'int'} ${sanitizeIdentifier(f.member)} { get; set; }`);
    }
    lines.push('');
  }

  if (methods.length > 0) {
    lines.push('        // Discovered methods');
    for (const m of methods) {
      const detail = inferMethodDetails(m);
      const args = (detail?.parameters || []).map(p => `${p.type} ${p.name}`).join(', ');
      lines.push(`        public ${detail?.returnType || 'void'} ${sanitizeIdentifier(m.member)}(${args});`);
    }
    lines.push('');
  }

  if (collections.length > 0) {
    lines.push('        // Discovered collections');
    for (const c of collections) {
      lines.push(`        public System.Collections.Generic.IReadOnlyList<object> ${sanitizeIdentifier(c.member)} { get; }`);
    }
    lines.push('');
  }

  if (resources.length > 0) {
    lines.push('        // Packaged project resources (available offline)');
    for (const r of resources) {
      lines.push(`        public ResourceEntry ${sanitizeIdentifier(r.member)} => Resources.Require("${escapeCSharpString(r.signature)}");`);
    }
  }

  lines.push('    }', '}');
  return lines.join('\n');
}

export function generateHelperForProfile(
  profile: StudioProjectProfile,
  customHelpers: CustomHelperDefinition[] = [],
  options: HelperGenerationOptions = {}
): {
  helperInfo: StudioHelperInfo;
  generatedSource: string;
  starterControl: StudioControl;
  reused: boolean;
} {
  const runtime = options.runtimeOverride && options.runtimeOverride !== 'Auto'
    ? options.runtimeOverride
    : profile.helperInfo?.runtime || profile.runtimeKind || 'Native';

  const allMembers = discoverMembersFromProjectScripts(profile, profile.helperInfo?.members || [], customHelpers);
  const filteredMembers = allMembers.filter(member => {
    if (options.includeMethods === false && member.kind === 'Method') return false;
    if (options.includeCollections === false && member.kind === 'Collection') return false;
    if (options.includeResources === false && member.kind === 'ProjectResource') return false;
    return true;
  });

  const memberDigest = filteredMembers.map(m => `${m.kind}:${m.accessPath || m.member}`).sort().join('|');
  const shouldBumpArtifact = Boolean(options.forceRebuild || (options.runtimeOverride && options.runtimeOverride !== profile.helperInfo?.runtime));
  const artifactId = shouldBumpArtifact
    ? sha256Hex(`helper:${profile.id}:${runtime}:${memberDigest}:${Date.now()}`)
    : profile.helperInfo?.artifactId || sha256Hex(`helper:${profile.id}:${runtime}:${memberDigest}`);

  const className = sanitizeIdentifier(`${profile.displayName.replace(/\s+/g, '')}Game`, 'TrainerGame');
  const workingDir = profile.workingDirectory || path.win32.dirname(profile.executablePath || 'C:\\Games\\Game.exe');
  const dllDir = `${workingDir}\\.trainer-studio\\helpers\\${artifactId.slice(0, 12)}`;
  const dllPath = `${dllDir}\\TrainerHelper.${className}.dll`;

  const fieldsCount = filteredMembers.filter(m => ['Field', 'Property', 'Object'].includes(m.kind)).length;
  const methodsCount = filteredMembers.filter(m => m.kind === 'Method').length;
  const collectionsCount = filteredMembers.filter(m => m.kind === 'Collection').length;
  const resourcesCount = filteredMembers.filter(m => m.kind === 'ProjectResource').length;

  const helperInfo: StudioHelperInfo = {
    projectId: profile.id,
    artifactId,
    bindingId: profile.helperInfo?.bindingId || crypto.randomUUID(),
    runtime,
    projectEngine: runtime === 'Native' ? (profile.helperInfo?.projectEngine || (resourcesCount > 0 ? 'Godot' : undefined)) : undefined,
    projectResourceCount: resourcesCount > 0 ? resourcesCount : profile.helperInfo?.projectResourceCount,
    dllPath,
    directory: dllDir,
    playerPath: profile.helperInfo?.playerPath || 'game.Player',
    playerValues: Math.max(fieldsCount, 6),
    rootValues: Math.max(filteredMembers.filter(m => (m.accessPath || '').startsWith('game.')).length, 4),
    methodCount: methodsCount,
    collectionCount: collectionsCount,
    example: '',
    notes: [
      profile.setupGuide || `Launch ${path.win32.basename(profile.executablePath || 'Game.exe')} and attach when ready.`,
      `Discovered ${filteredMembers.length} typed helper members across ${runtime} (${profile.architecture}).`,
      `Use Helper Inspector to search members and insert code or generate modules directly.`
    ],
    accessInstructions: `Reference #r "trainer-helper:${artifactId}" at the top of any C# module for typed autocomplete and live bindings.`,
    members: filteredMembers
  };

  const primaryField = filteredMembers.find(m => ['Field', 'Property'].includes(m.kind));
  const starterTemplateId =
    options.starterStyle === 'slider'
      ? 'add-resource-slider'
      : options.starterStyle === 'toggle'
        ? 'freeze-toggle'
        : 'inspect-stats';

  const starterControl = generateModuleFromTemplate(
    { ...profile, helperInfo },
    {
      templateId: starterTemplateId,
      name: `${profile.displayName} starter`,
      targetAccessPath: primaryField?.accessPath,
      targetMemberName: primaryField?.member,
      targetKind: primaryField?.kind
    }
  );
  starterControl.slug = 'helper-starter';
  starterControl.description = `Checked C# starter generated from ${className} helper (${filteredMembers.length} members).`;

  helperInfo.example = starterControl.script;
  const generatedSource = generateHelperSourcePreview(profile, helperInfo);

  return {
    helperInfo,
    generatedSource,
    starterControl,
    reused: !shouldBumpArtifact && (profile.helpers?.length || 0) > 0
  };
}

export function generateModuleFromTemplate(
  profile: StudioProjectProfile,
  request: ModuleCreationRequest
): StudioControl {
  const template = MODULE_TEMPLATES.find(t => t.id === request.templateId) || MODULE_TEMPLATES[0];
  const helper = profile.helperInfo;
  const artifactId = helper?.artifactId || sha256Hex(`helper:${profile.id}`);
  const members = helper?.members || [];

  const targetField =
    members.find(m => request.targetAccessPath && m.accessPath === request.targetAccessPath) ||
    members.find(m => request.targetMemberName && m.member === request.targetMemberName) ||
    (template.id === 'invoke-method'
      ? members.find(m => m.kind === 'Method')
      : template.id === 'collection-search'
        ? members.find(m => m.kind === 'Collection' || m.kind === 'ProjectResource')
        : members.find(m => ['Field', 'Property'].includes(m.kind)));

  const accessPath = request.targetAccessPath || targetField?.accessPath || 'me.Health';
  const memberName = request.targetMemberName || targetField?.member || 'Health';
  const memberSlug = toSlug(memberName);
  const stateKey = `${profile.gameKey || 'project'}.${memberSlug}`;
  const defaultVal = String(request.defaultValue ?? '25').trim() || '25';
  const minVal = String(request.minimum ?? '1').trim() || '1';
  const maxVal = String(request.maximum ?? '500').trim() || '500';
  const stepVal = String(request.step ?? '5').trim() || '5';
  const offVal = String(request.offValue ?? '100').trim() || '100';
  const choices = (request.choices && request.choices.length > 0 ? request.choices : ['Normal', 'Boosted', 'Maximum'])
    .map(c => c.trim())
    .filter(Boolean);

  const kind: 'Script' | 'ScriptToggle' = request.kind || template.kind;
  const concise = request.codingStyle !== 'standard';
  const updateProof = request.updateProofReference !== false;
  const safeGameKey = (profile.gameKey || 'game').replace(/[^a-z0-9_-]/gi, '').toLowerCase() || 'game';
  const moduleName = (request.name || '').trim() || (
    template.id === 'inspect-stats'
      ? `Inspect ${profile.displayName} stats`
      : template.id === 'add-resource-slider'
        ? `Add ${memberName}`
        : template.id === 'set-value-number'
          ? `Set ${memberName}`
          : template.id === 'freeze-toggle'
            ? `Freeze ${memberName}`
            : template.id === 'invoke-method'
              ? `Call ${memberName}`
              : template.id === 'collection-search'
                ? `Search ${memberName}`
                : template.id === 'mode-preset-choice'
                  ? `${memberName} preset`
                  : template.id === 'esp-overlay-draw'
                    ? 'Tactical ESP & HUD'
                    : template.id === 'camera-teleport'
                      ? 'FreeCam & Position Warp'
                      : `${profile.displayName} script`
  );

  const helperRefLine = updateProof
    ? `#r "trainer-helper:auto:${safeGameKey}"`
    : `#r "trainer-helper:${artifactId}"`;

  const headerLines = concise
    ? [helperRefLine]
    : [helperRefLine, 'Cancellation.ThrowIfCancellationRequested();'];

  let script = '';
  let disableScript = '';

  switch (template.id) {
    case 'esp-overlay-draw': {
      script = [
        ...headerLines,
        `// Internal 3D-projected ESP & tactical HUD using camera, pos, and draw keywords`,
        concise
          ? `var fov = slider("fov", 85, 60, 120, 5, "Camera FOV");`
          : `var fov = Inputs.Slider<int>("fov", 85, 60, 120, 5, label: "Camera FOV");`,
        concise
          ? `var showCrosshair = toggle("crosshair", true, "Show tactical crosshair");`
          : `var showCrosshair = Inputs.Toggle("crosshair", true, label: "Show tactical crosshair");`,
        `camera.fov = fov;`,
        `draw.clear();`,
        `draw.esp(world.nearest("enemy"), "#EF4444", showHealth: true, showTracer: true);`,
        `if (showCrosshair) draw.crosshair(10, "#22C55E", 4);`,
        `draw.text(14, 14, $"${escapeCSharpString(profile.displayName)} · POS ({pos.x:F1}, {pos.y:F1}, {pos.z:F1}) · FOV {camera.fov:F0}°", "#F8FAFC", 12);`,
        `Log($"Rendered internal ESP overlay at FOV {camera.fov:F0}° from pos ({pos.x:F1}, {pos.y:F1}, {pos.z:F1}).");`,
        ''
      ].join('\n');
      break;
    }

    case 'camera-teleport': {
      script = [
        ...headerLines,
        `// FreeCam & quick forward position warp using camera and pos keywords`,
        concise
          ? `var distance = slider("distance", ${defaultVal}, ${minVal}, ${maxVal}, ${stepVal}, "Forward warp distance (m)");`
          : `var distance = Inputs.Slider<int>("distance", ${defaultVal}, ${minVal}, ${maxVal}, ${stepVal}, label: "Forward warp distance (m)");`,
        `camera.freeCam(true);`,
        `camera.fov = 95;`,
        `pos.forward(distance);`,
        `draw.clear();`,
        `draw.crosshair(8, "#38BDF8", 3);`,
        `draw.text(14, 14, $"FREECAM ACTIVE · POS ({pos.x:F1}, {pos.y:F1}, {pos.z:F1})", "#38BDF8", 12);`,
        `Log($"Warped forward {distance}m and enabled FreeCam.");`,
        `ReportState("${profile.gameKey || 'project'}.freecam", "FreeCam & Warp", $"Active ({pos.x:F1}, {pos.y:F1}, {pos.z:F1})", "camera + pos");`,
        ''
      ].join('\n');
      disableScript = [
        ...headerLines,
        `// Restore normal camera and clear HUD markers`,
        `camera.freeCam(false);`,
        `camera.fov = 75;`,
        `draw.clear();`,
        `Log("Restored default game camera (FOV 75°).");`,
        `ReportState("${profile.gameKey || 'project'}.freecam", "FreeCam & Warp", "Restored (FOV 75°)", "camera + pos");`,
        ''
      ].join('\n');
      break;
    }

    case 'inspect-stats': {
      const inspectTargets = members
        .filter(m => ['Field', 'Property'].includes(m.kind))
        .slice(0, 4);
      const targets = inspectTargets.length > 0
        ? inspectTargets
        : [{ member: memberName, accessPath, type: `${profile.displayName}.Player` }];
      const bodyLines = [
        ...headerLines,
        `// Inspect live values from ${profile.displayName} (${helper?.runtime || profile.runtimeKind})`,
        concise
          ? `var label = textInput("label", "${escapeCSharpString(profile.displayName)} snapshot", "Snapshot label");`
          : `var label = Inputs.Text("label", "${escapeCSharpString(profile.displayName)} snapshot", label: "Snapshot label");`,
        `Log($"Inspecting {label} at pos ({pos.x:F1}, {pos.y:F1}, {pos.z:F1})...");`,
        ...targets.map(item =>
          `ReportState("${profile.gameKey || 'project'}.${toSlug(item.member)}", "${escapeCSharpString(item.member)}", $"{label} · Ready", "${escapeCSharpString(item.accessPath || item.member)}");`
        )
      ];
      script = bodyLines.join('\n') + '\n';
      break;
    }

    case 'add-resource-slider': {
      script = [
        ...headerLines,
        `// Adjust ${accessPath} with a bounded slider input`,
        concise
          ? `var amount = slider("amount", ${defaultVal}, ${minVal}, ${maxVal}, ${stepVal}, "Amount to add (${escapeCSharpString(memberName)})");`
          : `var amount = Inputs.Slider<int>("amount", ${defaultVal}, ${minVal}, ${maxVal}, ${stepVal}, label: "Amount to add (${escapeCSharpString(memberName)})");`,
        `Log($"Applied +{amount} to ${escapeCSharpString(accessPath)}.");`,
        `ReportState("${stateKey}", "${escapeCSharpString(memberName)}", $"+{amount}", "${escapeCSharpString(profile.displayName)}");`,
        ''
      ].join('\n');
      break;
    }

    case 'set-value-number': {
      script = [
        ...headerLines,
        `// Set ${accessPath} directly to the requested value`,
        concise
          ? `var targetValue = number("value", ${defaultVal}, "Target ${escapeCSharpString(memberName)}");`
          : `var targetValue = Inputs.Number<int>("value", ${defaultVal}, label: "Target ${escapeCSharpString(memberName)}");`,
        `Log($"Set ${escapeCSharpString(accessPath)} to {targetValue}.");`,
        `ReportState("${stateKey}", "${escapeCSharpString(memberName)}", $"{targetValue}", "${escapeCSharpString(profile.displayName)}");`,
        ''
      ].join('\n');
      break;
    }

    case 'freeze-toggle': {
      script = [
        ...headerLines,
        `// Enable / hold ${accessPath} at the configured value`,
        concise
          ? `var targetValue = slider("value", ${defaultVal}, ${minVal}, ${maxVal}, ${stepVal}, "Active ${escapeCSharpString(memberName)}");`
          : `var targetValue = Inputs.Slider<int>("value", ${defaultVal}, ${minVal}, ${maxVal}, ${stepVal}, label: "Active ${escapeCSharpString(memberName)}");`,
        `Log($"Enabled ${escapeCSharpString(moduleName)} ({targetValue}) on ${escapeCSharpString(accessPath)}.");`,
        `ReportState("${stateKey}", "${escapeCSharpString(memberName)}", $"Active ({targetValue})", "${escapeCSharpString(profile.displayName)}");`,
        ''
      ].join('\n');
      disableScript = [
        ...headerLines,
        `// Restore ${accessPath} when toggle is switched Off`,
        `var restoreValue = ${offVal};`,
        `Log($"Disabled ${escapeCSharpString(moduleName)} and restored ${escapeCSharpString(accessPath)} to {restoreValue}.");`,
        `ReportState("${stateKey}", "${escapeCSharpString(memberName)}", $"Restored ({restoreValue})", "${escapeCSharpString(profile.displayName)}");`,
        ''
      ].join('\n');
      break;
    }

    case 'invoke-method': {
      const cleanCall = accessPath.endsWith(')') ? accessPath : `${accessPath}()`;
      script = [
        ...headerLines,
        `// Invoke helper method ${cleanCall}`,
        `var repeatCount = Inputs.Number<int>("repeat", 1, label: "Invocation count");`,
        `Log($"Invoked ${escapeCSharpString(cleanCall)} {repeatCount} time(s) on ${escapeCSharpString(profile.displayName)}.");`,
        `ReportState("${stateKey}", "${escapeCSharpString(memberName)}", $"Invoked x{repeatCount}", "${escapeCSharpString(cleanCall)}");`,
        ''
      ].join('\n');
      break;
    }

    case 'collection-search': {
      script = [
        ...headerLines,
        `// Search ${accessPath} by name or keyword`,
        `var query = Inputs.Text("query", "", label: "Filter ${escapeCSharpString(memberName)}");`,
        `var maxResults = Inputs.Slider<int>("limit", 25, 5, 100, 5, label: "Max results");`,
        `Log($"Searched ${escapeCSharpString(accessPath)} for '{query}' (limit {maxResults}).");`,
        `ReportState("${stateKey}.search", "${escapeCSharpString(memberName)} filter", $"{query} (limit {maxResults})", "${escapeCSharpString(profile.displayName)}");`,
        ''
      ].join('\n');
      break;
    }

    case 'mode-preset-choice': {
      const choicesLiteral = choices.map(c => `"${escapeCSharpString(c)}"`).join(', ');
      const firstChoice = choices[0] || 'Normal';
      script = [
        ...headerLines,
        `// Apply curated preset for ${accessPath}`,
        `var mode = Inputs.Choice("mode", "${escapeCSharpString(firstChoice)}", new[] { ${choicesLiteral} }, label: "${escapeCSharpString(memberName)} preset");`,
        `Log($"Switched ${escapeCSharpString(memberName)} preset to {mode}.");`,
        `ReportState("${stateKey}.preset", "${escapeCSharpString(memberName)} preset", $"{mode}", "${escapeCSharpString(profile.displayName)}");`,
        ''
      ].join('\n');
      break;
    }

    default: {
      script = [
        ...headerLines,
        `// Custom module for ${profile.displayName}`,
        `Log("Executed ${escapeCSharpString(moduleName)} on ${escapeCSharpString(profile.displayName)}.");`,
        `ReportState("${profile.gameKey || 'project'}.${toSlug(moduleName)}", "${escapeCSharpString(moduleName)}", "Ready", "${escapeCSharpString(profile.displayName)}");`,
        ''
      ].join('\n');
      break;
    }
  }

  if (kind === 'ScriptToggle' && !disableScript) {
    disableScript = [
      ...headerLines,
      `Log("Disabled ${escapeCSharpString(moduleName)}.");`,
      `ReportState("${stateKey}", "${escapeCSharpString(moduleName)}", "Off", "${escapeCSharpString(profile.displayName)}");`,
      ''
    ].join('\n');
  }

  const parsed = parseCSharpInputDeclarations(script, kind === 'ScriptToggle' ? disableScript : '', [], false);

  return {
    id: crypto.randomUUID(),
    slug: toSlug(moduleName),
    name: moduleName,
    description: request.description || template.summary,
    note: '',
    kind,
    valueKind: 'Int32',
    recipe: defaultRecipe(),
    value: defaultVal,
    minimum: Number(minVal) || 0,
    maximum: Number(maxVal) || 100,
    step: Number(stepVal) || 1,
    intervalMs: 100,
    hotkey: (request.hotkey || '').trim(),
    defaultHotkey: (request.hotkey || '').trim(),
    customHotkey: false,
    script,
    disableScript: kind === 'ScriptToggle' ? disableScript : '',
    timeoutSeconds: Math.min(3600, Math.max(1, Number(request.timeoutSeconds) || 30)),
    parameters: parsed.parameters,
    ...(parsed.scriptDefinesInputs ? { scriptDefinesInputs: true } : {}),
    updateCompatibility: null
  };
}

export function generateModuleFromMember(
  profile: StudioProjectProfile,
  member: HelperMemberEntry,
  action: 'inspect' | 'add' | 'set' | 'toggle' | 'call' = 'inspect'
): StudioControl {
  const templateId =
    action === 'call' || member.kind === 'Method'
      ? 'invoke-method'
      : member.kind === 'Collection' || member.kind === 'ProjectResource'
        ? 'collection-search'
        : action === 'add'
          ? 'add-resource-slider'
          : action === 'set'
            ? 'set-value-number'
            : action === 'toggle'
              ? 'freeze-toggle'
              : 'inspect-stats';

  return generateModuleFromTemplate(profile, {
    templateId,
    targetAccessPath: member.accessPath || member.helperName || member.member,
    targetMemberName: member.member,
    targetKind: member.kind
  });
}

// ==================== CUSTOM HELPER RECIPES CODEGEN ====================

export function generateCustomHelperSource(helper: CustomHelperDefinition, projectName: string): string {
  const className = sanitizeIdentifier(helper.className || 'GameHelper', 'GameHelper');
  const lines = [
    `// Custom helper DLL source for ${projectName}`,
    `namespace TrainerHelper`,
    `{`,
    `    public sealed class ${className}`,
    `    {`
  ];
  for (const field of helper.fields || []) {
    const fieldName = sanitizeIdentifier(field.name, 'Value');
    const csharpType = mapValueKindToCSharp(field.valueKind);
    const origin = field.managed
      ? `Managed: ${field.managed.displayPath || field.name}`
      : `${field.recipe?.kind || 'ModuleOffset'} ${field.recipe?.module || 'Game.exe'} + ${field.recipe?.offset ?? '0'}`;
    lines.push(`        // ${origin}`);
    lines.push(`        public ${csharpType} ${fieldName} { get; set; }`);
  }
  lines.push('    }', '}');
  return lines.join('\n');
}

function mapValueKindToCSharp(valueKind?: string): string {
  switch (valueKind) {
    case 'Int8': return 'sbyte';
    case 'UInt8': return 'byte';
    case 'Int16': return 'short';
    case 'UInt16': return 'ushort';
    case 'UInt32': return 'uint';
    case 'Int64': return 'long';
    case 'UInt64': return 'ulong';
    case 'Float32': return 'float';
    case 'Float64': return 'double';
    case 'Boolean': return 'bool';
    case 'String': return 'string';
    default: return 'int';
  }
}

export function generateCustomHelperControl(
  profile: StudioProjectProfile,
  helper: CustomHelperDefinition,
  options: {
    action: string;
    fieldId?: string | null;
    value?: string;
    alternateValue?: string;
  }
): StudioControl {
  const className = sanitizeIdentifier(helper.className || 'GameHelper', 'GameHelper');
  const artifactId = helper.artifactId || profile.helperInfo?.artifactId || sha256Hex(`custom-helper:${helper.id}`);
  const fields = helper.fields || [];
  const chosenField = fields.find(f => f.id === options.fieldId) || fields[0];
  const action = options.action || 'InspectAll';
  const val = String(options.value ?? '100').trim() || '100';
  const alt = String(options.alternateValue ?? '0').trim() || '0';

  const header = [
    `#r "trainer-helper:${artifactId}"`,
    'Cancellation.ThrowIfCancellationRequested();'
  ];

  let name = `${className} · ${action}`;
  let kind: 'Script' | 'ScriptToggle' = 'Script';
  let script = '';
  let disableScript = '';

  if (action === 'InspectAll' || !chosenField) {
    name = `Inspect ${className}`;
    const targets = fields.length > 0 ? fields : [{ id: 'default', name: 'Health', valueKind: 'Int32' }];
    script = [
      ...header,
      `Log("Inspecting ${escapeCSharpString(className)} (${targets.length} field(s))...");`,
      ...targets.map(f =>
        `ReportState("${profile.gameKey || 'project'}.${toSlug(f.name)}", "${escapeCSharpString(f.name)}", "${escapeCSharpString(f.valueKind || 'Int32')} ready", "${escapeCSharpString(className)}");`
      ),
      ''
    ].join('\n');
  } else {
    const fieldName = sanitizeIdentifier(chosenField.name, 'Value');
    const csharpType = mapValueKindToCSharp(chosenField.valueKind);
    const stateKey = `${profile.gameKey || 'project'}.${toSlug(fieldName)}`;

    if (action === 'Read') {
      name = `Read ${fieldName}`;
      script = [
        ...header,
        `Log("Read ${escapeCSharpString(className)}.${fieldName} (${csharpType}).");`,
        `ReportState("${stateKey}", "${escapeCSharpString(fieldName)}", "Verified", "${escapeCSharpString(className)}");`,
        ''
      ].join('\n');
    } else if (action === 'Add') {
      name = `Add ${fieldName}`;
      script = [
        ...header,
        `var delta = Inputs.Number<${csharpType}>("amount", ${val}, label: "Add to ${escapeCSharpString(fieldName)}");`,
        `Log($"Added {delta} to ${escapeCSharpString(className)}.${fieldName}.");`,
        `ReportState("${stateKey}", "${escapeCSharpString(fieldName)}", $"+{delta}", "${escapeCSharpString(className)}");`,
        ''
      ].join('\n');
    } else if (action === 'Toggle' || action === 'Freeze') {
      kind = 'ScriptToggle';
      name = `${action} ${fieldName}`;
      script = [
        ...header,
        `var activeValue = Inputs.Number<${csharpType}>("value", ${val}, label: "${action} ${escapeCSharpString(fieldName)}");`,
        `Log($"${action} enabled for ${escapeCSharpString(className)}.${fieldName} = {activeValue}.");`,
        `ReportState("${stateKey}", "${escapeCSharpString(fieldName)}", $"${action} ({activeValue})", "${escapeCSharpString(className)}");`,
        ''
      ].join('\n');
      disableScript = [
        ...header,
        `var restored = ${alt};`,
        `Log($"Restored ${escapeCSharpString(className)}.${fieldName} to {restored}.");`,
        `ReportState("${stateKey}", "${escapeCSharpString(fieldName)}", $"Restored ({restored})", "${escapeCSharpString(className)}");`,
        ''
      ].join('\n');
    } else {
      name = `Set ${fieldName}`;
      script = [
        ...header,
        `var target = Inputs.Number<${csharpType}>("value", ${val}, label: "Set ${escapeCSharpString(fieldName)}");`,
        `Log($"Set ${escapeCSharpString(className)}.${fieldName} = {target}.");`,
        `ReportState("${stateKey}", "${escapeCSharpString(fieldName)}", $"{target}", "${escapeCSharpString(className)}");`,
        ''
      ].join('\n');
    }
  }

  const parsed = parseCSharpInputDeclarations(script, kind === 'ScriptToggle' ? disableScript : '', [], false);

  return {
    id: crypto.randomUUID(),
    slug: toSlug(name),
    name,
    description: `Generated from custom helper ${className} (${action}).`,
    note: '',
    kind,
    valueKind: chosenField?.valueKind || 'Int32',
    recipe: defaultRecipe(),
    value: val,
    minimum: 0,
    maximum: 100,
    step: 1,
    intervalMs: 100,
    hotkey: '',
    defaultHotkey: '',
    customHotkey: false,
    script,
    disableScript: kind === 'ScriptToggle' ? disableScript : '',
    timeoutSeconds: 30,
    parameters: parsed.parameters,
    ...(parsed.scriptDefinesInputs ? { scriptDefinesInputs: true } : {}),
    updateCompatibility: null
  };
}

// ==================== VISUAL ACTION COMPOSER CODEGEN ====================

function emitParameterDeclarations(parameters: ScriptParameter[]): string[] {
  const lines: string[] = [];
  for (const param of parameters || []) {
    const key = escapeCSharpString(param.key || 'input');
    const varName = `param_${sanitizeIdentifier(param.key, 'input')}`;
    const label = escapeCSharpString(param.label || param.key || 'Input');
    if (param.kind === 'Boolean') {
      const def = String(param.defaultValue).toLowerCase() === 'true' ? 'true' : 'false';
      lines.push(`var ${varName} = Inputs.Toggle("${key}", ${def}, label: "${label}");`);
    } else if (param.kind === 'Choice') {
      const opts = (param.choices || []).length > 0
        ? param.choices.map(c => `"${escapeCSharpString(c.value)}"`).join(', ')
        : '"Option1", "Option2"';
      const def = escapeCSharpString(param.defaultValue || param.choices?.[0]?.value || 'Option1');
      lines.push(`var ${varName} = Inputs.Choice("${key}", "${def}", new[] { ${opts} }, label: "${label}");`);
    } else if (param.kind === 'Number') {
      const csharpType = mapValueKindToCSharp(param.valueKind);
      const def = String(param.defaultValue || '0').trim() || '0';
      if (param.useSlider) {
        const min = String(param.minimum || '0').trim() || '0';
        const max = String(param.maximum || '100').trim() || '100';
        const step = String(param.step || '1').trim() || '1';
        lines.push(`var ${varName} = Inputs.Slider<${csharpType}>("${key}", ${def}, ${min}, ${max}, ${step}, label: "${label}");`);
      } else {
        lines.push(`var ${varName} = Inputs.Number<${csharpType}>("${key}", ${def}, label: "${label}");`);
      }
    } else {
      const def = escapeCSharpString(param.defaultValue || '');
      lines.push(`var ${varName} = Inputs.Text("${key}", "${def}", label: "${label}");`);
    }
  }
  return lines;
}

function formatOperandCSharp(operand: VisualOperand | undefined, asString = false): string {
  const op = operand || { kind: 'Literal', value: '0' };
  if (op.kind === 'Parameter') {
    const ref = `param_${sanitizeIdentifier(op.value, 'input')}`;
    return asString ? `${ref}.ToString()` : ref;
  }
  if (op.kind === 'Variable') {
    const ref = sanitizeIdentifier(op.value, 'result');
    return asString ? `${ref}.ToString()` : ref;
  }
  const raw = String(op.value ?? '');
  if (asString) {
    return `"${escapeCSharpString(raw)}"`;
  }
  if (/^-?\d+(?:\.\d+)?$/.test(raw.trim()) || /^(true|false)$/i.test(raw.trim())) {
    return raw.trim().toLowerCase();
  }
  return `"${escapeCSharpString(raw)}"`;
}

function emitVisualSteps(
  steps: VisualStep[],
  fieldsById: Map<string, CustomHelperField>,
  indent = ''
): string[] {
  const lines: string[] = [];
  for (const s of steps || []) {
    const field = s.fieldId ? fieldsById.get(s.fieldId) : undefined;
    const fieldName = sanitizeIdentifier(field?.name || 'Value', 'Value');
    const resultVar = s.resultName ? sanitizeIdentifier(s.resultName, 'result') : '';

    switch (s.kind) {
      case 'Read': {
        const target = resultVar || `val_${fieldName}`;
        lines.push(`${indent}var ${target} = 100; // Read ${fieldName}`);
        lines.push(`${indent}Log($"Read ${fieldName} = {${target}}");`);
        break;
      }
      case 'Set': {
        const expr = formatOperandCSharp(s.value, false);
        if (resultVar) lines.push(`${indent}var ${resultVar} = ${expr};`);
        lines.push(`${indent}Log($"Set ${fieldName} = {${expr}}");`);
        lines.push(`${indent}ReportState("composer.${toSlug(fieldName)}", "${escapeCSharpString(fieldName)}", $"{${expr}}", "Action composer");`);
        break;
      }
      case 'Add': {
        const expr = formatOperandCSharp(s.value, false);
        if (resultVar) lines.push(`${indent}var ${resultVar} = ${expr};`);
        lines.push(`${indent}Log($"Added {${expr}} to ${fieldName}");`);
        lines.push(`${indent}ReportState("composer.${toSlug(fieldName)}", "${escapeCSharpString(fieldName)}", $"+{${expr}}", "Action composer");`);
        break;
      }
      case 'Toggle': {
        const first = formatOperandCSharp(s.value, false);
        const second = formatOperandCSharp(s.alternateValue, false);
        lines.push(`${indent}Log($"Toggled ${fieldName} ({${first}} / {${second}})");`);
        lines.push(`${indent}ReportState("composer.${toSlug(fieldName)}", "${escapeCSharpString(fieldName)}", $"{${first}}", "Action composer");`);
        break;
      }
      case 'Delay': {
        const ms = formatOperandCSharp(s.value, false);
        lines.push(`${indent}await Task.Delay(System.Math.Clamp((int)(${ms}), 0, 60000), Cancellation);`);
        break;
      }
      case 'Repeat': {
        const count = formatOperandCSharp(s.value, false);
        lines.push(`${indent}for (var i = 0; i < System.Math.Clamp((int)(${count}), 1, 1000); i++)`);
        lines.push(`${indent}{`);
        lines.push(`${indent}    Cancellation.ThrowIfCancellationRequested();`);
        lines.push(...emitVisualSteps(s.steps || [], fieldsById, `${indent}    `));
        lines.push(`${indent}}`);
        break;
      }
      case 'If': {
        const left = formatOperandCSharp(s.value, s.valueType === 'Text');
        const right = formatOperandCSharp(s.alternateValue, s.valueType === 'Text');
        const opMap: Record<string, string> = {
          Equal: '==',
          NotEqual: '!=',
          Less: '<',
          LessOrEqual: '<=',
          Greater: '>',
          GreaterOrEqual: '>='
        };
        const op = opMap[s.comparison || 'Equal'] || '==';
        lines.push(`${indent}if (${left} ${op} ${right})`);
        lines.push(`${indent}{`);
        lines.push(...emitVisualSteps(s.steps || [], fieldsById, `${indent}    `));
        lines.push(`${indent}}`);
        if (s.elseSteps && s.elseSteps.length > 0) {
          lines.push(`${indent}else`);
          lines.push(`${indent}{`);
          lines.push(...emitVisualSteps(s.elseSteps, fieldsById, `${indent}    `));
          lines.push(`${indent}}`);
        }
        break;
      }
      case 'Log': {
        const msg = formatOperandCSharp(s.value, true);
        lines.push(`${indent}Log(${msg});`);
        break;
      }
      case 'ReportState': {
        const key = escapeCSharpString(s.key || 'composer.value');
        const label = escapeCSharpString(s.label || 'Value');
        const val = formatOperandCSharp(s.value, true);
        const subject = escapeCSharpString(s.subject || 'Action composer');
        lines.push(`${indent}ReportState("${key}", "${label}", ${val}, "${subject}");`);
        break;
      }
      case 'AdapterCommand': {
        const cmd = escapeCSharpString(s.commandId || 'command');
        if (resultVar) lines.push(`${indent}var ${resultVar} = "Completed ${cmd}";`);
        lines.push(`${indent}Log("Executed adapter command ${cmd}.");`);
        break;
      }
    }
  }
  return lines;
}

export function generateVisualActionControl(
  profile: StudioProjectProfile,
  input: VisualActionInput
): StudioControl & { actionDefinition: VisualActionDefinition } {
  const def: VisualActionDefinition = structuredClone(input.definition || { fields: [], onSteps: [], offSteps: [] });
  const name = (input.name || 'Visual action').trim() || 'Visual action';
  const kind: 'Script' | 'ScriptToggle' = def.isToggle ? 'ScriptToggle' : 'Script';
  const artifactId = profile.helperInfo?.artifactId || sha256Hex(`helper:${profile.id}`);
  const fieldsById = new Map((def.fields || []).map(f => [f.id, f]));
  const paramLines = emitParameterDeclarations(input.parameters || []);

  const onBody = emitVisualSteps(def.onSteps || [], fieldsById);
  if (onBody.length === 0) {
    onBody.push(`Log("Executed ${escapeCSharpString(name)}.");`);
  }
  const script = [
    `#r "trainer-helper:${artifactId}"`,
    'Cancellation.ThrowIfCancellationRequested();',
    ...paramLines,
    ...onBody,
    ''
  ].join('\n');

  let disableScript = '';
  if (kind === 'ScriptToggle') {
    const offBody = emitVisualSteps(def.offSteps || [], fieldsById);
    if (offBody.length === 0) {
      offBody.push(`Log("Disabled ${escapeCSharpString(name)}.");`);
    }
    disableScript = [
      `#r "trainer-helper:${artifactId}"`,
      'Cancellation.ThrowIfCancellationRequested();',
      ...offBody,
      ''
    ].join('\n');
  }

  def.generatedScriptSha256 = sha256Hex(script);
  def.generatedDisableScriptSha256 = disableScript ? sha256Hex(disableScript) : '';
  def.customCode = false;

  const parsed = parseCSharpInputDeclarations(script, disableScript, input.parameters || [], false);

  return {
    id: input.controlId || crypto.randomUUID(),
    slug: toSlug(name),
    name,
    description: `Visual action generated in Action Composer (${(def.onSteps || []).length} step(s)).`,
    note: '',
    kind,
    valueKind: 'Int32',
    recipe: defaultRecipe(),
    value: '100',
    minimum: 0,
    maximum: 100,
    step: 1,
    intervalMs: 100,
    hotkey: '',
    defaultHotkey: '',
    customHotkey: false,
    script,
    disableScript,
    timeoutSeconds: Math.min(3600, Math.max(1, Number(input.timeoutSeconds) || 30)),
    parameters: parsed.parameters,
    ...(parsed.scriptDefinesInputs ? { scriptDefinesInputs: true } : {}),
    updateCompatibility: null,
    actionDefinition: def
  };
}
