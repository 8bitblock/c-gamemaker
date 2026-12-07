# Changes

## 2026-11-26 (night) — Unreal Engine: live objects by name, and IoStore/UE5 container support

- **Live Unreal objects (`game.Unreal`).** Helpers for Unreal games now find live objects by class and read or write their properties by reflection name, for example `game.Unreal.Player.Get<float>("Health")`, `Set`, `Add`, `Freeze`, `GetObject("CurrentWeapon")`, `Count("Inventory")` and paths such as `Stats.MaxHealth` or `Inventory[2]`. The trainer worker reads the engine's own name pool, object array and property metadata from process memory. Nothing is injected, and no SDK or mod loader is used. The layout is derived from the running game (UE 4.23–5.x: UProperty or FField properties, float or double vectors, compact or case-preserving names) instead of hard-coded offsets. Each request re-checks that the object still exists. Writes go through the attachment's normal pause and writable-memory checks.
- Verified live against UE 4.27 and UE 5.6 engine processes (the CrashReportClient programs shipped with Deep Rock Galactic and Subnautica 2), through the real trainer worker. A shipping game build has not yet been tested live. The synthetic tests cover the compact shipping layouts.
- **Container discovery.** IoStore (`.utoc`) filename directories are now decoded, so UE 4.26+/UE5 games list their maps and packages. Squad, TRYP FPV, Subnautica 2 and Fortnite went from almost nothing to thousands of entries. Added PAK v12 (unterminated UTF-8 file names), v13+ flat directories, v14/v15 trailers, and root (`/`) mounts. Plugin package paths now also come from `.uplugin` files listed inside containers. Maps, configuration and plugins are kept ahead of ordinary assets when the 16,384-entry limit applies, and bundled scripts can no longer crowd out every asset. Container notes are summarized per format instead of one per file. Checked read-only against 12 installed Unreal games.
- Generated helpers for other engines are byte-identical to before; only Unreal helpers gain `game.Unreal` and its inspector entries. Existing Unreal helpers need **Create helper DLL** again to pick this up.
- Published the full build `artifacts/latest-20261127` from this source with `scripts/publish.ps1`. Earlier packages are unchanged.

## 2026-11-26 — Terraria: infinite ammo, map reveal, four more options and a network safety review

- Added Infinite ammo, Reveal map, More minions and sentries, Treasure and enemy vision, Clear debuffs and Heal friends (server). All work as a joined client; 48 of the 49 Terraria controls carry rebinding manifests.
- New joined-client allow-list rules: the map switches `Main.refreshMap` and `DebugOptions.unlockMap`, `Item.consumable` on held item objects, `maxMinions`, `maxTurrets` and five vision effects after `ResetEffects`, `Player.ClearBuff` on the local player, and packet 66 (heal another player, 1–2000 life).
- Network review against the 1.4.6.1 server code (details in `trainers/Terraria.Basic/README.md`). Fixed an item flood: unstackable gives are now limited to 40 separate items per run on a server, so a full world never replaces other players' drops. Gold coins now pays in platinum.
- Built `artifacts/Terraria-Trainer-20261126.exe` and `artifacts/TrainerStudio-Full-Trainer-20261126.exe` (219 controls, helper `06bc2c4e…`). Not yet run against a live game.

## 2026-11-25 (night) — Terraria: map-ping teleport and eight more options

- Added Teleport to map cursor and Teleport to map ping (yours or a friend's), Teleport to player, Teleport to place (dungeon, Underworld, oceans, space), Buff presets, Duplicate held item, Fishing boost, Fast melee and Instant respawn. All work as a joined client; 42 of the 43 Terraria controls (all but the ping reader) carry rebinding manifests.
- Allow-list additions are limited to the local player: fishing, melee-speed and auto-swing stats after `ResetEffects`, the respawn timer after `UpdateDead`, `Player.selectedItem`, and by-name reads of the four map-ping value names on held objects.
- Regenerated the Terraria helper (`2627e182…`) and built `artifacts/Terraria-Trainer-20261125e.exe` and `artifacts/TrainerStudio-Full-Trainer-20261125e.exe` (213 controls). Not yet run against a live game.

## 2026-11-25 — Isaac health practice option

• Added a local Binding of Isaac: Repentance practice mod with a console command to inspect red-heart health, set a target in half-heart steps, or fill current red-heart capacity.
• Added installation and usage notes, including the supported scope: red health only, no added containers, and a minimum of half a heart.

## 2026-11-25 (evening) — Terraria on servers: 33 of 34 options as a joined client

- Checked every Terraria control as a non-host client against the decompiled 1.4.6.1 network code. Widened the provider's joined-client allow-list only to requests a vanilla client sends: boss-summon and event-item requests (packet 61, the server's `MPAllowedEnemies` set and event codes), the Old Man's curse (51/1), Enchanted Sundial/Moondial (`Main.Sundialing`/`Moondialing`), critter release (`NPC.ReleaseNPC`, 71), the player's own weapon hits (`NPC.StrikeNPC` as owner, 1–32,767 damage to fit the 16-bit hit packet), read-only `NPC.AnyNPCs` and localized names, and the player's own damage, crit, armor-penetration, mana-cost and knockback stats after `ResetEffects`.
- Spawn boss, Spawn NPC, Start event, Kill all enemies and Skip to next dawn/dusk gained server paths; One-hit kill caps itself at x50 on a server so hits do not wrap. Added Pumpkin Moon, Frost Moon and Mechdusa. Only Enemy spawn rate (server-side) and ending events remain single-player.
- Regenerated the Terraria helper with the new provider (`fc58d2f0…`); all 34 controls compile and carry rebinding manifests. Built `artifacts/Terraria-Trainer-20261125d.exe` and `artifacts/TrainerStudio-Full-Trainer-20261125d.exe`. Not yet run on a live server.

## 2026-11-25 (later) — Terraria options fixed in exported trainers; ten new options

