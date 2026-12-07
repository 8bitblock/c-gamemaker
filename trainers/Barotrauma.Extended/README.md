# Barotrauma Extended

This trainer provides **28 controls** for local single-player: protection toggles, emergency recovery, adjustable supplies and ammunition, campaign money, condition-based ammo refills, and equipment repairs. It uses the installed game's compiled API; no game source, PDB files, console cheats, or game-file patches are needed.

The separate installation is named **Barotrauma Expedition Workshop**. It provides the same 28 controls under its own profile and control identities while keeping an existing Barotrauma project intact.

## Install and use

1. Keep the complete portable TrainerStudio folder together. Run `trainers/Barotrauma.Extended/Install.ps1`; it finds the game through saved profiles and Steam libraries, or asks for the executable path. It validates and compiles the controls before saving and publishing them. Prior files are backed up under `%LOCALAPPDATA%/TrainerStudio/Barotrauma.Extended/install-records` and custom controls are retained. Installation records stay outside the shared portable folder.
2. Open the bundled Maker or Launcher and select **Barotrauma Extended**. Use **Launch game**. If Barotrauma is already running normally, close it first so the launch-time bridge can load.
3. Load a single-player game, control a living character, and attach the trainer. Use the controls or their hotkeys.
4. **Browse and spawn items…** opens the picker. Search names, identifiers, or categories; select an item and a quantity from 1–20; then press **Spawn selected item**. The catalog includes loaded mod items. A successful queue response is not a guarantee that all items fit; the game can skip items if the inventory fills before processing them.
5. Quick-spawn actions also have a **Quantity** slider from 1–20. **Spawn item by exact identifier** accepts an identifier from the live catalog, including loaded mod items. **Add campaign marks — choose amount** has an adjustable amount from 1–1,000,000. Changing a value does not run the action; press **Run** to apply it.

For sharing, send the complete portable ZIP and have the recipient run `Install.ps1` after extraction. It generates scripts with their own game and helper paths. An exported `.trainer.zip` alone does not bundle this runtime. Rerun installation after moving the portable folder.

To keep an older Barotrauma project alongside a new trainer, run this from the complete portable folder:

```powershell
& ./trainers/Barotrauma.Extended/Install.ps1 -Separate
```

Select **Barotrauma Expedition Workshop** in Maker or Launcher afterward. This mode creates or updates only its separate profile; it does not import controls from the older Barotrauma project. Existing session-only custom controls can remain editable there without blocking publication of the new trainer. Repeating `-Separate` updates the same separate identity and preserves any custom controls later added to that separate profile. The default installation still upgrades **Barotrauma Extended** and retains its custom controls.

For command-line previews, add `--separate` to the Setup executable's usual `--game`, `--helper`, `--worker`, `--output`, and optional `--root` arguments. Omit `--apply` to generate and compile the preview without changing the library. Adding `--apply` keeps the normal revision checks and backups.

Launching through the trainer appends the bridge only to that child process's `DOTNET_STARTUP_HOOKS`. No global environment variable or installed game file is modified. Starting Barotrauma normally leaves this bridge unloaded. The .NET mechanism is documented in the [runtime startup-hook design](https://github.com/dotnet/runtime/blob/main/docs/design/features/host-startup-hook.md).

## Controls

