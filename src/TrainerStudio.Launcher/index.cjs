'use strict';
// One package, two apps: --maker (from the Trainer Maker.exe starter) opens Maker; otherwise Trainer Launcher.
// Portable player templates intentionally omit the entire authoring application.
if (process.env.TRAINER_STUDIO_PORTABLE === '1') require('./main.cjs');
else require(require('./maker/mode.cjs').isMakerMode(process) ? './maker/main.cjs' : './main.cjs');
