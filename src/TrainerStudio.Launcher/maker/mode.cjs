'use strict';
const path = require('node:path');
// One Electron package, two apps. --maker (passed by the small Trainer Maker.exe starter) opens Maker;
// an Electron executable renamed to "Trainer Maker.exe" also works.
function isMakerMode(proc) {
  const executable = typeof proc?.execPath === 'string' ? path.basename(proc.execPath).toLowerCase() : '';
  return executable === 'trainer maker.exe' || (Array.isArray(proc?.argv) && proc.argv.includes('--maker'));
}
module.exports = { isMakerMode };
