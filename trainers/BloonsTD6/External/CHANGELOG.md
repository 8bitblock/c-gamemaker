# Changes

## 2026-10-31 — Resource Workshop

- Added `-Extended` specification generation for a separate **Bloons TD6 - Resource Workshop** profile with 16 controls, preserving the original four-control trainer identity and generation path.
- Added minimum cash reserves, challenge costs, percentage scaling, budget caps, healing, life penalties, full recovery, life percentages, conditional rescue, glass cannon, and two configurable cash/life exchange challenges.
- Combined cash/life actions use one guarded transaction; trades charge or reward only lives actually transferred and enforce available cash, maximum lives, a one-life floor, and the existing cash ceiling.
- Report already-satisfied targets and unneeded rescues without writing; reject additional workshop actions after a match has reached zero lives.
- Preserved protected-value encoding/history/UI flags, all four loaded-code bands, exact-build identity, and read-only shield/maximum lives.
- Passed 423 focused synthetic assertions, including all 16 real script compilations, package round-trip, isolated publication, and 185 new Resource Workshop assertions. No live game was attached, launched, or modified; the new combinations still need live gameplay verification.

## Earlier changes

- Added a separate external trainer builder with stable profile/control identities and exact executable/runtime/module hash checks.
- Added whole-unit cash/lives input contracts and required supplied inspection/source bodies; no placeholder BTD6 mutations are generated.
- Added unattached compilation, project-only package export/import, isolated publication verification, and explicit optional installation/publication.
- Preserved unrelated profiles and rejected replacement of any differing same-ID draft or publication.
- Kept analysis tools, script sources, and self-tests outside the builder compilation glob.
- Added synthetic typed-input, fractional-cash preservation, dynamic lives-limit, storage/package/publication, and compile-failure regressions.
- Added byte-addressed tests that compile and execute the exact current `Scripts/ProtectedMatch.csx` source, reporting its SHA-256 with the result.
- Verified protected-value decoding and the encoded slot, honey, prior-value pot, and notification flag changes; shield and maximum lives receive no replacement ranges.
- Covered nonzero dictionary slots, bucket reachability, growth/reordering, duplicate/missing managers, pairwise storage aliases, invalid seeds/decoys, stale snapshots, rejected compare outcomes, code-quiescence refusal, and cancellation.
- Verified inspection never submits a compare-write request and mutations remain within the broker's range/byte bounds with both complete executable-section guards.
- Passed 180 exact-helper synthetic assertions and 213 combined external builder assertions; these checks did not open a game process and do not establish live-game behavior.
- Added canonical KonFuze/SeededRandom class-root fixtures and rejection tests for same-named wrapper/RNG objects with different runtime class identities.
- Final strengthened-helper verification passed 186 exact-helper assertions and 219 combined synthetic assertions; helper SHA-256 was `FC97794C350520AF74D79CA440B83C84B2BC58ED71798314593B9F391F36B61C`.
