using System.IO;
using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

// Preserve raw editor text, including incomplete numbers and scripts that do not compile.
public sealed record ControlDraft
{
    public int SchemaVersion { get; init; } = 1;
    public Guid ProfileId { get; init; }
    public TrainerControl Identity { get; init; } = new();
    public Dictionary<string, string> Fields { get; init; } = [];
    public DateTimeOffset SavedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record ControlDraftSnapshot(Guid Id, Guid ProfileId, Guid ControlId, string Name, DateTimeOffset SavedAt);

public sealed class ControlDraftStore(string root)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private string FileFor(Guid profileId, int version = 1) => Path.Combine(root, "drafts", profileId + (version == 2 ? ".v2.json" : ".json"));

    // Independent, immutable snapshots survive subsequent autosaves and active-draft deletion.
    // Both Makers use these before opening a generated starter over unfinished work.
    public async Task<Guid> SaveSnapshotAsync(ControlDraft draft)
    {
        Validate(draft, draft.ProfileId);
        Guid id = Guid.NewGuid();
        var saved = draft with { SchemaVersion = Math.Max(draft.SchemaVersion, UsesNewAuthoring(draft) ? 2 : 1),
            Fields = CompatibleFields(draft), SavedAt = DateTimeOffset.UtcNow };
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(saved, JsonDefaults.Options);
        string path = SnapshotFile(draft.ProfileId, id);
        await gate.WaitAsync();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporary, bytes);
                File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            return id;
        }
        finally { gate.Release(); }
    }

    public async Task<IReadOnlyList<ControlDraftSnapshot>> ListSnapshotsAsync(Guid profileId)
    {
        string directory = Path.GetDirectoryName(SnapshotFile(profileId, Guid.NewGuid()))!;
        await gate.WaitAsync();
        try
        {
            if (!Directory.Exists(directory)) return [];
            var items = new List<ControlDraftSnapshot>();
            foreach (string file in Directory.EnumerateFiles(directory, "*.json"))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id)) continue;
                var draft = await ReadAsync(file, profileId);
                string name = draft.Fields.GetValueOrDefault("ControlName") ?? draft.Fields.GetValueOrDefault("control-name") ?? draft.Identity.Name;
                items.Add(new(id, profileId, draft.Identity.Id, string.IsNullOrWhiteSpace(name) ? "Untitled control" : name, draft.SavedAt));
            }
            return items.OrderByDescending(item => item.SavedAt).ToArray();
        }
        finally { gate.Release(); }
    }

    public async Task<ControlDraft> LoadSnapshotAsync(Guid profileId, Guid snapshotId)
    {
        string path = SnapshotFile(profileId, snapshotId);
        await gate.WaitAsync();
        try { return await ReadAsync(path, profileId); }
        finally { gate.Release(); }
    }

    private string SnapshotFile(Guid profileId, Guid snapshotId)
    {
        if (profileId == Guid.Empty || snapshotId == Guid.Empty) throw new ArgumentException("A recovery snapshot needs a project and snapshot identity.");
        return Path.Combine(root, "drafts", profileId.ToString("D"), "snapshots", snapshotId.ToString("N") + ".json");
    }

    private static Dictionary<string, string> CompatibleFields(ControlDraft draft)
    {
        var fields = new Dictionary<string, string>(draft.Fields, StringComparer.Ordinal);
        foreach (var (classic, electron) in new (string, string)[]
        {
            ("ControlName", "control-name"), ("ControlKindBox", "control-kind"), ("ControlHotkey", "control-hotkey"),
            ("ControlTimeout", "control-timeout"), ("ControlValueType", "recipe-value-kind"), ("ControlValue", "recipe-value"),
            ("RecipeKind", "recipe-kind"), ("RecipeModule", "recipe-module"), ("RecipeOffsets", "recipe-pointers"),
            ("RecipePattern", "recipe-pattern"), ("RecipePatternOffset", "recipe-pattern-offset"), ("RecipeRelative32", "recipe-relative"),
            ("ControlMin", "recipe-min"), ("ControlMax", "recipe-max"), ("ControlStep", "recipe-step"),
            ("ControlInterval", "recipe-interval"), ("ScriptEditor", "script"), ("ScriptOffEditor", "disableScript")
        }) Alias(classic, electron);
        string recipeKind = fields.GetValueOrDefault("RecipeKind") ?? draft.Identity.Recipe.Kind.ToString();
        Alias("RecipeAddress", recipeKind == nameof(AddressKind.Absolute) ? "recipe-address" : "recipe-offset");
        return fields;

        void Alias(string classic, string electron)
        {
            if (fields.TryGetValue(classic, out var classicValue)) fields.TryAdd(electron, classicValue);
            else if (fields.TryGetValue(electron, out var electronValue)) fields.TryAdd(classic, electronValue);
        }
    }

    public async Task SaveAsync(ControlDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        Validate(draft, draft.ProfileId);
        await gate.WaitAsync();
        try
        {
            // A previous Maker cannot understand these fields and also did not
            // check draft versions. A separate filename protects v2 recovery.
            string legacy = FileFor(draft.ProfileId), modern = FileFor(draft.ProfileId, 2);
            if (File.Exists(legacy)) await ReadAsync(legacy, draft.ProfileId);
            if (File.Exists(modern)) await ReadAsync(modern, draft.ProfileId);
            int version = Math.Max(draft.SchemaVersion, File.Exists(modern) || UsesNewAuthoring(draft) ? 2 : 1);
            var saved = draft with { SchemaVersion = version };
            string path = FileFor(draft.ProfileId, version);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(saved, JsonDefaults.Options));
                File.Move(temporary, path, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        finally { gate.Release(); }
    }

    public async Task<ControlDraft?> LoadAsync(Guid profileId)
    {
        await gate.WaitAsync();
        try
        {
            string modern = FileFor(profileId, 2);
            string path = File.Exists(modern) ? modern : FileFor(profileId);
            if (!File.Exists(path)) return null;
            var draft = await ReadAsync(path, profileId);
            return draft with { Fields = CompatibleFields(draft) };
        }
        finally { gate.Release(); }
    }

    public async Task DeleteAsync(Guid profileId)
    {
        await gate.WaitAsync();
        try
        {
            try
            {
                foreach (int version in new[] { 1, 2 })
                    if (File.Exists(FileFor(profileId, version))) await ReadAsync(FileFor(profileId, version), profileId);
                File.Delete(FileFor(profileId)); File.Delete(FileFor(profileId, 2));
            }
            catch (DirectoryNotFoundException) { /* No draft exists when its directory is absent. */ }
        }
        finally { gate.Release(); }
    }

    private static bool UsesNewAuthoring(ControlDraft draft) =>
        draft.Fields.Keys.Any(key => key is "VisualActionDefinition" or "ActionParameters" or "ControlInterval" or "ControlTimeout") ||
        AuthoringValidation.RequiredSchema(new GameProfile { Controls = [draft.Identity] }) > 1;
    private static async Task<ControlDraft> ReadAsync(string path, Guid profileId)
    {
        ControlDraft? draft;
        try { draft = JsonSerializer.Deserialize<ControlDraft>(await File.ReadAllTextAsync(path), JsonDefaults.Options); }
        catch (JsonException ex) { throw new InvalidDataException("The recovery draft is damaged. Its original file was preserved.", ex); }
        Validate(draft, profileId);
        return draft!;
    }
    private static void Validate(ControlDraft? draft, Guid profileId)
    {
        if (profileId == Guid.Empty || draft is null || draft.SchemaVersion is not (1 or 2) || draft.ProfileId != profileId ||
            draft.Identity is null || draft.Identity.Id == Guid.Empty || draft.Identity.Recipe is null || draft.Identity.Recipe.PointerOffsets is null ||
            draft.Fields is null || draft.Fields.Any(pair => pair.Value is null))
            throw new InvalidDataException("The recovery draft is invalid or uses a newer schema. Its original file was preserved.");
    }
}
