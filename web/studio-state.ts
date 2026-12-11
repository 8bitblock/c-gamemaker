import crypto from 'node:crypto';
import path from 'node:path';
import {
  deterministicSha256,
  deterministicUuid,
  loadSeedCatalogProfiles,
  type ProjectFileEntry,
  type StudioControl,
  type StudioHelperInfo,
  type StudioProjectProfile
} from './catalog-loader.ts';
import {
  compileCSharpScript,
  completeCSharpScript,
  createInitialGameSimulationState,
  parseCSharpInputDeclarations,
  signatureHelpCSharpScript,
  simulateCSharpScriptExecution,
  type GameRuntimeSimulationState
} from './csharp-script-tools.ts';
import {
  MODULE_TEMPLATES,
  discoverMembersFromProjectScripts,
  generateCustomHelperControl,
  generateCustomHelperSource,
  generateHelperForProfile,
  generateHelperSourcePreview,
  generateModuleFromMember,
  generateModuleFromTemplate,
  generateVisualActionControl,
  inferMethodDetails,
  type CustomHelperDefinition,
  type HelperGenerationOptions,
  type ModuleCreationRequest,
  type VisualActionInput
} from './authoring-codegen.ts';
import { formatTrainerScript } from './script-dsl.ts';
import {
  createResilientExportManifest,
  rebindExportedHelperForGameUpdate,
  type GameUpdateRebindReport,
  type HelperUpdatePolicy,
  type ResilientExportManifest
} from './update-resilience.ts';
import {
  buildGradleStagePlan,
  buildPortableExeStagePlan,
  discoverWorkspaceModProjects,
  estimateRemainingMs,
  type BuildProgressPayload
} from './build-pipeline.ts';
import {
  buildUpdateProofExportDocument,
  loadPersistedWorkspace,
  mergePersistedWithSeedProfiles,
  sanitizeDownloadFilename,
  savePersistedWorkspace,
  type DownloadableArtifact
} from './workspace-persistence.ts';

export type StudioChannel = 'launcher' | 'maker';

export interface StudioBridgeEvent {
  eventId: number;
  channel: StudioChannel;
  name: string;
  data: unknown;
}

export interface RunningGameProcess {
  processId: number;
  name: string;
  executablePath: string;
  architecture: 'x64' | 'x86';
  startTimeUtcTicks: string;
  managedHustle: boolean;
}

export interface LauncherControlState {
  controlId: string;
  enabled: boolean;
  stateKnown: boolean;
  busy: boolean;
  value: string | null;
  appliedAt: string | null;
  error: string | null;
  revision: number;
}

export interface LauncherScriptRunRecord {
  runId: string;
  trainerId: string;
  controlId: string;
  controlName: string;
  toggleEnabled?: boolean;
  startedAt: string;
  revision: number;
  generation: number;
  status: {
    running: boolean;
    state: 'starting' | 'running' | 'completed' | 'failed' | 'timedOut' | 'stopped';
    error: string | null;
  };
}

export interface LauncherScriptLogRecord {
  trainerId: string;
  controlId: string;
  controlName: string;
  runId: string;
  sequence: number;
  message: string;
  timestamp: string;
  revision: number;
  generation: number;
}

export interface LauncherScriptObservationRecord {
  trainerId: string;
  controlId: string;
  controlName: string;
  runId: string;
  key: string;
  label: string;
  value: string;
  subject: string;
  timestamp: string;
  revision: number;
  generation: number;
}

interface LauncherAttachmentSession {
  trainerId: string;
  processId: number;
  sessionId: string;
  startTimeUtcTicks: string;
  architecture: 'x64' | 'x86';
  drawingMode: 'auto' | 'internal' | 'desktop';
  internalRenderer: string;
  generation: number;
  revision: number;
  logSequence: number;
  controls: Map<string, LauncherControlState>;
  latestRun: LauncherScriptRunRecord | null;
  logs: LauncherScriptLogRecord[];
  observations: Map<string, LauncherScriptObservationRecord>;
}

interface MakerAttachmentSession {
  projectId: string;
  processId: number;
  sessionId: string;
  startTimeUtcTicks: string;
  architecture: 'x64' | 'x86';
  drawingMode: 'auto' | 'internal' | 'desktop';
  internalRenderer: string;
}

function randomUuid(): string {
  return crypto.randomUUID();
}

function nowUtcTicks(): string {
  // .NET DateTime.UtcNow.Ticks (100-ns intervals since 0001-01-01)
  const unixEpochTicks = 621355968000000000n;
  return (unixEpochTicks + BigInt(Date.now()) * 10000n).toString();
}

function normalizeWinPath(p: string): string {
  return String(p || '').replaceAll('/', '\\').trim().toLowerCase();
}

export class StudioWorkspaceState {
  private profiles: StudioProjectProfile[];
  private runningProcesses = new Map<number, RunningGameProcess>();
  private nextPid = 14200;
  private nextEventId = 1;
  private launcherGenerationCounter = 0;

  private launcherSession: LauncherAttachmentSession | null = null;
  private makerSession: MakerAttachmentSession | null = null;

  private overlayPreferences = {
    appearance: 'glass',
    lockToGame: false,
    menuSize: 'wide',
    revision: 1
  };

  private overlayState = {
    trainerId: null as string | null,
    visible: false,
    gameMenu: false,
    internalMenu: false
  };

  private overlayShortcuts = new Map<string, { hotkey: string; defaultHotkey: string; customHotkey: boolean }>();
  private controlDrafts = new Map<string, unknown>();
  private draftSnapshots = new Map<string, Array<{ id: string; name: string; savedAt: string; draft: unknown }>>();
  private libraryBackups = new Map<string, StudioProjectProfile[]>();
  private helperRuntimesInstalled = new Set<string>();
  private gameSimStates = new Map<string, GameRuntimeSimulationState>();
  private completionDetails = new Map<string, string>();
  private personalTemplates: Array<{ id: string; name: string; definition: VisualActionInput['definition']; parameters: StudioControl['parameters']; timeoutSeconds: number }> = [];
  private unityPrepared = new Set<string>();
  private debugSettings = new Map<string, { backend: string; monoEndpoint: string }>();

  private portableBuildSettings: {
    outputPath: string;
    projectIds: string[];
    selectedFileIds: Record<string, string[]>;
    autoRebindOnGameUpdate: boolean;
    helperPolicy: HelperUpdatePolicy;
  };

  private exportManifests = new Map<string, ResilientExportManifest>();
  private lastRebindReports = new Map<string, GameUpdateRebindReport>();
  private activeBuildCancels = new Map<string, { cancelled: boolean }>();
  private downloadableArtifacts = new Map<string, DownloadableArtifact>();
  private persistPath: string | null = null;

  private subscribers = new Set<(event: StudioBridgeEvent) => void>();

  constructor(initialProfiles?: StudioProjectProfile[], options?: { persistPath?: string | null }) {
    this.persistPath = options?.persistPath || null;
    const seedProfiles = initialProfiles ? structuredClone(initialProfiles) : loadSeedCatalogProfiles();
    const persisted = this.persistPath ? loadPersistedWorkspace(this.persistPath) : null;

    this.profiles = persisted
      ? mergePersistedWithSeedProfiles(seedProfiles, persisted.profiles)
      : seedProfiles;

    for (const profile of this.profiles) {
      this.gameSimStates.set(profile.id, createInitialGameSimulationState());
      const savedManifest = persisted?.exportManifests?.[profile.id];
      this.exportManifests.set(
        profile.id,
        savedManifest || createResilientExportManifest(profile, { policy: 'auto-rebind', autoRebindOnGameUpdate: true })
      );
    }

    if (persisted?.overlayPreferences) {
      this.overlayPreferences = { ...this.overlayPreferences, ...persisted.overlayPreferences };
    }
    if (persisted?.overlayShortcuts) {
      for (const [k, v] of Object.entries(persisted.overlayShortcuts)) {
        this.overlayShortcuts.set(k, v);
      }
    }

    this.portableBuildSettings = persisted?.portableBuildSettings
      ? { ...persisted.portableBuildSettings }
      : {
          outputPath: 'C:\\TrainerStudio\\Builds\\My Trainers.exe',
          projectIds: this.profiles.slice(0, 2).map(p => p.id),
          selectedFileIds: Object.fromEntries(
            this.profiles.map(p => [p.id, p.files.filter(f => f.includeInNextBuild && !f.builderOnly).map(f => f.id)])
          ),
          autoRebindOnGameUpdate: true,
          helperPolicy: 'auto-rebind'
        };
  }

  public getArtifact(id: string): DownloadableArtifact | null {
    return this.downloadableArtifacts.get(id) || null;
  }

  private registerArtifact(fileName: string, content: string, contentType = 'application/json; charset=utf-8'): DownloadableArtifact {
    const id = randomUuid();
    const cleanName = sanitizeDownloadFilename(fileName);
    const artifact: DownloadableArtifact = {
      id,
      fileName: cleanName,
      contentType,
      content,
      sizeBytes: Buffer.byteLength(content, 'utf8'),
      createdAt: new Date().toISOString()
    };
    this.downloadableArtifacts.set(id, artifact);
    if (this.downloadableArtifacts.size > 40) {
      const oldest = this.downloadableArtifacts.keys().next().value;
      if (oldest) this.downloadableArtifacts.delete(oldest);
    }
    return artifact;
  }

  private persistIfEnabled(): void {
    if (!this.persistPath) return;
    try {
      // Omit bulky base64 icons on disk (re-hydrated from seed catalog on load) to keep saves fast & tiny
      const compactProfiles = this.profiles.map(p => ({ ...p, iconDataUrl: '' }));
      savePersistedWorkspace(this.persistPath, {
        schemaVersion: 1,
        savedAt: new Date().toISOString(),
        profiles: compactProfiles,
        exportManifests: Object.fromEntries(this.exportManifests.entries()),
        overlayPreferences: { ...this.overlayPreferences },
        overlayShortcuts: Object.fromEntries(this.overlayShortcuts.entries()),
        portableBuildSettings: { ...this.portableBuildSettings }
      });
    } catch {
      // Non-fatal if container storage is read-only
    }
  }

  public subscribe(listener: (event: StudioBridgeEvent) => void): () => void {
    this.subscribers.add(listener);
    return () => {
      this.subscribers.delete(listener);
    };
  }

  private emit(channel: StudioChannel, name: string, data: unknown, collector?: StudioBridgeEvent[]): StudioBridgeEvent {
    const evt: StudioBridgeEvent = {
      eventId: this.nextEventId++,
      channel,
      name,
      data
    };
    collector?.push(evt);
    for (const sub of this.subscribers) {
      try {
        sub(evt);
      } catch {
        // Ignore disconnected subscriber errors
      }
    }
    return evt;
  }

  private getProfileOrThrow(id: string | undefined | null): StudioProjectProfile {
    const found = this.profiles.find(p => p.id === id);
    if (!found) {
      throw new Error('Project was not found in the workspace library.');
    }
    return found;
  }

  private getGameState(projectId: string): GameRuntimeSimulationState {
    let state = this.gameSimStates.get(projectId);
    if (!state) {
      state = createInitialGameSimulationState();
      this.gameSimStates.set(projectId, state);
    }
    return state;
  }

  private matchingProcessesForProfile(profile: StudioProjectProfile): RunningGameProcess[] {
    const target = normalizeWinPath(profile.executablePath);
    return [...this.runningProcesses.values()].filter(proc => normalizeWinPath(proc.executablePath) === target);
  }

  private spawnSimulatedProcess(profile: StudioProjectProfile, managedHustle = false): RunningGameProcess {
    const existing = this.matchingProcessesForProfile(profile);
    if (existing.length > 0 && !managedHustle) {
      return existing[0];
    }
    const pid = this.nextPid;
    this.nextPid += 48;
    const exeName = path.win32.basename(profile.executablePath);
    const proc: RunningGameProcess = {
      processId: pid,
      name: exeName.replace(/\.exe$/i, ''),
      executablePath: profile.executablePath,
      architecture: profile.architecture,
      startTimeUtcTicks: nowUtcTicks(),
      managedHustle
    };
    this.runningProcesses.set(pid, proc);
    return proc;
  }

