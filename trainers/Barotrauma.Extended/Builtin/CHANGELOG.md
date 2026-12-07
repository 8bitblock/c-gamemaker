- Added 20 editable Barotrauma Maker modules using Maker's generated helper reference.
- Added character protection, recovery, crew revival, equipment repair/refill, campaign marks, character progression, submarine protection, room recovery, and held-item protection actions.
- Distinguished attached scalar controls from methods requiring the built-in game-thread helper runtime.
- Added explicit single-player checks to runtime actions, bounded inventory traversal, value checks, and repair read-back checks.
- Documented missing delegate-based item spawning and inventory stack coverage instead of advertising unsupported behavior.
- Added a reproducible source generator and import manifest; no game files or user-library profiles were modified.
- Corrected protection inputs to Maker's supported slider declaration and replaced the proposed automatic respec with the game's respec-token grant to preserve existing talents until the user chooses a reset.
- Fixed oxygen restoration to use the generated GetAffliction("oxygenlow", false) and Strength setter, avoiding protection-masked no-ops; added actual affliction-strength read-back checks for oxygen and blood loss.
- Added a single-player room firefighting action that clears a bounded snapshot of real fires and reports the remaining count.
- Added hand selection and a quality slider for equipped items. The action checks ownership and the hand slot before calling the game's quality setter and reads back the result.
## 13 November 2026

- Fixed held-equipment repair to scan the right and left hand slots, including a two-handed item only once.
- Fixed fire and damage protection to update the equipped item in the chosen hand and verify its flag after the change.
- Exercised all 25 controls in a disposable single-player campaign through the published trainer.
