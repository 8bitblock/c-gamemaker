using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TrainerStudio.Core;

/// <summary>The exact helper members required by both saved sides of a control.</summary>
public sealed record RuntimeBindingDependency
{
    public string BindingId { get; set; } = "";
    public List<string> MemberIds { get; set; } = [];
}

public sealed record RuntimeRebindingManifest
{
    public string ScriptSha256 { get; set; } = "";
    public string DisableScriptSha256 { get; set; } = "";
    public string ParametersSha256 { get; set; } = "";
    public string BindingsSha256 { get; set; } = "";
    public string AssetsSha256 { get; set; } = "";
    public List<RuntimeBindingDependency> Bindings { get; set; } = [];
}

/// <summary>Integrity and eligibility checks; these do not claim unchanged gameplay semantics.</summary>
public static class RuntimeRebindingCompatibility
{
    public const int MaximumMembersPerBinding = 4096;
    public const int MaximumBindings = 32;

    public static RuntimeRebindingManifest Create(TrainerControl control, IEnumerable<RuntimeBindingDependency> bindings, ScriptAssetContext assets)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(assets);
        ScriptInputValidation.ValidateControl(control);
        if (control.Kind is not (ControlKind.Script or ControlKind.ScriptToggle)) throw new ArgumentException("Only saved scripts can declare runtime binding dependencies.");
        var snapshot = bindings.Select(binding => new RuntimeBindingDependency
        {
            BindingId = binding.BindingId,
            MemberIds = binding.MemberIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList()
        }).OrderBy(binding => binding.BindingId, StringComparer.Ordinal).ToList();
        var manifest = new RuntimeRebindingManifest
        {
            ScriptSha256 = Hash(control.Script),
            DisableScriptSha256 = control.Kind == ControlKind.ScriptToggle ? Hash(control.DisableScript) : "",
            ParametersSha256 = ParametersHash(control.Parameters), Bindings = snapshot,
            BindingsSha256 = BindingsHash(snapshot), AssetsSha256 = AssetsHash(assets)
        };
        Validate(manifest);
        return manifest;
    }

    public static void Validate(RuntimeRebindingManifest? manifest)
    {
        if (manifest is null) return;
        if (!IsHash(manifest.ScriptSha256) || manifest.DisableScriptSha256 is null ||
            manifest.DisableScriptSha256.Length != 0 && !IsHash(manifest.DisableScriptSha256) ||
            !IsHash(manifest.ParametersSha256) || !IsHash(manifest.BindingsSha256) || !IsHash(manifest.AssetsSha256) ||
            manifest.Bindings is null || manifest.Bindings.Count is < 1 or > MaximumBindings)
            throw new ArgumentException("The runtime rebinding manifest has invalid hashes or bindings.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var binding in manifest.Bindings)
            if (binding is null || !IsHash(binding.BindingId) || !ids.Add(binding.BindingId) || binding.MemberIds is null ||
                binding.MemberIds.Count is < 1 or > MaximumMembersPerBinding || binding.MemberIds.Any(id => !IsHash(id)) ||
                binding.MemberIds.Distinct(StringComparer.Ordinal).Count() != binding.MemberIds.Count)
                throw new ArgumentException("Runtime rebinding requires distinct catalogs and bounded member identities.");
    }

    public static bool CanRebind(TrainerControl? control)
    {
        if (control?.RuntimeRebinding is not { } manifest || control.Kind is not (ControlKind.Script or ControlKind.ScriptToggle)) return false;
        try { Validate(manifest); ScriptInputValidation.ValidateControl(control); }
        catch (ArgumentException) { return false; }
        return !string.IsNullOrWhiteSpace(control.Script) && control.Script.Length <= 1_000_000 &&
            (control.Kind == ControlKind.ScriptToggle
                ? !string.IsNullOrWhiteSpace(control.DisableScript) && control.DisableScript.Length <= 1_000_000 && Equal(manifest.DisableScriptSha256, Hash(control.DisableScript))
                : manifest.DisableScriptSha256.Length == 0) &&
            Equal(manifest.ScriptSha256, Hash(control.Script)) && Equal(manifest.ParametersSha256, ParametersHash(control.Parameters)) &&
            Equal(manifest.BindingsSha256, BindingsHash(manifest.Bindings));
    }

    public static bool CanRun(RuntimeRebindingManifest? manifest, string code, IReadOnlyList<TrainerParameter>? parameters, ScriptAssetContext? assets)
    {
        if (!CanPrepare(manifest, assets) || string.IsNullOrWhiteSpace(code) || code.Length > 1_000_000) return false;
        string source = Hash(code);
        return (Equal(source, manifest!.ScriptSha256) || Equal(source, manifest.DisableScriptSha256)) &&
            Equal(manifest.ParametersSha256, ParametersHash(parameters ?? []));
    }

    public static bool CanPrepare(RuntimeRebindingManifest? manifest, ScriptAssetContext? assets)
    {
        if (manifest is null || assets is null) return false;
        try { Validate(manifest); }
        catch (ArgumentException) { return false; }
        return Equal(manifest.BindingsSha256, BindingsHash(manifest.Bindings)) && Equal(manifest.AssetsSha256, AssetsHash(assets));
    }

    private static string AssetsHash(ScriptAssetContext assets) => Hash(JsonSerializer.Serialize(assets.Files
        .Where(file => file.IncludeInNextBuild && !file.BuilderOnly)
        .OrderBy(file => file.RelativePath, StringComparer.Ordinal)
        .Select(file => new { file.RelativePath, Sha256 = file.Sha256.ToUpperInvariant() }), JsonDefaults.Options));
    private static string ParametersHash(IReadOnlyList<TrainerParameter> parameters) => Hash(JsonSerializer.Serialize(parameters, JsonDefaults.Options));
    private static string BindingsHash(IReadOnlyList<RuntimeBindingDependency> bindings) => Hash(JsonSerializer.Serialize(bindings, JsonDefaults.Options));
    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static bool Equal(string first, string second) => first.Equals(second, StringComparison.OrdinalIgnoreCase);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
