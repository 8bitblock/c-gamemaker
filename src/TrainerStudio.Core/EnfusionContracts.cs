using System.Text.Json.Serialization;

namespace TrainerStudio.Core;

/// <summary>The exact Arma Reforger builds with reviewed native player layouts.</summary>
public static class EnfusionNativeBuild
{
    public const string Module = "ArmaReforgerSteam.exe";
    public const string Sha256 = "1D221A990FA16C78FE02F685A7BA1330BE115CA93CD3B641E67E5D3F1B40D9C9";
    public const string Version = "1.8.0.13";
    public const string UpdatedSha256 = "E8774B0473D9C68BA99D1261CABAE7267661AEA51D8864D19AD8DF6D7319249E";
    public const string UpdatedVersion = "1.9.0.37";

    public static bool IsQualifiedSha256(string? sha256) =>
        string.Equals(sha256, Sha256, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(sha256, UpdatedSha256, StringComparison.OrdinalIgnoreCase);

    public static void Validate(string module, string sha256)
    {
        if (!string.Equals(module, Module, StringComparison.OrdinalIgnoreCase) || !IsQualifiedSha256(sha256))
            throw new NotSupportedException($"The Enfusion provider requires {Module} {Version} or {UpdatedVersion}. " +
                $"The selected module '{module}' with SHA-256 {sha256} requires separate qualification.");
    }
}

public enum EnfusionOperation { Describe, GetPlayer }

/// <summary>Logical requests only; no process address, native function or script source is accepted.</summary>
public sealed record EnfusionRequest(EnfusionOperation Operation, string ExpectedModule, string ExpectedSha256);

public sealed record EnfusionVector3([property: JsonRequired] double X, [property: JsonRequired] double Y, [property: JsonRequired] double Z);

/// <summary>One fresh controlled-player sample. No native object address or cross-request object handle is exposed.</summary>
public sealed record EnfusionPlayerSnapshot([property: JsonRequired] int PlayerId,
    [property: JsonRequired] string Name, [property: JsonRequired] EnfusionVector3 Origin);

public sealed record EnfusionResult
{
    public bool Ready { get; init; }
    public bool Confirmed { get; init; }
    public string Message { get; init; } = "";
    public EnfusionPlayerSnapshot? Player { get; init; }
}

public static class EnfusionValidation
{
    public const string AccessInstructions = "Start the qualified Arma Reforger build normally and enter a loaded world with a controlled character before attaching. The first helper call loads Trainer Studio's bundled native runtime; initial loading requires enabled writes. The helper exposes read-only controlled-player samples. No game SDK, Workbench plugin, mod loader or game-folder installation is required. Static checks and owned fixtures do not establish live-game acceptance.";
    public static bool IsMutation(EnfusionOperation operation) => false;
    public static void Validate(EnfusionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.Operation)) throw new ArgumentException("Unknown Enfusion operation.");
        EnfusionNativeBuild.Validate(request.ExpectedModule, request.ExpectedSha256);
    }
    public static void Validate(EnfusionPlayerSnapshot player)
    {
        ArgumentNullException.ThrowIfNull(player);
        if (player.Name is null || player.Name.Length > 4096 || player.Origin is null ||
            !double.IsFinite(player.Origin.X) || !double.IsFinite(player.Origin.Y) || !double.IsFinite(player.Origin.Z) ||
            !float.IsFinite((float)player.Origin.X) || !float.IsFinite((float)player.Origin.Y) || !float.IsFinite((float)player.Origin.Z))
            throw new InvalidDataException("The Enfusion runtime returned an invalid controlled-player sample.");
    }
}
