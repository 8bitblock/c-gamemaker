using System.Runtime.InteropServices;
using System.Text.Json;
using TrainerStudio.MemoryFixture;

if (args is ["--rpc-fixture"])
{
    RpcProtocolFixture.Run();
    return;
}

if (args.Length == 3 && args[0] == "--pause-owner")
{
    // A test-owned disposable process exercises the exact production pause scope.
    TrainerStudio.TrainerWorker.NativeStoppedProcess.Run(int.Parse(args[1]), () =>
    {
        Console.WriteLine("STOPPED"); Console.Out.Flush();
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }, int.Parse(args[2]));
    return;
}

const int length = 131072;
nint memory = Native.VirtualAlloc(0, (nuint)length, 0x3000, 0x04);
if (memory == 0) throw new InvalidOperationException("Fixture allocation failed.");
try
{
    var contents = Enumerable.Repeat((byte)0xA5, length).ToArray();
    Marshal.Copy(contents, 0, memory, length);
    Marshal.WriteInt32(memory, 128, 100);
    Marshal.WriteIntPtr(memory, 256, memory + 512);
    Marshal.WriteInt32(memory, 516, 314159);
    byte[] pattern = [0xDE, 0xAD, 0xB7, 0x6E, 0x92, 0x14, 0xF0, 0x6D];
    Marshal.Copy(pattern, 0, memory + 65534, pattern.Length);
    ManagedFixtureState.Initialize();
    Console.WriteLine(JsonSerializer.Serialize(new { processId = Environment.ProcessId, baseAddress = (ulong)(nuint)memory, length, valueAddress = (ulong)(nuint)(memory + 128), pointerAddress = (ulong)(nuint)(memory + 256), pointerSize = IntPtr.Size }));
    Console.Out.Flush();
    while (Console.ReadLine() is { } command)
    {
        if (command == "exit") break;
        if (command == "fiber-on") { if (Native.ConvertThreadToFiber(0) == 0) throw new InvalidOperationException("Fixture fiber conversion failed."); Console.WriteLine("fiber"); Console.Out.Flush(); continue; }
        if (command == "fiber-off") { if (!Native.ConvertFiberToThread()) throw new InvalidOperationException("Fixture thread conversion failed."); Console.WriteLine("thread"); Console.Out.Flush(); continue; }
        if (command.StartsWith("set ")) Marshal.WriteInt32(memory, 128, int.Parse(command[4..]));
        else if (command == "duplicate") Marshal.Copy(pattern, 0, memory + 1024, pattern.Length);
        else if (command == "read") { Console.WriteLine(Marshal.ReadInt32(memory, 128)); Console.Out.Flush(); continue; }
        else if (command.StartsWith("compare-protect-", StringComparison.Ordinal))
        {
            uint protection = command switch { "compare-protect-readonly" => 0x02u, "compare-protect-executable" => 0x40u, "compare-protect-writable" => 0x04u, _ => throw new ArgumentException("Unknown fixture protection.") };
            if (!Native.VirtualProtect(memory + 8192, 4096, protection, out _)) throw new InvalidOperationException("Fixture protection change failed.");
        }
        else if (command == "managed-money") { Console.WriteLine(ManagedFixtureState.Money); Console.Out.Flush(); continue; }
        else if (command == "managed-health") { Console.WriteLine(ManagedFixtureState.Current?.Health.ToString() ?? "null"); Console.Out.Flush(); continue; }
        else if (command == "managed-base-health") { Console.WriteLine(((BasePlayer?)ManagedFixtureState.Current)?.Health.ToString() ?? "null"); Console.Out.Flush(); continue; }
        else if (command == "managed-bool") { Console.WriteLine(ManagedFixtureState.Current?.GodMode == true ? "true" : "false"); Console.Out.Flush(); continue; }
        else if (command == "managed-oxygen") { Console.WriteLine(ManagedFixtureState.Current?.Stats.Oxygen.ToString(System.Globalization.CultureInfo.InvariantCulture)); Console.Out.Flush(); continue; }
        else if (command == "managed-x") { Console.WriteLine(ManagedFixtureState.Current?.Stats.Position.X.ToString(System.Globalization.CultureInfo.InvariantCulture)); Console.Out.Flush(); continue; }
        else if (command == "managed-enum") { Console.WriteLine((short)ManagedFixtureState.Visibility); Console.Out.Flush(); continue; }
        else if (command == "managed-replace") ManagedFixtureState.Replace();
        else if (command == "managed-null") ManagedFixtureState.Current = null;
        else if (command == "collection-reorder") ManagedFixtureState.ReorderInventory();
        else if (command == "collection-duplicate") ManagedFixtureState.Inventory.Add(new InventoryItem(1, "alpha", 99));
        else if (command == "collection-clear") ManagedFixtureState.Inventory.Clear();
        else if (command == "collection-numbers") { Console.WriteLine(string.Join(",", ManagedFixtureState.Numbers)); Console.Out.Flush(); continue; }
        else if (command == "collection-numbers-empty") ManagedFixtureState.Numbers = [];
        else if (command == "collection-large") ManagedFixtureState.Inventory = Enumerable.Range(0, 1025).Select(i => new InventoryItem(i, "key" + i, i)).ToList();
        else if (command == "collection-long-key") ManagedFixtureState.Inventory = [new InventoryItem(1, new string('x', 257), 10)];
        else if (command == "collection-amounts") { Console.WriteLine(string.Join(",", ManagedFixtureState.Inventory.Select(item => item.Amount))); Console.Out.Flush(); continue; }
        else if (command == "throw") { try { throw new InvalidOperationException("Expected fixture exception"); } catch (InvalidOperationException) { } }
        Console.WriteLine("ok"); Console.Out.Flush();
    }
}
finally { Native.VirtualFree(memory, 0, 0x8000); }
static class Native
{
    [DllImport("kernel32", SetLastError = true)] internal static extern nint ConvertThreadToFiber(nint parameter);
    [DllImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool ConvertFiberToThread();
    [DllImport("kernel32", SetLastError = true)] internal static extern nint VirtualAlloc(nint address, nuint size, uint allocationType, uint protection);
    [DllImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool VirtualFree(nint address, nuint size, uint freeType);
    [DllImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool VirtualProtect(nint address, nuint size, uint protection, out uint previous);
}

static class RpcProtocolFixture
{
    public static void Run()
    {
        var held = new List<long>();
        // Deliberately keep reading after malformed output. A failed client must
        // close stdin to release this process, just as real workers release targets.
        while (Console.ReadLine() is { } line)
        {
            using var request = JsonDocument.Parse(line);
            long id = request.RootElement.GetProperty("id").GetInt64();
            switch (request.RootElement.GetProperty("method").GetString())
            {
                case "pid": Send(new { id, result = Environment.ProcessId }); break;
                case "hold":
                    held.Add(id);
                    Send(new { @event = "held", data = id });
                    break;
                case "release":
                    foreach (long heldId in held) Send(new { id = heldId, result = "late reply" });
                    held.Clear();
                    Send(new { id, result = "ok" });
                    break;
                case "error": Send(new { id, error = "Expected request failure." }); break;
                case "missing-result": Send(new { id }); break;
                case "invalid-error": Send(new { id, error = 42 }); break;
                case "missing-event-data": Send(new { @event = "broken" }); break;
                case "malformed": Console.WriteLine("not JSON"); Console.Out.Flush(); break;
                case "stderr":
                    Console.Error.WriteLine("first diagnostic");
                    Console.Error.WriteLine("second diagnostic");
                    Console.Error.Flush();
                    Send(new { id, result = "ok" });
                    break;
                case "null": Send(new { id, result = (object?)null }); break;
                default: Send(new { id, result = "ok" }); break;
            }
        }
    }

    private static void Send(object value) { Console.WriteLine(JsonSerializer.Serialize(value)); Console.Out.Flush(); }
}
