# Bloons TD6 external trainer builder

This builder packages supplied C# script contracts as a separate Trainer Studio profile. It does not attach to or launch a game, inject code, load an adapter, or execute the supplied actions. An offline compile/package test does not establish that an action works in a running game.

The current portable package includes `trainers/BloonsTD6/External/BloonsTD6.External.exe`, the specification generator, and its script source. Build a package for your installed game with the instructions below; the older generated ZIPs remain with their original release folders.

`Scripts/ProtectedMatch.csx` contains the recovered implementation for Steam build 26122510, Unity 6000.3.23f1, and the exact module hashes recorded by `New-ExternalSpecification.ps1`. It resolves the current single-player match on every activation and verifies object types, dictionary membership, protected-value seeds, all ten encoded slots, and the current maximum lives. Synthetic test data is never shipped as game addresses.

## Use the trainer

The expanded **Bloons TD6 - Resource Workshop** profile provides **16 controls** for local single-player matches. Generate it with `New-ExternalSpecification.ps1 -Extended`. It uses a separate profile identity, preserving an existing four-control trainer. All actions run once per click; a floor, cap, or rescue is not a persistent freeze or automatic trigger.

| # | Control | Effect |
| --- | --- | --- |
| 1 | Inspect match cash and lives | Read current cash, lives, shield, and maximum lives. |
| 2 | Add match cash | Add an adjustable whole amount while preserving existing fractional cash. |
| 3 | Set match cash | Set a custom cash budget, including zero. |
| 4 | Set match lives | Set lives within the observed current maximum. |
| 5 | Top up cash to a minimum | Raise cash to the selected reserve; keep an already higher balance. |
| 6 | Spend cash | Pay a custom challenge cost; refuse an unaffordable purchase. |
| 7 | Scale current cash | Apply 0–500% of the current balance, rounded down to whole cash. |
| 8 | Cap cash | Reduce excess cash to a selected ceiling without granting any money. |
| 9 | Heal lives | Add lives, limited to the current maximum. |
| 10 | Lose lives | Apply a custom life penalty while retaining at least one life. |
| 11 | Full recovery | Restore lives to the current maximum. |
| 12 | Percent of maximum lives | Set a 1–100% health challenge, rounded down with a one-life minimum. |
| 13 | Emergency rescue | When clicked at or below the chosen life threshold, heal fully and top up the selected cash reserve. |
| 14 | Glass cannon | Set one life and a custom cash budget together. |
| 15 | Buy lives with cash | Exchange cash for missing lives at a custom price, charging only for lives actually restored. |
| 16 | Trade spare lives for cash | Exchange lives for cash at a custom rate, preserving one life and rewarding only lives actually traded. |

The two trade controls are custom trainer challenges; their exchange rates are not BTD6 shop prices. Rescue, glass cannon, and trades apply their cash/life changes in one guarded transaction. No-op actions report that no change was needed. Unaffordable purchases, out-of-range results, or changed game state reject the complete request. The additional workshop actions require a living match and cannot restart a lost game. Total cash remains within 0–1,000,000; shield and maximum lives are read-only. This edition controls match resources; it does not change tower damage, attack speed, rounds, account progression, or premium currency.

Open the updated Trainer Launcher and select **Bloons TD6 - External cash and lives** after installation/publication. Attach to the game and use **Inspect match cash and lives**, **Add match cash**, **Set match cash**, or **Set match lives**. Edit the displayed whole-number input before clicking the corresponding action. Lives must not exceed the observed current maximum; shield and maximum lives are inspected only. Hotkeys use saved input defaults.

Use the complete current portable folder at `artifacts/current`: Maker is `Trainer Maker.exe`, Classic Maker is `TrainerStudio.exe`, and Launcher is `launcher/Trainer Launcher.exe`. Save your work and close older Maker/Launcher instances before starting the new copies. An existing instance retains its Core/worker API and overlay options; merely opening a new executable or updating a trainer publication does not replace its running binaries. Keep the packaged workers and launcher resources together. The older `btd6-fixed-overlay-build` remains a separate historical edition.

Launcher offers **Overlay style → Glass / Solid** and **Lock to game window**. Glass uses supported native blur; Solid has an opaque background. Locking follows the attached game's client area, prevents dragging/resizing, and hides the panel while the game is minimized, unavailable, or behind another app. Unlock it to change its position or size. Preferences persist across restarts. Use a windowed or borderless game, and **Ctrl+Shift+Space** to show or hide the overlay.

