import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';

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

export interface TrainerControlRecord {
  id: string;
  name: string;
  kind: 'Script' | 'ScriptToggle' | 'Action' | 'Toggle' | 'Value';
  valueKind: string;
  recipe: {
    kind: string;
    address: number;
    module: string;
    offset: number;
    pointerOffsets: number[];
    pattern: string;
    patternOffset: number;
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
  updateCompatibility: Record<string, unknown> | null;
}

export interface TrainerProjectRecord {
  id: string;
  gameKey: string;
  displayName: string;
  engine: string;
  executablePath: string;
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
  helpers: Array<{ id: string; name: string; engine: string }>;
  adapters: Array<{ id: string; name: string; transport: string }>;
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
    updateCompatibility: partial.updateCompatibility ?? null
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
        helperReference: 'unreal-reflection-cached',
        helperPolicy: 'auto-rebind'
      },
      helpers: [
        { id: 'ue5-gobjects-helper', name: 'UnrealReflection.Cached.dll', engine: 'Unreal Engine 5' },
        { id: 'ue5-camera-helper', name: 'PlayerCameraManager.Helper.dll', engine: 'Unreal Engine 5' }
      ],
      adapters: [
        { id: 'ue5-dx12-adapter', name: 'InternalMenu.DX12.Native', transport: 'named-pipe' }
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
        helperReference: 'unity-il2cpp-discovery',
        helperPolicy: 'auto-rebind'
      },
      helpers: [
        { id: 'unity-il2cpp-helper', name: 'Starlight.Il2CppInterop.dll', engine: 'Unity IL2CPP' }
      ],
      adapters: [
        { id: 'unity-dx11-adapter', name: 'InternalMenu.DX11.Native', transport: 'named-pipe' }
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
        helperReference: 'bethesda-plugin-catalog',
        helperPolicy: 'auto-rebind'
      },
      helpers: [
        { id: 'creation-catalog-helper', name: 'RealmArchive.Catalog.dll', engine: 'Creation Engine' }
      ],
      adapters: [],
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
        helperReference: 'native-cpp20-iteration-sdk',
        helperPolicy: 'auto-rebind'
      },
      helpers: [
        { id: 'native-exports-helper', name: 'CustomEngine.NativeExports.dll', engine: 'CryEngine / Native' }
      ],
      adapters: [
        { id: 'cpp20-pipe-adapter', name: 'trainer_adapter.cpp ($iterate/$batch)', transport: 'named-pipe' }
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

function buildPreviewFrameFromCode(
  code: string,
  cameraOverride?: { yawDeg?: number; pitchDeg?: number; fovDeg?: number },
  posNudge?: { dx?: number; dy?: number; dz?: number }
) {
  const yawDeg = Number.isFinite(cameraOverride?.yawDeg) ? Number(cameraOverride!.yawDeg) : 0;
  const pitchDeg = Number.isFinite(cameraOverride?.pitchDeg) ? Number(cameraOverride!.pitchDeg) : -4;
  const fovDeg = Number.isFinite(cameraOverride?.fovDeg) ? Number(cameraOverride!.fovDeg) : 90;
  const shiftX = Math.round(-yawDeg * 1.4);
  const shiftY = Math.round((pitchDeg + 4) * 1.6);
  const commands: Array<Record<string, unknown>> = [];

  const text = String(code || '');
  const hasAnyDraw = /\b(Draw|draw)\s*\./.test(text);

  if (!hasAnyDraw || /CornerBox|EspBox|draw\.esp/i.test(text)) {
    commands.push({
      kind: 'cornerBox',
      x: 246 + shiftX,
      y: 108 + shiftY,
      width: 78,
      height: 136,
      color: '#EF4444',
      thickness: 2,
      cornerLength: 16,
      outline: true
    });
  }
  if (!hasAnyDraw || /HealthBar|showHealth/i.test(text)) {
    commands.push({
      kind: 'healthBar',
      x: 236 + shiftX,
      y: 108 + shiftY,
      width: 6,
      height: 136,
      current: 82,
      max: 100,
      color: '#22C55E',
      background: '#0F172AC8'
    });
  }
  if (!hasAnyDraw || /Tracer|Line|showTracer/i.test(text)) {
    commands.push({
      kind: 'line',
      x: 320,
      y: 356,
      x2: 285 + shiftX,
      y2: 244 + shiftY,
      color: '#EF4444',
      thickness: 1.5,
      outline: true
    });
  }
  if (/Radar/i.test(text)) {
    commands.push({ kind: 'circle', x: 548, y: 86, radius: 56, color: '#38BDF8', thickness: 1.5, fill: false });
    commands.push({ kind: 'circle', x: 548, y: 86, radius: 3, color: '#22C55E', fill: true });
    commands.push({ kind: 'circle', x: 566, y: 64, radius: 4, color: '#EF4444', fill: true });
    commands.push({ kind: 'circle', x: 522, y: 100, radius: 4, color: '#F59E0B', fill: true });
  }
  if (/Polygon/i.test(text)) {
    commands.push({
      kind: 'polygon',
      points: [
        { x: 304 + shiftX, y: 196 + shiftY },
        { x: 336 + shiftX, y: 196 + shiftY },
        { x: 320 + shiftX, y: 168 + shiftY }
      ],
      color: '#38BDF8',
      thickness: 2,
      fill: false,
      outline: true
    });
  }
  if (!hasAnyDraw || /ProgressBar/i.test(text)) {
    const labelMatch = text.match(/ProgressBar\([^;\n]*,\s*"([^"#\n]+)"\s*\)/);
    commands.push({
      kind: 'progressBar',
      x: 16,
      y: 16,
      width: 176,
      height: 16,
      current: 74,
      max: 100,
      color: '#38BDF8',
      text: labelMatch ? labelMatch[1] : 'Stamina 74%',
      background: '#0F172AD0'
    });
  }
  if (!hasAnyDraw || /Crosshair/i.test(text)) {
    commands.push({
      kind: 'crosshair',
      x: 320,
      y: 180,
      radius: 10,
      gap: 4,
      color: '#22C55E',
      thickness: 1.5,
      outline: true
    });
  }
  if (!hasAnyDraw || /Label|Text|draw\.text/i.test(text)) {
    const labelMatch = text.match(/(?:Draw\.Label|Draw\.Text|draw\.text)\(\s*[^,\n]+,\s*[^,\n]+,\s*\$?"([^"\n]+)"/);
    commands.push({
      kind: 'text',
      x: 285 + shiftX,
      y: 86 + shiftY,
      text: labelMatch ? labelMatch[1] : 'Enemy_Boss_C · 12m · 82 HP',
      color: '#F8FAFC',
      fontSize: 11,
      align: 'center',
      background: '#0F172AD8'
    });
  }

  return {
    width: 640,
    height: 360,
    lifetimeMilliseconds: 1800,
    renderer: 'DirectX 11',
    camera: { yawDeg, pitchDeg, fovDeg },
    playerPos: {
      x: 120 + (Number(posNudge?.dx) || 0),
      y: 64 + (Number(posNudge?.dy) || 0),
      z: -40 + (Number(posNudge?.dz) || 0)
    },
    commands
  };
}

export function createSeededWorkspaceState(options?: { persistPath?: string | null }) {
  const persistPath = options?.persistPath ?? null;
  const listeners = new Set<(event: StudioEvent) => void>();
  const artifacts = new Map<string, StudioArtifact>();
  const drafts = new Map<string, Record<string, unknown>>();
  const activeControls = new Map<string, { controlId: string; active: boolean; revision: number }>();

  let state: WorkspaceStateSnapshot = {
    profiles: createDefaultProfiles(),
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
        state = {
          ...state,
          ...raw,
          profiles: raw.profiles.map(p => ({
            ...p,
            helpers: Array.isArray(p.helpers) ? p.helpers : [],
            adapters: Array.isArray(p.adapters) ? p.adapters : []
          }))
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

  let attachedTrainerId: string | null = null;
  let attachedProcess: RunningProcessInfo | null = null;
  let attachedSessionId: string | null = null;
  let scriptRevision = 0;
  let scriptGeneration = 1;
  let logSequence = 0;
  let overlayState = { visible: false, gameMenu: false, internalMenu: false, preferInternal: false };

  function currentStatus() {
    const attached = Boolean(attachedTrainerId && attachedProcess);
    return {
      trainerId: attachedTrainerId,
      projectId: attachedTrainerId,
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
          processes.find(p => p.executablePath.toLowerCase() === profile.executablePath.toLowerCase()) ||
          {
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
        emit('launcher', 'script.drawingStatus', {
          trainerId: profile.id,
          ...state.drawingMode
        });
        return currentStatus();
      }
      case 'detach': {
        attachedTrainerId = null;
        attachedProcess = null;
        attachedSessionId = null;
        activeControls.clear();
        emit('launcher', 'launcher.detached', { scriptRevision: ++scriptRevision, scriptGeneration });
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
        const profile = findProfile(id);
        const control = profile?.controls.find(c => c.id === controlId);
        if (!profile || !control) throw new Error('Control not found.');
        const rev = ++scriptRevision;
        const runId = crypto.randomUUID();
        if (control.kind === 'ScriptToggle' || control.kind === 'Toggle') {
          activeControls.set(control.id, { controlId: control.id, active: true, revision: rev });
          emit('launcher', 'launcher.controlState', {
            trainerId: profile.id,
            revision: rev,
            generation: scriptGeneration,
            state: { controlId: control.id, active: true, revision: rev }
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
        emit('launcher', 'launcher.scriptLog', {
          trainerId: profile.id,
          runId,
          sequence: ++logSequence,
          revision: rev,
          generation: scriptGeneration,
          level: 'info',
          message: `Executed "${control.name}" on ${profile.engine}.`
        });
        if (/\b(Draw|draw)\s*\./.test(control.script)) {
          emit('launcher', 'launcher.drawingFrame', {
            trainerId: profile.id,
            controlId: control.id,
            controlName: control.name,
            frame: buildPreviewFrameFromCode(control.script)
          });
        }
        return { ok: true, controlId: control.id, runId };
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
        return { ok: true, controlId };
      }
      case 'stopScript':
        return { stopped: true };
      case 'drawingMode': {
        const mode = String(payload.mode || payload.requestedMode || 'auto');
        state.drawingMode = {
          ...state.drawingMode,
          requestedMode: mode,
          activeMode: mode === 'window' ? 'overlay-window' : 'internal-dx11',
          status: mode === 'window' ? 'Transparent overlay window active.' : 'Internal renderer active (DX9/DX11/DX12/OpenGL).'
        };
        saveState();
        emit('launcher', 'script.drawingStatus', { trainerId: attachedTrainerId, ...state.drawingMode });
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
      case 'maker':
        return { ok: true, url: payload.id ? `/maker/?project=${encodeURIComponent(String(payload.id))}` : '/maker/' };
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

    switch (method) {
      case 'maker.library':
      case 'maker.reload':
        return { profiles: state.profiles };
      case 'maker.status':
        return currentStatus();
      case 'maker.processes':
        return processes;
      case 'maker.attach':
        return invokeLauncher('attach', {
          id: parameters.projectId,
          processId: parameters.processId
        });
      case 'maker.detach':
        return invokeLauncher('detach', {});
      case 'maker.launch':
        return invokeLauncher('launch', { id: parameters.projectId });
      case 'maker.stop':
        return { stopped: true };
      case 'maker.createProject': {
        const displayName = String(parameters.displayName || 'New Game Project').trim() || 'New Game Project';
        const executablePath = String(parameters.executablePath || `C:\\Games\\${displayName.replace(/\W+/g, '')}\\Game.exe`);
        const profile: TrainerProjectRecord = {
          id: crypto.randomUUID(),
          gameKey: 'native',
          displayName,
          engine: 'Auto-Detected Native / Managed',
          executablePath,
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
            anchorCount: 12,
            helperReference: 'auto-discovery',
            helperPolicy: 'auto-rebind'
          },
          helpers: [],
          adapters: [],
          controls: []
        };
        state.profiles.unshift(profile);
        saveState();
        return profile;
      }
      case 'maker.project.save': {
        const profile = findProfile(String(parameters.projectId || ''));
        if (!profile) throw new Error('Project not found.');
        if (typeof parameters.displayName === 'string' && parameters.displayName.trim()) {
          profile.displayName = parameters.displayName.trim();
        }
        if (typeof parameters.executablePath === 'string' && parameters.executablePath.trim()) {
          profile.executablePath = parameters.executablePath.trim();
        }
        if (typeof parameters.iconPath === 'string') {
          profile.iconPath = parameters.iconPath.trim();
        }
        saveState();
        return profile;
      }
      case 'maker.export.resilience': {
        const profile = findProfile(String(parameters.projectId || ''));
        if (!profile) throw new Error('Project not found.');
        if (typeof parameters.autoRebindOnGameUpdate === 'boolean') {
          profile.resilience.autoRebindOnGameUpdate = parameters.autoRebindOnGameUpdate;
        }
        if (typeof parameters.helperPolicy === 'string') {
          profile.resilience.helperPolicy = parameters.helperPolicy;
        }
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
        const profile = findProfile(String(parameters.projectId || ''));
        if (!profile) throw new Error('Project not found.');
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
      case 'maker.project.readiness': {
        const profile = findProfile(String(parameters.projectId || ''));
        if (!profile) throw new Error('Project not found.');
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
      case 'maker.project.restore': {
        const profile = findProfile(String(parameters.projectId || ''));
        if (profile) {
          profile.archived = false;
          saveState();
        }
        return profile;
      }
      case 'maker.control.save': {
        const profile = findProfile(String(parameters.projectId || ''));
        if (!profile) throw new Error('Project not found.');
        const incoming = (parameters.control || {}) as Partial<TrainerControlRecord>;
        const id = incoming.id || crypto.randomUUID();
        const saved = makeControl({
          ...incoming,
          id,
          name: incoming.name || 'Untitled control',
          script: incoming.script || ''
        });
        const idx = profile.controls.findIndex(c => c.id === id);
        if (idx >= 0) profile.controls[idx] = saved;
        else profile.controls.push(saved);
        saveState();
        return profile;
      }
      case 'maker.control.delete': {
        const profile = findProfile(String(parameters.projectId || ''));
        if (!profile) throw new Error('Project not found.');
        profile.controls = profile.controls.filter(c => c.id !== String(parameters.controlId || ''));
        saveState();
        return profile;
      }
      case 'maker.control.move': {
        const profile = findProfile(String(parameters.projectId || ''));
        if (!profile) throw new Error('Project not found.');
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
        return invokeLauncher('activate', {
          id: parameters.projectId,
          controlId: parameters.controlId
        });
      case 'maker.control.disable':
        return invokeLauncher('disable', {
          id: parameters.projectId,
          controlId: parameters.controlId
        });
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
      case 'maker.draft.list':
        return [];
      case 'maker.inputs.preview':
        return { valid: true, parameters: parameters.parameters || [], diagnostics: [] };
      case 'maker.drawing.preview': {
        const code = String(parameters.code || '');
        const cameraOverride = parameters.cameraOverride as { yawDeg?: number; pitchDeg?: number; fovDeg?: number } | undefined;
        const posNudge = parameters.posNudge as { dx?: number; dy?: number; dz?: number } | undefined;
        return {
          drawingFrame: buildPreviewFrameFromCode(code, cameraOverride, posNudge)
        };
      }
      case 'maker.script.format':
        return { code: String(parameters.code || '') };
      case 'maker.complete':
        return {
          items: [
            { label: 'IteratePages', kind: 'Method', detail: 'IterationResult<T> IteratePages<T>(startOffset, pageSize, fetchPage)', insertText: 'IteratePages(0, 64, (offset, limit) => )' },
            { label: 'Collect', kind: 'Method', detail: 'IterationResult<T> Collect<T>(IEnumerable<T> source)', insertText: 'Collect()' },
            { label: 'ForEach', kind: 'Method', detail: 'IterationResult<T> ForEach<T>(source, action)', insertText: 'ForEach(, item => { })' },
            { label: 'Draw.CornerBox', kind: 'Method', detail: 'Draw corner-bracket ESP box', insertText: 'Draw.CornerBox(246, 108, 78, 136, "#EF4444", 2f, 16f, true);' },
            { label: 'Draw.HealthBar', kind: 'Method', detail: 'Draw vertical/horizontal health bar', insertText: 'Draw.HealthBar(236, 108, 6, 136, 80f, 100f, "#22C55E");' },
            { label: 'Draw.ProgressBar', kind: 'Method', detail: 'Draw labeled HUD progress bar', insertText: 'Draw.ProgressBar(16, 16, 176, 16, 75f, 100f, "#38BDF8", "Stamina 75%");' },
            { label: 'Draw.CenterCrosshair', kind: 'Method', detail: 'Draw center-screen crosshair', insertText: 'Draw.CenterCrosshair(10f, 4f, "#22C55E", 1.5f);' }
          ]
        };
      case 'maker.signatureHelp':
        return null;
      case 'maker.helper.current':
        return null;
      case 'maker.publish': {
        const profile = findProfile(String(parameters.projectId || ''));
        if (!profile) throw new Error('Project not found.');
        profile.published = true;
        profile.publishedAt = new Date().toISOString();
        saveState();
        return { message: `Published ${profile.displayName} (${profile.controls.length} controls) to Trainer Launcher.` };
      }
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
