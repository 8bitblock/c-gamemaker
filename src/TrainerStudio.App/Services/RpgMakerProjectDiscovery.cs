using System.Globalization;
using System.IO;
using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

internal static class RpgMakerProjectDiscovery
{
    private const int MaximumFileBytes = 8 * 1024 * 1024;
    private const int MaximumEntries = 20_000;
    private const int MaximumNameLength = 256;

    private static readonly (string File, string Kind)[] Databases =
    [
        ("Actors.json", "Actor"), ("Classes.json", "Class"), ("Items.json", "Item"),
        ("Weapons.json", "Weapon"), ("Armors.json", "Armor"), ("Skills.json", "Skill"),
        ("Enemies.json", "Enemy"), ("Troops.json", "Troop"), ("States.json", "State"),
        ("MapInfos.json", "Map"), ("CommonEvents.json", "Common event"),
        ("Animations.json", "Animation"), ("Tilesets.json", "Tileset")
    ];

    private static readonly (string Property, string Kind)[] SystemLists =
    [
        ("switches", "Switch"), ("variables", "Variable"), ("elements", "Element"),
        ("skillTypes", "Skill type"), ("weaponTypes", "Weapon type"),
        ("armorTypes", "Armor type"), ("equipTypes", "Equipment type")
    ];

    public static EngineProjectCatalog? Read(string executable, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        string install = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        foreach (string prefix in new[] { "", "www/" })
        {
            if (!File.Exists(Path.Combine(install, prefix + "data/System.json"))) continue;
            bool mv = File.Exists(Path.Combine(install, prefix + "js/rpg_core.js"));
            bool mz = File.Exists(Path.Combine(install, prefix + "js/rmmz_core.js"));
            if (mv == mz) continue;
            return ReadDatabases(install, prefix + "data/", mv ? "RPG Maker MV" : "RPG Maker MZ", cancellation);
        }
        return null;
    }

    private static EngineProjectCatalog ReadDatabases(string install, string data, string engine, CancellationToken cancellation)
    {
        var entries = new List<EngineProjectEntry>();
        var notes = new List<string>();
        ReadFile("System.json", null);
        foreach (var (file, kind) in Databases)
        {
            if (entries.Count == MaximumEntries) break;
            ReadFile(file, kind);
        }
        if (entries.Count == MaximumEntries) notes.Add($"RPG Maker discovery reached its {MaximumEntries:N0} named entry limit.");
        return new(engine, entries, notes);

        void ReadFile(string name, string? kind)
        {
            cancellation.ThrowIfCancellationRequested();
            string location = data + name, path = Path.Combine(install, location);
            if (!File.Exists(path)) return;
            try
            {
                using var stream = File.OpenRead(path);
                if (stream.Length > MaximumFileBytes)
                {
                    notes.Add($"Skipped {location} because it exceeds the 8 MiB database file limit.");
                    return;
                }
                using var document = JsonDocument.Parse(stream);
                var root = document.RootElement;
                if (kind is null && root.ValueKind == JsonValueKind.Object)
                {
                    foreach (var (property, slotKind) in SystemLists)
                        if (root.TryGetProperty(property, out var slots) && slots.ValueKind == JsonValueKind.Array)
                            ReadArray(slots, slotKind, location + "#/" + property, indexedNames: true);
                }
                else if (kind is not null && root.ValueKind == JsonValueKind.Array)
                    ReadArray(root, kind, location + "#", indexedNames: false);
                else notes.Add($"Skipped {location} because its RPG Maker database has an unexpected shape.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                notes.Add($"Could not read all database entries in {location}.");
            }
        }

        void ReadArray(JsonElement array, string kind, string location, bool indexedNames)
        {
            int index = -1;
            foreach (var row in array.EnumerateArray())
            {
                cancellation.ThrowIfCancellationRequested();
                if (entries.Count == MaximumEntries) break;
                index++;
                int id = index;
                JsonElement label = row;
                if (!indexedNames && (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var declared)
                    || declared.ValueKind != JsonValueKind.Number || !declared.TryGetInt32(out id) || !row.TryGetProperty("name", out label)))
                    continue;
                if (id <= 0 || label.ValueKind != JsonValueKind.String) continue;
                string? name = label.GetString();
                if (string.IsNullOrWhiteSpace(name) || name.Length > MaximumNameLength) continue;
                entries.Add(new(kind, name, location + "/" + index.ToString(CultureInfo.InvariantCulture), id));
            }
        }
    }
}
