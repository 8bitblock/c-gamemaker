# Barotrauma Basic helper

Local single-player controls for the verified Windows x64 Barotrauma 1.13.4.0 build. The helper resolves the current managed `Character.controlled` reference on every activation; it never stores a heap address as a reusable trainer recipe.

The eight script controls cover character status, God mode ON/OFF, oxygen restoration, campaign money, and line-of-sight visibility. These are manual one-shot actions. God mode applies to the character controlled at activation and remains on that character until disabled or the game replaces it. Oxygen can fall again in an unsafe environment.

## API and deployment

Build with `dotnet build trainers/Barotrauma.Basic/Barotrauma.Basic.Helper.csproj -c Release`. After validation, copy every DLL from `bin/Release/net10.0-windows` together into the local helper folder. Do not copy the `SelfTest` executables. The app package and helper folder have independent lifetimes.

Load `Barotrauma.Basic.Helper.dll` using an ordinary quoted absolute `#r` path. Sibling dependencies are resolved by the existing script worker. Public methods expose only normal .NET types:

```csharp
BasicTrainer.Inspect(executablePath, brokerImageBase);
BasicTrainer.SetGodMode(executablePath, brokerImageBase, true, Write<byte>);
BasicTrainer.SetGodMode(executablePath, brokerImageBase, false, Write<byte>);
BasicTrainer.RestoreOxygen(executablePath, brokerImageBase, Write<float>, Write<byte>);
BasicTrainer.InspectWorld(executablePath, brokerImageBase);
BasicTrainer.AddMoney(executablePath, brokerImageBase, 10_000, Write<int>);
BasicTrainer.SetVisibility(executablePath, brokerImageBase, 0, Write<int>); // None: see through walls
BasicTrainer.SetVisibility(executablePath, brokerImageBase, 1, Write<int>); // Translucent
```

The namespace is `Barotrauma.Basic`. Obtain `brokerImageBase` through the current trainer attachment with `Resolve(new AddressRecipe { Kind = AddressKind.ModuleOffset, Module = "Barotrauma.exe", Offset = 0 })`. Pass the selected absolute game executable path. Run inside `TrainerStudio.ScriptWorker.exe`; the public API rejects other hosts.

The canonical local scripts are saved in `scripts/`:

| Control | Script | Hotkey |
| --- | --- | --- |
| God mode ON | `scripts/GodModeOn.csx` | Ctrl+Shift+F1 |
| God mode OFF | `scripts/GodModeOff.csx` | Ctrl+Shift+F2 |
| Restore oxygen | `scripts/RestoreOxygen.csx` | Ctrl+Shift+F3 |
| Inspect character status | `scripts/InspectCharacter.csx` | None |
| Add 10,000 marks - campaign bank | `scripts/AddMoney.csx` | Ctrl+Shift+F4 |
| See through walls - visibility ON | `scripts/VisibilityOn.csx` | Ctrl+Shift+F5 |
| Normal visibility - Translucent | `scripts/VisibilityNormal.csx` | Ctrl+Shift+F6 |
| Inspect money and visibility | `scripts/InspectMoneyVisibility.csx` | None |

These scripts reference the validated helper at `C:/Users/Oliver/AppData/Local/TrainerStudio/helpers/Barotrauma.Basic/Barotrauma.Basic.Helper.dll` and the game at `B:\SteamLibrary\steamapps\common\Barotrauma\Barotrauma.exe`. Change those paths if moving this local setup.

`CharacterStatus` reports the current character's name, GodMode, effective and stored oxygen, and the separate console, achievement, and campaign cheat flags. A nullable flag means it was unavailable. `ChangeResult` contains before/after status, a `CheatFlagsUnchanged` check, and diagnostic addresses/old values. Those addresses are expired evidence after the operation, not reusable pointers. `ToString()` gives a readable script log entry.

`WorldStatus` reports campaign-bank money and the current runtime line-of-sight mode (None=0, Translucent=1, Opaque=2), with the same three cheat flags. `WorldChangeResult` reports before/after status, field changes, and `CheatFlagsUnchanged`. Missing campaign money or light-manager values are reported as unavailable; an action targeting a missing value fails before a write. World controls do not require a controlled character.

Money adds the positive `Amount` in `AddMoney.csx` to the shared single-player campaign bank. Edit that constant in Maker, compile, save, and republish to choose another amount. The helper rejects a result above 1,073,741,823. It writes the balance field directly rather than invoking wallet methods, so no money-change notification is generated; reopen the store or wallet if its display has not refreshed. The game may save the changed balance normally.

Visibility selects the current runtime LOS mode. None removes the LOS occlusion shader; lighting and blindness/other obstructed-vision effects are separate. Normal visibility explicitly selects Translucent, not an arbitrary previous setting. The helper does not edit the saved graphics configuration, so a new level or a settings change can reset the runtime mode. Run Inspect money and visibility to refresh the Launcher observation, and reapply the desired mode when necessary.

## Target checks and pause lifetime

- Requires exactly one running process at the supplied `Barotrauma.exe` path and checks its image base against the broker attachment. A retained process handle prevents PID reuse during the operation.
- Requires the exact `Barotrauma.dll` SHA-256 `BF61BB1B1E0C4B225924AC4CBF023091457ACFB2802E1C32B9E022B5C023A756`; `verified-layout.json` records shipped metadata evidence. An updated game build requires another verified helper build.
- Rejects a multiplayer client, a missing controlled character, incompatible fields, invalid field values, or a CLR heap stopped during GC. A GC refusal can be retried.
- Uses the game's local matching `mscordaccore.dll` with pinned Microsoft.Diagnostics.Runtime 3.1.512801; no symbol or DAC download occurs during the pause.
- Establishes a native debugger connection to a disposable suspended helper child first, sets `DebugSetProcessKillOnExit(false)`, and only then attaches the target. This removes the interval in which an unexpected helper crash could otherwise terminate the game. The suspended child never executes managed code and belongs to its own kill-on-close job.
- A dedicated debugger thread holds the target's startup breakpoint while CLRMD reads and synchronous broker write callbacks run. CLRMD's own thread suspension is disabled. The callback does not run game code.
- Normal return and exceptions detach in `finally`. Windows also detaches on debugger thread/process exit. A 12-second deadline terminates only the disposable script worker if CLRMD or a callback hangs, allowing the OS to resume the target. Callbacks must be short synchronous `Write` calls, without delays or asynchronous work.

