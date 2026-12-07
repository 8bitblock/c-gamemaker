'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

// Resolve source-tree #loads at build time. Each editable Maker action contains its
// own body first, followed by the functions that side uses, with no installed files to load.
function readOptionBody(sourceRoot, relative) {
  const root = fs.realpathSync(sourceRoot);
  const support = path.join(root, 'support') + path.sep;
  const sections = [], included = new Set(), visiting = new Set();
  function add(file, dependency) {
    const actual = fs.realpathSync(file);
    assert.ok(actual.startsWith(dependency ? support : root + path.sep) && path.extname(actual) === '.csx',
      'Unexpected option source path: ' + file);
    if (visiting.has(actual)) throw Error('Circular #load in ' + file);
    if (included.has(actual)) return;
    const loads = [];
    const body = fs.readFileSync(actual, 'utf8').replace(/^[ \t]*#load[ \t]+"([^"\r\n]+)"[ \t]*(?:\r?\n|$)/gm,
      (_line, name) => { loads.push(path.resolve(path.dirname(actual), name)); return ''; }).trim();
    assert.ok(body && !/^\s*#(?:r|load)\b/m.test(body), 'Expected an option body using the shared helper in ' + file);
    sections.push(body);
    visiting.add(actual);
    for (const load of loads) add(load, true);
    visiting.delete(actual);
    included.add(actual);
  }
  add(path.resolve(root, relative), false);
  return sections.join('\n\n');
}

function helperClass(helper) {
  return helper?.example?.match(/\bvar\s+game\s*=\s*new\s+((?:global::)?[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)\s*\(\s*Api\s*\)/)?.[1];
}

function bindOption(guard, body, helper, executable) {
  let source = guard.trimEnd() + '\n\n' + body + '\n';
  if (!helper) return source;
  source = source.replace('{{HELPER}}', helper.artifactId);
  if (source.includes('{{GAME_CLASS}}')) {
    const name = helperClass(helper);
    assert.ok(name, 'The generated helper example does not identify its game class.');
    source = source.replaceAll('{{GAME_CLASS}}', name);
  }
  if (source.includes('{{TARGET_SHA256}}')) {
    const target = helper.inputs.filter(input => path.resolve(input.path).toLowerCase() === path.resolve(executable).toLowerCase());
    assert.ok(target.length === 1 && /^[a-f\d]{64}$/i.test(target[0].sha256), 'The helper has no unique fingerprint for the selected executable.');
    source = source.replaceAll('{{TARGET_SHA256}}', target[0].sha256.toUpperCase());
  }
  return source;
}

module.exports = { readOptionBody, bindOption, helperClass };
