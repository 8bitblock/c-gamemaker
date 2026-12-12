import test from 'node:test';
import assert from 'node:assert/strict';
import {
  buildEngineCatalog,
  buildHelperArtifact,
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
  parseScriptInputs
} from '../host/maker-tools-logic.ts';
import { createSeededWorkspaceState } from '../host/studio-state.ts';

const sampleProject = {
  id: 'ue5-sandbox',
  displayName: 'UE5 Sandbox',
  executablePath: 'C:/Games/UE5Sandbox/Binaries/Win64/UE5Sandbox-Win64-Shipping.exe',
  engine: 'Unreal Engine 5 (DX12)',
  gameKey: 'unreal'
};

test('parseScriptInputs parses Inputs.* and shorthand helpers', () => {
  const code = `
var range = Inputs.Slider("range", 250, 25, 1000, 25, label: "Scan Radius");
var god = Inputs.Toggle("godMode", true, label: "God Mode");
var rarity = Inputs.Choice("rarity", "Epic", new[] { "All", "Epic", "Legendary" }, label: "Rarity");
var label = Inputs.Text("tag", "Loot", label: "Tag");
var step = slider("step", 5, 1, 10, 1);
`;
  const parsed = parseScriptInputs(code);
  assert.equal(parsed.valid, true);
  assert.ok(parsed.parameters.length >= 4);
  assert.equal(parsed.parameters[0].key, 'range');
  assert.equal(parsed.parameters[0].defaultValue, '250');
  assert.ok(parsed.parameters.some(p => p.key === 'godMode'));
  assert.ok(parsed.parameters.some(p => p.key === 'rarity'));
  assert.ok(parsed.parameters.some(p => p.key === 'step'));
});

test('compileCSharpScript catches syntax errors and passes valid scripts', () => {
  const valid = `
Log("Checking player");
Observe("hp", "Health", "100");
`;
  const ok = compileCSharpScript(valid);
  assert.equal(ok.success, true);
  assert.equal(ok.diagnostics.filter(d => d.severity === 'Error').length, 0);

  const broken = `
if (true) {
  Log("unterminated
`;
  const fail = compileCSharpScript(broken);
  assert.equal(fail.success, false);
  assert.ok(fail.diagnostics.some(d => d.severity === 'Error'));
});

test('formatCSharpScript normalizes indentation', () => {
  const raw = 'if (true) {\nLog("hi");\n}\n';
  const formatted = formatCSharpScript(raw);
  assert.match(formatted, /if \(true\) \{\n {2}Log\("hi"\);\n\}/);
});

test('executeScript runs Log, Observe, and Draw commands', () => {
  const code = `
var radius = Inputs.Slider("radius", 80, 10, 200, 10);
Log($"Radius set to {radius}");
Observe("status", "Status", "Active");
Draw.Begin(640, 360);
Draw.Crosshair(320, 180, 10, "#22C55E");
Draw.CornerBox(240, 110, 80, 120, "#EF4444");
Draw.End();
`;
  const result = executeScript(code, sampleProject, { radius: '120' }, true);
  assert.ok(result.logs.some(line => line.includes('120')));
  assert.ok(result.observations.some(obs => obs.key === 'status' && obs.value === 'Active'));
  assert.ok(result.drawingFrame && result.drawingFrame.commands.length >= 2);
});

test('buildEngineCatalog and buildHelperArtifact produce rich engine metadata', () => {
  const catalog = buildEngineCatalog(sampleProject);
  assert.ok(catalog.assemblies.length >= 2);
  assert.ok(catalog.types.length >= 3);
  assert.ok(catalog.ids.length >= 4);
  assert.ok(catalog.networkMethods.length >= 3);
  assert.ok(catalog.helperMembers.length >= 6);

  const artifact = buildHelperArtifact(sampleProject, catalog);
  assert.ok(artifact.dllPath.endsWith('.dll'));
  assert.ok(artifact.generatedSource.includes('namespace'));
  assert.ok(artifact.memberCount >= 6);
});

test('templates, action composer, completions, and signature help work cleanly', () => {
  const templates = getModuleTemplates();
  assert.ok(templates.length >= 7);
  const generated = generateModuleFromTemplate(
    sampleProject,
    { templateId: templates[0].id, name: 'Custom Overlay', hotkey: 'F7' },
    'ue5-helper-v1'
  );
  assert.equal(generated.name, 'Custom Overlay');
  assert.ok(generated.script.length > 40);

  const composed = generateActionComposerControl({
    name: 'Grant Coins',
    kind: 'Script',
    hotkey: 'F8',
    steps: [
      { kind: 'Log', message: 'Granting currency' },
      { kind: 'Observe', key: 'coins', label: 'Coins', value: '99999' },
      { kind: 'SetField', target: 'Player.Gold', value: '99999' }
    ]
  });
  assert.equal(composed.name, 'Grant Coins');
  assert.ok(composed.script.includes('Log('));

  const catalog = buildEngineCatalog(sampleProject);
  const completions = getCompletions('Draw.', 5, catalog);
  assert.ok(completions.items.some(c => c.text === 'CornerBox'));
  const sig = getSignatureHelp('Draw.CornerBox(', 15);
  assert.ok(sig && sig.signatures.length >= 1);
});

test('memory scanner filters exact, increased, and changed cells', () => {
  const mem = createProcessMemory(sampleProject);
  assert.ok(mem.modules.length >= 2);
  assert.ok(mem.cells.length >= 10);

  const first = filterMemoryCells(mem.cells, 'Exact', '100', 'Float32');
  assert.ok(first.length >= 1);

  const target = first[0];
  target.previousValue = target.value;
  target.value = 250;
  const refined = filterMemoryCells(first, 'Increased', '', 'Float32');
  assert.ok(refined.some(c => c.address === target.address));
});

