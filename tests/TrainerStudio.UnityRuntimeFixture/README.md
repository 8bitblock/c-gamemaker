# Opt-in Unity helper runtime verification

The attached Unity Mono runtime is qualified with the owned stand-in player in `MonoAttach` (see [its runtime README](../../trainers/HelperRuntime/UnityMonoNative/README.md)); it needs no BepInEx. The IL2CPP plugin contains original test fields, methods, collections, and value structs. They are installed only into disposable staged players. The BTD6 probe also reads the real game's `InGame.instance`, calls `UnityEngine.Time.get_frameCount()`, and invokes the scalar `Assembly-CSharp` methods `Assets.Scripts.Simulation.SMath.Math.Clamp01(float)` and `Lerp(float, float, float)`. Its writes affect only the owned fixture. It does not exercise match state or protected cash/lives storage.

The IL2CPP run is bounded to the documented Unity 6000.3.23f1 / metadata-39 BTD6 build and the pinned BepInEx 6 build 791 stack. It requires Windows x64, the repository's .NET SDK, the user's game files, and the prepared provider binaries. No game binaries or generated interop assemblies are checked in.

Run these steps from the repository root in PowerShell. Replace the first path with the installed game's directory. The offline test reads that original directory without launching or changing it:

```powershell
$env:TRAINER_STUDIO_IL2CPP_FIXTURE = 'B:\SteamLibrary\steamapps\common\BloonsTD6'
$env:TRAINER_STUDIO_IL2CPP_OUTPUT = Join-Path $PWD '.cache/btd6-one-click-qualification'
./scripts/Prepare-HelperRuntimeComponents.ps1 -BuildProviders
dotnet test tests/TrainerStudio.AppTests/TrainerStudio.AppTests.csproj --filter 'FullyQualifiedName~InstalledIl2CppGameGeneratesStructuredCatalogAndReusableInteropWithoutLaunching' --logger 'console;verbosity=normal'
```

Prepare a separate directory at `artifacts/helper-runtime-validation/btd6` containing the matching `BloonsTD6.exe`, `GameAssembly.dll`, `UnityPlayer.dll`, `UnityCrashHandler64.exe`, and `BloonsTD6_Data` tree. Copy any additional ordinary game data required by that installation. Do not copy an existing mod loader, injected plugins, or loader configuration. The probe rejects filesystem links and any target outside this exact repository stage; setup refuses conflicting loader files. Keep enough space for the copied game and generated artifacts.

Build the owned plugin against this run's verified interop output, then install and verify the runtime in the staged copy:

```powershell
$qualified = Get-Content (Join-Path $env:TRAINER_STUDIO_IL2CPP_OUTPUT 'helpers/a3a45d86-5473-4c27-a0bf-c0439028f03a/current.json') -Raw | ConvertFrom-Json
dotnet build tests/TrainerStudio.UnityRuntimeFixture/Il2Cpp/TrainerStudio.UnityRuntimeFixture.Il2Cpp.csproj -c Release "-p:UnityManagedDirectory=$($qualified.interopDirectory)"
dotnet run --project tests/TrainerStudio.UnityRuntimeFixture/Probe/TrainerStudio.UnityRuntimeFixture.Probe.csproj -- setup "$PWD"
dotnet run --project tests/TrainerStudio.UnityRuntimeFixture/Probe/TrainerStudio.UnityRuntimeFixture.Probe.csproj -- verify "$PWD"
```

`verify` refuses to start while any BTD6 process already exists. It launches its own staged process with `-batchmode -nographics`, waits at most 60 seconds for the runtime handshake, performs the checks, and stops that exact PID/start-time/executable identity in `finally`, including on failure or cancellation. Only the readiness handshake is retried. Calls that write or invoke methods are sent once; a failure ends the run. The `stop` mode is an explicit fallback for the process identity recorded by this probe, and refuses a mismatched process.

The transcript is written to `artifacts/helper-runtime-validation/btd6-live-evidence.txt`; game and component diagnostics remain in the staged directory's `runtime-acceptance-player.log` and `BepInEx/LogOutput.log`. A successful run ends with `LIVE_IL2CPP_ACCEPTANCE_PASSED` and `STOPPED_OWNED_PROCESS`. The recorded [qualification transcript](../../trainers/BloonsTD6/HelperRuntimeAcceptance.txt) is evidence for those specific calls and that game build, not universal IL2CPP compatibility.

- Added reproducible offline generation and staged runtime verification commands.
- Added an owned fixture covering scalar fields, exact overloads, objects, arrays/lists, enums, strings, vectors/quaternions, thread dispatch, and handle lifetime refusals.
- Added staged path checks, process ownership cleanup, single-send action calls, and durable evidence output.
