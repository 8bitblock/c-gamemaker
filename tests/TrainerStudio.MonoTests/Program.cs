using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using dnlib.DotNet;
using TrainerStudio.Core;
using TrainerStudio.DebugWorker;

// Filesystem preparation tests deliberately use a synthetic Unity layout; they do not claim runtime compatibility.
var testRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio-MonoTests-" + Guid.NewGuid().ToString("N")));
Directory.CreateDirectory(testRoot);
try
{
    var game = Path.Combine(testRoot, "SyntheticUnityGame.exe");
    File.Copy(Environment.ProcessPath!, game);
    var runtimeDirectory = Path.Combine(testRoot, "MonoBleedingEdge", "EmbedRuntime");
    Directory.CreateDirectory(runtimeDirectory);
    Check(RuntimeSelector.ForLaunch(game) == DebuggerBackend.Clr, "Empty Mono directory does not select the Mono debug agent");
    var legacyMono = Path.Combine(testRoot, "Mono", "EmbedRuntime", "mono.dll");
    Directory.CreateDirectory(Path.GetDirectoryName(legacyMono)!);
    // A real native PE of this process's architecture stands in for the runtime during file-only setup.
    string standInDll = Path.Combine(Environment.SystemDirectory, "version.dll");
    File.Copy(standInDll, legacyMono);
    Check(RuntimeSelector.ForLaunch(game) == DebuggerBackend.Clr && !UnityDoorstopPreparation.Inspect(game).CanPrepare,
        "A sibling utility without its own player data is not a Unity preparation target");
    Directory.CreateDirectory(Path.Combine(testRoot, "SyntheticUnityGame_Data"));
    Check(RuntimeSelector.ForLaunch(game) == DebuggerBackend.Mono && UnityDoorstopPreparation.Inspect(game).CanPrepare, "Auto launch and preparation agree on legacy Unity Mono");
    File.Delete(legacyMono);
    var data = Path.Combine(testRoot, "SyntheticUnityGame_Data", "il2cpp_data");
    Directory.CreateDirectory(data);
    var gameAssembly = Path.Combine(testRoot, "GameAssembly.dll");
    File.WriteAllText(gameAssembly, "Synthetic IL2CPP marker.");
    try { RuntimeSelector.ForLaunch(game); throw new Exception("Auto launch accepted IL2CPP"); }
    catch (NotSupportedException ex) { Check(ex.Message.Contains("IL2CPP"), "Auto launch identifies IL2CPP before starting a player"); }
    try { RuntimeSelector.ForModules(["UnityPlayer.dll", "GameAssembly.dll"]); throw new Exception("Auto attach accepted IL2CPP"); }
    catch (NotSupportedException ex) { Check(ex.Message.Contains("IL2CPP"), "Auto attach identifies a native Unity player"); }
    Check(RuntimeSelector.ForModules(["UnityPlayer.dll", "GameAssembly.dll", "CoreCLR.dll"]) == DebuggerBackend.Clr,
        "A loaded managed runtime remains selectable in a mixed process");
    File.Delete(gameAssembly);
    string runtimeDll = Path.Combine(runtimeDirectory, "mono-2.0-bdwgc.dll");
    File.WriteAllBytes(runtimeDll, []);
    Check(RuntimeSelector.ForLaunch(game) == DebuggerBackend.Clr && !UnityDoorstopPreparation.Inspect(game).CanPrepare,
        "An empty runtime file cannot qualify a player for preparation");
    var wrongMachine = File.ReadAllBytes(standInDll);
    int machineOffset = BitConverter.ToInt32(wrongMachine, 0x3c) + 4;
    BitConverter.GetBytes(BitConverter.ToUInt16(wrongMachine, machineOffset) == 0x8664 ? (ushort)0x14c : (ushort)0x8664).CopyTo(wrongMachine, machineOffset);
    File.WriteAllBytes(runtimeDll, wrongMachine);
    Check(RuntimeSelector.ForLaunch(game) == DebuggerBackend.Clr && !UnityDoorstopPreparation.Inspect(game).CanPrepare,
        "A runtime with a different PE machine cannot qualify a player for preparation");
    File.Copy(standInDll, runtimeDll, overwrite: true);
    var info = UnityDoorstopPreparation.Inspect(game);
    Check(info.CanPrepare && info.Architecture is "x64" or "x86", "Detect isolated synthetic Mono layout");
    await ExpectFailure(() => UnityDoorstopPreparation.PrepareAsync(new(game, "wrong-version")), "Version mismatch prevents setup");
    File.WriteAllText(Path.Combine(testRoot, "winhttp.dll"), "Existing user mod loader");
    Check(!UnityDoorstopPreparation.Inspect(game).CanPrepare, "Existing mod loader is preserved");
    await ExpectFailure(() => UnityDoorstopPreparation.PrepareAsync(new(game, info.UnityVersion)), "Existing proxy refuses setup");
    Check(File.ReadAllText(Path.Combine(testRoot, "winhttp.dll")) == "Existing user mod loader", "Existing proxy bytes unchanged");
    File.Delete(Path.Combine(testRoot, "winhttp.dll"));
    var prepared = await UnityDoorstopPreparation.PrepareAsync(new(game, info.UnityVersion, args.FirstOrDefault() ?? ""));
    Check(prepared.Success, "Prepare from pinned SHA-256 verified Doorstop archive");
    var configPath = Path.Combine(testRoot, "doorstop_config.ini");
    var config = File.ReadAllText(configPath);
    Check(config.Contains("[UnityMono]") && config.Contains("debug_enabled=true") && config.Contains("debug_suspend=false"), "Correct upstream Mono configuration and non-blocking default");
    using (var bootstrap = ModuleDefMD.Load(Path.Combine(testRoot, "TrainerStudio.UnityBootstrap.dll")))
    {
        Check(bootstrap.RuntimeVersion == "v2.0.50727" && bootstrap.CorLibTypes.AssemblyRef.Version == new Version(2, 0, 0, 0), "Bootstrap targets legacy Mono profile");
        Check(bootstrap.Types.Single(t => t.FullName == "Doorstop.Entrypoint").Methods.Single().Name == "Start", "Expected bootstrap entrypoint exists");
    }
    File.AppendAllText(configPath, "\n# User edit\n");
    await ExpectFailure(() => Task.FromResult(UnityDoorstopPreparation.Restore(game)), "Restore refuses changed installation");
    Check(File.Exists(Path.Combine(testRoot, "winhttp.dll")), "Restore validation occurs before removing any files");
    File.WriteAllText(configPath, config);
    Check(UnityDoorstopPreparation.Restore(game).Success, "Restore unchanged owned preparation");
    Check(File.Exists(game) && File.Exists(Path.Combine(runtimeDirectory, "mono-2.0-bdwgc.dll")) && !File.Exists(Path.Combine(testRoot, "winhttp.dll")), "Restore preserves originals and removes only owned components");
    Check(!UnityDoorstopPreparation.Restore(game).Success, "Repeated restore is harmless");

    using var debugger = new MonoDebugSession(_ => { });
    string source = Path.Combine(testRoot, "Game.cs");
    byte[] sourceBytes = "class Game { }"u8.ToArray();
    File.WriteAllBytes(source, sourceBytes);
    foreach (byte[] digest in new[] { SHA1.HashData(sourceBytes), SHA256.HashData(sourceBytes) })
    {
        byte[] wire = [(byte)digest.Length, .. digest[..15]];
        string? checksum = MonoDebugSession.CheckSource(source, wire).Checksum;
        Check(checksum == Convert.ToHexString(digest) && (await DebugSourceFile.ReadAsync(source, checksum)).Verified, $"Unity's compact {digest.Length * 8}-bit source hash verifies the full displayed file");
        wire[^1] ^= 1;
        Check(MonoDebugSession.CheckSource(source, wire).Match == MonoDebugSession.SourceMatch.Mismatch, "Different Mono source digest does not verify");
    }
    Check(MonoDebugSession.CheckSource(source, MD5.HashData(sourceBytes)).Match == MonoDebugSession.SourceMatch.Verified, "Full Mono MD5 source hashes still verify");
    foreach (var text in new[] { "class Debug308 {}", "class Debug338 {}" })
    {
        File.WriteAllText(source, text);
        byte[] md5 = MD5.HashData(File.ReadAllBytes(source));
        var checksum = MonoDebugSession.CheckSource(source, md5).Checksum;
        Check(md5[0] is 20 or 32 && checksum == Convert.ToHexString(md5) && (await DebugSourceFile.ReadAsync(source, checksum)).Verified,
            "An MD5 beginning with a Roslyn length marker still verifies the displayed file");
    }
    await ExpectFailure(() => debugger.AttachAsync(new(Environment.ProcessId, Backend: DebuggerBackend.Mono, MonoEndpoint: "192.0.2.1:10000")), "Remote endpoint refused");
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    Check(MonoDebuggerEndpoint.Parse($" LocalHost:{port} ").Equals(listener.LocalEndpoint), "Setup and worker accept the same localhost endpoint");
    Check(MonoDebugSession.ListenerBelongsTo((IPEndPoint)listener.LocalEndpoint, Environment.ProcessId), "Exact local address and PID match");
    Check(!MonoDebugSession.ListenerBelongsTo(new(IPAddress.Parse("127.0.0.2"), port), Environment.ProcessId), "Another local address at the same port does not match");
    using var wildcard = new TcpListener(IPAddress.Any, 0);
    wildcard.Start();
    Check(MonoDebugSession.ListenerBelongsTo(new(IPAddress.Loopback, ((IPEndPoint)wildcard.LocalEndpoint).Port), Environment.ProcessId), "Wildcard-owned listener accepts the requested loopback address");
    using var other = Process.GetProcesses().First(p => p.Id != Environment.ProcessId && p.Id != 0);
    await ExpectFailure(() => debugger.AttachAsync(new(other.Id, Backend: DebuggerBackend.Mono, MonoEndpoint: $"127.0.0.1:{port}")), "Endpoint PID mismatch refused before connecting");
    Check(debugger.State.Status == "Detached", "Failed attach leaves clean detached state");
    Console.WriteLine("PASS: Unity preparation, backend selection and connection-boundary checks.");
}
finally
{
    var expectedParent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    if (!testRoot.StartsWith(expectedParent, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(testRoot).StartsWith("TrainerStudio-MonoTests-", StringComparison.Ordinal)) throw new InvalidOperationException("Invalid test cleanup path.");
    Directory.Delete(testRoot, recursive: true);
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception("FAIL: " + message);
    Console.WriteLine("PASS: " + message);
}

static async Task ExpectFailure(Func<Task> action, string message)
{
    try { await action(); }
    catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { Console.WriteLine("PASS: " + message); return; }
    throw new Exception("FAIL: expected refusal: " + message);
}
