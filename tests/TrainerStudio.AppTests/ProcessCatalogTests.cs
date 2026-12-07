using System.IO;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ProcessCatalogTests
{
    [Fact]
    public void RecognitionMatchesCanonicalFullPathInsteadOfExecutableName()
    {
        var profile = new GameProfile { ExecutablePath = @"C:\Games\One\Game.exe" };
        Assert.True(ProcessCatalog.Matches(profile, Entry(@"c:\games\one\sub\..\GAME.EXE")));
        Assert.False(ProcessCatalog.Matches(profile, Entry(@"C:\Games\Two\Game.exe")));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\0")]
    [InlineData("Game.exe")]
    [InlineData(null)]
    public void InvalidProfilePathsDoNotBreakProcessRefresh(string? path)
    {
        Assert.False(ProcessCatalog.Matches(new() { ExecutablePath = path! }, Entry(@"C:\Games\Game.exe")));
        Assert.False(ProcessCatalog.Matches(new() { ExecutablePath = @"C:\Games\Game.exe" }, Entry(path!)));
    }

    [Fact]
    public void AnyCpuManagedAssemblyUsesNativeX64Worker()
    {
        string assembly = TestTarget.FindBuilt("tests", "TrainerStudio.MemoryFixture", ".dll");
        Assert.Equal("x64", ProcessCatalog.ArchitectureForExecutable(assembly));
    }

    private static ProcessEntry Entry(string path) => new(1234, "Game", path, 1, "x64");
}
