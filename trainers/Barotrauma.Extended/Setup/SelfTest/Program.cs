using System.Reflection;
using System.Runtime.InteropServices;
using Barotrauma.Extended;
using Barotrauma.Extended.Setup;
using TrainerStudio.Core;

int checks = 0;
Assert(GameCompatibility.IsSupported("BF61BB1B1E0C4B225924AC4CBF023091457ACFB2802E1C32B9E022B5C023A756"), "verified legacy game hash accepted");
Assert(GameCompatibility.IsSupported("4E6F3B7CCD5F81E12397E1BD489F9E14278E48C6ACA3FD5E4EC481A265D65DD5"), "revalidated 1.13.5.0 game hash accepted");
Assert(!GameCompatibility.IsSupported(new string('A', 64)), "unknown game hash refused");
string unsupported = Path.GetTempFileName();
try
{
    File.WriteAllText(unsupported, "unverified game bytes");
    try { GameCompatibility.VerifyAssembly(unsupported); throw new Exception("Unverified game file accepted."); }
    catch (InvalidOperationException ex) { Assert(ex.Message.Contains("Barotrauma.dll has changed"), "changed game rejected before setup output or publication"); }
}
finally { File.Delete(unsupported); }
const string game = @"C:\Games\Space & Unicode Ω\Barotrauma.exe";
if (args.Length is not (0 or 2)) throw new ArgumentException("Optional arguments: <absolute compile-worker.exe> <absolute deployed helper folder>.");
string helper = args.Length == 2 ? Path.GetFullPath(args[1]) : @"C:\Helpers\Barotrauma Extended";
var assembly = typeof(ControlGenerator).Assembly;
var oldControls = assembly.GetManifestResourceNames().Where(name => name.StartsWith("Legacy.")).Select(name =>
{
    using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
    return new TrainerControl { Name = "Renamed canonical control", Kind = ControlKind.Script, Script = reader.ReadToEnd() };
}).ToList();
Assert(oldControls.Count == 8, "eight legacy templates embedded");
Assert(oldControls.All(ControlGenerator.IsManagedControl), "legacy detection independent of names");
var custom = new TrainerControl
{
    Name = "My custom action", Kind = ControlKind.Script, Hotkey = "Ctrl+F8",
    Script = oldControls[0].Script + "\nLog(\"My custom addition\");", DisableScript = null!
};
var source = new GameProfile { Id = ControlGenerator.TrainerId, ExecutablePath = game, Controls = oldControls.Append(custom).ToList() };
var generated = ControlGenerator.Build(source, game, helper, new string('A', 64));
Assert(generated.Replaced.Count == 8 && generated.Preserved.Count == 1, "replace canonical scripts and preserve custom Basic code");
Assert(generated.Profile.Controls.Count == 29 && ControlGenerator.Specs.Length == 28, "28 generated controls plus custom");
Assert(source.Controls.Count == 9 && source.Controls[^1].DisableScript is null, "source remains untouched");
Assert(generated.Profile.Controls.Select(c => c.Id).Distinct().Count() == 29, "distinct IDs");
Assert(generated.Profile.Controls.Count(c => c.Kind == ControlKind.ScriptToggle) == 3, "three persistent toggles");
foreach (var toggle in generated.Profile.Controls.Where(c => c.Kind == ControlKind.ScriptToggle))
{
    Assert(toggle.Script.Contains("Enabled = true") && toggle.DisableScript.Contains("Enabled = false"), "paired toggle scripts");
    Assert(toggle.Script.Contains("GameBridge.Run(") && toggle.DisableScript.Contains("Cancellation"), "bridge and cancellation in both directions");
}
Assert(generated.Profile.Controls.Single(c => c.Id == custom.Id).Script == custom.Script &&
    generated.Profile.Controls.Single(c => c.Id == custom.Id).Hotkey == custom.Hotkey, "custom source and hotkey retained");