  private serializeMakerProfile(profile: StudioProjectProfile) {
    return {
      id: profile.id,
      displayName: profile.displayName,
      executablePath: profile.executablePath,
      launchExecutablePath: profile.launchExecutablePath,
      launchArguments: profile.launchArguments,
      workingDirectory: profile.workingDirectory,
      sourceRoot: profile.sourceRoot,
      backend: this.debugSettings.get(profile.id)?.backend || 'Auto',
      monoEndpoint: this.debugSettings.get(profile.id)?.monoEndpoint || '127.0.0.1:10000',
      iconPath: profile.iconPath,
      archived: profile.archived,
      published: profile.published,
      publishedAt: profile.publishedAt,
      acceptedBuildSha256: profile.acceptedBuildSha256,
      controls: structuredClone(profile.controls),
      helpers: structuredClone(profile.helpers),
      adapters: structuredClone(profile.adapters),
      files: profile.files.map(f => ({
        id: f.id,
        relativePath: f.relativePath,
        size: f.size,
        includeInNextBuild: f.includeInNextBuild,
        builderOnly: f.builderOnly,
        referenceAliases: f.referenceAliases || [],
        updatedAt: f.updatedAt
      }))
    };
  }

  public getProjectIcon(projectId: string): string | null {
    const profile = this.profiles.find(p => p.id === projectId);
    return profile?.iconDataUrl || null;
  }

  public getPresetExecutables(): Array<{ name: string; executablePath: string; runtime: string }> {
    return this.profiles.map(p => ({
      name: p.displayName,
      executablePath: p.executablePath,
      runtime: p.runtimeLabel
    }));
  }

  // ==================== LAUNCHER RPC ====================

  public invokeLauncher(method: string, payload: Record<string, unknown> = {}): { result: unknown; events: StudioBridgeEvent[] } {
    const events: StudioBridgeEvent[] = [];
    const result = this.handleLauncherCore(method, payload, events);
    return { result, events };
  }

  private handleLauncherCore(method: string, payload: Record<string, unknown>, events: StudioBridgeEvent[]): unknown {
    switch (method) {
      case 'library': {
        const trainers = this.profiles
          .filter(p => !p.archived)
          .map(p => ({
            id: p.id,
            name: p.displayName,
            icon: p.iconDataUrl,
            controlCount: p.published ? p.publishedControls.length : 0,
            published: p.published,
            publishedAt: p.publishedAt,
            executablePath: p.executablePath,
            running: this.matchingProcessesForProfile(p)
          }));
        return { trainers, portable: false, warnings: [] };
      }

      case 'open': {
        const id = String(payload.id || '');
        const profile = this.getProfileOrThrow(id);
        const matches = this.matchingProcessesForProfile(profile);
        const controls = profile.published ? structuredClone(profile.publishedControls) : [];
        const shortcut = this.overlayShortcuts.get(id) || {
          hotkey: 'Control+Shift+Space',
          defaultHotkey: 'Control+Shift+Space',
          customHotkey: false
        };
        let manifest = this.exportManifests.get(profile.id);
        let autoRebound = false;
        let rebindSummary: string | null = null;
        if (profile.acceptedBuildSha256 !== profile.currentBuildSha256 && manifest?.autoRebindOnGameUpdate) {
          const rebound = rebindExportedHelperForGameUpdate(manifest, profile.currentBuildSha256);
          manifest = rebound.updatedManifest;
          this.exportManifests.set(profile.id, manifest);
          this.lastRebindReports.set(profile.id, rebound.report);
          autoRebound = true;
          rebindSummary = rebound.report.summary;
        }
        return {
          id: profile.id,
          name: profile.displayName,
          icon: profile.iconDataUrl,
          published: profile.published,
          publishedAt: profile.publishedAt,
          executablePath: profile.executablePath,
          matches,
          buildMatches: profile.acceptedBuildSha256 === profile.currentBuildSha256 || autoRebound,
          autoRebound,
          rebindSummary,
          resilience: manifest ? {
            autoRebindOnGameUpdate: manifest.autoRebindOnGameUpdate,
            helperPolicy: manifest.helperPolicy,
            helperReference: manifest.helperReference,
            anchorCount: manifest.anchors.length,
            autoReboundCount: manifest.autoReboundCount
          } : null,
          canAttachAfterUpdate: true,
          canLocateGame: false,
          usesHustleSession: profile.usesHustleSession,
          compatibleControlIds: controls.map(c => c.id),
          bindings: controls.map(c => ({ controlId: c.id, success: true, elapsedMilliseconds: 8 })),
          controls,
          overlayShortcut: shortcut
        };
      }

      case 'launch': {
        const id = String(payload.id || '');
        const profile = this.getProfileOrThrow(id);
        const proc = this.spawnSimulatedProcess(profile, profile.usesHustleSession);
        return {
          launched: true,
          processId: proc.processId,
          executablePath: proc.executablePath
        };
      }

      case 'hustleSession': {
        const id = String(payload.id || '');
        const profile = this.getProfileOrThrow(id);
        const matches = this.matchingProcessesForProfile(profile);
        if (matches.length === 0) {
          return { state: 'stopped', message: 'YOMI Hustle is not running yet. Click Launch HUSTLE and attach.' };
        }
        if (matches.length > 1) {
          return { state: 'multiple', message: 'Leave one YOMI Hustle process running, then check again.' };
        }
        const proc = matches[0];
        return {
          state: proc.managedHustle ? 'ready' : 'unmanaged',
          processId: proc.processId,
          startTimeUtcTicks: proc.startTimeUtcTicks,
          message: proc.managedHustle
            ? `Managed YOMI Hustle session ready (PID ${proc.processId}).`
            : `PID ${proc.processId} was started without the trainer companion.`
        };
      }

      case 'startHustleSession': {
        const id = String(payload.id || '');
        const profile = this.getProfileOrThrow(id);
        if (payload.closeExisting && typeof payload.processId === 'number') {
          this.runningProcesses.delete(payload.processId);
        }
        for (const m of this.matchingProcessesForProfile(profile)) {
          this.runningProcesses.delete(m.processId);
        }
        const proc = this.spawnSimulatedProcess(profile, true);
        return {
          state: 'ready',
          processId: proc.processId,
          startTimeUtcTicks: proc.startTimeUtcTicks,
          message: `Managed YOMI Hustle session ready (PID ${proc.processId}).`
        };
      }

      case 'locateGame': {
        const id = String(payload.id || '');
        const profile = this.getProfileOrThrow(id);
        return profile.executablePath;
      }

      case 'attach': {
        const id = String(payload.id || '');
        const profile = this.getProfileOrThrow(id);
        const matches = this.matchingProcessesForProfile(profile);
        const requestedPid = Number(payload.processId);
        const proc = matches.find(m => m.processId === requestedPid) || matches[0];
        if (!proc) {
          throw new Error('Launch the game first, then attach its trainer.');
        }

        const generation = ++this.launcherGenerationCounter;
        const controlsMap = new Map<string, LauncherControlState>();
        for (const c of profile.publishedControls) {
          controlsMap.set(c.id, {
            controlId: c.id,
            enabled: false,
            stateKnown: c.kind !== 'ScriptToggle',
            busy: false,
            value: c.kind === 'Slider' ? c.value : null,
            appliedAt: null,
            error: null,
            revision: 1
          });
        }

        this.launcherSession = {
          trainerId: profile.id,
          processId: proc.processId,
          sessionId: randomUuid(),
          startTimeUtcTicks: proc.startTimeUtcTicks,
          architecture: proc.architecture,
          drawingMode: 'auto',
          internalRenderer: 'auto',
          generation,
          revision: 1,
          logSequence: 0,
          controls: controlsMap,
          latestRun: null,
          logs: [],
          observations: new Map()
        };

        return this.buildLauncherStatus();
      }

      case 'detach': {
        const prev = this.launcherSession;
        this.launcherSession = null;
        this.overlayState.visible = false;
        if (prev) {
          this.emit('launcher', 'launcher.detached', {
            trainerId: prev.trainerId,
            scriptRevision: prev.revision + 1,
            scriptGeneration: prev.generation
          }, events);
          this.emit('launcher', 'launcher.overlay', {
            visible: false,
            gameMenu: false,
            internalMenu: false
          }, events);
        }
        return {};
      }

      case 'status': {
        return this.buildLauncherStatus();
      }

      case 'activate': {
        const id = String(payload.id || '');
        const controlId = String(payload.controlId || '');
        const profile = this.getProfileOrThrow(id);
        if (!this.launcherSession || this.launcherSession.trainerId !== id) {
          throw new Error('Attach the trainer before activating controls.');
        }
        const control = profile.publishedControls.find(c => c.id === controlId);
        if (!control) {
          throw new Error('Control was not found in the published trainer snapshot.');
        }

        const session = this.launcherSession;
        const inputs = (payload.inputs && typeof payload.inputs === 'object' ? payload.inputs : {}) as Record<string, string>;
        const toggleEnabled = control.kind === 'ScriptToggle' ? Boolean(payload.enabled ?? true) : undefined;

        if (control.kind === 'Script' || control.kind === 'ScriptToggle') {
          const codeToRun = control.kind === 'ScriptToggle' && toggleEnabled === false
            ? control.disableScript
            : control.script;
          const runId = randomUuid();
          const startedAt = new Date().toISOString();

          const simResult = simulateCSharpScriptExecution({
            gameKey: profile.gameKey,
            projectName: profile.displayName,
            controlSlug: control.slug,
            controlName: control.name,
            code: codeToRun,
            parameters: control.parameters || [],
            inputs,
            gameState: this.getGameState(profile.id),
            toggleEnabled,
            offline: false
          });

          for (const msg of simResult.logs) {
            const rev = ++session.revision;
            const logEntry: LauncherScriptLogRecord = {
              trainerId: profile.id,
              controlId: control.id,
              controlName: control.name,
              runId,
              sequence: ++session.logSequence,
              message: msg,
              timestamp: startedAt,
              revision: rev,
              generation: session.generation
            };
            session.logs.push(logEntry);
            if (session.logs.length > 200) session.logs.shift();
            this.emit('launcher', 'launcher.scriptLog', logEntry, events);
          }

          for (const obs of simResult.observations) {
            const rev = ++session.revision;
            const obsEntry: LauncherScriptObservationRecord = {
              trainerId: profile.id,
              controlId: control.id,
              controlName: control.name,
              runId,
              key: obs.key,
              label: obs.label,
              value: obs.value,
              subject: obs.subject,
              timestamp: startedAt,
              revision: rev,
              generation: session.generation
            };
            session.observations.set(obs.key, obsEntry);
            this.emit('launcher', 'launcher.scriptObservation', obsEntry, events);
          }

          const completedRev = ++session.revision;
          const completedRun: LauncherScriptRunRecord = {
            runId,
            trainerId: profile.id,
            controlId: control.id,
            controlName: control.name,
            ...(typeof toggleEnabled === 'boolean' ? { toggleEnabled } : {}),
            startedAt,
            revision: completedRev,
            generation: session.generation,
            status: {
              running: false,
              state: 'completed',
              error: null
            }
          };
          session.latestRun = completedRun;
          this.emit('launcher', 'launcher.scriptRun', completedRun, events);

          if (control.kind === 'ScriptToggle') {
            const stateRev = ++session.revision;
            const nextState: LauncherControlState = {
              controlId: control.id,
              enabled: Boolean(toggleEnabled),
              stateKnown: true,
              busy: false,
              value: toggleEnabled ? 'On' : 'Off',
              appliedAt: startedAt,
              error: null,
              revision: stateRev
            };
            session.controls.set(control.id, nextState);
            this.emit('launcher', 'launcher.controlState', {
              trainerId: profile.id,
              controlId: control.id,
              runId,
              revision: stateRev,
              generation: session.generation,
              state: nextState
            }, events);
          }

          if (simResult.drawingFrame) {
            this.emit('launcher', 'launcher.drawingFrame', {
              trainerId: profile.id,
              controlId: control.id,
              controlName: control.name,
              frame: simResult.drawingFrame
            }, events);
          }

          return { success: true, runId, drawingFrame: simResult.drawingFrame || null };
        }

        // Legacy recipe control (Toggle, Watch, Slider, Button)
        const stateRev = ++session.revision;
        const nextVal = payload.value !== undefined ? String(payload.value) : control.value;
        const nextState: LauncherControlState = {
          controlId: control.id,
          enabled: control.kind === 'Toggle' || control.kind === 'Watch',
          stateKnown: true,
          busy: false,
          value: nextVal,
          appliedAt: new Date().toISOString(),
          error: null,
          revision: stateRev
        };
        session.controls.set(control.id, nextState);
        this.emit('launcher', 'control.state', nextState, events);
        return nextState;
      }

      case 'disable': {
        const id = String(payload.id || '');
        const controlId = String(payload.controlId || '');
        if (!this.launcherSession || this.launcherSession.trainerId !== id) {
          return {};
        }
        const session = this.launcherSession;
        const prev = session.controls.get(controlId);
        const stateRev = ++session.revision;
        const nextState: LauncherControlState = {
          controlId,
          enabled: false,
          stateKnown: true,
          busy: false,
          value: prev?.value ?? null,
          appliedAt: new Date().toISOString(),
          error: null,
          revision: stateRev
        };
        session.controls.set(controlId, nextState);
        this.emit('launcher', 'control.state', nextState, events);
        return nextState;
      }

      case 'stopScript': {
        if (this.launcherSession?.latestRun?.status.running) {
          const session = this.launcherSession;
          const stopped: LauncherScriptRunRecord = {
            ...session.latestRun!,
            revision: ++session.revision,
            status: { running: false, state: 'stopped', error: null }
          };
          session.latestRun = stopped;
          this.emit('launcher', 'launcher.scriptRun', stopped, events);
        }
        return { stopped: true };
      }

      case 'drawingMode': {
        if (!this.launcherSession) {
          return { mode: 'auto', renderer: 'auto', backend: 'idle', message: '' };
        }
        if (typeof payload.mode === 'string' && ['auto', 'internal', 'desktop'].includes(payload.mode)) {
          this.launcherSession.drawingMode = payload.mode as 'auto' | 'internal' | 'desktop';
        }
        if (typeof payload.renderer === 'string') {
          this.launcherSession.internalRenderer = payload.renderer;
        }
        const status = {
          sessionId: this.launcherSession.sessionId,
          processId: this.launcherSession.processId,
          mode: this.launcherSession.drawingMode,
          renderer: this.launcherSession.internalRenderer,
          backend: this.launcherSession.drawingMode === 'internal' ? 'internal' : 'desktop',
          message: this.launcherSession.drawingMode === 'internal'
            ? `In-game renderer ready (${this.launcherSession.internalRenderer === 'auto' ? 'DirectX 11 auto-detected' : this.launcherSession.internalRenderer}).`
            : 'Desktop overlay drawing ready.'
        };
        this.emit('launcher', 'script.drawingStatus', status, events);
        return status;
      }

      case 'reconnect': {
        return { connected: true };
      }

      case 'maker': {
        const id = payload.id ? String(payload.id) : null;
        return { navigateTo: id ? `/maker/?project=${encodeURIComponent(id)}` : '/maker/' };
      }

      case 'keybind': {
        const id = String(payload.id || '');
        const controlId = String(payload.controlId || '');
        const key = payload.key === null ? null : String(payload.key ?? '');
        const profile = this.getProfileOrThrow(id);
        for (const list of [profile.controls, profile.publishedControls]) {
          const ctrl = list.find(c => c.id === controlId);
          if (ctrl) {
            if (key === null) {
              ctrl.hotkey = ctrl.defaultHotkey;
              ctrl.customHotkey = false;
            } else {
              ctrl.hotkey = key;
              ctrl.customHotkey = key !== ctrl.defaultHotkey;
            }
          }
        }
        const controls = profile.publishedControls.map(c => ({
          id: c.id,
          hotkey: c.hotkey,
          defaultHotkey: c.defaultHotkey,
          customHotkey: c.customHotkey
        }));
        this.emit('launcher', 'launcher.keybindings', { trainerId: id, controls }, events);
        this.persistIfEnabled();
        return { trainerId: id, controls };
      }

      case 'overlayShortcut': {
        const id = String(payload.id || '');
        const defaultHotkey = 'Control+Shift+Space';
        const key = payload.key === null ? defaultHotkey : String(payload.key ?? '');
        const updated = {
          hotkey: key,
          defaultHotkey,
          customHotkey: key !== defaultHotkey
        };
        if (id) this.overlayShortcuts.set(id, updated);
        this.emit('launcher', 'launcher.overlayShortcut', updated, events);
        return updated;
      }

      case 'overlayPreferences': {
        return { ...this.overlayPreferences };
      }

      case 'setOverlayPreferences': {
        if (typeof payload.appearance === 'string') {
          this.overlayPreferences.appearance = payload.appearance;
        }
        if (typeof payload.lockToGame === 'boolean') {
          this.overlayPreferences.lockToGame = payload.lockToGame;
        }
        if (typeof payload.menuSize === 'string') {
          this.overlayPreferences.menuSize = payload.menuSize;
        }
        this.overlayPreferences.revision += 1;
        const snapshot = { ...this.overlayPreferences };
        this.emit('launcher', 'launcher.overlayPreferences', snapshot, events);
        this.persistIfEnabled();
        return snapshot;
      }

      case 'overlayMotionDone':
      case 'keybindEditing': {
        return { ok: true };
      }

      case 'overlay': {
        const id = payload.id ? String(payload.id) : this.launcherSession?.trainerId || null;
        const visible = Boolean(payload.visible);
        const gameMenu = Boolean(payload.gameMenu);
        const internalMenu = Boolean(payload.internalMenu);
        this.overlayState = { trainerId: id, visible, gameMenu, internalMenu };
        const state = {
          trainerId: id,
          visible,
          gameMenu,
          internalMenu,
          preferInternal: internalMenu
        };
        this.emit('launcher', 'launcher.overlay', state, events);
        if (internalMenu && visible && id) {
          this.emit('launcher', 'launcher.internalMenuStatus', {
            trainerId: id,
            message: 'Internal menu active in attached DirectX 11 viewport.'
          }, events);
        }
        return state;
      }

      case 'showMain': {
        this.overlayState.visible = false;
        this.emit('launcher', 'launcher.overlay', {
          visible: false,
          gameMenu: false,
          internalMenu: false
        }, events);
        return { navigateTo: '/' };
      }

      case 'image': {
        return null;
      }

      default:
        return {};
    }
  }

