# Single-EXE trainer implementation handoff

## Additions and fixes

- Added shared project-file ownership, schema 3 metadata, remembered inclusion flags, reference aliases, strict dependency validation, and `AssetPath(relativeName)`. Legacy schemas 1 and 2 remain readable.
- Added Project files and Build trainer EXE in Electron and classic Maker, with saved project snapshots, explicit game/file selections, validation, progress, cancellation, and transactional EXE replacement.
- Preserved project files through packages, duplication, archive, and restore. Archive handles unsaved edits and detaches the selected project; existing publications and exported EXEs remain available.
- Added a self-contained bootstrap and release-built player template. End-user assembly needs neither an SDK nor npm. Runtime and trainer archives have versioned lengths/hashes, locked staging extraction, atomic completion, and a reusable cache.
- Isolated bundled player libraries and persistent preferences from normal Maker/Launcher sessions. Bundled players hide authoring commands and reject a different simultaneously running build with the same bundle identity.
- Added portable PDBs with embedded source and matching source checksums to all three helper emitters. Builder history retains generated source, selected helper binaries, supplied symbols, and the matching original bootstrap/host/worker symbols.
- Added a bounded compilation cache keyed by source, options, and tracked dependencies; each run receives fresh globals, inputs, authorization, cancellation, output, and memory resolution. Untracked external references bypass reuse.
- Coalesced concurrent status reads within the active connection/attachment, retained fresh reads after completed actions, suppressed unchanged watch notifications, and promptly cancelled finished watchdog timers.
- Fixed build-screen selection refresh, pending checkbox-save races, double-click preparation, cancellation before dispatch, classic file-import races, and unchecked helper selections surviving unchanged regeneration.
- Added explicit per-project file-ID snapshots to build requests and remembered output-path identities, so different saved bundles retain independent settings and rebuilding an earlier path restores its identity.
- Fixed delayed failed status replies invalidating a newer attachment/action, and retained compiled-script dependency loaders until cancellation callbacks finish.
- Removed adapter source and PDBs from distributed trainer payloads while retaining their source, symbols, and matching DLLs in build history. Runtime command/module fingerprints and binary asset hashes remain validated.
- Fixed the newer net6/net8 helper-provider projects to copy their managed package dependencies into release output.

## Verification

- The complete regression script passed 103 trainer tests, 596 app tests, 95 Launcher tests, 16 recovery tests, and 235 Electron tests. Two opt-in installed-game tests were skipped. Synthetic Mono and Barotrauma checks also passed. Logs: `.cache/portable-full-tests.log`.
- Focused tests cover relocated `#r`/`#load`, same-identity DLL versions, transitive dependencies, selection persistence, package/archive round trips, On/Off compilation, symbol identities/source checksums, stale status responses, cancellation, corrupted bundles, and concurrent extraction.
- The first packaged smoke built an EXE with no SDK/npm on the child process PATH, removed access to original source and the builder library, extracted from an otherwise empty delivery folder, reused the warm cache, and ran 20 actions against an owned fixture. It verified selected content, absent unchecked files, and retained builder symbols.
- Initial observed timings: 7.31 seconds cold extraction/startup verification, 2.15 seconds warm cache verification, 1.14 seconds first action, 4.66 milliseconds median repeated action, and 15.6 milliseconds backend process-tree CPU over a three-second idle sample. These are local measurements, not performance guarantees or full Electron-window startup timings.
- Cache/compiler tests observed one backend status RPC for 20 overlapping refreshes and one compiler invocation for 20 identical requests. Watch tests preserve changed values, errors, and stop events while suppressing unchanged values.

## Release and repeatable checks

- Release location: `artifacts/trainer-studio-release-20261028-single-exe`. Open its `Trainer Maker.exe`; keep this builder folder intact. Only the trainer EXE produced by Build trainer EXE is distributed alone.
- Rebuild with `scripts/publish.ps1 -SkipZip -PackageDirectory artifacts/trainer-studio-release-20261028-single-exe`. Run the isolated delivery check with `node scripts/smoke-portable.cjs artifacts/trainer-studio-release-20261028-single-exe`.
- Bootstrap publishing uses `PublishSingleFile`, `IncludeNativeLibrariesForSelfExtract`, and a self-contained Windows x64 runtime, following Microsoft's [single-file deployment options](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview). PDBs remain builder-side.
- Build history is under the configured data root's `builds` folder. The bundled player cache is under `%LOCALAPPDATA%\TrainerStudio\portable\cache`; settings are under `portable\state`.
- Game installations remain external. Direct absolute supporting-file references must use the project-file map or `AssetPath`; arbitrary dynamically computed paths cannot be statically discovered. Third-party DLLs need their supplied PDBs; missing symbols cannot be reconstructed from binaries.
- Archive bytes are hashed before extraction. Warm launches validate the private cache inventory and rehash changed files; the private per-user cache is not a security boundary against a process deliberately altering both cached content and metadata.
- Clean Windows VM verification now passes with no installed modern .NET runtime/SDK or Trainer Maker; see the evidence and scope below. Windows' inbox .NET Framework used by Windows PowerShell is distinct from the modern runtime bundled by the trainer.

