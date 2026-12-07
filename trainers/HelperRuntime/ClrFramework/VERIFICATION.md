# Verification record — 29 October 2026

The provider and headless fixtures built in Release with zero warnings and zero errors.

- The owned `.NET Framework 4.8` x86 fixture passed **22 bootstrap and Harmony checks**, followed by a check that the production provider rejected the fixture executable. The most recent bootstrap transcript is `.cache/clr-framework-bootstrap-final.txt`; its isolated process files are under `.cache/clr-framework-bootstrap-check-3`.
- The original Terraria 1.4.5.8 probe passed **18 checks** using the complete `RuntimeReflectionEngine`, the real `QueueMainThreadAction`/`ConsumeAllMainThreadActions`, and the real `Player.ResetEffects`. That run used the shared runtime built after the five-second persistent-rule lifetime support was added.
- Actual-method coverage included the initial reset to zero, On to 15, 100 repeated resets after successful script-handle release, another player remaining unchanged, menu/multiplayer suppression, following a replacement player object, changing the value, Off without a current player, abandoned-lease removal, cancellation after a live patch was installed, and complete teardown.
- Both probes used owned processes. The Terraria probe loaded the original assembly without invoking its entry point, constructing `Main`, creating a game window, loading a world, or saving a character. Its redirected save folder stayed empty.
- Full Terraria startup through Launcher still needs a normal user game restart. It was not exercised by these headless checks.

Static evidence for the original executable is retained in `.cache/terraria-clr-runtime-metadata.json`, record `ev_5b4a5ea7296b9b5c032d79ff094ee2266e78d3e464bd88fa33fe75d7356203c8`. The artifact SHA-256 and MVID are recorded in the provider README.

The provider waits for Terraria's normal visible window before touching `Main`, then uses its existing main-thread queue. It does not patch `Main.Update` or explicitly run `Main`'s static constructor from its bootstrap worker. This avoids initializing game paths before the normal startup selects them.
