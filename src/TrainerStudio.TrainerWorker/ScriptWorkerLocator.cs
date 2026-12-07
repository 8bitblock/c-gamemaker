namespace TrainerStudio.TrainerWorker;

internal static class ScriptWorkerLocator
{
    private const string Executable = "TrainerStudio.ScriptWorker.exe";

    internal static string ResolvePath(string baseDirectory, string? configuredPath = null)
    {
        if (!string.IsNullOrEmpty(configuredPath) && File.Exists(configuredPath)) return Path.GetFullPath(configuredPath);
        baseDirectory = Path.GetFullPath(baseDirectory);
        string packaged = Path.GetFullPath(Path.Combine(baseDirectory, "..", "script", Executable));
        if (File.Exists(packaged)) return packaged;

        string[] segments = baseDirectory.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string configuration = segments.Contains("Release", StringComparer.OrdinalIgnoreCase) ? "Release" : "Debug";
        bool architectureSpecific = segments.Any(part => part is "win-x64" or "win-x86");
        // Trainer and script workers run as x64. Match the running configuration
        // and prefer an ordinary/RID build in the same order as the parent worker.
        for (DirectoryInfo? directory = new(baseDirectory); directory is not null; directory = directory.Parent)
        {
            string build = Path.Combine(directory.FullName, "src", "TrainerStudio.ScriptWorker", "bin", configuration, "net10.0-windows");
            string ordinary = Path.Combine(build, Executable), architecture = Path.Combine(build, "win-x64", Executable);
            foreach (string candidate in architectureSpecific ? new[] { architecture, ordinary } : new[] { ordinary, architecture })
                if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException($"The {configuration} script worker is missing. Build TrainerStudio.ScriptWorker in {configuration}, or restore the complete application package.");
    }
}