- Fixed most Terraria options failing in exported trainers after the rebinding change. Every rebindable control refreshed its own small catalog, but Terraria's provider loads catalogs only once, when it starts in the game, so only the first control to need it (Range ext in the reported session) was served. On the exact build a helper was generated for, Terraria controls now share that helper's catalog again (`HelperRuntimeRunAuthorization`), and after a game update every control's refreshed catalog is staged at attach and loaded together when the provider starts (`ClrRuntimeAttach`, numbered `bindings/catalog-NNNN.runtime.json`). A control whose catalog was not loaded now says so instead of failing obscurely.
- Added ten Terraria options: Give item by name (searches the game's own 6,180-name item table), Spawn boss (27 bosses including event bosses), Spawn NPC (by name or ID, at the cursor or beside you), One-hit kill, Kill all enemies, Start event (invasions, Blood Moon, Eclipse, Slime Rain, end all), Infinite mana, No knockback, Enemy spawn rate and Teleport to spawn. All 34 Terraria controls compile against the 1.4.6.1 helper and carry rebinding manifests.
- Rebuilt `artifacts/Terraria-Trainer-20261125c.exe` and `artifacts/TrainerStudio-Full-Trainer-20261125c.exe` (204 controls across nine games). Not yet run against a live game.

## 2026-11-25 — Terraria trainers survive game updates

- Terraria 1.4.6.1 renumbered every metadata token the .NET Framework provider had pinned (for example `Player.ResetEffects` moved from `0x06000942` to `0x06000990`) and replaced the 1.4.5.8 executable the provider required by hash. Published Terraria trainers therefore asked for a Maker re-export.
- The provider, its joined-client allow-list and the game-thread queue now identify Terraria members by declaring type, name and full signature. Any 32-bit .NET Framework `Terraria.exe` is accepted structurally (`TerrariaExecutable`); each staged catalog still pins the exact module hashes it was generated or refreshed for, and the provider verifies them against the game folder before binding.
- Automatic rebinding now covers Terraria (`ClrFramework`) helpers like Unity Mono: Maker records each control's exact helper members at export, and on a changed build the worker re-resolves them in the installed assemblies, adds the world/player context fields the safety checks read, and validates statically so the runtime still loads only on first use. Persistent rules such as `After("ResetEffects")` and `ClearAfter(...)` are provable when their names are constants; constructors are refreshable for Terraria helpers only. Barotrauma remains build-specific.
- Verified: the provider self-test passed 32 checks against the real Terraria 1.4.6.1 code in an owned process (queue, `ResetEffects` hooks, reach, joined-client and menu guards); all 24 published Terraria controls rebound from their 1.4.5.8 catalog to 1.4.6.1; Bloons TD6 (25) and Risk of Rain 2 (24) kept their manifests; all 1,689 App, worker, Launcher, runtime and MakerHost tests passed. Built `artifacts/terraria-rebind-20261125` and `artifacts/Terraria-Trainer-20261125.exe` (helper regenerated for 1.4.6.1, 24 of 24 controls rebindable). Not yet run against a live game.

## 2026-11-17 — Small theHunter trainer restored in Maker

- Added an editable theHunter: Call of the Wild project through Maker's package importer, with five existing controls: health readout, visibility and noise, reserve coordinates, waypoint distance and heal-to-percentage. Imported the helper source and supporting assets, matched the installed executable to the supported fingerprint, and backed up the library before import.
- Compiled all five controls successfully and verified the other Maker projects were preserved. Opened the trainer workshop, attached to the running game and completed a live health read of 1150 / 1150 (100%). Healing was compiled but was not activated during this session. Import and verification records are in `artifacts/hunter-maker-20261117`.

## 2026-11-16 — Broader automatic engine helpers and dropdown scripting

- Added automatic Source/Source 2 helper discovery from engine modules, project manifests, loose files and standard VPK v1/v2 directories. Saved `-game`/`-vproject` selections choose the project; ambiguous installations and invalid selections receive explicit guidance. Cross-game mounts and asset payloads remain outside the catalog.
- Added Unreal project and packaged-game discovery, including shipping executables and bootstrap layouts, loose assets/maps/configuration/plugins, verified unencrypted PAK v7–11 filename indexes and IoStore container recognition. Encrypted, unsupported and truncated content is reported; helper resource names do not imply live Blueprint or actor access.
- Added RPG Maker XP/VX/VX Ace discovery, ordered RGSS script-section names and IDs from bounded primitive Ruby Marshal tables, and loose maps/databases/assets. Handles legacy non-UTF8 titles with ASCII path settings, rejects ambiguous file encodings, and prevents repeated object references from inflating generated metadata. Encrypted archive contents and Ruby execution remain unavailable.
- Separated identified engine paths from packaged archive locations through `EnginePath`, `ResourcePath` and `GetByResourcePath`. Named resources, search, both inspectors and generated starters expose the new engines; duplicate paths require an exact location instead of guessing mount priority. The provider version refreshes existing helper APIs when regenerated.
- Added `Inputs.Choice(...)` dropdowns for text, numbers and supported enum values, optional labels, insertion buttons and completion in both Maker editors. Preserved exact text and large integer values through saving, execution, publication and portable relocation. Fixed conflicting On/Off options being accepted and added text choices to the action composer.
- Verified installed Garry's Mod, Team Fortress 2, Counter-Strike 2, Ready or Not, FPSAimTrainer and Squad metadata read-only, without launching or attaching. Reports record resource counts, paths and format limits in `artifacts/engine-expansion-check-20261116`.
- Fixed generated properties colliding with C# getter names, discovered while compiling FPSAimTrainer's full resource helper. Category names, escaped keywords and suffixes now reserve their generated accessors; regression tests compile and resolve every named entry.
- Added byte budgets for expanded Source/Unreal paths and RGSS script names so compact archive metadata cannot inflate generated files without bounds. Helper notes report the actual retained counts and limits.
- Passed 509 Electron tests against the freshly published backend, 131 Launcher and 28 MakerHost tests, 110 scripting checks, and engine/helper regression tests including 77 final parser cases and six named-resource compilation cases. Release tests now select the published hosts/workers instead of stale Debug builds and restore their environment afterward.
- Built `artifacts/engine-expansion-20261116` with the scripting/native-helper guides and the earlier rendering, portable discovery and large-helper fixes. Ten packaged engine scenarios passed helper generation, compilation, completion, offline execution, dropdown resource selection, export/import and cache reuse.
- Generated complete helpers from installed Garry's Mod and FPSAimTrainer with the final packaged Maker: 16,384 resources each, successful starter compilation, autocomplete and offline named-resource assertions. Largest generated files were 9.2 MiB and 35.9 MiB. Verified all 45 packaged UI source files, guide copies, seven shared portable runtime components and template hashes.

## 2026-11-16 — Rendering, portable game discovery and simpler scripts

- Added Direct3D 9/9Ex internal menus and script drawing alongside DirectX 11, DirectX 12 and OpenGL. Handles device and swap-chain presentation, restores render state, and leaves no retained default-pool resources across device resets. Renderer selection and status are available in Maker, Launcher and exported players; unsupported surfaces retain desktop fallback.
- Improved DXGI hook discovery with software and hardware probes. Verified 73 owned-device graphics checks, including 44 Direct3D 9/9Ex cases and 29 DirectX 11/12 cases, plus seven OpenGL/Glacier/Streamline memory fixture groups. Nonblocking Direct3D 9 retries use fallback to avoid repeated alpha blending. Internal hooks remain for 64-bit Windows games; installed games were not launched or attached.
- Added portable executable identity and relative installation/launch hints to built trainers, with discovery from running processes, nearby folders, Steam libraries and Windows installation records. Launcher remembers recipient locations and supports Locate game for ordinary trainers; Maker can recover a missing saved installation. Existing fingerprints, process-instance checks and per-control binding verification remain required.
- Fixed “A generated helper file exceeds 128 MB” for large generated SDKs. Registered helper files now support up to 512 MiB while ordinary imports retain 128 MiB and the existing project/helper aggregate budgets remain enforced. Applied the allowance consistently to cached generation, imports, inspector/network lookup and XML completion documentation.
- Verified the saved Risk of Rain 2 helper containing a 139,027,917-byte member index and 509,591,081 bytes across eight files: registration, 1,622 health search matches, project export, import and SHA-256 verification all passed in an isolated folder. Added regressions for large-file round trips, oversized-file diagnostics and preserved project assets.
- Added one-line `Inputs.Toggle(...)` checkbox declarations in both Maker editors, sequential `Repeat(...)` with synchronous or asynchronous callbacks, and `WaitUntil(...)` with polling, timeout results and cancellation. Completion and runtime dependency analysis understand the new helpers; the scripting guide includes runnable examples.
- Extended the portable smoke test to move the owned game fixture after export, remove access to the builder library, rediscover the running recipient installation and execute the checkbox/repeat/wait helpers from the exported player.
- Delivered a separate complete build in `artifacts/rendering-portability-20261116`, including updated portable player templates. Verified all 500 Electron tests, 130 Launcher tests, 28 MakerHost tests, 27 portable-build/process tests, 87 helper/package tests, 95 scripting tests and the actual ScriptWorker fixture; after final review, 20 discovery/location tests and all 73 graphics checks passed. Verified 45 packaged UI source files, the portable manifest hashes and seven critical runtime entries against the shipped files.
- Passed packaged portable smoke tests with the author's game path and Maker library unavailable: the relocated fixture was found and completed 20 actions using the new script helpers. A second portable export reused its unchanged helper against updated owned Mono assemblies and both unchanged/changed executable fingerprints, while the incompatible control stayed blocked before execution. Logs and verification reports are in `artifacts/rendering-portability-check-20261116`. Existing exported trainers must be rebuilt to receive these changes.

## 2026-11-15 — Packaged helper update and offline scripting

- Added explicit **Run offline** in Electron Maker for helper catalogs and C# logic, with the existing inputs, project assets, logs, timeout and Stop workflow. Normal Run/F5 keep their attachment requirement. Offline broker authorization retains no target and rejects memory, runtime, adapter and drawing requests even while another game is attached.
- Added Godot discovery for explicitly configured `--main-pack` PCK, ZIP and PCZ projects, including quoted paths, working directories and `--path`. Invalid explicit packs report the problem rather than falling back to a different project; ZIP indexing validates bounded directory/local headers without extracting or executing content.
- Added Ren'Py loose-project discovery for scripts, images, audio, video, fonts and archive filenames using standard engine/game layouts. Traversal is bounded, skips reparse points and save/cache folders, and clearly identifies unindexed RPA archive contents.
- Added a staged package updater for the app, Maker/Launcher hosts, workers, shared Core copies, Electron source, portable runtime and retained symbols. It validates dependencies and hashes, preserves backups before replacing files, and keeps game runtime components intact. The latest delivery uses `artifacts/rebinding-20261114`; older package folders remain available.
- Added repeatable packaged Godot/GameMaker helper checks using owned fixtures and a disposable project library, covering generation, completion, offline execution, denied live access, export/import and reuse.

## 2026-11-15 — Easier Godot and GameMaker helpers

- Added generated `game.Resources` categories and named resource shortcuts with autocomplete documentation and exact inspector expressions. Duplicate names, C# keywords and unusual filenames receive valid, distinct identifiers.
- Added resource category counts, exact name/ID/location lookups, multi-term search and `id:` filters. Godot entries expose logical `ResourcePath` values while preserving packaged import/remap locations; GameMaker entries expose checked integer asset IDs through `RequireId()`.
- Replaced the generic project starter with engine-specific examples using resources from the selected game, plus practical instructions for adding live numeric controls through saved memory recipes. Generation and inspection work offline; Maker's Run action still requires attachment.
- Added direct resource browsing and C# path/ID copy actions in the helper inspector. Existing helpers retain their saved lookup expressions, and the native provider version refreshes older generated APIs without deleting edited controls or artifacts.
- Expanded discovery to Godot shaders/shader includes and GameMaker shaders/backgrounds/tilesets. Malformed GameMaker tables now leave valid later resource kinds discoverable and report the skipped table.
- Documented the resource workflow and its runtime boundary: asset IDs and resource paths identify packaged definitions; live instance operations still require verified runtime mappings.
- Verified 85 targeted .NET cases and 53 Electron helper/completion/discovery tests, including generated DLL/starter compilation and execution without target access, duplicate/unusual names, large resource catalogs, malformed tables, cache migration and both inspectors. Built MakerHost successfully with the new generator included. Installed games were not launched or attached; packaged releases were not replaced.

## 2026-11-15 — Small JOHN GLEEP trainer in Maker

- Replaced the two unchanged catalog-only JOHN GLEEP starters with five working controls: UFO invulnerability, game speed, add credits, add peg coins and read status. Backed up the existing project, preserved other library entries, published the project in the normal Maker library and built `artifacts/JohnGleep-Trainer.exe` with the updated searchable player.
- Added a game-specific session companion and client. The companion prepares a private engine copy, preserves the original project settings and mounts the installed game pack read-only before normal game startup. Maker attaches to this prepared copy; installed game files are unchanged. The export requires this local session setup.
- Preserved early audio, translations, theme, cursor, icon and font resources with bounded extraction and checksum verification. Preparation measured about 600 ms. Six compressed font dependency records are bound to verified hashes; unsupported changes require compatibility review.
- Added authenticated, bounded commands on the game thread, confirmed balance reporting, reversible invulnerability and speed, modifier restoration across level resets, and preservation of the game's console-use achievement restrictions. Currency commands can persist through normal game saving. Closed failed sessions before accepting another action after an unconfirmed write.
- Verified owned bootstrap and action fixtures, malformed packs, changed APIs, amount limits, duplicate toggles, disconnect cleanup and a disconnected-requester regression. Ran all five controls through the exported player against an isolated headless JOHN GLEEP session, including confirmed credit and peg-coin changes; real user saves were not used. The final headless run had no missing-resource or audio-bus errors. Confirmed the EXE contains the same searchable runtime as the updated Maker package. Backups and reports are in `artifacts/john-gleep-20261115`.

## 2026-11-15 — Rebuilt shared trainer EXEs and searchable game menus

- Rebuilt the nine current portable trainer EXEs with the updated Maker/player runtime, including the two copies in the RemoteControl publish package. Each export was rebuilt from its own embedded projects and assets so older Maker drafts could not remove controls; bundle identities, scripts, inputs, hotkeys, icons and accepted-build fingerprints were preserved.
- Added automatic runtime rebinding manifests where the existing controls qualify. The full trainer has 49 eligible controls out of 192, the gamebreaker bundles have 50 out of 191, the standalone Risk of Rain 2 export has 23 out of 26, and My Trainers has 23 out of 68. HITMAN and HUSTLE exports retain their game-specific compatibility requirements.
- Enabled immediate option search in game menus, with matching-only navigation, Ctrl+K/Ctrl+F focus in the normal/floating player, Clear and Escape-to-clear. Search or Ctrl+Shift+F opens the floating overlay for text entry from a game menu and keeps the filter when returning.
- Verified 174 search/renderer/main-process tests and the shared and portable ASAR contents. All other 1,482 portable runtime ZIP entries and the bootstrap remained unchanged. The packaged Launcher loaded every rebuilt trainer without warnings and recognized each eligible control's manifest, without launching or attaching games.
- Added a repeatable export rebuild script with content/hash checks, all-originals-first backups and resumable installation. Original EXEs and reports are retained under `artifacts/trainer-rebuild-20261115`; the desktop UI check was stopped with Escape after the rebuilt player library opened, so the interactive filtering check was not completed.

## 2026-11-15 — Built trainers refresh runtime bindings after game updates

- Added automatic dependency manifests to portable builds and published controls. Both On and Off scripts are analyzed against the existing generated helper DLL, including object paths and exact overloads; source, parameters and selected runtime assets are bound to the manifest.
- Fixed analysis of projects retaining historical helper DLLs with the same assembly name by following the script's exact resolved reference. Static initializers and external helper calls are inspected conservatively; unsupported runtime-policy dependencies retain accepted-build handling. A read-only check of the saved Risk of Rain 2 trainer identified 24 of 27 eligible controls; its 14.1-second analysis runs during building, not on player attachment.
- Kept the client Core contracts authoritative when compiling helpers in a host that also loads game-side runtime assemblies, avoiding duplicate runtime-value and target type definitions.
- Added bounded Unity Mono metadata rebinding and Unity IL2CPP live signature resolution. The player remaps the original helper's member IDs to current bindings and reuses the helper DLL instead of generating and compiling the full game API at every launch.
- Added shared attachment verification scopes that pin input files while hashing and parsing, plus a bounded cache keyed by relevant file contents and selected members. Every catalog module and the complete target fingerprint participate in verification.
- Added read-only runtime preflight for every required field and method before script execution. Missing or ambiguous members, changed types/staticness/readonly contracts, stale manifests, changed assets and undeclared dependencies fail before actions run.
- Added per-control verification results and timings in Launcher and portable players. Failed controls and their shortcuts stay unavailable while independent controls remain usable; attachment changes clear verification results.
- Added batched catalog staging and incremental Mono registration so adding a control's binding preserves the existing runtime server, object handles and rules. Shared module hashes are checked once per staged load, with explicit catalog/member limits.
- Kept existing byte-signature revalidation and exact-build handling for unsupported dynamic/mixed scripts and game-specific runtime providers. A changed member shape can still require a refreshed helper, control or provider in Maker; no guessed mapping or blanket build acceptance is applied.
- Verified Launcher integration with 110 tests and the Electron package with 479 tests. Added metadata, manifest/export, request authorization and native/managed runtime preflight regressions, plus an unchanged compiled-helper test against a rebuilt fixture with shifted metadata tokens and an owned Mono transport check. Installed games were not launched or attached.
- Measured an existing Risk of Rain 2 catalog with 130,723 members, 126 input modules and eight control groups: an earlier pass took 2.51 seconds; final-source passes took 1.40 and 1.44 seconds with filesystem caches already warm. These measure metadata refresh, not first runtime loading. Kept 2–3 seconds as the target and a 30-second guard for slow/cold installations; reports are in `artifacts/helper-rebinding-benchmark-20261114`.
- Delivered the updated Maker, Launcher and portable player template in `artifacts/rebinding-20261114`. Verified 106 build/runtime/archive file identities and an isolated packaged-Maker-to-portable-EXE smoke test with 20 owned-fixture actions, including extraction and execution after builder files were removed. The final combined analyzer/generation/export regression group passed 105 tests. Existing exported trainers need one rebuild with this package to include the resolver.
- Audited the complete export-to-runtime path and added a portable update smoke test. The packaged Maker generates an original helper, exports an EXE, and that EXE's player reads and writes an updated owned Mono fixture with moved metadata tokens. The test covers both an unchanged game EXE and a changed EXE, keeps the helper DLL byte-identical, makes the builder library unavailable and removes the SDK from the player PATH, and verifies that a changed field type blocks only its control before any script statement runs.
- Fixed incomplete dependency analysis of implicit conversions, conditional truth operators and generated async/iterator bodies. Compiler-inserted calls are inspected where their dispatch is known; unresolved disposal, deconstruction, custom awaiter and custom short-circuit paths retain accepted-build handling. Normal generated collection iteration remains eligible. Added eight analyzer cases and corrected aliased runtime references in standalone compilation fixtures; the combined analyzer/generator/export/rebinder/authorization regression run passed all 166 tests.
- Rechecked the saved Risk of Rain 2 trainer with the audited analyzer: 24 of 27 controls remain eligible, with 18.43 seconds of build-time analysis during concurrent validation. The report is `artifacts/helper-rebinding-benchmark-20261114/real-control-analysis-audited.json`; no library changes or installed-game execution were involved.
- Added native IL2CPP method rebinding regressions for moved metadata and changed or ambiguous signatures without executing game code; all nine native fixture groups passed.
- Clarified the delivered documentation: automatic rebinding supports eligible Unity Mono/IL2CPP controls, the cache is process-local, the 30-second limit covers metadata refresh rather than all startup work, and exported trainers do not regenerate helper DLLs automatically. Incompatible API or provider changes require Maker review and possibly another export.

## 2026-11-11 — Generated helpers reach the rest of the game

- Added `Exists()`, `RuntimeTypeName()`, `Is<T>()`, `As<T>()`, `TryAs<T>()`, `Reinterpret<T>()`, `Pin()` and `AsCollection<T>()` to every game object, as extension methods so no game member is renamed. Collections gained `Count` and work with `foreach` and LINQ. Constants are compiled into `game.Types`. `game.ReleaseHandles()` frees the handles a script run holds. These work on every runtime, including attached IL2CPP.
- Extended the managed game-side runtime (Unity Mono, Terraria, Barotrauma): structs outside the by-value set are copies with their own fields and methods, constructors are `game.Types.<Type>.New(...)`, `ref`/`out` parameters return their values, dictionaries are `GameDictionary<TKey, TValue>`, sets and other sequences are `GameCollection<T>` with `Add`/`Remove`/`Clear`, and `Nullable<T>`, `char` and pointer-sized integers are typed. `Dynamic` reaches any field, property, method or constructor by name; `game.Box` passes a value to an `Object` parameter; `game.FindObjects<T>()` finds Unity objects.
- The game learns what a helper expects from entries in its catalog. A catalog without them keeps the original behaviour exactly, so helpers generated earlier are unaffected. No wire contract changed.
- Measured on installed games (metadata only): Risk of Rain 2 exposes 248,268 of 281,543 members, up from 153,324; Terraria 62,901 bound members, up from 42,057; Barotrauma 118,750, up from 63,347. Helpers are larger and slower to generate: Risk of Rain 2 is 60 MB and about 42 seconds, from 34 MB and 29 seconds. Its full catalog starts inside the game's own Mono runtime in 6.8 seconds (stand-in player).
- Within the 250,000-member limit, members the original catalog shape described are bound first; the rest is granted per module, the game's code ahead of engine libraries, instead of failing generation.
- Fixed small structs with a field named like a record member (`Equals`, `ToString`) being listed as unsupported; the property is renamed and the field keeps its game name on the wire.
- Fixed `Prepare-MonoRuntimeAttach.ps1` under Windows PowerShell 5.1.
- Not changed: the attached native IL2CPP runtime (Bloons TD6) binds the original catalog shape, and the Rust emitter and its game-side runtime do not have the new features.
- Delivered to `artifacts/current` with `scripts/deliver-helper-extended.ps1` (`-CompareOnly` reports without changing anything): the classic Maker and MakerHost assemblies, the attached Unity Mono runtime for x64 and x86, the three runtime providers, and the same 14 runtime entries in the portable player archive, whose other 1,469 entries are byte-identical. Originals and `delivery.json` are in `artifacts/previous-main-before-helper-extended-20261111`. The packaged Maker then generated the Risk of Rain 2 and HITMAN World of Assassination helpers in an isolated data folder and compiled a script using the new API.
- Verified with 9 new game-side runtime tests, an end-to-end test that compiles a helper from a fixture game and runs a 45-check script against the real runtime in process, the opt-in attach test against the owned stand-in player on Risk of Rain 2's Mono runtime, and real **Create helper DLL** runs for Risk of Rain 2, Terraria and Barotrauma into a throwaway data folder. No installed game was launched or attached.

## 2026-11-04 — Script drawing over the attached game

- Added `Draw.BeginFrame`, `Line`, `Box`, `Circle`, `Text`, `Present` and `Clear`, with autocomplete, bounded frame validation, color/alpha support and configurable frame expiry.
- Added `Draw.FromWorldToScreen` to adapt helper-projected pixel coordinates, reject points behind the camera and convert bottom-left origins. Added screen-space and Unity world-space examples; camera projection still comes from the selected game's helper.
- Added a transparent, click-through drawing surface for Electron Maker, Launcher and portable players, following the attached game client rectangle with DPI scaling and foreground/minimized checks.
- Bound drawing delivery to the current script, process and attachment, with ordered replacement frames, 30-fps backpressure, expiry and cleanup on completion, failure, timeout, Stop, detach and process exit. Classic WPF Maker reports an explicit unsupported-surface error.
- Added API, completion, broker lifecycle, host routing and renderer tests, and included drawing assets in portable player packaging.
- Fixed hidden-window startup by racing animation-frame scheduling with a bounded timer; real canvas painting still precedes the acknowledgement that reveals the overlay. Paint acknowledgements coalesce slow-renderer updates, and stale or spoofed acknowledgements cannot reveal a frame.
- Verified drawing primitives, transparency, foreground behavior, expiry and cleanup in an owned Electron window, and compiled both Unity world-space examples plus the screen-space example through the packaged Maker and workers with zero diagnostics. Live game projection/alignment remains untested. Built a separate runnable package at `artifacts/custom-drawing-build-20261104`.

## 2026-11-04 — Camera, FOV and drawing capability check

- Documented the existing Unity camera/FOV/world-to-screen helper methods, HITMAN camera access, and the current limits of other native helpers.
- Added compile-only camera/FOV/viewport/world-to-screen samples for the existing Risk of Rain 2 Mono and Bloons TD6 IL2CPP helpers, a repeatable Maker compiler check, and results under `artifacts/camera-drawing-check-20261104`. Both samples compiled with zero diagnostics; their game operations were not executed.
- Clarified that Launcher's overlay currently displays trainer controls and reported text; a general script drawing API, drawing surface and render callback are not implemented.
- Rebuilt the native runtime and passed 272 Glacier backend assertions, including camera resolution, against owned fixtures. Passed 15 focused helper generation/vector/native-build tests and 69 Launcher/overlay tests. Installed games were not launched or attached; these checks do not establish live camera or FOV behavior.

## 2026-11-04 — General helper tested on Factorio

- Tested the shipped Maker's general native route on Factorio 2.1.24 x64, Steam build 26246811. Generation and compilation completed in 3.954 seconds; completion, reuse and export/import recompilation passed without generator changes.
- Recovered 103,325 PE function-boundary records, 140 exports (138 Lua-named), 576 imports, seven sections and 20,000 strings. Captured literal names include LuaPlayer, LuaEntity, LuaInventory, health, max_health, crafting_speed and mining_speed; these are not verified runtime bindings.
- Recorded both discovery limits: 20,000 strings and 100,000 inspector discoveries. The inspector contains 79,277 function-boundary entries plus the other discovery categories and five helper methods; the larger bounded recovery result remains in the embedded catalog, also exported as `catalog.json` under `artifacts/factorio-general-helper-20261104`.
- Recorded the adjacent PDB as unused and unvalidated by the current generator. Saved findings, the inspector index and exported test project; Factorio was not launched or attached, and its executable hash remained unchanged.

## 2026-11-04 — General helper tested on Worms W.M.D

- Tested the shipped Maker's general native route on the installed x86 `Worms W.M.D.exe`, Steam build 24946469. Generation and compilation completed in 2.717 seconds; completion, reuse and export/import recompilation passed without generator changes.
- Saved 22,160 catalog entries, including 20,000 strings, 2,145 imports, eight sections, one data export, one entry-point boundary and five generated helper methods. Literal discoveries include WormHealth, TurnTime, ApplyingDamage, ammo, BazookaPayload, BaseTurnLogic and BaseVehicle; these are not verified gameplay bindings.
- Recorded the 20,000-string limit as incomplete coverage. Zero RTTI candidates in this captured set does not establish that the executable lacks RTTI. Saved the full captured index, selected findings and exported test project under `artifacts/worms-wmd-general-helper-20261104`; the game was not launched or attached, and its executable hash remained unchanged.

## 2026-11-04 — General helper tested on Noita's Falling Everything Engine

- Tested the shipped Maker's general native route on the installed x86 `noita.exe`, Steam build 17130612. Generation and compilation completed in 2.620 seconds; completion, reuse and export/import recompilation passed.
- Saved 14,298 catalog entries: 2,578 possible RTTI type names, 11,066 other strings, 638 imports, eight sections, one export, two metadata-derived function boundaries and five generated helper methods. Examples include DamageModelComponent, WalletComponent, Inventory2Component, mana/money literals and entity/component API-name strings.
- Preserved the full index, selected findings and exported test project under `artifacts/noita-general-helper-20261104`. The game was not launched or attached; its executable hash remained unchanged. No gameplay layouts or callable engine methods were inferred from the discovered names, and no generator changes were needed.

## 2026-11-04 — General native helper generation beyond the three game providers

- Added an engine-independent path to **Create helper DLL** for Windows x86/x64 native executables. Unknown engines now produce a compiled C# helper, starter, source, symbols and portable embedded catalog instead of rejecting generation.
- Added offline PE section, import, export, function-boundary, string and possible RTTI discovery, with searchable filters in both Makers. Discovered symbols remain unavailable for native invocation until their layouts and calling conventions are qualified.
- Added generic numeric `game.Read<T>(recipe)` / `game.Set<T>(recipe, value)` access and saved named groups under `game.Recipes.<ClassName>`, including bounded Read/Set/Add/Toggle/Freeze actions. The general route uses the existing memory broker without a game SDK, mod loader or injected runtime.
- Bound general memory operations to the selected executable fingerprint, x86/x64 architecture and original attachment. Existing write-pause, cancellation and read-back checks remain active. Executable identity does not validate dependent DLL versions, recipe semantics or engine invariants.
- Included saved recipe definitions in helper reuse checks, preserved customized starters during regeneration, kept existing qualified game routes, and prevented unrelated managed sidecars from becoming general-native inputs. Corrected classic Maker's runtime details to show native access instructions.
- Added generator, routing, cache, architecture and broker regression tests plus an offline Maker verification harness covering completion, reuse and export/import. Usage and limits are documented in `trainers/NativeHelpers/README.md`.
- Verification: 174 focused App regressions, 14 native target/broker tests and 23 Maker helper UI tests pass. The tests cover both x86 and x64; no installed game was launched or modified.

## 2026-11-04 — Arma Reforger Enfusion helper generation and owned runtime

- Added Enfusion detection and a qualified Arma Reforger provider to both Makers' **Create helper DLL** workflow. Unknown builds and the diagnostic/launcher executables remain rejected before native access.
- Recover native binding names and wrapper locations from executable registration instructions for the helper inspector. Unqualified signatures remain explicitly unavailable; discovered names do not authorize arbitrary native calls.
- Added typed `Describe`, `ReadPlayer`, `TryReadPlayer` and `Player.PlayerId`/`Name`/`Origin` access through our bundled native runtime, using the controlled-player path and an engine update callback. No external game SDK, Workbench plugin, mod loader or game-folder installation is required.
- Extended exact process/build/session binding, authenticated transport, operation cancellation and pause/detach draining to Enfusion. No native object pointer is retained in the generated API, and no gameplay writes are exposed.
- Added Enfusion helper fingerprints, API completion, portable source/symbol delivery, an offline generation/compile/export verification harness and owned-process regression tests. Static qualification does not establish live-game acceptance.
- Static discovery recovered 6,391 native binding registrations and 183 type names from the qualified file; 4,907 bindings keep an unresolved declaring type. Register-clobber and control-flow checks prevent uncertain associations from being reported as recovered bindings.
- Verification passed 210 App tests, 65 Worker tests, 21 Maker UI tests, a final 12-case parser/generator check and 597 native assertions across the three providers and shared transport. All native execution used owned fixtures; installed-game acceptance is still pending.

## 2026-11-04 — Native HITMAN property/pin extensions and theHunter healing

- Extended HITMAN's own runtime with engine-owned `ZString` writes, typed vector/color properties, current no-payload pin discovery and one-shot input/output dispatch. String cleanup follows the engine's ownership rules. Pin results distinguish dispatch completion from unverified gameplay effects.
- Added theHunter `HealTo` and `RestoreHealth` methods through its verified engine health setter and engine-scheduled player update. Existing reads stay external. Healing respects current health bounds and excludes damage, death, revival and maximum-health changes.
- Added per-game dispatch to the bundled runtime and retained process/build/session authorization, write-pause checks, cancellation, bounded requests and no automatic mutation replay.
- Closed the native pause/detach acknowledgement gap by cancelling and draining pending worker operations before acknowledging. Failed drains keep writes paused. Mutation replies now require explicit completion flags, preventing missing JSON fields from falsely confirming a change.
- Refreshed helper capability versions, completion/member indexes, runtime fingerprints for both games, typed C# vector/color values, documentation and offline verification of the new calls. Older helpers regenerate without deleting saved controls or artifacts.
- Kept generic HITMAN world-scale writes and unqualified arrays, matrices and pointer-bearing values unavailable. Static inspection confirms that the world setter stores only quaternion/translation; a distinct reflected primitive-scale property uses its own engine update path.
- Qualified HITMAN's signing update after full-file comparison proved all eight executable sections unchanged; only the PE checksum and certificate differ. Both known file hashes are supported, while each helper/request remains bound to the exact current executable hash and unknown builds stay rejected.
- Verification: the final production build passed 445 native assertions against owned fixtures. Focused App/Worker checks and 20 Maker helper tests passed, including exact-hash binding and pause/drain behavior. No installed game was launched, attached or written to; live-game acceptance remains pending.

## 2026-11-04 — Our own native HITMAN runtime, without a game SDK or mod loader

- Replaced HITMAN's required ZHMModSDK Editor/WebSocket path with Trainer Studio's bundled C++ runtime. The first attached helper call loads our DLL from a private cache; no SDK, Editor mod, Simple Mod Framework or mod-loader installation is required, and nothing is installed into the game folder. theHunter already uses our own memory broker without a game SDK.
- Added an authenticated current-user named-pipe protocol with exact process identity, component/executable hashes, session tokens, request IDs, size limits, deadlines, duplicate rejection and cancellation. Native attachment rechecks authorization and write pause before remote loading steps. Tokens survive worker reconnects; failed initialization and submitted game mutations are not blindly replayed.
- Added a HITMAN engine-frame backend for current Player/Camera access, bounded paged entity browsing, reflected numeric/bool reads and setters, string reads and spatial transforms. Position/rotation writes require rigid unit-scale transforms; scale/shear/mirror changes are rejected before mutation. Native entity selectors carry a scene generation and resolve logical IDs afresh; display names are type/ID labels. String/complex writes and pin calls are marked unavailable until separately qualified.
- Corrected native manager indirection and player-registry stride using instruction evidence, and preserved exact native float comparisons for no-op decisions. Native fixtures cover transport boundaries and engine memory/callback behavior; actual game runtime acceptance is still pending.
- Updated generated helpers, access instructions, runtime fingerprints, packaging scripts, portable runtime/source/symbol delivery, and [usage documentation](trainers/NativeHelpers/README.md). The shipped helper workflow uses our PE/Iced analysis service and does not require an external reverse-engineering application. Ordinary .NET, Windows and build-tool dependencies remain.
- Old Editor helper manifests now require regeneration to refresh prerequisites/capabilities; their generated files and saved controls are preserved. Static review also corrected tagged-reference normalization and validated property-name wrappers before assigning readable names.
- Verification: 134 focused App tests, 14 native attachment/broker tests and 20 Maker UI tests passed. The production C++ runtime builds with warnings treated as errors; 54 actual-DLL transport assertions and 85 engine-backend assertions passed against owned fixtures. Neither installed game was launched or modified, and live-game acceptance remains pending.

## 2026-11-04 — Native helper DLLs for HITMAN and theHunter

- Added separate native providers to **Create helper DLL** in both Makers. HITMAN 3/World of Assassination and theHunter: Call of the Wild are identified from PE evidence; native .NET apphosts keep the managed route. Unsupported native engines receive a clear provider limitation instead of falling through to CLR discovery.
- Added HITMAN helpers with Player, Camera, entity browsing, reflected scalar reads/writes, transforms and pin signals through the compatible ZHMModSDK Editor bridge. Helpers display the SDK/Editor/Simple Mod Framework prerequisites; generation does not install anything into the game. The initial protocol reference is ZHMModSDK v4.2.1 and static game evidence is HITMAN 3.290.1.0.
- Bound HITMAN operations to the executable hash, process generation, current script/attachment and accepted loopback connection owner. Scalar/transform writes use read-back; pin execution stays explicitly unconfirmed. Mutations are sent once, and failures after sending explain uncertainty. Fixed scalar comparisons that could incorrectly suppress small changes to large values, and made position updates preserve the transform read within the same bridge operation.
- Added an exact-build theHunter provider for Steam build 26051119: automatic local CPlayer/CCharacter resolution and nine read-only health, visibility, noise and position values. Executable identity, loaded instruction anchors, expected vtables and player transitions are checked. The helper indexes its two grouped-sample methods and includes typed Player/Character wrappers, source, symbols and mapping evidence. No gameplay setter is claimed.
- Added native broker APIs, portable generated artifacts, helper completion/index support, explicit access instructions in both Makers, and an offline end-to-end verification script. Added [native helper usage and limits](trainers/NativeHelpers/README.md). Static evidence and owned fixtures qualify the implementation; actual game runtime acceptance remains pending. Neither installed game was launched or modified during this work.
- Verification: 122 focused App tests, 9 memory/script broker tests and 20 Maker UI tests passed. An owned executable also passed the real HITMAN TCP/WebSocket transport checks. The Release Maker host generated both installed games' helpers, compiled their starters, supplied completion and searchable members, reused the artifacts and compiled them again after export/import; both executable hashes remained unchanged.

## 2026-11-01 — Overlay lock that you can move, and clearer helper progress

- **Lock to game window** no longer freezes the overlay. Drag the title bar or edges to move or resize a locked panel inside the game. Following pauses while you hold it and resumes from where you let go. Previously you had to unlock, move the panel and lock it again.
- Locked panels now dock to the game edges nearest to them, so a panel on the right or bottom stays there when the game window is resized or changes resolution. A panel outside the game still starts at the game's top right.
- Launcher remembers each trainer's locked position until it closes, including after the overlay is closed and reopened.
- The overlay title bar has a **Lock to game** toggle. Narrow panels shrink it to an icon, and below 360 px the shortcut pill steps aside so the title stays readable. The message shown when the overlay opens now matches the lock state.
- Maker's **Create helper DLL** progress now shows the step (one of five), an elapsed-time counter and a segmented bar that never moves backwards. If compiling takes longer than 10 seconds, a note explains that large games take a while. The finished message gives the total time and says when a helper was reused.
- Measured in an isolated data root without touching the game: generating Risk of Rain 2's helper took 29.1 s (19.3 s of it compiling the 65 MB generated source), and generating again for the same build took 2.8 s. The compiler, helper output and helper IDs were not changed.
- Tests: 6 new Launcher tests (dragging, resizing, the 3-second fallback when Windows doesn't report the end of a drag, dropping before the first window reading, reopening, unlocked panels, edge docking) and 1 new Maker progress test; two tests were updated for the new lock behavior. All 373 Launcher/Maker tests pass (345 in the isolated run, up from 338). The overlay title bar was checked in screenshots at 580, 440 and 300 px. Nothing was run against a live game.
- Updated `artifacts/current` in place: the Launcher/Maker `app.asar` (8 UI files) and the portable trainer player inside `player-runtime.zip` (5 files; the other 1,472 runtime entries are byte-identical), with `template.json` pointing at the new runtime hash. Both archives match the source tree, and the packaged Launcher and Maker started against an isolated data root. Originals and `delivery.json` are in `artifacts/previous-main-before-overlay-lock-20261101`.

## 2026-11-01 — Unity Mono helpers without BepInEx

- Added Trainer Studio's own [attached Unity Mono runtime](trainers/HelperRuntime/UnityMonoNative/README.md). On the first helper call, the trainer worker verifies the game build, process and catalog, then loads a small native loader into the normally launched x64 game. The loader uses the game's own Mono runtime to load Trainer Studio's managed helper runtime and runs every call on Unity's main thread. Nothing is installed in the game folder, and an existing mod loader (such as Risk of Rain 2's BepInEx pack) is neither needed nor changed.
- Removed BepInEx from Unity Mono helpers. **Runtime details** now reports "No setup is needed" (in both Makers), Maker no longer downloads or installs BepInEx, and the `UnityMono5`/`UnityMono6` BepInEx plugins, the BepInEx Mono archives and their test fixture were removed. Unity Mono helpers no longer embed a loader plugin snapshot. The sources are kept in `artifacts/previous-main-before-mono-attach-20261101/source`.
- The managed engine is the unchanged `TrainerStudio.HelperRuntime.dll` (byte-identical to the copy the Terraria and Barotrauma runtimes ship), so existing helpers keep their IDs. The worker's process-injection code is now shared by the IL2CPP and Mono runtimes, and the IL2CPP messages are unchanged.
- Verified against an owned stand-in player running Risk of Rain 2's own Mono runtime (read-only). That covered field reads and writes, strings and method calls on the window thread, one call per frame, a second helper joining the running runtime, and an unchanged game folder. Risk of Rain 2's full catalog (130,723 members, 126 verified game files) started in 4.6 s. A Maker run (create project, generate helper, attach, run script) also passed end to end. The runtime has not yet been run inside Risk of Rain 2 itself.
- Added `scripts/Prepare-MonoRuntimeAttach.ps1` (also called by `publish.ps1`) and `scripts/deliver-mono-attach.ps1` for in-place package updates.
- Risk of Rain 2 helpers now have `game.Player`: the first local player's survivor `CharacterBody`, read through `LocalUserManager.localUsersList[0].cachedBody` (null outside a run). The game has no plainly named local-player field, so the generator keeps a small table of verified game paths. An entry applies only when every step matches the catalog exactly, and it is never a ranked guess.
- Runtime helpers now report their real player value count (292 for Risk of Rain 2) instead of always 0. A helper without a player alias says "Game API" rather than "Local player: No automatic player alias".
- Updated `artifacts/current` with `scripts/deliver-mono-attach.ps1`: 38 files updated and 65 BepInEx Mono items removed, then the player change (30 files). Originals are in `artifacts/previous-main-before-mono-attach-20261101`. The installed Maker backend passed the Maker end-to-end run and generated the Risk of Rain 2 helper with the player alias.

## 2026-10-31 — Helper generation for large Unity Mono games (Risk of Rain 2)

- Fixed helper generation failing with "The helper runtime catalog is invalid or unsupported." on Risk of Rain 2. Discovery stopped at its 128-assembly limit, and the helper then listed 129 game files, one more than the runtime can verify.
- Unity Mono discovery now reads only the assemblies the player loads, from `ScriptingAssemblies.json` beside the `Managed` folder. Leftover copies there (in this install `Assembly-CSharp - Copy.dll`, `RoR2moddified.dll` and `RoR2_SCY.dll`) are skipped with a note. Without that file the whole folder is read as before.
- A renamed copy of an assembly is skipped when the file with the assembly's own name is present. Copies where neither file has that name are still reported as ambiguous, and a file you select yourself is always read.
- Native DLLs no longer count toward the 128-assembly discovery limit. When limits are reached, game code is read before `UnityEngine.*`/`Unity.*` libraries.
- When more than 128 game files could hold members, the helper keeps the game's own modules and leaves out engine libraries first, then the smallest. The left-out members appear in `members.json` with the reason. Too many files now gives a specific error instead of the generic one.
- Unity Mono helpers no longer plan automatic static-field paths they never use, so the misleading "member catalog is partial" note no longer appears.
- Discovery output for the installed Terraria, Barotrauma and Bloons TD6 is unchanged (same inputs, assemblies, types and field paths), so their helpers keep their IDs. The runtime contracts compiled into the game-side runtime were not changed.
- Updated `artifacts/current` in place: only `TrainerStudio.MakerHost.dll`/`.pdb` and the classic `TrainerStudio.dll`/`.pdb` differed from a fresh Release publish. The originals are in `artifacts/previous-main-before-ror2-helper-20261031`. The delivered backend generated the Risk of Rain 2 helper end to end in about 34 s (130,723 runtime members) in an isolated data root. The runtime was not set up and nothing ran in-game.
- Known gap: Risk of Rain 2 has BepInEx 5.4.23.2 installed, and **Set up game access** accepts only the pinned 5.4.23.6 loader, so setup will refuse to reuse it.

## 2026-10-31 — One trainer per game, all modules on generated helpers

- Combined the seven Launcher entries into three: **Terraria** (22 modules), **Bloons TD6** (23) and **Barotrauma** (23). The duplicates (Terraria Persistent Range, Bloons External cash and lives, Bloons verified match inspector, Barotrauma Extended) are unpublished but kept as `trainer.unpublished.*.json`; the old Barotrauma project is archived in Maker.
- Every module now references its game's Maker-generated helper. Rewrote Terraria's inspect, heal, mana, max life and skip-time scripts from raw field recipes to `game.Player`/`game.Types.Main`; moved **mana add** to the current helper with a 200 cap; made **item giver** validate IDs and spawn one item per call.
- Added Bloons **Inspect Match** and **Set Match Cash**, and Barotrauma **Enable console cheats (this session)**, **See through walls** and **Spawn item** (the game's own console commands), plus a Ctrl+Shift+F5 hotkey for ammo refill in place of the unfinished Inf Ammo button.
- Restored the Terraria and Barotrauma projects that had been lost from the Maker library and regenerated Barotrauma's helper (`3d98e194…`) and runtime registration with the current generator.
- The older Terraria and Barotrauma install scripts and `create-builtin-game-helpers.cjs` now refuse to run without `--legacy`, because they would revert the combined trainers.
- Added `scripts/consolidate-game-trainers.cjs`; re-running `--apply` keeps controls added in Maker afterwards. All 68 modules compile; Inspect Match and Set Match Cash ran live through LauncherHost and matched the HUD. Terraria and new Barotrauma modules were not run in-game. Backups are in `artifacts/game-trainer-consolidation-20261031`.

## 2026-10-31 — Artifact review and consolidation

- Compared all first-party assemblies and UI archives in `artifacts` with current; see the 31 October section of `ARTIFACT-REVIEW.md`.
- Brought `artifacts/current/trainers` up to the 31 October Barotrauma Extended (1.13.5.0 support, Expedition edition) and BTD6 External (Resource Workshop) builds, with their current guides and scripts.
- Applied the non-ASCII transport fix to the portable trainer player, which still had the previous `bridge.cjs`. The delivered-EXE smoke test passed.
- Added `scripts/consolidate-current.ps1` for these in-place updates; replaced files are backed up in `artifacts/previous-main-before-consolidation-20261031`.

## 2026-10-31 — Bloons TD6 without BepInEx

- Added an attached native Unity IL2CPP runtime. On the first helper call the trainer worker verifies the game build, process and catalog, then loads the runtime into the normally launched x64 game. It serves the existing helper pipe protocol on Unity's main thread and needs no BepInEx, Doorstop or game-folder files.
- Maker no longer installs BepInEx for IL2CPP helpers or reports leftover `winhttp.dll`/Doorstop files as a conflict. **Runtime details** now says no setup is needed; the unreachable BepInEx IL2CPP install code was removed.
- Helpers now pass small value structs with one to four numeric or Boolean fields by value, in the generator, the native runtime and the managed runtimes. For BTD6 this exposes 2,382 more members, including `ObjectId`, the game's own vectors and `CanPlaceTowerAt`. The generator version is now `one-click-7`, so existing helpers regenerate.
- Fixed Bloons Tech Bot, Banana Farmer, Portable Lake and Pontoon, which reported success without placing anything. They now use the game's tower-placement check, place the power's tower without using account stock, and confirm it appeared (placement during a round lands on the next simulation step).
- Fixed Free Selected Tower Upgrade, which refused every upgrade because the game's upgrade tiers start at zero.
- A game left running across a Trainer Studio update reuses the runtime copy it already loaded and accepts additional helper catalogs.
- Restored the Bloons project in Maker from its publication, which was the only remaining copy, regenerated its helper, and republished all 21 controls with only the current helper in the trainer.
- Ran all 21 Bloons controls in live single-player matches (Monkey Meadow and Logs, Easy), including correct refusals, and ran two published controls through the real LauncherHost. Account power stock was unchanged. Cursor-mode hotkeys were not driven with the physical mouse. Details are in the README section "Bloons TD6 without BepInEx".
- Added `scripts/install-bloons-workshop.cjs`, `scripts/verify-bloons-launcher.cjs`, `scripts/Prepare-Il2CppRuntimeAttach.ps1` (also called by `publish.ps1`), `scripts/deliver-il2cpp-attach.ps1` for in-place package updates without PowerShell 7, and `scripts/patch-app-asar.cjs`.
- Updated `artifacts/current` in place: workers, MakerHost, classic Maker, runtime providers, the attach component, Maker's UI (now including the ID lookup UI that had shipped only in `artifacts/id-lookup-20261030`) and the portable trainer runtime. Replaced files are backed up in `artifacts/previous-main-before-il2cpp-attach-20261031`; library and publication backups are in `artifacts/bloons-attached-runtime-20261031`.

## 2026-10-31 — Maker-generated helpers and useful trainer modules

- Opened both installed games and generated their registered helpers through Maker's built-in `maker.helper` operation. Reused 271 hash-verified IL2CPP authoring-cache files; no BepInEx download or installation was performed.
- Replaced the Bloons resource presets with 21 editable helper-backed modules: real free tower inventory, a free selected-tower upgrade, selected-hero XP, cooldown controls, cash/lives, twelve match powers, fast forward and next round.
- Replaced the separate Barotrauma Workshop's custom-client scripts with 20 generated-helper modules covering survival, crew revival, equipment repair and ammunition refill, campaign money, progression, submarine protection and room recovery.
- Compiled all 46 action/On/Off scripts using Maker, saved and published both projects, preserved the existing custom Barotrauma and Terraria projects, and removed unchanged empty helper starters from the delivered control lists.
- Installed Barotrauma's own built-in Maker startup helper in Trainer Studio's local data folder and relaunched the original game directly. Confirmed the runtime responds with its single-player-session guard; an earlier attached scalar read succeeded. Gameplay effects remain untested.
- Recorded the Bloons runtime blocker: its generated helper has no live runtime connection, and setup inspection reports an existing `winhttp.dll` conflict. Left that installation untouched and retained the rejected custom-plugin source only as an explicitly inactive prototype.
- Fixed Unicode corruption in the Windows worker transport by encoding non-ASCII JSON as escapes. Passed all five bridge tests and updated only `bridge.cjs` in the current app archive, verifying the other 233 files unchanged and retaining an archive backup.
- Added reproducible helper generation, module compilation/installation, read-only connection probes and final Maker/Launcher verification scripts, plus control manifests and execution-status documentation.

## 2026-10-31 — Bloons TD6 and Barotrauma trainers

- Added the separate 16-control **Bloons TD6 — Resource Workshop**, with configurable resource targets, budget challenges, healing, rescue, a one-life challenge, and cash-for-lives trades. Combined changes use one guarded transaction; the original four-control trainer remains separate.
- Expanded **Barotrauma Extended** to 28 built-in controls, adding emergency recovery, held-equipment repair, custom campaign money, exact-ID spawning, and adjustable quantities for ammunition and supplies. Preserved managed hotkeys and unrelated custom controls during installation.
- Added shared Barotrauma assembly validation to installation and runtime so an unsupported game update fails before publishing an unusable trainer.
- Added `scripts/build-dual-trainers.ps1` to build and compile both packages before optional installation, retaining existing library revision checks and backups.
- Kept the user's existing Barotrauma project and its unfinished custom controls intact by installing the 28-control **Expedition Workshop** as a separate profile.
- Documented the controls, single-player workflow, reproducible packaging, and the distinction between automated checks and live-game verification.
- Revalidated the installed Barotrauma 1.13.5.0 assembly using 56 member contracts and ten unchanged decompiled classes, then added its exact hash alongside the prior build; current-build gameplay remains untested.
- Passed 423 Bloons assertions, 135 Barotrauma Setup assertions, 84 bridge checks, 29 client checks, and 34 Tools checks. All 47 generated action/On/Off scripts compiled in unattached workers.
- Built and installed both separate trainers from `artifacts/dual-trainers-20261031-release`. The delivered LauncherHost loaded 16 and 28 controls with matching game builds and no warnings; both existing authoring projects remained unchanged. Added `scripts/verify-dual-trainers.cjs` for this read-only delivery check. No game was launched or modified.

## 2026-10-30 — Numeric game ID lookup

- Added **ID lookup** beside Helper inspector and in Electron Maker's Inspect sidebar, with offline search by exact number, name, declaring type, or module; paged results and copy actions retain the original number and symbol.
- Added the equivalent lookup tab to classic Maker and exposed constant values in both type browsers.
- Added contextual names beside inventory keys and live fields, including Terraria item, NPC, projectile, tile, and wall IDs and declared enum members. Raw numeric values and bindings remain intact; unknown IDs and unrelated integers are not guessed.
- Read names from the selected game's metadata without executing it, retaining aliases, large/signed IDs, module identity, partial-catalog notices, and snapshot checks.
- Verified the installed Terraria metadata maps item IDs 71–74 to Copper Coin, Silver Coin, Gold Coin, and Platinum Coin.
- Passed a warning-free solution build, all 363 Electron tests, and 29 focused managed lookup/discovery/UI tests; the delivered MakerHost passed its four lookup/discovery checks.
- Prepared the complete updated app in `artifacts/id-lookup-20261030`, preserving the running `artifacts/current` session. Save and close the old Maker before opening the new folder's `Trainer Maker.exe`. Only Maker's four changed archive files and the classic/MakerHost assemblies and symbols were replaced; the player and portable-trainer runtime are unchanged.

## 2026-10-30 — Slider-driven reach alternative

- Confirmed that Terraria resets `Player.blockRange` during each update, so increasing a one-shot assignment to 20 or 100 cannot maintain player reach.
- Added `ItemReachFromSlider.csx` for the user's exact `9c595a12...` helper. It sets the cursor item's `tileBoost` through the attached-process API, checks world/player/item context, and logs before/after values; the slider remains a one-line declaration.
- Documented its per-item scope, replacement of built-in item bonuses, and item-reset behavior. The existing player-wide control was not changed into a per-item action.
- Verified successful compilation in the delivered MakerHost. Live extended mining and placement remain unverified.

## 2026-10-30 — Generated helper fields after ordinary game startup

- Routed generated CLR numeric and Boolean field reads and writes on supported static-root paths, including `game.Player`, through the existing attached-process managed-memory backend. The user's existing helper DLL and mana script now work with a game already launched normally, without loading a game-side DLL at startup.
- Translated stable static-root field recipes, including current-player array selection, while preserving scalar type checks, readonly fields, paused-write checks, and exact build verification. Each access resolves the current object again instead of retaining heap addresses. Arbitrary generated object/collection getters and enum fields remain outside this path.
- Kept Terraria's single-player world and active-player checks in the same stopped-process transaction as each write. Unsupported field shapes report a direct error instead of waiting for a missing runtime connection.
- Removed unnecessary runtime-handle cleanup for scripts that only use attached fields; clarified Maker and generated helper documentation that methods and hooks still use their optional runtime support.
- Added eleven translation tests and two real-worker integration tests covering numeric input, player changes, object replacement, readonly fields, paused writes, and absence of a game-side runtime.
- Verified the user's unchanged `mana add` script and existing helper against the original Steam-launched Terraria process: current mana increased from 20 to 40, with the same process start time and no helper-runtime pipe.
- Passed all 719 enabled app tests (four unrelated opt-in checks skipped), 134 trainer tests, 95 launcher tests, and 357 Electron tests.
- Updated `artifacts/current`, the portable build template, and `Downloads/My Trainers.exe`; retained the original portable bundle identity and seven built controls. Verified embedded x64/x86 worker and Core hashes against the delivered application, and completed the original script through the delivered LauncherHost with a zero-amount input.
- Backed up the previous main build and portable EXE in `artifacts/previous-main-attached-fields-20261030`. Exported both projects from the open Maker before its authorized restart and preserved the newer two-project library, with its prior on-disk library backed up separately.
- Corrected the latest max-mana draft's logging: scalar assignment returns an integer, so the script now records explicit before/after values and converts the report value to text. Kept the original draft in the exported backup; all seven saved Terraria scripts compile in the delivered MakerHost.

## 2026-10-30 — Script-defined text boxes and sliders

- Simplified new control options to **Run** and **Toggle** in Electron and classic Maker; retained existing memory controls and their recipes without converting them.
- Added direct **Text input**, **Number input**, and **Slider** buttons that insert one editable C# declaration. `Inputs.Text`, `Inputs.Number<T>`, and `Inputs.Slider` return the selected values for the user's script logic.
- Added automatic script input discovery and live previews, including defaults, typed bounds and steps, shared On/Off inputs, and removal of controls when their declarations are deleted. Source analysis never executes the script.
- Preserved entered values while editing unrelated logic, refreshed inputs when their declaration changes, rejected conflicting or invalid declarations, and protected against stale previews after switching scripts or projects.
- Derived saved input metadata from source, retained older Action composer inputs and recovery drafts, and carried the same validated input values through Maker, Launcher, and portable trainers.
- Added an explicit migration error for older inputs still used by `Inputs.Get<T>` when switching to declarations; explicit visual-action regeneration retains the composer's input definitions.
- Verified a warning-free solution build, 713 app tests (six opt-in live-game checks skipped), 123 trainer tests, 95 launcher tests, and 357 Electron tests. After the final compatibility fixes, all 199 focused editor/parser/completion/composer tests and three real MakerHost RPC checks passed, including typed input execution on both toggle sides and publication.
- Rebuilt `artifacts/current` and its portable trainer template; repeated all three input RPC checks against the delivered MakerHost and verified the packaged UI, matching worker APIs, template hashes, and all four embedded portable Core assemblies. Preserved the previous 6,484-file main build in `artifacts/previous-main-script-inputs-20261030`.

## 2026-10-29 — Artifact consolidation and restored features

- Reviewed all 72 artifact directories and 75 root files, including 17 distinct Electron packages, 1,007 managed-binary copies and both root release ZIPs; retained the current navigation and newer backend fixes.
- Restored older helper-runtime resilience: bounded error replies, structured rejected-request failures, and continued service after malformed requests. Added six regression cases; all 27 runtime tests pass with cancellation, replay and persistent-rule cleanup retained.
- Restored the BTD6 Builder executable from current source and bundled the External CLI, an exact-build local inspector specification generator, and previously omitted linked guides. Both generators support Windows PowerShell 5.1; 22 generator checks and 289 existing utility assertions pass.
- Rebuilt all five runtime providers without warnings or errors and refreshed the main build and standalone-trainer template. Verified 22 CLR bootstrap checks, 17 provider/setup tests (2 opt-in cases skipped), actual delivered CLI package builds, and the standalone EXE smoke test with 20 fixture actions.
- Preserved all old editions in place and saved the pre-update main separately as `artifacts/previous-main-20261029`, verifying all 6,034 backup files byte for byte. Added `ARTIFACT-REVIEW.md` and detailed comparison/verification evidence.

## 2026-10-29 — Generated Terraria helpers on the original game

- Added .NET Framework runtime support to **Create helper DLL** for the verified original Terraria 1.4.5.8 executable, including typed game fields, methods, collections and persistent field rules.
- Added `game.Player.After("ResetEffects").blockRange = 15` and `game.Player.ClearAfter("ResetEffects", "blockRange")`; ordinary setters remain single writes. Rules follow the current player, run on the game thread after the chosen method, survive script completion, and remove only the selected field when switched Off.
- Added a versioned CLR runtime component to the existing game-access setup and Maker/Launcher launch flow. Setup keeps the original executable, configuration and paths, journals added files, checks hashes and conflicts, and packages the exact runtime/Harmony snapshot with generated helpers and portable trainers.
- Added x86 runtime transport support, cancellation cleanup, bounded hook registrations, per-field removal, context checks and expiring worker heartbeats; excluded the installed bootstrap from game metadata discovery so setup cannot invalidate its own generated helper.
- Added worker-owned renewal and explicit pause/resume, detach, exit and failed-script cleanup. Only a successfully completed On script retains its acknowledged rules; unrenewed rules stop writing within five seconds. Eighteen lifecycle tests and eighteen existing worker integration tests passed after the final cleanup changes.
- Verified a warning-free solution build, generated On/Off compilation against the actual Terraria metadata, 21 runtime tests, 679 app tests, 105 trainer tests, 95 launcher tests, and 271 Electron tests, plus focused setup, snapshot and generator checks. The real x86 bootstrap passed 22 checks, and the original game's queue/reset methods passed 18 headless checks.
- Updated the installed app and portable build template, migrated the real Terraria Basic library with backups and all eight script sides compiling, and installed the runtime beside the original game. Confirmed unchanged Terraria executable bytes and successful original-game startup with a live game-thread runtime connection. The game was left at its menu; manual placement/mining in a loaded world remains to be confirmed.

## 2026-10-29 — Persistent Terraria player range

- Added a version-checked game hook that adds extra reach during Terraria's range calculation, retaining tool/accessory bonuses and disabling on the next query when switched Off.
- Added the `TerrariaPlayerRange` helper with simple `ExtraTiles = 15` / `ExtraTiles = 0` scripts, bounded to 0–100 extra tiles; no running script loop or item edits are required.
- Added isolated game-copy setup and a separate **Terraria Persistent Range** trainer profile, with helper assets, compilation checks, source/output hashes and library backups; original Steam files and trainer controls are preserved.
- Verified 11 self-test groups and 25 checks against the actual patched .NET Framework/x86 range method, covering On/Off, normal bonuses, local-player scope, fixed overrides and repeated calls without accumulation.
- Installed and published the new profile with all eight inherited/new script variants compiling; verified actual On/Off persistence and paused-write refusal through the shipped trainer worker and x86 resolver against an owned headless probe.

## 2026-10-29 — Terraria item range script

- Inspected the exact generated helper DLL and Terraria 1.4.5.8; confirmed that the helper makes a checked write but Terraria resets `blockRange` during player updates.
- Added `ItemRangeToggle.csx` to extend one cursor-selected tool or block stack by 15 tiles using `tileBoost`, with On/Off behavior that saves and restores its original bonus.
- Added session, item and range checks, repeated-On protection, and bounded additions that reject an intervening range change; documented setup and the difference from a player-wide range toggle.
- Compiled both variants against the exact helper DLL and passed 14 offline behavior checks; live gameplay verification remains outstanding.

## 2026-10-29 — Faster helper autocomplete and inspector

- Added on-demand completion descriptions in Electron and classic Maker so suggestion lists appear before signatures and documentation are prepared; reused Roslyn language services and incremental script text between requests.
- Reduced classic Maker's typing delay, opened dot completion immediately, let Electron filter complete lists locally, and cancelled superseded backend completion requests.
- Added a Helper inspector in both Makers with multi-word search, kind and availability filters, type drilldown, selected-member details, copy actions, paging, and keyboard navigation; added direct access from the script toolbar.
- Fixed stale completion and inspector responses appearing after edits, filter changes, closing, or switching controls/projects; retained bounded metadata-only inspection and completion.
- Kept the inspector's Close button visible when the member panes need scrolling.
- Verified a warning-free solution build, 51 focused C# tests, 271 Electron tests, and four helper integration checks against the packaged MakerHost. A warmed synthetic 600-property helper benchmark reduced the median 250-item suggestion-list time from 176.26 ms with eager descriptions to 2.39 ms with lazy details; resolving a selected signature took 0.71 ms.

## 2026-10-28 — One-button helpers and runtime bindings

- Added versioned game-side bridge snapshots to generated helper assets, publication, and project packages. Provider changes create a different immutable helper; setup verifies the helper's own files and script compilation excludes game-side provider assemblies.
- Verified 41 bounded BTD6 IL2CPP runtime checks in a separate staged copy, including owned fixture writes, native arrays/lists, game-thread overloads, and actual `Assembly-CSharp` `Math.Clamp01`/`Math.Lerp` calls. Added the opt-in verification harness, process cleanup guards, and durable transcript; gameplay writes remain outside this qualification.

- Added a shared generation transaction for Electron and classic Maker: detect the runtime, discover metadata, compile and register a portable helper, compile the starter, preload completion, save, and focus the editor from one **Create helper DLL** press.
- Added project-bound progress and cancellation, durable raw editor snapshots including both toggle scripts, **Resume previous edits**, saved-starter reuse, and separate starters when saved controls or active drafts have been customized. Untouched generated starters update in place after regeneration.
- Added immutable helper assets and current-helper manifests with input/output hashes, generator/Core API fingerprints, portable `trainer-helper:` references, XML documentation, searchable exact-module member catalogs, and schema 3 packaging with schema 1/2 reads retained.
- Added static-only APIs, explicit roots for ambiguous players, inherited members, duplicate-name handling, overloads, readonly fields, collection pages/indices/keys, and documented unsupported signatures. Current-player indices and field access resolve within the same brokered operation on x86 and x64.
- Added versioned runtime requests, leased object handles, deadline-checked game-thread dispatch, scalar/string/enum/object/vector serialization, and explicit collection writes. Timed-out or disconnected calls are never automatically replayed.
- Added optional BepInEx Mono/IL2CPP providers and Barotrauma startup-hook integration with exact supported-build checks. Separate runtime setup records owned files, preserves conflicting loaders, reuses compatible files, and removes only unchanged owned files.
- Added isolated offline IL2CPP generation using BepInEx 6 build 791, Il2CppInterop 1.5.3, and Cpp2IL development.1452, with matching Unity libraries downloaded into the app cache and verified reuse. Compilers and provider runtimes are included in portable packaging.
- Fixed large-game generation limits by embedding ID/key tables and using generated C# inheritance instead of repeating base members. The final documented BTD6 Unity 6000.3.23f1 / metadata-39 catalog generates and compiles 50,566 fields, 64,985 methods, and 3,236 collection fields after excluding unsupported signatures, with a saved starter and generated-type autocomplete. The separate 41-call staged runtime qualification is recorded in `trainers/BloonsTD6/HelperRuntimeAcceptance.txt`.
- Verified seven managed-collection integration tests, including dynamic player indexing on both x86 and x64; five runtime dispatch/serialization/handle tests; three setup/removal fixtures; 21 focused helper/editor/catalog tests; 34 Electron helper/shell tests; three real MakerHost helper RPC tests; and 15 IL2CPP/portability/discovery checks including full BTD6 generation and cache reuse.
- Updated the usage guide and bundled exact component inventories, licenses, and corresponding source archives for optional loader components.
- Added nested CLR object facades that resolve their original static root on each operation, while retaining existing flat helper properties and readonly access.
- Fixed Unity Mono's missing managed identity/ACL APIs with a current-user-only native Windows pipe descriptor; verified the generated helper against an owned fixture in a staged Unity 2021.3.45 player using BepInEx 5.4.23.6.
- Kept Unity Vector4, Quaternion, and XNA Vector2 as distinct generated types so supported overloads remain callable. Fixed XNA component-key casing across the runtime pipe.
- Marked IL2CPP members from the conflicting native Newtonsoft.Json assembly unavailable, including signatures that require those proxy types, with a searchable explanation instead of advertising calls the bridge cannot resolve.
- Tightened CLR player selection: multiple eligible roots or local indices no longer pick a ranked winner, and cached/dead arrays cannot acquire a local-player alias just because an index exists. Explicit root and collection access remains available; seven generator tests passed.
- Released abandoned script handles on the game thread after timeout or disconnect, including handles returned by calls that finish late. Added real-pipe regressions for expired queued requests, lost responses without replay, and successful connections retaining their handles.
- Added helper runtime tests to the solution and standard test script. Latest checks passed: 12 runtime tests, 105 trainer tests, 95 launcher tests, 16 recovery tests, and a full solution build with no warnings or errors; one installed-game recovery check remained opt-in.
- Excluded async-void and iterator state machines during metadata generation and again before runtime invocation. Thirteen runtime regressions and the rebuilt live Mono fixture passed with the explicit asynchronous-method guard.
- Tightened Unity player aliases to require one supported local gameplay root with actor metadata. Service/SDK/profile references, cached/dead player arrays, unrelated selectors, and competing roots do not receive a player alias; their explicit APIs remain available.
- Fixed final helper-save failures in both Makers: profile and backup bytes roll back under the existing storage lock when the current-helper manifest cannot be published. Open drafts and the previous saved starter remain intact, including regeneration of an untouched starter.
- Passed 645 app tests with four live-game checks left opt-in, nine focused runtime generator/alias checks, and four actual MakerHost helper RPC checks. Repeated the staged Unity Mono fixture against the rebuilt provider, verifying Unity-thread calls, exact values, collections, vectors/quaternions, cancellation, and rejected stale handles; removed the staged runtime and fixture afterward.
- Qualified the exact Barotrauma 1.13.5.0 dispatcher/signatures alongside the retained 1.13.4.0 hash. Live startup-hook checks passed eight scalar reads, two collection reads, scalar and XNA Vector2 game-thread calls, context refusal, and handle release. The local tutorial verification was stopped with Escape; player writes and populated collections remain unverified, so full Barotrauma acceptance is pending.
- Delivered the combined Electron/classic build in `artifacts/helper-oneclick-20261028`. Packaging passed all 245 Electron tests; four helper RPC checks then passed against the delivered MakerHost, covering offline generation/completion, cancellation, failed-save rollback, and durable draft recovery. Verified all 24 packaged provider DLL copies and the standalone-player template's providers/notices; matching Unity library downloads remain in the app cache.

## 2026-10-28 — Selectable single-EXE trainers, symbols, and runtime performance

- Added Project files and Build trainer EXE workflows in Electron and classic Maker, with saved game/file selections, validation, progress, cancellation, and immutable build history.
- Added builder-owned copies of external files, portable reference mapping for `#r` and `#load`, transitive managed dependency checks, and `AssetPath` for bundled data. Unchecked files remain in Maker; required missing or unchecked files block builds.
- Added schema 3 project files while retaining schema 1/2 reads, package import/export, duplication, and archive/restore. Archived games are excluded from new bundles; existing publications and exports remain intact.
- Added an SDK-independent build service and self-contained bootstrap that deliver selected trainers in one EXE, with checked extraction, reusable caches, isolated player settings, and transactional output replacement.
- Added portable PDB generation with matching source checksums and embedded source to all helper generators. Builder build history retains runtime/helper symbols and source separately from the distributable EXE.
- Reduced repeated script compilation with a bounded dependency-aware cache, coalesced status refreshes, suppressed unchanged watch notifications, and cancelled completed watchdog timers. Preserved fresh execution inputs, attachment checks, memory resolution, and terminal/error notifications.
- Added build, extraction, file ownership, dependency relocation, symbol identity, UI selection/cancellation, and runtime regression tests, plus an isolated packaged smoke harness.
- Fixed selection refresh, pending file-save/build races, early cancellation, and preservation of unchecked files when an unchanged helper is regenerated. Build requests capture explicit selected file IDs.
- Preserved separate application identities when saving different EXE outputs or returning to an earlier output. Kept adapter source/PDBs in builder history while validating the stripped runtime payload.
- Fixed stale failed status replies after reattachment/action completion and kept cached dependencies alive through cancellation cleanup. Fixed helper-provider packaging to include required managed dependencies.

## 2026-10-28 — Complete Electron Maker workspace

- Added a distinct light workbench with green navigation, teal editor, Maker icon, project overview, and integrated tool workspaces; the Launcher keeps its existing design.
- Added Electron memory scanning/refinement, module/range filters, paging, writes, pointer searches/rescans, saved candidates, and promotion to persistent control drafts.
- Added Electron debugger launch/attach, pause/continue/step, source and method breakpoints, threads/stack/locals/watches, modules, saved preferences, exception policy, and Unity setup.
- Added browsable game API discovery, live managed fields/collections, selected helper generation, editable helpers, C#/IL recovery, native disassembly, IL2CPP layouts, cancellation, pagination, and document exports.
- Added the visual action composer with nested steps and adjustable inputs, templates, generated C# previews, On/Off compilation, and source/manifest adapter editing, building, diagnostics, sample execution, and catalog inspection.
- Added complete raw-memory control editing, duplicate/order controls, project settings/icons, running-process selection, packages, archive/restore, readiness reports, validation, saved-control testing, and library backup restoration.
- Fixed unsaved control transitions with Save/Discard/Keep editing and preserved raw drafts; added local recovery for composer/helper/adapter workspaces and blocked stale asynchronous editor changes.
- Fixed active freezes surviving control edits/deletion, stale attachment/debugger generation requests, unsafe JavaScript integer round trips, script-toggle tracking, and old shortcut callbacks.
- Fixed shutdown ordering and stopped old sessions before restoring a library or changing its target executable; publishing now compiles both sides of script toggles.
- Changed Launcher's Edit in Maker handoff to Electron, including project selection and single-instance reuse; added the top-level Trainer Maker starter and packaged all debugger/recovery workers plus managed adapter reference assemblies.
- Added renderer, IPC/lifecycle, and real MakerHost integration tests using isolated libraries and disposable fixture/sample processes; visually checked every workspace in real Electron. User games were not used for these checks.
- Verified the portable executable starts, selects the requested project, compiles C#, opens the converted tools, and shuts down gracefully. Packaging passed 219 Electron tests; C# regression checks passed 550 app, 103 trainer, 94 launcher, and 16 recovery tests, with two opt-in installed-game checks skipped.

## 2026-10-28 — Review fixes

- **x86 resolver timeouts:** a timed-out x86 managed resolver is now retired instead of reused, so one slow request no longer stalls every later managed action for 32-bit games.
- **Process identity:** collection browsing now checks the target process's identity during the pause, the same as field actions and the x86 resolver, using one shared check.
- **Maker backend:**
  - Attaching no longer pairs a new project with the previous attachment's build hash when hashing fails.
  - The Electron Maker accepts IPC only from its own main frame and page, as Launcher does.
- **Maker UI:**
  - Pressing Enter in New project now creates the project instead of cancelling.
  - Creating a project while a control has unsaved edits no longer leaves the window without a selected project.
- **Generated helper:**
  - Fields named like a generated class or its members (`At`, `_api`, `<Game>Player`) are skipped instead of breaking compilation.
  - An unchanged helper DLL is not rewritten, which avoids failures while a loaded script holds it.
- **Packaging:**
  - `Trainer Maker.exe` is now a 5 KB starter for `Trainer Launcher.exe --maker`, built with Windows' .NET Framework compiler, instead of a second 250 MB Electron executable.
  - The Maker backend shares the Launcher's `resources\host` runtime and workers, and the publish script refuses any shared file whose content differs.
  - Together these remove about 680 MB of duplicate files.
- **Tests:** passed 102 trainer, 551 app (1 skipped), 94 launcher, 17 recovery (1 skipped), and 175 Electron tests. The x86 managed-collection integration tests ran after the resolver change.

## 2026-10-28 — Electron Trainer Maker (phase 1) and one-click helper DLL

- Added the one-click **⚡ Create helper DLL** (`GameHelperGenerator`). It reads the game's managed metadata and finds the local player root, preferring an indexed array such as `Main.player[Main.myPlayer]` or a `controlled`/`local` reference and rejecting copies such as `clientPlayer`, `playerVisualClone`, and a bundled server executable. It then compiles a typed DLL with a property for every numeric, boolean, and enum field, including inherited fields and small struct parts, plus the root type's statics. The output includes an example script. Scripts can then write `game.Player.statLife = game.Player.statLifeMax2;`.
- Added the Electron Trainer Maker: `Trainer Maker.exe` beside `Trainer Launcher.exe`, or `npm run maker` during development. Phase 1 covers projects, script controls and toggles, a Monaco C# editor with Roslyn completion (including `#r` helper DLLs), compile diagnostics, launch/attach, running against the game, accepting the current build, and publishing to Launcher. Its backend, `TrainerStudio.MakerHost`, reuses Maker's services and project store, so both Makers detect each other's saves. Raw-memory controls are kept and published, but are edited in classic Maker for now.
- Planned porting phases: Discover game API and helper builder, then action composer, memory scans, and pointer search, then debugger, C#/IL and native recovery, adapters, and Unity setup. Classic Maker stays available from **Open classic Maker** until the Electron Maker covers its tools.
- Checked the Electron Maker in real Electron against an isolated copy of the library: project and control selection, compile, one-click helper generation from Terraria's metadata (1,056 player values, 581 world values), a new control from the helper, and `me.stat` completion. No console errors. Passed 550 app tests, including three new helper-generator tests that compile and run the generated DLL against the real recipe validation, and 175 Electron tests.

## 2026-10-28 — Managed fields for 32-bit games and overlay lock fix

- Added managed field actions and collection browsing for x86 CLR games such as Steam Terraria. CLRMD must match the target's bitness, so an x86 build of the trainer worker (`workers\memory-x86`) resolves each recipe to its current address. The x64 worker keeps the pause, authorization, write, and read-back.
- Made managed object, array, and string-key reads follow the target's pointer width instead of assuming 8 bytes.
- Fixed the locked overlay flickering and dropping behind fullscreen games. Electron's default `floating` always-on-top level places a window directly below the Windows taskbar, which a focused borderless-fullscreen game demotes beneath itself. The overlay now uses the `screen-saver` level, which is plain topmost, both locked and unlocked.
- Added `trainers/Terraria.Basic`: five commented script controls and a guide to writing trainers for .NET games.
- Ran the x86 resolver against live Terraria 1.4 (PID 15060): static fields, `Main.player[0]` fields, a collection page, a same-value write with read-back, and the `InspectPlayer` and `HealToFull` scripts through the script worker. The managed-collection integration tests now also run against an x86 fixture. Passed 102 trainer, 547 app, 94 launcher, 16 recovery, and 173 Electron tests.

## 2026-10-27 — Offline native and IL2CPP recovery

- Added native PE inspection and x86/x64 disassembly, with file hashes, sections, imports, exports, function boundaries, and strings.
- Added an isolated, cancellable IL2CPP parser for recovered type schemas, field offsets, and native method RVAs, including metadata version 39.
- Connected offline recovery to explicit memory-control drafts without loading adapters or executing recovered game code.
- Added exact-file and selected-game module checks, read-only field handling, native data-section validation, and helper drafts that preserve unfinished work.
- Added parser process termination on cancellation/deadline, bounded protocol data, pinned parser/disassembler packages, and portable worker/license packaging.
- Fixed stale asynchronous selections, version changes during recovery, edits during draft verification, address carryover between binaries, and loss of read-only field context after metadata reloads.
- Recovered the installed BTD6 metadata 39 catalog offline (29,369 types in 118 images), checked known field offsets and method RVAs against prior evidence, and documented protected-value limitations without claiming writable cash/lives controls.
- Verified 711 C# regression tests and 142 Electron tests, then recovered the actual BTD6 catalog and selected type again with the self-contained packaged worker; no game process, adapter, or computer-use automation was used.

## 2026-10-27 — Managed C# / IL recovery and helper authoring

- Added a local managed-assembly recovery path with searchable types and methods, reconstructed C#, IL disassembly, cancellation, and selected-document export.
- Connected recovered types to existing helper discovery, compilation, and saved starter generation without executing recovered game code.
- Added assembly-hash and unique-module checks before binding recovered types to the selected game's helper workflow.
- Kept recovered code separate from verified original debugger source and made native/IL2CPP limitations explicit.
- Fixed stale recovery results after searches, selection changes, cancellation, and assembly switches; unfinished control drafts remain intact while browsing.
- Rechecked recovered module identity after draft resolution and before saving a generated helper, and deferred broad helper compilation when opening explicit discovery.
- Bundled the pinned ILSpy decompiler engine with its license, package provenance, and portable runtime dependency.
- Verified 642 C# regression tests and 142 Electron tests, including 37 new recovery/backend, helper-integration, and UI cases; built the portable Maker and Launcher without accessing a live game.

## 2026-10-27 — Bloons TD 6 trainer testing

- Added a command-line trainer builder that uses the real visual composer, script compiler, library, package import/export, publication, and LauncherHost activation paths without desktop automation.
- Added an explicit read-only builder mode and verified a generated BTD6 inspection control against the running game: 1,155 cash, 200 lives, and 25 shield.
- Added read-only, bounded IL2CPP runtime diagnostics to distinguish active match fields from protected-value decoys and starting-health snapshots.
- Fixed Unity IL2CPP build fingerprints to include UnityPlayer.dll and GameAssembly.dll while preserving ordinary native and managed legacy fingerprints.
- Fixed Boolean and numeric-choice default normalization in Maker and Launcher, retaining exact 64-bit choice values and their saved option strings.
- Fixed Launcher slider initialization so defaults above 100 are applied after the configured range instead of being prematurely clamped.
- Added typed BTD6 adapter control generation, immutable asset packaging, and isolated builder/loader regression checks.
- Prepared native BTD6 adapter/loader source and passed local compile/fixture checks; stopped live adapter work at the user's request before loading or changing the game, and excluded these unverified runtime assets from the delivered read-only trainer.
- Verified 605 C# regression tests, 142 Electron tests, 51 builder assertions, and 47 loader validation assertions; the loader checks used no game process.

## 2026-10-27 — Visual builder, collection access, and adapters

- Added a visual action composer with typed inputs/results, conditions, bounded repeats, delays, reporting, adapter commands, and separate On/Off actions.
- Added reusable action templates, step/control duplication and ordering, generated C# previews, and recovery of unfinished visual drafts.
- Added consistent input forms in Maker, Launcher, and the overlay, with exact 64-bit input transport and saved defaults for hotkeys.
- Added configurable script deadlines and refresh intervals, and removed irrelevant address/slider validation from script editing.
- Added live array/List entity browsing, explicit key/slot selection, and fresh typed resolution through garbage collection and collection changes.
- Added an adapter workspace with source editing, command definitions, compiler diagnostics, cancellation, and CoreCLR/native/Unity IL2CPP starter paths.
- Added command/argument/result forms, a source tree, paged adapter browsing, and explicit sample build, launch, test, and stop actions.
- Added bounded managed-field repeats with fresh resolution for every operation and disposable-worker tests for generated On/Off, cancellation, and deadlines.
- Added process-bound adapter command brokering, build/module verification, game-thread dispatch, deadlines, and no automatic replay of uncertain actions.
- Added version 2 authoring persistence and portable adapter assets with hash checks, immutable publications, and inactive imports while retaining version 1 readers.
- Added regression coverage for composed actions, input precision and validation, collection mutations, adapter execution, storage, packaging, and user-interface behavior.
- Fixed stale selections after editing composer inputs/steps or adapter forms, incomplete-manifest recovery, native reply shutdown races, and cancellation cleanup of sample/compiler processes.
- Verified 582 C# regression tests and 139 Electron tests, built and ran disposable .NET/native adapters, and produced the expanded portable Maker/Launcher package.
- Kept actual Unity IL2CPP runtime verification pending a licensed Unity Editor with Windows IL2CPP support.

## 2026-10-25

- Added the full-size charcoal launcher with a two-column icon library, custom names/icons, process detection, and separate launch/attach actions.
- Added local versioned profiles, atomic saves with backups, build fingerprints, and malformed-file preservation.
- Added actual x86/x64 memory scanning, refinement, paging, cancellation, writes, freezes, watches, address recipes, sliders, and hotkeys.
- Added isolated C# scripts with diagnostics, brokered memory access, execution deadlines, stop/recovery, and worker cleanup.
- Added source debugging through architecture-matched CLR workers, Windows/Portable/embedded symbols, checksum validation, breakpoints, stepping, stack/locals/member watches, exceptions, and clean detach.
- Added method inspection and metadata-token breakpoints when original source is unavailable.
- Added Mono debugging and reversible, version-specific UnityDoorstop preparation with component notices and conflict checks.
- Verified the installed Barotrauma debugger path and sixteen CLR runtime/architecture/launch-mode combinations.
- Fixed stale-session scan writes, worker replacement events, debugger pause barriers, script foreground-thread cleanup, profile validation, AnyCPU detection, dark-theme inheritance, nested tabs, and shutdown re-entry.
- Added deterministic integration fixtures, profile/session tests, reproducible test commands, portable publishing, and third-party notices.

## 2026-10-26 — Separate trainer launcher

- Added a dedicated Electron Trainer Launcher using the reference's dark three-column icon grid, responsive sizing, search, and running-game filter.
- Renamed the authoring application to Trainer Maker and changed its library to Projects, keeping scanning, scripting, and debugging in the maker.
- Added explicit publication snapshots with copied custom icons, published control validation, updates, removal, and preserved authoring projects.
- Connected the launcher to real saved trainer controls through an isolated C# host, including manual attachment, duplicate-process selection, sliders, freezes, watches, scripts, and hotkeys.
- Added process ownership across Maker and Launcher, exact process-start identity transport, and a detach-first Edit in Maker handoff.
- Added separate application entry points, Electron packaging and dependency notices, and publication/runtime/IPC regression coverage.
- Fixed stale controls after republishing, surfaced asynchronous script failures, and released global hotkeys when the host detaches automatically.
- Verified 41 C# tests and 16 Electron UI/IPC tests; repeated all 9 launcher integration tests against the actual portable host and workers.
- Verified the packaged launcher opens the separate Maker app, and fitted six cards within the default window without adding preview trainers to the user's library.

## 2026-10-26 — Minimal loader menu

- Reduced the launcher landing window to game icons and names, removing search, filters, headings, counts, running badges, introductory labels, and footer text.
- Replaced the blue-black palette with dark-grey panels, neutral borders, compact icon-only window controls, and restrained hover states.
- Preserved selected-game trainer actions, keyboard navigation, error feedback, and the separate Maker app.
- Verified all 16 existing launcher tests after removing obsolete interface hooks.

## 2026-10-26 — Blank game grid fix

- Fixed the empty launcher by including saved Maker games before their trainers are published, including the existing Barotrauma project.
- Kept unpublished games launchable and linked to Maker while withholding draft controls and attachment until publication.
- Preserved published snapshots as the active trainer and kept saved game cards visible when a trainer is unpublished.
- Added regression coverage for the saved-game and publication transition workflows.

## 2026-10-26 — Safer authoring and workflow improvements

- Fixed control editors retaining another project's identity and guarded delayed activations against project/process changes.
- Added Save/Discard/Cancel transitions and per-project recovery drafts that preserve incomplete controls and scripts through failed saves and abrupt exits.
- Fixed asynchronous draft races, retry after autosave failure, stale drafts after reverting, and edits made during a save.
- Added single-instance Maker handoff, conflict detection with cross-process library locking, atomic unique temporary writes, and immutable icon versions.
- Added validated backup restoration that preserves the displaced library and captures the intended backup before unsaved changes are resolved.
- Fixed no-op library saves replacing useful backups and reload ordering that could weaken stale-writer detection.
- Added project duplication, archiving/restoration, and validated ZIP trainer-package import/export with new identities and inactive imported controls.
- Added module/address scan filters, configurable result limits, and explicit guidance for capped scans.
- Added publication readiness and per-control validation reports, saved-versus-published comparisons, and changed-build publication protection.
- Added readable C# highlighting, trainer-API completion, snippets, and clickable compiler diagnostics.
- Added per-project breakpoint/watch/exception persistence, debugger shortcuts, and stale-inspection guards.
- Fixed exception settings not being reapplied on debugger attachment and development builds loading stale packaged workers.
- Added in-app launcher reconnection with host cleanup, cleared hotkeys, stale-response protection, and explicit reattachment without replaying mutations.
- Added regression coverage for editor data loss, storage conflicts, backup/icon recovery, package validation, publication changes, archive visibility, real debugger reattachment, scoped scans, and launcher recovery.
- Fixed late typing during asynchronous shutdown by keeping editors disabled until worker cleanup finishes.
- Fixed Release memory workers selecting stale Debug script workers; source worker selection now matches configuration and runtime layout while preserving bundled-worker precedence.
- Verified the final build with zero warnings/errors, 150 C# tests, 29 Electron tests, 17 synthetic Mono checks, and all 16 packaged debugger configurations; repeated all 18 launcher integration tests against the refreshed portable host and workers.

## 2026-10-26 — Barotrauma basic trainer

- Added and published four memory-based single-player controls in Maker: inspect character status, god mode ON/OFF, and restore oxygen.
- Assigned Ctrl+Shift+F1/F2/F3 to god mode ON, god mode OFF, and oxygen restoration respectively.
- Added a verified-build helper that resolves the current managed character on each activation and writes through the existing trainer broker.
- Added process identity, multiplayer, field-layout, heap-state, bounded-pause, and read-back guards; console commands and cheat flags are never written.
- Verified 28 synthetic checks and execution inside the packaged worker, including cleanup after errors and worker termination.
- Tested all four controls in the live paused campaign; all three cheat flags stayed false, with god mode restored to OFF and oxygen at 100%.
- Validated all four saved scripts, published the trainer, and confirmed the four controls and hotkeys appear in Launcher.
- Verified independent Launcher attachment and successful script completion, exercised the ON/OFF hotkeys, and retained exact published sources and verification records.
- Documented that Launcher currently hides script output and its one-shot `off` label does not indicate the character's god-mode state.

## 2026-10-26 — Visible script results and verified trainer state

- Added a visible Launcher results panel for script logs, console output, completion, errors, control names, and timestamps, with bounded history and copy/clear actions.
- Replaced script `off` labels with execution states and added a separate last-checked game-state display.
- Added `ReportState` to the script API and Maker completion/snippets; updated all four Barotrauma scripts to report actual god-mode and oxygen read-back values for the controlled character.
- Added run identities and attachment revisions so delayed output, old callbacks, and stale status polls cannot overwrite a new result or appear under another trainer.
- Preserved partial console output at completion and handled failing cancellation callbacks without leaving scripts stuck as running.
- Corrected detach messaging to explain that stopping scripts does not reverse prior one-shot memory changes.
- Verified 165 C# tests and 42 Electron tests, including output replay, partial-write failures, stale callbacks/polls, read-back state, and cancellation cleanup.
- Rebuilt the portable apps, repeated all 30 Launcher tests against their packaged workers, compiled all four Barotrauma scripts without diagnostics, and republished the updated trainer in Maker.

## 2026-10-26 — Barotrauma money and visibility modules

- Added Add 10,000 marks to the single-player campaign bank, with an editable amount and overflow/balance limits.
- Added see-through-walls and explicit Translucent visibility controls, plus a money/visibility inspection action.
- Added read-back results and Launcher observations for campaign balance and runtime line-of-sight mode.
- Resolved campaign wallets and light managers on each activation; character and world controls now resolve their objects independently.
- Verified installed-build metadata/IL, kept broker writes inside the bounded pause, and checked all three cheat flags before and after changes.
- Passed 72 synthetic checks, including object replacement/compacting GC, invalid or missing values, rejected writes, limits, unchanged lighting/flags, and native pause cleanup.
- Compiled all eight scripts through the packaged workers with zero diagnostics; installed the tested helper and republished all eight controls through Maker.
- Documented money display refresh, runtime visibility reset on level loads, and how to customize the script amount. Live campaign verification of the new controls is pending.

## 2026-10-26 — C# module authoring and autocomplete

- Replaced the seven-name suggestion list with Roslyn semantic completion for trainer APIs, C# types, local variables, members, enums, address recipes, and referenced helper DLLs.
- Added automatic suggestions while typing and after a dot, Ctrl+Space activation, parameter signatures, and trainer API descriptions; Tab/Enter or double-click accepts a suggestion.
- Kept punctuation from silently accepting a suggestion, refreshed lists after deleting a prefix, and cancelled stale requests after edits, caret movement, navigation, or shutdown.
- Added C# indentation, a starter module snippet, and an in-app Module guide explaining compile, attach, run, save, publish, logs, and helper references.
- Added regression coverage for scoped symbols, exact replacement spans, API signature parity, comments and strings, cancellation, missing references, and proof that completion executes neither scripts nor referenced DLL initializers.
- Verified the installed portable editor with the real Barotrauma helper, automatic dot completion, mouse and keyboard acceptance, and the module guide; restored temporary test edits without changing saved controls.
- Passed all 148 Maker tests, including 36 autocomplete cases; published the updated portable Maker with zero warnings/errors and refreshed its distribution archive.

## 2026-10-26 — Local helper builder and pointer discovery

- Added a Helper builder that saves named numeric recipes and generates typed Read, Set, Add, Toggle, Freeze, and InspectAll methods without AI or an installed SDK.
- Added editable names, types, bounds, module/pointer/pattern recipes, imported numeric controls, read-only checks, script previews, and creation of new script drafts.
- Added the brokered Api interface and generated scripts that embed their helper class for Launcher publication and trainer-package export.
- Added optional versioned DLL exports with C# source, XML documentation, definition JSON, and example scripts.
- Added numeric limits, overflow and finite-value checks, same-address write verification, cancellation, bounded result identifiers, and actual game-value reporting.
- Added read-only x86/x64 pointer discovery with module roots, depth/offset/byte/time limits, cancellation, saved candidates, and rescans against a new address after restarting.
- Prevented old windows from cancelling replacement pointer searches and invalidated results when the requested target changes.
- Preserved helper definitions and pointer candidates through profile saves, publication, duplication, and package import/export; regenerated editable identities and normalized imported module paths.
- Added a separate portable-output option so updates can be built while an existing Maker window retains unsaved edits.
- Documented the limits of pointer discovery, managed heap movement, sequential position writes, generated script snapshots, and freeze deadlines.
- Kept control editing locked across helper module lookup and pointer-path final validation, preventing delayed results from replacing newer control drafts.
- Added one-button Create helper on project and workshop screens: collect known values, generate and compile a DLL and portable starter, save both, and open the starter with autocomplete ready.
- Automatically import and deduplicate reusable numeric controls and saved helper values, preserve existing helper edits, convert matching module addresses, and explain skipped scripts or session-only values.
- Added generic numeric Read/Set methods and a readiness-only starter when no game values have been mapped; helper creation performs no game actions.
- Preserved the automatic helper identity across saves, publication, duplication, and package imports; previous script modules remain intact when creating another starter.
- Moved manual configuration under Edit helper and applied the app's dark theme to both new dialogs for readable labels and status text.

## 2026-10-26 — Automatic helper naming and game-update checks

- Renamed the action to Auto-create helper DLL and added automatic names from control labels, deterministic names for unknown values, and preservation of saved names, bounds, and identities.
- Added read-only signature discovery around known module values and pointer roots, with mutable bytes wildcarded, portable module names, uniqueness checks, and bounded preparation time.
- Added pattern-rooted pointer chains and signed relative32 roots so compatible recipes can follow relocated data and changing object addresses.
- Added exact-source and recipe manifests to generated actions; Maker and Launcher can revalidate eligible actions after game updates without rebuilding or republishing the trainer.
- Kept custom scripts and fixed-layout actions gated separately, invalidated eligibility after source or recipe edits, and preserved stop/disable actions.
- Added per-value preparation details, a saved Compatibility.txt report, update eligibility in readiness and Launcher, and preservation through export/import and duplication.
- Rejected missing, ambiguous, incomplete, malformed, or stale-session signature results without falling back to obsolete offsets.
- Documented that automatic names use known evidence and signatures cannot guarantee compatibility with every future field-layout or game-mechanics change.
- Verified 279 Maker tests, 54 trainer-engine tests, 46 Launcher tests, and 45 JavaScript tests, including relocation, missing/duplicate signatures, incomplete scans, changed-build activation, edited-source rejection, and package roundtrips.

## 2026-10-26 — Source-free managed game APIs

- Added Discover game API and automatic discovery when no values have been mapped, reading compiled assembly metadata without source, PDB files, assembly loading, or game-code execution.
- Added searchable catalogs of types, fields, properties, and methods, automatic names, live read-only field checks, and targeted path discovery for deeper game systems.
- Added broad DLL generation covering thousands of reachable values in multiple helper classes, with an index, source, and examples; selected values become self-contained trainer actions for publication and sharing.
- Added named routes from static roots through references, structs, inheritance, and guarded derived types, preserving Boolean, enum, and readonly information.
- Added atomic managed Read, Set, Add, and Toggle operations that resolve current CLR field locations each time and verify their actual types and resulting values without exporting managed addresses.
- Added bounded native pauses, watchdog cleanup, cancellation and session checks, write barriers, numeric bounds, and exact integer overflow checks; managed Freeze and unsupported field shapes are rejected.
- Extended persistence, import/export, duplication, and game-update checks to managed recipes while preserving existing numeric manifests and requiring generated source and recipe hashes to remain intact.
- Added whole-game catalog verification against the installed Barotrauma assemblies: 22 assemblies, 15,228 types, and 77,373 fields; compiled 5,000 reachable values into 661 helper classes and discovered campaign bank and character wallet paths.
- Added fixtures for moving objects, compacting GC, inherited and derived fields, readonly storage, worker termination, and .NET 8 Barotrauma-shaped paths; no installed game state was changed during these checks.
- Fixed discovery dialog close/create behavior, added the managed broker API to C# completion, updated helper guidance, and included the managed-inspection dependency licenses.
- Documented discovery limits, supported 64-bit CLR/CoreCLR games, unsupported Mono/IL2CPP runtimes and method/property invocation, and why future renamed fields or changed gameplay rules may still require trainer updates.
- Verified 302 Maker tests, 61 trainer-engine tests, 62 Launcher tests, and 45 JavaScript tests, including generated managed actions through the changed-build Launcher, object replacement/GC, missing-root rejection, and portable recipe roundtrips; the Release solution builds with zero warnings or errors.

## 2026-10-26 — Guided helper discovery

- Added gameplay goal buttons and natural search terms for health, money, stamina, ammunition, movement, oxygen, visibility, and experience.
- Added ranked field suggestions with plain explanations of name evidence, current-value candidates, related switches, limits, multipliers, templates, and display values; suggestions do not automatically select or change game values.
- Made goal buttons explore relevant types automatically so useful fields omitted by the initial catalog can still be found, with explicit bounded expansion and preservation of checked values.
- Added read/compare observations for checking whether a candidate follows an in-game change; invalid reads, changed recipes, and different attachments cannot reuse an old baseline.
- Strengthened discovery reads to check the returned attachment identity and worker before displaying their results.
- Added automatic game-based helper names and guidance that importing a field adds access methods rather than enabling an action.
- Added a checked-values review view and moved ranking off the UI thread with debounced searches and stale-result protection.
- Documented Barotrauma vitality, GodMode, and Unkillable candidates and common misleading health matches, including multipliers, timers, UI values, and other-character references.
- Verified 353 Maker tests and the fresh installed Barotrauma catalog: direct controlled vitality, Unkillable, and GodMode rank first through third for Health; Money finds both the character wallet and campaign bank. Rendered the dialog with test data to check layout and read comparison display.

## 2026-10-26 — Barotrauma Extended and script toggles

- Added a 24-control Barotrauma trainer with God mode, Unkillable, visibility, healing, oxygen, stun clearing, campaign money, ammunition refills, inventory repair, and ammunition/supply spawning.
- Added a searchable picker for the game's loaded item names, identifiers, and categories, bounded quantities, and explicit spawn submission through the game's normal item queue.
- Added separate On and Off scripts for genuine script toggles in Maker and Launcher, completion-based last-applied state, explicit Apply Off, and unknown state after failure or detachment.
- Fixed premature toggle checkmarks, editor-tab races during validation, stale numeric worker events overwriting script-toggle state, and missing completion/diagnostic support in the Off editor.
- Added both-script validation, publication hashes, import/export preservation, changed-build guards, and runtime rejection of script toggles sent as numeric controls.
- Added a .NET 8 startup bridge and authenticated client that use the installed game's compiled API on its main thread, with single-player, ownership, request-identity, expiry, count, and value guards.
- Added a child-process-only helper launcher without patching game files or changing global environment settings; restricted the bridge to the verified Barotrauma build and preserved console/achievement cheat flags.
- Added portable helper packaging and an installer that compiles every action before saving and publishing, backs up existing files, retains custom controls and separate drafts, and binds helper paths for each computer.
- Kept installation backups outside the shared portable folder and made Steam game discovery tolerate disconnected library drives.
- Fixed ammo-container filtering to exclude loose rounds carrying the same ammunition tag, and restored stored oxygen correctly while God mode or Unkillable masks the displayed value.
- Verified a Release solution build with zero warnings/errors, 360 Maker tests, 72 Launcher tests, 61 trainer-engine tests, 49 JavaScript tests, and 162 extension fixture checks; all 27 generated script sources compile.
- Verified the live game's startup hook, actual pipe-server identity, main-thread inspection, and catalog of 1,283 items without sending mutation actions. Live campaign changes remain unverified; documented queue, partial-failure, ammo-container, and future game-update limits.
- Installed and published all 24 controls using the final portable helper paths, preserving the separate empty authoring draft and backing up the prior eight-control publication.
- Repeated all 72 Launcher tests against the portable host and workers, then ran the installed inspection script through the packaged worker against the live game and received 12 observations before clean detach.

## 2026-10-26 — Minimal visual refresh

- Unified Maker and Launcher with a charcoal palette, softer borders, restrained blue accents, and clearer typography.
- Simplified Maker navigation and project pages, grouped secondary project actions under More project tools, and made entire project cards clickable.
- Added consistent dark inputs, dropdowns, checkboxes, toggles, tabs, tables, scrollbars, and keyboard focus states across Maker and its dialogs.
- Refined Launcher game cards and consolidated trainer controls into a clean list with subtle separators, readable feedback, and responsive hotkey layouts.
- Improved search empty states, long-name wrapping, status-bar truncation, and accessible card, search, and process-dialog labels.
- Verified all 360 Maker tests and 49 Launcher JavaScript tests, and visually checked the running apps using an isolated library.
- Removed duplicate text-input padding so fields and buttons align at a consistent 36-pixel minimum height.

## 2026-10-26 — Neutral grey palette

- Replaced blue accents and cool-tinted surfaces in both apps with true neutral greys, using brightness for selection, hover, focus, and primary actions.
- Matched dialogs, dropdowns, scrollbars, status panels, autocomplete surfaces, and Launcher startup to the grey palette.
- Styled Maker sliders in grey so native blue hover states no longer interrupt the theme.

## 2026-10-26 — Reviewed Maker and Launcher reliability improvements

- Used separate subagent reviews for Maker, Launcher, and the shared runtime; the main agent checked each selected finding before implementation.
- Fixed Maker executable edits leaving freezes, scripts, or debugging attached to the previous process; target changes now detach before saving and clear stale session views.
- Preserved active attachments for name, icon, and equivalent executable-path edits, and retained the original saved project when an edited profile cannot be saved.
- Fixed delayed Launcher publication refreshes reopening a trainer after Back, replacing a newer selection, or moving focus and showing stale notifications after navigation.
- Made broken worker connections unavailable immediately, completed outstanding requests with errors, rejected subsequent calls, and closed worker input for cleanup.
- Validated complete worker replies before removing pending requests so malformed responses cannot leave callers waiting indefinitely.
- Added regression coverage for live Maker sessions, failed profile saves, Launcher navigation races, and worker protocol failures.
- Verified a solution build with zero warnings/errors, 365 Maker tests, 72 Launcher runtime tests, 69 trainer-engine tests, 56 JavaScript tests, and debugger attach/launch integration checks.
- Built separate Release portable apps in `artifacts/portable-reviewed` and passed all 72 Launcher runtime tests again against their packaged workers; kept the existing Maker session open.

## 2026-10-26 — Launcher notifications, search, overlay, and personal keybinds

- Added animated success, failure, and information notifications with dismiss buttons, bounded stacking, hover/focus timer pauses, accessible announcements, and reduced-motion support.
- Reported script success only after completion and suppressed repeated notifications from replayed status; numeric control and hotkey actions report their actual request results.
- Added game search that greys nonmatches without removing, reordering, or disabling them, plus a Running games toggle that dims games whose processes are not running.
- Added trainer control search by name, control kind, and shortcut, with counts, an empty state, and Ctrl+K focus; searching leaves active controls running.
- Added a compact draggable, resizable overlay using the same attached session, controls, notifications, search, and custom shortcuts as the main Launcher.
- Closed overlays on detach, target/session changes, or connection failure; kept controls attached when only the overlay is closed and provided an Open Launcher action.
- Added personal per-control keybinds with keyboard capture, disable/default actions, duplicate and operating-system conflict checks, atomic persistence, and synchronized main/overlay labels.
- Paused hotkeys during shortcut recording, rejected stale callbacks and status responses, and kept hotkeys paused when saved preferences cannot be read.
- Added regression coverage for overlay IPC restrictions and lifecycle, shortcut persistence/conflicts, notifications, searching, and renderer integration; all 107 JavaScript tests passed.
- Corrected the library toolbar layout, compact overlay icon sizing, and overlay-close cleanup after checking the running Electron app against an isolated test process.
- Built both portable apps in `artifacts/portable-launcher-update`; all 107 JavaScript checks and 72 runtime tests against the packaged workers passed, and the packaged Launcher files match the reviewed sources.

## 2026-10-26 — Glass overlay refresh

- Widened the overlay from 430 to 580 pixels and increased its default height to 700 pixels, retaining resizing and keeping the initial position inside the display work area.
- Added an Apple-glass inspired appearance with native Windows acrylic blur, a softly rounded inset shell, translucent cards, pill-shaped controls, and subtle edge highlights.
- Restyled overlay search, shortcuts, script results, dialogs, and notifications together, with readable contrast and a reduced-transparency preference.
- Preserved a solid fallback on systems without native acrylic support and added OS compatibility coverage; all 108 Launcher JavaScript tests passed.
- Visually checked the live overlay and shortcut dialog against an isolated test process, rebuilt the portable Launcher, and verified its bundled files match the reviewed source.

## 2026-10-26 — Overlay shortcut and animated visibility

- Added a global Ctrl+Shift+Space shortcut to show or hide the overlay while a trainer is attached.
- Added shortcut customization in Launcher and the overlay header, including persistence, disable/default actions, and checks for conflicts with controls or other apps.
- Added a smooth fade, slight slide, and scale transition with native window fading and reduced-motion support.
- Preserved the overlay's position, size, search, and controls when hidden; kept detach and close cleanup separate from visibility.
- Prevented stale animations, rapid toggle requests, and hidden shortcut editors from reopening a detached overlay or leaving shortcuts suspended.
- Added persistence, rendering, conflict, and animation lifecycle coverage; all 137 Launcher JavaScript tests passed.
- Fixed a hide-during-save edge case so failed shortcut saves cannot expose a recorder after global shortcuts resume.
- Verified default and custom shortcuts in the running app, confirmed search survives hiding, and rebuilt the portable Launcher with the tested files.

## 2026-10-27 — External BTD6 cash/lives trainer and guarded memory transactions

- Added separate external Inspect, Add cash, Set cash, and Set lives controls for the recovered BTD6 build, with whole-unit inputs, fresh match/key resolution, and protected-value consistency checks.
- Added bounded brokered byte reads and compare-checked data transactions with native thread quiescence guards, session/run authorization, readback, verified rollback reporting, and no automatic write retries.
- Prevented protected-value writes while game code or possible game return addresses remain on any inspected thread stack; unsupported or incomplete thread inspection rejects the write.
- Added an exact-build specification generator and a package/save/import/publication workflow that preserves existing and custom profiles without using a live adapter or changing game files.
- Added actual-helper synthetic tests, disposable-process transaction tests, and documentation distinguishing offline verification from pending live BTD6 acceptance.
- Strengthened cash selection with canonical runtime classes and dictionary bucket reachability, and rejected every alias between writable values and read-only shield/maximum storage.
- Rejected native fiber state that can retain uninspected stacks, and added a disposable-process test confirming rejection and resumption without writes.
- Distinguished lost/malformed compare-write replies from definite preflight errors, and recorded completed broker outcomes independently of the response pipe without replaying requests.
- Verified a clean solution build, 733 C# regression tests (including the separately enabled BTD6 installed-file check), 142 Electron tests, 219 external-builder/helper fixture assertions, and 76 additional Launcher tests against the portable workers.
- Published the four-control external profile to the normal library, preserved all three pre-existing profiles, and bundled its source and project-only trainer package in `artifacts/btd6-external-build`; live BTD6 gameplay acceptance remains pending.

## 2026-10-27 — BTD6 pointer validation and overlay options

- Fixed all external BTD6 controls rejecting packed IL2CPP type-name and namespace strings as misaligned object pointers; object/class alignment checks remain enforced.
- Added unaligned string fixtures, negative player-key coverage, and source-only generated trainer repair that retains control IDs, inputs, keybindings, backups, and custom-edit protections.
- Verified the corrected inspection against the running BTD6 match using read-only process access and the actual Launcher activation path.
- Added persistent Glass and Solid overlay styles in Launcher and the overlay; Solid uses opaque surfaces and disables native acrylic and CSS blur.
- Added Lock to game window with process/session identity checks, DPI-aware client coordinates, movement/resize tracking, screen clamping, and cleanup on detach or exit.
- Prevented dragging, resizing, and maximizing a locked overlay; hid it when the game is minimized or another application is active and restored it without stealing focus.
- Replaced overbroad BTD6 write exclusions with recovered protected-value/RNG method ranges, including native inlined RNG forms, and required exact loaded-code SHA-256 checks before the native thread/stack and memory guards.
- Verified all four controls against the paused single-player BTD6 match through LauncherHost without an adapter or computer use: added 100 cash while preserving its fraction, set cash to 41,000, set lives from 100 to 101, and restored lives to 100; fresh inspections confirmed shield 25 and maximum lives 5,000 unchanged.
- Passed all 749 C# regression tests with the installed-file recovery fixture enabled, 167 Electron tests, 238 external-helper/builder assertions, and 84 additional Launcher tests against the packaged workers.
- Published the repaired profile under its existing identity, enabled the saved game-window lock preference, and built `artifacts/btd6-fixed-overlay-build`; the packaged Launcher worker independently inspected cash 41,000, lives 100, and shield 25.

## 2026-10-27 — Window locking fixes and expanded overlay styles

- Fixed locking to follow a newly active game window instead of remaining anchored to an old startup window, and recover when the previous client bounds become unavailable.
- Kept the game overlay visible while using the game's owned dialogs, while preserving process/session checks and hiding for unrelated applications.
- Made window tracking more responsive and restored the panel's chosen size fully on screen when unlocking after a small game window temporarily shrank it.
- Replaced the Glass/Solid buttons with one keyboard-accessible Overlay style dropdown in Launcher and the pop-out trainer.
- Added Midnight, Forest, Terminal, and Compact styles alongside Glass and Solid, with matching native backgrounds, persisted preferences, and synchronized selection between windows.
- Preserved active controls and search during style changes; Compact uses denser controls, and Terminal uses square shapes and monospace text.
- Passed 172 Electron tests and 88 launcher backend tests, including native hidden-window tracking regressions; visually checked all six styles in real Electron at 580×700 and 440×700 with no horizontal overflow.
- Rebuilt the launcher and its runtime in `artifacts/btd6-fixed-overlay-build/launcher`; verification used isolated fixtures without attaching to a live game.

## 2026-10-27 — Combined Trainer Maker and Launcher release

- Built the current Trainer Maker and Electron Trainer Launcher together in `artifacts/trainer-launcher-release-20261027`, including self-contained runtimes, memory/script/recovery workers, both debugger architectures, adapter references, and bundled trainer resources.
- Updated the README's latest-build location to the new combined release.
- Passed 547 Maker tests, 94 Launcher backend tests using the packaged host/workers, and all 173 Electron tests; the optional installed-game recovery test was skipped.
- Verified packaged executable architectures, recovery dependencies, and matching shared DLLs between Maker and Launcher.
- Packaged both apps in `artifacts/TrainerStudio-win-x64-20261027.zip` with a SHA-256 checksum file.

## 2026-10-28 — Final portable release verification

- Published the updated Maker with 244 passing Electron tests and a passing isolated delivered-EXE smoke test.
- Verified retained runtime and bootstrap PDB identities plus matching saved source checksums.
- Verified the generated player library, bundled script execution, overlay rendering, and overlay hide shortcut against an owned fixture.

## Clean Windows VM verification

- Verified the generated trainer EXE on a fresh, offline Windows 11 Enterprise Evaluation x64 VM with no installed modern .NET runtime/SDK or Trainer Maker. Normal desktop launch opened the Electron player and its real LauncherHost child using CoreCLR from the bundled cache.
- Verified an otherwise empty delivery folder needed only the EXE, selected one project and two files, excluded the unchecked asset, and matched SHA-256 hashes for all 1,198 recorded extracted files. Warm verification reused the extracted cache.
- Recorded VM timings of 147.69 seconds for cold extraction/verification, 0.69 seconds for warm verification, and 14.11 seconds for the player window and backend after cache creation; these measurements are not performance guarantees.
- Added a repeatable Windows PowerShell 5.1 guest verification harness and fixed long-path and JSON array comparison handling. Retained earlier timeout/diagnostic attempts and checked unchanged extraction hashes/timestamps before resuming the successful audit.
- Saved standalone launch evidence and the tested EXE hash in the implementation handoff. No product binary or runtime code changes were required for this verification.
- Passed exact-build attachment and six bundled `#load`/`AssetPath` script actions against an owned fixture inside the same VM as a standard user, using runtime files from the EXE cache without installing .NET. The repeated-action median was 9.98 milliseconds; fixture directory preparation was a separate elevated setup step.

## 2026-10-29 — Review and repair

- Fixed delayed project draft recovery replacing a newer open control, including navigation away from and back to the same project.
- Fixed Electron library restoration bypassing unsaved-edit handling. Backup bytes are captured before the Save/Discard/Keep editing prompt, so saving cannot change the selected recovery version; successful restoration preserves the displaced current library, resets the editor, and rejects expired or reused capture tokens. Failed or cancelled restoration keeps the editor intact.
- Fixed nested `#load` and `#r` references choosing a same-named catalog-root file before a sibling. Root fallback, original absolute aliases, and immutable `trainer-helper:` references remain available after relocation.
- Fixed build validation silently replacing an unchecked nested dependency with a same-named root file. The build now asks for the intended dependency to be selected.
- Fixed helper runtime updates failing when an obsolete binding catalog was already missing. Updated bindings can be installed, reinstalled, and removed normally.
- Added editor race, backup restoration, relocated source/DLL resolution, and helper setup regression coverage.
- Passed the complete regression script: 105 trainer, 659 app, 95 Launcher backend, 16 recovery, 13 helper runtime, and 253 Electron tests, plus the synthetic Mono/Barotrauma checks and all 16 debugger configurations. Five optional installed-game checks were skipped.
- Rebuilt the final solution in Release with zero warnings or errors, then passed 67 focused project-file, portable-build, package, helper-asset, and compilation-cache tests after the dependency-selection follow-up.
- Published the combined Maker/Launcher build to `artifacts/review-fixed-20261029` and updated the README's latest-build path. Seven tests passed against its delivered MakerHost, including captured-backup restoration and helper generation/cancellation/recovery.
- Passed the delivered single-EXE smoke test: selected games/files only, unavailable original sources and builder catalog, cold extraction, warm cache reuse, 20 bundled script actions against an owned fixture, and matching bootstrap symbols. Build/test logs are in `artifacts/review-20261029`.

## 2026-10-29 — Charcoal Electron project library and release audit

- Restored a project-first Electron Maker home inspired by the classic 28 October release: black and grey surfaces, a compact workspace sidebar, two-column project cards, saved game icons, search, running indicators, and an archive filter.
- Applied the neutral palette to the workshop, Monaco editor, dialogs, tool panels, and native window background while retaining all current authoring and debugging tools.
- Preserved unfinished controls when returning to Projects, retained explicit project handoffs, and kept Save/Discard/Keep editing protection when changing projects.
- Added bounded, trusted project-icon loading and retry handling; running-status refresh ignores unrelated process changes and preserves keyboard focus.
- Audited seven full releases using extracted Electron files, matching PDB source checksums, backend member inventories, and portable-template hashes. Found no unexplained missing feature or fix within that scope; documented the intentional first-use Unity library download requirement and audit limits in RELEASE-AUDIT.md.
- Standardized publishing and portable smoke checks on artifacts/current, retained legacy development resource lookup, and kept the older release folders as historical snapshots.
- Passed all 263 Electron tests and 64 focused C# project-file/portable-build tests, then published the combined apps to artifacts/current.
- Verified all 27 packaged first-party Electron files against source, both portable-template hashes, all seven worker variants, and 23 product/provider DLLs inside the player template.
- Passed the delivered EXE smoke test with isolated data, selected-file exclusions, unavailable original sources, cold/warm extraction, 20 attached fixture script actions, and retained bootstrap symbols.
- Stopped Computer Use when Escape was pressed; inspection of the reference layout was complete, but visual verification of the new interface remains incomplete.
- Extended the history audit to all 20 older app/prototype builds. Earlier game-helper script fixes remain present; old machine-specific BTD6 trainer exports and the prototype Builder CLI are distribution differences with retained generation source.
- Disabled inherited colored Monaco tokens and neutralized editor diagnostics/links; the final 17 Maker shell tests passed after this palette follow-up, and the repackaged Electron files again matched all 27 source files.

## 2026-10-29 — Maker navigation cleanup

- Removed duplicate Project tools, Switch project, archived-project dialog, and creation shortcuts. Projects now contains the single New project, import, reload, and Show archived entry points; running-process selection remains in New project.
- Grouped the sidebar into Create, Inspect, Package, and Advanced, with specialist tools collapsed initially and the active destination correctly identified.
- Kept game launch and attachment in the project header, moved automatic helper creation and its inspector into the workshop, and consolidated publishing/build acceptance in Project overview.
- Removed repeated Project files/Build trainer EXE navigation and helper-card actions; collapsed saved-control testing and hid script execution buttons for memory controls.
- Renamed manual helper authoring to Custom helper recipes and standardized Trainer workshop wording to distinguish these workflows.
- Preserved unfinished drafts, publication confirmation, independent helper inspection, and access to all 12 tools; verified grouped navigation and publishing protections with regression coverage.
- Passed all 272 Electron tests and a final 33-test shell/helper check after relocating the inspector. Repackaged the interface in artifacts/current, verified all 27 first-party packaged files against source, retained the previous archive, and visually checked the delivered library, overview, and workshop.

## 2026-10-29 — Workflow review and asynchronous action fixes

- Protected generated control handoffs from changed projects and newer editor drafts. Composer, helper, scanner, discovery, and recovery actions now wait for Save/Discard/Keep editing and handle cancellation or errors before reporting success.
- Compiled generated actions with their project's file context, checked both toggle scripts, retained composer edits made during generation, and corrected success messages when compilation fails without diagnostics.
- Scoped workshop F5/Ctrl+S shortcuts to the visible workshop and respected handled keys, repeated keys, and open dialogs. Continuing in the debugger no longer runs a hidden trainer script.
- Required the unsaved-edit decision before duplicating or exporting a project, cancelled stale project actions after dialogs, and preserved current debugger settings when saving the project overview.
- Kept portable-build controls unavailable until saved selections load, allowed retries after preparation errors, waited for project-file imports and inclusion changes, and retained each import's original project ownership.
- Kept scanner readbacks tied to the address actually written, preserved newer selections, rejected follow-up work after attachment changes, and retained correct pagination and debugger-button availability after asynchronous requests finish.
- Cancelled stale Launcher attachment continuations and dismissed invalid process pickers after connection loss or library changes so Reconnect remains usable.
- Added regression coverage and separated the portable backend integration test from the isolated UI suite. The final combined run passed 289 isolated Node/JSDOM tests without starting the app, hosts, or games.
- Refreshed the packaged interface in `artifacts/current` and its portable-player template without launching either. Verified all 232 main-archive files, 18 player-archive files, and 1,516 portable ZIP entries; retained previous archives and verification records in `artifacts/workflow-review-20261029-224356`.
- No computer use was used. An earlier test-filter mistake briefly started MakerHost with isolated temporary data; teardown closed it and a process check confirmed it exited. No Electron/WPF window or game was launched; live UI verification was not performed.

## 2026-10-29 — Second workflow review with process launches blocked

- Made Maker's attachment process picker cancellable while the operation is busy, dismissed it on backend disconnection, cleared obsolete observations, and prevented delayed status replies from restoring a lost attachment.
- Kept open editor work intact when a library reload fails. New-project creation now prevents duplicate submissions and closing during a pending save, retains failed forms for retry, and ignores executable selections from abandoned dialogs.
- Preserved unfinished adapter command JSON through tab changes and local draft recovery, included it in unsaved-work checks, and explained when JSON must be applied before saving or building.
- Protected Else branches when changing an If step to Repeat and retained newer composer/adapter edits when delayed template or starter requests finish. Opening another recovery assembly clears its predecessor's selected metadata token.
- Serialized file changes per project, merged only the affected file from save/import replies, and ignored delayed file-list responses that could undo newer file choices, controls, or project settings.
- Shared pending build-setting saves across reopened views, stopped abandoned import/output/export/backup flows, and kept new builds unavailable until the previous cancellation request finishes. Late build progress no longer replaces completed results.
- Closed obsolete Launcher shortcut dialogs after disconnection or republishing and prevented delayed shortcut-pause replies from reopening or replacing a newer editor.
- Added and documented `npm run test:isolated`: an explicit UI/unit test list, single-process test execution, and a preload guard rejecting every Node subprocess API, including ESM imports. All 318 guarded checks passed with zero failures or skipped tests; no app, backend host, or game was started during this pass.
- Refreshed `artifacts/current` and its portable-player template using file-only packaging. Verified 232 main-archive files, 18 player-archive files, all 1,516 portable ZIP entries, and final manifest hashes. Previous archives and the test transcript are retained in `artifacts/workflow-review-pass2-20261029`; live UI verification was not performed.


## 2026-10-30 — Updated ElectUI appearance in Maker and Launcher

- Added saved Dark, Light, Vivid, Glass, Porcelain, and Instrument appearance presets to both Electron apps, based on the latest local ElectUI materials; added accessible Appearance pickers in the Maker sidebar and Launcher title bar.
- Updated library tiles, field contours, buttons, switches, sliders and numeric readouts; applied the selected palette to Maker's Monaco editor and to dialogs, tables, logs, and notifications.
- Added configurable visual feedback animations with 0.25–4× speed, an off switch, automatic reduced-motion support, validated local settings, and graceful storage-failure handling.
- Added Pearl glass, Porcelain, and Instrument floating overlays while preserving all existing overlay IDs, settings, attachment state and controls.
- Fixed translucent modal/readout layering, doubled search-field styling, and shared field styles affecting Monaco input/IME surfaces; retained native keyboard and slider input behavior.
- Included shared UI assets in portable trainer packaging and added a staged UI refresh script with backups, source/package hash checks, rollback, and verification that backend/runtime files remain unchanged.
- Passed all 328 isolated Electron tests, including nine new appearance behavior checks and expanded overlay persistence/material coverage; passed JavaScript syntax checks.
- Visually verified all six desktop palettes, all nine overlay styles, actual Monaco editing surfaces, narrow layouts, opaque dialogs/notifications, and saved appearance reloads with isolated Electron fixtures; final rendering reports contain no console errors or horizontal page/modal overflow.
- Refreshed `artifacts/current` Maker/Launcher UI and its portable player template; preserved originals in `artifacts/ui-update-20261030/backup`, verified applied hashes, and confirmed all 1,515 other portable runtime entries and 223 non-UI main archive files are unchanged.

## 2026-10-30 — Player-wide reach after ordinary Terraria startup

- Added automatic runtime loading into an already-running, verified Terraria process on first helper method or persistent-hook use; Steam startup and later attachment no longer require a startup DLL or game restart.
- Preserved the helper's immutable provider snapshot and catalog, with hash-verified private staging, process identity checks, x86 CLR checks, and bounded native-loader waits.
- Kept numeric/Boolean field access on the existing direct attached-process path; persistent `After` rules use the game-thread hook and worker lease heartbeat, with Off, pause, detach, and failure cleanup.
- Updated both Maker interfaces and generated helper documentation to explain attach-time loading and label older startup installation as legacy.
- Added native-loader, managed-bootstrap, and snapshot-staging checks; verified the original Terraria `ResetEffects` method keeps reach across repeated updates and player replacement and clears it on Off.
- Added generic static-field overrides after an instance method and refreshed helper generation; global reach now uses `tileRangeX = 5 + amount` and `tileRangeY = 3 + amount`, covering the separate mining and placement checks without editing individual items.
- Resolved AppData package redirection to the actual disk path before late loading, shortened staged catalog filenames for .NET Framework path limits, and added native target-side file/loader diagnostics.
- Verified live Steam Terraria PID 40276 without restarting it: the new helper loaded after startup, 20/100 tile bonuses remained active across samples after script completion, and Off restored 5/3. External field reads can pause between ResetEffects and its postfix, so verification resamples transient intermediate values.
- Passed 715 app tests (8 opt-in skipped), 146 trainer tests plus the additional physical-path staging check, 95 launcher tests, 357 Electron tests, 30 helper-runtime tests, 30 actual Terraria range/hook checks, 56 bootstrap checks, and 13 native loader checks.
- Saved the refreshed global reach Toggle and rebuilt `artifacts/current`, `Downloads/gamebreaker.exe`, and `Downloads/My Trainers.exe`; verified both worker architectures and all attach components inside the portable runtime against the installed files. Preserved the previous app and executable versions before replacement.

## 2026-10-30 — Terraria flight and separate fun controls

- Completed the existing `inf jump` draft as a Toggle that grants and replenishes Cloud air jumps, with matching Off cleanup; preserved its control ID and all eight other existing controls.
- Added separate movement boost, god mode, buff giver, cursor teleport, mining boost, ninja dash, water/lava exploration, health/mana refill, and gold coin controls, with sliders and number boxes declared in their scripts. Cursor teleport uses Ctrl+Shift+F4 and checks world bounds and solid blocks.
- Added infinite flight for equipped wings, gravity flip with Up, loot magnet, and random teleport. Flight Off removes replenishment and clamps the remaining reserve to normal capacity; gravity Off restores the normal direction.
- Corrected invalid input keys containing spaces in the earlier chat examples, retaining readable labels in the trainer UI.
- Saved and published 22 Terraria Basic controls through MakerHost, compiled all 32 Run/On/Off scripts, and checked that all ten Toggles have matching cleanup with no overlapping persistent field rules.
- Updated the existing portable file selection with the current helper and its provider assets, rebuilt `Downloads/gamebreaker.exe` while preserving its bundle ID, and verified all 22 packaged controls, the content archive hash, and all 19 asset hashes.
- Verified the published controls and generated input widgets in the running Launcher. No game controls were activated; gameplay behavior remains untested for these additions.
- Retained original library snapshots, the previous portable executable, complete script copies, and validation reports in `artifacts/terraria-fun-controls-20261030`; added a repeatable MakerHost publication script at `scripts/Publish-TerrariaFunControls.cjs`.

## 2026-11-02 — Game discovery, generated helpers and adapter testing

- Added method search across game types and overload browsing with parameter types, names and return types. Generated helper starters include a commented read from the selected game's API.
- Kept overloads callable when their game types map to the same C# proxy signature. The helper inspector shows generated C# paths alongside game metadata and can copy the DLL reference. Concurrent searches can share a parsed index while continuing to verify its contents.
- Added portable, versioned `#r "trainer-helper:…"` references and linked starters to Electron custom recipe builds. A rebuild can repair a missing or damaged registered DLL while preserving its project file identity and build selection.
- Scoped custom build cancellation to one project and operation, including queued builds. A cancelled build or conflicting library save discards its uncommitted files and preserves the previous helper.
- Added a live module-address converter and a read-only check for module, pointer and pattern recipes. Conversion checks the entire value fits inside one module. The editor keeps 64-bit offsets exact and ignores results from an earlier attachment or superseded edit.
- Fixed CLR routing for strings, value structs, collections and fields on returned objects. Supported scalar fields on static-root paths still use direct process access. A null intermediate reference now stops traversal before a subsequent static field can redirect a write.
- Buffered managed and native helper pipe reads and exercised fragmented, oversized and disconnected requests on Windows. Added coverage for generated CLR scripts, Unity Mono attachment and native IL2CPP transport.
- Added a declared-command tester in both Maker interfaces. It uses a launched sample's command definitions, default arguments and browsed entity IDs, displays the result, and binds execution to that sample launch. Managed adapters discard expired queued requests when the game loop is paused.
- Restored the shared game compatibility source to the Barotrauma client self-test so it builds and its 29 owned-process protocol checks can run.
- Generated and compiled helpers offline against installed Risk of Rain 2 and Bloons TD 6 metadata. Risk of Rain 2 generated in 33 seconds and repeat index searches took 160–179 ms. The Bloons helper indexed 250,761 members, compiled its starter and returned 250 completion suggestions.
- Built the Debug and Release solutions and the x86 trainer worker with zero warnings and errors. Passed 1,046 .NET tests (742 app, 159 trainer, 95 Launcher, 17 recovery, 33 runtime), 380 Electron/MakerHost tests and six native IL2CPP pipe checks. One opt-in test requires a live Barotrauma tutorial and was skipped. Validation used local workspace builds and disposable targets.

## 2026-11-02 — Follow-up helper and adapter review

- Fixed valid game fields such as `Shield` and `get_Shield` colliding in generated CLR and runtime helpers. The inspector now reports the emitted names and the callable components of supported Unity and XNA vectors and quaternions.
- Kept boxed objects and returned game objects tied to their leased handles when passed back as method arguments. This preserves identity and avoids a redundant runtime request.
- Made content-addressed script references prefer the registered helper DLL when a separately imported copy has the same hash. Completion retains the registered XML documentation, and builds selecting only another identical copy still resolve.
- Made both recipe editors save and read only the settings used by the selected recipe kind. Switching a pointer chain to a byte pattern no longer carries obsolete offsets that can prevent a generated control from revalidating after a game update.
- Refused filesystem links before traversing a generated helper or writing into an existing output directory. Cache verification and registration now enforce the same file-count and byte limits before hashing the output tree.
- Fixed Electron losing the sample tester when switching between adapters. Stop targets the displayed sample launch, and delayed WPF entity pages cannot replace the current selection.
- Fixed the native and Unity adapter examples rejecting a valid 64 KiB request at the delimiter boundary. The native adapter releases expired work while its game loop is paused, and an IL2CPP runtime client leaving a reply unread no longer blocks the next connection.
- Built Debug, Release and the x86 worker with zero warnings or errors. Passed 1,050 .NET tests, 382 Electron/MakerHost checks and seven native IL2CPP pipe checks. Rechecked the final generator against the release host and offline game metadata. Risk of Rain 2 retained all 130,723 prior runtime bindings, and Bloons TD 6 compiled its helper and starter. The opt-in live Barotrauma tutorial test was skipped.

## 2026-11-02 — Pointer discovery, inventory inspection, debugging and recovery

- Added pattern-control creation from Maker scan results and module-rooted pointer candidates. Capture masks the changing value or root bytes and verifies that the unique match still reaches the selected address before opening a draft.
- Fixed aligned pointer slots being skipped at unaligned chunk boundaries. Reverse search discards words that cannot reach a scanned slot or the target within the offset limit, leaving more of the bounded index available for real chains.
- Reused the wildcard scan buffer and searched for the longest run of fixed bytes. A synthetic 16 MiB zero-padded scan returned the same address with 16.9 MB allocated per warmed scan, down from 33.6 MB.
- Added paged, read-only instance field inspection for managed inventory and entity collection items in both Maker interfaces. Each page reads one paused target and can display inherited fields, inline structs, strings and named numeric values. Keyed selections are checked again before reading.
- Indexed numeric IDs across the metadata catalog and retained aliases in their declaring type and module. Binary literals and digit separators work alongside decimal and hexadecimal numbers. Text searches return a page without collecting all matching rows.
- Added further pages of nested locals and watches in Maker. CLR breakpoints recheck source checksums, and both editors verify the exact file bytes they display before highlighting a paused source line.
- Made Unity setup and debugger launch agree on supported Mono runtime locations. Mono attachment checks the selected loopback address, port and listener owner. Saving the setup form after preparation retains the backend and endpoint that were applied.
- Added assembly-wide managed method search by type, name and signature. Results open the selected metadata token in C# or IL. Recovery retains the displayed document’s export format if a subsequent recovery fails.
- Added section names and module-relative targets to native disassembly for direct branches and statically resolvable memory operands. Native catalog search accepts copied hexadecimal RVAs.
- Removed a redundant binary and metadata hash pass when recovering IL2CPP type details. The isolated parser verifies the exact bytes it parses against the selected files. Type browsing looks up image names only for the displayed page.
- Tied collection bindings, recovered method tokens and exports to the catalog or document that supplied the selection. Refreshing another catalog during a read cannot substitute a different item or method with the same index.
- Fixed source verification for Unity Mono players that send a shortened Roslyn checksum. Independently attached to a disposable host embedding a Unity Mono runtime, hit a source breakpoint, verified the displayed frame, read the watch `Score = 7` and detached with the host still running.
- Built Debug, Release and the x86 trainer worker with zero warnings or errors. Passed 1,059 .NET tests, 392 Electron/MakerHost checks, the Unity preparation checks and 16 CLR debugger launch/attach configurations. The one skipped .NET test requires an interactive Barotrauma tutorial.
- Verified a saved pattern control after restarting its target. Offline MakerHost checks translated Terraria item ID 71 to `CopperCoin` and recovered Bloons TD 6’s `UnityToSimulation.GetCash` at RVA `0x01587AB0` from a catalog of 29,369 types.

## 2026-11-02 — Second verification pass

- Fixed pattern capture beside an unreadable page and at the end of a module. Capture now uses contiguous readable evidence on either side of the complete value or pointer and still rejects ambiguous matches.
- Fixed enum fields being labeled with a constant from a different assembly that declared the same type name. The inspector uses the runtime enum module. Scalar reads and inventory keys use the assembly referenced by the field signature. Missing or ambiguous declarations leave the raw number visible.
- Made statically reachable CLR arrays and lists of objects or structs browsable when discovery finds no numeric field on their items. Both Maker interfaces show the actual item fields, handle null slots and keep these inspection paths out of control and helper bindings.
- Fixed Mono expansion reading the derived field twice when a base field had the same name. Both debugger workers now page child values, and classic Maker keeps parent rows, watches and siblings visible when expanding or loading the next page.
- Fixed Unity setup offering to prepare a sibling utility that shared the game’s Mono directory. Detection checks the selected player’s data directory and a native runtime DLL of the matching architecture. Read-only checks distinguished the installed ROUNDS player from its crash handler.
- Fixed stale type or method buttons surviving an assembly replacement when the first catalog page failed. Managed recovery also finds pasted overloads whose parameter types contain namespaces.
- Preserved native export aliases sharing an ordinal or code address. The export list keeps each name while the function list reports one entry per code address.
- Rebuilt Debug, Release and the x86 trainer worker with zero warnings or errors. Passed 1,074 .NET tests, 394 Electron/MakerHost tests, and all 16 CLR debugger launch/attach configurations. The interactive Barotrauma tutorial test was skipped.
- Independently verified hidden base and derived field values, a watch, and array entries 100–122 at a real Unity Mono breakpoint. A separate reference scanner matched the optimized scanner on all 400 seeded cases. Offline game checks confirmed Terraria item 71 and the native address of Bloons TD 6’s `GetCash`.

## 2026-11-02 — Launcher, Maker and worker review

- Reused the process image buffer and read the start time from the same Windows handle. A library refresh now indexes processes by executable path once, and opening or launching a published trainer verifies only that publication. With 398 processes, a discovery pass allocated 1.1 MB against 27.2 MB before the change.
- Kept library cards and keyboard focus across refreshes and navigation back from a trainer. Script output preserves existing rows and the reader’s scroll position. The panel retains all 64 reported values and skips updating them on log-only events.
- Restored global shortcuts when a locked overlay disappears during shortcut capture. Personal shortcuts support shifted number keys and both spellings of Ctrl in control search. The filter and control switches now follow the selected animation speed and reduced-motion setting.
- Preserved the state of other script toggles when saving or deleting a control in either Maker. Classic Maker can also resume an existing Electron autosave with unfinished recipe text and scripts intact.
- Streamed publication JSON to a temporary file and checked the same 8 MiB limit that Launcher enforces before replacing the current publication or rotating its backup.
- Bound script memory, managed and adapter requests to the run that issued them. Late worker callbacks and timeouts can no longer revoke a later run. Memory scans publish new matches in batches and reuse page data during refinement. Refining 1,048,576 unchanged values kept every match and reduced allocation from 118.5 MB to 34.6 MB in a disposable process.
- Made CLR stepping reject an expired thread or unknown step command while keeping the target paused. Source lookup uses binary search, and the final step range covers the complete last IL instruction.
- Verified IL2CPP binding inputs directly on the binary and metadata snapshots consumed by the parser, while retaining the final on-disk hash check. Module matching accepts Windows path casing and detects duplicates. Recovery checks the metadata before loading the native binary.
- Updated Terraria’s item giver to use the game’s stack limits and grant prefixable equipment individually. Its life and mana refill requires a live single-player character and reports the values read back from the game.
- Updated Bloons TD 6 power, speed and round controls to verify a single local player and a usable simulation before acting. Barotrauma repair and refill now visit each item ID once across inventory slots, check ownership and maximum condition before writing, and verify the resulting condition.
- Fixed a timing-dependent sharing violation in the recovery-worker cancellation test. The fixture reader can now coexist with the writer and waits for a complete process ID before checking shutdown.
- Built Debug, Release and both x86 worker configurations with zero warnings or errors. Passed 1,084 .NET tests, 401 Electron/MakerHost checks and all 16 CLR debugger configurations. All 84 scripts for the 68 bundled controls compiled. Headless Terraria checks exercised 16 item types, and disposable script fixtures covered Barotrauma inventory changes and Bloons match guards. The interactive Barotrauma tutorial test was skipped.

## 2026-11-02 — Windows release and trainer publications

- Packaged Maker and Launcher in `artifacts/current` and built `artifacts/TrainerStudio-win-x64.zip`. Verified the archive contents and the packaged application and worker binaries.
- Republished Terraria, Bloons TD 6 and Barotrauma to the local Launcher library using the packaged MakerHost to validate all 84 scripts. Applied 20 updated script bodies and retained the published control IDs, inputs, shortcuts and Terraria mining range. Each publication has a backup of its prior version.
- Opened all three trainers in the packaged Launcher and matched every visible control label and its order to the new publications: 22 controls for Terraria, 23 for Bloons TD 6 and 23 for Barotrauma.

## 2026-11-03 — Maker project sync and six new controls

- Synchronized the Bloons TD 6 and Barotrauma Maker projects with their publications, including control IDs, order, inputs, shortcuts and selected runtime files. Restored their matching helper registrations and verified that the packaged Maker can search both API indexes.
- Archived the older nine-control Barotrauma draft. Preserved the previous library, helper registrations and publications in a local backup.
- Added recall with a return portal and equipment loadout selection to Terraria. Added match shield refill and Monkey Bank collection to Bloons TD 6. Added room fire extinguishing and held-item quality selection to Barotrauma.
- Republished all three trainers. The packaged LauncherHost and packaged renderer running in memory returned exactly three cards and all 74 controls. The six new scripts passed 78 offline fixture checks. No games were started or attached.
## 2026-11-03 — ElectUI materials in Maker, Launcher and the overlay

- Updated Appearance to match ElectUI’s ten curated presets in four collections. Maker’s editor, library cards, fields and dialogs use the selected palette. Existing Vivid, Glass and Porcelain settings still load.
- Added all ten ElectUI choices to the floating overlay alongside its eight other styles. The overlay keeps its own selection when the desktop theme changes.
- Added pointer-triggered ripples to Aqua Flow, moving highlights on illuminated materials and pressed-button feedback for Gel Drop. Motion speed, the animation switch and the system’s reduced-motion preference apply to the material effects.
- Updated the portable player template and Windows package. The UI refresh verifies new UI assets alongside changed files and checks the portable player’s other application files against the previous release.
- Passed all 405 Electron and host tests. Verified the ten presets in both apps, all eighteen overlay choices, overlapping Aqua Flow ripples and keyboard access to Close in narrow windows using an isolated Electron fixture.

## 2026-11-03 — Risk of Rain 2 single-player trainer

- Added a Risk of Rain 2 Maker project and Launcher publication with 26 controls for Steam build 25921972. Ten survivor controls cover healing, defenses, god mode, timed buffs and jumps. Eight inventory controls cover items, equipment and skills, and eight run controls cover inspection, currency, experience, time and teleporter events.
- Added single-player and local-authority checks, bounded inputs, and game readbacks. The item and equipment controls use the installed game’s catalogs, run availability and expansion rules. The teleporter controls check its activation state before changing the event.
- Added a reproducible installer with a disposable preview, scoped updates and backups. Adjusted the three-game consolidation check to allow separately published trainers. The other three publications retained their original hashes.
- Published the trainer and built the standalone `artifacts/Risk of Rain 2 Trainer.exe`. Verified its bundle, runtime assets and all 26 controls through its own LauncherHost. The packaged Launcher renderer displayed all 26 controls and 20 input fields.
- All 26 scripts compiled with the generated Unity Mono helper and passed 124 offline fixture checks across the session guards, survivor, inventory and run actions. Live gameplay effects have not been tested.

## 2026-11-03 — Three editable Maker trainers

- Installed and published 21 Kerbal Space Program flight controls, 11 solo Hasbro’s BATTLESHIP controls and eight Your Only Move Is HUSTLE practice controls. Verified all 40 script bodies against the saved Maker projects and Launcher publications. The packaged renderer displayed the 40 controls with 30 input fields.
- Added a trainer installer that can compile in a disposable Maker library or apply one project at a time with backups. Kept the Risk of Rain 2 installer entry point. HUSTLE’s project includes the optional local mod ZIP for manual setup.
- Fixed Unity Mono helper generation for legal assemblies containing obfuscated names that the runtime protocol cannot address. KSP’s catalog now exposes 75,905 callable members while the wire-format checks continue to reject invalid member identities.
- Added a 32-bit Unity Mono loader and module export resolution for WOW64, with a named-pipe fallback for older Unity Mono builds. Exercised the 32-bit code with Battleship’s Mono libraries in an owned stand-in process.
- Passed 71 KSP control checks, 33 BATTLESHIP checks and 101 HUSTLE control and mailbox fixture checks. The games remained closed throughout authoring and verification.
- Verified the HUSTLE ZIP with the official Godot 3.5.1 engine in an isolated test scene. Its mod loaded and passed 39 checks covering the eight actions, request handling and session guards.
- Included a reduced-dependency Json.NET profile for stripped Unity Mono installs. Tested KSP’s stock Mono libraries with its complete 75,905-member catalog and a fixture that reads, writes and calls methods on the window thread.

## 2026-11-03 — Battleship ship ESP and commander ability placement

- Added **Ship ESP** with Ctrl+Shift+F1. It reveals AI hulls on the native attack grid and restores fog when switched off. The same game display also shows mines, decoys and shields.
- Added a named dropdown for all ten abilities in the installed game’s seven commander fleets. Selecting a foreign ability grants it for the current solo Commanders battle while preserving the original loadout. The game handles aiming, rotation, multi-square selections, confirmation, energy use and cancellation.
- Added a visible-mark shot planner with optional hit coordinates and a gunnery comparison for both fleets. Updated the trainer installer to preserve Maker’s saved choice definitions for scripts with dropdowns.
- Compiled and published all 15 controls. Verified the original 11 controls against the same game bindings and checked the other six publications by hash. The new controls passed 93 offline fixture checks, plus 140 checks of the installed game’s ability ownership methods across the seven fleets and both cost modes. Gameplay was not run live.

## 2026-11-03 — Battleship multiplayer compatibility

- Accepted deployed Invite Friend, Matchmaking and Local Multiplayer matches while retaining the replay and fake-match guards. Remote opponents now use the same read-only fleet, shot-planning, statistics and Ship ESP paths as AI opponents.
- Sent commander energy changes, shields and sea traps through the game’s ActionGiveEnergy, ActionShield, ActionMine and ActionDecoy actions so the peer receives the same mutation and the local view refreshes from game state.
- Kept repair, ability-cost edits and foreign commander-ability grants explicitly solo-only because the game has no peer-safe action for those edits. Multiplayer commander placement still works for abilities the active fleet already owns.
- Updated Battleship control descriptions, README guidance and the built-in helper catalog to document online and local multiplayer behavior and the solo-only boundaries.
- Recompiled and applied all 15 controls to Maker project `9ba9a14d-6e1a-4792-9dcf-68d52a2b7d2f`. The isolated preview and installed publication both reported 15 controls. A headless Maker and Launcher verifier matched every source body, helper binding, multiplayer guard and ten-choice picker. The game was not launched.

## 2026-11-04 — Minecraft Java 26.3 Fabric Pet Hotkeys

- Added the standalone `mods/pet-hotkeys-fabric` mod with rebindable G/H/J hotkeys for taming all loaded, unowned tameable mobs, sitting owned pets and standing owned pets.
- Covered all eleven vanilla tameable mob types, standard modded tameable subclasses, ownership preservation, server-side action validation, cooldowns, configurable radius/dimensions and optional operator-only taming.
- Used vanilla sitting goals so nonsittable mobs are excluded; airborne parrots retain their order until landing. Prevented menu/chat keypresses from firing after a screen closes.
- Built the Java 25 / Minecraft 26.3 client and server code successfully; all 13 Fabric server GameTests passed, including live sitting AI, airborne sitting orders, ownership, distance boundaries and loaded cross-dimension scope. Interactive client hotkeys have not been manually tested in a running client.
- Packaged `mods/pet-hotkeys-fabric/build/distributions/pet-hotkeys-1.0.0+26.3-install.zip` with the mod, matching Fabric API and installation instructions. No existing Minecraft installation or saved world was modified.

## 2026-11-04 — Client-only Minecraft Pet Hotkeys 2.0.0

- Replaced the earlier server-assisted Pet Hotkeys mod with a client-only build that simulates ordinary mob interactions. Removed the common/server initializer, custom payload, configuration and direct entity-state mutation code.
- Added hotbar selection for vanilla taming items, empty-hand sit/stand clicks, native horse mounting/remounting, taming waits, and normal sneak-to-dismount after success.
- Added reach/wall/intervening-mob checks, one-click posture commands, cancellation when the player takes manual control, hotbar restoration, and vanilla failure acknowledgements before food retries to avoid accidental toggles under lag.
- Replaced server-only tests with actual client G/H/J integration. Verified survival bone consumption and ownership, wolf/cat sit/stand, horse mounting/taming/dismounting, restored hotbar and sneak input, and unchanged other-owned/out-of-reach/wall-blocked mobs. Client integration and a clean release build passed.
- Added the corrected install package at `mods/pet-hotkeys-fabric/build/distributions/pet-hotkeys-2.0.0+26.3-install.zip`, including matching Fabric API and updated instructions. The server needs no Pet Hotkeys installation. Updated both changelogs with dot-point additions and fixes.

## 2026-11-04 — Native Rust Maker, Trainer, and Overlay copy

- Added an isolated `rust/` workspace with native egui Maker, Trainer, and floating Overlay interfaces, implemented in separate subagent-owned crates.
- Added asynchronous compatibility bridges to the existing C# Maker/Launcher hosts; script compilation, debugging, memory/game helpers, and portable runtime internals remain in the existing workers.
- Added a separate default library, explicit library copying, real project/trainer workflows, and shared attachment/control state between Trainer and Overlay.
- Added compact overlay controls, draggable/collapsible topmost window, three palettes, background opacity, global show/hide, game-focus filtering, and persisted preferences with invalid-file preservation.
- Added Rust build/run/validation scripts and `artifacts/rust` Maker, Trainer, and Overlay launchers; documented runtime requirements and remaining specialized-editor/portable-player parity limits.
- Fixed activation payload differences across all six control kinds, stale attachment replies and shortcut callbacks, input resets on trainer refresh, and missing compact-overlay error/results feedback during integration review.
- Added an owned static-memory fixture and real-host smoke covering Unicode project creation, scanning/read/write, declared C# inputs, save/publish, all six control kinds, script logs/observations, cancellation, and detach rejection.
- Copied 19,708 files into the separate Rust data root, exposing 8 projects and 7 published trainers while retaining the original library.
- Validation passed formatting, all 29 Rust unit tests, and Clippy with warnings denied. All 14 real-host fixture checks passed in 6.275 seconds; `.cache/rust-native-smoke-result.log` retains the result. No installed game was launched or attached.
- Visually checked debug Maker projects/overview/workshop, Trainer and Overlay, including collapse, Paper appearance, and global shortcut hide/reopen.
- Fixed a PowerShell common-parameter collision by naming the development switch `-DebugBuild`; the actual corrected release build script completed successfully in 36.49 seconds.
- Delivered the 7,868,928-byte `artifacts/rust/Trainer Studio Rust.exe` with Maker, Trainer, and Overlay launchers. All 14 packaged-release fixture checks passed in 5.203 seconds; evidence is retained at `.cache/rust-release-smoke-result.log`.
- Compiled final font/editor-height adjustments and launched the packaged release. Its final visual recheck was not completed after the user stopped UI automation with Escape; earlier debug UI checks remain the visual evidence.

## 2026-11-04 — Rust UI redesign

- Added a shared native design system for Maker, Trainer, and Overlay with layered ink surfaces, lavender actions, mint status accents, consistent typography, restrained borders, and vector icons.
- Redesigned the overlay with accessible icon controls, a distinct game/status header, shared compact action cards, and a pinned shortcut/Open Studio footer.
- Added a dedicated scrollable customization view with three visual theme previews, an opacity percentage, and labeled pin/focus switches; refreshed Paper colors for readable native controls.
- Preserved overlay attachment/session guards, global show/hide, drag/resize, and saved preferences; adjusted collapsed height and compact layout to fit the new chrome.
- Observed the redesigned Trainer screen before the user stopped UI automation with Escape. Redesigned Maker and Overlay visual checks were not completed; earlier UI validation belongs to the preceding interface.
- Redesigned Maker project cards and grouped navigation, added a responsive saved-control rail and bounded editor, and improved field sizing across workspaces.
- Redesigned Trainer collection tiles, game overview, action rows, parameter layouts, and native switches; added a branded desktop header, segmented navigation, and clearer Settings.
- Final validation passed formatting, all 29 Rust workspace tests, and strict Clippy. The release script rebuilt `artifacts/rust/Trainer Studio Rust.exe` and its three launchers; all 14 packaged owned-fixture checks passed in 4.659 seconds, recorded in `.cache/rust-ui-smoke-result.log`.
- Redesigned Maker, Overlay, and final UI polish remain visually unverified after the user stopped UI automation; only the earlier redesigned Trainer view was observed. No installed game was used for validation.

## 2026-11-04 — Rust helper DLL generation test

- Added a reusable headless `--helper-smoke-test --helper-fixture PATH` entrypoint that exercises the actual Rust bridge and packaged Maker runtime in an explicitly empty library.
- Added bounded helper generation/cancellation, artifact identity and SHA-256 checks, registered starter verification, typed-member discovery, compilation/completion checks, reuse verification, and owned-process cleanup.
- Generated an actual 80,896-byte CLR helper DLL, compiled its starter and discovered Money accessor, and reused the same artifact on regeneration.
- Verified the generated helper against the owned Release MemoryFixture: independent fixture readback confirmed Money `100 → 731 → 100`, then the host detached and fixture exited. No installed game was used.
- The final release helper run passed all 12 checks in 7.619 seconds; `.cache/rust-helper-smoke-final.json` and `.cache/rust-helper-smoke-final.log` record the result. `.cache/rust-helper-smoke-final-4f5261d22f0340b293d66492c27798ae` retains the artifacts.
- Added regression tests for writable typed-member extraction and preservation of nonempty library roots. Formatting, all 31 Rust workspace tests, and strict Clippy passed; the final release rebuild completed in 11.12 seconds.
- Documented the command in `rust/README.md`. UI automation was stopped with Escape before generation, so helper validation was headless. The existing packaged UI was left open and untouched; the new test CLI is in `rust/target/release/trainer-studio.exe`.

## 2026-11-04 — Direct Rust helper DLL generation

- Added `studio-helper`, a Rust compiler that writes managed DLL metadata, CIL, embedded resources, portable PDBs, and matching IL source listings directly. C# reference source and XML descriptions remain companion artifacts.
- Routed one-click CLR/runtime/native helpers, custom recipe DLLs, and discovered managed helper libraries through Rust emission. Discovery/planning, fixed runtime broker support, and trainer-script compilation remain C#.
- Preserved typed fields, nested aliases, collections, player selectors, methods/hooks, enum and value-struct APIs, provider identities, and existing transactional starter/project registration.
- Added bounded asynchronous emission with cancellation, Rust provenance, generator/support/planner hashes, immutable artifact verification, and backend-specific cache identity. Dedicated Rust RPC routes reject older hosts; a missing emitter cannot fall back to C# helper compilation.
- Added reproducible isolated runtime preparation, updated all worker architectures, and refreshed all four Core DLL entries in the portable-player template with independently verified hashes and matching symbol/source copies. The original `artifacts/current` package remains unchanged.
- Preserved the already-open desktop and delivered `artifacts/rust/Trainer Studio Rust - native helpers.exe`, its adjacent generator, and three launchers pointing at the new build and `artifacts/rust-runtime`.
- Validation passed all 39 Rust tests, formatting, strict Clippy, and all 149 forced-Rust .NET cases with zero skips in 17 seconds (`.cache/rust-generator-validation/rust-generator-final.trx`).
- The packaged helper smoke passed all 13 checks: first complete generation took **3.356 seconds**, the Rust emitter subprocess **66 ms**, cache reuse **798 ms**, and the full test **9.386 seconds**. It produced an **80,384-byte DLL** and independently verified Money `100 → 731 → 100` (`.cache/rust-native-generator-final.json` and `.log`).
- The packaged general runtime smoke passed all 14 checks in 5.049 seconds (`.cache/rust-native-runtime-final.json`). Old-runtime and missing-emitter negative checks passed without creating DLLs (`.cache/rust-old-runtime-check.json`, `.cache/rust-missing-emitter-check.json`). No installed game or visual UI verification was used in this pass.

## 2026-11-04 — Native Rust application services

- Added a native Maker/Trainer JSON-lines host and Rust project storage, revision conflicts, backups, drafts, publication, assets, import/export, and portable-build services. The Rust desktop now selects this host instead of the original C# application hosts.
- Moved managed/native discovery, recovery orchestration, helper API planning, companion generation, provider snapshots, and transactional helper registration into Rust. DLL/CIL/PDB emission now runs directly inside the native helper pipeline.
- Added Rust process ownership, memory/scan/pointer services, controls, script lifetime and cancellation, managed field/collection resolution, adapter protocols, window identity, and helper execution. CLR libraries remain behind direct interop shims for user-script compilation and managed runtime primitives.
- Added Rust debugger orchestration, breakpoint/source validation, evaluation and paging, matching x86/x64 CLR integration, cancellation, shared process leases, and detach that preserves the target process.
- Added Rust action authoring, input/dependency validation, completion orchestration, adapter build/sample workflows, Unity preparation, and profile transactions. Fixed incomplete recipe defaults and launcher attachment reply compatibility.
- Added a native portable bootstrap/player path with bounded streaming archives, integrity checks, immutable extraction and cache repair. Shortened extraction folder names after an actual deeply nested Windows launch exposed the executable-path limit.
- Prevented stale script events from reaching either UI event protocol, rechecked active publications during library/open refresh, and required the accepted attachment and verified assets for live adapter inspection.
- Validated all 149 forced-Rust helper compatibility cases with zero skips; 57 discovery/native cases and 23 recovery cases passed. Actual native-host project/helper/publication/package round trips passed six checks.
- Validated all 14 general trainer fixture checks and all 13 generated-helper runtime checks. The helper resolver run generated an 84,992-byte DLL in 4.469 s overall, including 34 ms in-process Rust emission; fixture Money was independently verified at 731 and restored to 100.
- Validated a real native portable export, embedded-runtime extraction, warm reuse, exported Trainer library/helper assets, portable protocol restrictions, and corrupted-content rejection. Six checks passed; the debug export took 3.114 s.
- Validated owned x64 CoreCLR, x86 CoreCLR, and .NET Framework debugger fixtures, plus a compiled managed adapter sample using native process/startup-hook orchestration. No installed game was launched for these checks.
- Updated build scripts and architecture documentation. The existing Rust UI has no Draw game canvas; it now reports that limitation rather than accepting invisible drawing frames.

- Completed the in-game engine migration with Rust managed, native-game, and IL2CPP providers plus shared authenticated transport. CLR/Mono/Unity reflection and lifecycle bridges and small C/C++ loader/fault-boundary thunks remain explicit interoperability components; original C# builds stay available separately.
- Added Rust Apex, Glacier, and Enfusion facade execution; fixed boxed static value handling, provider architecture/identity checks, long-path staging, callback/handle cleanup, and cancellation drain before worker shutdown.
- Fixed numeric process-start identity validation, allowed script cancellation during synchronous activation preparation, and removed obsolete advanced-helper RPC remapping in the desktop bridge. Updated Maker's export wording to describe the native standalone player.
- Delivered `artifacts/rust/Trainer Studio Rust - native services.exe` and all three launchers using the separate `artifacts/rust-runtime-native` package. Preserved the original runtime, earlier Rust runtime, and already-open earlier desktop. Included matching native providers, x64/x86 CLR integration, symbols, sources, notices, and the native portable player.
- Final validation passed formatting, 120 Rust tests, strict Clippy, and 164 packaged forced-Rust .NET cases with zero skips. The single ignored external-injection test was executed separately and passed against owned x64/x86 fixtures. Final Core/Maker checks passed all 22 tests after the protocol/text adjustments.
- Packaged acceptance passed all 14 general runtime checks, 13 generated-helper checks, 4 x86 managed-target checks, and all 4 advanced helper routes. Live transaction, adapter, native/IL2CPP provider, and x64/x86/.NET Framework debugger fixtures also passed; no installed game or new visual UI acceptance was performed.
- Final helper timing: **2.559 s** complete generation, including **2 ms** in-process Rust DLL emission; verified reuse **2.328 s**, total helper smoke **11.924 s**. The **84,992-byte DLL** passed independent hashes, provenance, compilation/completion, and fixture Money `100 → 731 → 100` (`.cache/native-release-helper.json`).
- The final full-package portable export passed all six checks: build, extraction, verified cache reuse, published trainer/helper loading, portable protocol restrictions, and corruption rejection. Export took **2.721 s** and produced a **237,667,403-byte EXE** (`.cache/native-release-portable.json`).

## 2026-11-05 — HITMAN World of Assassination trainer

- Added 13 editable Maker controls: the observed player invincibility flag, player/camera inspection, five position bookmarks, return/nudge/token teleport, world-Z facing, paged entity search and inspection, typed number/bool editors and read-only pin inspection. Preserved the original custom helper starter.
- Recovered the open HITMAN project from a Maker-exported backup, compiled all 14 script sides with zero diagnostics, validated all 13 input definitions, saved through Maker and published to the local Launcher library. Added repeatable HITMAN install, verification and standalone-build workflows.
- Fixed Glacier inspection of unresolved native interface/property type metadata while retaining hard failures for invalid addresses, malformed arrays, cyclic aliases and ambiguous mutation targets. Fixed scene-bound current player/camera selectors when those entities are absent from the general scene map, and added secondary-interface search matching.
- Corrected facing controls to rotate around HITMAN's world Z axis. Position tokens and bookmark files reject mismatched scene/player/runtime sessions; movement is bounded and mutations are never retried automatically.
- Passed 353 native Glacier fixture assertions and 74 dispatch assertions. Live-tested all 13 saved controls in Dubai: invincibility flag false to true to false, position nudge/return/token teleport, facing round-trip, camera/player/entity/pin inspection, and numeric/bool editors with existing values. Verified stale-session bookmark and out-of-range movement rejection, then separately attached Launcher and successfully ran Inspect player. Damage prevention was not tested; all intentional position, facing and flag changes were restored.
- Updated both current-package native runtimes and the portable runtime template, retaining the earlier DLLs/archive/template/symbols. Verified all 1,479 unrelated portable ZIP entries unchanged and the matching DLL/PDB identity.
- Built and verified artifacts/Hitman-WoA-Trainer.exe (459,197,822 bytes), including the final native runtime hash and the portable Launcher's accepted build and 14 saved controls. Exported trainers/HitmanWoA/Hitman-WoA.trainer.zip and retained compilation, live-control, Launcher and packaging evidence under artifacts/hitman-trainer-20261105.

## 2026-11-05 — HITMAN gameplay cheat options

- Replaced the developer-oriented menu with 12 gameplay controls: God mode, infinite ammo reserves, NPC hiding, model visibility, named loose-item search and retrieval, five teleport bookmarks, movement/facing and current cheat status. Preserved the original custom helper starter.
- Added build-qualified native ammo and player-hiding properties with current-player identity checks, engine-frame execution, compare-exchange writes, read-back and preservation of unrelated flags. Kept no-reload and security-camera bypass outside the advertised behavior.
- Added actual item names, pickup availability and linked-geometry movement. Reject carried/owned, destroyed, inactive, unsupported or changing items; move one existing loose pickup without duplicating it or creating inventory items.
- Added exact-fingerprint retirement of seven unchanged inspectors/property editors, with full project export and retired-control backups. Isolated Maker/Launcher checks verified customized controls, the original starter and unrelated projects remain unchanged.
- Compiled all 16 script sides and checked all 12 input forms; installed and published 13 saved controls including the preserved starter. Verified saved sources match the current files.
- Passed 452 native Glacier fixture assertions and 74 dispatch assertions; matched all 27 current instruction anchors against the installed executable. Verified stale/ambiguous targets, ownership changes, cancellation and no-replay behavior.
- Staged native runtime 427F38212F0118A3AEB269D0330924861AFACFDA4C5B8EB6B43E4E6D894AFB86 in both current packages and the portable template, with backups, matching PDB/source and 1,479 unchanged ZIP entries.
- Added optional output/report paths to the standalone build workflow. Built and verified artifacts/Hitman-WoA-Cheats.exe (459,207,430 bytes), its embedded runtime and the portable Launcher's 13 controls, and refreshed trainers/HitmanWoA/Hitman-WoA.trainer.zip. The earlier executable was open and was preserved.
- Rechecked God mode and model visibility on/off live and restored their initial flags. In fresh HITMAN process 40292, verified saved ammo/NPC-hiding On/Off scripts, three-second flag persistence, actual named loose-item search, a Coin retrieval/restoration round-trip and carried-item movement rejection. Final status confirmed all test flags off. Combat damage, shooting/reloading and NPC/CCTV behavior were not separately observed. Evidence is retained in artifacts/hitman-cheats-20261105.

## 2026-11-05 — Loaded magazines, NPC detection and 47's speed

- Replaced the reserve-only F5 control with Infinite magazine. Enabling it fills carried guns and protects magazine rounds as 47 fires and switches weapons. Added a separate reserve toggle and one-time magazine refill.
- Replaced the ineffective player hiding toggle with the engine's deaf-and-blind NPC perception branches. Added a separate Freeze NPC AI switch and a readout for the state applied by the actor manager. Existing suspicion, CCTV and scripted alerts have independent behavior.
- Added a 50%–300% multiplier for 47's ordinary walking and sprinting before collision processing, plus a 100% reset. NPCs keep their normal movement. Active status reports scaled steps and protected magazine decreases.
- Added teleportation to a named loose pickup using the same scene and availability checks as item retrieval.
- Passed 566 owned Glacier assertions and 74 native dispatch assertions, including two weapons of different capacities, dropped/NPC firearms, perception rollback, movement filtering and scene cleanup. Verified 53 instruction anchors against the installed HITMAN executable. Validation was offline at the user's request.
- Compiled 24 script sides and 18 input forms, saved and published the 18 gameplay controls plus the user's starter, and refreshed the editable ZIP and standalone EXE. Verified the 459,235,745-byte Hitman-WoA-Cheats.exe and its embedded runtime. Build and validation reports are in artifacts/hitman-gameplay-fixes-20261105. NPC branch qualification is in artifacts/hitman-detection-20261105.

## 2026-11-05 — Security camera protection and additional cheats

- Added Invisible to security cameras on Ctrl+Shift+F8. It sends 47 through the camera's lost-sight path and filters the surveillance manager's cached visibility query. Both changes are restored on Off or mission change.
- Added a separate Erase CCTV evidence action. It invokes the registered Erase handler, checks the mission recorder manager and individual recording flags, and reports whether footage remains. Check active cheats now reports CCTV evidence and filtered visibility queries.
- Added Unrestricted item carry for the mission's outfit-based item classification, Steady aim for zero projectile spread, and Fast firing to halve the firing cooldown of 47's supported firearms.
- Verified 91 instruction anchors against the installed executable, including the camera checks and recorder action. Passed 697 owned Glacier assertions and 74 dispatch assertions. Gameplay validation was offline.
- Compiled all 33 script sides and 23 input forms, published the 23 controls plus the custom helper starter, and updated the editable Maker ZIP. Verified the rebuilt 459,257,314-byte Hitman-WoA-Cheats.exe, the embedded runtime and the portable Launcher menu. Reports and the prior delivery are in artifacts/hitman-camera-20261105.

## 2026-11-05 — Spawn directly in 47's inventory

- Added named inventory dropdowns for 12 guns and 16 gear items. Verified all 28 IDs, English labels and item factories against the installed game packages. Each activation requests one new item from the local player's character inventory.
- Added a distinct receipt per activation, bounded polling for engine-owned loading, and verification against carried-item stack growth. Repeated requests for the same item remain distinct even when the engine reuses its ticket. Uncertain outcomes are reported without automatically resubmitting a grant.
- Added Copy nearby disguise, which equips the closest compatible NPC outfit within 10 game units and verifies 47's resulting kit and variation. The NPC retains its outfit.
- Added Lethal gunshots for damaging player-owned firearm projectiles and No weapon kick for angular shot recoil. The controls follow weapon ownership and release on disable or scene change.
- Verified 122 instruction anchors against the installed executable and passed 781 native Glacier assertions plus 74 dispatch checks. Offline cases covered grants, overlapping requests, rejected factories, scene changes, disguise compatibility and shot attribution. Live mission behavior was not tested.
- Compiled and published 28 gameplay controls plus the custom starter, refreshed the editable ZIP, and verified the 459,300,990-byte Hitman-WoA-Cheats.exe, its runtime and both portable dropdown menus against Maker. Reports and the previous delivery are in artifacts/hitman-inventory-20261105.

## 2026-11-05 — HITMAN restricted areas, mission tasks and fire rate

- Extended No detection on Ctrl+Shift+F6 to use the game's authorized-area result for 47 in restricted and hostile zones. Both toggling on and toggling off refresh his current zone. Guards already in combat retain their existing alert.
- Replaced the fixed fast-firing switch with a 25%–500% slider for 47's supported firearms. Applying 100% restores the original firing interval. Existing scripts can still use the previous double-rate switch.
- Added Complete mission objective. Players can list the contract's objectives, select an active task by name or code, and verify its completed state through the game's contract manager.
- Added Discover map area for individually selected discovery tasks. Verified 675 distinct helper instances against both sides of 22 installed mission blueprint/factory pairs. The action runs the game's ordinary discovery event and checks the local flag when available.
- Added View mission challenges for the regular IOI session. It reads up to 15 challenge names, IDs, completion flags and available counters per page from the in-game Challenges screen. The trainer reports credited progress separately from a local area discovery.
- Published 31 gameplay controls plus the preserved starter. Verified 42 script sides and input forms in the editable export, the fire-rate slider in the standalone Launcher, and the embedded DLL against the final native build. The build passed 934 Glacier assertions, 74 dispatch checks and 165 HITMAN executable instruction checks offline. The updated EXE is 459,358,097 bytes. Reports and the previous delivery are in `artifacts/hitman-mastery-20261105`.

## 2026-11-05 — Native helper generation, HITMAN option scripts and game menu

- Fixed HITMAN helper creation in the Rust Maker. Both Makers identify Unity sidecars by the selected game's data folder, fingerprint the inputs each native provider uses, and check that the inspected executable matches the build used to generate the helper.
- Added a separate bounded scan for MSVC class, struct and enum names. Factorio's offline helper surfaced 4,096 candidate type names beyond the ordinary string scan. The inspector can also find mapped fields by their full script paths.
- Updated helper regeneration to refresh an untouched starter in place and retain edited starters when native provider versions change.
- Split all 31 HITMAN gameplay options into independently editable actions. Their 42 On/Off scripts went from 610,208 to 102,016 bytes in total. Both qualified builds passed compilation. Upgrading the saved project preserved control IDs, input forms, custom shortcuts and its edited starter.
- Added five editable theHunter controls for health, visibility and noise, coordinates, waypoint distance and healing. The inspector exposes the nine mapped player values and 490 diagnostic type names for the qualified game. All five controls compiled after a fresh package import.
- Added an attach-only game menu to Electron Launcher and portable trainers. Clicking an action keeps the game window focused. Keyboard navigation supports choosing inventory items, changing sliders, activating the selected action and explicitly running Off. Text and precise numeric entry use the editable floating overlay.
- Verified native helper generation, completion, cache reuse and export/import against installed executables without launching the games. Used an owned Windows game-window fixture to check focus and input dispatch. The game menu uses desktop composition in windowed and borderless modes.
- Compared every gameplay On/Off script in the extracted HITMAN EXE with the editable project, including the 31 actions and 11 toggle Off scripts. All 429 Electron tests passed. A physical Windows input test confirmed a first-click activation, exact item selection, slider adjustment and explicit Off with zero foreground-window deactivations.
- Updated the separate Rust runtime package and verified its release inventory, portable hashes, and installed HITMAN/theHunter helper generation and export/import. Use the Electron or standalone HITMAN package for gameplay controls that depend on the C++ runtime.

## 2026-11-06 — Arma Reforger 1.9.0.37 helper generation

- Restored helper generation for the installed Steam build 26266485 and retained the 1.8.0.13 profile. Both Makers use the selected executable's SHA-256, registration targets and image layout.
- Updated the native player readers for the 1.9 controller handle at `game + 0x318`, the new engine update callback and the character origin getter. Fixed the Rust reader to return the expected `playerId` field and accept byte-aligned entity names.
- Added offline type and binding search to the generated 1.9 DLL. The installed executable yielded 208 named types and 6,735 binding registrations. The catalog identifies the owners of `ChimeraGame.GetPlayerController`, `PlayerController.GetControlledEntity` and `PlayerController.GetPlayerId` from their registration instructions.
- Added inspector filters and extended verification to execute catalog searches from an exported and reimported DLL. Checked script compilation, completion, cache reuse and migration of an existing 1.8 project. Player reads were tested on owned fixtures. Sampling in a running Reforger world remains unverified.

## 2026-11-06 — One-button Arma data search

- Added **Find Arma data** for Reforger projects. Open it to search the selected installation with the game closed and without first generating a helper DLL.
- Indexed resource GUIDs and paths from installed add-ons. The item filter covers weapons, equipment, wearables and other item prefabs. Results include the add-on name and let you copy the GUID or full Enfusion resource name.
- Added searchable player-array definitions for connected, disconnected and all player IDs. Verified the three registrations belong to `PlayerManager` on 1.9.0.37. The finder also includes native binding and type searches.
- Added paged searches, reindexing and checks for stale snapshots, duplicate GUIDs across add-ons and malformed resource databases.

## 2026-11-06 — Internal DirectX trainer menu

- Added **Open internal menu** to Electron Launcher and newly exported portable trainers. A bundled x64 renderer copies the existing trainer controls into a supported DirectX 11 or 12 game frame.
- Added DirectX 12 queue detection at swap-chain creation and queue-aware resize. Launcher reports when it needs the game to recreate its swap chain. The desktop menu remains available for mouse input and other renderers.
- Kept the selected menu and its input values across shortcut hide/show. Menu shortcuts require a foreground game and a recent confirmed presentation. Closing the session releases its hooks and graphics resources.
- Fixed small back buffers cutting off selected controls by scaling the whole panel. Added software GPU readback tests, attachment and focus checks, and regression coverage for menu actions queued before a mode switch.
- Verified both renderers by reading pixels from owned DirectX back buffers. The two packaged Launchers and the exported-player runtime passed a background attach/detach check. All 438 Electron tests and 102 LauncherHost tests passed. Commercial-game support and physical keyboard activation in the finished build remain unverified.

## 2026-11-06 — Editable NPC ESP for HITMAN WoA

- Added **NPC ESP** to the HITMAN Trainer workshop. Its C# script uses Maker's drawing API to show boxes and distances for up to 32 NPCs. The range slider defaults to 75 m and accepts 5–200 m. The guide explains how to edit the box and label calls.
- Added a read-only Glacier request that samples 47, the active NPC list and the mission camera together. It projects each actor's feet and estimated standing height, keeps partially visible boxes at the screen edge, and sorts markers by distance to 47.
- Updated the packaged Maker drawing bridge and included the editable HITMAN project in the standard distribution. The saved project now has 32 gameplay controls plus the custom helper starter.
- Checked 168 instruction anchors on each supported 3.290.1.0 executable. All 963 owned Glacier assertions passed. The saved script and its helper ran against sample NPCs in the real script worker and drawing renderer, including range filtering, cancellation and scene loss. In-mission alignment remains untested.

## 2026-11-06 — Fullscreen DirectX script drawing

- Routed Maker and Launcher `Draw.Present()` frames through the DirectX 11/12 presentation hooks. The script can draw with the menu closed. When both are open, transparent script graphics are blended into the game first and the menu is drawn above them.
- Added **Script drawing → Auto (DirectX first)** and **Desktop overlay** for each attachment. The status identifies the backend after presentation. Scripts keep their original viewport, frame lifetime, clear and cancellation behavior.
- Added a read-only lookup for already-running HITMAN 3.290.1.0 missions. The qualified Glacier helper matches the presenting swap chain to the game's creation queue and the renderer checks the DirectX device before submitting. Generic DirectX 12 games use observed swap-chain creation or queue-aware resize.
- Added background tests for script-only attachment, routing, alpha blending, text, frame expiry, resize and simultaneous menu and ESP rendering. Verified the queue lookup against both supported HITMAN executables. Live fullscreen gameplay remains unverified.
- Rebuilt the standalone HITMAN trainer with the same renderer as both packaged Makers. The 29 background GPU checks covered DirectX 11, single-threaded DirectX 11 and DirectX 12. Both packaged hosts and the extracted player also passed script-only attach, Stop and detach checks.

## 2026-11-06 — Readable managed helper DLLs in Maker

- Updated **Create helper DLL** in Electron Maker and classic Maker. New managed helpers export `Game` and short types in a game-specific namespace, use readable field and method names, and retain available method parameter names for C# named arguments. The generator distinguishes colliding types, members, inherited names, overloads and enum constants. Runtime operations still bind to the original game symbols.
- Made the helper inspector show and copy the emitted C# path, including nested direct-CLR paths. Instance-only members show the required receiver. Searches accept original names, emitted names and alternate paths. Opening the inspector from a script follows its registered helper reference.
- Added **Copy type alias** for existing DLLs. The inspector identifies the owning type from verified metadata and can copy a directive such as `using Player = global::RiskOfRain2CharacterBody;` without rebuilding. Existing controls keep their pinned DLLs. Built-in trainer generation retains the legacy layout.
- Fixed negative explicit `PlayerAt` slots selecting the local player. Invalid slots now fail before a broker call, and `game.Player` continues to select the verified local player.
- Verified the Risk of Rain 2 helper, member completion, both inspector copy actions, cache reuse and the existing **Heal survivor** control in an isolated project. The Terraria mana and reach-hook examples compiled against the installed game's metadata. These checks ran offline.
- Passed 445 Electron tests and a full Maker regression run with 956 passing and eight skipped. A native-adapter test that failed during the first full run passed in isolation and on the full rerun. Additional focused generator tests covered the final namespace and hook-path changes.
- Updated both packaged Makers in `artifacts/current` and verified all 41 first-party Electron source files in the application archive. The packaged MakerHost generated the Risk of Rain 2 helper with 76,791 methods, compiled the new example and the old pinned control, and reused the new helper on a second request.

## 2026-11-06 — Keep readable and legacy helpers in the same project

- Expanded C# Maker project storage to 1 GiB for projects with generated authoring files. A registered helper's source, symbols and member index qualify when stored alongside the matching content-addressed DLL and excluded from builds. Ordinary and runtime files still share 512 MiB. Each file is capped at 128 MiB and each helper generation at 512 MiB.
- Updated project ZIP import and export to stream project files and check each file's declared size and SHA-256 during transfer. Larger valid authoring projects can round-trip with their older helper references intact.
- Verified the full Risk of Rain 2 project on an isolated copy, including its 26 saved controls, both helper indexes, autocomplete, repeat generation and an export/import round-trip of 27 controls and 16 files. Alternating old and new helper calls against an owned Mono fixture verified dispatch and restored the original value. The full Maker test run passed 974 tests with eight skipped.
- Updated the packaged Makers, their workers and the portable player template. Backed up the existing Risk of Rain 2 project, then added the readable helper and its starter to that same project. After reopening it, all 26 original controls and the readable example compiled, both indexes resolved and a second build reused the helper. All original controls, their file registrations, the published trainer and the other projects were verified against the pre-upgrade state. The live project now has 27 controls and 16 registered files totaling 570.8 MiB.

## 2026-11-07 — Standalone YOMI Hustle practice trainer

- Added `artifacts/Yomi-Hustle-Trainer.exe`, a single Windows x64 executable. It finds the Steam game, launches it with a local Godot debugger connection, and works with mods disabled. The trainer uses the Windows .NET Framework and does not install files in the game folder.
- Added eight controls for either fighter in a local Singleplayer match. They inspect the fighter, set health or super, refill burst, air moves, free cancels and the air option meter, and toggle infinite resources. Each write checks the selected fighter and decision turn and reads back the result.
- Verified all eight controls in stock Steam build 23959498 with Ninja and Cowboy. P2's health change persisted into the next turn while P1 kept full health. Refilled depleted resources, confirmed disabled burst and invalid health input were rejected, and detached with the game still running.
- Added a PowerShell build script and usage instructions. Verified the EXE opens from a folder containing only that file and rejects an unsupported game executable.
- Verified the delivered EXE through its own window using Browse, Launch practice, the P2 selector, Set health, Inspect fighter and Detach. At 60% HP, P2 read back 900/1500 while P1 remained at 1500/1500.

## 2026-11-07 — HUSTLE turn inspection and practice controls

- Marked the Rust editions of Trainer Studio as development and testing only in the project and Rust READMEs. Use the C# and Electron editions in production.
- Added **Inspect turn** to the standalone trainer. It reads the decision tick, each local action panel, the matching fighter's queued move, and the last processed input. Verified P2 locking first at tick 0 and P1 locking first at tick 10 in a stock Ninja–Cowboy match with mods disabled.
- Verified through the trainer window that Cowboy’s `HSlash2` appeared first as P2’s preview, then as the queued move and finally as the last input. Extended **Inspect fighter** to show partial burst, air option meter, DI and perfect parry assist.
- Added burst meter percentage, free-cancel count, directional influence and perfect parry assist for either fighter. Verified partial and full burst, numeric limits, both toggles and the original controls against the stock game.
- Documented the multiplayer readiness and action exchange from the shipped game scripts. Rebuilt the single-file Windows trainer and checked the local-match guards and unsupported-build rejection.
- Verified both multiplayer lock orders with two stock game processes in a private loopback match. The receiving peer saw the first ready flag with an empty opponent move buffer, then received the move after the second lock.
- Checked early readiness in a separate private loopback test. P1 received P2’s committed `BackSlash` while P1’s panel was still unlocked, then selected `ParryHigh`. Both replays recorded those inputs.

## 2026-11-07 — Multiplayer ready and locked-move readout for YOMI Hustle

- Added a Multiplayer view with **Send ready** and **Read opponent move**. The trainer detects the local seat, sends readiness once per decision tick and checks for the opponent’s submitted move while the local action panel stays open. The player chooses their response using HUSTLE’s normal **Lock In**.
- Packaged two session scripts inside the Windows EXE. The launcher loads them from a unique temporary directory and removes the files after startup. The game uses its stock multiplayer transport and can run with mods disabled. Singleplayer fighter edits stay limited to local matches.
- Verified both player seats in private LAN matches, with the opponent locking before and after the early announcement. Both game copies recorded each actual move once, including a late parry against Cowboy’s BackSlash. Repeated Send, early local lock, turn changes and detaching before the real choice passed. The real window displayed the opponent’s locked move automatically.
- Captured the stock Steam readiness packet before its transport call. It contained the readiness method and the local side ID. Public Steam matchmaking remains untested.

## 2026-11-07 — YOMI Hustle in normal Trainer Maker and Launcher

- Restored the existing published HUSTLE project to the normal Maker workshop and upgraded it in place. Its eight original control IDs and hotkey bindings were retained. The project now has 15 editable controls, including turn inspection, fighter setup, multiplayer readiness and automatic opponent-move readout.
- Added support for verified project-file launchers in the normal Maker, Launcher and portable exporter. A packaged launcher receives the accepted game executable path. Import, publication and export retain the file reference and validate the selected asset. The HUSTLE companion owns the Godot session and exposes it to separate control runs through a current-user pipe bound to the attached game process.
- Added **Locate game** to the portable player for projects with packaged launchers. The player verifies the chosen executable, remembers its location in local player state, and uses it for launch and attachment.
- Rebuilt the normal Maker and Launcher resources and portable template. Exported the standard player EXE and an importable Maker project containing the session companion and C# client. The old mod ZIP is excluded from distribution. The earlier WinForms build has a separate output path.
- Verified the original published project, compiled all 15 scripts, reimported the actual project, and checked the normal portable footer, runtime, registered files and control settings. Headless tests covered launcher relocation, import, portable extraction, UI bindings, pipe ownership, stale process rejection and session shutdown. Maker, Launcher, HUSTLE and the trainer stayed closed during this update.

## 2026-11-07 — Full nine-game normal trainer

- Updated nine historical Terraria controls to the current distributed versions. Retained their IDs, hotkeys and order, validated all 24 Terraria controls against the current helper, and kept eleven superseded files in Maker as authoring assets. The current item giver respects item stack sizes and allows 1–500 items per activation. The singleplayer max-mana control follows the base cap of 200.
- Published the updated Terraria and 27-control Risk of Rain 2 projects. Imported, build-checked and published theHunter: Call of the Wild with its five controls. Verified the other six active projects against their source controls, accepted game executables, selected assets and Launcher publications. The archived Barotrauma predecessor and duplicate HUSTLE publication were preserved.
- Added a full normal Maker builder that snapshots the saved active library, preserves control IDs and inputs, validates each selected runtime file, and verifies the portable output before replacing it.
- Built and verified one Windows player with nine games, 190 controls and 48 runtime files. Updated the existing Downloads/gamebreaker.exe and its Maker build selection while retaining its bundle identity. The previous four-game player and library metadata were backed up before replacement.
- Compared every bundled control and asset to its saved project, extracted the final bundle using the normal player library, and verified the relocated assets. No trainer or game was launched by the build.

## 2026-11-07 — Internal menu settings and HITMAN mission stories

- Added Auto detect, DirectX 11, DirectX 12 and OpenGL (WGL) choices to Maker and Launcher for the current attachment. The status reports which renderer presented the menu or script drawing. A windowless WGL test checked the pixels, blend order, game graphics state and hook removal.
- Widened the Launcher to 1440 × 900 where the display permits it. Added three saved internal menu sizes, including a 640 × 600 default. Changing size updates the open menu and preserves the floating panel’s bounds.
- Fixed WOA NPC ESP for actors whose visible position comes from linked geometry. Markers clip to the active viewport and near plane. Losing the gameplay camera clears stale boxes and the script resumes when the camera returns.
- Added Mission story unlocks for 77 authored story instances across 21 qualified mission factory and blueprint pairs on HITMAN 3.290.1.0. Story number 0 lists the supported entries loaded in the current run. The slider selects a listed story and the checkbox sets or clears its local unlocked flag. The trainer reads back each change and rejects a selection from an earlier mission. Previously revealed notebook entries can stay visible after relocking.
- Verified 409 isolated UI tests and 1,010 Glacier fixture assertions. The script worker exercised the exported ESP and the story list, unlock and relock actions. All 33 distributed WOA controls compiled. No game or UI window was opened, and live mission presentation remains unverified.
- Rebuilt the nine-game player with 191 controls, updated its existing Downloads/gamebreaker.exe copy, and refreshed the standalone HITMAN player and editable project. The updated Maker and Launcher package is in artifacts/woa-ui-20261107. The already-running Maker kept its original package and library.

## 2026-11-07 — WOA mission restarts, named stories and fullscreen drawing

- Added attachment-scoped reapplication for 11 ability switches, movement speed and fire rate. The worker checks the current mission and player before restoring a value. Off and 100% rate resets remove selections, pausing writes suspends them, and detaching clears them. Inventory grants and story actions remain explicit.
- Fixed NPC ESP stopping during a mission restart. It clears markers while 47 or the camera is unavailable, resumes on the next playable mission, and responds to Stop while waiting.
- Fixed mission-story listing across the two WOA template generations. The catalogue contains 142 authored story instances across 31 mission factories, using English titles from the shipped localization resources. Listing works before 47 spawns and retains names for temporarily unavailable entries. Unlock and relock use the notebook’s current-run condition and verify its reported state.
- Added a named mission-story picker to Launcher, the portable trainer and the internal menu. A completed list supplies each name and its state, keyboard navigation skips unavailable entries, and changing the selection alone never writes to the game. Added migration checks for stock controls retained alongside a regenerated helper.
- Added direct detection of the supported WOA DirectX 12 presentation queue for an already-running game, including recovery after a display reset. The foreground WOA menu shortcut now prefers the internal menu. In game only keeps script drawing inside the game and reports when it is waiting for a supported frame.
- Passed 411 isolated UI tests, 1,050 Glacier fixture assertions, 12 managed persistence and write-barrier tests, and 182 instruction checks on each supported executable. Windowless GPU tests read back menu and ESP pixels, and packaged C# controls exercised restart recovery and named story list, unlock and relock. Live mission behavior remains unverified.
- Published all 33 WOA gameplay controls plus the existing Maker starter, updated its saved build selection, and verified that the other Maker projects were unchanged. Rebuilt the full nine-game trainer, its Downloads/gamebreaker.exe copy, the standalone HITMAN player and the editable project. Both desktop packages contain the verified runtime.

## 2026-11-08 — HUSTLE multiplayer lock-in display

- Added the opponent’s committed move name, decision tick, stage X/Y and position relative to the local fighter to the normal Maker trainer. Move inputs and options have separate result cards. Long values remain available in the script log.
- Added a gold ring and move label at the opponent’s lock-in position. A teal arrow shows a single submitted direction. A cross marks known targets, including Robot’s LOIC and Galvanize ground selection and Wizard’s Orb Portal target at the lock tick.
- Anchored the marker to stage coordinates through camera pan and zoom. It ignores mouse input and clears on local submission, resynchronization, tick advance or match exit. Repeated reads reuse the same lock snapshot.
- Verified rendered arrow and target pixels, turn cleanup and cached positions in an isolated Godot fixture. Additional checks covered both player seats, committed options, long Maker results and session startup and cleanup. HUSTLE and the trainer stayed closed.
- Updated the editable Maker project and both matching Launcher publications while preserving their control IDs. Refreshed the HUSTLE-only player, the editable examples and the full nine-game trainer in Downloads. The full build contains 191 controls and 50 runtime files.

## 2026-11-08 — Network methods in Trainer Maker

- Added **Inspect → Network methods** in normal Maker, with shortcuts on the project overview, Trainer workshop and Game API pages. Search by name, owner or networking system to see the available signature, source and evidence for each match.
- Added offline inspection of managed RPC attributes, ordinary method metadata, IL2CPP helper indexes and named native imports and exports. The default list prioritizes network-related symbols. A typed search also finds ordinary methods in the index.
- Added 84 verified HUSTLE script entries for the supported game build, including the active overrides, ready and move RPCs, and Steam lobby handlers. Maker checks the executable and game pack before using the catalog.
- Verified search, pagination, empty results, refresh, evidence labels and project switching. All 414 subprocess-guarded Maker and Launcher UI tests passed.
- Passed all 12 MakerHost tests and checked offline searches against the installed HUSTLE, Terraria, BATTLESHIP, Bloons TD 6 and HITMAN projects. An isolated assembly with a declared `send_account_update` RPC confirmed that Maker can find the example name when it exists.
- Updated and verified both normal desktop Maker packages. The live project library, full trainer, HUSTLE-only trainer and editable HUSTLE project match their previous file hashes.

## 2026-11-08 — Function arguments in Trainer Maker

- Added C# signature help to the Trainer workshop. Opening a call or typing a comma shows overloads and highlights the current argument. Ctrl+Shift+Space reopens the hint. Named arguments, nested calls, constructors and project helper DLLs use the editor’s Roslyn project context.
- Added an argument inspector to **Network methods**, **Game API** and **Helper inspector**. It shows argument order, names, types, modifiers, optional defaults and the return type when available. A known zero-argument method and a symbol with unavailable argument information have distinct displays.
- Added keyboard navigation for comparing Network method overloads. Game API signatures expand in place, and the Helper inspector follows the signature of the selected helper method.
- Verified all 418 isolated UI tests and 24 MakerHost tests. Checked Terraria’s 11-argument `NetMessage.SendData` in Game API and its saved helper index, along with HUSTLE’s untyped arguments and native symbols without signatures.
- Updated both normal desktop Maker packages. Verified overload selection in the packaged editor provider and argument inspection through the packaged backend.

## 2026-11-08 — Insert network methods into Maker scripts

- Added **Insert into script** to the selected Network methods overload. It inserts at the active Run, On or Off script selection, or opens a new unsaved script if no control is open. Changing projects, drafts, tabs, search or selection cancels a pending insertion.
- Added editable Monaco placeholders for each argument, with Tab and Shift+Tab navigation. A verified project helper call and its required reference form a single undo step. Unbound methods insert as commented references. A symbol with no recorded argument list explains why placeholders are unavailable.
- Kept the selected helper overload when users enter a value such as `default`. By-value argument placeholders in overloaded calls retain the compiled parameter type, and optional defaults come from the verified DLL.
- Verified all 424 isolated UI tests, 26 Release MakerHost tests and nine insertion scenarios in the bundled Monaco editor, covering actual keyboard navigation, selection replacement, escaped text, zero-argument methods, casted receivers and undo.
- Released both normal desktop Maker packages. Each package compiled the HUSTLE reference template and four Risk of Rain 2 helper examples, including the string and unsigned integer overloads filled with `default`.

## 2026-11-08 — Callable HUSTLE send_action bindings

- Added two choices to HUSTLE’s `Network.send_action` row in normal Maker. **Receive locally** applies the move through the stock receiver and sends its acknowledgement. **Send to opponent** dispatches through the current game transport using the sender’s actual player ID.
- **Insert into script** now adds an awaited C# call with four editable arguments and a single project DLL reference. Maker verifies the registered client and companion before offering an executable call.
- Extended the existing portable session to preserve nested move data, Unicode text, real numbers and signed 64-bit integers. It correlates each call with one reply and distinguishes locally applied actions from genuine opponent locks.
- Passed 426 isolated UI tests, 26 MakerHost tests and four managed network tests. The stock Godot fixture passed 78 action checks and 22 lock-display regressions, including a payload emitted by the production C# client. The transport checks used simulated peers.
- Verified real ENet delivery on localhost with two separate Godot processes. A test receiver using the stock handler’s behavior got the C# move once and returned one acknowledgement. The sender’s local action queue and ready flag stayed unchanged.
- Updated both desktop Maker packages, the editable HUSTLE project and its two publications, the standalone HUSTLE trainer, and the nine-game trainer in Downloads. The actual inserted scripts ran against a test pipe using the packaged client. All 191 existing controls and their project identities were preserved.

## 2026-11-08 — Automatic C# bindings for discovered network methods

- **Insert into script** can now generate and register a supported game’s helper from its installed metadata. The generated DLL and runtime catalog travel with the project. The operation preserves existing controls, drafts and scripts pinned to older helper versions.
- Maker resolves the selected overload against the helper and looks for a game object that can receive instance calls. It uses reachable helper properties or an initialized variable in scope, and offers a choice when several verified receivers match. A fresh IL2CPP project can search the game’s method metadata before a helper exists.
- Generated named C# methods for all 45 active HUSTLE `Network` RPC declarations, including local and opponent variants and overloads for optional arguments. The client, companion and game session use the same stock catalog. The original `send_action` bindings keep their seat and lock-in behavior.
- Verified that an automatically generated `send_account_update(int)` binding invoked the correct overload once on a Unity Mono test game’s main thread. All 427 isolated UI tests, 28 MakerHost tests and 12 HUSTLE managed network tests passed. Two Godot processes also verified actual opponent-only delivery on localhost.
- Fixed insertion after a game update. Maker checks the helper’s game inputs and regenerates an unpinned binding when they change. A regression test moved a method into a different module and verified that the original helper and control list were preserved.
- Rebuilt the HUSTLE standalone player, editable project and full portable trainer. The full trainer includes all nine games and 191 controls. The Downloads copy matches the workspace build byte for byte.

## 2026-11-09 — HUSTLE trainer connection and fighter controls

- Fixed Maker and the player reporting a successful attachment to a Steam-launched game that had no trainer session. Both now check the verified session companion and the command pipe for the exact game process before enabling controls.
- Added launch and automatic attachment from the HUSTLE project. If a Steam game is already open, the trainer offers a restart, asks for confirmation, and requests a normal close of the selected instance. Canceling leaves the match open. Startup errors now appear in the trainer.
- Fixed fighter controls that depended on guessed Godot object IDs. The session now reads the current game objects from the running scene and verifies the debugger connection before accepting commands. Tested P1 inspection and P2 health changes in a Godot fixture with different startup IDs.
- Verified both hosts detect an ordinary Steam launch and reject attachment before starting a worker. A disposable Windows game covered confirmed restart, stale process selection, preserved game on cancellation, automatic reconnection and startup error reporting. All 108 Launcher tests and 28 MakerHost tests passed.

## 2026-11-09 — HUSTLE multiplayer controls with a stock opponent

- Enabled **Inspect fighter** and **Inspect turn** in live two-player matches. Either seat can inspect both fighters. Turn inspection uses the local action panel, current synchronized tick and received network inputs. It reports opponent readiness separately from a received move.
- Made **Read opponent move** independently check for an already received current-turn lock. Repeated synchronization notifications on the same tick preserve the ready request. The trainer reports character select, stale ticks, closed panels and missing connections in the control results.
- Connected the existing health, super, DI, infinite resources and perfect parry controls to stock host setup. Starting health and meter apply to the selected seat. The three shared rules apply to both fighters. Practice-only refills and mid-fight edits now explain their scope.
- Updated the control names, inputs, script messages and cards. Tested the built-in C# scripts through a named pipe and a real Godot debugger connection. An isolated two-player scene returned both fighters’ HP, showed P2’s preview while P1’s move was still unknown, and reported a rejected mid-fight edit without changing HP.
- Verified readiness and lock-in reads with the trainer in each seat over two separate localhost ENet processes. The stock-protocol opponent received one ready signal before locking Jump. A normal turn also exposed the received BackSlash without sending an extra ready signal. The host settings fixture passed all 54 checks, and all 17 managed HUSTLE tests passed.

## 2026-11-09 — Opponent lock position, aim and directional influence

- **Send ready** now observes the opposing fighter’s stock action-receipt signal on the current decision. The stage marker snapshots the received move and position immediately, including when the trainer window has stopped polling. Choosing a move or leaving the decision removes the observer.
- Added separate move-direction, directional-influence and target cards. The on-stage readout shows the move and tick, coordinates, relative position, facing and applicable committed inputs. Targets, aim and DI use separate indicators and follow camera pan, zoom and reflection.
- **Script results** now includes the submitted move data and extra options, preserving false, zero and nested values. Lock reports can carry up to 64 KiB through the companion pipe. Oversized reports retain their summary and identify partial detail.
- Verified the marker appeared before the next trainer read with the trainer in either seat in two-process localhost ENet tests. The actual built-in C# script also displayed an up-right Jump and its independent leftward DI through a real Godot debugger connection to an isolated fixture.

## 2026-11-09 — Preview a received HUSTLE lock in the game's normal prediction

- Connected verified opponent locks to the stock prediction input for that seat, including move data, DI and other submitted options. Players can change their own candidate in the normal action panel while their lock button remains open.
- Preserved the native Show prediction toggle, match prediction setting, speed and freeze behavior. A same-frame refresh retries through the stock ghost builder when needed. The preview releases its input at turn end and preserves the ordinary hypothetical selection during same-turn cleanup.
- Added a **Game prediction** state card to **Send ready** and **Read opponent move**, with separate feedback for hidden prediction, a disabled match rule and a closed local decision. No game install or Workshop change is required.
- Tested both player seats over localhost ENet with the shipped stock ghost-building method running in an isolated fixture. Block and ParryHigh each rebuilt against the opponent's same locked Jump and direction, with no local submission or additional action packet. All 21 managed HUSTLE tests passed.

## 2026-11-09 — HUSTLE prediction in the normal Maker workshop

- Checked both packaged Maker copies through their actual launch, attach, saved-control and editor-run paths using an isolated Godot match. **Send ready** and **Read opponent move** each emitted all eight result cards, including **Game prediction**. The native ghost used the same received Jump against Block and ParryHigh while the local fighter’s action stayed unsubmitted.
- Fixed prediction and other reported state cards lingering after the attached game or memory worker exits. Maker now associates results with the selected project, attachment and script run so delayed events from an earlier session cannot repopulate its Output pane.
- Adjusted the workshop’s Output pane when HUSTLE lock results arrive so **Game prediction** is visible at the default scroll position. The remaining input and option cards stay available in the scrollable list.
- Verified fresh import of the editable HUSTLE project, compilation of all 15 controls, saving edits to the two multiplayer scripts, publishing, export, re-import and building a portable trainer. Checked the selected client and companion, including the embedded predictor, and all 45 registered HUSTLE network methods in both call directions.

## 2026-11-11 — Interactive trainer module guide

- Added an [offline HTML authoring guide](docs/trainer-module-guide.html) styled after Trainer Launcher. Its walkthrough builds a Terraria readout, explores a capped input, pairs On and Off scripts and follows a saved control into Launcher.
- Reviewed all 189 built-in controls across nine games. Each entry includes its authoring note, source files, manifest and input definitions. Added 34 case studies covering game-specific behavior, helper setup and earlier implementations.
- Checked all 139 input definitions against Maker’s input preview and compiled the walkthrough’s Terraria examples. Verified all 189 source readers, 27 Off scripts, search, filters, navigation and mobile layout in an offline browser.

## 2026-11-12 — Helpers for more game engines

- Added automatic project discovery for packaged Godot, GameMaker, LÖVE and RPG Maker MV/MZ games. **Create helper DLL** embeds resource names, locations and available IDs. The starter, both Maker inspectors and `game.Project.Find()` expose the results with the game closed.
- Added searchable native data exports and checked `ReadDataExport<T>` / `SetDataExport<T>` operations for Windows x86 and x64 games. Scripts use the exact export name and its confirmed numeric type. The helper checks the executable, attachment, section permissions and access width.
- Removed the 256 MiB executable limit from general helper generation. Fixed embedded Godot pack bytes being treated as mapped process memory. General helpers now refresh when indexed sidecar records change and retain the packaged entries after export or import.
- Verified the four project readers, generator, cache, existing native routes and starter compilation with 100 focused app tests. All 26 Maker helper UI tests passed. Verified live reads, writes and restoration of an exported variable on owned x86 and x64 processes.
- Updated the production Maker, memory workers and portable player template. The packaged Maker generated, compiled, reused and exported/imported helpers for HUSTLE (3,416 project records), Nubby's Number Factory (3,225), Balatro (292), an RPG Maker MV layout fixture and the 301 MiB THE FINALS executable. Installed-game checks ran with the games closed. RPG Maker MZ coverage used fixtures.
- Built and extracted a standalone trainer from the updated player template and ran 20 script actions against an owned test process.

## 2026-11-12 — View a locked move in HUSTLE’s action panel

- **Inspect turn**, **Read opponent move** and **Send ready** now show a received opponent move in the same native prediction while your own **Lock In** stays open.
- The opponent’s panel highlights the committed move and displays supported inputs such as jump aim and DI. The ghost uses the complete received input, including character-specific options. The trainer’s marker and card give way to the native ghost while it is visible.
- Tested both seats in a private two-client match on Steam build 23959498. Verified Cowboy’s Back Slash and Ninja’s diagonal Jump against Block and Jump, checked the on-screen aim and DI, and confirmed the chosen response reached the replay after Lock In.
- Rebuilt the editable project and portable players. Verified all three viewing commands using the scripts extracted from the exported project, including a low Block with a three-frame melee parry timing.

## 2026-11-12 — Terraria controls for joined players

- Enabled 23 controls on the local player in multiplayer. Cursor and random teleports use Terraria’s own network messages. Skip to next dawn/dusk reports that the server controls world time.
- Fixed toggle cleanup and rechecked the local player before applying each hook. The worker retries a field operation when a CLR collection interrupts lookup before a write.
- Tested all 24 controls and all ten toggle Off actions on a joined Terraria 1.4.5.8 client. A separate vanilla dedicated server confirmed player stats, item grants, teleports, a loadout switch and mining at eight tiles. [Per-control results](trainers/Terraria.Basic/MULTIPLAYER.md)
- Added a repeatable client and dedicated-server test using disposable saves. All eight checks passed on a fresh connection with the published trainer, including damage, dash, flight, reach, mining delay and the world-time restriction.
- Republished the existing Terraria project for Trainer Launcher, rebuilt the full portable trainer and updated the offline control guide.

## 2026-11-13 — Trainer validation and HITMAN contract objectives

- Updated **Complete mission objective** to list and search the loaded contract’s exits, targets and kill conditions. The player can select a single entry by its unique name or displayed code and read back its state from HITMAN. Eligible conditions that can fail later, including a required exit, can be kept achieved for the current run.
- Restored the editable 34-control HITMAN project that attaches to `HITMAN3.exe` in the local Maker library. Archived the older launcher-targeted draft with its custom scripts intact. Rebuilt the HITMAN player, editable export and nine-game portable trainer.
- Fixed three Barotrauma controls that could act on selected furniture instead of the equipment in a character’s hands. Verified equipment repair, protection and crew revival in a solo campaign.
- Fixed Risk of Rain 2’s equipment browser to use the game’s pickup catalog. All 27 published controls completed in a solo guest run.
- Fixed the Launcher worker’s architecture check so BATTLESHIP can use the supplied 32-bit Unity Mono runtime. All 15 controls ran in a solo match, and all ten commander abilities opened their targeting modes. Refreshed the workers and portable player templates.
- Fixed HUSTLE’s ready signal so the trainer waits for the final acknowledgment without resending the move. Tested both player seats in a private match and refreshed its companion, editable project and portable player.
- Updated the Bloons verifier to check all 25 release controls. Shield refill and bank collection now distinguish confirmed changes, valid no-ops and unconfirmed requests. In Sandbox the trainer restored shield from 0 to 25 and moved 6,250 from a bank into match cash. Fixed the tower-search limit in a separate local XP script.
- Added a behavioral test for all five theHunter controls using their generated helper. Ran all five in the Brightwater Flats reserve, including a measured five-unit waypoint and a confirmed full-health result.
- Added `scripts/verify-full-trainer.cjs`. Checked that all built-in scripts match source, all 191 published controls open with their saved inputs and all 218 action scripts compile. Recorded game sessions, fixture coverage and outstanding live checks in the [per-game validation report](docs/trainer-validation.md).

## 2026-11-13 — Live contract results and HUSTLE combat tests

- Verified the selected rubber-duck kill in the Isle of Sgàil results screen. The Paris contract also finished through the palace front gate. Its debrief recorded the required exit as completed, while the unscored exit card displayed its description without a check mark. [Mission results and screenshots](artifacts/trainer-validation-20261113/hitman-objectives.md)
- Made “front door” searchable for the verified Paris main gate and New York bank main entrance. Matching uses both the scene and exit IDs so a different map can reuse an ID. Updated the HITMAN player and the nine-game portable trainer.
- Added repeatable single-player HUSTLE tests for hurtbox geometry and hit timing. Cowboy’s Pommel went from a 40-damage hit to a miss and back. Ninja’s grounded Punch moved from frames 4–5 to 8–10, then back, dealing 35 damage on the first active frame each time. [Test results](artifacts/trainer-validation-20261113/yomi-combat-edits.json)

## 2026-11-13 — HUSTLE live combat editor

- Added **Edit combat boxes and timing (singleplayer)** to Maker, Launcher and the portable player. The editor follows the attack selected in the game or pins a specific move. Its canvas displays the game’s animation and lets the player drag and resize the fighter hurtbox and individual attack hitboxes.
- Added independent switches for fighter hurtbox, attack geometry and active frames. Turning a switch off restores the original values. Turning it on again reapplies that match’s saved edit.
- Tested the exported trainer in a stock Ninja–Cowboy match. Dragging and resizing changed the game’s collision objects. Moving the hurtbox avoided a 35-damage hit, extending the attack reached an opponent 80 units away, and delaying its first active frame moved damage from tick 4 to tick 8. All three switches restored the original behavior. [Live match results](artifacts/trainer-validation-20261113/yomi-combat-editor.json)
- Added projectile-local hitbox and timing edits for the selected fighter and move. Verified that two fighters’ projectiles can have different geometry and that Cowboy’s Lasso can be discovered in the stock prediction before locking in. [Projectile trials](artifacts/trainer-validation-20261113/yomi-combat-projectiles.json)
- Verified the in-flight Shuriken switch in two stock matches. Moving its hitbox 200 units upward produced a miss. Turning the override off at tick 12 restored the same projectile and hitbox, and the defender lost 60 HP on tick 16. [Same-projectile test](artifacts/trainer-validation-20261113/yomi-shuriken-in-flight.json)

## 2026-11-13 — Independent trainer recheck

- Repaired the two Bloons controls and the custom **Give Selected XP** action in the personal 24-control Maker draft. In a stock Sandbox, the custom action granted XP to the selected hero and found the last-placed hero after selection cleared.
- Fixed **Start next round** in Bloons Sandbox. The trainer now uses the game’s Sandbox round selector and waits for the spawner to confirm the chosen wave. On Logs it started round 25 and refused a duplicate request while bloons were still spawning.
- Fixed **Give Selected Hero XP** reporting success with unchanged XP in a Bloons Sandbox. Verified the game’s XP bonus on a small grant and its level threshold and remaining XP on a larger grant.
- Fixed the Unity Mono trainer runtime calling into a game’s scripting domain during shutdown. A Risk of Rain 2 guest now exits normally after a trainer detach and reattach. [Shutdown regression](artifacts/trainer-recheck-20261113/unity-mono-shutdown.json)
- Fixed the Bloons TD 6 command-line builder after a dependency change in Maker. The shipped builder now compiles and round-trips a four-control project. All 51 Builder and 423 External checks passed.
- Rechecked all 192 controls and 219 scripts in the nine-game release. Recorded game-state readbacks, expected refusals and earlier live evidence for each trainer. Verified all 478 Launcher tests and all 1,480 .NET test cases, including the 13 optional cases. [Per-trainer results](artifacts/trainer-recheck-20261113/README.md)

## 2026-11-14 — Native trainer live follow-up

- Tested all five theHunter controls through the published Launcher in a real running reserve without computer use. Injured health increased from 1100 to 1104 and then 1150; separate reads confirmed both changes. Waypoint distances, already-satisfied healing and invalid-input refusals also passed. Independently checked the evidence and restored all 254 original save files after archiving the test saves. [Live results](artifacts/trainer-live-20261114/thehunter.json)
- Fixed HITMAN's mission-story control confusing current-stage availability with notebook discovery, plus an incorrect reflected availability-property ID. The runtime now uses native notebook discovery, verifies the actual discovery latch and list membership, and preserves the authored relock setting. All 1,275 Glacier regression assertions passed. All eight Paris stories unlocked and relocked in the live game; independent native reads confirmed notebook membership, unchanged completion flags and restored relock settings.
- Clarified that HITMAN's large-weapon grants require a free carry slot. A created weapon can otherwise remain on the ground and be collected by an NPC; the outfit-legality toggle does not increase inventory capacity.
- Fixed HITMAN ESP with NVIDIA Streamline swap chains. Native presentation now resolves the official native-interface contract while preserving the game's queue identity. The published control reached successful DirectX 12 presentation in a live Paris mission. Windowless rendering, wrapper rejection, hook restoration and OpenGL regression checks also passed; no game screenshots or desktop input were used.
- Exercised all 34 HITMAN controls and independently checked the native evidence, including all 12 gun and 16 item choices. The online challenge list remains unverified because the normal connection flow stopped at consent confirmation. [Live results and exact test limits](artifacts/trainer-live-20261114/README.md)

## 2026-11-14 — HITMAN online challenge-list completion

- Fixed the challenge-list reader using HITMAN's temporary download buffer and flag instead of the committed list used by the game. A normally loaded online mission could contain challenges while the trainer incorrectly reported that the list was not loaded.
- Added regression coverage for separate active/pending lists, pending refreshes, active-list invalidation, contract/scene changes and read-only behavior. All 1,301 Glacier and 66 Apex assertions passed, including an independent primary-agent rerun.
- Verified the corrected published control in a fresh online Paris mission without computer use. All six pages returned 77 unique challenges; independent native reads matched all IDs, seven completed and 70 incomplete flags, and all 14 available progress counters. Invalid pages 0/275 and beyond-list pages 7/274 were rejected correctly.
- Closed the last live-validation gap: all 34 HITMAN controls and all five theHunter controls now have positive results within the documented test scopes. Preserved the user's newly completed online setup, left the game running, and updated the native runtime in the released trainers. [Online evidence](artifacts/trainer-live-20261114/hitman-online-challenges.json)

## 2026-11-16 — Latest ElectUI appearance in Maker and Launcher

- Updated the shared Electron UI from the adjacent ElectUI project's 16 November revision. Added Lumen, Tracer, Blueprint, Halftone and Contour, bringing the featured catalog to fifteen presets across five collections. Maker, Launcher, desktop overlays and newly exported players share the new finishes.
- Added pointer lighting, fading traces, drafting guides and dimensions, print-dot swelling and contour marks. Effects use bounded, noninteractive SVG drawing, respect motion preferences and clear on blur, scrolling, hidden windows and material changes. Retained Aqua Flow click ripples.
- Added Compact/Default/Roomy spacing, 28–56 px control heights, adjustable shadows, independent button and field corners, and warning/error colors. Existing three-field appearance saves load with defaults without being rewritten; changing a finish retains customization. Instrument now uses square slide switches and fader handles.
- Fixed search-field density padding, zero-radius field overrides, overlay corner inheritance and shadow settings that did not affect every material. Preserved native input/focus behavior and made the Appearance actions remain visible while scrolling.
- Extended the UI refresh script to target a selected existing package. Applied the update to `artifacts/rebinding-20261114` and its portable player template; retained original package files under `artifacts/ui-update-20261116/backup`. Verified 1,482 unchanged portable runtime entries and 240 unchanged desktop archive files.
- Passed 449 isolated application/UI tests plus six pointer-effect tests. Added a repeatable hidden Electron visual check: source and packaged UI each passed 63 Chromium checks and produced 35 captures, with no renderer errors. Reviewed Maker, Launcher, expanded settings, narrow layouts and overlays using owned in-memory fixtures; no game or personal library was accessed. Reports and captures are in `artifacts/ui-update-20261116/review-packaged`.
