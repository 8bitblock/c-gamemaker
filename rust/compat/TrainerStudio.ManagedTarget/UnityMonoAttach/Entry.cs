using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using TrainerStudio.Core;

namespace TrainerStudio.HelperRuntime.UnityMonoAttach;

/// <summary>
/// Entry points of Trainer Studio's attached Unity Mono runtime. The native loader calls <see cref="Start"/> on its own
/// thread inside the game's Mono domain and <see cref="Pump"/> on Unity's main thread. No mod loader is involved.
/// </summary>
public static class Entry
{
    private static readonly object StartGate = new object(), PumpGate = new object();
    // Typed as object so this class loads before the assembly resolver can find the runtime's dependencies.
    private static object? server;
    private static Assembly? strippedRuntime;
    private static string directory = "", logPath = "";
    private static bool pumpFaultLogged;

    /// <summary>Starts or extends the runtime from a worker-written configuration. Returns an empty string or the failure; never throws.</summary>
    public static string Start(string configPath)
    {
        try
        {
            lock (StartGate)
            {
                if (directory.Length == 0)
                {
                    Lifetime.Register();
                    Environment.SetEnvironmentVariable("TRAINER_STUDIO_RUST_MANAGED_TARGET", Path.Combine(Path.GetDirectoryName(typeof(Entry).Assembly.Location)!, "studio_managed_target.dll"));
                    LoadStrippedProfileIfNeeded();
                    directory = Path.GetDirectoryName(Path.GetFullPath(typeof(Entry).Assembly.Location))!;
                    AppDomain.CurrentDomain.AssemblyResolve += Resolve;
                }
                StartFromConfiguration(configPath);
                return "";
            }
        }
        catch (Exception error)
        {
            Log("Start failed: " + error);
            string message = error.GetBaseException().Message;
            return string.IsNullOrEmpty(message) ? error.GetBaseException().GetType().FullName ?? "Startup failed." : message;
        }
    }

    /// <summary>Runs queued helper operations on Unity's main thread; called by the loader's window-message hook.</summary>
    public static void Pump()
    {
        try { PumpCore(); }
        catch (Exception error)
        {
            if (!pumpFaultLogged) { pumpFaultLogged = true; Log("Game-thread pump failed: " + error); }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StartFromConfiguration(string configPath)
    {
        var config = RuntimeProvider.MonoConfiguration(configPath);
        logPath = Path.Combine(Path.GetDirectoryName(Required(config, "log"))!, "managed.log");
        StartServer(config);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StartServer(Dictionary<string, string> config)
    {
        string bindings = Required(config, "bindings"), game = Required(config, "game");
        lock (PumpGate)
        {
            if (server is HelperRuntimeServer current) current.ReloadFromDirectory(bindings, game, HelperRuntimeKind.UnityMono);
            else server = HelperRuntimeServer.FromDirectory(bindings, game, HelperRuntimeKind.UnityMono);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PumpCore()
    {
        lock (PumpGate) if (server is HelperRuntimeServer current) current.PumpBatch();
    }

    // The game's probing paths never include Trainer Studio's private folder.
    private static void LoadStrippedProfileIfNeeded()
    {
        string framework = Path.GetDirectoryName(typeof(object).Assembly.Location) ?? "";
        foreach (string required in new[] { "System.Numerics.dll", "System.Data.dll", "System.Runtime.Serialization.dll", "System.Xml.Linq.dll" })
        {
            if (File.Exists(Path.Combine(framework, required))) continue;
            using var resource = typeof(Entry).Assembly.GetManifestResourceStream("TrainerStudio.HelperRuntime.StrippedMono.dll")
                ?? throw new InvalidDataException("Rebuild the Mono attach components to include the stripped Unity profile.");
            using var contents = new MemoryStream();
            resource.CopyTo(contents);
            strippedRuntime = Assembly.Load(contents.ToArray());
            Log("Using the stripped Unity Mono profile (" + required + " is unavailable).");
            return;
        }
    }

    private static Assembly? Resolve(object? sender, ResolveEventArgs args)
    {
        string name = new AssemblyName(args.Name).Name ?? "";
        if (strippedRuntime != null) return name == "TrainerStudio.HelperRuntime" ? strippedRuntime : null;
        if (name != "TrainerStudio.HelperRuntime" && name != "Newtonsoft.Json") return null;
        string path = Path.Combine(directory, name + ".dll");
        foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
        {
            try { if (string.Equals(Path.GetFullPath(loaded.Location), path, StringComparison.OrdinalIgnoreCase)) return loaded; }
            catch (Exception) { }
        }
        return File.Exists(path) ? Assembly.LoadFrom(path) : null;
    }

    private static string Required(Dictionary<string, string> config, string key) =>
        config.TryGetValue(key, out string? value) && value.Length != 0 ? value : throw new InvalidDataException("The runtime configuration is missing " + key + ".");

    private static void Log(string message)
    {
        if (logPath.Length == 0) return;
        try { File.AppendAllText(logPath, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture) + " " + message + Environment.NewLine); }
        catch (Exception) { }
    }
}
