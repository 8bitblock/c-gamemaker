using BloonsTD6.Loader;

// Pure argument/address tests. This executable never looks up, opens, or loads
// anything into a process and never calls LoaderRunner or NativeMethods.
int assertions = 0;
string hash = new('a', 64);
string[] valid = ["load", "--pid", "1234", "--start-ticks", "638000000000000000", "--expected-build", hash, "--dll", @"C:\Adapter Tests\TrainerStudio.BloonsTD6.Adapter.dll", "--dll-sha256", new('b', 64)];
var options = LoaderOptions.Parse(valid);
Check(options.ProcessId == 1234 && options.StartTimeUtcTicks == 638000000000000000, "Exact identity parsed");
Check(options.ExpectedBuild == hash.ToUpperInvariant(), "Fingerprint normalized");
Check(options.DllPath == @"C:\Adapter Tests\TrainerStudio.BloonsTD6.Adapter.dll", "Absolute path with spaces retained");
Check(options.DllSha256 == new string('B', 64), "DLL hash normalized");
Reject([]); Reject(["run"]); Reject(["load"]); Reject([.. valid, "--pid", "5"]); Reject([.. valid, "--shellcode", "0x1234"]);
Reject([.. valid, "--function", "OtherEntry"]); Reject([.. valid, "--timeout", "60"]); Reject([.. valid, "--retry", "1"]);
foreach (string pid in new[] { "0", "-1", "+1", "1.5", "2147483648", " 1234 " }) Reject(Change("--pid", pid));
foreach (string ticks in new[] { "0", "-1", "3155378976000000000", "not-ticks" }) Reject(Change("--start-ticks", ticks));
foreach (string key in new[] { "--expected-build", "--dll-sha256" })
    foreach (string invalid in new[] { "", new string('A', 63), new string('A', 65), new string('G', 64), " " + hash }) Reject(Change(key, invalid));
foreach (string path in new[] { "TrainerStudio.BloonsTD6.Adapter.dll", @"C:TrainerStudio.BloonsTD6.Adapter.dll", @"C:\Adapter\Other.dll", @"C:\Adapter\TrainerStudio.BloonsTD6.Adapter.dll:stream", @"\\server\share\TrainerStudio.BloonsTD6.Adapter.dll", @"\\?\C:\Adapter\TrainerStudio.BloonsTD6.Adapter.dll", "C:\\Adapter\\TrainerStudio.BloonsTD6.Adapter.dll\0" }) Reject(Change("--dll", path));
Check(LoaderOptions.Parse(Change("--dll", @"C:\Adapter\TRAINERSTUDIO.BLOONSTD6.ADAPTER.DLL")).DllPath.EndsWith(".DLL"), "Adapter filename is case insensitive");

ModuleImage[] local = [new(@"C:\Windows\System32\kernel32.dll", 0x100000, 0x1000), new(@"C:\Windows\System32\KernelBase.dll", 0x200000, 0x2000)];
ModuleImage[] remote = [new(@"C:\Windows\System32\kernel32.dll", 0x500000, 0x1000), new(@"c:\windows\system32\kernelbase.dll", 0x900000, 0x2000)];
Check(ModuleAddress.Resolve(0x200123, local, remote) == 0x900123, "Forwarded LoadLibraryW uses the containing KernelBase module offset");
Check(ModuleAddress.Resolve(0x100456, local, remote) == 0x500456, "Nonforwarded export uses its containing module");
Throws(() => ModuleAddress.Resolve(0x300000, local, remote), "Unknown local address rejected");
Throws(() => ModuleAddress.Resolve(0x200123, local, [remote[0], new(@"D:\Other\KernelBase.dll", 0x900000, 0x2000)]), "Same filename from another path rejected");
Throws(() => ModuleAddress.Resolve(0x200123, local, [remote[0]]), "Missing target module rejected");
Throws(() => ModuleAddress.Resolve(0x200123, local, [remote[0], remote[1] with { Size = 0x100 }]), "Offset outside target module rejected");
Throws(() => ModuleAddress.Resolve(0x200123, local, [.. remote, remote[1]]), "Ambiguous target module rejected");
Console.WriteLine($"Passed {assertions} loader self-test assertions. No game or process access occurred.");

void Check(bool condition, string name) { if (!condition) throw new Exception(name); assertions++; }
void Reject(string[] args) => Throws(() => LoaderOptions.Parse(args), "Invalid options must be rejected");
void Throws(Action action, string name)
{
    try { action(); }
    catch (Exception error) when (error is ArgumentException or InvalidOperationException) { assertions++; return; }
    throw new Exception(name);
}
string[] Change(string key, string value)
{
    var changed = valid.ToArray(); changed[Array.IndexOf(changed, key) + 1] = value; return changed;
}
