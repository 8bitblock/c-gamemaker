# CLR attachment component

This component loads the managed helper bootstrap into an **already running x86 .NET Framework v4 process**. It does not configure process startup, restart a game, change game files, or install an AppDomain manager. The app supplies the verified process identity and content-checked component snapshot.

- `TrainerStudio.ClrAttach.exe` takes `<pid> <startedUtcTicks> <exactExePath> <bootstrapDllPath> <runtimeRoot>` as five separate arguments.
- `TrainerStudio.ClrAttach.Native.dll` must be beside the executable. The injector locks both native and managed bootstrap files against replacement while loading them.
- The native bridge runs on a separately created target thread, outside `DllMain`. It selects the already loaded CLR v4 and invokes `TrainerStudio.ClrAttach.Bootstrap.Start(string runtimeRoot)` through `ICLRRuntimeHost.ExecuteInDefaultAppDomain`.
- Process start time, executable path, architecture, and the loaded CLR path are checked before loading. Remote function addresses are resolved from matching module paths and RVAs; the injector does not assume that DLLs share base addresses across processes.
- A fixed x86 loader entry calls `GetFileAttributesW` and `LoadLibraryW`, capturing their errors on the same target thread. Its allocation is written as data, then changed to read/execute. Loader failures include the target Windows error and the target's view of the file attributes.
- Each remote thread has a ten-second wait. If its outcome is unknown, its remote request and any loader code are retained so the target can finish safely. The injector never terminates target threads or unloads code they might be executing. The bridge remains loaded until process exit; persistent hook enable/disable and cleanup belong to the managed runtime.
- A completed bootstrap emits JSON with `success`, `pid`, `stage`, `hresult`, and `managedResult`. Exit zero requires both successful CLR invocation and managed return value zero. A timed-out invocation is not automatically retried.
- Appending `--probe-bridge` loads and verifies only the native bridge. It reports `bridgeLoaded: true` and `bootstrapInvoked: false` without invoking managed code. This diagnostic still leaves the native bridge loaded until process exit.

Build with `pwsh -File Build.ps1`, optionally passing `-OutputDirectory`. The script uses installed Visual Studio 2022 C++ x86 tools, the Windows SDK, and .NET Framework SDK; it does not download tools. Deployment needs only the EXE and DLL, not the intermediate OBJ/LIB/EXP files.

`pwsh -File Test.ps1` creates owned x86/x64 .NET Framework fixtures. It checks unconfigured normal startup, successful late entry, preserved process identity/liveness, repeat attachment, stale time/path and missing-file refusals, exact loader errors for a missing dependency, the bridge-only probe, managed rejection, x64 refusal, and safe delayed completion after the injector times out. These tests do not access Terraria.