## Final release verification

- Published the refreshed release successfully; its packaging run passed all 244 Electron tests. The final portable build cases passed 19 tests, and the final stale-status/worker cleanup checks passed.
- Audited all 11 retained runtime DLL/PDB pairs and the original bootstrap PDB identity; verified 198 handwritten source document instances across 71 saved files with zero checksum mismatches. Generated obj documents were excluded explicitly. Evidence: `.cache/release-symbol-audit/results.json`.
- Final delivered-EXE smoke passed: 6.39 seconds cold verification, 1.99 seconds warm cache verification, 0.94 seconds first action, 4.52 milliseconds median repeated action, and 15.6 milliseconds backend CPU over three seconds. Evidence: `.cache/portable-smoke-2c74e222-ce58-47c9-a324-62bab30b8bd6/smoke-results.json`.
- Visually verified the standalone player lists only the selected fixture, hides authoring commands, attaches to the owned fixture, executes its bundled script, opens its overlay, and hides the overlay with its shortcut. The user stopped Computer Use with Escape during the final show-shortcut check; no further UI automation was performed. The owned fixture was stopped afterward.

## Clean Windows VM verification

- Passed standalone startup on a freshly installed Windows 11 Enterprise Evaluation x64 guest, build 26300, with 3 virtual CPUs, 4 GiB RAM, Secure Boot, TPM 2.0, and no network adapter. Baseline checks found no installed modern .NET runtime/SDK and no Trainer Maker. The guest never received a builder installation, a source checkout, or builder-owned source files outside the EXE.
- Copied only the generated trainer EXE into an otherwise empty delivery folder. Its SHA-256 was `5E20612C3835F06FA03482C0E31D3C083D9C2E5F8E80AF69CC43EAFB072871C2`. An ordinary desktop launch opened the visible Electron player and its real LauncherHost child; the host loaded CoreCLR from the private extracted cache. The delivery folder still contained only the EXE afterward.
- Verified the selected project and its two selected files, the absence of the unchecked asset, and SHA-256 hashes for all 1,198 recorded extracted files. Cold and warm verification used the same EXE; the warm launch reused the cache. A separate read-only library RPC probe supplements, rather than replaces, the actual GUI/backend process evidence.
- Recorded 147.6879061 seconds for cold extraction/verification, 0.6887225 seconds for warm verification, and 14.1092242 seconds for the visible player and backend to become ready after cache creation. These are measurements from this VM, not performance guarantees or a single combined cold GUI-startup measurement.
- Added a repeatable Windows PowerShell 5.1 guest harness with baseline inventory, bounded process startup, selected-content/hash checks, actual window/backend evidence, and owned-process cleanup. Fixed harness handling of long paths and JSON array comparisons; resumed the audit only after verifying unchanged extraction hashes and timestamps. Retained the initial 180-second timeout attempt and subsequent harness diagnostic attempts separately from the successful result.
- Evidence is retained in `C:\Users\Oliver\Documents\Codex\2026-10-28\finish-the-clean-windows-vm-test\results\latest-result.json` and `standalone-player.png` in that results folder. The task workspace also contains `Guest-Test.ps1` and `Package-Audit.md`. This verification required no product binary or runtime code changes.
- Passed a separate standard-user RPC check against an owned fixture in the same VM: exact-build attachment and six executions of the bundled `#load`/`AssetPath` script all returned `bundled content 7`. Its first action took 4,307.8845 milliseconds; the five repeated actions had a median of 9.9824 milliseconds. Runtime files came only from the EXE's extracted cache; no runtime was installed. Evidence: `results\fixture-result.json` in the task workspace.
- The owned fixture required a separate setup step to create its fixed-path directory and grant the test account access. That directory preparation used elevation; the actual player and fixture action checks ran as the standard user. The fixture check is distinct from the real GUI/backend startup check, and game installations remain external.
