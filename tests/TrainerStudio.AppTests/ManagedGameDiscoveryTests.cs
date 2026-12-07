using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ManagedGameDiscoveryTests
{
    [Fact]
    public async Task InstalledFrameworkBootstrapDoesNotBecomeGameMetadataOrInvalidateItsInventory()
    {
        using var fixture = new CompiledGame();
        string game = fixture.Compile("Game", "public static class GameState { public static int Score; }");
        string bootstrap = fixture.Compile("TrainerStudio.HelperRuntime.ClrFramework", "public class RuntimeBootstrap { }");
        string unrelated = fixture.Compile("TrainerStudio.HelperRuntime.Other", "public class OtherGameComponent { }");
        var files = ManagedGameDiscovery.InputFiles(game);
        Assert.DoesNotContain(bootstrap, files);
        Assert.Contains(unrelated, files);
        var catalog = await ManagedGameDiscovery.DiscoverAsync(game);
        Assert.DoesNotContain(catalog.Types, type => type.FullName == "RuntimeBootstrap");
        Assert.Contains(catalog.Types, type => type.FullName == "OtherGameComponent");
        Assert.Contains(bootstrap, ManagedGameDiscovery.InputFiles(bootstrap));
    }

    [Fact]
    public async Task MetadataOnlyScanUsesExactModulesAndPreservesOverloadSignatures()
    {
        using var fixture = new CompiledGame();
        fixture.Compile("Unrelated", "public static class Infrastructure { public static int Hidden; }");
        string path = fixture.Compile("Game", "public static class Board { public static int Score; public static int Add(int value) => value; public static float Add(float value) => value; }");
        var catalog = await ManagedGameDiscovery.DiscoverAsync(path, options: new() { IncludedModules = ["Game.dll"], PlanFieldPaths = false });
        Assert.Equal("Game.dll", Assert.Single(catalog.Assemblies).Module);
        var type = Assert.Single(catalog.Types);
        Assert.Contains(type.Fields, field => field.Name == "Score");
        Assert.Equal(2, type.MethodSignatures.Count(method => method.Name == "Add"));
        Assert.Equal(new[] { "static System.Int32 Add(System.Int32 value)", "static System.Single Add(System.Single value)" },
            type.MethodSignatures.Where(method => method.Name == "Add").Select(method => method.DisplaySignature()));
        Assert.Empty(catalog.Candidates); Assert.Empty(catalog.Collections);
        Assert.False(catalog.Truncated);
        await Assert.ThrowsAsync<ArgumentException>(() => ManagedGameDiscovery.DiscoverAsync(path, options: new() { IncludedModules = ["../Game.dll"] }));
    }

    [Fact]
    public async Task CollectionTemplatesRequireBindingAndKeepExactKeyMetadataInGeneratedHelpers()
    {
        using var fixture = new CompiledGame();
        string path = fixture.Compile("Game", """
            using System.Collections.Generic;
            public static class Globals { public static List<Item> Inventory; public static int[] Slots; public static Item[] Entities; public static int[,] Grid; }
            public class Item { public readonly int Id; public readonly string Key; public int Amount; public bool Active; public float UnstableKey; public readonly Stats Stats; }
            public struct Stats { public int Count; }
            """);
        var catalog = await ManagedGameDiscovery.DiscoverAsync(path);
        Assert.Empty(catalog.Candidates);
        var amount = Assert.Single(catalog.Collections, item => item.DisplayPath == "Globals.Inventory[choose item].Amount");
        Assert.Equal(ManagedFieldStepKind.ListElement, amount.Template.Recipe.FieldPath[0].Kind);
        Assert.Contains(amount.Keys, key => key.Field.Name == "Key" && key.IsString);
        Assert.Contains(amount.Keys, key => key.Field.Name == "Id" && key.ValueKind == ValueKind.Int32);
        Assert.DoesNotContain(amount.Keys, key => key.Field.Name is "Active" or "UnstableKey");
        Assert.Contains(catalog.Collections, item => item.DisplayPath == "Globals.Slots[choose item]");
        Assert.DoesNotContain(catalog.Collections, item => item.DisplayPath.Contains("Grid", StringComparison.Ordinal));
        Assert.False(Assert.Single(catalog.Collections, item => item.DisplayPath == "Globals.Inventory[choose item].Stats.Count").Template.CanWrite);
        Assert.Throws<ArgumentException>(() => ManagedFieldValidation.Validate(amount.Template.Recipe));
        var bound = ManagedCollectionValidation.Bind(amount.Template.Recipe, new() { Kind = ManagedElementSelection.Key,
            Key = amount.Keys.Single(key => key.Field.Name == "Key") with { Value = "supply\"crate" } });
        Assert.Null(amount.Template.Recipe.FieldPath[0].Selector);
        var definition = ManagedHelperLibraryGenerator.Definition([amount.Template with { Recipe = bound }], "InventoryHelper");
        var built = await TrainerHelperGenerator.BuildDllAsync(definition, fixture.Directory);
        Assert.True(File.Exists(built.DllPath));
        var control = TrainerHelperGenerator.GenerateControl(definition, TrainerHelperAction.Set, definition.Fields[0].Id, "25");
        Assert.True(TrainerCompatibility.CanRevalidate(control));
        Assert.Equal("supply\"crate", TrainerCompatibility.GetFields(control)[0].Managed!.FieldPath[0].Selector!.Key!.Value);
        var focused = await ManagedGameDiscovery.DiscoverAsync(path, options: new() { TargetTypeFilter = "Item", TargetModuleFilter = "Game.dll" });
        Assert.Contains(focused.Collections, item => item.DisplayPath == "Globals.Inventory[choose item].Amount");
    }

    [Fact]
    public void LegacyFieldStepsOmitNewDefaultsAndMalformedCollectionBindingsAreRejected()
    {
        var field = new ManagedFieldStep { DeclaringModule = "Game.dll", DeclaringType = "Player", Name = "Money", FieldType = "System.Int32" };
        string json = System.Text.Json.JsonSerializer.Serialize(field, JsonDefaults.Options);
        Assert.Equal("{\"declaringModule\":\"Game.dll\",\"declaringType\":\"Player\",\"name\":\"Money\",\"fieldType\":\"System.Int32\"}", json);
        Assert.Throws<ArgumentException>(() => ManagedCollectionValidation.Validate(new() { Index = -1 }));
        Assert.Throws<ArgumentException>(() => ManagedCollectionValidation.Validate(new() { Kind = ManagedElementSelection.Key,
            Key = new() { Field = field, ValueKind = ValueKind.Float32, Value = "1" } }));
        Assert.Throws<ArgumentException>(() => ManagedCollectionValidation.Validate(new() { Kind = ManagedElementSelection.Key,
            Key = new() { Field = field with { FieldType = "System.String" }, IsString = true, Value = new string('x', 257) } }));
        Assert.Throws<ArgumentException>(() => ManagedCollectionValidation.ValidateKey(new() { Field = new() { Kind = ManagedFieldStepKind.ArrayElement } }));
    }

    [Fact]
    public async Task ObjectOnlyCollectionsRemainInspectableWithoutSyntheticScalarCandidates()
    {
        using var fixture = new CompiledGame();
        string path = fixture.Compile("Game", """
            using System.Collections.Generic;
            public static class Globals { public static List<Entry> Journal; public static Entry[] Notices; public static Item[] Inventory; public static int Money; }
            public class Entry { public string Key; public string Description; }
            public class Item { public string Key; public int Amount; }
            """);
        var catalog = await ManagedGameDiscovery.DiscoverAsync(path);
        Assert.Equal(new[] { "Globals.Journal[choose item]", "Globals.Notices[choose item]" }, catalog.ObjectCollections.Select(o => o.DisplayPath).Order());
        Assert.Single(catalog.Collections, item => item.DisplayPath == "Globals.Inventory[choose item].Amount");
        Assert.DoesNotContain(catalog.Collections, item => item.Template.Recipe.InspectObjectsOnly);
        foreach (var item in catalog.ObjectCollections)
        {
            Assert.Contains(item.Keys, key => key.Field.Name == "Key" && key.IsString);
            Assert.True(item.Recipe.InspectObjectsOnly);
            ManagedCollectionValidation.ValidateBrowse(new(item.Recipe));
            Assert.Throws<ArgumentException>(() => ManagedCollectionValidation.Bind(item.Recipe, new() { Index = 0 }));
            Assert.Throws<ArgumentException>(() => ManagedFieldValidation.Validate(item.Recipe));
        }
        var limited = await ManagedGameDiscovery.DiscoverAsync(path, options: new() { MaximumCandidates = 2 });
        Assert.Empty(limited.ObjectCollections); Assert.Single(limited.Collections); Assert.Single(limited.Candidates);
    }
    [Fact]
    public async Task DiscoversWholeCompiledMetadataWithoutSourceSymbolsOrExecutingInitializers()
    {
        using var fixture = new CompiledGame();
        string marker = Path.Combine(fixture.Directory, "must-not-exist.txt");
        string path = fixture.Compile("Game", $$"""
            using System;
            using System.Runtime.CompilerServices;
            namespace Example;
            public static class Globals {
                [ModuleInitializer] public static void Initialize() => System.IO.File.WriteAllText({{SymbolDisplay.FormatLiteral(marker, true)}}, "executed");
                public static Player Controlled;
                public static int Money;
                public static Player Current { get; set; }
                public static int ComputedProperty => throw new Exception("never run");
                public static void RestoreEverything() => throw new Exception("never run");
            }
            public class BasePlayer { public uint Energy; }
            public class Player : BasePlayer {
                public float Health;
                public bool GodMode;
                public State Mode;
                public Position Position;
                public int[] Inventory;
                public Player Friend;
            }
            public struct Position { public float X; public float Y; }
            public enum State : short { Active, Inactive }
            """);
        var catalog = await ManagedGameDiscovery.DiscoverAsync(path);
        Assert.Single(catalog.Assemblies);
        Assert.False(File.Exists(marker));
        Assert.Contains(catalog.Types, type => type.FullName == "Example.Globals" && type.Methods.Contains("RestoreEverything") && type.Properties.Contains("ComputedProperty"));
        var health = Assert.Single(catalog.Candidates, candidate => candidate.DisplayPath == "Example.Globals.Controlled.Health");
        Assert.Equal(ValueKind.Float32, health.ValueKind);
        Assert.Equal("Game.dll", health.Recipe.Module);
        Assert.Equal("Example.Globals", health.Recipe.TypeName);
        Assert.Equal("Controlled", health.Recipe.StaticField);
        Assert.Equal("Example.Player", health.Recipe.StaticFieldType);
        Assert.Equal("Example.Player", Assert.Single(health.Recipe.FieldPath).DeclaringType);
        var inherited = Assert.Single(catalog.Candidates, candidate => candidate.DisplayPath == "Example.Globals.Controlled.Energy");
        Assert.Equal("Example.BasePlayer", Assert.Single(inherited.Recipe.FieldPath).DeclaringType);
        var backing = Assert.Single(catalog.Candidates, candidate => candidate.DisplayPath == "Example.Globals.Current.Health");
        Assert.Equal("<Current>k__BackingField", backing.Recipe.StaticField);
        Assert.DoesNotContain('<', backing.Name);
        var boolean = Assert.Single(catalog.Candidates, candidate => candidate.DisplayPath == "Example.Globals.Controlled.GodMode");
        Assert.True(boolean.IsBoolean); Assert.Equal(ValueKind.UInt8, boolean.ValueKind);
        var mode = Assert.Single(catalog.Candidates, candidate => candidate.DisplayPath == "Example.Globals.Controlled.Mode");
        Assert.True(mode.IsEnum); Assert.Equal(ValueKind.Int16, mode.ValueKind); Assert.Equal("Example.State", mode.Recipe.EnumTypeName);
        var position = Assert.Single(catalog.Candidates, candidate => candidate.DisplayPath == "Example.Globals.Controlled.Position.X");
        Assert.Equal(2, position.Recipe.FieldPath.Count);
        Assert.DoesNotContain(catalog.Candidates, candidate => candidate.DisplayPath.Contains("Inventory", StringComparison.Ordinal) || candidate.DisplayPath.Contains("ComputedProperty", StringComparison.Ordinal));
        Assert.Contains(catalog.Warnings, warning => warning.Contains("cycles", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadonlyIsPropagatedThroughStructsButMutableReferenceObjectsRemainWritable()
    {
        using var fixture = new CompiledGame();
        string path = fixture.Compile("Game", """
            using System;
            public static class Globals {
                public static readonly Player Reference = new();
                public static readonly Position Struct = new();
                public const int Constant = 100;
                [ThreadStatic] public static int ThreadValue;
            }
            public class Player { public int Health; public readonly int Id; public readonly Position Position; }
            public struct Position { public int X; public Player Owner; }
            """);
        var catalog = await ManagedGameDiscovery.DiscoverAsync(path);
        Assert.True(Assert.Single(catalog.Candidates, candidate => candidate.DisplayPath == "Globals.Reference.Health").CanWrite);
        Assert.False(Assert.Single(catalog.Candidates, candidate => candidate.DisplayPath == "Globals.Reference.Id").CanWrite);
        Assert.False(Assert.Single(catalog.Candidates, candidate => candidate.DisplayPath == "Globals.Reference.Position.X").CanWrite);
        Assert.False(Assert.Single(catalog.Candidates, candidate => candidate.DisplayPath == "Globals.Struct.X").CanWrite);
        Assert.True(Assert.Single(catalog.Candidates, candidate => candidate.DisplayPath == "Globals.Struct.Owner.Health").CanWrite);
        Assert.DoesNotContain(catalog.Candidates, candidate => candidate.DisplayPath is "Globals.Constant" or "Globals.ThreadValue");
        Assert.Contains(catalog.Types.Single(type => type.FullName == "Globals").Fields, field => field.Name == "ThreadValue" && field.IsThreadStatic);
    }

    [Fact]
    public async Task FollowsCrossAssemblyAndGuardedDerivedTypesUsingExactDeclaringNames()
    {
        using var fixture = new CompiledGame();
        string model = fixture.Compile("Model", "namespace Shared; public class GameMode { public int Seed; } public class Campaign : GameMode { public Wallet Bank; } public class Wallet { public int Balance; }");
        string path = fixture.Compile("Game", "public static class Globals { public static Shared.GameMode Mode; }", model);
        var catalog = await ManagedGameDiscovery.DiscoverAsync(path);
        var bank = Assert.Single(catalog.Candidates, candidate => candidate.DisplayPath == "Globals.Mode.Bank.Balance");
        Assert.Equal("Shared.Campaign", bank.Recipe.FieldPath[0].DeclaringType);
        Assert.Equal("Model.dll", bank.Recipe.FieldPath[0].DeclaringModule);
        Assert.Contains("Shared.Campaign", bank.Note);
        Assert.Equal("Shared.GameMode", bank.Recipe.StaticFieldType);
        Assert.Equal("Shared.Wallet", bank.Recipe.FieldPath[0].FieldType);
    }

    [Fact]
    public async Task BoundedBreadthFirstPathsRetainOtherRootsAndStableIdentities()
    {
        using var fixture = new CompiledGame();
        string path = fixture.Compile("Game", "public static class A { public static Deep Root; } public class Deep { public Deep Next; public float First; public float Second; } public static class Z { public static int Money; }");
        var first = await ManagedGameDiscovery.DiscoverAsync(path, options: new() { MaximumCandidates = 2 });
        Assert.True(first.Truncated);
        Assert.Equal(2, first.Candidates.Count);
        Assert.Contains(first.Candidates, candidate => candidate.DisplayPath == "Z.Money");
        var second = await ManagedGameDiscovery.DiscoverAsync(path, options: new() { MaximumCandidates = 2 });
        Assert.Equal(first.Candidates.Select(candidate => candidate.Id), second.Candidates.Select(candidate => candidate.Id));
        Assert.Equal(first.Candidates.Select(candidate => candidate.Name), second.Candidates.Select(candidate => candidate.Name));
    }

    [Fact]
    public async Task UnityManagedFolderAndNestedTypesWorkWithoutSourceFiles()
    {
        using var fixture = new CompiledGame();
        string executable = Path.Combine(fixture.Directory, "Game.exe");
        await File.WriteAllTextAsync(executable, "native stub");
        string managed = Path.Combine(fixture.Directory, "Game_Data", "Managed");
        System.IO.Directory.CreateDirectory(managed);
        fixture.Compile("Assembly-CSharp", "public class Outer { public static Nested Current; public class Nested { public float Health; } }", destination: managed);
        var catalog = await ManagedGameDiscovery.DiscoverAsync(executable);
        var candidate = Assert.Single(catalog.Candidates);
        Assert.Equal("Outer+Nested", candidate.Recipe.StaticFieldType);
        Assert.Equal("Outer+Nested", Assert.Single(candidate.Recipe.FieldPath).DeclaringType);
        Assert.Contains(catalog.Warnings, warning => warning.Contains("metadata could not be read", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExactRootFilterFindsDeeperPathsWithoutDiscardingTheTypeCatalog()
    {
        using var fixture = new CompiledGame();
        string path = fixture.Compile("Game", "public static class A { public static int Noise1; public static int Noise2; public static int Noise3; } public static class Z { public static Session Current; } public class Session { public Wallet Bank; } public class Wallet { public int Balance; }");
        var all = await ManagedGameDiscovery.DiscoverAsync(path, options: new() { MaximumCandidates = 2 });
        Assert.DoesNotContain(all.Candidates, candidate => candidate.DisplayPath == "Z.Current.Bank.Balance");
        var focused = await ManagedGameDiscovery.DiscoverAsync(path, options: new() { MaximumCandidates = 2, RootTypeFilter = "Z" });
        Assert.Equal(all.Types.Count, focused.Types.Count);
        Assert.Equal("Z.Current.Bank.Balance", Assert.Single(focused.Candidates).DisplayPath);
        Assert.Contains(focused.Warnings, warning => warning.Contains("scoped to static roots on Z", StringComparison.Ordinal));
        var wrongCase = await ManagedGameDiscovery.DiscoverAsync(path, options: new() { RootTypeFilter = "z" });
        Assert.Empty(wrongCase.Candidates);
    }

    [Fact]
    public async Task SelectedInstanceTypeFindsReverseReachableStaticPathsAcrossDerivedObjects()
    {
        using var fixture = new CompiledGame();
        string path = fixture.Compile("Game", "public static class Globals { public static Session Current; public static int Unrelated; } public class Session { public Mode Mode; public Panel Ui; } public class Panel { public int X; public int Y; } public class Mode { } public class Campaign : Mode { public Wallet Bank; } public class Wallet { public int Balance; }");
        var focused = await ManagedGameDiscovery.DiscoverAsync(path, options: new() { TargetTypeFilter = "Wallet", TargetModuleFilter = "Game.dll", MaximumCandidates = 1 });
        var balance = Assert.Single(focused.Candidates);
        Assert.Equal("Globals.Current.Mode.Bank.Balance", balance.DisplayPath);
        Assert.Equal("Campaign", balance.Recipe.FieldPath[1].DeclaringType);
        Assert.Contains("Campaign", balance.Note);
        Assert.Equal(6, focused.Types.Count);
        var wrongModule = await ManagedGameDiscovery.DiscoverAsync(path, options: new() { TargetTypeFilter = "Wallet", TargetModuleFilter = "Other.dll" });
        Assert.Empty(wrongModule.Candidates);
    }

    [Fact]
    public async Task UnsupportedGenericsRemainInCatalogButNeverBecomeFalseNumericPaths()
    {
        using var fixture = new CompiledGame();
        string path = fixture.Compile("Game", "using System.Collections.Generic; public static class Globals { public static List<int> Inventory; public static int? Optional; public static string Name; } public static class Generic<T> { public static int Count; }");
        var catalog = await ManagedGameDiscovery.DiscoverAsync(path);
        Assert.Empty(catalog.Candidates);
        Assert.Equal(4, catalog.Types.SelectMany(type => type.Fields).Count());
        Assert.Contains(catalog.Types.Single(type => type.FullName == "Globals").Fields, field => field.Name == "Inventory" && field.Limitation.Contains("Generic", StringComparison.Ordinal));
        Assert.True(catalog.Types.Single(type => type.FullName == "Generic`1").IsGeneric);
    }

    [Fact]
    public async Task DuplicateAssemblyTypeIdentitiesAreReportedAndNeverGuessed()
    {
        using var fixture = new CompiledGame();
        string path = fixture.Compile("Game", "public static class Globals { public static int Money; }");
        // Neither copy has the identity's own file name, so the loaded one cannot be known.
        string shared = fixture.Compile("Shared", "public static class Bank { public static int Gold; }");
        File.Move(shared, Path.Combine(fixture.Directory, "SharedA.dll"));
        File.Copy(Path.Combine(fixture.Directory, "SharedA.dll"), Path.Combine(fixture.Directory, "SharedB.dll"));
        var catalog = await ManagedGameDiscovery.DiscoverAsync(path);
        Assert.DoesNotContain(catalog.Candidates, candidate => candidate.DisplayPath.StartsWith("Bank.", StringComparison.Ordinal));
        Assert.Equal(2, catalog.Types.Count(type => type.FullName == "Bank"));
        Assert.Contains(catalog.Warnings, warning => warning.Contains("duplicate assembly/type", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RenamedCopiesBesideTheCanonicalAssemblyAreSkipped()
    {
        using var fixture = new CompiledGame();
        string path = fixture.Compile("Game", "public static class Globals { public static int Money; }");
        string copy = Path.Combine(fixture.Directory, "Game - Copy.dll"), patched = Path.Combine(fixture.Directory, "Gamemodified.dll");
        File.Copy(path, copy); File.Copy(path, patched);
        var catalog = await ManagedGameDiscovery.DiscoverAsync(path);
        Assert.Equal("Game.dll", Assert.Single(catalog.Assemblies).Module);
        Assert.Equal("Globals.Money", Assert.Single(catalog.Candidates).DisplayPath);
        Assert.DoesNotContain(catalog.Warnings, warning => warning.Contains("duplicate assembly/type", StringComparison.Ordinal));
        Assert.Contains(catalog.Warnings, warning => warning.StartsWith("Game - Copy.dll: skipped because it is a renamed copy of Game", StringComparison.Ordinal));
        // A copy the user selected explicitly is still read.
        var selected = await ManagedGameDiscovery.DiscoverAsync(copy);
        Assert.Contains(selected.Assemblies, assembly => assembly.Module == "Game - Copy.dll");
    }

    [Fact]
    public async Task UnityScriptingAssembliesListExcludesManagedFilesThePlayerNeverLoads()
    {
        using var fixture = new CompiledGame();
        string executable = Path.Combine(fixture.Directory, "Game.exe");
        await File.WriteAllTextAsync(executable, "native stub");
        string data = Path.Combine(fixture.Directory, "Game_Data"), managed = Path.Combine(data, "Managed"), list = Path.Combine(data, "ScriptingAssemblies.json");
        System.IO.Directory.CreateDirectory(managed);
        string game = fixture.Compile("Assembly-CSharp", "public static class Session { public static int Score; }", destination: managed);
        string stale = fixture.Compile("Leftover", "public static class Session2 { public static int Score; }", destination: managed);
        string framework = fixture.Compile("System.Leftover", "public static class Runtime { }", destination: managed);
        Assert.Contains(stale, ManagedGameDiscovery.InputFiles(executable));
        await File.WriteAllTextAsync(list, """{"names":["Assembly-CSharp.dll","UnityEngine.CoreModule.dll"],"types":[16,16]}""");
        var files = ManagedGameDiscovery.InputFiles(executable);
        Assert.Contains(game, files); Assert.Contains(framework, files); Assert.DoesNotContain(stale, files);
        var catalog = await ManagedGameDiscovery.DiscoverAsync(executable);
        Assert.Equal("Assembly-CSharp.dll", Assert.Single(catalog.Assemblies).Module);
        Assert.Contains(catalog.Warnings, warning => warning.Contains("Leftover.dll", StringComparison.Ordinal) && warning.Contains("ScriptingAssemblies.json", StringComparison.Ordinal));
        // Without a readable list, the whole Managed folder is inventoried as before.
        await File.WriteAllTextAsync(list, "{ not json");
        Assert.Contains(stale, ManagedGameDiscovery.InputFiles(executable));
    }

    [Fact]
    public async Task DiscoveryHonorsCancellationAndAssemblyByteLimits()
    {
        using var fixture = new CompiledGame();
        string path = fixture.Compile("Game", "public static class Globals { public static int Money; }");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ManagedGameDiscovery.DiscoverAsync(path, new CancellationToken(true)));
        var limited = await ManagedGameDiscovery.DiscoverAsync(path, options: new() { MaximumAssemblyBytes = 1 });
        Assert.True(limited.Truncated); Assert.Empty(limited.Candidates);
        Assert.Contains(limited.Warnings, warning => warning.Contains("size limit", StringComparison.Ordinal));
    }

    private sealed class CompiledGame : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "TrainerStudio.MetadataTests." + Guid.NewGuid().ToString("N"));
        public CompiledGame() => System.IO.Directory.CreateDirectory(Directory);
        public string Compile(string name, string source, string? reference = null, string? destination = null)
        {
            string path = Path.Combine(destination ?? Directory, name + ".dll");
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(file => MetadataReference.CreateFromFile(file)).ToList();
            if (reference is not null) references.Add(MetadataReference.CreateFromFile(reference));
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
            string expected = Path.Combine(Path.GetTempPath(), "TrainerStudio.MetadataTests.");
            if (!full.StartsWith(expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unexpected test cleanup path.");
            System.IO.Directory.Delete(full, recursive: true);
        }
    }
}
