using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace TrainerStudio.Core;

// These DTOs are also compiled into the game-side runtime. They deliberately have
// no dependency on Maker's runtime assembly or a particular game/Unity version.
public enum HelperRuntimeKind { UnityMono, UnityIl2Cpp, Barotrauma, ClrFramework }
public enum RuntimeMemberKind { Field, Method }
public enum RuntimeMemberOperation { Describe, ReadField, WriteField, InvokeMethod, BrowseCollection, ReleaseHandles, ResolveObject, WriteCollectionItem, SetAfterMethod, ClearAfterMethod, RefreshAfterMethods, ClearAfterMethods }

public sealed class RuntimeModuleIdentity
{
    public string RelativePath { get; set; } = "";
    public string Sha256 { get; set; } = "";
}

public sealed class RuntimeMemberDescriptor
{
    public string Id { get; set; } = "";
    public string Module { get; set; } = "";
    public string DeclaringType { get; set; } = "";
    public string Name { get; set; } = "";
    public RuntimeMemberKind Kind { get; set; }
    public bool IsStatic { get; set; }
    public bool IsReadOnly { get; set; }
    public string ValueType { get; set; } = "";
    public List<string> ParameterTypes { get; set; } = new List<string>();
    public int MetadataToken { get; set; }
}

public sealed class RuntimeBindingCatalog
{
    public int Protocol { get; set; } = 1;
    public string BindingId { get; set; } = "";
    public HelperRuntimeKind Runtime { get; set; }
    public List<RuntimeModuleIdentity> Modules { get; set; } = new List<RuntimeModuleIdentity>();
    public List<RuntimeMemberDescriptor> Members { get; set; } = new List<RuntimeMemberDescriptor>();
}

public sealed class RuntimePathStep
{
    public string MemberId { get; set; } = "";
    public int? Index { get; set; }
    public string IndexMemberId { get; set; } = "";
    public string KeyMemberId { get; set; } = "";
    public RuntimeValue? KeyValue { get; set; }
}

public sealed class RuntimeTarget
{
    // Handles are opaque, leased to a script run, and never contain addresses.
    public string Handle { get; set; } = "";
    public List<RuntimePathStep> Path { get; set; } = new List<RuntimePathStep>();
}

public sealed class RuntimeValue
{
    public string TypeName { get; set; } = "";
    public string Text { get; set; } = "";
    public string Handle { get; set; } = "";
    public bool IsNull { get; set; }
    public Dictionary<string, string> Components { get; set; } = new Dictionary<string, string>();

    public static RuntimeValue From<T>(T value) => new RuntimeValue
    {
        TypeName = typeof(T).FullName ?? typeof(T).Name,
        IsNull = value is null,
        Text = value is null ? "" : value is bool flag ? (flag ? "true" : "false") :
            Convert.ToString(typeof(T).IsEnum ? Convert.ChangeType(value, Enum.GetUnderlyingType(typeof(T)), CultureInfo.InvariantCulture) : value, CultureInfo.InvariantCulture) ?? ""
    };

    public T Get<T>()
    {
        if (IsNull) return default!;
        if (Handle.Length != 0 || Components.Count != 0) throw new InvalidOperationException("Use the generated object or value-struct wrapper for this result.");
        if (typeof(T).IsEnum) return (T)Enum.ToObject(typeof(T), Convert.ChangeType(Text, Enum.GetUnderlyingType(typeof(T)), CultureInfo.InvariantCulture));
        return (T)Convert.ChangeType(Text, typeof(T), CultureInfo.InvariantCulture);
    }
}

public sealed class RuntimeMemberRequest
{
    public string BindingId { get; set; } = "";
    public RuntimeMemberOperation Operation { get; set; }
    public string MemberId { get; set; } = "";
    public string HookMemberId { get; set; } = "";
    public RuntimeTarget? Target { get; set; }
    public List<RuntimeValue> Arguments { get; set; } = new List<RuntimeValue>();
    public int Offset { get; set; }
    public int Count { get; set; } = 64;
}

public sealed class RuntimeMemberResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public RuntimeValue? Value { get; set; }
    public List<RuntimeValue> Items { get; set; } = new List<RuntimeValue>();
    public int Total { get; set; }
    public bool HasMore { get; set; }
    public string RuntimeSession { get; set; } = "";
}

public sealed class HelperRuntimeWireRequest
{
    public int Protocol { get; set; } = 1;
    public Guid RequestId { get; set; }
    public Guid LeaseId { get; set; }
    public int ProcessId { get; set; }
    public long ProcessStartTimeUtcTicks { get; set; }
    public long DeadlineUtcTicks { get; set; }
    public RuntimeMemberRequest Request { get; set; } = new RuntimeMemberRequest();
}

public sealed class HelperRuntimeWireResponse
{
    public int Protocol { get; set; } = 1;
    public Guid RequestId { get; set; }
    public Guid LeaseId { get; set; }
    public int ProcessId { get; set; }
    public long ProcessStartTimeUtcTicks { get; set; }
    public RuntimeMemberResult Result { get; set; } = new RuntimeMemberResult();
}

public static class HelperRuntimeValidation
{
    public const int MaximumMembers = 250000, MaximumArguments = 16, MaximumPage = 64, MaximumPath = 12;
    public const string BarotraumaAssemblySha256 = "BF61BB1B1E0C4B225924AC4CBF023091457ACFB2802E1C32B9E022B5C023A756";
    public const string Barotrauma135AssemblySha256 = "4E6F3B7CCD5F81E12397E1BD489F9E14278E48C6ACA3FD5E4EC481A265D65DD5";
    public const string TerrariaAssemblySha256 = "960A03BFF6050CF7BE16DFC1A7B19E10FC2C4F8F835A6A3B135A50DD9E6BA2F3";
    private static Newtonsoft.Json.Linq.JToken Native(string operation, object? value) => TrainerStudio.HelperRuntime.NativeTarget.Call(new Newtonsoft.Json.Linq.JObject { ["op"] = "contract." + operation, ["value"] = TrainerStudio.HelperRuntime.NativeTarget.Token(value) });
    public static bool IsSupportedBarotraumaAssembly(string? hash) => (bool)Native("barotrauma", hash);
    public static string MemberId(RuntimeMemberDescriptor member) => (string)Native("memberId", member)!;
    public static string BindingId(RuntimeBindingCatalog catalog) => (string)Native("bindingId", catalog)!;
    public static void Validate(RuntimeBindingCatalog catalog) => Native("catalog", catalog);
    public static bool SupportsSignature(RuntimeMemberDescriptor member) => (bool)Native("signature", member);
    public static void Validate(RuntimeMemberRequest request) => Native("request", request);
    public static void Validate(RuntimeValue value) => Native("value", value);
    public static bool IsHash(string? value) => (bool)Native("hash", value);
    public static bool RelativePath(string? value) => (bool)Native("relative", value);
}
