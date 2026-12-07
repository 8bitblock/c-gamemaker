using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace TrainerStudio.ClrAttach;

/// <summary>App-owned late entry point; loads only the helper's verified, unchanged provider snapshot.</summary>
public static class Bootstrap
{
    private const string ManifestName = "attach-manifest.txt";
    private const string ManifestHeader = "TrainerStudio.ClrAttach.v1";
    private const string ProviderName = "TrainerStudio.HelperRuntime.ClrFramework";
    private static readonly string[] DependencyOrder = { "Newtonsoft.Json", "0Harmony", "TrainerStudio.HelperRuntime", ProviderName };
    private static readonly object Gate = new();
    private static string folder = "";
    private static string manifestHash = "";
    private static string lastError = "";
    private static Dictionary<string, PinnedFile>? files;
    // 0: no executable provider code started; 1: loading; 2: queued/running; 3: terminal.
    private static int state;

    /// <summary>Returns zero when initialization is queued or already active. Readiness is the runtime pipe.</summary>
    public static int Start(string runtimeFolder)
    {
        lock (Gate)
        {
            try
            {
                if (!AppDomain.CurrentDomain.IsDefaultAppDomain()) throw new InvalidOperationException("Attach initialization requires the game's default AppDomain.");
                if (Environment.Is64BitProcess) throw new InvalidOperationException("This attach bootstrap requires a 32-bit CLR process.");
                string requested = RequireOwnFolder(runtimeFolder);
                byte[] manifest = ReadManifest(requested);
                string digest = Hash(manifest);
                if (state != 0)
                {
                    if (!requested.Equals(folder, StringComparison.OrdinalIgnoreCase) || digest != manifestHash)
                        throw new InvalidOperationException("A different runtime snapshot is already initialized in this game process.");
                    if (state == 3) throw new InvalidOperationException("The previous attached runtime has stopped. It cannot be initialized twice in this game process. " + lastError);
                    return 0;
                }

                var checkedFiles = ValidateFiles(requested, manifest);
                try
                {
                    foreach (string name in DependencyOrder) RequireCompatibleLoadedAssembly(checkedFiles[name + ".dll"]);
                }
                catch { DisposeFiles(checkedFiles); throw; }

                // Keep read handles for the lifetime of the loaded snapshot. Neither a
                // replacement provider nor edited catalog may appear after verification.
                files = checkedFiles; folder = requested; manifestHash = digest; state = 1;
                AppDomain.CurrentDomain.AssemblyResolve += ResolveDependency;
                Assembly? provider = null;
                foreach (string name in DependencyOrder)
                {
                    // Terraria has its own Newtonsoft resolver. Load the exact pinned
                    // identities first so that its older embedded version is not chosen.
                    var entry = files[name + ".dll"];
                    var loaded = Assembly.LoadFrom(entry.Path);
                    RequireLoadedIdentity(loaded, entry);
                    if (name == ProviderName) provider = loaded;
                }
                var type = provider!.GetType("TrainerStudio.HelperRuntime.ClrFramework.FrameworkProvider", throwOnError: true)!;
                var method = type.GetMethod("Start", BindingFlags.Static | BindingFlags.NonPublic, null,
                    new[] { typeof(string), typeof(string) }, null);
                if (method is null || method.ReturnType != typeof(void)) throw new MissingMethodException("The pinned CLR provider has no compatible Start method.");
                string executable;
                using (var process = Process.GetCurrentProcess()) executable = process.MainModule!.FileName;
                lastError = "";
                if (!ThreadPool.QueueUserWorkItem(_ => RunProvider(method, requested, executable)))
                    throw new InvalidOperationException("The attached runtime could not queue its dispatcher.");
                state = 2;
                return 0;
            }
            catch (Exception error)
            {
                if (state == 1) state = 3;
                lastError = error.GetBaseException().Message;
                Log(lastError);
                return 1;
            }
        }
    }

    private static void RunProvider(MethodInfo method, string runtimeFolder, string executable)
    {
        string message;
        try
        {
            // The immutable provider verifies Terraria's exact executable and queues
            // all requests through its existing main-thread dispatcher. Its Start call
            // stays active while the runtime is healthy; no game entry point is run.
            method.Invoke(null, new object[] { runtimeFolder, executable });
            message = "The pinned runtime dispatcher stopped. See helper-runtime.log for its startup result.";
        }
        catch (Exception error) { message = "Attached runtime initialization failed: " + error.GetBaseException().Message; }
        lock (Gate) { state = 3; lastError = message; }
        Log(message);
    }

    private static Assembly? ResolveDependency(object? sender, ResolveEventArgs args)
    {
        var requested = new AssemblyName(args.Name);
        lock (Gate)
        {
            if (files is null || requested.Name is null || !files.TryGetValue(requested.Name + ".dll", out var entry) || entry.Identity is null ||
                !entry.Identity.FullName.Equals(requested.FullName, StringComparison.OrdinalIgnoreCase)) return null;
            // In particular, do not answer Terraria's requests for Newtonsoft 10
            // using this provider's privately pinned Newtonsoft 13 assembly.
            RequireCompatibleLoadedAssembly(entry);
            var assembly = Assembly.LoadFrom(entry.Path); RequireLoadedIdentity(assembly, entry); return assembly;
        }
    }

