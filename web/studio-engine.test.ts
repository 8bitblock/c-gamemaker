import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { deterministicUuid, loadSeedCatalogProfiles } from './catalog-loader.ts';
import {
  compileCSharpScript,
  createInitialGameSimulationState,
  parseCSharpInputDeclarations,
  signatureHelpCSharpScript,
  simulateCSharpScriptExecution
} from './csharp-script-tools.ts';
import {
  MODULE_TEMPLATES,
  generateHelperForProfile,
  generateModuleFromTemplate,
  generateVisualActionControl,
  inferMethodDetails
} from './authoring-codegen.ts';
import { createSeededWorkspaceState } from './studio-state.ts';
import {
  expandShorthandScript,
  formatTrainerScript,
  projectWorldToScreen
} from './script-dsl.ts';
import {
  createResilientExportManifest,
  rebindExportedHelperForGameUpdate,
  rewriteScriptForUpdateResilience
} from './update-resilience.ts';
import { discoverWorkspaceModProjects } from './build-pipeline.ts';

const UUID_V4_REGEX = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;

test('catalog loader extracts all 9 real games, 190 built-in modules, and enriched helper members', () => {
  const profiles = loadSeedCatalogProfiles();
  assert.equal(profiles.length, 9);

  const totalControls = profiles.reduce((sum, p) => sum + p.controls.length, 0);
  assert.equal(totalControls, 190);

  for (const profile of profiles) {
    assert.match(profile.id, UUID_V4_REGEX);
    assert.ok(profile.iconDataUrl.startsWith('data:image/png;base64,'), `${profile.displayName} should include its base64 PNG icon`);
    assert.ok(profile.controls.length > 0, `${profile.displayName} should have controls`);
    assert.ok(profile.helperInfo.members.length >= 4, `${profile.displayName} should have enriched helper members`);
    assert.ok(profile.helperInfo.generatedSource?.includes('namespace TrainerHelper'), `${profile.displayName} should have C# helper preview`);
    assert.ok(profile.helpers.length >= 1 && Boolean(profile.helpers[0].className), `${profile.displayName} should expose structured helper definitions`);
    for (const control of profile.controls) {
      assert.match(control.id, UUID_V4_REGEX);
      assert.ok(control.script.length > 10, `${profile.displayName} -> ${control.name} should have real C# script source`);
    }
  }
});

test('deterministicUuid produces stable v4-compliant UUIDs', () => {
  const first = deterministicUuid('trainer-studio:project:terraria');
  const second = deterministicUuid('trainer-studio:project:terraria');
  assert.equal(first, second);
  assert.match(first, UUID_V4_REGEX);
});

test('parseCSharpInputDeclarations parses Slider, Number, Text, Toggle, and Choice inputs', () => {
  const code = `
    // Commented out declaration should be ignored:
    // var ignored = Inputs.Text("ignored", "nope");
    var amount = Inputs.Slider<int>("amount", 50, 1, 400, 5, label: "Bonus life");
    var tag = Inputs.Text("tag", "Alpha", label: "Player tag");
    var godMode = Inputs.Toggle("godMode", true, label: "Invulnerable");
    var mode = Inputs.Choice("mode", "Fast", new[] { "Normal", "Fast", "Turbo" }, label: "Speed mode");
    var count = Inputs.Number<int>("count", 12, label: "Spawn count");
  `;
  const result = parseCSharpInputDeclarations(code);
  assert.equal(result.scriptDefinesInputs, true);
  assert.equal(result.parameters.length, 5);

  const slider = result.parameters.find(p => p.key === 'amount');
  assert.ok(slider);
  assert.equal(slider.useSlider, true);
  assert.equal(slider.defaultValue, '50');
  assert.equal(slider.minimum, '1');
  assert.equal(slider.maximum, '400');
  assert.equal(slider.step, '5');
  assert.equal(slider.label, 'Bonus life');

  const choice = result.parameters.find(p => p.key === 'mode');
  assert.ok(choice);
  assert.equal(choice.kind, 'Choice');
  assert.deepEqual(choice.choices.map(c => c.value), ['Normal', 'Fast', 'Turbo']);
});

test('compileCSharpScript catches syntax errors and passes valid built-in C# scripts', () => {
  const bad = compileCSharpScript('var x = Inputs.Number<int>("amount", 10;\nLog("unclosed");');
  assert.equal(bad.success, false);
  assert.ok(bad.diagnostics.length > 0);

  const profiles = loadSeedCatalogProfiles();
  const terraria = profiles.find(p => p.gameKey === 'terraria')!;
  for (const ctrl of terraria.controls) {
    const res = compileCSharpScript(ctrl.script);
    assert.equal(res.success, true, `Expected ${ctrl.name} to compile cleanly, got: ${JSON.stringify(res.diagnostics)}`);
  }
});

