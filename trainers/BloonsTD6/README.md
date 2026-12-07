# Bloons TD 6 trainer integration

The combined portable package includes the BTD6 command-line builders alongside Maker's native/IL2CPP tools. The recovered game integration targets Windows Steam build 26122510, Unity 6000.3.23f1, and IL2CPP metadata version 39. Keep the package together and start `Trainer Maker.exe`, `TrainerStudio.exe` for Classic Maker, or `launcher/Trainer Launcher.exe`. The latest local package is `artifacts/current`; earlier editions remain separate.

Available workflows:

- **Bloons TD6 - Tower and Power Workshop** in Maker and Launcher has 25 helper-backed controls. Eleven cover towers and resources, and fourteen cover powers and round controls. They run through the attached IL2CPP runtime. See [Built-in helper controls](Builtin/Towers/README.md) and [BuiltinHelpers.md](../BuiltinHelpers.md).
- [Native / IL2CPP recovery](OfflineRecovery.md) in Maker inspects compiled game files and prepares explicit memory-control/helper drafts.
- [Builder](Builder/README.md), at `trainers/BloonsTD6/builder/BloonsTD6.Builder.exe`, compiles visual controls from verified recipes, checks package round trips, and supports explicit publication and LauncherHost commands.
- [External builder](External/README.md), at `trainers/BloonsTD6/External/BloonsTD6.External.exe`, creates the separately recovered cash/life controls from exact-build guarded scripts. Pass `-Extended` to its specification generator for the **16-control Resource Workshop**: adjustable cash/life actions, budgets, percentages, conditional rescue, glass cannon, and cash-for-lives trades. The generator checks your game files before building; the new profile preserves the original four-control trainer.

Building either package uses an unattached compile worker. It does not start a game or execute the generated controls. Older prebuilt trainer ZIPs remain in their original release folders; the included tools create a package for your own game path.

## Build the read-only inspector

From the portable package root in PowerShell, replace the example game and output paths with absolute paths on your computer:

```powershell
$package = (Get-Location).Path
& "$package\trainers\BloonsTD6\New-InspectionSpecification.ps1" -GameDirectory 'C:\SteamLibrary\steamapps\common\BloonsTD6' -OutputFile 'C:\TrainerBuilds\btd6-inspection-specification.json'
& "$package\trainers\BloonsTD6\builder\BloonsTD6.Builder.exe" build --spec 'C:\TrainerBuilds\btd6-inspection-specification.json' --worker "$package\workers\memory\TrainerStudio.TrainerWorker.exe" --output 'C:\TrainerBuilds\btd6-inspector-build'
```

The generator verifies the recorded SHA-256 of `BloonsTD6.exe`, `GameAssembly.dll`, and `UnityPlayer.dll`, preserves the historical field recipes and `InspectOnly=true`, and replaces the old executable path. It refuses changed/missing game files and an existing output file. Generate immediately before building; regenerate if the game files change. The Builder output directory must be new or empty.

The build produces `BloonsTD6.trainer.zip` and evidence under the requested output directory. Import that package in Maker, select the matching local game, review and accept its build, then publish when ready. `--data-root` and `--publish` are available for intentional installation through the CLI; the example above only builds an isolated package. A successful build verifies compilation and package integrity, not live recipe behavior.

## Historical inspector evidence

The real LauncherHost executed the earlier generated visual inspection control and reported cash **1155**, lives **200**, and shield **25**, matching the user-reported paused match. Its module-rooted pointer chains resolve on each activation. Cash inspection uses the first cash-manager slot, verified as the sole active player in that single-player match; it is not a writable recipe or a co-op selector. The original process exited, and this recipe was not accepted across a restarted match. Rebuilding the package does not extend that historical acceptance.

Cash and lives use the game's `KonFuze` protected-value wrapper. The matching numeric copy is useful for diagnosis but is not a valid raw writable cash/lives target. Keep the historical inspector read-only. The separate [external trainer](External/README.md#live-verification) later passed recorded live checks using guarded updates of the complete protected state; it does not rely on simply writing these numeric copies.

Ninja Kiwi states that mods and third-party game editing can flag an account and restrict online features, including when mods do not directly affect gameplay. Use a separate test account; this task's user explicitly confirmed one before any editing test was prepared. See [Ninja Kiwi's account guidance](https://support.ninjakiwi.com/hc/en-us/articles/8174850681745-Account-Flagged-for-Hacking).

## Separate repository tools

- `Loader` and `Adapter` remain separate, unverified development source and are excluded from the portable package. They were compiled, but live native-adapter work stopped before they were loaded into BTD6. They are not required by the external trainer.
- `Probe` is a read-only developer diagnostic using the memory engine, not a general managed IL2CPP browser. It is not part of the portable BTD6 tools.
- `verified-inspection.json` is bundled historical recipe evidence, with its original test-machine path. Use `New-InspectionSpecification.ps1` to create the local-path specification instead of editing or directly building this evidence file.

Evidence is under `artifacts/btd6-verification`. `inspector-build` contains the generated source, profile, package, hashes, and import/publication report. `inspector-live-02` records the successful actual Launcher run. `inspector-live-01` records rejection by an older host binary before it was rebuilt to include the IL2CPP fingerprint fix. All actions were driven through commands and app APIs; no computer-use automation was used.

The generated definitions are snapshots. Recheck the game build and field meaning before reusing or extending them. The unverified native candidates under `artifacts/btd6-verification/adapter-build-01`, proprietary game files, and development fixtures are not portable release payloads. The dedicated Unity Editor sample's separate IL2CPP acceptance prerequisite remains unchanged.

## Additions and fixes

- Added a separate 16-control Resource Workshop with bounded cash/life challenges and single-transaction compound actions; all controls compile and package, with new combinations verified against synthetic memory fixtures.
- Restored current-built command-line generation alongside Maker in the combined portable package.
- Added an exact-build, local-path generator for the historical read-only inspection specification.
- Documented separate inspector and external-trainer workflows, actual bundled paths, and the limits of historical live evidence.
- Updated the Launcher check to verify each published workshop action and both halves of each toggle against its source. The simulated match exercised all 25 controls, including both placement modes, shield refill and bank collection. The optional live cash and lives check reads back the final balances.
- Fixed Give Selected Hero XP in Sandbox. The control applies the hero's earned-XP multiplier, runs the game's level checks, reports the resulting level and cumulative XP, and detects an unchanged or capped hero.
- Fixed Start next round in Sandbox. The control selects and starts the next numbered wave through the game's Sandbox methods and checks the spawned round. It also reports when the current wave is still spawning. [Stock Sandbox test results](../../artifacts/trainer-recheck-20261113/bloons-native-sandbox.json)
