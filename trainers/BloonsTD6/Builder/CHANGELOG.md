# Builder changes

- Added headless visual action generation from supplied, verified raw-memory field specifications.
- Added exact typed inputs for cash addition, lives setting, and conditional cash addition.
- Added unattached script compilation, schema 2 storage, package round-trip checks, isolated publication validation, and optional installation/publication into an explicit data root.
- Added separate read-only verification and explicit control activation through LauncherHost, with process identity checks, normal target leases, evidence reports, and detachment.
- Added synthetic execution tests and real worker compilation tests; no Bloons offsets or default game specification are embedded.
- Added an explicit InspectOnly specification option that suppresses all mutating controls, with regression coverage and a clear read-only inspection label.
- Added an alternative Core AdapterDefinition specification with typed visual inspection, cash addition, conditional cash addition, lives setting, and optional cash setting controls.
- Kept adapter inspection outside the raw-memory read-only verifier; parameterless inspection uses explicit activation by its published control ID.
- Added exact target/source/asset/module checks, owned adapter copies for installation and publication, and adapter package round-trip validation.
- Added 29 synthetic adapter assertions covering separate read observations, single mutation calls, input/result failures, InspectOnly, compilation, packaging, import, and publication; all 51 builder assertions pass.
- Fixed the command-line builder's compilation after Maker added Rust helper planning. The builder uses Maker's compiled action generator and profile validator. Its 51 compilation, packaging, and execution assertions pass.