No adapter, loader, DLL injection, game method execution, or computer-use automation is involved. Writes use the external memory worker and a brief Windows debugger stop. While stopped, the worker verifies the loaded code hashes for these four recovered critical bands and checks every thread's instruction pointer and complete bounded active stack against them:

| GameAssembly.dll RVA range, end exclusive | Protected operations |
| --- | --- |
| `0x60B280–0x60C6A0` | KonFuze methods, including encoded reads and writes and post-write value/history stores |
| `0x2DD5910–0x2DD61B0` | SeededRandom methods |
| `0x2DD11A0–0x2DD1370` | Four inlined RandomAdapter_Seeded routines |
| `0x4C0EA0–0x4C0EB0` | Shared current-seed getter |

The [offline analysis](Analysis/README.md) records the full executable scan, reviewed call sites and candidate clones, exact band hashes, and absence of base-relocation overlaps. The worker then compares every captured pointer/state guard, writes the encoded slot, value/history, and UI change flag, and verifies the bytes before resuming. Failure before commit changes nothing; a failed commit attempts verified restoration and reports an uncertain outcome if restoration cannot be confirmed. It never automatically retries a write.

## Live verification

On 27 October 2026, the published controls completed against a real single-player BTD6 match through LauncherHost. Each write reported `Applied` with readback while the target was stopped; the separate Inspect then re-resolved the live match and its protected values.

| Check | Observed result | Recorded status |
| --- | --- | --- |
| Add 100 cash | `40870.80048877001 → 40970.80048877001`, preserving the fraction | [Add cash](../../../artifacts/btd6-fix-verification/add-cash-live-02/status.json) |
| Set cash | `40970.80048877001 → 41000` | [Set cash](../../../artifacts/btd6-fix-verification/set-cash-live-01/status.json) |
| Set lives | `100 → 101` | [Set lives](../../../artifacts/btd6-fix-verification/set-lives-live-01/status.json) |
| Independent Inspect | Cash `41000`, lives `101`, shield `25`, maximum lives `5000` | [Inspect](../../../artifacts/btd6-fix-verification/post-write-inspect/status.json) |
| Restore lives | `101 → 100` | [Restore lives](../../../artifacts/btd6-fix-verification/restore-lives-live/status.json) |
| Packaged Launcher Inspect after restoration | Cash `41000`, lives `100`, shield `25`, maximum lives `5000` | [Packaged Inspect](../../../artifacts/btd6-fix-verification/packaged-inspect/status.json) |

These results establish the recorded operations on this exact build and session. The guard still refuses changed code, incomplete thread/stack inspection, active protected operations, stale object ownership, or invalid encoded state. The static analysis does not prove arbitrary dataflow or cover unknown native/reflection writers or runtime modifications elsewhere. External value edits do not invoke game event/statistic callbacks, later game activity can change them, and the operating-system stop is not crash-durable atomic storage. Do not accept another game build for this fixed-layout profile; recover and verify a new version instead. Offline compilation and synthetic tests remain separate evidence from these live checks.

## Rebuild the exact profile

From the portable package root, generate a specification from the included source and your verified local game files. Replace the example game/output paths with absolute paths on your computer; the specification path must not already exist:

```powershell
./trainers/BloonsTD6/External/New-ExternalSpecification.ps1 -GameDirectory 'C:\SteamLibrary\steamapps\common\BloonsTD6' -OutputFile 'C:\TrainerBuilds\btd6-external-specification.json' -Extended
```

Omit `-Extended` to generate the original four-control profile. The expanded profile is named **Bloons TD6 - Resource Workshop**, with identity key `resource-workshop-26122510-v1`.

The executable is `trainers/BloonsTD6/External/BloonsTD6.External.exe` and its compile worker is `workers/memory/TrainerStudio.TrainerWorker.exe` in the same package. With absolute arguments, run:

```text
BloonsTD6.External.exe build --spec <absolute verified-script-bundle.json> --worker <absolute TrainerStudio.TrainerWorker.exe> --output <new absolute folder> [--data-root <explicit Maker data folder>] [--publish] [--previous-spec <absolute prior generated specification>]
```

For example, from the package root in PowerShell:

