'use strict';

// Preload with --require and --experimental-test-isolation=none for renderer and
// unit tests. Accidental integration coverage must fail before it starts a host.
const childProcess = require('node:child_process');
const { syncBuiltinESMExports } = require('node:module');
for (const name of ['spawn', 'spawnSync', 'exec', 'execSync', 'execFile', 'execFileSync', 'fork']) {
  childProcess[name] = () => { throw new Error(`Process launch blocked in isolated tests: child_process.${name}`); };
}
syncBuiltinESMExports();