Assert(generated.Profile.Id == source.Id && generated.Profile.DisplayName == "Barotrauma Extended", "stable trainer identity");
Assert(generated.Profile.LaunchExecutablePath == Path.Combine(helper, "Barotrauma.Extended.Tools.exe"), "scoped launch executable");
var rerun = ControlGenerator.Build(generated.Profile, game, helper, new string('B', 64));
Assert(rerun.Profile.Controls.Count == 29 && rerun.Preserved.Count == 1 && rerun.Replaced.Count == 28, "idempotent canonical replacement");
Assert(rerun.Profile.Controls.Select(c => c.Id).SequenceEqual(generated.Profile.Controls.Select(c => c.Id)), "IDs stable across runs");
Assert(ControlGenerator.Specs.Count(spec => spec.Action == "spawnItem") == 11 && ControlGenerator.Specs.Where(spec => spec.Item is not null).All(spec => spec.Count is >= 1 and <= 20), "ten quick spawns and exact-ID spawning");
Assert(generated.Profile.Controls.Single(c => c.Id == ControlGenerator.ControlId("item-picker")).Script.Contains("GameBridge.OpenItemSpawner("), "picker action only opens picker");
Assert(ControlGenerator.Specs.Where(spec => spec.Action == "addMoney").Select(spec => spec.Amount).SequenceEqual(new int?[] { null, 1000, 10000, 100000 }), "custom bank amount plus existing presets");
foreach (var control in generated.Profile.Controls) ScriptInputValidation.ValidateControl(control);
foreach (var spec in ControlGenerator.Specs.Where(spec => spec.Action == "spawnItem"))
{
    var control = generated.Profile.Controls.Single(control => control.Id == ControlGenerator.ControlId(spec.Key));
    var defaults = ScriptInputValidation.Resolve(control.Parameters);
    Assert(control.ScriptDefinesInputs && defaults["count"] == spec.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), "spawn defaults retained in editable inputs");
    Assert(control.Script.Contains("Count = count") && control.Parameters.Single(p => p.Key == "count").UseSlider, "spawn consumes the quantity slider");
    foreach (string invalid in new[] { "0", "21", "1.5" })
    {
        try { ScriptInputValidation.Resolve(control.Parameters, new Dictionary<string, string> { ["count"] = invalid }); throw new InvalidOperationException("Invalid quantity accepted."); }
        catch (Exception ex) when (ex is ArgumentException or FormatException) { checks++; }
    }
}
var customMoney = generated.Profile.Controls.Single(c => c.Id == ControlGenerator.ControlId("money-custom"));
Assert(ScriptInputValidation.Resolve(customMoney.Parameters)["amount"] == "10000" && customMoney.Script.Contains("Amount = amount"), "custom amount reaches the request");
foreach (string invalid in new[] { "0", "1000001", "-1", "NaN" })
{
    try { ScriptInputValidation.Resolve(customMoney.Parameters, new Dictionary<string, string> { ["amount"] = invalid }); throw new InvalidOperationException("Invalid money amount accepted."); }
    catch (Exception ex) when (ex is ArgumentException or FormatException) { checks++; }
}
var customSpawn = generated.Profile.Controls.Single(c => c.Id == ControlGenerator.ControlId("spawn-custom"));
Assert(ScriptInputValidation.Resolve(customSpawn.Parameters)["item"] == "oxygentank" && customSpawn.Script.Contains("ItemIdentifier = item"), "exact-ID spawning uses the text input");
var canonicalHotkey = generated.Profile.Controls.Single(c => c.Id == ControlGenerator.ControlId("god-mode"));
canonicalHotkey.Hotkey = "Ctrl+F9";
var reinstalled = ControlGenerator.Build(generated.Profile, game, helper, new string('C', 64));
Assert(reinstalled.Profile.Controls.Single(c => c.Id == canonicalHotkey.Id).Hotkey == "Ctrl+F9", "reinstallation preserves assigned managed-control hotkeys");
Assert(generated.Profile.Controls.Single(c => c.Id == ControlGenerator.ControlId("emergency-recovery")).Script.Contains("Action = \"emergencyRecovery\"") &&
    generated.Profile.Controls.Single(c => c.Id == ControlGenerator.ControlId("repair-held")).Script.Contains("Action = \"repairHeld\""), "new scoped actions reach the bridge");
var originalSnapshot = System.Text.Json.JsonSerializer.Serialize(source, JsonDefaults.Options);
var separateSource = new GameProfile { Id = ControlGenerator.SeparateTrainerId, ExecutablePath = game };
var separate = ControlGenerator.Build(separateSource, game, helper, new string('D', 64), separate: true);
Assert(separate.Profile.Id == ControlGenerator.SeparateTrainerId && separate.Profile.Id != source.Id &&
    separate.Profile.DisplayName == "Barotrauma Expedition Workshop", "separate trainer has its own stable profile identity");
Assert(separate.Profile.Controls.Count == 28 && separate.Preserved.Count == 0 && separate.Replaced.Count == 0,
    "new separate trainer contains only its 28 generated controls");