```powershell
$package = (Get-Location).Path
& "$package\trainers\BloonsTD6\External\BloonsTD6.External.exe" build --spec 'C:\TrainerBuilds\btd6-external-specification.json' --worker "$package\workers\memory\TrainerStudio.TrainerWorker.exe" --output 'C:\TrainerBuilds\btd6-external-build'
```

This writes the trainer package and evidence into the new output folder. It does not install a trainer into your normal library. Import the generated package with Maker and review its target/build before publishing, or use the explicit `--data-root` and `--publish` options when installation is intended. A successful build only proves the offline checks described here.

The specification has `ExecutablePath`, `Name`, `IdentityKey`, `ExpectedSha256`, `Modules`, `Scripts`, and `TimeoutSeconds`. `Modules` must contain the exact SHA-256 hashes of `GameAssembly.dll` and `UnityPlayer.dll`. The accepted build fingerprint also binds the executable. `Scripts` contains source strings named `Inspect`, `AddCash`, `SetCash`, and `SetLives`. The expanded generator also fills `TopUpCash`, `SpendCash`, `ScaleCash`, `CapCash`, `HealLives`, `LoseLives`, `RestoreLives`, `PercentLives`, `Rescue`, `GlassCannon`, `BuyLives`, and `SellLives`; absent optional sources do not produce controls.

| Source | Input | Published type and bounds |
| --- | --- | --- |
| Inspect | None | Script must inspect without writing |
| AddCash | `amount` | Int32, 0–100,000 whole units |
| SetCash | `cash` | Int32, 0–1,000,000 |
| SetLives | `lives` | Int32, 1–10,000, additionally bounded by the current maximum inside the script |

Source code reads inputs with `Inputs.Get<int>(key)`. The add-cash contract must preserve the existing fractional part. The lives contract must check the observed current maximum before writing. The builder checks input definitions and compilation; live state checks belong to the verified script implementation.

Each build verifies the accepted fingerprint and module hashes, compiles supplied actions in an unattached worker, saves a staging library, exports a project-only package, imports it into a separate library, and verifies an isolated publication. It records source hashes, stable profile/control IDs, diagnostics, and the scope of verification. The profile identity uses an External-specific namespace; a differing existing draft or publication is normally refused. Choose another `IdentityKey` to retain a separate revised version.

For a source-only repair, supply `--previous-spec` and an explicit `--data-root`. The installer accepts only the exact earlier generated snapshot or the already-repaired snapshot. Identity, controls, input contracts, bindings, settings, and accepted build must remain identical; only script sources may change. Customized drafts or publications are refused. Atomic saves and backups preserve recovery, and stable control IDs preserve personal Launcher keybindings.

The existing `BloonsTD6.Builder activate` command can later invoke a published external control by explicit ID through LauncherHost, with every input provided as a JSON string. Its raw-memory `verify` shortcut does not recognize these custom C# scripts as read-only. The External builder exposes no activation command.

Synthetic verification from the source repository, with the .NET SDK:

```text
dotnet run --project trainers/BloonsTD6/External/SelfTest -- <absolute TrainerStudio.TrainerWorker.exe>
```

The self-test uses fake game files, a byte-addressed in-memory fixture running the actual protected-match helper, an isolated temporary library, and real unattached compilation. It never opens a game process. The separate TrainerTests compare-write tests use only an owned disposable memory fixture.

The Resource Workshop checks passed **423 assertions**, including all 16 real script compilations, package round-trip, isolated publication, encoded-value consistency, fractional cash, cash/life limits, no-op behavior, actual trade quantities, insufficient funds, and rejection of stale state before a compound action. The new resource/challenge combinations have not been exercised against a live game; the earlier live evidence above applies to the underlying original cash/life operations.

Thread inspection also rejects fiber state, because a converted thread can schedule other stacks that this bounded checker does not inspect; see Microsoft's [ConvertThreadToFiber documentation](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-convertthreadtofiber). The checker reads the public Windows SDK `NT_TIB.FiberData/Version` union and does not call code inside the target. Missing or malformed transaction replies are reported as uncertain, and a separate broker log retains a completed outcome when available.

## Additions and fixes

- Added the separate 16-control Resource Workshop profile with adjustable resource and challenge options.
- Added atomic combined cash/life actions, conditional no-op reporting, bounded trades, and living-match checks.
- Preserved the original four-control specification and exact game/code/state checks.
- Added 185 Resource Workshop assertions and verified all 423 focused checks without opening a game process.
