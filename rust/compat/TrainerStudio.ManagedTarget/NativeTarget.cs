using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace TrainerStudio.HelperRuntime;

// Allocation/marshalling only. Native Rust owns every policy and service decision.
internal static class NativeTarget
{
    private static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
    {
        ContractResolver = new DefaultContractResolver { NamingStrategy = new CamelCaseNamingStrategy { ProcessDictionaryKeys = false } },
        MaxDepth = 64, TypeNameHandling = TypeNameHandling.None, Converters = { new StringEnumConverter() }
    };
    internal static JsonSerializer Serializer => JsonSerializer.Create(Settings);
    internal static JToken Token(object? value) => value is null ? JValue.CreateNull() : JToken.FromObject(value, Serializer);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Callback(IntPtr context, IntPtr input, UIntPtr length, out IntPtr output, out UIntPtr outputLength);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Release(IntPtr context, IntPtr output, UIntPtr length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CallDelegate(IntPtr input, UIntPtr length, Callback callback, Release release, IntPtr context, out IntPtr output, out UIntPtr outputLength);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FreeDelegate(IntPtr output, UIntPtr length);
    private static readonly Callback CallbackRoot = Invoke;
    private static readonly Release ReleaseRoot = (_, pointer, _) => Marshal.FreeHGlobal(pointer);
    private static readonly object Gate = new object();
    private static CallDelegate? call;
    private static FreeDelegate? free;
    private static void Load()
    {
        lock (Gate)
        {
            if (call is not null) return;
            string configured = Environment.GetEnvironmentVariable("TRAINER_STUDIO_RUST_MANAGED_TARGET") ?? "";
            string path = configured.Length == 0 ? Path.Combine(Path.GetDirectoryName(typeof(NativeTarget).Assembly.Location)!, "studio_managed_target.dll") : Path.GetFullPath(configured);
            if (!File.Exists(path)) throw new InvalidOperationException("The Rust managed target runtime is missing: " + path);
            IntPtr module = LoadLibraryEx(path, IntPtr.Zero, 8);
            if (module == IntPtr.Zero) throw new InvalidOperationException("The Rust managed target could not be loaded for this process architecture: " + Marshal.GetLastWin32Error());
            IntPtr invoke = GetProcAddress(module, "studio_managed_target_call"), release = GetProcAddress(module, "studio_managed_target_free");
            if (invoke == IntPtr.Zero || release == IntPtr.Zero) throw new InvalidOperationException("The Rust managed target ABI is unavailable.");
            free = (FreeDelegate)Marshal.GetDelegateForFunctionPointer(release, typeof(FreeDelegate));
            call = (CallDelegate)Marshal.GetDelegateForFunctionPointer(invoke, typeof(CallDelegate));
        }
    }
    internal static JToken Call(JObject request, Func<JObject, JToken>? primitive = null)
    {
        Load(); byte[] bytes = Encoding.UTF8.GetBytes(request.ToString(Formatting.None));
        IntPtr input = Marshal.AllocHGlobal(bytes.Length), output = IntPtr.Zero; UIntPtr length = UIntPtr.Zero;
        var context = GCHandle.Alloc(primitive ?? (Func<JObject, JToken>)(_ => throw new InvalidOperationException("No CLR primitive was requested for this operation.")));
        try
        {
            Marshal.Copy(bytes, 0, input, bytes.Length);
            call!(input, (UIntPtr)bytes.Length, CallbackRoot, ReleaseRoot, GCHandle.ToIntPtr(context), out output, out length);
            if (output == IntPtr.Zero || length.ToUInt64() > 128 * 1024 * 1024) throw new InvalidOperationException("The Rust target returned an invalid response.");
            var responseBytes = new byte[checked((int)length.ToUInt64())]; Marshal.Copy(output, responseBytes, 0, responseBytes.Length);
            var response = JObject.Parse(Encoding.UTF8.GetString(responseBytes));
            if (response.Value<bool>("ok")) return response["value"] ?? JValue.CreateNull();
            throw Error(response["error"]!);
        }
        finally { if (output != IntPtr.Zero) free!(output, length); context.Free(); Marshal.FreeHGlobal(input); }
    }
    private static int Invoke(IntPtr context, IntPtr input, UIntPtr length, out IntPtr output, out UIntPtr outputLength)
    {
        JObject response; int status = 0;
        try
        {
            if (length.ToUInt64() > 128 * 1024 * 1024) throw new ArgumentException("CLR primitive request is too large.");
            var bytes = new byte[checked((int)length.ToUInt64())]; Marshal.Copy(input, bytes, 0, bytes.Length);
            var callback = (Func<JObject, JToken>)GCHandle.FromIntPtr(context).Target!;
            response = new JObject { ["ok"] = true, ["value"] = callback(JObject.Parse(Encoding.UTF8.GetString(bytes))) };
        }
        catch (Exception error)
        {
            status = 1; string kind = error is System.Reflection.TargetInvocationException ? "invocation" : error is OperationCanceledException ? "cancelled" : error is ArgumentException ? "argument" : error is MissingMethodException ? "missingMethod" : error is MissingFieldException ? "missingField" : error is IndexOutOfRangeException ? "index" : error is NotSupportedException ? "notSupported" : "invalid";
            response = new JObject { ["ok"] = false, ["error"] = new JObject { ["kind"] = kind, ["message"] = error.GetBaseException().Message } };
        }
        byte[] encoded = Encoding.UTF8.GetBytes(response.ToString(Formatting.None)); output = Marshal.AllocHGlobal(encoded.Length); Marshal.Copy(encoded, 0, output, encoded.Length); outputLength = (UIntPtr)encoded.Length; return status;
    }
    private static Exception Error(JToken error)
    {
        string message = (string?)error["message"] ?? "The Rust managed target failed.";
        switch ((string?)error["kind"])
        {
            case "argument": case "range": return new ArgumentException(message);
            case "missingMethod": return new MissingMethodException(message);
            case "missingField": return new MissingFieldException(message);
            case "typeLoad": return new TypeLoadException(message);
            case "index": return new IndexOutOfRangeException(message);
            case "notSupported": case "unsupported": return new NotSupportedException(message);
            case "cancelled": return new OperationCanceledException(message);
            default: return new InvalidOperationException(message);
        }
    }
    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr module, string name);
}