  private buildLauncherStatus() {
    if (!this.launcherSession) return {};
    const s = this.launcherSession;
    const profile = this.profiles.find(p => p.id === s.trainerId);
    return {
      trainerId: s.trainerId,
      memory: {
        attached: true,
        processId: s.processId,
        sessionId: s.sessionId,
        startTimeUtcTicks: s.startTimeUtcTicks,
        architecture: s.architecture,
        writesPaused: false
      },
      controls: [...s.controls.values()],
      bindings: (profile?.publishedControls || []).map(c => ({
        controlId: c.id,
        success: true,
        elapsedMilliseconds: 8
      })),
      scriptRevision: s.revision,
      scriptGeneration: s.generation,
      scriptRun: s.latestRun,
      scriptLogs: [...s.logs],
      scriptObservations: [...s.observations.values()]
    };
  }

  // ==================== MAKER RPC ====================

  private static readonly PERSISTENT_MAKER_METHODS = new Set([
    'maker.createProject',
    'maker.project.save',
    'maker.project.duplicate',
    'maker.project.archive',
    'maker.project.restore',
    'maker.project.import',
    'maker.project.restoreBackup',
    'maker.acceptBuild',
    'maker.publish',
    'maker.project.unpublish',
    'maker.project.export',
    'maker.export.resilience',
    'maker.export.simulateGameUpdate',
    'maker.saveControl',
    'maker.deleteControl',
    'maker.control.move',
    'maker.helper',
    'maker.helper.createModule',
    'maker.templates.create',
    'maker.authoring.helper.build',
    'maker.build.saveSettings'
  ]);

  public invokeMaker(method: string, parameters: Record<string, unknown> = {}): { result: unknown; events: StudioBridgeEvent[] } {
    const events: StudioBridgeEvent[] = [];
    const result = this.handleMakerCore(method, parameters || {}, events);
    if (StudioWorkspaceState.PERSISTENT_MAKER_METHODS.has(method)) {
      this.persistIfEnabled();
    }
    return { result, events };
  }

  public async invokeMakerAsync(
    method: string,
    parameters: Record<string, unknown> = {}
  ): Promise<{ result: unknown; events: StudioBridgeEvent[] }> {
    const events: StudioBridgeEvent[] = [];
    if (method === 'maker.gradle.build') {
      const result = await this.runGradleBuildStream(parameters || {}, events);
      return { result, events };
    }
    if (method === 'maker.build.create') {
      const result = await this.runPortableBuildStream(parameters || {}, events);
      this.persistIfEnabled();
      return { result, events };
    }
    const result = this.handleMakerCore(method, parameters || {}, events);
    if (StudioWorkspaceState.PERSISTENT_MAKER_METHODS.has(method)) {
      this.persistIfEnabled();
    }
    return { result, events };
  }

  private async delay(ms: number): Promise<void> {
    if (ms <= 0) return;
    await new Promise(resolve => setTimeout(resolve, ms));
  }

  private async runGradleBuildStream(
    params: Record<string, unknown>,
    events: StudioBridgeEvent[]
  ): Promise<unknown> {
    const modProjects = discoverWorkspaceModProjects();
    const targetModId = String(params.modProjectId || modProjects[0]?.id || '');
    const modProject = modProjects.find(m => m.id === targetModId) || modProjects[0];
    const task = String(params.task || modProject.tasks[0]?.id || 'releaseZip');
    const fast = Boolean(params.fast);
    const jobId = String(params.jobId || randomUuid());
    const cancelToken = { cancelled: false };
    this.activeBuildCancels.set(`gradle:${jobId}`, cancelToken);
    this.activeBuildCancels.set('gradle:latest', cancelToken);

    const stages = buildGradleStagePlan(modProject, task, fast);
    const startedAt = Date.now();
    const logs: string[] = [];
    const artifactPath = modProject.kind === 'lua-mod'
      ? `${modProject.directory}/dist/${modProject.id}-${modProject.version}.zip`
      : task === 'releaseZip'
        ? `${modProject.directory}/build/distributions/${modProject.id}-${modProject.version}-install.zip`
        : `${modProject.directory}/build/libs/${modProject.id}-${modProject.version}.jar`;

    try {
      for (let i = 0; i < stages.length; i++) {
        if (cancelToken.cancelled) {
          const cancelledPayload: BuildProgressPayload = {
            jobId,
            pipeline: 'gradle',
            projectId: modProject.id,
            projectName: modProject.name,
            task: stages[i].task,
            phase: 'cancelled',
            message: 'Gradle task cancelled by user.',
            percent: Math.max(0, stages[i - 1]?.percent ?? 0),
            stepIndex: i,
            totalSteps: stages.length,
            elapsedMs: Date.now() - startedAt,
            etaMs: 0,
            logLine: '> Build cancelled.',
            status: 'cancelled'
          };
          this.emit('maker', 'maker.gradle.progress', cancelledPayload, events);
          return { jobId, cancelled: true, status: 'cancelled', logs };
        }

        const stage = stages[i];
        logs.push(stage.logLine);
        const isFinal = i === stages.length - 1;
        const payload: BuildProgressPayload = {
          jobId,
          pipeline: 'gradle',
          projectId: modProject.id,
          projectName: modProject.name,
          task: stage.task,
          phase: stage.phase,
          message: stage.message,
          percent: stage.percent,
          stepIndex: i + 1,
          totalSteps: stages.length,
          elapsedMs: Date.now() - startedAt,
          etaMs: estimateRemainingMs(stages, i),
          logLine: stage.logLine,
          status: isFinal ? 'completed' : 'running',
          ...(isFinal ? { artifactPath } : {})
        };
        this.emit('maker', 'maker.gradle.progress', payload, events);
        if (!isFinal) {
          await this.delay(stage.durationMs);
        }
      }

      const bundleReport = JSON.stringify({
        modProjectId: modProject.id,
        modName: modProject.name,
        version: modProject.version,
        task,
        status: 'completed',
        artifactPath,
        completedAt: new Date().toISOString(),
        logs
      }, null, 2);
      const dl = this.registerArtifact(`${modProject.id}-${task}-build-manifest.json`, bundleReport);

      return {
        jobId,
        modProjectId: modProject.id,
        modName: modProject.name,
        task,
        status: 'completed',
        percent: 100,
        elapsedMs: Date.now() - startedAt,
        artifactPath,
        downloadUrl: `/api/artifacts/${dl.id}`,
        downloadFileName: dl.fileName,
        logs
      };
    } finally {
      this.activeBuildCancels.delete(`gradle:${jobId}`);
    }
  }

