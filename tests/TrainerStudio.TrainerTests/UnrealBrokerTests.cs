using System.Diagnostics;
using System.Security.Cryptography;
using TrainerStudio.Core;
using TrainerStudio.Memory;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class UnrealBrokerTests
{
    [Fact]
    public async Task RealScriptBrokerRoutesUnrealRequestsAndExplainsANonUnrealTarget()
    {
        await using var fixture = await Fixture.StartAsync();
        var (module, hash) = await Identity(fixture.Info.ProcessId);
        await using var worker = new RpcClient(TrainerIntegrationTests.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        await worker.InvokeAsync<OperationResult>("session.pauseWrites", new PauseWritesRequest(true));
        string script = $$"""
            try
            {
                Api.Unreal(new UnrealRequest(UnrealOperation.Write, "{{module}}", "{{hash}}") { Object = new(0x10000, 0, Guid.Empty), Path = "Health", Value = "1" });
                throw new Exception("A paused Unreal write was accepted.");
            }
            catch (Exception error) when (error.Message.Contains("writes are paused")) { }
            try
            {
                new UnrealGame(Api, "{{module}}", "{{hash}}").Describe();
                throw new Exception("A non-Unreal process was described.");
            }
            catch (Exception error) when (error.Message.Contains("Unreal reflection is not available yet") && error.Message.Contains("name pool")) { }
            try
            {
                new UnrealGame(Api, "Other-Win64-Shipping.exe", "{{hash}}").Describe();
                throw new Exception("A different executable was accepted.");
            }
            catch (Exception error) when (error.Message.Contains("different executable")) { }
            if (Read<int>({{fixture.Info.ValueAddress}}UL) != 100) throw new Exception("The fixture changed.");
            """;
        Assert.Equal("completed", await RunAsync(worker, script));
        Assert.Equal("100", await fixture.CommandAsync("read"));
    }

    [Fact]
    public async Task RealScriptBrokerReadsALiveUnrealProcess()
    {
        // Opt-in: TRAINER_STUDIO_TEST_UNREAL_PID names a running x64 Unreal process, such as a game or its
        // Engine/Binaries/Win64/CrashReportClient.exe in -MONITOR mode. Writes stay paused; nothing is changed.
        if (!int.TryParse(Environment.GetEnvironmentVariable("TRAINER_STUDIO_TEST_UNREAL_PID"), out int processId)) return;
        var (module, hash) = await Identity(processId);
        await using var worker = new RpcClient(TrainerIntegrationTests.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(processId));
        await worker.InvokeAsync<OperationResult>("session.pauseWrites", new PauseWritesRequest(true));
        string script = $$"""
            using System.Linq;
            var unreal = new UnrealGame(Api, "{{module}}", "{{hash}}");
            var summary = unreal.Describe();
            if (summary.Objects < 100 || !summary.Layout.Contains("reflection layout")) throw new Exception("Unexpected summary: " + summary);
            var classes = unreal.FindObjects("Class", count: 5);
            if (classes.Count != 5 || classes.Any(item => !item.IsA("Struct"))) throw new Exception("Class objects were not found.");
            var vector = unreal.Properties("Vector");
            if (string.Join(",", vector.Select(item => item.Name).Order()) != "X,Y,Z") throw new Exception("Vector properties: " + string.Join(",", vector.Select(item => item.Name)));
            var package = unreal.GetObject("/Script/CoreUObject");
            if (package.ClassName != "Package" || !package.Exists) throw new Exception("The CoreUObject package was not found: " + package);
            try
            {
                Api.Unreal(new UnrealRequest(UnrealOperation.Write, "{{module}}", "{{hash}}") { Object = new(package.Address, package.Index, Guid.Empty), Path = "X", Value = "1" });
                throw new Exception("A paused Unreal write was accepted.");
            }
            catch (Exception error) when (error.Message.Contains("writes are paused")) { }
            """;
        var timer = Stopwatch.StartNew();
        Assert.Equal("completed", await RunAsync(worker, script));
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(30));
    }

    private static async Task<(string Module, string Hash)> Identity(int processId)
    {
        using var process = Process.GetProcessById(processId);
        string executable = process.MainModule!.FileName;
        return (Path.GetFileName(executable), Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(executable))));
    }

    private static async Task<string> RunAsync(RpcClient worker, string script)
    {
        var compile = await worker.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(script));
        Assert.True(compile.Success, string.Join("\n", compile.Diagnostics.Select(item => item.Message)));
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(script, TimeoutSeconds: 25));
        for (int attempt = 0; attempt < 1000 && (await worker.InvokeAsync<ScriptStatus>("script.status")).Running; attempt++)
            await Task.Delay(30);
        var status = await worker.InvokeAsync<ScriptStatus>("script.status");
        Assert.True(status.Error is null, status.Error);
        return status.State;
    }
}
