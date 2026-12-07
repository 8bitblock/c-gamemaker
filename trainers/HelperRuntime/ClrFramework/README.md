# .NET Framework helper runtime

The current workflow loads this provider after attaching to Terraria launched normally through Steam. The worker verifies the executable, stages the helper's exact provider snapshot and binding catalog in Trainer Studio's private data folder, then uses the separate CLR attach bootstrap to start it in the running process. Supported methods and persistent hooks trigger this automatically when first used. No DLL is required at startup, no game-folder installation is needed, and the original executable and working directory stay in use. Numeric and Boolean scalar field operations continue to use direct attached-process access without loading this provider.

The older AppDomainManager startup option remains available for compatibility. That setup adds its manager DLL beside the executable and stores runtime files under `TrainerStudio.HelperRuntime/ClrFramework`; only games launched through Maker or Launcher select that manager. This legacy setup is not needed for the current normal-Steam-launch workflow. The separate [CLR attach components](../ClrFrameworkAttachNative/README.md) load the immutable provider snapshot without replacing its DLLs.

The provider was first verified on x86 Terraria 1.4.5.8 (SHA-256 `960a03bff6050cf7be16dfc1a7b19e10fc2c4f8f835a6a3b135a50dd9e6ba2f3`) and re-verified on 1.4.6.1 (`be4bace6726a31750ab9cd56a6bdb60c7de80306d53ec4107e69c6eccfc9ce05`). It accepts any 32-bit .NET Framework `Terraria.exe`; it refuses other executables. The exact build is pinned by each staged binding catalog instead: its module hashes are verified against the game folder before anything binds, and a trainer made on an earlier build attaches through a catalog refreshed for the installed one (see below). After the game's own window becomes ready it dispatches helper operations through `static void Terraria.Main.QueueMainThreadAction(Action)`, found by signature, with at most one queued callback. Persistent field overrides run after explicitly selected parameterless instance methods. Existing game files are not rewritten.

## Game updates

Terraria updates renumber metadata tokens (1.4.6.1 moved `Player.ResetEffects` from `0x06000942` to `0x06000990`), so nothing here identifies a game member by token or file hash. When Maker exports a trainer it records, per control, the exact helper members its scripts can reach, including names passed as constants to `After`/`ClearAfter`. On a changed build the worker resolves each of those members again by declaring type, name and full signature in the installed assemblies, adds Terraria's world/player context fields, and stages a catalog pinned to the new hashes. A control whose member was removed or changed signature is refused with a message naming it; the others keep working. The joined-client allow-list (`TerrariaClientAccess`) matches methods by full signature for the same reason.

REA static evidence `ev_5b4a5ea7296b9b5c032d79ff094ee2266e78d3e464bd88fa33fe75d7356203c8` confirms the update signature and its call to `ConsumeAllMainThreadActions` (`0x06000d15`). The original assembly MVID is `2c29f6c3-4bd9-4add-9c58-da159804e083`. Static inspection does not establish full game startup or gameplay.

- Added an AppDomainManager bootstrap with exact process/build guards and private dependency resolution; the game's embedded Newtonsoft 10 remains separate from the runtime's Newtonsoft 13.
- Added bounded Harmony postfix registrations, replacement and Off cleanup, per-instance callbacks, failure isolation, and preservation of other owners' patches.
- Added an owned x86/.NET Framework fixture that checks the real bootstrap and Harmony behavior without starting Terraria or opening a world.
- Verified the original Terraria queue and `Player.ResetEffects` with the complete runtime engine in an owned headless process: stable player paths, successful script completion, repeated resets, changed player objects, blocked world/network contexts, Off, cancellation rollback, failed leases, and teardown.
- Pinned `Lib.Harmony` 2.4.2; its .NET Framework package has no additional runtime DLL dependencies.

Build and run the fixture (choose a new fixture folder each time):

```powershell
dotnet build trainers/HelperRuntime/ClrFramework/SelfTest/TrainerStudio.HelperRuntime.ClrFramework.SelfTest.csproj -c Release
& trainers/HelperRuntime/ClrFramework/SelfTest/bin/Release/net48/TrainerStudio.ClrFramework.SelfTest.exe C:\path\to\new\fixture
& trainers/HelperRuntime/ClrFramework/SelfTest/bin/Release/net48/TrainerStudio.ClrFramework.SelfTest.exe --terraria 'C:\Program Files (x86)\Steam\steamapps\common\Terraria\Terraria.exe'
```

References: [Microsoft AppDomainManager](https://learn.microsoft.com/en-us/dotnet/api/system.appdomainmanager?view=netframework-4.8.1), [Harmony manual patching](https://harmony.pardeike.net/v2/articles/basics.html), [Harmony postfix parameters](https://harmony.pardeike.net/v2/articles/patching-injections.html), [pinned Harmony release](https://github.com/pardeike/Harmony/releases/tag/v2.4.2.0).
