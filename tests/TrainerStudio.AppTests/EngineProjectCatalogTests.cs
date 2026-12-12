using System.Text.Json;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class EngineProjectCatalogTests
{
    private static readonly EngineProjectCatalog Catalog = new("GameMaker",
    [
        new("Object", "obj_player", "data.win/OBJT/1", 1),
        new("Object", "obj_player_ship", "data.win/OBJT/12", 12),
        new("Room", "rm_player_home", "data.win/ROOM/1", 1),
        new("Sprite", "spr_enemy", "data.win/SPRT/12", 12)
    ], []);

    [Fact]
    public void SearchCombinesKindNameAndExactIdAndPreservesPagination()
    {
        Assert.Equal("obj_player", Assert.Single(Catalog.Find(" OBJECT player id:1 ")).Name);
        Assert.Equal("obj_player_ship", Assert.Single(Catalog.Find("player", kind: " object ", offset: 1, count: 1)).Name);
        Assert.Equal(2, Catalog.Find("id:12").Count);
        Assert.Equal(2, Catalog.Find("12").Count);
        Assert.Equal(4, Catalog.Find(" \t\n").Count);
        Assert.Empty(Catalog.Find("id:not-a-number"));
        Assert.Empty(Catalog.Find("player enemy"));
        Assert.Empty(Catalog.Find(offset: 20));
        Assert.Throws<ArgumentNullException>(() => Catalog.Find(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => Catalog.Find(offset: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Catalog.Find(count: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Catalog.Find(count: 501));
    }

    [Fact]
    public void ExactLookupsKeepAssetKindsSeparateAndReportMissingEntries()
    {
        Assert.Equal("obj_player", Catalog.GetById("object", 1).Name);
        Assert.Equal("rm_player_home", Catalog.GetById("Room", 1).Name);
        Assert.Equal(12, Catalog.GetByName("OBJECT", "obj_player_ship").RequireId());
        Assert.Equal("spr_enemy", Catalog.GetByLocation("data.win/SPRT/12").Name);
        Assert.Throws<KeyNotFoundException>(() => Catalog.GetByName("Object", "OBJ_PLAYER"));
        Assert.Throws<KeyNotFoundException>(() => Catalog.GetById("Sound", 1));
        Assert.Throws<KeyNotFoundException>(() => Catalog.GetByLocation("data.win/OBJT/999"));
        Assert.Throws<ArgumentOutOfRangeException>(() => Catalog.GetById("Room", -1));
        Assert.Throws<ArgumentException>(() => Catalog.GetByName("", "obj_player"));
        Assert.Equal([new("Object", 2), new("Room", 1), new EngineProjectKind("Sprite", 1)], Catalog.Kinds);
    }

    [Fact]
    public void DuplicateNamesRequireExactPackagedLocationAndDoNotSelectAnArbitraryResource()
    {
        var project = new EngineProjectCatalog("Godot",
        [
            new("Scene", "Player.tscn", "res://actors/Player.tscn"),
            new("Scene", "Player.tscn", "res://menu/Player.tscn.remap")
        ], []);
        Assert.Throws<InvalidOperationException>(() => project.GetByName("Scene", "Player.tscn"));
        var scene = project.GetByLocation("res://menu/Player.tscn.remap");
        Assert.Equal("res://menu/Player.tscn", scene.ResourcePath);
        Assert.Equal("res://menu/Player.tscn.remap", scene.Location);
        Assert.Throws<KeyNotFoundException>(() => project.GetByLocation(scene.ResourcePath));
        Assert.Throws<InvalidOperationException>(() => scene.RequireId());
        var duplicateIds = Catalog with { Entries = [Catalog.Entries[0], Catalog.Entries[0] with { Name = "other" }] };
        Assert.Throws<InvalidOperationException>(() => duplicateIds.GetById("Object", 1));
    }

    [Theory]
    [InlineData("res://sprites/player.png.import", "res://sprites/player.png")]
    [InlineData("res://actors/player.gd.remap", "res://actors/player.gd")]
    [InlineData("res://folder.remap/player.gd", "res://folder.remap/player.gd")]
    [InlineData("data.win/OBJT/1", "data.win/OBJT/1")]
    [InlineData("content.remap", "content.remap")]
    public void ResourcePathsNormalizeOnlyGodotMetadataSuffixes(string location, string expected)
    {
        var entry = new EngineProjectEntry("Resource", "player", location);
        Assert.Equal(expected, entry.ResourcePath);
    }

    [Fact]
    public void EnginePathsRemainDistinctFromArchiveLocationsAcrossSerialization()
    {
        var entry = new EngineProjectEntry("Script", "player.nut", "game/pak01_dir.vpk!/scripts/vscripts/player.nut")
            { EnginePath = "scripts/vscripts/player.nut" };
        var project = new EngineProjectCatalog("Source", [entry], []);
        Assert.Equal(entry, project.GetByResourcePath("scripts/vscripts/player.nut"));
        Assert.Equal(entry, Assert.Single(project.Find("scripts/vscripts/player.nut")));
        var restored = JsonSerializer.Deserialize<EngineProjectCatalog>(JsonSerializer.Serialize(project, JsonDefaults.Options), JsonDefaults.Options)!;
        Assert.Equal(entry.EnginePath, Assert.Single(restored.Entries).ResourcePath);
        Assert.Equal(entry.Location, restored.GetByResourcePath(entry.EnginePath).Location);
        Assert.Throws<KeyNotFoundException>(() => project.GetByResourcePath("Scripts/vscripts/player.nut"));
        Assert.Throws<ArgumentException>(() => project.GetByResourcePath(""));
        var duplicated = project with { Entries = [entry, entry with { Location = "game/pak02_dir.vpk!/scripts/vscripts/player.nut" }] };
        Assert.Throws<InvalidOperationException>(() => duplicated.GetByResourcePath(entry.EnginePath));
        Assert.Equal(entry, duplicated.GetByLocation(entry.Location));
    }

    [Fact]
    public void CapturedCatalogRemainsPortableAndDerivedFieldsDoNotChangeItsSerializedSchema()
    {
        string json = JsonSerializer.Serialize(Catalog, JsonDefaults.Options);
        Assert.DoesNotContain("resourcePath", json);
        Assert.DoesNotContain("kinds", json);
        var restored = JsonSerializer.Deserialize<EngineProjectCatalog>(json, JsonDefaults.Options)!;
        Assert.Equal(Catalog.Entries, restored.Entries);
        Assert.Equal(Catalog.Kinds, restored.Kinds);
        Assert.Equal(1, restored.GetByName("Object", "obj_player").RequireId());
    }

    [Fact]
    public void FullCatalogIterationAndIndexedLookupsSupportChainingAndWithClones()
    {
        Assert.Equal(4, Catalog.All().Count);
        Assert.Equal(2, Catalog.All(kind: "Object").Count);
        Assert.Equal(["obj_player", "obj_player_ship"], Catalog.SelectEntries(e => e.Name, kind: "Object"));
        Assert.Equal(["spr_enemy"], Catalog.WhereEntries(e => e.Name.StartsWith("spr_", StringComparison.Ordinal)).Select(e => e.Name).ToArray());

        var visited = new List<string>();
        var result = Catalog.ForEach((entry, index) => visited.Add($"{index}:{entry.Name}"), kind: "Object", query: "player");
        Assert.Equal(2, result.Count);
        Assert.Equal(["0:obj_player", "1:obj_player_ship"], visited);

        var updated = Catalog with
        {
            Entries = [..Catalog.Entries, new("Item", "itm_sword", "data.win/ITEM/99", 99)]
        };
        Assert.Equal(5, updated.All().Count);
        Assert.Equal("itm_sword", updated.GetById("Item", 99).Name);
        Assert.Throws<KeyNotFoundException>(() => Catalog.GetById("Item", 99));
    }
}

