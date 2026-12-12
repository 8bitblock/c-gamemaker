import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import {
  buildEngineCatalog,
  buildHelperArtifact,
  buildPreviewFrameFromCode,
  compileCSharpScript,
  createProcessMemory,
  executeScript,
  filterMemoryCells,
  formatCSharpScript,
  generateActionComposerControl,
  generateModuleFromTemplate,
  getCompletions,
  getModuleTemplates,
  getSignatureHelp,
  normalizeHexAddress,
  parseIntegerLoose,
  parseScriptInputs,
  type EngineCatalog,
  type MemoryCell,
  type MemoryModuleInfo
} from './maker-tools-logic.ts';

export type StudioChannel = 'launcher' | 'maker';

export interface StudioEvent {
  channel: StudioChannel;
  name: string;
  data: unknown;
}

export interface RunningProcessInfo {
  processId: number;
  name: string;
  executablePath: string;
  architecture: string;
  startTimeUtcTicks: string;
  engine: string;
}

export interface ProjectFileRecord {
  id: string;
  relativePath: string;
  size: number;
  includeInNextBuild: boolean;
  builderOnly: boolean;
  referenceAliases?: string[];
}

export interface CustomHelperDefinition {
  id: string;
  className: string;
  name?: string;
  engine?: string;
  fields: Array<{
    id: string;
    name: string;
    valueKind: string;
    minimum: string;
    maximum: string;
    managed?: { displayPath?: string; rootType?: string; isBoolean?: boolean } | null;
    recipe: {
      kind: string;
      address: string;
      module: string;
      offset: string;
      pointerOffsets: string[];
      pattern: string;
      patternOffset: string;
      patternRelative32: boolean;
      sessionId: string | null;
    };
  }>;
}

export interface AdapterDefinition {
  id: string;
  name: string;
  runtime: 'CoreClr' | 'Native' | 'UnityIl2Cpp';
  transport?: string;
  launchEnabled: boolean;
  sources: Array<{ name: string; content: string }>;
  commands: Array<{
    id: string;
    name: string;
    description: string;
    mutates: boolean;
    arguments: Array<{
      key: string;
      label: string;
      kind: string;
      numericType: string | null;
      defaultValue: string;
      minimum: string;
      maximum: string;
      choices: string[];
    }>;
    results: Array<{
      key: string;
      label: string;
      kind: string;
      numericType: string | null;
      defaultValue: string;
      minimum: string;
      maximum: string;
      choices: string[];
    }>;
  }>;
}

export interface TrainerControlRecord {
  id: string;
  name: string;
  kind: 'Script' | 'ScriptToggle' | 'Action' | 'Toggle' | 'Value' | 'Watch' | 'Slider';
  valueKind: string;
  recipe: {
    kind: string;
    address: number | string;
    module: string;
    offset: number | string;
    pointerOffsets: Array<number | string>;
    pattern: string;
    patternOffset: number | string;
    patternRelative32: boolean;
    sessionId: string | null;
  };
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
  parameters: Array<Record<string, unknown>>;
  scriptDefinesInputs?: boolean;
  actionDefinition?: Record<string, unknown> | null;
  updateCompatibility: Record<string, unknown> | null;
}

export interface TrainerProjectRecord {
  id: string;
  gameKey: string;
  displayName: string;
  engine: string;
  executablePath: string;
  launchExecutablePath?: string;
  launchArguments?: string;
  workingDirectory?: string;
  sourceRoot?: string;
  backend?: string;
  monoEndpoint?: string;
  iconPath: string;
  published: boolean;
  publishedAt: string;
  archived: boolean;
  buildMatches: boolean;
  canAttachAfterUpdate: boolean;
  canLocateGame: boolean;
  usesHustleSession: boolean;
  resilience: {
    autoRebindOnGameUpdate: boolean;
    anchorCount: number;
    helperReference: string;
    helperPolicy: string;
  };
  helpers: CustomHelperDefinition[];
  adapters: AdapterDefinition[];
  files: ProjectFileRecord[];
  controls: TrainerControlRecord[];
}

export interface StudioArtifact {
  id: string;
  fileName: string;
  contentType: string;
  content: string;
}

interface WorkspaceStateSnapshot {
  profiles: TrainerProjectRecord[];
  personalTemplates: Array<{ id: string; name: string; definition: Record<string, unknown>; parameters: Array<Record<string, unknown>>; timeoutSeconds: number }>;
  buildSettings: {
    outputPath: string;
    projectIds: string[];
    autoRebindOnGameUpdate: boolean;
    helperPolicy: string;
    selectedFileIds: Record<string, string[]>;
  };
  overlayPreferences: {
    appearance: string;
    lockToGame: boolean;
    menuSize: string;
    revision: number;
  };
  overlayShortcut: {
    hotkey: string;
    defaultHotkey: string;
    customHotkey: boolean;
  };
  drawingMode: {
    requestedMode: string;
    activeMode: string;
    renderer: string;
    availableRenderers: string[];
    status: string;
  };
}

function defaultRecipe() {
  return {
    kind: 'Absolute',
    address: 0,
    module: '',
    offset: 0,
    pointerOffsets: [] as number[],
    pattern: '',
    patternOffset: 0,
    patternRelative32: false,
    sessionId: null as string | null
  };
}

function makeControl(partial: Partial<TrainerControlRecord> & { id: string; name: string; script: string }): TrainerControlRecord {
  return {
    id: partial.id,
    name: partial.name,
    kind: partial.kind || 'Script',
    valueKind: partial.valueKind || 'Int32',
    recipe: partial.recipe || defaultRecipe(),
    value: partial.value ?? '100',
    minimum: partial.minimum ?? 0,
    maximum: partial.maximum ?? 100,
    step: partial.step ?? 1,
    intervalMs: partial.intervalMs ?? 100,
    hotkey: partial.hotkey ?? '',
    defaultHotkey: partial.defaultHotkey ?? (partial.hotkey ?? ''),
    customHotkey: partial.customHotkey ?? false,
    script: partial.script,
    disableScript: partial.disableScript ?? '',
    timeoutSeconds: partial.timeoutSeconds ?? 30,
    parameters: partial.parameters ?? [],
    scriptDefinesInputs: partial.scriptDefinesInputs,
    actionDefinition: partial.actionDefinition ?? null,
    updateCompatibility: partial.updateCompatibility ?? null
  };
}

function makeStarterAdapter(runtime: 'CoreClr' | 'Native' | 'UnityIl2Cpp', name?: string): AdapterDefinition {
  const adapterName =
    name ||
    (runtime === 'Native'
      ? 'Native C++20 Adapter'
      : runtime === 'UnityIl2Cpp'
        ? 'Unity IL2CPP Adapter'
        : 'CoreCLR Game Adapter');

  const sources =
    runtime === 'Native'
      ? [
          {
            name: 'trainer_adapter.cpp',
            content: [
              '#include "trainer_adapter.hpp"',
              '#include "ts_iteration_engine.hpp"',
              '',
              'using namespace trainer_studio;',
              '',
              'void register_game_commands(AdapterHost& host) {',
              '  host.register_command("grant_resources", [](const CommandArgs& args) {',
              '    int amount = args.get_int("amount", 50);',
              '    return CommandResult::ok("Granted " + std::to_string(amount) + " resources.", { { "granted", std::to_string(amount) } });',
              '  });',
              '  host.register_collection("entities", [](size_t offset, size_t count) {',
              '    return iterate_world_entities(offset, count);',
              '  });',
              '}'
            ].join('\n')
          },
          {
            name: 'CMakeLists.txt',
            content: 'cmake_minimum_required(VERSION 3.22)\nproject(TrainerAdapter CXX)\nset(CMAKE_CXX_STANDARD 20)\nadd_library(trainer_adapter SHARED trainer_adapter.cpp)\n'
          }
        ]
      : [
          {
            name: runtime === 'UnityIl2Cpp' ? 'Plugin.cs' : 'GameAdapter.cs',
            content: [
              'using TrainerStudio.AdapterSdk;',
              '',
              'public sealed class GameAdapter : AdapterModule',
              '{',
              '  public override void Register(IAdapterRegistry registry)',
              '  {',
              '    registry.Command("grant_resources", ctx => {',
              '      var amount = ctx.Int("amount", 50);',
              '      return AdapterResult.Ok($"Granted {amount} resources.", new() { ["granted"] = amount.ToString() });',
              '    });',
              '  }',
              '}'
            ].join('\n')
          }
        ];

  return {
    id: crypto.randomUUID(),
    name: adapterName,
    runtime,
    transport: 'named-pipe',
    launchEnabled: true,
    sources,
    commands: [
      {
        id: 'grant_resources',
        name: 'Grant Resources',
        description: 'Adds resources directly through the native adapter dispatcher.',
        mutates: true,
        arguments: [
          { key: 'amount', label: 'Amount', kind: 'Integer', numericType: 'Int32', defaultValue: '50', minimum: '1', maximum: '9999', choices: [] }
        ],
        results: [
          { key: 'granted', label: 'Granted amount', kind: 'Integer', numericType: 'Int32', defaultValue: '50', minimum: '', maximum: '', choices: [] }
        ]
      },
      {
        id: 'spawn_entity',
        name: 'Spawn Sample Entity',
        description: 'Spawns a test actor in the live adapter world.',
        mutates: true,
        arguments: [
          { key: 'archetype', label: 'Archetype', kind: 'Choice', numericType: null, defaultValue: 'Ally_Medic', minimum: '', maximum: '', choices: ['Ally_Medic', 'Drone_Scout', 'Enemy_Dummy'] }
        ],
        results: [
          { key: 'entityId', label: 'Spawned ID', kind: 'Integer', numericType: 'Int32', defaultValue: '9010', minimum: '', maximum: '', choices: [] }
        ]
      }
    ]
  };
}

