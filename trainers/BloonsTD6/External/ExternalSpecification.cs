using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace BloonsTD6.External;

internal sealed record ExternalModule(string Module, string Sha256);
internal sealed record ExternalScriptBundle
{
    public string Inspect { get; init; } = "";
    public string AddCash { get; init; } = "";
    public string SetCash { get; init; } = "";
    public string SetLives { get; init; } = "";
    public string TopUpCash { get; init; } = "";
    public string SpendCash { get; init; } = "";
    public string ScaleCash { get; init; } = "";
    public string CapCash { get; init; } = "";
    public string HealLives { get; init; } = "";
    public string LoseLives { get; init; } = "";
    public string RestoreLives { get; init; } = "";
    public string PercentLives { get; init; } = "";
    public string Rescue { get; init; } = "";
    public string GlassCannon { get; init; } = "";
    public string BuyLives { get; init; } = "";
    public string SellLives { get; init; } = "";
}

internal sealed record ExternalTrainerSpecification
{
    public string ExecutablePath { get; init; } = "";
    public string Name { get; init; } = "Bloons TD6 external cash and lives";
    public string IdentityKey { get; init; } = "cash-lives-v1";
    public string ExpectedSha256 { get; init; } = "";
    public List<ExternalModule> Modules { get; init; } = [];
    public ExternalScriptBundle Scripts { get; init; } = new();
    public int TimeoutSeconds { get; init; } = 15;
}

internal static class ExternalControlFactory
{
    internal static GameProfile Create(ExternalTrainerSpecification specification)
    {
        ValidateSpecification(specification);
        string executable = Path.GetFullPath(specification.ExecutablePath);
        var profile = new GameProfile
        {
            Id = Identity("profile/" + executable.ToUpperInvariant() + "/" + specification.IdentityKey),
            DisplayName = specification.Name, ExecutablePath = executable, LaunchExecutablePath = executable,
            WorkingDirectory = Path.GetDirectoryName(executable)!, ExpectedSha256 = specification.ExpectedSha256.ToUpperInvariant()
        };
        Add("inspect", "Inspect match cash and lives", specification.Scripts.Inspect, []);
        Add("add-cash", "Add match cash", specification.Scripts.AddCash, [Number("amount", "Whole cash units to add", "100", "0", "100000")]);
        Add("set-cash", "Set match cash", specification.Scripts.SetCash, [Number("cash", "Match cash", "1000", "0", "1000000")]);
        Add("set-lives", "Set match lives", specification.Scripts.SetLives, [Number("lives", "Match lives (within current maximum)", "100", "1", "10000")]);
        Add("top-up-cash", "Top up cash to a minimum", specification.Scripts.TopUpCash, [Number("cash", "Minimum cash reserve", "5000", "0", "1000000")]);
        Add("spend-cash", "Spend cash — custom challenge cost", specification.Scripts.SpendCash, [Number("amount", "Cash to spend (must be affordable)", "500", "0", "1000000")]);
        Add("scale-cash", "Scale current cash by a percentage", specification.Scripts.ScaleCash, [Number("percent", "Percent of current cash (rounded down)", "200", "0", "500")]);
        Add("cap-cash", "Cap cash for a budget challenge", specification.Scripts.CapCash, [Number("cash", "Maximum cash reserve", "1000", "0", "1000000")]);
        Add("heal-lives", "Heal lives up to the current maximum", specification.Scripts.HealLives, [Number("amount", "Lives to restore", "25", "1", "10000")]);
        Add("lose-lives", "Lose lives — keep at least one", specification.Scripts.LoseLives, [Number("amount", "Lives to remove", "25", "1", "10000")]);
        Add("restore-lives", "Full recovery — restore maximum lives", specification.Scripts.RestoreLives, []);
        Add("percent-lives", "Set lives to a percent of maximum", specification.Scripts.PercentLives, [Number("percent", "Percent of maximum lives", "50", "1", "100")]);
        Add("rescue", "Emergency rescue — only below the threshold", specification.Scripts.Rescue,
            [Number("threshold", "Rescue when lives are at or below", "25", "1", "10000"), Number("cash", "Minimum cash after rescue", "5000", "0", "1000000")]);
        Add("glass-cannon", "Glass cannon — one life and a cash budget", specification.Scripts.GlassCannon, [Number("cash", "Starting cash budget", "10000", "0", "1000000")]);
        Add("buy-lives", "Buy lives with match cash", specification.Scripts.BuyLives,
            [Number("amount", "Lives to buy (limited by missing lives)", "10", "1", "10000"), Number("price", "Cash price per life", "100", "1", "10000")]);
        Add("sell-lives", "Trade spare lives for match cash", specification.Scripts.SellLives,
            [Number("amount", "Lives to trade (keeps at least one)", "10", "1", "10000"), Number("price", "Cash received per life", "100", "1", "10000")]);
        ProfileStore.Validate(new() { SchemaVersion = 2, Profiles = [profile] });
        return profile;

        void Add(string key, string name, string source, List<TrainerParameter> parameters)
        {
            if (string.IsNullOrWhiteSpace(source)) return;
            ValidateSource(source);
            profile.Controls.Add(new()
            {
                Id = Identity(profile.Id.ToString("N") + "/" + key), Name = name, Kind = ControlKind.Script,
                Script = source, DisableScript = "", Parameters = parameters, TimeoutSeconds = specification.TimeoutSeconds,
                UpdateCompatibility = null, ActionDefinition = null
            });
        }
    }

