using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Microsoft.Win32.SafeHandles;
using TrainerStudio.Core;

if (args.Length != 2 || !int.TryParse(args[0], out int processId)) throw new ArgumentException("Use <BTD6 pid> <absolute ProtectedMatch.csx path>. This tool can only inspect.");
using var process = Process.GetProcessById(processId);
if (!string.Equals(Path.GetFileName(process.MainModule?.FileName), "BloonsTD6.exe", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Only the selected BTD6 process is supported.");
string source = await File.ReadAllTextAsync(Path.GetFullPath(args[1]));
using var api = new ReadOnlyDiagnosticApi(process);
var report = new Dictionary<string, object?> { ["processId"] = processId, ["startTimeUtcTicks"] = process.StartTime.ToUniversalTime().Ticks, ["sourceSha256"] = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(source))), ["readOnly"] = true };
try
{
    await CSharpScript.RunAsync("new ProtectedBtdMatch(Api).Run(\"inspect\", 0);\n" + source,
        ScriptOptions.Default.AddReferences(typeof(ITrainerScriptApi).Assembly, typeof(ReadOnlyDiagnosticApi).Assembly).AddImports("System", "TrainerStudio.Core"), api, typeof(ReadOnlyDiagnosticApi));
    report["success"] = true;
}
catch (Exception error) { report["success"] = false; report["error"] = error.GetBaseException().Message; report["stack"] = error.StackTrace; }
report["observations"] = api.Observations; report["lastReads"] = api.LastReads;
Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonDefaults.Options) { WriteIndented = true }));
return (bool)report["success"]! ? 0 : 2;

public sealed class ReadOnlyDiagnosticApi : ITrainerScriptApi, IDisposable
{
    private readonly SafeProcessHandle handle;
    private readonly Process process;
    private readonly long started;
    private readonly ulong moduleBase;
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
    public ITrainerScriptApi Api => this;
    public CancellationToken Cancellation => timeout.Token;
    public List<object> Observations { get; } = [];
    public Queue<object> LastReads { get; } = new();
    public ReadOnlyDiagnosticApi(Process process)
    {
        this.process = process; started = process.StartTime.ToUniversalTime().Ticks;
        var module = process.Modules.Cast<ProcessModule>().Single(module => module.ModuleName.Equals("GameAssembly.dll", StringComparison.OrdinalIgnoreCase));
        if (Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(module.FileName))) != "CAF18ADDE5B26658F65A8D040413624886FF90BB15C789A29DED4736F6E6689C") throw new InvalidOperationException("This diagnostic is pinned to the recovered build.");
        moduleBase = (ulong)module.BaseAddress;
        // Deliberately lacks VM_WRITE, VM_OPERATION and debugger rights. It can
        // coexist with an attached Launcher because it never controls the target.
        handle = OpenProcess(0x0010 | 0x1000, false, process.Id);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
    }
    public byte[] ReadBytes(ulong address, int count)
    {
        Cancellation.ThrowIfCancellationRequested();
        process.Refresh();
        if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != started) throw new InvalidOperationException("The selected process exited or changed.");
        if (count is < 1 or > 4096 || address < 65536 || address >= 0x0000800000000000UL - (ulong)count) throw new ArgumentException("Invalid read range.");
        byte[] bytes = new byte[count];
        if (!ReadProcessMemory(handle, (nint)address, bytes, (nuint)count, out var read) || read != (nuint)count) throw new Win32Exception(Marshal.GetLastWin32Error(), $"Read failed at 0x{address:X} ({count} bytes).");
        LastReads.Enqueue(new { address = $"0x{address:X}", count, bytes = Convert.ToHexString(bytes.AsSpan(0, Math.Min(64, bytes.Length))) });
        while (LastReads.Count > 16) LastReads.Dequeue();
        return bytes;
    }
    public ulong Resolve(AddressRecipe recipe) => recipe.Kind == AddressKind.ModuleOffset && recipe.Module.Equals("GameAssembly.dll", StringComparison.OrdinalIgnoreCase) ? checked(moduleBase + (ulong)recipe.Offset) : throw new NotSupportedException("Only the pinned module's data roots may be resolved.");
    public T Read<T>(ulong address) where T : struct => throw new NotSupportedException("Use bounded byte reads.");
    public void Write<T>(ulong address, T value) where T : struct => throw new NotSupportedException("Read-only diagnostic.");
    public MemoryCompareWriteResult CompareWrite(MemoryCompareWriteRequest request) => throw new NotSupportedException("Read-only diagnostic.");
    public void Log(object? value) => Observations.Add(new { log = value?.ToString() });
    public void ReportState(string key, string label, string value, string? subject = null) => Observations.Add(new { key, label, value, subject });
    public Task Delay(int milliseconds) => Task.Delay(milliseconds, Cancellation);
    public void Dispose() { handle.Dispose(); timeout.Dispose(); }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ReadProcessMemory(SafeProcessHandle handle, nint address, byte[] buffer, nuint count, out nuint read);
}
