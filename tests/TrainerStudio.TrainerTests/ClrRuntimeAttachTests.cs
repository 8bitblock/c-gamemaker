using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.TrainerWorker;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class ClrRuntimeAttachTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.ClrAttachTests", Guid.NewGuid().ToString("N"));
    private static readonly string[] ComponentNames =
        ["TrainerStudio.ClrAttach.Bootstrap.dll", "TrainerStudio.ClrAttach.exe", "TrainerStudio.ClrAttach.Native.dll"];

    [Fact]
    public async Task Staging_preserves_exact_provider_and_catalog_in_private_cache_without_changing_game_files()
    {
        var fixture = await FixtureAsync();
        var before = Directory.GetFiles(fixture.GameDirectory).ToDictionary(path => Path.GetFileName(path)!, File.ReadAllBytes);
        var staged = await Prepare(fixture);

        Assert.StartsWith(fixture.CacheRoot + Path.DirectorySeparatorChar, staged.Folder, StringComparison.OrdinalIgnoreCase);
        Assert.False(staged.Folder.StartsWith(fixture.GameDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        Assert.Matches("^[a-fA-F0-9]{64}$", staged.SnapshotId);
        Assert.Equal("TrainerStudio.ClrAttach.Bootstrap.dll", Path.GetFileName(staged.BootstrapPath));
        Assert.Equal("TrainerStudio.ClrAttach.exe", Path.GetFileName(staged.InjectorPath));
        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(fixture.ComponentsRoot, ComponentNames[0])), await File.ReadAllBytesAsync(staged.BootstrapPath));
        foreach (var file in fixture.ProviderFiles)
            Assert.Equal(await File.ReadAllBytesAsync(file.StoredPath), await File.ReadAllBytesAsync(Path.Combine(staged.Folder, Path.GetFileName(file.RelativePath))));

        string manifest = await File.ReadAllTextAsync(Path.Combine(staged.Folder, "attach-manifest.txt"));
        string[] lines = manifest.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("TrainerStudio.ClrAttach.v1", lines[0]);
        Assert.Equal(6, lines.Length); // Four immutable provider DLLs plus this exact catalog.
        foreach (string line in lines.Skip(1))
        {
            string[] columns = line.Split('\t');
            Assert.Equal(3, columns.Length);
            Assert.True(ProjectFileStore.SafeRelativePath(columns[2]));
            byte[] contents = await File.ReadAllBytesAsync(Path.Combine(staged.Folder, columns[2].Replace('/', Path.DirectorySeparatorChar)));
            Assert.Equal(contents.LongLength, long.Parse(columns[1], System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(Convert.ToHexString(SHA256.HashData(contents)), columns[0], ignoreCase: true);
        }
        string catalogFile = Path.Combine(staged.Folder, "bindings", "catalog.runtime.json");
        var restored = JsonSerializer.Deserialize<RuntimeBindingCatalog>(await File.ReadAllTextAsync(catalogFile), JsonDefaults.Options)!;
        Assert.Equal(fixture.Catalog.BindingId, restored.BindingId);
        Assert.Equal(JsonSerializer.Serialize(fixture.Catalog, JsonDefaults.Options), JsonSerializer.Serialize(restored, JsonDefaults.Options));
        Assert.Equal(before.Keys.Order(), Directory.GetFiles(fixture.GameDirectory).Select(Path.GetFileName).Order());
        foreach (var entry in before) Assert.Equal(entry.Value, await File.ReadAllBytesAsync(Path.Combine(fixture.GameDirectory, entry.Key!)));
    }

    [Fact]
    public async Task Repeated_staging_reuses_identical_snapshot_without_overwriting_its_files()
    {
        var fixture = await FixtureAsync();
        var first = await Prepare(fixture);
        string manifest = Path.Combine(first.Folder, "attach-manifest.txt");
        DateTime saved = new(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(manifest, saved);
        var second = await Prepare(fixture);
        Assert.Equal(first, second);
        Assert.Equal(saved, File.GetLastWriteTimeUtc(manifest));
    }

    [Fact]
    public async Task Changed_provider_source_is_rejected_before_a_runtime_folder_is_published()
    {
        var fixture = await FixtureAsync();
        await File.WriteAllTextAsync(fixture.ProviderFiles[0].StoredPath, "different provider bytes");
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare(fixture));
        Assert.Empty(PublishedRuntimeFolders(fixture));
    }

    [Fact]
    public async Task Changed_native_component_is_rejected_before_a_runtime_folder_is_published()
    {
        var fixture = await FixtureAsync();
        await File.WriteAllTextAsync(Path.Combine(fixture.ComponentsRoot, "TrainerStudio.ClrAttach.Native.dll"), "different bridge bytes");
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare(fixture));
        Assert.Empty(PublishedRuntimeFolders(fixture));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("unexpected")]
    [InlineData("traversal")]
    public async Task Invalid_component_manifest_cannot_select_an_incomplete_or_unexpected_binary_set(string change)
    {
        var fixture = await FixtureAsync();
        var manifestPath = Path.Combine(fixture.ComponentsRoot, "components.json");
        var document = JsonSerializer.Deserialize<ComponentManifest>(await File.ReadAllTextAsync(manifestPath), JsonDefaults.Options)!;
        var files = document.Files.ToList();
        if (change == "missing") files.RemoveAt(0);
        else if (change == "duplicate") files[0] = files[1];
        else files[0] = files[0] with { RelativePath = change == "traversal" ? "../outside.dll" : "Unexpected.dll" };
        await WriteComponentsManifest(fixture.ComponentsRoot, files);
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare(fixture));
        Assert.Empty(PublishedRuntimeFolders(fixture));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tampered_cached_provider_or_catalog_is_preserved_and_refused(bool catalog)
    {
        var fixture = await FixtureAsync();
        var staged = await Prepare(fixture);
        string modified = catalog ? Path.Combine(staged.Folder, "bindings", "catalog.runtime.json")
            : Path.Combine(staged.Folder, "TrainerStudio.HelperRuntime.ClrFramework.dll");
        await File.WriteAllTextAsync(modified, "user change must not be silently replaced");
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare(fixture));
        Assert.Equal("user change must not be silently replaced", await File.ReadAllTextAsync(modified));
    }

    [Fact]
    public async Task A_different_binding_cannot_be_added_to_a_snapshot_that_may_already_be_loaded()
    {
        var fixture = await FixtureAsync();
        var staged = await Prepare(fixture);
        string existingManifest = await File.ReadAllTextAsync(Path.Combine(staged.Folder, "attach-manifest.txt"));
        string catalogPath = Path.Combine(staged.Folder, "bindings", "catalog.runtime.json");
        byte[] existingCatalog = await File.ReadAllBytesAsync(catalogPath);
        var changed = JsonSerializer.Deserialize<RuntimeBindingCatalog>(JsonSerializer.Serialize(fixture.Catalog, JsonDefaults.Options), JsonDefaults.Options)!;
        changed.Members[0].Name = "AnotherField";
        changed.Members[0].Id = HelperRuntimeValidation.MemberId(changed.Members[0]);
        changed.BindingId = HelperRuntimeValidation.BindingId(changed);
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare(fixture with { Catalog = changed }));
        Assert.Equal(existingManifest, await File.ReadAllTextAsync(Path.Combine(staged.Folder, "attach-manifest.txt")));
        Assert.Equal(existingCatalog, await File.ReadAllBytesAsync(catalogPath));
        Assert.Equal([catalogPath], Directory.GetFiles(Path.Combine(staged.Folder, "bindings")));
    }

    [Fact]
    public async Task Every_refreshed_control_catalog_is_staged_for_the_single_provider_start()
    {
        // After a game update each control has its own refreshed catalog; the provider loads all of
        // them from bindings/*.runtime.json when it starts, because it cannot load more later.
        var fixture = await FixtureAsync();
        var catalogs = new List<RuntimeBindingCatalog> { fixture.Catalog };
        foreach (string name in new[] { "netMode", "gameMenu" })
        {
            var other = JsonSerializer.Deserialize<RuntimeBindingCatalog>(JsonSerializer.Serialize(fixture.Catalog, JsonDefaults.Options), JsonDefaults.Options)!;
            other.Members[0].Name = name; other.Members[0].Id = HelperRuntimeValidation.MemberId(other.Members[0]);
            other.BindingId = HelperRuntimeValidation.BindingId(other);
            catalogs.Add(other);
        }
        var staged = await ClrRuntimeAttach.PrepareAsync(catalogs, fixture.ProviderFiles, fixture.Target,
            638000000000000000, Environment.ProcessId, fixture.ComponentsRoot, fixture.CacheRoot);
        var files = Directory.GetFiles(Path.Combine(staged.Folder, "bindings"), "*.runtime.json").Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["catalog-0002.runtime.json", "catalog-0003.runtime.json", "catalog.runtime.json"], files.Select(Path.GetFileName));
        var restored = files.Select(file => JsonSerializer.Deserialize<RuntimeBindingCatalog>(File.ReadAllText(file), JsonDefaults.Options)!.BindingId);
        Assert.Equal(catalogs.Select(catalog => catalog.BindingId).Order(), restored.Order());
        string[] manifest = (await File.ReadAllTextAsync(Path.Combine(staged.Folder, "attach-manifest.txt"))).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(1 + 4 + catalogs.Count, manifest.Length);
        Assert.Equal(staged, await ClrRuntimeAttach.PrepareAsync(catalogs, fixture.ProviderFiles, fixture.Target,
            638000000000000000, Environment.ProcessId, fixture.ComponentsRoot, fixture.CacheRoot));
        await Assert.ThrowsAsync<ArgumentException>(() => ClrRuntimeAttach.PrepareAsync([fixture.Catalog, fixture.Catalog], fixture.ProviderFiles, fixture.Target,
            638000000000000000, Environment.ProcessId, fixture.ComponentsRoot, fixture.CacheRoot));
    }

    [Fact]
    public async Task Physical_path_reopens_the_same_staged_bytes_without_a_device_prefix()
    {
        string directory = Path.Combine(root, "path with spaces"); Directory.CreateDirectory(directory);
        string logicalPath = Path.Combine(directory, "bootstrap fixture.bin");
        byte[] original = Encoding.UTF8.GetBytes("physical runtime path fixture");
        await File.WriteAllBytesAsync(logicalPath, original);

        string physicalPath = ClrRuntimeAttach.PhysicalPath(logicalPath);

        Assert.True(Path.IsPathFullyQualified(physicalPath));
        Assert.False(physicalPath.StartsWith(@"\\?\", StringComparison.Ordinal));
        Assert.Equal(original, await File.ReadAllBytesAsync(physicalPath));
        Assert.Equal(physicalPath, ClrRuntimeAttach.PhysicalPath(physicalPath));
        Assert.Equal(original, await File.ReadAllBytesAsync(logicalPath));
    }

    [Fact]
    public async Task Already_cancelled_preparation_does_not_publish_a_runtime()
    {
        var fixture = await FixtureAsync();
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Prepare(fixture, cancelled.Token));
        Assert.Empty(PublishedRuntimeFolders(fixture));
    }

    private async Task<Fixture> FixtureAsync()
    {
        string game = Path.Combine(root, "game"), provider = Path.Combine(root, "provider"), components = Path.Combine(root, "components");
        Directory.CreateDirectory(game); Directory.CreateDirectory(provider); Directory.CreateDirectory(components);
        string target = Path.Combine(game, "Terraria.exe");
        await File.WriteAllTextAsync(target, "staging test does not inspect or run this fixture");
        await File.WriteAllTextAsync(target + ".config", "original config");
        var field = new RuntimeMemberDescriptor { Module = "Terraria.exe", DeclaringType = "Terraria.Main", Name = "myPlayer",
            Kind = RuntimeMemberKind.Field, ValueType = "System.Int32", IsStatic = true };
        field.Id = HelperRuntimeValidation.MemberId(field);
        var catalog = new RuntimeBindingCatalog { Runtime = HelperRuntimeKind.ClrFramework,
            Modules = [new() { RelativePath = "Terraria.exe", Sha256 = HelperRuntimeValidation.TerrariaAssemblySha256 }], Members = [field] };
        catalog.BindingId = HelperRuntimeValidation.BindingId(catalog);
        HelperRuntimeValidation.Validate(catalog);
        var providers = new List<ProjectFile>();
        foreach (string name in HelperRuntimeProviderStore.RequiredFiles("ClrFramework"))
        {
            byte[] bytes = Encoding.UTF8.GetBytes("owned fake provider " + name);
            string source = Path.Combine(provider, name); await File.WriteAllBytesAsync(source, bytes);
            providers.Add(new() { RelativePath = "helpers/" + new string('a', 64) + "/runtime-provider/ClrFramework/" + name,
                StoredPath = source, Size = bytes.LongLength, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) });
        }
        var componentFiles = new List<HelperRuntimeProviderFile>();
        foreach (string name in ComponentNames)
        {
            byte[] bytes = Encoding.UTF8.GetBytes("owned fake attach component " + name);
            await File.WriteAllBytesAsync(Path.Combine(components, name), bytes);
            componentFiles.Add(new(name, Convert.ToHexString(SHA256.HashData(bytes)), bytes.LongLength));
        }
        await WriteComponentsManifest(components, componentFiles);
        return new(catalog, providers, target, game, components, Path.Combine(root, "private-cache"));
    }

    private static Task WriteComponentsManifest(string directory, IReadOnlyList<HelperRuntimeProviderFile> files) =>
        File.WriteAllTextAsync(Path.Combine(directory, "components.json"), JsonSerializer.Serialize(new ComponentManifest(1, files), JsonDefaults.Options));
    private static Task<PreparedClrRuntimeAttach> Prepare(Fixture fixture, CancellationToken cancellation = default) =>
        ClrRuntimeAttach.PrepareAsync(fixture.Catalog, fixture.ProviderFiles, fixture.Target,
            638000000000000000, Environment.ProcessId, fixture.ComponentsRoot, fixture.CacheRoot, cancellation);
    private static string[] PublishedRuntimeFolders(Fixture fixture) => Directory.Exists(fixture.CacheRoot)
        ? Directory.GetFiles(fixture.CacheRoot, "attach-manifest.txt", SearchOption.AllDirectories) : [];
    private sealed record ComponentManifest(int SchemaVersion, IReadOnlyList<HelperRuntimeProviderFile> Files);
    private sealed record Fixture(RuntimeBindingCatalog Catalog, IReadOnlyList<ProjectFile> ProviderFiles, string Target,
        string GameDirectory, string ComponentsRoot, string CacheRoot);

    public void Dispose()
    {
        string actual = Path.GetFullPath(root);
        string expected = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.ClrAttachTests"));
        if (Path.GetDirectoryName(actual) == expected && Directory.Exists(actual)) Directory.Delete(actual, recursive: true);
    }
}
