# Your Only Move Is HUSTLE

The **Your Only Move Is HUSTLE** project uses the normal Windows Trainer Maker workshop, Trainer Launcher and portable player. All 16 actions are editable C# controls. The release targets Steam build **23959498** and works with mods disabled.

## Open the normal trainer

- **Maker** — Open the existing HUSTLE project in **Trainer Maker → Projects → Trainer workshop**. To bring it into a different Maker library, import the [editable trainer project](Yomi-Hustle.trainer.zip), choose the installed `YourOnlyMoveIsHUSTLE.exe`, and accept the supported build.
- **Launcher** — Select the published HUSTLE trainer, or open the [portable player EXE](../../artifacts/Yomi-Hustle-Trainer.exe). The export includes the normal Electron player and runtime in one file. If the game is installed elsewhere, use **Locate game** in the portable player and select the supported executable.
- **Connect** — With Steam open, click **Launch HUSTLE and attach** in the trainer. It waits for the game's trainer session and attaches automatically. If HUSTLE is already running from Steam, finish or save your match and click **Restart HUSTLE and attach**. Confirm **Restart and attach** to ask that game to close normally and reopen it through the trainer. **Keep game open** leaves the match running. If a trainer session is already ready, use **Attach to HUSTLE**.

## Edit a move in a local match

1. Start a singleplayer match, choose an attack in HUSTLE, and run **Edit combat boxes and timing (singleplayer)** from the trainer. **Follow in-game selection** tracks the move you pick before you lock it in. You can also pin a move from the **Move** list.
2. Choose the fighter and, for an attack with several hitboxes, the **Hitbox**. Select the orange **Attack hitbox** or cyan **Fighter hurtbox**. Drag inside the box to move it or drag a corner to resize it. For exact values, enter the center and half-width/half-height and click **Apply box**. The hurtbox belongs to the selected fighter across moves. Attack edits belong to the selected move and hitbox.
3. To change when the attack connects, set **First active frame** and **Active frames**, then click **Apply timing**. For example, `8` and `3` schedule frames 8–10 if the move reaches those frames. A first frame of `0` removes scheduled activation. Some stock attacks use `0` because their own script turns the box on.
4. Each edit enables its own checkbox. Uncheck it to restore the original value, or check it again to reapply your edit during that match. Changing moves keeps the edits you made for each attack.

For a projectile, pick its entry under **Hitbox**. The canvas uses the projectile’s origin, and its frame count starts in the projectile’s attack state. Ninja’s **Shuriken (Fireball)** exposes its box before the move starts. For a move that creates its projectile in script, such as Cowboy’s **Lasso**, turn on **Show prediction** and select the attack in HUSTLE so the editor can identify its spawned boxes. Moves such as **Wait** have no attack hitbox.

## Repeat the original combat experiments

The validation runner starts a fresh, isolated copy of the installed game with mods off. It plays each attack with original, edited and restored settings and checks the defender’s HP and the game’s contact signal. Run it from the repository root.

```powershell
.\scripts\Test-YomiCombatEdits.ps1
```

- **Defender hurtbox.** Cowboy’s Pommel dealt 40 damage on tick 4. Shrinking and moving the defending Cowboy’s body hurtbox made the same strike miss. Restoring the box brought back the 40-damage hit on tick 4. The test updates both the active box and the dimensions that the Wait action restores when it starts.
- **Attack timing.** Ninja’s grounded Punch was active on frames 4–5. Moving its activation to frame 8 and extending its duration to three frames produced active frames 8–10. The first contact and 35 damage both moved to tick 8. Restoring the hitbox and its entry in the move’s activation schedule returned contact to tick 4.

Use `-Trial Hurtbox` or `-Trial HitFrame` to repeat one experiment, and `-GameDirectory` if Steam is installed elsewhere. [Recorded frame and HP data](../../artifacts/trainer-validation-20261113/yomi-combat-edits.json)

## Multiplayer

