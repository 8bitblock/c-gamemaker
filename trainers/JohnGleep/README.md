# JOHN GLEEP small trainer

Five searchable controls for the installed Windows Steam game:

- **UFO invulnerability** — on/off; reapplies the damage modifier when a level resets it.
- **Game speed** — 10–300%; set 100% for normal speed.
- **Add credits** — 1–1,000,000 per press, subject to the game's credit limit.
- **Add peg coins** — 1–10,000 per press.
- **Read status** — reports the connection, active options and balances.

In Trainer Maker, select **JOHN GLEEP**, close any normally launched copy of the game, use **Launch game**, then **Attach**. The portable trainer uses the same sequence. Its menu has instant search; Ctrl+K or Ctrl+F focuses search in the normal player.

Credits and peg coins use the game's own commands and can be saved by the game. Trainer actions retain the game's console-use achievement restriction. Invulnerability and speed are session options: switching them off restores normal behavior, and losing the session connection removes the trainer's damage modifier and restores normal speed.

## Local session setup

The installed game files are read-only inputs. The shipped release engine disables external `--script` and remote debugging, so the companion prepares a private engine copy and a small startup configuration under `%LOCALAPPDATA%\TrainerStudio\JohnGleep\session`. The original game pack is mounted directly; it is not copied or patched. Normal launches use the game's existing saves.

Maker targets that prepared `JohnGleep.exe`, which keeps its existing strict process-path attachment checks. The companion records the original installed executable in `trainer-source.txt` beside the prepared copy. This export depends on that local setup; moving it to another PC or moving the game requires preparing the session again. Do not select an ordinary Steam-launched process for these controls.

From the repository root, after building both projects:

```powershell
dotnet build trainers/JohnGleep/MakerCompanion/JohnGleepSession.csproj -c Release
dotnet build trainers/JohnGleep/MakerClient/JohnGleepMakerClient.csproj -c Release
& trainers/JohnGleep/MakerCompanion/bin/Release/net48/JohnGleepSession.exe --prepare 'B:\SteamLibrary\steamapps\common\JOHN GLEEP\JohnGleep.exe' "$env:LOCALAPPDATA\TrainerStudio\JohnGleep\session"
node trainers/JohnGleep/install-maker.cjs --build
```

The installer backs up the prior project, replaces only the two unchanged catalog-only starter controls, preserves other user controls, imports the companion/client, compiles the scripts and publishes the project. `--build` also exports `artifacts/JohnGleep-Trainer.exe` using the updated searchable player.

The client authenticates the session's Windows pipe server against the registered companion file. The companion verifies that the loopback connection belongs to its child game process. Commands are restricted to the listed actions and bounded values, run on the game's main thread and are not retried after an unconfirmed write.

The bridge resolves named game APIs and validates their argument types. It does not search arbitrary byte patterns or generate a new helper on launch. A changed engine executable still requires Maker's accepted-build review; incompatible game API changes require updating this trainer.

## Validation and evidence

Game format/version, relevant methods and settings were inspected from the installed PCK using bounded extraction and entry MD5 verification. Local evidence is retained under `.cache/john-gleep-analysis`; generated source from the game is not bundled with the trainer. The owned minimal Godot fixture proves that a registered custom SceneTree can mount a pack before normal autoload and scene initialization. Additional protocol/action checks use owned mock autoloads.

The companion's `--test-session <prepared-exe>` mode starts an owned headless test process with an isolated application-data directory under the prepared folder. It is for validation only and does not use the normal game's saves.