test('simulateCSharpScriptExecution updates live game state and evaluates custom ReportState, .ToString, and ternaries', () => {
  const state = createInitialGameSimulationState();
  assert.equal(state.baseLife, 400);

  const addLife = simulateCSharpScriptExecution({
    gameKey: 'terraria',
    projectName: 'Terraria',
    controlSlug: 'add-max-life',
    controlName: 'Add max life',
    code: 'int amount = Inputs.Slider<int>("amount", 20, 1, 400, 1, "Max life to add");',
    parameters: [
      {
        key: 'amount',
        label: 'Max life to add',
        kind: 'Number',
        valueKind: 'Int32',
        defaultValue: '20',
        minimum: '1',
        maximum: '400',
        step: '1',
        useSlider: true,
        choices: []
      }
    ],
    inputs: { amount: '60' },
    gameState: state
  });

  assert.equal(state.baseLife, 460);
  assert.equal(addLife.observations[0].value, '460');

  const custom = simulateCSharpScriptExecution({
    gameKey: 'custom',
    projectName: 'My Game',
    controlName: 'Custom check',
    code: `
      var labelText = Inputs.Text("note", "Nominal", label: "Note");
      var amount = Inputs.Number<int>("amount", 20, label: "Amount");
      Log($"Status is {labelText}{(before + amount > 500 ? " (capped at 500)" : "")}");
      ReportState("custom.note", "Custom status", $"{labelText}", "Test harness");
      ReportState("custom.life", "Base life", after.ToString(CultureInfo.InvariantCulture), "Test harness");
    `,
    parameters: [
      { key: 'note', label: 'Note', kind: 'Text', valueKind: 'String', defaultValue: 'Nominal', choices: [] },
      { key: 'amount', label: 'Amount', kind: 'Number', valueKind: 'Int32', defaultValue: '20', choices: [] }
    ],
    inputs: { note: 'Verified 100%', amount: '20' },
    gameState: state,
    offline: true
  });

  assert.deepEqual(custom.logs, ['Status is Verified 100%']);
  assert.equal(custom.observations[0].key, 'custom.note');
  assert.equal(custom.observations[0].value, 'Verified 100%');
  assert.equal(custom.observations[1].key, 'custom.life');
  assert.equal(custom.observations[1].value, '460');

  const sig = signatureHelpCSharpScript('ReportState("k", "lbl", ', 24);
  assert.ok(sig);
  assert.equal(sig.activeParameter, 2);
});

test('Seed controls match maker.inputs.preview identically and maker.run evaluates Add max life offline cleanly', () => {
  const workspace = createSeededWorkspaceState();
  const terrariaId = deterministicUuid('trainer-studio:project:terraria');
  const library = workspace.invokeMaker('maker.library').result as {
    profiles: Array<{
      id: string;
      controls: Array<{
        name: string;
        script: string;
        disableScript: string;
        parameters: unknown[];
        scriptDefinesInputs?: boolean;
      }>;
    }>;
  };
  const terraria = library.profiles.find(p => p.id === terrariaId)!;

  for (const ctrl of terraria.controls) {
    const preview = workspace.invokeMaker('maker.inputs.preview', {
      code: ctrl.script,
      disableCode: ctrl.disableScript,
      parameters: ctrl.parameters,
      scriptDefinesInputs: Boolean(ctrl.scriptDefinesInputs)
    }).result as { parameters: unknown[]; scriptDefinesInputs: boolean };

    assert.equal(
      JSON.stringify(preview.parameters),
      JSON.stringify(ctrl.parameters),
      `Control "${ctrl.name}" parameters should remain byte-identical after maker.inputs.preview so Maker shows Saved`
    );
  }

  const addMaxLife = terraria.controls.find(c => c.name === 'Add max life')!;
  const offlineRun = workspace.invokeMaker('maker.run', {
    projectId: terrariaId,
    code: addMaxLife.script,
    parameters: addMaxLife.parameters,
    inputs: { amount: '20' },
    offline: true
  });
  const obsEvent = offlineRun.events.find(e => e.name === 'script.observation') as
    | { data: { key: string; value: string } }
    | undefined;
  assert.ok(obsEvent);
  assert.equal(obsEvent.data.key, 'terraria.maxlife');
  assert.equal(obsEvent.data.value, '420');
});

