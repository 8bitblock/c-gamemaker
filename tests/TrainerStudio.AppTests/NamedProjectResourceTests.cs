using System.IO;
using System.Reflection;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Microsoft.CodeAnalysis.Scripting.Hosting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class NamedProjectResourceTests
{
    [Theory]
    [InlineData("Godot")]
    [InlineData("GameMaker")]
    public async Task NamedResourcesAndEngineStartersCompileAndRunWithNoTargetAccess(string engine)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        var entries = engine == "Godot" ? new EngineProjectEntry[]
        {
            new("Scene", "Main.tscn", "res://levels/Main.tscn.remap"),
            new("Script", "Player.gd", "res://actors/Player.gd.remap"),
            new("Script", "Player.gd", "res://other/Player.gd"),
            new("Script", "class.gd", "res://scripts/class.gd"),
            new("Script", "GetType.gd", "res://scripts/GetType.gd"),
            new("Script", "GodotResources__ProjectResources_Scripts.gd", "res://scripts/TypeName.gd"),
            new("Script", "a-b.gd", "res://scripts/a-b.gd"),
            new("Script", "a_b.gd", "res://scripts/a_b.gd"),
            new("Script", "雪.gd", "res://scripts/雪.gd"),
            new("Script", "a\u200Db.gd", "res://scripts/format.gd"),
            new("Script", "line\u2028break\u2029.gd", "res://scripts/line\u2028break\u2029.gd"),
            new("Resource", "quoted&<\".png", "res://assets/quoted.png.import")
        } :
        [
            new("Object", "obj_player", "data.win/OBJT/12", 12),
            new("Object", "_project", "data.win/OBJT/13", 13),
            new("Object", "class", "data.win/OBJT/14", 14),
            new("Room", "rm_start", "data.win/ROOM/12", 12),
            new("Script", "1-start", "data.win/SCPT/4", 4),
            new("Script", "ToString", "data.win/SCPT/5", 5)
        ];
        var project = new EngineProjectCatalog(engine, entries, []);
        string executable = Path.Combine(fixture.Directory, "Game.exe");
        File.WriteAllBytes(executable, fixture.Bytes);
        var profile = new GameProfile { DisplayName = engine + " Resources", ExecutablePath = executable };
        var plan = await GeneralNativeHelperGenerator.PlanAsync(profile, default, null, project);
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(fixture.Directory, "helper"));
        var assembly = Assembly.Load(File.ReadAllBytes(build.DllPath));
        var globals = new OfflineGlobals();
        object game = Activator.CreateInstance(assembly.GetType(plan.Prefix + "Game")!, globals.Api)!;
        var index = JsonSerializer.Deserialize<RuntimeMemberIndex[]>(plan.MemberIndexJson!, JsonDefaults.Options)!;
        var rows = index.Where(row => row.Kind == "ProjectResource").ToArray();
        Assert.Equal(entries.Length, rows.Length);
        Assert.Equal(rows.Length, rows.Select(row => row.HelperSignature).Distinct().Count());
        foreach (var row in rows)
        {
            Assert.Equal(row.HelperSignature, row.HelperName);
            Assert.StartsWith("game.Resources.", row.HelperName!);
            object current = game;
            foreach (string part in row.HelperName!.Split('.').Skip(1))
                current = current.GetType().GetProperty(part.TrimStart('@'))!.GetValue(current)!;
            Assert.Equal(entries.Single(entry => entry.Location == row.Signature), Assert.IsType<EngineProjectEntry>(current));
        }
        using var loader = new InteractiveAssemblyLoader();
        loader.RegisterDependency(assembly);
        var script = CSharpScript.Create(plan.StarterOverride!, ScriptOptions.Default
            .AddReferences(typeof(EngineProjectCatalog).Assembly.Location, build.DllPath), typeof(OfflineGlobals), loader);
        Assert.DoesNotContain(script.Compile(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        await script.RunAsync(globals);
        Assert.Contains(globals.Logs, line => line.Contains(engine == "Godot" ? "res://levels/Main.tscn" : "Object asset ID: 12", StringComparison.Ordinal));
        Assert.Contains("game.Project.Kinds", plan.StarterOverride!);
        Assert.Contains("game.Project.Find", plan.StarterOverride!);
        Assert.Contains("GetByName", File.ReadAllText(Path.Combine(build.Directory, "README.txt")));
        string docs = File.ReadAllText(Path.ChangeExtension(build.DllPath, ".xml"));
        Assert.Contains("Named project resources grouped by kind", docs);
        Assert.Contains("Use ResourcePath", docs);
    }

    [Fact]
    public void NamedResourcePathsAreDeterministicWhenDiscoveryOrderChanges()
    {
        EngineProjectEntry[] entries = [
            new("Script", "Player.gd", "res://z/Player.gd"),
            new("Script", "Player.gd", "res://a/Player.gd"),
            new("Script", "Player_2.gd", "res://Player_2.gd"),
            new("Scene", "Main.tscn", "res://Main.tscn")
        ];
        var first = EngineProjectResourceGenerator.Create("Fixture", new("Godot", entries, []), [], default);
        var second = EngineProjectResourceGenerator.Create("Fixture", new("Godot", entries.Reverse().ToArray(), []), [], default);
        Assert.Equal(first.Bindings.Select(binding => (binding.Entry.Location, binding.Expression)),
            second.Bindings.Select(binding => (binding.Entry.Location, binding.Expression)));
        Assert.Equal(entries.Length, first.Bindings.Select(binding => binding.Expression).Distinct().Count());
    }

    [Fact]
    public async Task AssetAndCategoryPropertiesAvoidGeneratedGetterCollisionsInEitherOrder()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        EngineProjectEntry[] entries = [
            new("Script", "ancestry.js", "scripts/ancestry.js"),
            new("Script", "get-ancestry.js", "scripts/get-ancestry.js"),
            new("Script", "Get-ancestry.js", "scripts/Get-ancestry.js"),
            new("Script", "range.js", "scripts/range.js"),
            new("Script", "get-range.js", "scripts/get-range.js"),
            new("Script", "iterator.js", "scripts/a/iterator.js"),
            new("Script", "iterator.js", "scripts/b/iterator.js"),
            new("Script", "get-iterator.js", "scripts/get-iterator.js"),
            new("Script", "get-iterator-2.js", "scripts/get-iterator-2.js"),
            new("Script", "class.js", "scripts/class.js"),
            new("Script", "get-class.js", "scripts/get-class.js"),
            new("ancestry", "sample", "kinds/ancestry"),
            new("get_ancestry", "sample", "kinds/get_ancestry"),
            new("Get_ancestry", "sample", "kinds/Get_ancestry"),
            new("thing", "sample", "kinds/thing"),
            new("get_thing", "sample", "kinds/get_thing")
        ];
        var project = new EngineProjectCatalog("Unreal Engine", entries, []);
        var named = EngineProjectResourceGenerator.Create("GetterFixture", project, [], default);
        var reversed = EngineProjectResourceGenerator.Create("GetterFixture", project with { Entries = entries.Reverse().ToArray() }, [], default);
        Assert.Equal(named.Bindings.Select(binding => (binding.Entry.Location, binding.Expression)),
            reversed.Bindings.Select(binding => (binding.Entry.Location, binding.Expression)));
        Assert.Contains(named.Bindings, binding => binding.Expression == "game.Resources.Scripts.ancestry");
        Assert.Contains(named.Bindings, binding => binding.Expression == "game.Resources.Scripts.get_ancestry_2");
        Assert.Contains(named.Bindings, binding => binding.Expression == "game.Resources.Scripts.Get_ancestry");
        Assert.Contains(named.Bindings, binding => binding.Expression == "game.Resources.Scripts.range_2");
        Assert.Contains(named.Bindings, binding => binding.Expression == "game.Resources.Scripts.@class");
        Assert.Contains(named.Bindings, binding => binding.Group == "get_ancestrys_2");
        Assert.Contains(named.Bindings, binding => binding.Group == "Get_ancestrys");
        Assert.Contains(named.Bindings, binding => binding.Group == "things_2");

        string executable = Path.Combine(fixture.Directory, "Game.exe");
        File.WriteAllBytes(executable, fixture.Bytes);
        var plan = await GeneralNativeHelperGenerator.PlanAsync(new GameProfile { DisplayName = "Getter Fixture", ExecutablePath = executable }, default, null, project);
        var built = await GameHelperGenerator.BuildAsync(plan, Path.Combine(fixture.Directory, "helper"));
        var assembly = Assembly.Load(File.ReadAllBytes(built.DllPath));
        object game = Activator.CreateInstance(assembly.GetType(plan.Prefix + "Game")!, new OfflineGlobals().Api)!;
        var rows = JsonSerializer.Deserialize<RuntimeMemberIndex[]>(plan.MemberIndexJson!, JsonDefaults.Options)!
            .Where(row => row.Kind == "ProjectResource").ToArray();
        Assert.Equal(entries.Length, rows.Length);
        foreach (var row in rows)
        {
            object current = game;
            foreach (string part in row.HelperName!.Split('.').Skip(1))
                current = current.GetType().GetProperty(part.TrimStart('@'))!.GetValue(current)!;
            Assert.Equal(project.GetByLocation(row.Signature), Assert.IsType<EngineProjectEntry>(current));
        }
    }

    [Fact]
    public void LargeProjectsWithRepeatedBasenamesKeepAllNamedShortcuts()
    {
        var entries = Enumerable.Range(0, 16_384).Select(index => new EngineProjectEntry("Script", "index.gd", $"res://folder{index:D5}/index.gd")).ToArray();
        var plan = EngineProjectResourceGenerator.Create("Fixture", new("Godot", entries, []), [], default);
        Assert.Equal(entries.Length, plan.Bindings.Count);
        Assert.Equal(entries.Length, plan.Bindings.Select(binding => binding.Expression).Distinct().Count());
    }

    [Fact]
    public async Task EmptyProjectStarterCompilesAndExplainsHowToContinue()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        string executable = Path.Combine(fixture.Directory, "Game.exe");
        File.WriteAllBytes(executable, fixture.Bytes);
        var profile = new GameProfile { DisplayName = "Empty Godot", ExecutablePath = executable };
        var plan = await GeneralNativeHelperGenerator.PlanAsync(profile, default, null, new("Godot", [], ["The PCK directory is encrypted."]));
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(fixture.Directory, "helper"));
        var diagnostics = CSharpScript.Create(plan.StarterOverride!, ScriptOptions.Default
            .AddReferences(typeof(EngineProjectCatalog).Assembly.Location, build.DllPath), typeof(OfflineGlobals)).Compile();
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("No readable project resources", plan.StarterOverride!);
        Assert.Contains("Custom helper recipes", plan.StarterOverride!);
    }

    public sealed class OfflineGlobals
    {
        public ITrainerScriptApi Api { get; } = new OfflineApi();
        public CancellationToken Cancellation => CancellationToken.None;
        public List<string> Logs { get; } = [];
        public void Log(object? value) => Logs.Add(value?.ToString() ?? "");
    }

    private sealed class OfflineApi : ITrainerScriptApi
    {
        public CancellationToken Cancellation => CancellationToken.None;
        public ulong Resolve(AddressRecipe recipe) => throw new InvalidOperationException("Unexpected target access.");
        public T Read<T>(ulong address) where T : struct => throw new InvalidOperationException("Unexpected target access.");
        public void Write<T>(ulong address, T value) where T : struct => throw new InvalidOperationException("Unexpected target access.");
        public void Log(object? value) => throw new InvalidOperationException("Unexpected target access.");
        public void ReportState(string key, string label, string value, string? subject = null) => throw new InvalidOperationException("Unexpected target access.");
        public Task Delay(int milliseconds) => throw new InvalidOperationException("Unexpected target access.");
    }
}
