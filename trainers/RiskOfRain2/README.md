# Risk of Rain 2 trainer

Open **Risk of Rain 2** in Trainer Launcher or start the standalone **Risk of Rain 2 Trainer.exe**. Launch the game normally through Steam, enter a single-player run, wait until your survivor spawns, and click **Attach trainer**. **Inspect run and survivor** shows the survivor, scene, gold and current run clock so you can check the connection.

The trainer uses Maker’s generated Unity Mono helper for the installed game. Each control checks that the game is running a solo server with one local user, one network player and a living survivor under local control. No game-folder install or mod loader is required.

| Controls | What you can do |
| --- | --- |
| Survivor and combat (10) | Heal, recharge shield, gain barrier, switch god mode, use Jade Elephant armor, full critical strikes, cloak, life steal or Warbanner rally, and set the current body’s base jump allowance. |
| Inventory and equipment (8) | Find items in the catalog, give or remove regular stacks, inspect held items, browse or equip equipment, recharge the active equipment, refill a selected skill, or apply an ammo pack. |
| Run and stage (8) | Inspect the run, give gold or team XP, set or pause the difficulty clock, finish an active teleporter charge, request a blue or gold portal, or add a Mountain Shrine challenge before starting the event. |

### Using the controls

- **Heal survivor** defaults to Ctrl+Shift+F1, **Recharge active equipment** to Ctrl+Shift+F2, and **Apply an ammo pack** to Ctrl+Shift+F3. Launcher lets you change these shortcuts.
- **Switch god mode** flips the character master’s game flag and reads back the result on both master and survivor. Press the button again to turn it off. The five timed buffs last 1–60 seconds. Base jumps apply to the current body and the game recalculates equipment and item bonuses.
- **Find an item in the catalog** accepts part of an internal name, such as `Syringe`, or `*` to browse. Use the returned ID or internal name with **Give or remove item stacks**. A change of `3` adds three regular stacks, and `-3` removes three. The game’s availability and expansion checks apply. **Browse equipment catalog** supplies the corresponding equipment IDs.
- **Give gold** uses the game’s award path, so items that convert gold can redirect the award. **Give team experience** affects this run’s team level. **Pause or resume difficulty clock** leaves gameplay moving. A scene that normally pauses the clock can keep it paused after you release the forced pause.
- **Finish teleporter charge** requires a charging teleporter. The boss requirement still applies. **Request a stage portal** asks the game to place a portal on event completion. **Add a Mountain Shrine challenge** requires an idle teleporter and can raise the stack count to ten.

### Verification

- On 13 November 2026, the Launcher completed all 26 gameplay controls and the published helper inspection control in a solo guest run. Tests included refilling depleted health and shield and completing an active teleporter charge. [Gameplay results](../../artifacts/trainer-validation-20261113/risk-of-rain-2-gameplay.json)
- **Browse equipment catalog** now reads internal equipment names from the game's pickup catalog. The first page returned `BFG` for Preon Accumulator and `Blackhole` for Primordial Cube.

### Rebuild the trainer

From the repository root, run `node scripts/install-risk-of-rain-2.cjs` to compile and publish in a disposable library. Add `--apply` to install into the local Maker and Launcher library after closing the apps. If more than one copy of the game is installed, pass `--exe "B:\SteamLibrary\steamapps\common\Risk of Rain 2\Risk of Rain 2.exe"` with the desired path. The installer backs up the library and existing publications before installation. Edit controls in Maker or in the three manifests and script folders under `Builtin`.

The initial release targets Steam build **25921972**. A changed game build needs a matching generated helper and another compile and publish pass.
