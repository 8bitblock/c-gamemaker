# Offline KonFuze analysis

This directory contains a file-only disassembler and a pure stored-value proof model. It does not attach to a process, invoke a game method, allocate in the game, patch code, or write game memory. The findings are pinned to `GameAssembly.dll` SHA-256 `CAF18ADDE5B26658F65A8D040413624886FF90BB15C789A29DED4736F6E6689C` and metadata SHA-256 `FE394723C3FAC17693C519526ECA172B7A8BA400CE05D6CD9600670D97A8F3F9`.

The portable package includes this analysis note as the reference linked by the [external trainer guide](../README.md). `Analysis.csproj`, the proof model, and the recorded disassemblies are source-repository tools/evidence, not bundled application commands. The commands below require that repository, a .NET SDK, and your own matching game files. Use the bundled External CLI described in the parent guide to build trainer packages.

Run `dotnet run --project Analysis.csproj -- --self-test` for the arithmetic and state-model checks. The native disassembler accepts `<GameAssembly.dll> <recovered-type.json or 0xRVA> <output.txt>` and records the input SHA-256. Disassembly and recovered metadata evidence are in the repository's `artifacts/il2cpp-recovery` directory.

## Observed native behavior

- `KonFuze.ReadValue`, RVA `0x60B8F0`, resets `rngEncrypt` from `seedAtLastSet`, calculates an offset, reads one encoded buffer element, subtracts that offset, and compares the decoded value exactly with `honey`. The unequal/NaN branch reports a mismatch and sets the detection flag. The analysis never alters that branch or flag.
- `KonFuze.WriteRemoved`, RVA `0x60BEB0`, swaps a pooled ten-element buffer, selects a new encryption seed, advances the index RNG, and populates one encoded value and nine decoys. `Write`/`set_Value`, RVA `0x60C0F0`, then copies the former `honey` into `pot` and stores the new `honey`.
- `SeededRandom.Next`, RVA `0x2DD5B50`, advances a positive established seed with `(seed * 16807) % 2147483647`. `Range(int,int)`, RVA `0x2DD5F70`, takes the remainder modulo the exclusive range width. `SetSeed(long)`, RVA `0x2DD5FE0`, takes the absolute value.
- KonFuze layout: `rng` reference +16, `rngEncrypt` reference +24, `seedAtLastSet` Int64 +32, `honey` Double +40, `pot` Double +48, buffer reference +56. Each RNG's `currentSeed` is Int64 +16. Array length is native-sized at +24; Double elements begin +32.

For established positive seeds in `1..2147483646`, let `S=seedAtLastSet`, `N=(S*16807)%2147483647`, `E=(N%999999)+99999`, and `I=rng.currentSeed%10`. The read equation is `buffer[I] - E == honey`. Starting after `N`, the next nine LCG states produce the expected decoy values in ascending element order, skipping `I`. A completed read leaves `rngEncrypt.currentSeed=N`; a completed write leaves the tenth advanced state.

`KonFuzeInvariant.Plan` validates this complete state, restricts proposed targets to finite integers in `0..1000000000`, checks exact floating-point add/subtract roundtripping, and describes exactly three data edits:

- Existing buffer element at `buffer+32+8*I`: old encoded value to `target+E`.
- KonFuze `honey` at +40: old value to target.
- KonFuze `pot` at +48: prior history to the old `honey`.

All object references, seeds, other buffer elements, and detection state remain unchanged. This is a consistency-preserving alternative state, not a replay of the game's pooled-array setter.

## Concurrency boundary

The three addresses cannot be updated atomically with ordinary external memory writes. Suspending a process alone is insufficient: a thread can already have loaded the old encoded value and compare it with a newly written `honey` after resumption. An external implementation must first establish a quiescent state, validate snapshots again while held, perform checked writes with rollback on failure, and resume every suspended thread in a finally path. This model does not establish that such a quiescent state exists in a particular live session.

