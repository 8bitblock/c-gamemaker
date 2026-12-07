using System.IO;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ProfileStoreTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.AppTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task RoundTripPreservesTrainerRecipesScriptsAndCustomLabels()
    {
        var store = new ProfileStore(root);
        var profile = Profile("My custom game");
        profile.Controls =
        [
            new() { Name = "Resources", Kind = ControlKind.Toggle, Value = "999", ValueKind = ValueKind.UInt64, Hotkey = "Ctrl+F8", Recipe = new() { Kind = AddressKind.PointerChain, Module = "game.dll", Offset = -128, PointerOffsets = [16, 24, -4] } },
            new() { Name = "Script", Kind = ControlKind.Script, Script = "Log(\"hello\");\nawait Delay(10);", Recipe = new() { Kind = AddressKind.Pattern, Module = "game.dll", Pattern = "DE AD ?? BE EF", PatternOffset = 8 } }
        ];
        await store.SaveAsync(new() { Profiles = [profile] });
        var saved = Assert.Single((await store.LoadAsync()).Profiles);
        Assert.Equal(profile.Id, saved.Id); Assert.Equal(profile.DisplayName, saved.DisplayName);
        Assert.Equal(profile.ExpectedSha256, saved.ExpectedSha256);
        Assert.Equal(new long[] { 16, 24, -4 }, saved.Controls[0].Recipe.PointerOffsets);
        Assert.Equal(-128, saved.Controls[0].Recipe.Offset);
        Assert.Equal("Ctrl+F8", saved.Controls[0].Hotkey);
        Assert.Equal(profile.Controls[1].Script, saved.Controls[1].Script);
        Assert.Equal("DE AD ?? BE EF", saved.Controls[1].Recipe.Pattern);
    }

    [Fact]
    public async Task AtomicReplacementKeepsExactlyPreviousLibraryAsBackup()
    {
        var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [Profile("First")] });
        var first = await File.ReadAllBytesAsync(store.FilePath);
        await store.SaveAsync(new() { Profiles = [Profile("Second")] });
        Assert.Equal(first, await File.ReadAllBytesAsync(store.FilePath + ".bak"));
        Assert.Equal("Second", Assert.Single((await store.LoadAsync()).Profiles).DisplayName);
        Assert.False(File.Exists(store.FilePath + ".tmp"));
    }

    [Fact]
    public async Task ConcurrentSavesProduceWholeDocumentsAndValidBackup()
    {
        var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [Profile("Initial")] });
        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => store.SaveAsync(new() { Profiles = [Profile("Revision " + i)] })));
        Assert.StartsWith("Revision ", Assert.Single((await store.LoadAsync()).Profiles).DisplayName);
        var backup = JsonSerializer.Deserialize<ProfileDocument>(await File.ReadAllTextAsync(store.FilePath + ".bak"), JsonDefaults.Options)!;
        Assert.Single(backup.Profiles); Assert.Equal(1, backup.SchemaVersion);
    }

    [Theory]
    [InlineData("{\"schemaVersion\":99,\"profiles\":[],\"futureData\":{\"keep\":true}}")]
    [InlineData("{\"schemaVersion\":1,\"profiles\":null}")]
    [InlineData("{\"schemaVersion\":1,\"profiles\":[{\"displayName\":\"\",\"executablePath\":\"C:\\\\Games\\\\Game.exe\",\"controls\":[]}]}")]
    [InlineData("{\"schemaVersion\":1,\"profiles\":[{\"displayName\":\"Game\",\"executablePath\":\"C:\\\\Games\\\\Game.exe\",\"controls\":null}]}")]
    public async Task UnsupportedOrMalformedLibraryIsRejectedWithoutChangingOriginal(string original)
    {
        var store = new ProfileStore(root); Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(store.FilePath, original);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync());
        Assert.Equal(original, await File.ReadAllTextAsync(store.FilePath));
        Assert.False(File.Exists(store.FilePath + ".bak"));
    }

    [Fact]
    public async Task FailedReplacementPreservesExistingLibrary()
    {
        var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [Profile("Original")] });
        var original = await File.ReadAllBytesAsync(store.FilePath);
        using (var locked = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            await Assert.ThrowsAnyAsync<IOException>(() => store.SaveAsync(new() { Profiles = [Profile("Replacement")] }));
        Assert.Equal(original, await File.ReadAllBytesAsync(store.FilePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedFinalizationRestoresExactLibraryAndBackupAndAllowsRetry(bool existing)
    {
        var store = new ProfileStore(root);
        if (existing)
        {
            await store.SaveAsync(new() { Profiles = [Profile("Backup")] });
            await store.SaveAsync(new() { Profiles = [Profile("Previous starter")] });
        }
        byte[]? previous = File.Exists(store.FilePath) ? await File.ReadAllBytesAsync(store.FilePath) : null;
        byte[]? backup = File.Exists(store.BackupPath) ? await File.ReadAllBytesAsync(store.BackupPath) : null;
        await Assert.ThrowsAsync<IOException>(() => store.SaveAndFinalizeAsync(new() { Profiles = [Profile("Provisional starter")] }, async () =>
        {
            Assert.Contains("Provisional starter", await File.ReadAllTextAsync(store.FilePath));
            throw new IOException("Manifest is locked.");
        }));
        Assert.Equal(previous, File.Exists(store.FilePath) ? await File.ReadAllBytesAsync(store.FilePath) : null);
        Assert.Equal(backup, File.Exists(store.BackupPath) ? await File.ReadAllBytesAsync(store.BackupPath) : null);
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        await store.SaveAndFinalizeAsync(new() { Profiles = [Profile("Retry")] }, () => Task.CompletedTask);
        Assert.Equal("Retry", Assert.Single((await store.LoadAsync()).Profiles).DisplayName);
    }

    [Fact]
    public async Task OtherStoresCannotObserveTheProvisionalLibraryBeforeRollback()
    {
        var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [Profile("Previous")] });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saving = store.SaveAndFinalizeAsync(new() { Profiles = [Profile("Provisional")] }, async () =>
        { entered.SetResult(); await finish.Task; throw new IOException("Manifest is locked."); });
        await entered.Task;
        var reading = new ProfileStore(root).LoadAsync();
        Assert.False(reading.IsCompleted);
        finish.SetResult();
        await Assert.ThrowsAsync<IOException>(() => saving);
        Assert.Equal("Previous", Assert.Single((await reading).Profiles).DisplayName);
    }

    [Fact]
    public async Task RollbackPreservesAFileChangedOutsideTheStorageProtocol()
    {
        var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [Profile("Previous")] });
        const string external = "An external file replacement";
        var failure = await Assert.ThrowsAsync<IOException>(() => store.SaveAndFinalizeAsync(new() { Profiles = [Profile("Provisional")] }, async () =>
        { await File.WriteAllTextAsync(store.FilePath, external); throw new IOException("Manifest failed."); }));
        Assert.IsType<AggregateException>(failure.InnerException);
        Assert.Equal(external, await File.ReadAllTextAsync(store.FilePath));
        Assert.Contains("Previous", await File.ReadAllTextAsync(store.BackupPath));
    }

    [Fact]
    public async Task StaleStoreCannotReplaceChangesFromAnotherStoreOrItsBackup()
    {
        var writer = new ProfileStore(root);
        await writer.SaveAsync(new() { Profiles = [Profile("Initial")] });
        var stale = new ProfileStore(root);
        var staleDocument = await stale.LoadAsync();
        await writer.SaveAsync(new() { Profiles = [Profile("Newer")] });
        byte[] current = await File.ReadAllBytesAsync(writer.FilePath);
        byte[] backup = await File.ReadAllBytesAsync(writer.BackupPath);
        staleDocument.Profiles[0].DisplayName = "Stale edit";

        await Assert.ThrowsAsync<ProfileStoreConflictException>(() => stale.SaveAsync(staleDocument));

        Assert.Equal(current, await File.ReadAllBytesAsync(writer.FilePath));
        Assert.Equal(backup, await File.ReadAllBytesAsync(writer.BackupPath));
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        var refreshed = await stale.LoadAsync();
        refreshed.Profiles[0].DisplayName = "Reloaded edit";
        await stale.SaveAsync(refreshed);
        Assert.Equal("Reloaded edit", Assert.Single((await stale.LoadAsync()).Profiles).DisplayName);
    }

    [Fact]
    public async Task FirstRunCreationRaceHasOneWinnerAndPreservesItsDocument()
    {
        var first = new ProfileStore(root); var second = new ProfileStore(root);
        await Task.WhenAll(first.LoadAsync(), second.LoadAsync());
        async Task<bool> TrySave(ProfileStore store, string name)
        {
            try { await store.SaveAsync(new() { Profiles = [Profile(name)] }); return true; }
            catch (ProfileStoreConflictException) { return false; }
        }
        bool[] outcomes = await Task.WhenAll(TrySave(first, "First"), TrySave(second, "Second"));
        Assert.Single(outcomes, success => success);
        Assert.Equal(outcomes[0] ? "First" : "Second", Assert.Single((await first.LoadAsync()).Profiles).DisplayName);
        Assert.False(first.HasBackup);
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
    }

    [Fact]
    public async Task StoreMustLoadAnExistingLibraryBeforeReplacingIt()
    {
        var owner = new ProfileStore(root);
        await owner.SaveAsync(new() { Profiles = [Profile("Existing")] });
        var uninitialized = new ProfileStore(root);
        await Assert.ThrowsAsync<ProfileStoreConflictException>(() => uninitialized.SaveAsync(new()));
        Assert.Equal("Existing", Assert.Single((await owner.LoadAsync()).Profiles).DisplayName);
    }

    [Theory]
    [InlineData("{bad json")]
    [InlineData("{\"schemaVersion\":99,\"profiles\":[]}")]
    public async Task SaveNeverOverwritesMalformedOrNewerLibrary(string damaged)
    {
        var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [Profile("Backup")] });
        await store.SaveAsync(new() { Profiles = [Profile("Current")] });
        byte[] backup = await File.ReadAllBytesAsync(store.BackupPath);
        await File.WriteAllTextAsync(store.FilePath, damaged);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(new()));
        Assert.Equal(damaged, await File.ReadAllTextAsync(store.FilePath));
        Assert.Equal(backup, await File.ReadAllBytesAsync(store.BackupPath));
    }

    [Theory]
    [InlineData("{bad json")]
    [InlineData("{\"schemaVersion\":99,\"profiles\":[]}")]
    public async Task RestoreValidBackupPreservesCurrentBytesAndKeepsBackup(string current)
    {
        var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [Profile("Recovered")] });
        await store.SaveAsync(new() { Profiles = [Profile("Current")] });
        byte[] backup = await File.ReadAllBytesAsync(store.BackupPath);
        await File.WriteAllTextAsync(store.FilePath, current);

        var recovered = await store.RestoreBackupAsync();

        Assert.Equal("Recovered", Assert.Single(recovered.Profiles).DisplayName);
        Assert.Equal(current, await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(root, "profiles.before-restore.*.json"))));
        Assert.Equal(backup, await File.ReadAllBytesAsync(store.BackupPath));
        Assert.Equal(backup, await File.ReadAllBytesAsync(store.FilePath));
        recovered.Profiles[0].DisplayName = "After recovery";
        await store.SaveAsync(recovered);
        Assert.Equal("After recovery", Assert.Single((await store.LoadAsync()).Profiles).DisplayName);
    }

    [Theory]
    [InlineData("{bad json")]
    [InlineData("{\"schemaVersion\":99,\"profiles\":[]}")]
    public async Task InvalidBackupCannotReplaceCurrentLibrary(string backup)
    {
        var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [Profile("Keep")] });
        byte[] current = await File.ReadAllBytesAsync(store.FilePath);
        await File.WriteAllTextAsync(store.BackupPath, backup);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.RestoreBackupAsync());

        Assert.Equal(current, await File.ReadAllBytesAsync(store.FilePath));
        Assert.Equal(backup, await File.ReadAllTextAsync(store.BackupPath));
        Assert.Empty(Directory.GetFiles(root, "profiles.before-restore.*.json"));
    }

    [Fact]
    public async Task ReplacingAnIconPreservesTheImageReferencedByThePreviousLibrary()
    {
        var store = new ProfileStore(root);
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "chosen.png");
        Guid profileId = Guid.NewGuid();
        await File.WriteAllBytesAsync(source, [1, 2, 3]);
        string previous = store.CopyIcon(source, profileId);
        await File.WriteAllBytesAsync(source, [4, 5, 6]);

        string replacement = store.CopyIcon(source, profileId);

        Assert.NotEqual(previous, replacement);
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(previous));
        Assert.Equal(new byte[] { 4, 5, 6 }, await File.ReadAllBytesAsync(replacement));
        Assert.Equal(replacement, store.CopyIcon(replacement, profileId));
    }

    [Fact]
    public async Task UnchangedSavesPreserveTheLastDifferentLibraryBackup()
    {
        var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [Profile("Previous")] });
        await store.SaveAsync(new() { Profiles = [Profile("Current")] });
        byte[] backup = await File.ReadAllBytesAsync(store.BackupPath);
        var current = await store.LoadAsync();

        await store.SaveAsync(current);

        Assert.Equal(backup, await File.ReadAllBytesAsync(store.BackupPath));
        Assert.Equal("Previous", JsonSerializer.Deserialize<ProfileDocument>(backup, JsonDefaults.Options)!.Profiles[0].DisplayName);
    }

    [Fact]
    public async Task CapturedBackupIsRestoredEvenWhenSavingPendingEditsRotatesTheBackup()
    {
        var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [Profile("Chosen backup")] });
        await store.SaveAsync(new() { Profiles = [Profile("Current before dialog")] });
        var chosen = await store.CaptureBackupAsync();
        await store.SaveAsync(new() { Profiles = [Profile("Saved pending edits")] });
        byte[] backupAfterSaving = await File.ReadAllBytesAsync(store.BackupPath);

        var restored = await store.RestoreBackupAsync(chosen);

        Assert.Equal("Chosen backup", Assert.Single(restored.Profiles).DisplayName);
        Assert.Equal(backupAfterSaving, await File.ReadAllBytesAsync(store.BackupPath));
        var preserved = JsonSerializer.Deserialize<ProfileDocument>(await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(root, "profiles.before-restore.*.json"))), JsonDefaults.Options)!;
        Assert.Equal("Saved pending edits", Assert.Single(preserved.Profiles).DisplayName);
    }

    private static GameProfile Profile(string name) => new() { DisplayName = name, ExecutablePath = @"C:\Games\Game.exe", LaunchExecutablePath = @"C:\Games\Launcher.exe", ExpectedSha256 = new string('A', 64), WorkingDirectory = @"C:\Games" };
    public void Dispose()
    {
        string expectedParent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.AppTests")) + Path.DirectorySeparatorChar;
        string target = Path.GetFullPath(root);
        if (target.StartsWith(expectedParent, StringComparison.OrdinalIgnoreCase) && Directory.Exists(target)) Directory.Delete(target, recursive: true);
    }
}
