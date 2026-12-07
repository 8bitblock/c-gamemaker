# theHunter: Call of the Wild

The trainer works with the qualified x64 Steam build 26051119. Enter a reserve, attach Trainer Studio to `theHunterCotW_F.exe`, and activate a control.

| Control | Result |
| --- | --- |
| Check hunter health | Current health, maximum health and the HUD health percentage. |
| Check visibility and noise | The hunter's visibility, their noise and the reserve's background noise, sampled together in engine units. |
| Read reserve coordinates | Prints X, Y and Z so you can copy a waypoint. |
| Measure distance to a waypoint | Paste coordinates from the same reserve to calculate the three-dimensional straight-line distance in game units. |
| Heal hunter | Choose a target percentage of maximum health. An injured, living hunter receives a single healing request. The control reports the confirmed health or that the target was already met. |

The four read controls use the external memory broker. Healing requires enabled writes and runs during the local character's engine update. After a lost healing response, check health before trying again.

Run `node scripts/install-maker-trainer.cjs hunter` to compile all five controls against the installed game in a disposable Maker library. Add `--apply` to install the editable project and publish it to Launcher. Use `--exe "path/to/theHunterCotW_F.exe"` for a nonstandard installation.

The helper inspector lists the script paths for the local player and character. Entries under `NativeType` show diagnostic type names and the address of their strings in the executable.

All five published controls passed a fresh live reserve check on 14 November 2026, using Launcher and native game readbacks without computer use. Healing raised an injured hunter from 1100/1150 to 1104/1150 at a 96% target, then to 1150/1150 at 100%. Waypoints measured 5 game units for a `(3, 0, 4)` offset and 13 for `(3, 4, 12)`; invalid coordinates were rejected. A separate reviewer verified the loaded reserve state, native health fields and matching published files. [Fresh live results](../../artifacts/trainer-live-20261114/thehunter.json)
