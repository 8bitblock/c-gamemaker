# Trainer Studio native C++ helpers

**Create helper DLL** generates a general helper for Windows x86/x64 native executables and uses richer providers for three qualified games. No third-party game SDK or mod loader is required. Helper creation, compilation, autocomplete and project export work with the games closed.

## General helpers for other engines

Select the actual game executable and choose **Trainer workshop → Create helper DLL**. Maker creates a C# helper DLL, source, symbols, starter, and a discovery catalog with the game closed. Helper notes report scan limits and unreadable project data.

For Godot, click **Browse scenes and scripts** on the helper card; for GameMaker, click **Browse objects and rooms**. **Helper inspector** opens project helpers on **Game project resources**. Select a resource and copy its C# path or ID expression into the generated starter, below the `game` declaration. Each result also includes its original name and packaged location.

| Packaged engine | What Maker reads |
| --- | --- |
| Godot | Scene, script, shader, shader include and resource paths from the directory of an embedded or same-name PCK. `ResourcePath` supplies the logical `res://` path; `Location` retains any packaged `.import` or `.remap` suffix. Encrypted directories are reported in the helper notes. |
| GameMaker | Objects, rooms, scripts, sprites, sounds, paths, fonts, timelines, backgrounds/tilesets and shaders from standard resource tables in an adjacent `data.win`. An entry’s ID is its original index within that resource kind, including gaps. |
| LÖVE | Lua scripts and asset paths from a LÖVE runner’s fused game or same-name `.love` archive with a root `main.lua` or `conf.lua`. |
| RPG Maker MV/MZ | Named actors, classes, items, enemies, maps, switches, variables and other database entries in stock root or `www` layouts. Entries include the database ID or system slot and its JSON location. |
| RPG Maker XP/VX/VX Ace | `Game.ini` selects the RGSS generation and script table. Unencrypted standard Ruby Marshal 4.8 script tables provide ordered section names and saved IDs; loose maps, databases, images, audio and fonts are listed. Encrypted RGSS archives are identified without decoding them. Ruby code and database objects are never loaded. |
| Source / Source 2 | Matching engine modules and `gameinfo.txt`/`gameinfo.gi` identify the project. Standard VPK v1/v2 directories and loose files provide script, configuration, map, material, model and other resource names. Engine paths stay separate from their archive locations. Cross-game mounts, workshop content, manifest includes and conditional search-path expansion are not resolved. |
| Unreal Engine | Project descriptors or recognized PAK/IoStore containers identify ordinary project and packaged `Binaries/Win64` layouts. Loose assets, maps, configuration, shaders and localization are listed. Unencrypted PAK v7–15 filename directories (including v12 UTF-8 names and v13+ flat directories) are SHA-1 checked; unencrypted IoStore (`.utoc`) directories supply UE 4.26+/UE5 package names and are bounds- and cycle-checked. Conventional content roots provide `/Game/`, `/Engine/` or plugin package paths, including plugins whose `.uplugin` is packaged. Encrypted, frozen and path-hash-only indexes are reported without decoding. After attaching, `game.Unreal` reads live objects and properties; see [Unreal Engine: live objects](#unreal-engine-live-objects). |
| Ren'Py | Loose `.rpy`/`.rpyc` scripts, images, audio, video, fonts and `.rpa` archive filenames in a detected standard game directory. Archive contents and live variables are not decoded; save/cache folders are excluded. |

For Godot games launched with a separate project pack, save `--main-pack "packs/My Game.pck"` (or `.zip`/`.pcz`) under **Project overview → Launch arguments** before creating the helper. Relative pack paths follow the saved working directory and Godot's `--path` argument. An explicit pack takes priority over the embedded or same-name PCK. ZIP/PCZ indexing requires a root `project.godot` or `project.binary`; ZIP64/split archives and oversized directories are reported as unsupported. Maker reads file directories without extracting assets. Arguments for a separate launcher are not interpreted as Godot engine arguments.

Source installations with several projects need a saved `-game "project-directory"` or `-vproject "project-directory"` argument; `-vproject` takes precedence. Relative paths follow the working directory, or the executable directory when none is set. Arguments for a separate launcher do not select the game project. An invalid explicit choice reports the problem without substituting another project. For Unreal, select the actual shipping executable when several projects share a launcher directory.

Discovery reads metadata without starting games or extracting payloads. Source and Unreal catalogs retain up to 16,384 resources and read at most 32 MiB per archive index and 64 MiB across indexes; Source prioritizes scripts, configuration and maps, and Unreal keeps configuration, plugins and maps before ordinary assets. Notes identify truncation and unsupported formats. VPK CRCs/signatures and archive asset contents are not validated. These limits keep large installations usable; a listed container does not imply its contents were decoded.

```csharp
// After the generated starter creates game:
Log(game.Project.Engine);
foreach (var entry in game.Project.Find("player", count: 20))
    Log($"{entry.Kind}  {entry.Name}  {entry.Id}  {entry.Location}");
```

Type `game.Resources.` to browse the generated categories and named resources in autocomplete. The starter includes examples using resources found in your game. Names that collide after conversion to C# get distinct suffixes; copy the exact shortcut from the inspector. These shortcuts return resource entries with `Name`, `Kind`, `Location`, `ResourcePath` and `Id`.

Generation, compilation, autocomplete and inspector browsing work with the game closed. In Electron Maker, choose **Run offline** to execute the resource starter, inspect its output and test ordinary C# logic without attachment. Script inputs, project assets, output, timeout and Stop work as usual. Offline runs reject the trainer API's memory, game-runtime, adapter and drawing operations, even if a game is attached. Regular **Run** and F5 still use the attached game. Offline mode is not an operating-system sandbox for C# code.

```csharp
// Works offline with every project engine:
foreach (var kind in game.Project.Kinds)
    Log($"{kind.Kind}: {kind.Count}");
foreach (var entry in game.Project.Find("player", kind: "Object", count: 20))
    Log($"{entry.Name}: asset ID {entry.RequireId()}");

// Exact lookups, using names/IDs/locations that exist in your game's inspector:
// int objectId = game.Project.GetByName("Object", "obj_player").RequireId();
// var room = game.Project.GetById("Room", 0);
// string scenePath = game.Project.GetByLocation("res://levels/Main.tscn.remap").ResourcePath;
// var script = game.Project.GetByResourcePath("scripts/vscripts/player.nut"); // Source
// var map = game.Project.GetByResourcePath("/Game/Maps/Start");             // Unreal
```

`game.Project.Find(query, kind, offset, count)` searches names, engine paths, packaged locations, resource kinds and IDs case-insensitively. Space-separated terms must all match: `Object player` combines a kind and name, while `id:12` finds an exact numeric ID. Use `kind: "Object"` to distinguish object ID 12 from sprite ID 12. Omit the query to browse; `offset` and `count` page the results. `GetByName`, `GetByLocation` and `GetByResourcePath` require exact case-sensitive values; duplicates report an error so you can choose a unique packaged location. `RequireId()` returns an integer or explains that the resource uses a path instead.

`Location` preserves provenance, such as `project/pak01_dir.vpk!/scripts/vscripts/player.nut`. `ResourcePath` supplies the identified engine path, such as `scripts/vscripts/player.nut`; when no distinct path is known it returns the stored location. Multiple archives may contain the same engine path. The helper does not guess their mount priority; choose a unique `Location` when that happens.

The DLL carries the captured entries through export, import and portable builds. Choose **Create helper DLL** once after updating Maker, and again after a game update, to refresh the generated API. Existing helpers and edited controls are retained. The named `Resources` shortcuts are provided by the C# generator; the experimental Rust emitter uses exact project lookups.

These records describe assets and database definitions. A GameMaker object asset ID is not a live instance ID, and a Godot resource path is not a scene-tree node path. Unreal package names are not live objects (use `game.Unreal` for those), and indexed Source/RGSS scripts are not executed. Current health, object spawning, room changes and live node methods need a verified runtime mapping. Use the named memory recipe workflow below for numeric controls; the catalog does not infer writable properties from resource names.

The native catalog also contains PE sections, imports, exports, available function boundaries, strings and recognizable native type names. Use `game.FindDataExports()` to list exports in readable data sections. After attaching, use `game.ReadDataExport<T>(name)` with the exact export name and its known numeric type. `game.SetDataExport<T>(name, value)` checks for a writable data section and verifies read-back. The PE describes addresses and section permissions. The game's declaration supplies the scalar type and size. Function exports, forwarded exports and ambiguous names are excluded from this API.

The **Native type names** filter also includes a separate scan for MSVC class, struct and enum names in readable data sections. It can find names beyond the first 20,000 ordinary strings. The embedded catalog records up to 4,096 distinct names and their first observed RVAs in `typeNames`, with a 64 MiB scan budget. For qualified helpers, you can search for the full script path of a mapped member, such as `game.Player.Health` in theHunter.

The generated starter uses the class name derived from the project name:

```csharp
var game = new MyGameGame(Api); // Use the class name supplied in your starter.
Log(game.Describe());           // Offline capabilities and discovery summary.
var catalogJson = game.GetCatalogJson();
```

`Describe()` and `GetCatalogJson()` need no attachment. After attaching the matching game, `game.CheckTarget()` checks its executable identity. `game.Read<T>(recipe)` and `game.Set<T>(recipe, value)` operate on a verified module-offset, pointer-chain, or byte-pattern recipe through Trainer Studio's memory worker. Reads resolve the recipe afresh; writes perform read-back. Generic access supports numeric values and does not infer which values represent health, ammunition, or position. Supply mappings verified for your game, and recheck them after game updates.

To include named values:

1. Use **Memory scanner**, pointer search, or **Code recovery** to establish a persistent recipe and its numeric type.
2. Open **Advanced → Custom helper recipes**, choose a class name such as `PlayerValues`, and add the named value with its recipe, type, and optional bounds. **Copy recipe from saved control** can reuse a persistent memory control.
3. Choose **Save helper**, then return to **Trainer workshop → Create helper DLL**. Saved recipe changes produce a new general helper; unsaved recipe drafts are not included.
4. Use completion under `game.Recipes.PlayerValues`. For an `Ammo` value this includes `ReadAmmo`, `SetAmmo`, `AddAmmo`, `ToggleAmmo`, and `FreezeAmmo`, plus `InspectAll` for the group. Read and confirm the mapping before using a mutation.

```csharp
// After saving PlayerValues with a verified Ammo recipe and attaching:
Log(game.Recipes.PlayerValues.ReadAmmo());
```

The generated helper binds memory access to the selected executable's name, SHA-256, architecture, and current attachment. That check does not fingerprint other DLLs named by a recipe; recheck those mappings when their DLLs change. Native discovery remains offline; the general helper does not inject a game runtime or call unknown native functions. Existing recipe actions keep their normal write-pause, cancellation, and attachment checks. Operations are sequential memory accesses, and repeated executable checks can make freeze intervals longer on large files. A successful compile proves that the helper is usable C#, not that a recipe's gameplay meaning or an engine invariant has been verified.

## Unreal Engine: live objects

Helpers for x64 Unreal games add `game.Unreal`. After you attach to the running game's `Binaries/Win64` shipping executable and choose **Run**, it reads the engine's own reflection data: the name pool, the object array, classes and their properties. You work with names from the game instead of hand-made memory recipes:

```csharp
var player = game.Unreal.Player;                    // the pawn the local player controls; null in menus
Log(player);                                        // e.g. BP_Hero_C /Game/Maps/Arena.Arena:PersistentLevel.BP_Hero_C_0
foreach (var property in player!.Properties())      // reflected fields, inherited ones included
    Log($"{property.Owner}.{property.Name}: {property.Type} @0x{property.Offset:X}");

float health = player.Get<float>("Health");         // names come from Properties()
player.Set("Health", 100f);                         // writes, then returns the value read back
player.Add("Ammo", 30);
await player.Freeze("Health", 100f);                // keeps writing until Stop

float max = player.Get<float>("Stats.MaxHealth");   // step into structs ...
var weapon = player.GetObject("CurrentWeapon");     // ... and object references
int slots = player.Count("Inventory");              // TArray length; Inventory[2] reads an element
string name = player.GetText("PlayerName");         // FString, FName, enums, object paths

foreach (var enemy in game.Unreal.FindObjects("BP_Enemy_C"))   // a class and all subclasses
    Log($"{enemy.Name}: {enemy.Get<float>("Health")}");
```

- `game.Unreal.FindObjects(className, nameContains, offset, count)` lists live objects whose class is, or derives from, `className`. Blueprint classes end in `_C`. Class default objects are skipped unless `includeDefaults: true`. `GetObject(path)` selects an exact name or full path, and `Properties("ClassName")` lists a class or struct by name.
- `game.Unreal.Player` is `PlayerController.AcknowledgedPawn` (or `Pawn`) of the first `LocalPlayer`; `game.Unreal.PlayerController` is the controller itself. Both are null before a world is loaded.
- Property names match case-insensitively, like engine names. Get/Set support numeric properties (8–64-bit integers, float, double), enums and bools, including bitfield bools, of which only that bit is changed. `GetText` also reads names, strings and object references; text (`FText`), maps and sets are listed but not decoded.
- Every call re-checks that the object is still registered. A destroyed or unloaded actor raises "no longer exists" rather than receiving a write; find it again after level changes. Handles from an earlier attachment are refused.
- The first call verifies the executable's build (once per attachment) and discovers the layout. It adapts to UE 4.23–5.x: UProperty or FField properties, float or double vectors, compact or case-preserving names, and 16/24/32-byte object items. The result is cached for the attachment. Engines before UE 4.23 and builds with obfuscated or encrypted name tables are reported with the details that were found.
- Writes go through the attachment's normal checks: they are refused while writes are paused or the target is read-only, and only writable data memory is changed. They do not call engine setters, replication or Blueprint events. In multiplayer, a value the server owns is not changed by a client write.
- `AddressOf(path)` returns a property's current address for a memory control; it changes when the object is recreated. Function calls (`UFunction`/`ProcessEvent`) are not available because nothing runs inside the game.
- The experimental Rust runtime does not route `game.Unreal`. Games with kernel anti-cheat (for example Easy Anti-Cheat or BattlEye in multiplayer modes) block or flag external memory access; do not attach to them.

Verification so far: live UE 4.27 and UE 5.6 engine processes through the trainer worker (opt-in `TRAINER_STUDIO_TEST_UNREAL_PID` in `UnrealBrokerTests`), and synthetic images for each supported layout in `UnrealReflectionTests`. A shipping game build has not been exercised live yet.

Exported projects retain their generated helper assets and saved recipe definitions. Generate again after changing the game executable or saved recipes. Builds recognized as one of the three providers below still require that provider's qualified executable; the general route does not silently bypass those checks.

## Qualified game providers

| Game | Our implementation | Qualified executable |
| --- | --- | --- |
| HITMAN 3 / World of Assassination | Bundled native DLL, authenticated named pipe, engine-frame operations and native reflection | x64 3.290.1.0; original SHA-256 `0e0dc96305bf26c2d9b1d3e65c31f549987a779901fa2750d2f93cb0d4a441ef` and signing update `0a337c7979a48b1c2d2e4cf7e80a63bf634c527b6bd301dfe46db8bb7f977b52` |
| theHunter: Call of the Wild | External reads through our memory worker; living-player healing through the bundled native runtime on an engine-scheduled update | Steam build 26051119, SHA-256 `33c8306e52c5541a5b87e4af576f4149f3da0c23b36775372ec6c41adbab73ca` |
| Arma Reforger | Native binding catalog recovered from the executable; controlled-player samples through the bundled native runtime | x64 `ArmaReforgerSteam.exe` 1.8.0.13 and 1.9.0.37 (Steam build 26266485), each bound to its own SHA-256 |

These per-game native providers add build-specific player paths and engine operations. The [HITMAN trainer](../HitmanWoA/README.md) records which operations were checked in a mission. The [theHunter trainer](../TheHunterCotW/README.md) includes five editable reserve controls. Its live reserve checks and Arma's live controlled-player check remain pending.

The HITMAN signing update was qualified by full-file comparison with the retained original: all eight PE sections are byte-identical, and only the checksum and certificate differ. Each helper remains bound to its exact executable hash; the original helper must be regenerated for the updated file. Evidence is retained in `artifacts/analysis/native-game-feasibility-20261103/hitman-signing-update-equivalence-20261104.json`.

## The Binding of Isaac: Rebirth

For the analyzed Steam build (app 250900, build 26836484, x86 `isaac-ng.exe` SHA-256 `527a575957b20371bb1a03d5983f1c5417728fc554649069131b3b72f3764597`), **Create helper DLL** adds a typed Isaac API to the general native helper. Recipes, data exports and the static catalog stay available on the same class.

- `game.Player`: `Coins`, `Bombs`, `Keys`, `HasGoldenKey`; `MaxHearts`, `Hearts`, `SoulHearts`, `EternalHearts`, `BlackHeartMask` (half hearts); `Damage`, `FireDelay`, `ShotSpeed`, `Range`, `Speed`, `Luck`, `CanFly`; `ActiveItem`, `ActiveCharge`, `BatteryCharge`, `GiveActiveItem`, `ChargeActiveItem`; `Trinket`, `SecondTrinket`; `GiveCard`, `GivePill`, `ClearPocket`; `InvincibilityFrames`; `GetCollectibleCount`, `SetCollectibleCount`, `OwnedCollectibles`; `RefreshStatsAsync`; read-only `Character`, `CharacterName`, `PocketItem`. `game.GetPlayer(1..3)` reaches co-op babies.
- `game.Items`: collectible, trinket and card names, descriptions and maximum charges read from the running game, with `FindCollectibleId("The Book of Belial")`-style lookups.
- `game.ReadPlayer()` and `game.TryReadPlayer(out var player, out var reason)`; `game.Floor`, `game.IsRunActive`.

How it works: the Steam executable's code is encrypted on disk (SteamStub). The layouts were read from the decrypted code of the running game: the `Game` global (`isaac-ng.exe+0x21A1F4`), the player manager vector (`Game+0x8A2C`), the `Entity_Player` fields used by the game's own pickup, heart, damage and stat-evaluation functions, and the item config tables (`[isaac-ng.exe+0x21BCFC]`). Every access verifies the executable, finds the player again and checks its `Entity_Player` vtable and entity type. Nothing is injected and no game function is called. Writes follow the game's own limits: pickups 0–99, even `MaxHearts` with `MaxHearts + SoulHearts ≤ 24`, no hearts for The Lost, and no change that would leave the player with zero health. `GiveActiveItem` updates the item count and active-item state the way a pickup does, and the HUD reloads the icon. Stats (`Damage` … `CanFly`) are recalculated by the game when items change, so write them again or in a loop to keep them. `SetCollectibleCount` gives an item's effect through the game's own stat recalculation, but not its pickup bonus or costume.

Other Isaac builds (an update, Afterbirth, Afterbirth+ or Repentance) get the general helper with a note explaining why `game.Player` is missing. Verified on 25 November 2026 against the running game: helper generation, starter compilation and completion, live reads of every snapshot value and all item names, and a reversible coin write.

## Create and run a qualified game helper

1. Open the game's Maker project and select `Retail/HITMAN3.exe`, `theHunterCotW_F.exe` or `ArmaReforgerSteam.exe`.
2. Choose **Trainer workshop → Create helper DLL**. Maker generates a DLL, source, symbols, API index and starter with a portable `trainer-helper:` reference.
3. Compile and explore completion with the game closed. Exported projects retain their helpers and source.
4. Start the game normally, load a mission/reserve and attach Maker. Use the generated starter's class name and `game` variable.

Choose **Create helper DLL** once after updating a game's helper. Older capability manifests require regeneration. Old artifacts and saved controls are retained; the new helper refreshes its prerequisites, methods and available-operation index.

For HITMAN and Arma Reforger, the first live runtime call loads `TrainerStudio.NativeGameRuntime.dll` from Trainer Studio's private cache into the attached process. theHunter loads the same component on its first healing call; ordinary player reads remain external. The runtime is bundled with Maker and new portable trainers. Initial attachment requires writes to be enabled. Once initialized, read requests can run while writes are paused. The DLL remains loaded until the game exits. No files are installed in the game directory, and there is no SDK/Editor/SMF installation step.

If an older Trainer Studio runtime is already loaded, restart the game after updating Trainer Studio. A failed or interrupted initialization is not blindly replayed. A new game executable must be qualified again; changing the recorded hash cannot make old layouts safe.

## HITMAN: our engine runtime

The 5 November 2026 [HITMAN trainer](../HitmanWoA/README.md) adds live validation
of player/camera inspection, the invincibility flag, scene-bound player
movement/facing and entity inspection. It fixes missing interface metadata
and dynamic player/camera IDs absent from the general entity map. This does
not establish live acceptance of every string/vector/color setter or pin effect.

On the qualified local player, `trainer.NoReload` controls the firearm magazine setter and `trainer.InfiniteAmmo` controls reserve ammunition. Owned firearms expose `trainer.LoadedRounds` and `trainer.MagazineCapacity`. A refill accepts the current capacity. `trainer.MagazineSaves` counts protected magazine decreases during the active selection.

`trainer.NoDetection` switches NPC perception into the engine's deaf-and-blind path and routes 47 through the authorized-area check for restricted and hostile zones. Enabling or disabling it asks the game to evaluate 47's current zone again. `trainer.FreezeNpcAi` controls the actor manager's behavior switch. The read-only `trainer.FreezeNpcAiApplied` reports when the engine has applied it. The legacy `trainer.AiHidden` field still exposes 47's hiding state for existing custom scripts.

`trainer.PlayerSpeed` scales 47's ordinary horizontal movement proposal from 0.5 to 3.0 before collision processing. Set 1.0 to restore normal movement. `trainer.PlayerSpeedSteps` counts proposals scaled by the active selection.

`trainer.CameraUndetected` makes security cameras lose sight of 47 and filters the camera manager's cached visibility query. `trainer.CameraChecksFiltered` counts these filtered queries. Read `trainer.CameraEvidence` for existing footage, or set it to `false` to invoke the registered recorders' Erase action and verify the resulting state. `trainer.UnrestrictedCarry` applies to outfit-based item classification across the mission. `trainer.NoSpread` controls projectile spread. `trainer.FireRate` accepts a multiplier from 0.25 to 5.0 for 47's supported firearms. A value of 1.0 restores normal timing. The legacy `trainer.RapidFire` switch selects 2.0 or 1.0.

`trainer.InventoryGrant` accepts an installed catalog item's repository ID and returns a receipt. Each Set submits one request to the local player's inventory factory. Poll `trainer.InventoryGrantStatus` in the same player snapshot as the receipt to distinguish queued, observed and unconfirmed outcomes. The normal Maker controls supply named dropdowns. `trainer.Disguise` accepts `nearest` and reads back the common name of the outfit worn by 47. `trainer.LethalShots` and `trainer.NoWeaponKick` control qualifying player-fired hits and firing recoil.

Qualified pickup snapshots add `trainer.ItemName` (`ZString`),
`trainer.ItemAvailable` (`bool`), `trainer.ItemStatus` (`ZString`) and
`trainer.ItemPosition` (`SVector3`). Only the position accepts writes, through
the item's linked geometry and qualified spatial setter. Ownership, pickup,
physics, destroyed state, geometry identity and scene identity are checked
again immediately before dispatch. The provider neither creates inventory
items nor moves carried items. These names work through the existing
`GlacierEntity.Get<T>` / `Set<T>` API and do not expose native pointers.

The native runtime uses verified frame-delegate registration and engine reflection from the qualified executable. Operations run through the engine's frame callback. The implementation does not assume that the window thread is the simulation thread and does not use the former Editor WebSocket server.

```csharp
var access = game.Describe();
Log(access.Message);
if (access.Ready)
{
    var player = game.Player.Inspect();
    Log($"{player.Name}: {player.Type}");
    foreach (var property in player.Properties)
        Log($"{property.Key} = {property.Value}");

    var page = game.Entities.List(filter: "ZActor", offset: 0, count: 50);
    foreach (var entity in page.Entities)
        Log($"{entity.Id}: {entity.Type}");
}
```

Available operations include current Player/Camera access, paged entity browsing, reflected property reads, qualified numeric/bool/string/vector/color setters and world `Position`/`Transform` access. Position/rotation writes require a rigid unit-scale entity; general world-scale changes, shear and mirrored transforms are rejected before mutation. Non-unit transforms remain readable. Use actual names returned by `Inspect()` or `Properties` with `Get<T>(name)` and `Set<T>(name, value)`. Changes use the engine setter and read-back. Rotations use radians. No health/ammo member names are invented.

`ZString` writes use the engine's string allocation, reference-counting and release paths, accept at most 16,000 UTF-8 bytes and reject embedded NUL characters. Structured writes support `SVector2`, `SVector3`, `SVector4`, `SColorRGB` and `SColorRGBA`, represented by `GlacierVector2/3/4` and `GlacierColorRgb/Rgba`. Their components must fit finite float32 values. An actual reflected `m_PrimitiveScale` property with the qualified vector type can use its own engine setter; that property is distinct from general world or collision scaling. Arrays, matrices, pointer-bearing structures and unqualified accessors remain unsupported for writes. Some other direct values remain inspectable as bounded raw bytes.

`InputPins` and `OutputPins` list current pin IDs (`~` followed by eight hexadecimal digits) whose connected invokers support no payload. Call `SignalInput(pin)` or `SignalOutput(pin)` with a listed ID, or an engine pin name you already know; names are resolved using the verified engine hash. Original pin names are not recovered. The returned `DispatchCompleted` means the engine dispatcher returned; `Confirmed` remains false because the resulting gameplay effect is not verified. Calls are submitted once. Payload-bearing or mixed unqualified connections are rejected before dispatch. Entity display names remain type/ID labels, not recovered Editor scene names.

Player and Camera resolve again on every request. An explicit entity selector carries its logical ID and `SceneGeneration`; it resolves the current matching entity rather than retaining a pointer. Scene changes invalidate old selectors. Logical IDs may refer to replacement instances, so a selector is not a lifetime-pinned object handle. Selectors produced by the former Editor transport must be obtained again through `Inspect()` or entity browsing.

The connection checks the owning process, process start time, a private session token, protocol version and request ID. The runtime verifies its executable and instruction mappings. Requests have size limits and deadlines. Queued mutations check cancellation/disconnection immediately before dispatch, and mutations are never automatically retried. Pause/detach cancels active native requests and waits for their worker scopes and pipes to close before acknowledging; a five-second drain timeout reports failure while writes remain paused. A call already executing cannot be recalled by pausing writes; interruption after sending can leave its outcome uncertain. Inspect before repeating such a request.

## theHunter: reads and living-player healing

The helper resolves the current `CPlayer` and `CCharacter`, validates expected vtables, and exposes nine read-only properties: `Health`, `MaxHealth`, `HealthRatio`, `Visibility`, `PlayerNoise`, `BackgroundNoise`, `PositionX`, `PositionY` and `PositionZ`. `HealTo(short health)` and `RestoreHealth()` add explicit write operations on `game.Player` and `game.Player.Character`.

```csharp
if (game.TryReadPlayer(out var player, out var reason))
{
    Log($"Health: {player!.Health}/{player.MaxHealth}");
    Log($"Position: {player.PositionX}, {player.PositionY}, {player.PositionZ}");
}
else Log(reason);
```

To heal, call `var healed = game.Player.RestoreHealth();` or `game.Player.HealTo((short)requestedHealth)`. The target must be living, the request must not lower health, and the requested value must fit the current minimum/maximum health constraints. Damage, death, revival and maximum-health changes are excluded. Noise, visibility, position, currency and progression remain read-only or unavailable.

Healing calls the actual engine setter, which updates both current and previous health. The runtime installs one compare-checked pointer replacement in the qualified `CPlayer` update vtable, preserves the original update call, and services a bounded request on the verified local player's engine-scheduled character update. It verifies the caller, reciprocal character/player relationship and native layouts before dispatch. This is not a window-thread callback or a raw field overwrite. No code prologue is patched and no third-party hook library is used. The runtime remains loaded until process exit. Read-back confirms the immediate setter result; later game activity can change it again.

Prefer grouped `ReadPlayer()`/`TryReadPlayer()` samples when reading several values. Each individual Player property performs a complete sample and executable identity check. This is inspection access rather than a per-frame API. Reads check player identity before and after but are not atomic simulation snapshots. Main menus/transitions can have no player. `TryReadPlayer` reports recognized unavailable-player states; broker read failures and authorization errors still throw. Coordinate units and origin remain unqualified.

## Arma Reforger: Enfusion bindings and player inspection

Select the retail `ArmaReforgerSteam.exe` and choose **Create helper DLL** after updating the game. Maker checks the SHA-256 and builds a fresh helper for the selected executable. Versions 1.8.0.13 and 1.9.0.37 have separate registration and player layouts.

In a Reforger project, click **Find Arma data** to browse the installed game directly. Type an item name such as `M16-A2`, paste a GUID or search a resource path. Use **Items** for item prefabs. The resources filter covers the remaining assets in the installed databases. A resource name includes the GUID and path, for example `{3E413771E1834D2F}Prefabs/Weapons/Rifles/M16/Rifle_M16A2.et`. When add-ons share a GUID, the finder keeps each source visible. Reopen or reindex the finder after a game or add-on update.

For 1.9.0.37, search `player arrays` to see the registered definitions for `PlayerManager.GetPlayers`, `GetAllPlayers` and `GetDisconnectedPlayers`. All three take an output array of integer player IDs. The finder displays their signatures and wrapper RVAs offline. Current roster values depend on the running session. [Bohemia Interactive's PlayerManager reference](https://community.bistudio.com/wikidata/external-data/arma-reforger/ArmaReforgerScriptAPIPublic/interfacePlayerManager.html)

On 1.9.0.37 the generated DLL also contains a catalog you can query with the game closed. For a project named Arma Reforger, the following snippet finds the registrations for a specific type and method. Use the class name shown in your generated starter if your project has a different name.

```csharp
var catalog = new ArmaReforgerCatalog();
foreach (var binding in catalog.FindBindings("IEntity.GetOrigin"))
    Log($"{binding.DeclaringType}.{binding.Name}: 0x{binding.WrapperRva:X}");
```

`FindTypes` and `FindBindings` accept a case-insensitive query, a zero-based offset and a page size of 1–200. An empty query lists all entries. In the Maker inspector, filter by **Enfusion types** or **Enfusion bindings** to browse the same executable evidence. Bindings whose owner could not be established have a null declaring type. The RVA identifies the observed wrapper for this build.

Use the generated game class after attaching to a loaded world.

```csharp
if (game.TryReadPlayer(out var player, out var reason))
{
    Log($"Player {player!.PlayerId}: {player.Name}");
    Log($"Origin: {player.Origin.X}, {player.Origin.Y}, {player.Origin.Z}");
}
else Log(reason);
```

`Describe()` reports initialized runtime capabilities. `ReadPlayer()` returns one fresh controlled-character sample, and `TryReadPlayer()` reports recognized missing-player states without selecting an arbitrary entity. `game.Player.PlayerId`, `.Name` and `.Origin` each request a fresh sample; use `ReadPlayer()` to obtain related values together. The player ID is an engine value, not a retained object handle. The name may be empty. Authorization, malformed layouts and transport failures still throw.

The runtime checks the exact executable, loaded instruction anchors, game/controller/character vtables and expected getter. It preserves the original game update through a compare-checked vtable-slot replacement and services bounded requests only from the qualified engine caller. No engine object pointer crosses the broker or survives as a helper handle. The entity origin is sampled through its native getter; coordinate units and an atomic snapshot across other engine threads are not established.

This initial provider is read-only and restricted to the qualified controlled-character class. Health/ammo edits, teleportation, arbitrary Enforce script execution and general method calls are unavailable. It uses no Workbench plugin, external game SDK, mod loader or game-folder files. The native DLL and callback remain loaded until process exit. Static qualification and owned-process tests do not replace live-game acceptance.

## Build and validation

- The three native backends are in `trainers/HelperRuntime/NativeGameRuntime`. Build and test with `scripts/Prepare-NativeGameRuntime.ps1 -Test`; this runs transport, backend-selection, Glacier, Apex and Enfusion owned fixtures. The compiler is MSVC and the platform API is the Windows SDK; no game SDK is downloaded or linked. Users of packaged Maker need neither compiler installed.
- `python scripts/check-native-runtime-static.py --hitman <absolute-HITMAN3.exe> --hunter <absolute-theHunterCotW_F.exe> --reforger <absolute-ArmaReforgerSteam.exe> --output <report.json>` checks executable hashes and every literal instruction anchor in the backend sources and theHunter client against PE file bytes. It never executes the targets. This byte check complements the retained ABI and ownership investigation; it does not prove live behavior by itself.
- Static inspection uses our PE/Iced-based code recovery. External reverse-engineering applications are not required by the shipped helper workflow.
- Native transport and engine-backend tests use owned fixtures. C# tests cover connection identity, cancellation, uncertainty, attachment preparation, helper generation and script-worker authorization.
- `scripts/verify-native-game-helpers.cjs` runs Maker's actual generation, compilation, completion, reuse and export/import workflows in an isolated library, including compilation and completion of the new write/pin APIs. Its allowed RPC list excludes launching, attaching and running games.
- `scripts/verify-enfusion-helper.cjs` checks Reforger generation, compilation, completion, cache reuse and export/import. On 1.9.0.37 it also executes catalog queries from the imported DLL with the game closed and checks the returned registration against the selected executable.
- `node scripts/verify-general-native-helper.cjs --host <absolute-MakerHost.exe> --game <absolute-native-game.exe> --output <absolute-report-directory>` verifies general-native generation, typed recipe compilation, completion, catalog filters, reuse, and export/import in a disposable library. The RPC allowlist excludes game launch, attachment, and script execution; the report also checks that the executable is unchanged.
- Static evidence and fixture results establish the implemented boundaries; they do not establish live behavior in the installed games. No installed game was launched or modified during implementation.
