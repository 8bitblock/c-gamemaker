namespace TrainerStudio.Core;

public enum ApexOperation { Describe, SetHealth, RestoreHealth }

/// <summary>A logical local-player request. No process address or caller-selected function is accepted.</summary>
public sealed record ApexRequest(ApexOperation Operation, string ExpectedModule, string ExpectedSha256, short? Health = null);

public sealed record ApexResult
{
    public bool Ready { get; init; }
    public bool Confirmed { get; init; }
    public string Message { get; init; } = "";
    public ApexNativePlayerSnapshot? Player { get; init; }
}

public static class ApexValidation
{
    public const string AccessInstructions = "Enter a reserve in the supported theHunter build and attach Trainer Studio. Reads use the memory broker. HealTo and RestoreHealth load Trainer Studio's bundled native runtime and heal a living local player during its engine update. Writes must be enabled. Damage, death, revival and maximum-health changes are excluded. No game SDK, mod loader or game-folder installation is needed. Static qualification and owned fixtures are complete; live-game acceptance is pending.";

    public static bool IsMutation(ApexOperation operation) => operation is ApexOperation.SetHealth or ApexOperation.RestoreHealth;

    public static void Validate(ApexRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.Operation)) throw new ArgumentException("Unknown Apex operation.");
        if (request.ExpectedModule != ApexNativeBuild.Module || request.ExpectedSha256 is not { Length: 64 } || !request.ExpectedSha256.All(Uri.IsHexDigit))
            throw new ArgumentException("The theHunter helper requires its exact executable name and SHA-256 build identity.");
        if (request.Operation == ApexOperation.SetHealth && request.Health is not > 0)
            throw new ArgumentOutOfRangeException(nameof(request.Health), "HealTo requires positive health; damage, death and revival are unsupported.");
        if (request.Operation != ApexOperation.SetHealth && request.Health is not null)
            throw new ArgumentException("Only HealTo accepts a requested health value.");
    }
}
