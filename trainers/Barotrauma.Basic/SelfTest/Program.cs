using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Barotrauma.Basic;
using Microsoft.Diagnostics.Runtime;

if (args.Length > 0 && args[0] == "--owner")
{
    // A deliberately blocked owner models script cancellation, crash and timeout.
    // It is only ever launched by this harness against the harness's own fixture.
    NativeStoppedProcess.Run(int.Parse(args[1]), () =>
    {
        Console.WriteLine("STOPPED");
        Console.Out.Flush();
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }, int.Parse(args[2]));
    return;
}

string fixturePath = Path.GetFullPath(args.Length > 0 ? args[0] :
    Path.Combine(AppContext.BaseDirectory, "../../../Fixture/bin/Release/net8.0/Barotrauma.Basic.Fixture.exe"));
using var fixture = Process.Start(new ProcessStartInfo(fixturePath)
{
    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
}) ?? throw new Exception("Fixture did not start.");
int checks = 0;
try
{
    Check(await fixture.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)) == "READY", "fixture ready");
    string dac = Path.Combine(Path.GetDirectoryName(fixture.Modules.Cast<ProcessModule>().Single(m => m.ModuleName == "coreclr.dll").FileName)!, "mscordaccore.dll");
    T Inspect<T>(Func<BasicTrainer.Inspection, ClrRuntime, ClrModule, T> action) => NativeStoppedProcess.Run(fixture.Id, () =>
    {
        using var data = DataTarget.AttachToProcess(fixture.Id, suspend: false);
        using var runtime = data.ClrVersions.Single().CreateRuntime(dac);
        var module = runtime.EnumerateModules().Single(m => Path.GetFileName(m.Name) == "Barotrauma.Basic.Fixture.dll");
        return action(new BasicTrainer.Inspection(runtime, module, fixture.Id), runtime, module);
    });

    var initial = Inspect((view, runtime, module) =>
    {
        var field = module.GetTypeByName("Barotrauma.Program")!.GetStaticFieldByName("Heartbeat")!;
        long first = field.Read<long>(module.AppDomain);
        Thread.Sleep(100);
        Check(field.Read<long>(module.AppDomain) == first, "all target threads remain stopped during inspection");
        return view.ReadStatus();
    });
    Check(initial.CharacterName == "Fixture Diver" && !initial.GodMode && initial.OxygenPercentage == 62.5f, "CLRMD resolves static controlled and inherited oxygen fields");
    Check(initial.ConsoleCheatsEnabled == false && initial.AchievementCheatsEnabled == false && initial.CampaignCheatsEnabled == false, "all three cheat flags are read");
    await Ping("normal completion resumes target");

    var enabled = Inspect((view, _, _) => view.SetGodMode(true, WriteByte));
    Check(enabled.After.GodMode && enabled.After.OxygenPercentage == 100f && enabled.CheatFlagsUnchanged, "God mode ON is broker-written and verified");
    Check(enabled.Changes.Single().Address != 0, "completed action returns diagnostic address evidence");
    var disabled = Inspect((view, _, _) => view.SetGodMode(false, WriteByte));
    Check(!disabled.After.GodMode && disabled.After.OxygenPercentage == 62.5f && disabled.CheatFlagsUnchanged, "God mode OFF preserves stored oxygen and flags");
    var restored = Inspect((view, _, _) => view.RestoreOxygen(WriteFloat, WriteByte));
    Check(restored.After.StoredOxygenPercentage == 100f && restored.CheatFlagsUnchanged, "oxygen restore preserves cheat flags");
    using (var state = await Command("ping"))
        Check(state.RootElement.GetProperty("dirty").GetBoolean() && state.RootElement.GetProperty("oxygenStrength").GetSingle() == 0f,
            "target observes strength update and effect-cache invalidation");

    try { Inspect<int>((view, _, _) => { view.SetGodMode(true, (_, _) => throw new IOException("Synthetic broker refusal")); return 0; }); throw new Exception("Callback error was swallowed."); }
    catch (IOException ex) when (ex.Message == "Synthetic broker refusal") { Check(true, "callback exception propagates"); }
    await Ping("callback exception resumes target");

    var world = Inspect((view, _, _) => view.ReadWorldStatus());
    Check(world.Money == 8500 && world.VisibilityMode == 1, "CLRMD resolves the campaign bank and enum visibility fields");
    var money = Inspect((view, _, _) => view.AddMoney(10000, WriteInt));
    Check(money.Before.Money == 8500 && money.After.Money == 18500 && money.CheatFlagsUnchanged,
        "money addition writes the current bank and verifies the balance and cheat flags");
    Check(money.Changes.Single().Address != 0, "money action returns diagnostic address evidence");
    using (var state = await Command("ping"))
        Check(state.RootElement.GetProperty("money").GetInt32() == 18500, "target observes the added campaign money");

    var visible = Inspect((view, _, _) => view.SetVisibility(0, WriteInt));
    Check(visible.Before.VisibilityMode == 1 && visible.After.VisibilityMode == 0 && visible.CheatFlagsUnchanged,
        "see-through-walls mode writes the enum and verifies its readback");
    using (var state = await Command("ping"))
        Check(state.RootElement.GetProperty("visibility").GetInt32() == 0 && state.RootElement.GetProperty("lighting").GetBoolean(),
            "visibility does not change the independent lighting switch");
    var opaque = Inspect((view, _, _) => view.SetVisibility(2, WriteInt));
    Check(opaque.After.VisibilityMode == 2 && opaque.CheatFlagsUnchanged, "opaque visibility mode is supported explicitly");
    var translucent = Inspect((view, _, _) => view.SetVisibility(1, WriteInt));
    Check(translucent.After.VisibilityMode == 1, "translucent visibility can be restored explicitly");

    int unexpectedWrites = 0;
    void UnexpectedIntWrite(ulong address, int value) { unexpectedWrites++; WriteInt(address, value); }
    RejectError<ArgumentOutOfRangeException>(() => Inspect((view, _, _) => view.AddMoney(0, UnexpectedIntWrite)), "zero money additions are rejected");
    RejectError<ArgumentOutOfRangeException>(() => Inspect((view, _, _) => view.AddMoney(-1, UnexpectedIntWrite)), "negative money additions are rejected");
    RejectError<ArgumentOutOfRangeException>(() => Inspect((view, _, _) => view.AddMoney(int.MaxValue, UnexpectedIntWrite)), "oversized money additions are rejected");
    RejectError<ArgumentOutOfRangeException>(() => Inspect((view, _, _) => view.SetVisibility(-1, UnexpectedIntWrite)), "negative visibility modes are rejected");
    RejectError<ArgumentOutOfRangeException>(() => Inspect((view, _, _) => view.SetVisibility(3, UnexpectedIntWrite)), "unknown visibility modes are rejected");
    Check(unexpectedWrites == 0, "invalid requested amounts and modes never call the broker");

    RejectError<IOException>(() => Inspect((view, _, _) => view.AddMoney(10000, (_, _) => { })), "money readback detects a broker that did not write");
    RejectError<IOException>(() => Inspect((view, _, _) => view.SetVisibility(0, (_, _) => { })), "visibility readback detects a broker that did not write");
    bool moneyCallbackReached = false;
    RejectError<IOException>(() => Inspect((view, _, _) => view.AddMoney(1, (_, _) =>
    {
        moneyCallbackReached = true;
        throw new IOException("Synthetic money broker refusal");
    })), "money callback errors propagate");
    Check(moneyCallbackReached, "money callback refusal occurred after valid field resolution");
    await Ping("money and visibility refusal paths resume the target");

    using (await Command("capmoney")) { }
    var capped = Inspect((view, _, _) => view.AddMoney(5, WriteInt));
    Check(capped.After.Money == int.MaxValue / 2, "money can reach the exact game maximum without overflowing");
    RejectError<InvalidOperationException>(() => Inspect((view, _, _) => view.AddMoney(1, UnexpectedIntWrite)), "addition beyond the money cap is rejected before writing");
    using (await Command("invalidmoney")) { }
    RejectError<InvalidOperationException>(() => Inspect((view, _, _) => view.AddMoney(1, UnexpectedIntWrite)), "invalid current wallet values are rejected before writing");
    using (await Command("bank")) { }

    using (await Command("nobank")) { }
    Check(Inspect((view, _, _) => view.ReadWorldStatus()).Money is null, "missing campaign bank is reported as unavailable");
    RejectError<InvalidOperationException>(() => Inspect((view, _, _) => view.AddMoney(1, UnexpectedIntWrite)), "missing campaign bank rejects money writes");
    Check(!Inspect((view, _, _) => view.SetGodMode(false, WriteByte)).After.GodMode, "existing character controls work without a bank");
    using (await Command("nocampaign")) { }
    Check(Inspect((view, _, _) => view.ReadWorldStatus()).Money is null, "noncampaign game modes have no money observation");
    RejectError<InvalidOperationException>(() => Inspect((view, _, _) => view.AddMoney(1, UnexpectedIntWrite)), "noncampaign game modes reject money writes");
    Check(Inspect((view, _, _) => view.SetVisibility(0, WriteInt)).After.VisibilityMode == 0, "visibility remains usable outside campaign mode");
    Check(!Inspect((view, _, _) => view.SetGodMode(false, WriteByte)).After.GodMode, "existing character controls work outside campaign mode");
    using (await Command("campaign")) { }
    using (await Command("nolights")) { }
    Check(Inspect((view, _, _) => view.ReadWorldStatus()).VisibilityMode is null, "missing light manager is reported as unavailable");
    RejectError<InvalidOperationException>(() => Inspect((view, _, _) => view.SetVisibility(0, UnexpectedIntWrite)), "missing light manager rejects visibility writes");
    Check(Inspect((view, _, _) => view.AddMoney(1, WriteInt)).After.Money == 8501, "money does not require a light manager");
    Check(!Inspect((view, _, _) => view.SetGodMode(false, WriteByte)).After.GodMode, "existing character controls work without a light manager");
    using (await Command("lights")) { }
    using (await Command("invalidvisibility")) { }
    RejectError<InvalidOperationException>(() => Inspect((view, _, _) => view.SetVisibility(0, UnexpectedIntWrite)), "invalid current visibility enum values are rejected");
    using (await Command("lights")) { }
    Check(unexpectedWrites == 0, "invalid fields and unavailable targets never call the broker");

    using (await Command("replaceworld")) { }
    var replacedMoney = Inspect((view, _, _) => view.AddMoney(10000, WriteInt));
    var replacedVisibility = Inspect((view, _, _) => view.SetVisibility(0, WriteInt));
    Check(replacedMoney.Before.Money == 4321 && replacedMoney.After.Money == 14321,
        "money activation resolves a replacement wallet after compacting GC");
    Check(replacedVisibility.Before.VisibilityMode == 2 && replacedVisibility.After.VisibilityMode == 0,
        "visibility activation resolves a replacement light manager after compacting GC");
    using (var state = await Command("ping"))
        Check(state.RootElement.GetProperty("money").GetInt32() == 14321 &&
              state.RootElement.GetProperty("visibility").GetInt32() == 0 && !state.RootElement.GetProperty("lighting").GetBoolean(),
            "replacement objects receive writes while disabled lighting remains disabled");

    using (await Command("replace")) { }
    var replacement = Inspect((view, _, _) => view.SetGodMode(true, WriteByte));
    Check(replacement.After.CharacterName == "Replacement Diver" && replacement.After.GodMode, "next activation resolves a replaced character after compacting GC");
    using (await Command("flags")) { }
    var existingFlags = Inspect((view, _, _) => view.SetGodMode(false, WriteByte));
    Check(existingFlags.Before.ConsoleCheatsEnabled == true && existingFlags.Before.AchievementCheatsEnabled == true &&
          existingFlags.Before.CampaignCheatsEnabled == true && existingFlags.CheatFlagsUnchanged, "existing true flags remain unchanged");
    var flaggedMoney = Inspect((view, _, _) => view.AddMoney(1, WriteInt));
    var flaggedVisibility = Inspect((view, _, _) => view.SetVisibility(1, WriteInt));
    Check(flaggedMoney.Before.ConsoleCheatsEnabled == true && flaggedMoney.Before.AchievementCheatsEnabled == true &&
          flaggedMoney.Before.CampaignCheatsEnabled == true && flaggedMoney.CheatFlagsUnchanged && flaggedVisibility.CheatFlagsUnchanged,
        "new money and visibility controls preserve existing true cheat flags");
    using (await Command("multiplayer")) { }
    Reject(() => Inspect((view, _, _) => view.ReadStatus()), "single-player", "multiplayer is rejected before any write");
    Reject(() => Inspect((view, _, _) => view.AddMoney(1, UnexpectedIntWrite)), "single-player", "multiplayer rejects money writes");
    Reject(() => Inspect((view, _, _) => view.SetVisibility(0, UnexpectedIntWrite)), "single-player", "multiplayer rejects visibility writes");
    Check(unexpectedWrites == 0, "multiplayer rejection never calls either new broker action");
    await Ping("multiplayer rejection resumes target");
    using (await Command("singleplayer")) { }
    using (await Command("clear")) { }
    Reject(() => Inspect((view, _, _) => view.ReadStatus()), "No character", "missing controlled character is rejected");
    Check(Inspect((view, _, _) => view.AddMoney(1, WriteInt)).After.Money == 14323,
        "campaign money remains usable without a controlled character");
    Check(Inspect((view, _, _) => view.SetVisibility(0, WriteInt)).After.VisibilityMode == 0,
        "visibility remains usable without a controlled character");
    await Ping("missing character rejection resumes target");
    Reject(() => BasicTrainer.Inspect(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe"), 1), "Barotrauma.exe", "public API rejects invalid target identity");

    await OwnerDeath(false);
    await OwnerDeath(true);
    GC.Collect();
    GC.WaitForPendingFinalizers();
    int handlesBefore = Process.GetCurrentProcess().HandleCount;
    for (int i = 0; i < 8; i++) NativeStoppedProcess.Run(fixture.Id, () => 0);
    GC.Collect();
    GC.WaitForPendingFinalizers();
    int handleGrowth = Process.GetCurrentProcess().HandleCount - handlesBefore;
    Check(handleGrowth < 12, $"repeated pause scopes release native handles (growth {handleGrowth})");
    Console.WriteLine($"PASS: {checks} checks; only synthetic .NET 8 fixture processes were accessed.");

    async Task OwnerDeath(bool watchdog)
    {
        using var owner = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "--owner", fixture.Id.ToString(), watchdog ? "1500" : "12000" }
        }) ?? throw new Exception("Owner did not start.");
        try
        {
            Check(await owner.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)) == "STOPPED", "owner reached its bounded callback");
            await fixture.StandardInput.WriteLineAsync("ping");
            await fixture.StandardInput.FlushAsync();
            Task<string?> response = fixture.StandardOutput.ReadLineAsync();
            await Task.Delay(150);
            Check(!response.IsCompleted, "fixture is stopped before owner termination");
            if (!watchdog) owner.Kill(entireProcessTree: true);
            await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            Check(await response.WaitAsync(TimeSpan.FromSeconds(5)) is not null && !fixture.HasExited,
                watchdog ? "deadline termination automatically resumes and preserves target" : "abrupt owner kill automatically resumes and preserves target");
            await Ping(watchdog ? "target remains usable after deadline termination" : "target remains usable after abrupt owner kill");
        }
        finally { if (!owner.HasExited) { owner.Kill(entireProcessTree: true); await owner.WaitForExitAsync(); } }
    }
    async Task<JsonDocument> Command(string command)
    {
        await fixture.StandardInput.WriteLineAsync(command);
        await fixture.StandardInput.FlushAsync();
        string? response = await fixture.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        return JsonDocument.Parse(response ?? throw new Exception("Fixture exited unexpectedly."));
    }
    async Task Ping(string label) { using var state = await Command("ping"); Check(state.RootElement.GetProperty("command").GetString() == "ping", label); }
    void WriteByte(ulong address, byte value) => Write(address, [value]);
    void WriteFloat(ulong address, float value) => Write(address, BitConverter.GetBytes(value));
    void WriteInt(ulong address, int value) => Write(address, BitConverter.GetBytes(value));
    void Write(ulong address, byte[] value)
    {
        if (!Native.WriteProcessMemory(fixture.Handle, (nint)address, value, (nuint)value.Length, out nuint written) || written != (nuint)value.Length)
            throw new IOException("Synthetic memory broker failed.");
    }
    void Reject(Action action, string text, string label)
    {
        try { action(); throw new Exception("Expected rejection: " + label); }
        catch (InvalidOperationException ex) when (ex.Message.Contains(text, StringComparison.OrdinalIgnoreCase)) { Check(true, label); }
    }
    void RejectError<TException>(Action action, string label) where TException : Exception
    {
        try { action(); throw new Exception("Expected rejection: " + label); }
        catch (TException) { Check(true, label); }
    }
}
finally
{
    if (!fixture.HasExited)
    {
        await fixture.StandardInput.WriteLineAsync("exit");
        await fixture.StandardInput.FlushAsync();
        try { await fixture.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (TimeoutException) { fixture.Kill(entireProcessTree: true); await fixture.WaitForExitAsync(); }
    }
}
void Check(bool condition, string label)
{
    if (!condition) throw new Exception("FAIL: " + label);
    Console.WriteLine("PASS: " + label);
    checks++;
}
internal static class Native
{
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WriteProcessMemory(nint process, nint address, byte[] buffer, nuint size, out nuint written);
}
