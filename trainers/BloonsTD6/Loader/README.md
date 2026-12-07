# Bloons TD 6 adapter loader

This x64 Windows CLI performs one explicit `LoadLibraryW` call for
`TrainerStudio.BloonsTD6.Adapter.dll` in an already running `BloonsTD6.exe`.
It has no arbitrary entry-point, shellcode, command, automatic retry, unload,
or process-launch option. Building and running the self-tests do not access the game.

Build and test from the repository root:

```powershell
dotnet build trainers/BloonsTD6/Loader/BloonsTD6.Loader.csproj -c Release
dotnet run --project trainers/BloonsTD6/Loader/SelfTest/BloonsTD6.Loader.SelfTest.csproj -c Release
```

The explicit load command requires all of the following reviewed values:

```text
BloonsTD6.Loader.exe load --pid <PID> --start-ticks <UTC DateTime ticks> --expected-build <accepted SHA-256> --dll <absolute adapter DLL path> --dll-sha256 <reviewed DLL SHA-256>
```

The accepted game fingerprint comes from `BuildFingerprint.ComputeAsync`. For
IL2CPP it includes the executable, any same-name managed DLL, `UnityPlayer.dll`,
and `GameAssembly.dll`. The loader checks that fingerprint and process identity
before requesting write/thread access, then checks them again using the acquired
handle. After its read-only checks it also acquires Trainer Studio's coordinator
and worker leases for that process and start time, so an attached trainer or
debugger blocks loading. The leases use the normal coordinator-then-worker order.
Use the same normal data-root environment as Maker and Launcher; the loader has
no separate data-root option. It requires a native x64 DLL with the exact expected SHA-256 and keeps the
DLL open against modification/deletion during the attempt. PID alone is insufficient.

The loader resolves `LoadLibraryW` locally, finds the actual containing system
module (including forwarded exports in `KernelBase.dll`), and uses the offset in
the target module with the same absolute path. Its only remote allocation is the
UTF-16 DLL filename in non-executable read/write memory. If the adapter is already
present, including another copy with the same adapter filename, loading is refused.

The load thread has a fixed ten-second wait. On timeout or an uncertain wait,
exit code **3** reports that the DLL may still load later. The remote path buffer
is intentionally retained so a pending thread never reads freed memory. The
loader does not terminate that thread or retry; inspect and restart the game
before another attempt. The temporary ownership leases are released when the loader
exits, including an uncertain result; it is not proof that background adapter
initialization has finished. Otherwise the path buffer is released after the thread
finishes, or before any thread exists if setup fails. Success requires the exact
DLL path in the target's module list; a 32-bit thread exit code is not treated as
a 64-bit module handle. Other failures return **1**.

**Module load is not adapter readiness.** A successful JSON result only confirms
that Windows loaded the module. The adapter's independent diagnostic handshake
must establish its identity, supported game build, and readiness before gameplay
actions. In particular, DLL initialization must not be mistaken for successful
main-thread hook installation.

Every game or Unity update can invalidate IL2CPP layout, method signatures, and
hook assumptions. Recheck the native adapter against the new binaries and rebuild
it before accepting a new fingerprint; changing the expected hash alone does not
make an old adapter compatible. Keep the reviewed `adapter.json` beside the DLL
when the adapter requires it. This utility does not install a modloader, repair
the existing loader files, or edit game saves.
