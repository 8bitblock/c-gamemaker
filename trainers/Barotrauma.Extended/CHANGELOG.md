# Changes

## 2026-10-31

- Expanded Barotrauma Extended from 24 to 28 controls with emergency recovery, repair for held equipment, adjustable campaign marks, and exact-ID item spawning.
- Added 1–20 quantity sliders to all ten quick-spawn shortcuts; retained their original quantities as defaults.
- Added an adjustable 1–1,000,000-mark campaign-bank action alongside the existing money presets.
- Kept protection toggles unchanged during emergency recovery and prevented its later steps from applying to a different controlled character.
- Preserved existing canonical control IDs and assigned hotkeys on reinstall; retained custom controls.
- Shared the verified game-assembly allowlist between Setup and Bridge and added a second assembly check after compilation.
- Added exact-build support for Barotrauma 1.13.5.0 after comparing 56 API contracts and ten key recovered classes with the 1.13.4.0 evidence; retained the old accepted hash. This is static revalidation, not a new live gameplay test.
- Corrected the normal visibility mode name to the game's `Transparent` enum member and used verified enum names instead of numeric values.
- Passed 135 Setup generation/compilation assertions, 84 bridge checks, 29 Client checks, and 34 Tools checks; all 31 generated scripts compile in an unattached worker.
- Kept new-action live gameplay validation explicitly separate from synthetic checks and script compilation.
- Added `--separate` and the installer switch `-Separate` to create **Barotrauma Expedition Workshop** with a stable distinct profile and control IDs, leaving the previous editable profile and its custom controls intact.
- Kept separate installation previews, revision protection, publication checks and backups; added tests for identity isolation, repeat installation and preservation of the original profile.