The helper writes only `Character.GodMode`, oxygen affliction `_strength` and its `activeEffectDirty` flag, campaign `Wallet.balance`, and `LightManager.LosMode`. It does not invoke console commands, write cheat flags, or directly read/write save files. All writes use the existing trainer broker. Oxygen restoration invalidates the affliction's cached effect to match the ordinary Strength setter's behavior. The displayed effective oxygen assumes a controlled human character; stored oxygen is always reported separately.

Win32 behavior is documented in Microsoft's [DebugSetProcessKillOnExit](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-debugsetprocesskillonexit) and [DebugActiveProcess](https://learn.microsoft.com/en-us/windows/win32/api/debugapi/nf-debugapi-debugactiveprocess) references. CLR inspection uses [Microsoft CLRMD](https://github.com/microsoft/clrmd).

## Synthetic verification

Run `dotnet run --project trainers/Barotrauma.Basic/SelfTest/Barotrauma.Basic.SelfTest.csproj -c Release`.

The harness creates its own .NET 8 fixture. It exercises the actual CLRMD field resolution and native stop implementation, writes only the fixture, and verifies normal completion, callback rejection, abrupt owner termination, watchdog termination, inherited fields, compacting GC/character replacement, all three cheat flags, refusal paths, and repeated-operation handle cleanup. It does not enumerate, attach to, or write a real game process. `verification.txt` records the last successful run.

The money/visibility extension passed 72 synthetic checks on 2026-10-26, including bounds, rejected/no-op writers, missing targets, replacement wallets/light managers after compacting GC, unchanged lighting, and existing character operations. All eight scripts compiled with zero diagnostics through the packaged workers, using an in-memory helper-reference substitution to the tested build. Static installed-assembly evidence for the new fields is in `../../artifacts/barotrauma-verification/new-module-layout.json`; live behavior of these new controls has not yet been checked in a loaded campaign.

### Confirmed live verification — 2026-10-26

In Maker attached to Barotrauma PID 30864, all four controls completed successfully for Edison Dollinger. Inspect character status identified the character and oxygen at 100%. God mode ON and OFF each verified the requested state. Restore oxygen completed and read back 100%; oxygen was already 100% beforehand, so this live check confirmed execution/read-back rather than recovery from a depleted value. The synthetic fixture separately verifies restoration from 62.5% stored oxygen.

The console, achievement, and campaign cheat flags remained `False`, and each write action reported `CheatFlagsUnchanged=True`. The final Maker read-back was God mode OFF and oxygen 100%.

Maker validated all four saved scripts and published the trainer at 14:23 local time. Launcher displayed all four published controls and their hotkeys, attached to PID 30864, and ran the status control. The ON and OFF hotkeys were exercised, ending with OFF. A passive inspection of LauncherHost confirmed the published profile, exact script contents, and a completed script with no error. Evidence is in `live-maker-verification.txt` and the workspace's `artifacts/barotrauma-verification/` directory. The four `.csx` files match the published source.

The updated Launcher displays the text in **Script results** and shows separate **God mode ON/OFF** and **Oxygen** observations from the helper's read-back result. Each observation names the character and its last-checked time. All four scripts update the same state fields. Run **Inspect character status** to refresh after switching characters or changing the game state; observations are snapshots, not continuous monitoring. Script completion is shown separately from the observed game setting. Oxygen restoration is a one-shot refill, and god mode applies only to the character controlled when its button or hotkey is activated.

## Additions and fixes — 2026-10-26

- Added current-character God mode ON/OFF, oxygen restoration, and readable status through the existing script broker.
- Added exact-build, process identity, single-player, field-type, heap-state, and read-back checks.
- Added console, achievement, and campaign cheat-flag before/after verification without writing those flags.
- Added bounded native stop ownership that resumes the target after normal completion, callback exceptions, owner termination, or deadline expiry.
- Fixed disposable helper-child lifetime with a kill-on-close job and verified no persistent native-handle growth.
- Added a standalone .NET 8 synthetic fixture and regression harness; no app-core or save-file changes.
- Added four canonical local script sources and documented their hotkeys and confirmed live Maker results for all four controls.
- Published the four controls to Launcher, confirmed its independent attachment and successful execution, and documented the current script-output display limitation.
- Updated all four scripts to report the verified god-mode and oxygen values, with the controlled character's name, to Launcher's visible results and state display.
- Compiled all four reporting scripts through the rebuilt packaged worker with no diagnostics and republished them on 2026-10-26. The results UI was verified in the packaged Launcher; Barotrauma was closed during that UI check. Synthetic tests verified the full report/log pipeline and ON/OFF readback independently of the real campaign.
- Added campaign-bank money addition, runtime LOS mode controls, and a separate world inspection script with visible Launcher state.
- Added positive-amount, maximum-balance, enum, missing-object, and broker-readback checks; retained all existing character controls.
- Verified 72 synthetic checks and all eight packaged script compilations, installed the updated helper, and published the eight-control trainer at 15:41 Australia/Sydney on 2026-10-26.
