'use strict';
// Compile the real HITMAN control sources through packaged Maker. No profile edits,
// attachment, game launch, runtime injection, or game mutation is performed.
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const { WorkerBridge } = require('../src/TrainerStudio.Launcher/bridge.cjs');
const { bindOption, helperClass, readOptionBody } = require('./builtin-option-source.cjs');
const repository = path.resolve(__dirname, '..');
const sourceRoot = path.join(repository, 'trainers/HitmanWoA/Builtin');
const hash = bytes => crypto.createHash('sha256').update(bytes).digest('hex');

async function main() {
  const options = {};
  for (let i = 2; i < process.argv.length; i += 2) {
    const key = process.argv[i];
    assert.ok(['--host', '--project', '--output'].includes(key) && process.argv[i + 1],
      'Usage: node scripts/verify-hitman-controls.cjs [--host path] [--project ID] [--output report.json]');
    options[key.slice(2)] = process.argv[i + 1];
  }
  const host = path.resolve(options.host || path.join(repository, 'artifacts/current/launcher/resources/host/TrainerStudio.MakerHost.exe'));
  const output = path.resolve(options.output || path.join(repository, 'artifacts/hitman-trainer-20261105/compile-report.json'));
  const report = { startedUtc: new Date().toISOString(), scope: 'Offline compile and input preview; detached execution gate only. No game controls executed.',
    host, hostAssemblySha256: hash(fs.readFileSync(path.join(path.dirname(host), 'TrainerStudio.MakerHost.dll'))), controls: [], calls: [], success: false };
  const bridge = new WorkerBridge(host, { requestTimeout: 180000 });
  const allowed = new Set(['maker.reload', 'maker.helper.current', 'maker.compile', 'maker.inputs.preview', 'maker.status', 'maker.run']);
  async function call(method, parameters = {}) {
    assert.ok(allowed.has(method), 'Unexpected verification operation: ' + method);
    report.calls.push(method);
    return bridge.request(method, parameters);
  }
  try {
    const library = await call('maker.reload');
    const matches = library.profiles.filter(p => options.project ? p.id === options.project :
      !p.archived && path.basename(p.executablePath).toLowerCase() === 'hitman3.exe');
    assert.equal(matches.length, 1, 'Choose exactly one existing HITMAN Maker project with --project.');
    const project = matches[0];
    const helper = await call('maker.helper.current', { projectId: project.id });
    assert.equal(helper?.runtime, 'HitmanGlacier', 'Create the HITMAN helper in Maker first.');
    const gameClass = helperClass(helper);
    assert.ok(gameClass, 'The helper example must declare the generated game class.');
    Object.assign(report, { projectId: project.id, projectName: project.displayName, executable: project.executablePath,
      executableSha256: hash(fs.readFileSync(project.executablePath)), helperArtifactId: helper.artifactId, gameClass });
    const guard = fs.readFileSync(path.join(sourceRoot, 'guard.csx'), 'utf8');
    const manifest = JSON.parse(fs.readFileSync(path.join(sourceRoot, 'controls.json'), 'utf8'));
    let firstCode;
    for (const control of manifest) {
      const checked = { name: control.name, scripts: [], inputs: null };
      const sources = [];
      const ownInputs = new Set();
      for (const relative of [control.script, control.disableScript].filter(Boolean)) {
        const code = bindOption(guard, readOptionBody(sourceRoot, relative), helper, project.executablePath);
        assert.ok(!/^\s*#load\b/m.test(code) && !code.includes('{{'), control.name + ': unresolved source dependency.');
        const body = fs.readFileSync(path.join(sourceRoot, relative), 'utf8');
        for (const match of body.matchAll(/\bInputs\.(?:Get|Number|Text|Slider)(?:<\w+>)?\(\s*"([^"]+)"/g)) ownInputs.add(match[1]);
        // A shared function included in an action must have a call site on this side.
        const functions = [...code.matchAll(/^(?:void|string|Glacier\w+|async System\.Threading\.Tasks\.Task|\([^\n]+\)\?) (\w+)\(/gm)].map(match => match[1]);
        assert.equal(new Set(functions).size, functions.length, relative + ': duplicate function.');
        for (const name of functions) {
          const calls = code.match(new RegExp('\\b' + name + '\\s*\\(', 'g'));
          assert.ok(calls?.length > 1, relative + ': includes an unused function ' + name);
        }
        if (body.includes('{{TARGET_SHA256}}')) assert.ok(code.includes(report.executableSha256.toUpperCase()),
          relative + ': the raw native operation must use this executable\'s fingerprint.');
        firstCode ||= code;
        sources.push(code);
        const compile = await call('maker.compile', { projectId: project.id, code });
        checked.scripts.push({ source: relative, bytes: Buffer.byteLength(code), sha256: hash(code), ...compile });
        assert.equal(compile.success, true, control.name + ': ' + JSON.stringify(compile.diagnostics));
      }
      const scriptDefinesInputs = control.parameters === undefined;
      checked.inputs = await call('maker.inputs.preview', { code: sources[0], disableCode: sources[1] || '',
        scriptDefinesInputs, parameters: control.parameters });
      assert.notEqual(checked.inputs.success, false, control.name + ': input preview failed.');
      assert.equal(checked.inputs.scriptDefinesInputs, scriptDefinesInputs, control.name + ': input source mismatch.');
      const keys = checked.inputs.parameters.map(input => input.key);
      assert.equal(new Set(keys).size, keys.length, control.name + ': duplicated input keys.');
      assert.deepEqual([...keys].sort(), [...ownInputs].sort(), control.name + ': inputs from another option leaked into its form.');
      if (!scriptDefinesInputs) {
        assert.deepEqual(keys, control.parameters.map(input => input.key), control.name + ': saved inputs changed.');
        control.parameters.forEach((declared, i) => {
          if (declared.kind !== 'Choice') return;
          const actual = checked.inputs.parameters[i];
          assert.equal(actual.kind, 'Choice');
          assert.equal(actual.defaultValue, declared.defaultValue);
          assert.deepEqual(actual.choices, declared.choices, control.name + ': dropdown options changed.');
        });
      }
      report.controls.push(checked);
      console.log(control.name + ': compiled ' + sources.length + ' script side(s), ' + keys.length + ' input(s)');
    }
    const status = await call('maker.status');
    assert.ok(!status.target && !status.memory?.attached, 'Verification unexpectedly has an attachment.');
    await assert.rejects(call('maker.run', { projectId: project.id, code: firstCode, timeoutSeconds: 1 }),
      /Attach this project's game before running a script/i);
    report.detachedExecutionRejected = true;
    report.gameplayValidation = 'Not executed: this harness cannot establish movement, invincibility or other live effects.';
    report.success = true;
  } catch (error) {
    report.error = error.stack || String(error);
    throw error;
  } finally {
    await bridge.close();
    report.finishedUtc = new Date().toISOString();
    fs.mkdirSync(path.dirname(output), { recursive: true });
    fs.writeFileSync(output, JSON.stringify(report, null, 2) + '\n');
    console.log('Report: ' + output);
  }
}
main().catch(error => { console.error(error.stack || error); process.exitCode = 1; });