The opponent can play the stock game. After both players finish character selection and the fight begins, use **Inspect fighter** for either seat. **Inspect turn** shows your local preview, the decision tick, whether the other player has sent ready, and a committed move once your client receives it. The opponent’s preview stays on their computer.

1. Join a two-player match. With your **Lock In** button still open at a synchronized decision tick, run **Send ready (multiplayer)**. It automatically detects your seat.
2. Turn on **Show prediction** in HUSTLE. When the opponent’s committed move arrives, their ghost plays it against your current selection. Pick another move or change your aim to try a different response.
3. In the trainer, **Lock position** gives stage X/Y, offset and distance from your fighter, and facing when available. **Move direction**, **Directional influence** and **Target at lock** have their own cards. **Move inputs** and **Committed options** show details such as block height, flip and free cancel. Open **Script results** for the submitted move data and extra options, including false, zero, null and unfamiliar fields. Exceptionally large reports identify partial detail. **Read opponent move (multiplayer)** also works independently and leaves your ready flag alone.
4. When you’re ready to submit your response, press **Lock In** in HUSTLE. The preview ends with the decision. Repeating **Send ready** on the same turn sends one notification.

While **Send ready** watches for a move, the player shows **Script running**. Click **Stop** if you want to run another control. The game still previews a lock received on that decision. Use **Read opponent move** to refresh the trainer cards.

When the native prediction is hidden or unavailable, the trainer can show a stage marker for the received move. A gold ring marks the opponent’s position at lock-in, teal arrows show move direction, a blue-violet arrow shows DI, and a pink cross marks a known target. The trainer cards give the submitted coordinates.

### Preview your response in the normal prediction

With **Show prediction** on and **Lock In** still open, **Inspect turn** and **Read opponent move** both preview a move your game has already received. Neither control sends readiness. Use **Send ready (multiplayer)** to request the move before choosing your own. The native ghost uses the received action, aim, DI and extra options. The **Game prediction** card in **Send ready** and **Read opponent move** reports the preview status.

The opponent’s action panel highlights their committed move when it has a visible button. For a directional move such as **Jump**, the panel shows the submitted aim and DI. If a character-specific selector cannot display the received value, the trainer hides that selector. The ghost still uses the submitted input, and its value is available in **Script results** from **Read opponent move**.

In **Trainer Maker**, open the HUSTLE project’s **Trainer workshop**. Run the saved **Send ready (multiplayer)** control and look in **Output** for **Game prediction**. The ghost itself appears in the game window. **Read opponent move (multiplayer)** reports the current decision in the same Output pane.

For example, against Cowboy’s **Back Slash**, you can select **Block**, watch the ghost, then select **Jump** and watch the same slash play against your jump. The preview follows the match’s **Prediction Enabled** rule and your prediction speed and freeze settings.

### Host settings before the fight

In a Steam lobby, the owner can change the stock settings **before sending or accepting a challenge**. For a non-Steam match, the host can change them at character select before choosing a fighter. The stock game sends those settings to both players for the upcoming fight.

| Control | Effect in host setup |
| --- | --- |
| Set health percentage | Starting HP for the selected seat, in even percentages from 2 to 100. |
| Set super bars | Starting meter for the selected seat, from 0 to 9 bars. |
| Set infinite resources, directional influence or perfect parry assist | The stock rule applies to both fighters. |

Once a fight has started, both peers simulate its HP and resources from the same inputs. Mid-fight practice refills and fighter edits have no stock multiplayer command. Their singleplayer controls remain available in local matches.

## Browse network methods

In **Trainer Maker**, select the HUSTLE project and open **Inspect → Network methods**. Search for part of a method name, or leave the search blank to browse. Each entry identifies the owning script, signature, networking evidence and source line. Maker reads a catalog extracted from the supported stock build while the game is closed.

