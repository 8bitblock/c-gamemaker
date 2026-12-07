using System.CodeDom.Compiler;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CSharp;

internal static class Program
{
    private const string BootstrapName = "TrainerStudio.ClrAttach.Bootstrap";
    private static readonly string[] ProviderFiles = { "TrainerStudio.HelperRuntime.ClrFramework.dll", "TrainerStudio.HelperRuntime.dll", "Newtonsoft.Json.dll", "0Harmony.dll" };
    private static int checks;

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 3 && args[0] == "--child") return Child(args[1], args[2]);
            if (args.Length != 2) throw new ArgumentException("Usage: SelfTest <provider-folder> <new-fixture-folder>.");
            string source = Path.GetFullPath(args[0]), root = Path.GetFullPath(args[1]);
            if (Directory.Exists(root)) throw new IOException("Use a new fixture folder; existing files are preserved.");
            Directory.CreateDirectory(root);
            foreach (string mode in new[] { "validation", "idempotent", "conflict", "production-refusal" })
            {
                string fixture = Path.Combine(root, mode), runtime = Path.Combine(fixture, "runtime");
                Directory.CreateDirectory(Path.Combine(runtime, "bindings"));
                string child = Path.Combine(fixture, Path.GetFileName(Assembly.GetExecutingAssembly().Location));
                File.Copy(Assembly.GetExecutingAssembly().Location, child);
                File.Copy(Path.Combine(AppContext.BaseDirectory, BootstrapName + ".dll"), Path.Combine(runtime, BootstrapName + ".dll"));
                foreach (string name in ProviderFiles) File.Copy(Path.Combine(source, name), Path.Combine(runtime, name));
                File.WriteAllText(Path.Combine(runtime, "bindings", "owned.runtime.json"), "{}", new UTF8Encoding(false));
                if (mode == "idempotent") CompileBlockingFixture(Path.Combine(runtime, ProviderFiles[0]));
                WriteManifest(runtime);
                if (mode == "conflict") File.Copy(Path.Combine(runtime, "Newtonsoft.Json.dll"), Path.Combine(fixture, "Newtonsoft.Json.dll"));
                var start = new ProcessStartInfo(child, "--child \"" + runtime + "\" " + mode)
                { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = fixture, RedirectStandardOutput = true, RedirectStandardError = true };
                start.EnvironmentVariables.Remove("APPDOMAIN_MANAGER_ASM"); start.EnvironmentVariables.Remove("APPDOMAIN_MANAGER_TYPE");
                start.EnvironmentVariables.Remove("TRAINER_STUDIO_CLR_RUNTIME_ROOT");
                using (var process = Process.Start(start)!)
                {
                    var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(20000)) { process.Kill(); throw new TimeoutException("Owned attach-bootstrap fixture timed out: " + mode); }
                    Console.Write(stdout.GetAwaiter().GetResult()); Console.Error.Write(stderr.GetAwaiter().GetResult());
                    if (process.ExitCode != 0) return process.ExitCode;
                }
            }
            Console.WriteLine("PASS isolated CLR attach bootstrap fixtures: " + root); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static int Child(string runtime, string mode)
    {
        Check(!Environment.Is64BitProcess, "owned process is x86 CLR");
        Check(AppDomain.CurrentDomain.DomainManager is null, "no launch-time AppDomainManager was installed");
        Check(!Loaded(BootstrapName) && ProviderFiles.All(name => !Loaded(Path.GetFileNameWithoutExtension(name))), "bootstrap and provider were absent at ordinary startup");
        var bootstrap = Assembly.LoadFrom(Path.Combine(runtime, BootstrapName + ".dll"));
        var entry = bootstrap.GetType("TrainerStudio.ClrAttach.Bootstrap", true)!.GetMethod("Start", BindingFlags.Public | BindingFlags.Static)!;
        Check(entry.ReturnType == typeof(int) && entry.GetParameters().Single().ParameterType == typeof(string), "CLR hosting entry has the required signature");
        int Start(string folder) => (int)entry.Invoke(null, new object[] { folder })!;
        string manifestPath = Path.Combine(runtime, "attach-manifest.txt"), original = File.ReadAllText(manifestPath);

        if (mode == "validation")
        {
            Check(Start("runtime") != 0, "relative runtime path refused");
            Check(Start(Path.GetPathRoot(runtime)!.Substring(0, 2)) != 0, "drive-relative runtime path refused");
            Check(Start(Path.GetDirectoryName(runtime)!) != 0, "bootstrap outside verified runtime folder refused");
            var rows = original.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var invalid in new[]
            {
                original.Replace("TrainerStudio.ClrAttach.v1", "Unknown.v1"),
                original.Replace(rows[1].Split('\t')[0], new string('0', 64)),
                original + rows[1] + "\n",
                original.Replace("bindings/owned.runtime.json", "bindings/../owned.runtime.json"),
                original.Replace("bindings/owned.runtime.json", "other/owned.runtime.json"),
                string.Join("\n", rows.Where(row => !row.EndsWith("0Harmony.dll", StringComparison.Ordinal))) + "\n",
                string.Join("\n", rows.Where(row => !row.Contains("bindings/"))) + "\n"
            })
            {
                File.WriteAllText(manifestPath, invalid, new UTF8Encoding(false));
                Check(Start(runtime) != 0, "invalid manifest refused before provider load");
                Check(ProviderFiles.All(name => !Loaded(Path.GetFileNameWithoutExtension(name))), "failed validation did not load provider code");
            }
            File.WriteAllText(manifestPath, original, new UTF8Encoding(false));
            Check(Start(runtime) == 0, "corrected manifest can retry after validation failure");
            Wait(() => File.Exists(Path.Combine(runtime, "helper-runtime.log")), "production provider's own target validation completed");
        }
        else if (mode == "idempotent")
        {
            int[] results = new int[8];
            Parallel.For(0, results.Length, index => results[index] = Start(runtime));
            Check(results.All(value => value == 0), "concurrent same-snapshot calls are idempotent");
            Wait(() => File.Exists(Path.Combine(runtime, "calls.log")), "owned fixture provider ran after explicit attach");
            Check(File.ReadAllText(Path.Combine(runtime, "calls.log")) == "1", "exactly one dispatcher was scheduled");
            bool locked = false;
            try { using (File.Open(Path.Combine(runtime, ProviderFiles[0]), FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) { } }
            catch (IOException) { locked = true; }
            Check(locked, "provider snapshot remains pinned against replacement");
            File.WriteAllText(manifestPath, original + original.Split('\n')[1] + "\n", new UTF8Encoding(false));
            Check(Start(runtime) != 0, "changed active manifest refused");
            File.WriteAllText(manifestPath, original, new UTF8Encoding(false));
            Check(Start(runtime) == 0, "refused conflicting request preserves active dispatcher");
            Check(File.ReadAllText(Path.Combine(runtime, "calls.log")) == "1", "duplicate requests did not start another dispatcher");
            File.WriteAllText(Path.Combine(runtime, "release-provider"), "release");
            Wait(() => File.ReadAllText(Path.Combine(runtime, "attach-bootstrap.log")).Contains("dispatcher stopped"), "owned dispatcher stopped");
            Check(Start(runtime) != 0, "completed immutable provider cannot be started a second time");
        }
        else if (mode == "conflict")
        {
            var other = Assembly.LoadFrom(Path.Combine(Path.GetDirectoryName(runtime)!, "Newtonsoft.Json.dll"));
            Check(Start(runtime) != 0, "same-identity assembly from another folder refused");
            Check(other.Location == Path.Combine(Path.GetDirectoryName(runtime)!, "Newtonsoft.Json.dll"), "pre-existing assembly was not replaced");
            Check(!Loaded("TrainerStudio.HelperRuntime.ClrFramework"), "conflicting runtime did not execute provider code");
        }
        else if (mode == "production-refusal")
        {
            Check(Start(runtime) == 0, "late bootstrap queued without any startup configuration");
            foreach (string name in ProviderFiles)
                Check(AppDomain.CurrentDomain.GetAssemblies().Single(assembly => assembly.GetName().Name == Path.GetFileNameWithoutExtension(name)).Location == Path.Combine(runtime, name), "dependency loaded from pinned private folder: " + name);
            Wait(() => File.Exists(Path.Combine(runtime, "helper-runtime.log")), "production provider checked its host");
            Check(File.ReadAllText(Path.Combine(runtime, "helper-runtime.log")).Contains("requires the exactly verified 32-bit Terraria"), "production provider refused non-game fixture");
            Wait(() => File.Exists(Path.Combine(runtime, "attach-bootstrap.log")), "terminal provider outcome recorded");
            Check(Start(runtime) != 0, "failed production initialization is terminal after provider code ran");
        }
        else throw new ArgumentException("Unknown fixture mode.");
        Console.WriteLine("PASS " + checks + " " + mode + " checks"); return 0;
    }

    private static bool Loaded(string name) => AppDomain.CurrentDomain.GetAssemblies().Any(assembly => assembly.GetName().Name == name);
    private static void Check(bool condition, string description) { if (!condition) throw new InvalidOperationException("FAIL " + description); checks++; }
    private static void Wait(Func<bool> condition, string description)
    {
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < 5000)
        {
            try { if (condition()) { checks++; return; } } catch (IOException) { }
            Thread.Sleep(10);
        }
        throw new TimeoutException("FAIL " + description);
    }
    private static void WriteManifest(string runtime)
    {
        var text = new StringBuilder("TrainerStudio.ClrAttach.v1\n");
        foreach (string relative in ProviderFiles.Concat(new[] { "bindings/owned.runtime.json" }))
        {
            string file = Path.Combine(runtime, relative.Replace('/', Path.DirectorySeparatorChar));
            using (var input = File.OpenRead(file)) using (var hash = SHA256.Create())
                text.Append(BitConverter.ToString(hash.ComputeHash(input)).Replace("-", "")).Append('\t').Append(input.Length).Append('\t').Append(relative).Append('\n');
        }
        File.WriteAllText(Path.Combine(runtime, "attach-manifest.txt"), text.ToString(), new UTF8Encoding(false));
    }
    private static void CompileBlockingFixture(string path)
    {
        using (var compiler = new CSharpCodeProvider())
        {
            var options = new CompilerParameters { GenerateExecutable = false, OutputAssembly = path, CompilerOptions = "/optimize+ /platform:x86" };
            options.ReferencedAssemblies.Add("System.dll");
            var result = compiler.CompileAssemblyFromSource(options, """
                using System.IO;
                using System.Threading;
                [assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
                namespace TrainerStudio.HelperRuntime.ClrFramework {
                    internal static class FrameworkProvider {
                        internal static void Start(string folder, string executable) {
                            File.AppendAllText(Path.Combine(folder, "calls.log"), "1");
                            while (!File.Exists(Path.Combine(folder, "release-provider"))) Thread.Sleep(10);
                        }
                    }
                }
                """);
            if (result.Errors.HasErrors) throw new InvalidOperationException(string.Join(Environment.NewLine, result.Errors.Cast<CompilerError>().Select(error => error.ToString())));
        }
    }
}
