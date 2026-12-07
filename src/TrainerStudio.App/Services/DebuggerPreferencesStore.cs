using System.IO;
using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed class DebuggerPreferences
{
    public int SchemaVersion { get; set; } = 1;
    public bool BreakOnThrown { get; set; }
    public List<SavedDebugBreakpoint> Breakpoints { get; set; } = [];
    public List<string> Watches { get; set; } = [];
}

public sealed class SavedDebugBreakpoint
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Path { get; set; } = "";
    public int Line { get; set; }
    public int MethodToken { get; set; }
    public int IlOffset { get; set; }
    public string ModuleSha256 { get; set; } = "";
    public bool IsMethod => MethodToken != 0;
}

/// <summary>Project-specific debugger preferences, separate from published trainer controls.</summary>
public sealed class DebuggerPreferencesStore(string root)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    public string FilePath(Guid projectId) => Path.Combine(root, "debugger", projectId.ToString("D") + ".json");

    public async Task<DebuggerPreferences> LoadAsync(Guid projectId)
    {
        await gate.WaitAsync();
        try
        {
            var path = FilePath(projectId);
            if (!File.Exists(path)) return new();
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var preferences = await JsonSerializer.DeserializeAsync<DebuggerPreferences>(file, JsonDefaults.Options)
                ?? throw new InvalidDataException("Debugger preferences are empty or damaged; the original file was preserved.");
            Validate(preferences);
            return preferences;
        }
        finally { gate.Release(); }
    }

    public Task SaveAsync(Guid projectId, DebuggerPreferences preferences)
    {
        if (projectId == Guid.Empty) throw new ArgumentException("A saved project is required.", nameof(projectId));
        Validate(preferences);
        // Capture before yielding so a later project change cannot alter a queued save.
        string snapshot = JsonSerializer.Serialize(preferences, new JsonSerializerOptions(JsonDefaults.Options) { WriteIndented = true });
        return SaveSnapshotAsync(projectId, snapshot);
    }

    private async Task SaveSnapshotAsync(Guid projectId, string snapshot)
    {
        await gate.WaitAsync();
        string path = FilePath(projectId), temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(temporary, snapshot);
            if (File.Exists(path)) File.Replace(temporary, path, path + ".bak");
            else File.Move(temporary, path);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            finally { gate.Release(); }
        }
    }

    private static void Validate(DebuggerPreferences preferences)
    {
        if (preferences.SchemaVersion != 1 || preferences.Breakpoints is null || preferences.Watches is null)
            throw new InvalidDataException("Unsupported or damaged debugger preferences; the original file was preserved.");
        var ids = new HashSet<Guid>();
        foreach (var breakpoint in preferences.Breakpoints)
            if (breakpoint is null || breakpoint.Id == Guid.Empty || !ids.Add(breakpoint.Id) || string.IsNullOrWhiteSpace(breakpoint.Path)
                || !Path.IsPathFullyQualified(breakpoint.Path) || breakpoint.IlOffset < 0
                || (breakpoint.IsMethod ? (breakpoint.MethodToken & unchecked((int)0xFF000000)) != 0x06000000 : breakpoint.Line < 1))
                throw new InvalidDataException("A saved debugger breakpoint is malformed; the original file was preserved.");
        if (preferences.Watches.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("A saved watch expression is empty; the original file was preserved.");
    }
}

/// <summary>Invalidates asynchronous debugger UI reads when the stop, target or selection changes.</summary>
public sealed class DebuggerViewLifetime
{
    public long Version { get; private set; }
    public long Invalidate() => ++Version;
    public bool IsCurrent(long version, DebugState expected, DebugState actual) => version == Version
        && actual.Status == "Stopped" && expected.Status == "Stopped"
        && actual.Generation == expected.Generation && actual.ProcessId == expected.ProcessId;
}