The complete executable section spans are `.text [0x1000,0x4BD400)` and `il2cpp [0x4BE000,0x3E4E800)`; conservative page-rounded ends are `0x4BE000` and `0x3E4F000`. Rejecting any paused RIP or active-stack return address in these ranges also covers inlined/shared-generic accesses. Persistent IL2CPP worker frames can cause permanent conservative rejection. Never relax that check automatically after a failure.

The critical analysis bands are KonFuze `[0x60B280,0x60C6A0)`, SeededRandom `[0x2DD5910,0x2DD61B0)`, RandomExtensions.RandomAdapter_Seeded `[0x2DD11A0,0x2DD1370)`, and the shared seed getter `[0x4C0EA0,0x4C0EB0)`. The extra adapter band contains four verified inlined RNG implementations. Per-entry exception-table or leaf bounds are exported to `*.ranges.json`; a logical native method may span several unwind entries. Use the complete bands, not just the first unwind entry of each named method.

## Critical-operation closure evidence

Run `dotnet run --project Analysis.csproj -- <GameAssembly.dll> --scan-critical <output.json>` to reproduce the pinned-file scan. It decoded all 65,326,080 executable raw bytes in 455,051 function/gap ranges, using 271,094 exception-table entries to restore decoding boundaries; it also swept raw bytes independently of instruction alignment for relative direct branches and distinctive arithmetic constants. The results are `artifacts/il2cpp-recovery/konfuze-critical-scan.json`, with reviewed candidate disassembly in `konfuze-scan-candidates.txt` and `seededrandom-clones.txt`.

- The four direct calls to `WriteRemoved` occur at `0x60B2B9`, `0x60B861`, `0x60C104`, and `0x60C2C6`. Their post-call old-honey/history/new-honey sequences all remain within the KonFuze band. No direct call or tail branch to `SetHoney` was found outside that band.
- The scalar old-value-copy/new-value-store scan found those four sequences plus `SetHoney` at `0x60BD10`. Its sixth candidate, `0x389DD55`, is a false positive: a rolling-statistics routine modifies the loaded register and later reloads the history field; it maintains two Single arrays and sums/products, rather than copying KonFuze history.
- All seventeen direct scalar comparisons with an object field at +40 were inspected. Only `0x60B9FD` compares a decoded buffer element against `honey`. Other hits are bounds/rectangle operations (`0x114F3C0`, `0x1260ABA` through `0x1261973`), value equality after a distinct class check (`0x11ADC10`, class slot `0x4FA8A58`), vector/status comparisons (`0x1549F30`, `0x154A3F0`), or a native time/delegate timeout (`0x39A1C50`). The latter cases have no protected-value seed/buffer/offset computation.
- The raw sweep found 21 occurrences of 99999 and ten of 999999, all accounted for by decoded instructions. Their offset arithmetic and all four direct calls to the encryption Range routine are inside KonFuze. The other occurrences are limits, sentinel values, and bound comparisons.
- All fourteen raw occurrences of the LCG quotient constant `0x8000000100000003` and all eighteen decoded multipliers 16807 lie in the SeededRandom band or its four adapter implementations. Metadata type 25765 confirms the latter are `NinjaKiwi.Common.RandomExtensions+RandomAdapter_Seeded.Next` overloads and `NextDouble`.
- `konfuze-critical-bands.json` provides the exact four ranges and their independent SHA-256 values, totaling 7,840 bytes. All 790,017 non-padding PE base relocations were checked with conservative eight-byte overlap spans: none intersects these ranges. File bytes and unchanged loaded bytes can therefore be compared directly despite ASLR.
- A parent-owned read-only quiescence probe identified an actual broad-guard blocker at `0x1517135`. Its enclosing unwind record begins `0x15170B0`; the paused instruction is `mulss xmm3,xmm0` within four-Single vector dot arithmetic loaded from object+168 and a static vector. The offline disassembly is `quiescence-blocker-1517135.txt`. That computation does not touch the KonFuze layout.