| # | Option | What it does |
| --- | --- | --- |
| 1 | Inspect character and campaign | Reads health, oxygen, protection flags, visibility and campaign bank. |
| 2 | God mode | Explicit On/Off for the current living character. |
| 3 | Unkillable | Separate On/Off for the character's unkillable health flag. |
| 4 | See through walls | Turns line-of-sight occlusion off; Off returns to the game's Transparent mode. |
| 5 | Heal current character | Removes negative afflictions while preserving genetic effects and buffs. |
| 6 | Emergency recovery | Heals, restores stored oxygen and clears current stun in one game-thread request. |
| 7 | Restore oxygen | Restores stored oxygen to 100%, including while protection toggles are enabled. |
| 8 | Clear current stun | Removes the current stun without preventing future stun effects. |
| 9 | Refill held magazines and ammo boxes | Refills existing condition-based ammo containers in held equipment. |
| 10 | Refill inventory magazines and ammo boxes | Refills those containers throughout the character's bounded inventory tree. |
| 11 | Repair inventory items | Restores condition on carried equipment and nested contents. |
| 12 | Repair held equipment and its contents | Repairs held equipment and nested contents, leaving unheld inventory items alone. |
| 13 | Add campaign marks — choose amount | Adds your selected 1–1,000,000 marks through the campaign wallet API. |
| 14 | Add 1,000 marks | Small campaign-bank top-up. |
| 15 | Add 10,000 marks | Campaign supply budget preset. |
| 16 | Add 100,000 marks | Large campaign-bank preset. |
| 17 | Browse and spawn items | Searches the loaded item catalog, including mods, with quantity selection. |
| 18 | Spawn item by exact identifier | Reuses a known catalog identifier directly with a 1–20 quantity slider. |
| 19 | Spawn SMG magazines | Quantity 1–20, default 2. |
| 20 | Spawn assault rifle magazines | Quantity 1–20, default 2. |
| 21 | Spawn revolver rounds | Quantity 1–20, default 12. |
| 22 | Spawn shotgun shells | Quantity 1–20, default 8. |
| 23 | Spawn rifle bullets | Quantity 1–20, default 8. |
| 24 | Spawn coilgun ammunition boxes | Quantity 1–20, default 1. |
| 25 | Spawn railgun shells | Quantity 1–20, default 1. |
| 26 | Spawn oxygen tanks | Quantity 1–20, default 2. |
| 27 | Spawn welding fuel tanks | Quantity 1–20, default 2. |
| 28 | Spawn reactor fuel rods | Quantity 1–20, default 2. |

Each toggle has separate On and Off scripts. The interface shows the last successfully applied action; character changes or game logic can change the actual state later. Use inspection to refresh observations. Healing and emergency recovery do not revive a dead character. Emergency recovery preserves protection toggles and does not make the character immune to new damage.

Ammo refill restores existing containers tagged `handheldammo` or `ammobox`. It does not replace loose rounds that have already been consumed or reconstruct a missing magazine. Use the item picker or quick-spawn buttons for those. Inventory repair can also replenish condition-based supplies; it affects carried items and bounded nested containers, not every item in the submarine.

Disconnecting the trainer stops its scripts but does not run Off actions or undo completed changes. Explicit Off controls remain available when a toggle's last state is unknown. Stopped, failed, or timed-out actions are not reported as successfully applied. Do not automatically repeat a timed-out money or spawn action: check the game first.

## Implementation and checks

`Bridge` is a .NET 8 startup-hook DLL hosted in Barotrauma. `Client` connects scripts to its same-user named pipe and verifies the actual server PID, process start time, request identity, and response. `Tools` is the self-contained WPF launcher and item picker. `Setup` prepares, compiles, backs up, installs, and publishes the controls; without `--apply` it only prepares output for review.

The bridge accepts these exact `Barotrauma.dll` builds:

- **1.13.4.0:** SHA-256 `BF61BB1B1E0C4B225924AC4CBF023091457ACFB2802E1C32B9E022B5C023A756`.
- **1.13.5.0:** SHA-256 `4E6F3B7CCD5F81E12397E1BD489F9E14278E48C6ACA3FD5E4EC481A265D65DD5`.

The [1.13.5.0 contract review](../../artifacts/barotrauma-revalidation-20261030/bridge-contract-review.json) checked all 56 used member contracts and found identical recovered code in ten key classes, including the character, health, inventory, wallet, spawn queue and dispatcher. This is static API and code validation; live mutation behavior on 1.13.5.0 has not been tested. The evidence file is retained in the source workspace.

Actions run through `CrossThread.RequestExecutionOnMainThread`, use the game's real setters/methods and spawn queue, and check local single-player, the game screen, ownership, value bounds, deadlines, and unchanged console/achievement/campaign cheat flags. A changed game assembly requires this extension to be revalidated; this game-specific bridge does not inherit the generic field helper's automatic update eligibility.

