using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using TrainerStudio.HelperRuntime;
using TrainerStudio.HelperRuntime.ClrFramework;

internal static class Program
{
    private static int checks;
    private static int ForeignCalls;
    private const string OwnId = "trainerstudio.helper.clrframework.persistent";
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 2 && args[0] == "--terraria") return TerrariaCheck.Run(args[1]);
            if (args.Length == 1 && args[0] == "--bootstrap-child")
            {
                Check(!Environment.Is64BitProcess, "bootstrap executes as .NET Framework x86");
                Check(AppDomain.CurrentDomain.DomainManager is GameAppDomainManager, "process-only AppDomainManager bootstrap loaded");
                Check(Path.GetDirectoryName(typeof(HelperRuntimeServer).Assembly.Location) == Environment.GetEnvironmentVariable("TRAINER_STUDIO_CLR_RUNTIME_ROOT"), "shared runtime resolved from isolated folder");
                Check(Path.GetDirectoryName(typeof(Harmony).Assembly.Location) == Environment.GetEnvironmentVariable("TRAINER_STUDIO_CLR_RUNTIME_ROOT"), "Harmony resolved from isolated folder");
                ExerciseHooks();
                Console.WriteLine("PASS " + checks + " CLR runtime bootstrap/hook checks");
                return 0;
            }
            if (args.Length != 1) throw new ArgumentException("Pass a new fixture directory for the isolated bootstrap check.");
            string fixture = Path.GetFullPath(args[0]);
            if (Directory.Exists(fixture)) throw new IOException("Use a new fixture directory; existing output is preserved.");
            Directory.CreateDirectory(fixture);
            string source = AppContext.BaseDirectory;
            string exe = Path.Combine(fixture, Path.GetFileName(Assembly.GetExecutingAssembly().Location));
            File.Copy(Assembly.GetExecutingAssembly().Location, exe);
            File.Copy(Path.Combine(source, "TrainerStudio.HelperRuntime.ClrFramework.dll"), Path.Combine(fixture, "TrainerStudio.HelperRuntime.ClrFramework.dll"));
            string privateFolder = Path.Combine(fixture, "TrainerStudio.HelperRuntime", "ClrFramework");
            Directory.CreateDirectory(privateFolder);
            foreach (string name in new[] { "TrainerStudio.HelperRuntime.dll", "Newtonsoft.Json.dll", "0Harmony.dll" })
                File.Copy(Path.Combine(source, name), Path.Combine(privateFolder, name));
            var start = new ProcessStartInfo(exe, "--bootstrap-child")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = fixture,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.EnvironmentVariables["APPDOMAIN_MANAGER_ASM"] = "TrainerStudio.HelperRuntime.ClrFramework, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
            start.EnvironmentVariables["APPDOMAIN_MANAGER_TYPE"] = "TrainerStudio.HelperRuntime.ClrFramework.GameAppDomainManager";
            start.EnvironmentVariables["TRAINER_STUDIO_CLR_RUNTIME_ROOT"] = privateFolder;
            using (var child = Process.Start(start)!)
            {
                var output = child.StandardOutput.ReadToEndAsync(); var errors = child.StandardError.ReadToEndAsync();
                if (!child.WaitForExit(30000)) { child.Kill(); throw new TimeoutException("The owned bootstrap test exceeded 30 seconds."); }
                Console.Write(output.GetAwaiter().GetResult()); Console.Error.Write(errors.GetAwaiter().GetResult());
                if (child.ExitCode != 0) return child.ExitCode;
            }
            string log = Path.Combine(privateFolder, "helper-runtime.log");
            Check(File.Exists(log) && File.ReadAllText(log).Contains("requires the 32-bit Terraria executable"), "production provider refuses the non-game fixture");
            Console.WriteLine("PASS isolated bootstrap fixture: " + fixture);
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExerciseHooks()
    {
        var method = typeof(FakePlayer).GetMethod(nameof(FakePlayer.ResetEffects))!;
        var otherMethod = typeof(FakePlayer).GetMethod(nameof(FakePlayer.OtherReset))!;
        var local = new FakePlayer(); var other = new FakePlayer();
        local.ResetEffects(); Check(local.Range == 0, "unpatched reset uses baseline");
        var foreign = new Harmony("trainerstudio.selftest.foreign");
        foreign.Patch(method, postfix: new HarmonyMethod(typeof(Program).GetMethod(nameof(ForeignPostfix), BindingFlags.Static | BindingFlags.NonPublic)));
        int reports = 0;
        using (var hooks = new HarmonyMethodHooks(_ => reports++))
        {
            hooks.Register("range", method, instance => { if (ReferenceEquals(instance, local)) local.Range = 15; });
            local.ResetEffects(); other.ResetEffects();
            Check(local.Range == 15 && other.Range == 0, "postfix applies only to selected instance");
            for (int i = 0; i < 200; i++) local.ResetEffects();
            Check(local.Range == 15 && local.Resets == 202, "persistent callback survives repeated resets without accumulation");
            hooks.Register("range", method, instance => { if (ReferenceEquals(instance, local)) local.Range = 25; });
            local.ResetEffects(); Check(local.Range == 25, "same hook can be updated");
            hooks.Register("other", otherMethod, instance => ((FakePlayer)instance!).Other = 8);
            local.OtherReset(); Check(local.Range == 25 && local.Other == 8, "unrelated methods dispatch independently");
            Refuses(() => hooks.Register("range", otherMethod, _ => { }), "same key rejects a different method");
            Refuses(() => hooks.Register("invalid", typeof(FakePlayer).GetMethod(nameof(FakePlayer.Invalid))!, _ => { }), "static methods rejected before patching");
            hooks.Register("throw", method, _ => throw new InvalidOperationException("fixture callback failure"));
            local.ResetEffects(); local.ResetEffects();
            Check(local.Range == 25 && reports == 1, "callback failure cannot escape into game and is reported once");
            hooks.Remove("throw");
            int calls = 0;
            using (var second = new HarmonyMethodHooks())
            {
                second.Register("shared-method", method, _ => calls++);
                local.ResetEffects(); Check(calls == 1 && local.Range == 25, "multiple owners share one dispatcher without duplicate callbacks");
            }
            local.ResetEffects(); Check(local.Range == 25 && calls == 1, "disposing another owner keeps this override");
            hooks.Remove("range"); local.ResetEffects();
            Check(local.Range == 0, "Off restores normal reset behavior");
            Check(Harmony.GetPatchInfo(method)?.Postfixes.Any(patch => patch.owner == OwnId) != true, "last rule removes provider patch");
            Check(Harmony.GetPatchInfo(method)?.Postfixes.Any(patch => patch.owner == foreign.Id) == true && ForeignCalls > 0, "Off preserves foreign patches");
            hooks.Remove("other"); local.OtherReset(); Check(local.Other == 0, "second method independently unpatched");
            hooks.Remove("absent"); Check(true, "removing a missing rule is idempotent");
            for (int i = 0; i < 64; i++) hooks.Register("limit-" + i, method, _ => { });
            Refuses(() => hooks.Register("limit-overflow", method, _ => { }), "65th persistent rule rejected");
            local.ResetEffects(); Check(local.Range == 0, "limit failure preserves working existing method");
        }
        Check(Harmony.GetPatchInfo(method)?.Postfixes.Any(patch => patch.owner == OwnId) != true, "Dispose removes all provider rules");
        foreign.Unpatch(method, HarmonyPatchType.Postfix, foreign.Id);
    }

    private static void ForeignPostfix() => ForeignCalls++;
    private static void Refuses(Action action, string name)
    {
        try { action(); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { Check(true, name); return; }
        throw new Exception("FAIL " + name);
    }
    private static void Check(bool success, string name)
    { if (!success) throw new Exception("FAIL " + name); checks++; Console.WriteLine("PASS " + name); }

    private sealed class FakePlayer
    {
        public int Range;
        public int Other;
        public int Resets;
        [MethodImpl(MethodImplOptions.NoInlining)] public void ResetEffects() { Range = 0; Resets++; }
        [MethodImpl(MethodImplOptions.NoInlining)] public void OtherReset() => Other = 0;
        public static void Invalid() { }
    }
}
