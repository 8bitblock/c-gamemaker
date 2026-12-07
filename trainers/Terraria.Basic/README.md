# Terraria Basic trainer (worked example)

For the current **Terraria** trainer in Launcher, see the [joined-client controls and test results](MULTIPLAYER.md). The scripts below are earlier authoring examples.

Small script controls that show how to write a trainer for a .NET game in Trainer Maker. Each script is self-contained and commented. Read `scripts/InspectPlayer.csx` first. Every other script reuses its three building blocks.

> **Status: works on Steam Terraria (32-bit).** `Terraria.exe` is an x86 .NET Framework game. Managed field actions for x86 games go through an x86 build of the trainer worker (`workers\memory-x86`), so keep the portable folder complete. On 2026-10-28, `InspectPlayer` and `HealToFull` ran against the live game through the script worker and completed.

## Faster: the one-click helper DLL

In `launcher/Trainer Maker.exe`, open the project and click **⚡ Create helper DLL**. Maker reads Terraria's metadata and finds `Main.player[Main.myPlayer]` for you. It compiles a typed helper and offers **New control from helper**:

```csharp
var game = new TerrariaGame(Api);   // the class name follows your project name
var me = game.Player;               // the real local player, never Main.clientPlayer
me.statLife = me.statLifeMax2;      // heal
game.Main.time = 53940;             // world statics live under game.Main
```

Type `me.` or `game.Main.` in the editor to browse all 1,056 player and 581 world values. The scripts in this folder show the same operations written out with explicit recipes, which explains what the helper does for you.

## How a trainer fits together

```
Game profile (Terraria.exe path, SHA-256)
 └─ Controls ── each one is a button, toggle, slider, watch, or C# script
      └─ Publish to Launcher ── Launcher shows the controls, hotkeys, and ReportState values
```

| Control kind | What it does | Use it for |
| --- | --- | --- |
| `Button` / `Toggle` / `Slider` / `Watch` | Writes or reads one raw address recipe | Native games with stable module offsets or pointer chains |
| `Script` | Runs the **On / action script** once | Almost everything in a .NET game |
| `ScriptToggle` | Runs the On script, then the **Off script** on the next press | Things that stay changed until undone |

## Anatomy of a script

Scripts are C# scripts (`.csx`) compiled by Roslyn inside `TrainerStudio.ScriptWorker`. `System`, `System.Threading`, `System.Threading.Tasks` and `TrainerStudio.Core` are already imported. These globals are in scope:

| Global | Purpose |
| --- | --- |
| `Managed(ManagedFieldRequest)` | Find a .NET field by name, then read, `Set`, `Add` or `Toggle` it during one short pause, with read-back. No address leaves the worker. |
| `Read<T>` / `Write<T>` / `Resolve(AddressRecipe)` | Raw memory access for module-offset, pointer-chain and pattern recipes. |
| `Inputs.Get<T>("key")` | Values from the control's inputs, captured when the control is activated. |
| `ReportState(key, label, value, subject)` | Shows an observed value in the Launcher and overlay. Reuse the same key to update it. |
| `Log(...)` | Writes to the Script results pane. |
| `Cancellation`, `Delay(ms)` | Respect Stop and the script deadline. |
| `Api` | The same operations as an `ITrainerScriptApi`. Pass it to helper classes such as `new TerrariaHelper(Api)`. |

## Managed recipes: naming a field instead of finding an address

A .NET game's objects move around as the garbage collector runs, so a raw address found today won't work after a restart. A `ManagedFieldRecipe` names the field instead. The worker looks it up each time, checks every declared type on the path, and refuses if anything changed.

`Main.player[Main.myPlayer].statLife` looks like this:

```csharp
new ManagedFieldRecipe
{
    Module = "Terraria.exe", TypeName = "Terraria.Main",
    StaticField = "player", StaticFieldType = "Terraria.Player[]",        // static root
    FieldPath =
    [
        new() { Kind = ManagedFieldStepKind.ArrayElement, ElementType = "Terraria.Player", ElementModule = "Terraria.exe",
                Selector = new() { Kind = ManagedElementSelection.Index, Index = me } },   // [myPlayer]
        new() { DeclaringModule = "Terraria.exe", DeclaringType = "Terraria.Player",
                Name = "statLife", FieldType = "System.Int32" }                            // .statLife
    ],
    ValueKind = ValueKind.Int32
}
```

Booleans use `ValueKind.UInt8` with `IsBoolean = true`. `double` is `Float64`. A recipe can contain at most one array or list step.

## The controls

