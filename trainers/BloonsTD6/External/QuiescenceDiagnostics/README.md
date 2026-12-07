# Read-only quiescence diagnostic

This development tool observes one explicitly selected, detached BTD6 instance. It requires its PID, exact start-time UTC ticks, and absolute `BloonsTD6.exe` path. It refuses any GameAssembly SHA-256 except `CAF18ADDE5B26658F65A8D040413624886FF90BB15C789A29DED4736F6E6689C`.

It acquires the existing worker lease, enables the memory-session write barrier, and makes one bounded native pause. Inside that pause it reports the first protected instruction or possible stack return address for the whole executable-section guards and the separately recovered KonFuze/SeededRandom bands. No target write, compare-write, injected module, or target method call is made. Stack bytes are never exported. The independent 12-second watchdog terminates only this disposable helper if its pause fails to finish.

The narrower bands are observations only; a successful observation does not change production write guards or prove that every relevant consumer has been covered. A game update requires fresh evidence. The tool is not part of the portable launcher or its normal controls.

`--self-test` validates arguments and stack-location reporting without opening any process. A live invocation accepts exactly `<PID> <start-time UTC ticks> <absolute executable path>` and writes JSON to standard output after resuming the target.

- Added first-block instruction/stack-location diagnostics for existing quiescence checks.
- Added pinned-build, process-identity, lease, and write-barrier checks around one read-only pause.
- Added offline argument and stack-location self-tests.
