# Trainer Studio — Rust edition

**Development and testing only. Do not use the Rust Maker, Trainer, Overlay, or runtime in production.** Use the C# and Electron editions for production.

A separate native Windows application with a Rust Maker, Trainer library, and floating Overlay. The interface uses a shared native design system: layered ink surfaces, lavender actions, mint status accents, restrained borders, and vector icons. It is built with egui/eframe; it does not open Electron or a web view. The original C# and Electron applications remain in place.

The desktop and application backend run in Rust. `trainer-studio-service.exe` owns Maker and Trainer requests, discovery, helper planning and emission, project transactions, runtime sessions, debugging orchestration, adapters, and portable export. `studio-helper` writes CLR metadata, CIL method bodies, embedded resources, and portable PDBs directly. Existing C# trainer scripts remain compatible; small CLR integration executables expose Roslyn, decompiler, CLRMD, and debugger library primitives to the Rust services.

## Open the application

After building, open one of these files in `artifacts/rust`:

- `Start Maker.cmd` — native project authoring.
- `Start Trainer.cmd` — native published-trainer library and controls.
- `Start Overlay.cmd` — Trainer with the floating control panel open.

All three launch the delivered desktop build with a different starting mode. If an earlier `Trainer Studio Rust.exe` is open during delivery, the build script preserves it and points the launchers at `Trainer Studio Rust - native services.exe`. Keep the complete native backend in `artifacts/rust-runtime-native`. The separate `trainer-studio-helper.exe` also provides the standalone emitter CLI. The original `artifacts/current` package and earlier `artifacts/rust-runtime` compatibility package are preserved, including the runtime used by an already-open earlier Rust build. The Rust desktop is not a standalone trainer export.

From PowerShell in the repository root:

```powershell
.\rust\scripts\run.ps1 -Mode Maker
.\rust\scripts\run.ps1 -Mode Trainer
.\rust\scripts\run.ps1 -Mode Overlay
```

The script builds a release executable when one does not exist. Add `-Rebuild` after editing source, or use `-DebugBuild` for a faster development build.

## Library isolation

By default, this edition uses `%LOCALAPPDATA%\TrainerStudioRust`. A new data directory starts with an empty library and does not overwrite the original `%LOCALAPPDATA%\TrainerStudio` library. The existing library was copied into this machine's default Rust data root during validation: 8 projects and 7 published trainers are available. Choose a different directory with `-DataRoot` or `--data-root`.

To copy an existing library, close the Rust app and import into a new destination:

```powershell
.\rust\scripts\run.ps1 -Mode Maker `
  -ImportLibrary "$env:LOCALAPPDATA\TrainerStudio" `
  -DataRoot "$env:LOCALAPPDATA\TrainerStudioRust-copy"
```

Import copies project data and publications and relocates owned library paths. It refuses to overwrite an existing destination library or follow links/junctions. Game executable locations and supporting files outside the original library stay external; their existing paths must remain valid. Library backup history, build caches, and portable extraction caches are not part of this import. For a deliberately shared library, pass its directory as `-DataRoot`; close other Makers before editing the same projects.

## Native services and CLR integration

| Area | Rust owns | CLR integration |
| --- | --- | --- |
| Maker and project storage | Library revisions/locks/backups, drafts, file aliases and hashes, helper transactions, publication, import/export | None for persistence |
| Discovery and recovery | PE/CLR metadata traversal, native catalogs, search, recovery workspaces, IL2CPP setup/cache/qualification | Direct decompiler and IL2CPP library calls |
| Helper generation | All API planning, CIL/DLL/PDB emission, documentation, member indexes, immutable assets and reuse | Generated managed APIs retain the script-facing ABI |
| Trainer execution | Process identity/leases, memory/scan/pointers, controls, script lifetime/cancellation, managed field resolution, adapter and provider protocols | Roslyn binds/compiles user scripts; a small executor invokes their CLR assemblies |
| In-game providers | Authenticated queues, catalogs, handles, leases, values, hooks and qualified native operations | Direct CLR/IL2CPP calls and small native ABI/fault-boundary thunks |
| Debugger | Session state, attachment/launch policy, breakpoints, paging, source checks, expressions, events and detach | Direct CoreCLR/.NET Framework/Mono debugger APIs |
| Portable export | Selection/validation, resources, streaming archives, integrity footer, cache extraction and native player startup | Same bundled interop dependencies as the desktop |

There is no fallback from the native service to the original MakerHost, LauncherHost, or application workers. Missing native components report an error. The existing C# application remains separately usable from its original package.

