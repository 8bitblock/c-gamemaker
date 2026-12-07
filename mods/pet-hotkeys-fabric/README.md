# Pet Hotkeys — client-only Fabric mod for Minecraft Java 26.3

Version 2 replaces the earlier server-assisted version. Install this mod **only on your client**. The server does not need Pet Hotkeys or Fabric: actions use the same ordinary interactions as right-clicking mobs yourself.

| Default key | Action |
| --- | --- |
| **G** | Auto-click reachable tameable mobs with suitable items from your hotbar |
| **H** | Click your reachable standing pets once to sit them |
| **J** | Click your reachable sitting pets once to stand them |

Rebind under **Options → Controls → Key Binds → Pet Hotkeys**. Press the same hotkey again to cancel. A different hotkey starts a new action. Opening a menu/chat, manually clicking, sneaking, using an item, or switching hotbar slots stops automation. Your original selected slot is restored unless you chose a different slot yourself.

## Install

1. Use **Minecraft Java Edition 26.3**, **Fabric Loader 0.20.1 or newer**, and Java 25.
2. Remove the old `pet-hotkeys-1.0.0+26.3.jar` if installed.
3. Copy `pet-hotkeys-2.0.0+26.3.jar` and the included `fabric-api-0.165.2+26.3.jar` into your client's `mods` folder. Keep only one Fabric API JAR.
4. Launch your Fabric profile and join your world or server. No server installation or operator permission is needed.

The old `config/pet-hotkeys.json` is no longer used. All current behavior is client-side.

## Prepare your hotbar

| Mob | Required hotbar item / action |
| --- | --- |
| Wolves | Bones; angry wolves are skipped |
| Cats | Raw cod or raw salmon |
| Parrots | Wheat, melon, pumpkin, beetroot or torchflower seeds, or pitcher pods |
| Adult nautiluses / zombie nautiluses | Pufferfish or a pufferfish bucket |
| Adult horses, donkeys, mules, llamas, trader llamas, zombie horses | An **empty hotbar slot**; automatically mount, wait for taming or bucking, and retry |
| Sitting / standing your wolves, cats and parrots | An **empty hotbar slot**, to avoid feeding or changing equipment |

Items are consumed normally by the server. Taming is still random. Food retries wait for the server's normal failed-taming feedback, so a delayed success is not followed by an accidental sit toggle. Missing feedback times out instead of sending more clicks. Horse-family taming waits while riding, remounts after bucking, and requests a normal sneak-to-dismount after success. A run stops after two minutes of game ticks, at most 64 food attempts per mob or 16 mounting attempts. You can stop it sooner with the same key.

Trader llamas still attached to a wandering trader are skipped because vanilla refuses riding them. Baby mounts and baby nautiluses cannot be tamed by these interactions. Camels do not need taming; skeleton horses cannot normally be tamed. Fox/ocelot trust and allay item-giving are different mechanics.

## Reach and pet behavior

Each press selects eligible mobs currently within your ordinary interaction reach and an unobstructed line of sight. It rechecks before every click and does not click through blocks or other mobs. It does not extend reach, walk you around, load chunks, or affect other dimensions. Move closer and press again for more mobs.

Already-tamed mobs are left alone. Sit/stand checks your pet's synchronized owner and visible sitting state. Each eligible pet receives **one** sit/stand click per run; repeated clicks would toggle the order back. The mod waits for the visible result and reports unconfirmed pets instead of repeatedly toggling them. Flying parrots must land before a sit/stand interaction is allowed.

Minecraft does not send the underlying sit *order* to clients. A pet sitting naturally (for example, a cat on a block), or changing pose because of water/combat, can differ from its command state. Check those pets normally if a command cannot be confirmed. Shoulder parrots are not separate world entities; release them first.

Modded subclasses of the listed vanilla families can work if they keep those normal interaction rules. Unrelated modded taming systems need a specific integration. Server rules and plugins still determine whether each interaction succeeds.

The action bar reports confirmed changes, interaction attempts, and skipped/unconfirmed mobs. A missing-item count means the hotbar lacked the correct taming item or an empty slot.

## Build and tests

Use JDK 25 and run from this folder:

```powershell
.\gradlew.bat build
.\gradlew.bat runClientGameTest
.\gradlew.bat releaseZip
```

Linux/macOS: use `sh ./gradlew` instead of `.\gradlew.bat`.

The JAR is `build/libs/pet-hotkeys-2.0.0+26.3.jar`; the install ZIP is under `build/distributions`. The `-sources.jar` contains source code and is not the installable mod. The test mod is excluded from releases.

The automated client integration test launches a disposable Minecraft world and presses the actual G/H/J keys. It checks normal item consumption, taming, sitting/standing, hotbar restoration, ownership, reach and wall obstruction. It requires a working graphical environment and downloads Minecraft's client assets on first use.

Verified on 4 November 2026: the client integration test passed, including normal horse mounting/taming, automatic dismounting, and no stuck sneak input. The earlier version's server-only tests have been replaced; the current release has no common/server initializer.

Pinned build dependencies: Minecraft 26.3, Fabric Loader 0.20.1, Fabric API 0.165.2+26.3, Loom 1.17.21, Gradle 9.6.0, Java 25.

## References

- [Fabric installer](https://fabricmc.net/use/installer/)
- [Fabric 26.3 development notes](https://fabricmc.net/2026/09/15/263.html)
- [Fabric API](https://github.com/FabricMC/fabric-api)

Pet Hotkeys is an independent mod, not an official Minecraft product.