test('Enhanced helper generation builds rich API surface, supports options/rebuilds, and infers method signatures', () => {
  const profiles = loadSeedCatalogProfiles();
  const bloons = profiles.find(p => p.gameKey === 'bloons')!;
  const addCashMember = bloons.helperInfo.members.find(m => m.member === 'AddCash')!;
  const detail = inferMethodDetails(addCashMember);
  assert.ok(detail);
  assert.equal(detail.returnType, 'void');
  assert.equal(detail.parameters.length, 1);
  assert.equal(detail.parameters[0].type, 'double');
  assert.equal(detail.parameters[0].name, 'amount');

  const generated = generateHelperForProfile(bloons, bloons.helpers, {
    forceRebuild: true,
    starterStyle: 'toggle',
    includeMethods: true,
    includeCollections: true
  });
  assert.equal(generated.reused, false);
  assert.ok(generated.generatedSource.includes('namespace TrainerHelper'));
  assert.equal(generated.starterControl.kind, 'ScriptToggle');
  assert.equal(compileCSharpScript(generated.starterControl.script).success, true);
  assert.equal(compileCSharpScript(generated.starterControl.disableScript).success, true);

  // Also verify via StudioWorkspaceState RPCs
  const workspace = createSeededWorkspaceState();
  const sourceRes = workspace.invokeMaker('maker.helper.source', { projectId: bloons.id }).result as {
    generatedSource: string;
    memberCount: number;
  };
  assert.ok(sourceRes.memberCount >= 5);
  assert.ok(sourceRes.generatedSource.includes('BloonsTD6Game'));

  const rebuildRes = workspace.invokeMaker('maker.helper', {
    projectId: bloons.id,
    forceRebuild: true,
    starterStyle: 'slider',
    includeMethods: true
  });
  assert.ok(rebuildRes.events.some(e => e.name === 'maker.helper.progress'));
  const rebuilt = rebuildRes.result as { starter: { script: string }; helper: { artifactId: string } };
  assert.ok(
    rebuilt.starter.script.includes('#r "trainer-helper:auto:bloons"') ||
    rebuilt.starter.script.includes(`#r "trainer-helper:${rebuilt.helper.artifactId}"`)
  );
  assert.equal(compileCSharpScript(rebuilt.starter.script).success, true);
});

test('All 10 module templates compile cleanly, run offline, and save into workspace projects', () => {
  const profiles = loadSeedCatalogProfiles();
  const terraria = profiles.find(p => p.gameKey === 'terraria')!;
  const simState = createInitialGameSimulationState();

  assert.equal(MODULE_TEMPLATES.length, 10);
  for (const tpl of MODULE_TEMPLATES) {
    const generated = generateModuleFromTemplate(terraria, {
      templateId: tpl.id,
      name: `Test ${tpl.name}`,
      hotkey: 'Ctrl+Shift+F9'
    });
    const compiledOn = compileCSharpScript(generated.script);
    assert.equal(compiledOn.success, true, `Template ${tpl.id} On script should compile cleanly`);
    if (generated.kind === 'ScriptToggle') {
      const compiledOff = compileCSharpScript(generated.disableScript);
      assert.equal(compiledOff.success, true, `Template ${tpl.id} Off script should compile cleanly`);
    }
    const sim = simulateCSharpScriptExecution({
      gameKey: terraria.gameKey,
      projectName: terraria.displayName,
      controlName: generated.name,
      code: generated.script,
      parameters: generated.parameters,
      gameState: simState,
      offline: true
    });
    assert.ok(sim.logs.length > 0 && sim.observations.length > 0, `Template ${tpl.id} should emit logs and observations`);
  }

  // Test Maker template RPCs & member-to-module generation end-to-end
  const workspace = createSeededWorkspaceState();
  const listRes = workspace.invokeMaker('maker.templates.list', { projectId: terraria.id }).result as {
    templates: unknown[];
    members: Array<{ member: string; accessPath: string; kind: string }>;
  };
  assert.equal(listRes.templates.length, 10);
  assert.ok(listRes.members.length >= 7);

  const created = workspace.invokeMaker('maker.templates.create', {
    projectId: terraria.id,
    saveImmediately: true,
    request: {
      templateId: 'freeze-toggle',
      name: 'Freeze Max Life',
      targetAccessPath: 'me.statLife',
      targetMemberName: 'statLife',
      defaultValue: '500',
      offValue: '400'
    }
  }).result as { saved: boolean; control: { name: string; kind: string }; profile: { controls: unknown[] } };

  assert.equal(created.saved, true);
  assert.equal(created.control.name, 'Freeze Max Life');
  assert.equal(created.control.kind, 'ScriptToggle');
  assert.equal(created.profile.controls.length, 25);

  const fromMember = workspace.invokeMaker('maker.helper.createModule', {
    projectId: terraria.id,
    member: { member: 'tileRangeX', accessPath: 'me.tileRangeX', kind: 'Field' },
    action: 'add'
  }).result as { control: { name: string; script: string } };
  assert.equal(fromMember.control.name, 'Add tileRangeX');
  assert.equal(compileCSharpScript(fromMember.control.script).success, true);
});