Maker includes C# syntax coloring and completion, separate On/Off scripts, declared inputs, saved-control validation, helper creation/cancellation, scanning and pointer search, stepping/locals/source/breakpoints, API discovery, recovery, files, and portable EXE export. Specialized composer, adapter, and Unity setup commands use the advanced request workspace where there is no dedicated native editor. Detach in Maker before attaching the same process in Trainer.

The helper pipeline covers direct CLR fields, runtime proxies, qualified native wrappers, general native recipes, custom recipe DLLs, and discovered managed libraries. Typed fields, aliases, players, collections, methods, hooks, enums, and flat value structs retain their contracts. A readable C# companion describes the generated API; it is not compiled to produce the helper. Portable symbols map to the emitted IL listing.

The Rust Maker can generate the qualified HITMAN reflection helper. For the published HITMAN gameplay controls, including inventory spawning, use the standalone HITMAN EXE or Electron Launcher. Those controls depend on additional properties supplied by the C++ Glacier runtime in that package.

Artifact identity includes the Rust service/support binaries, game inputs, provider snapshots, and companion files. Cancellation before commit preserves the previous helper and editor. Unknown native builds remain unqualified; static discovery alone never makes a native function callable. Generated helpers include Rust provenance and content hashes.

Regenerate helpers that contain earlier managed or native provider snapshots before running them in this edition. The native runtime requires the Rust provider engine and matching architecture; it reports an actionable error for legacy provider snapshots instead of loading the old service implementation. Earlier artifacts remain available for inspection and export.

## Overlay

Open a trainer and choose **Overlay**, or start with `--overlay`. The panel uses the same selected trainer, inputs, results, and execution session as the main window. Previewing without an attachment does not execute controls.

- **Ctrl+Shift+Space** toggles the overlay globally on Windows. If another application owns a shortcut, the app reports the registration failure.
- **Escape** or the top-right close icon hides the panel; **Open Studio** in its footer brings the main window forward.
- Drag the **QUICK CONTROLS** title bar to move it or the lower-right grip to resize. The plus/minus icon expands or collapses the panel. Collapsed mode preserves the game name and connection state.
- The gear icon opens **Customize overlay**: visual Graphite, Midnight, and Paper theme choices, a background opacity percentage, and **Always on top**. Selecting the gear again returns to the controls.
- **Follow game focus** hides the attached overlay while the game is minimized or another application is focused. It keeps the panel visible while you interact with it. Each explicit reopening provides a five-second preview so you can adjust this setting.
- A stop icon appears in the footer while a script runs. Its **Stop running script** action stops that script; detach in Trainer to end the attachment.
- **Reset overlay position** in the main app recovers the panel after changing monitors. Window size is constrained to the current monitor.

Appearance and geometry are saved in `rust-overlay.json` under the chosen data root. Corrupt, unsupported, or externally changed settings are preserved and reported rather than overwritten. This edition does not implement Electron's edge-anchored **Lock to game** behavior, mouse click-through, or the `Draw` game canvas. Script drawing reports that the current UI has no drawing surface.

## Build and validate

Use Rust 1.88 or newer with the Windows MSVC toolchain and Visual Studio C++ build tools. The working tree pins egui/eframe 0.32.3 in Cargo and locks transitive dependencies in `Cargo.lock`.

```powershell
# Prepare native services, CLR interop, and native portable resources.
# The original artifacts/current package is read only; an older Rust runtime is preserved.
.\rust\scripts\prepare-runtime.ps1

# Build release, prepare its runtime, and update artifacts/rust launchers.
.\rust\scripts\build.ps1

# Format check, unit tests, clippy, and actual host-protocol smoke.
.\rust\scripts\validate.ps1

# Equivalent development launch.
cargo run --manifest-path rust/Cargo.toml -p studio-desktop -- --maker
```

The validation smoke uses a new `.cache/rust-smoke-*` data directory and an owned `--fixture` child process. It checks project creation, Unicode, a bounded memory scan, memory read/write, compilation and declared inputs, publication, all six control kinds through the same payload builder as the UI, script output, cancellation, and detachment. It does not launch or attach to an installed game. `-SkipSmoke` runs only Rust static/unit checks. A successful smoke does not establish acceptance of every game, debugger, helper generation path, or portable export.

`prepare-runtime.ps1` builds the native services and packages self-contained x64 compiler integration plus x64/x86 semantic integration. It preserves bundled dependencies/notices, creates a native Rust portable player archive and bootstrap, updates their hashes, and records the build in `rust-runtime-build.json`. The previous runtime is preserved under `artifacts/.rust-runtime-previous-*`. The script requires the .NET 10 SDK and the existing `artifacts/current` dependency assets. `build.ps1` runs runtime preparation by default; `-SkipRuntime` is for an already prepared matching runtime.

