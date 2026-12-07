using System.Diagnostics;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.Core;
using Xunit;
using Xunit.Abstractions;

namespace TrainerStudio.AppTests;

public sealed class RuntimeBindingRebinderTests(ITestOutputHelper output) : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "TrainerStudio.RuntimeRebinding", Guid.NewGuid().ToString("N"));
    private string Game => Path.Combine(directory, "Game.dll");
    private string Executable => Path.Combine(directory, "Game.exe");
    private const string Original = "namespace Game; public class Player { public int health; public int gone; public int Heal(int amount) => amount; public int Gone() => 0; }";
    private const string Updated = "namespace Game; public class Padding { public long first; public void Earlier() { } } public class Player { public int inserted; public int health; public void Earlier() {} public int Heal(int amount) => amount + 1; public float Heal(float amount) => amount; }";

    [Fact]
    public async Task Rebinds_only_used_members_and_translates_tokens_without_rebuilding_the_helper()
    {
        var source = Fixture();
        var health = source.Members.Single(member => member.Name == "health");
        var heal = source.Members.Single(member => member.Name == "Heal");
        Compile(Updated);
        var watch = Stopwatch.StartNew();
        var refreshed = await RuntimeBindingRebinder.RefreshAsync(source, Executable, [health.Id, heal.Id]);
        output.WriteLine($"Changed-build refresh: {watch.Elapsed.TotalMilliseconds:F1} ms; {refreshed.Catalog.Members.Count} used members.");
        HelperRuntimeValidation.Validate(refreshed.Catalog);
        Assert.Equal(2, refreshed.Catalog.Members.Count);
        Assert.NotEqual(source.BindingId, refreshed.Catalog.BindingId);
        Assert.All(refreshed.Catalog.Members, current => Assert.NotEqual(source.Members.Single(old => old.Name == current.Name).MetadataToken, current.MetadataToken));
        Assert.DoesNotContain(refreshed.Catalog.Members, member => member.Name == "gone");
        Assert.False(refreshed.RequiresRuntimeValidation);
        var request = new RuntimeMemberRequest { BindingId = source.BindingId, MemberId = health.Id,
            HookMemberId = heal.Id, Operation = RuntimeMemberOperation.SetAfterMethod,
            Target = new() { Path = [new() { MemberId = health.Id }, new() { IndexMemberId = health.Id },
                new() { KeyMemberId = health.Id, KeyValue = RuntimeValue.From(1) }] }, Arguments = [RuntimeValue.From(10)] };
        var translated = refreshed.RemapRequest(request);
        Assert.Equal(refreshed.Catalog.BindingId, translated.BindingId);
        Assert.Equal(refreshed.MemberIds[health.Id], translated.MemberId);
        Assert.Equal(refreshed.MemberIds[heal.Id], translated.HookMemberId);
        Assert.Equal(refreshed.MemberIds[health.Id], translated.Target!.Path[0].MemberId);
        Assert.Equal(refreshed.MemberIds[health.Id], translated.Target.Path[1].IndexMemberId);
        Assert.Equal(refreshed.MemberIds[health.Id], translated.Target.Path[2].KeyMemberId);
        Assert.Equal(health.Id, request.Target!.Path[0].MemberId);
        Assert.Equal(source.BindingId, request.BindingId);
    }

    [Theory]
    [InlineData("public float health;")]
    [InlineData("public static int health;")]
    [InlineData("public readonly int health;")]
    [InlineData("[System.ThreadStatic] public static int health;")]
    [InlineData("public int renamed;")]
    public async Task Rejects_changed_field_contracts(string declaration)
    {
        var source = Fixture(); var member = source.Members.Single(member => member.Name == "health");
        Compile("namespace Game; public class Player { " + declaration + " }");
        await Assert.ThrowsAsync<InvalidOperationException>(() => RuntimeBindingRebinder.RefreshAsync(source, Executable, [member.Id]));
    }

    [Fact]
    public async Task Rejects_changed_method_parameters_and_missing_declared_dependencies()
    {
        var source = Fixture(); var member = source.Members.Single(member => member.Name == "Heal");
        Compile("namespace Game; public class Player { public int Heal(long amount) => 0; }");
        await Assert.ThrowsAsync<InvalidOperationException>(() => RuntimeBindingRebinder.RefreshAsync(source, Executable, [member.Id]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => RuntimeBindingRebinder.RefreshAsync(source, Executable, [new string('A', 64)]));
    }

    [Fact]
    public async Task A_new_unsupported_overload_does_not_hide_the_existing_exact_signature()
    {
        var source = Fixture(); var heal = source.Members.Single(member => member.Name == "Heal");
        Compile("namespace Game; public class Player { public unsafe int Heal(delegate* unmanaged<void> callback) => 0; public int Heal(int amount) => amount; }", allowUnsafe: true);
        var refreshed = await RuntimeBindingRebinder.RefreshAsync(source, Executable, [heal.Id]);
        Assert.Equal("System.Int32", Assert.Single(Assert.Single(refreshed.Catalog.Members).ParameterTypes));
        Assert.NotEqual(heal.MetadataToken, Assert.Single(refreshed.Catalog.Members).MetadataToken);
    }

    [Fact]
    public async Task Cached_bindings_are_isolated_and_every_module_invalidates_the_cache_even_with_restored_timestamps()
    {
        var source = Fixture(); var member = source.Members.Single(member => member.Name == "health");
        string dependency = Path.Combine(directory, "runtime.dat");
        File.WriteAllBytes(dependency, [1, 2, 3]);
        source.Modules.Add(new() { RelativePath = "runtime.dat", Sha256 = Hash(dependency) });
        source.BindingId = HelperRuntimeValidation.BindingId(source);
        Compile(Updated);
        var first = await RuntimeBindingRebinder.RefreshAsync(source, Executable, [member.Id]);
        first.Catalog.Members[0].Name = "poisoned";
        var watch = Stopwatch.StartNew();
        var second = await RuntimeBindingRebinder.RefreshAsync(source, Executable, [member.Id]);
        output.WriteLine($"Warm refresh including current input hashes: {watch.Elapsed.TotalMilliseconds:F1} ms.");
        Assert.True(second.CacheHit); Assert.Equal("health", second.Catalog.Members[0].Name);
        DateTime oldTime = File.GetLastWriteTimeUtc(dependency);
        File.WriteAllBytes(dependency, [3, 2, 1]); File.SetLastWriteTimeUtc(dependency, oldTime);
        var changed = await RuntimeBindingRebinder.RefreshAsync(source, Executable, [member.Id]);
        Assert.False(changed.CacheHit); Assert.NotEqual(second.InputIdentity, changed.InputIdentity);
        Assert.NotEqual(second.Catalog.BindingId, changed.Catalog.BindingId);
        File.WriteAllText(Executable, "different executable");
        var executableChanged = await RuntimeBindingRebinder.RefreshAsync(source, Executable, [member.Id]);
        Assert.NotEqual(changed.InputIdentity, executableChanged.InputIdentity);
        Assert.NotEqual(changed.ExecutableSha256, executableChanged.ExecutableSha256);
    }

    [Fact]
    public async Task Batch_scope_holds_exact_files_and_releases_them_after_disposal()
    {
        var source = Fixture(); var members = source.Members.Where(member => member.Name is "health" or "Heal").ToArray();
        using (var scope = new RuntimeBindingRefreshScope())
        {
            foreach (var member in members) await RuntimeBindingRebinder.RefreshAsync(source, Executable, [member.Id], scope: scope);
            Assert.Throws<IOException>(() => { using var forbidden = new FileStream(Game, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); });
            Assert.Throws<IOException>(() => { using var forbidden = new FileStream(Executable, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); });
        }
        using var released = new FileStream(Game, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        Assert.True(released.CanWrite);
    }

    [Fact]
    public async Task Refreshed_target_identity_matches_the_existing_composite_fingerprint()
    {
        var source = Fixture(); var member = source.Members.Single(member => member.Name == "health");
        File.WriteAllText(Path.Combine(directory, "UnityPlayer.dll"), "unity player");
        File.WriteAllText(Path.Combine(directory, "GameAssembly.dll"), "native code");
        var expected = await BuildFingerprint.ComputeAsync(Executable);
        var refreshed = await RuntimeBindingRebinder.RefreshAsync(source, Executable, [member.Id]);
        Assert.Equal(expected, refreshed.TargetFingerprint);
        Assert.NotEqual(refreshed.ExecutableSha256, refreshed.TargetFingerprint);
        File.WriteAllText(Path.Combine(directory, "GameAssembly.dll"), "updated code");
        var changed = await RuntimeBindingRebinder.RefreshAsync(source, Executable, [member.Id]);
        Assert.Equal(await BuildFingerprint.ComputeAsync(Executable), changed.TargetFingerprint);
        Assert.NotEqual(refreshed.TargetFingerprint, changed.TargetFingerprint);
        Assert.NotEqual(refreshed.InputIdentity, changed.InputIdentity);
    }

    [Fact]
    public async Task Batch_catalog_loading_pins_and_reuses_the_verified_source()
    {
        var source = Fixture(); var member = source.Members.Single(member => member.Name == "health");
        string catalogPath = Path.Combine(directory, "Game.runtime.json");
        await File.WriteAllTextAsync(catalogPath, JsonSerializer.Serialize(source, JsonDefaults.Options));
        var file = new ProjectFile { StoredPath = catalogPath, RelativePath = "Game.runtime.json", Sha256 = Hash(catalogPath), Size = new FileInfo(catalogPath).Length };
        var assets = new ScriptAssetContext([file], true);
        using (var scope = new RuntimeBindingRefreshScope())
        {
            var first = await scope.LoadBindingAsync(assets, source.BindingId);
            Assert.Same(first, await scope.LoadBindingAsync(assets, source.BindingId));
            var refreshed = await RuntimeBindingRebinder.RefreshAsync(first, Executable, [member.Id], scope: scope);
            Assert.Equal(member.Id, Assert.Single(refreshed.Catalog.Members).Id);
            Assert.Throws<IOException>(() => { using var writer = File.OpenWrite(catalogPath); });
            await Assert.ThrowsAsync<InvalidOperationException>(() => scope.LoadBindingAsync(new ScriptAssetContext([], true), source.BindingId));
        }
        await File.WriteAllTextAsync(catalogPath, "changed");
        using var next = new RuntimeBindingRefreshScope();
        await Assert.ThrowsAsync<InvalidOperationException>(() => next.LoadBindingAsync(assets, source.BindingId));
    }

    [Fact]
    public async Task Mutating_a_loaded_source_dto_cannot_poison_the_batch_cache()
    {
        var source = Fixture(); string originalBinding = source.BindingId;
        var health = source.Members.Single(member => member.Name == "health");
        var heal = source.Members.Single(member => member.Name == "Heal");
        string catalogPath = Path.Combine(directory, "Game.runtime.json");
        await File.WriteAllTextAsync(catalogPath, JsonSerializer.Serialize(source, JsonDefaults.Options));
        var file = new ProjectFile { StoredPath = catalogPath, RelativePath = "Game.runtime.json", Sha256 = Hash(catalogPath), Size = new FileInfo(catalogPath).Length };
        var assets = new ScriptAssetContext([file], true);
        using var scope = new RuntimeBindingRefreshScope();
        var loaded = await scope.LoadBindingAsync(assets, originalBinding);
        loaded.Members.Single(member => member.Name == "health").Name = "gone";
        loaded.Members.Single(member => member.Name == "Heal").ParameterTypes[0] = "System.String";
        loaded.Modules[0].RelativePath = "missing.dll";
        loaded.Runtime = HelperRuntimeKind.ClrFramework;
        loaded.BindingId = new string('B', 64);
        loaded.Members.Clear();
        var second = await scope.LoadBindingAsync(assets, originalBinding);
        var refreshed = await RuntimeBindingRebinder.RefreshAsync(second, Executable, [health.Id, heal.Id], scope: scope);
        Assert.Equal(originalBinding, refreshed.SourceBindingId);
        Assert.Equal(HelperRuntimeKind.UnityMono, refreshed.Catalog.Runtime);
        Assert.Equal("Game.dll", Assert.Single(refreshed.Catalog.Modules).RelativePath);
        Assert.Contains(refreshed.Catalog.Members, member => member.Name == "health");
        Assert.Equal("System.Int32", Assert.Single(refreshed.Catalog.Members.Single(member => member.Name == "Heal").ParameterTypes));
    }

    [Fact]
    public async Task A_request_cannot_escape_the_published_dependency_subset()
    {
        var source = Fixture(); var health = source.Members.Single(member => member.Name == "health");
        var gone = source.Members.Single(member => member.Name == "gone");
        var refreshed = await RuntimeBindingRebinder.RefreshAsync(source, Executable, [health.Id]);
        Assert.Throws<InvalidOperationException>(() => refreshed.RemapRequest(new() { BindingId = source.BindingId,
            Operation = RuntimeMemberOperation.ReadField, MemberId = gone.Id }));
        Assert.Throws<InvalidOperationException>(() => refreshed.RemapRequest(new() { BindingId = new string('B', 64),
            Operation = RuntimeMemberOperation.ReadField, MemberId = health.Id }));
    }

    [Fact]
    public async Task Il2cpp_descriptions_still_require_live_validation_on_cache_hits()
    {
        var source = Fixture(); var health = source.Members.Single(member => member.Name == "health");
        source.Runtime = HelperRuntimeKind.UnityIl2Cpp;
        File.WriteAllText(Path.Combine(directory, "GameAssembly.dll"), "native fixture");
        File.WriteAllText(Path.Combine(directory, "global-metadata.dat"), "metadata fixture");
        source.Modules = [new() { RelativePath = "GameAssembly.dll", Sha256 = Hash(Path.Combine(directory, "GameAssembly.dll")) },
            new() { RelativePath = "global-metadata.dat", Sha256 = Hash(Path.Combine(directory, "global-metadata.dat")) }];
        source.BindingId = HelperRuntimeValidation.BindingId(source);
        var first = await RuntimeBindingRebinder.RefreshAsync(source, Executable, [health.Id]);
        var second = await RuntimeBindingRebinder.RefreshAsync(source, Executable, [health.Id]);
        Assert.True(first.RequiresRuntimeValidation); Assert.True(second.RequiresRuntimeValidation); Assert.True(second.CacheHit);
        Assert.Equal(health.Id, first.MemberIds[health.Id]);
        Assert.Equal(2, first.Catalog.Modules.Count);
    }

    [Fact]
    public async Task Rejects_pinned_providers_dynamic_members_and_duplicate_module_names()
    {
        var source = Fixture(); var member = source.Members.Single(member => member.Name == "health");
        Directory.CreateDirectory(Path.Combine(directory, "copy")); File.Copy(Game, Path.Combine(directory, "copy", "Game.dll"));
        source.Modules.Add(new() { RelativePath = "copy/Game.dll", Sha256 = Hash(Game) }); source.BindingId = HelperRuntimeValidation.BindingId(source);
        await Assert.ThrowsAsync<InvalidOperationException>(() => RuntimeBindingRebinder.RefreshAsync(source, Executable, [member.Id]));
        member.Module = "TrainerStudio.Runtime"; member.Id = HelperRuntimeValidation.MemberId(member); source.BindingId = HelperRuntimeValidation.BindingId(source);
        await Assert.ThrowsAsync<NotSupportedException>(() => RuntimeBindingRebinder.RefreshAsync(source, Executable, [member.Id]));
        // Barotrauma's provider is still verified per build; Terraria's is refreshed (see below).
        member.Module = "Barotrauma.dll"; member.Id = HelperRuntimeValidation.MemberId(member);
        source.Runtime = HelperRuntimeKind.Barotrauma;
        source.Modules = [new() { RelativePath = "Barotrauma.dll", Sha256 = HelperRuntimeValidation.BarotraumaAssemblySha256 }];
        source.BindingId = HelperRuntimeValidation.BindingId(source);
        await Assert.ThrowsAsync<NotSupportedException>(() => RuntimeBindingRebinder.RefreshAsync(source, Executable, [member.Id]));
    }

    private const string Terraria = "namespace Terraria; public class Main { public static bool gameMenu; public static int netMode; public static Player[] player; public static int myPlayer; public static int unused; } " +
        "public class Player { public bool active; public int statLife; public void ResetEffects() { } }";
    private const string TerrariaUpdate = "namespace Terraria; public class Added { public int a; public void B() { } } public class Main { public static int added; public static bool gameMenu; public static int netMode; public static Player[] player; public static int myPlayer; } " +
        "public class Player { public float added; public bool active; public void Added() { } public int statLife; public void ResetEffects() { } }";

    [Fact]
    public async Task Terraria_catalogs_refresh_by_signature_and_carry_their_world_and_player_context()
    {
        string terraria = Path.Combine(directory, "Terraria.exe");
        Directory.CreateDirectory(directory);
        Compile(Terraria, output: terraria, name: "Terraria");
        var source = new RuntimeBindingCatalog { Runtime = HelperRuntimeKind.ClrFramework, Modules = [new() { RelativePath = "Terraria.exe", Sha256 = Hash(terraria) }] };
        using (var input = File.OpenRead(terraria))
        using (var pe = new PEReader(input))
        {
            var metadata = pe.GetMetadataReader();
            foreach (var typeHandle in metadata.TypeDefinitions)
            {
                var type = metadata.GetTypeDefinition(typeHandle); string owner = metadata.GetString(type.Namespace) + "." + metadata.GetString(type.Name);
                if (owner is not ("Terraria.Main" or "Terraria.Player")) continue;
                foreach (var handle in type.GetFields())
                {
                    var field = metadata.GetFieldDefinition(handle); string name = metadata.GetString(field.Name);
                    source.Members.Add(new() { Module = "Terraria.exe", DeclaringType = owner, Name = name, Kind = RuntimeMemberKind.Field,
                        IsStatic = owner == "Terraria.Main", ValueType = name switch { "gameMenu" or "active" => "System.Boolean", "player" => "Terraria.Player[]", _ => "System.Int32" },
                        MetadataToken = MetadataTokens.GetToken(handle) });
                }
                foreach (var handle in type.GetMethods())
                    if (metadata.GetString(metadata.GetMethodDefinition(handle).Name) == "ResetEffects")
                        source.Members.Add(new() { Module = "Terraria.exe", DeclaringType = owner, Name = "ResetEffects", Kind = RuntimeMemberKind.Method,
                            ValueType = "System.Void", MetadataToken = MetadataTokens.GetToken(handle) });
            }
        }
        foreach (var member in source.Members) member.Id = HelperRuntimeValidation.MemberId(member);
        source.BindingId = HelperRuntimeValidation.BindingId(source);
        HelperRuntimeValidation.Validate(source);
        var life = source.Members.Single(member => member.Name == "statLife");
        var reset = source.Members.Single(member => member.Name == "ResetEffects");

        Compile(TerrariaUpdate, output: terraria, name: "Terraria");
        var refreshed = await RuntimeBindingRebinder.RefreshAsync(source, terraria, [life.Id, reset.Id]);
        HelperRuntimeValidation.Validate(refreshed.Catalog);
        Assert.Equal(HelperRuntimeKind.ClrFramework, refreshed.Catalog.Runtime);
        Assert.Equal(Hash(terraria), Assert.Single(refreshed.Catalog.Modules).Sha256);
        Assert.Equal(["ResetEffects", "active", "gameMenu", "myPlayer", "netMode", "player", "statLife"],
            refreshed.Catalog.Members.Select(member => member.Name).Order(StringComparer.Ordinal));
        Assert.All(refreshed.Catalog.Members, current => Assert.NotEqual(source.Members.Single(old => old.Name == current.Name).MetadataToken, current.MetadataToken));
        Assert.Equal(refreshed.MemberIds[life.Id], refreshed.Catalog.Members.Single(member => member.Name == "statLife").Id);
        Assert.False(refreshed.RequiresRuntimeValidation);

        Compile(TerrariaUpdate.Replace("public int statLife;", "public long statLife;"), output: terraria, name: "Terraria");
        await Assert.ThrowsAsync<InvalidOperationException>(() => RuntimeBindingRebinder.RefreshAsync(source, terraria, [life.Id, reset.Id]));
    }

    [Fact]
    public async Task Cancellation_does_not_publish_a_partial_catalog_or_hold_files()
    {
        var source = Fixture(); var health = source.Members.Single(member => member.Name == "health");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RuntimeBindingRebinder.RefreshAsync(source, Executable, [health.Id], cancelled.Token));
        using var writable = new FileStream(Game, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        Assert.True(writable.CanWrite);
    }

    [Fact]
    public async Task An_explicit_deadline_stops_waiting_without_accepting_partial_bindings()
    {
        var source = Fixture(); var health = source.Members.Single(member => member.Name == "health");
        using var scope = new RuntimeBindingRefreshScope();
        await scope.EnterAsync(CancellationToken.None);
        try
        {
            await Assert.ThrowsAsync<TimeoutException>(() => RuntimeBindingRebinder.RefreshAsync(source, Executable, [health.Id],
                budget: TimeSpan.FromMilliseconds(25), scope: scope));
        }
        finally { scope.Exit(); }
        var retry = await RuntimeBindingRebinder.RefreshAsync(source, Executable, [health.Id], scope: scope);
        Assert.Single(retry.Catalog.Members);
        HelperRuntimeValidation.Validate(retry.Catalog);
    }

    private RuntimeBindingCatalog Fixture()
    {
        Directory.CreateDirectory(directory); File.WriteAllText(Executable, "fixture executable"); Compile(Original);
        var catalog = new RuntimeBindingCatalog { Runtime = HelperRuntimeKind.UnityMono,
            Modules = [new() { RelativePath = "Game.dll", Sha256 = Hash(Game) }] };
        using var input = File.OpenRead(Game); using var pe = new PEReader(input); var metadata = pe.GetMetadataReader();
        var player = metadata.GetTypeDefinition(metadata.TypeDefinitions.Single(handle => metadata.GetString(metadata.GetTypeDefinition(handle).Name) == "Player"));
        foreach (var handle in player.GetFields())
        {
            var field = metadata.GetFieldDefinition(handle);
            catalog.Members.Add(new() { Module = "Game.dll", DeclaringType = "Game.Player", Name = metadata.GetString(field.Name),
                Kind = RuntimeMemberKind.Field, ValueType = "System.Int32", MetadataToken = MetadataTokens.GetToken(handle) });
        }
        foreach (var handle in player.GetMethods())
        {
            var method = metadata.GetMethodDefinition(handle); if (metadata.GetString(method.Name) != "Heal") continue;
            catalog.Members.Add(new() { Module = "Game.dll", DeclaringType = "Game.Player", Name = "Heal", Kind = RuntimeMemberKind.Method,
                ValueType = "System.Int32", ParameterTypes = ["System.Int32"], MetadataToken = MetadataTokens.GetToken(handle) });
        }
        foreach (var member in catalog.Members) member.Id = HelperRuntimeValidation.MemberId(member);
        catalog.BindingId = HelperRuntimeValidation.BindingId(catalog); return catalog;
    }
    private void Compile(string source, bool allowUnsafe = false, string? output = null, string name = "Game")
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path));
        var result = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true, allowUnsafe: allowUnsafe)).Emit(output ?? Game);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
    }
    private static string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
    public void Dispose()
    {
        string actual = Path.GetFullPath(directory), parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.RuntimeRebinding"));
        if (Path.GetDirectoryName(actual) == parent && Directory.Exists(actual)) Directory.Delete(actual, recursive: true);
    }
}
