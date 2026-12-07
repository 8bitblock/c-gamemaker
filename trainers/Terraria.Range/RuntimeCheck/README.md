# Actual range-method runtime check

This x86 .NET Framework 4.8 console probe loads an already-patched Terraria assembly and invokes its actual `TileReachCheckSettings.GetTileRegion` method through reflection. It does not invoke Terraria's entry point, construct its game window, connect to Steam, load a world or save a character. It uses uninitialized player instances with only the needed coordinates/identity filled in. Before initializing `Main`, it redirects `Program.SavePath` to a unique unused temporary path.

Build and run on Windows with Terraria's installed XNA 4 runtime:

```powershell
dotnet build trainers/Terraria.Range/RuntimeCheck/TrainerStudio.TerrariaRange.RuntimeCheck.csproj -c Release
& 'trainers/Terraria.Range/RuntimeCheck/bin/Release/net48/TrainerStudio.TerrariaRange.RuntimeCheck.exe' 'C:\absolute\staged\Terraria.exe'
```

- Added checks for On/Off behavior, equipment/item bonuses, recalculated base range, repeated queries, local-player scope, menu/multiplayer exclusions, fixed reach overrides, and the 0–100 clamp.
- Added a check that no files appeared beneath the isolated save path.
- The probe exercises actual compiled game IL. It does not establish that launching the staged game, rendering, input, or placing/mining blocks works; those require a separate gameplay check.

## Recorded result — 2026-10-29

- Built with .NET SDK 10.0.401 for `net48`/x86: zero warnings and errors.
- Executed against the staged patched Terraria 1.4.5.8 assembly with SHA-256 `fd6fd2b8f0bcc5c53004ddbe9720812861be93cef05a7117d8b28852c6b50f4c`.
- All 25 actual-method checks passed. Default region `(5,17)–(16,25)` expanded to `(-10,2)–(31,40)` with `ExtraTiles = 15`, then returned to the default region with `ExtraTiles = 0`.
- One hundred consecutive range queries produced the same result; ordinary range fields remained unchanged. No files were created beneath the isolated save path.
- Writes to `ExtraTiles` in the default 25-check mode use reflection within the disposable check process. That mode is not a test of the trainer broker attachment or the real game's user interface.

## Owned process for broker integration

Pass `--serve` before the staged assembly path to initialize the same headless fixture, make one ordinary range query, then wait for standard-input commands. The process does not change `ExtraTiles` in this mode; an integration coordinator can attach the actual x86 trainer worker to this owned process and exercise real managed-field writes.

- Added `READY\t<pid>\t<UTC start ticks>\t<base64 UTF-8 probe executable path>` after startup diagnostics. Use all reported identity fields when attaching; never discover or select an unrelated Terraria process.
- Added `RANGE` input, returning `RANGE\t<left>\t<top>\t<right>\t<bottom>\t<ExtraTiles>` from the actual patched method. Off is `5,17,16,25,0`; On with 15 is `-10,2,31,40,15`.
- Added `EXIT` input, returning `BYE` and exiting. End-of-input also exits. The caller owns process cleanup.
- Added the synthetic local player to `Main.player[Main.myPlayer]` so existing helper guards can inspect the same owned fixture.

Broker integration also passed on 2026-10-29 using the current real TrainerWorker, its x86 managed-field resolver, and the generated helper scripts. Inspect/On/Off went through `Api.Managed`, producing actual regions `5,17,16,25,0` → `-10,2,31,40,15` → `5,17,16,25,0`. The coordinator also verified that the bonus survives script completion and that pausing trainer writes prevents the change. It detached and shut down its owned probe afterward. Evidence is retained under `.cache/terraria-range-broker-check/current-worker/`. No existing Terraria game process was used.
