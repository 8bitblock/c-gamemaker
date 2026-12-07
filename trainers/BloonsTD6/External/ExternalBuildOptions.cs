namespace BloonsTD6.External;

internal sealed record ExternalBuildOptions(string Specification, string Worker, string Output, string? DataRoot = null, bool Publish = false, string? PreviousSpecification = null)
{
    internal const string Usage = "build --spec <verified-script-bundle.json> --worker <TrainerWorker.exe> --output <new folder> [--data-root <explicit Maker data folder>] [--publish] [--previous-spec <exact previous generated bundle>]\nAll paths must be absolute. Previous-spec repairs only unchanged generated source with the same identity and input contract. This command never attaches or runs controls.";
    internal static ExternalBuildOptions Parse(string[] arguments)
    {
        if (arguments.Length == 0 || arguments[0] != "build") throw new ArgumentException(Usage);
        var values = new Dictionary<string, string>(StringComparer.Ordinal); bool publish = false;
        for (int i = 1; i < arguments.Length; i++)
        {
            string key = arguments[i];
            if (key == "--publish") { if (publish) throw new ArgumentException("Duplicate --publish."); publish = true; continue; }
            if (key is not ("--spec" or "--worker" or "--output" or "--data-root" or "--previous-spec") || ++i >= arguments.Length ||
                arguments[i].StartsWith("--", StringComparison.Ordinal) || !values.TryAdd(key, arguments[i])) throw new ArgumentException("Unknown, duplicate, or incomplete option.\n" + Usage);
        }
        string? PathValue(string key, bool required)
        {
            if (!values.TryGetValue(key, out var value)) { if (!required) return null; throw new ArgumentException("Missing " + key + ".\n" + Usage); }
            if (!Path.IsPathFullyQualified(value)) throw new ArgumentException(key + " must be an absolute path.");
            return Path.GetFullPath(value);
        }
        return new(PathValue("--spec", true)!, PathValue("--worker", true)!, PathValue("--output", true)!, PathValue("--data-root", publish || values.ContainsKey("--previous-spec")), publish, PathValue("--previous-spec", false));
    }
}
