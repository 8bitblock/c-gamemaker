using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.TrainerWorker;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class Il2CppRuntimeAttachTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.Il2CppAttachTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Compact_catalog_keeps_every_member_signature_in_one_line()
    {
        var catalog = Catalog();
        string[] lines = Encoding.UTF8.GetString(Il2CppRuntimeAttach.CatalogBytes(catalog)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal([Il2CppRuntimeAttach.CatalogHeader, catalog.BindingId.ToUpperInvariant(), "2"], lines[0].Split('\t'));
        Assert.Equal(3, lines.Length);
        foreach (var member in catalog.Members)
        {
            string[] columns = lines.Single(line => line.StartsWith(member.Id.ToUpperInvariant() + "\t", StringComparison.Ordinal)).Split('\t');
            Assert.Equal([member.Module, member.DeclaringType, member.Name, member.Kind == RuntimeMemberKind.Field ? "F" : "M",
                member.IsStatic ? "1" : "0", member.IsReadOnly ? "1" : "0", member.ValueType, member.ParameterTypes.Count.ToString()], columns[1..9]);
            Assert.Equal(member.ParameterTypes, columns[9..]);
        }
    }

    [Fact]
    public async Task Staging_uses_the_private_cache_and_never_the_game_folder()
    {
        string game = Path.Combine(root, "game"), components = Path.Combine(root, "components"), cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(game); Directory.CreateDirectory(components);
        string executable = Path.Combine(game, "Game.exe"); await File.WriteAllBytesAsync(executable, [1, 2, 3]);
        byte[] runtime = [9, 8, 7, 6];
        await File.WriteAllBytesAsync(Path.Combine(components, Il2CppRuntimeAttach.RuntimeName), runtime);
        await File.WriteAllTextAsync(Path.Combine(components, "components.json"), JsonSerializer.Serialize(new { schemaVersion = 1,
            files = new[] { new { relativePath = Il2CppRuntimeAttach.RuntimeName, sha256 = Convert.ToHexString(SHA256.HashData(runtime)), size = runtime.Length } } }));
        var catalog = Catalog();

        var staged = await Il2CppRuntimeAttach.PrepareAsync(catalog, executable, 4242, 638000000000000000, components, cache);

        Assert.StartsWith(Path.Combine(cache, "4242-638000000000000000") + Path.DirectorySeparatorChar, staged.Folder, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(runtime, await File.ReadAllBytesAsync(staged.RuntimePath));
        var config = (await File.ReadAllLinesAsync(staged.ConfigPath)).Where(line => line.Length != 0).Select(line => line.Split('=', 2)).ToDictionary(pair => pair[0], pair => pair[1]);
        Assert.Equal(@"\\.\pipe\" + HelperRuntimeClient.PipeName(4242, 638000000000000000), config["pipe"]);
        Assert.Equal("4242", config["pid"]); Assert.Equal("638000000000000000", config["started"]);
        Assert.Equal(Il2CppRuntimeAttach.CatalogBytes(catalog), await File.ReadAllBytesAsync(config["catalog"]));
        Assert.Equal(["Game.exe"], Directory.GetFiles(game).Select(Path.GetFileName));

        // A changed component is refused rather than staged.
        await File.WriteAllBytesAsync(Path.Combine(components, Il2CppRuntimeAttach.RuntimeName), [1, 1, 1, 1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => Il2CppRuntimeAttach.PrepareAsync(catalog, executable, 4243, 638000000000000000, components, cache));
    }

    private static RuntimeBindingCatalog Catalog()
    {
        var catalog = new RuntimeBindingCatalog { Runtime = HelperRuntimeKind.UnityIl2Cpp, Modules = [new() { RelativePath = "GameAssembly.dll", Sha256 = new string('A', 64) }] };
        catalog.Members.Add(new() { Module = "Assembly-CSharp.dll", DeclaringType = "Assets.Scripts.Unity.UI_New.InGame.InGame", Name = "instance", Kind = RuntimeMemberKind.Field,
            IsStatic = true, ValueType = "Assets.Scripts.Unity.UI_New.InGame.InGame" });
        catalog.Members.Add(new() { Module = "Assembly-CSharp.dll", DeclaringType = "Assets.Scripts.Unity.Bridge.UnityToSimulation", Name = "CanPlaceTowerAt", Kind = RuntimeMemberKind.Method,
            ValueType = "System.Boolean", ParameterTypes = ["UnityEngine.Vector2", "Assets.Scripts.Models.Towers.TowerModel", "System.Int32", "Assets.Scripts.ObjectId"] });
        foreach (var member in catalog.Members) member.Id = HelperRuntimeValidation.MemberId(member);
        catalog.BindingId = HelperRuntimeValidation.BindingId(catalog);
        return catalog;
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
}
