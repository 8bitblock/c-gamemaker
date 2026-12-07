using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

if (args.Length != 2 || args[0] is not ("setup" or "verify" or "stop" or "list"))
    throw new ArgumentException("Usage: Probe setup|verify|stop|list <repository-root>. This opt-in harness only targets artifacts/helper-runtime-validation/btd6.");
string root = Path.GetFullPath(args[1]);
if (!File.Exists(Path.Combine(root, "TrainerStudio.sln"))) throw new ArgumentException("Choose the Trainer Studio repository root.");
string stage = Path.GetFullPath(Path.Combine(root, "artifacts/helper-runtime-validation/btd6"));
string data = Path.Combine(root, ".cache/btd6-one-click-qualification");
string probe = Path.Combine(root, ".cache/btd6-live-probe");
string exe = Path.GetFullPath(Path.Combine(stage, "BloonsTD6.exe"));
foreach (string path in new[] { stage, data, probe })
{
    string absolute = Path.GetFullPath(path);
    if (!absolute.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The test path escapes the repository.");
    for (string? ancestor = absolute; ancestor is not null && ancestor.Length >= root.Length; ancestor = Path.GetDirectoryName(ancestor))
        if ((File.Exists(ancestor) || Directory.Exists(ancestor)) && (File.GetAttributes(ancestor) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("The opt-in test cannot use filesystem links: " + ancestor);
}
if (!File.Exists(exe)) throw new FileNotFoundException("Prepare a separate staged BTD6 copy before this opt-in test.", exe);
Directory.CreateDirectory(probe);
Environment.SetEnvironmentVariable("TRAINER_STUDIO_DATA_ROOT", data);
var id = Guid.Parse("a3a45d86-5473-4c27-a0bf-c0439028f03a");
var manifest = JsonSerializer.Deserialize<GameHelperManifest>(File.ReadAllText(Path.Combine(data, "helpers", id.ToString(), "current.json")), JsonDefaults.Options)!;
var gameCatalog = JsonSerializer.Deserialize<RuntimeBindingCatalog>(File.ReadAllText(manifest.RuntimeCatalogPath), JsonDefaults.Options)!;
if (args[0] == "list")
{
    foreach (var item in gameCatalog.Members.Where(item => item.Module == "Assembly-CSharp.dll" && item.IsStatic && item.Kind == RuntimeMemberKind.Method &&
        System.Text.RegularExpressions.Regex.IsMatch(item.Name, "Lerp|Clamp|Approximately|LeapYear|Version|BuildNumber|ToDegrees|ToRadians|RoundTo|IsEven|IsOdd|Sqr", System.Text.RegularExpressions.RegexOptions.IgnoreCase)).Take(100))
        Console.WriteLine(item.Id + " " + item.DeclaringType + "." + item.Name + "(" + string.Join(",", item.ParameterTypes) + ") -> " + item.ValueType);
    return;
}
string fixturePath = Path.Combine(stage, "BepInEx/plugins/TrainerStudio.OwnedFixture/TrainerStudio.UnityRuntimeFixture.Il2Cpp.dll");

if (args[0] == "setup")
{
    string profileFile = Path.Combine(probe, "profile.json");
    var profile = File.Exists(profileFile) ? JsonSerializer.Deserialize<GameProfile>(File.ReadAllText(profileFile), JsonDefaults.Options)! : new GameProfile { Id = id, DisplayName = "Staged BTD6 runtime acceptance", ExecutablePath = exe };
    if (!Path.GetFullPath(profile.ExecutablePath).Equals(exe, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The saved test profile points outside the staged game.");
    // This disposable profile follows one qualified build; its prior on-disk
    // profile remains intact until setup succeeds and the new profile is saved.
    profile.Files = [];
    await HelperArtifactStore.RegisterAsync(profile, manifest.Directory, Path.Combine(manifest.Directory, Path.GetFileName(manifest.DllPath)), data);
    Console.WriteLine(JsonSerializer.Serialize(await HelperRuntimeSetup.InspectAsync(profile, gameCatalog.BindingId), JsonDefaults.Options));
    Console.WriteLine(JsonSerializer.Serialize(await HelperRuntimeSetup.InstallAsync(profile, gameCatalog.BindingId), JsonDefaults.Options));
    Directory.CreateDirectory(Path.GetDirectoryName(fixturePath)!);
    File.Copy(Path.Combine(root, "tests/TrainerStudio.UnityRuntimeFixture/Il2Cpp/bin/Release/net6.0/TrainerStudio.UnityRuntimeFixture.Il2Cpp.dll"), fixturePath, true);
    var metadata = await ManagedGameDiscovery.DiscoverAsync(fixturePath, options: new() { IncludedModules = [Path.GetFileName(fixturePath)], PlanFieldPaths = false });
    var inputs = gameCatalog.Modules.Append(new RuntimeModuleIdentity { RelativePath = Path.GetRelativePath(stage, fixturePath).Replace('\\', '/'), Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fixturePath))) }).ToArray();
    var plan = RuntimeHelperGenerator.Plan(metadata, "Owned IL2CPP fixture", exe, HelperRuntimeKind.UnityIl2Cpp, inputs);
    var fixture = plan.RuntimeCatalog!;
    foreach (var item in new[] { ("Numbers", "System.Int32[]"), ("NumberList", "System.Collections.Generic.List`1<System.Int32>") })
    {
        var member = new RuntimeMemberDescriptor { Module = Path.GetFileName(fixturePath), DeclaringType = "TrainerStudio.UnityRuntimeFixture.ProjectedFixtureState", Name = item.Item1, IsStatic = true, Kind = RuntimeMemberKind.Field, ValueType = item.Item2 };
        member.Id = HelperRuntimeValidation.MemberId(member); fixture.Members.Add(member);
    }
    fixture.BindingId = HelperRuntimeValidation.BindingId(fixture); HelperRuntimeValidation.Validate(fixture);
    string json = JsonSerializer.Serialize(fixture, new JsonSerializerOptions(JsonDefaults.Options) { WriteIndented = false });
    File.WriteAllText(Path.Combine(probe, "fixture.runtime.json"), json);
    File.WriteAllText(Path.Combine(stage, "BepInEx/plugins/TrainerStudio.HelperRuntime/bindings/owned-fixture.runtime.json"), json);
    File.WriteAllText(Path.Combine(probe, "profile.json"), JsonSerializer.Serialize(profile, JsonDefaults.Options));
    Console.WriteLine($"SETUP_OK fixtureMembers={fixture.Members.Count} gameMembers={gameCatalog.Members.Count}");
    return;
}
if (args[0] == "stop")
{
    var recorded = JsonSerializer.Deserialize<ProcessIdentity>(File.ReadAllText(Path.Combine(probe, "process.json")))!;
    using var previous = Process.GetProcessById(recorded.Id);
    if (previous.StartTime.ToUniversalTime().Ticks != recorded.Started || !previous.MainModule!.FileName.Equals(exe, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The recorded test process identity changed; nothing was stopped.");
    previous.Kill(true); await previous.WaitForExitAsync(); Console.WriteLine("STOPPED_OWNED_PROCESS"); return;
}
HelperRuntimeCatalogStore.VerifyTarget(gameCatalog, exe);
if (Process.GetProcessesByName("BloonsTD6").Any()) throw new InvalidOperationException("A BloonsTD6 process already exists; close it before the opt-in test. No existing process was changed.");
string evidence = Path.Combine(root, "artifacts/helper-runtime-validation/btd6-live-evidence.txt");
File.WriteAllText(evidence, $"BTD6 staged runtime acceptance {DateTime.UtcNow:O}\nGame binding: {gameCatalog.BindingId}\n");
void Report(string line) { Console.WriteLine(line); File.AppendAllText(evidence, line + Environment.NewLine); }
var start = new ProcessStartInfo(exe) { WorkingDirectory = stage, UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
foreach (string argument in new[] { "-batchmode", "-nographics", "-logFile", Path.Combine(stage, "runtime-acceptance-player.log") }) start.ArgumentList.Add(argument);
using var current = Process.Start(start)!;
var identity = new ProcessIdentity(current.Id, current.StartTime.ToUniversalTime().Ticks);
using var cancelled = new CancellationTokenSource();
Console.CancelKeyPress += (_, signal) => { signal.Cancel = true; cancelled.Cancel(); };
try
{
File.WriteAllText(Path.Combine(probe, "process.json"), JsonSerializer.Serialize(identity));
Report($"STARTED_OWNED_PROCESS pid={identity.Id}");
var catalog = JsonSerializer.Deserialize<RuntimeBindingCatalog>(File.ReadAllText(Path.Combine(probe, "fixture.runtime.json")), JsonDefaults.Options)!;
Guid lease = Guid.NewGuid();
string Member(string type, string name, params string[] parameters) => catalog.Members.Single(item => item.DeclaringType == "TrainerStudio.UnityRuntimeFixture." + type && item.Name == name && item.ParameterTypes.SequenceEqual(parameters)).Id;
RuntimeTarget PathTo(string type, string field) => new() { Path = [new() { MemberId = Member(type, field) }] };
RuntimeMemberRequest Request(RuntimeMemberOperation operation, string type = "", string name = "", RuntimeTarget? target = null, params RuntimeValue[] values) => new()
{ BindingId = catalog.BindingId, Operation = operation, MemberId = type.Length == 0 ? "" : Member(type, name, operation == RuntimeMemberOperation.InvokeMethod ? values.Select(value => value.TypeName).ToArray() : []), Target = target, Arguments = values.ToList() };
async Task<RuntimeMemberResult> Call(string check, RuntimeMemberRequest request, string? expected = null, bool success = true, Guid? useLease = null)
{
    // Mutating and method requests are sent once. A failed response ends this run.
    var result = await HelperRuntimeClient.ExecuteAsync(identity.Id, identity.Started, useLease ?? lease, request, cancelled.Token);
    Report($"{check}: success={result.Success}; value={result.Value?.Text}; total={result.Total}; {result.Message}");
    if (result.Success != success || expected is not null && result.Value?.Text != expected) throw new InvalidOperationException("Failed acceptance check: " + check);
    return result;
}
using (var startup = CancellationTokenSource.CreateLinkedTokenSource(cancelled.Token))
{
    startup.CancelAfter(TimeSpan.FromSeconds(60));
    while (true)
    {
        startup.Token.ThrowIfCancellationRequested();
        if (current.HasExited) throw new InvalidOperationException("The staged game exited before its runtime was ready. Inspect its local BepInEx log.");
        try
        {
            var ready = await HelperRuntimeClient.ExecuteAsync(identity.Id, identity.Started, lease, new() { BindingId = gameCatalog.BindingId, Operation = RuntimeMemberOperation.Describe }, startup.Token);
            if (ready.Success) break;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException)
        { startup.Token.ThrowIfCancellationRequested(); }
        // Only the read-only startup handshake is polled; no game action is replayed.
        await Task.Delay(250, startup.Token);
    }
}
await Call("game binding handshake", new() { BindingId = gameCatalog.BindingId, Operation = RuntimeMemberOperation.Describe });
await Call("fixture binding handshake", Request(RuntimeMemberOperation.Describe));
var player = PathTo("FixtureState", "Players"); player.Path.Add(new() { IndexMemberId = Member("FixtureState", "Current") });
await Call("read current player", Request(RuntimeMemberOperation.ReadField, "FixturePlayer", "Score", player), "100");
await Call("switch selector", Request(RuntimeMemberOperation.WriteField, "FixtureState", "Current", values: [RuntimeValue.From(1)]), "1");
await Call("dynamic selector reread", Request(RuntimeMemberOperation.ReadField, "FixturePlayer", "Score", player), "200");
await Call("write player score", Request(RuntimeMemberOperation.WriteField, "FixturePlayer", "Score", player, RuntimeValue.From(240)), "240");
await Call("int overload", Request(RuntimeMemberOperation.InvokeMethod, "FixturePlayer", "Add", player, RuntimeValue.From(7)), "247");
await Call("float overload", Request(RuntimeMemberOperation.InvokeMethod, "FixturePlayer", "Add", player, RuntimeValue.From(0.5f)), "247.5");
await Call("readonly refusal", Request(RuntimeMemberOperation.WriteField, "FixturePlayer", "ReadonlyValue", player, RuntimeValue.From(9)), success: false);
var keyed = PathTo("FixtureState", "Players"); keyed.Path.Add(new() { KeyMemberId = Member("FixturePlayer", "Key"), KeyValue = RuntimeValue.From("first") });
await Call("unique key lookup", Request(RuntimeMemberOperation.ReadField, "FixturePlayer", "Score", keyed), "100");
var objects = await Call("reference collection", Request(RuntimeMemberOperation.BrowseCollection, target: PathTo("FixtureState", "PlayerList")));
if (objects.Total != 2) throw new InvalidOperationException("Wrong collection size");
var handle = objects.Items[0]; var objectTarget = new RuntimeTarget { Handle = handle.Handle };
await Call("typed object argument", Request(RuntimeMemberOperation.InvokeMethod, "FixtureState", "Echo", values: [handle]));
foreach (string type in new[] { "FixtureState", "ProjectedFixtureState" })
    foreach (string field in new[] { "Numbers", "NumberList" })
    {
        var target = PathTo(type, field); var page = await Call(type + "." + field + " page", Request(RuntimeMemberOperation.BrowseCollection, target: target));
        var write = Request(RuntimeMemberOperation.WriteCollectionItem, target: target, values: [RuntimeValue.From(91)]); write.Offset = 1;
        await Call(type + "." + field + " set", write, "91");
        write.Offset = page.Total; await Call(type + "." + field + " bounds refusal", write, success: false);
    }
await Call("string roundtrip", Request(RuntimeMemberOperation.InvokeMethod, "FixtureState", "Echo", values: [RuntimeValue.From("verified")]), "verified");
await Call("enum read", Request(RuntimeMemberOperation.ReadField, "FixtureState", "Mode"), "3");
foreach (var shape in new[] { ("Vector2", "Position2"), ("Vector3", "Position3"), ("Quaternion", "Rotation") })
{
    var value = (await Call(shape.Item1 + " read", Request(RuntimeMemberOperation.ReadField, "FixtureState", shape.Item2))).Value!;
    value.Components["x"] = "9";
    var roundtrip = (await Call(shape.Item1 + " method", Request(RuntimeMemberOperation.InvokeMethod, "FixtureState", "Echo", values: [value]))).Value!;
    if (roundtrip.Components["x"] != "9") throw new InvalidOperationException("Value-struct roundtrip failed");
}
var loadThread = await Call("plugin main thread", Request(RuntimeMemberOperation.ReadField, "FixtureState", "LoadThread"));
var callThread = await Call("method dispatch thread", Request(RuntimeMemberOperation.ReadField, "FixtureState", "LastCallThread"));
if (loadThread.Value!.Text != callThread.Value!.Text) throw new InvalidOperationException("Methods ran off the game thread");
var instance = gameCatalog.Members.Single(item => item.DeclaringType == "Assets.Scripts.Unity.UI_New.InGame.InGame" && item.Name == "instance" && item.Kind == RuntimeMemberKind.Field);
await Call("actual IL2CPP singleton field", new() { BindingId = gameCatalog.BindingId, MemberId = instance.Id, Operation = RuntimeMemberOperation.ReadField });
var frame = gameCatalog.Members.Single(item => item.DeclaringType == "UnityEngine.Time" && item.Name == "get_frameCount" && item.ParameterTypes.Count == 0);
await Call("actual Unity method", new() { BindingId = gameCatalog.BindingId, MemberId = frame.Id, Operation = RuntimeMemberOperation.InvokeMethod });
var clamp = gameCatalog.Members.Single(item => item.Module == "Assembly-CSharp.dll" && item.DeclaringType == "Assets.Scripts.Simulation.SMath.Math" && item.Name == "Clamp01" && item.ParameterTypes.SequenceEqual(new[] { "System.Single" }));
await Call("actual Assembly-CSharp Math.Clamp01(1.75f)", new() { BindingId = gameCatalog.BindingId, MemberId = clamp.Id, Operation = RuntimeMemberOperation.InvokeMethod, Arguments = [RuntimeValue.From(1.75f)] }, "1");
var lerp = gameCatalog.Members.Single(item => item.Module == "Assembly-CSharp.dll" && item.DeclaringType == "Assets.Scripts.Simulation.SMath.Math" && item.Name == "Lerp" && item.ParameterTypes.SequenceEqual(new[] { "System.Single", "System.Single", "System.Single" }));
await Call("actual Assembly-CSharp Math.Lerp(2f,6f,0.25f)", new() { BindingId = gameCatalog.BindingId, MemberId = lerp.Id, Operation = RuntimeMemberOperation.InvokeMethod, Arguments = [RuntimeValue.From(2f), RuntimeValue.From(6f), RuntimeValue.From(0.25f)] }, "3");
await Call("foreign lease refusal", Request(RuntimeMemberOperation.ReadField, "FixturePlayer", "Score", objectTarget), success: false, useLease: Guid.NewGuid());
await Call("release handles", Request(RuntimeMemberOperation.ReleaseHandles));
await Call("released handle refusal", Request(RuntimeMemberOperation.ReadField, "FixturePlayer", "Score", objectTarget), success: false);
Report("LIVE_IL2CPP_ACCEPTANCE_PASSED");
}
catch (Exception error) { Report("ACCEPTANCE_FAILED: " + error.Message); throw; }
finally
{
    if (!current.HasExited && current.StartTime.ToUniversalTime().Ticks == identity.Started && current.MainModule!.FileName.Equals(exe, StringComparison.OrdinalIgnoreCase))
    {
        current.Kill(true); await current.WaitForExitAsync();
        Report("STOPPED_OWNED_PROCESS");
    }
}
record ProcessIdentity(int Id, long Started);
