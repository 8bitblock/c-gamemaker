using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace TrainerStudio.Core;

/// <summary>
/// Identifies the game the .NET Framework provider is written for by structure rather than by one
/// build's hash, so a Terraria update does not by itself disable it. Each helper catalog still pins
/// the exact module hashes it was generated or refreshed for.
/// </summary>
public static class TerrariaExecutable
{
    public const string FileName = "Terraria.exe";

    /// <summary>True for a 32-bit-only, IL-only .NET Framework 4 assembly named Terraria, saved as Terraria.exe.</summary>
    public static bool IsSupported(string executablePath) => Problem(executablePath) is null;

    public static void Verify(string executablePath)
    {
        if (Problem(executablePath) is { } problem)
            throw new InvalidOperationException("The CLR runtime provider supports the 32-bit .NET Framework Terraria executable. " + problem);
    }

    private static string? Problem(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !Path.GetFileName(executablePath).Equals(FileName, StringComparison.OrdinalIgnoreCase))
            return "Choose the game's own Terraria.exe.";
        try
        {
            using var stream = new FileStream(executablePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var pe = new PEReader(stream);
            var headers = pe.PEHeaders;
            if (headers.CoffHeader.Machine != Machine.I386 || headers.PEHeader?.Magic != PEMagic.PE32 || headers.CorHeader is not { } cor)
                return "This Terraria.exe is not a 32-bit managed executable.";
            if ((cor.Flags & CorFlags.ILOnly) == 0 || (cor.Flags & CorFlags.Requires32Bit) == 0)
                return "This Terraria.exe is not a 32-bit-only IL assembly.";
            var metadata = pe.GetMetadataReader();
            if (!metadata.MetadataVersion.StartsWith("v4.", StringComparison.Ordinal))
                return "This Terraria.exe does not target .NET Framework 4.";
            if (!metadata.IsAssembly || metadata.GetString(metadata.GetAssemblyDefinition().Name) != "Terraria")
                return "This executable's assembly is not Terraria.";
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        { return "Its file could not be read as a .NET assembly: " + error.Message; }
    }
}
