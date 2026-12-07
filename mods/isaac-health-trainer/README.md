# Isaac Health Trainer

A small local mod for **The Binding of Isaac: Repentance**. It uses the game's Lua mod API to inspect or set the current player's red-heart health during a run.

## Install

1. Copy the `isaac-health-trainer` folder into the game's `mods` folder, usually `...\Steam\steamapps\common\The Binding of Isaac Rebirth\mods\`.
2. Start the game and enable **Isaac Health Trainer** in the Mods menu.
3. For Repentance, set `EnableDebugConsole=1` in the game's `options.ini` if the console is disabled. On Windows this is usually under `Documents\My Games\Binding of Isaac Repentance\options.ini`.
4. Start a run, open the debug console with `~`, and enter one of these commands:

   - `isaachealth` — show current red-heart health and maximum red-heart capacity.
   - `isaachealth 3` — set red-heart health to 3 hearts.
   - `isaachealth 0.5` — set red-heart health to half a heart.
   - `isaachealth full` — fill red-heart health to the current capacity.

The command changes red health only. It leaves soul, black, bone, and other heart types alone, does not add heart containers, and keeps at least half a red heart so an accidental zero does not end the run. The target cannot exceed the character's current red-heart capacity. A character with no red-heart capacity cannot use this option.

This is a local mod, not a published Trainer Studio Launcher entry. The debug console must be enabled for its command to be used.
