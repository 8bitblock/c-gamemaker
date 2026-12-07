'use strict';
// Exercises offline Maker authoring in a disposable library. The allowlist excludes target execution.
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const assert = require('node:assert/strict');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');

function option(name) {
  const index = process.argv.indexOf('--' + name);
  const value = index < 0 ? null : process.argv[index + 1];
  assert.ok(value && !value.startsWith('--') && path.isAbsolute(value), `Supply --${name} with an absolute path.`);
  return path.resolve(value);
}
function hash(file) { return crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex'); }

async function main() {
  const host = option('host'), executable = option('game'), output = option('output');
  const rustRuntime = process.argv.includes('--rust-runtime') ? option('rust-runtime') : null;
  for (const file of [host, executable]) assert.ok(fs.statSync(file).isFile(), file);
  fs.mkdirSync(output, { recursive: true });
  const library = fs.mkdtempSync(path.join(output, 'library-'));
  const report = {
    recordedUtc: new Date().toISOString(),
    scope: 'Offline Maker workflow only; no game launch, attachment, injection or operations.',
    host, executable, executableSha256: hash(executable), hostSha256: hash(host),
    hostAssemblySha256: rustRuntime ? hash(host) : hash(path.join(path.dirname(host), 'TrainerStudio.MakerHost.dll')),
    coreAssemblySha256: hash(path.join(rustRuntime ? path.join(rustRuntime, 'compiler') : path.dirname(host), 'TrainerStudio.Core.dll')),
    library, calls: [], progress: [], diagnostics: []
  };
  const previous = process.env.TRAINER_STUDIO_DATA_ROOT;
  process.env.TRAINER_STUDIO_DATA_ROOT = library;
  const bridge = new WorkerBridge(host, { requestTimeout: 180000, args: rustRuntime ? ['--runtime', rustRuntime] : [] });
  if (previous === undefined) delete process.env.TRAINER_STUDIO_DATA_ROOT;
  else process.env.TRAINER_STUDIO_DATA_ROOT = previous;
  const started = performance.now();
  bridge.on('event', event => {
    if (event.name === 'maker.helper.progress') report.progress.push({ elapsedMs: Math.round(performance.now() - started), ...event.data });
  });
  bridge.on('diagnostic', value => report.diagnostics.push(value));
  const allowed = new Set(['maker.createProject', 'maker.helper', 'maker.helper.current', 'maker.helper.members',
    'maker.compile', 'maker.complete', 'maker.project.export', 'maker.project.import', 'maker.status']);
  async function call(method, parameters = {}) {
    assert.ok(allowed.has(method), 'Unexpected action in offline verification: ' + method);
    report.calls.push(method);
    return bridge.request(method, parameters);
  }
  try {
    const profile = await call('maker.createProject', { displayName: 'General Native Verification', executablePath: executable });
    const generationStarted = performance.now();
    const created = await call('maker.helper', { projectId: profile.id, operationId: crypto.randomUUID() });
    report.generationElapsedMs = Math.round(performance.now() - generationStarted);
    assert.equal(created.cancelled, false);
    assert.equal(created.helper.runtime, 'Native');
    assert.ok(created.helper.nativeProviderVersion >= 3, 'Regenerate with the updated general native resource helper provider.');
    assert.ok(!created.helper.bindingId, 'General native helper unexpectedly requires a game runtime catalog');
    assert.ok(!created.helper.inputs.some(input => path.basename(input.path).toLowerCase() === 'trainerstudio.nativegameruntime.dll'),
      'General native helper unexpectedly depends on the engine-specific injected runtime');
    assert.match(created.starter.script, /#r "trainer-helper:[0-9a-f]{64}"/);
    assert.ok(created.profile.files.some(file => file.relativePath.endsWith('.pdb')));
    assert.ok(created.profile.files.some(file => file.relativePath.endsWith('.cs')));
    const compiled = await call('maker.compile', { projectId: profile.id, code: created.starter.script });
    assert.equal(compiled.success, true, JSON.stringify(compiled.diagnostics));
    // This local function is compiled, never called. Its placeholder recipe is not a gameplay mapping.
    let typedCode = created.starter.script + '\n' + [
      'void CompileRecipeApiOnly()',
      '{',
      '    var recipe = new TrainerStudio.Core.AddressRecipe',
      '    {',
      '        Kind = TrainerStudio.Core.AddressKind.ModuleOffset,',
      `        Module = ${JSON.stringify(path.basename(executable))},`,
      '        Offset = 0',
      '    };',
      '    int current = game.Read<int>(recipe);',
      '    game.Set<int>(recipe, current);',
      '    TrainerStudio.Core.NativeTargetInfo target = game.CheckTarget();',
      '    string description = game.Describe();',
      '    string catalog = game.GetCatalogJson();',
      '    var resources = game.Project.Find(count: 5);',
      '    var exports = game.FindDataExports(count: 5);',
      '    if (exports.Count > 0) { var n = game.ReadDataExport<int>(exports[0].Name); game.SetDataExport<int>(exports[0].Name, n); }',
      '}'
    ].join('\n');
    const typedCompile = await call('maker.compile', { projectId: profile.id, code: typedCode });
    assert.equal(typedCompile.success, true, JSON.stringify(typedCompile.diagnostics));
    const completionCode = created.starter.script + '\ngame.';
    const completion = await call('maker.complete', { projectId: profile.id, code: completionCode, position: completionCode.length });
    const completedNames = completion.items.map(item => item.text);
    for (const name of ['Describe', 'GetCatalogJson', 'CheckTarget', 'Read', 'Set', 'Recipes', 'Project', 'FindDataExports', 'ReadDataExport', 'SetDataExport'])
      assert.ok(completedNames.includes(name), name + ' completion missing');
    assert.ok(!completedNames.includes('Player'), 'General helper advertised an automatically recovered player');
    const available = await call('maker.helper.members', { projectId: profile.id, query: 'Read', available: true, kind: 'Method', offset: 0, limit: 100 });
    assert.ok(available.items.some(item => item.available), 'Recipe API missing from available helper methods');
    const nativeKinds = ['NativeSection', 'NativeImport', 'NativeExport', 'NativeFunction', 'NativeType', 'NativeString'];
    report.catalogKinds = {};
    for (const kind of nativeKinds) {
      const page = await call('maker.helper.members', { projectId: profile.id, kind, offset: 0, limit: 100 });
      assert.ok(page.items.every(item => item.kind === kind && !item.available), 'Unqualified native discovery entry advertised as callable');
      report.catalogKinds[kind] = page.total;
    }
    assert.ok(report.catalogKinds.NativeSection > 0, 'Native PE sections absent from the static catalog');
    const project = await call('maker.helper.members', { projectId: profile.id, kind: 'ProjectResource', offset: 0, limit: 5 });
    report.projectResources = { count: project.total, sample: project.items };
    const dataExports = await call('maker.helper.members', { projectId: profile.id, kind: 'DataExport', offset: 0, limit: 5 });
    assert.ok(dataExports.items.every(item => item.available && item.kind === 'DataExport'));
    report.dataExports = { count: dataExports.total, sample: dataExports.items };
    if (process.argv.includes('--expect-project')) {
      assert.ok(created.helper.projectEngine && project.total > 0);
      assert.equal(project.total, created.helper.projectResourceCount);
      assert.ok(project.items.every(item => item.available && (item.helperSignature.startsWith('game.Resources.') ||
        (rustRuntime && item.helperSignature.startsWith('game.Project.GetByLocation(')))), 'Project resources must provide exact single-entry lookups.');
      const resource = project.items[0], expression = resource.helperSignature;
      typedCode += '\n' + [
        'void CompileProjectResourceApiOnly()',
        '{',
        `    var resource = ${expression};`,
        '    string enginePath = resource.ResourcePath;',
        '    string packagedLocation = resource.Location;',
        '    var categories = game.Project.Kinds;',
        '    var sameLocation = game.Project.GetByLocation(resource.Location);',
        '    var sameName = game.Project.GetByName(resource.Kind, resource.Name);',
        '    if (resource.Id is int id)',
        '    {',
        '        int assetId = resource.RequireId();',
        '        var sameId = game.Project.GetById(resource.Kind, id);',
        '    }',
        '}'
      ].join('\n');
      const projectCompile = await call('maker.compile', { projectId: profile.id, code: typedCode });
      assert.equal(projectCompile.success, true, JSON.stringify(projectCompile.diagnostics));
      report.projectResources.typedApiCompiled = true;
      if (!rustRuntime) {
        assert.ok(completedNames.includes('Resources'), 'Named resource root completion missing');
        const segments = expression.split('.'), member = segments.pop().replace(/^@/, '');
        const resourceCompletionCode = created.starter.script + '\n' + segments.join('.') + '.';
        const resourceCompletion = await call('maker.complete', { projectId: profile.id, code: resourceCompletionCode, position: resourceCompletionCode.length });
        assert.ok(resourceCompletion.items.some(item => item.text.replace(/^@/, '') === member), 'Named resource completion missing: ' + member);
        report.projectResources.namedCompletion = member;
      }
    }
    const catalog = await call('maker.helper.members', { projectId: profile.id, query: '', offset: 0, limit: 100 });
    const current = await call('maker.helper.current', { projectId: profile.id });
    assert.equal(current.artifactId, created.helper.artifactId);
    const reused = await call('maker.helper', { projectId: profile.id, operationId: crypto.randomUUID() });
    assert.equal(reused.reused, true);
    assert.equal(reused.helper.artifactId, created.helper.artifactId);
    const archive = path.join(output, 'general-native.trainer.zip');
    await call('maker.project.export', { projectId: profile.id, path: archive });
    const imported = await call('maker.project.import', { path: archive, executablePath: executable });
    const importedCompile = await call('maker.compile', { projectId: imported.id, code: typedCode });
    assert.equal(importedCompile.success, true, JSON.stringify(importedCompile.diagnostics));
    const status = await call('maker.status');
    assert.ok(!status.memory?.attached && !status.target, 'Offline creation unexpectedly attached to a game');
    assert.equal(hash(executable), report.executableSha256, 'Executable changed during verification');
    Object.assign(report, {
      success: true, runtime: created.helper.runtime, artifactId: created.helper.artifactId,
      compiled: true, typedApiCompiled: true, completion: completedNames, memberTotal: catalog.total,
      reused: true, exportImportCompiled: true, helper: created.helper, executableUnchanged: true
    });
    fs.writeFileSync(path.join(output, 'helper.json'), JSON.stringify(created, null, 2) + '\n');
    console.log(JSON.stringify({ success: true, generationElapsedMs: report.generationElapsedMs, artifactId: report.artifactId,
      memberTotal: report.memberTotal, catalogKinds: report.catalogKinds, typedApiCompiled: true, reused: true, exportImportCompiled: true }));
  } catch (error) {
    report.success = false;
    report.error = error.stack;
    throw error;
  } finally {
    try { await bridge.close(); }
    finally {
      report.elapsedMs = Math.round(performance.now() - started);
      fs.writeFileSync(path.join(output, 'verification.json'), JSON.stringify(report, null, 2) + '\n');
    }
  }
}
main().catch(error => { console.error(error.stack); process.exitCode = 1; });
