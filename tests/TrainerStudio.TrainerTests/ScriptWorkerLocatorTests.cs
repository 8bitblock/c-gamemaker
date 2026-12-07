using TrainerStudio.TrainerWorker;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class ScriptWorkerLocatorTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.ScriptLocatorTests", Guid.NewGuid().ToString("N"));
    private const string Worker = "TrainerStudio.ScriptWorker.exe";
    private string Touch(params string[] parts)
    {
        string path = Path.Combine([root, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, "fixture"); return path;
    }
    private string SourceBase(string configuration, bool architectureSpecific = false) => architectureSpecific
        ? Path.Combine(root, "src", "TrainerStudio.TrainerWorker", "bin", configuration, "net10.0-windows", "win-x64")
        : Path.Combine(root, "src", "TrainerStudio.TrainerWorker", "bin", configuration, "net10.0-windows");

    [Theory]
    [InlineData("Debug")]
    [InlineData("Release")]
    public void SourceWorkerUsesItsOwnConfigurationAndOrdinaryBuildFirst(string configuration)
    {
        string debug = Touch("src", "TrainerStudio.ScriptWorker", "bin", "Debug", "net10.0-windows", Worker);
        string release = Touch("src", "TrainerStudio.ScriptWorker", "bin", "Release", "net10.0-windows", Worker);
        Touch("src", "TrainerStudio.ScriptWorker", "bin", configuration, "net10.0-windows", "win-x64", Worker);
        Assert.Equal(configuration == "Release" ? release : debug, ScriptWorkerLocator.ResolvePath(SourceBase(configuration)));
    }

    [Fact]
    public void RuntimeSpecificSourceWorkerPrefersMatchingRuntimeBuild()
    {
        Touch("src", "TrainerStudio.ScriptWorker", "bin", "Release", "net10.0-windows", Worker);
        string expected = Touch("src", "TrainerStudio.ScriptWorker", "bin", "Release", "net10.0-windows", "win-x64", Worker);
        Assert.Equal(expected, ScriptWorkerLocator.ResolvePath(SourceBase("Release", architectureSpecific: true)));
    }

    [Fact]
    public void MissingConfigurationCannotSilentlyRunTheOtherConfiguration()
    {
        Touch("src", "TrainerStudio.ScriptWorker", "bin", "Debug", "net10.0-windows", Worker);
        var error = Assert.Throws<FileNotFoundException>(() => ScriptWorkerLocator.ResolvePath(SourceBase("Release")));
        Assert.Contains("Release", error.Message);
    }

    [Fact]
    public void PackagedWorkerPrefersItsSiblingScriptWorkerInsideASourceCheckout()
    {
        Touch("src", "TrainerStudio.ScriptWorker", "bin", "Debug", "net10.0-windows", Worker);
        string expected = Touch("artifacts", "portable", "workers", "script", Worker);
        Assert.Equal(expected, ScriptWorkerLocator.ResolvePath(Path.Combine(root, "artifacts", "portable", "workers", "memory")));
    }

    [Fact]
    public void ExplicitOverrideHasPrecedenceOverPackagedAndSourceWorkers()
    {
        Touch("src", "TrainerStudio.ScriptWorker", "bin", "Debug", "net10.0-windows", Worker);
        Touch("artifacts", "portable", "workers", "script", Worker);
        string expected = Touch("configured", Worker);
        Assert.Equal(expected, ScriptWorkerLocator.ResolvePath(Path.Combine(root, "artifacts", "portable", "workers", "memory"), expected));
    }

    public void Dispose()
    {
        string parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.ScriptLocatorTests")) + Path.DirectorySeparatorChar;
        string target = Path.GetFullPath(root);
        if (target.StartsWith(parent, StringComparison.OrdinalIgnoreCase) && Directory.Exists(target)) Directory.Delete(target, recursive: true);
    }
}
