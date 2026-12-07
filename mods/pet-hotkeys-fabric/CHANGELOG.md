# Changes

## 2026-11-04 — 1.0.0 for Minecraft Java 26.3

- Added rebindable G/H/J hotkeys for bulk taming, sitting and standing.
- Added server-controlled actions, loaded-dimension/radius options, action feedback, cooldowns and optional operator-only taming.
- Added support for eleven vanilla tameable mob types and compatible modded tameable classes.
- Preserved existing ownership, excluded nonsitting mobs from sit/stand, and prevented queued menu keypresses from firing after a screen closes.
- Added a Java 25 / Fabric 26.3 build, install instructions and real Minecraft server GameTests.

## 2026-11-04 — 2.0.0 client-only interaction automation

- Replaced the server initializer, custom network payload and direct pet-state writes with client-only normal interactions. No Pet Hotkeys server installation is required.
- Added hotbar item selection, paced taming attempts, riding/remounting for horse-family mobs, and normal dismount requests after taming.
- Added vanilla reach, wall and intervening-entity checks; sit/stand clicks only owned pets whose synchronized visible pose differs from the request.
- Added one-click posture commands with confirmation waits, cancellation on manual input/menu/world changes, and restoration of the original selected hotbar slot.
- Replaced the obsolete server GameTests with client integration checks using actual G/H/J keypresses in a disposable vanilla-behavior world.
- Updated installation instructions, supported items and client-only range/pose limitations.
- Added vanilla taming-failure acknowledgements before food retries, preventing delayed success from causing an extra pet-toggle click; scaled dismount waits to connection latency.
- Verified actual Minecraft client hotkeys, survival bone consumption, wolf/cat sit/stand, horse mounting/taming/dismounting, hotbar restoration, no stuck sneak, and protection of other-owned/out-of-reach/wall-blocked mobs. The complete client integration test passed.
- Shortened actionbar feedback after screenshot review found the earlier completion message clipped at the default window size.