| Script | Kind | Shows you | Suggested hotkey |
| --- | --- | --- | --- |
| `InspectPlayer.csx` | Script | Read-only recipes, a guard, `ReportState` | none |
| `HealToFull.csx` | Script | Reading one field and `Set` on another | Ctrl+Shift+F1 |
| `RefillMana.csx` | Script | The same pattern with different fields | Ctrl+Shift+F2 |
| `AddMaxLife.csx` | Script + input | `Inputs`, `Add`, and `Minimum`/`Maximum` bounds that refuse without writing | none |
| `SkipToNextPhase.csx` | Script | Changing world statics safely, with a single-player guard | Ctrl+Shift+F3 |
| `ItemRangeToggle.csx` | ScriptToggle | Add 15 tiles to one item's reach and restore its original bonus | assign a convenient hotkey |

`AddMaxLife` needs one control input: key `amount`, Number, Int32, default `20`, minimum `1`, maximum `400`.

## Extra reach for one item

For the generated helper reference starting `9c595a12...`, [ItemReachFromSlider.csx](scripts/ItemReachFromSlider.csx) is an attach-only alternative. It keeps the input in one `Inputs.Slider<int>` declaration and accesses `Main.mouseItem.tileBoost` through a managed field recipe, avoiding unsupported generated object getters. Pick up the tool or block stack on the inventory cursor, run the script, then return the item to the hotbar. Apply separately to other tools or stacks.

This script **sets that item's reach bonus**, replacing any built-in bonus; repeated activations do not add cumulatively. The log records the previous value. It does not provide player-wide reach, and item reinitialization or reloading can restore normal item stats. It compiles against the exact `9c595a12...` helper in the delivered Maker; live extended mining and placement have not been verified.

For a persistent player-wide toggle, use [Terraria Persistent Range](../Terraria.Range/README.md). The script below is the earlier per-item alternative.

`scripts/ItemRangeToggle.csx` works with the existing `TerrariaBasicGameHelper.dll` whose reference starts `trainer-helper:6d065b0e...`. Paste the full script into both sides of a ScriptToggle. Keep `const bool enable = true;` in On, and change it to `const bool enable = false;` in Off. Compile both and save.

1. Load your world and pick up the desired tool or block stack so it is attached to Terraria's cursor.
2. Run On, preferably using the control's hotkey. Put the item back into your hotbar and use it.
3. To undo, pick up that same item on the cursor and run Off, then put it back.

This changes `Main.mouseItem.tileBoost`, preserving the item's built-in bonus and adding 15 tiles. It affects that item instance, not every item the player uses. Apply it to one item at a time. Terraria can reset item stats when reinitializing or replacing an item.

The original bonus is retained in the script worker between On and Off. Off checks the attached session, item type, prefix and range; it cannot distinguish two otherwise identical items, so select the same item yourself. Do not restart the script worker between On and Off. If its backup is lost, put the item back in inventory, Save & Exit, restart Terraria, and reload your character. Character saves do not persist `tileBoost`, and deserialization reconstructs normal item stats. Do not change items while either short script is running.

## Range investigation — 2026-10-29

- The exact helper DLL has SHA-256 `6d065b0e88a521b94caa1fc97ab70ad3ec4c9b78343b355670c3ebba22fba8f1`. Static inspection found `TerrariaBasicPlayer.set_blockRange` at token `0x060006be`; it routes to one brokered write. REA evidence: `ev_b961dd85484122dcaad0c02a1613c809c1c1a2516febdc31c11f12d69e063250` (identity) and `ev_68ff4c3a6c31444a868ae7f73997091463141f6d7f31e333c70bf6e75a05c057` (members).
- Installed Terraria is 1.4.5.8, SHA-256 `960a03bff6050cf7be16dfc1a7b19e10fc2c4f8f835a6a3b135a50dd9e6ba2f3`, MVID `2c29f6c3-4bd9-4add-9c58-da159804e083`. Identity evidence: `ev_de624f98ea26199e1c1f33434468ace0e72a2ecc094c01ae91a24693c66ffdc1`.
- Static CIL inspection shows `Player.ResetEffects` (`0x06000942`) resets `blockRange` to zero at `IL_0baf`. `Player.Update` calls it at `IL_2006`. `tileRangeX/Y` are reset too; their base fields are readonly. A one-shot assignment to any of these current-range values cannot maintain extended reach.
- `Player.PlaceThing_Tiles` reads the held item's `tileBoost` at `IL_002d` and adds `blockRange`. `Player.IsTargetTileInItemRange` also uses `tileBoost`. Stores to `tileBoost` were found in item initialization/reset methods, not the player update. `ItemSlot.MouseItemSwap` swaps references, and `Item.Clone` uses `MemberwiseClone`, preserving this field when moving the item back into inventory.
- The current helper lacks an item `tileBoost` property and inventory traversal would require two collection selectors, beyond the current recipe limit. The script uses the existing public managed API and the direct `Main.mouseItem` root instead. No DLL rewrite is required.
- The script is an alternative for one item, not an implementation of a persistent player-wide toggle. Static inspection establishes the reset path and replacement field's use; live placement/mining with this script has not been verified.
- Both On and Off variants compiled against the exact helper DLL using the app's script compiler and reference resolver. Fourteen offline execution checks passed, including nonzero baseline restoration, repeated On, mismatched item/session, empty cursor, failed-write recovery, and range changes between reads and writes. The temporary harness is in `.cache/terraria-range-check`; it uses simulated game state and does not access the running game.