For example, select `send_action` to see its four arguments in order (`action`, `data`, `extra`, and `player_id`). The script leaves their types unspecified. Search for `multiplayer_turn_ready` to see the readiness notification. The stock scripts in this build contain no declaration for `send_account_update`.

The matched build declares 45 active RPCs (remote procedure calls) on its Network singleton. Maker generates named C# methods for these declarations. Select a callable **Network** row, choose the local or opponent form under **Call to insert**, then click **Insert into script**. Press **Tab** to fill the arguments. To run the control, connect through the HUSTLE launch button and join multiplayer.

A method's stock name invokes its receiver on your client. The suffix `_to_opponent` sends it to the opposing peer. A successful outbound reply confirms dispatch. Each receiver follows the game's normal behavior, which can include sending further messages. Methods that use fighters or character selection need the corresponding game state.

```csharp
#r "YomiMakerClient.dll"
var network = new global::YomiPractice.Maker.Network(Api, AssetPath("YomiSession.exe"));
await network.send_chat_message_to_opponent(1, "Ready for a practice round?");
```

Methods with optional parameters have C# overloads. For example, `sync_character_selection(1, "Ninja")` lets the stock receiver use its default style, and `sync_character_selection(1, "Ninja", style)` supplies your style. Scripts can also use `network.CallLocal("opponent_tick")` or `network.CallOpponent("send_chat_message", 1, "Hello")` to select a declared method by name.

Calls accept null, booleans, strings, signed 64-bit integers, finite real numbers, ordinary arrays and dictionaries. Generic RPC dictionaries can use string or integer keys. Plain C# objects supply values through their serializable properties. This interface carries ordinary Godot values and has no encoding for engine object references, resources or native vector types. One encoded call can contain up to 16 KiB of binary Variant data, 16 nesting levels and 1,024 nodes including dictionary keys. Larger replay arguments can exceed that limit.

### Send a move

- **send_action — receive locally** calls the stock receiver on your client. It applies the action to the named seat (1 or 2) and sends the game’s receipt acknowledgement. A move you apply locally is identified separately from an opponent lock in the trainer.
- **send_action_to_opponent — send to opponent** dispatches the action over the current game connection. Use your own player ID. This sends one action packet. Your local move selection and the ready/lock-in exchange are separate, so the action you send should agree with your local choice.

For example, the following sends Ninja’s upward jump from P1. Use `2` when sending from P2. Move data and extra options accept plain C# objects, dictionaries, arrays and null.

```csharp
#r "YomiMakerClient.dll"
var network = new global::YomiPractice.Maker.Network(Api, AssetPath("YomiSession.exe"));
await network.send_action_to_opponent("Jump", new { x = 0, y = -50 }, null, 1);
```

## Singleplayer

Start a local match and wait for a decision turn. Use the fighter slider on a control to select P1 or P2.

Singleplayer controls look up the current match in the running game's scene tree each time. If a control reports that a game node is still initializing, wait for the match to load and retry it.

- **Inspect turn** shows both players’ previews, queued moves and last inputs. **Inspect fighter** reads health, super, burst, air options, free cancels, DI and parry assist.
- Set health or super, refill burst, air moves, free cancels or the air option meter, and toggle infinite resources.
- **Set burst meter** supports partial charge or a full burst. **Set free cancel count** checks the fighter’s limit. **Set directional influence** changes future DI inputs. **Set perfect parry assist** applies when the fighter uses a block that can parry.

## Project files and rebuild

- The profile launches the verified project file `YomiSession.exe` with the game path. The companion opens the combat editor on request. It owns the game's debugger connection, loads the session scripts embedded in the companion, and exits when the game ends.
- The Maker scripts in `Builtin/` report their results through the normal player. `YomiMakerClient.dll` connects to the current-user companion for the attached game process. Both project files are fingerprinted and included in the export.
- Run `node scripts/install-maker-trainer.cjs hustle --apply` to update the editable project and its publication. Dropping `--apply` compiles and verifies an isolated preview. Run `node scripts/build-yomi-maker.cjs` to export the saved project and portable EXE. The build verifies the archives without executing the exported trainer.
- The earlier WinForms front end remains in `Portable/`, alongside the shared game-session implementation. The former mod ZIP is excluded from the player. Existing projects retain the old stock archive as an unselected project file.

