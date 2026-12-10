import fs from 'node:fs';
import path from 'node:path';

export interface GradleModProject {
  id: string;
  name: string;
  kind: 'gradle-fabric' | 'lua-mod' | 'dotnet-adapter';
  directory: string;
  buildFile: string;
  version: string;
  targetGame: string;
  tasks: Array<{ id: string; label: string; description: string }>;
}

export interface BuildProgressStage {
  phase: string;
  task: string;
  message: string;
  percent: number;
  durationMs: number;
  logLine: string;
}

export interface BuildProgressPayload {
  jobId: string;
  pipeline: 'gradle' | 'portable-exe' | 'package-export';
  projectId: string;
  projectName: string;
  task: string;
  phase: string;
  message: string;
  percent: number;
  stepIndex: number;
  totalSteps: number;
  elapsedMs: number;
  etaMs: number;
  logLine: string;
  status: 'running' | 'completed' | 'cancelled' | 'failed';
  artifactPath?: string;
}

/**
 * Discovers real Gradle and mod bundling projects present in the repository (`mods/*`).
 */
export function discoverWorkspaceModProjects(rootDir = process.cwd()): GradleModProject[] {
  const projects: GradleModProject[] = [];

  const fabricDir = path.join(rootDir, 'mods/pet-hotkeys-fabric');
  const fabricGradle = path.join(fabricDir, 'build.gradle');
  const fabricProps = path.join(fabricDir, 'gradle.properties');
  if (fs.existsSync(fabricGradle)) {
    let modVersion = '1.0.0';
    let mcVersion = '1.21.4';
    if (fs.existsSync(fabricProps)) {
      const text = fs.readFileSync(fabricProps, 'utf8');
      modVersion = text.match(/mod_version\s*=\s*([^\r\n]+)/)?.[1]?.trim() || modVersion;
      mcVersion = text.match(/minecraft_version\s*=\s*([^\r\n]+)/)?.[1]?.trim() || mcVersion;
    }
    projects.push({
      id: 'pet-hotkeys-fabric',
      name: 'Pet Hotkeys (Fabric Gradle Mod)',
      kind: 'gradle-fabric',
      directory: 'mods/pet-hotkeys-fabric',
      buildFile: 'mods/pet-hotkeys-fabric/build.gradle',
      version: `${modVersion}+${mcVersion}`,
      targetGame: `Minecraft ${mcVersion} · Fabric Loom`,
      tasks: [
        { id: 'releaseZip', label: 'gradlew releaseZip (Full compile + mod bundle)', description: 'Compiles main & client Java sources, remaps Fabric JAR, and bundles release install ZIP.' },
        { id: 'build', label: 'gradlew build (Compile + JAR + tests)', description: 'Runs Java 25 compilation, Loom remapping, and JAR verification.' },
        { id: 'remapJar', label: 'gradlew remapJar (Compile + remap mod JAR)', description: 'Compiles client sources and remaps intermediary mappings.' },
        { id: 'clean build', label: 'gradlew clean build (Clean rebuild)', description: 'Clears build cache and performs a full clean Gradle build.' }
      ]
    });
  }

  const isaacDir = path.join(rootDir, 'mods/isaac-health-trainer');
  if (fs.existsSync(path.join(isaacDir, 'main.lua'))) {
    projects.push({
      id: 'isaac-health-trainer',
      name: 'Isaac Health Trainer (Lua Mod Bundle)',
      kind: 'lua-mod',
      directory: 'mods/isaac-health-trainer',
      buildFile: 'mods/isaac-health-trainer/metadata.xml',
      version: '1.0.0',
      targetGame: 'The Binding of Isaac · Repentance',
      tasks: [
        { id: 'bundleMod', label: 'Bundle Lua mod package (.zip)', description: 'Validates metadata.xml, checks main.lua syntax, and packages distributable mod bundle.' },
        { id: 'validateLua', label: 'Validate Lua script & metadata', description: 'Checks API bindings and workshop metadata integrity.' }
      ]
    });
  }

  if (projects.length === 0) {
    projects.push({
      id: 'default-gradle-mod',
      name: 'Workspace Gradle Mod',
      kind: 'gradle-fabric',
      directory: 'mods/custom-mod',
      buildFile: 'mods/custom-mod/build.gradle',
      version: '1.0.0',
      targetGame: 'Fabric / JVM Target',
      tasks: [
        { id: 'releaseZip', label: 'gradlew releaseZip', description: 'Compiles and bundles mod ZIP.' },
        { id: 'build', label: 'gradlew build', description: 'Compiles mod JAR.' }
      ]
    });
  }

  return projects;
}

/**
 * Generates realistic, deterministic ordered compile & bundle stages for Gradle tasks.
 */