test('Action Composer and Custom Helper Recipes generate valid, compilable C# controls', () => {
  const workspace = createSeededWorkspaceState();
  const terrariaId = deterministicUuid('trainer-studio:project:terraria');
  const ctx = workspace.invokeMaker('maker.authoring.context', { projectId: terrariaId }).result as {
    helpers: Array<{ id: string; className: string; fields: Array<{ id: string; name: string; valueKind: string }> }>;
    builtInTemplates: string[];
  };
  assert.ok(ctx.helpers.length >= 1);
  assert.ok(ctx.helpers[0].fields.length >= 3);
  assert.ok(ctx.builtInTemplates.includes('On / Off toggle'));

  const field = ctx.helpers[0].fields[0];
  const generatedVisual = workspace.invokeMaker('maker.authoring.generate', {
    projectId: terrariaId,
    name: 'Visual Life Boost',
    timeoutSeconds: 30,
    parameters: [
      { key: 'bonus', label: 'Bonus', kind: 'Number', valueKind: 'Int32', defaultValue: '50', minimum: '1', maximum: '200', step: '5', useSlider: true, choices: [] }
    ],
    definition: {
      isToggle: true,
      fields: [field],
      onSteps: [
        { id: '1', kind: 'Add', fieldId: field.id, value: { kind: 'Parameter', value: 'bonus' } },
        { id: '2', kind: 'ReportState', key: 'visual.life', label: 'Visual Life', value: { kind: 'Parameter', value: 'bonus' }, subject: 'Composer' }
      ],
      offSteps: [
        { id: '3', kind: 'Set', fieldId: field.id, value: { kind: 'Literal', value: '400' } }
      ]
    }
  }).result as { name: string; kind: string; script: string; disableScript: string };

  assert.equal(generatedVisual.name, 'Visual Life Boost');
  assert.equal(generatedVisual.kind, 'ScriptToggle');
  assert.equal(compileCSharpScript(generatedVisual.script).success, true);
  assert.equal(compileCSharpScript(generatedVisual.disableScript).success, true);

  // Custom Helper Recipes build + control creation
  const builtHelper = workspace.invokeMaker('maker.authoring.helper.build', {
    projectId: terrariaId,
    helper: {
      id: deterministicUuid('custom-helper-test'),
      className: 'CustomTerrariaStats',
      fields: [
        {
          id: deterministicUuid('custom-field-1'),
          name: 'DefenseBonus',
          valueKind: 'Int32',
          recipe: { kind: 'ModuleOffset', module: 'Terraria.exe', offset: '0x2080', pointerOffsets: [] }
        }
      ]
    }
  }).result as { build: { dllPath: string; sourceCode: string }; reference: string; starter: { script: string } };

  assert.ok(builtHelper.build.dllPath.includes('TrainerHelper.CustomTerrariaStats.dll'));
  assert.ok(builtHelper.build.sourceCode.includes('public int DefenseBonus'));
  assert.ok(builtHelper.reference.startsWith('trainer-helper:'));
  assert.equal(compileCSharpScript(builtHelper.starter.script).success, true);

  const customControl = workspace.invokeMaker('maker.authoring.helper.control', {
    projectId: terrariaId,
    helper: {
      id: deterministicUuid('custom-helper-test'),
      className: 'CustomTerrariaStats',
      fields: [{ id: 'f1', name: 'DefenseBonus', valueKind: 'Int32' }]
    },
    action: 'Freeze',
    fieldId: 'f1',
    value: '999',
    alternateValue: '0'
  }).result as { kind: string; script: string; disableScript: string };

  assert.equal(customControl.kind, 'ScriptToggle');
  assert.equal(compileCSharpScript(customControl.script).success, true);
  assert.equal(compileCSharpScript(customControl.disableScript).success, true);

  // Also test pure generateVisualActionControl directly
  const profiles = loadSeedCatalogProfiles();
  const pure = generateVisualActionControl(profiles[0], {
    name: 'Pure Check',
    parameters: [],
    definition: { fields: [], onSteps: [{ id: 's1', kind: 'Log', value: { kind: 'Literal', value: 'Hi' } }], offSteps: [] }
  });
  assert.equal(compileCSharpScript(pure.script).success, true);
});

