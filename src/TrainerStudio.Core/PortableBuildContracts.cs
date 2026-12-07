namespace TrainerStudio.Core;

public sealed record PortableBuildRequest(Guid BundleId, IReadOnlyList<Guid> ProjectIds, string OutputPath,
    IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>? SelectedFileIds = null);
public sealed record PortableBuildResult(string ExePath, string BuildId, string SymbolsDirectory, IReadOnlyList<string> Diagnostics);
public sealed record PortableBuildProgress(string Phase, int Completed, int Total, string Message);
public sealed record PortableBundleManifest(int SchemaVersion, Guid BundleId, DateTimeOffset BuiltAt, IReadOnlyList<Guid> ProjectIds);
public sealed record PortableBundleExtraction(string BuildId, Guid BundleId, string Directory)
{
    public string RuntimeDirectory => Path.Combine(Directory, "runtime");
    public string DataDirectory => Path.Combine(Directory, "data");
    public string ExecutablePath => Path.Combine(RuntimeDirectory, "Trainer Launcher.exe");
}
