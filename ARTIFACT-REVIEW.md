# Artifact review update — 31 October 2026

Compared every first-party assembly version (types, members and string literals) and every distinct `app.asar` in `artifacts` against `artifacts/current` and the repository source, focusing on the 30 folders created after the 29 October review.

| Finding | Where it was | Change |
| --- | --- | --- |
| Barotrauma Extended bridge and setup with 1.13.5.0 support, emergency recovery, held-equipment repair and the separate Expedition edition; BTD6 External with the 16-control Resource Workshop | Built only into `dual-trainers-20261031-release` and `dual-trainers-20261031`; `current/trainers` still had 26/30 October builds and stale guides | Rebuilt from source with the `publish.ps1` steps. All three binaries are byte-identical to the tested 31 October release. |
| Portable player `bridge.cjs` lacked the 31 October non-ASCII transport fix | Only the Launcher's own `app.asar` had it; every `player-runtime.zip` was older | Rebuilt the player's `app.asar` entry from source and updated the template hash. The delivered-EXE smoke test passed all nine checks. |
| Maker UI lacked the ID lookup screens | Only in `id-lookup-20261030` | Already carried over earlier on 31 October. |

Everything else that older builds have and current lacks is an earlier version of code or text that was later replaced: reworded messages, refactored records and signatures, the BepInEx IL2CPP installer removed on 31 October, and classic Maker's snippet menu, replaced on 30 October by the Starter, input and Module guide buttons. The patched packaging scripts are `scripts/consolidate-current.ps1` and `scripts/deliver-il2cpp-attach.ps1`; replaced files are backed up in `artifacts/previous-main-before-consolidation-20261031` and `artifacts/previous-main-before-il2cpp-attach-20261031`.

Still referenced from outside `artifacts`: the Launcher's **Barotrauma Extended** publication starts `artifacts/portable/trainers/Barotrauma.Extended/runtime/Barotrauma.Extended.Tools.exe`, and the Barotrauma Maker project uses `artifacts/barotrauma-source` as its debugger source. The Barotrauma helper scripts read `artifacts/builtin-game-helpers-20261031`. No game folder or runtime registration references the project.

# Complete artifact review — 29 October 2026

`artifacts/current` is the main build. This review restored a lost helper-runtime error-handling behavior and missing BTD6 command-line delivery tools. No additional missing Electron capability was identified in the inspected versions. All historical editions remain separate in their original locations. The main build before these changes is also preserved in `artifacts/previous-main-20261029`; all 6,034 backup files were verified byte for byte before updating current.

## What was carried into main

| Finding | Evidence from an older edition | Current change |
| --- | --- | --- |
| Helper errors could permanently stop the runtime server | The single-EXE release bounded error messages to 16,000 characters and returned failures for rejected requests. The later server could throw an uncaught `InvalidDataException`. | Restored bounded, structured errors, rejected-request handling, and continuity after malformed messages. Kept current cancellation, game-thread dispatch, persistent rules and replay protection. Rebuilt all five runtime providers and the portable-trainer template. |
| BTD6 Builder executable and guide missing from the package | `btd6-tested-build/trainers/BloonsTD6/builder` | Restored `trainers/BloonsTD6/Builder/BloonsTD6.Builder.exe`, rebuilt against current Core and shared services. |
| Older editions supplied ready-made inspector and external trainer ZIPs, but main lacked a complete local creation path | `btd6-tested-build`, `btd6-external-build`, `btd6-fixed-overlay-build` | Added an exact-build, local-path inspector specification generator and bundled the current External CLI. The tools rebuild packages for the selected local game installation; historical ZIPs remain in their old editions. |
| Linked BTD6 documentation absent from main | Older root BTD6 and External/Analysis READMEs | Bundled updated guides with the restored executable paths. Both specification generators now work in Windows PowerShell 5.1 as well as PowerShell 7. |

The publishing script includes the restored utilities, scripts, guides and this report, so subsequent full builds retain these additions. Existing user projects and installed game components were not migrated during this review; immutable helper snapshots retain their existing binaries. Regenerating a helper uses the updated provider when required by its new content hash.

## Coverage

