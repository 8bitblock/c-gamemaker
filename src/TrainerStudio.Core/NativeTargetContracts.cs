namespace TrainerStudio.Core;

/// <summary>Binds a generated native helper to the exact executable in the current script session.</summary>
public sealed record NativeTargetRequest(string ExpectedModule, string ExpectedSha256)
{
    /// <summary>The generated target's pointer width. Existing engine providers remain x64 by default.</summary>
    public int ExpectedPointerSize { get; init; } = 8;
}

public sealed record NativeTargetInfo(ulong BaseAddress, uint ImageSize, Guid SessionId, int ProcessId, int PointerSize);

public static class NativeTargetValidation
{
    public static void Validate(NativeTargetRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ExpectedModule) || request.ExpectedModule.Length > 255 ||
            request.ExpectedModule.IndexOfAny(['/', '\\', ':']) >= 0 || request.ExpectedModule.Any(char.IsControl) ||
            !request.ExpectedModule.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A native helper must identify the attached executable by its filename.");
        if (request.ExpectedSha256 is null || request.ExpectedSha256.Length != 64 || !request.ExpectedSha256.All(Uri.IsHexDigit))
            throw new ArgumentException("A native helper requires the executable's complete SHA-256 fingerprint.");
        if (request.ExpectedPointerSize is not (4 or 8))
            throw new ArgumentException("A native helper requires an x86 or x64 target pointer size (4 or 8 bytes).");
    }
}
