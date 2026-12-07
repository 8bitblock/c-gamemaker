using System.IO;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ControlDraftVersionTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.DraftVersions", Guid.NewGuid().ToString("N"));
    [Fact]
    public async Task NewAuthoringDraftsUseProtectedFilesAndLegacyFieldsStillRecover()
    {
        var store = new ControlDraftStore(root); Guid id = Guid.NewGuid();
        var legacy = new ControlDraft { ProfileId = id, Fields = new() { ["RecipeAddress"] = "0x unfinished" } };
        await store.SaveAsync(legacy);
        string oldPath = Path.Combine(root, "drafts", id + ".json"); byte[] previous = await File.ReadAllBytesAsync(oldPath);
        var modern = legacy with { Fields = new() { ["ControlTimeout"] = "unfinished", ["VisualActionDefinition"] = "null", ["ScriptEditor"] = "while (" } };
        await store.SaveAsync(modern);
        Assert.Equal(previous, await File.ReadAllBytesAsync(oldPath));
        Assert.True(File.Exists(Path.Combine(root, "drafts", id + ".v2.json")));
        var recovered = await store.LoadAsync(id);
        Assert.Equal(2, recovered!.SchemaVersion); Assert.Equal("unfinished", recovered.Fields["ControlTimeout"]);
        // An older Maker can delete only its own filename; modern recovery survives.
        File.Delete(oldPath); Assert.Equal("while (", (await store.LoadAsync(id))!.Fields["ScriptEditor"]);
        await store.SaveAsync(legacy); Assert.Equal(2, (await store.LoadAsync(id))!.SchemaVersion);
        await store.DeleteAsync(id); Assert.Null(await store.LoadAsync(id));
    }
    [Fact]
    public async Task UnknownModernDraftIsPreservedAndCannotBeSilentlyReplacedOrDiscarded()
    {
        var store = new ControlDraftStore(root); Guid id = Guid.NewGuid();
        var legacy = new ControlDraft { ProfileId = id, Fields = new() { ["ControlName"] = "Earlier" } };
        await store.SaveAsync(legacy);
        string path = Path.Combine(root, "drafts", id + ".v2.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(legacy with { SchemaVersion = 99 }, JsonDefaults.Options));
        byte[] unknown = await File.ReadAllBytesAsync(path);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(id));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(legacy));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.DeleteAsync(id));
        Assert.Equal(unknown, await File.ReadAllBytesAsync(path));
        Assert.True(File.Exists(Path.Combine(root, "drafts", id + ".json")));
    }
    public void Dispose()
    {
        string parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.DraftVersions")) + Path.DirectorySeparatorChar;
        if (Path.GetFullPath(root).StartsWith(parent, StringComparison.OrdinalIgnoreCase) && Directory.Exists(root)) Directory.Delete(root, true);
    }
}