  private async runPortableBuildStream(
    params: Record<string, unknown>,
    events: StudioBridgeEvent[]
  ): Promise<unknown> {
    const errors = this.handleMakerCore('maker.build.validate', params, events) as string[];
    if (errors.length > 0) throw new Error(errors.join(' '));

    const exePath = String(params.outputPath);
    const projectIds = Array.isArray(params.projectIds) ? params.projectIds.map(String) : [];
    const autoRebind = params.autoRebindOnGameUpdate !== undefined
      ? Boolean(params.autoRebindOnGameUpdate)
      : this.portableBuildSettings.autoRebindOnGameUpdate;
    const policy: HelperUpdatePolicy =
      params.helperPolicy === 'strict-pinned' || params.helperPolicy === 'hybrid-cache' || params.helperPolicy === 'auto-rebind'
        ? params.helperPolicy
        : autoRebind
          ? 'auto-rebind'
          : 'strict-pinned';

    const fast = Boolean(params.fast);
    const jobId = String(params.jobId || randomUuid());
    const cancelToken = { cancelled: false };
    this.activeBuildCancels.set(`portable:${jobId}`, cancelToken);
    this.activeBuildCancels.set('portable:latest', cancelToken);

    const stages = buildPortableExeStagePlan(projectIds.length, autoRebind, fast);
    const startedAt = Date.now();
    const buildId = randomUuid().slice(0, 8);
    const manifests: ResilientExportManifest[] = [];

    try {
      for (let i = 0; i < stages.length; i++) {
        if (cancelToken.cancelled) {
          const cancelledPayload: BuildProgressPayload = {
            jobId,
            pipeline: 'portable-exe',
            projectId: projectIds[0] || '',
            projectName: path.win32.basename(exePath),
            task: stages[i].task,
            phase: 'cancelled',
            message: 'Portable trainer build cancelled.',
            percent: Math.max(0, stages[i - 1]?.percent ?? 0),
            stepIndex: i,
            totalSteps: stages.length,
            elapsedMs: Date.now() - startedAt,
            etaMs: 0,
            logLine: 'Build cancelled before completion.',
            status: 'cancelled'
          };
          this.emit('maker', 'maker.build.progress', cancelledPayload, events);
          throw new Error('Build cancelled.');
        }

        const stage = stages[i];
        if (stage.phase === 'resilience') {
          for (const pid of projectIds) {
            const prof = this.profiles.find(p => p.id === pid);
            if (prof) {
              const manifest = createResilientExportManifest(prof, { policy, autoRebindOnGameUpdate: autoRebind });
              this.exportManifests.set(prof.id, manifest);
              manifests.push(manifest);
            }
          }
        }

        const isFinal = i === stages.length - 1;
        const payload: BuildProgressPayload = {
          jobId,
          pipeline: 'portable-exe',
          projectId: projectIds[0] || '',
          projectName: path.win32.basename(exePath),
          task: stage.task,
          phase: stage.phase,
          message: stage.message,
          percent: stage.percent,
          stepIndex: i + 1,
          totalSteps: stages.length,
          elapsedMs: Date.now() - startedAt,
          etaMs: estimateRemainingMs(stages, i),
          logLine: stage.logLine,
          status: isFinal ? 'completed' : 'running',
          ...(isFinal ? { artifactPath: exePath } : {})
        };
        this.emit('maker', 'maker.build.progress', payload, events);
        if (!isFinal) {
          await this.delay(stage.durationMs);
        }
      }

      const totalAnchors = manifests.reduce((sum, m) => sum + m.anchors.length, 0);
      const portableManifest = JSON.stringify({
        format: 'trainer-studio-portable-exe-manifest',
        buildId,
        exePath,
        autoRebindOnGameUpdate: autoRebind,
        helperPolicy: policy,
        generatedAt: new Date().toISOString(),
        manifests
      }, null, 2);
      const dl = this.registerArtifact(`${path.win32.basename(exePath, '.exe')}-update-proof-manifest.json`, portableManifest);

      return {
        exePath,
        buildId,
        symbolsDirectory: `${path.win32.dirname(exePath)}\\Symbols\\${buildId}`,
        autoRebindOnGameUpdate: autoRebind,
        helperPolicy: policy,
        downloadUrl: `/api/artifacts/${dl.id}`,
        downloadFileName: dl.fileName,
        resilientManifests: manifests.map(m => ({
          projectId: m.projectId,
          displayName: m.displayName,
          helperReference: m.helperReference,
          anchorCount: m.anchors.length,
          rewrittenControlCount: m.rewrittenControlCount
        })),
        diagnostics: autoRebind
          ? [`Update-proof export active (${policy}): embedded ${totalAnchors} symbolic helper anchors across ${manifests.length} game(s). Game updates auto-rebind without rebuilding helpers or re-exporting.`]
          : ['Strict pinned build mode: re-export will be needed if the game binary changes.']
      };
    } finally {
      this.activeBuildCancels.delete(`portable:${jobId}`);
    }
  }

  private handleMakerCore(method: string, params: Record<string, unknown>, events: StudioBridgeEvent[]): unknown {
    switch (method) {
      case 'maker.library':
      case 'maker.reload': {
        return {
          profiles: this.profiles.map(p => this.serializeMakerProfile(p))
        };
      }

      case 'maker.processes': {
        return [...this.runningProcesses.values()];
      }

      case 'maker.createProject': {
        const displayName = String(params.displayName || '').trim();
        const executablePath = String(params.executablePath || '').trim();
        if (!displayName || !executablePath) {
          throw new Error('Enter a project name and choose a target executable.');
        }
        const id = randomUuid();
        const buildSha = deterministicSha256(`${executablePath}:${Date.now()}`);
        const artifactId = deterministicSha256(`helper:${id}`);
        const workingDirectory = path.win32.dirname(executablePath);
        const helperInfo: StudioHelperInfo = {
          projectId: id,
          artifactId,
          bindingId: randomUuid(),
          runtime: 'Native',
          dllPath: `${workingDirectory}\\.trainer-studio\\helpers\\${artifactId.slice(0, 12)}\\TrainerHelper.Game.dll`,
          directory: `${workingDirectory}\\.trainer-studio\\helpers\\${artifactId.slice(0, 12)}`,
          playerPath: 'game.Player',
          playerValues: 16,
          rootValues: 12,
          methodCount: 28,
          collectionCount: 4,
          example: [
            `#r "trainer-helper:${artifactId}"`,
            'Cancellation.ThrowIfCancellationRequested();',
            `var amount = Inputs.Slider<int>("amount", 100, 1, 1000, 1, "Amount");`,
            `Log($"Applied {amount} in ${displayName}.");`,
            `ReportState("custom.amount", "Configured amount", amount.ToString(), "${displayName}");`,
            ''
          ].join('\n'),
          notes: [`Created local workspace for ${displayName}.`],
          members: [
            {
              type: 'Game.Player',
              member: 'Health',
              kind: 'Field',
              module: path.win32.basename(executablePath),
              metadataToken: 0x04000101,
              available: true,
              accessPath: 'me.Health',
              helperName: 'me.Health',
              helperSignature: 'float Player.Health',
              signature: 'float Player.Health'
            }
          ]
        };

        const created: StudioProjectProfile = {
          id,
          gameKey: displayName.toLowerCase().replace(/[^a-z0-9]+/g, '-'),
          displayName,
          executablePath,
          launchExecutablePath: '',
          launchArguments: '',
          workingDirectory,
          sourceRoot: '',
          iconPath: '',
          iconDataUrl: '',
          runtimeLabel: 'Native · x64',
          runtimeKind: 'Native',
          architecture: 'x64',
          setupGuide: 'Launch the target executable and attach.',
          archived: false,
          published: false,
          publishedAt: null,
          acceptedBuildSha256: buildSha,
          currentBuildSha256: buildSha,
          usesHustleSession: false,
          controls: [],
          publishedControls: [],
          helpers: [],
          adapters: [],
          files: [],
          helperInfo
        };
        this.profiles.push(created);
        this.gameSimStates.set(created.id, createInitialGameSimulationState());
        return this.serializeMakerProfile(created);
      }

      case 'maker.project.save': {
        const profile = this.getProfileOrThrow(String(params.projectId || params.id || ''));
        if (typeof params.displayName === 'string' && params.displayName.trim()) {
          profile.displayName = params.displayName.trim();
        }
        if (typeof params.executablePath === 'string' && params.executablePath.trim()) {
          profile.executablePath = params.executablePath.trim();
        }
        if (typeof params.launchExecutablePath === 'string') {
          profile.launchExecutablePath = params.launchExecutablePath.trim();
        }
        if (typeof params.launchArguments === 'string') {
          profile.launchArguments = params.launchArguments;
        }
        if (typeof params.workingDirectory === 'string') {
          profile.workingDirectory = params.workingDirectory;
        }
        if (typeof params.iconPath === 'string') {
          profile.iconPath = params.iconPath;
        }
        return this.serializeMakerProfile(profile);
      }

      case 'maker.project.duplicate': {
        const source = this.getProfileOrThrow(String(params.projectId || ''));
        const copy = structuredClone(source);
        copy.id = randomUuid();
        copy.displayName = `${source.displayName} (Copy)`;
        copy.published = false;
        copy.publishedAt = null;
        copy.controls = copy.controls.map(c => ({ ...c, id: randomUuid() }));
        copy.publishedControls = [];
        copy.helperInfo.projectId = copy.id;
        this.profiles.push(copy);
        this.gameSimStates.set(copy.id, createInitialGameSimulationState());
        return this.serializeMakerProfile(copy);
      }

      case 'maker.project.archive': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        profile.archived = true;
        return this.serializeMakerProfile(profile);
      }

      case 'maker.project.restore': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        profile.archived = false;
        return this.serializeMakerProfile(profile);
      }

