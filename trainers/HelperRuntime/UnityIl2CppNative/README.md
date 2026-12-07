# Attached Unity IL2CPP runtime

This component runs generated IL2CPP helpers inside an **already running x64 Unity IL2CPP game** without BepInEx, Doorstop, MelonLoader, interop assemblies or any file in the game folder. It replaces the BepInEx-based `UnityIl2Cpp` provider for helper calls.

- The trainer worker loads `TrainerStudio.Il2CppRuntime.Native.dll` the first time a script calls a game field, method or collection. Start the game normally (for example through Steam), attach, and run a control.
- Before loading, the worker verifies the accepted game build, the helper's binding catalog and the process identity (ID, start time, executable path, x64). It stages the DLL, a compact copy of the verified catalog and a configuration file under `%LOCALAPPDATA%\TrainerStudio\helper-runtime\il2cpp-attached\<pid>-<start>\<component>`.
- The worker calls `LoadLibraryW` and then the exported `Start` on separate game threads; remote addresses come from the game's own module list, not from assumed shared bases. A remote thread that does not finish is never terminated and its argument memory is kept.
- `Start` resolves the exported `il2cpp_*` API from `GameAssembly.dll`, indexes the catalog, finds Unity's window thread and proves that this thread is attached to IL2CPP before it accepts any request. A second `Start` for another helper adds that helper's catalog to the running runtime.
- Requests use the existing `TrainerStudio.HelperRuntime.v1.<pid>.<start>` named pipe and JSON protocol, restricted to the current user. Wake messages are posted to the Unity window and handled through a thread message hook and a window-procedure subclass, so every game call runs on Unity's main thread between frames.
- Only catalogued members run. Fields, methods (with virtual and interface dispatch), arrays, `List<T>`, strings, enums, Unity vectors and small value structs with one to four numeric or Boolean fields are supported. Object handles hold strong IL2CPP GC handles that are released with the script lease or after two idle minutes.
- Managed game exceptions are returned as script errors. Access violations inside a called game method are reported instead of crashing the request; the game may still have changed, so nothing is retried.
- Persistent after-method rules (`SetAfterMethod`) are not supported by this runtime and report a clear error.
- This runtime binds the original catalog shape. It does not construct objects, lease struct copies, return `ref`/`out` values or resolve members by name, so the generator leaves those members out of an IL2CPP helper and lists them with their limitation. The helper-side additions that need no game support (`Exists`, `Is`/`As`, `Pin`, collection `Count` and enumeration, constants, `ReleaseHandles`) work here.
- The runtime stays loaded until the game exits. Restart the game to load an updated runtime. `runtime.log` and the worker's `attach.log` in the staging folder record startup, timeouts and attach decisions.

Build with `pwsh -File Build.ps1`, optionally passing `-OutputDirectory`. It uses the installed Visual Studio 2022 x64 C++ tools and Windows SDK with the static CRT. `scripts/Prepare-Il2CppRuntimeAttach.ps1` builds it and writes the hashed `components.json` that `scripts/publish.ps1` ships in `helper-runtime/attach/UnityIl2Cpp`.

Add `-TestPipe` to run the production request reader against local Windows named pipes. It checks fragmented UTF-8, the 64 KiB boundary, oversized and pipelined frames, disconnects and timeouts.
