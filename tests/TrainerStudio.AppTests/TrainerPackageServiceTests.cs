using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class TrainerPackageServiceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.AppTests", Guid.NewGuid().ToString("N"));
    private static readonly byte[] Icon = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");

    [Fact]
    public async Task ExportAndImportPreserveControlsButResetMachineAndSessionSettings()
    {
        var service = new TrainerPackageService(new ProfileStore(root));
        var source = await ProfileAsync();
        string original = JsonSerializer.Serialize(source, JsonDefaults.Options);
        string archivePath = Path.Combine(root, "trainer.zip");
        await service.ExportAsync(source, archivePath);
        byte[] archiveBytes = await File.ReadAllBytesAsync(archivePath);
        string target = Path.Combine(root, "NewTarget.exe");
        await File.WriteAllTextAsync(target, "Test fixture");

        var imported = await service.ImportAsync(archivePath, target);

        Assert.NotEqual(source.Id, imported.Id);
        Assert.Equal(source.DisplayName, imported.DisplayName);
        Assert.Equal(source.Controls.Count, imported.Controls.Count);
        Assert.All(imported.Controls, control => Assert.DoesNotContain(source.Controls, original => original.Id == control.Id));
        Assert.Equal(source.Controls[1].Script, imported.Controls[1].Script);
        Assert.Equal("game.dll", imported.Controls[2].Recipe.Module);
        Assert.Equal(target, imported.ExecutablePath);
        Assert.Equal(target, imported.LaunchExecutablePath);
        Assert.Equal(root, imported.WorkingDirectory);
        Assert.Empty(imported.LaunchArguments);
        Assert.Empty(imported.SourceRoot);
        Assert.Equal("127.0.0.1:10000", imported.MonoEndpoint);
        Assert.Null(imported.ExpectedSha256);
        Assert.All(imported.Controls, control => Assert.Null(control.Recipe.SessionId));
        Assert.Equal(0UL, imported.Controls[0].Recipe.Address);
        Assert.Equal(Icon, await File.ReadAllBytesAsync(imported.IconPath));
        Assert.StartsWith(Path.Combine(root, "icons") + Path.DirectorySeparatorChar, imported.IconPath);
        Assert.NotEqual(source.IconPath, imported.IconPath);
        Assert.Equal(original, JsonSerializer.Serialize(source, JsonDefaults.Options));
        Assert.Equal(archiveBytes, await File.ReadAllBytesAsync(archivePath));
        Assert.False(File.Exists(Path.Combine(root, "profiles.json")));
        Assert.False(Directory.Exists(Path.Combine(root, "published")));
    }

    [Fact]
    public async Task DuplicatePreservesLaunchSettingsAndCreatesIndependentIdsAndIcon()
    {
        var source = await ProfileAsync();
        string before = JsonSerializer.Serialize(source, JsonDefaults.Options);
        var duplicate = await new TrainerPackageService(new ProfileStore(root)).DuplicateAsync(source);

        Assert.NotEqual(source.Id, duplicate.Id);
        Assert.Equal(source.DisplayName + " (copy)", duplicate.DisplayName);
        Assert.Equal(source.ExecutablePath, duplicate.ExecutablePath);
        Assert.Equal(source.LaunchExecutablePath, duplicate.LaunchExecutablePath);
        Assert.Equal(source.LaunchArguments, duplicate.LaunchArguments);
        Assert.Equal(source.ExpectedSha256, duplicate.ExpectedSha256);
        Assert.Equal(source.SourceRoot, duplicate.SourceRoot);
        Assert.Equal(source.MonoEndpoint, duplicate.MonoEndpoint);
        Assert.NotEqual(source.Controls[0].Id, duplicate.Controls[0].Id);
        Assert.Null(duplicate.Controls[0].Recipe.SessionId);
        Assert.Equal(0UL, duplicate.Controls[0].Recipe.Address);
        Assert.NotEqual(source.IconPath, duplicate.IconPath);
        Assert.Equal(Icon, await File.ReadAllBytesAsync(duplicate.IconPath));
        duplicate.Controls[2].Recipe.PointerOffsets[0] = 999;
        Assert.Equal(before, JsonSerializer.Serialize(source, JsonDefaults.Options));
    }

    [Theory]
    [InlineData("../outside.exe")]
    [InlineData("..\\outside.exe")]
    [InlineData("C:\\outside.exe")]
    [InlineData("worker.exe")]
    [InlineData("icons/icon.png")]
    [InlineData("project.json")]
    public async Task ImportRejectsUnexpectedTraversalOrDuplicateEntries(string entryName)
    {
        var source = await ProfileAsync(); source.IconPath = "";
        string package = await CreatePackageAsync(new { schemaVersion = 1, profile = source }, (entryName, Encoding.UTF8.GetBytes("untrusted")));
        byte[] original = await File.ReadAllBytesAsync(package);
        await Assert.ThrowsAsync<InvalidDataException>(() => new TrainerPackageService(new ProfileStore(root)).ImportAsync(package, source.ExecutablePath));
        Assert.Equal(original, await File.ReadAllBytesAsync(package));
        Assert.False(Directory.Exists(Path.Combine(root, "icons")));
    }

    [Fact]
    public async Task ImportRejectsNewerSchemaWithoutCopyingItsIcon()
    {
        var source = await ProfileAsync(); source.IconPath = "icon.png";
        string package = await CreatePackageAsync(new { schemaVersion = 99, profile = source }, ("icon.png", Icon));
        await Assert.ThrowsAsync<InvalidDataException>(() => new TrainerPackageService(new ProfileStore(root)).ImportAsync(package, source.ExecutablePath));
        Assert.False(Directory.Exists(Path.Combine(root, "icons")));
    }

    [Fact]
    public async Task ImportRejectsOutsideIconReferencesWithoutReadingThem()
    {
        var source = await ProfileAsync(); // Absolute source icon must never be loaded from an imported document.
        string package = await CreatePackageAsync(new { schemaVersion = 1, profile = source });
        await Assert.ThrowsAsync<InvalidDataException>(() => new TrainerPackageService(new ProfileStore(root)).ImportAsync(package, source.ExecutablePath));
        Assert.False(Directory.Exists(Path.Combine(root, "icons")));
    }

    [Fact]
    public async Task ImportRejectsCompressedOversizedIconBeforeWritingFiles()
    {
        var source = await ProfileAsync(); source.IconPath = "icon.png";
        string package = await CreatePackageAsync(new { schemaVersion = 1, profile = source }, ("icon.png", new byte[4 * 1024 * 1024 + 1]));
        Assert.True(new FileInfo(package).Length < 100_000);
        await Assert.ThrowsAsync<InvalidDataException>(() => new TrainerPackageService(new ProfileStore(root)).ImportAsync(package, source.ExecutablePath));
        Assert.False(Directory.Exists(Path.Combine(root, "icons")));
    }

    [Fact]
    public async Task FailedExportKeepsPreviousPackageAndDoesNotAlterProfile()
    {
        var source = await ProfileAsync();
        var service = new TrainerPackageService(new ProfileStore(root));
        string package = Path.Combine(root, "trainer.zip");
        await service.ExportAsync(source, package);
        byte[] previous = await File.ReadAllBytesAsync(package);
        source.IconPath = Path.Combine(root, "missing.png");
        await Assert.ThrowsAsync<FileNotFoundException>(() => service.ExportAsync(source, package));
        Assert.Equal(previous, await File.ReadAllBytesAsync(package));
        Assert.Empty(Directory.GetFiles(root, ".trainer-export.*.tmp"));
    }

    [Fact]
    public async Task ImportWithoutIconDoesNotCreateIconStorage()
    {
        var source = await ProfileAsync(); source.IconPath = "";
        var service = new TrainerPackageService(new ProfileStore(root));
        string package = Path.Combine(root, "trainer.zip");
        await service.ExportAsync(source, package);
        var imported = await service.ImportAsync(package, source.ExecutablePath);
        Assert.Empty(imported.IconPath);
        Assert.False(Directory.Exists(Path.Combine(root, "icons")));
    }

    private async Task<GameProfile> ProfileAsync()
    {
        Directory.CreateDirectory(root);
        string executable = Path.Combine(root, "Game.exe"), icon = Path.Combine(root, "original.png");
        await File.WriteAllTextAsync(executable, "Test fixture");
        await File.WriteAllBytesAsync(icon, Icon);
        return new()
        {
            DisplayName = "Portable project", ExecutablePath = executable, LaunchExecutablePath = @"C:\OtherMachine\Launcher.exe", LaunchArguments = "--local-file C:\\private.txt",
            WorkingDirectory = @"C:\OtherMachine", SourceRoot = @"C:\OtherMachine\Source", MonoEndpoint = "192.0.2.10:10000", IconPath = icon, ExpectedSha256 = new string('A', 64),
            Controls =
            [
                new() { Name = "Session value", Recipe = new() { Kind = AddressKind.Absolute, Address = 0x123456, SessionId = Guid.NewGuid() } },
                new() { Name = "Saved script", Kind = ControlKind.Script, Script = "throw new Exception(\"Import must not execute this script\");" },
                new() { Name = "Pointers", Recipe = new() { Kind = AddressKind.PointerChain, Module = @"C:\OtherMachine\game.dll", Offset = 16, PointerOffsets = [8, 4] } }
            ]
        };
    }
    private async Task<string> CreatePackageAsync(object document, params (string Name, byte[] Data)[] entries)
    {
        string path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        await using (var project = archive.CreateEntry("project.json").Open())
            await project.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(document, JsonDefaults.Options));
        foreach (var entry in entries)
        {
            await using var output = archive.CreateEntry(entry.Name).Open();
            await output.WriteAsync(entry.Data);
        }
        return path;
    }
    public void Dispose()
    {
        string expectedParent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.AppTests")) + Path.DirectorySeparatorChar;
        string target = Path.GetFullPath(root);
        if (target.StartsWith(expectedParent, StringComparison.OrdinalIgnoreCase) && Directory.Exists(target)) Directory.Delete(target, recursive: true);
    }
}