test('studio-state handles full 1:1 Maker RPC workflows end-to-end', async () => {
  const ws = createSeededWorkspaceState({ persistPath: null });
  const lib = (await ws.invokeMakerAsync('maker.library', {})) as {
    profiles: Array<{
      id: string;
      controls: Array<{ id: string; script?: string }>;
      helpers: unknown[];
      adapters: unknown[];
      files: unknown[];
    }>;
  };
  assert.ok(lib.profiles.length >= 4);
  const project = lib.profiles[0];
  const projectId = project.id;
  assert.ok(Array.isArray(project.helpers));
  assert.ok(Array.isArray(project.adapters));
  assert.ok(Array.isArray(project.files));

  // Save control via maker.saveControl alias and compile + offline run
  const saved = (await ws.invokeMakerAsync('maker.saveControl', {
    projectId,
    control: {
      id: 'unit-test-ctrl',
      name: 'Unit Test Control',
      kind: 'Script',
      hotkey: 'F9',
      script: 'Log("Hello from unit test");\nObserve("ut.ok", "Unit Test", "Passed");'
    }
  })) as { controls: Array<{ id: string }> };
  assert.ok(saved.controls.some(c => c.id === 'unit-test-ctrl'));

  const testCode = 'Log("Hello from unit test");\nObserve("ut.ok", "Unit Test", "Passed");';
  const compiled = (await ws.invokeMakerAsync('maker.compile', {
    projectId,
    code: testCode
  })) as { success: boolean; diagnostics: unknown[] };
  assert.equal(compiled.success, true);

  const offlineRun = (await ws.invokeMakerAsync('maker.run', {
    projectId,
    controlId: 'unit-test-ctrl',
    code: testCode,
    offline: true
  })) as { ok?: boolean; started?: boolean };
  assert.ok(offlineRun);

  // Memory scanner: attach -> scan -> results -> write -> refine
  const procs = (await ws.invokeMakerAsync('maker.processes', { projectId })) as Array<{ processId: number }>;
  assert.ok(procs.length >= 1);
  await ws.invokeMakerAsync('maker.attach', { projectId, processId: procs[0].processId });
  const scanRes = (await ws.invokeMakerAsync('maker.memory.scan', {
    projectId,
    comparison: 'Unknown',
    valueKind: 'Float32',
    value: ''
  })) as { scanId: string; total: number };
  assert.ok(scanRes.total >= 1);
  const page = (await ws.invokeMakerAsync('maker.memory.results', {
    projectId,
    scanId: scanRes.scanId,
    offset: 0,
    limit: 50
  })) as { results?: Array<{ address: string }>; items?: Array<{ address: string }> };
  const matches = page.items || page.results || [];
  assert.ok(matches.length >= 1);
  await ws.invokeMakerAsync('maker.memory.write', {
    projectId,
    address: matches[0].address,
    valueKind: 'Float32',
    value: '777'
  });
  const refined = (await ws.invokeMakerAsync('maker.memory.refine', {
    projectId,
    comparison: 'Exact',
    valueKind: 'Float32',
    value: '777'
  })) as { total: number };
  assert.ok(refined.total >= 1);

  // Discovery: scan + search + IDs + network methods
  const disc = (await ws.invokeMakerAsync('maker.discovery.scan', { projectId })) as { types: number; values: number };
  assert.ok(disc.types >= 3);
  assert.ok(disc.values >= 3);
  const searchTypes = (await ws.invokeMakerAsync('maker.discovery.search', { projectId, category: 'types', query: '' })) as { items: unknown[] };
  assert.ok(searchTypes.items.length >= 3);
  const ids = (await ws.invokeMakerAsync('maker.discovery.ids', { projectId, query: '' })) as { items: unknown[] };
  assert.ok(ids.items.length >= 4);
  const net = (await ws.invokeMakerAsync('maker.discovery.networkMethods', { projectId, query: '' })) as { methods: unknown[] };
  assert.ok(net.methods.length >= 3);

  // C# Debugger: attach -> threads -> stack -> locals -> detach
  const dbg = (await ws.invokeMakerAsync('maker.debug.attach', { projectId, processId: procs[0].processId })) as { state: { status: string; processId: number } };
  assert.equal(dbg.state.status, 'Stopped');
  const threads = (await ws.invokeMakerAsync('maker.debug.threads', { projectId })) as unknown[];
  assert.ok(threads.length >= 1);
  const stack = (await ws.invokeMakerAsync('maker.debug.stack', { projectId, threadId: 101 })) as unknown[];
  assert.ok(stack.length >= 1);
  const locals = (await ws.invokeMakerAsync('maker.debug.locals', { projectId, threadId: 101, frameIndex: 0 })) as unknown[];
  assert.ok(locals.length >= 1);
  await ws.invokeMakerAsync('maker.debug.detach', { projectId });

  // Portable EXE build
  const build = (await ws.invokeMakerAsync('maker.build.create', {
    projectId,
    outputPath: 'C:/Builds/UE5Sandbox-Trainer.exe'
  })) as { buildId: string; exePath: string };
  assert.ok(build.buildId);
  assert.ok(build.exePath.endsWith('.exe'));

  // Delete control cleanly
  await ws.invokeMakerAsync('maker.deleteControl', { projectId, controlId: 'unit-test-ctrl' });
});
