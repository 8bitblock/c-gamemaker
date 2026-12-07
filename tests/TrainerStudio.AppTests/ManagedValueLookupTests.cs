using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ManagedValueLookupTests
{
    [Fact]
    public async Task ReadsGameConstantsAndEnumsWithoutExecutingTheGame()
    {
        using var fixture = new CompiledGame();
        string marker = Path.Combine(fixture.Directory, "must-not-exist.txt");
        string path = fixture.Compile("Terraria", $$"""
            using System;
            namespace Terraria {
                public static class Main {
                    static Main() { System.IO.File.WriteAllText({{SymbolDisplay.FormatLiteral(marker, true)}}, "executed"); }
                    public static Item[] inventory;
                    public static Mood CurrentMood;
                }
                public class Item { public int type; public int stack; public int netID; }
                public enum Mood : long { Unknown = -1, Ready = 0, InCombat = 71 }
            }
            namespace Terraria.ID {
                public static class ItemID {
                    public const short CopperCoin = 71, SilverCoin = 72, DifferentItem = 710;
                    public const short CopperAlias = 71;
                    public const ulong MaximumValue = ulong.MaxValue;
                    public static readonly int RuntimeOnly = 999;
                    public const float FloatingPoint = 71;
                    public const bool BooleanValue = true;
                    public const string Text = "71";
                }
            }
            """);
        var catalog = await ManagedGameDiscovery.DiscoverAsync(path);
        var lookup = new ManagedValueLookup(catalog);
        Assert.False(File.Exists(marker));
        Assert.Equal(8, lookup.Entries.Count);
        var coin = Assert.Single(lookup.Search("copper coin"));
        Assert.Equal("71", coin.Value);
        Assert.Equal("Copper Coin", coin.DisplayName);
        Assert.Equal("Terraria.ID.ItemID.CopperCoin", coin.QualifiedName);
        Assert.Equal("Terraria.dll", coin.Module);
        Assert.Equal("18446744073709551615", Assert.Single(lookup.Search("MaximumValue")).Value);
        Assert.Equal("-1", Assert.Single(lookup.Search("Unknown")).Value);
        Assert.DoesNotContain(lookup.Entries, entry => entry.Name is "RuntimeOnly" or "FloatingPoint" or "BooleanValue" or "Text" or "value__");

        var recipe = Assert.Single(catalog.Collections, collection => collection.Template.Recipe.FieldPath.Last().Name == "type").Template.Recipe;
        Assert.Contains(lookup.Resolve(recipe, "71"), entry => entry.DisplayName == "Copper Coin");
        Assert.Equal(2, lookup.Resolve(recipe, "71").Count);
        var stack = Assert.Single(catalog.Collections, collection => collection.Template.Recipe.FieldPath.Last().Name == "stack").Template.Recipe;
        Assert.Empty(lookup.Resolve(stack, "71"));
        var mood = Assert.Single(catalog.Candidates, candidate => candidate.Recipe.StaticField == "CurrentMood");
        Assert.Equal("In Combat", Assert.Single(lookup.Resolve(mood.Recipe, "71")).DisplayName);
    }

    [Fact]
    public void SearchMatchesNumericTokensExactlyAndAllowsCategoryAndModuleFilters()
    {
        var lookup = Lookup(
            Type("Terraria.dll", "Terraria.ID.ItemID", false, Constant("CopperCoin", "71"), Constant("Something", "710")),
            Type("Terraria.dll", "Terraria.ID.NPCID", false, Constant("Creature", "71")),
            Type("Other.dll", "Other.ID.ItemID", false, Constant("Unrelated", "71")));
        Assert.Equal(3, lookup.Search("71").Count());
        Assert.Equal("CopperCoin", Assert.Single(lookup.Search("71 ItemID Terraria.dll")).Name);
        Assert.Equal("CopperCoin", Assert.Single(lookup.Search("0x47", "Terraria.ID.ItemID")).Name);
        Assert.Equal("CopperCoin", Assert.Single(lookup.Search("+071 coin")).Name);
        Assert.Equal("CopperCoin", Assert.Single(lookup.Search("ItemID 0b_0100_0111", module: "Terraria.dll")).Name);
        Assert.Equal("CopperCoin", Assert.Single(lookup.Search("0x0_47 CopperCoin")).Name);
        Assert.Empty(lookup.Search("0b1002"));
        Assert.Equal("Unrelated", Assert.Single(lookup.Search("71", module: "other.DLL")).Name);
        Assert.Empty(lookup.Search("72"));
        Assert.Empty(lookup.Search("coin creature"));
    }

    [Fact]
    public void IdPagesKeepAliasesAndReturnTheLastPageAfterCatalogChanges()
    {
        var lookup = Lookup(Type("Game.dll", "Items", false, Enumerable.Range(0, 215)
            .Select(n => Constant("Item" + n, "1")).ToArray()));
        foreach (string query in new[] { "", "1", "Items", "Items 1" })
        {
            var page = lookup.SearchPage(query, 100);
            Assert.Equal(215, page.Total); Assert.Equal(100, page.Offset); Assert.Equal(100, page.Items.Count);
            var tail = lookup.SearchPage(query, int.MaxValue);
            Assert.Equal(200, tail.Offset); Assert.Equal(lookup.Entries.Skip(200), tail.Items);
        }
        var empty = lookup.SearchPage("missing", 100);
        Assert.Equal(0, empty.Total); Assert.Equal(0, empty.Offset); Assert.Empty(empty.Items);
    }

    [Theory]
    [InlineData("Terraria.Item", "type", "Terraria.ID.ItemID")]
    [InlineData("Terraria.Item", "netID", "Terraria.ID.ItemID")]
    [InlineData("Terraria.NPC", "type", "Terraria.ID.NPCID")]
    [InlineData("Terraria.NPC", "netID", "Terraria.ID.NPCID")]
    [InlineData("Terraria.Projectile", "type", "Terraria.ID.ProjectileID")]
    [InlineData("Terraria.Tile", "type", "Terraria.ID.TileID")]
    [InlineData("Terraria.Tile", "TileType", "Terraria.ID.TileID")]
    [InlineData("Terraria.Tile", "wall", "Terraria.ID.WallID")]
    [InlineData("Terraria.Tile", "WallType", "Terraria.ID.WallID")]
    public void KnownTerrariaFieldsUseTheirOwnIdGroup(string owner, string field, string idType)
    {
        var lookup = Lookup(Type("Terraria.exe", idType, false, Constant("NamedValue", "71")));
        var step = Field("Terraria.exe", owner, field);
        Assert.Equal(idType, lookup.GetContext(step)!.TypeName);
        Assert.Equal("Named Value", Assert.Single(lookup.Resolve(step, "71")).DisplayName);
        Assert.Empty(lookup.Resolve(step, "8888"));
        Assert.NotNull(lookup.GetContext(step));
        Assert.Empty(lookup.Resolve(step with { DeclaringModule = "Mod.dll" }, "71"));
        Assert.Empty(lookup.Resolve(step with { DeclaringType = "Other.Item" }, "71"));
        Assert.Empty(lookup.Resolve(step with { Name = "stack" }, "71"));
        Assert.Empty(lookup.Resolve(step with { FieldType = "System.Single" }, "71"));
    }

    [Fact]
    public void EnumResolutionPreservesSignedAndUnsignedValuesAndRefusesAmbiguousModules()
    {
        var lookup = Lookup(
            Type("Model.dll", "Game.State", true, Constant("None", "-1", "Game.State"), Constant("Maximum", "18446744073709551615", "Game.State")),
            Type("Model.dll", "Game.Player", false, new ManagedCatalogField("State", "State", "Game.State", false, false, false, false, "") { FieldTypeAssembly = "Model" }),
            Type("Other.dll", "Game.State", true, Constant("Unrelated", "71", "Game.State")));
        var step = Field("Model.dll", "Game.Player", "State", "Game.State");
        Assert.Equal("None", Assert.Single(lookup.Resolve(step, "-1")).Name);
        Assert.Equal("Maximum", Assert.Single(lookup.Resolve(step, "0xffffffffffffffff")).Name);
        string binaryMaximum = "0b" + string.Join('_', Enumerable.Repeat("1", 64));
        Assert.Equal("Maximum", Assert.Single(lookup.Search(binaryMaximum)).Name);
        Assert.Equal("Maximum", Assert.Single(lookup.Resolve(step, binaryMaximum)).Name);
        Assert.Null(lookup.GetContext(step with { DeclaringModule = "Unknown.dll" }));
        Assert.Empty(lookup.Resolve(step with { DeclaringModule = "Unknown.dll" }, "71"));
        Assert.Empty(lookup.Resolve(step with { FieldType = "System.Int32" }, "-1"));
        var enumCollection = new ManagedFieldRecipe { Module = "Game.dll", TypeName = "Globals", StaticField = "States",
            StaticFieldType = "Game.State[]", ValueKind = ValueKind.Int64, EnumTypeName = "Game.State",
            FieldPath = [new() { Kind = ManagedFieldStepKind.ArrayElement, ElementType = "Game.State", ElementModule = "Model.dll" }] };
        Assert.Equal("None", Assert.Single(lookup.Resolve(enumCollection, "-1")).Name);
        var unambiguous = Lookup(Type("Model.dll", "Game.State", true, Constant("None", "-1", "Game.State")));
        Assert.Equal("None", Assert.Single(unambiguous.Resolve(step with { DeclaringModule = "Game.dll" }, "-1")).Name);
    }

    [Fact]
    public void UnboundPrimitiveCollectionsAndUnknownIntegersDoNotGetItemLabels()
    {
        var lookup = Lookup(Type("Terraria.exe", "Terraria.ID.ItemID", false, Constant("CopperCoin", "71")));
        var recipe = new ManagedFieldRecipe { Module = "Terraria.exe", TypeName = "Terraria.Main", StaticField = "values",
            StaticFieldType = "System.Int32[]", ValueKind = ValueKind.Int32,
            FieldPath = [new() { Kind = ManagedFieldStepKind.ArrayElement, ElementType = "System.Int32", ElementModule = "Terraria.exe" }] };
        Assert.Null(lookup.GetContext(recipe));
        Assert.Empty(lookup.Resolve(recipe, "71"));
        Assert.Empty(lookup.Resolve(Field("Terraria.exe", "Terraria.Item", "type"), "not read"));
        Assert.Null(lookup.GetContext(new ManagedFieldRecipe { Module = "Terraria.exe", TypeName = "Terraria.Item",
            StaticField = "type", StaticFieldType = "System.Boolean", IsBoolean = true }));
    }

    [Fact]
    public void LiveEnumLabelsUseTheModuleDefiningTheEnum()
    {
        var lookup = Lookup(
            Type("Items.dll", "Game.Mode", true, Constant("Local", "71", "Game.Mode")),
            Type("Items.dll", "Item", false, new ManagedCatalogField("Mode", "Mode", "Game.Mode", false, false, false, false, "") { FieldTypeAssembly = "Items" }),
            Type("Shared.dll", "Game.Mode", true, Constant("External", "71", "Game.Mode")),
            Type("Terraria.exe", "Terraria.ID.ItemID", false, Constant("CopperCoin", "71")));
        var field = Field("Items.dll", "Item", "Mode", "Game.Mode");
        var live = new ManagedObjectField(field, "71") { EnumModule = "Shared.dll" };
        Assert.Equal("External", Assert.Single(lookup.Resolve(live)).Name);
        Assert.Empty(lookup.Resolve(live with { EnumModule = "NotInCatalog.dll" }));
        Assert.Equal("Local", Assert.Single(lookup.Resolve(new ManagedObjectField(field, "71"))).Name);
        Assert.Equal("CopperCoin", Assert.Single(lookup.Resolve(new ManagedObjectField(Field("Terraria.exe", "Terraria.Item", "type"), "71"))).Name);
    }

    [Fact]
    public void AnEmptyOrMissingEnumCannotBorrowAnotherModulesMember()
    {
        var named = Type("Named.dll", "Game.Mode", true, Constant("Named", "1", "Game.Mode"));
        var lookup = Lookup(named, Type("Empty.dll", "Game.Mode", true));
        var field = Field("Empty.dll", "State", "Mode", "Game.Mode");
        Assert.Empty(lookup.Resolve(field, "1"));
        Assert.Empty(lookup.Resolve(field with { DeclaringModule = "Third.dll" }, "1"));
        Assert.Empty(lookup.Resolve(new ManagedObjectField(field, "1") { EnumModule = "Empty.dll" }));
        var partial = Lookup(named);
        Assert.Empty(partial.Resolve(new ManagedObjectField(field, "1") { EnumModule = "Empty.dll" }));
        var duplicate = named with { Assembly = "ShadowAssembly", Fields = [Constant("Other", "1", "Game.Mode")] };
        Assert.Empty(Lookup(named, duplicate).Resolve(new ManagedObjectField(field, "1") { EnumModule = "Named.dll" }));
        var constants = Type("Named.dll", "Game.Mode", false, Constant("UnrelatedClassConstant", "1")) with { Assembly = "OtherAssembly" };
        Assert.Equal("Named", Assert.Single(Lookup(named, constants).Resolve(new ManagedObjectField(field, "1") { EnumModule = "Named.dll" })).Name);
        var collection = new ManagedFieldRecipe { Module = "Game.dll", TypeName = "State", StaticField = "Modes",
            StaticFieldType = "Game.Mode[]", EnumTypeName = "Game.Mode", FieldPath =
            [new() { Kind = ManagedFieldStepKind.ArrayElement, ElementType = "Game.Mode", ElementModule = "Empty.dll" }] };
        Assert.Empty(partial.Resolve(collection, "1"));
    }

    [Fact]
    public async Task CompiledEnumReferencesSelectTheirAssemblyForRootsFieldsAndInventoryKeys()
    {
        using var fixture = new CompiledGame();
        string shared = fixture.Compile("Shared", "namespace Game { public enum Mode { Foreign = 1 } }");
        var alias = MetadataReference.CreateFromFile(shared, new MetadataReferenceProperties(aliases: ["shared"]));
        string game = fixture.Compile("Model", """
            extern alias shared;
            namespace Game {
                public enum Mode { Local = 1 }
                public class Item { public shared::Game.Mode Key; public int Amount; }
                public static class Globals {
                    public static shared::Game.Mode Root;
                    public static Mode LocalRoot;
                    public static Item Current;
                    public static Item[] Inventory;
                }
            }
            """, alias);
        var catalog = await ManagedGameDiscovery.DiscoverAsync(game);
        var lookup = new ManagedValueLookup(catalog);
        var root = Assert.Single(catalog.Candidates, c => c.Recipe.StaticField == "Root").Recipe;
        var local = Assert.Single(catalog.Candidates, c => c.Recipe.StaticField == "LocalRoot").Recipe;
        var field = Assert.Single(catalog.Candidates, c => c.Recipe.StaticField == "Current" && c.Recipe.FieldPath.Last().Name == "Key").Recipe;
        var value = Assert.Single(catalog.Collections, c => c.Template.Recipe.FieldPath.Last().Name == "Key");
        var key = Assert.Single(value.Keys, k => k.Field.Name == "Key");
        Assert.Equal("Local", Assert.Single(lookup.Resolve(local, "1")).Name);
        Assert.All(new[] { root, field, value.Template.Recipe }, recipe => Assert.Equal("Foreign", Assert.Single(lookup.Resolve(recipe, "1")).Name));
        Assert.Equal("Foreign", Assert.Single(lookup.Resolve(key.Field, "1")).Name);
        var partial = new ManagedValueLookup(catalog with { Types = catalog.Types.Where(t => t.Assembly != "Shared").ToArray(), Truncated = true });
        Assert.Empty(partial.Resolve(root, "1")); Assert.Empty(partial.Resolve(key.Field, "1"));
        var legacy = Lookup(Type("Model.dll", "Game.Mode", true, Constant("Local", "1")), Type("Shared.dll", "Game.Mode", true, Constant("Foreign", "1")));
        Assert.Empty(legacy.Resolve(root, "1")); Assert.Empty(legacy.Resolve(key.Field, "1"));
    }

    private static ManagedValueLookup Lookup(params ManagedCatalogType[] types) => new(new([], types, [], [], false));
    private static ManagedCatalogType Type(string module, string name, bool isEnum, params ManagedCatalogField[] fields) =>
        new(Path.GetFileNameWithoutExtension(module), module, name, isEnum ? "System.Enum" : "System.Object", isEnum, isEnum, false, fields, [], []);
    private static ManagedCatalogField Constant(string name, string value, string type = "System.Int32") =>
        new(name, name, type, true, false, true, false, "") { ConstantValue = value };
    private static ManagedFieldStep Field(string module, string owner, string name, string type = "System.Int32") =>
        new() { DeclaringModule = module, DeclaringType = owner, Name = name, FieldType = type };

    private sealed class CompiledGame : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "TrainerStudio.ValueLookupTests." + Guid.NewGuid().ToString("N"));
        public CompiledGame() => System.IO.Directory.CreateDirectory(Directory);
        public string Compile(string name, string source, params MetadataReference[] additionalReferences)
        {
            string path = Path.Combine(Directory, name + ".dll");
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(file => MetadataReference.CreateFromFile(file)).Concat<MetadataReference>(additionalReferences);
            var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
            using var output = File.Create(path);
            var result = compilation.Emit(output);
            Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
            return path;
        }
        public void Dispose()
        {
            string full = Path.GetFullPath(Directory);
            string expected = Path.Combine(Path.GetTempPath(), "TrainerStudio.ValueLookupTests.");
            if (!full.StartsWith(expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unexpected test cleanup path.");
            System.IO.Directory.Delete(full, recursive: true);
        }
    }
}