      case 'maker.project.readiness': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const publishedById = new Map(profile.publishedControls.map(c => [c.id, c]));
        return {
          buildStatus: profile.acceptedBuildSha256 === profile.currentBuildSha256
            ? `Build verified (${path.win32.basename(profile.executablePath)} matches accepted SHA-256).`
            : 'Executable build changed since last acceptance. Review controls and accept current build.',
          changes: profile.published
            ? `${profile.controls.length} saved controls (${profile.publishedControls.length} currently published).`
            : 'Not yet published to Trainer Launcher.',
          blocker: profile.controls.length === 0 ? 'Save at least one control before publishing.' : null,
          controls: profile.controls.map(ctrl => {
            const prev = publishedById.get(ctrl.id);
            const change = !prev ? 'New' : JSON.stringify(prev) !== JSON.stringify(ctrl) ? 'Modified' : 'Unchanged';
            const compiled = compileCSharpScript(ctrl.script || 'Log("Recipe control");');
            return {
              id: ctrl.id,
              name: ctrl.name,
              change,
              readiness: compiled.success ? 'Ready' : 'Compile error'
            };
          })
        };
      }

      case 'maker.acceptBuild': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        profile.acceptedBuildSha256 = profile.currentBuildSha256;
        return this.serializeMakerProfile(profile);
      }

      case 'maker.publish': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        if (profile.controls.length === 0) {
          throw new Error('Add and save at least one control before publishing.');
        }
        profile.published = true;
        profile.publishedAt = new Date().toISOString();
        profile.publishedControls = structuredClone(profile.controls);
        return {
          published: true,
          publishedAt: profile.publishedAt,
          message: `Published "${profile.displayName}" (${profile.publishedControls.length} controls) to Trainer Launcher.`
        };
      }

      case 'maker.project.unpublish': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        profile.published = false;
        profile.publishedAt = null;
        profile.publishedControls = [];
        return {
          message: `Removed "${profile.displayName}" published snapshot from Trainer Launcher.`
        };
      }

      case 'maker.project.export': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const exportPath = String(params.path || `${profile.displayName}.zip`);
        const autoRebind = params.autoRebindOnGameUpdate !== false;
        const policy: HelperUpdatePolicy =
          params.helperPolicy === 'strict-pinned' || params.helperPolicy === 'hybrid-cache' || params.helperPolicy === 'auto-rebind'
            ? params.helperPolicy
            : autoRebind
              ? 'auto-rebind'
              : 'strict-pinned';
        const manifest = createResilientExportManifest(profile, { policy, autoRebindOnGameUpdate: autoRebind });
        this.exportManifests.set(profile.id, manifest);

        // Save manifest inside project files so users can inspect it
        const manifestRel = 'helpers/auto-rebind-manifest.json';
        const manifestContent = JSON.stringify(manifest, null, 2);
        const manifestSize = Buffer.byteLength(manifestContent, 'utf8');
        const idx = profile.files.findIndex(f => f.relativePath === manifestRel);
        const manifestEntry: ProjectFileEntry = {
          id: deterministicUuid(`trainer-studio:file:${profile.id}:${manifestRel}`),
          relativePath: manifestRel,
          size: manifestSize,
          sizeBytes: manifestSize,
          includeInNextBuild: true,
          builderOnly: false,
          updatedAt: new Date().toISOString(),
          content: manifestContent
        };
        if (idx >= 0) profile.files[idx] = manifestEntry;
        else profile.files.push(manifestEntry);

        const bundleDoc = buildUpdateProofExportDocument(profile, manifest);
        const dl = this.registerArtifact(bundleDoc.fileName, bundleDoc.content);

        return {
          path: exportPath,
          manifest,
          downloadUrl: `/api/artifacts/${dl.id}`,
          downloadFileName: dl.fileName,
          downloadSizeBytes: dl.sizeBytes,
          message: autoRebind
            ? `Exported update-proof package "${profile.displayName}" (${profile.controls.length} controls, ${manifest.anchors.length} auto-rebind symbols) to ${exportPath}. Future game updates will rebind automatically without re-making the helper or re-exporting.`
            : `Exported "${profile.displayName}" (${profile.controls.length} controls, ${profile.files.length} files) to ${exportPath}.`
        };
      }

      case 'maker.export.resilience': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        let manifest = this.exportManifests.get(profile.id)
          || createResilientExportManifest(profile, { policy: 'auto-rebind', autoRebindOnGameUpdate: true });
        if (typeof params.autoRebindOnGameUpdate === 'boolean' || typeof params.helperPolicy === 'string') {
          const autoRebind = typeof params.autoRebindOnGameUpdate === 'boolean'
            ? params.autoRebindOnGameUpdate
            : params.helperPolicy !== 'strict-pinned';
          const policy: HelperUpdatePolicy =
            params.helperPolicy === 'strict-pinned' || params.helperPolicy === 'hybrid-cache' || params.helperPolicy === 'auto-rebind'
              ? params.helperPolicy
              : autoRebind
                ? 'auto-rebind'
                : 'strict-pinned';
          manifest = createResilientExportManifest(profile, { policy, autoRebindOnGameUpdate: autoRebind });
          this.exportManifests.set(profile.id, manifest);
        }
        return {
          manifest,
          lastReport: this.lastRebindReports.get(profile.id) || null
        };
      }

      case 'maker.export.simulateGameUpdate': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const existing = this.exportManifests.get(profile.id)
          || createResilientExportManifest(profile, { policy: 'auto-rebind', autoRebindOnGameUpdate: true });
        const newSha = deterministicSha256(`game-patch:${profile.id}:${Date.now()}:${Math.random()}`);
        profile.currentBuildSha256 = newSha;
        const { updatedManifest, report } = rebindExportedHelperForGameUpdate(
          existing,
          newSha,
          typeof params.versionLabel === 'string' && params.versionLabel.trim() ? params.versionLabel.trim() : undefined
        );
        this.exportManifests.set(profile.id, updatedManifest);
        this.lastRebindReports.set(profile.id, report);
        this.emit('maker', 'script.log', { message: report.summary }, events);
        return { manifest: updatedManifest, report };
      }

      case 'maker.script.format': {
        const code = String(params.code ?? '');
        return { code: formatTrainerScript(code) };
      }

      case 'maker.drawing.preview': {
        const projectId = String(params.projectId || '');
        const profile = this.getProfileOrThrow(projectId);
        const code = String(params.code ?? '');
        const scriptParams = Array.isArray(params.parameters) ? (params.parameters as StudioControl['parameters']) : [];
        const inputs = (params.inputs && typeof params.inputs === 'object' ? params.inputs : {}) as Record<string, string>;
        const simState = this.getGameState(profile.id);
        const camOverride = params.cameraOverride && typeof params.cameraOverride === 'object'
          ? (params.cameraOverride as { yawDeg?: number; pitchDeg?: number; fovDeg?: number })
          : null;
        const posNudge = params.posNudge && typeof params.posNudge === 'object'
          ? (params.posNudge as { dx?: number; dy?: number; dz?: number; forward?: number; reset?: boolean })
          : null;

        if (posNudge?.reset) {
          simState.playerPos = { x: 124.5, y: 64.0, z: -38.2 };
          simState.camera = { pos: { x: 124.5, y: 65.8, z: -46.7 }, yawDeg: 0, pitchDeg: -4, fovDeg: 75, freeCam: false };
        }
        if (camOverride) {
          if (typeof camOverride.yawDeg === 'number' && Number.isFinite(camOverride.yawDeg)) {
            simState.camera.yawDeg = Math.max(-180, Math.min(180, camOverride.yawDeg));
          }
          if (typeof camOverride.pitchDeg === 'number' && Number.isFinite(camOverride.pitchDeg)) {
            simState.camera.pitchDeg = Math.max(-60, Math.min(60, camOverride.pitchDeg));
          }
          if (typeof camOverride.fovDeg === 'number' && Number.isFinite(camOverride.fovDeg)) {
            simState.camera.fovDeg = Math.max(30, Math.min(130, camOverride.fovDeg));
          }
        }
        if (posNudge && !posNudge.reset) {
          if (typeof posNudge.forward === 'number' && Number.isFinite(posNudge.forward)) {
            const yawRad = (simState.camera.yawDeg * Math.PI) / 180;
            simState.playerPos.x = Number((simState.playerPos.x + Math.sin(yawRad) * posNudge.forward).toFixed(2));
            simState.playerPos.z = Number((simState.playerPos.z + Math.cos(yawRad) * posNudge.forward).toFixed(2));
          }
          if (typeof posNudge.dx === 'number') simState.playerPos.x = Number((simState.playerPos.x + posNudge.dx).toFixed(2));
          if (typeof posNudge.dy === 'number') simState.playerPos.y = Number((simState.playerPos.y + posNudge.dy).toFixed(2));
          if (typeof posNudge.dz === 'number') simState.playerPos.z = Number((simState.playerPos.z + posNudge.dz).toFixed(2));
        }

        const sim = simulateCSharpScriptExecution({
          gameKey: profile.gameKey,
          projectName: profile.displayName,
          controlName: 'Drawing preview',
          code,
          parameters: scriptParams,
          inputs,
          gameState: simState,
          offline: true
        });
        if (sim.drawingFrame) {
          this.emit('maker', 'script.drawingFrame', { projectId, frame: sim.drawingFrame }, events);
        }
        return {
          drawingFrame: sim.drawingFrame || null,
          logs: sim.logs,
          camera: { ...simState.camera, pos: { ...simState.camera.pos } },
          pos: { ...simState.playerPos }
        };
      }

      case 'maker.gradle.projects': {
        return { projects: discoverWorkspaceModProjects() };
      }

      case 'maker.gradle.cancel': {
        const jobId = params.jobId ? String(params.jobId) : '';
        const token = (jobId && this.activeBuildCancels.get(`gradle:${jobId}`)) || this.activeBuildCancels.get('gradle:latest');
        if (token) token.cancelled = true;
        return { cancelled: true };
      }

      case 'maker.project.import': {
        const importPath = String(params.path || 'ImportedTrainer.zip');
        const executablePath = String(params.executablePath || 'C:\\Games\\Imported\\Game.exe');
        const displayName = path.basename(importPath).replace(/\.zip$/i, '') || 'Imported Trainer';
        return this.handleMakerCore('maker.createProject', { displayName, executablePath }, events);
      }

      case 'maker.project.captureBackup': {
        const snapshotId = randomUuid();
        this.libraryBackups.set(snapshotId, structuredClone(this.profiles));
        return { snapshotId };
      }

      case 'maker.project.restoreBackup': {
        const snapshotId = String(params.snapshotId || '');
        const backup = this.libraryBackups.get(snapshotId);
        if (!backup) throw new Error('Requested library backup snapshot was not found.');
        this.profiles = structuredClone(backup);
        return { restored: true };
      }

      case 'maker.saveControl': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const incoming = params.control as StudioControl;
        if (!incoming || !incoming.name) {
          throw new Error('Control name is required.');
        }
        const preview = parseCSharpInputDeclarations(
          incoming.script || '',
          incoming.kind === 'ScriptToggle' ? incoming.disableScript || '' : '',
          incoming.parameters || [],
          Boolean(incoming.scriptDefinesInputs)
        );
        const normalized: StudioControl = {
          ...structuredClone(incoming),
          id: incoming.id || randomUuid(),
          slug: incoming.slug || incoming.name.toLowerCase().replace(/[^a-z0-9]+/g, '-'),
          description: incoming.description || '',
          note: incoming.note || '',
          defaultHotkey: incoming.defaultHotkey ?? incoming.hotkey ?? '',
          customHotkey: false,
          parameters: preview.parameters,
          ...(preview.scriptDefinesInputs ? { scriptDefinesInputs: true } : {})
        };
        const idx = profile.controls.findIndex(c => c.id === normalized.id);
        if (idx >= 0) profile.controls[idx] = normalized;
        else profile.controls.push(normalized);
        return this.serializeMakerProfile(profile);
      }

      case 'maker.deleteControl': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const controlId = String(params.controlId || '');
        profile.controls = profile.controls.filter(c => c.id !== controlId);
        return this.serializeMakerProfile(profile);
      }

      case 'maker.control.move': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const controlId = String(params.controlId || '');
        const direction = Number(params.direction) < 0 ? -1 : 1;
        const idx = profile.controls.findIndex(c => c.id === controlId);
        const targetIdx = idx + direction;
        if (idx >= 0 && targetIdx >= 0 && targetIdx < profile.controls.length) {
          const [item] = profile.controls.splice(idx, 1);
          profile.controls.splice(targetIdx, 0, item);
        }
        return this.serializeMakerProfile(profile);
      }

      case 'maker.control.draftSave': {
        const projectId = String(params.profileId || params.projectId || '');
        if (projectId) this.controlDrafts.set(projectId, structuredClone(params));
        return { saved: true };
      }

      case 'maker.control.draftLoad': {
        const projectId = String(params.projectId || '');
        return this.controlDrafts.get(projectId) || null;
      }

      case 'maker.control.draftDelete': {
        const projectId = String(params.projectId || '');
        this.controlDrafts.delete(projectId);
        return { deleted: true };
      }

      case 'maker.draft.snapshot': {
        const projectId = String(params.profileId || params.projectId || '');
        if (!projectId) return { saved: false };
        const identity = (params.identity || {}) as { name?: string };
        const list = this.draftSnapshots.get(projectId) || [];
        const entry = {
          id: randomUuid(),
          name: identity.name || 'Untitled draft',
          savedAt: new Date().toISOString(),
          draft: structuredClone(params)
        };
        list.unshift(entry);
        this.draftSnapshots.set(projectId, list.slice(0, 20));
        return { id: entry.id, savedAt: entry.savedAt };
      }

      case 'maker.draft.list': {
        const projectId = String(params.projectId || '');
        return (this.draftSnapshots.get(projectId) || []).map(({ id, name, savedAt }) => ({ id, name, savedAt }));
      }

      case 'maker.draft.load': {
        const projectId = String(params.projectId || '');
        const snapshotId = String(params.snapshotId || '');
        const found = (this.draftSnapshots.get(projectId) || []).find(s => s.id === snapshotId);
        if (!found) throw new Error('Saved draft snapshot was not found.');
        return structuredClone(found.draft);
      }

      case 'maker.control.validate': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        return {
          projectId: profile.id,
          valid: true,
          checkedControls: profile.controls.length,
          message: `All ${profile.controls.length} controls validated cleanly.`
        };
      }

      case 'maker.control.activate': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const controlId = String(params.controlId || '');
        const control = profile.controls.find(c => c.id === controlId);
        if (!control) throw new Error('Saved control was not found.');
        const off = Boolean(params.off);
        const inputs = (params.inputs && typeof params.inputs === 'object' ? params.inputs : {}) as Record<string, string>;
        const sim = simulateCSharpScriptExecution({
          gameKey: profile.gameKey,
          projectName: profile.displayName,
          controlSlug: control.slug,
          controlName: control.name,
          code: off ? control.disableScript : control.script,
          parameters: control.parameters || [],
          inputs,
          gameState: this.getGameState(profile.id),
          toggleEnabled: control.kind === 'ScriptToggle' ? !off : undefined,
          offline: !this.makerSession || this.makerSession.projectId !== profile.id
        });
        for (const msg of sim.logs) {
          this.emit('maker', 'script.log', { message: msg }, events);
        }
        return {
          control: control.name,
          status: 'completed',
          logs: sim.logs,
          observations: sim.observations
        };
      }

      case 'maker.control.disable':
      case 'maker.control.hotkey': {
        return { ok: true };
      }

      case 'maker.inputs.preview': {
        const code = String(params.code ?? '');
        const disableCode = String(params.disableCode ?? '');
        const fallback = Array.isArray(params.parameters) ? (params.parameters as StudioControl['parameters']) : [];
        const existingDefines = Boolean(params.scriptDefinesInputs);
        return parseCSharpInputDeclarations(code, disableCode, fallback, existingDefines);
      }

      case 'maker.compile': {
        const code = String(params.code ?? '');
        return compileCSharpScript(code);
      }

      case 'maker.run': {
        const projectId = String(params.projectId || '');
        const profile = this.getProfileOrThrow(projectId);
        const offline = Boolean(params.offline);
        if (!offline && (!this.makerSession || this.makerSession.projectId !== projectId)) {
          throw new Error('Attach to the running game first, or use Run offline.');
        }
        const code = String(params.code ?? '');
        const compiled = compileCSharpScript(code);
        if (!compiled.success) {
          return { success: false, message: compiled.diagnostics[0]?.message || 'Compile failed.' };
        }

        const runId = randomUuid();
        const operationId = params.operationId ? String(params.operationId) : undefined;
        const scriptParams = Array.isArray(params.parameters) ? (params.parameters as StudioControl['parameters']) : [];
        const inputs = (params.inputs && typeof params.inputs === 'object' ? params.inputs : {}) as Record<string, string>;

        this.emit('maker', 'script.state', {
          projectId,
          ...(offline ? { offline: true, operationId } : {}),
          runId,
          running: true,
          state: 'running'
        }, events);

        const sim = simulateCSharpScriptExecution({
          gameKey: profile.gameKey,
          projectName: profile.displayName,
          controlName: 'Workshop script',
          code,
          parameters: scriptParams,
          inputs,
          gameState: this.getGameState(profile.id),
          offline
        });

        for (const obs of sim.observations) {
          this.emit('maker', 'script.observation', {
            projectId,
            ...(offline ? { offline: true, operationId } : {}),
            runId,
            key: obs.key,
            label: obs.label,
            value: obs.value,
            subject: obs.subject
          }, events);
        }

        for (const msg of sim.logs) {
          this.emit('maker', 'script.log', { message: msg }, events);
        }

        if (sim.drawingFrame) {
          this.emit('maker', 'script.drawingFrame', {
            projectId,
            runId,
            frame: {
              ...sim.drawingFrame,
              renderer: this.makerSession?.internalRenderer || sim.drawingFrame.renderer || 'directx11',
              mode: this.makerSession?.drawingMode || sim.drawingFrame.mode || 'internal'
            }
          }, events);
        }

        this.emit('maker', 'script.state', {
          projectId,
          ...(offline ? { offline: true, operationId } : {}),
          runId,
          running: false,
          state: 'completed'
        }, events);

        return { success: true, runId, drawingFrame: sim.drawingFrame || null };
      }

      case 'maker.stop': {
        this.emit('maker', 'script.state', {
          running: false,
          state: 'stopped'
        }, events);
        return { stopped: true };
      }

      case 'maker.complete': {
        const code = String(params.code ?? '');
        const position = Number(params.position ?? 0);
        const profile = this.profiles.find(p => p.id === params.projectId);
        const memberSuggestions = (profile?.helperInfo.members || [])
          .filter(m => m.available && m.accessPath)
          .map(m => {
            const detailId = `${profile!.id}:${m.member}`;
            this.completionDetails.set(detailId, `${m.signature} — ${m.reason || 'Verified helper member'}`);
            return {
              text: m.accessPath!,
              displayText: m.accessPath!,
              insertionText: m.accessPath!,
              description: m.signature,
              detailId
            };
          });
        return completeCSharpScript(code, position, memberSuggestions);
      }

      case 'maker.complete.description': {
        const detailId = String(params.detailId || '');
        return this.completionDetails.get(detailId) || '';
      }

      case 'maker.signatureHelp': {
        const code = String(params.code ?? '');
        const position = Number(params.position ?? 0);
        return signatureHelpCSharpScript(code, position);
      }

      case 'maker.launch': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const proc = this.spawnSimulatedProcess(profile, profile.usesHustleSession);
        return {
          processId: proc.processId,
          message: `Launched ${path.win32.basename(profile.executablePath)} (PID ${proc.processId}). Click Attach when ready.`
        };
      }

      case 'maker.hustleSession': {
        return this.handleLauncherCore('hustleSession', { id: params.projectId }, events);
      }

      case 'maker.startHustleSession': {
        return this.handleLauncherCore('startHustleSession', { ...params, id: params.projectId }, events);
      }

      case 'maker.attach': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        let matches = this.matchingProcessesForProfile(profile);
        if (matches.length === 0) {
          throw new Error(`No running process found for ${path.win32.basename(profile.executablePath)}. Click Launch game first.`);
        }
        const requestedPid = Number(params.processId);
        const proc = matches.find(m => m.processId === requestedPid) || matches[0];
        this.makerSession = {
          projectId: profile.id,
          processId: proc.processId,
          sessionId: randomUuid(),
          startTimeUtcTicks: proc.startTimeUtcTicks,
          architecture: proc.architecture,
          drawingMode: 'auto',
          internalRenderer: 'auto'
        };
        return this.buildMakerStatus();
      }

      case 'maker.detach': {
        this.makerSession = null;
        return this.buildMakerStatus();
      }

      case 'maker.status': {
        return this.buildMakerStatus();
      }

      case 'maker.drawingMode': {
        if (!this.makerSession) {
          return { mode: 'auto', renderer: 'auto', backend: 'idle', message: '' };
        }
        if (typeof params.mode === 'string' && ['auto', 'internal', 'desktop'].includes(params.mode)) {
          this.makerSession.drawingMode = params.mode as 'auto' | 'internal' | 'desktop';
        }
        if (typeof params.renderer === 'string') {
          this.makerSession.internalRenderer = params.renderer;
        }
        const status = {
          sessionId: this.makerSession.sessionId,
          processId: this.makerSession.processId,
          mode: this.makerSession.drawingMode,
          renderer: this.makerSession.internalRenderer,
          backend: this.makerSession.drawingMode === 'internal' ? 'internal' : 'desktop',
          message: 'Script drawing target ready.'
        };
        this.emit('maker', 'script.drawingStatus', status, events);
        return status;
      }

      case 'maker.helper.current': {
        const profile = this.profiles.find(p => p.id === params.projectId);
        if (!profile || profile.helpers.length === 0) return null;
        const { members, ...summary } = profile.helperInfo;
        return {
          ...summary,
          memberCount: members.length,
          generatedSource: profile.helperInfo.generatedSource || generateHelperSourcePreview(profile, profile.helperInfo)
        };
      }

      case 'maker.helper.source': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const generatedSource = profile.helperInfo.generatedSource || generateHelperSourcePreview(profile, profile.helperInfo);
        const { members, ...summary } = profile.helperInfo;
        return {
          projectId: profile.id,
          artifactId: profile.helperInfo.artifactId,
          runtime: profile.helperInfo.runtime,
          memberCount: members.length,
          generatedSource,
          helper: summary
        };
      }

      case 'maker.helper': {
        const projectId = String(params.projectId || '');
        const operationId = String(params.operationId || randomUuid());
        const profile = this.getProfileOrThrow(projectId);
        const genOptions: HelperGenerationOptions = {
          runtimeOverride: typeof params.runtimeOverride === 'string' ? params.runtimeOverride : undefined,
          includeMethods: params.includeMethods !== false,
          includeCollections: params.includeCollections !== false,
          includeResources: params.includeResources !== false,
          readableNames: params.readableNames !== false,
          forceRebuild: Boolean(params.forceRebuild),
          starterStyle: params.starterStyle === 'slider' || params.starterStyle === 'toggle' ? params.starterStyle : 'inspect'
        };

        const stages: Array<[string, string]> = [
          ['detect', `Analyzing ${path.win32.basename(profile.executablePath)} (${genOptions.runtimeOverride || profile.runtimeKind})…`],
          ['discover', `Scanning game metadata, scripts, and custom helper recipes…`],
          ['generate', 'Generating typed C# helper assembly and API surface…'],
          ['compile', 'Verifying generated helper API and starter control…'],
          ['saving', 'Writing helper index and saving starter control…']
        ];
        for (const [stage, message] of stages) {
          this.emit('maker', 'maker.helper.progress', {
            projectId,
            operationId,
            stage,
            message
          }, events);
        }

        const generated = generateHelperForProfile(profile, profile.helpers, genOptions);
        profile.helperInfo = { ...generated.helperInfo, generatedSource: generated.generatedSource };
        if (genOptions.runtimeOverride && genOptions.runtimeOverride !== 'Auto') {
          profile.runtimeKind = genOptions.runtimeOverride;
        }

        if (profile.helpers.length === 0) {
          const helperClassName = path.win32.basename(generated.helperInfo.dllPath).replace(/^TrainerHelper\.|\.dll$/gi, '') || 'GameHelper';
          profile.helpers.push({
            id: randomUuid(),
            className: helperClassName,
            name: path.win32.basename(generated.helperInfo.dllPath),
            runtime: generated.helperInfo.runtime,
            artifactId: generated.helperInfo.artifactId,
            fields: generated.helperInfo.members
              .filter(m => ['Field', 'Property'].includes(m.kind))
              .slice(0, 8)
              .map(m => ({
                id: randomUuid(),
                name: m.member,
                valueKind: m.signature.startsWith('float') ? 'Float32' : 'Int32',
                minimum: '',
                maximum: '',
                managed: { displayPath: m.accessPath || m.member, rootType: m.type, isBoolean: m.signature.includes('bool ') }
              }))
          });
        } else {
          profile.helpers[0].artifactId = generated.helperInfo.artifactId;
          profile.helpers[0].runtime = generated.helperInfo.runtime;
        }

        // Sync members.json & HelperApi.cs into project files
        const membersRel = `helpers/${generated.helperInfo.artifactId}/members.json`;
        const membersContent = JSON.stringify(generated.helperInfo.members, null, 2);
        const membersSize = Buffer.byteLength(membersContent, 'utf8');
        const now = new Date().toISOString();
        const existingMembersIdx = profile.files.findIndex(f => /^helpers[\\/][a-f\d]{64}[\\/]members\.json$/i.test(f.relativePath));
        const membersFile: ProjectFileEntry = {
          id: deterministicUuid(`trainer-studio:file:${profile.id}:${membersRel}`),
          relativePath: membersRel,
          size: membersSize,
          sizeBytes: membersSize,
          includeInNextBuild: false,
          builderOnly: true,
          updatedAt: now,
          content: membersContent
        };
        if (existingMembersIdx >= 0) profile.files[existingMembersIdx] = membersFile;
        else profile.files.push(membersFile);

        const apiRel = `helpers/${generated.helperInfo.artifactId}/HelperApi.cs`;
        const apiSize = Buffer.byteLength(generated.generatedSource, 'utf8');
        const existingApiIdx = profile.files.findIndex(f => /^helpers[\\/][a-f\d]{64}[\\/]HelperApi\.cs$/i.test(f.relativePath));
        const apiFile: ProjectFileEntry = {
          id: deterministicUuid(`trainer-studio:file:${profile.id}:${apiRel}`),
          relativePath: apiRel,
          size: apiSize,
          sizeBytes: apiSize,
          includeInNextBuild: false,
          builderOnly: true,
          updatedAt: now,
          content: generated.generatedSource
        };
        if (existingApiIdx >= 0) profile.files[existingApiIdx] = apiFile;
        else profile.files.push(apiFile);

        let starter = profile.controls.find(c => c.slug === 'helper-starter');
        if (!starter || genOptions.forceRebuild || params.starterStyle) {
          const nextStarter: StudioControl = {
            ...generated.starterControl,
            id: starter?.id || deterministicUuid(`helper-starter:${profile.id}`)
          };
          if (starter) {
            const idx = profile.controls.findIndex(c => c.id === starter!.id);
            profile.controls[idx] = nextStarter;
          } else {
            profile.controls.unshift(nextStarter);
          }
          starter = nextStarter;
        }

        const { members, ...helperSummary } = profile.helperInfo;
        return {
          projectId,
          operationId,
          reused: generated.reused,
          profile: this.serializeMakerProfile(profile),
          starter: structuredClone(starter),
          helper: {
            ...helperSummary,
            memberCount: members.length,
            generatedSource: generated.generatedSource
          },
          generatedSource: generated.generatedSource,
          caretPosition: starter.script.length
        };
      }

      case 'maker.helper.cancel': {
        return { cancelled: true };
      }

      case 'maker.helper.reference': {
        const code = String(params.code ?? '');
        const autoMatch = code.match(/trainer-helper:auto(?::([a-z0-9_-]+))?/i);
        if (autoMatch) {
          const profile = this.profiles.find(p => p.id === params.projectId) || this.profiles.find(p => p.gameKey === autoMatch[1]);
          return {
            artifactId: profile?.helperInfo.artifactId || 'auto',
            autoRebind: true
          };
        }
        const m = code.match(/trainer-helper:([0-9a-f]{64})/i);
        return { artifactId: m ? m[1].toLowerCase() : null, autoRebind: false };
      }

      case 'maker.helper.members': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const query = String(params.query || '').trim().toLowerCase();
        const kind = String(params.kind || '');
        const availableFilter = params.available;
        const typeFilter = String(params.type || '');
        const offset = Math.max(0, Number(params.offset) || 0);
        const limit = Math.max(1, Math.min(200, Number(params.limit) || 100));

        const filtered = profile.helperInfo.members.filter(item => {
          if (kind && item.kind !== kind) return false;
          if (typeof availableFilter === 'boolean' && item.available !== availableFilter) return false;
          if (typeFilter && item.type !== typeFilter) return false;
          if (query) {
            const hay = `${item.member} ${item.type} ${item.accessPath || ''} ${item.signature} ${item.reason || ''}`.toLowerCase();
            if (!hay.includes(query)) return false;
          }
          return true;
        });

        const page = filtered.slice(offset, offset + limit);
        return {
          total: filtered.length,
          offset,
          items: page,
          methodDetails: page.map(item => inferMethodDetails(item))
        };
      }

      case 'maker.helper.createModule': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const member = params.member as {
          type?: string;
          member?: string;
          kind?: string;
          accessPath?: string;
          helperName?: string;
          signature?: string;
        };
        if (!member || !member.member) {
          throw new Error('Select a helper member before generating a module.');
        }
        const action = (['inspect', 'add', 'set', 'toggle', 'call'].includes(String(params.action))
          ? String(params.action)
          : 'inspect') as 'inspect' | 'add' | 'set' | 'toggle' | 'call';
        const control = generateModuleFromMember(
          profile,
          {
            type: member.type || profile.displayName,
            member: member.member,
            kind: member.kind || 'Field',
            module: path.win32.basename(profile.executablePath),
            metadataToken: 0,
            available: true,
            accessPath: member.accessPath,
            helperName: member.helperName,
            signature: member.signature || ''
          },
          action
        );
        if (params.saveImmediately) {
          profile.controls.push(control);
          return {
            control: structuredClone(control),
            profile: this.serializeMakerProfile(profile),
            saved: true
          };
        }
        return { control: structuredClone(control), saved: false };
      }

      case 'maker.templates.list': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        return {
          templates: MODULE_TEMPLATES,
          members: profile.helperInfo.members.slice(0, 60).map(m => ({
            member: m.member,
            accessPath: m.accessPath || m.member,
            kind: m.kind,
            type: m.type,
            signature: m.signature
          })),
          artifactId: profile.helperInfo.artifactId,
          runtime: profile.helperInfo.runtime
        };
      }

      case 'maker.templates.preview': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const req = (params.request && typeof params.request === 'object' ? params.request : params) as ModuleCreationRequest;
        const control = generateModuleFromTemplate(profile, req);
        return { control };
      }

      case 'maker.templates.create': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const req = (params.request && typeof params.request === 'object' ? params.request : params) as ModuleCreationRequest;
        const control = generateModuleFromTemplate(profile, req);
        if (params.saveImmediately) {
          profile.controls.push(control);
          return {
            control: structuredClone(control),
            profile: this.serializeMakerProfile(profile),
            saved: true
          };
        }
        return { control: structuredClone(control), saved: false };
      }

      // ==================== ACTION COMPOSER & CUSTOM HELPER RECIPES ====================

      case 'maker.authoring.context': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        return {
          helpers: structuredClone(profile.helpers),
          adapters: structuredClone(profile.adapters),
          builtInTemplates: [
            'Add resource',
            'Set value',
            'On / Off toggle',
            'Conditional action',
            'Delayed sequence',
            'Set multiple values'
          ],
          templates: structuredClone(this.personalTemplates)
        };
      }

      case 'maker.authoring.generate': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const input = params as unknown as VisualActionInput;
        return generateVisualActionControl(profile, input);
      }

      case 'maker.authoring.saveTemplate': {
        const name = String(params.name || 'Saved template').trim() || 'Saved template';
        const template = {
          id: randomUuid(),
          name,
          definition: structuredClone((params.definition || { fields: [], onSteps: [], offSteps: [] }) as VisualActionInput['definition']),
          parameters: structuredClone((params.parameters || []) as StudioControl['parameters']),
          timeoutSeconds: Number(params.timeoutSeconds) || 30
        };
        this.personalTemplates.push(template);
        return structuredClone(template);
      }

      case 'maker.authoring.bindTemplate': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const templateId = String(params.templateId || '');
        const found = this.personalTemplates.find(t => t.id === templateId);
        if (!found) throw new Error('Saved template was not found.');
        const fieldMap = (params.fields && typeof params.fields === 'object' ? params.fields : {}) as Record<string, string>;
        const allFields = profile.helpers.flatMap(h => h.fields || []);
        const def = structuredClone(found.definition);
        def.fields = def.fields.map(orig => {
          const mappedId = fieldMap[orig.id];
          const replacement = mappedId ? allFields.find(f => f.id === mappedId) : undefined;
          return replacement ? structuredClone(replacement) : orig;
        });
        const remapSteps = (steps: typeof def.onSteps) => {
          for (const s of steps || []) {
            if (s.fieldId && fieldMap[s.fieldId]) s.fieldId = fieldMap[s.fieldId];
            if (s.steps) remapSteps(s.steps);
            if (s.elseSteps) remapSteps(s.elseSteps);
          }
        };
        remapSteps(def.onSteps);
        remapSteps(def.offSteps);
        return {
          name: found.name,
          definition: def,
          parameters: structuredClone(found.parameters),
          timeoutSeconds: found.timeoutSeconds
        };
      }

      case 'maker.authoring.helper.save': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const incoming = params.helper as CustomHelperDefinition;
        if (!incoming || !incoming.className?.trim()) {
          throw new Error('Enter a C# class name for the helper.');
        }
        const saved: CustomHelperDefinition = {
          ...structuredClone(incoming),
          id: incoming.id || randomUuid(),
          className: incoming.className.trim(),
          name: `${incoming.className.trim()}.dll`,
          runtime: profile.runtimeKind,
          artifactId: incoming.artifactId || profile.helperInfo.artifactId,
          fields: Array.isArray(incoming.fields) ? structuredClone(incoming.fields) : []
        };
        const idx = profile.helpers.findIndex(h => h.id === saved.id);
        if (idx >= 0) profile.helpers[idx] = saved;
        else profile.helpers.push(saved);

        // Immediately surface custom helper fields in the Helper Inspector & autocomplete
        profile.helperInfo.members = discoverMembersFromProjectScripts(profile, profile.helperInfo.members, profile.helpers);
        profile.helperInfo.generatedSource = generateHelperSourcePreview(profile, profile.helperInfo);
        return { helper: structuredClone(saved), profile: this.serializeMakerProfile(profile) };
      }

      case 'maker.authoring.helper.build': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const incoming = params.helper as CustomHelperDefinition;
        if (!incoming || !incoming.className?.trim()) {
          throw new Error('Enter a C# class name before building the helper DLL.');
        }
        const artifactId = deterministicSha256(`custom-helper:${profile.id}:${incoming.id}:${JSON.stringify(incoming.fields)}`);
        const saved: CustomHelperDefinition = {
          ...structuredClone(incoming),
          id: incoming.id || randomUuid(),
          className: incoming.className.trim(),
          name: `${incoming.className.trim()}.dll`,
          runtime: profile.runtimeKind,
          artifactId,
          fields: Array.isArray(incoming.fields) ? structuredClone(incoming.fields) : []
        };
        const idx = profile.helpers.findIndex(h => h.id === saved.id);
        if (idx >= 0) profile.helpers[idx] = saved;
        else profile.helpers.push(saved);

        profile.helperInfo.artifactId = artifactId;
        profile.helperInfo.members = discoverMembersFromProjectScripts(profile, profile.helperInfo.members, profile.helpers);
        const sourceCode = generateCustomHelperSource(saved, profile.displayName);
        profile.helperInfo.generatedSource = sourceCode;

        const dllDir = `${profile.workingDirectory}\\.trainer-studio\\helpers\\${artifactId.slice(0, 12)}`;
        const dllPath = `${dllDir}\\TrainerHelper.${saved.className}.dll`;
        const starter = generateCustomHelperControl(profile, saved, { action: 'InspectAll' });
        return {
          build: { dllPath, artifactId, sourceCode },
          reference: `trainer-helper:${artifactId}`,
          starter
        };
      }

      case 'maker.authoring.helper.cancel': {
        return { cancelled: true };
      }

      case 'maker.authoring.helper.control': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const helper = params.helper as CustomHelperDefinition;
        return generateCustomHelperControl(profile, helper, {
          action: String(params.action || 'InspectAll'),
          fieldId: params.fieldId ? String(params.fieldId) : null,
          value: params.value !== undefined ? String(params.value) : '100',
          alternateValue: params.alternateValue !== undefined ? String(params.alternateValue) : '0'
        });
      }

      case 'maker.memory.read': {
        return {
          sessionId: params.sessionId || this.makerSession?.sessionId || null,
          address: String(params.address || '0x7FF6A41208C0'),
          value: '400',
          valueKind: String(params.valueKind || 'Int32')
        };
      }

      case 'maker.memory.moduleRecipe': {
        const profile = this.profiles.find(p => p.id === params.projectId);
        const moduleName = path.win32.basename(profile?.executablePath || 'Game.exe');
        return {
          sessionId: params.sessionId || this.makerSession?.sessionId || null,
          value: '400',
          recipe: {
            kind: 'ModuleOffset',
            address: '0',
            module: moduleName,
            offset: '0x1208C0',
            pointerOffsets: [],
            pattern: '',
            patternOffset: '0',
            patternRelative32: false,
            sessionId: null
          }
        };
      }

      case 'maker.authoring.debugSettings': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        if (typeof params.sourceRoot === 'string') profile.sourceRoot = params.sourceRoot;
        this.debugSettings.set(profile.id, {
          backend: String(params.backend || 'Auto'),
          monoEndpoint: String(params.monoEndpoint || '127.0.0.1:10000')
        });
        return { saved: true };
      }

      case 'maker.authoring.unity.inspect': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const isUnity = profile.runtimeKind === 'UnityMono' || profile.runtimeKind === 'UnityIl2Cpp';
        return {
          unityVersion: isUnity ? '2021.3.38f1' : 'Not detected',
          architecture: profile.architecture,
          isPrepared: this.unityPrepared.has(profile.id),
          canPrepare: profile.runtimeKind === 'UnityMono',
          message: profile.runtimeKind === 'UnityMono'
            ? 'Compatible Unity Mono installation detected.'
            : isUnity
              ? 'Unity IL2CPP uses automatic native runtime attachment; Doorstop preparation is not required.'
              : 'This project does not target Unity Mono.'
        };
      }

      case 'maker.authoring.unity.prepare': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        this.unityPrepared.add(profile.id);
        return `Prepared Unity Mono debugging on port ${Number(params.port) || 10000} for ${profile.displayName}.`;
      }

      case 'maker.authoring.unity.restore': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        this.unityPrepared.delete(profile.id);
        return `Restored Unity installation files for ${profile.displayName}.`;
      }

      case 'maker.adapter.starter': {
        const runtime = String(params.runtime || 'CoreClr');
        const ext = runtime === 'Native' ? 'cpp' : 'cs';
        return {
          id: randomUuid(),
          name: `${runtime} Game Adapter`,
          runtime,
          launchEnabled: false,
          sources: [
            {
              name: `GameAdapter.${ext}`,
              content: runtime === 'Native'
                ? `// C++ Native Adapter Starter\n#include "trainer_adapter.hpp"\n\nvoid RegisterAdapterCommands() {\n  // Register game commands here\n}\n`
                : `// .NET Managed Adapter Starter\nusing TrainerStudio.AdapterSdk;\n\npublic sealed class GameAdapter : ITrainerAdapter {\n  public string Name => "Custom Adapter";\n}\n`
            }
          ],
          commands: [
            {
              id: 'add_resource',
              name: 'Add resource',
              description: 'Adds a numeric resource inside the target game.',
              mutates: true,
              arguments: [
                { key: 'amount', label: 'Amount', kind: 'Integer', numericType: 'Int32', defaultValue: '100', minimum: '1', maximum: '10000', choices: [] }
              ],
              results: [
                { key: 'total', label: 'New total', kind: 'Integer', numericType: 'Int32', defaultValue: '100', minimum: '', maximum: '', choices: [] }
              ]
            }
          ]
        };
      }

      case 'maker.adapter.save':
      case 'maker.adapter.build': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const adapter = structuredClone((params.adapter || {}) as Record<string, unknown>);
        if (!adapter.id) adapter.id = randomUuid();
        const idx = profile.adapters.findIndex(a => a.id === adapter.id);
        if (idx >= 0) profile.adapters[idx] = adapter;
        else profile.adapters.push(adapter);
        if (method === 'maker.adapter.build') {
          this.emit('maker', 'maker.authoring.log', {
            projectId: profile.id,
            message: `Compiled adapter "${String(adapter.name || 'Adapter')}" cleanly (0 errors).`
          }, events);
        }
        return { adapter };
      }

      case 'maker.adapter.export': {
        return `Exported adapter SDK project to ${String(params.directory || 'C:\\TrainerStudio\\Exports')}.`;
      }

      case 'maker.adapter.inspect': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const adapter = profile.adapters.find(a => a.id === params.adapterId) as { commands?: unknown[]; name?: string } | undefined;
        return {
          success: true,
          message: `Connected to ${adapter?.name || 'adapter'}`,
          commands: adapter?.commands || [],
          collections: [{ id: 'entities', name: 'Entities' }],
          values: { status: 'Ready' },
          entities: [
            { id: 'player-1', name: 'Local Player', values: { health: '100', state: 'Active' } }
          ],
          hasMore: false
        };
      }

      case 'maker.helper.runtime.inspect': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const installed = this.helperRuntimesInstalled.has(profile.id);
        return {
          runtime: profile.helperInfo.runtime,
          componentVersion: '1.4.0',
          installed,
          canInstall: !['UnityIl2Cpp', 'UnityMono'].includes(profile.helperInfo.runtime),
          message: installed
            ? `Helper runtime component is configured for ${profile.displayName}.`
            : `${profile.displayName} uses on-demand attachment runtime loading.`,
          changes: [
            `Target directory: ${profile.workingDirectory}`,
            `Architecture: ${profile.architecture}`
          ]
        };
      }

      case 'maker.helper.runtime.install': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        this.helperRuntimesInstalled.add(profile.id);
        return this.handleMakerCore('maker.helper.runtime.inspect', { projectId: profile.id }, events);
      }

      case 'maker.helper.runtime.remove': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        this.helperRuntimesInstalled.delete(profile.id);
        return { success: true, message: `Removed optional helper component from ${profile.displayName}.` };
      }

      case 'maker.files.list': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        return this.serializeMakerProfile(profile).files;
      }

      case 'maker.files.include': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const fileId = String(params.fileId || '');
        const included = Boolean(params.included);
        const found = profile.files.find(f => f.id === fileId);
        if (found && !found.builderOnly) {
          found.includeInNextBuild = included;
        }
        return this.serializeMakerProfile(profile);
      }

      case 'maker.files.import': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const rawPath = String(params.path || 'data/asset.json');
        const rel = String(params.relativePath || path.win32.basename(rawPath)).replaceAll('\\', '/');
        const builderOnly = Boolean(params.builderOnly);
        const content = `// Imported from ${rawPath}\n`;
        const entry: ProjectFileEntry = {
          id: randomUuid(),
          relativePath: rel,
          size: Buffer.byteLength(content, 'utf8'),
          sizeBytes: Buffer.byteLength(content, 'utf8'),
          includeInNextBuild: !builderOnly,
          builderOnly,
          updatedAt: new Date().toISOString(),
          content
        };
        const idx = profile.files.findIndex(f => f.relativePath.toLowerCase() === rel.toLowerCase());
        if (idx >= 0) profile.files[idx] = entry;
        else profile.files.push(entry);
        return this.serializeMakerProfile(profile);
      }

      case 'maker.build.settings': {
        return structuredClone(this.portableBuildSettings);
      }

      case 'maker.build.saveSettings': {
        const autoRebind = typeof params.autoRebindOnGameUpdate === 'boolean'
          ? params.autoRebindOnGameUpdate
          : this.portableBuildSettings.autoRebindOnGameUpdate;
        const helperPolicy: HelperUpdatePolicy =
          params.helperPolicy === 'strict-pinned' || params.helperPolicy === 'hybrid-cache' || params.helperPolicy === 'auto-rebind'
            ? params.helperPolicy
            : autoRebind
              ? 'auto-rebind'
              : 'strict-pinned';
        this.portableBuildSettings = {
          outputPath: String(params.outputPath ?? this.portableBuildSettings.outputPath),
          projectIds: Array.isArray(params.projectIds) ? params.projectIds.map(String) : this.portableBuildSettings.projectIds,
          selectedFileIds: (params.selectedFileIds && typeof params.selectedFileIds === 'object'
            ? params.selectedFileIds
            : this.portableBuildSettings.selectedFileIds) as Record<string, string[]>,
          autoRebindOnGameUpdate: autoRebind,
          helperPolicy
        };
        return structuredClone(this.portableBuildSettings);
      }

      case 'maker.build.validate': {
        const projectIds = Array.isArray(params.projectIds) ? params.projectIds.map(String) : [];
        const errors: string[] = [];
        if (projectIds.length === 0) errors.push('Select at least one game project to include in the portable EXE.');
        if (!String(params.outputPath || '').trim()) errors.push('Choose an output .exe path.');
        return errors;
      }

      case 'maker.build.create': {
        const errors = this.handleMakerCore('maker.build.validate', params, events) as string[];
        if (errors.length > 0) throw new Error(errors.join(' '));
        const exePath = String(params.outputPath);
        const buildId = randomUuid().slice(0, 8);
        const autoRebind = params.autoRebindOnGameUpdate !== false;
        this.emit('maker', 'maker.build.progress', { phase: 'packaging', percent: 100, status: 'completed', message: 'Bundling selected trainers into portable executable…' }, events);
        return {
          exePath,
          buildId,
          autoRebindOnGameUpdate: autoRebind,
          symbolsDirectory: `${path.win32.dirname(exePath)}\\Symbols\\${buildId}`,
          diagnostics: autoRebind
            ? ['Update-proof export active: exported helper bindings auto-rebind on game updates.']
            : []
        };
      }

      case 'maker.build.cancel': {
        const jobId = params.jobId ? String(params.jobId) : '';
        const token = (jobId && this.activeBuildCancels.get(`portable:${jobId}`)) || this.activeBuildCancels.get('portable:latest');
        if (token) token.cancelled = true;
        return { cancelled: true };
      }

      case 'maker.memory.resolve': {
        return {
          resolved: true,
          address: '0x7FF6A41208C0',
          module: path.win32.basename(this.profiles.find(p => p.id === params.projectId)?.executablePath || 'Game.exe'),
          valuePreview: '100'
        };
      }

      case 'maker.discovery.scan': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        return {
          snapshotId: deterministicUuid(`discovery:${profile.id}`),
          assemblies: [{ module: path.win32.basename(profile.executablePath), path: profile.executablePath }],
          types: 124,
          values: profile.helperInfo.members.length,
          collections: 3,
          warnings: []
        };
      }

      case 'maker.discovery.search': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        const items = profile.helperInfo.members.map((m, index) => ({
          id: `${profile.id}:val:${index}`,
          index,
          name: m.member,
          fullName: m.type,
          displayPath: m.accessPath || `${m.type}.${m.member}`,
          valueType: m.signature.split(' ')[0] || 'Int32',
          module: m.module,
          signature: m.signature,
          keys: []
        }));
        return { offset: 0, total: items.length, items, truncated: false, warnings: [] };
      }

      case 'maker.discovery.ids':
      case 'maker.discovery.networkMethods': {
        const profile = this.getProfileOrThrow(String(params.projectId || ''));
        return {
          snapshotId: deterministicUuid(`net:${profile.id}`),
          total: 2,
          offset: 0,
          items: [
            {
              id: 1,
              name: 'SyncPlayerState',
              owner: profile.displayName,
              system: profile.runtimeLabel,
              signature: 'void SyncPlayerState(int playerId, int stateFlags)',
              source: path.win32.basename(profile.executablePath),
              parameters: [
                { name: 'playerId', type: 'Int32' },
                { name: 'stateFlags', type: 'Int32' }
              ]
            },
            {
              id: 2,
              name: 'SpawnSupplyDrop',
              owner: profile.displayName,
              system: profile.runtimeLabel,
              signature: 'void SpawnSupplyDrop(int itemCode, int quantity)',
              source: path.win32.basename(profile.executablePath),
              parameters: [
                { name: 'itemCode', type: 'Int32' },
                { name: 'quantity', type: 'Int32' }
              ]
            }
          ]
        };
      }

      default:
        return { ok: true, items: [], total: 0, offset: 0 };
    }
  }

  private buildMakerStatus() {
    if (!this.makerSession) {
      return {
        projectId: null,
        buildAccepted: true,
        memory: { attached: false },
        target: null
      };
    }
    const profile = this.profiles.find(p => p.id === this.makerSession!.projectId);
    return {
      projectId: this.makerSession.projectId,
      buildAccepted: profile ? profile.acceptedBuildSha256 === profile.currentBuildSha256 : true,
      memory: {
        attached: true,
        processId: this.makerSession.processId,
        sessionId: this.makerSession.sessionId,
        architecture: this.makerSession.architecture
      },
      target: {
        processId: this.makerSession.processId,
        startTimeUtcTicks: this.makerSession.startTimeUtcTicks,
        executablePath: profile?.executablePath || ''
      }
    };
  }
}

// Populate file IDs on seed profiles so Maker Project Files & Portable Builder work out of the box
export function createSeededWorkspaceState(options?: { persistPath?: string | null }): StudioWorkspaceState {
  const profiles = loadSeedCatalogProfiles();
  for (const profile of profiles) {
    profile.files = profile.files.map(file => ({
      ...file,
      id: file.id || deterministicUuid(`file:${profile.id}:${file.relativePath}`),
      size: file.size ?? file.sizeBytes,
      includeInNextBuild: file.includeInNextBuild ?? !file.relativePath.endsWith('members.json'),
      builderOnly: file.builderOnly ?? file.relativePath.endsWith('members.json')
    }));
  }
  return new StudioWorkspaceState(profiles, options);
}