function createDefaultProfiles(): TrainerProjectRecord[] {
  const now = new Date().toISOString();
  return [
    {
      id: 'ue5-sandbox',
      gameKey: 'unreal',
      displayName: 'Unreal Engine 5 — Combat Sandbox',
      engine: 'Unreal Engine 5 (DX12)',
      executablePath: 'C:\\Games\\UE5Sandbox\\Binaries\\Win64\\UE5Sandbox-Win64-Shipping.exe',
      sourceRoot: 'C:\\Games\\UE5Sandbox\\Source',
      backend: 'Auto',
      monoEndpoint: '127.0.0.1:10000',
      iconPath: '',
      published: true,
      publishedAt: now,
      archived: false,
      buildMatches: true,
      canAttachAfterUpdate: true,
      canLocateGame: true,
      usesHustleSession: false,
      resilience: {
        autoRebindOnGameUpdate: true,
        anchorCount: 48,
        helperReference: 'trainer-helper:auto',
        helperPolicy: 'auto-rebind'
      },
      helpers: [
        {
          id: 'ue5-gobjects-helper',
          className: 'UE5PlayerHelper',
          name: 'UnrealReflection.Cached.dll',
          engine: 'Unreal Engine 5',
          fields: [
            {
              id: 'ue5-f-health',
              name: 'Health',
              valueKind: 'Float32',
              minimum: '0',
              maximum: '1000',
              recipe: {
                kind: 'PointerChain',
                address: '0',
                module: 'UE5Sandbox-Win64-Shipping.exe',
                offset: '0x1A4B20',
                pointerOffsets: ['0x18', '0x110'],
                pattern: '',
                patternOffset: '0',
                patternRelative32: false,
                sessionId: null
              }
            },
            {
              id: 'ue5-f-stamina',
              name: 'Stamina',
              valueKind: 'Float32',
              minimum: '0',
              maximum: '500',
              recipe: {
                kind: 'ModuleOffset',
                address: '0',
                module: 'UE5Sandbox-Win64-Shipping.exe',
                offset: '0x1A4B2C',
                pointerOffsets: [],
                pattern: '',
                patternOffset: '0',
                patternRelative32: false,
                sessionId: null
              }
            }
          ]
        }
      ],
      adapters: [makeStarterAdapter('Native', 'InternalMenu.DX12.Native')],
      files: [
        { id: 'ue5-file-1', relativePath: 'helpers/UnrealReflection.Cached.dll', size: 148920, includeInNextBuild: true, builderOnly: false, referenceAliases: ['trainer-helper:auto'] },
        { id: 'ue5-file-2', relativePath: 'data/esp-palette.json', size: 2048, includeInNextBuild: true, builderOnly: false },
        { id: 'ue5-file-3', relativePath: 'symbols/UE5PlayerHelper.pdb', size: 92400, includeInNextBuild: false, builderOnly: true }
      ],
      controls: [
        makeControl({
          id: 'ue5-esp-overlay',
          name: 'Tactical ESP + Health Bars & Crosshair',
          kind: 'ScriptToggle',
          hotkey: 'F1',
          script: [
            '// Enhanced Rendering & Live Render Options Showcase',
            'Draw.Begin(640, 360, lifetimeMilliseconds: 1500);',
            'Draw.CornerBox(246, 108, 78, 136, "#EF4444", thickness: 2f, cornerLength: 16f, outline: true);',
            'Draw.HealthBar(236, 108, 6, 136, current: 82f, max: 100f, color: "#22C55E", background: "#0F172AC8");',
            'Draw.Tracer(285, 244, "#EF4444", thickness: 1.5f);',
            'Draw.Label(285, 86, "Enemy_Boss_C · 12m · 82 HP", "#F8FAFC", "#0F172AD8", 11f, "center");',
            'Draw.ProgressBar(16, 16, 176, 16, 74f, 100f, "#38BDF8", "Stamina 74%");',
            'Draw.CenterCrosshair(radius: 10f, gap: 4f, color: "#22C55E", thickness: 1.5f);',
            'Draw.Present();',
            'Log("Rendered 6 enhanced ESP & HUD primitives.");'
          ].join('\n'),
          disableScript: 'Draw.Clear();\nLog("Cleared ESP overlay.");'
        }),
        makeControl({
          id: 'ue5-iterate-actors',
          name: 'Iterate All Actors & Refill Weak Allies',
          kind: 'Script',
          hotkey: 'F2',
          script: [
            '// Universal Iteration & Result Transformation',
            'var actors = Collect(Unreal.AllObjects(nameContains: "Character", maxResults: 512));',
            'var lowHp = actors',
            '  .Filter(o => o.Name.Contains("Ally") && o.Read<float>("Health") < 80f)',
            '  .Apply(o => o.Write("Health", 100f));',
            'Observe("ue5.allies", "Allies Healed", $"{lowHp.Count} / {actors.Count}", "Combat Sandbox");',
            'Log($"Scanned {actors.Count} actors; healed {lowHp.Count} allies ({lowHp.Errors.Count} errors).");'
          ].join('\n')
        }),
        makeControl({
          id: 'ue5-radar-polygon',
          name: 'Mini-Radar & Waypoint Polygon',
          kind: 'ScriptToggle',
          hotkey: 'F3',
          script: [
            'Draw.Begin(640, 360, lifetimeMilliseconds: 1500);',
            'Draw.Radar(548, 86, radius: 64f, blips: new[] { (18f, -22f, "#EF4444"), (-26f, 14f, "#38BDF8"), (8f, 30f, "#F59E0B") });',
            'Draw.Polygon(new[] { (304f, 196f), (336f, 196f), (320f, 168f) }, "#38BDF8", fill: false, thickness: 2f);',
            'Draw.Label(548, 160, "RADAR · 3 CONTACTS", "#F8FAFC", "#0F172AD8", 10f, "center");',
            'Draw.Present();'
          ].join('\n'),
          disableScript: 'Draw.Clear();'
        })
      ]
    },
    {
      id: 'unity-il2cpp-rpg',
      gameKey: 'unity',
      displayName: 'Unity IL2CPP — Starlight Frontier',
      engine: 'Unity IL2CPP (DX11)',
      executablePath: 'C:\\Games\\StarlightFrontier\\StarlightFrontier.exe',
      sourceRoot: 'C:\\Games\\StarlightFrontier\\Scripts',
      backend: 'Mono',
      monoEndpoint: '127.0.0.1:10000',
      iconPath: '',
      published: true,
      publishedAt: now,
      archived: false,
      buildMatches: true,
      canAttachAfterUpdate: true,
      canLocateGame: true,
      usesHustleSession: false,
      resilience: {
        autoRebindOnGameUpdate: true,
        anchorCount: 36,
        helperReference: 'trainer-helper:auto',
        helperPolicy: 'auto-rebind'
      },
      helpers: [
        {
          id: 'unity-il2cpp-helper',
          className: 'StarlightHelper',
          name: 'Starlight.Il2CppInterop.dll',
          engine: 'Unity IL2CPP',
          fields: [
            {
              id: 'unity-f-shield',
              name: 'Shield',
              valueKind: 'Float32',
              minimum: '0',
              maximum: '500',
              recipe: {
                kind: 'ModuleOffset',
                address: '0',
                module: 'GameAssembly.dll',
                offset: '0x082F10',
                pointerOffsets: [],
                pattern: '',
                patternOffset: '0',
                patternRelative32: false,
                sessionId: null
              }
            }
          ]
        }
      ],
      adapters: [makeStarterAdapter('UnityIl2Cpp', 'InternalMenu.DX11.Unity')],
      files: [
        { id: 'unity-file-1', relativePath: 'helpers/Starlight.Il2CppInterop.dll', size: 121440, includeInNextBuild: true, builderOnly: false, referenceAliases: ['trainer-helper:auto'] },
        { id: 'unity-file-2', relativePath: 'data/item-table.json', size: 18420, includeInNextBuild: true, builderOnly: false }
      ],
      controls: [
        makeControl({
          id: 'unity-iterate-items',
          name: 'Iterate All Inventory Items → Max Stack',
          kind: 'Script',
          hotkey: 'F4',
          script: [
            '// Iterate every item page and transform matching items however you want',
            'var items = IteratePages(0, 64, (offset, limit) => Game.Inventory.AllEntries(offset, limit));',
            'var boosted = items',
            '  .Filter(item => item.Quantity > 0 && item.Quantity < 99)',
            '  .Apply(item => item.SetQuantity(99));',
            'Observe("unity.inventory", "Inventory Boost", $"{boosted.Count} stacks maxed", "Starlight Frontier");',
            'Log($"Boosted {boosted.Count} of {items.Count} inventory items to 99.");'
          ].join('\n')
        }),
        makeControl({
          id: 'unity-hud-progress',
          name: 'Shield & Energy Progress Bars',
          kind: 'ScriptToggle',
          hotkey: 'F5',
          script: [
            'Draw.Begin(640, 360, lifetimeMilliseconds: 1500);',
            'Draw.ProgressBar(18, 18, 190, 16, 92f, 100f, "#38BDF8", "Shield 92%");',
            'Draw.ProgressBar(18, 42, 190, 16, 68f, 100f, "#A855F7", "Energy 68%");',
            'Draw.CenterCrosshair(radius: 8f, gap: 3f, color: "#38BDF8");',
            'Draw.Present();'
          ].join('\n'),
          disableScript: 'Draw.Clear();'
        })
      ]
    },
    {
      id: 'creation-sky-realm',
      gameKey: 'bethesda',
      displayName: 'Creation Engine — Realm Archive',
      engine: 'Creation Engine (DX11)',
      executablePath: 'C:\\Games\\RealmArchive\\RealmArchive.exe',
      sourceRoot: 'C:\\Games\\RealmArchive\\Data\\Scripts',
      backend: 'Auto',
      monoEndpoint: '127.0.0.1:10000',
      iconPath: '',
      published: true,
      publishedAt: now,
      archived: false,
      buildMatches: true,
      canAttachAfterUpdate: true,
      canLocateGame: true,
      usesHustleSession: false,
      resilience: {
        autoRebindOnGameUpdate: true,
        anchorCount: 29,
        helperReference: 'trainer-helper:auto',
        helperPolicy: 'auto-rebind'
      },
      helpers: [
        {
          id: 'creation-catalog-helper',
          className: 'RealmCatalogHelper',
          name: 'RealmArchive.Catalog.dll',
          engine: 'Creation Engine',
          fields: []
        }
      ],
      adapters: [],
      files: [
        { id: 'creation-file-1', relativePath: 'helpers/RealmArchive.Catalog.dll', size: 88200, includeInNextBuild: true, builderOnly: false }
      ],
      controls: [
        makeControl({
          id: 'creation-catalog-iter',
          name: 'Iterate Catalog Weapons & Export Summary',
          kind: 'Script',
          hotkey: 'F6',
          script: [
            'var weapons = Collect(Catalog.WhereEntries(e => e.Category == "Weapon"));',
            'var summary = weapons.Map(w => $"{w.Id}: {w.DisplayName}").ToSummary(10);',
            'Observe("catalog.weapons", "Discovered Weapons", $"{weapons.Count} entries", summary);',
            'Log(summary);'
          ].join('\n')
        })
      ]
    },
    {
      id: 'native-cpp-adapter',
      gameKey: 'native',
      displayName: 'Native C++20 Adapter — Custom Engine',
      engine: 'CryEngine / O3DE / Native C++',
      executablePath: 'C:\\Games\\CustomEngine\\Bin64\\CustomEngine.exe',
      sourceRoot: 'C:\\Games\\CustomEngine\\Source',
      backend: 'Auto',
      monoEndpoint: '127.0.0.1:10000',
      iconPath: '',
      published: true,
      publishedAt: now,
      archived: false,
      buildMatches: true,
      canAttachAfterUpdate: true,
      canLocateGame: true,
      usesHustleSession: false,
      resilience: {
        autoRebindOnGameUpdate: true,
        anchorCount: 22,
        helperReference: 'trainer-helper:auto',
        helperPolicy: 'auto-rebind'
      },
      helpers: [
        {
          id: 'native-exports-helper',
          className: 'NativeExportsHelper',
          name: 'CustomEngine.NativeExports.dll',
          engine: 'CryEngine / Native',
          fields: []
        }
      ],
      adapters: [makeStarterAdapter('Native', 'trainer_adapter.cpp ($iterate/$batch)')],
      files: [
        { id: 'native-file-1', relativePath: 'helpers/CustomEngine.NativeExports.dll', size: 74120, includeInNextBuild: true, builderOnly: false }
      ],
      controls: [
        makeControl({
          id: 'native-batch-iter',
          name: 'Native $iterate + $batch Entity Sweep',
          kind: 'Script',
          hotkey: 'F7',
          script: [
            'var exports = Collect(Native.AllDataExports());',
            'var targets = exports.Filter(e => e.Name.Contains("Item") || e.Name.Contains("Entity"));',
            'Observe("native.exports", "Matched Exports", $"{targets.Count} / {exports.Count}", "Custom Engine");',
            'Log($"Native adapter matched {targets.Count} / {exports.Count} exports.");'
          ].join('\n')
        })
      ]
    }
  ];
}

function buildRunningProcesses(profiles: TrainerProjectRecord[]): RunningProcessInfo[] {
  return profiles
    .filter(p => !p.archived)
    .slice(0, 3)
    .map((p, index) => ({
      processId: 4200 + index * 317,
      name: path.basename(p.executablePath),
      executablePath: p.executablePath,
      architecture: 'x64',
      startTimeUtcTicks: String(638695000000000000n + BigInt(index * 10000000)),
      engine: p.engine
    }));
}

