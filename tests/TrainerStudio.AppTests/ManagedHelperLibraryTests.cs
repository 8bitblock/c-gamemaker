using System.IO;
using System.Reflection;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ManagedHelperLibraryTests
{
    [Fact]
    public async Task EntireCatalogBuildsMultipleGroupsWithoutExecutingAnyField()
    {
        string folder = Path.Combine(Path.GetTempPath(), "TrainerStudio.ManagedLibrary." + Guid.NewGuid().ToString("N"));
        var values = Enumerable.Range(0, 70).Select(index => new ManagedFieldCandidate(Guid.NewGuid(), "Value" + index, "Game.State.Value" + index,
            ValueKind.Int32, false, false, true, new() { Module = "Game.dll", TypeName = "Game.State", StaticField = "Value" + index,
                StaticFieldType = "System.Int32", ValueKind = ValueKind.Int32 }, "fixture")).ToArray();
        try
        {
            var catalog = new ManagedGameCatalog([], [], values, [], false);
            var build = await ManagedHelperLibraryGenerator.BuildAsync(catalog, "Game", folder);
            Assert.Equal(70, build.Values); Assert.Equal(3, build.Classes);
            var symbolSources = RustHelperEmitter.Enabled
                ? Directory.GetFiles(build.Directory, "*.il").ToDictionary(path => Path.GetFileName(path)!, File.ReadAllText)
                : Directory.GetFiles(Path.Combine(build.Directory, "source"), "*.cs").ToDictionary(path => "source/" + Path.GetFileName(path), File.ReadAllText);
            HelperSymbols.AssertMatches(build.DllPath, build.PdbPath, symbolSources);
            var assembly = Assembly.Load(await File.ReadAllBytesAsync(build.DllPath));
            if (RustHelperEmitter.Enabled) Assert.Contains("TrainerStudio.RustHelper.json", assembly.GetManifestResourceNames());
            Assert.Equal(3, assembly.GetExportedTypes().Length);
            Assert.Equal(70, assembly.GetExportedTypes().Sum(type => type.GetMethods().Count(method => method.Name.StartsWith("ReadValue", StringComparison.Ordinal))));
            Assert.True(File.Exists(Path.Combine(build.Directory, "helpers.json")));
            Assert.Contains("not", await File.ReadAllTextAsync(Path.Combine(build.Directory, "README.txt")));
        }
        finally
        {
            string absolute = Path.GetFullPath(folder);
            Assert.StartsWith(Path.Combine(Path.GetTempPath(), "TrainerStudio.ManagedLibrary."), absolute);
            if (Directory.Exists(absolute)) Directory.Delete(absolute, recursive: true);
        }
    }

    [Fact]
    public void SelectedHelperRejectsOversizedSetsAndPreservesNamedRoute()
    {
        var candidate = new ManagedFieldCandidate(Guid.NewGuid(), "Character_GodMode", "Game.Character.controlled.GodMode", ValueKind.UInt8, true, false, true,
            new() { Module = "Game.dll", TypeName = "Game.Character", StaticField = "GodMode", StaticFieldType = "System.Boolean", ValueKind = ValueKind.UInt8, IsBoolean = true }, "");
        var definition = ManagedHelperLibraryGenerator.Definition([candidate], "Player helper");
        Assert.Equal("Player_helper", definition.ClassName);
        Assert.Equal(candidate.Id, Assert.Single(definition.Fields).Id);
        Assert.True(definition.Fields[0].Managed!.IsBoolean);
        definition.Fields[0].Managed!.StaticField = "Edited";
        Assert.Equal("GodMode", candidate.Recipe.StaticField);
        Assert.Throws<ArgumentException>(() => ManagedHelperLibraryGenerator.Definition(Enumerable.Range(0, 33).Select(i => candidate with { Id = Guid.NewGuid(), Name = "Field" + i }), "PlayerHelper"));
    }
}
