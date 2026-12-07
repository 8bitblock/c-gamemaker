'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const { randomUUID } = require('node:crypto');
const { spawn } = require('node:child_process');
const { createInterface } = require('node:readline');
const { available, startMaker, fixtureExecutable: fixturePath } = require('./helpers/maker-host.cjs');

test('script declarations survive save and publication and removing the last input clears its metadata', { skip: !available, timeout: 60000 }, async t => {
  const { request, target } = startMaker(t);
  const project = await request('maker.createProject', { displayName: 'Declared inputs', executablePath: target });
  const code = 'var text = Inputs.Text("text", "hello", label: "Message");\nvar amount = Inputs.Slider("amount", 25, 0, 100, 5);\nvar enabled = Inputs.Toggle("enabled", true, label: "Enabled");\nvar mode = Inputs.Choice("mode", "01", new[] { "01", "1" }, new[] { "Padded ID", "Plain ID" });\nvar level = Inputs.Choice("level", 2, new[] { 1, 2, 3 });\nif (enabled) await Repeat(2, 1, () => Log(text + amount + mode + level));';
  const preview = await request('maker.inputs.preview', { code });
  assert.equal(preview.scriptDefinesInputs, true);
  assert.deepEqual(preview.parameters.map(p => [p.key, p.defaultValue, p.useSlider]), [['text', 'hello', false], ['amount', '25', true], ['enabled', 'true', false], ['mode', '01', false], ['level', '2', false]]);
  assert.equal(preview.parameters[2].kind, 'Boolean');
  assert.equal(preview.parameters[3].textChoices, true);
  assert.deepEqual(preview.parameters[3].choices, [{ label: 'Padded ID', value: '01' }, { label: 'Plain ID', value: '1' }]);
  assert.equal(preview.parameters[4].textChoices, false);
  let profile = await request('maker.saveControl', { projectId: project.id, control: { id: randomUUID(), name: 'Inputs', kind: 'Script', script: code } });
  let saved = profile.controls[0];
  assert.deepEqual(saved.parameters, preview.parameters);
  assert.equal(saved.scriptDefinesInputs, true);
  assert.equal((await request('maker.compile', { projectId: project.id, code })).success, true);
  assert.equal((await request('maker.publish', { projectId: project.id })).success, true);
  await assert.rejects(request('maker.saveControl', { projectId: project.id, control: { ...saved, script: 'var amount = Inputs.Slider("amount", 25, 100, 0, 5);' } }), /bound|range|minimum/i);
  assert.equal((await request('maker.reload')).profiles.find(p => p.id === project.id).controls[0].script, code);
  profile = await request('maker.saveControl', { projectId: project.id, control: { ...saved, script: 'Log("No inputs");' } });
  saved = profile.controls[0];
  assert.deepEqual(saved.parameters, []);
  assert.equal((await request('maker.publish', { projectId: project.id })).success, true);
});

test('explicit composer regeneration keeps its inputs after replacing script declarations', { skip: !available, timeout: 60000 }, async t => {
  const { request, target } = startMaker(t);
  const project = await request('maker.createProject', { displayName: 'Input regeneration', executablePath: target });
  const profile = await request('maker.saveControl', { projectId: project.id, control: { id: randomUUID(), name: 'Amount', kind: 'Script', script: 'var amount = Inputs.Number<int>("amount", 100);\nLog(amount);' } });
  const original = profile.controls[0];
  const generated = await request('maker.authoring.generate', {
    projectId: project.id, controlId: original.id, name: 'Amount', parameters: original.parameters,
    definition: { onSteps: [{ kind: 'Log', value: { kind: 'Parameter', value: 'amount' } }], offSteps: [], fields: [] }
  });
  assert.equal(generated.scriptDefinesInputs, false);
  const saved = await request('maker.saveControl', { projectId: project.id, control: generated });
  assert.equal(saved.controls[0].scriptDefinesInputs, false);
  assert.equal(saved.controls[0].parameters[0].key, 'amount');
  assert.equal((await request('maker.publish', { projectId: project.id })).success, true);
});

