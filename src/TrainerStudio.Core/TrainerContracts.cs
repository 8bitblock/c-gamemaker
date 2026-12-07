namespace TrainerStudio.Core;

public enum ScanComparison { Exact, Unknown, Changed, Unchanged, Increased, Decreased, GreaterThan, LessThan }
public sealed record MemoryStatus(Guid? SessionId, int? ProcessId, string Architecture, bool Attached, bool CanWrite, bool WritesPaused, string ExecutablePath);
public sealed record ScanRequest(ValueKind ValueKind = ValueKind.Int32, ScanComparison Comparison = ScanComparison.Exact, string Value = "0", ulong StartAddress = 0, ulong EndAddress = 0, int MaximumResults = 2_000_000, bool Aligned = true, bool WritableOnly = true);
public sealed record RefineScanRequest(ScanComparison Comparison = ScanComparison.Exact, string Value = "0");
public sealed record ScanStarted(Guid ScanId);
public sealed record MemoryModule(string Name, string Path, ulong Address, uint Size)
{
    public static AddressRecipe? RecipeForAddress(IReadOnlyList<MemoryModule> modules, ulong address, ValueKind kind)
    {
        var matches = modules.Where(module => address >= module.Address && address - module.Address < module.Size).Take(2).ToArray();
        if (matches.Length != 1) return null;
        var module = matches[0];
        ulong offset = address - module.Address;
        if ((ulong)kind.SizeInBytes() > module.Size - offset) return null;
        string key = modules.Count(candidate => candidate.Name.Equals(module.Name, StringComparison.OrdinalIgnoreCase)) == 1 ? module.Name : module.Path;
        return new() { Kind = AddressKind.ModuleOffset, Module = key, Offset = checked((long)offset) };
    }
}
public sealed record MemoryModules(Guid SessionId, IReadOnlyList<MemoryModule> Items);
public sealed record ScanProgress(Guid ScanId, string State, long BytesScanned, int ResultCount, bool Truncated, string? Error = null);
public sealed record ScanResultsRequest(int Offset = 0, int Count = 100);
public sealed record MemoryValue(ulong Address, string Value, ValueKind ValueKind);
public sealed record ScanResults(Guid? ScanId, int Total, IReadOnlyList<MemoryValue> Items, bool Running, bool Truncated);
public sealed record MemoryReadRequest(ulong Address, ValueKind ValueKind = ValueKind.Int32, Guid? SessionId = null);
public sealed record MemoryWriteRequest(ulong Address, string Value, ValueKind ValueKind = ValueKind.Int32, Guid? SessionId = null);
public sealed record ResolveRequest(AddressRecipe Recipe);
public sealed record ResolvedAddress(ulong Address, Guid SessionId);
public sealed record EnableControlRequest(TrainerControl Control);
public sealed record DisableControlRequest(Guid ControlId);
public sealed record ControlState(Guid ControlId, bool Enabled, string? Value = null, string? Error = null,
    bool StateKnown = true, bool Busy = false, DateTimeOffset? AppliedAt = null, long Revision = 0);
public sealed record SessionExited(Guid SessionId, int ProcessId);
public sealed record ScriptCompileRequest(string Code, ScriptAssetContext? Assets = null, Guid? ProjectId = null);
public sealed record ScriptDiagnostic(string Severity, string Message, int Line, int Column);
public sealed record ScriptCompileResult(bool Success, IReadOnlyList<ScriptDiagnostic> Diagnostics);
public sealed record ScriptRunRequest(string Code, int TimeoutSeconds = 30, Guid? RunId = null,
    IReadOnlyDictionary<string, string>? Inputs = null, IReadOnlyList<TrainerParameter>? Parameters = null,
    IReadOnlyList<AdapterDefinition>? Adapters = null, string? TargetSha256 = null, Guid? BrokerAuthorizationId = null, ScriptAssetContext? Assets = null, bool DrawingSupported = false,
    RuntimeRebindingManifest? RuntimeRebinding = null, string? RebindingTargetSha256 = null)
{
    /// <summary>Explicitly runs without authorizing any trainer API access to a game process.</summary>
    public bool Offline { get; init; }
}
public sealed record RuntimeRebindingPrepareRequest(TrainerControl Control, string TargetSha256, ScriptAssetContext Assets);
public sealed record RuntimeRebindingPrepareResult(bool Success, string Message, long ElapsedMilliseconds);
public sealed record RuntimeRebindingBatchRequest(IReadOnlyList<TrainerControl> Controls, string TargetSha256, ScriptAssetContext Assets);
public sealed record RuntimeRebindingBatchResult(IReadOnlyList<LauncherBindingStatus> Controls);
public sealed record ScriptStatus(bool Running, string State, string? Error = null, Guid? RunId = null);
public sealed record ScriptLog(string Message, DateTimeOffset Timestamp, Guid? RunId = null);
public sealed record ScriptObservation(string Key, string Label, string Value, string? Subject, DateTimeOffset Timestamp, Guid? RunId = null);
public sealed record ScriptMemoryRequest(string Method, ulong Address = 0, ValueKind ValueKind = ValueKind.Int32, string Value = "", AddressRecipe? Recipe = null, ManagedFieldRequest? Managed = null, AdapterCallRequest? Adapter = null, int ByteCount = 0, MemoryCompareWriteRequest? CompareWrite = null, Guid? AuthorizationId = null, ManagedCollectionRequest? ManagedCollection = null, RuntimeMemberRequest? RuntimeMember = null, NativeTargetRequest? NativeTarget = null, GlacierRequest? Glacier = null, ApexRequest? Apex = null, EnfusionRequest? Enfusion = null, DrawingFrame? Drawing = null, UnrealRequest? Unreal = null);
public sealed record ScriptMemoryResponse(string? Value = null, ulong? Address = null, string? Error = null, ManagedFieldValue? Managed = null, AdapterCallResult? Adapter = null, byte[]? Bytes = null, MemoryCompareWriteResult? CompareWrite = null, ManagedCollectionResult? ManagedCollection = null, RuntimeMemberResult? RuntimeMember = null, NativeTargetInfo? NativeTarget = null, GlacierResult? Glacier = null, ApexResult? Apex = null, EnfusionResult? Enfusion = null, UnrealResult? Unreal = null);

// TrainerWorker JSON-lines RPC: memory.attach/detach/status/scan/refine/cancel/results/read/write/resolve,
// control.enable/disable, session.pauseWrites, script.compile/run/stop/status.
// Events: scan.progress, session.exited, control.state, script.log, script.state.
// Script APIs are explicitly invoked; attaching or recognizing a process never runs code.