## Adding them in Maker

1. Open the **Terraria** project.
2. In **Control builder**, set **Control name**, choose kind **Script**, and paste the file into **On / action script**.
3. Click **Compile**. Add a hotkey if you want one, then **Save control**.
4. Use **Attach for testing** and **Run script** to try the control. Then **Publish to Launcher**.

The existing `health` button in the Terraria profile only logs "Hello from Trainer Studio". It is the default placeholder, and you can delete it.

## Built-in helper modules (`Builtin/`)

`Builtin/controls.json` lists the 34 controls shipped in the Terraria trainer. They all use the generated helper DLL (`#r "trainer-helper:…"`), so Maker records each one's exact game members and the trainer re-finds them after a Terraria update. Added on 2026-11-25 for Terraria 1.4.6.1:

| Control | How it works |
| --- | --- |
| Give item by name | Searches Terraria's own English item table (6,180 names, embedded from 1.4.6.1) or takes an ID, then `Player.QuickSpawnItem` in whole stacks. |
| Spawn boss | `NPC.SpawnOnPlayer` like a summoning item (both Twins; Wall of Flesh through `NPC.SpawnWOF` in the Underworld; Mechdusa through `NPC.SpawnMechQueen`). On a server, see below. |
| Spawn NPC | Name or ID from the 691-entry NPC table, `NPC.NewNPC` at the cursor or beside you, 1–50 at a time. On a server: critters and summonable bosses. |
| One-hit kill | `After("ResetEffects")` keeps melee/ranged/magic/minion damage multiplied (default x1000), crits at 100% and armor penetration at 9999. |
| Kill all enemies | Pages through `Main.npc` and strikes each active hostile NPC (`StrikeNPCNoInteraction` single-player, your own `StrikeNPC` hits on a server), so loot drops. One game-thread request per field read, so it takes a few seconds. |
| Start event | `Main.StartInvasion` (Goblin, Frost Legion, Pirates, Martians), Blood Moon, Solar Eclipse, Slime Rain, Pumpkin Moon, Frost Moon, or end them all (single-player). |
| Infinite mana / No knockback | `After("ResetEffects")` rules for `manaCost = 0` and `noKnockback = true`. |
| Enemy spawn rate | Sets `NPC.defaultSpawnRate`/`defaultMaxSpawns` (0 = no spawns, up to x20); Off restores 600/5. Single-player. |
| Teleport to spawn | Bed spawn if set, otherwise the world spawn, through `Player.Teleport`. |

Item and NPC IDs are stable across Terraria versions; the name tables are a snapshot of 1.4.6.1, and anything added later still works by ID.

Added later the same day (43 controls in total):

| Control | How it works |
| --- | --- |
| Teleport to map cursor (Ctrl+Shift+F6) | With the full-screen map open, converts the mouse position to a tile exactly like `Main.DrawMap`'s ping (`mapFullscreenPos + (mouse − screen centre) / mapFullscreenScale`), finds open space nearby with `Collision.SolidCollision`, then `Player.Teleport` (+ packet 65 on a server). |
| Teleport to map ping (Ctrl+Shift+F7) | Reads `Main.Pings._pings` (a ReLogic `SlotVector<Ping>`) and takes the newest ping's `Position`. The ping list has no typed helper members, so it reads `Value`/`Position`/`Time`/`Ticks` by name; this is the one Terraria control without a rebinding manifest. |
| Teleport to player | Server: pages the first 64 `Main.player` slots and teleports beside the named (or nearest) player. |
| Teleport to place | Dungeon entrance (`Main.dungeonX/Y`), the Underworld below you, either ocean, or space. |
| Buff presets | Exploring, boss fight, mining/building, fishing, movement or everything, 5–60 minutes, through `Player.AddBuff` with the game's BuffIDs. |
| Duplicate held item (Ctrl+Shift+F8) | Reads `Player.selectedItem` and that inventory slot, then `QuickSpawnItem` (full stack, +1 or +10). |
| Fishing boost / Fast melee | `After("ResetEffects")` rules for `fishingSkill`, `sonarPotion`, `cratePotion`, `accFishingLine`, `accTackleBox`; `meleeSpeed` and `autoReuseGlove`. |
| Instant respawn | `After("UpdateDead").respawnTimer = 0`; `UpdateDead` respawns the local player when the timer reaches zero. |