Setup and the bridge share the exact assembly allowlist in `GameCompatibility.cs`. Setup checks it before creating output or changing a profile, and checks the game again after script compilation. An unsupported update fails with its observed hash instead of publishing a trainer that cannot connect. Stable control IDs and assigned hotkeys survive reinstallation; custom controls remain in the profile.

Requests are bounded, carry a deadline, and are checked again on the game thread. Once a spawn is accepted into the game's queue, the game owns its completion; the helper does not claim that an expired client can undo an accepted item or wallet change. A mod callback or setter can also fail after part of a multi-item action or emergency recovery has completed; completed changes are not rolled back. No arbitrary method or console-command execution is exposed through the pipe.

## Verification

Current source checks, 2026-10-31:

- 102 Setup generation assertions; with the optional real compile worker, 135 assertions and all 31 generated action/On/Off scripts compile successfully. These cover separate profile identities, disjoint control IDs, repeat installation and original-profile preservation.
- 84 bridge checks, including emergency recovery, preserving protection flags, held-only repair scope, malformed values, single-player restrictions, replay handling, and delayed-request expiry.
- 29 Client protocol checks and 34 Tools checks pass against synthetic game objects and owned pipes.
- Quantity and money bounds are validated before activation; generated requests consume the selected values.
- No live mutation or game launch was performed for these new controls. These checks establish fixture behavior and compilation, not live gameplay validation.

Run the focused tests from the repository root:

```powershell
dotnet run --project trainers/Barotrauma.Extended/Bridge.SelfTest/Barotrauma.Extended.Bridge.SelfTest.csproj -c Release
dotnet run --project trainers/Barotrauma.Extended/Client.SelfTest/Barotrauma.Extended.Client.SelfTest.csproj -c Release
dotnet run --project trainers/Barotrauma.Extended/Tools/SelfTest/Barotrauma.Extended.Tools.SelfTest.csproj -c Release
dotnet run --project trainers/Barotrauma.Extended/Setup/SelfTest/Barotrauma.Extended.Setup.SelfTest.csproj -c Release
```

Setup's self-test optionally accepts an absolute compile-worker executable and deployed helper folder after `--` to compile all 31 generated scripts without attaching to a game.

Historical checks from the original 24-control release:

- Release solution build: zero warnings and errors.
- Maker: 360 tests; Launcher host: 72 tests; launcher JavaScript: 49 tests.
- Extension fixtures: 73 bridge, 29 client, 34 Tools, and 26 Setup checks. All 27 generated On/Off and action scripts compiled successfully.
- Live read-only check on the installed game: startup hook, verified pipe server identity, game-thread inspection, and 1,283 loaded item definitions; cheat flags remained unchanged. No mutation actions were sent during this check.
- The installed inspection script also ran through the packaged worker and returned 12 character/campaign observations before detaching cleanly. All 72 Launcher tests passed again against the portable host and workers.

Synthetic checks exercise the real bridge dispatcher and protocol against disposable fixtures; UI checks use sample catalogs. They do not establish every live campaign, mod, or item interaction. Healing, money, ammo, and spawning still need a live single-player campaign check. Existing `Barotrauma.Basic` helper files remain available separately.

## Additions and fixes

- Expanded the trainer to 28 controls with emergency recovery, held-equipment repair, custom campaign money, and exact-identifier spawning.
- Added quantity sliders to every quick-spawn action and kept previous quantities as defaults.
- Preserved assigned hotkeys and stable control identities during reinstallations.
- Shared exact-build validation between Setup and the game bridge so unsupported updates are refused before installation.
- Added the exact 1.13.5.0 build after static revalidation of the bridge's API contracts and retained support for the verified 1.13.4.0 build.
- Added optional `--separate` / `-Separate` installation for **Barotrauma Expedition Workshop**, preserving the previous editable profile and publishing the 28 canonical controls under distinct stable identities.
- Added focused behavior and input-boundary checks and compiled every generated action and toggle script in an unattached worker.
