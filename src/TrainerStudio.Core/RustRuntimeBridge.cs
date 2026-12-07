using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TrainerStudio.Core;

/// <summary>Marshalling only: native Rust owns helper decisions, validation and execution.</summary>
internal static class RustRuntimeBridge
{
    public static bool Enabled => Environment.GetEnvironmentVariable("TRAINER_STUDIO_RUST_RUNTIME_DLL") is not null || Environment.GetEnvironmentVariable("TRAINER_STUDIO_RUST_HELPER") is not null;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NativeCall(IntPtr request, nuint length, Callback? callback, Release? release, IntPtr context, out IntPtr result, out nuint resultLength);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeFree(IntPtr result, nuint length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Callback(IntPtr context, IntPtr request, nuint length, out IntPtr result, out nuint resultLength);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Release(IntPtr context, IntPtr result, nuint length);
    private sealed record Exports(NativeCall Call, NativeFree Free);
    private static readonly Lazy<Exports> exports = new(Load);
    private static readonly Callback callback = InvokeCallback;
    private static readonly Release release = (_, pointer, _) => Marshal.FreeHGlobal(pointer);
    private static readonly ConcurrentDictionary<ulong, WeakReference<Context>> contexts = new();
    private sealed class CallState(ITrainerScriptApi api)
    {
        public ITrainerScriptApi Api { get; } = api;
        public List<ExceptionDispatchInfo> Errors { get; } = [];
    }

    private static Exports Load()
    {
        string? path = Environment.GetEnvironmentVariable("TRAINER_STUDIO_RUST_RUNTIME_DLL");
        if (string.IsNullOrWhiteSpace(path))
        {
            string? helper = Environment.GetEnvironmentVariable("TRAINER_STUDIO_RUST_HELPER");
            path = Path.Combine(string.IsNullOrWhiteSpace(helper) ? AppContext.BaseDirectory : Path.GetDirectoryName(Path.GetFullPath(helper))!, "studio_runtime.dll");
        }
        path = Path.GetFullPath(path);
        if (!File.Exists(path)) throw new FileNotFoundException("The native Rust runtime is required for this helper. Rebuild or repair the Rust runtime package; managed execution is not a fallback.", path);
        IntPtr library = NativeLibrary.Load(path);
        return new(Marshal.GetDelegateForFunctionPointer<NativeCall>(NativeLibrary.GetExport(library, "studio_runtime_call")), Marshal.GetDelegateForFunctionPointer<NativeFree>(NativeLibrary.GetExport(library, "studio_runtime_free")));
    }
    public static JsonNode? Node<T>(T value) => JsonSerializer.SerializeToNode(value, JsonDefaults.Options);
    public static T Decode<T>(JsonNode? node) => node is null ? default! : node.Deserialize<T>(JsonDefaults.Options)!;
    public static string Text(object? value) => value switch
    {
        bool flag => flag ? "true" : "false",
        float number => number.ToString("R", CultureInfo.InvariantCulture),
        double number => number.ToString("R", CultureInfo.InvariantCulture),
        Enum item => Convert.ToString(Convert.ChangeType(item, Enum.GetUnderlyingType(item.GetType()), CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)!,
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
    };
    public static object? Scalar(Type type, string value) => type.IsEnum
        ? Enum.ToObject(type, Convert.ChangeType(value, Enum.GetUnderlyingType(type), CultureInfo.InvariantCulture)!)
        : Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
    public static T Scalar<T>(JsonNode? value) => (T)Scalar(typeof(T), value!.GetValue<string>())!;
    public static JsonObject Request(string operation) => new() { ["op"] = operation };

    public static JsonNode? Call(JsonObject request, ITrainerScriptApi? api = null)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(request, JsonDefaults.Options);
        IntPtr input = Marshal.AllocHGlobal(bytes.Length);
        var callState = api is null ? null : new CallState(api);
        var state = callState is null ? default : GCHandle.Alloc(callState);
        try
        {
            Marshal.Copy(bytes, 0, input, bytes.Length);
            exports.Value.Call(input, (nuint)bytes.Length, api is null ? null : callback, api is null ? null : release, api is null ? IntPtr.Zero : GCHandle.ToIntPtr(state), out IntPtr output, out nuint outputLength);
            if (output == IntPtr.Zero) throw new InvalidOperationException("The native Rust runtime returned no result.");
            try
            {
                if (outputLength > 64 * 1024 * 1024) throw new InvalidDataException("The native Rust runtime response is too large.");
                byte[] response = new byte[(int)outputLength]; Marshal.Copy(output, response, 0, response.Length);
                var envelope = JsonNode.Parse(response) ?? throw new InvalidDataException("The native Rust runtime response is empty.");
                if (envelope["ok"]?.GetValue<bool>() != true) Throw(envelope["error"], api, callState);
                return envelope["value"]?.DeepClone();
            }
            finally { exports.Value.Free(output, outputLength); }
        }
        finally { Marshal.FreeHGlobal(input); if (state.IsAllocated) state.Free(); GC.KeepAlive(api); }
    }
    private static void Throw(JsonNode? error, ITrainerScriptApi? api, CallState? state)
    {
        if (error?["callbackId"] is JsonNode callbackId && state is not null && callbackId.GetValue<int>() is int index && index >= 0 && index < state.Errors.Count)
            state.Errors[index].Throw();
        string message = error?["message"]?.GetValue<string>() ?? "The native Rust runtime failed.";
        throw error?["kind"]?.GetValue<string>() switch
        {
            "cancelled" => new OperationCanceledException(message, api?.Cancellation ?? default),
            "argument" => new ArgumentException(message),
            "range" => new ArgumentOutOfRangeException("value", message),
            "overflow" => new OverflowException(message),
            "unsupported" => new NotSupportedException(message),
            "io" => new IOException(message),
            "data" => new InvalidDataException(message),
            "key" => new KeyNotFoundException(message),
            "apex_unavailable" => new ApexNativePlayerUnavailableException(message),
            _ => new InvalidOperationException(message)
        };
    }
    private static int InvokeCallback(IntPtr state, IntPtr request, nuint length, out IntPtr result, out nuint resultLength)
    {
        JsonObject envelope; int status = 0;
        var callState = (CallState)GCHandle.FromIntPtr(state).Target!;
        try
        {
            if (length > 64 * 1024 * 1024) throw new InvalidDataException("The native Rust callback is too large.");
            var api = callState.Api;
            byte[] bytes = new byte[(int)length]; Marshal.Copy(request, bytes, 0, bytes.Length);
            var call = JsonNode.Parse(bytes) ?? throw new InvalidDataException("The native Rust callback is empty.");
            Context? context = null;
            if (call["apiContext"] is JsonNode owner && contexts.TryGetValue(owner.GetValue<ulong>(), out var weak))
            {
                context = weak.TryGetTarget(out var ownedContext) ? ownedContext : throw new ObjectDisposedException("helper", "The helper's managed callback context expired.");
                api = context.Api;
            }
            envelope = new() { ["ok"] = true, ["value"] = Primitive(api, call, context) };
        }
        catch (Exception error)
        {
            status = 1;
            string kind = error switch { OperationCanceledException => "cancelled", ArgumentOutOfRangeException => "range", ArgumentException => "argument", OverflowException => "overflow", NotSupportedException => "unsupported", IOException => "io", _ => "invalid" };
            int errorId = callState.Errors.Count; callState.Errors.Add(ExceptionDispatchInfo.Capture(error));
            envelope = new() { ["ok"] = false, ["error"] = new JsonObject { ["kind"] = kind, ["message"] = error.Message, ["callbackId"] = errorId } };
        }
        byte[] response = JsonSerializer.SerializeToUtf8Bytes(envelope, JsonDefaults.Options);
        result = Marshal.AllocHGlobal(response.Length); resultLength = (nuint)response.Length; Marshal.Copy(response, 0, result, response.Length);
        return status;
    }
    private static JsonNode? Primitive(ITrainerScriptApi api, JsonNode call, Context? context)
    {
        switch (call["op"]!.GetValue<string>())
        {
            case "cancel": api.Cancellation.ThrowIfCancellationRequested(); return null;
            case "resolve": return JsonValue.Create(api.Resolve(Decode<AddressRecipe>(call["recipe"])));
            case "read": return JsonValue.Create(Read(api, call["type"]!.GetValue<string>(), ulong.Parse(call["address"]!.GetValue<string>(), CultureInfo.InvariantCulture)));
            case "write": Write(api, call["type"]!.GetValue<string>(), ulong.Parse(call["address"]!.GetValue<string>(), CultureInfo.InvariantCulture), call["value"]!.GetValue<string>()); return null;
            case "managed": return Node(api.Managed(Decode<ManagedFieldRequest>(call["request"])));
            case "managed.collection": return Node(api.ManagedCollection(Decode<ManagedCollectionRequest>(call["request"])));
            case "runtime.member":
                var member = Decode<RuntimeMemberRequest>(call["request"]);
                if (context is not null) member.Target = context.RememberTarget(member.Target);
                return Node(api.RuntimeMember(member));
            case "native.target": return Node(api.NativeTarget(Decode<NativeTargetRequest>(call["request"])));
            case "native.apex": return Node(api.Apex(Decode<ApexRequest>(call["request"])));
            case "native.glacier": return Node(api.Glacier(Decode<GlacierRequest>(call["request"])));
            case "native.enfusion": return JsonSerializer.SerializeToNode(api.Enfusion(Decode<EnfusionRequest>(call["request"])), new JsonSerializerOptions(JsonDefaults.Options) { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals });
            case "read.bytes": return Node(api.ReadBytes(ulong.Parse(call["address"]!.GetValue<string>(), CultureInfo.InvariantCulture), call["length"]!.GetValue<int>()));
            case "report": api.ReportState(call["key"]!.GetValue<string>(), call["label"]!.GetValue<string>(), call["value"]!.GetValue<string>(), call["subject"]?.GetValue<string>()); return null;
            case "log": api.Log(call["value"]?.GetValue<string>()); return null;
            case "delay": api.Delay(call["milliseconds"]!.GetValue<int>()).GetAwaiter().GetResult(); return null;
            default: throw new InvalidOperationException("The native Rust runtime requested an unknown primitive.");
        }
    }
    private static string Read(ITrainerScriptApi api, string type, ulong address) => type switch
    {
        "System.SByte" => Text(api.Read<sbyte>(address)), "System.Byte" => Text(api.Read<byte>(address)),
        "System.Int16" => Text(api.Read<short>(address)), "System.UInt16" => Text(api.Read<ushort>(address)),
        "System.Int32" => Text(api.Read<int>(address)), "System.UInt32" => Text(api.Read<uint>(address)),
        "System.Int64" => Text(api.Read<long>(address)), "System.UInt64" => Text(api.Read<ulong>(address)),
        "System.Single" => Text(api.Read<float>(address)), "System.Double" => Text(api.Read<double>(address)),
        _ => throw new NotSupportedException("The native runtime requested an unsupported CLR numeric representation.")
    };
    private static void Write(ITrainerScriptApi api, string type, ulong address, string value)
    {
        switch (type)
        {
            case "System.SByte": api.Write(address, (sbyte)Scalar(typeof(sbyte), value)!); break; case "System.Byte": api.Write(address, (byte)Scalar(typeof(byte), value)!); break;
            case "System.Int16": api.Write(address, (short)Scalar(typeof(short), value)!); break; case "System.UInt16": api.Write(address, (ushort)Scalar(typeof(ushort), value)!); break;
            case "System.Int32": api.Write(address, (int)Scalar(typeof(int), value)!); break; case "System.UInt32": api.Write(address, (uint)Scalar(typeof(uint), value)!); break;
            case "System.Int64": api.Write(address, (long)Scalar(typeof(long), value)!); break; case "System.UInt64": api.Write(address, (ulong)Scalar(typeof(ulong), value)!); break;
            case "System.Single": api.Write(address, (float)Scalar(typeof(float), value)!); break; case "System.Double": api.Write(address, (double)Scalar(typeof(double), value)!); break;
            default: throw new NotSupportedException("The native runtime requested an unsupported CLR numeric representation.");
        }
    }

    public static JsonArray Parts(object value) => new(value.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).OrderBy(property => property.MetadataToken)
        .Select(property => (JsonNode)new JsonObject { ["name"] = property.Name, ["type"] = property.PropertyType.FullName, ["text"] = Text(property.GetValue(value)), ["display"] = Convert.ToString(property.GetValue(value), CultureInfo.CurrentCulture) }).ToArray());
    public static JsonObject Argument(object? value)
    {
        if (value is null) return new() { ["kind"] = "null" };
        if (value is GameObject gameObject) return gameObject.NativeArgument();
        Type type = value.GetType();
        return type.IsPrimitive || type.IsEnum || value is string || value is decimal
            ? new() { ["kind"] = "scalar", ["type"] = type.FullName, ["text"] = Text(value) }
            : new() { ["kind"] = "struct", ["typeName"] = type.Name, ["parts"] = Parts(value) };
    }

