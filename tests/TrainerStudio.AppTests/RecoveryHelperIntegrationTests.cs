using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class RecoveryHelperIntegrationTests
{
    [Fact]
    public async Task RecoveredNestedTypeBindsToActualGameModuleAndGeneratesWorkerCompilableHelper()
    {
        using var fixture = new RecoveryFixture();
        var files = fixture.CreateGame();
        var recovered = await ManagedAssemblyRecovery.LoadAsync(files.ExternalAssembly);
        var selected = Assert.Single(recovered.Types, type => type.FullName == "Recovered.Outer+Player");
        var document = await ManagedAssemblyRecovery.RecoverAsync(recovered, selected.MetadataToken, RecoveryLanguage.CSharp);
        Assert.Equal(selected.FullName, document.TypeFullName);
        Assert.Contains("Health", document.Text, StringComparison.Ordinal);
        Assert.False(File.Exists(fixture.InitializerMarker));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.cs", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.pdb", SearchOption.AllDirectories));

        var catalog = await ManagedGameDiscovery.DiscoverAsync(files.GameExecutable);
        var matched = await RecoveryHelperBinding.ResolveAsync(recovered, selected, catalog);
        Assert.Equal(files.GameAssembly, matched.Path);
        Assert.NotEqual(recovered.Path, matched.Path);
        var focused = await ManagedGameDiscovery.DiscoverAsync(files.GameExecutable, options: new()
        {
            TargetTypeFilter = selected.FullName,
            TargetModuleFilter = matched.Module
        });
        Assert.Equal(matched.Path, (await RecoveryHelperBinding.ResolveAsync(recovered, selected, focused)).Path);
        var health = Assert.Single(focused.Candidates, candidate => candidate.DisplayPath == "Recovered.Globals.Current.Health");
        Assert.Equal(ValueKind.Float32, health.ValueKind);
        Assert.Equal("Logic.dll", health.Recipe.Module);
        Assert.Equal(selected.FullName, health.Recipe.StaticFieldType);
        Assert.Equal(selected.FullName, Assert.Single(health.Recipe.FieldPath).DeclaringType);
        Assert.Equal("Logic.dll", Assert.Single(health.Recipe.FieldPath).DeclaringModule);
        Assert.DoesNotContain(focused.Candidates, candidate => candidate.DisplayPath.Contains("Computed", StringComparison.Ordinal));

        var definition = ManagedHelperLibraryGenerator.Definition([health], "RecoveredPlayerHelper");
        string inspect = TrainerHelperGenerator.GenerateScript(definition);
        var set = TrainerHelperGenerator.GenerateControl(definition, TrainerHelperAction.Set, definition.Fields[0].Id, "125");
        Assert.DoesNotContain("Dangerous", inspect, StringComparison.Ordinal);
        Assert.DoesNotContain("File.WriteAllText", inspect, StringComparison.Ordinal);
        Assert.True(TrainerCompatibility.CanRevalidate(set));
        await using var worker = new RpcClient(TestTarget.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        Assert.False((await worker.InvokeAsync<MemoryStatus>("memory.status")).Attached);
        foreach (string source in new[] { inspect, set.Script })
        {
            var compilation = await worker.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(source));
            Assert.True(compilation.Success, string.Join(Environment.NewLine, compilation.Diagnostics.Select(diagnostic => diagnostic.Message)));
        }
        Assert.False((await worker.InvokeAsync<MemoryStatus>("memory.status")).Attached);
        Assert.False(File.Exists(fixture.InitializerMarker));
    }

    [Fact]
    public async Task OverloadedRecoveredMethodKeepsTheExactNestedDeclaringTypeForHelperRouting()
    {
        using var fixture = new RecoveryFixture();
        var files = fixture.CreateGame();
        var recovered = await ManagedAssemblyRecovery.LoadAsync(files.ExternalAssembly);
        var selected = Assert.Single(recovered.Types, type => type.FullName == "Recovered.Outer+Player");
        var overloads = selected.Methods.Where(method => method.Name == "Adjust").ToArray();
        Assert.Equal(2, overloads.Length);
        Assert.NotEqual(overloads[0].MetadataToken, overloads[1].MetadataToken);
        Assert.NotEqual(overloads[0].DisplayName, overloads[1].DisplayName);
        var catalog = await ManagedGameDiscovery.DiscoverAsync(files.GameExecutable);
        foreach (var method in overloads)
        {
            var document = await ManagedAssemblyRecovery.RecoverAsync(recovered, method.MetadataToken, RecoveryLanguage.IL);
            Assert.Equal(selected.FullName, document.TypeFullName);
            var declaringType = Assert.Single(recovered.Types, type => type.FullName == document.TypeFullName);
            Assert.Equal(files.GameAssembly, (await RecoveryHelperBinding.ResolveAsync(recovered, declaringType, catalog)).Path);
        }
        Assert.False(File.Exists(fixture.InitializerMarker));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacingEitherRecoveredFileOrActualGameModuleInvalidatesThePreviouslyLoadedSelection(bool replaceGameModule)
    {
        using var fixture = new RecoveryFixture();
        var files = fixture.CreateGame();
        var recovered = await ManagedAssemblyRecovery.LoadAsync(files.ExternalAssembly);
        var selected = Assert.Single(recovered.Types, type => type.FullName == "Recovered.Outer+Player");
        var catalog = await ManagedGameDiscovery.DiscoverAsync(files.GameExecutable);
        await RecoveryHelperBinding.ResolveAsync(recovered, selected, catalog);
        string changed = replaceGameModule ? files.GameAssembly : files.ExternalAssembly;
        fixture.Compile("Logic", "namespace Recovered; public static class Globals { public static long Replaced; } public class Outer { public class Player { public double Health; } }",
            Path.GetDirectoryName(changed)!);

        await Assert.ThrowsAsync<InvalidOperationException>(() => RecoveryHelperBinding.ResolveAsync(recovered, selected, catalog));
        Assert.False(File.Exists(fixture.InitializerMarker));
    }

    [Fact]
    public async Task ExternalRenamedAssemblyCanBeRecoveredButCannotBindToAnUnrelatedModuleName()
    {
        using var fixture = new RecoveryFixture();
        var files = fixture.CreateGame();
        string renamed = Path.Combine(fixture.ExternalDirectory, "Renamed.dll");
        File.Move(files.ExternalAssembly, renamed);
        var recovered = await ManagedAssemblyRecovery.LoadAsync(renamed);
        var selected = Assert.Single(recovered.Types, type => type.FullName == "Recovered.Outer+Player");
        var document = await ManagedAssemblyRecovery.RecoverAsync(recovered, selected.MetadataToken, RecoveryLanguage.CSharp);
        Assert.Contains("Health", document.Text, StringComparison.Ordinal);
        var catalog = await ManagedGameDiscovery.DiscoverAsync(files.GameExecutable);
        await Assert.ThrowsAsync<InvalidOperationException>(() => RecoveryHelperBinding.ResolveAsync(recovered, selected, catalog));
    }

    [Fact]
    public async Task IdenticalModulesInTwoGameFoldersAreAmbiguousEvenWhenTheirBytesMatch()
    {
        using var fixture = new RecoveryFixture();
        var files = fixture.CreateGame();
        var recovered = await ManagedAssemblyRecovery.LoadAsync(files.ExternalAssembly);
        var selected = Assert.Single(recovered.Types, type => type.FullName == "Recovered.Outer+Player");
        string secondDirectory = Path.Combine(fixture.GameDirectory, "Extra_Data", "Managed");
        Directory.CreateDirectory(secondDirectory);
        File.Copy(files.GameAssembly, Path.Combine(secondDirectory, "Logic.dll"));
        var catalog = await ManagedGameDiscovery.DiscoverAsync(files.GameExecutable);
        Assert.Equal(2, catalog.Assemblies.Count(assembly => assembly.Module == "Logic.dll"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => RecoveryHelperBinding.ResolveAsync(recovered, selected, catalog));
        Assert.Empty(catalog.Candidates);
    }

    [Fact]
    public async Task SameTypeNameInAnotherAssemblyDoesNotRedirectARecoveredTypesFieldPaths()
    {
        using var fixture = new RecoveryFixture();
        var files = fixture.CreateGame();
        fixture.Compile("Other", "namespace Recovered; public static class DifferentRoot { public static Outer.Player Current; } public class Outer { public class Player { public int OtherValue; } }", fixture.GameDirectory);
        var recovered = await ManagedAssemblyRecovery.LoadAsync(files.ExternalAssembly);
        var selected = Assert.Single(recovered.Types, type => type.FullName == "Recovered.Outer+Player");
        var catalog = await ManagedGameDiscovery.DiscoverAsync(files.GameExecutable);
        Assert.Equal(2, catalog.Types.Count(type => type.FullName == selected.FullName));
        var matched = await RecoveryHelperBinding.ResolveAsync(recovered, selected, catalog);
        Assert.Equal("Logic.dll", matched.Module);
        var focused = await ManagedGameDiscovery.DiscoverAsync(files.GameExecutable, options: new() { TargetTypeFilter = selected.FullName, TargetModuleFilter = matched.Module });
        Assert.Contains(focused.Candidates, candidate => candidate.DisplayPath == "Recovered.Globals.Current.Health");
        Assert.DoesNotContain(focused.Candidates, candidate => candidate.DisplayPath.Contains("OtherValue", StringComparison.Ordinal));
        Assert.All(focused.Candidates, candidate => Assert.Equal("Logic.dll", candidate.Recipe.Module));
    }

    [Fact]
    public async Task TypeTokenAndNestedMetadataNameMustBelongToTheRecoveredAssemblyTogether()
    {
        using var fixture = new RecoveryFixture();
        var files = fixture.CreateGame();
        var recovered = await ManagedAssemblyRecovery.LoadAsync(files.ExternalAssembly);
        var selected = Assert.Single(recovered.Types, type => type.FullName == "Recovered.Outer+Player");
        var other = Assert.Single(recovered.Types, type => type.FullName == "Recovered.Globals");
        var catalog = await ManagedGameDiscovery.DiscoverAsync(files.GameExecutable);
        await Assert.ThrowsAsync<InvalidOperationException>(() => RecoveryHelperBinding.ResolveAsync(recovered, selected with { MetadataToken = other.MetadataToken }, catalog));
        await Assert.ThrowsAsync<InvalidOperationException>(() => RecoveryHelperBinding.ResolveAsync(recovered, selected with { FullName = "Recovered.Outer.Player" }, catalog));
    }

    private sealed record GameFiles(string GameExecutable, string GameAssembly, string ExternalAssembly);

    private sealed class RecoveryFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "TrainerStudio.RecoveryIntegration." + Guid.NewGuid().ToString("N"));
        public string GameDirectory => Path.Combine(Root, "game");
        public string ExternalDirectory => Path.Combine(Root, "external");
        public string InitializerMarker => Path.Combine(Root, "initializer-must-not-run.txt");

        public RecoveryFixture()
        {
            Directory.CreateDirectory(GameDirectory);
            Directory.CreateDirectory(ExternalDirectory);
        }

        public GameFiles CreateGame()
        {
            string executable = Compile("GameHost", "public static class Entry { public static void Main() { } }", GameDirectory, executable: true);
            string assembly = Compile("Logic", $$"""
                using System;
                using System.Runtime.CompilerServices;
                namespace Recovered;
                public static class Globals {
                    [ModuleInitializer] public static void DangerousInitialize() => System.IO.File.WriteAllText({{SymbolDisplay.FormatLiteral(InitializerMarker, true)}}, "executed");
                    public static Outer.Player Current;
                }
                public class Outer {
                    public class Player {
                        public float Health;
                        public int Shield;
                        public int Computed => throw new Exception("This getter must not execute during recovery or compilation.");
                        public int Adjust(int amount) => amount + 7;
                        public int Adjust(string amount) => amount.Length;
                    }
                }
                """, GameDirectory);
            string external = Path.Combine(ExternalDirectory, Path.GetFileName(assembly));
            File.Copy(assembly, external);
            return new(executable, assembly, external);
        }

        public string Compile(string assemblyName, string source, string directory, bool executable = false)
        {
            string path = Path.Combine(directory, assemblyName + (executable ? ".exe" : ".dll"));
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(file => MetadataReference.CreateFromFile(file));
            var compilation = CSharpCompilation.Create(assemblyName, [CSharpSyntaxTree.ParseText(source)], references,
                new CSharpCompilationOptions(executable ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary,
                    optimizationLevel: OptimizationLevel.Release, deterministic: true));
            using var file = File.Create(path);
            var result = compilation.Emit(file);
            Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
            return path;
        }

        public void Dispose()
        {
            string full = Path.GetFullPath(Root);
            string parent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            if (!string.Equals(Path.GetDirectoryName(full), parent, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(full).StartsWith("TrainerStudio.RecoveryIntegration.", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected test cleanup path.");
            Directory.Delete(full, recursive: true);
        }
    }
}
