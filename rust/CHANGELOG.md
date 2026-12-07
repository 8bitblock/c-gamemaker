# Changes

## 2026-11-04 — Native Rust copy

- Added a separate Rust workspace with native Maker, Trainer, and floating Overlay interfaces and a shared desktop shell.
- Added an asynchronous JSON-lines bridge to the existing C# hosts, preserving saved projects, helper APIs, script execution, and runtime checks.
- Added a separate default library and explicit copy/import workflow so the Rust edition can be tried alongside the original applications.
- Added a shared-state overlay with compact controls, pin/collapse/drag, three palettes, background opacity, global show/hide, and optional game-focus following.
- Added overlay session/PID and freshness checks, preserved expanded dimensions while collapsed, and protected invalid or externally edited preference files from overwriting.
- Added Windows build/run/validation scripts and directly runnable Maker, Trainer, and Overlay entrypoints under `artifacts/rust`.
- Documented retained C# runtime dependencies and differences from Electron's specialized editors, game-window anchoring, and portable player.
- Fixed per-kind activation payloads, attachment reply ordering, stale shortcut/session callbacks, input preservation during same-trainer refresh, and compact overlay error/result visibility after independent integration review.
- Added an owned static-memory fixture and a real-host smoke covering Unicode project creation, memory scanning/read/write, declared inputs, publication, all six control kinds, observations, script cancellation, and detach rejection.
- Copied 19,708 existing library files into the separate `%LOCALAPPDATA%\TrainerStudioRust` data root, making 8 projects and 7 published trainers available in this local Rust copy.
- Validation: formatting, all 29 unit tests (6 core, 16 Maker, 4 Overlay, 3 Trainer), and strict Clippy passed. All 14 owned-fixture integration checks passed in 6.275 seconds; output is retained at `.cache/rust-native-smoke-result.log`.
- Visually checked the debug Maker project/overview/workshop screens, Trainer and floating Overlay; collapse, Paper appearance, and global shortcut hide/reopen worked. Installed-game acceptance and specialized-runtime coverage are outside this smoke pass.
- Fixed the PowerShell launch/build switch to `-DebugBuild` after actual invocation exposed a collision with the common `-Debug` parameter. The corrected release build script completed successfully in 36.49 seconds.
- Delivered `artifacts/rust/Trainer Studio Rust.exe` (7,868,928 bytes) and three starting-mode launchers. All 14 packaged-release fixture checks passed in 5.203 seconds; result: `.cache/rust-release-smoke-result.log`.
- Compiled the final font and editor-height adjustments. The packaged release launched, but its final visual recheck was not completed after the user stopped UI automation with Escape; earlier debug visual checks remain the visual evidence.

## 2026-11-04 — Native UI redesign

- Added a shared native visual system with layered ink surfaces, lavender actions, mint status accents, restrained borders, consistent typography, and vector icons across Maker, Trainer, and Overlay.
- Rebuilt the overlay chrome with accessible icon buttons, a separate game avatar/name/status header, a pinned shortcut footer, and compact shared control cards.
- Replaced inline appearance clutter with a dedicated scrollable customization view, visual theme previews, a numeric opacity indicator, and labeled Always on top / Follow game focus switches.
- Updated all three overlay palettes, including contextual Paper text, borders, fields, and icon colors. Preserved attachment, shortcut, drag/resize, session checks, and preference behavior.
- Adjusted collapsed overlay height to 112 pixels and added a compact header/footer layout for short windows while retaining expanded geometry.
- Observed the redesigned Trainer screen, then stopped UI automation when the user pressed Escape. Redesigned Maker/Overlay visual checks and final visual verification remain incomplete; earlier screenshots/checks cover the preceding interface.
- Redesigned Maker with illustrated project cards, grouped navigation, a responsive saved-control rail, a bounded code editor, and improved field sizing.
- Redesigned Trainer with richer collection tiles, a clear game overview, reserved action areas, readable parameter layouts, and explicit native switches. Added a branded desktop header, segmented navigation, and redesigned Settings.
- Verification passed formatting, all 29 workspace tests, and strict Clippy. The release build script rebuilt the executable and all three launchers; the packaged application passed all 14 owned-fixture smoke checks in 4.659 seconds (`.cache/rust-ui-smoke-result.log`).
- Final UI polish compiled and passed the checks above; redesigned Maker, Overlay, and that final polish were not visually verified after UI automation was stopped. Only the earlier redesigned Trainer view was observed.

