import fs from 'node:fs';
import path from 'node:path';
import type { StudioProjectProfile } from './catalog-loader.ts';
import type { ResilientExportManifest } from './update-resilience.ts';

export interface PersistedWorkspaceSnapshot {
  schemaVersion: 1;
  savedAt: string;
  profiles: StudioProjectProfile[];
  exportManifests: Record<string, ResilientExportManifest>;
  overlayPreferences: {
    appearance: string;
    lockToGame: boolean;
    menuSize: string;
    revision: number;
  };
  overlayShortcuts: Record<string, { hotkey: string; defaultHotkey: string; customHotkey: boolean }>;
  portableBuildSettings: {
    outputPath: string;
    projectIds: string[];
    selectedFileIds: Record<string, string[]>;
    autoRebindOnGameUpdate: boolean;
    helperPolicy: 'auto-rebind' | 'hybrid-cache' | 'strict-pinned';
  };
}

export interface DownloadableArtifact {
  id: string;
  fileName: string;
  contentType: string;
  content: string;
  sizeBytes: number;
  createdAt: string;
}

export function sanitizeDownloadFilename(rawName: string, fallback = 'trainer-package.json'): string {
  const base = path.basename(String(rawName || '').replaceAll('\\', '/')).trim();
  const cleaned = base.replace(/[^A-Za-z0-9._-]+/g, '-').replace(/^-+|-+$/g, '');
  return cleaned || fallback;
}

export function loadPersistedWorkspace(filePath: string): PersistedWorkspaceSnapshot | null {
  try {
    if (!fs.existsSync(filePath)) return null;
    const raw = fs.readFileSync(filePath, 'utf8');
    const parsed = JSON.parse(raw) as Partial<PersistedWorkspaceSnapshot>;
    if (!parsed || parsed.schemaVersion !== 1 || !Array.isArray(parsed.profiles) || parsed.profiles.length === 0) {
      return null;
    }
    return parsed as PersistedWorkspaceSnapshot;
  } catch {
    return null;
  }
}

export function savePersistedWorkspace(filePath: string, snapshot: PersistedWorkspaceSnapshot): void {
  const dir = path.dirname(filePath);
  fs.mkdirSync(dir, { recursive: true });
  const tempPath = `${filePath}.${process.pid}.tmp`;
  fs.writeFileSync(tempPath, JSON.stringify(snapshot, null, 2), 'utf8');
  fs.renameSync(tempPath, filePath);
}

/**
 * Merges persisted user profiles with seed catalog profiles so newly created/edited controls
 * survive restarts while keeping base64 game icons intact if omitted from disk snapshots.
 */
export function mergePersistedWithSeedProfiles(
  seedProfiles: StudioProjectProfile[],
  persistedProfiles: StudioProjectProfile[]
): StudioProjectProfile[] {
  const seedById = new Map(seedProfiles.map(p => [p.id, p]));
  const merged: StudioProjectProfile[] = [];
  const seen = new Set<string>();

  for (const saved of persistedProfiles) {
    const seed = seedById.get(saved.id);
    merged.push({
      ...(seed ? structuredClone(seed) : {}),
      ...structuredClone(saved),
      iconDataUrl: saved.iconDataUrl || seed?.iconDataUrl || ''
    } as StudioProjectProfile);
    seen.add(saved.id);
  }

  for (const seed of seedProfiles) {
    if (!seen.has(seed.id)) {
      merged.push(structuredClone(seed));
    }
  }

  return merged;
}

/**
 * Produces a complete, self-contained update-proof trainer package JSON document ready for download.
 */
export function buildUpdateProofExportDocument(
  profile: StudioProjectProfile,
  manifest: ResilientExportManifest
): { fileName: string; content: string; sizeBytes: number } {
  const payload = {
    format: 'trainer-studio-update-proof-package',
    schemaVersion: 2,
    exportedAt: new Date().toISOString(),
    project: {
      id: profile.id,
      gameKey: profile.gameKey,
      displayName: profile.displayName,
      executablePath: profile.executablePath,
      runtimeLabel: profile.runtimeLabel,
      runtimeKind: profile.runtimeKind,
      architecture: profile.architecture
    },
    autoRebindManifest: manifest,
    controls: profile.controls.map(ctrl => ({
      id: ctrl.id,
      name: ctrl.name,
      kind: ctrl.kind,
      hotkey: ctrl.hotkey,
      timeoutSeconds: ctrl.timeoutSeconds,
      parameters: ctrl.parameters,
      script: ctrl.script,
      disableScript: ctrl.disableScript
    })),
    helperPreview: profile.helperInfo.generatedSource || ''
  };

  const content = JSON.stringify(payload, null, 2);
  const slug = profile.gameKey || sanitizeDownloadFilename(profile.displayName, 'trainer').toLowerCase();
  const fileName = sanitizeDownloadFilename(`${slug}.trainerproj.json`, 'trainer.trainerproj.json');
  return {
    fileName,
    content,
    sizeBytes: Buffer.byteLength(content, 'utf8')
  };
}