    internal sealed class Context : SafeHandle
    {
        private readonly ITrainerScriptApi api;
        private readonly ConcurrentDictionary<string, WeakReference<RuntimeTarget>> targets = new();
        internal ITrainerScriptApi Api => api;
        public ulong Id => unchecked((ulong)handle.ToInt64());
        public Context(ITrainerScriptApi api, JsonNode configuration) : base(IntPtr.Zero, true)
        {
            this.api = api;
            ulong id = Call(new() { ["op"] = "context.create", ["config"] = configuration })!.GetValue<ulong>();
            SetHandle(new IntPtr(unchecked((long)id))); contexts[id] = new(this);
        }
        public RuntimeTarget? RememberTarget(RuntimeTarget? target)
        {
            if (target is null) return null;
            string json = JsonSerializer.Serialize(target, JsonDefaults.Options);
            if (targets.TryGetValue(json, out var weak) && weak.TryGetTarget(out var prior) && JsonSerializer.Serialize(prior, JsonDefaults.Options) == json) return prior;
            if (targets.Count >= 4096) foreach (var item in targets) if (!item.Value.TryGetTarget(out _)) targets.TryRemove(item.Key, out _);
            targets[json] = new(target); return target;
        }
        public override bool IsInvalid => handle == IntPtr.Zero;
        public JsonNode? Invoke(string operation, JsonObject? arguments = null)
        {
            bool referenced = false;
            try { DangerousAddRef(ref referenced); arguments ??= new(); arguments["op"] = operation; arguments["context"] = Id; return Call(arguments, api); }
            finally { if (referenced) DangerousRelease(); }
        }
        protected override bool ReleaseHandle()
        {
            contexts.TryRemove(Id, out _);
            try { Call(new() { ["op"] = "context.destroy", ["context"] = Id }); return true; }
            catch { return false; }
        }
    }
}
