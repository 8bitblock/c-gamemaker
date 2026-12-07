# Debugger integration checks

Run `./tests/TrainerStudio.DebugTests/Run-Matrix.ps1` from PowerShell on Windows with x64 and x86 .NET runtimes installed. It builds deterministic fixtures and launches actual debugger worker processes, using Framework 4.8 and .NET 8, 9 and 10 in both architectures. Each target is tested with attach and launch. The fixtures use Windows PDB, Portable PDB and embedded Portable PDB formats across the matrix.

The checks require a source breakpoint to bind with a matching checksum, stop at the expected line, enumerate threads and stack frames, read named locals, inspect object fields and array elements, step over/into/out, catch first-chance exceptions, reject expired frame references, pause/continue and detach without terminating the target. The test harness cleans up only its own fixture process. Results are written beneath ignored `bin/`.

For installed Barotrauma, run:

```powershell
dotnet run --project tests/TrainerStudio.DebugTests -- --barotrauma <worker.exe> <Barotrauma.exe> <source-root>
```

This launches the game if necessary, attaches, verifies and hits `GameMain.Update` at the `CrossThread.ProcessTasks()` line, inspects values, steps and detaches. A game instance launched by the harness receives a normal window-close request after detaching; an existing instance remains running. The harness edits no game files.

Verified on 2026-10-25 against installed Barotrauma 1.13.4.0 with its original Windows PDB: source breakpoint line 736, source step to 738, `this` with 37 fields, successful detach. Release optimization made several locals unavailable, which is displayed explicitly. Although the installed source commit was not publicly retrievable, 1,102 of 1,103 source documents in the public checkout matched the shipped PDB checksums. Mismatched documents remain unverified.

The independent `TrainerStudio.MonoTests` project exercises setup/restore and connection validation in a disposable synthetic directory. It does not establish compatibility with a real Unity game. The Mono backend requires an enabled runtime agent; released games need version-specific preparation. IL2CPP game debugging, arbitrary expression evaluation, edit-and-continue, and native debugging are outside this implementation.
