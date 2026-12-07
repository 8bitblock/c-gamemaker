using System.IO;
using System.Reflection;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using TrainerStudio.Scripting;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ReadableDirectHelperTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("TrainerStudio.ReadableDirect.").FullName;
    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Fact]
    public async Task ReadablePathsUseTheSameRawRecipeAndExplicitNegativeSlotsNeverReachTheBroker()
    {
        string library = CompileFixture();
        var profile = new GameProfile { DisplayName = "Orbital", ExecutablePath = library };
        var build = await GameHelperGenerator.CreateAsync(profile, Path.Combine(directory, "builds"), readableNames: true);
        var assembly = Assembly.Load(File.ReadAllBytes(build.DllPath));
        const string sdk = "TrainerStudio.Generated.Orbital.";
        var rows = JsonSerializer.Deserialize<List<RuntimeMemberIndex>>(File.ReadAllText(Path.Combine(build.Directory, "members.json")), JsonDefaults.Options)!;
        var amount = Assert.Single(rows, row => row.AccessPath == "game.Statics.World.Current.Held.Amount");
        Assert.Equal(("Orbital.dll", "Sample.Bag", "m_amount"), (amount.Module, amount.Type, amount.Member));
        Assert.Equal("game.Statics.World.CurrentHeldAmount", Assert.Single(amount.AlternatePaths!));
        Assert.Equal(sdk + "WorldCurrentHeldValues", amount.HelperType);
        Assert.NotEqual(0, amount.MetadataToken);
        Assert.Contains(rows, row => row.Member == "Health" && row.AccessPath == "game.Player.Health2");
        Assert.Contains(rows, row => row.Member == "game_field" && row.AccessPath == "game.Player.GameField");
        Assert.Contains(rows, row => row.Member == "game_recipes" && row.AccessPath == "game.Statics.World.GameRecipes");
        Assert.Contains(rows, row => row.AccessPath == "game.Statics.FirstBoard.Score");
        Assert.Contains(rows, row => row.AccessPath == "game.Statics.SecondBoard.Score");

        string value = "4";
        var api = new TrainerHelperGeneratorTests.FakeApi
        {
            OnManaged = request =>
            {
                ManagedFieldValidation.Validate(request);
                if (request.Operation == ManagedFieldOperation.Set) value = request.Value!;
                return new(value, null, request.Recipe.ValueKind, request.Recipe.IsBoolean, "", Guid.Empty);
            }
        };
        var game = Activator.CreateInstance(assembly.GetType(sdk + "Game", throwOnError: true)!, api)!;
        var player = Property(game, "Player");
        Assert.Equal(sdk + "Player", player.GetType().FullName);
        foreach (int negative in new[] { -1, -2, int.MinValue })
            Assert.IsType<ArgumentOutOfRangeException>(Assert.Throws<TargetInvocationException>(() => game.GetType().GetMethod("PlayerAt")!.Invoke(game, [negative])).InnerException);
        Assert.Empty(api.ManagedRequests);

        var world = Property(Property(game, "Statics"), "World");
        var nested = Property(Property(world, "Current"), "Held");
        nested.GetType().GetProperty("Amount")!.SetValue(nested, 17);
        Assert.Equal(17, Property(world, "CurrentHeldAmount"));
        var set = JsonSerializer.Serialize(api.ManagedRequests[0].Recipe, JsonDefaults.Options);
        Assert.Equal(set, JsonSerializer.Serialize(api.ManagedRequests[1].Recipe, JsonDefaults.Options));
        Assert.Equal(new[] { "held", "m_amount" }, api.ManagedRequests[0].Recipe.FieldPath.Select(step => step.Name));
        _ = Property(player, "Health");
        Assert.Equal(ManagedElementSelection.StaticFieldIndex, api.ManagedRequests[^1].Recipe.FieldPath[0].Selector!.Kind);
        _ = Property(game.GetType().GetMethod("PlayerAt")!.Invoke(game, [0])!, "Health");
        Assert.Equal(0, api.ManagedRequests[^1].Recipe.FieldPath[0].Selector!.Index);
    }

    [Fact]
    public async Task LegacyScriptAndReadableScriptCompileFromTheirPinnedArtifacts()
    {
        string library = CompileFixture();
        var profile = new GameProfile { DisplayName = "Orbital", ExecutablePath = library };
        var old = await GameHelperGenerator.CreateAsync(profile, directory);
        var previous = await HelperArtifactStore.RegisterAsync(profile, old.Directory, old.DllPath, directory);
        string script = GameHelperGenerator.ExampleScript(old.Plan, previous.Reference) + "\ngame.Player.m_health = 5;";
        var current = await GameHelperGenerator.CreateAsync(profile, directory, readableNames: true);
        var registered = await HelperArtifactStore.RegisterAsync(profile, current.Directory, current.DllPath, directory);
        Assert.NotEqual(previous.Reference, registered.Reference);
        var options = ScriptAssetResolvers.Apply(ScriptOptions.Default.AddReferences(typeof(ITrainerScriptApi).Assembly),
            ProjectFileStore.CreateContext(profile));
        var source = GameHelperGenerator.ExampleScript(current.Plan, registered.Reference) + "\ngame.Player.Health = 5;";
        foreach (string code in new[] { script, source })
        {
            var errors = CSharpScript.Create(code, options, typeof(TrainerHelperGeneratorTests.FakeApi)).Compile().Where(d => d.Severity == DiagnosticSeverity.Error);
            Assert.Empty(errors);
        }
    }

    [Theory]
    [InlineData("System")]
    [InlineData("ValueKind")]
    [InlineData("ITrainerScriptApi")]
    public async Task UnbindableMetadataStaysUnavailableEvenWhenItHasAValidProjectedName(string gameName)
    {
        var field = new ManagedCatalogField("m_health", "m_health", "System.Int32", false, false, false, false, "") { MetadataToken = 0x04000001 };
        var player = new ManagedCatalogType("Sample", "Sample.dll", "Sample.bzUPlayer", "System.Object", false, false, false,
            [field, field with { Name = "\u0001", MetadataToken = 0x04000002 }], [], []);
        var world = player with { FullName = "Sample.World", Fields = [field with { Name = "controlled", FieldType = player.FullName, IsStatic = true }] };
        var catalog = new ManagedGameCatalog([], [player, world], [], [], false);
        var plan = GameHelperGenerator.WithMemberIndex(GameHelperGenerator.Plan(catalog, gameName, "Sample.dll", readableNames: true), catalog);
        var rows = JsonSerializer.Deserialize<List<RuntimeMemberIndex>>(plan.MemberIndexJson!, JsonDefaults.Options)!;
        Assert.Contains(rows, row => row.Member == "m_health" && row.AccessPath == "game.Player.Health");
        Assert.Contains(rows, row => row.Member == "\u0001" && !row.Available && row.AccessPath is null);
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(directory, "system"));
        Assert.NotNull(Assembly.Load(File.ReadAllBytes(build.DllPath)).GetType($"TrainerStudio.Generated.{gameName}.Game"));
    }

    private static object Property(object instance, string name) => instance.GetType().GetProperty(name)!.GetValue(instance)!;

    private string CompileFixture()
    {
        const string source = """
            namespace Sample {
                public class bzUPlayer { public int m_health; public int Health; public int game_field, value_kind; }
                public class Bag { public int m_amount; }
                public class Container { public Bag held; }
                public static class World {
                    public static bzUPlayer[] players;
                    public static int localIndex;
                    public static int game_recipes;
                    public static Container current;
                }
            }
            namespace First { public static class Board { public static int score; } }
            namespace Second { public static class Board { public static int score; } }
            """;
        string path = Path.Combine(directory, "Orbital.dll");
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(file => MetadataReference.CreateFromFile(file));
        var compiled = CSharpCompilation.Create("Orbital", [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(path);
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics));
        return path;
    }
}
