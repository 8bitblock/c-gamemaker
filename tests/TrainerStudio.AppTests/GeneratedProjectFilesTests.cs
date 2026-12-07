using System.IO;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class GeneratedProjectFilesTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "TrainerStudio.GeneratedFiles." + Guid.NewGuid().ToString("N"));
    public GeneratedProjectFilesTests() => Directory.CreateDirectory(directory);
    public void Dispose() => Directory.Delete(directory, true);

    [Fact]
    public async Task GeneratedRuntimeAndNestedSourceAreRetainedWithBuilderOnlySymbols()
    {
        string generated = Path.Combine(directory, "generated"), source = Path.Combine(generated, "source");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(generated, "Helper.dll"), "fixture binary");
        await File.WriteAllTextAsync(Path.Combine(generated, "Helper.pdb"), "fixture symbols");
        await File.WriteAllTextAsync(Path.Combine(source, "Helper.cs"), "public class Helper {}");
        var profile = new GameProfile();
        var files = await GeneratedProjectFiles.ImportAsync(generated, Path.Combine(directory, "owned"), profile.Id);
        GeneratedProjectFiles.Merge(profile, files);
        Assert.Equal(3, profile.Files.Count);
        Assert.Single(profile.Files, file => file.IncludeInNextBuild && !file.BuilderOnly);
        Assert.Contains(profile.Files, file => file.RelativePath.EndsWith("source/Helper.cs") && file.BuilderOnly);
        Directory.Delete(generated, true);
        ProjectFileStore.Verify(profile.Files);
    }

    [Fact]
    public async Task ReimportKeepsFileIdentityAndSelectionButUpdatesOwnedContent()
    {
        string generated = Path.Combine(directory, "generated"); Directory.CreateDirectory(generated);
        string dll = Path.Combine(generated, "Helper.dll"); await File.WriteAllTextAsync(dll, "first");
        var profile = new GameProfile(); string owned = Path.Combine(directory, "owned");
        GeneratedProjectFiles.Merge(profile, await GeneratedProjectFiles.ImportAsync(generated, owned, profile.Id));
        Guid id = profile.Files.Single().Id; string original = profile.Files.Single().StoredPath;
        profile.Files[0].IncludeInNextBuild = false;
        await File.WriteAllTextAsync(dll, "second");
        GeneratedProjectFiles.Merge(profile, await GeneratedProjectFiles.ImportAsync(generated, owned, profile.Id));
        Assert.Single(profile.Files); Assert.Equal(id, profile.Files[0].Id); Assert.False(profile.Files[0].IncludeInNextBuild);
        Assert.Equal("second", await File.ReadAllTextAsync(profile.Files[0].StoredPath));
        Assert.Equal("first", await File.ReadAllTextAsync(original));
    }
}