## 2026-11-04 — Rust helper generation validation

- Added `--helper-smoke-test` and `--helper-fixture` for repeatable headless helper validation through the native app's actual Rust bridge and existing packaged Maker runtime.
- Added empty-library and owned-fixture checks, bounded helper generation with cancellation, progress events, and process/session cleanup without operating an installed game.
- Verified actual CLR helper generation, registered starter persistence, independent DLL/source/PDB/member-index SHA-256 checks, current-helper identity, typed Money member discovery, starter/accessor compilation, Roslyn completion, and artifact reuse.
- Exercised the generated helper against an owned fixture: independent readback confirmed Money `100 → 731 → 100`, followed by detach and fixture exit.
- The final release run passed all 12 checks in 7.619 seconds and generated an 80,896-byte helper DLL; evidence is in `.cache/rust-helper-smoke-final.json` and `.cache/rust-helper-smoke-final.log`. Isolated artifacts remain in `.cache/rust-helper-smoke-final-4f5261d22f0340b293d66492c27798ae`.
- Added regression checks for typed writable-member parsing and refusal to reuse a partially populated library. Formatting, all 31 workspace tests, and strict Clippy passed; the final release rebuild completed in 11.12 seconds.
- Documented the repeatable release-CLI command and its CLR-fixture scope. UI automation stopped before helper generation when the user pressed Escape; validation continued headlessly, and the open packaged app was preserved. New CLI flags are built in `rust/target/release/trainer-studio.exe`.

## 2026-11-04 — Direct Rust helper compiler

- Added `studio-helper` to emit CLR metadata, CIL, resources, portable PDBs, and truthful `.il` source listings directly in Rust. Retained readable C# reference companions and XML descriptions without using Roslyn to compile helper DLLs.
- Converted one-click CLR/runtime/native helpers, custom recipe builds, and discovered managed helper libraries to the Rust emitter while retaining C# discovery/planning, fixed broker support, and trainer-script compilation.
- Preserved typed aliases, player selection, collections, methods/hooks, enum/value-struct behavior, provider identity, and project/starter transaction safeguards.
- Added bounded cancellable emission, Rust provenance, generator/support/planner fingerprints, verified immutable outputs, and distinct cache identity. Rust-specific RPC routes and explicit missing-emitter errors prevent legacy C# fallback.
- Added `scripts/prepare-runtime.ps1` to prepare an isolated compatible runtime and update/verify all four portable-player Core DLL entries, their symbols/source copies, and the template integrity manifest. Preserved the original runtime package.
- Packaged the generator beside `Trainer Studio Rust - native helpers.exe`; all three launchers select this updated build while the already-open earlier desktop remains untouched.
- Passed formatting, all 39 Rust tests, strict Clippy, and all 149 forced-Rust .NET tests with zero skips in 17 seconds; evidence: `.cache/rust-generator-validation/rust-generator-final.trx`.
- Passed all 13 packaged helper checks: **3.356 s** complete first generation, **66 ms** emitter subprocess, **798 ms** cache reuse, and **9.386 s** total. Generated an **80,384-byte DLL** and independently verified fixture Money `100 → 731 → 100`; evidence: `.cache/rust-native-generator-final.json` and `.log`.
- Passed all 14 packaged runtime checks in **5.049 s** and both old-runtime/missing-emitter negative checks with no generated DLLs. No installed-game or visual UI validation was performed in this pass.

## 2026-11-04 — Native Rust application services

