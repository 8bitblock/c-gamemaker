using System.Globalization;

namespace BloonsTD6.Builder;

internal sealed record BuilderOptions(string Command, string Output, string? Spec = null, string? Worker = null,
    string? DataRoot = null, bool Publish = false, string? Host = null, Guid? ProfileId = null,
    int? ProcessId = null, long? StartTime = null, Guid? ControlId = null, string? Inputs = null)
{
    internal const string Usage = "build --spec <verified-specification.json> --worker <TrainerWorker.exe> --output <new folder> [--data-root <explicit Maker data folder>] [--publish]\n" +
        "verify --data-root <Maker data folder> --host <LauncherHost.exe> --profile-id <guid> --pid <id> --start-time <UTC ticks> --output <new folder>\n" +
        "activate --data-root <Maker data folder> --host <LauncherHost.exe> --profile-id <guid> --control-id <guid> --pid <id> --start-time <UTC ticks> [--inputs <values.json>] --output <new folder>\nAll paths must be absolute. Build never attaches or runs controls. Verify only executes an unchanged generated raw-memory inspection control. Adapter inspection requires explicit activate with its control ID; every declared input requires an explicit value.";

    internal static BuilderOptions Parse(string[] args)
    {
        if (args.Length == 0 || args[0] is not ("build" or "verify" or "activate")) throw new ArgumentException(Usage);
        string command = args[0]; var values = new Dictionary<string, string>(StringComparer.Ordinal); bool publish = false;
        var allowed = command == "build" ? new[] { "--spec", "--worker", "--output", "--data-root" } :
            new[] { "--host", "--profile-id", "--pid", "--start-time", "--output", "--data-root", "--control-id", "--inputs" };
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--publish" && command == "build") { if (publish) throw new ArgumentException("Duplicate --publish."); publish = true; continue; }
            string key = args[i];
            if (!allowed.Contains(key) || ++i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal) || !values.TryAdd(key, args[i]))
                throw new ArgumentException("Unknown, duplicate, or incomplete option.\n" + Usage);
        }
        string Required(string key) => values.TryGetValue(key, out var value) ? value : throw new ArgumentException("Missing " + key + ".\n" + Usage);
        string? PathValue(string key, bool required = false)
        {
            string? value = required ? Required(key) : values.GetValueOrDefault(key);
            if (value is null) return null;
            if (!Path.IsPathFullyQualified(value)) throw new ArgumentException(key + " must be an absolute path.");
            return Path.GetFullPath(value);
        }
        Guid Identity(string key) => Guid.TryParse(Required(key), out var id) && id != Guid.Empty ? id : throw new ArgumentException(key + " needs a nonempty GUID.");
        if (command == "build")
        {
            string? root = PathValue("--data-root", publish);
            return new(command, PathValue("--output", true)!, PathValue("--spec", true), PathValue("--worker", true), root, publish);
        }
        if (!int.TryParse(Required("--pid"), NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0 ||
            !long.TryParse(Required("--start-time"), NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) || ticks <= 0)
            throw new ArgumentException("Choose an exact positive process ID and UTC start-time tick count.");
        if (command == "verify" && (values.ContainsKey("--control-id") || values.ContainsKey("--inputs"))) throw new ArgumentException("Verify chooses the unchanged read-only inspection control and accepts no input overrides.");
        return new(command, PathValue("--output", true)!, DataRoot: PathValue("--data-root", true), Host: PathValue("--host", true),
            ProfileId: Identity("--profile-id"), ProcessId: pid, StartTime: ticks, ControlId: command == "activate" ? Identity("--control-id") : null, Inputs: PathValue("--inputs"));
    }
}