Current native-services release, 4 November 2026: workspace formatting, **120 Rust tests**, and strict Clippy passed. The one ignored external-injection test was run separately against owned x64/x86 fixtures and passed. A final Core/Maker check passed all 22 tests after protocol and export-label adjustments. The packaged release passed **164 forced-Rust .NET cases with zero skips**, **14 general runtime checks**, **13 generated-helper checks**, **4 x86 managed-target checks**, and all **4 advanced helper routes**. The full packaged portable export passed all **6 checks**, including extraction, reuse, published trainer/helper loading, restricted Maker access, and corruption rejection; export took **2.721 seconds** and produced a 237,667,403-byte EXE. Evidence: [workspace log](../.cache/rust-native-services-workspace.log), [compatibility matrix](../.cache/rust-generator-validation/native-release-final.trx), [runtime smoke](../.cache/native-release-general.json), [helper smoke](../.cache/native-release-helper.json), [x86 target](../.cache/native-release-x86.json), [advanced helpers](../.cache/native-advanced-helpers-validation.json), and [portable export](../.cache/native-release-portable.json).

The current helper fixture generated an **84,992-byte DLL in 2.559 seconds end to end**, including **2 ms in-process Rust emission**; verified reuse took **2.328 seconds**. These are one fixture run, not a general performance guarantee. Debugger, adapter, transaction, and injection checks used owned fixtures. No installed-game or new visual UI acceptance was performed during the backend migration. The paragraphs below retain earlier release history.

Initial Rust copy, before the UI redesign: validation on 4 November 2026 passed formatting, all 29 Rust unit tests (6 core, 16 Maker, 4 Overlay, 3 Trainer), and Clippy with warnings denied. The actual-host smoke passed all 14 checks in 6.275 seconds, using an owned fixture and a new library; its result is retained in [the smoke log](../.cache/rust-native-smoke-result.log). Debug-build visual checks covered Maker projects/overview/workshop, Trainer, the floating overlay, collapse, Paper appearance, and global shortcut hide/reopen. No installed game was used for these checks.

For that initial release, the actual `build.ps1` invocation completed in 36.49 seconds and delivered `artifacts/rust/Trainer Studio Rust.exe` (7,868,928 bytes) with all three launchers. The packaged executable passed the same 14 fixture checks in 5.203 seconds; see [the release smoke log](../.cache/rust-release-smoke-result.log). Its final release visual recheck was not completed because the user stopped UI automation with Escape; the earlier debug visual checks are that build's visual evidence. Final font and editor-height adjustments compiled successfully. The development switch is **`-DebugBuild`**; this avoids PowerShell's built-in `-Debug` parameter.

UI redesign: formatting, all 29 workspace tests, and Clippy with warnings denied passed. The release build script rebuilt `artifacts/rust/Trainer Studio Rust.exe` and its three launchers; that packaged executable passed all 14 owned-fixture smoke checks in 4.659 seconds. Evidence is retained in [the redesigned-release smoke log](../.cache/rust-ui-smoke-result.log), with isolated test data in `.cache/rust-ui-smoke-c1b1d93a10694424bba3b612750d868e`.

A redesigned Trainer screen was observed before the user stopped UI automation with Escape. Redesigned Maker, Overlay, and final UI polish were not visually verified. The earlier visual checks above describe the preceding interface, not acceptance of the redesigned views.

## Helper generation smoke

The separate helper smoke calls the real Maker host through `studio_core::Bridge`, the same transport used by the Rust UI. It creates a new project, requires `rust-cil` generator provenance, verifies the DLL/reference-source/IL/PDB/XML/member-index bytes and hashes, compiles the starter and a discovered typed member, checks completion and cache reuse, then exercises the helper against an owned `TrainerStudio.MemoryFixture` process. The fixture independently confirms Money changes from `100` to `731` and back to `100` before detachment and exit. No installed game is launched or attached.

Use the complete Release fixture output folder, including the executable's adjacent DLL, runtime configuration, and dependency file. The test refuses a nonempty library and requires explicit fixture and data-root paths. Generation has a 180-second deadline with cancellation and session cleanup; progress is written to stderr and successful evidence is JSON on stdout. Generated artifacts remain in the isolated library for inspection.

```powershell
# Build the CLI without replacing an open packaged application.
cargo build --manifest-path rust/Cargo.toml --release -p studio-desktop -p studio-helper --locked
$helperRoot = Join-Path $PWD (".cache/rust-helper-smoke-" + [guid]::NewGuid().ToString("N"))
& .\rust\target\release\trainer-studio.exe --helper-smoke-test `
  --helper-fixture .\tests\TrainerStudio.MemoryFixture\bin\Release\net10.0-windows\TrainerStudio.MemoryFixture.exe `
  --runtime .\artifacts\rust-runtime-native --data-root $helperRoot
if ($LASTEXITCODE -ne 0) { throw "Rust helper smoke failed" }
```

