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
public enum RuntimeMemberOperation { Describe, ReadField, WriteField, InvokeMethod, BrowseCollection, ReleaseHandles, ResolveObject, WriteCollectionItem, SetAfterMethod, ClearAfterMethod, RefreshAfterMethods, ClearAfterMethods, ValidateBindings }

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
    public const int MaximumMembers = 250000;
    public const int MaximumArguments = 16;
    public const int MaximumPage = 64;
    public const int MaximumPath = 12;
    public const string BarotraumaAssemblySha256 = "BF61BB1B1E0C4B225924AC4CBF023091457ACFB2802E1C32B9E022B5C023A756";
    public const string Barotrauma135AssemblySha256 = "4E6F3B7CCD5F81E12397E1BD489F9E14278E48C6ACA3FD5E4EC481A265D65DD5";
    // The first build the .NET Framework provider was verified against (Terraria 1.4.5.8). Later
    // builds are accepted by structure: the catalog's module hashes pin each refreshed build instead.
    public const string TerrariaAssemblySha256 = "960A03BFF6050CF7BE16DFC1A7B19E10FC2C4F8F835A6A3B135A50DD9E6BA2F3";
    public static bool IsSupportedBarotraumaAssembly(string? hash) => string.Equals(hash, BarotraumaAssemblySha256, StringComparison.OrdinalIgnoreCase) || string.Equals(hash, Barotrauma135AssemblySha256, StringComparison.OrdinalIgnoreCase);

    public static string MemberId(RuntimeMemberDescriptor member) => Hash(string.Join("\n", new[]
    {
        member.Module, member.DeclaringType, member.Name, member.Kind.ToString(), member.IsStatic.ToString(),
        member.IsReadOnly.ToString(), member.ValueType, string.Join("\n", member.ParameterTypes), member.MetadataToken.ToString(CultureInfo.InvariantCulture)
    }));

    public static string BindingId(RuntimeBindingCatalog catalog) => Hash(catalog.Protocol.ToString(CultureInfo.InvariantCulture) + "\n" + catalog.Runtime + "\n" +
        string.Join("\n", catalog.Modules.OrderBy(item => item.RelativePath, StringComparer.Ordinal).Select(item => item.RelativePath + "|" + item.Sha256.ToUpperInvariant())) + "\n" +
        string.Join("\n", catalog.Members.OrderBy(item => item.Id, StringComparer.Ordinal).Select(MemberId)));

    public static void Validate(RuntimeBindingCatalog catalog)
    {
        if (catalog is null || catalog.Protocol != 1 || !Enum.IsDefined(typeof(HelperRuntimeKind), catalog.Runtime) || catalog.Modules is null || catalog.Modules.Count is < 1 or > 128 ||
            catalog.Members is null || catalog.Members.Count > MaximumMembers || !IsHash(catalog.BindingId)) throw new ArgumentException("The helper runtime catalog is invalid or unsupported.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var module in catalog.Modules)
            if (module is null || !RelativePath(module.RelativePath) || !IsHash(module.Sha256) || !paths.Add(module.RelativePath)) throw new ArgumentException("Runtime modules require distinct relative paths and SHA-256 hashes.");
        var members = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in catalog.Members)
            if (!SupportsSignature(member) || !members.Add(member.Id) || member.Id != MemberId(member))
                throw new ArgumentException("The helper runtime catalog contains an invalid or duplicate member signature.");
        if (!string.Equals(catalog.BindingId, BindingId(catalog), StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("The helper runtime catalog hash does not match its contents.");
        if (catalog.Runtime == HelperRuntimeKind.Barotrauma && !catalog.Modules.Any(module => module.RelativePath.Equals("Barotrauma.dll", StringComparison.OrdinalIgnoreCase) &&
            IsSupportedBarotraumaAssembly(module.Sha256))) throw new ArgumentException("The Barotrauma provider requires an exactly verified 1.13.4.0 or 1.13.5.0 assembly.");
        // Each module hash is still verified against the game folder before use, so a catalog
        // generated or refreshed for a later Terraria build binds only to that exact build.
        if (catalog.Runtime == HelperRuntimeKind.ClrFramework && !catalog.Modules.Any(module => module.RelativePath.Equals("Terraria.exe", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("The .NET Framework provider requires a catalog generated from Terraria.exe.");
    }

    public static bool SupportsSignature(RuntimeMemberDescriptor member) =>
        member is not null && Text(member.Module, 256) && member.Module.IndexOfAny(new[] { '/', '\\', ':' }) < 0 &&
        Text(member.DeclaringType, 2048) && Text(member.Name, 512) && Text(member.ValueType, 4096) &&
        Enum.IsDefined(typeof(RuntimeMemberKind), member.Kind) && member.ParameterTypes is not null &&
        member.ParameterTypes.Count <= MaximumArguments && member.ParameterTypes.All(type => Text(type, 4096)) &&
        (member.Kind != RuntimeMemberKind.Field || member.ParameterTypes.Count == 0);

    public static void Validate(RuntimeMemberRequest request)
    {
        if (request is null || !IsHash(request.BindingId) || !Enum.IsDefined(typeof(RuntimeMemberOperation), request.Operation) || request.MemberId is null ||
            request.Arguments is null || request.Arguments.Count > MaximumArguments || request.Offset < 0 || request.Offset > 1000000 || request.Count is < 1 or > MaximumPage)
            throw new ArgumentException("Invalid helper runtime request.");
        if (request.Operation is RuntimeMemberOperation.ReadField or RuntimeMemberOperation.WriteField or RuntimeMemberOperation.InvokeMethod or RuntimeMemberOperation.SetAfterMethod or RuntimeMemberOperation.ClearAfterMethod && !IsHash(request.MemberId))
            throw new ArgumentException("Choose an exact catalog member.");
        bool persistent = request.Operation is RuntimeMemberOperation.SetAfterMethod or RuntimeMemberOperation.ClearAfterMethod;
        if (request.HookMemberId is null || (persistent ? !IsHash(request.HookMemberId) : request.HookMemberId.Length != 0))
            throw new ArgumentException("Persistent field rules require an exact catalogued method.");
        if (request.Target is { } target)
        {
            if (target.Handle is null || target.Handle.Length > 96 || target.Path is null || target.Path.Count > MaximumPath)
                throw new ArgumentException("Use a runtime handle and a bounded field path.");
            foreach (var step in target.Path)
            {
                if (step is null || step.MemberId is null || step.IndexMemberId is null || step.KeyMemberId is null || step.Index is < 0 ||
                    (step.MemberId.Length == 0 ? 0 : 1) + (step.Index is null ? 0 : 1) + (step.IndexMemberId.Length == 0 ? 0 : 1) + (step.KeyMemberId.Length == 0 ? 0 : 1) != 1 ||
                    step.MemberId.Length != 0 && !IsHash(step.MemberId) || step.IndexMemberId.Length != 0 && !IsHash(step.IndexMemberId) ||
                    step.KeyMemberId.Length != 0 && (!IsHash(step.KeyMemberId) || step.KeyValue is null) || step.KeyMemberId.Length == 0 && step.KeyValue is not null)
                    throw new ArgumentException("Choose exactly one field, slot, dynamic index, or key selector per path step.");
                if (step.KeyValue is { } key) Validate(key);
            }
        }
        foreach (var value in request.Arguments) Validate(value);
        if (persistent && (request.Target is null || request.Target.Handle.Length != 0 || request.Target.Path.Count == 0 ||
            request.Target.Path.Any(step => step.KeyValue is { } key && key.Handle.Length != 0) ||
            request.Arguments.Count != (request.Operation == RuntimeMemberOperation.SetAfterMethod ? 1 : 0)))
            throw new ArgumentException("Persistent field rules need a stable field path and the expected value count.");
        if (request.Operation is RuntimeMemberOperation.RefreshAfterMethods or RuntimeMemberOperation.ClearAfterMethods &&
            (request.MemberId.Length != 0 || request.HookMemberId.Length != 0 || request.Target is not null ||
             request.Arguments.Count != (request.Operation == RuntimeMemberOperation.RefreshAfterMethods ? 1 : 0)))
            throw new ArgumentException("Persistent-rule lifetime requests only accept their expected arguments.");
        if (request.Operation == RuntimeMemberOperation.ValidateBindings &&
            (request.MemberId.Length != 0 || request.HookMemberId.Length != 0 || request.Target is not null || request.Arguments.Count != 0))
            throw new ArgumentException("Binding validation only accepts a catalog identity.");
    }

    public static void Validate(RuntimeValue value)
    {
        if (value is null || value.TypeName is null || value.TypeName.Length > 4096 || value.Text is null || value.Text.Length > 4096 || value.Handle is null || value.Handle.Length > 96 ||
            value.Components is null || value.Components.Count > 4 || value.Components.Any(item => !Text(item.Key, 32) || item.Value is null || item.Value.Length > 100) ||
            (value.IsNull ? value.Text.Length != 0 || value.Handle.Length != 0 || value.Components.Count != 0 : value.Handle.Length != 0 && (value.Text.Length != 0 || value.Components.Count != 0)))
            throw new ArgumentException("Invalid runtime argument or result value.");
    }

    public static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    public static bool RelativePath(string? path) => Text(path, 240) && !path!.Contains(":") && !path.Contains("\\") && path.Split('/').All(part => part.Length > 0 && part != "." && part != ".." && part.IndexOfAny(new[] { '*', '?', '"', '<', '>', '|' }) < 0);
    private static bool Text(string? value, int maximum) => !string.IsNullOrWhiteSpace(value) && value!.Length <= maximum && !value.Any(char.IsControl);
    private static string Hash(string value)
    {
        using (var hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "");
    }
}