test('StudioWorkspaceState synchronizes Launcher execution and Maker publish lifecycle end-to-end', () => {
  const workspace = createSeededWorkspaceState();
  const lib = workspace.invokeLauncher('library').result as { trainers: Array<{ id: string; name: string; controlCount: number }> };
  assert.equal(lib.trainers.length, 9);

  const terraria = lib.trainers.find(t => t.name === 'Terraria')!;
  assert.equal(terraria.controlCount, 24);

  // Launch -> Attach -> Activate Inspect player in Launcher
  workspace.invokeLauncher('launch', { id: terraria.id });
  const attachedStatus = workspace.invokeLauncher('attach', { id: terraria.id }).result as { memory: { attached: boolean; processId: number } };
  assert.equal(attachedStatus.memory.attached, true);

  const detail = workspace.invokeLauncher('open', { id: terraria.id }).result as { controls: Array<{ id: string; name: string }> };
  const inspectControl = detail.controls.find(c => c.name === 'Inspect player')!;
  const activation = workspace.invokeLauncher('activate', { id: terraria.id, controlId: inspectControl.id });
  assert.ok(activation.events.some(e => e.name === 'launcher.scriptObservation'));
  assert.ok(activation.events.some(e => e.name === 'launcher.scriptRun'));

  // Add a 25th control in Maker -> Publish -> Confirm Launcher receives 25 controls
  workspace.invokeMaker('maker.saveControl', {
    projectId: terraria.id,
    control: {
      id: deterministicUuid('test-new-control'),
      name: 'Boost jump speed',
      kind: 'Script',
      valueKind: 'Int32',
      recipe: { kind: 'Absolute', address: 0, module: '', offset: 0, pointerOffsets: [], pattern: '', patternOffset: 0, patternRelative32: false, sessionId: null },
      value: '100',
      minimum: 0,
      maximum: 100,
      step: 1,
      intervalMs: 100,
      hotkey: 'Ctrl+Shift+J',
      script: 'var boost = Inputs.Slider<int>("boost", 15, 1, 50, 1, "Jump boost");\nLog($"Jump boost +{boost}");\nReportState("terraria.jump", "Jump boost", $"+{boost}", "Local player");',
      disableScript: '',
      timeoutSeconds: 30,
      parameters: []
    }
  });
  workspace.invokeMaker('maker.publish', { projectId: terraria.id });

  const updatedOpen = workspace.invokeLauncher('open', { id: terraria.id }).result as { controls: Array<{ name: string }> };
  assert.equal(updatedOpen.controls.length, 25);
  assert.ok(updatedOpen.controls.some(c => c.name === 'Boost jump speed'));
});

test('Express HTTP routes serve Launcher, Maker (with trailing-slash redirect), and Module Guide cleanly', async () => {
  const { createStudioApp } = await import('../server.ts');
  const { app } = createStudioApp({ persistPath: null });
  const server = await new Promise<import('node:http').Server>(resolve => {
    const s = app.listen(0, '127.0.0.1', () => resolve(s));
  });
  try {
    const addr = server.address() as { port: number };
    const base = `http://127.0.0.1:${addr.port}`;

    const rootRes = await fetch(`${base}/`);
    assert.equal(rootRes.status, 200);
    const rootHtml = await rootRes.text();
    assert.ok(rootHtml.includes('<title>Trainer Studio</title>'));
    assert.ok(rootHtml.includes('/web-bridge/launcher-bridge.js'));

    const makerNoSlash = await fetch(`${base}/maker?project=abc`, { redirect: 'manual' });
    assert.equal(makerNoSlash.status, 302);
    assert.equal(makerNoSlash.headers.get('location'), '/maker/?project=abc');

    const makerSlash = await fetch(`${base}/maker/?project=abc`, { redirect: 'manual' });
    assert.equal(makerSlash.status, 200);
    const makerHtml = await makerSlash.text();
    assert.ok(makerHtml.includes('/web-bridge/maker-bridge.js'));

    const guideRes = await fetch(`${base}/guide`);
    assert.equal(guideRes.status, 200);
  } finally {
    await new Promise<void>(resolve => server.close(() => resolve()));
  }
});