The earlier compatibility-helper run on 4 November 2026 passed all 12 checks in 7.619 seconds; see [that helper smoke result](../.cache/rust-helper-smoke-final.json) and [progress log](../.cache/rust-helper-smoke-final.log). That run used the C# helper compiler behind the Rust bridge and generated an 80,896-byte DLL. It is historical compatibility evidence, not the timing of the new Rust DLL emitter. The current native smoke reports `firstGenerationMs` for the complete helper request, `emitterDurationMs` for in-process Rust DLL emission, `reuseMs` for the cache request, and `elapsedMs` for the entire test. Historical reports used `emitterProcessMs` because the emitter ran as a subprocess. Its C# reference source is retained for reading; portable debug symbols map to the emitted `.il` listing. UI automation was stopped with Escape, so helper validation remains headless and preserves the already-open packaged app.

Direct Rust emission validation on 4 November 2026 passed all **13 packaged helper checks**: the first complete helper request took **3.356 seconds**, including a **66 ms** Rust emitter subprocess; reuse took **798 ms**, and the complete test took **9.386 seconds**. It generated an **80,384-byte DLL**, verified symbols, XML descriptions, provenance, compilation/completion and reuse, and independently confirmed Money `100 → 731 → 100`. See [the final Rust helper result](../.cache/rust-native-generator-final.json) and [progress log](../.cache/rust-native-generator-final.log).

Formatting, all **39 Rust tests**, strict Clippy, and all **149 forced-Rust .NET cases** passed with zero skips; the .NET matrix completed in 17 seconds ([TRX evidence](../.cache/rust-generator-validation/rust-generator-final.trx)). The updated packaged runtime passed all **14 general fixture checks in 5.049 seconds** ([result](../.cache/rust-native-runtime-final.json)); old-runtime and missing-emitter checks created no DLLs. Runtime preparation independently verified all four Core DLL entries in the portable-player ZIP. That release used `Trainer Studio Rust - native helpers.exe` and preserved the already-open earlier build. This pass used owned fixtures and headless tests, with no installed-game or visual UI verification. That earlier DLL-emitter-only release still used C# discovery/planning and runtime services; the native service migration supersedes that architecture.

## Command line

```text
trainer-studio.exe [--maker | --trainer | --overlay]
                   [--runtime <complete-runtime-folder>]
                   [--data-root <library-folder>]
                   [--import-library <existing-library-folder>]
                   [--smoke-test]
trainer-studio.exe --helper-smoke-test --helper-fixture <MemoryFixture.exe>
                   --data-root <new-empty-folder> [--runtime <runtime-folder>]
```

Maker is the default mode. `--smoke-test` requires a new `--data-root` directory and preserves its fixture project for inspection. An explicit `--runtime` selects one build; otherwise discovery checks `TRAINER_STUDIO_RUNTIME`, `artifacts/rust-runtime-native`, and nearby native runtime folders. A valid runtime requires the native service, runtime DLL, and compiler integration. Legacy hosts are not selected. Retain the complete runtime folder. The package is self-contained, so opening the Rust UI does not require npm, Electron, or a separately installed .NET SDK.

`--helper-smoke-test` requires its own explicit, empty data root and cannot be combined with library import or the general `--smoke-test`. It uses the full existing Release fixture, rather than the Rust binary's simple `--fixture` mode.

## Workspace ownership

- `studio-core`: asynchronous host protocol, runtime/library paths, global shortcuts.
- `studio-maker`: native Maker UI and authoring workflows.
- `studio-trainer`: trainer library, attachment, control state and inputs.
- `studio-overlay`: floating viewport and persisted overlay preferences.
- `studio-desktop`: application shell, modes, host lifecycle and smoke entry point.
- `studio-ui`: shared colors, typography, vector icons, avatars, cards, and native control styling.
- `studio-helper`: standalone Rust CLR assembly, CIL, resource, and portable-symbol emitter.
- `studio-planner`: helper/API plans, action authoring, script inputs/dependencies, completion orchestration, adapters and setup.
- `studio-discovery`: managed/native catalogs, recovery, IL2CPP preparation and debugger state.
- `studio-runtime`: memory/process sessions, script/adapter/provider execution, managed resolution and native helper ABI.
- `studio-services`: transactional Maker/Trainer host, project assets, publication, package export and native portable bootstrap.
- `studio-managed-target`, `studio-native-game-target`, `studio-il2cpp-target`: native in-game provider engines, with shared transport/ABI primitives in `studio-target-common`.

Session additions and fixes are recorded as bullet points in `CHANGELOG.md` and the repository changelog.
