using System.IO;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ControlDraftSnapshotTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.DraftSnapshots", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SnapshotsKeepRawEditsAcrossNewDraftsDeletionAndStoreRestart()
    {
        var store = new ControlDraftStore(root); Guid profileId = Guid.NewGuid();
        var original = new ControlDraft { ProfileId = profileId, Identity = new() { Kind = ControlKind.ScriptToggle },
            Fields = new() { ["control-name"] = "Unfinished toggle", ["control-timeout"] = "", ["script"] = "Log(", ["disableScript"] = "while (" } };
        Guid snapshotId = await store.SaveSnapshotAsync(original);
        await store.SaveAsync(original with { Identity = new(), Fields = new() { ["ScriptEditor"] = "Log(\"New starter\");" } });
        await store.DeleteAsync(profileId);
        var reopened = new ControlDraftStore(root);
        var item = Assert.Single(await reopened.ListSnapshotsAsync(profileId));
        Assert.Equal(snapshotId, item.Id); Assert.Equal(original.Identity.Id, item.ControlId); Assert.Equal("Unfinished toggle", item.Name);
        var restored = await reopened.LoadSnapshotAsync(profileId, snapshotId);
        Assert.Equal("", restored.Fields["ControlTimeout"]); Assert.Equal("Log(", restored.Fields["ScriptEditor"]);
        Assert.Equal("while (", restored.Fields["ScriptOffEditor"]); Assert.Equal("Log(", restored.Fields["script"]);
        Assert.Equal(ControlKind.ScriptToggle, restored.Identity.Kind);
        Assert.Null(await reopened.LoadAsync(profileId));
    }

    [Fact]
    public async Task SnapshotsKeepDistinctRevisionsAndConvertClassicRawFieldsForElectron()
    {
        var store = new ControlDraftStore(root); Guid profileId = Guid.NewGuid();
        var draft = new ControlDraft { ProfileId = profileId, Identity = new() { Recipe = new() { Kind = AddressKind.ModuleOffset } },
            Fields = new() { ["ControlName"] = "Incomplete address", ["RecipeKind"] = "ModuleOffset", ["RecipeAddress"] = "0x unfinished", ["RecipeRelative32"] = "True" } };
        Guid first = await store.SaveSnapshotAsync(draft), second = await store.SaveSnapshotAsync(draft with { Fields = new() { ["ControlName"] = "Second revision" } });
        Assert.NotEqual(first, second);
        var restored = await store.LoadSnapshotAsync(profileId, first);
        Assert.Equal("0x unfinished", restored.Fields["recipe-offset"]); Assert.Equal("True", restored.Fields["recipe-relative"]);
        Assert.Equal(2, (await store.ListSnapshotsAsync(profileId)).Count);
        Assert.Empty(await store.ListSnapshotsAsync(Guid.NewGuid()));
        await Assert.ThrowsAnyAsync<IOException>(() => store.LoadSnapshotAsync(Guid.NewGuid(), first));
    }

    [Fact]
    public async Task InvalidSnapshotIsPreservedAndNeverTreatedAsAnEmptyDraft()
    {
        var store = new ControlDraftStore(root); Guid profileId = Guid.NewGuid();
        var draft = new ControlDraft { ProfileId = profileId };
        Guid id = await store.SaveSnapshotAsync(draft);
        string path = Path.Combine(root, "drafts", profileId.ToString("D"), "snapshots", id.ToString("N") + ".json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(draft with { SchemaVersion = 99 }, JsonDefaults.Options));
        byte[] original = await File.ReadAllBytesAsync(path);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadSnapshotAsync(profileId, id));
        await store.DeleteAsync(profileId);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ListSnapshotsAsync(Guid.Empty));
    }

    public void Dispose()
    {
        string parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.DraftSnapshots")) + Path.DirectorySeparatorChar;
        if (Path.GetFullPath(root).StartsWith(parent, StringComparison.OrdinalIgnoreCase) && Directory.Exists(root)) Directory.Delete(root, true);
    }
}
