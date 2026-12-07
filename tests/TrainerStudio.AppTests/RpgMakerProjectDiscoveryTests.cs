using System.IO;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class RpgMakerProjectDiscoveryTests : IDisposable
{
    private readonly NativeBinaryRecoveryTests.NativeFixture fixture = new();
    private string Executable => Path.Combine(fixture.Directory, "Adventure.exe");

    public RpgMakerProjectDiscoveryTests() => File.Copy(fixture.Path, Executable);
    public void Dispose() => fixture.Dispose();

    [Theory]
    [InlineData("www/", "rpg_core.js", "RPG Maker MV")]
    [InlineData("", "rmmz_core.js", "RPG Maker MZ")]
    public void NamedDefinitionsCarryTheirDatabaseIdsAndPortableLocations(string layout, string core, string engine)
    {
        Write(layout + "js/" + core, "");
        Write(layout + "data/System.json", """
            {"switches":["reserved","Opened gate",null,""],"variables":[null,"","潜水時間"],
             "elements":["","Fire"],"weaponTypes":["","Staff"]}
            """);
        Write(layout + "data/Items.json", """[null,null,{"id":2,"name":"Potion"},{"id":3,"name":"  "}]""");
        Write(layout + "data/MapInfos.json", """[null,{"id":1,"name":"Harbor"}]""");
        Write(layout + "data/CommonEvents.json", """[null,{"id":1,"name":"Honour guard","list":[{"code":355}]}]""");

        var catalog = Assert.IsType<EngineProjectCatalog>(RpgMakerProjectDiscovery.Read(Executable, default));

        Assert.Equal(engine, catalog.Engine);
        Assert.Equal(7, catalog.Entries.Count);
        Assert.Contains(new("Switch", "Opened gate", layout + "data/System.json#/switches/1", 1), catalog.Entries);
        Assert.Contains(new("Variable", "潜水時間", layout + "data/System.json#/variables/2", 2), catalog.Entries);
        Assert.Contains(new("Item", "Potion", layout + "data/Items.json#/2", 2), catalog.Entries);
        Assert.Contains(new("Map", "Harbor", layout + "data/MapInfos.json#/1", 1), catalog.Entries);
        Assert.Contains(new("Common event", "Honour guard", layout + "data/CommonEvents.json#/1", 1), catalog.Entries);
        Assert.Contains(new("Element", "Fire", layout + "data/System.json#/elements/1", 1), catalog.Entries);
        Assert.Contains(new("Weapon type", "Staff", layout + "data/System.json#/weaponTypes/1", 1), catalog.Entries);
        Assert.Empty(catalog.Notes);
    }

    [Fact]
    public void UnrelatedOrMixedRootsDoNotQualifyAsRpgMaker()
    {
        Write("data/System.json", "{}");
        Write("data/Actors.json", """[null,{"id":1,"name":"Mara"}]""");
        Write("www/js/rpg_core.js", "");
        Write("some-other-project/data/System.json", "{}");
        Write("some-other-project/js/rmmz_core.js", "");
        Assert.Null(RpgMakerProjectDiscovery.Read(Executable, default));
    }

    [Fact]
    public void MalformedAndOversizedFilesLeaveOtherTablesUsable()
    {
        Write("js/rpg_core.js", "");
        Write("data/System.json", "{");
        Write("data/Enemies.json", "{}");
        using (var oversized = File.OpenWrite(Write("data/States.json", ""))) oversized.SetLength(8 * 1024 * 1024 + 1);
        Write("data/Skills.json", """
            [null,{"id":"1","name":"Wrong type"},{"name":"Missing ID"},{"id":3,"name":false},
             {"id":-1,"name":"Negative ID"},{"id":5,"name":"Heal"}]
            """);
        Write("data/Plugins.json", "plugin data outside the stock database");

        var catalog = Assert.IsType<EngineProjectCatalog>(RpgMakerProjectDiscovery.Read(Executable, default));

        Assert.Equal(new EngineProjectEntry("Skill", "Heal", "data/Skills.json#/5", 5), Assert.Single(catalog.Entries));
        Assert.Contains(catalog.Notes, note => note.Contains("data/System.json"));
        Assert.Contains(catalog.Notes, note => note.Contains("data/Enemies.json"));
        Assert.Contains(catalog.Notes, note => note.Contains("data/States.json"));
        Assert.DoesNotContain(catalog.Notes, note => note.Contains("Plugins.json"));
    }

    [Fact]
    public void LargeTablesAreBoundedAndTheCallerCanCancel()
    {
        Write("js/rmmz_core.js", "");
        Write("data/System.json", JsonSerializer.Serialize(new { variables = Enumerable.Repeat("Named slot", 20_010) }));
        var catalog = Assert.IsType<EngineProjectCatalog>(RpgMakerProjectDiscovery.Read(Executable, default));
        Assert.Equal(20_000, catalog.Entries.Count);
        Assert.Equal(20_000, catalog.Entries[^1].Id);
        Assert.Contains(catalog.Notes, note => note.Contains("entry limit"));
        Assert.Throws<OperationCanceledException>(() => RpgMakerProjectDiscovery.Read(Executable, new CancellationToken(true)));
    }

    private string Write(string relative, string contents)
    {
        string path = Path.Combine(fixture.Directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
        return path;
    }
}