All of these work on a server: teleports use the vanilla teleport packet, buffs and items the same requests as potions and pickups, and the allow-list accepts the respawn-timer rule only after `UpdateDead` and the by-name reads only for the four ping value names.

Added 2026-11-26 (49 controls in total):

| Control | How it works |
| --- | --- |
| Infinite ammo | `Player.PickAmmo` only lowers a stack when the ammo `Item.consumable` is set, so On clears it on the ammo in inventory slots 0–57 (optionally every consumable). Off restores it wherever a fresh `new Item(type)` is consumable, so Endless Quivers and tools stay as they are. Stacks picked up into a new slot later need Off/On. |
| Reveal map | Terraria's developer `/map` command: `Main.refreshMap = true`, `DebugOptions.unlockMap = 1` (or 2 for the explored look), `refreshMap = true` again, because each write lands on its own frame and the map loop clears `unlockMap` when nothing is pending. Single-player has every section loaded; a joined client only the sections the server has sent. |
| More minions and sentries | `After("ResetEffects")` `maxMinions` / `maxTurrets`. |
| Treasure and enemy vision | `After("ResetEffects")` `findTreasure`, `detectCreature`, `dangerSense`, `nightVision`, `biomeSight`. |
| Clear debuffs (Ctrl+Shift+F9) | Reads `Player.buffType`, checks `Main.debuff[type]`, then `Player.ClearBuff(type)`. |
| Heal friends (Ctrl+Shift+F10) | Server only: packet 66 for each other living player, as Spectre armor sends it; the server and the target both cap it at that player's maximum life. |

### Network safety review (2026-11-26, against the 1.4.6.1 server code)

- A vanilla server only boots a client for connection-state errors, an out-of-range NPC slot in packet 60, or (when started with `-secure` / `secure=1`) spam. Host & Play, which Steam invites use, never passes `-secure`.
- Every request the trainer can make as a joined client has the same shape as a vanilla item's request, and `TerrariaClientAccess` checks each one before it runs. The teleport is the Rod of Discord's exact call (`Teleport(pos, 1)` + packet 65 style 1). The server re-checks summons (`MPAllowedEnemies`, `!AnyNPCs`) and critter releases (`npcCatchable`), clamps negative hit damage, and ignores tile edits in sections it has not sent you. Buffs, items, life and mana are owned by the client in vanilla, as normal play.
- Fixed: give-item requests for unstackable items could create thousands of separate world items. The world holds 400, and `Item.PickAnItemSlotToSpawnItemOn` replaces the oldest when it is full, which could delete other players' drops. Give item by name and item giver now allow at most 40 separate items per run on a server (100 in single-player); Gold coins pays in platinum.
- Secure-mode dedicated servers (`RemoteClient.SpamUpdate`) kick at more than 100 recent new projectiles (decaying by 24 a second), 100 placed tiles (18 a second), 500 broken tiles (300 a second) or 50 liquid changes. Fast melee at high speeds with projectile swords, or many shooting minions, could reach the projectile limit there.
- Server plugins such as TShock add their own anti-cheat (damage, life and item limits, summon permissions). That code was not checked.

### On a server (joined client)

The provider's joined-client allow-list (`trainers/HelperRuntime/ClrFramework/TerrariaClientAccess.cs`) only permits requests a vanilla client already sends, checked against the decompiled 1.4.6.1 `MessageBuffer`; the server then applies its own rules. 33 of the 34 controls work on a server:

