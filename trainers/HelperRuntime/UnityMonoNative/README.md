# Attached Unity Mono runtime

This component runs generated Unity Mono helpers inside an **already running x86 or x64 Unity Mono game** (for example Risk of Rain 2) without BepInEx, Doorstop, MelonLoader or any file in the game folder. It replaces the BepInEx-based `UnityMono5`/`UnityMono6` providers, which were removed.

- The trainer worker loads `TrainerStudio.MonoRuntime.Native.dll` the first time a script calls a game field, method or collection. Start the game normally (for example through Steam), attach, and run a control.
- Before loading, the worker verifies the accepted game build, the helper's binding catalog and the process identity (ID, start time, executable path, x64). It stages the loader, the managed entry (`TrainerStudio.HelperRuntime.UnityMonoAttach.dll`), the shared `TrainerStudio.HelperRuntime.dll`, `Newtonsoft.Json.dll`, the verified catalog and a configuration file under `%LOCALAPPDATA%\TrainerStudio\helper-runtime\mono-attached\<pid>-<start>\<components>`.
- The worker calls `LoadLibraryW` and then the exported `Start` on separate game threads (shared with the IL2CPP runtime in `AttachedRuntimeInjection`).
- `Start` finds the game's own Mono runtime (`mono-2.0-bdwgc.dll`, or the older `mono.dll`), finds Unity's window thread and proves that this thread runs Mono code before anything is loaded. It then attaches its own thread to the game's script domain, opens the managed entry with `mono_domain_assembly_open`, calls `Entry.Start` and detaches again, so the collector never waits on it.
- `Entry.Start` resolves the runtime's dependencies from the private folder, verifies the catalog and every game file it binds, and serves the existing `TrainerStudio.HelperRuntime.v1.<pid>.<start>` named pipe, restricted to the current user. The managed engine is built from the same `TrainerStudio.HelperRuntime` sources the other providers use.
- Every game call runs on Unity's main thread between frames, through a thread message hook and a window-procedure subclass on the Unity window (the same mechanism as the attached IL2CPP runtime). A wake is re-armed 4 ms after the previous one ran, so a request waits at most about one frame and Unity's message loop is never kept busy. Each wake drains up to 32 queued operations or 8 ms of work.
- A second `Start` adds newly staged bindings to the existing transport. Object handles and running script leases remain valid. Automatic rebinding stages a control batch before attachment, verifies shared game modules once for that load, and supports up to 1024 catalogs with a combined one million member references.
- A helper generated before 11 November 2026 runs only its catalogued members: fields, methods, arrays, `List<T>`, strings, enums, Unity vectors and small value structs with one to four numeric or Boolean fields. A current helper's catalog carries runtime entries; for it the same engine also leases other structs as copies, calls constructors, returns `ref`/`out` values, lists any sequence in pages, and resolves types and members by name (`TypeOf`, `New`, `Get`, `Set`, `Call` and their static forms). Persistent after-method rules are not supported by this runtime.
- An existing mod loader (for example a game's own BepInEx pack) is neither required nor changed.
- The runtime stays loaded until the game exits. Restart the game to load an updated runtime. `runtime.log`, `managed.log` and the worker's `attach.log` in the staging folder record startup, failures and attach decisions.
- The runtime stops posting and processing managed work when Unity begins quitting or the bound script domain exits. Window messages still queued during player shutdown can then drain safely.

Build with `powershell -File Build.ps1`, optionally passing `-OutputDirectory`. It uses the installed Visual Studio 2022 C++ tools and Windows SDK with the static CRT. `scripts/Prepare-MonoRuntimeAttach.ps1` builds the loader and the managed entry and writes the hashed `components.json` that `scripts/publish.ps1` ships in `helper-runtime/attach/UnityMono` for x64 and its `x86` subfolder for 32-bit games. `scripts/deliver-mono-attach.ps1` updates an existing package in place.

Unity players such as Kerbal Space Program ship a reduced Mono framework. When an optional desktop serializer dependency is absent, the entry uses an embedded copy of the runtime compiled with a private Json.NET 13.0.3 profile. The package includes the upstream MIT license. The build verifies the [official source archive](https://github.com/JamesNK/Newtonsoft.Json/releases/download/13.0.3/Json130r3.zip) against SHA-256 `093C8BC046C435758C975EA6FE5D5C333EB23850859EB0D949E5F23AC26B6286`. For offline builds, keep the archive at `.cache/mono-json-source/Json130r3.zip` or pass its path to `Prepare-MonoRuntimeAttach.ps1 -JsonSourceArchive`.

## Verification

`tests/TrainerStudio.TrainerTests/MonoRuntimeAttachTests.cs` runs the real attach path against an owned stand-in player (`tests/TrainerStudio.UnityRuntimeFixture/MonoAttach`): a small host that embeds a Unity game's own MonoBleedingEdge runtime read-only, owns a `UnityWndClass` window and calls a fixture `Update` once per frame. The real game is never launched, attached or changed.

```powershell
./scripts/Prepare-MonoRuntimeAttach.ps1
./tests/TrainerStudio.UnityRuntimeFixture/MonoAttach/Build.ps1
# For a 32-bit game, build the fixture with -Architecture x86.
$env:TRAINER_STUDIO_TEST_UNITY_MONO_GAME = 'B:\SteamLibrary\steamapps\common\Risk of Rain 2\Risk of Rain 2.exe'
# Optional: a generated helper's catalog for that game, to measure first-attach startup at full size.
$env:TRAINER_STUDIO_TEST_UNITY_MONO_CATALOG = '<helper folder>\RiskOfRain2GameHelper.runtime.json'
dotnet test tests/TrainerStudio.TrainerTests --filter FullyQualifiedName~MonoRuntimeAttachTests
```
