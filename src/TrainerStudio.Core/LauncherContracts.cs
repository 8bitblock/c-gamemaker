namespace TrainerStudio.Core;

public sealed record PublishedTrainerSnapshot
{
    public int SchemaVersion { get; init; } = 1;
    public GameProfile Profile { get; init; } = new();
    public DateTimeOffset PublishedAt { get; init; } = DateTimeOffset.UtcNow;
}

// Ticks are strings on the Electron boundary to preserve all 64 bits in JavaScript.
public sealed record LauncherProcess(int ProcessId, string Name, string ExecutablePath, string StartTimeUtcTicks, string Architecture)
{
    public static LauncherProcess From(ProcessEntry entry) => new(entry.ProcessId, entry.Name, entry.ExecutablePath, entry.StartTimeUtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture), entry.Architecture);
}
public sealed record LauncherIdRequest(Guid Id);
public sealed record LauncherLocateRequest(Guid Id, string ExecutablePath);
public sealed record LauncherAttachRequest(Guid Id, int? ProcessId = null, string? StartTimeUtcTicks = null);
public sealed record LauncherActivateRequest(Guid Id, Guid ControlId, string? Value = null, bool? Enabled = null, IReadOnlyDictionary<string, string>? Inputs = null);
public sealed record LauncherDisableRequest(Guid Id, Guid ControlId);
public sealed record LauncherTile(Guid Id, string Name, string IconPath, int ControlCount, DateTimeOffset? PublishedAt, string ExecutablePath, IReadOnlyList<LauncherProcess> Running, bool Published = true);
public sealed record LauncherLibrary(IReadOnlyList<LauncherTile> Trainers, IReadOnlyList<string> Warnings);
public sealed record LauncherTrainer(Guid Id, string Name, string ExecutablePath, IReadOnlyList<TrainerControl> Controls, IReadOnlyList<LauncherProcess> Matches, bool Attached, bool BuildMatches, bool Published = true,
    bool CanAttachAfterUpdate = false, IReadOnlyList<Guid>? CompatibleControlIds = null, bool CanLocateGame = false)
{
    public bool UsesHustleSession { get; init; }
    public IReadOnlyList<LauncherBindingStatus> Bindings { get; init; } = [];
}
public sealed record LauncherBindingStatus(Guid ControlId, bool Success, string Message, long ElapsedMilliseconds);
public sealed record LauncherScriptRun(Guid RunId, Guid TrainerId, Guid ControlId, string ControlName, DateTimeOffset StartedAt, ScriptStatus Status, long Revision = 0, long Generation = 0, bool? ToggleEnabled = null);
public sealed record LauncherControlState(Guid RunId, Guid TrainerId, ControlState State, long Revision, long Generation);
public sealed record LauncherScriptLog(long Sequence, Guid RunId, Guid TrainerId, Guid ControlId, string ControlName, DateTimeOffset Timestamp, string Message, long Revision = 0, long Generation = 0);
public sealed record LauncherScriptObservation(Guid RunId, Guid TrainerId, Guid ControlId, string ControlName, string Key, string Label, string Value, string? Subject, DateTimeOffset Timestamp, long Revision = 0, long Generation = 0);
public sealed record LauncherStatus(Guid? TrainerId, MemoryStatus? Memory, IReadOnlyList<ControlState> Controls, ScriptStatus? Script,
    LauncherScriptRun? ScriptRun = null, IReadOnlyList<LauncherScriptLog>? ScriptLogs = null, IReadOnlyList<LauncherScriptObservation>? ScriptObservations = null,
    long ScriptRevision = 0, long ScriptGeneration = 0)
{
    public IReadOnlyList<LauncherBindingStatus> Bindings { get; init; } = [];
}