test('Shorthand coding DSL (pos, camera, draw, slider/toggle) parses, formats, projects 3D->2D, and renders drawing frames', () => {
  const raw = `
    #r "trainer-helper:auto:terraria"
    var fov = slider("fov", 100, 60, 130, 5, "Camera FOV");
    var esp = toggle("esp", true, "Show ESP");
    camera.fov = fov;
    pos.forward(12);
    if (esp) {
      draw.clear();
      draw.crosshair(10, "#22C55E", 4);
      draw.esp(world.nearest("enemy"), "#EF4444", showHealth: true, showTracer: true);
      draw.text(14, 14, $"FOV {camera.fov}", "#F8FAFC", 12);
    }
  `;

  const expanded = expandShorthandScript(raw);
  assert.ok(expanded.includes('Inputs.Slider<int>("fov"'));
  assert.ok(expanded.includes('Inputs.Toggle("esp"'));

  // Ensure string literals containing words like toggle(...) are NOT rewritten
  const literalSafe = expandShorthandScript('Log("Enabled toggle (500)");');
  assert.equal(literalSafe, 'Log("Enabled toggle (500)");');

  const parsed = parseCSharpInputDeclarations(raw);
  assert.equal(parsed.scriptDefinesInputs, true);
  assert.equal(parsed.parameters.length, 2);
  assert.equal(parsed.parameters[0].key, 'fov');
  assert.equal(parsed.parameters[1].key, 'esp');

  assert.equal(compileCSharpScript(raw).success, true);

  const formatted = formatTrainerScript('if (true) {\ncamera.fov = 95;\n}\n');
  assert.ok(formatted.includes('    camera.fov = 95;'));

  const projected = projectWorldToScreen(
    { x: 100, y: 20, z: 120 },
    { pos: { x: 100, y: 20, z: 100 }, yawDeg: 0, pitchDeg: 0, fovDeg: 90, freeCam: false },
    640,
    360
  );
  assert.equal(projected.visible, true);
  assert.ok(Math.abs(projected.x - 320) < 5);

  const simState = createInitialGameSimulationState();
  const sim = simulateCSharpScriptExecution({
    gameKey: 'terraria',
    projectName: 'Terraria',
    controlName: 'ESP & Camera Test',
    code: raw,
    parameters: parsed.parameters,
    inputs: { fov: '105', esp: 'true' },
    gameState: simState,
    offline: true
  });
  assert.equal(simState.camera.fovDeg, 105);
  assert.ok(sim.drawingFrame, 'Expected drawingFrame from draw.* calls');
  assert.ok(sim.drawingFrame.commands.some(c => c.kind === 'cornerBox'));
  assert.ok(sim.drawingFrame.commands.some(c => c.kind === 'healthBar'));
  assert.ok(sim.drawingFrame.commands.some(c => c.kind === 'crosshair'));
  assert.ok(sim.drawingFrame.commands.some(c => c.kind === 'text'));
});

test('Update-proof export auto-rebinds helper anchors on game update without requiring helper rebuild or re-export', () => {
  const workspace = createSeededWorkspaceState();
  const terrariaId = deterministicUuid('trainer-studio:project:terraria');

  const rewritten = rewriteScriptForUpdateResilience(
    '#r "trainer-helper:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"\nLog("Hi");',
    'terraria'
  );
  assert.ok(rewritten.code.includes('#r "trainer-helper:auto:terraria"'));
  assert.equal(rewritten.rewritten, true);

  const exported = workspace.invokeMaker('maker.project.export', {
    projectId: terrariaId,
    path: '/tmp/terraria.trainerproj.zip'
  }).result as {
    manifest: ReturnType<typeof createResilientExportManifest>;
  };
  assert.equal(exported.manifest.autoRebindOnGameUpdate, true);
  assert.ok(exported.manifest.anchors.length >= 4);
  assert.equal(exported.manifest.schemaVersion, 2);

  const directRebind = rebindExportedHelperForGameUpdate(exported.manifest, 'f'.repeat(64));
  assert.equal(directRebind.report.reexportRequired, false);
  assert.equal(directRebind.report.helperRebuildRequired, false);
  assert.equal(directRebind.report.reboundCount, directRebind.report.totalAnchors);

  // Simulate game update via Maker RPC and confirm Launcher auto-rebinds seamlessly
  const simRes = workspace.invokeMaker('maker.export.simulateGameUpdate', {
    projectId: terrariaId,
    newBuildLabel: '1.4.5.9-patch'
  }).result as {
    report: { reexportRequired: boolean; helperRebuildRequired: boolean; reboundCount: number; totalAnchors: number; summary: string };
  };
  assert.equal(simRes.report.reexportRequired, false);
  assert.equal(simRes.report.helperRebuildRequired, false);
  assert.equal(simRes.report.reboundCount, simRes.report.totalAnchors);
  assert.ok(simRes.report.reboundCount >= 4);

  const launcherDetail = workspace.invokeLauncher('open', { id: terrariaId }).result as {
    buildMatches: boolean;
    autoRebound: boolean;
  };
  assert.equal(launcherDetail.buildMatches, true);
  assert.equal(launcherDetail.autoRebound, true);
});