- Added a native Maker/Trainer JSON-lines host and Rust project storage, revision conflicts, backups, drafts, publication, assets, import/export, and portable-build services. The Rust desktop now selects this host instead of the original C# application hosts.
- Moved managed/native discovery, recovery orchestration, helper API planning, companion generation, provider snapshots, and transactional helper registration into Rust. DLL/CIL/PDB emission now runs directly inside the native helper pipeline.
- Added Rust process ownership, memory/scan/pointer services, controls, script lifetime and cancellation, managed field/collection resolution, adapter protocols, window identity, and helper execution. CLR libraries remain behind direct interop shims for user-script compilation and managed runtime primitives.
- Added Rust debugger orchestration, breakpoint/source validation, evaluation and paging, matching x86/x64 CLR integration, cancellation, shared process leases, and detach that preserves the target process.
- Added Rust action authoring, input/dependency validation, completion orchestration, adapter build/sample workflows, Unity preparation, and profile transactions. Fixed incomplete recipe defaults and launcher attachment reply compatibility.
- Added a native portable bootstrap/player path with bounded streaming archives, integrity checks, immutable extraction and cache repair. Shortened extraction folder names after an actual deeply nested Windows launch exposed the executable-path limit.
- Prevented stale script events from reaching either UI event protocol, rechecked active publications during library/open refresh, and required the accepted attachment and verified assets for live adapter inspection.
- Validated all 149 forced-Rust helper compatibility cases with zero skips; 57 discovery/native cases and 23 recovery cases passed. Actual native-host project/helper/publication/package round trips passed six checks.
- Validated all 14 general trainer fixture checks and all 13 generated-helper runtime checks. The helper resolver run generated an 84,992-byte DLL in 4.469 s overall, including 34 ms in-process Rust emission; fixture Money was independently verified at 731 and restored to 100.
- Validated a real native portable export, embedded-runtime extraction, warm reuse, exported Trainer library/helper assets, portable protocol restrictions, and corrupted-content rejection. Six checks passed; the debug export took 3.114 s.
- Validated owned x64 CoreCLR, x86 CoreCLR, and .NET Framework debugger fixtures, plus a compiled managed adapter sample using native process/startup-hook orchestration. No installed game was launched for these checks.
- Updated build scripts and architecture documentation. The existing Rust UI has no Draw game canvas; it now reports that limitation rather than accepting invisible drawing frames.

- Completed the in-game engine migration with Rust managed, native-game, and IL2CPP providers plus shared authenticated transport. CLR/Mono/Unity reflection and lifecycle bridges and small C/C++ loader/fault-boundary thunks remain explicit interoperability components; original C# builds stay available separately.
- Added Rust Apex, Glacier, and Enfusion facade execution; fixed boxed static value handling, provider architecture/identity checks, long-path staging, callback/handle cleanup, and cancellation drain before worker shutdown.
- Fixed numeric process-start identity validation, allowed script cancellation during synchronous activation preparation, and removed obsolete advanced-helper RPC remapping in the desktop bridge. Updated Maker's export wording to describe the native standalone player.
- Delivered `artifacts/rust/Trainer Studio Rust - native services.exe` and all three launchers using the separate `artifacts/rust-runtime-native` package. Preserved the original runtime, earlier Rust runtime, and already-open earlier desktop. Included matching native providers, x64/x86 CLR integration, symbols, sources, notices, and the native portable player.
- Final validation passed formatting, 120 Rust tests, strict Clippy, and 164 packaged forced-Rust .NET cases with zero skips. The single ignored external-injection test was executed separately and passed against owned x64/x86 fixtures. Final Core/Maker checks passed all 22 tests after the protocol/text adjustments.
- Packaged acceptance passed all 14 general runtime checks, 13 generated-helper checks, 4 x86 managed-target checks, and all 4 advanced helper routes. Live transaction, adapter, native/IL2CPP provider, and x64/x86/.NET Framework debugger fixtures also passed; no installed game or new visual UI acceptance was performed.
- Final helper timing: **2.559 s** complete generation, including **2 ms** in-process Rust DLL emission; verified reuse **2.328 s**, total helper smoke **11.924 s**. The **84,992-byte DLL** passed independent hashes, provenance, compilation/completion, and fixture Money `100 → 731 → 100` (`.cache/native-release-helper.json`).
- The final full-package portable export passed all six checks: build, extraction, verified cache reuse, published trainer/helper loading, portable protocol restrictions, and corruption rejection. Export took **2.721 s** and produced a **237,667,403-byte EXE** (`.cache/native-release-portable.json`).
