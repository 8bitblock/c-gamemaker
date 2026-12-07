# Terraria Persistent Range — legacy separate-copy implementation

The preferred workflow is now the app's **Create helper DLL** flow against the original Steam installation. Launch Terraria normally through Steam, load a single-player world, and attach Maker or the trainer. Supported methods and hooks automatically load the bundled runtime when first used after attachment: no DLL is required at startup, no game-folder installation is needed, and an already running game can be used. **Runtime details** explains this support for the verified Terraria 1.4.5.8 build.

For a Toggle, create a new helper and keep its reference and game construction in both scripts. On declares `var amount = Inputs.Slider<int>("amount", 5, 5, 100, 1);`, then sets `game.Player.After("ResetEffects").tileRangeX = 5 + amount;` and `game.Player.After("ResetEffects").tileRangeY = 3 + amount;`. Off calls `game.Player.ClearAfter("ResetEffects", "tileRangeX");` and the same method for `tileRangeY`. These base tile ranges cover ordinary mining tools and block placement; `blockRange` alone extends placement but not the separate mining check. See [Automatic helpers](../../README.md#automatic-helpers) for the current workflow and lifetime rules.

The files below preserve the earlier separate-copy implementation as an optional legacy tool. Its `Terraria.Range.Client.dll`, scripts, and profile require its patched game copy and are not interchangeable with the newly generated helper. Normal helper generation does not use this installer or change the project's executable path.

This earlier toggle adds 15 tiles horizontally and vertically to the placement region in the verified Steam Terraria **1.4.5.8** build. Its patch leaves the separate mining range check unchanged. Use the current generated-helper workflow above for both mining and placement. The legacy script finishes immediately and its placement setting survives player updates.

## Use the installed profile

1. Save and exit the currently running Terraria.
2. Open Trainer Maker or Trainer Launcher and select **Terraria Persistent Range**. Refresh/reopen the trainer list if needed.
3. Use **Launch game** from that profile and load your world.
4. Turn on **Extended reach (+15 tiles)**. Turn it off to return to ordinary reach.

The profile targets its own `Terraria.exe` under `%LOCALAPPDATA%\TrainerStudio\Terraria.Range\versions`. Starting the original Steam executable does not load the hook. Enter a world before using the control so Terraria has initialized its range calculation. **Check extended reach** reads the current setting.

On and Off are ordinary one-shot scripts. Their full `trainer-helper:` reference is generated and registered by setup:

```csharp
Cancellation.ThrowIfCancellationRequested();
var range = new TerrariaPlayerRange(Api);
range.ExtraTiles = 15;
```

Off uses the same helper with `range.ExtraTiles = 0;`. The supported setting is 0–100 extra tiles. It starts at zero whenever this game copy starts. No item needs to be picked up or changed.

## What the hook does

Terraria clears `Player.blockRange` in `ResetEffects`, which is why writing that property once has no lasting effect. This implementation adds a small calculation to `TileReachCheckSettings.GetTileRegion` after Terraria has calculated normal reach and applied the supplied tool/block bonus. It reads the injected `TrainerStudio.TerrariaRange.ExtraTiles` field once and adds it to the two local range values.

- Existing tool, accessory and builder bonuses are retained.
- The addition applies once per range query and cannot build up over successive frames.
- Off stops adding the bonus on the next query; it does not guess or overwrite normal game defaults.
- Only the current local player in an active single-player world gets the bonus.
- Fixed reach overrides, including pylon range checks, stay unchanged.
- Game files, inventory items and saved characters are not modified by turning the setting on or off.

Setup creates a separate executable and copies the installed game's content/native dependencies into its new version directory. It leaves the original Steam installation and original trainer profile intact. Steam startup checks, the original game entry point, and embedded dependencies are preserved. The new profile uses the normal character/world save location. To return to the original setup, close this game copy and launch Terraria through Steam or the original profile.

## Build and install again

From PowerShell in this repository:

```powershell
& '.\trainers\Terraria.Range\Install.ps1'
```

Optional parameters are `-GamePath`, `-DataRoot`, `-WorkerPath`, and `-PreviewOnly`. A preview still prepares a new game copy and runs compilation/runtime checks, but does not save or publish a trainer profile. Installation takes approximately 750 MB for the separate content copy. It does not launch or close a game.

Setup accepts only original executable SHA-256 `960a03bff6050cf7be16dfc1a7b19e10fc2c4f8f835a6a3b135a50dd9e6ba2f3`. An unknown game update is rejected. It never patches the input file or overwrites an existing output. Install records include the source/output hashes, generated On/Off scripts, compilation and runtime-check transcripts, profile preview, and backups of prior library/publication data. The profile save and publication use the application's transaction support.

## Verification

- Client and setup compile without warnings or errors.
- Eleven self-test groups cover the real client DLL's script compilation, cancellation, bounded settings, broker refusals, patch structure, preserved dependencies/resources, and the injected CIL's behavior.
- The separate .NET Framework/x86 `RuntimeCheck` invokes the actual patched Terraria range method. All 25 checks passed: 0 → 15 → 0, repeated calls, item/equipment bonuses, local-player/menu/network guards, fixed reach overrides, and the 0–100 clamp. It runs without calling the game's entry point, opening a window, loading a world, or saving a character.
- The shipped TrainerWorker and its x86 resolver also passed an integration check attached only to an owned headless probe. The actual hashed helper scripts changed the real game method's bounds from ordinary reach to +15 and back, retained the setting after the script completed, and respected paused writes. The repeatable test is `SelfTest --broker`; results are retained in the installation record and `.cache/terraria-range-broker-check/current-worker`.
- Full Steam startup and manual placement still need confirmation after launching the legacy profile. Its region patch does not extend the separate mining check. The running original game cannot acquire this legacy on-disk hook without restarting into the separate copy.

The binary identity/reset-path evidence is recorded in `../Terraria.Basic/README.md`. The patch targets the verified original method token `0x06003a1a` at its post-bonus calculation boundary; it also checks the expected CIL layout and verifies the written assembly before publication.
