using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace TrainerStudio.HelperRuntime.ClrFramework;

/// <summary>Enabled only for a Maker/Launcher child through its process environment.</summary>
public sealed class GameAppDomainManager : AppDomainManager
{
    private static int initialized;
    private const string RuntimeDirectory = "TrainerStudio.HelperRuntime/ClrFramework";

    public override void InitializeNewDomain(AppDomainSetup appDomainInfo)
    {
        // Do not execute game logic, resolve game types, or load a dependency
        // before the private resolver has been installed.
        if (!AppDomain.CurrentDomain.IsDefaultAppDomain() || Interlocked.Exchange(ref initialized, 1) != 0) return;
        string executable;
        using (var process = Process.GetCurrentProcess()) executable = process.MainModule!.FileName;
        string gameDirectory = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        string expected = Path.GetFullPath(Path.Combine(gameDirectory, RuntimeDirectory));
        string? configured = Environment.GetEnvironmentVariable("TRAINER_STUDIO_CLR_RUNTIME_ROOT");
        if (string.IsNullOrWhiteSpace(configured) || !Path.IsPathRooted(configured) ||
            !Path.GetFullPath(configured).Equals(expected, StringComparison.OrdinalIgnoreCase)) return;
        string bootstrapDirectory = Path.GetDirectoryName(typeof(GameAppDomainManager).Assembly.Location)!;
        if (!Path.GetFullPath(bootstrapDirectory).Equals(gameDirectory, StringComparison.OrdinalIgnoreCase)) return;

        AppDomain.CurrentDomain.AssemblyResolve += (_, args) => ResolveDependency(expected, args.Name);
        // Dependency resolution is also used by a headless bootstrap test. The
        // actual provider always checks the executable's exact supported hash.
        ThreadPool.QueueUserWorkItem(_ => StartProvider(expected, executable));
    }

    private static Assembly? ResolveDependency(string directory, string displayName)
    {
        var requested = new AssemblyName(displayName);
        if (requested.Name is not ("TrainerStudio.HelperRuntime" or "Newtonsoft.Json" or "0Harmony")) return null;
        string file = Path.Combine(directory, requested.Name + ".dll");
        if (!File.Exists(file)) return null;
        // Terraria embeds Newtonsoft 10. Its own resolver must continue to
        // serve that identity while this bridge loads Newtonsoft 13 privately.
        var actual = AssemblyName.GetAssemblyName(file);
        if (!actual.FullName.Equals(requested.FullName, StringComparison.OrdinalIgnoreCase)) return null;
        return Assembly.LoadFrom(file);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StartProvider(string folder, string executable)
    {
        try
        {
            // Keep provider/dependency type loading inside this catch. A direct
            // reference can fail while this method itself is being JIT compiled.
            typeof(GameAppDomainManager).Assembly.GetType("TrainerStudio.HelperRuntime.ClrFramework.FrameworkProvider", true)!
                .GetMethod("Start", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, new object[] { folder, executable });
        }
        catch (Exception error) { RuntimeLog.Write(folder, "Helper runtime unavailable: " + error); }
    }
}

internal static class RuntimeLog
{
    internal static void Write(string folder, string message)
    {
        try { File.AppendAllText(Path.Combine(folder, "helper-runtime.log"), DateTimeOffset.UtcNow.ToString("O") + " " + message + Environment.NewLine); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal static string Hash(string file)
    {
        using (var input = File.OpenRead(file)) using (var sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "");
    }
}
