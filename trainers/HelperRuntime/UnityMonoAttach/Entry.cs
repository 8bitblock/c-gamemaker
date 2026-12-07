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
    private static readonly HashSet<string> Served = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    // Typed as object so this class loads before the assembly resolver can find the runtime's dependencies.
    private static object? server;
    private static Assembly? strippedRuntime;
    private static string directory = "", logPath = "";
    private static Func<object, bool>? pendingProbe;
    private static bool probeResolved, pumpFaultLogged;

    /// <summary>Starts or extends the runtime from a worker-written configuration. Returns an empty string or the failure; never throws.</summary>
    public static string Start(string configPath)
    {
        try
        {
            lock (StartGate)
            {
                var config = ReadConfig(configPath);
                logPath = Path.Combine(Path.GetDirectoryName(Required(config, "log"))!, "managed.log");
                if (directory.Length == 0)
                {
                    Lifetime.Register();
                    LoadStrippedProfileIfNeeded();
                    directory = Path.GetDirectoryName(Path.GetFullPath(typeof(Entry).Assembly.Location))!;
                    AppDomain.CurrentDomain.AssemblyResolve += Resolve;
                }
                StartServer(config);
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
    private static void StartServer(Dictionary<string, string> config)
    {
        using (var process = Process.GetCurrentProcess())
        {
            if (process.Id.ToString(CultureInfo.InvariantCulture) != Required(config, "pid") ||
                Math.Abs(process.StartTime.ToUniversalTime().Ticks - long.Parse(Required(config, "started"), CultureInfo.InvariantCulture)) > TimeSpan.TicksPerSecond)
                throw new InvalidOperationException("The runtime configuration belongs to another process.");
        }
        string binding = Required(config, "binding"), bindings = Required(config, "bindings"), game = Required(config, "game");
        if (!HelperRuntimeValidation.IsHash(binding)) throw new InvalidDataException("The runtime configuration has an invalid binding.");
        if (Served.Contains(binding) && Volatile.Read(ref server) is not null) return;
        var next = Volatile.Read(ref server) as HelperRuntimeServer;
        if (next is null)
        {
            next = HelperRuntimeServer.FromDirectory(bindings, game, HelperRuntimeKind.UnityMono);
            Volatile.Write(ref server, next);
            _ = next.Completion.ContinueWith(task => Log("Helper runtime transport stopped: " + task.Exception), System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
        }
        else next.AddBindingsFromDirectory(bindings, game, HelperRuntimeKind.UnityMono);
        Served.Clear();
        foreach (string id in next.BindingIds) Served.Add(id);
        Log("Serving " + next.PipeName + " with " + Served.Count.ToString(CultureInfo.InvariantCulture) + " binding(s).");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PumpCore()
    {
        lock (PumpGate)
        {
            if (Volatile.Read(ref server) is not HelperRuntimeServer current) return;
            var elapsed = Stopwatch.StartNew();
            // The server runs one operation per call; drain a short batch so a script is not limited to one call per frame.
            for (int processed = 0; processed < 32; processed++)
            {
                current.Pump();
                if (!HasPending(current) || elapsed.ElapsedMilliseconds >= 8) break;
            }
        }
    }

    // HelperRuntimeServer is shared byte-for-byte with the other runtime providers and has no queue
    // signal. Read its private queue state; without it, the runtime still serves one operation per frame.
    private static bool HasPending(object current)
    {
        if (!probeResolved)
        {
            probeResolved = true;
            try
            {
                var field = current.GetType().GetField("pending", BindingFlags.Instance | BindingFlags.NonPublic);
                var isEmpty = field?.FieldType.GetProperty("IsEmpty");
                if (field is not null && isEmpty is not null) pendingProbe = target => !(bool)isEmpty.GetValue(field.GetValue(target), null)!;
            }
            catch (Exception) { pendingProbe = null; }
        }
        try { return pendingProbe?.Invoke(current) == true; }
        catch (Exception) { return false; }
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

    private static Dictionary<string, string> ReadConfig(string path)
    {
        if (new FileInfo(path).Length > 16384) throw new InvalidDataException("The runtime configuration is invalid.");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in File.ReadAllLines(path, new UTF8Encoding(false)))
        {
            int equals = line.IndexOf('=');
            if (equals > 0) values[line.Substring(0, equals)] = line.Substring(equals + 1).TrimEnd('\r');
        }
        return values;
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
