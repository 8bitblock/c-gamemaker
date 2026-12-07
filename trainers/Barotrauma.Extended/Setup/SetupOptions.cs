namespace Barotrauma.Extended.Setup;

internal sealed record SetupOptions(string Game, string Helper, string Worker, string Output, string? Root, bool Apply, bool Separate = false)
{
    internal static SetupOptions Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        bool apply = false, separate = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--apply") { if (apply) throw new ArgumentException("Duplicate --apply."); apply = true; continue; }
            if (args[i] == "--separate") { if (separate) throw new ArgumentException("Duplicate --separate."); separate = true; continue; }
            if (args[i] is not ("--game" or "--helper" or "--worker" or "--output" or "--root") || i + 1 == args.Length || args[i + 1].StartsWith("--"))
                throw new ArgumentException("Use --game <absolute Barotrauma.exe> --helper <deployed helper folder> --worker <TrainerWorker.exe> [--output <artifact directory>] [--root <data directory>] [--separate] [--apply].");
            string key = args[i++]; if (!values.TryAdd(key, args[i])) throw new ArgumentException("Duplicate option: " + key);
        }
        foreach (string required in new[] { "--game", "--helper", "--worker" })
            if (!values.ContainsKey(required)) throw new ArgumentException("Missing " + required + ".");
        foreach (var pair in values)
            if (!Path.IsPathFullyQualified(pair.Value)) throw new ArgumentException(pair.Key + " must be an absolute path.");
        if (!Path.GetFileName(values["--game"]).Equals("Barotrauma.exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose Barotrauma.exe.");
        return new(Path.GetFullPath(values["--game"]), Path.GetFullPath(values["--helper"]), Path.GetFullPath(values["--worker"]),
            values.TryGetValue("--output", out string? output) ? Path.GetFullPath(output) :
                Path.GetFullPath(Path.Combine("artifacts", "barotrauma-extended-setup-" + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffZ") + "-" + Guid.NewGuid().ToString("N")[..6])),
            values.TryGetValue("--root", out string? root) ? Path.GetFullPath(root) : null, apply, separate);
    }
}
