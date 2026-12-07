'use strict';
require('./install-maker-trainer.cjs').run('ror2', process.argv.slice(2)).catch(error => {
  console.error(error.stack || error);
  process.exitCode = 1;
});
