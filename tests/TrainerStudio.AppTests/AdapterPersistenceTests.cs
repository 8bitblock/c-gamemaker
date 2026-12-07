using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class AdapterPersistenceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.AdapterStorage", Guid.NewGuid().ToString("N"));
    private async Task<GameProfile> ProfileAsync()
    {
        Directory.CreateDirectory(root);
        string executable = Path.Combine(root, "Game.exe"); await File.WriteAllBytesAsync(executable, [1, 2, 3]);
        string assets = Path.Combine(root, "built"); Directory.CreateDirectory(assets);
        byte[] bytes = [8, 7, 6]; await File.WriteAllBytesAsync(Path.Combine(assets, "adapter.dll"), bytes);
        var adapter = new AdapterDefinition { Name = "Storage fixture", AssetRoot = assets, EntryPoint = "adapter.dll", LaunchEnabled = true,
            Sources = [new("Adapter.cs", "// editable source")], Assets = [new("adapter.dll", Convert.ToHexString(SHA256.HashData(bytes)))] };
        adapter.BuiltSourceSha256 = AdapterValidation.SourceHash(adapter);
        return new() { DisplayName = "Adapter fixture", ExecutablePath = executable, ExpectedSha256 = new string('A', 64), Adapters = [adapter],
            Controls = [new() { Kind = ControlKind.Script, Name = "Input", Script = "Log(Inputs.Get<int>(\"amount\"));", TimeoutSeconds = 45, Parameters = [new() { DefaultValue = "12" }] }] };
    }

    [Fact]
    public async Task NewAuthoringRoundTripsAndPublicationCopiesImmutableAssets()
    {
        var profile = await ProfileAsync(); var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [profile] });
        var loaded = await store.LoadAsync(); Assert.Equal(2, loaded.SchemaVersion);
        var package = new TrainerPackageService(store); string zip = Path.Combine(root, "trainer.zip");
        await package.ExportAsync(profile, zip);
        using (var archive = ZipFile.OpenRead(zip))
        {
            using var reader = new StreamReader(archive.GetEntry("project.json")!.Open());
            using var json = JsonDocument.Parse(await reader.ReadToEndAsync());
            Assert.Equal(2, json.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.StartsWith("adapters/", json.RootElement.GetProperty("profile").GetProperty("adapters")[0].GetProperty("assetRoot").GetString());
        }
        var imported = await package.ImportAsync(zip, profile.ExecutablePath);
        Assert.NotEqual(profile.Id, imported.Id); Assert.False(imported.Adapters[0].LaunchEnabled);
        Assert.Equal(profile.Adapters[0].Id, imported.Adapters[0].Id); Assert.Null(imported.ExpectedSha256);
        Assert.Equal(45, imported.Controls[0].TimeoutSeconds); Assert.Equal("12", imported.Controls[0].Parameters[0].DefaultValue);
        AdapterAssetStore.Verify(imported.Adapters[0]);
        var publications = new PublishedTrainerStore(root); var publication = await publications.PublishAsync(profile);
        Assert.Equal(2, publication.SchemaVersion);
        Assert.NotEqual(profile.Adapters[0].AssetRoot, publication.Profile.Adapters[0].AssetRoot);
        await File.WriteAllBytesAsync(Path.Combine(profile.Adapters[0].AssetRoot, "adapter.dll"), [0]);
        Assert.NotNull(await publications.LoadAsync(profile.Id));
        AdapterAssetStore.Verify(publication.Profile.Adapters[0]);
    }

    [Fact]
    public async Task TamperedAndUnreferencedAdapterEntriesAreRejectedBeforeImport()
    {
        var profile = await ProfileAsync(); var packages = new TrainerPackageService(new(root));
        string zip = Path.Combine(root, "trainer.zip"); await packages.ExportAsync(profile, zip);
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update))
        {
            var entry = archive.GetEntry("adapters/" + profile.Adapters[0].Id.ToString("N") + "/adapter.dll")!;
            using var stream = entry.Open(); stream.SetLength(0); stream.WriteByte(0);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => packages.ImportAsync(zip, profile.ExecutablePath));
        Assert.False(Directory.Exists(Path.Combine(root, "adapters")));
        await packages.ExportAsync(profile, zip);
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update)) archive.CreateEntry("adapters/extra.dll");
        await Assert.ThrowsAsync<InvalidDataException>(() => packages.ImportAsync(zip, profile.ExecutablePath));
    }

    [Fact]
    public async Task FailedImportRemovesOnlyItsNewAssetsWhenSavingTheIconFails()
    {
        var profile = await ProfileAsync();
        profile.IconPath = Path.Combine(root, "source.png");
        await File.WriteAllBytesAsync(profile.IconPath, [137, 80, 78, 71, 13, 10, 26, 10]);
        var packages = new TrainerPackageService(new(root));
        string zip = Path.Combine(root, "trainer.zip"); await packages.ExportAsync(profile, zip);
        await File.WriteAllTextAsync(Path.Combine(root, "icons"), "fixture obstruction");
        await Assert.ThrowsAnyAsync<IOException>(() => packages.ImportAsync(zip, profile.ExecutablePath));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(root, "adapters")));
        Assert.Equal(new byte[] { 8, 7, 6 }, await File.ReadAllBytesAsync(Path.Combine(root, "built", "adapter.dll")));
    }

    [Fact]
    public async Task FailedRepublishKeepsPriorAssetsAndRemovesNewPartialBuilds()
    {
        var profile = await ProfileAsync(); var publications = new PublishedTrainerStore(root);
        var first = await publications.PublishAsync(profile);
        string directory = Path.Combine(publications.PublishedRoot, profile.Id.ToString());
        string[] before = Directory.GetDirectories(Path.Combine(directory, "adapters"));
        profile.IconPath = Path.Combine(root, "missing.png");
        await Assert.ThrowsAsync<FileNotFoundException>(() => publications.PublishAsync(profile));
        Assert.Equal(before, Directory.GetDirectories(Path.Combine(directory, "adapters")));
        Assert.Equal(first.PublishedAt, (await publications.LoadAsync(profile.Id)).PublishedAt);
        AdapterAssetStore.Verify(first.Profile.Adapters[0]);
    }

    [Fact]
    public async Task MalformedControlsAndChangedAdapterBuildsDoNotCrashLibraryListing()
    {
        var profile = await ProfileAsync(); var publications = new PublishedTrainerStore(root);
        Assert.NotNull(PublishedTrainerStore.PublicationError(profile with { Controls = [null!] }));
        var snapshot = await publications.PublishAsync(profile);
        string path = Path.Combine(publications.PublishedRoot, profile.Id.ToString(), "trainer.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(snapshot with { Profile = snapshot.Profile with { Controls = [null!] } }, JsonDefaults.Options));
        byte[] malformed = await File.ReadAllBytesAsync(path);
        Assert.Empty(await publications.ListAsync()); Assert.Single(publications.Warnings);
        Assert.Equal(malformed, await File.ReadAllBytesAsync(path));
        snapshot.Profile.Adapters[0].Sources[0] = new("Adapter.cs", "// changed after building");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(snapshot, JsonDefaults.Options));
        Assert.Empty(await publications.ListAsync()); Assert.Single(publications.Warnings);
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
}
