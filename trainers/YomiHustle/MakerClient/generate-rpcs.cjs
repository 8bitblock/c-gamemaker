'use strict';
// Emit the named C# facade from the same stock declarations used by the session.
const fs = require('node:fs');
const path = require('node:path');

function readFormals(signature) {
  const open = signature.indexOf('('), args = [];
  if (open < 0) throw Error('Missing argument list: ' + signature);
  let start = open + 1, depth = 0, quote = '';
  for (let i = start; i < signature.length; i++) {
    const c = signature[i];
    if (quote) {
      if (c === '\\') i++;
      else if (c === quote) quote = '';
    } else if (c === '"' || c === "'") quote = c;
    else if (depth === 0 && (c === ',' || c === ')')) {
      const arg = signature.slice(start, i).trim();
      if (arg) args.push(arg);
      if (c === ')') return args;
      start = i + 1;
    } else if ('([{'.includes(c)) depth++;
    else if (')]}'.includes(c)) depth--;
  }
  throw Error('Incomplete argument list: ' + signature);
}

function generate(catalog) {
  const source = ['// Generated from the inspected HUSTLE network declarations.',
    '#nullable enable', 'namespace YomiPractice.Maker;', '', 'public sealed partial class Network', '{'];
  const names = new Set(['send_action', 'send_action_to_opponent', 'CallLocal', 'CallOpponent', 'Network']);
  const identifier = /^[_\p{L}][_\p{L}\p{Nd}]*$/u;
  const types = { String: 'string', bool: 'bool', int: 'long', float: 'double', Variant: 'object?' };
  for (const method of catalog.methods) {
    if (method.owner !== 'Network' || !['remote', 'remotesync'].includes(method.rpcMode) || method.name === 'send_action') continue;
    const args = readFormals(method.signature).map(field => {
      const [name, type] = field.split('=')[0].split(':').map(s => s.trim());
      if (!identifier.test(name)) throw Error('Unknown parameter in ' + method.signature);
      return { name: '@' + name, type: types[type] || 'object?' };
    });
    if (!Number.isInteger(method.minArgs) || !Number.isInteger(method.maxArgs) ||
        method.minArgs < 0 || method.minArgs > method.maxArgs || args.length !== method.maxArgs || !identifier.test(method.name))
      throw Error('Invalid RPC declaration: ' + method.signature);
    for (const [name, dispatch] of [[method.name, 'CallLocal'], [method.name + '_to_opponent', 'CallOpponent']]) {
      if (names.has(name)) throw Error('Conflicting RPC binding: ' + name);
      names.add(name);
      for (let count = method.minArgs; count <= args.length; count++) {
        const parameters = args.slice(0, count);
        source.push(`    public System.Threading.Tasks.Task<YomiReply> @${name}(${parameters.map(p => p.type + ' ' + p.name).join(', ')}) =>`,
          `        ${dispatch}(${JSON.stringify(method.name)}, new object?[] { ${parameters.map(p => p.name).join(', ')} });`, '');
      }
    }
  }
  if (names.size === 5) throw Error('No stock RPC methods were found.');
  return [...source, '}', ''].join('\n');
}

if (require.main === module) {
  const [catalog, output] = process.argv.slice(2);
  const code = generate(JSON.parse(fs.readFileSync(catalog, 'utf8')));
  fs.mkdirSync(path.dirname(output), { recursive: true });
  fs.writeFileSync(output, code, 'utf8');
}
module.exports = { generate };