Assert(!separate.Profile.Controls.Select(c => c.Id).Intersect(generated.Profile.Controls.Select(c => c.Id)).Any(),
    "separate control IDs do not overlap upgrade control IDs");
Assert(separate.Profile.Controls.All(c => ControlGenerator.IsManagedControl(c, true) && !ControlGenerator.IsManagedControl(c)),
    "canonical detection is scoped to its profile");
var separateAgain = ControlGenerator.Build(separate.Profile, game, helper, new string('E', 64), separate: true);
Assert(separateAgain.Replaced.Count == 28 && separateAgain.Preserved.Count == 0 &&
    separateAgain.Profile.Controls.Select(c => c.Id).SequenceEqual(separate.Profile.Controls.Select(c => c.Id)),
    "separate reinstallation retains stable IDs without duplicates");
try { ControlGenerator.Build(source, game, helper, new string('F', 64), separate: true); throw new Exception("Original profile imported into separate trainer."); }
catch (InvalidDataException) { checks++; }
Assert(System.Text.Json.JsonSerializer.Serialize(source, JsonDefaults.Options) == originalSnapshot,
    "separate generation preserves the entire original editable profile");
foreach (string text in new[] { game, @"C:\Games\trailing\", "A quoted \"path\" with spaces" })
{
    IntPtr argv = Native.CommandLineToArgvW("tool.exe --launch " + ControlGenerator.QuoteArgument(text), out int argc);
    try { Assert(argc == 3 && Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, 2 * IntPtr.Size)) == text, "Windows quoting roundtrip"); }
    finally { Native.LocalFree(argv); }
}
var options = SetupOptions.Parse(["--game", game, "--helper", helper, "--worker", @"C:\Worker\TrainerStudio.TrainerWorker.exe"]);
Assert(!options.Apply && !options.Separate && Path.IsPathFullyQualified(options.Output), "dry run and upgrade defaults");
var separateOptions = SetupOptions.Parse(["--game", game, "--helper", helper, "--worker", @"C:\Worker\TrainerStudio.TrainerWorker.exe", "--separate", "--apply"]);
Assert(separateOptions.Separate && separateOptions.Apply, "separate installation is explicit and independent of apply");
try { SetupOptions.Parse(["--game", game, "--helper", helper, "--worker", @"C:\Worker\worker.exe", "--separate", "--separate"]); throw new Exception("Duplicate separate flag accepted."); }
catch (ArgumentException) { checks++; }
try { SetupOptions.Parse(["--game", "Barotrauma.exe", "--helper", helper, "--worker", @"C:\Worker\worker.exe"]); throw new Exception("relative path accepted"); }
catch (ArgumentException) { checks++; }
if (args.Length == 2)
{
    if (!Path.IsPathFullyQualified(args[0]) || !File.Exists(args[0]) || !Path.IsPathFullyQualified(args[1]) ||
        !File.Exists(Path.Combine(helper, "Barotrauma.Extended.Client.dll")))
        throw new ArgumentException("The compile worker and deployed Client DLL must exist at absolute paths.");
    await using var worker = new RpcClient(args[0], killEntireProcessTree: true);
    Assert(!(await worker.InvokeAsync<MemoryStatus>("memory.status")).Attached, "script compilation worker starts unattached");
    foreach (var control in generated.Profile.Controls.Where(ControlGenerator.IsManagedControl))
        foreach (string code in control.Kind == ControlKind.ScriptToggle ? new[] { control.Script, control.DisableScript } : new[] { control.Script })
        {
            var result = await worker.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(code)).WaitAsync(TimeSpan.FromSeconds(45));
            Assert(result.Success, "Generated script failed compilation: " + control.Name + " " + System.Text.Json.JsonSerializer.Serialize(result.Diagnostics));
        }
    Assert(!(await worker.InvokeAsync<MemoryStatus>("memory.status")).Attached, "script compilation worker remains unattached");
    Console.WriteLine("PASS: all 31 generated action/On/Off scripts compiled in an unattached real worker.");
}
Console.WriteLine($"PASS: {checks} Setup generation assertions. No profile/publication writes or game actions.");

void Assert(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    checks++;
}
internal static class Native
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern IntPtr CommandLineToArgvW(string commandLine, out int argc);
    [DllImport("kernel32.dll")]
    internal static extern IntPtr LocalFree(IntPtr value);
}
