# Unverified BTD6 adapter candidate

Live adapter work was stopped at the user's request. This candidate was never loaded into BTD6 and performed no game actions. It is excluded from the delivered read-only trainer and portable app bundle.

Completed checks are limited to Release compilation, manifest/asset packaging, and one local CTest fixture covering hooking and validation. These checks do not establish BTD6 runtime compatibility, main-thread execution in BTD6, or correct game edits.

The source targets one observed Windows Steam build. It contains exact game-module hashes, field/method signatures, native method addresses, and prologue checks; calls the exported IL2CPP APIs; and intends to dispatch a fixed command set after the verified InGame.Update method. It does not expose arbitrary method calls or install a general game loader. Candidate assets are retained under `artifacts/btd6-verification/adapter-build-01` for inspection only.

Future live validation needs explicit renewed authorization and a separate test account. Review process lifetime and hook behavior before loading; the implementation pins itself for the target process lifetime. Restarting the game would be required to replace a loaded candidate. Game methods may partially change state before returning an exception; no automatic retry is appropriate.

## Additions and verification limits

- Added fixed-build native adapter source, manifest packaging, and a local native fixture.
- Added game-thread dispatch, fresh current-match resolution, strict numeric contracts, process identity checks, and readback checks in source.
- Fixed native startup status ordering, hash-buffer cleanup lifetime, metadata null checks, and worker-thread lifetime handling during source review.
- Left all real-game adapter runtime acceptance unverified; no native candidate was installed, loaded, or published.