- Your own stats and effects (heal, mana, max life/mana, every `After("ResetEffects")` toggle including One-hit kill, Infinite mana and No knockback), items (`QuickSpawnItem`, up to 500 per request), buffs, loadouts, and the cursor, spawn, return-portal and random teleports.
- **Spawn boss** sends the summoning item's request (packet 61): Eye of Cthulhu, Eater of Worlds, Brain of Cthulhu, King Slime, Queen Bee, Deerclops, Queen Slime, the Twins, the Destroyer, Skeletron Prime, Golem, Duke Fishron (the server's `NPCID.Sets.MPAllowedEnemies`), plus Mechdusa (-16), Moon Lord's Celestial Sigil countdown (-8) and Skeletron through the Old Man's curse (packet 51 code 1). Others explain how to summon them in play.
- **Start event** sends the event item's code: invasions -1/-2/-3/-7, Pumpkin Moon -4, Frost Moon -5, Eclipse -6, Blood Moon -10, Slime Rain -19. Ending events stays single-player.
- **Spawn NPC** releases catchable critters (packet 71) or summons the bosses above; other NPCs are single-player.
- **Kill all enemies** uses `NPC.StrikeNPC` with the local player as owner, which sends the vanilla hit packet (28). Its damage is a 16-bit value, so each hit is at most 32,767 and tough NPCs take several. One-hit kill is capped at x50 on a server for the same reason.
- **Skip to next dawn/dusk** calls `Main.Sundialing`/`Moondialing`, the Enchanted Sundial/Moondial requests; the server keeps its 8-day cooldown.
- **Enemy spawn rate** is server-side and stays single-player.

Servers with anti-cheat plugins (for example TShock) may reject large hits or client summons; a vanilla host follows the rules above.

## Terraria pitfalls (checked against the decompiled `Terraria.exe`)

- **`Main.clientPlayer` is not you.** It is a separate `new Player()`, read only by `TrySyncingInput` when `netMode == 1`. Writing to it changes nothing. The auto-generated `TerrariaHelper` uses it because it is the only direct static `Player` field. Use `Main.player[Main.myPlayer]`, which is what `Main.LocalPlayer` returns.
- **Some fields are reset every frame.** A one-shot write to these reverts in about 16 ms:
  - `Player.ResetEffects` sets `creativeGodMode = false` and `statLifeMax2 = statLifeMax`.
  - `Main.UpdateTimeRate` recomputes `Main.dayRate`.

  Before you write a field, decompile the game and search for `fieldName =` to see what else assigns it. To change max life, write the base value (`statLifeMax`), not the derived one.
- **Don't flip `Main.dayTime` directly.** `UpdateTime_StartDay` and `UpdateTime_StartNight` advance the moon phase and roll events. `SkipToNextPhase` sets `Main.time` just short of the boundary so the game makes the transition itself.
- **Guard against the main menu and multiplayer.** On the title screen `Main.player[0]` is a placeholder. In multiplayer the server owns world state.
- **Each `Managed(...)` call is its own pause.** The game keeps running between two calls, so a read-then-write sequence is not atomic. Keep the gap irrelevant, or check for it as `SkipToNextPhase` does.

## Writing your own control

For persistent player-wide mining and placement reach, choose **Toggle** and use `scripts/GlobalReachOn.csx` and `scripts/GlobalReachOff.csx`. The one-line slider creates its own input. The On script applies the shared `tileRangeX` and `tileRangeY` fields after the local player's `ResetEffects`, so changing tools or block stacks keeps the reach bonus; Off removes both overrides. `blockRange` alone extends placement, but does not extend mining in this build. Create the refreshed helper for the new static-field hook support and use its reference in both scripts. Launch the verified Steam Terraria build normally and attach. Maker loads the helper's runtime into the running game when the hook is first used, without a startup DLL or game restart. Keep the trainer attached while the toggle is active.

1. Find the field with **Discover game API**, or by decompiling (`ilspycmd -t Terraria.Player Terraria.exe`).
2. Check what else writes to it each frame (see the pitfalls above).
3. Copy `MainField` / `PlayerField` from any script here and change the name, type and `ValueKind`.
4. Choose `Read`, `Set`, `Add` (numbers) or `Toggle`. Add bounds wherever the game has limits.
5. `ReportState` the read-back value so the Launcher shows what actually happened.

## Verification

Each script was compiled with zero diagnostics against the real `TrainerStudio.ScriptWorker` `ScriptGlobals`, using the worker's import list. It was then run against a stub of the script API that applies `ManagedFieldValidation` to fake Terraria state. That run covered a normal world, the main menu (refused by the guard), and max life already at 500 (refused by bounds, no write).

Live check on 2026-10-28 (Terraria PID 15060, in a world):

- `InspectPlayer` reported life 100/100 and mana 20/20.
- `HealToFull` completed. Life was already full, so it wrote the same value back and the read-back matched.
- Direct requests also read `Main.time`/`dayTime` and browsed the 256-slot `Main.player` array.
- `RefillMana`, `AddMaxLife` and `SkipToNextPhase` were not run live, because they would change your character or world.