test('Real-time Gradle compile and mod/EXE bundling pipeline discovers workspace mods and streams 0->100% progress', async () => {
  const projects = discoverWorkspaceModProjects(process.cwd());
  assert.ok(projects.some(p => p.id === 'pet-hotkeys-fabric' && p.kind === 'gradle-fabric'));
  assert.ok(projects.some(p => p.id === 'isaac-health-trainer' && p.kind === 'lua-mod'));

  const workspace = createSeededWorkspaceState();
  const terrariaId = deterministicUuid('trainer-studio:project:terraria');

  const gradleOut = await workspace.invokeMakerAsync('maker.gradle.build', {
    modProjectId: 'pet-hotkeys-fabric',
    task: 'releaseZip',
    fast: true
  });

  const progressEvents = gradleOut.events.filter(e => e.name === 'maker.gradle.progress');
  assert.ok(progressEvents.length >= 6, 'Expected multi-stage real-time Gradle progress events');
  let prevPct = -1;
  for (const ev of progressEvents) {
    const data = ev.data as { percent?: number; status?: string };
    const pct = data.percent ?? 0;
    assert.ok(pct >= prevPct, `Progress percent should be monotonic (${pct} >= ${prevPct})`);
    prevPct = pct;
  }
  const lastGradle = progressEvents[progressEvents.length - 1].data as { percent: number; status: string };
  assert.equal(lastGradle.percent, 100);
  assert.equal(lastGradle.status, 'completed');
  assert.equal((gradleOut.result as { status: string }).status, 'completed');

  const exeOut = await workspace.invokeMakerAsync('maker.build.create', {
    projectIds: [terrariaId],
    outputPath: 'C:\\Exports\\TerrariaTrainer.exe',
    autoRebindOnGameUpdate: true,
    fast: true
  });
  const exeProgress = exeOut.events.filter(e => e.name === 'maker.build.progress');
  assert.ok(exeProgress.length >= 5);
  assert.equal((exeProgress[exeProgress.length - 1].data as { percent: number }).percent, 100);
  assert.equal((exeOut.result as { autoRebindOnGameUpdate: boolean }).autoRebindOnGameUpdate, true);
});

test('Workspace state persists user controls, overlay preferences, and export manifests to disk across reloads', () => {
  const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'trainer-studio-persist-'));
  const persistFile = path.join(tmpDir, 'workspace-state.json');
  try {
    const terrariaId = deterministicUuid('trainer-studio:project:terraria');
    const first = createSeededWorkspaceState({ persistPath: persistFile });
    first.invokeMaker('maker.templates.create', {
      projectId: terrariaId,
      saveImmediately: true,
      request: {
        templateId: 'esp-overlay-draw',
        name: 'Persisted ESP HUD'
      }
    });
    first.invokeMaker('maker.publish', { projectId: terrariaId });
    first.invokeMaker('maker.project.export', { projectId: terrariaId, path: '/tmp/terraria-persist.trainerproj.zip' });
    first.invokeLauncher('setOverlayPreferences', { appearance: 'solid', lockToGame: true });

    assert.equal(fs.existsSync(persistFile), true, 'Expected workspace-state.json to be written atomically');

    // Rehydrate a brand-new workspace instance from the saved file
    const second = createSeededWorkspaceState({ persistPath: persistFile });
    const lib = second.invokeMaker('maker.library').result as {
      profiles: Array<{ id: string; controls: Array<{ name: string }> }>;
    };
    const terraria = lib.profiles.find(p => p.id === terrariaId)!;
    assert.ok(terraria.controls.some(c => c.name === 'Persisted ESP HUD'), 'Saved control should survive reload');
    assert.ok(
      second.getProjectIcon(terrariaId)?.startsWith('data:image/png;base64,'),
      'Seed PNG icons should remain intact after rehydration'
    );

    const prefs = second.invokeLauncher('overlayPreferences').result as { appearance: string; lockToGame: boolean };
    assert.equal(prefs.appearance, 'solid');
    assert.equal(prefs.lockToGame, true);

    const openDetail = second.invokeLauncher('open', { id: terrariaId }).result as {
      controls: Array<{ name: string }>;
      resilience: { autoRebindOnGameUpdate: boolean; anchorCount: number };
    };
    assert.ok(openDetail.controls.some(c => c.name === 'Persisted ESP HUD'));
    assert.equal(openDetail.resilience.autoRebindOnGameUpdate, true);
    assert.ok(openDetail.resilience.anchorCount >= 4);
  } finally {
    fs.rmSync(tmpDir, { recursive: true, force: true });
  }
});

