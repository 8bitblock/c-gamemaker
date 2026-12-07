using System.Globalization;
using System.IO.Pipes;
using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.ScriptWorker;

public sealed partial class ScriptGlobals : ITrainerScriptApi
{
    private readonly ScriptMemoryClient memory;
    private readonly Action<string> logger;
    private readonly Action<string, string, string, string?> report;
    private readonly Guid? authorizationId;
    private readonly ScriptAssetContext? assets;
    public CancellationToken Cancellation { get; }
    public ScriptInputs Inputs { get; }
    /// <summary>Draw lines, boxes, circles and text over the attached game's client area.</summary>
    public ScriptDrawing Draw { get; }
    /// <summary>Brokered trainer operations for generated helpers.</summary>
    public ITrainerScriptApi Api => this;
    internal ScriptGlobals(ScriptMemoryClient memory, Action<string> logger, Action<string, string, string, string?> report, CancellationToken cancellation, IReadOnlyDictionary<string, string>? inputs = null, Guid? authorizationId = null, ScriptAssetContext? assets = null)
    {
        this.memory = memory; this.logger = logger; this.report = report; this.authorizationId = authorizationId; this.assets = assets;
        Cancellation = cancellation; Inputs = new(inputs);
        Draw = new(frame => Invoke(new("drawing.present", Drawing: frame)), cancellation);
    }
    public string AssetPath(string relativePath) => ProjectFileStore.ResolveAssetPath(assets, relativePath);
    public void Log(object? value) => logger(value?.ToString() ?? "");
    /// <summary>Reports a value read back from the target, separately from script execution state.</summary>
    public void ReportState(string key, string label, string value, string? subject = null)
    {
        Cancellation.ThrowIfCancellationRequested();
        report(key, label, value, subject);
    }
    public Task Delay(int milliseconds) => Task.Delay(milliseconds, Cancellation);
    public T Read<T>(ulong address) where T : struct
    {
        Cancellation.ThrowIfCancellationRequested();
        var response = Invoke(new("read", address, Kind<T>()));
        return (T)Convert.ChangeType(response.Value!, typeof(T), CultureInfo.InvariantCulture);
    }
    public void Write<T>(ulong address, T value) where T : struct
    {
        Cancellation.ThrowIfCancellationRequested();
        Invoke(new("write", address, Kind<T>(), Convert.ToString(value, CultureInfo.InvariantCulture)!));
    }
    public byte[] ReadBytes(ulong address, int count)
    {
        Cancellation.ThrowIfCancellationRequested();
        if (count is < 1 or > MemoryCompareValidation.MaximumBytes) throw new ArgumentOutOfRangeException(nameof(count), "Read 1–4096 bytes at a time.");
        byte[] bytes = Invoke(new("readBytes", address, ByteCount: count)).Bytes ?? throw new InvalidOperationException("Byte read returned no data.");
        if (bytes.Length != count) throw new InvalidOperationException("Byte read returned an incomplete range.");
        return bytes;
    }
    public MemoryCompareWriteResult CompareWrite(MemoryCompareWriteRequest request)
    {
        Cancellation.ThrowIfCancellationRequested();
        MemoryCompareValidation.Validate(request);
        // Do not turn a completed commit/rollback into cancellation after the broker returns.
        // A server Error is a definite refusal; a lost/malformed reply cannot prove whether a write occurred.
        ScriptMemoryResponse response;
        try { response = Invoke(new("compareWrite", CompareWrite: request)); }
        catch (Exception error) when (error is IOException or JsonException or ObjectDisposedException)
        {
            // Keep the uncertainty message on the base exception: script status displays GetBaseException().Message.
            throw new MemoryCompareWriteUncertainException(error.Message);
        }
        return response.CompareWrite ?? throw new MemoryCompareWriteUncertainException("The broker reply contained no completed outcome.");
    }
    public ulong Resolve(AddressRecipe recipe)
    {
        Cancellation.ThrowIfCancellationRequested();
        return Invoke(new("resolve", Recipe: recipe)).Address ?? throw new InvalidOperationException("Address resolution failed.");
    }
    public ManagedFieldValue Managed(ManagedFieldRequest request)
    {
        Cancellation.ThrowIfCancellationRequested();
        ManagedFieldValidation.Validate(request);
        var result = Invoke(new("managed", Managed: request)).Managed ?? throw new InvalidOperationException("Managed field operation returned no value.");
        Cancellation.ThrowIfCancellationRequested();
        return result;
    }
    public ManagedCollectionResult ManagedCollection(ManagedCollectionRequest request)
    {
        Cancellation.ThrowIfCancellationRequested();
        return Invoke(new("managed.collection", ManagedCollection: request)).ManagedCollection
            ?? throw new InvalidOperationException("Managed collection returned no result.");
    }
    public RuntimeMemberResult RuntimeMember(RuntimeMemberRequest request)
    {
        Cancellation.ThrowIfCancellationRequested();
        HelperRuntimeValidation.Validate(request);
        var result = Invoke(new("runtime.member", RuntimeMember: request)).RuntimeMember
            ?? throw new IOException("The helper runtime reply was lost. The action may have started; no retry was made.");
        if (!result.Success) throw new InvalidOperationException(result.Message);
        return result;
    }
    public NativeTargetInfo NativeTarget(NativeTargetRequest request)
    {
        Cancellation.ThrowIfCancellationRequested();
        NativeTargetValidation.Validate(request);
        return Invoke(new("native.target", NativeTarget: request)).NativeTarget
            ?? throw new IOException("Native executable verification returned no target.");
    }
    private ScriptMemoryResponse Invoke(ScriptMemoryRequest request) => memory.Invoke(request with { AuthorizationId = authorizationId });
    private static ValueKind Kind<T>() => Type.GetTypeCode(typeof(T)) switch
    {
        TypeCode.SByte => ValueKind.Int8, TypeCode.Byte => ValueKind.UInt8,
        TypeCode.Int16 => ValueKind.Int16, TypeCode.UInt16 => ValueKind.UInt16,
        TypeCode.Int32 => ValueKind.Int32, TypeCode.UInt32 => ValueKind.UInt32,
        TypeCode.Int64 => ValueKind.Int64, TypeCode.UInt64 => ValueKind.UInt64,
        TypeCode.Single => ValueKind.Float32, TypeCode.Double => ValueKind.Float64,
        _ => throw new NotSupportedException("Read/Write support integer and floating-point value types.")
    };
}

internal sealed class ScriptMemoryClient : IDisposable
{
    private readonly NamedPipeClientStream pipe;
    private readonly StreamReader reader;
    private readonly StreamWriter writer;
    private readonly object gate = new();
    public ScriptMemoryClient(string name)
    {
        pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        pipe.Connect(10_000);
        reader = new(pipe); writer = new(pipe) { AutoFlush = true };
    }
    public ScriptMemoryResponse Invoke(ScriptMemoryRequest request)
    {
        lock (gate)
        {
            writer.WriteLine(JsonSerializer.Serialize(request, JsonDefaults.Options));
            var line = reader.ReadLine() ?? throw new IOException("The trainer session has disconnected.");
            var response = JsonSerializer.Deserialize<ScriptMemoryResponse>(line, JsonDefaults.Options) ?? throw new IOException("Invalid trainer response.");
            if (response.Error is { } error) throw new InvalidOperationException(error);
            return response;
        }
    }
    public void Dispose() => pipe.Dispose();
}
