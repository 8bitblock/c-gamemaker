using System.Globalization;

namespace BloonsTD6.Loader;

internal sealed record LoaderOptions(int ProcessId, long StartTimeUtcTicks, string ExpectedBuild, string DllPath, string DllSha256)
{
    internal const string AdapterFileName = "TrainerStudio.BloonsTD6.Adapter.dll";
    internal const string TargetFileName = "BloonsTD6.exe";
    internal const string Usage = "load --pid <id> --start-ticks <UTC ticks> --expected-build <SHA-256> --dll <absolute TrainerStudio.BloonsTD6.Adapter.dll path> --dll-sha256 <SHA-256>\n" +
        "Loads only the named adapter into the exact BloonsTD6.exe process after identity and file checks. Module load does not establish adapter readiness. No automatic retry or unload is performed.";

    internal static LoaderOptions Parse(string[] args)
    {
        if (args.Length == 0 || args[0] != "load") throw new ArgumentException(Usage);
        var allowed = new HashSet<string>(["--pid", "--start-ticks", "--expected-build", "--dll", "--dll-sha256"], StringComparer.Ordinal);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 1; i < args.Length; i++)
        {
            string key = args[i];
            if (!allowed.Contains(key) || ++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal) || !values.TryAdd(key, args[i]))
                throw new ArgumentException("Unknown, duplicate, empty, or incomplete option.\n" + Usage);
        }
        string Required(string key) => values.TryGetValue(key, out var value) ? value : throw new ArgumentException("Missing " + key + ".\n" + Usage);
        if (!int.TryParse(Required("--pid"), NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0)
            throw new ArgumentException("--pid must be a positive process ID.");
        if (!long.TryParse(Required("--start-ticks"), NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) || ticks <= 0 || ticks > DateTime.MaxValue.Ticks)
            throw new ArgumentException("--start-ticks must be a positive UTC DateTime tick count.");
        return new(pid, ticks, Hash(Required("--expected-build"), "--expected-build"), Dll(Required("--dll")), Hash(Required("--dll-sha256"), "--dll-sha256"));
    }

    private static string Hash(string value, string option) => value.Length == 64 && value.All(Uri.IsHexDigit)
        ? value.ToUpperInvariant() : throw new ArgumentException(option + " must contain exactly 64 hexadecimal digits.");

    private static string Dll(string value)
    {
        if (value.Length > 32700 || value.Any(char.IsControl) || !Path.IsPathFullyQualified(value) ||
            value.StartsWith(@"\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal))
            throw new ArgumentException("--dll must be an absolute local filesystem path, without control characters or a device/UNC prefix.");
        string full = Path.GetFullPath(value);
        if (!Path.GetFileName(full).Equals(AdapterFileName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only " + AdapterFileName + " can be loaded by this utility.");
        return full;
    }
}