The initial inventory contained **72 directories and 75 root files**. The [complete classification](artifacts/artifact-review-20261029/releases/top-level-coverage.json) records each entry and its disposition. This includes 21 historical combined releases, one classic-only publish, current, three staging directories, archives, probes, fixtures, saved trainers, logs, screenshots, recovered game material and verification evidence. Fixtures and proprietary game files were classified and retained separately from application features.

- **Electron:** 24 loose ASARs and all 78 ZIPs inspected; 17 distinct application packages. Compared application-owned files, complete source diffs and feature identifiers, including 517 distinct removed source lines. All 29 non-manifest current application files match repository source. The package manifest differs only in expected packaging metadata. [Electron findings](artifacts/artifact-review-20261029/electron/electron-audit.md).
- **Managed code:** 1,007 binary copies, 184 distinct DLL revisions, including one native test fixture. Compared product types/members, matching PDB source checksums and focused decompilation of changed methods. The current baseline's 168 repository source paths matched their recorded checksums. This deeper inspection found the runtime-server regression described above. [Managed findings](artifacts/artifact-review-20261029/managed/report.md).
- **Releases and archives:** compared root docs, trainer assets, notices and the two root distribution ZIPs. The ZIPs match existing unpacked editions for all paths and sizes and all 124 selected application/document hashes; both checksum sidecars are valid. No unique application version was found only in those archives. [Release findings](artifacts/artifact-review-20261029/releases/report.md).

Older Publish/Accept build buttons, archived-project restoration and running-process selection were moved to current workspaces, not lost. Classic Maker remains available through `TrainerStudio.exe`. Current navigation, editor improvements, helper generation, x86 workers, debugger/recovery tools, overlay behavior and portable builds were retained.

The old Unity library download cache remains optional rather than bundled. Unexecuted native BTD6 Loader/Adapter work, game copies, diagnostic probes, old machine-bound generated helpers and historical evidence remain separate. They were not promoted into the main application.

## Verification

- Six new pipe-level regression cases cover the restored behavior; five were run before the fix and failed. The full runtime suite now passes **27/27**. Invalid requests execute nothing, a subsequent valid request works, and replayed request identities do not repeat a mutation.
- All five provider builds completed with **zero warnings and zero errors**. The real .NET Framework bootstrap and hook fixture passed **22 checks**. Provider snapshot/setup tests passed **17**, with **2 opt-in game-copy tests skipped**.
- BTD6 Builder and External self-tests passed **51 + 238 assertions** against the packaged main worker. Both delivered CLI executables also compiled and round-tripped actual exact-build specifications: one read-only inspector action and four external actions. These checks used file analysis and unattached compilation, not gameplay.
- Both specification generators passed **22 checks** under Windows PowerShell 5.1, including drive/UNC paths, exact-build checks, missing/modified-file rejection and existing-output preservation.
- The rebuilt standalone trainer passed the delivered-EXE smoke test: isolated library, selected assets only, unavailable original sources/catalog, no SDK on PATH, cold/warm extraction, **20 fixture script activations**, and retained bootstrap symbols.
- [Package and preservation verification](artifacts/artifact-review-20261029/final-verification.json) records provider/template parity, changed main files and historical-file preservation. [Previous-main file manifest](artifacts/artifact-review-20261029/previous-main-manifest.json).

## Evidence limits

This is a static historical comparison plus focused runtime and packaging tests, not exhaustive execution of every old version or game feature. Every managed method body and third-party dependency was not compared semantically. REA graph analysis reports partial/dynamic coverage; unknown graph entities were not counted as missing features. The audit reports record exact evidence identities and limitations. Full working evidence, extracted first-party sources and diffs remain under `.cache/artifact-consolidation`; compact inventories and reports are retained under `artifacts/artifact-review-20261029`.

The inherited 1 MiB successful-response limit remains: an oversized successful result can close that request's connection, but now cannot terminate the server through `InvalidDataException`. The historical inspector's live evidence covers its recorded single-player session only; rebuilding it does not prove behavior in another match or changed build. No game was launched or attached and no user trainer library was changed for this review.

## Additions and fixes

- Restored helper-runtime error resilience and added six regression cases.
- Restored the BTD6 Builder, added the External CLI and local inspector generation, and repaired portable documentation and PowerShell compatibility.
- Updated main providers and its portable export template while preserving the prior main and every historical edition separately.
- Added complete artifact classification, comparison evidence, validation results and preservation records.
