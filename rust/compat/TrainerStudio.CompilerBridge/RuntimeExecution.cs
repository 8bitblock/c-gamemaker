using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TrainerStudio.Core;

namespace TrainerStudio.CompilerBridge;

/// <summary>CLR execution and object marshalling only. Rust owns run policy,
/// authorization, watchdogs, assets, logs and all target operations.</summary>
public static class RuntimeExecution
{
    private static readonly ConcurrentDictionary<string, Invocation> runs = new();
    private static readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> callbacks = new();
    private static readonly AsyncLocal<Invocation?> current = new();
    private static long callbackSequence;
    static RuntimeExecution()
    {
        Console.SetOut(new ConsoleTransport(false)); Console.SetError(new ConsoleTransport(true));
    }
    public static Task<object?> InvokeAsync(string method, JsonObject parameters, Action<object> emit, CancellationToken cancellation)
    {
        if (method == "script.callback")
        {
            if (callbacks.TryRemove(parameters["callId"]!.GetValue<long>(), out var callback))
            {
                if (parameters["error"] is JsonNode error) callback.TrySetException(Error(error));
                else callback.TrySetResult(parameters["result"]?.DeepClone());
            }
            return Task.FromResult<object?>(new { success = true });
        }
        string runId = parameters["runId"]!.GetValue<string>();
        if (method == "script.cancel")
        {
            if (runs.TryGetValue(runId, out var invocation)) invocation.Cancellation.Cancel();
            return Task.FromResult<object?>(new { success = true });
        }
        var run = new Invocation(runId, parameters, emit);
        if (!runs.TryAdd(runId, run)) throw new InvalidOperationException("This CLR invocation already exists.");
        _ = Task.Run(async () =>
        {
            current.Value = run;
            try
            {
                var script = CompilerPrimitives.CreateScript(parameters["code"]?.GetValue<string>() ?? "", parameters);
                var compiled = script.CreateDelegate(run.Cancellation.Token);
                emit(new { @event = "clr.started", data = new { runId } });
                await compiled(new CompilerGlobals(new RunApi(run)), run.Cancellation.Token);
                emit(new { @event = "clr.terminal", data = new { runId, cancelled = run.Cancellation.IsCancellationRequested, error = (string?)null } });
            }
            catch (OperationCanceledException) { emit(new { @event = "clr.terminal", data = new { runId, cancelled = true, error = (string?)null } }); }
            catch (Exception error) { emit(new { @event = "clr.terminal", data = new { runId, cancelled = false, error = error.GetBaseException().Message } }); }
            finally
            {
                runs.TryRemove(runId, out _); current.Value = null;
                // Native code revokes authorization on terminal receipt. Cancelling
                // this CLR token also releases managed callbacks still awaiting it.
                try { run.Cancellation.Cancel(); } catch { }
            }
        }, cancellation);
        return Task.FromResult<object?>(new { success = true });
    }
    private static Exception Error(JsonNode error)
    {
        string message = error is JsonValue ? error.GetValue<string>() : error["message"]?.GetValue<string>() ?? "Native runtime callback failed.";
        return error is JsonObject ? error["kind"]?.GetValue<string>() switch
        {
            "cancelled" => new OperationCanceledException(message), "argument" => new ArgumentException(message), "range" => new ArgumentOutOfRangeException("value", message), "overflow" => new OverflowException(message), "unsupported" => new NotSupportedException(message), "io" => new IOException(message), "data" => new InvalidDataException(message), "key" => new KeyNotFoundException(message), "compare_uncertain" => new MemoryCompareWriteUncertainException(message), _ => new InvalidOperationException(message)
        } : new InvalidOperationException(message);
    }
    private sealed class Invocation(string id, JsonObject request, Action<object> emit)
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public JsonObject Request { get; } = request;
        public async Task<JsonNode?> CallAsync(string method, object? parameters)
        {
            Cancellation.Token.ThrowIfCancellationRequested();
            long callId = Interlocked.Increment(ref callbackSequence);
            var completion = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
            callbacks[callId] = completion;
            try
            {
                emit(new { @event = "runtime.callback", data = new { callId, runId = id, method, parameters } });
                return await completion.Task.WaitAsync(Cancellation.Token);
            }
            finally { callbacks.TryRemove(callId, out _); }
        }
        public T Call<T>(string method, object? parameters = null) => CallAsync(method, parameters).GetAwaiter().GetResult() is { } value ? value.Deserialize<T>(JsonDefaults.Options)! : default!;
    }
    private sealed class RunApi : ICompilerScriptApi
    {
        private readonly Invocation run;
        public RunApi(Invocation run)
        {
            this.run = run;
            Inputs = new(run.Request["inputs"]?.Deserialize<Dictionary<string, string>>(JsonDefaults.Options));
            Draw = new(frame => run.Call<object>("drawing.present", new { frame }), Cancellation);
        }
        public CancellationToken Cancellation => run.Cancellation.Token;
        public ScriptInputs Inputs { get; }
        public ScriptDrawing Draw { get; }
        public string AssetPath(string path) => run.Call<string>("assets.path", new { path });
        public ulong Resolve(AddressRecipe recipe) => run.Call<ResolvedAddress>("memory.resolve", new { recipe }).Address;
        public T Read<T>(ulong address) where T : struct => (T)Convert.ChangeType(run.Call<MemoryValue>("memory.read", new { address, valueKind = Kind<T>() }).Value, typeof(T), CultureInfo.InvariantCulture);
        public void Write<T>(ulong address, T value) where T : struct => run.Call<object>("memory.write", new { address, value = Text(value), valueKind = Kind<T>() });
        public byte[] ReadBytes(ulong address, int count) => run.Call<byte[]>("memory.readBytes", new { address, count });
        public MemoryCompareWriteResult CompareWrite(MemoryCompareWriteRequest request) => run.Call<MemoryCompareWriteResult>("memory.compareWrite", request);
        public ManagedFieldValue Managed(ManagedFieldRequest request) => run.Call<ManagedFieldValue>("managed.field", request);
        public ManagedCollectionResult ManagedCollection(ManagedCollectionRequest request) => run.Call<ManagedCollectionResult>("managed.collection", request);
        public RuntimeMemberResult RuntimeMember(RuntimeMemberRequest request) => run.Call<RuntimeMemberResult>("runtime.member", request);
        public NativeTargetInfo NativeTarget(NativeTargetRequest request) => run.Call<NativeTargetInfo>("native.target", request);
        public GlacierResult Glacier(GlacierRequest request) => run.Call<GlacierResult>("native.glacier", request);
        public ApexResult Apex(ApexRequest request) => run.Call<ApexResult>("native.apex", request);
        public EnfusionResult Enfusion(EnfusionRequest request) => run.Call<EnfusionResult>("native.enfusion", request);
        public AdapterCallResult CallGameAction(AdapterCallRequest request) => run.Call<AdapterCallResult>("adapter.call", request);
        public void Log(object? value) => run.Call<object>("log", new { value = Convert.ToString(value, CultureInfo.CurrentCulture) ?? "" });
        public void ReportState(string key, string label, string value, string? subject = null) => run.Call<object>("report", new { key, label, value, subject });
        public async Task Delay(int milliseconds) => await run.CallAsync("delay", new { milliseconds });
        private static string Text<T>(T value) => value switch { float number => number.ToString("R", CultureInfo.InvariantCulture), double number => number.ToString("R", CultureInfo.InvariantCulture), _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "" };
        private static ValueKind Kind<T>() => Type.GetTypeCode(typeof(T)) switch { TypeCode.SByte => ValueKind.Int8, TypeCode.Byte => ValueKind.UInt8, TypeCode.Int16 => ValueKind.Int16, TypeCode.UInt16 => ValueKind.UInt16, TypeCode.Int32 => ValueKind.Int32, TypeCode.UInt32 => ValueKind.UInt32, TypeCode.Int64 => ValueKind.Int64, TypeCode.UInt64 => ValueKind.UInt64, TypeCode.Single => ValueKind.Float32, TypeCode.Double => ValueKind.Float64, _ => throw new NotSupportedException("The CLR memory representation is unsupported.") };
    }
    private sealed class ConsoleTransport(bool error) : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value) => current.Value?.Call<object>("console", new { text = value.ToString(), error });
        public override void Write(string? value) { if (value is not null) current.Value?.Call<object>("console", new { text = value, error }); }
        public override void WriteLine(string? value) => current.Value?.Call<object>("console", new { text = (value ?? "") + "\n", error });
    }
}

