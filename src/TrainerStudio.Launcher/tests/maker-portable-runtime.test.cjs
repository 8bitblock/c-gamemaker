'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { available, startMaker } = require('./helpers/maker-host.cjs');

test('Maker owns imported files across deletion, package roundtrip, selection and archive restoration', { skip: !available }, async t => {
  const { request, directory, target } = startMaker(t);
  const profile = await request('maker.createProject', { displayName: 'Portable files', executablePath: target });
  const projectId = profile.id, source = path.join(directory, 'included.csx'); fs.writeFileSync(source, 'Log("owned script");');
  const imported = await request('maker.files.import', { projectId, path: source });
  assert.equal(imported.files.length, 1); const file = imported.files[0];
  fs.unlinkSync(source);
  const compile = await request('maker.compile', { projectId, code: '#load "' + source.replaceAll('\\', '/') + '"' });
  assert.equal(compile.success, true, JSON.stringify(compile.diagnostics));
  await request('maker.files.include', { projectId, fileId: file.id, included: false });
  await request('maker.project.archive', { projectId }); await request('maker.project.restore', { projectId });
  assert.equal((await request('maker.files.list', { projectId }))[0].includeInNextBuild, false);
  const packagePath = path.join(directory, 'portable.trainer.zip');
  await request('maker.project.export', { projectId, path: packagePath });
  const copy = await request('maker.project.import', { projectId, path: packagePath, executablePath: target });
  assert.equal(copy.files.length, 1); assert.equal(copy.files[0].includeInNextBuild, false);
  assert.equal(fs.readFileSync(copy.files[0].storedPath, 'utf8'), 'Log("owned script");');
  const settings = await request('maker.build.settings');
  const updated = { ...settings, projectIds: [projectId], outputPath: path.join(directory, 'Trainers.exe') };
  await request('maker.build.saveSettings', updated);
  assert.deepEqual(await request('maker.build.settings'), updated);
});