export function createSeededWorkspaceState(options?: { persistPath?: string | null }) {
  const persistPath = options?.persistPath ?? null;
  const listeners = new Set<(event: StudioEvent) => void>();
  const artifacts = new Map<string, StudioArtifact>();
  const drafts = new Map<string, Record<string, unknown>>();
  const draftSnapshots = new Map<string, Array<{ id: string; name: string; savedAt: string; draft: Record<string, unknown> }>>();
  const backups = new Map<string, WorkspaceStateSnapshot>();
  const activeControls = new Map<string, { controlId: string; active: boolean; revision: number }>();
  const catalogs = new Map<string, EngineCatalog>();
  const helperCache = new Map<string, ReturnType<typeof buildHelperArtifact>>();
  const helperRuntimeInstalled = new Map<string, boolean>();
  const unityPrepared = new Map<string, boolean>();
  const recoveryDocs = new Map<string, { id: string; text: string; typeFullName: string; memberName?: string }>();
  const sampleSessions = new Map<string, { adapterId: string; entities: Array<{ id: string; name: string; values: Record<string, string> }> }>();

  // Memory scanner per-session state
  const memorySessions = new Map<
    string,
    {
      projectId: string;
      modules: MemoryModuleInfo[];
      cells: MemoryCell[];
      scanId: string | null;
      scanResults: MemoryCell[];
      pointerSearches: Map<string, { targetAddress: string; candidates: Array<{ description: string; address: string; dereferences: number; recipe: Record<string, unknown> }> }>;
    }
  >();

  // C# Debugger state
  const debugPreferences = new Map<string, { breakOnThrown: boolean; watches: string[]; breakpoints: Array<{ id: string; path: string; line: number; methodToken?: number; bound: boolean; message?: string }> }>();
  let debugSession: {
    projectId: string | null;
    generation: number;
    status: 'Detached' | 'Running' | 'Stopped';
    reason: string;
    backend: string;
    processId: number | null;
    threadId: number;
    stepCount: number;
  } = {
    projectId: null,
    generation: 0,
    status: 'Detached',
    reason: '',
    backend: 'CoreCLR',
    processId: null,
    threadId: 101,
    stepCount: 0
  };

  let state: WorkspaceStateSnapshot = {
    profiles: createDefaultProfiles(),
    personalTemplates: [],
    buildSettings: {
      outputPath: 'C:\\Games\\Exports\\TrainerStudio-Portable.exe',
      projectIds: ['ue5-sandbox', 'unity-il2cpp-rpg'],
      autoRebindOnGameUpdate: true,
      helperPolicy: 'auto-rebind',
      selectedFileIds: {}
    },
    overlayPreferences: {
      appearance: 'glass',
      lockToGame: false,
      menuSize: 'wide',
      revision: 1
    },
    overlayShortcut: {
      hotkey: 'Control+Shift+Space',
      defaultHotkey: 'Control+Shift+Space',
      customHotkey: false
    },
    drawingMode: {
      requestedMode: 'auto',
      activeMode: 'internal-dx11',
      renderer: 'DirectX 11',
      availableRenderers: ['DirectX 9', 'DirectX 11', 'DirectX 12', 'OpenGL'],
      status: 'Internal overlay renderer ready (DX9/DX11/DX12/OpenGL lowering active).'
    }
  };

  if (persistPath && fs.existsSync(persistPath)) {
    try {
      const raw = JSON.parse(fs.readFileSync(persistPath, 'utf8')) as Partial<WorkspaceStateSnapshot>;
      if (Array.isArray(raw.profiles) && raw.profiles.length > 0) {
        const defaults = createDefaultProfiles();
        state = {
          ...state,
          ...raw,
          profiles: raw.profiles.map(p => {
            const fallback = defaults.find(d => d.id === p.id);
            const normalizedHelpers: CustomHelperDefinition[] = Array.isArray(p.helpers)
              ? p.helpers.map(h => ({
                  id: h.id || crypto.randomUUID(),
                  className: h.className || h.name?.replace(/\.dll$/i, '').replace(/[^A-Za-z0-9_]/g, '') || 'GameHelper',
                  name: h.name,
                  engine: h.engine,
                  fields: Array.isArray(h.fields) ? h.fields : []
                }))
              : fallback?.helpers || [];
            const normalizedAdapters: AdapterDefinition[] = Array.isArray(p.adapters)
              ? p.adapters.map(a =>
                  Array.isArray(a.sources) && Array.isArray(a.commands)
                    ? a
                    : makeStarterAdapter('Native', a.name)
                )
              : fallback?.adapters || [];
            return {
              ...p,
              helpers: normalizedHelpers,
              adapters: normalizedAdapters,
              files: Array.isArray(p.files) ? p.files : fallback?.files || []
            };
          })
        };
      }
    } catch {
      // Fall back to default seeded workspace if persisted file is unreadable.
    }
  }

  function saveState() {
    if (!persistPath) return;
    try {
      fs.mkdirSync(path.dirname(persistPath), { recursive: true });
      fs.writeFileSync(persistPath, JSON.stringify(state, null, 2), 'utf8');
    } catch {
      // Persistence is best-effort.
    }
  }

  function emit(channel: StudioChannel, name: string, data: unknown) {
    const event: StudioEvent = { channel, name, data };
    for (const listener of listeners) {
      try {
        listener(event);
      } catch {
        // Ignore broken SSE listeners.
      }
    }
  }

  function emitBoth(name: string, data: unknown) {
    emit('launcher', name, data);
    emit('maker', name, data);
  }

  function getCatalog(profile: TrainerProjectRecord): EngineCatalog {
    let cat = catalogs.get(profile.id);
    if (!cat) {
      cat = buildEngineCatalog(profile);
      catalogs.set(profile.id, cat);
    }
    return cat;
  }

  function getHelper(profile: TrainerProjectRecord, runtimeOverride?: string, force = false) {
    if (!force && !runtimeOverride && helperCache.has(profile.id)) {
      return helperCache.get(profile.id)!;
    }
    const cat = getCatalog(profile);
    const helper = buildHelperArtifact(profile, cat, runtimeOverride);
    helperCache.set(profile.id, helper);
    return helper;
  }

  function ensureDebugPrefs(projectId: string) {
    let prefs = debugPreferences.get(projectId);
    if (!prefs) {
      prefs = {
        breakOnThrown: false,
        watches: ['player.Health', 'player.Shield', 'items.Count'],
        breakpoints: [
          {
            id: crypto.randomUUID(),
            path: 'src/PlayerController.cs',
            line: 24,
            bound: true,
            message: 'Bound in GameAssembly'
          }
        ]
      };
      debugPreferences.set(projectId, prefs);
    }
    return prefs;
  }

  function registerArtifact(fileName: string, contentType: string, content: string) {
    const id = crypto.randomUUID();
    artifacts.set(id, { id, fileName, contentType, content });
    return { id, downloadUrl: `/api/artifacts/${id}`, downloadFileName: fileName };
  }

  let attachedTrainerId: string | null = null;
  let attachedProcess: RunningProcessInfo | null = null;
  let attachedSessionId: string | null = null;
  let scriptRevision = 0;
  let scriptGeneration = 1;
  let logSequence = 0;
  let overlayState = { visible: false, gameMenu: false, internalMenu: false, preferInternal: false };

  function currentStatus() {
    const attached = Boolean(attachedTrainerId && attachedProcess);
    const profile = attachedTrainerId ? findProfile(attachedTrainerId) : null;
    return {
      trainerId: attachedTrainerId,
      projectId: attachedTrainerId,
      buildAccepted: profile ? profile.buildMatches : true,
      scriptRevision,
      scriptGeneration,
      target: attachedProcess,
      memory: attached
        ? {
            attached: true,
            sessionId: attachedSessionId,
            processId: attachedProcess!.processId,
            startTimeUtcTicks: attachedProcess!.startTimeUtcTicks,
            architecture: attachedProcess!.architecture,
            writesPaused: false,
            drawingMode: state.drawingMode.requestedMode,
            drawingRenderer: state.drawingMode.renderer
          }
        : {
            attached: false,
            sessionId: null,
            writesPaused: false,
            drawingMode: state.drawingMode.requestedMode,
            drawingRenderer: state.drawingMode.renderer
          },
      controls: [...activeControls.values()],
      script: { running: false, state: 'idle' }
    };
  }

  function findProfile(id: string) {
    return state.profiles.find(p => p.id === id) || null;
  }

  function getProcesses() {
    return buildRunningProcesses(state.profiles);
  }

  function ensureMemorySession(sessionId: string, projectId: string) {
    let mem = memorySessions.get(sessionId);
    if (!mem) {
      const profile = findProfile(projectId);
      if (!profile) throw new Error('Project not found for memory session.');
      const created = createProcessMemory(profile);
      mem = {
        projectId,
        modules: created.modules,
        cells: created.cells,
        scanId: null,
        scanResults: [],
        pointerSearches: new Map()
      };
      memorySessions.set(sessionId, mem);
    }
    return mem;
  }

  function invokeLauncher(method: string, payload: Record<string, unknown> = {}): unknown {
    const processes = getProcesses();

    switch (method) {
      case 'library': {
        return {
          portable: false,
          warnings: [],
          trainers: state.profiles
            .filter(p => !p.archived)
            .map(p => ({
              id: p.id,
              name: p.displayName,
              executablePath: p.executablePath,
              published: p.published,
              publishedAt: p.publishedAt,
              controlCount: p.controls.length,
              engine: p.engine,
              running: processes.filter(proc => proc.executablePath.toLowerCase() === p.executablePath.toLowerCase()),
              icon: null
            }))
        };
      }
      case 'open': {
        const id = String(payload.id || '');
        const profile = findProfile(id);
        if (!profile) throw new Error('Trainer not found.');
        return {
          id: profile.id,
          name: profile.displayName,
          engine: profile.engine,
          executablePath: profile.executablePath,
          published: profile.published,
          publishedAt: profile.publishedAt,
          buildMatches: profile.buildMatches,
          canAttachAfterUpdate: profile.canAttachAfterUpdate,
          canLocateGame: profile.canLocateGame,
          usesHustleSession: profile.usesHustleSession,
          portable: false,
          resilience: profile.resilience,
          overlayShortcut: state.overlayShortcut,
          matches: processes.filter(proc => proc.executablePath.toLowerCase() === profile.executablePath.toLowerCase()),
          controls: profile.controls.map(c => ({
            id: c.id,
            name: c.name,
            kind: c.kind,
            valueKind: c.valueKind,
            value: c.value,
            minimum: c.minimum,
            maximum: c.maximum,
            step: c.step,
            hotkey: c.hotkey,
            defaultHotkey: c.defaultHotkey,
            customHotkey: c.customHotkey,
            parameters: c.parameters
          }))
        };
      }
      case 'status':
        return currentStatus();
      case 'attach': {
        const id = String(payload.id || payload.trainerId || '');
        const profile = findProfile(id);
        if (!profile) throw new Error('Trainer not found.');
        const match =
          processes.find(p => p.processId === Number(payload.processId)) ||
          processes.find(p => p.executablePath.toLowerCase() === profile.executablePath.toLowerCase()) || {
            processId: 4880,
            name: path.basename(profile.executablePath),
            executablePath: profile.executablePath,
            architecture: 'x64',
            startTimeUtcTicks: String(638695000000000000n),
            engine: profile.engine
          };
        attachedTrainerId = profile.id;
        attachedProcess = match;
        attachedSessionId = crypto.randomUUID();
        scriptGeneration++;
        scriptRevision = 0;
        activeControls.clear();
        ensureMemorySession(attachedSessionId, profile.id);
        emitBoth('script.drawingStatus', {
          trainerId: profile.id,
          projectId: profile.id,
          ...state.drawingMode
        });
        return currentStatus();
      }
      case 'detach': {
        const prevSession = attachedSessionId;
        attachedTrainerId = null;
        attachedProcess = null;
        attachedSessionId = null;
        activeControls.clear();
        emit('launcher', 'launcher.detached', { scriptRevision: ++scriptRevision, scriptGeneration });
        if (prevSession) emit('maker', 'session.exited', { sessionId: prevSession });
        return currentStatus();
      }
      case 'launch': {
        const id = String(payload.id || '');
        const profile = findProfile(id);
        return { launched: true, message: `Launch requested for ${profile?.displayName || 'game'}.` };
      }
      case 'activate': {
        const id = String(payload.id || attachedTrainerId || '');
        const controlId = String(payload.controlId || '');
        const off = Boolean(payload.off);
        const profile = findProfile(id);
        const control = profile?.controls.find(c => c.id === controlId);
        if (!profile || !control) throw new Error('Control not found.');
        const rev = ++scriptRevision;
        const runId = crypto.randomUUID();
        const codeToRun = off && control.disableScript ? control.disableScript : control.script;
        const inputs = (payload.inputs && typeof payload.inputs === 'object' ? payload.inputs : {}) as Record<string, string>;
        const execResult = executeScript(codeToRun, profile, inputs, false);

        if (control.kind === 'ScriptToggle' || control.kind === 'Toggle') {
          const isActive = !off;
          activeControls.set(control.id, { controlId: control.id, active: isActive, revision: rev });
          emit('launcher', 'launcher.controlState', {
            trainerId: profile.id,
            revision: rev,
            generation: scriptGeneration,
            state: { controlId: control.id, active: isActive, revision: rev }
          });
          emit('maker', 'control.state', {
            controlId: control.id,
            enabled: isActive,
            stateKnown: true,
            busy: false
          });
        }
        emit('launcher', 'launcher.scriptRun', {
          trainerId: profile.id,
          runId,
          controlId: control.id,
          controlName: control.name,
          revision: rev,
          generation: scriptGeneration,
          startedAt: new Date().toISOString(),
          status: { running: false, state: 'completed' }
        });
        for (const msg of execResult.logs) {
          emit('launcher', 'launcher.scriptLog', {
            trainerId: profile.id,
            runId,
            sequence: ++logSequence,
            revision: rev,
            generation: scriptGeneration,
            timestamp: new Date().toISOString(),
            controlName: control.name,
            level: 'info',
            message: msg
          });
        }
        for (const obs of execResult.observations) {
          emit('launcher', 'launcher.scriptObservation', {
            trainerId: profile.id,
            runId,
            revision: rev,
            generation: scriptGeneration,
            timestamp: new Date().toISOString(),
            ...obs
          });
        }
        if (execResult.drawingFrame) {
          emit('launcher', 'launcher.drawingFrame', {
            trainerId: profile.id,
            controlId: control.id,
            controlName: control.name,
            frame: execResult.drawingFrame
          });
        }
        return { ok: true, controlId: control.id, runId, logs: execResult.logs };
      }
      case 'disable': {
        const id = String(payload.id || attachedTrainerId || '');
        const controlId = String(payload.controlId || '');
        const rev = ++scriptRevision;
        activeControls.set(controlId, { controlId, active: false, revision: rev });
        emit('launcher', 'launcher.controlState', {
          trainerId: id,
          revision: rev,
          generation: scriptGeneration,
          state: { controlId, active: false, revision: rev }
        });
        emit('maker', 'control.state', { controlId, enabled: false, stateKnown: true, busy: false });
        return { ok: true, controlId };
      }
      case 'stopScript':
        emit('maker', 'script.state', { running: false, state: 'stopped' });
        return { stopped: true };
      case 'drawingMode': {
        const mode = String(payload.mode || payload.requestedMode || 'auto');
        const renderer = typeof payload.renderer === 'string' && payload.renderer !== 'auto' ? payload.renderer : state.drawingMode.renderer;
        state.drawingMode = {
          ...state.drawingMode,
          requestedMode: mode,
          renderer,
          activeMode: mode === 'desktop' || mode === 'window' ? 'overlay-window' : 'internal-dx11',
          status:
            mode === 'desktop' || mode === 'window'
              ? 'Transparent desktop overlay window active.'
              : `Internal renderer active (${renderer} lowering enabled).`
        };
        saveState();
        emitBoth('script.drawingStatus', { trainerId: attachedTrainerId, projectId: attachedTrainerId, ...state.drawingMode });
        return state.drawingMode;
      }
      case 'overlayPreferences':
        return state.overlayPreferences;
      case 'setOverlayPreferences': {
        state.overlayPreferences = {
          ...state.overlayPreferences,
          appearance: typeof payload.appearance === 'string' ? payload.appearance : state.overlayPreferences.appearance,
          lockToGame: typeof payload.lockToGame === 'boolean' ? payload.lockToGame : state.overlayPreferences.lockToGame,
          menuSize: typeof payload.menuSize === 'string' ? payload.menuSize : state.overlayPreferences.menuSize,
          revision: state.overlayPreferences.revision + 1
        };
        saveState();
        emit('launcher', 'launcher.overlayPreferences', state.overlayPreferences);
        return state.overlayPreferences;
      }
      case 'overlayShortcut': {
        const key = payload.key === null ? state.overlayShortcut.defaultHotkey : String(payload.key || '');
        state.overlayShortcut = {
          ...state.overlayShortcut,
          hotkey: key,
          customHotkey: key !== state.overlayShortcut.defaultHotkey
        };
        saveState();
        emit('launcher', 'launcher.overlayShortcut', state.overlayShortcut);
        return state.overlayShortcut;
      }
      case 'keybind': {
        const profile = findProfile(String(payload.id || ''));
        if (!profile) throw new Error('Trainer not found.');
        const control = profile.controls.find(c => c.id === String(payload.controlId || ''));
        if (!control) throw new Error('Control not found.');
        const key = payload.key === null ? control.defaultHotkey : String(payload.key || '');
        control.hotkey = key;
        control.customHotkey = key !== control.defaultHotkey;
        saveState();
        return { trainerId: profile.id, controls: profile.controls };
      }
      case 'overlay': {
        overlayState = {
          visible: Boolean(payload.visible),
          gameMenu: Boolean(payload.gameMenu),
          internalMenu: Boolean(payload.internalMenu),
          preferInternal: Boolean(payload.internalMenu)
        };
        emit('launcher', 'launcher.overlay', overlayState);
        return overlayState;
      }
      case 'reconnect':
        return { connected: true };
      case 'maker': {
        const projectId = payload.id ? String(payload.id) : '';
        const tool = payload.tool ? String(payload.tool) : '';
        const params = new URLSearchParams();
        if (projectId) params.set('project', projectId);
        if (tool) params.set('tool', tool);
        const qs = params.toString();
        return { ok: true, url: qs ? `/maker/?${qs}` : '/maker/' };
      }
      case 'showMain':
      case 'keybindEditing':
      case 'overlayMotionDone':
      case 'locateGame':
        return { ok: true };
      case 'image':
        return null;
      case 'hustleSession':
      case 'startHustleSession':
        return { available: false, ready: false, status: 'Standard direct attach mode' };
      default:
        return { ok: true };
    }
  }

  async function invokeMakerAsync(method: string, parameters: Record<string, unknown> = {}): Promise<unknown> {
    const processes = getProcesses();
    const getProjectOrThrow = () => {
      const profile = findProfile(String(parameters.projectId || ''));
      if (!profile) throw new Error('Project not found.');
      return profile;
    };

    switch (method) {
      // ==================== CORE LIBRARY & SESSION ====================
      case 'maker.library':
      case 'maker.reload':
        return { profiles: state.profiles };
      case 'maker.status':
        return currentStatus();
      case 'maker.processes':
        return processes;
      case 'maker.attach':
        return invokeLauncher('attach', { id: parameters.projectId, processId: parameters.processId });
      case 'maker.detach':
        return invokeLauncher('detach', {});
      case 'maker.launch':
        return invokeLauncher('launch', { id: parameters.projectId });
      case 'maker.stop':
        return invokeLauncher('stopScript', {});
      case 'maker.drawingMode':
        return invokeLauncher('drawingMode', parameters);
      case 'maker.hustleSession':
      case 'maker.startHustleSession':
        return { available: false, ready: false, status: 'Standard direct attach mode' };

      // ==================== PROJECT LIFECYCLE ====================
      case 'maker.createProject': {
        const displayName = String(parameters.displayName || 'New Game Project').trim() || 'New Game Project';
        const executablePath = String(parameters.executablePath || `C:\\Games\\${displayName.replace(/\W+/g, '')}\\Game.exe`);
        const profile: TrainerProjectRecord = {
          id: crypto.randomUUID(),
          gameKey: /unity/i.test(executablePath) ? 'unity' : /unreal|shipping/i.test(executablePath) ? 'unreal' : 'native',
          displayName,
          engine: /unity/i.test(executablePath) ? 'Unity IL2CPP (DX11)' : /unreal|shipping/i.test(executablePath) ? 'Unreal Engine 5 (DX12)' : 'Auto-Detected Native / Managed',
          executablePath,
          sourceRoot: path.dirname(executablePath),
          backend: 'Auto',
          monoEndpoint: '127.0.0.1:10000',
          iconPath: '',
          published: false,
          publishedAt: new Date().toISOString(),
          archived: false,
          buildMatches: true,
          canAttachAfterUpdate: true,
          canLocateGame: true,
          usesHustleSession: false,
          resilience: {
            autoRebindOnGameUpdate: true,
            anchorCount: 16,
            helperReference: 'trainer-helper:auto',
            helperPolicy: 'auto-rebind'
          },
          helpers: [],
          adapters: [],
          files: [],
          controls: []
        };
        state.profiles.unshift(profile);
        saveState();
        return profile;
      }
      case 'maker.project.save': {
        const profile = getProjectOrThrow();
        if (typeof parameters.displayName === 'string' && parameters.displayName.trim()) profile.displayName = parameters.displayName.trim();
        if (typeof parameters.executablePath === 'string' && parameters.executablePath.trim()) profile.executablePath = parameters.executablePath.trim();
        if (typeof parameters.launchExecutablePath === 'string') profile.launchExecutablePath = parameters.launchExecutablePath.trim();
        if (typeof parameters.launchArguments === 'string') profile.launchArguments = parameters.launchArguments.trim();
        if (typeof parameters.workingDirectory === 'string') profile.workingDirectory = parameters.workingDirectory.trim();
        if (typeof parameters.iconPath === 'string') profile.iconPath = parameters.iconPath.trim();
        saveState();
        return profile;
      }
      case 'maker.project.duplicate': {
        const profile = getProjectOrThrow();
        const copy: TrainerProjectRecord = structuredClone(profile);
        copy.id = crypto.randomUUID();
        copy.displayName = `${profile.displayName} (Copy)`;
        copy.published = false;
        copy.controls = copy.controls.map(c => ({ ...c, id: crypto.randomUUID() }));
        state.profiles.unshift(copy);
        saveState();
        return copy;
      }
      case 'maker.project.archive': {
        const profile = getProjectOrThrow();
        profile.archived = true;
        saveState();
        return profile;
      }
      case 'maker.project.restore': {
        const profile = getProjectOrThrow();
        profile.archived = false;
        saveState();
        return profile;
      }
      case 'maker.acceptBuild': {
        const profile = getProjectOrThrow();
        profile.buildMatches = true;
        saveState();
        return profile;
      }
      case 'maker.publish': {
        const profile = getProjectOrThrow();
        profile.published = true;
        profile.publishedAt = new Date().toISOString();
        saveState();
        return { message: `Published ${profile.displayName} (${profile.controls.length} controls) to Trainer Launcher.` };
      }
      case 'maker.project.unpublish': {
        const profile = getProjectOrThrow();
        profile.published = false;
        saveState();
        return { message: `Unpublished ${profile.displayName} from Trainer Launcher. Project remains saved in Maker.` };
      }
      case 'maker.project.readiness': {
        const profile = getProjectOrThrow();
        return {
          buildStatus: `Verified target executable (${profile.engine})`,
          changes: `${profile.controls.length} controls ready · ${profile.resilience.anchorCount} symbolic anchors verified`,
          blocker: null,
          controls: profile.controls.map(c => ({
            name: c.name,
            change: 'Up to date',
            readiness: 'Ready'
          }))
        };
      }
      case 'maker.export.resilience': {
        const profile = getProjectOrThrow();
        if (typeof parameters.autoRebindOnGameUpdate === 'boolean') profile.resilience.autoRebindOnGameUpdate = parameters.autoRebindOnGameUpdate;
        if (typeof parameters.helperPolicy === 'string') profile.resilience.helperPolicy = parameters.helperPolicy;
        saveState();
        return {
          manifest: {
            autoRebindOnGameUpdate: profile.resilience.autoRebindOnGameUpdate,
            helperReference: profile.resilience.helperReference,
            helperPolicy: profile.resilience.helperPolicy,
            anchors: Array.from({ length: profile.resilience.anchorCount }, (_, i) => `anchor_${i + 1}`),
            autoReboundCount: 0
          },
          lastReport: null
        };
      }
      case 'maker.export.simulateGameUpdate': {
        const profile = getProjectOrThrow();
        const strict = !profile.resilience.autoRebindOnGameUpdate;
        return {
          manifest: {
            autoRebindOnGameUpdate: profile.resilience.autoRebindOnGameUpdate,
            helperReference: profile.resilience.helperReference,
            helperPolicy: profile.resilience.helperPolicy,
            anchors: Array.from({ length: profile.resilience.anchorCount }, (_, i) => `anchor_${i + 1}`),
            autoReboundCount: strict ? 0 : 1
          },
          report: {
            reexportRequired: strict,
            summary: strict
              ? `Strict mode detected a build hash change on ${profile.displayName}; re-export required.`
              : `Rebound all ${profile.resilience.anchorCount} symbolic anchors on ${profile.displayName} in 14ms with zero re-export.`
          }
        };
      }
      case 'maker.project.export': {
        const profile = getProjectOrThrow();
        const autoRebind = parameters.autoRebindOnGameUpdate !== false;
        const helperPolicy = String(parameters.helperPolicy || (autoRebind ? 'auto-rebind' : 'strict-pinned'));
        const manifest = {
          autoRebindOnGameUpdate: autoRebind,
          helperReference: profile.resilience.helperReference,
          helperPolicy,
          anchors: Array.from({ length: profile.resilience.anchorCount }, (_, i) => `anchor_${i + 1}`),
          autoReboundCount: 0
        };
        const fileName = `${profile.displayName.replace(/[^A-Za-z0-9_-]+/g, '_')}-trainer-package.json`;
        const artifact = registerArtifact(
          fileName,
          'application/json',
          JSON.stringify({ schemaVersion: 2, exportedAt: new Date().toISOString(), manifest, project: profile }, null, 2)
        );
        return {
          message: `Exported update-proof trainer package (${profile.controls.length} controls, ${manifest.anchors.length} anchors).`,
          manifest,
          ...artifact
        };
      }
      case 'maker.project.import': {
        const execPath = String(parameters.executablePath || 'C:\\Games\\ImportedGame\\Game.exe');
        const base = path.basename(execPath, path.extname(execPath)) || 'Imported Game';
        const imported: TrainerProjectRecord = {
          id: crypto.randomUUID(),
          gameKey: 'native',
          displayName: `${base} (Imported)`,
          engine: 'Imported Trainer Package',
          executablePath: execPath,
          iconPath: '',
          published: false,
          publishedAt: new Date().toISOString(),
          archived: false,
          buildMatches: true,
          canAttachAfterUpdate: true,
          canLocateGame: true,
          usesHustleSession: false,
          resilience: { autoRebindOnGameUpdate: true, anchorCount: 18, helperReference: 'trainer-helper:auto', helperPolicy: 'auto-rebind' },
          helpers: [],
          adapters: [],
          files: [],
          controls: [
            makeControl({
              id: crypto.randomUUID(),
              name: 'Imported Health Check',
              kind: 'Script',
              script: '#r "trainer-helper:auto"\nLog("Imported trainer package ready.");'
            })
          ]
        };
        state.profiles.unshift(imported);
        saveState();
        return imported;
      }
      case 'maker.project.captureBackup': {
        const snapshotId = crypto.randomUUID();
        backups.set(snapshotId, structuredClone(state));
        return { snapshotId, capturedAt: new Date().toISOString() };
      }
      case 'maker.project.restoreBackup': {
        const snapshot = backups.get(String(parameters.snapshotId || ''));
        if (snapshot) {
          state = structuredClone(snapshot);
          saveState();
        }
        return { restored: true };
      }

      // ==================== CONTROLS, COMPILE, RUN & DRAFTS ====================
      case 'maker.saveControl':
      case 'maker.control.save': {
        const profile = getProjectOrThrow();
        const incoming = (parameters.control || {}) as Partial<TrainerControlRecord>;
        const id = incoming.id || crypto.randomUUID();
        const saved = makeControl({
          ...incoming,
          id,
          name: incoming.name || 'Untitled control',
          script: incoming.script ?? ''
        });
        const idx = profile.controls.findIndex(c => c.id === id);
        if (idx >= 0) profile.controls[idx] = saved;
        else profile.controls.push(saved);
        saveState();
        return profile;
      }
      case 'maker.deleteControl':
      case 'maker.control.delete': {
        const profile = getProjectOrThrow();
        profile.controls = profile.controls.filter(c => c.id !== String(parameters.controlId || ''));
        saveState();
        return profile;
      }
      case 'maker.control.move': {
        const profile = getProjectOrThrow();
        const idx = profile.controls.findIndex(c => c.id === String(parameters.controlId || ''));
        const dir = Number(parameters.direction) || 0;
        const next = idx + dir;
        if (idx >= 0 && next >= 0 && next < profile.controls.length) {
          const [item] = profile.controls.splice(idx, 1);
          profile.controls.splice(next, 0, item);
          saveState();
        }
        return profile;
      }
      case 'maker.control.activate':
      case 'maker.control.hotkey':
        return invokeLauncher('activate', {
          id: parameters.projectId,
          controlId: parameters.controlId,
          off: parameters.off,
          inputs: parameters.inputs
        });
      case 'maker.control.disable':
        return invokeLauncher('disable', { id: parameters.projectId, controlId: parameters.controlId });
      case 'maker.control.validate': {
        const profile = getProjectOrThrow();
        return {
          valid: true,
          checked: profile.controls.length,
          message: `Validated ${profile.controls.length} control(s) and ${profile.helpers.length} helper definition(s) — all bindings and scripts pass.`
        };
      }
      case 'maker.control.draftSave': {
        const projectId = String(parameters.projectId || '');
        if (projectId) drafts.set(projectId, parameters);
        return { saved: true };
      }
      case 'maker.control.draftLoad':
        return drafts.get(String(parameters.projectId || '')) || null;
      case 'maker.control.draftDelete':
        drafts.delete(String(parameters.projectId || ''));
        return { deleted: true };
      case 'maker.draft.snapshot': {
        const projectId = String(parameters.projectId || '');
        if (projectId) {
          const list = draftSnapshots.get(projectId) || [];
          const control = (parameters.control || {}) as { name?: string };
          list.unshift({
            id: crypto.randomUUID(),
            name: String(control.name || parameters.name || 'Saved draft'),
            savedAt: new Date().toISOString(),
            draft: structuredClone(parameters)
          });
          if (list.length > 25) list.pop();
          draftSnapshots.set(projectId, list);
        }
        return { saved: true };
      }
      case 'maker.draft.list': {
        const list = draftSnapshots.get(String(parameters.projectId || '')) || [];
        return list.map(({ id, name, savedAt }) => ({ id, name, savedAt }));
      }
      case 'maker.draft.load': {
        const list = draftSnapshots.get(String(parameters.projectId || '')) || [];
        const found = list.find(s => s.id === String(parameters.snapshotId || ''));
        if (!found) throw new Error('Draft snapshot not found.');
        return found.draft;
      }
      case 'maker.compile':
        return compileCSharpScript(String(parameters.code || ''));
      case 'maker.run': {
        const profile = getProjectOrThrow();
        const code = String(parameters.code || '');
        const offline = Boolean(parameters.offline);
        const operationId = String(parameters.operationId || crypto.randomUUID());
        const runId = crypto.randomUUID();
        const compiled = compileCSharpScript(code);
        if (!compiled.success) {
          return { success: false, message: compiled.diagnostics[0]?.message || 'Compilation failed.' };
        }
        if (!offline && attachedTrainerId !== profile.id) {
          throw new Error('Attach this project before running live, or choose Run offline.');
        }

        const inputs = (parameters.inputs && typeof parameters.inputs === 'object' ? parameters.inputs : {}) as Record<string, string>;
        const execResult = executeScript(code, profile, inputs, offline);

        emit('maker', 'script.state', {
          running: true,
          state: 'running',
          offline,
          projectId: profile.id,
          operationId,
          runId
        });

        for (const msg of execResult.logs) {
          emit('maker', 'script.log', { runId, message: msg });
        }
        for (const obs of execResult.observations) {
          emit('maker', 'script.observation', { runId, ...obs });
        }
        if (execResult.drawingFrame) {
          emit('maker', 'script.drawingFrame', { projectId: profile.id, frame: execResult.drawingFrame });
        }

        emit('maker', 'script.state', {
          running: false,
          state: 'completed',
          offline,
          projectId: profile.id,
          operationId,
          runId
        });

        return {
          success: true,
          runId,
          logs: execResult.logs,
          observations: execResult.observations,
          drawingFrame: execResult.drawingFrame
        };
      }
      case 'maker.inputs.preview':
        return parseScriptInputs(
          String(parameters.code || ''),
          String(parameters.disableCode || ''),
          Array.isArray(parameters.parameters) ? (parameters.parameters as never[]) : [],
          Boolean(parameters.scriptDefinesInputs)
        );
      case 'maker.drawing.preview': {
        const code = String(parameters.code || '');
        const cameraOverride = parameters.cameraOverride as { yawDeg?: number; pitchDeg?: number; fovDeg?: number } | undefined;
        const posNudge = parameters.posNudge as { dx?: number; dy?: number; dz?: number } | undefined;
        return { drawingFrame: buildPreviewFrameFromCode(code, cameraOverride, posNudge) };
      }
      case 'maker.script.format':
        return { code: formatCSharpScript(String(parameters.code || '')) };
      case 'maker.complete': {
        const profile = findProfile(String(parameters.projectId || '')) || state.profiles[0];
        const cat = getCatalog(profile);
        return getCompletions(String(parameters.code || ''), Number(parameters.position) || 0, cat);
      }
      case 'maker.complete.description':
        return `Trainer Studio C# API symbol (${String(parameters.detailId || '')})`;
      case 'maker.signatureHelp':
        return getSignatureHelp(String(parameters.code || ''), Number(parameters.position) || 0);

      // ==================== TEMPLATES & HELPER GENERATOR / INSPECTOR ====================
      case 'maker.templates.list': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        const helper = getHelper(profile);
        return {
          artifactId: helper.artifactId,
          templates: getModuleTemplates(),
          members: cat.helperMembers
        };
      }
      case 'maker.templates.preview': {
        const profile = getProjectOrThrow();
        const helper = getHelper(profile);
        const control = generateModuleFromTemplate(profile, (parameters.request || {}) as Record<string, unknown>, helper.artifactId);
        return { control };
      }
      case 'maker.templates.create': {
        const profile = getProjectOrThrow();
        const helper = getHelper(profile);
        const control = generateModuleFromTemplate(profile, (parameters.request || {}) as Record<string, unknown>, helper.artifactId);
        if (parameters.saveImmediately) {
          profile.controls.push(control as unknown as TrainerControlRecord);
          saveState();
          return { control, profile };
        }
        return { control };
      }
      case 'maker.helper': {
        const profile = getProjectOrThrow();
        const operationId = String(parameters.operationId || crypto.randomUUID());
        const runtimeOverride = typeof parameters.runtimeOverride === 'string' ? parameters.runtimeOverride : undefined;
        const stages = [
          { stage: 'discovering', message: `Scanning ${profile.engine} metadata and symbols…` },
          { stage: 'generating', message: 'Generating typed C# helper API surface…' },
          { stage: 'compiling', message: 'Compiling update-proof helper DLL…' },
          { stage: 'saving', message: 'Registering helper manifest and starter control…' }
        ];
        for (const s of stages) {
          emit('maker', 'maker.helper.progress', { projectId: profile.id, operationId, ...s });
        }
        const helper = getHelper(profile, runtimeOverride, Boolean(parameters.forceRebuild));
        const starterStyle = String(parameters.starterStyle || 'inspect');
        const templateId = starterStyle === 'slider' ? 'boost-slider' : starterStyle === 'toggle' ? 'value-toggle' : 'inspect-stats';
        const starter = generateModuleFromTemplate(
          profile,
          { templateId, name: `${profile.displayName.split('—')[0].trim()} Starter`, updateProofReference: true },
          helper.artifactId
        );
        if (!profile.files.some(f => f.relativePath.endsWith('members.json'))) {
          profile.files.push({
            id: crypto.randomUUID(),
            relativePath: `helpers/${helper.artifactId}/members.json`,
            size: 14280,
            includeInNextBuild: false,
            builderOnly: true
          });
        }
        saveState();
        return {
          projectId: profile.id,
          operationId,
          cancelled: false,
          reused: !parameters.forceRebuild,
          profile,
          helper,
          starter,
          caretPosition: starter.script.length
        };
      }
      case 'maker.helper.current': {
        const profile = findProfile(String(parameters.projectId || ''));
        if (!profile) return null;
        return getHelper(profile);
      }
      case 'maker.helper.cancel':
        return { cancelled: true };
      case 'maker.helper.source': {
        const profile = getProjectOrThrow();
        const helper = getHelper(profile);
        return {
          runtime: helper.runtime,
          artifactId: helper.artifactId,
          memberCount: helper.memberCount,
          generatedSource: helper.generatedSource
        };
      }
      case 'maker.helper.reference': {
        const profile = getProjectOrThrow();
        const helper = getHelper(profile);
        return { artifactId: helper.artifactId };
      }
      case 'maker.helper.members': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        const query = String(parameters.query || '').trim().toLowerCase();
        const kind = String(parameters.kind || '');
        const type = String(parameters.type || '');
        const available = parameters.available;
        const offset = Math.max(0, Number(parameters.offset) || 0);
        const limit = Math.min(200, Math.max(1, Number(parameters.limit) || 100));

        const filtered = cat.helperMembers.filter(m => {
          if (kind && m.kind !== kind) return false;
          if (type && m.type !== type) return false;
          if (typeof available === 'boolean' && m.available !== available) return false;
          if (query) {
            const hay = `${m.member} ${m.accessPath} ${m.type} ${m.signature} ${m.reason || ''}`.toLowerCase();
            if (!hay.includes(query)) return false;
          }
          return true;
        });
        const page = filtered.slice(offset, offset + limit);
        return {
          offset,
          total: filtered.length,
          items: page,
          methodDetails: page.map(item => item.details || null)
        };
      }
      case 'maker.helper.createModule': {
        const profile = getProjectOrThrow();
        const helper = getHelper(profile);
        const member = (parameters.member || {}) as { member?: string; accessPath?: string; kind?: string };
        const action = String(parameters.action || 'inspect');
        const templateId =
          action === 'call' ? 'invoke-method' : action === 'toggle' ? 'value-toggle' : action === 'add' ? 'boost-slider' : 'collection-search';
        const control = generateModuleFromTemplate(
          profile,
          {
            templateId,
            name: `${action === 'toggle' ? 'Toggle' : action === 'call' ? 'Call' : 'Boost'} ${member.member || 'Value'}`,
            kind: action === 'toggle' ? 'ScriptToggle' : 'Script',
            targetAccessPath: member.accessPath,
            targetMemberName: member.member
          },
          helper.artifactId
        );
        return { control };
      }
      case 'maker.helper.runtime.inspect': {
        const profile = getProjectOrThrow();
        const helper = getHelper(profile);
        const installed = helperRuntimeInstalled.get(profile.id) ?? true;
        return {
          runtime: helper.runtime,
          componentVersion: '2.4.0',
          installed,
          canInstall: true,
          message: installed
            ? `Helper runtime is ready for ${profile.displayName} (${helper.runtime}).`
            : 'Helper runtime component is available for one-click install.',
          changes: [
            `Auto-loads ${helper.runtime} runtime bridge when attached.`,
            'Preserves existing game loader files and supports clean removal.'
          ]
        };
      }
      case 'maker.helper.runtime.install': {
        const profile = getProjectOrThrow();
        const helper = getHelper(profile);
        helperRuntimeInstalled.set(profile.id, true);
        return {
          runtime: helper.runtime,
          componentVersion: '2.4.0',
          installed: true,
          canInstall: true,
          message: `Installed ${helper.runtime} helper runtime component for ${profile.displayName}.`,
          changes: ['Runtime bridge configured and verified.']
        };
      }
      case 'maker.helper.runtime.remove': {
        const profile = getProjectOrThrow();
        helperRuntimeInstalled.set(profile.id, false);
        return { success: true, message: `Removed helper runtime component from ${profile.displayName}.` };
      }

      // ==================== ACTION COMPOSER, CUSTOM HELPERS & ADAPTERS ====================
      case 'maker.authoring.context': {
        const profile = getProjectOrThrow();
        return {
          helpers: profile.helpers,
          adapters: profile.adapters,
          builtInTemplates: ['Set value', 'Add resource', 'On / Off toggle', 'Conditional action', 'Delayed sequence', 'Set multiple values'],
          templates: state.personalTemplates
        };
      }
      case 'maker.authoring.generate':
        return generateActionComposerControl(parameters);
      case 'maker.authoring.saveTemplate': {
        const saved = {
          id: crypto.randomUUID(),
          name: String(parameters.name || 'Saved template'),
          definition: (parameters.definition || {}) as Record<string, unknown>,
          parameters: Array.isArray(parameters.parameters) ? (parameters.parameters as Array<Record<string, unknown>>) : [],
          timeoutSeconds: Number(parameters.timeoutSeconds) || 30
        };
        state.personalTemplates.push(saved);
        saveState();
        return saved;
      }
      case 'maker.authoring.bindTemplate': {
        const tpl = state.personalTemplates.find(t => t.id === String(parameters.templateId || ''));
        if (!tpl) throw new Error('Template not found.');
        return {
          name: tpl.name,
          definition: structuredClone(tpl.definition),
          parameters: structuredClone(tpl.parameters),
          timeoutSeconds: tpl.timeoutSeconds
        };
      }
      case 'maker.authoring.helper.save': {
        const profile = getProjectOrThrow();
        const helper = parameters.helper as CustomHelperDefinition;
        if (!helper || !helper.className) throw new Error('Helper class name is required.');
        const idx = profile.helpers.findIndex(h => h.id === helper.id);
        if (idx >= 0) profile.helpers[idx] = helper;
        else profile.helpers.push(helper);
        saveState();
        return { helper };
      }
      case 'maker.authoring.helper.build': {
        const profile = getProjectOrThrow();
        const helper = parameters.helper as CustomHelperDefinition;
        const idx = profile.helpers.findIndex(h => h.id === helper.id);
        if (idx >= 0) profile.helpers[idx] = helper;
        else profile.helpers.push(helper);
        const dllPath = `helpers/${helper.className}.dll`;
        const reference = `trainer-helper:auto`;
        const starter = makeControl({
          id: crypto.randomUUID(),
          name: `${helper.className} Starter`,
          kind: 'Script',
          script: [
            `#r "${reference}"`,
            `var h = new ${helper.className}();`,
            ...helper.fields.map(f => `Log($"${f.name} = {h.${f.name}}");`),
            helper.fields.length ? '' : 'Log("Helper loaded.");'
          ]
            .filter(Boolean)
            .join('\n')
        });
        saveState();
        return { build: { dllPath }, reference, starter };
      }
      case 'maker.authoring.helper.cancel':
        return { cancelled: true };
      case 'maker.authoring.helper.control': {
        const helper = parameters.helper as CustomHelperDefinition;
        const action = String(parameters.action || 'InspectAll');
        const field = helper?.fields?.find(f => f.id === parameters.fieldId) || helper?.fields?.[0];
        const val = String(parameters.value || '100');
        const alt = String(parameters.alternateValue || '0');
        const fieldName = field ? field.name : 'Value';
        const isToggle = action === 'Toggle' || action === 'Freeze';
        const script =
          action === 'InspectAll'
            ? [`#r "trainer-helper:auto"`, ...(helper?.fields || []).map(f => `Log($"${f.name} = {helper.${f.name}}");`)].join('\n')
            : action === 'Add'
              ? `#r "trainer-helper:auto"\nhelper.${fieldName} += ${val};\nLog("Added ${val} to ${fieldName}.");`
              : `#r "trainer-helper:auto"\nhelper.${fieldName} = ${val};\nLog("Set ${fieldName} = ${val}.");`;
        const disableScript = isToggle ? `#r "trainer-helper:auto"\nhelper.${fieldName} = ${alt};\nLog("Restored ${fieldName} = ${alt}.");` : '';
        return makeControl({
          id: crypto.randomUUID(),
          name: `${helper?.className || 'Helper'} · ${action} ${fieldName}`,
          kind: isToggle ? 'ScriptToggle' : 'Script',
          script,
          disableScript
        });
      }
      case 'maker.authoring.debugSettings': {
        const profile = getProjectOrThrow();
        profile.sourceRoot = String(parameters.sourceRoot || '');
        profile.backend = String(parameters.backend || 'Auto');
        profile.monoEndpoint = String(parameters.monoEndpoint || '127.0.0.1:10000');
        saveState();
        return profile;
      }
      case 'maker.authoring.unity.inspect': {
        const profile = getProjectOrThrow();
        const isPrepared = unityPrepared.get(profile.id) ?? false;
        return {
          unityVersion: profile.gameKey === 'unity' ? '6000.0.23f1' : 'N/A (Non-Unity target)',
          architecture: 'x64',
          isPrepared,
          canPrepare: true,
          message:
            profile.gameKey === 'unity'
              ? 'Detected UnityPlayer.dll and compatible Mono/IL2CPP runtime layout.'
              : 'Unity Doorstop preparation can be staged beside compatible Unity Mono installs.'
        };
      }
      case 'maker.authoring.unity.prepare': {
        const profile = getProjectOrThrow();
        unityPrepared.set(profile.id, true);
        profile.backend = 'Mono';
        profile.monoEndpoint = `127.0.0.1:${Number(parameters.port) || 10000}`;
        saveState();
        return `Prepared Unity debugging on ${profile.monoEndpoint} (UnityDoorstop staged).`;
      }
      case 'maker.authoring.unity.restore': {
        const profile = getProjectOrThrow();
        unityPrepared.set(profile.id, false);
        return 'Restored original Unity installation files.';
      }
      case 'maker.adapter.starter': {
        const rt = (parameters.runtime || 'CoreClr') as 'CoreClr' | 'Native' | 'UnityIl2Cpp';
        return makeStarterAdapter(rt);
      }
      case 'maker.adapter.save':
      case 'maker.adapter.build': {
        const profile = getProjectOrThrow();
        const adapter = parameters.adapter as AdapterDefinition;
        if (!adapter || !adapter.name) throw new Error('Adapter name is required.');
        const idx = profile.adapters.findIndex(a => a.id === adapter.id);
        if (idx >= 0) profile.adapters[idx] = adapter;
        else profile.adapters.push(adapter);
        saveState();
        if (method === 'maker.adapter.build') {
          emit('maker', 'maker.authoring.log', { projectId: profile.id, message: `[Build] Compiling ${adapter.name} (${adapter.runtime})…` });
          emit('maker', 'maker.authoring.log', { projectId: profile.id, message: `[Build] Compiled ${adapter.sources.length} source file(s), ${adapter.commands.length} command(s) — 0 errors.` });
        }
        return { adapter };
      }
      case 'maker.adapter.cancel':
        return { cancelled: true };
      case 'maker.adapter.export': {
        const adapter = parameters.adapter as AdapterDefinition;
        return `Exported SDK project "${adapter?.name || 'Adapter'}" to ${String(parameters.directory || 'C:\\Games\\AdapterSDK')}.`;
      }
      case 'maker.adapter.buildSample': {
        const profile = getProjectOrThrow();
        const adapter = parameters.adapter as AdapterDefinition;
        emit('maker', 'maker.authoring.log', { projectId: profile.id, message: `[Sample] Built owned ${adapter?.runtime || 'Native'} example game in ${String(parameters.directory || 'C:\\Games\\AdapterSample')}.` });
        return `Built owned ${adapter?.runtime || 'Native'} sample game.`;
      }
      case 'maker.adapter.launchSample': {
        const adapter = parameters.adapter as AdapterDefinition;
        const sampleSessionId = crypto.randomUUID();
        sampleSessions.set(sampleSessionId, {
          adapterId: adapter.id,
          entities: [
            { id: 'player-1', name: 'Sample Player', values: { Health: '100', Resources: '25', Position: '(0, 0, 0)' } },
            { id: 'ally-1', name: 'Ally Drone', values: { Health: '85', Shield: '50', Position: '(4, 0, 2)' } }
          ]
        });
        return {
          sampleSessionId,
          commands: adapter.commands || [],
          message: `Sample game running (session ${sampleSessionId.slice(0, 8)}).`
        };
      }
      case 'maker.adapter.inspect': {
        const profile = getProjectOrThrow();
        const adapter = profile.adapters.find(a => a.id === String(parameters.adapterId || '')) || profile.adapters[0];
        const commandId = String(parameters.commandId || '$describe');
        if (commandId === '$describe') {
          return {
            success: true,
            message: `Connected to ${adapter?.name || 'Adapter'}`,
            commands: adapter?.commands || [],
            collections: [
              { id: 'entities', name: 'World Entities' },
              { id: 'items', name: 'Inventory Items' }
            ],
            hasMore: false
          };
        }
        const sample = [...sampleSessions.values()].find(s => s.adapterId === adapter?.id);
        return {
          success: true,
          message: 'Loaded live adapter entities.',
          entities: sample?.entities || [
            { id: 'ent-9001', name: 'Enemy_Boss_C', values: { Health: '82.0', Distance: '12.4m', Archetype: 'Boss' } },
            { id: 'ent-9002', name: 'Ally_Medic_C', values: { Health: '56.0', Distance: '6.8m', Archetype: 'Support' } }
          ],
          hasMore: false
        };
      }
      case 'maker.adapter.runSampleCommand': {
        const session = sampleSessions.get(String(parameters.sampleSessionId || ''));
        const cmdId = String(parameters.commandId || '');
        const args = (parameters.arguments || {}) as Record<string, string>;
        if (session && cmdId === 'grant_resources') {
          const cur = Number(session.entities[0].values.Resources || 25);
          const next = cur + (Number(args.amount) || 50);
          session.entities[0].values.Resources = String(next);
          return { success: true, message: `Granted resources. Total is now ${next}.`, values: { granted: String(args.amount || 50), total: String(next) } };
        }
        if (session && cmdId === 'spawn_entity') {
          const newId = `ent-${9010 + session.entities.length}`;
          session.entities.push({ id: newId, name: String(args.archetype || 'Spawned_Unit'), values: { Health: '100', Position: '(8, 0, 4)' } });
          return { success: true, message: `Spawned ${args.archetype || 'Spawned_Unit'} [${newId}].`, values: { entityId: newId } };
        }
        return { success: true, message: `Executed "${cmdId}" on sample process.`, values: args };
      }
      case 'maker.adapter.testSample': {
        const session = sampleSessions.get(String(parameters.sampleSessionId || ''));
        if (session) {
          session.entities[0].values.Resources = String(Number(session.entities[0].values.Resources || 25) + 5);
          session.entities[0].values.Position = '(12, 0, -4)';
          session.entities.push({ id: `ent-${9010 + session.entities.length}`, name: 'Test_Spawned_Actor', values: { Health: '100', Position: '(12, 0, -2)' } });
        }
        return {
          success: true,
          message: 'Sample test passed: +5 resources, 1 entity spawned, player moved.',
          entities: session?.entities || [],
          hasMore: false
        };
      }
      case 'maker.adapter.stopSample': {
        sampleSessions.delete(String(parameters.sampleSessionId || ''));
        return 'Stopped owned sample game.';
      }

      // ==================== MEMORY SCANNER & POINTER SEARCH ====================
      case 'maker.memory.modules': {
        const sessionId = String(parameters.sessionId || attachedSessionId || '');
        if (!sessionId) throw new Error('Attach this project before listing modules.');
        const mem = ensureMemorySession(sessionId, String(parameters.projectId || attachedTrainerId || ''));
        return { sessionId, items: mem.modules };
      }
      case 'maker.memory.scan':
      case 'maker.memory.refine': {
        const sessionId = String(parameters.sessionId || attachedSessionId || '');
        if (!sessionId) throw new Error('Attach this project before scanning memory.');
        const mem = ensureMemorySession(sessionId, String(parameters.projectId || attachedTrainerId || ''));
        const isRefine = method === 'maker.memory.refine';
        const sourceCells = isRefine && mem.scanResults.length ? mem.scanResults : mem.cells;
        const matched = filterMemoryCells(sourceCells, {
          valueKind: String(parameters.valueKind || ''),
          comparison: String(parameters.comparison || 'Exact'),
          value: String(parameters.value ?? ''),
          writableOnly: Boolean(parameters.writableOnly),
          modulePath: String(parameters.modulePath || '')
        });
        const scanId = crypto.randomUUID();
        mem.scanId = scanId;
        mem.scanResults = matched;
        setTimeout(() => {
          emit('maker', 'scan.progress', {
            scanId,
            state: 'Completed',
            resultCount: matched.length,
            truncated: false
          });
        }, 25);
        return { sessionId, scanId, total: matched.length };
      }
      case 'maker.memory.results': {
        const sessionId = String(parameters.sessionId || attachedSessionId || '');
        const mem = ensureMemorySession(sessionId, String(parameters.projectId || attachedTrainerId || ''));
        const offset = Math.max(0, Number(parameters.offset) || 0);
        const slice = mem.scanResults.slice(offset, offset + 100);
        return {
          sessionId,
          scanId: mem.scanId,
          total: mem.scanResults.length,
          running: false,
          truncated: false,
          items: slice.map(c => ({
            address: c.address,
            value: String(c.value),
            valueKind: c.valueKind,
            label: c.label
          }))
        };
      }
      case 'maker.memory.read': {
        const sessionId = String(parameters.sessionId || attachedSessionId || '');
        const mem = ensureMemorySession(sessionId, String(parameters.projectId || attachedTrainerId || ''));
        const addr = String(parameters.address || '').toLowerCase();
        const cell = mem.cells.find(c => c.address.toLowerCase() === addr) || mem.cells[0];
        return {
          sessionId,
          address: cell?.address || String(parameters.address || '0x0'),
          valueKind: String(parameters.valueKind || cell?.valueKind || 'Int32'),
          value: String(cell?.value ?? 0)
        };
      }
      case 'maker.memory.write': {
        const sessionId = String(parameters.sessionId || attachedSessionId || '');
        const mem = ensureMemorySession(sessionId, String(parameters.projectId || attachedTrainerId || ''));
        const addr = String(parameters.address || '').toLowerCase();
        const cell = mem.cells.find(c => c.address.toLowerCase() === addr);
        const nextVal = Number(parameters.value);
        if (!cell) throw new Error(`Address ${parameters.address} is not mapped.`);
        if (!Number.isFinite(nextVal)) throw new Error('Enter a valid numeric value.');
        cell.previousValue = cell.value;
        cell.value = nextVal;
        return { sessionId, address: cell.address, value: String(cell.value), valueKind: cell.valueKind };
      }
      case 'maker.memory.resolve': {
        const sessionId = String(parameters.sessionId || attachedSessionId || '');
        if (!sessionId) throw new Error('Attach this project to resolve a memory recipe.');
        const mem = ensureMemorySession(sessionId, String(parameters.projectId || attachedTrainerId || ''));
        const rec = (parameters.recipe || {}) as { module?: string; offset?: number | string; address?: number | string };
        const mod = mem.modules.find(m => m.name.toLowerCase() === String(rec.module || '').toLowerCase()) || mem.modules[0];
        const off = parseIntegerLoose(rec.offset, 0x01a4b20);
        const resolvedNum = rec.module ? mod.baseNum + off : parseIntegerLoose(rec.address, mem.cells[0].addressNum);
        const matchedCell = mem.cells.find(c => c.addressNum === resolvedNum) || mem.cells[0];
        return {
          sessionId,
          address: matchedCell ? matchedCell.address : normalizeHexAddress(resolvedNum),
          module: mod.name,
          resolved: true
        };
      }
      case 'maker.memory.moduleRecipe': {
        const sessionId = String(parameters.sessionId || attachedSessionId || '');
        const mem = ensureMemorySession(sessionId, String(parameters.projectId || attachedTrainerId || ''));
        const addr = String(parameters.address || '').toLowerCase();
        const cell = mem.cells.find(c => c.address.toLowerCase() === addr) || mem.cells[0];
        return {
          sessionId,
          value: String(cell.value),
          recipe: {
            kind: 'ModuleOffset',
            address: '0',
            module: cell.module,
            offset: `0x${cell.offset.toString(16).toUpperCase()}`,
            pointerOffsets: [],
            pattern: '',
            patternOffset: '0',
            patternRelative32: false,
            sessionId: null
          }
        };
      }
      case 'maker.memory.promote': {
        const sessionId = String(parameters.sessionId || attachedSessionId || '');
        const mem = ensureMemorySession(sessionId, String(parameters.projectId || attachedTrainerId || ''));
        const addr = String(parameters.address || '').toLowerCase();
        const cell = mem.cells.find(c => c.address.toLowerCase() === addr) || mem.cells[0];
        const capturePattern = Boolean(parameters.capturePattern);
        const providedRecipe = parameters.recipe as Record<string, unknown> | undefined;
        return makeControl({
          id: crypto.randomUUID(),
          name: `${cell.label} (${capturePattern ? 'Pattern' : providedRecipe ? 'Pointer' : 'Address'})`,
          kind: 'Value',
          valueKind: String(parameters.valueKind || cell.valueKind),
          value: String(cell.value),
          recipe: providedRecipe
            ? (providedRecipe as TrainerControlRecord['recipe'])
            : capturePattern
              ? {
                  kind: 'PatternPointerChain',
                  address: 0,
                  module: cell.module,
                  offset: 0,
                  pointerOffsets: cell.pointerOffsets,
                  pattern: cell.pattern,
                  patternOffset: 0,
                  patternRelative32: true,
                  sessionId: null
                }
              : {
                  kind: 'ModuleOffset',
                  address: cell.addressNum,
                  module: cell.module,
                  offset: cell.offset,
                  pointerOffsets: [],
                  pattern: '',
                  patternOffset: 0,
                  patternRelative32: false,
                  sessionId
                },
          script: ''
        });
      }
      case 'maker.memory.pointerSearch':
      case 'maker.memory.pointerRescan': {
        const sessionId = String(parameters.sessionId || attachedSessionId || '');
        const mem = ensureMemorySession(sessionId, String(parameters.projectId || attachedTrainerId || ''));
        const targetAddress = String(parameters.address || mem.cells[0].address);
        const cell = mem.cells.find(c => c.address.toLowerCase() === targetAddress.toLowerCase()) || mem.cells[0];
        const searchId = crypto.randomUUID();
        const candidates = [
          {
            description: `"${cell.module}"+0x${cell.offset.toString(16).toUpperCase()} -> [${cell.pointerOffsets.map(o => `0x${o.toString(16)}`).join(' -> ')}]`,
            address: cell.address,
            dereferences: cell.pointerOffsets.length,
            recipe: {
              kind: 'PointerChain',
              address: 0,
              module: cell.module,
              offset: cell.offset,
              pointerOffsets: cell.pointerOffsets,
              pattern: cell.pattern,
              patternOffset: 0,
              patternRelative32: false,
              sessionId: null
            }
          },
          {
            description: `"${cell.module}"+0x${(cell.offset + 0x40).toString(16).toUpperCase()} -> [0x10 -> 0x${(cell.pointerOffsets[1] || 0x20).toString(16)}]`,
            address: cell.address,
            dereferences: 2,
            recipe: {
              kind: 'PointerChain',
              address: 0,
              module: cell.module,
              offset: cell.offset + 0x40,
              pointerOffsets: [0x10, cell.pointerOffsets[1] || 0x20],
              pattern: cell.pattern,
              patternOffset: 0,
              patternRelative32: false,
              sessionId: null
            }
          }
        ];
        mem.pointerSearches.set(searchId, { targetAddress: cell.address, candidates });
        return { sessionId, searchId };
      }
      case 'maker.memory.pointerResults': {
        const sessionId = String(parameters.sessionId || attachedSessionId || '');
        const mem = ensureMemorySession(sessionId, String(parameters.projectId || attachedTrainerId || ''));
        const entry = mem.pointerSearches.get(String(parameters.searchId || ''));
        return {
          sessionId,
          searchId: String(parameters.searchId || ''),
          state: 'Completed',
          running: false,
          bytesScanned: 32 * 1048576,
          unreadableBytes: 0,
          truncated: false,
          targetAddress: entry?.targetAddress || '',
          total: entry?.candidates.length || 0,
          candidates: entry?.candidates || []
        };
      }
      case 'maker.memory.savePointers':
        return { message: 'Saved pointer path candidates to project metadata.' };
      case 'maker.memory.cancel':
      case 'maker.memory.pointerCancel':
        return { cancelled: true };

      // ==================== C# DEBUGGER ====================
      case 'maker.debug.preferences':
        return ensureDebugPrefs(String(parameters.projectId || ''));
      case 'maker.debug.savePreferences': {
        const projectId = String(parameters.projectId || '');
        const incoming = (parameters.preferences || {}) as { breakOnThrown?: boolean; watches?: string[] };
        const prefs = ensureDebugPrefs(projectId);
        prefs.breakOnThrown = Boolean(incoming.breakOnThrown);
        prefs.watches = Array.isArray(incoming.watches) ? incoming.watches.map(String) : prefs.watches;
        return prefs;
      }
      case 'maker.debug.status':
        return {
          projectId: debugSession.projectId,
          capabilities: { stepping: true, locals: true, evaluation: true },
          state: {
            status: debugSession.status,
            reason: debugSession.reason,
            generation: debugSession.generation,
            processId: debugSession.processId,
            backend: debugSession.backend,
            threadId: debugSession.threadId
          }
        };
      case 'maker.debug.attach':
      case 'maker.debug.launch': {
        const profile = getProjectOrThrow();
        debugSession = {
          projectId: profile.id,
          generation: debugSession.generation + 1,
          status: 'Stopped',
          reason: method === 'maker.debug.launch' ? 'Launched at entry breakpoint' : 'Paused on attach',
          backend: profile.backend === 'Mono' ? 'Mono Soft Debugger' : 'CoreCLR ICorDebug',
          processId: Number(parameters.processId) || 4200,
          threadId: 101,
          stepCount: 0
        };
        emit('maker', 'debug.state', { projectId: profile.id, status: debugSession.status });
        return invokeMakerAsync('maker.debug.status', parameters);
      }
      case 'maker.debug.pause':
        debugSession.status = 'Stopped';
        debugSession.reason = 'Paused by user';
        debugSession.generation++;
        emit('maker', 'debug.state', { projectId: debugSession.projectId, status: 'Stopped' });
        return invokeMakerAsync('maker.debug.status', parameters);
      case 'maker.debug.continue':
        debugSession.status = 'Running';
        debugSession.reason = '';
        debugSession.generation++;
        emit('maker', 'debug.state', { projectId: debugSession.projectId, status: 'Running' });
        return invokeMakerAsync('maker.debug.status', parameters);
      case 'maker.debug.step':
        debugSession.status = 'Stopped';
        debugSession.stepCount++;
        debugSession.reason = `Step ${String(parameters.kind || 'over')} completed`;
        debugSession.generation++;
        emit('maker', 'debug.state', { projectId: debugSession.projectId, status: 'Stopped' });
        return invokeMakerAsync('maker.debug.status', parameters);
      case 'maker.debug.detach':
        debugSession = { ...debugSession, projectId: null, status: 'Detached', reason: '', processId: null, generation: debugSession.generation + 1 };
        emit('maker', 'debug.state', { projectId: null, status: 'Detached' });
        return { detached: true };
      case 'maker.debug.threads':
        return [
          { id: 101, name: 'Main Game Thread', state: 'Stopped' },
          { id: 102, name: 'Render Worker (DX11/DX12)', state: 'Suspended' },
          { id: 103, name: 'Physics Simulation Thread', state: 'Suspended' }
        ];
      case 'maker.debug.stack': {
        const lineOffset = (debugSession.stepCount % 6) + 20;
        return [
          {
            id: 1,
            method: 'Game.PlayerController.UpdateVitals(float deltaTime)',
            module: 'GameAssembly.dll',
            methodToken: 0x06001204,
            ilOffset: 0x18 + debugSession.stepCount * 4,
            sourceVerified: true,
            sourcePath: 'src/PlayerController.cs',
            sourceChecksum: 'sha256:verified',
            line: lineOffset
          },
          {
            id: 2,
            method: 'Game.WorldDirector.TickSimulation(float dt)',
            module: 'GameAssembly.dll',
            methodToken: 0x06000910,
            ilOffset: 0x42,
            sourceVerified: false,
            sourcePath: '',
            line: 0
          }
        ];
      }
      case 'maker.debug.locals':
        return [
          { name: 'this', type: 'Game.PlayerController', value: 'PlayerController { Health=82.0, Shield=92.0 }', reference: 'ref:player', childCount: 4 },
          { name: 'deltaTime', type: 'System.Single', value: '0.0166f', reference: null, childCount: 0 },
          { name: 'isInvulnerable', type: 'System.Boolean', value: 'false', reference: null, childCount: 0 }
        ];
      case 'maker.debug.children':
        return [
          { name: 'Health', type: 'System.Single', value: '82.0', reference: null, childCount: 0 },
          { name: 'MaxHealth', type: 'System.Single', value: '100.0', reference: null, childCount: 0 },
          { name: 'Shield', type: 'System.Single', value: '92.0', reference: null, childCount: 0 },
          { name: 'Stamina', type: 'System.Single', value: '74.0', reference: null, childCount: 0 }
        ];
      case 'maker.debug.evaluate': {
        const expr = String(parameters.expression || '').trim();
        const val = /health/i.test(expr) ? '82.0f' : /shield/i.test(expr) ? '92.0f' : /count|length/i.test(expr) ? '4' : '100';
        return { name: expr || 'expr', type: val.endsWith('f') ? 'System.Single' : 'System.Int32', value: val, reference: null, childCount: 0 };
      }
      case 'maker.debug.source': {
        const sourcePath = String(parameters.path || 'src/PlayerController.cs');
        const text = [
          'using System;',
          '',
          'namespace Game;',
          '',
          'public sealed class PlayerController',
          '{',
          '    public float Health { get; set; } = 82.0f;',
          '    public float MaxHealth { get; set; } = 100.0f;',
          '    public float Shield { get; set; } = 92.0f;',
          '    public float Stamina { get; set; } = 74.0f;',
          '',
          '    public void UpdateVitals(float deltaTime)',
          '    {',
          '        if (Health <= 0f) return;',
          '        if (Shield < 100f)',
          '        {',
          '            Shield = Math.Min(100f, Shield + deltaTime * 2.5f);',
          '        }',
          '        if (Stamina < 100f)',
          '        {',
          '            Stamina = Math.Min(100f, Stamina + deltaTime * 8.0f);',
          '        }',
          '        SyncHudState(Health, Shield, Stamina);',
          '    }',
          '}'
        ].join('\n');
        return { path: sourcePath, verified: true, text };
      }
      case 'maker.debug.breakpoints':
        return ensureDebugPrefs(String(parameters.projectId || '')).breakpoints;
      case 'maker.debug.setBreakpoint': {
        const prefs = ensureDebugPrefs(String(parameters.projectId || ''));
        const bp = {
          id: crypto.randomUUID(),
          path: String(parameters.path || 'src/PlayerController.cs'),
          line: Number(parameters.line) || 1,
          bound: debugSession.status !== 'Detached',
          message: debugSession.status !== 'Detached' ? 'Bound' : 'Saved; waiting for attach'
        };
        prefs.breakpoints.push(bp);
        emit('maker', 'debug.breakpoint', bp);
        return bp;
      }
      case 'maker.debug.methodBreakpoint': {
        const prefs = ensureDebugPrefs(String(parameters.projectId || ''));
        const bp = {
          id: crypto.randomUUID(),
          path: String(parameters.path || 'GameAssembly.dll'),
          line: 0,
          methodToken: Number(parameters.methodToken) || 0x06001204,
          bound: true,
          message: 'Bound by metadata token'
        };
        prefs.breakpoints.push(bp);
        emit('maker', 'debug.breakpoint', bp);
        return bp;
      }
      case 'maker.debug.removeBreakpoint': {
        const prefs = ensureDebugPrefs(String(parameters.projectId || ''));
        prefs.breakpoints = prefs.breakpoints.filter(b => b.id !== String(parameters.breakpointId || ''));
        return { removed: true };
      }
      case 'maker.debug.modules': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        return cat.assemblies.map(a => ({
          name: a.module,
          path: a.path,
          symbolStatus: 'PDB loaded (checksum verified)',
          runtime: cat.runtime
        }));
      }
      case 'maker.debug.methods': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        const filter = String(parameters.filter || '').toLowerCase();
        const all = cat.types.flatMap((t, ti) =>
          t.methodList.map((m, mi) => ({
            name: `${t.fullName}.${m.name}`,
            token: 0x06001000 + ti * 64 + mi,
            modulePath: String(parameters.path || t.module),
            hasBody: true
          }))
        );
        return filter ? all.filter(m => m.name.toLowerCase().includes(filter)) : all;
      }

      // ==================== GAME API DISCOVERY, NETWORK, IDS & RECOVERY ====================
      case 'maker.discovery.scan': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        return {
          snapshotId: cat.snapshotId,
          assemblies: cat.assemblies,
          types: cat.types.length,
          values: cat.values.length,
          collections: cat.collections.length,
          warnings: cat.warnings
        };
      }
      case 'maker.discovery.search': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        const category = String(parameters.category || 'values');
        const query = String(parameters.query || '').trim().toLowerCase();
        const offset = Math.max(0, Number(parameters.offset) || 0);

        if (category === 'types') {
          const items = cat.types
            .filter(t => !query || t.fullName.toLowerCase().includes(query) || t.module.toLowerCase().includes(query))
            .map(t => ({ index: t.index, fullName: t.fullName, module: t.module, fields: t.fields, methods: t.methods, properties: t.properties }));
          return { snapshotId: cat.snapshotId, offset, total: items.length, items: items.slice(offset, offset + 100) };
        }
        if (category === 'methods') {
          const items = cat.types
            .flatMap(t =>
              t.methodList.map(m => ({
                index: t.index,
                name: m.name,
                signature: m.signature,
                fullName: t.fullName,
                module: t.module,
                details: m.details
              }))
            )
            .filter(m => !query || m.name.toLowerCase().includes(query) || m.signature.toLowerCase().includes(query) || m.fullName.toLowerCase().includes(query));
          return { snapshotId: cat.snapshotId, offset, total: items.length, items: items.slice(offset, offset + 100) };
        }
        if (category === 'collections') {
          const items = cat.collections
            .filter(c => !query || c.displayPath.toLowerCase().includes(query))
            .map(c => ({ index: c.index, displayPath: c.displayPath, valueKind: c.valueKind, objectsOnly: c.objectsOnly, keys: c.keys }));
          return { snapshotId: cat.snapshotId, offset, total: items.length, items: items.slice(offset, offset + 100) };
        }
        const items = cat.values.filter(v => !query || v.displayPath.toLowerCase().includes(query) || v.name.toLowerCase().includes(query) || v.note.toLowerCase().includes(query));
        return { snapshotId: cat.snapshotId, offset, total: items.length, items: items.slice(offset, offset + 100) };
      }
      case 'maker.discovery.type': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        const t = cat.types[Number(parameters.index) || 0] || cat.types[0];
        return { index: t.index, fullName: t.fullName, module: t.module, baseType: t.baseType, fields: t.fields, methods: t.methods, properties: t.properties };
      }
      case 'maker.discovery.members': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        const t = cat.types[Number(parameters.index) || 0] || cat.types[0];
        const category = String(parameters.category || 'fields');
        const query = String(parameters.query || '').trim().toLowerCase();
        const offset = Math.max(0, Number(parameters.offset) || 0);
        if (category === 'fields') {
          const items = t.fieldList.filter(f => !query || f.name.toLowerCase().includes(query));
          return { offset, total: items.length, items: items.slice(offset, offset + 100) };
        }
        if (category === 'methodDetails') {
          const items = t.methodList.filter(m => !query || m.name.toLowerCase().includes(query) || m.signature.toLowerCase().includes(query));
          return { offset, total: items.length, items: items.slice(offset, offset + 100) };
        }
        const props = t.propertyList.filter(p => !query || p.toLowerCase().includes(query));
        return { offset, total: props.length, items: props.slice(offset, offset + 100) };
      }
      case 'maker.discovery.collection': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        const col = cat.collections[Number(parameters.index) || 0] || cat.collections[0];
        const sessionId = attachedSessionId || 'offline-catalog';
        if (typeof parameters.fieldOffset === 'number') {
          const item = col.items[Number(parameters.offset) || 0] || col.items[0];
          return {
            sessionId,
            runtimeType: item.runtimeType,
            offset: parameters.fieldOffset,
            count: item.fields.length,
            items: item.fields.slice(parameters.fieldOffset, parameters.fieldOffset + 32)
          };
        }
        const offset = Math.max(0, Number(parameters.offset) || 0);
        return {
          sessionId,
          offset,
          count: col.items.length,
          items: col.items.slice(offset, offset + 64)
        };
      }
      case 'maker.discovery.bindCollection': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        const col = cat.collections[Number(parameters.index) || 0] || cat.collections[0];
        const item = col.items[Number(parameters.itemIndex) || 0] || col.items[0];
        const candId = `${profile.id}:col:${col.index}:${item.index}`;
        return {
          candidate: { id: candId, displayPath: `${col.displayPath}[${item.keyValue}]` },
          value: { value: item.value || item.keyValue, meaning: item.keyMeaning }
        };
      }
      case 'maker.discovery.read': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        const v = cat.values.find(item => item.id === String(parameters.candidateId || '')) || cat.values[0];
        return { value: v.value, meaning: v.meaning || '' };
      }
      case 'maker.discovery.helper': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        const className = String(parameters.className || 'GameValues').trim() || 'GameValues';
        const selectedIds = new Set(Array.isArray(parameters.candidateIds) ? parameters.candidateIds.map(String) : []);
        const chosen = selectedIds.size ? cat.values.filter(v => selectedIds.has(v.id)) : cat.values.slice(0, 4);
        const def: CustomHelperDefinition = {
          id: crypto.randomUUID(),
          className,
          fields: chosen.map(v => ({
            id: crypto.randomUUID(),
            name: v.name,
            valueKind: v.valueKind,
            minimum: '',
            maximum: '',
            managed: { displayPath: v.displayPath, rootType: cat.types[0].fullName, isBoolean: false },
            recipe: {
              kind: 'ModuleOffset',
              address: '0',
              module: path.basename(profile.executablePath),
              offset: '0',
              pointerOffsets: [],
              pattern: '',
              patternOffset: '0',
              patternRelative32: false,
              sessionId: null
            }
          }))
        };
        profile.helpers.push(def);
        saveState();
        const dllPath = `helpers/${className}.dll`;
        const control = makeControl({
          id: crypto.randomUUID(),
          name: `Inspect ${className}`,
          kind: 'Script',
          script: ['#r "trainer-helper:auto"', ...chosen.map(v => `Log($"${v.name} = {${v.displayPath}}");`)].join('\n')
        });
        return { definition: def, dllPath, control };
      }
      case 'maker.discovery.library': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        return {
          values: cat.values.length,
          classes: cat.types.length,
          dllPath: `helpers/${profile.id}.CompleteCatalog.dll`
        };
      }
      case 'maker.discovery.networkMethods': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        const query = String(parameters.query || '').trim().toLowerCase();
        const offset = Math.max(0, Number(parameters.offset) || 0);
        const limit = Math.max(1, Number(parameters.limit) || 50);
        const matched = cat.networkMethods.filter(
          m =>
            !query ||
            m.name.toLowerCase().includes(query) ||
            m.owner.toLowerCase().includes(query) ||
            m.system.toLowerCase().includes(query)
        );
        return {
          provider: `${profile.engine} Network Catalog`,
          message: `Indexed ${cat.networkMethods.length} network methods from project metadata.`,
          offset,
          limit,
          total: matched.length,
          methods: matched.slice(offset, offset + limit)
        };
      }
      case 'maker.discovery.networkBinding': {
        const profile = getProjectOrThrow();
        const helper = getHelper(profile);
        const name = String(parameters.name || 'NetworkCall');
        return {
          kind: 'helper',
          reference: `#r "trainer-helper:${helper.artifactId}"`,
          expression: `game.Network.${name}`,
          projectFilesChanged: false
        };
      }
      case 'maker.discovery.ids': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        const query = String(parameters.query || '').trim().toLowerCase();
        const offset = Math.max(0, Number(parameters.offset) || 0);
        const matched = cat.ids.filter(entry => {
          if (!query) return true;
          const numeric = /^0x[0-9a-f]+$/i.test(query)
            ? String(Number.parseInt(query.slice(2), 16))
            : /^0b[01_]+$/i.test(query)
              ? String(Number.parseInt(query.slice(2).replace(/_/g, ''), 2))
              : /^\d+$/.test(query)
                ? query
                : null;
          if (numeric) return entry.value === numeric;
          return `${entry.name} ${entry.displayName} ${entry.typeName} ${entry.value}`.toLowerCase().includes(query);
        });
        return {
          snapshotId: cat.snapshotId,
          offset,
          total: matched.length,
          truncated: false,
          warnings: [],
          items: matched.slice(offset, offset + 100)
        };
      }
      case 'maker.discovery.gameData': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        const query = String(parameters.query || '').trim().toLowerCase();
        const category = String(parameters.category || 'all');
        const offset = Math.max(0, Number(parameters.offset) || 0);
        const allItems = [
          ...cat.ids.map(e => ({ name: e.displayName, path: e.qualifiedName, kind: 'item', value: e.value, detail: e.qualifiedName, source: e.module })),
          ...cat.types.map(t => ({ name: t.fullName, path: t.module, kind: 'type', value: t.fullName, detail: `${t.fields} fields · ${t.methods} methods`, source: t.module }))
        ];
        const filtered = allItems.filter(it => {
          if (category === 'items' && it.kind !== 'item') return false;
          if (category === 'types' && it.kind !== 'type') return false;
          if (query && !`${it.name} ${it.path} ${it.value}`.toLowerCase().includes(query)) return false;
          return true;
        });
        return {
          snapshotId: cat.snapshotId,
          offset,
          total: filtered.length,
          counts: { all: allItems.length, items: cat.ids.length, players: 0, resources: 0, bindings: 0, types: cat.types.length },
          warnings: [],
          items: filtered.slice(offset, offset + 100)
        };
      }
      case 'maker.discovery.cancel':
      case 'maker.recovery.cancel':
        return { cancelled: true };

      // ==================== CODE RECOVERY ====================
      case 'maker.recovery.openManaged': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        return {
          snapshotId: cat.snapshotId,
          module: path.basename(String(parameters.path || cat.assemblies[0].module)),
          types: cat.types.length,
          sha256: crypto.createHash('sha256').update(profile.executablePath).digest('hex'),
          warnings: []
        };
      }
      case 'maker.recovery.openNative': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        return {
          snapshotId: cat.snapshotId,
          module: path.basename(String(parameters.path || profile.executablePath)),
          architecture: 'x64',
          functions: 148,
          strings: 420,
          entryPointRva: 0x14a0,
          sha256: crypto.createHash('sha256').update(profile.executablePath).digest('hex'),
          warnings: []
        };
      }
      case 'maker.recovery.openIl2Cpp': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        return {
          snapshotId: cat.snapshotId,
          unityVersion: String(parameters.unityVersion || '6000.0.23f1'),
          metadataVersion: 31,
          types: cat.types.length,
          warnings: []
        };
      }
      case 'maker.recovery.managedTypes':
      case 'maker.recovery.il2CppTypes': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        const query = String(parameters.query || '').toLowerCase();
        const items = cat.types
          .filter(t => !query || t.fullName.toLowerCase().includes(query))
          .map(t => ({
            index: t.index,
            fullName: t.fullName,
            imageName: t.module,
            methodCount: t.methods,
            metadataToken: 0x02000001 + t.index
          }));
        return { snapshotId: cat.snapshotId, offset: 0, total: items.length, items };
      }
      case 'maker.recovery.managedMethods': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        const query = String(parameters.query || '').toLowerCase();
        const targetToken = Number(parameters.metadataToken) || 0;
        const targetTypes = targetToken ? cat.types.filter((_, idx) => 0x02000001 + idx === targetToken) : cat.types;
        const items = targetTypes
          .flatMap((t, ti) =>
            t.methodList.map((m, mi) => ({
              fullName: t.fullName,
              displayName: m.signature,
              hasBody: true,
              metadataToken: 0x06000100 + ti * 32 + mi
            }))
          )
          .filter(m => !query || m.displayName.toLowerCase().includes(query) || m.fullName.toLowerCase().includes(query));
        return { snapshotId: cat.snapshotId, offset: 0, total: items.length, items };
      }
      case 'maker.recovery.nativeItems': {
        const category = String(parameters.category || 'functions');
        const query = String(parameters.query || '').toLowerCase();
        const table: Record<string, Array<Record<string, unknown>>> = {
          functions: [
            { name: 'PlayerController::UpdateVitals', rva: 0x14a0, size: 184, source: 'PDB / Pattern' },
            { name: 'InventorySystem::AddItem', rva: 0x22c0, size: 128, source: 'PDB / Pattern' },
            { name: 'WorldDirector::TickActors', rva: 0x3810, size: 312, source: 'CFG Table' }
          ],
          sections: [
            { name: '.text', rva: 0x1000, virtualSize: 0x284000, readable: true, writable: false, executable: true },
            { name: '.rdata', rva: 0x285000, virtualSize: 0x92000, readable: true, writable: false, executable: false },
            { name: '.data', rva: 0x317000, virtualSize: 0x48000, readable: true, writable: true, executable: false }
          ],
          imports: [
            { module: 'd3d11.dll', name: 'D3D11CreateDeviceAndSwapChain', iatRva: 0x285120 },
            { module: 'KERNEL32.dll', name: 'QueryPerformanceCounter', iatRva: 0x285180 }
          ],
          exports: [
            { name: 'CreateGameWorld', rva: 0x1200, forwarder: '' },
            { name: 'GetLocalPlayerController', rva: 0x1310, forwarder: '' }
          ],
          strings: [
            { rva: 0x289040, text: 'Enemy_Boss_C', encoding: 'UTF-8' },
            { rva: 0x289088, text: 'PlayerCameraManager', encoding: 'UTF-16LE' }
          ]
        };
        const items = (table[category] || table.functions).filter(it => !query || JSON.stringify(it).toLowerCase().includes(query));
        return { offset: 0, total: items.length, items };
      }
      case 'maker.recovery.document': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        const lang = String(parameters.language || 'CSharp');
        const t = cat.types[0];
        const documentId = crypto.randomUUID();
        const text =
          lang === 'IL'
            ? `.class public auto ansi sealed ${t.fullName}\n{\n  .field public float32 Health\n  .field public float32 Shield\n  .method public hidebysig instance void RefillVitals(bool includeStamina) cil managed\n  {\n    IL_0000: ldarg.0\n    IL_0001: ldc.r4 100.0\n    IL_0006: stfld float32 ${t.fullName}::Health\n    IL_000b: ret\n  }\n}`
            : `// Reconstructed from ${t.module} (offline metadata)\npublic sealed class ${t.fullName.split('.').pop()}\n{\n${t.fieldList.map(f => `    public ${f.fieldType.replace('System.', '')} ${f.name};`).join('\n')}\n\n${t.methodList.map(m => `    public ${m.signature} { /* compiled IL body */ }`).join('\n')}\n}`;
        recoveryDocs.set(documentId, { id: documentId, text, typeFullName: t.fullName });
        return { documentId, typeFullName: t.fullName, memberName: '', text, warnings: [] };
      }
      case 'maker.recovery.il2CppType': {
        const profile = getProjectOrThrow();
        const cat = getCatalog(profile);
        const t = cat.types[Number(parameters.index) || 0] || cat.types[0];
        const documentId = crypto.randomUUID();
        const text = [
          `// IL2CPP Type Layout: ${t.fullName} (${t.module})`,
          `// Base: ${t.baseType}`,
          ...t.fieldList.map((f, i) => `  +0x${(0x18 + i * 8).toString(16).padStart(3, '0')}  ${f.fieldType.padEnd(20)} ${f.name}`)
        ].join('\n');
        recoveryDocs.set(documentId, { id: documentId, text, typeFullName: t.fullName });
        return { documentId, text, warnings: [] };
      }
      case 'maker.recovery.disassemble': {
        const rvaHex = String(parameters.rva || '0x14A0');
        const rvaVal = parseIntegerLoose(rvaHex, 0x14a0);
        const documentId = crypto.randomUUID();
        const text = [
          `; Disassembly at RVA 0x${rvaVal.toString(16).toUpperCase()} (x86-64)`,
          `0x${(rvaVal + 0x00).toString(16).toUpperCase()}:  48 89 5C 24 08       mov     [rsp+8], rbx`,
          `0x${(rvaVal + 0x05).toString(16).toUpperCase()}:  57                   push    rdi`,
          `0x${(rvaVal + 0x06).toString(16).toUpperCase()}:  48 83 EC 20          sub     rsp, 0x20`,
          `0x${(rvaVal + 0x0a).toString(16).toUpperCase()}:  F3 0F 10 81 10 01 00 movss   xmm0, dword ptr [rcx+0x110] ; Health`,
          `0x${(rvaVal + 0x12).toString(16).toUpperCase()}:  F3 0F 58 C1          addss   xmm0, xmm1`,
          `0x${(rvaVal + 0x16).toString(16).toUpperCase()}:  F3 0F 11 81 10 01 00 movss   dword ptr [rcx+0x110], xmm0`,
          `0x${(rvaVal + 0x1e).toString(16).toUpperCase()}:  48 83 C4 20          add     rsp, 0x20`,
          `0x${(rvaVal + 0x22).toString(16).toUpperCase()}:  5F                   pop     rdi`,
          `0x${(rvaVal + 0x23).toString(16).toUpperCase()}:  C3                   ret`
        ].join('\n');
        recoveryDocs.set(documentId, { id: documentId, text, typeFullName: 'NativeDisassembly' });
        return { documentId, text, warnings: [] };
      }
      case 'maker.recovery.nativeDraft': {
        const profile = getProjectOrThrow();
        const rvaVal = parseIntegerLoose(parameters.rva, 0x317000);
        return makeControl({
          id: crypto.randomUUID(),
          name: String(parameters.name || 'Recovered Value'),
          kind: parameters.writable ? 'Value' : 'Watch',
          valueKind: String(parameters.valueKind || 'Int32'),
          value: String(parameters.value || '0'),
          recipe: {
            kind: 'ModuleOffset',
            address: 0,
            module: path.basename(profile.executablePath),
            offset: rvaVal,
            pointerOffsets: [],
            pattern: '',
            patternOffset: 0,
            patternRelative32: false,
            sessionId: null
          },
          script: ''
        });
      }
      case 'maker.recovery.exploreType':
        return invokeMakerAsync('maker.discovery.scan', parameters);
      case 'maker.recovery.export': {
        const doc = recoveryDocs.get(String(parameters.documentId || ''));
        return { message: `Exported recovered document (${doc?.text.length || 0} bytes) to ${String(parameters.path || 'Recovered.cs')}.` };
      }

      // ==================== PROJECT FILES, GRADLE & PORTABLE EXE ====================
      case 'maker.files.list': {
        const profile = getProjectOrThrow();
        return profile.files || [];
      }
      case 'maker.files.include': {
        const profile = getProjectOrThrow();
        const file = (profile.files || []).find(f => f.id === String(parameters.fileId || ''));
        if (file && !file.builderOnly) {
          file.includeInNextBuild = Boolean(parameters.included);
          saveState();
        }
        return { files: profile.files };
      }
      case 'maker.files.import': {
        const profile = getProjectOrThrow();
        const rawPath = String(parameters.path || 'data/custom-config.json');
        const rel = String(parameters.relativePath || path.basename(rawPath)).replaceAll('\\', '/');
        const existing = profile.files.find(f => f.relativePath.toLowerCase() === rel.toLowerCase());
        const record: ProjectFileRecord = {
          id: existing?.id || crypto.randomUUID(),
          relativePath: rel,
          size: 4096,
          includeInNextBuild: !parameters.builderOnly,
          builderOnly: Boolean(parameters.builderOnly)
        };
        if (existing) Object.assign(existing, record);
        else profile.files.push(record);
        saveState();
        return { files: profile.files };
      }
      case 'maker.gradle.projects':
        return {
          projects: [
            {
              id: 'pet-hotkeys-fabric',
              name: 'Pet Hotkeys (Fabric Mod)',
              kind: 'gradle-fabric',
              targetGame: 'Minecraft 1.21 (Fabric)',
              buildFile: 'mods/pet-hotkeys-fabric/build.gradle',
              version: '1.2.0',
              tasks: [
                { id: 'build', label: 'build — Compile & remap Fabric JAR' },
                { id: 'clean build', label: 'clean build — Full clean rebuild & bundle' },
                { id: 'remapJar', label: 'remapJar — Package production JAR' }
              ]
            },
            {
              id: 'isaac-health-trainer',
              name: 'Isaac Health Trainer (Lua Mod)',
              kind: 'lua-mod',
              targetGame: 'The Binding of Isaac: Repentance',
              buildFile: 'mods/isaac-health-trainer/metadata.xml',
              version: '1.0.4',
              tasks: [{ id: 'bundle', label: 'Bundle Workshop ZIP' }]
            }
          ]
        };
      case 'maker.gradle.build': {
        const jobId = String(parameters.jobId || crypto.randomUUID());
        const modId = String(parameters.modProjectId || 'pet-hotkeys-fabric');
        const isLua = modId === 'isaac-health-trainer';
        const steps = isLua
          ? [
              { pct: 25, task: 'Metadata', msg: 'Validating metadata.xml…' },
              { pct: 55, task: 'Validate Lua', msg: 'Checking main.lua syntax and API hooks…' },
              { pct: 85, task: 'Bundle ZIP', msg: 'Packaging Workshop archive…' },
              { pct: 100, task: 'Verify', msg: 'Mod archive verified and ready.' }
            ]
          : [
              { pct: 18, task: 'Configure', msg: 'Configuring Fabric Loom workspace…' },
              { pct: 42, task: 'Compile', msg: 'Compiling Java client classes…' },
              { pct: 68, task: 'Resources', msg: 'Processing fabric.mod.json and mixins…' },
              { pct: 88, task: 'Remap JAR', msg: 'Remapping intermediary symbols…' },
              { pct: 100, task: 'Bundle', msg: 'Production mod JAR built cleanly.' }
            ];
        steps.forEach((s, idx) => {
          emit('maker', 'maker.gradle.progress', {
            jobId,
            stepIndex: idx + 1,
            percent: s.pct,
            task: s.task,
            message: s.msg,
            elapsedMs: (idx + 1) * 420,
            status: s.pct === 100 ? 'completed' : 'running',
            logLine: `> Task :${s.task.toLowerCase().replace(/\s+/g, '')} — ${s.msg}`
          });
        });
        const fileName = `${modId}-build-manifest.json`;
        const artifact = registerArtifact(
          fileName,
          'application/json',
          JSON.stringify({ modProjectId: modId, task: parameters.task, builtAt: new Date().toISOString(), status: 'succeeded' }, null, 2)
        );
        return {
          cancelled: false,
          artifactPath: `mods/${modId}/build/libs/${fileName}`,
          ...artifact
        };
      }
      case 'maker.gradle.cancel':
        emit('maker', 'maker.gradle.progress', { jobId: parameters.jobId, status: 'cancelled', percent: 0, message: 'Gradle task cancelled.' });
        return { cancelled: true };
      case 'maker.build.settings':
        return state.buildSettings;
      case 'maker.build.saveSettings': {
        state.buildSettings = {
          outputPath: String(parameters.outputPath ?? state.buildSettings.outputPath),
          projectIds: Array.isArray(parameters.projectIds) ? parameters.projectIds.map(String) : state.buildSettings.projectIds,
          autoRebindOnGameUpdate: parameters.autoRebindOnGameUpdate !== false,
          helperPolicy: String(parameters.helperPolicy || 'auto-rebind'),
          selectedFileIds: (parameters.selectedFileIds || {}) as Record<string, string[]>
        };
        saveState();
        return state.buildSettings;
      }
      case 'maker.build.validate': {
        const ids = Array.isArray(parameters.projectIds) ? parameters.projectIds.map(String) : [];
        if (!ids.length) return ['Select at least one game project to include in the portable trainer.'];
        const errors: string[] = [];
        for (const id of ids) {
          const p = findProfile(id);
          if (!p) continue;
          for (const c of p.controls) {
            if (c.kind === 'Script' || c.kind === 'ScriptToggle') {
              const res = compileCSharpScript(c.script);
              if (!res.success) errors.push(`${p.displayName} → ${c.name}: ${res.diagnostics[0]?.message}`);
            }
          }
        }
        return errors;
      }
      case 'maker.build.create': {
        const jobId = String(parameters.jobId || crypto.randomUUID());
        const outputPath = String(parameters.outputPath || state.buildSettings.outputPath || 'C:\\Games\\Exports\\TrainerStudio-Portable.exe');
        const autoRebindOnGameUpdate = parameters.autoRebindOnGameUpdate !== false;
        const helperPolicy = String(parameters.helperPolicy || (autoRebindOnGameUpdate ? 'auto-rebind' : 'strict-pinned'));
        const stages = [
          { pct: 20, task: 'Validate', msg: 'Validating selected projects and scripts…' },
          { pct: 45, task: 'Auto-Rebind Manifest', msg: `Embedding symbolic helper anchors (${helperPolicy})…` },
          { pct: 70, task: 'Bundle Helpers', msg: 'Packaging helper DLLs and runtime assets…' },
          { pct: 90, task: 'Pack EXE', msg: `Writing portable trainer package to ${path.basename(outputPath)}…` },
          { pct: 100, task: 'Verify', msg: 'Portable trainer build verified.' }
        ];
        stages.forEach((s, idx) => {
          emit('maker', 'maker.build.progress', {
            jobId,
            stepIndex: idx + 1,
            percent: s.pct,
            task: s.task,
            message: s.msg,
            elapsedMs: (idx + 1) * 350,
            status: s.pct === 100 ? 'completed' : 'running',
            logLine: `[${s.task}] ${s.msg}`
          });
        });
        const buildId = crypto.randomUUID().slice(0, 12);
        return {
          buildId,
          exePath: outputPath,
          autoRebindOnGameUpdate,
          helperPolicy,
          symbolsDirectory: `${path.dirname(outputPath)}\\symbols-${buildId}`,
          diagnostics: []
        };
      }
      case 'maker.build.cancel':
        emit('maker', 'maker.build.progress', { jobId: parameters.jobId, status: 'cancelled', percent: 0, message: 'Portable build cancelled.' });
        return { cancelled: true };

      default:
        return { ok: true };
    }
  }

  return {
    subscribe(listener: (event: StudioEvent) => void) {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
    invokeLauncher,
    invokeMakerAsync,
    getProjectIcon(_projectId: string) {
      return null;
    },
    getPresetExecutables() {
      return state.profiles.map(p => ({
        displayName: p.displayName,
        executablePath: p.executablePath,
        engine: p.engine
      }));
    },
    getArtifact(id: string) {
      return artifacts.get(id) || null;
    }
  };
}
