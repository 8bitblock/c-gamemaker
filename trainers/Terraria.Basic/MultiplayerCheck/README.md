# Terraria multiplayer and single-player regression checks

This Windows check runs all 24 published controls in Terraria 1.4.5.8 on a private vanilla dedicated server. A second client opens a solo world to check the time control in its supported mode. Each session copies the supplied player and world into temporary save directories and uses the shipped LauncherHost. The check closes its game processes and removes the copies on completion.

Run from the repository root with Steam running, Terraria's XNA 4 runtime installed, and the current Terraria trainer published in Launcher. Choose a Classic character and a regular, non-Journey world with a safe spawn.

```powershell
$world = Read-Host 'Full path to a .wld file'
$player = Read-Host 'Full path to a .plr file'
node trainers/Terraria.Basic/MultiplayerCheck/run.cjs --world "$world" --player "$player"
```

- The inspector check verifies the character and player slot on the client and server.
- The health, mana, maximum-stat, item, coin and buff checks read the results on the client and server. The item and coin checks use non-default amounts.
- God mode, ninja dash and infinite flight each get a gameplay check before enabling, while enabled and after disabling. The check applies a real hit, attempts a dash and attempts midair flight with depleted wings.
- The reach and mining checks place a dirt block in the temporary world and swing a Molten Pickaxe. The server's tile state confirms whether the client actually removed it. The tests compare the eight-tile reach limit and the near-range mining delay.
- The movement, gravity, water and lava exploration, loot magnet and infinite jump checks compare the player's native state with the toggle off, on and off again.
- Equipment loadout, random teleport and recall checks compare the two processes. The cursor teleport check first aims inside a solid block, then clears it and verifies the destination on the server.
- The time control reports that the server owns the clock when joined. In single-player, the check waits for the opposite day or night phase.

Use `--game` for another Steam installation, `--launcher` for a different LauncherHost build and `--publication` for a different published `trainer.json`. Use `--output <report.json>` to save the measurements from a successful run. Each run checks the publication's accepted game fingerprint and uses a temporary copy of the profile for attachment.
