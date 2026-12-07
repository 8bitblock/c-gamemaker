# Changes

## 2026-10-31

- Added the Tower Workshop client with exact executable, process-start, image-base, and named-pipe server identity validation.
- Added typed bounded request/response envelopes shared with the game-side plugin; actions are sent once and timeout messages retain uncertain-outcome context.
- Added a game-thread dispatch queue with per-frame updates, immutable arguments, bounded request history, duplicate suppression, deadline checks, and cancellation before execution.
- Added an exact-build BepInEx IL2CPP plugin entry point using the previously qualified Unity component registration pattern.
- Passed 26 owned-fixture protocol, dispatch, and transport checks. These checks do not execute or modify the real game.
