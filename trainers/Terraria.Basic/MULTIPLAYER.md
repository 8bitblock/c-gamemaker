# Terraria joined-client controls

Join the world in Terraria 1.4.5.8, open **Terraria** in Trainer Launcher, and attach to the client. If that game process already loaded an older trainer runtime, restart Terraria once and rejoin. The host can run a stock dedicated server.

On 12 November 2026, the Windows Launcher ran all 24 controls against a client connected over TCP to a separate vanilla Terraria server on localhost. The checks used disposable copies of the character and world. The table records gameplay observations from each process. Modded servers and server-side characters were outside this test.

| Launcher control | Observed on the joined client or server |
| --- | --- |
| Inspect player | The Launcher reported the local character’s life, mana, base maximums and tile reach. |
| Heal to full, Refill mana, Refill health and mana | Starting with 55 life or 3 mana, the client reached its effective maximum. The server recorded the refilled values, including both values for the combined control. |
| Add max life, mana add | A 20-point increase to each base maximum appeared on both processes. The controls retain the 500 life and 200 mana limits. |
| item giver, Gold coins | Seven Fallen Stars and three gold coins were added to the character’s inventory. The same item and currency increases appeared on the server. |
| Buff giver | The Mining buff appeared on the client and the server. The client tracks the chosen duration. |
| Range ext | A Molten Pickaxe broke a dirt block eight tiles away. The server recorded the removal. With the toggle off, the same test left the block intact. |
| Mining boost | With the Mining buff present in both trials, the pickaxe delay dropped from 13 ticks to 5. The server recorded the nearby block removal in both trials. |
| inf jump | With no wings or jump accessory equipped, three successive airborne jump presses each triggered a Cloud jump. With the toggle off, all three presses continued the fall. |
| Movement boost | At the tested settings, the client’s movement multiplier changed from 1 to 2 and its calculated jump speed from 5.01 to 10.01. Turning the toggle off restored both values. |
| God mode | A test hit dealt zero damage while enabled and 24 damage while disabled. This was a local character damage test. |
| Ninja dash | A rightward dash input produced horizontal speed 16.9 while enabled and zero from rest while disabled. |
| Water and lava exploration | Underwater breath rose from 100 to 103 while enabled and fell to 99 while disabled. Water walking, lava immunity and fire walking switched with the toggle. Only the breathing effect was challenged in water. |
| Infinite flight | With Fledgling Wings equipped and flight time depleted in midair, a jump restored 179 ticks and produced ascent. With the toggle off, flight time stayed at zero. |
| Gravity flip | Pressing Up reversed gravity while enabled. The same input retained normal gravity while disabled. |
| Loot magnet | Terraria’s client-side pickup range changed from 42 to 192 pixels for an ordinary item and from 42 to 542 for gold coins. Both returned to 42 when disabled. |
| Teleport to cursor | A solid destination was refused. For an open destination, the client teleported and the server recorded the same resulting player position. |
| Random teleport | The server selected the destination. The character moved from (51068, 7638) to (8862, 11558) in world pixels on both processes. |
| Recall with return portal | The client returned to spawn. Both processes recorded the same new position and the same two portal endpoints. |
| Switch equipment loadout | Switching from the first saved loadout to the second updated the equipped slot on both processes. |
| Skip to next dawn/dusk | Single-player only. Activation reported that the server controls world time, and the server clock continued normally. |

Cursor and random teleports use Terraria’s multiplayer messages. Controls that run every frame recheck the local player and world mode before applying their effect.

- On 13 November 2026 the repeatable Launcher check exercised all 24 published controls on a fresh connection. The dedicated server confirmed the eight-tile block break, both base-stat increases, seven Fallen Stars, three gold coins and the cursor teleport destination. Mining boost reduced the pickaxe delay from 18 to 9 ticks. [Client and server measurements](../../artifacts/trainer-validation-20261113/terraria-gameplay.json)
- A separate single-player world advanced from day to night when the Launcher activated **Skip to next dawn/dusk**. [Run both checks](MultiplayerCheck/README.md)