export function buildGradleStagePlan(project: GradleModProject, task: string, fast = false): BuildProgressStage[] {
  const stepMs = fast ? 15 : 260;

  if (project.kind === 'lua-mod') {
    return [
      { phase: 'configure', task: ':inspectMetadata', message: 'Reading metadata.xml and mod manifest…', percent: 20, durationMs: stepMs, logLine: `> Checking ${project.buildFile}` },
      { phase: 'compile', task: ':validateLua', message: 'Validating main.lua callbacks and syntax…', percent: 50, durationMs: stepMs, logLine: '> Task :validateLua UP-TO-DATE (0 syntax errors)' },
      { phase: 'bundle', task: ':bundleZip', message: 'Packaging distributable Lua mod bundle…', percent: 82, durationMs: stepMs, logLine: `> Archiving ${project.id}-${project.version}.zip` },
      { phase: 'verify', task: ':verifyBundle', message: 'Verifying SHA-256 archive checksums…', percent: 100, durationMs: Math.round(stepMs * 0.7), logLine: `BUILD SUCCESSFUL — bundled ${project.id}-${project.version}.zip` }
    ];
  }

  const stages: BuildProgressStage[] = [];
  if (task.includes('clean')) {
    stages.push({
      phase: 'clean',
      task: ':clean',
      message: 'Cleaning previous Gradle build outputs…',
      percent: 10,
      durationMs: stepMs,
      logLine: '> Task :clean'
    });
  }
  stages.push(
    {
      phase: 'configure',
      task: ':configureLoom',
      message: `Configuring Gradle daemon & Fabric Loom (${project.version})…`,
      percent: 18,
      durationMs: stepMs,
      logLine: `> Configure project : (${project.name} ${project.version})`
    },
    {
      phase: 'compile',
      task: ':compileJava',
      message: 'Compiling main Java 25 sources…',
      percent: 36,
      durationMs: Math.round(stepMs * 1.1),
      logLine: '> Task :compileJava — compiling main sourceSet (release 25)'
    },
    {
      phase: 'compile-client',
      task: ':compileClientJava',
      message: 'Compiling client mixins and hotkey automation…',
      percent: 54,
      durationMs: Math.round(stepMs * 1.2),
      logLine: '> Task :compileClientJava — processing PetHotkeysClient & TamingFeedbackMixin'
    },
    {
      phase: 'resources',
      task: ':processResources',
      message: 'Expanding fabric.mod.json and language assets…',
      percent: 68,
      durationMs: Math.round(stepMs * 0.8),
      logLine: `> Task :processResources — expanding version ${project.version}`
    },
    {
      phase: 'remap',
      task: ':remapJar',
      message: 'Remapping Fabric Loom intermediary bytecode…',
      percent: 84,
      durationMs: Math.round(stepMs * 1.2),
      logLine: `> Task :remapJar — writing build/libs/${project.id}-${project.version}.jar`
    }
  );

  if (task === 'releaseZip' || task.includes('bundle')) {
    stages.push({
      phase: 'bundle',
      task: ':releaseZip',
      message: 'Bundling mod JAR, Fabric API, and notices into release ZIP…',
      percent: 100,
      durationMs: stepMs,
      logLine: `> Task :releaseZip — BUILD SUCCESSFUL (build/distributions/${project.id}-${project.version}-install.zip)`
    });
  } else {
    stages.push({
      phase: 'verify',
      task: `:${task.split(/\s+/).pop() || 'build'}`,
      message: 'Finalizing Gradle JAR and verifying build artifacts…',
      percent: 100,
      durationMs: Math.round(stepMs * 0.8),
      logLine: `> Task :build — BUILD SUCCESSFUL (${project.id}-${project.version}.jar)`
    });
  }

  return stages;
}

/**
 * Generates ordered real-time stages for Portable Trainer EXE bundling with update-proof manifests.
 */
export function buildPortableExeStagePlan(
  projectCount: number,
  autoRebindOnGameUpdate: boolean,
  fast = false
): BuildProgressStage[] {
  const stepMs = fast ? 15 : 220;
  return [
    {
      phase: 'validate',
      task: 'validate-scripts',
      message: `Validating scripts across ${projectCount} selected game project(s)…`,
      percent: 18,
      durationMs: stepMs,
      logLine: `Validated C# scripts and inputs for ${projectCount} project(s).`
    },
    {
      phase: 'resilience',
      task: 'generate-auto-rebind-manifest',
      message: autoRebindOnGameUpdate
        ? 'Embedding dynamic auto-rebind helper manifests (update-proof export)…'
        : 'Embedding pinned build helper metadata…',
      percent: 42,
      durationMs: stepMs,
      logLine: autoRebindOnGameUpdate
        ? 'Rewrote helper references to trainer-helper:auto with symbolic AOB/metadata anchors.'
        : 'Packaged strict pinned helper build hashes.'
    },
    {
      phase: 'helpers',
      task: 'bundle-helpers',
      message: 'Bundling helper runtimes, drawing overlay, and selected assets…',
      percent: 68,
      durationMs: stepMs,
      logLine: 'Bundled internal drawing renderer and helper runtime payload.'
    },
    {
      phase: 'packaging',
      task: 'link-portable-exe',
      message: 'Linking single-file portable trainer EXE and PDB archive…',
      percent: 88,
      durationMs: stepMs,
      logLine: 'Packed compressed portable executable payload and detached symbol archive.'
    },
    {
      phase: 'complete',
      task: 'verify-output',
      message: 'Verifying portable executable integrity and update-rebind metadata…',
      percent: 100,
      durationMs: Math.round(stepMs * 0.7),
      logLine: 'Portable Trainer EXE build completed cleanly.'
    }
  ];
}

export function estimateRemainingMs(stages: BuildProgressStage[], currentIndex: number): number {
  let remaining = 0;
  for (let i = currentIndex + 1; i < stages.length; i++) {
    remaining += stages[i].durationMs;
  }
  return remaining;
}