test('Real downloadable artifacts at GET /api/artifacts/:id serve update-proof export packages and Gradle bundles', async () => {
  const { createStudioApp } = await import('../server.ts');
  const { app, workspace } = createStudioApp({ persistPath: null });
  const terrariaId = deterministicUuid('trainer-studio:project:terraria');
  const server = await new Promise<import('node:http').Server>(resolve => {
    const s = app.listen(0, '127.0.0.1', () => resolve(s));
  });
  try {
    const addr = server.address() as { port: number };
    const base = `http://127.0.0.1:${addr.port}`;

    const exported = workspace.invokeMaker('maker.project.export', {
      projectId: terrariaId,
      path: 'C:\\Exports\\Terraria.trainerproj.json'
    }).result as { downloadUrl: string; downloadFileName: string };
    assert.ok(exported.downloadUrl.startsWith('/api/artifacts/'));

    const exportRes = await fetch(`${base}${exported.downloadUrl}`);
    assert.equal(exportRes.status, 200);
    assert.ok(exportRes.headers.get('content-disposition')?.includes('attachment'));
    const exportDoc = (await exportRes.json()) as {
      format: string;
      autoRebindManifest: { autoRebindOnGameUpdate: boolean; anchors: unknown[] };
      controls: unknown[];
    };
    assert.equal(exportDoc.format, 'trainer-studio-update-proof-package');
    assert.equal(exportDoc.autoRebindManifest.autoRebindOnGameUpdate, true);
    assert.ok(exportDoc.autoRebindManifest.anchors.length >= 4);
    assert.ok(exportDoc.controls.length >= 24);

    const gradleOut = await workspace.invokeMakerAsync('maker.gradle.build', {
      modProjectId: 'pet-hotkeys-fabric',
      task: 'releaseZip',
      fast: true
    });
    const gradleResult = gradleOut.result as { downloadUrl: string };
    assert.ok(gradleResult.downloadUrl.startsWith('/api/artifacts/'));
    const gradleRes = await fetch(`${base}${gradleResult.downloadUrl}`);
    assert.equal(gradleRes.status, 200);
    const gradleDoc = (await gradleRes.json()) as { modProjectId: string; status: string };
    assert.equal(gradleDoc.modProjectId, 'pet-hotkeys-fabric');
    assert.equal(gradleDoc.status, 'completed');

    const missingRes = await fetch(`${base}/api/artifacts/does-not-exist`);
    assert.equal(missingRes.status, 404);
  } finally {
    await new Promise<void>(resolve => server.close(() => resolve()));
  }
});

test('Interactive drawing preview updates camera yaw/pitch/pos and Launcher emits live drawingFrame on script activation', () => {
  const workspace = createSeededWorkspaceState({ persistPath: null });
  const terrariaId = deterministicUuid('trainer-studio:project:terraria');

  const created = workspace.invokeMaker('maker.templates.create', {
    projectId: terrariaId,
    saveImmediately: true,
    request: { templateId: 'esp-overlay-draw', name: 'Live ESP Overlay' }
  }).result as { control: { id: string; script: string; parameters: unknown[] } };

  const preview1 = workspace.invokeMaker('maker.drawing.preview', {
    projectId: terrariaId,
    code: created.control.script,
    parameters: created.control.parameters,
    cameraOverride: { yawDeg: 22, pitchDeg: -8 },
    posNudge: { forward: 4 }
  }).result as {
    drawingFrame: { commands: unknown[] } | null;
    camera: { yawDeg: number; pitchDeg: number };
    pos: { x: number; y: number; z: number };
  };
  assert.ok(preview1.drawingFrame && preview1.drawingFrame.commands.length > 0);
  assert.equal(preview1.camera.yawDeg, 22);
  assert.equal(preview1.camera.pitchDeg, -8);

  const previewReset = workspace.invokeMaker('maker.drawing.preview', {
    projectId: terrariaId,
    code: created.control.script,
    parameters: created.control.parameters,
    posNudge: { reset: true }
  }).result as {
    camera: { yawDeg: number; pitchDeg: number };
    pos: { x: number; y: number; z: number };
  };
  assert.equal(previewReset.camera.yawDeg, 0);
  assert.equal(previewReset.pos.z, -38.2);

  // Publish and run from Launcher -> must emit launcher.drawingFrame and return drawingFrame
  workspace.invokeMaker('maker.publish', { projectId: terrariaId });
  workspace.invokeLauncher('launch', { id: terrariaId });
  workspace.invokeLauncher('attach', { id: terrariaId });
  const activation = workspace.invokeLauncher('activate', {
    id: terrariaId,
    controlId: created.control.id
  });
  const drawEvent = activation.events.find(e => e.name === 'launcher.drawingFrame') as
    | { data: { trainerId: string; controlId: string; frame: { commands: unknown[] } } }
    | undefined;
  assert.ok(drawEvent, 'Expected Launcher activate to emit launcher.drawingFrame');
  assert.equal(drawEvent.data.trainerId, terrariaId);
  assert.ok(drawEvent.data.frame.commands.length > 0);
  assert.ok((activation.result as { drawingFrame?: { commands: unknown[] } }).drawingFrame?.commands.length);
});