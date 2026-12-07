# Trainer Studio

**Production use.** Use the C# and Electron editions for production. The Rust editions are for development and testing only.

**Latest full build (27 November 2026): `artifacts/latest-20261127`**, published from the current source with `scripts/publish.ps1`. It adds Unreal Engine live objects: **Create helper DLL** for an x64 Unreal game generates `game.Unreal`, which finds live objects by class and reads or writes their properties by name (`game.Unreal.Player.Get<float>("Health")`). It also lists the maps and packages inside IoStore (`.utoc`) and PAK v12–15 containers used by UE 4.26+ and UE5 games. See [Unreal Engine: live objects](trainers/NativeHelpers/README.md#unreal-engine-live-objects). It still includes the Binding of Isaac: Rebirth helper, the rebindable Terraria provider with the multiplayer allow-list, the Hitman runtime and the Hitman tile UI. The previous full build is in `artifacts/latest-20261125`.

The latest packaged build is in **`artifacts/rendering-portability-20261116`**. Use its **`Trainer Maker.exe`** for Direct3D 9/9Ex drawing alongside DirectX 11/12 and OpenGL, portable game rediscovery, large generated helpers and simpler scripting. Rebuild shared trainer EXEs with this Maker to include the updated player. The Godot/GameMaker resource helpers, explicit Godot project packs and **Run offline** remain included. Earlier packages are retained.

Two separate Windows apps: **Trainer Maker** creates trainers and debugs C# applications; **Trainer Launcher** is a clean Electron library for playing with your published trainers.

**`Trainer Maker.exe`** edits controls and generates helpers. **`launcher/Trainer Launcher.exe`** uses published trainers. Earlier packages are retained in **`artifacts/current`** and **`artifacts/woa-ui-20261107`**; use the latest build above for the new helper workflow.

### Editable game trainers

Open the [interactive trainer module guide](docs/trainer-module-guide.html) in a browser for a Maker walkthrough, the C# source for all 190 built-in controls, and game-specific authoring examples. The guide works offline.

The [trainer validation report](docs/trainer-validation.md) lists the checks for each game and the controls that still need a live gameplay test.

The [full Windows trainer](artifacts/TrainerStudio-Full-Trainer.exe) contains the nine published game trainers, including theHunter: Call of the Wild. Open a game’s entry in the portable Launcher to see its controls. For a custom build from the projects currently active in Maker, run `node scripts/build-full-trainer.cjs`. Use `--validate-only` to check the selection before building.

Trainer Launcher lists one trainer per game. The managed games use their generated Maker helpers. YOMI Hustle uses a packaged launch companion and works with mods disabled. Source modules and manifests for the Launcher projects are in each trainer’s `Builtin` folder. See [the helper guide](trainers/BuiltinHelpers.md).

- **Terraria** has 23 player controls for a joined client, including healing, item grants, mining at extended reach, movement, teleports and loadout switching. Skip to next dawn/dusk is single-player only. Start Terraria normally, enter a world and attach. [Multiplayer results for all 24 controls](trainers/Terraria.Basic/MULTIPLAYER.md)
- **Bloons TD6** (25 modules) includes match shield refill, Monkey Bank collection, match inspection, cash and lives controls, free tower placements, a free selected-tower upgrade, selected-hero XP, instant and refreshed ability cooldowns, twelve match powers (traps and global powers, plus Tech Bot, Banana Farmer, Portable Lake and Pontoon towers placed after the game's own placement check), fast forward and next round. Combines the former Tower and Power Workshop, External cash and lives, and verified match inspector launchers. **No BepInEx or other loader is needed:** start Bloons normally through Steam, start a single-player match, and attach. Trainer Studio loads its native IL2CPP runtime into the running game the first time a control runs; nothing is installed in the game folder. Powers do not use account power stock, and nothing grants account currency or progression. See the [module guide](trainers/BloonsTD6/Builtin/Towers/README.md).
- **Barotrauma** (25 modules) includes room fire extinguishing, held-item quality, God mode, Unkillable, healing, oxygen, stun, blood loss, crew revival, equipment repair, ammunition refill (Ctrl+Shift+F5), campaign marks, experience and talents, submarine protection, room water and oxygen, held-item protection, see through walls and item spawning. Combines the former Expedition Workshop and Barotrauma Extended launchers. Start Barotrauma through the trainer's **Launch game** button so its helper runtime loads, then enter a single-player round and attach. See the [module guide](trainers/Barotrauma.Extended/Builtin/README.md).
- **Risk of Rain 2** has 26 solo-run controls, including god mode, healing, timed buffs, item and equipment catalogs, skill and equipment recharge, gold, team XP, the difficulty clock, teleporter charge, portals and Mountain Shrine challenges. Start a solo run, attach the trainer, then use **Inspect run and survivor**. [Risk of Rain 2 controls and installation](trainers/RiskOfRain2/README.md)
- **Kerbal Space Program** has 21 flight controls. Inspect the active vessel, orbit, propulsion and resources, set throttle and SAS, operate action groups, load propellant and batteries, or switch the stock flight cheats. The cheat switches affect the flight session.
- **Hasbro’s BATTLESHIP** has 15 controls for solo or multiplayer matches. Toggle **Ship ESP** to see opponent hulls on the attack grid, or choose a commander ability and aim it using the game board. Synchronized energy, shield and trap actions, a shot planner and gunnery statistics sit alongside the solo-only repair, cost-edit and foreign-ability controls. [Battleship controls and shortcuts](trainers/HasbroBattleship/README.md)
- **Your Only Move Is HUSTLE** has 16 controls in Maker and Launcher. In a local match, **Edit combat boxes and timing** follows the attack you choose. Drag a fighter hurtbox or attack hitbox, resize it, or change its active frames. In a private two-player match, **Send ready** previews a received lock against your candidate while **Lock In** is still open. [Portable player](artifacts/Yomi-Hustle-Trainer.exe) · [Editable Maker project](trainers/YomiHustle/Yomi-Hustle.trainer.zip) · [Controls and supported build](trainers/YomiHustle/README.md)
- **HITMAN: World of Assassination** can mark an existing objective achieved in the current contract. In **Complete mission objective**, search for part of the exit, target or kill condition, then run the code for the matching entry. The trainer also reapplies enabled abilities after a mission restart. **Mission story unlocks** lists the current mission’s stories, and **NPC ESP** draws character boxes and distances in supported DirectX 12 frames. [HITMAN controls and setup](trainers/HitmanWoA/README.md)
- **theHunter: Call of the Wild** has five editable controls for health, visibility and noise, reserve coordinates, waypoint distance and healing. Import the [trainer project](trainers/TheHunterCotW/TheHunter-CotW.trainer.zip) in Maker or use `node scripts/install-maker-trainer.cjs hunter --apply`. [Reserve controls and supported build](trainers/TheHunterCotW/README.md)
- **The Binding of Isaac: Repentance** has a small local practice mod to inspect or set red-heart health with the game's debug console. It uses the Lua mod API and is installed separately from Trainer Studio Launcher. [Install and commands](mods/isaac-health-trainer/README.md)
- To reinstall one of these three projects, use `node scripts/install-maker-trainer.cjs ksp --apply`, substituting `battleship` or `hustle` as needed. Omitting `--apply` exercises the installer in a disposable library. Each trainer is editable under **Maker → Projects → Trainer workshop**.
- `node scripts/consolidate-game-trainers.cjs` compiles the Terraria, Bloons TD6 and Barotrauma modules against their current helpers. `--apply` saves and publishes those three trainers and retires duplicate launchers (their publications are kept as `trainer.unpublished.*.json`, and the old Barotrauma project is archived in Maker). `--restore` restores lost Maker projects from the last library snapshot and regenerates Barotrauma's helper. Close Maker and Launcher first.

On 31 October 2026, the new Bloons Inspect Match and Set Match Cash modules ran through LauncherHost in a single-player match and matched the in-game HUD. All 21 earlier Bloons modules were run live earlier that day. The new Barotrauma modules compiled against their helper. On 12 November 2026, the Terraria controls were exercised on a client connected to a separate vanilla dedicated server.

Open **Appearance** in Maker’s sidebar or Launcher’s title bar to choose from ElectUI’s fifteen current presets, updated from the 16 November 2026 UI.

| Collection | Presets |
| --- | --- |
| Essentials | Launcher dark, Light, Instrument |
| Water & Glass | Aqua Flow, Frosted Quartz |
| Metal & Resin | Liquid Chrome, Molten Amber, Gel Drop |
| Optics | Bioluminescence, Soap Film |
| Light & Line | Lumen, Tracer, Blueprint, Halftone, Contour |

Choose Aqua Flow and click a card to send a ripple across its surface. **Motion** controls animation speed (0.25–4×) and lets you turn it off. The system’s reduced-motion setting takes priority. Maker’s code editor follows the selected palette. Previously saved Vivid, Glass, and Porcelain themes still load. To style a floating overlay independently, open a trainer in Launcher and choose **Overlay style**. Newly built portable trainer EXEs include the same choices.

**Controls → Spacing** offers Compact, Default and Roomy layouts. Open **Fine-tune controls** for height (28–56 px), shadow strength, separate button and field corners, and warning/error colors. These preferences carry across finishes; corner sliders fully left and **Use theme** restore the finish’s own values. Instrument uses square switches and fader handles. Light & Line adds pointer lighting, fading traces, drafting measurements, print dots and contour marks using the desktop renderer. Motion off also turns these pointer effects off.

- Open **`Trainer Maker.exe`** at the top of the portable folder (or `launcher/Trainer Maker.exe`) for the **Electron Trainer Maker**. Its project library has searchable game cards, saved icons, running status, and an archive filter. Projects, memory scanning, pointer searches, C# editing/debugging, game API discovery, helper editing, recovery, visual actions, adapters, and Unity setup all open inside Electron.
- `TrainerStudio.exe` remains the optional classic WPF application for existing workflows. Electron Maker's tools do not launch it. Launcher's **Edit in Maker** opens Electron and selects the requested project.
- Open `launcher/Trainer Launcher.exe` for the separate **Electron launcher**. Search its game library or turn on **Running games** to dim games that are not running. Nonmatches stay in place and remain clickable. Select a game to open its trainer controls.

Keep the portable folder together, including `workers`, `launcher/resources`, `trainers`, and `notices`. It includes the required runtimes; no always-on service is required.

The latest combined build lives in **`artifacts/engine-expansion-20261116`**; `artifacts/current` remains the default destination for a full `scripts/publish.ps1` build. Start the latest build's **`Trainer Maker.exe`** and `launcher/Trainer Launcher.exe`. It includes broader automatic engine helpers and dropdown scripting, the rendering and portable attachment improvements, memory, x86 memory, script, x86/x64 debugger, recovery and IL2CPP binding workers, bundled compilers and runtime providers, plus portable .NET 8 references for managed adapter compilation and the resources for building single-EXE trainers. Save your work and close older Maker and Launcher instances before opening these copies; an existing process can retain older APIs. Keep the builder folder intact rather than replacing individual DLLs.

The older release and prototype folders are retained as historical snapshots. The [release audit](RELEASE-AUDIT.md) covers all 20 older app builds, their packaging differences, and the fixes carried forward. Unity IL2CPP generation downloads the required Unity libraries on first use unless they are already cached; those downloaded library caches are not bundled in current releases.

## Electron Maker workspaces

- **Native and script-engine helpers.** Select a Windows x86/x64 game executable and choose **Create helper DLL**. Maker automatically recognizes Godot, GameMaker, LÖVE, Ren'Py, RPG Maker XP/VX/VX Ace/MV/MZ, Source/Source 2 and Unreal project layouts. Supported project files and archive directories supply named scripts, maps, assets or database entries, with clear notes for encrypted/unsupported content. Browse the helper, copy a C# resource path or asset ID, or use named `game.Resources` shortcuts in autocomplete. `game.Project` provides counts, search and exact name/ID/path lookups; archive locations and engine paths stay separate. Unreal helpers also read IoStore/UE5 containers and add `game.Unreal`: after attaching, find live objects by class and read or write their properties by name (`game.Unreal.Player.Get<float>("Health")`), using the game's own reflection data without injection. General native helpers support checked numeric memory recipes and named PE data exports. Glacier, Apex and Enfusion retain their build-specific APIs. [Native helper setup, APIs and limits](trainers/NativeHelpers/README.md)
- **Projects:** create or import a project, reload the library, and restore archived tiles with **Show archived**. **New project** supports browsing for an executable or selecting a running process.
- **Project overview:** edit executable/launch settings and icons, expand **Test saved controls** to test saved versions with inputs, review publication readiness, validate recipes, publish to Launcher, export packages, duplicate/archive projects, and restore a preserved library backup.
- **Trainer workshop:** press **Create helper DLL** to prepare and open a saved C# starter with completion while the game is closed. A five-step progress bar shows the current step and elapsed time. Large games spend most of that time compiling the helper (about 19 of 29 seconds for Risk of Rain 2); generating again for an unchanged game build reuses the helper in a few seconds. Choose **Run** or **Toggle**, then write your logic in C#. **Text input**, **Number input**, and **Slider** insert one-line declarations that automatically create the corresponding inputs. Older memory controls retain their recipe editor. Compile with diagnostics and Roslyn completion. Save/Discard/Keep editing protects control transitions. Raw drafts preserve incomplete values, and **Saved drafts → Resume previous edits** restores work preserved before helper creation. Returning to **Projects** retains the current draft; switching to a different project still asks how to handle unsaved work.
- **Memory scanner:** filter by module/address range, scan/refine/cancel, page results, write a selected value, find/rescan pointer paths, and promote verified results to a control. Old attachment results cannot write to a new process.
- **C# debugger:** select/launch a target, pause/continue/step, open source, inspect threads/frames/locals/children, evaluate and save watches, browse methods/modules, and manage source/method breakpoints and exception policy. Capabilities depend on the chosen CLR/Mono backend.
- **Game API / Custom helper recipes:** browse compiled types and reachable fields, read live fields and collections, and bind selected entities. **Advanced → Custom helper recipes** manually defines named memory values and compiles custom DLLs; **Trainer workshop → Create helper DLL** automatically prepares the game API and opens a starter. **Helper inspector** is beside it for browsing the generated API.
- **ID lookup:** open it beside **Helper inspector** or under **Inspect** to search numeric IDs, names, enum members, and categories from the selected game's compiled metadata. For Terraria, search `ItemID 71` for **Copper Coin**, or `ItemID coin` to browse coin-related IDs. Results show the declaring type and module and let you copy the number or constant symbol. Inventory and live-field reads show known names beside raw values. The game can be closed for lookups; only declared numeric constants are included, and unrelated or unknown values stay unnamed. Classic Maker includes an **ID lookup** tab in Game API discovery.
- **Code recovery:** inspect managed C#/IL, native binaries, and IL2CPP metadata; page large catalogs, cancel recovery, export documents, and create supported field/address drafts. Recovered source is distinct from original debugger source.
- **Action composer:** edit typed steps and nested branches/repeats, adjustable inputs, separate On/Off actions, helper bindings, and personal templates. Preview generated C# and compile both sides before using a generated control.
- **Adapter workspace / Unity & debug setup:** edit starter sources and command manifests, build/export adapters, inspect catalogs/entities, build/launch/test/stop an owned sample, and configure debugger/Unity compatibility. Native compilation requires CMake/MSVC; Unity samples require a licensed Unity Editor with IL2CPP support.

Maker shortcuts operate on the selected attached project. Script toggles report the last completed explicit action, and changing selection, detaching, or losing the backend retires old shortcut callbacks. Disabling a freeze stops future writes; it does not restore an earlier game value. Publishing checks compilation of both toggle scripts before replacing a snapshot.

### Inputs declared in scripts

Choose **Run** for a single action or **Toggle** for separate On and Off scripts. Use the input buttons to insert a declaration, or type one directly:

```csharp
var text = Inputs.Text("text", "hello", label: "Message");
var amount = Inputs.Number<int>("amount", 100, label: "Amount");
var speed = Inputs.Slider("speed", 25, 0, 100, 5, label: "Speed");
var enabled = Inputs.Toggle("enabled", true, label: "Enable feature");
var mode = Inputs.Choice("mode", "Normal", new[] { "Normal", "Fast" }, label: "Mode");

// Write your own logic using the selected values.
Log(text + ": " + amount + " / " + speed);
```

The slider arguments are **key, default value, minimum, maximum, step**. The optional `label` controls the displayed caption; the key identifies the input. Use literal strings and numbers in declarations so Maker can build the inputs without running your script. The numeric type follows the literals (for example, `25f` for a float), or specify it explicitly with `Inputs.Slider<float>(...)` or `Inputs.Number<float>(...)`.

The editor previews the inputs automatically. Saving derives their defaults, types, and bounds from the code; deleting a declaration removes its input. The same controls appear in Launcher and portable trainers. Adjusting an input does not execute the script: **Run**, **On**, or **Off** takes a validated snapshot for that activation. Both sides of a Toggle share input keys; repeat an identical declaration on the other side or read the value with `Inputs.Get<int>("amount")`. Existing inputs created with the advanced Action composer remain supported.

**Checkbox** inserts `Inputs.Toggle(...)`, which returns a Boolean. **Dropdown** inserts `Inputs.Choice(...)` for a fixed list of strings, numeric values or supported enum constants; optional labels control how choices appear. Values and labels carry through Launcher and portable trainers. Use `await Repeat(5, 250, () => { /* action */ });` for five sequential actions with a 250 ms interval, or `WaitUntil` for a bounded readiness check. Both helpers honor Stop and the script deadline. The [scripting guide](docs/scripting.md) includes complete examples, enum choices, asynchronous callbacks, input settings and portable asset access.

When adding declarations to an older control that reads composer inputs with `Inputs.Get<T>`, declare those existing inputs too. Maker identifies any missing declarations before saving so the old inputs are not silently dropped.

The sidebar groups tools under **Create**, **Inspect**, **Package**, and a collapsed **Advanced** section. The project header contains game launch and attachment actions; helper actions live in the workshop, and publishing/build acceptance live in the overview.

The bundled [Barotrauma Extended trainer](trainers/Barotrauma.Extended/README.md) adds 28 controls for local single-player: a live item picker, ammunition and supply spawning, ammo refills, inventory repair, healing, campaign money, and God mode, Unkillable, and visibility toggles. Run `trainers/Barotrauma.Extended/Install.ps1` to bind its helper paths to this computer and publish it, then use **Launch game** from its trainer. Share the complete portable ZIP; an exported trainer alone does not include these helper files. The game-specific bridge is validated for the documented Barotrauma build and requires review after a game update.

The portable folder also includes the [BTD6 command-line tools](trainers/BloonsTD6/README.md): `trainers/BloonsTD6/Builder/BloonsTD6.Builder.exe` and `trainers/BloonsTD6/External/BloonsTD6.External.exe`, rebuilt against current shared services. Their specification scripts bind the historical recipes to a chosen local installation after checking the supported game files. The [complete artifact review](ARTIFACT-REVIEW.md) records the restored tools and helper error-handling fix. Older editions remain in their original folders; `artifacts/previous-main-20261029` preserves the main build from before that review.

## From maker to launcher

### Build one portable trainer EXE

New portable builds identify games by executable name and relative installation hints. Launcher looks for a matching running process, a nearby installation, Steam libraries and Windows installation records, then remembers the location on that computer. It can rediscover a moved game without the author's drive paths. **Locate game** is also available for ordinary published trainers when discovery is ambiguous or the installation is unusual. Eligible changed builds still pass per-control binding checks; automatic discovery of them also requires the expected installation layout. Maker can recover a missing saved installation before launching, attaching or generating a helper.

Newly built trainers include automatic runtime rebinding for eligible Unity Mono and IL2CPP controls. The builder records the exact fields, methods and object paths used by both sides of each control. On attachment, the player refreshes those bindings against the installed game and checks every required signature before running an action. The generated helper DLL stays unchanged. The control shows its verification time; a failed check disables that control while independent verified controls remain available.

The refresh targets 2–3 seconds for a small dependency set. Metadata refresh has a 30-second guard; reading the source catalog, extracting the portable runtime and first-time attachment add time outside that guard. A batch shares verified file reads and parsed catalogs; its content-keyed binding cache lasts for the worker process, and current files are still checked before reuse. A read-only Risk of Rain 2 benchmark with 130,723 catalog members, 126 modules and eight control groups measured 1.40 and 1.44 seconds with warm filesystem caches. See the [benchmark report](artifacts/helper-rebinding-benchmark-20261114/report-final.json). The player checks all catalog input modules, including game DLL changes that leave the small game executable unchanged. Ambiguous, removed or changed signatures are rejected; a successful check establishes compatible member shapes, not unchanged gameplay logic.

Build the trainer EXE again with this Maker to include the manifests and updated player runtime. Existing exported EXEs do not acquire the new resolver automatically. Dynamic helper lookup, mixed raw-memory scripts, and game-specific providers without qualified update support retain their accepted-build requirements. The build result reports how many controls support automatic rebinding. **Automatic helper DLL regeneration is not part of the exported trainer.** Structural changes require review in Maker and may require helper regeneration, script/provider changes and another export. Compatible updates reuse the existing helper without requiring Maker on the player's computer.

The repeatable [portable rebinding smoke test](scripts/smoke-rebinding-portable.cjs) uses the packaged Maker to generate a helper and export a trainer, then changes an owned Unity Mono fixture's assembly. It checks moved metadata tokens, an unchanged game EXE and a changed EXE, helper reuse, and isolation of a control whose field type changed, with the builder library unavailable and no SDK on the player's PATH. It borrows an installed Mono runtime read-only and does not launch the installed game. Set `TRAINER_STUDIO_TEST_UNITY_MONO_GAME` to a Unity Mono executable, build `tests/TrainerStudio.UnityRuntimeFixture/MonoAttach/Build.ps1`, then run `node scripts/smoke-rebinding-portable.cjs artifacts/rebinding-20261114`. Native IL2CPP validation has metadata fixture coverage; the updated-game portable smoke covers Mono.

Open **Project files** in Maker to import supporting DLLs, loaded scripts, or data. Maker stores its own copies. Generated helpers are registered with their source and matching portable PDBs. Uncheck a file to keep it in Maker while excluding it from the next trainer build. Generated source and symbols stay builder-only; script files needed at runtime remain selectable.

Open **Build trainer EXE**, select the games and runtime files, choose an output `.exe`, then **Validate build** or **Build EXE**. The build uses saved controls and remembers your selections. It checks accepted game builds, both sides of script toggles, and required dependencies before replacing the output. Cancellation or validation failure preserves the previous EXE. Classic Maker exposes **Project files** and **Build trainer EXE** on the project page as well.

Distribute only the resulting EXE. It includes the player and its runtimes and automatically extracts into `%LOCALAPPDATA%\TrainerStudio\portable\cache`; later launches reuse the cache. Each saved output path has its own bundle identity and preferences under `portable\state`, independently of Maker and the normal Launcher library. Rebuilding the same output preserves its preferences; choosing a different output creates an independent bundle. Close a running older build before opening a newer build of the same bundle. Game installations remain separate and must match their configured executable paths.

Original `#r` and `#load` paths resolve through the copied project files. Import their dependent assemblies and loaded scripts too. Use `AssetPath("data/settings.json")` for supporting data, for example `System.IO.File.ReadAllText(AssetPath("data/settings.json"))`. Missing or unchecked dependencies block a build; direct absolute supporting-file paths need conversion to this API. Arbitrary dynamically constructed paths cannot be discovered automatically and must use the project asset API to remain portable.

Maker retains build records, saved source, and matching bootstrap/host/worker/helper PDBs under `%LOCALAPPDATA%\TrainerStudio\builds`. A data-only rebuild reuses the runtime's matching symbols; it does not manufacture new symbols for unchanged binaries. Imported third-party DLLs can retain supplied symbols, but missing PDBs cannot be reconstructed from the DLL.

**Archive game** removes a game from active Maker lists and new build selections while retaining its project and files. In **Projects**, enable **Show archived** and select its tile to restore it. Existing publications and previously built EXEs are unchanged.

Developer release builds run `scripts/publish.ps1`, which supplies `builder-resources/portable` alongside Maker. End-user EXE builds require neither an SDK nor npm. `node scripts/smoke-portable.cjs <release-directory>` exercises a delivered build using an isolated library and owned fixture, checks cold/warm extraction, and runs bundled scripts after their original files and builder catalog have become unavailable.

1. Add a project in Maker. Choose its executable, custom name/icon, and launch settings.
2. Press **Create helper DLL** to open its checked C# starter, then create, save, and verify controls in the workshop. Saved script controls and persistent module, pointer, or pattern recipes can be published. Session-only absolute addresses must first be replaced by a persistent recipe.
3. From the project page, click **Publish to Launcher**. This copies a snapshot of its saved controls and custom icon into `%LOCALAPPDATA%\TrainerStudio\published\<project-id>`. Subsequent maker edits do not change that snapshot until you publish again.
4. Open **Trainer Launcher**, select its card, launch the game, and choose **Attach trainer**. Multiple game instances bring up a process picker. Toggles, sliders, buttons, watches, script controls, and hotkeys operate on the selected attached process.

Launcher shows **Script results** above the controls. It opens when a script runs and displays `Log(...)`, console output, completion and errors, with the control name and timestamp. Copy or clear the visible output using the panel buttons. The current attachment retains up to 200 log entries. Script cards show Ready, Running, Completed, Stopped, or Failed; these describe execution, not a game setting.

Scripts can report a value read back from the game using `ReportState(key, label, value, subject)`. Launcher displays that value with the character/subject and last-checked time. Run Inspect again after changing characters or game state. Detaching invalidates the displayed observation; stopping a script or detaching does not undo an earlier one-shot memory change.

**Script toggle** controls have separate On and Off source tabs in Maker. Both scripts must compile before publication. Maker and Launcher show the last successfully applied action, mark pending actions busy, and return to unknown after failure or detachment. This is not continuous monitoring of the game setting. **Apply Off** is available even when the previous state is unknown; disconnecting does not automatically execute it.
5. **Edit in Maker** stops the launcher's active controls and opens that project in the authoring app. Only one app can own a particular target at a time. Detach in Maker before using the launcher again.

Saved Maker games appear in the launcher immediately, even before a trainer is published. Those games can be launched or opened in Maker; trainer controls become available after publication. A published snapshot takes precedence over its draft, and removing a publication leaves the saved game visible. The launcher does not contain sample or unverified game cheats. Generated actions with eligible signatures can revalidate after an update without replacing the publication. Other controls require build review in Maker.

If the Launcher runtime disconnects or times out, use the failure banner’s **Reconnect** action. The failed host exits before replacement; attachment, controls, and hotkeys remain off until explicitly re-enabled. No timed-out action is replayed.

Launcher shows dismissible success, failure, and information cards. Script success appears after execution completes; it describes the script result, not a continuously verified game setting. Hover or focus a notification to keep it visible. Replayed script status does not repeatedly show the same notification.

Use **Find a control or shortcut** inside a trainer to narrow its controls by name, kind, or keybind. Searching does not stop active controls. **Ctrl+K** or **Ctrl+F** focuses and selects the current search. Results update while typing; **Clear** or **Escape** in the search box restores all options. Game menus show matching controls only. Their **Search** button or **Ctrl+Shift+F** opens the floating overlay for text entry; returning to the game menu keeps the filter. Click a control's shortcut chip or **Set shortcut**, press a combination, then save. **No shortcut** disables that binding; **Restore default** uses the published trainer's binding. Custom shortcuts are saved locally in `%APPDATA%\TrainerStudio\launcher-keybindings.json` (under `TRAINER_STUDIO_DATA_ROOT` when set), and survive Launcher restarts and republishing while control IDs stay the same. Duplicate or unavailable shortcuts report an error. Hotkeys pause while a shortcut dialog is open and remain limited to the attached trainer.

After attaching, choose **Open overlay** for a wider panel with the same controls, search, shortcuts, and results as Launcher. Choose a look from the **Overlay style** dropdown in either window: **Glass**, **Solid**, **Midnight**, **Forest**, **Terminal**, or **Compact**. Glass uses native acrylic blur on supported Windows 11 systems and a readable fallback elsewhere. The other styles use opaque backgrounds; Terminal has green square-edged controls and monospace text, while Compact fits more controls in less space. Preferences persist across restarts, and changing styles keeps your search and controls in place. The unlocked panel can be dragged and resized and stays above other windows, including while the main Launcher is minimized.

Turn on **Lock to game window**, or click **Lock to game** in the overlay's title bar, to keep the panel in place over the attached game's client area. A locked panel follows game-window movement and size changes and stays docked to the game edges nearest to it: a panel near the right edge stays on the right when the game window gets wider or changes resolution. You can still drag the title bar or the edges to move or resize a locked panel inside the game. Following pauses while you hold it and resumes from where you let go. Launcher remembers each trainer's locked position until Launcher closes, including after the overlay is closed and reopened. The panel hides when the game is minimized, unavailable, or behind another application. It follows the active game window when a startup window is replaced and stays visible while using that game's owned dialogs. Returning to the game restores it without taking focus. A small game window can temporarily shrink the panel; it returns to its chosen size when the game window grows, and unlocking restores it within the screen. Use windowed or borderless games; this external panel does not inject into exclusive fullscreen rendering.

To draw the trainer **inside the game's own frames**, attach a 64-bit Windows game, choose **Open internal menu** in Launcher, and return to the game. **Internal renderer** defaults to **Auto detect**. Select **DirectX 9 / 9Ex**, **DirectX 11**, **DirectX 12** or **OpenGL (WGL)** to use a specific renderer for this attachment. The same backends support script drawing. Launcher reports which backend presented the menu. Hold **Ctrl+Shift** and use **↑ / ↓** to select a control, **Tab** to select its next input, **← / →** to adjust a choice, slider or checkbox, **Enter** to activate it, or **Delete** to run a toggle's Off script. **Ctrl+Shift+Space** hides and reopens the menu while the game has focus.

DirectX supports full-frame presentation to single-sample, 8-bit SDR swap chains. DirectX 11 can pick up a running game. DirectX 12 needs the game's presentation queue. On either supported HITMAN 3.290.1.0 build the renderer locates the existing game swap chain and its DirectX 12 presentation queue when the internal menu or ESP starts. It follows a replacement chain when the game changes its display mode. Other DirectX 12 games can expose their queue by recreating the swap chain. OpenGL supports Windows WGL games that redraw the full frame before each swap on a double-buffered, non-stereo 8-bit RGB drawable. The presenting thread must have the game context current on the main window or a child covering its entire client area. For an unsupported renderer, or to use the mouse in windowed or borderless play, choose **Open desktop menu**. Use **Open overlay** for typing text or precise numbers.

Choose **Internal menu size** on the trainer page to use Compact (440 × 480), Standard (540 × 600) or Wide (640 × 600). Wide is the default. Changes apply to the current menu and carry over to future sessions. The main Launcher starts at up to 1440 × 900 and fits the available display area.

With HITMAN focused, **Ctrl+Shift+Space** defaults to the internal menu. An explicit desktop-menu choice takes precedence for the attachment. For fullscreen ESP, select **In game only** under **Script drawing**. The renderer status identifies a confirmed presentation.

**Ctrl+Shift+Space** also hides the panel, including when Launcher is minimized. Change or disable the shortcut with **Overlay shortcut** beside Open overlay. **Open Launcher** brings the main window back. Closing only the overlay keeps the attachment. Detaching, changing trainers or losing the game session closes it.

## Using the app

1. Add an executable or choose **Running processes** in Maker's **Projects** page. Rename the profile, choose an icon, and configure launch arguments in **Edit profile**. Running instances are recognized without attaching or enabling controls.
2. Select a tile, launch the application if necessary, then click **Attach** for trainer work or **Debug** for C# debugging. Multiple matching instances require a selection.
3. In **Trainer workshop**, scan a known integer or floating-point value, change it in the target, then refine using changed/unchanged/increased/decreased comparisons. Scans are cancellable and show result caps explicitly. Choose a loaded module, optional start/end addresses (exclusive end), and a limit from 1 to 5,000,000 results. Module and address filters intersect. A capped scan excludes further addresses; narrow the range or raise the limit and start a new first scan. The result list is paged in groups of 100.
4. Select a result to write a value or create a control. Absolute addresses belong to that particular process session. Use module offsets, pointer chains, or unique byte patterns for recipes that can resolve again after restart. A pointer step dereferences the current address and then adds its offset. Module offsets and addresses accept decimal or `0x` hexadecimal values.
5. Save buttons, freeze toggles, sliders, watches, C# script actions, or script toggles with explicit On and Off scripts. Hotkeys such as `Ctrl+Shift+F1` are registered for the selected attached profile. A freeze stops writing when disabled; it does not restore an obsolete game value.

Profiles, icons, and script source are stored in `%LOCALAPPDATA%\TrainerStudio`. Saves are atomic and retain a `profiles.json.bak`. Corrupt or newer-schema libraries are preserved instead of being overwritten. Game build fingerprints include the executable and its adjacent managed assembly. A changed build requires acceptance for fixed-layout controls and custom scripts. Eligible generated actions instead check their signatures and current values before activation; **Validate recipes** checks resolution without executing controls.

The generated helper exposes supported fields, collections, and runtime methods. It does not infer which operations implement a desired game action. The optional Barotrauma extension supplies game-specific actions separately. Managed objects may move during garbage collection; a found memory value alone does not prove a persistent trainer recipe.

## Visual action builder

Open **Create → Action composer** in the Maker sidebar to combine existing helper values into a reusable action. Start with a template or add Read, Set, Add, Toggle, If/Else, Delay, Repeat, Log, Report State, and game adapter command steps. **Inside** adds a child to a condition or repeat; **Else** adds the alternative branch. Duplicate and move steps to arrange execution. A result name makes that typed value available to later steps in the same branch.

Use **Adjustable inputs** for numeric entries, sliders, Boolean switches, labeled numeric/enum choices, and identifier text. Bind a step operand to an input instead of hardcoding its value. Maker, Launcher, and the overlay show these input forms. Changing them does not run anything: the next explicit activation uses the displayed values; hotkeys use saved defaults. Numeric input travels as text so 64-bit integers remain exact. Sliders require a range that the display can represent exactly; use numeric entry for larger integers.

Enable **Separate On / Off actions** for a script toggle. **Preview C#** shows generated code without executing it. **Generate and use action** creates a draft and checks compilation; save, test, and publish through the usual workflow. Each generated action embeds its helper snapshots. Editing generated C# switches to custom-code mode and retains the visual steps; explicitly generating again replaces the customized source. Helper edits do not silently change an existing action.

Actions stop at the first failure, cancellation, or deadline; previous changes remain applied. Repeat counts are bounded to 1–1,000 and each action supports up to 256 steps with eight nested levels. Managed fields resolve afresh in a separate bounded pause on every operation, including finite repeats. Script deadlines can be set from 1 to 3,600 seconds, defaulting to 30. Freeze/watch refresh intervals remain 30–60,000 milliseconds. Control duplication clears the duplicate's hotkey; up/down buttons save control order for the next publication. Save a personal template to reuse its steps and input definitions in another project; choose the current project's field and adapter bindings when applying it.

## Inventory and entity fields

**Discover game API → Inventory / entities** exposes reachable one-dimensional arrays and standard `List<T>` collections in supported x64 CLR/CoreCLR games. Browse a page of up to 64 items, choose a scalar value or an entity field, and bind it either to an exact unique key or to an explicit slot index. Integral, enum, and read-only string identifiers can serve as keys. String keys are exact ordinal matches, not truncated display labels.

Keyed actions resolve the collection again and require exactly one matching element before writing. Missing or duplicate keys stop the action; there is no fallback to an old index. Key searches examine at most 1,024 elements with a bounded inspection budget. Slot bindings mean the current occupant of that position, so reordering can change which item is affected. Collection templates are not executable until an item and value have been selected and freshly read. The resolver does not resize collections, replace object references, or invoke game getters/methods.

## Game adapter workspace

Open **Adapter workspace** to create a CoreCLR, native C++, or Unity IL2CPP starter. The workspace keeps editable source files and command metadata, build output, and diagnostics. Building does not launch a game or invoke a command. C# adapter builds use the bundled Roslyn compiler and .NET reference assemblies; creating the .NET example game additionally requires a .NET SDK with .NET 8 support. Native builds require CMake/MSVC. Unity player builds additionally require a configured, licensed Unity Editor with Windows IL2CPP support.

Use the source tree to add, rename, and edit C#/C++ files. **Command catalog** provides forms for command IDs, labels, typed arguments/results, and defaults, with an **Advanced JSON** view for the same manifest. Double-click a compiler diagnostic to open its source location. **Build example game → Launch sample → Test sample actions** builds and exercises a separate, owned example process. **Stop sample** ends that process; closing the workspace also cleans it up. **Live catalog / entities** can inspect either that sample or the attached project and page through its entities.

After **Launch sample**, choose a **Command from running sample** and select **Run command on sample** to test your own handler. Classic Maker puts these controls on the **Test sample command** tab. The form uses the compiled command’s arguments, defaults, and bounds. Text arguments offer IDs from the most recently browsed sample page. Inspect the returned values or browse the entity again to verify the change. Relaunch the sample to test an edited command or handler.

Adapters expose declared commands and entity collections to the visual builder and C# `CallGameAction(...)` API. Authors implement the game-specific handlers and game-thread dispatcher. The disposable examples cover inspecting inventory, changing resources, spawning, and teleporting. They demonstrate the SDK; they do not make these operations automatically available in an arbitrary commercial game.

**Load on next launch** affects only the explicitly launched process. CoreCLR uses the documented [.NET startup hook](https://github.com/dotnet/runtime/blob/main/docs/design/features/host-startup-hook.md). The native sample loads its declared adapter at startup; the Unity source sample uses a [native plugin](https://docs.unity.cn/Manual/PluginsForDesktop.html) and an `Update` dispatcher. Existing native/IL2CPP games require a compatible plugin/mod loader or a custom integration. This workspace does not provide universal attach-time injection or automatic arbitrary method invocation.

Adapter requests are bound to the attached process, its start time, the accepted build, and required module hashes. They have deadlines and are never automatically replayed after a lost response. A timeout may mean a game action completed before its reply was lost; inspect the game before repeating it. Stop/detach cancels pending work but does not reverse completed actions.

Trainer packages include editable adapter source and manifest-listed runtime assets with hashes. Publications copy immutable assets, so editing a workspace does not modify a published trainer. Imports remain unpublished with adapter launching disabled until explicitly configured for the local target. New authoring features use storage schema 2; this version also reads existing schema 1 libraries and packages. Recovery drafts containing new settings use a separate `.v2.json` file so an older Maker cannot overwrite their visual definitions.

## Automatic helpers

Select a project and press **Create helper DLL**. In Electron Maker the button is above the workbench; in classic Maker it is on the project page, control builder, and C# script toolbar. The same workflow reads the game's metadata, builds and registers its typed helper, checks the starter, prepares completion, saves the control, and focuses its editor. The game can remain closed. No SDK installation, AI service, discovery dialog, or manual DLL reference is needed. Progress shows the current stage; **Cancel** is available until saving starts.

Start typing after preparation finishes. Type `game.` or press **Ctrl+Space** to explore the generated API. A `me` alias is included only for one clear local gameplay player root; otherwise the starter exposes the available static roots. Service/profile references, cached player arrays, and ambiguous roots remain available through their explicit paths. Unity aliases also require gameplay actor metadata and a matching local selector for an indexed player array. Generation and starter checks do not run a game action. Small value structs whose fields are one to four numbers or Booleans become typed record structs passed by value; on the managed runtimes every other struct is a copy with its own fields and methods (see [What a generated helper can do](#what-a-generated-helper-can-do)). Managed C# and Unity inputs use their respective metadata preparation paths; large Unity IL2CPP inputs can take several minutes on the first build.

The current helper and its registered project files survive Maker restarts. An unchanged game build reuses the verified helper and saved starter. A new build refreshes a starter only when it has no saved or open edits; customized starters remain separate. Raw On/Off source, incomplete form values, and visual action data are preserved before the editor changes. Electron's **Saved drafts → Resume previous edits** and classic Maker's **Resume previous edits** let you choose a preserved snapshot; resuming also preserves the editor being replaced. Cancellation or generation/save failure leaves the existing editor available. If the final helper manifest cannot be saved, the previous saved starter, project, and backup are restored before another Maker can read them.

New managed helpers put the game name in a namespace. Keep the starter’s `using` directive and `new Game(Api)` line. For example, the Risk of Rain 2 helper exposes `CharacterBody body = game.Player;`. The `#r` line identifies that exact DLL. Older controls keep their original spellings through their existing references.

Electron Maker and classic Maker can keep a readable helper alongside the DLLs used by older controls in the same project. Ordinary files and runtime assets share a 512 MiB allowance. Generated editor files such as the member index, source and symbols can bring the project total to 1 GiB when stored with their matching helper DLL. Ordinary imported files are limited to 128 MiB; registered generated helper files support up to 512 MiB, with the complete helper build still limited to 512 MiB. Large member indexes work through generation, caching, inspection and project export/import. Open libraries containing a project above 512 MiB with the updated Maker. Use **Create helper DLL** for the new starter or **Helper inspector** to browse the version pinned by an existing script.

Open **Helper inspector** to search by either the generated C# name or the original game symbol. **Copy access path** copies a reachable member such as `game.Player.BaseMaxHealth`. For an instance member, the details identify the object type you need. **Copy type alias** supplies a C# `using` directive for a generated type, including types in existing helpers. Put the directive below the script’s `#r` line and above its first statement. The details also show the original signature, module, token and reason for unavailable members. **Ctrl+F** focuses search and the arrow keys select rows.

### What a generated helper can do

Every helper, on every runtime:

| You write | What it does |
| --- | --- |
| `game.Player.Exists()` | True when the object exists right now. `game.Player` is a path that is followed again on every use, so it can be null between sessions. |
| `value.RuntimeTypeName()`, `value.Is<T>()`, `value.As<T>()`, `value.TryAs<T>()` | The object's actual type, and the same object as a more specific class. `As` throws when it is not a `T`; `TryAs` returns null. `Reinterpret<T>()` skips the check. |
| `game.Player.Pin()` | Holds the object the path refers to now. Later uses skip the path and keep that object. The hold ends with the script run or after two idle minutes. |
| `list.Count`, `foreach (var item in list)`, `list.Where(…)` | Collections report their size and enumerate 64 elements per request. `Page`, `At`, `SetAt` and `ByKey` are unchanged. |
| `game.Types.Item.MaxStack` | Constants (`const` fields) are compiled into the helper. Reading one does not contact the game. |
| `game.ReleaseHandles()` | Releases everything the script run holds in the game, for a loop that touches thousands of objects. Read a value again before using it afterwards. |

Helpers for Unity Mono games, Terraria and Barotrauma also have:

| You write | What it does |
| --- | --- |
| `var hit = body.lastHit; hit.damage = 5; body.lastHit = hit;` | A struct that is not passed by value is a copy with its own fields and methods. Changing it changes the copy; assigning it back applies it. `game.Types.Stats.New()` creates an empty one. |
| `game.Types.DamageInfo.New(…)` | Calls a constructor. Unity components and scriptable objects are excluded: Unity creates those itself. |
| `inventory.TryTake("potion", ref item)` | `ref` and `out` parameters are C# `ref` parameters; their values after the call come back with the result. |
| `actor.scores["kills"] = 12`, `actor.tags.Add(4)` | `Dictionary` fields are a `GameDictionary<TKey, TValue>` with `Count`, the indexer, `ContainsKey`, `TryGetValue`, `Remove`, `Clear`, `Keys` and `Values`. Sets, queues, stacks and other sequences are a `GameCollection<T>` with `Add`, `Remove`, `RemoveAt`, `Insert` and `Clear`. |
| `int? bonus`, `char grade` | `Nullable<T>` of a number, Boolean, character or enum, characters, and pointer-sized integers (as `long`/`ulong`). |
| `value.Dynamic().Get("Level")`, `.Set(name, value)`, `.Call(name, args…)` | Any field, property or method of that object by name, including non-public and inherited ones. Use it for members the inspector lists with a limitation, such as members of generic and framework types. |
| `game.Dynamic.Type("RoR2.Run").Get("instance")`, `.Call(…)`, `.New(…)` | Static members and constructors of any loaded type by name. `game.Dynamic.Type<T>()` takes one of the helper's classes; `.TypeObject` is the game's `System.Type` for a method that takes one. |
| `game.Box(5)` | A number, text or enum for a parameter the game declares as `Object`, or as a type outside the typed API. |
| `game.FindObjects<T>()`, `game.FindObject<T>()` | Unity Mono only: every loaded, active Unity object of that type, through `Object.FindObjectsOfType`. It searches the scene, so call it once and keep the result. |

A member reached by name is resolved in the game when the call runs: a wrong name or argument is a script error at that point, not when the script compiles. The game picks the overload that fits the arguments; C# number literals convert as they do in C#, and a fraction is never dropped to fit an integer parameter. A by-name call counts as a method call, so it needs the same session state as one (a loaded single-player world in Terraria and Barotrauma).

Types the helper has no class for (framework types, generic instantiations, delegates) are plain `GameObject` values. Pass them on, narrow them with `As<T>()`, list them with `AsCollection<T>()`, or reach their members with `Dynamic()`.

Not available: generic methods (call a non-generic overload or `Dynamic()`), pointer parameters, asynchronous and coroutine methods through the typed API, creating new delegates from a script, and after-method rules outside the verified Terraria build. Helpers for Unity IL2CPP games use the attached native runtime, which does not yet construct objects, lease struct copies, return `ref`/`out` values or resolve members by name; those members stay listed with their limitation.

A helper binds at most 250,000 members. When a game exceeds that, structs, constructors and by-name-only signatures are left out module by module, engine libraries first; the helper's notes name the modules, and `Dynamic` still reaches them. Helpers for large games are roughly twice the size they were (Risk of Rain 2: 60 MB instead of 34 MB, generated in about 42 seconds instead of 29).

A helper generated earlier keeps working unchanged, with the limits it was generated with. Press **Create helper DLL** again to get a new helper with a new `#r` line; controls keep the helper their `#r` line names until you change it. A game that was already running with an earlier Trainer Studio runtime loaded must be restarted before a new helper's struct, constructor and by-name features work in it.

Autocomplete shows names before loading the selected suggestion's documentation. Type a dot for immediate member suggestions, or press **Ctrl+Space**; **Tab** or **Enter** accepts a suggestion. Electron filters complete suggestion lists locally, while larger lists request more specific matches as you type. Both editors reuse C# analysis and discard superseded requests.

Numeric and Boolean fields on supported CLR static-root paths, including `game.Player`, use the attached process directly after an ordinary game launch. The worker routes strings, object references, collections, supported structs and fields on objects returned by methods or collection pages through the game's verified runtime. Eligible enum fields use the external resolver when the catalog includes their underlying storage, and the game-thread runtime otherwise. These routes also apply to older generated helpers with a verified runtime binding. On Barotrauma, set up the runtime and launch through Maker or Launcher to use game-thread fields and methods.

On the verified Terraria build, supported methods and after-method hooks load the bundled runtime automatically when first used after attachment. No DLL is required at startup, no game files are installed or changed, and the game can already be running from Steam. **Runtime details** explains this support. Unity IL2CPP helpers work the same way without any setup: start the game normally, attach, and the first method, field or collection call loads Trainer Studio's native IL2CPP runtime into the running game. It needs no BepInEx, Doorstop or game-folder files; see [Bloons TD6 without BepInEx](#bloons-td6-without-bepinex). Unity Mono helpers (for example Risk of Rain 2) work the same way through Trainer Studio's own [attached Mono runtime](trainers/HelperRuntime/UnityMonoNative/README.md), which loads through the game's Mono runtime on first use; Maker no longer installs BepInEx for them, and a game's existing mod loader is left alone. Barotrauma retains its separate optional runtime setup for supported features; review the component version, status, and exact file changes before installing, updating or removing a component. Helper generation does not load a runtime or launch the game.

Each generated runtime helper carries its matching bridge DLLs and a hashed version manifest in Project files. These assets travel through publication, export/import, duplication, and standalone trainer builds. Terraria verifies and stages that exact snapshot in Trainer Studio's private data folder before loading it into the attached process. Unity IL2CPP helpers use the app's native attached runtime instead, together with a compact copy of the helper's verified binding catalog. Other runtimes verify the snapshot during their explicit setup. Updating Maker does not silently substitute a different bridge. Keep the required bridge files selected. The pinned loader packages remain part of the complete app distribution; matching Unity reference libraries are downloaded into the local cache when needed.

For the verified original **Terraria 1.4.5.8** executable, keep **Target executable** pointing to the normal Terraria installation. Launch through Steam, enter a single-player world or join a server, and attach. Ordinary fields such as `game.Player.StatMana` use direct attached-process access. Methods and persistent hooks load the bundled .NET Framework runtime when first used. A joined client can use the approved local-player controls in the [multiplayer results](trainers/Terraria.Basic/MULTIPLAYER.md). Other gameplay writes and method calls still require single-player.

To keep reach enabled for all ordinary tools and block placement, create a Toggle control. Keep the exact `#r "trainer-helper:..."` line and generated `game` construction in both scripts. Add this for **On**; the slider is declared in one script line:

```csharp
var amount = Inputs.Slider<int>("amount", 5, 5, 100, 1);
game.Player.After("ResetEffects").TileRangeX = 5 + amount;
game.Player.After("ResetEffects").TileRangeY = 3 + amount;
```

For **Off**, use the original game names as string arguments to `ClearAfter`. String lookups in `After` and `ByKey` also use original game names.

```csharp
game.Player.ClearAfter("ResetEffects", "tileRangeX");
game.Player.ClearAfter("ResetEffects", "tileRangeY");
```

Terraria resets its base tile range to 5 horizontally and 3 vertically during `ResetEffects`. The two hooks keep the chosen extra range across ordinary mining tools and block placement without changing individual items. `blockRange` affects placement but does not extend the separate mining range check, so a persistent `blockRange` assignment alone is insufficient. Fixed reach checks, such as pylon range, retain their own limits. Use a newly generated helper for these static-field aliases; existing helper references remain immutable.

`After` explicitly keeps a numeric, Boolean, or enum field at the requested value after a selected parameterless instance method returns. It supports instance fields and static fields declared on the hook method's type. Its target is resolved from a stable game path on each invocation, so the rule follows the current local player instead of retaining an old object. Ordinary static field reads and writes remain static operations; the instance path selects which method invocation can apply a persistent rule. `ClearAfter` removes the rule and lets the game calculate its normal value again; it can also be used after returning to the menu or while trainer writes are paused. The On script finishes immediately; the attached trainer renews its rule in the background. A script that fails, times out, or is stopped loses its own rules. Pausing writes suspends active rules, resuming re-enables them, and detaching or closing the trainer clears them. If the worker disappears without cleanup, unrenewed rules stop within five seconds. Closing the game also removes them. Generating a helper alone does not enable an override.

The BTD6 Unity 6000.3.23f1 / metadata-39 build passed offline helper generation, starter compilation, and generated-type completion, followed by 41 bounded live checks in a separate staged game copy. These covered owned fixture reads/writes and collections, exact overload calls on the Unity thread, native `InGame.instance` access, `Time.get_frameCount()`, and the real `Assembly-CSharp` scalar methods `Math.Clamp01` and `Math.Lerp`. The [opt-in harness](tests/TrainerStudio.UnityRuntimeFixture/README.md) and [recorded transcript](trainers/BloonsTD6/HelperRuntimeAcceptance.txt) describe the exact scope. This does not qualify gameplay writes or arbitrary game methods; protected values such as cash/lives retain their game-specific invariants.

### Bloons TD6 without BepInEx

Bloons TD6 is a Unity IL2CPP game. Its helper calls now run through Trainer Studio's [attached IL2CPP runtime](trainers/HelperRuntime/UnityIl2CppNative/README.md) instead of a BepInEx plugin:

1. Start Bloons TD6 normally, for example through Steam, and start a single-player match.
2. Open **Bloons TD6** in Trainer Launcher (or Maker) and choose **Attach trainer**.
3. Run any control. The first one loads the runtime into the game; later controls reuse it until the game exits.

Nothing is copied into the game folder and no loader is configured. **Runtime details** in Maker reports "No setup is needed". The runtime runs only the members in the helper's verified catalog, on Unity's main thread. If you update Trainer Studio while the game keeps running, the copy already in the game accepts the new helper; restart the game to load the updated runtime itself. Older Doorstop/BepInEx files left in a game folder are ignored, and Maker never installs or removes them.

Helpers now also pass small game value structs (one to four numeric or Boolean fields) by value, for example BTD6's `ObjectId` and its own `Vector2`/`Vector3`. This made the game's real tower-placement check available, so the Tech Bot, Banana Farmer, Portable Lake and Pontoon powers place their towers only where the game allows them.

Live verification on 31 October 2026 used the installed Steam build (GameAssembly SHA-256 `CAF18ADD…689C`) in Standard/Easy matches on Monkey Meadow and Logs, attaching to the normally launched game. All 21 saved controls ran through Maker's control path: cash 3,700 → 28,700, lives 200 → 5,000, two free Super Monkey placements, instant cooldowns on/off, fast forward on/off, next round, Monkey Boost, Thrive, Time Stop, Super Monkey Storm, the four traps on the track, Tech Bot, Banana Farmer and Portable Lake on land during a round, Pontoon on Logs' pond, free Dart Monkey upgrades 1-0-0 → 1-1-0 → 2-1-0, hero XP (Obyn level 3 → 11) and five refreshed ability cooldowns. The checks also confirmed correct refusals (Pontoon on land, an occupied spot, the track, a closed crosspath, a hero for the tower upgrade) and that account power stock was unchanged. The published trainer then ran Add Match Cash and Set Match Lives through the real LauncherHost. Cursor-mode hotkeys for the placement powers use the same code path but were not driven with the physical mouse. Ninja Kiwi states that modified play can flag an account; use single-player and a test account.

The Barotrauma helper bridge accepts only the individually verified 1.13.4.0 and 1.13.5.0 assembly hashes. Accepting a changed build in Maker cannot bypass those checks. Live 1.13.5.0 verification covered eight real scalar fields, two collection reads, game-thread scalar and XNA `Vector2` method calls, context guards, and handle release. Player writes and populated collections in a local tutorial remain unverified; full Barotrauma runtime acceptance is still pending. The opt-in `BarotraumaHelperRuntimeLiveTests` test records this remaining check and restores its temporary field write. Existing Basic/Extended adapter build restrictions remain separate.

**Discover game API** and **Edit helper** remain available for selecting individual fields and defining named address recipes. **Recover C# / IL** is a separate read-only assembly/type/method browser for missing source, with C# decompilation, IL disassembly, search, cancellation, and export of the selected recovered document. Recovery runs locally without attaching to or executing the game.

In normal **Trainer Maker**, select a project and open **Inspect → Network methods**. Leave the filter blank to browse networking candidates, or search for a name such as `send_account_update`. Select an overload to see its ordered arguments, recorded types and defaults, return type, source and networking evidence. Use the arrow keys to compare overloads. For the supported HUSTLE build, searching `send_action` shows the committed-move receiver in the stock game scripts.

Choose **Insert into script**. For supported Unity Mono, Unity IL2CPP and verified Terraria projects, Maker automatically prepares the C# helper and selects its portable runtime files when needed. It keeps existing controls and checks the exact overload against the generated DLL. A static method can be called directly. For an instance method, Maker looks for a reachable game object or an initialized helper variable in scope. If several match, choose one under **Game object to call** and click **Insert into script** again.

The call is inserted at the cursor or replaces the selection in the active Run, On or Off script. If no control is open, Maker creates an unsaved C# script. **Tab** and **Shift+Tab** move between argument placeholders. The method runs when you execute the script against the attached game. A verified signature, a compatible runtime, and any required receiver are necessary for an executable binding. Unbound symbols retain their reference templates.

HUSTLE exposes named local and opponent calls for the 45 active `Network` RPC declarations in the supported stock build. For example, select `send_chat_message` and choose `send_chat_message_to_opponent` under **Call to insert**. Maker supplies the project reference and editable arguments. [HUSTLE network calls](trainers/YomiHustle/README.md)

While writing a C# call in the **Trainer workshop**, type `(` to open signature help or press **Ctrl+Shift+Space** with the caret inside a call. The hint highlights the current argument as you type commas. Overload arrows let you compare alternatives, including functions from the script’s registered helper DLLs. In **Game API**, expand a method signature for its arguments. In **Helper inspector**, select a method to see the arguments of the displayed helper signature.

For .NET and Unity Mono games, Maker reads method metadata and recognized networking attributes. For Unity IL2CPP games, it uses a saved member index when present. On a fresh project, searching by name builds the IL2CPP metadata index in Maker’s private cache and can download the matching Unity reference libraries there. For native executables, it shows named PE imports and exports. A stripped binary can expose few names. **Refresh catalog** rereads the selected project’s files.

To use recovered code for a helper:

1. Open **Recover C# / IL** from the project or workshop and select a discovered assembly, or browse to an existing managed `.dll` or `.exe`.
2. Select a type or an individual method. Switch between reconstructed C# and IL; overloads retain their separate metadata tokens.
3. Choose **Create helper from selected type**. Maker verifies that the recovered assembly's bytes match a unique module in this game's catalog, then explores existing static-root field paths for the selected type.
4. Review and select the fields in the normal discovery browser, optionally read them while attached, then create the helper. Maker compiles and saves its helper DLL and self-contained starter through the existing workflow.

Recovered C# is reconstructed from IL, not restored original source. It does not establish PDB line checksums, source breakpoints, or a working game action. Methods and properties can explain behavior, but they are not automatically invoked; helper generation still needs supported field paths. Renamed, replaced, unmatched, or ambiguous assemblies must be reselected and reviewed. Exporting a selected recovered document is a reference export, not reconstruction of an entire buildable game project.

CLR and Mono assemblies containing managed IL can be inspected. The live managed field resolver remains limited to the existing supported x64 CLR/CoreCLR targets. For native executables, NativeAOT, and Unity IL2CPP `GameAssembly.dll`, use **Native / IL2CPP recovery** below. Native machine code has no managed IL for the C# reader to reconstruct.

### Native and IL2CPP recovery without an adapter

Open **Native / IL2CPP recovery** from the project, control builder, script workshop, or debugger. This browser reads local files without launching, attaching to, injecting into, or modifying a game. Windows x86/x64 PE files show sections, imports, exports, strings, and function boundaries where PE metadata supplies them. Select a function or enter a code RVA for bounded native disassembly. This is machine assembly, not restored C++/C# source; stripped or optimized functions may have incomplete names or boundaries.

For an IL2CPP game, open `GameAssembly.dll`, select its matching `global-metadata.dat`, check the detected Unity version, and choose **Load IL2CPP metadata**. Search the recovered type catalog, select a type to inspect its fields and method signatures, and use **Disassemble selected method** when a native RVA is available. The bundled [LibCpp2IL release](https://github.com/SamboyCoding/Cpp2IL/releases/tag/2022.1.0-pre-release.21) supports metadata version 39 used by the installed BTD6 build. The viewer exports annotated schemas or assembly; it does not invent managed method bodies or source-breakpoint mappings.

IL2CPP parsing runs in a separate offline worker with a 180-second deadline, a 2 GiB managed heap limit, bounded input/output, and cancellation that terminates the worker. Each request reads immutable file snapshots; selecting a type or creating a draft verifies both file hashes again. Missing registrations, unsupported or protected metadata, thread-static storage, and generic/shared code remain explicitly unresolved. No third-party parser plugins or game handlers are loaded.

To author controls, expand **Create a memory draft from an explicit address recipe**. Supply a module data RVA, or a module-rooted pointer chain, a numeric type, and a name. **Watch** is the default; **Set value** is an explicit choice. **Create memory control draft** opens an unsaved normal control, while **Create helper draft** opens the existing helper editor with that value. Field selection can supply a name and numeric type, but never an address: an object/static field offset is not a module RVA, and a method RVA points to code. Direct value targets must fit in readable, non-executable data; direct setters/helpers additionally require a writable section. Pointer chains still require a meaningful live object and are resolved and checked by the normal memory worker on each explicit activation.

Before accepting a draft, Maker checks that the inspected binary matches a unique module under the selected game's directory and rechecks after any draft/helper prompts. These are authoring-time checks. Controls retain the existing accepted-build rules and do not gain automatic compatibility across updates. BTD6's existing build fingerprint includes its executable, `GameAssembly.dll`, and `UnityPlayer.dll`; other native games' separate DLLs may require additional manual revalidation when changed. Save, test the actual value, and then publish using the normal trainer workflow. Recovery itself performs no memory reads or writes.

For BTD6, select `BloonsTD6_Data/il2cpp_data/Metadata/global-metadata.dat`. The installed Unity 6000.3.23f1 / metadata 39 pair was recovered offline, including `InGame`, `UnityToSimulation`, and `KonFuze` layouts. Cash and lives use `KonFuze` protected storage; overwriting its visible numeric copy alone does not preserve its invariants. The [BTD6 inspector and offline guide](trainers/BloonsTD6/OfflineRecovery.md) explain the read-only recipes. The separately recovered [external cash/lives trainer](trainers/BloonsTD6/External/README.md) now has successful live checks for its guarded multi-field updates. Native/IL2CPP recovery supports analysis and ordinary memory-control authoring without an adapter; it does not automatically solve protected values, locate every live object, or infer game rules.

### Helpers from explicit value recipes

**Edit helper** creates named operations from values and address recipes you have mapped. Type `trainer.` in one of these generated scripts to explore its methods. Names describe the supplied evidence; Maker cannot infer that arbitrary bytes represent health or money. Readonly values expose reads only, and saved helper names and bounds remain available for editing.

Generated actions whose used values all have eligible signatures carry their exact source and recipe fingerprints. On a later game build, Maker and Launcher resolve each signature again and check typed reads, finite values, and configured bounds before running that action. Missing, duplicate, or unreadable signatures stop the action. Other controls in the same trainer stay blocked until reviewed. This allows the same published/shared trainer to survive compatible updates without rebuilding or republishing it. It does not automatically accept the new build for unrelated controls.

Use **Edit helper → Create script control** to generate Set, Add, Toggle, or Freeze actions with these checks. Eligibility depends only on the values used by the selected action, so a helper can contain both signature-backed and fixed-layout values. Editing generated source invalidates its automatic compatibility eligibility; generate another action through the form to keep it eligible. Automatic signatures cannot guarantee that future code, field layouts, or gameplay meanings will remain compatible. Neighboring mutable data can also make a signature stop matching after a restart; verify after restarting before sharing.

The advanced helper form can also create generic `Read<T>(AddressRecipe)` and `Set<T>(AddressRecipe, value)` operations. They need persistent recipes and do not infer which bytes mean ammo or money. Creation never executes game actions.

**Edit helper** opens the advanced form for names, numeric types, bounds, and recipes. To discover and configure new values:

1. Find a value in the memory scanner and select it. **Find pointer paths** searches readable memory for module-rooted paths to that address. It also recognizes a direct module offset when the address actually lies within a loaded module.
2. Save candidate paths, restart and attach the game, find the value again, then choose **Rescan saved paths** against its new address. Select a matching path and **Create control from selected path**. Verify its meaning in-game; a path reaching an address is not proof of a stable ammo or health value.
3. Save the numeric control, open **Edit helper**, and add its recipe to a new or existing definition. Adjust names using C# identifiers such as `Ammo`, `Health`, `PositionX`, and `PositionY`. Select the correct numeric type and optional minimum/maximum limits.
4. **Check selected value** resolves and reads without writing. **Save helper** keeps the editable definition in the project. Choose InspectAll, Read, Set, Add, Toggle, or Freeze and **Preview script** or **Create script control**.
5. The advanced form's **Create script control** opens a new draft; compile and save it. The separate **Create helper DLL** action already checks and saves its game API starter. Test your action while attached and after restarting, then **Publish to Launcher** using the existing workflow.

For a helper named `GameHelper` with an `Ammo` value, the generated class supports:

```csharp
var trainer = new GameHelper(Api);
trainer.ReadAmmo();
trainer.SetAmmo(30);
trainer.AddAmmo(10);
trainer.ToggleAmmo(0, 30);
// await trainer.FreezeAmmo(30, 100); // Until stopped or the script deadline.
```

Each operation resolves its recipe again. `PatternPointerChain` finds a unique signature, adds its result offset, optionally resolves a signed relative32 displacement from the following address, then follows the pointer offsets. This can follow relocated roots and changing object addresses; field offsets still depend on the game's layout. Writes check bounds and overflow, read the same resolved address back, and report values to Launcher. Freeze uses cancellation and the script's existing deadline (30 seconds by default); stopping leaves the last value in place. Position components can be named and changed separately, but several writes are not an atomic teleport and do not update game-specific physics automatically.

In Electron Maker, **Advanced → Custom helper recipes** can convert a live address inside a loaded module into a reusable module offset. For pointer paths and byte patterns, **Read current value** shows the resolved address and value for the current attachment. **Build helper DLL** saves the compiled DLL and XML documentation as project files and displays its exact `#r "trainer-helper:…"` line. Copy it into another script or choose **Open linked starter** to inspect all the named values. An unchanged rebuild reuses the registered files. A changed DLL gets a new reference, so existing scripts keep their original version.

**Create control draft** embeds the helper class in the generated action. Classic Maker’s **Export helper DLL** also writes the DLL, C# source, XML API documentation, definition JSON, and a standalone example to a versioned folder. Regenerate a control to pick up a changed definition. Imported recipes use module basenames. Review scripts that use machine-specific module paths after import.

Pointer search is bounded to depth 1–4, nonnegative offsets up to 4096 bytes, and up to 512 MiB per search. The UI uses a 20-second limit and returns at most 100 candidates, reports skipped reads and caps, and supports cancellation and optional memory ranges. It can miss valid paths, especially in large processes. Source-free managed discovery supplies a separate name-based resolver. Neither system infers game mechanics or calls arbitrary game methods. The bespoke Barotrauma helper remains useful for coordinated actions such as oxygen restoration and its game-specific guards.

## Source-free managed game APIs

**Discover game API** reads the selected game's EXE/DLL metadata, adjacent managed assemblies, and Unity `*_Data/Managed` folders. It does not load game assemblies into Maker, execute initializers/getters, read game source, or require PDBs. The browser searches actual type, field, property, and method names. Compiler-generated backing fields receive readable labels while recipes retain their exact metadata names.

The discovery browser's broad API export contains typed helpers for automatically reachable numeric, boolean, and enum fields, grouped into classes of up to 32 values. Its folder includes the DLL, generated source, helper definitions, catalog, and an example. No game operations execute when building it. **Create helper DLL** uses the same metadata discovery as part of its editor-ready workflow.

To create playable actions:

1. Select the game's project and choose **Discover game API**. Choose a goal such as **Health**, **Money**, or **Ammo**, or type a name in Find. Goal buttons automatically explore paths through the three most relevant types, including values omitted by the first scan. **Find more matches** does this for typed searches. Suggestions explain their name evidence and distinguish current-value candidates, limits, multipliers, display/template values, and related switches. These are clues from metadata, not confirmed gameplay effects.
2. Attach the running game, select a likely match, and choose **Read / compare selected**. Change something naturally in-game, then read again to see whether the observed value follows it. Each comparison belongs to the same named recipe and attachment; switching attachments or receiving an invalid result resets the baseline. The same path may point to a different character or scene object, so a matching number alone does not establish its meaning. A field can be unavailable until its scene, character, or campaign is loaded.
3. Check up to 32 values, use **Review checked values** to see everything being imported, and choose **Create selected helper**. Maker compiles and saves a self-contained starter. Use **Edit helper** for optional bounds and individual Read, Set, Add, or Toggle script controls, then compile/save and publish as usual. Boolean methods use `bool` and omit Add. Readonly fields expose Read only.
4. Generated controls carry their source and named recipes with the trainer package. They revalidate on changed builds and resolve current fields by module/type/field name each time. No game addresses or field offsets are saved. Field movement can therefore work without a new trainer; missing names, changed types, ambiguous loaded modules, unavailable roots, or invalid values block the affected action.

For Barotrauma, the direct controlled-character candidates include `Character.controlled.CharacterHealth.vitality` (a possible current vitality value), `Character.controlled.GodMode` (a related Boolean switch), and `Character.controlled.CharacterHealth.Unkillable` (a separate switch). The initial broad scan can omit all three; the Health goal explores their types. Fields such as `HealthMultiplier`, `healthUpdateTimer`, `healthShadowSize`, or `controlled.ViewTarget.GodMode` describe different values or subjects. Metadata also contains vitality recalculation methods, so writing vitality is not proof of complete healing. Importing a candidate only adds helper methods; it does not activate a cheat.

Advanced searches remain available through **All discovered types** and **Explore selected type paths**. Goal/type exploration preserves checked values, shows at most 200 ranked matches at once, and retains up to 15,000 candidates with checked values and the closest goal matches prioritized. The broad DLL builds from that retained catalog.

Each managed operation holds a bounded native pause while resolving, reading, changing, and verifying the field. Managed object addresses never escape the transaction. Session checks, cancellation, write barriers, readonly metadata, type widths, bounds, and a worker watchdog protect that lifecycle. The game resumes when the operation ends or the worker dies. Managed Freeze is unavailable because frequent whole-game pauses would be disruptive. Several separate field operations are not an atomic gameplay action.

The default discovery budget is 128 files, 50,000 types, 250,000 fields, 5,000 reachable values, and paths up to six fields deep. Limits and unsupported paths are reported. Targeted type exploration retains the full type catalog and prioritizes paths to that type. Methods and computed properties are listed for inspection; callable game actions require an adapter. One-dimensional arrays and standard lists use the collection browser above. Dictionaries, custom generic collections, multidimensional arrays, strings/reference writes, and fields with no discovered static root require a custom resolver.

Live managed actions support compatible **x86 and x64 CLR/CoreCLR games**, using an architecture-matched worker and local runtime diagnostic library. Mono, IL2CPP and native games do not use this CLR resolver, even if their compiled metadata can be browsed. Names can also be obfuscated. This is a general field API, not an automatic understanding of every game rule. For `InspectAll`, unavailable values are logged individually on an accepted build; changed-build preflight requires all fields used by that action to be available, so individual actions are preferable for mutually exclusive scenes or object types.

The installed Barotrauma assembly set was tested without source or PDB access: 22 assemblies, 15,228 types, and 77,373 fields were catalogued; 5,000 reachable values compiled into 661 helper classes. Targeted discovery also found `GameMain.gameSession.GameMode.Bank.balance`. These are metadata and compilation results, not proof that every discovered field is a useful or tested game control. Runtime behavior was verified against disposable .NET 8 and .NET 10 fixtures, including a Barotrauma-shaped campaign wallet, moving objects, compacting GC, booleans/enums, and worker-death resume.

## Project safety and tools

Maker reuses its existing window when opened again, including **Edit in Maker** from Launcher. Every control editor belongs to one project. Switching controls/projects or closing asks **Save**, **Discard**, or **Cancel** when needed. Raw drafts preserve incomplete address text and unfinished C# in the local `drafts` folder; reopening that project offers recovery. Failed saves keep your open edits and do not replace the saved project in memory.

Changing a project's target executable in **Edit profile** detaches the old process and stops its active controls before saving the change. Attach the new target explicitly when ready. Renaming a project or changing its icon keeps the current attachment.

To bundle a launcher with a project, add its EXE to **Project files**, include it in builds, and set **Launch executable** to its project-relative name prefixed with `project-file:`, such as `project-file:tools/launcher.exe`. On **Launch game**, Maker and Launcher verify the accepted game build and the stored launcher. The launcher's first argument is the full path to the game EXE, followed by any **Launch arguments**. Project imports keep the launcher reference and clear machine-specific launch arguments. The same reference works after publication and portable export.

If the portable player uses a bundled launcher and the game is installed elsewhere, open its trainer and choose **Locate game**. Select the installed game EXE with the expected filename. The player verifies the accepted game fingerprint and remembers the location for that project and game build in its local settings.

Saves detect external library changes and preserve the current file on conflicts. Use **Projects → Project tools → Reload library from disk** after resolving unsaved edits. **Restore previous library backup** validates the captured backup and preserves the displaced current library separately. Custom icon versions are immutable so backups retain their original artwork.

Project pages offer **Duplicate project**, **Archive project**, and **Export package**. **Show archived** exposes archived projects for restoration. Archiving hides unpublished Launcher cards; existing publications remain available until explicitly unpublished. **Project tools → Import trainer package** imports a `.trainer.zip` with saved controls, scripts, and an optional icon. Choose the local target executable during import. Imports receive new identities and require build acceptance; imports and duplicates expire session-only addresses. Imported scripts never execute automatically.

**Readiness report** compares saved controls/settings/icon with the published snapshot and checks current build acceptance. **Validate recipes** opens the same report and resolves/reads each control or compiles scripts against the attached process. These checks do not activate controls and do not prove that a resolved address has the intended meaning. Changed builds cannot be published until accepted.

## C# scripts

The editor provides C# highlighting and semantic autocomplete for the trainer API, local variables, C# types and members, enums, address recipes, and public APIs from DLLs referenced with `#r`. Type a name or `.` to get suggestions, or press **Ctrl+Space**. Use the arrow keys to see a suggestion's signature and available documentation; **Tab** or **Enter** accepts it, and **Esc** dismisses it. Suggestions analyze source and assembly metadata without executing the script or attaching to a game. C# indentation, insertable API snippets, and clickable compiler diagnostics are also included.

To make your first module, select a game and open **Trainer workshop → Control builder → New**. Name the control, select **Script**, optionally assign a hotkey, then choose **Open script**. Select **Starter module → Insert snippet**, or enter:

```csharp
Cancellation.ThrowIfCancellationRequested();
var message = "My module is working";
Log(message);
```

Click **Compile**, attach the game, then **Run script** to see the message in the output panel. Use **Save to control**, then **Publish to Launcher** on the project page to update Launcher. The **Module guide** button explains this workflow and the trainer API inside the app. A script contains ordinary C# statements; it does not need a `Main` method.

To explore the existing Barotrauma helper, open one of its script controls, keep its `#r` and `using Barotrauma.Basic;` lines, and type `BasicTrainer.`. Referenced DLLs are inspected as metadata for completion; their code runs only when the script invokes it. Referencing a game's DLL does not connect to objects in the running game. You still need a verified memory recipe or resolver for each value. Relative `#r` paths use the script worker directory, matching execution; absolute paths are easiest to make explicit. Completion lists contain up to 250 matching entries, so type a prefix to narrow a large list. This is script autocomplete, not a full C# project IDE; build reusable helper DLLs in a separate C# project.

Scripts execute only after **Run script** or explicit activation of a saved script control. **Compile** never executes code. The API includes `Read<T>(ulong)`, `Write<T>(ulong, T)`, `Resolve(AddressRecipe)`, `Log(object)`, `ReportState(string key, string label, string value, string? subject = null)`, `Delay(int)`, and `Cancellation`. For example, after substituting an address from the current session:

```csharp
var address = 0x1234UL;
var value = Read<int>(address);
Log($"Current value: {value}");
Write(address, value + 1);
```

Scripts run in a separate worker with a 30-second default deadline. Stop/recovery and process exit terminate work. The worker is crash and cancellation isolation, **not a security sandbox**; C# scripts have the worker's user permissions. Trainer API writes pass through the session coordinator and stop during debugger pauses. Use only code you intend to execute.

### Camera, FOV and custom drawing

Camera access is supplied by each game's helper. Scripts have a shared `Draw` API in Electron Trainer Maker, Trainer Launcher and newly built portable players; camera discovery and FOV remain game-specific.

- **Unity:** read-only samples using `game.Types.Camera.get_main()`, camera `get_fieldOfView()`, `WorldToScreenPoint(GameVector3)`, aspect and pixel dimensions compile with zero diagnostics against the existing Risk of Rain 2 (Mono) and Bloons TD6 (IL2CPP) helpers through Maker's compiler. Their catalogs also expose `set_fieldOfView(float)`, which the samples do not call. Check the selected game's **Helper inspector** for available members; compilation does not establish live-game camera behavior. The inspected helpers mark the view/projection matrix getters unavailable because their `Matrix4x4` result is unsupported. Other games and regenerated helpers can differ. Compile results, samples and a repeatable check are in `artifacts/camera-drawing-check-20261104`.
- **HITMAN:** `game.Camera.Inspect()`, `.Properties`, `.Position` and `.Transform` use the qualified current-camera resolver. A reflected FOV member and its units have not been established; do not assume a property name. The camera resolver is covered by owned native fixtures; installed-game camera acceptance remains pending.
- **Other native games:** theHunter and Arma Reforger providers currently expose their documented player operations, without a camera/FOV API. General native helpers can read numeric camera/FOV values only after a game-specific memory recipe has been verified.
- **Visual output today:** `ReportState(...)` displays labelled text values, and Launcher can keep its trainer-controls overlay aligned with the game window. State reporting is capped at 128 observations per script run. Supported game methods can also control existing game visuals, as the Battleship ship-view module does.
- **Custom drawing** uses `Draw.BeginFrame(width, height)`, `Line`, `Box`, `Circle`, `Text`, `Present` and `Clear` to submit a complete drawing frame for the attached game. In Electron Maker and Launcher, **Script drawing → In game with desktop fallback** uses the selected **Internal renderer** and sends frames to the desktop overlay while it waits for a supported surface. Script drawings cover the game viewport, keep their own lifetime and can run with the menu closed. The status reports the active backend. **In game only** keeps script graphics on the game surface and reports when it is waiting for a frame. **Desktop overlay** selects desktop drawing for the current attachment.

```csharp
// Refresh while the script runs; completion and Stop clear the drawing.
for (int frame = 0; frame < 100; frame++)
{
    Draw.BeginFrame(1280, 720);
    Draw.Line(600, 360, 680, 360, "#FFFFFF", 2);
    Draw.Box(460, 200, 360, 320, "#46E6A0", 2);
    Draw.Circle(640, 360, 90, "#FFCE56", 2);
    Draw.Text(24, 24, "Custom overlay", "#FFFFFF", 20);
    Draw.Present();
    await Delay(50);
}
```

Coordinates use a top-left origin within the specified viewport, scaled to the game's client rectangle with DPI handling. Colors accept `#RRGGBB` or `#RRGGBBAA`; boxes and circles accept `filled: true`. Each `Present` replaces the previous frame and consumes its buffered commands. Frames expire after 500 ms by default; `Present(lifetimeMilliseconds: ...)` accepts 50–2000 ms. Keep refreshing within that lifetime. The broker limits submissions to 30 frames per second by briefly waiting in `Present`; each frame supports at most 512 primitives and each text item at most 256 characters. Drawings clear on completion, failure, timeout, Stop, detach and process exit, and old script tasks cannot draw into another attachment.

For helper-provided world-to-screen, call the game's method first, then adapt its result: `var point = Draw.FromWorldToScreen(projected.X, projected.Y, projected.Z, height);`. This helper rejects nonfinite values and depth at or behind zero, and converts a bottom-left origin to top-left. Use `originBottomLeft: false` for a helper that already returns top-left pixels. It does not compute projection or retrieve a camera; confirm that positive depth means in front for your game. Camera sub-viewports, split-screen and render targets need their own viewport mapping. See the [screen-space example](trainers/Examples/Drawing/screen-space.csx) and [Unity world-space example](trainers/Examples/Drawing/unity-world-space.csx), which assumes a camera covering the full game client.

## Source debugger

Set the profile's **Source root** to matching original source. Windows, Portable, and embedded Portable PDBs are supported; source checksums are verified before source breakpoints bind. Open a `.cs` file, enter a line, and choose **Set breakpoint**. Pause, continue, step into/over/out, inspect threads, frames, locals, fields and array elements, and set exception stops.

Breakpoints, watches, and exception settings are saved per project and restored on attachment. Source breakpoints still require checksum verification; method breakpoints require an unchanged module fingerprint. Saved watches refresh when a paused frame is selected. Use **F5** to continue, **F6** to pause, **F9** to toggle a breakpoint at the source cursor, **F10** to step over, **F11** to step into, and **Shift+F11** to step out.

The **Modules** tab reports symbol status. **Browse methods** supports metadata-token breakpoints when original source is unavailable. Unavailable/optimized-away values are labeled; no reconstructed source is presented as verified original source. Watches support local/member paths and array indexes, not arbitrary method execution. Frame and object references expire when execution resumes.

The debugger uses architecture-matched workers for x86/x64 CoreCLR and CLR4. Legacy AnyCPU launch selection respects the executable flags. An external launcher such as Steam can start the game normally; attach to the actual game process afterward. Detaching leaves the target running. Native/IL2CPP game debugging, edit-and-continue and unrestricted expression evaluation are not included.

### Unity Mono

Select the Mono backend and local endpoint for a debug-enabled Mono player. **Unity setup** inspects a stopped Mono game and offers version-specific preparation using separately packaged UnityDoorstop 4.6.0. It verifies the download hash, refuses existing proxy/config conflicts, records owned files, and supports restoration without deleting changed or unrelated files. Restart after preparation. Missing source or symbols still limits source-level debugging.

The setup component is LGPL-2.1 and remains separately replaceable with its notices and source reference. Real Unity game compatibility is not yet verified in this environment; the connection backend and synthetic preparation/restore checks are implemented. The app does not claim universal support for release games.

## Verified compatibility

- Sixteen real debugger configurations passed: .NET Framework 4.8 and .NET 8, 9, 10, in x86/x64, each launched and attached. Coverage includes Windows/Portable/embedded symbols, verified source breakpoints, stack and locals, field/array watches, source stepping, exceptions, expired references and detach survival.
- Installed **Barotrauma 1.13.4.0** passed live attach, a checksum-verified `GameMain.Update` breakpoint, object-field inspection, source stepping, and detach while remaining alive. The original PDB is a Windows PDB. Public source documents are accepted individually only when their checksums match the shipped symbols.
- Live x86/x64 trainer fixtures cover typed reads/writes, scanning/refinement, paging/cancellation, pointer widths, pattern boundaries/ambiguity, freeze lifecycle, scripting and process exit.
- Profile/session tests cover persistence, malformed-file preservation, matching, write pauses, target replacement, and worker/script cleanup. Unity preparation tests use a disposable synthetic game directory; they are not a live Unity compatibility result.

## Building and testing

The BTD6 command-line tools are documented in [trainers/BloonsTD6/README.md](trainers/BloonsTD6/README.md), and the current [external cash/lives trainer](trainers/BloonsTD6/External/README.md) uses the memory broker without a live adapter, game-code injection, or desktop automation. Inspect, Add cash, Set cash, and Set lives completed against a real single-player match through LauncherHost, including independent post-write inspection and lives restoration. The implementation binds the accepted game build and updates the full protected-value state under checked thread quiescence; it is not a generic setter for arbitrary IL2CPP fields.

Use the .NET 10 SDK and Node.js 22.22.2+, 24.15+, or 26+ on Windows. The repository pins SDK 10.0.401 with feature-band roll-forward. Electron and npm dependencies are pinned in the lockfile; debugger licensing details and vendored source provenance are retained.

```powershell
dotnet build TrainerStudio.sln
./scripts/test.ps1
./scripts/test.ps1 -DebuggerMatrix
./scripts/publish.ps1
```

The matrix additionally needs the x86/x64 target runtimes. Framework reference assemblies are restored for its fixture. Portable entry points are `artifacts/current/Trainer Maker.exe` (Electron Maker), `artifacts/current/TrainerStudio.exe` (classic Maker), and `artifacts/current/launcher/Trainer Launcher.exe`. The ZIP contains both apps. `publish.ps1 -SkipLauncher` builds only the classic maker/workers; `-SkipZip` skips archive creation. `-PackageDirectory <path>` creates a separate portable build, useful when the current Maker has unsaved work open. The portable smoke script also defaults to `artifacts/current`.

For launcher development, build `src/TrainerStudio.LauncherHost`, run `npm ci` in `src/TrainerStudio.Launcher`, then `npm start`. `npm test` checks the IPC request boundary, hotkeys, host recovery, and stale responses after reconnection. `TRAINER_STUDIO_DATA_ROOT` redirects Maker profiles, drafts, debugger preferences, publications, and single-instance ownership for isolated tests; normal use leaves it unset. Development launches select current Debug/Release worker builds before old portable artifacts; packaged apps use their bundled workers.

Build the internal menu DLL with `./trainers/HelperRuntime/InternalMenuRuntime/Build.ps1` (CMake, Visual Studio 2022 C++ x64 tools and Windows SDK). Add `-TestOpenGLMemory` to check WGL swap hooks, bitmap rendering, script blending and context restoration using an in-memory framebuffer. The Launcher publish step bundles the DLL automatically. Rebuild an older portable trainer EXE in Maker to include this menu. With LauncherHost and its workers built, run `src/TrainerStudio.Launcher/node_modules/electron/dist/electron.exe scripts/verify-game-menu.cjs --dx11 --background` for an attach/detach check that keeps the game fixture in the background.

For a review that must keep the apps and backend hosts closed, run `npm run test:isolated` from `src/TrainerStudio.Launcher`. It uses an explicit list of mocked UI/unit suites in one Node process and preloads a guard that rejects subprocess launches. The full `npm test`, runtime suites, and publishing script include tests that start processes.

Launcher checks also cover publication updates, active controls, script failures, and hotkey lifecycle. To repeat the runtime tests against the actual portable files, set `TRAINER_STUDIO_TEST_PACKAGE` to the absolute `artifacts/current/launcher/resources/host` folder and run `dotnet test tests/TrainerStudio.LauncherTests -c Release`. Test data stays isolated from the user's library.

To verify one-click authoring against a delivered Maker backend, set `TRAINER_STUDIO_TEST_MAKER_HOST` to that build's absolute `launcher/resources/host/TrainerStudio.MakerHost.exe` path, then run `node --test tests/maker-helper-runtime.test.cjs` from `src/TrainerStudio.Launcher`. These checks use disposable fixture files and an isolated project library; they generate the helper without attaching to a game.

`MonoRuntimeAttachTests` (in `tests/TrainerStudio.TrainerTests`) is an opt-in qualification of the attached Unity Mono runtime. It runs the real staging and injection path against an owned stand-in player that embeds a Unity game's own MonoBleedingEdge runtime read-only, owns a `UnityWndClass` window and runs a fixture `Update` each frame; the real game is never launched, attached or changed. It covers field reads and writes, strings, method calls on the window thread, a second helper joining a running runtime, an unchanged game folder and, optionally, first-attach startup with a full generated catalog. The [runtime README](trainers/HelperRuntime/UnityMonoNative/README.md) lists the commands. It does not qualify arbitrary game actions or every Unity version. The earlier BepInEx-based `UnityMonoLiveTests` and its fixture plugin were removed with the BepInEx providers.

The Barotrauma proof can be repeated using the command in `tests/TrainerStudio.DebugTests/README.md`. It launches the game only when needed and normally closes only the instance it created. It modifies no game files.

## Project layout

- `TrainerStudio.App`: WPF Trainer Maker, local projects, process discovery, hotkeys, and session coordination.
- `TrainerStudio.Launcher`: Electron player with isolated preload IPC, card library, and saved controls.
- `TrainerStudio.LauncherHost`: C# bridge for publication loading, target ownership, launch/attach, and control execution.
- `TrainerStudio.Core`: profile/address/control contracts and worker protocol.
- `TrainerStudio.Memory` / `TrainerStudio.TrainerWorker`: memory engine, scanning, control loops, and script brokerage.
- `TrainerStudio.ScriptWorker`: isolated Roslyn execution.
- `TrainerStudio.DebugWorker`: CLR and Mono backends, symbols, and Unity preparation.

Each coding session's additions and fixes are appended as bullet points in `CHANGELOG.md`.


### External BTD6 cash and lives controls

The [external trainer](trainers/BloonsTD6/External/README.md) includes Inspect, Add cash, Set cash, and Set lives actions for the exact recovered Steam build. It uses the memory broker without an adapter or game-code injection. Inputs appear in Maker, Launcher, and the overlay. Shield and maximum lives remain read-only.

Live verification on 27 October 2026 completed Add cash from `40870.80048877001` to `40970.80048877001`, Set cash to `41000`, and Set lives from `100` to `101`. A fresh Inspect reported cash `41000`, lives `101`, shield `25`, and maximum lives `5000`; a final Set lives restored `100`. The [external trainer guide](trainers/BloonsTD6/External/README.md#live-verification) links the recorded results.

Before a write, the worker verifies the loaded SHA-256 bytes of four recovered critical code bands: KonFuze, SeededRandom, its four inlined adapter routines, and the shared seed getter. Every stopped thread's instruction pointer and complete bounded active stack must be outside those bands. Fresh object/key guards, all encoded slots and seeds, expected-byte comparisons, and verified readback also remain required. A failed hash, incomplete thread/stack inspection, active protected operation, or changed snapshot refuses the write. The fixed layouts apply only to the accepted build. These one-shot match-value edits do not run game event/statistic callbacks or promise persistence after later game activity; shield and maximum lives stay read-only.

Custom scripts can use `ReadBytes(address, count)` (up to 4,096 bytes) and `CompareWrite(request)` (up to 64 ranges and 4,096 compared bytes). Each range is an expected-byte guard or an equal-size replacement. Optional module/RVA code exclusions reject in-flight native operations and can require an exact loaded-code SHA-256; BTD6 supplies hashes for all four exclusions. The broker checks the attached session and script run, permits only writable non-executable data, and reports Applied, NotApplied, RolledBack, or Uncertain. Cancellation is honored before commit; an attempted commit finishes readback/restoration before resuming the process. Do not automatically retry an uncertain write.

## Native Rust edition

The separate [Rust edition](rust/README.md) provides native Maker, Trainer, and floating Overlay interfaces. Build with `./rust/scripts/build.ps1`, then open **`artifacts/rust/Start Maker.cmd`**, **`Start Trainer.cmd`**, or **`Start Overlay.cmd`**. Development launches use `./rust/scripts/run.ps1 -Mode Maker` (or `Trainer` / `Overlay`).

It uses its own `%LOCALAPPDATA%\TrainerStudioRust` library by default and offers an explicit library-copy workflow. Its egui interface runs without Electron. The adjacent `trainer-studio-helper.exe` now emits helper DLL metadata, CIL, resources, and portable symbols directly in Rust. Keep the native `artifacts/rust-runtime` package for Rust discovery/planning, project transactions, debugging, memory access, and portable export, plus CLR script/library integration; the original `artifacts/current` package is preserved. See the [coverage and validation instructions](rust/README.md).

The initial native release was built in `artifacts/rust`; 29 Rust tests, strict lint checks, and all 14 packaged fixture checks passed. Its debug UI checks passed; the final release visual recheck stopped when the user ended UI automation. The [Rust README](rust/README.md#build-and-validate) records the precise validation scope.

The Rust UI redesign introduces ink surfaces and lavender accents, illustrated project/game cards, clearer navigation and editors, native vector icons, and a compact overlay with visual theme choices. The redesigned release is rebuilt in `artifacts/rust`; formatting, all 29 tests, strict Clippy, and all 14 packaged fixture checks passed. Its Trainer screen was observed before Escape ended UI automation; redesigned Maker, Overlay, and final UI polish remain visually unverified. The Rust README and appended changelog entries distinguish these checks from the preceding build.

The [Rust helper smoke](rust/README.md#helper-generation-smoke) validates generator provenance, artifact hashes and symbols, typed-member compilation/completion, reuse, and independent owned-fixture read/write/restoration. It reports complete generation and emitter subprocess timings separately from the full test duration. The earlier 7.619-second compatibility-helper test used C# compilation behind the Rust bridge; current tests explicitly reject that backend. The test runs headlessly in a new library and uses no installed game. Build both `studio-desktop` and `studio-helper` and use the documented `--helper-smoke-test` command; the already-open packaged application is preserved.

The final direct-Rust release passed all 39 Rust tests, strict lint/format checks, and all 149 forced-Rust .NET tests with zero skips. All 13 packaged helper checks passed: complete first generation **3.356 s**, Rust emitter subprocess **66 ms**, reuse **798 ms**, and full test **9.386 s**, producing an **80,384-byte DLL** with independently verified fixture restoration. The general packaged runtime passed all 14 checks in **5.049 s**; old-runtime and missing-emitter tests generated no DLLs. See [the helper result](.cache/rust-native-generator-final.json) and [validation scope](rust/README.md#helper-generation-smoke). All three launchers select `Trainer Studio Rust - native helpers.exe` and the isolated `artifacts/rust-runtime`; the already-open app and original runtime remain preserved. Rust directly emits the helper DLLs/CIL/PDBs, while discovery/planning, runtime support, and trainer-script compilation remain C#. This pass did not perform visual UI verification.

The native service migration ships its separate backend in `artifacts/rust-runtime-native` and replaces the Rust edition’s application hosts and service logic with `trainer-studio-service.exe`, `studio-runtime`, `studio-discovery`, and `studio-planner`. Portable exports now start the Rust Trainer through a Rust bootstrap. C# script compilation and direct third-party CLR APIs remain small interop components. Historical validation paragraphs above describe the earlier releases; see the [current architecture](rust/README.md#native-services-and-clr-integration) and appended changelog for the new backend.