test('one-line text slider and typed choice inputs reach actual script logic on both toggle sides', { skip: !available || !fixturePath || !fs.existsSync(fixturePath), timeout: 60000 }, async t => {
  const { request, bridge } = startMaker(t);
  const fixture = spawn(fixturePath, [], { windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] });
  const lines = createInterface({ input: fixture.stdout });
  const iterator = lines[Symbol.asyncIterator]();
  try {
    const information = JSON.parse((await iterator.next()).value);
    const project = await request('maker.createProject', { displayName: 'Input execution fixture', executablePath: fixturePath });
    const choices = 'var mode = Inputs.Choice("mode", "01", new[] { "01", "1" });\nvar id = Inputs.Choice("id", 0UL, new[] { 0UL, 18446744073709551615UL });\nvar day = Inputs.Choice("day", System.DayOfWeek.Monday, new[] { System.DayOfWeek.Monday, System.DayOfWeek.Friday });';
    const code = `var text = Inputs.Text("text", "default");\nvar amount = Inputs.Slider("amount", 25, 0, 100, 5);\n${choices}\nWrite<int>(${information.valueAddress}UL, amount);\nLog(text + ":" + amount + ":" + mode + ":" + id + ":" + day);`;
    const disableCode = 'var text = Inputs.Text("text", "default");\n' + choices + '\nLog("off:" + text + ":" + mode + ":" + id + ":" + day);';
    const preview = await request('maker.inputs.preview', { code, disableCode });
    assert.equal(preview.parameters.length, 5, 'Identical declarations on both toggle sides share one control.');
    const profile = await request('maker.saveControl', { projectId: project.id, control: { id: randomUUID(), name: 'Input toggle', kind: 'ScriptToggle', script: code, disableScript: disableCode } });
    await request('maker.attach', { projectId: project.id, processId: fixture.pid });
    const log = [];
    bridge.on('event', event => { if (event.name === 'script.log') log.push(event.data.message); });
    async function execute(parameters) {
      const completed = new Promise((resolve, reject) => {
        const timer = setTimeout(() => { bridge.off('event', onEvent); reject(new Error('Script did not finish.')); }, 15000);
        function onEvent(event) {
          if (event.name !== 'script.state' || event.data.running) return;
          clearTimeout(timer); bridge.off('event', onEvent); resolve(event.data);
        }
        bridge.on('event', onEvent);
      });
      await request('maker.run', parameters);
      const status = await completed;
      assert.equal(status.state, 'completed', JSON.stringify(status));
    }
    const common = { projectId: project.id, parameters: preview.parameters, inputs: { text: 'edited', amount: '65', mode: '1', id: '18446744073709551615', day: '5' } };
    await execute({ ...common, code });
    fixture.stdin.write('read\n');
    assert.equal((await iterator.next()).value, '65');
    await execute({ ...common, code: disableCode });
    assert.ok(log.includes('edited:65:1:18446744073709551615:Friday'), JSON.stringify(log));
    assert.ok(log.includes('off:edited:1:18446744073709551615:Friday'), JSON.stringify(log));
    await assert.rejects(request('maker.run', { ...common, code, inputs: { text: 'invalid', amount: '66' } }), /step/i);
    await assert.rejects(request('maker.run', { ...common, code, inputs: { ...common.inputs, mode: ' 1' } }), /published choice/i);
    await assert.rejects(request('maker.run', { ...common, code, inputs: { ...common.inputs, day: '2' } }), /published choice/i);
    assert.equal((await request('maker.publish', { projectId: project.id })).success, true);
    assert.equal(profile.controls[0].parameters.length, 5);
  } finally {
    await request('maker.detach').catch(() => {});
    lines.close();
    fixture.stdin.end('exit\n');
    if (fixture.exitCode === null) fixture.kill();
  }
});