    private static TrainerParameter Number(string key, string label, string value, string minimum, string maximum) => new()
    {
        Key = key, Label = label, Kind = TrainerParameterKind.Number, ValueKind = ValueKind.Int32,
        DefaultValue = value, Minimum = minimum, Maximum = maximum, Step = "1", UseSlider = false
    };

    internal static void ValidateSpecification(ExternalTrainerSpecification specification)
    {
        if (string.IsNullOrWhiteSpace(specification.Name) || specification.Name.Length > 100 || specification.Name.Any(char.IsControl) ||
            !Path.IsPathFullyQualified(specification.ExecutablePath) || !File.Exists(specification.ExecutablePath))
            throw new ArgumentException("Supply a trainer name and the existing absolute game executable path.");
        if (string.IsNullOrWhiteSpace(specification.IdentityKey) || specification.IdentityKey.Length > 64 ||
            specification.IdentityKey.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
            throw new ArgumentException("IdentityKey needs 1–64 letters, digits, hyphens, or underscores.");
        if (!HashValid(specification.ExpectedSha256) || specification.Modules is null || specification.Modules.Count != 2 ||
            specification.Modules.Any(module => module is null || !HashValid(module.Sha256)) ||
            !specification.Modules.Select(module => module.Module).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(["GameAssembly.dll", "UnityPlayer.dll"]))
            throw new ArgumentException("Supply the exact accepted build fingerprint and SHA-256 hashes for GameAssembly.dll and UnityPlayer.dll.");
        if (specification.TimeoutSeconds is < 1 or > 300 || specification.Scripts is null || string.IsNullOrWhiteSpace(specification.Scripts.Inspect))
            throw new ArgumentException("Supply an actual inspection script and a 1–300 second timeout.");
    }

    private static void ValidateSource(string source)
    {
        if (source.Length > 250_000) throw new ArgumentException("An external control source exceeds 250,000 characters.");
        var syntax = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(kind: Microsoft.CodeAnalysis.SourceCodeKind.Script));
        if (syntax.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().Any(call => call.Expression switch
            {
                MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText == "CallGameAction",
                IdentifierNameSyntax identifier => identifier.Identifier.ValueText == "CallGameAction",
                _ => false
            })) throw new ArgumentException("External control scripts must not call a live adapter.");
    }

    internal static bool HashValid(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    internal static Guid Identity(string value) => new(SHA256.HashData(Encoding.UTF8.GetBytes("TrainerStudio.BloonsTD6.External/" + value)).AsSpan(0, 16));
    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static T Copy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, JsonDefaults.Options), JsonDefaults.Options)!;
}
