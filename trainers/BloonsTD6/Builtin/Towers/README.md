# Built-in helper tower and resource controls

These modules reference the DLL produced by Maker's **Create helper DLL** workflow for Bloons TD6. They use generated helper methods and fields; no custom Workshop plugin, client or BepInEx is involved. Start the game normally, start a single-player match and attach: the first control loads Trainer Studio's [attached IL2CPP runtime](../../../HelperRuntime/UnityIl2CppNative/README.md) into the running game.

- **Give Free Towers** takes a base tower ID and a count of 1–100. It grants real free placement charges in the current match's tower inventory. Place the towers through the normal shop.
- **Free Selected Tower Upgrade** takes a top, middle or bottom path. It passes zero cash cost to the game's upgrade manager after checking ownership, the next upgrade, crosspath restrictions and upgrade locks.
- **Give Selected Hero XP** lets the game apply earned levels and reads back the actual level and XP.
- **Refill Match Shield** tops up the shield to 1–100% of the match's existing capacity. A higher current shield is preserved.
- **Collect Monkey Banks** collects the local player's available bank income once and reports the remaining balance.
- **Instant Ability Cooldowns** has explicit enable and disable modules; **Refresh Ability Cooldowns** is a one-shot action.
- **Add Match Cash** and **Set Match Lives** use the game's own cash and health setters.
- All modules check for an active single-player match, the local player, spectator mode and races, and bound their inputs.

All eight scripts were run in a live Standard match on 31 October 2026: cash and lives changed as requested, a Dart Monkey went 1-0-0 → 1-1-0 → 2-1-0 without any cash deduction, a closed crosspath and a selected hero were refused, Obyn went from level 3 to 11, five ability cooldowns were refreshed, and instant cooldowns turned on and off.

The game numbers upgrades from zero: the first upgrade on a path has `UpgradeModel.tier` 0. The free upgrade passes that zero-based tier to `IsTowerPathTierLocked` and the tower's upgrade locks; an earlier version compared it with a one-based tier and refused every upgrade.

### Shield and bank verification

- On 13 November 2026 the Launcher restored the shield from 0 to 25 in a Hard Sandbox match on In the Loop. Pressing the control with 25 already available reported the existing shield. A refill now reports an error if the observed result falls below the requested minimum.
- The Launcher collected 6,250 from one IMF Loan bank in that match. Its balance fell to zero and match cash increased by 6,250. A second press reported an empty bank. A collection request now waits for the game to report a lower balance and reports an error if that confirmation never arrives. [Game and regression measurements](../../../../artifacts/trainer-validation-20261113/bloons-resource-verification.json)

The free-upgrade charge behavior was checked against the installed game's native file bytes, SHA-256 `CAF18ADDE5B26658F65A8D040413624886FF90BB15C789A29DED4736F6E6689C`. `TowerManager.UpgradeTower` at RVA `0xC2E8F0` calculates `upgradeCost * costMultiplier + nonUpgradeCashInvestment`; RVA `0xC2EC2D`–`0xC2EC65` skips cash deduction when that total is zero. The live run confirmed it.

`Ability.IsReady` at RVA `0xDF9E80` checks the simulation's `instantCooldowns` flag at RVA `0xDF9F19`–`0xDF9F20`, bypassing cooldown rejection when enabled. Other ability conditions still apply.

Free charges, hero XP, upgrades and cooldown flags apply to the current match. They do not add account Insta-Monkeys, Monkey Money or tower-unlock XP. Normal game save behavior may preserve match inventory and tower changes. `controls.json` provides names, descriptions, script files and the cooldown toggle's disable script for Maker import.
