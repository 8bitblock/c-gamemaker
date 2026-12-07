using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.Memory;
using TrainerStudio.TrainerWorker;

if (args is ["--self-test"]) { Console.WriteLine(ProbeOptions.SelfTest()); return 0; }
try
{
    var options = ProbeOptions.Parse(args);
    const string expectedHash = "CAF18ADDE5B26658F65A8D040413624886FF90BB15C789A29DED4736F6E6689C";
    using var process = Process.GetProcessById(options.ProcessId);
    _ = process.Handle; CheckIdentity();
    string modulePath = Path.Combine(Path.GetDirectoryName(options.ExecutablePath)!, "GameAssembly.dll");
    // Keep the verified file open without write/delete sharing for this observation.
    await using var moduleFile = new FileStream(modulePath, FileMode.Open, FileAccess.Read, FileShare.Read,
        1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
    string moduleHash = Convert.ToHexString(await SHA256.HashDataAsync(moduleFile));
    if (!string.Equals(moduleHash, expectedHash, StringComparison.Ordinal)) throw new InvalidOperationException("GameAssembly does not match the pinned recovered build.");
    CheckIdentity();
    var target = new ProcessEntry(options.ProcessId, "BloonsTD6", options.ExecutablePath, options.Started, "x64");
    using var lease = TargetLease.AcquireWorker(target);
    using var session = new MemorySession(new(options.ProcessId, options.Started));
    session.PauseWrites(true);
    if (session.PointerSize != 8) throw new InvalidOperationException("This observation requires the pinned x64 game.");
    CheckIdentity();
    var timer = Stopwatch.StartNew();
    // One native pause per invocation; its independent watchdog terminates only this disposable helper at 12 seconds.
    var observations = NativeStoppedProcess.Run(options.ProcessId, () =>
    {
        CheckIdentity();
        if (!session.WritesPaused) throw new InvalidOperationException("The read-only diagnostic barrier is unavailable.");
        var modules = session.Modules();
        var module = modules.Single(candidate => candidate.Name.Equals("GameAssembly.dll", StringComparison.OrdinalIgnoreCase));
        if (!string.Equals(Path.GetFullPath(module.Path), modulePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The loaded GameAssembly path differs from the verified file.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        return new[]
        {
            Observe("all-executable-sections", [new("GameAssembly.dll", 0x1000, 0x4BD000), new("GameAssembly.dll", 0x4BE000, 0x3991000)]),
            Observe("konfuze-seededrandom-observation-only", [new("GameAssembly.dll", 0x60B280, 0x1420),
                new("GameAssembly.dll", 0x2DD5910, 0x8A0), new("GameAssembly.dll", 0x4C0EA0, 0x10)])
        };

        object Observe(string name, MemoryCodeRange[] ranges)
        {
            NativeThreadBlock? first = null;
            string? reason = NativeThreadQuiescence.BlockReason(session, ranges, deadline.Token, block => first ??= block);
            var owner = first is null ? null : modules.FirstOrDefault(item => first.Address >= item.Address && first.Address - item.Address < item.Size);
            return new
            {
                name, observationOnly = true, provenQuiescent = reason is null, reason,
                ranges = ranges.Select(range => new { range.Module, rva = $"0x{range.Rva:X}", length = $"0x{range.Length:X}" }).ToArray(),
                firstBlock = first is null ? null : new
                {
                    first.ThreadId, first.Kind, address = $"0x{first.Address:X}",
                    stackAddress = first.StackAddress is { } stack ? $"0x{stack:X}" : null,
                    module = owner?.Name, rva = owner is null ? null : $"0x{first.Address - owner.Address:X}"
                }
            };
        }
    }, deadlineMilliseconds: 12000);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        readOnly = true, observationOnly = true, processId = options.ProcessId,
        startTimeUtcTicks = options.Started.ToString(CultureInfo.InvariantCulture), moduleSha256 = moduleHash,
        pauseCount = 1, elapsedMilliseconds = timer.ElapsedMilliseconds, observations,
        note = "These observations do not authorize narrower write guards or any process mutation. No write or compare-write was called."
    }, new JsonSerializerOptions(JsonDefaults.Options) { WriteIndented = true }));
    return 0;

    void CheckIdentity()
    {
        process.Refresh();
        if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != options.Started ||
            !string.Equals(process.MainModule?.FileName, options.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The explicitly selected game instance changed or exited.");
    }
}
catch (Exception error)
{
    Console.WriteLine(JsonSerializer.Serialize(new { readOnly = true, success = false, error = error.GetBaseException().Message }, JsonDefaults.Options));
    return 2;
}

internal sealed record ProbeOptions(int ProcessId, long Started, string ExecutablePath)
{
    internal static ProbeOptions Parse(string[] values)
    {
        if (values.Length != 3 || !int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0 ||
            !long.TryParse(values[1], NumberStyles.None, CultureInfo.InvariantCulture, out long started) || started <= 0 ||
            !Path.IsPathFullyQualified(values[2]) || !string.Equals(Path.GetFileName(values[2]), "BloonsTD6.exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use <PID> <exact start-time UTC ticks> <absolute BloonsTD6.exe path>. --self-test never opens a process.");
        return new(pid, started, Path.GetFullPath(values[2]));
    }
    internal static string SelfTest()
    {
        int assertions = 0;
        void Require(bool condition) { assertions++; if (!condition) throw new InvalidOperationException("Read-only diagnostic self-test failed."); }
        var valid = Parse(["123", "639286819033861963", @"C:\fixture\BloonsTD6.exe"]);
        Require(valid.ProcessId == 123 && valid.Started == 639286819033861963);
        foreach (string[] invalid in new[] { Array.Empty<string>(), ["0", "1", @"C:\fixture\BloonsTD6.exe"], ["123", "0", @"C:\fixture\BloonsTD6.exe"],
            ["123", "1", "BloonsTD6.exe"], ["123", "1", @"C:\fixture\other.exe"], ["123", "1e10", @"C:\fixture\BloonsTD6.exe"] })
        {
            bool rejected = false; try { Parse(invalid); } catch (ArgumentException) { rejected = true; } Require(rejected);
        }
        byte[] stack = new byte[32]; BitConverter.GetBytes(0x1050UL).CopyTo(stack, 16);
        Require(NativeThreadQuiescence.TryFindReturnAddress(stack, [(0x1000UL, 0x1100UL)], out ulong address, out int offset) && address == 0x1050 && offset == 16);
        Require(!NativeThreadQuiescence.TryFindReturnAddress(stack, [(0x2000UL, 0x2100UL)], out _, out offset) && offset == -1);
        return $"{assertions} diagnostic argument/stack-location assertions passed; no process opened.";
    }
}