The packaged Launcher ran the 13 fighter and turn controls in an isolated stock Ninja–Cowboy match. Checks covered depleted resources, both settings of the switches, and the untouched fighter's health. Two stock peers also exercised Send ready and Read opponent move over private loopback ENet.

### How turn lock-in works

In **Singleplayer**, the simulation pauses when either fighter becomes interruptible. Both local panels can submit a choice. **Inspect turn** shows the highlighted preview while a player is choosing, the queued move after submission, and the last processed input once play advances. A fighter who is busy may have limited options. A dummy submits `ContinueAuto`. With **Auto** enabled, a player who has no available action submits `Continue`.

In a stock Ninja–Cowboy match, P2 previewed `HSlash2` and locked it at tick 0. P1 could still choose. Once P1 locked Continue, play advanced to tick 10 and P2’s last input read `HSlash2`. At tick 10, P1 locked first while P2 could still choose.

In **multiplayer**, either peer can lock first. The normal turn exchange in the shipped `Network.gd` works as follows.

1. `submit_action` stores that player’s choice locally and sends `multiplayer_turn_ready(player_id)`. The readiness message carries only the player ID.
2. `turn_ready` checks both ready flags and compares the two reported simulation ticks. Once the check passes, each peer sends its own buffered action, data, extra input and player ID through `send_action`.
3. The receiving peer passes the move to that fighter’s `on_action_selected` and sends `opponent_received_action` back.

Two copies of the stock game reproduced both lock orders in a private loopback match. At tick 10, P2 locked Cowboy’s `BackSlash` first. The test held P1’s choice for half a second. P1 saw P2’s ready flag with an empty opponent move buffer throughout that interval. After P1 locked, P1 received `BackSlash` and its extra inputs, and both replays recorded it at simulation tick 11. The test harness supplied the pregame roster and player IDs. The game handled the turn exchange over local ENet connections.

The trainer uses this timing to announce readiness before the local move is chosen. In a private two-peer test on build 23959498, P1 sent readiness twice and the opponent received one ready notification. Once P2 locked `BackSlash`, P1 read it with an open action panel and then chose `ParryHigh`. Both replays recorded those selections once. With the trainer in the P2 seat and P1 already locked, P2 read P1’s `Jump` and its direction input before choosing `HSlash2`.

Both seat tests ran over local ENet. A separate test captured the readiness packet produced by the stock Steam path immediately before transport. Public Steam matchmaking and end-to-end relay delivery remain unverified.

The relevant script locations in the stock game pack are `Network.gd` lines 497–509, 697–708 and 748–776. Local preview updates go through `main.gd` lines 701–712. Fighter submission and queue clearing are in `characters/BaseChar.gd` lines 2935–2956 and 2517–2566.

## Additions and fixes

- Fixed intermittent “The multiplayer turn request could not be completed” errors on working controls. The companion now waits for the game to finish the original request and only rereads its reply.
- Added a local combat editor with draggable fighter hurtboxes, draggable attack hitboxes, an active-frame editor and independent override switches. The move picker can follow HUSTLE’s current selection or stay on one move.
- Added named projectile boxes with their own coordinates and active frames. The editor identifies declared projectiles immediately and can discover scripted attacks in the stock prediction. [Shuriken, Grappling Hook and Lasso trials](../../artifacts/trainer-validation-20261113/yomi-combat-projectiles.json)
- Retested the packaged companion’s existing network actions, locked-move display and prediction across 470 Godot checks. These included rendering the move marker, decoding the packaged C# client’s action in Godot, and running the stock game’s action-panel prediction. [Regression results](../../artifacts/trainer-validation-20261113/bloons-hustle-options.json)