    private static Dictionary<string, PinnedFile> ValidateFiles(string directory, byte[] manifest)
    {
        var result = new Dictionary<string, PinnedFile>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string[] lines = new UTF8Encoding(false, true).GetString(manifest).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length is < 6 or > 37 || lines[0] != ManifestHeader) throw new InvalidDataException("The attach manifest has an unsupported format.");
            int bindings = 0;
            foreach (string line in lines.Skip(1))
            {
                string[] parts = line.Split('\t');
                if (parts.Length != 3 || parts[0].Length != 64 || parts[0].Any(c => !Uri.IsHexDigit(c)) ||
                    !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long length) || length <= 0 || length > 128L * 1024 * 1024)
                    throw new InvalidDataException("The attach manifest contains an invalid file identity.");
                string relative = parts[2];
                bool dependency = DependencyOrder.Any(name => relative.Equals(name + ".dll", StringComparison.OrdinalIgnoreCase));
                bool binding = relative.StartsWith("bindings/", StringComparison.Ordinal) && relative.EndsWith(".runtime.json", StringComparison.Ordinal) &&
                    relative.Length <= 256 && relative.Substring(9).All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_') && !relative.Contains("..");
                if (!dependency && !binding || result.ContainsKey(relative)) throw new InvalidDataException("The attach manifest contains an unexpected or duplicate file.");
                if (binding) bindings++;
                string path = Path.GetFullPath(Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar)));
                RequireNoLinks(path, directory);
                var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                try
                {
                    using (var hash = SHA256.Create())
                        if (stream.Length != length || !Hex(hash.ComputeHash(stream)).Equals(parts[0], StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("The pinned runtime file changed: " + relative);
                    AssemblyName? identity = dependency ? AssemblyName.GetAssemblyName(path) : null;
                    if (identity is not null && !identity.Name!.Equals(Path.GetFileNameWithoutExtension(relative), StringComparison.Ordinal))
                        throw new InvalidDataException("A runtime DLL has the wrong assembly identity: " + relative);
                    result.Add(relative, new PinnedFile(path, stream, identity));
                }
                catch { stream.Dispose(); throw; }
            }
            if (bindings is < 1 or > 32 || DependencyOrder.Any(name => !result.ContainsKey(name + ".dll")))
                throw new InvalidDataException("Attach requires all four pinned provider files and one to 32 binding catalogs.");
            return result;
        }
        catch { DisposeFiles(result); throw; }
    }

    private static string RequireOwnFolder(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !(value.Length >= 3 && char.IsLetter(value[0]) && value[1] == ':' && (value[2] == '\\' || value[2] == '/') ||
            value.StartsWith("\\\\", StringComparison.Ordinal))) throw new ArgumentException("Choose an absolute attached runtime folder.");
        string requested = Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar);
        string own = Path.GetDirectoryName(typeof(Bootstrap).Assembly.Location)!;
        if (!requested.Equals(Path.GetFullPath(own).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The attach bootstrap must be loaded from the same verified runtime folder.");
        RequireNoLinks(requested, Path.GetPathRoot(requested)!);
        return requested;
    }

    private static byte[] ReadManifest(string directory)
    {
        string path = Path.Combine(directory, ManifestName); RequireNoLinks(path, directory);
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length is < 1 or > 32768) throw new InvalidDataException("The attach manifest exceeds its size limit.");
            var bytes = new byte[(int)stream.Length]; int read = 0;
            while (read < bytes.Length) { int count = stream.Read(bytes, read, bytes.Length - read); if (count == 0) throw new EndOfStreamException(); read += count; }
            return bytes;
        }
    }

    private static void RequireNoLinks(string path, string stop)
    {
        string limit = Path.GetFullPath(stop).TrimEnd(Path.DirectorySeparatorChar);
        for (string? current = Path.GetFullPath(path); current is not null && current.Length >= limit.Length; current = Path.GetDirectoryName(current))
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("The attached runtime cannot traverse filesystem links.");
            if (current.TrimEnd(Path.DirectorySeparatorChar).Equals(limit, StringComparison.OrdinalIgnoreCase)) break;
        }
    }

    private static void RequireCompatibleLoadedAssembly(PinnedFile entry)
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies().Where(assembly => assembly.GetName().FullName.Equals(entry.Identity!.FullName, StringComparison.OrdinalIgnoreCase)))
            RequireLoadedIdentity(assembly, entry);
    }

    private static void RequireLoadedIdentity(Assembly assembly, PinnedFile entry)
    {
        if (assembly.IsDynamic || !assembly.GetName().FullName.Equals(entry.Identity!.FullName, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFullPath(assembly.Location).Equals(entry.Path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("A conflicting assembly is already loaded: " + entry.Identity!.Name + ". The pinned runtime was not replaced.");
    }

    private static string Hash(byte[] bytes) { using (var hash = SHA256.Create()) return Hex(hash.ComputeHash(bytes)); }
    private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "");
    private static void DisposeFiles(Dictionary<string, PinnedFile> entries) { foreach (var entry in entries.Values) entry.Stream.Dispose(); }
    private static void Log(string message)
    {
        try { File.AppendAllText(Path.Combine(Path.GetDirectoryName(typeof(Bootstrap).Assembly.Location)!, "attach-bootstrap.log"), DateTimeOffset.UtcNow.ToString("O") + " " + message + Environment.NewLine); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private sealed class PinnedFile(string path, FileStream stream, AssemblyName? identity)
    {
        internal readonly string Path = path;
        internal readonly FileStream Stream = stream;
        internal readonly AssemblyName? Identity = identity;
    }
}
