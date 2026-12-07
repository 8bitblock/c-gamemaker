using System.IO;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record EnfusionDataRow(string Kind, string Name, string Value, string Path, string Source, string Detail)
{
    internal static readonly string[] Categories = ["players", "items", "resources", "bindings", "types"];
    internal int Group => Kind switch { "playerArray" => 0, "item" => 1, "resource" => 2, "binding" => 3, "type" => 4,
        _ => throw new InvalidDataException("Unknown Arma data category.") };
    private string Keywords => Kind switch
    {
        "playerArray" => "player players array arrays roster lists player ids",
        "item" => "item items id ids prefab prefabs",
        "resource" => "resource resources id ids",
        "binding" => "native bindings methods",
        _ => "native types classes"
    };

    internal bool Matches(string word) =>
        Keywords.Contains(word, StringComparison.OrdinalIgnoreCase) || Name.Contains(word, StringComparison.OrdinalIgnoreCase) ||
        Value.Contains(word, StringComparison.OrdinalIgnoreCase) || Path.Contains(word, StringComparison.OrdinalIgnoreCase) ||
        Source.Contains(word, StringComparison.OrdinalIgnoreCase) || Detail.Contains(word, StringComparison.OrdinalIgnoreCase);
}

public sealed record EnfusionDataPage(int Offset, int Total, IReadOnlyList<EnfusionDataRow> Items,
    IReadOnlyDictionary<string, int> Counts, IReadOnlyList<string> Warnings);

/// <summary>A read-only snapshot of the selected retail install. No attachment or helper generation is required.</summary>
public sealed class EnfusionDataSearch
{
    private readonly EnfusionDataRow[] rows;
    private readonly IReadOnlyDictionary<string, int> counts;
    private readonly IReadOnlyList<string> warnings;

    private EnfusionDataSearch(List<EnfusionDataRow> entries, List<string> warnings)
    {
        this.warnings = warnings;
        rows = entries.OrderBy(row => row.Group).ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Path, StringComparer.OrdinalIgnoreCase).ThenBy(row => row.Value, StringComparer.Ordinal)
            .ThenBy(row => row.Source, StringComparer.Ordinal).ToArray();
        var totals = EnfusionDataRow.Categories.ToDictionary(category => category, _ => 0);
        foreach (var row in rows) totals[EnfusionDataRow.Categories[row.Group]]++;
        counts = totals;
    }

    public static async Task<EnfusionDataSearch> LoadAsync(string executablePath, CancellationToken token)
    {
        if (!string.Equals(Path.GetFileName(executablePath), EnfusionNativeBuild.Module, StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Select the retail ArmaReforgerSteam.exe in the project to search its game data.");
        var warnings = new List<string>();
        EnfusionNativeCatalog? catalog;
        try { catalog = await EnfusionNativeDiscovery.DiscoverAsync(executablePath, token).ConfigureAwait(false); }
        catch (NotSupportedException)
        {
            var identity = await Task.Run(() => NativeGameDetection.Detect(executablePath, token), token).ConfigureAwait(false);
            if (identity.Kind != NativeGameKind.ArmaReforgerEnfusion) throw;
            catalog = null;
            warnings.Add("This build has no verified native registrations. Search results cover the installed resource databases.");
        }
        return await Task.Run(() =>
        {
            var resources = EnfusionResourceDatabase.ReadInstall(executablePath, token);
            warnings.AddRange(resources.Warnings);
            var entries = new List<EnfusionDataRow>(resources.Resources.Count + (catalog?.Bindings.Count ?? 0));
            foreach (var resource in resources.Resources)
            {
                token.ThrowIfCancellationRequested();
                entries.Add(new(resource.IsItem ? "item" : "resource", resource.Name, resource.Guid,
                    resource.Path, resource.Addon, resource.ResourceName));
            }
            if (catalog is not null)
            {
                foreach (var type in catalog.Types)
                    entries.Add(new("type", type.Name, type.Name, type.Name, catalog.Module,
                        $"Type registration at RVA 0x{type.RegistrationFunctionRva:X}"));
                foreach (var binding in catalog.Bindings)
                {
                    bool roster = binding.DeclaringType == "PlayerManager" && binding.ScriptSignature is not null &&
                        binding.Name is "GetPlayers" or "GetAllPlayers" or "GetDisconnectedPlayers";
                    string symbol = binding.DeclaringType is null ? binding.Name : binding.DeclaringType + "." + binding.Name;
                    string meaning = roster ? binding.Name switch
                    {
                        "GetPlayers" => "Connected player IDs. ",
                        "GetDisconnectedPlayers" => "Disconnected player IDs. ",
                        _ => "All connected and disconnected player IDs. "
                    } : "";
                    entries.Add(new(roster ? "playerArray" : "binding", binding.Name, symbol, binding.DeclaringType ?? "",
                        catalog.Module, $"{meaning}{binding.ScriptSignature ?? "Native registration"} · wrapper RVA 0x{binding.WrapperRva:X}"));
                }
                if (!entries.Any(row => row.Kind == "playerArray"))
                    warnings.Add("Player-list definitions have not been verified for this build.");
            }
            token.ThrowIfCancellationRequested();
            return new EnfusionDataSearch(entries, warnings);
        }, token).ConfigureAwait(false);
    }

    public EnfusionDataPage Search(string query, string category, int offset)
    {
        if (query.Length > 256) throw new ArgumentException("Use a search of up to 256 characters.");
        int group = Array.IndexOf(EnfusionDataRow.Categories, category);
        if (group < 0 && category != "all") throw new ArgumentException("Choose an Arma data search category.");
        string[] words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        string[] compact = words.Select(word => word.Replace("-", "")).ToArray();
        var page = new List<EnfusionDataRow>(100);
        offset = Math.Max(0, offset);
        int total = 0;
        foreach (var row in rows)
        {
            if (group >= 0 && row.Group != group) continue;
            int i = 0;
            while (i < words.Length && (row.Matches(words[i]) ||
                (compact[i].Length > 0 && compact[i] != words[i] && row.Matches(compact[i])))) i++;
            if (i < words.Length) continue;
            if (total >= offset && page.Count < 100) page.Add(row);
            total++;
        }
        return new(Math.Min(offset, total), total, page, counts, warnings);
    }
}