For this exact unmodified build, these findings support testing a stop-and-validate transaction that rejects any paused instruction pointer or complete-active-stack word in any of the four bands, verifies their loaded hashes, and retains all class/owner/array/seed/decoy/snapshot checks. An indirect call into a guarded method is covered by its current instruction pointer; a guarded method currently inside a nested callee is covered by its active return address. Once a protected read returns a scalar, an unrelated caller may retain that old number and later perform an ordinary coherent game write. This may change the resulting value after resumption, and no persistence is promised.

The scan is bounded static evidence, not a formal proof of arbitrary machine-code dataflow. It does not establish safety for another build, runtime-generated or patched code elsewhere, unknown reflection/native field writers, or incomplete thread/stack inspection. A failed loaded hash, incomplete stop/stack scan, stale object graph, or failed invariant comparison must still abort before changes. No target-memory access or write is performed by the analysis utility, and its results alone are not live acceptance evidence.

## Match ownership and game-side differences

- `InGame.get_IsCoop`, RVA `0xA8FD40`, tests whether `InGame+224` is non-null. Single-player scope also requires one player context (`InGame+112` List, count +24) and non-spectator bridge (byte +56).
- `Simulation.cashManagers` is at +600. Its Dictionary fields are entries +24, initialized count +32, free-list +36, free count +40, version +44, comparer +48. The native `TryGetValue` at `0x261AD90` and `FindEntry` at `0x2603390` establish Entry stride 24: hash +0, next +4, Int32 key +8, manager reference +16; array data starts +32. Bucket heads are one-based; linked `next` indices are zero-based. Enumerate and validate initialized/live entries, do not assume array slot zero. Reject duplicate keys, inconsistent counts/chains, missing references, or more than one live manager for this initial single-player scope.
- `CashManager.cash` is reference +16 and `isActivePlayer` is byte +25. Require the unique live entry to be active and both manager and cash object classes to match their recovered types. Preserve and report its actual dictionary key.
- `Simulation.SetCash` at `0xB4D5D0` calls KonFuze.Write and sets `Simulation+360` (`hasCashChanged`) to one.
- The normal health setter at `0xB535A0` applies soft caps, clamps against `maxHealth` (wrapper at Simulation+408), sets `hasHealthChanged` at +361, and runs gameplay/statistics callbacks. Editing the existing health wrapper at Simulation+656 does not run those callbacks. Limit an initial direct-value control to integers `1..current maxHealth`; describe it as a match-value edit, not execution of the setter. The sandbox setter and `SetHealthDirectlyWithoutNotify` have different allocation/max-health behavior and are not reproduced by this plan.

## Additions and fixes

- Added a SHA-bound offline PE/Iced disassembler with executable-section and method-range evidence.
- Added an independent transcription of the native LCG arithmetic and full ten-slot KonFuze consistency checks.
- Added a pure three-field update plan with expected before values and exact numeric constraints.
- Recorded dictionary ownership, single-player guards, setter side effects, and the unresolved live-quiescence requirement.
- Identified the all-controls string-pointer defect: packed IL2CPP UTF-8 names/namespaces are not eight-byte-aligned object pointers. Saved InGame evidence uses name address modulo eight of five and namespace modulo eight of four.
- Updated the exact-script fixture to pack every type-name and namespace string at unaligned byte addresses while retaining aligned objects, and added a regression for the captured residues and single-player dictionary key `-1`.
- Added a complete executable-section scan for protected-value call sites, scalar comparison/history-copy candidates, and alignment-independent arithmetic constants.
- Identified and included four genuine inlined SeededRandom adapter methods beyond the original method band.
- Exported exact critical-code hashes and verified zero overlap with all PE base relocations; documented reviewed false positives, the actual broad-guard blocker, and the remaining evidence limits.
