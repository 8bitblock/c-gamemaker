using System.Diagnostics;
using System.Security.Cryptography;
using TrainerStudio.Core;
using TrainerStudio.Memory;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class NativeHelperBrokerTests
{
    [Fact]
    public async Task RealScriptBrokerPreservesAnExplicitX86NativeTargetRequest()
    {
        await using var fixture = await Fixture.StartAsync(x86: true);
        using var process = Process.GetProcessById(fixture.Info.ProcessId);
        string executable = process.MainModule!.FileName;
        string module = Path.GetFileName(executable);
        string hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(executable)));
        await using var worker = new RpcClient(TrainerIntegrationTests.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        var session = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        await worker.InvokeAsync<OperationResult>("session.pauseWrites", new PauseWritesRequest(true));
        string script = $$"""
            var request = new NativeTargetRequest("{{module}}", "{{hash}}") { ExpectedPointerSize = 4 };
            var identity = Api.NativeTarget(request);
            if (identity.PointerSize != 4 || identity.ProcessId != {{fixture.Info.ProcessId}} ||
                identity.SessionId != Guid.Parse("{{session.SessionId}}") || identity.BaseAddress == 0)
                throw new Exception("The x86 native identity was not preserved across the broker.");
            try
            {
                Api.NativeTarget(request with { ExpectedPointerSize = 8 });
                throw new Exception("An x64 native helper accepted an x86 target.");
            }
            catch (Exception error) when (error.Message.Contains("requires an x64 target")) { }
            if (Read<int>({{fixture.Info.ValueAddress}}UL) != 100) throw new Exception("The fixture changed.");
            """;
        var compile = await worker.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(script));
        Assert.True(compile.Success, string.Join("\n", compile.Diagnostics.Select(item => item.Message)));
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(script, TimeoutSeconds: 15));
        for (int attempt = 0; attempt < 500 && (await worker.InvokeAsync<ScriptStatus>("script.status")).Running; attempt++)
            await Task.Delay(30);
        var status = await worker.InvokeAsync<ScriptStatus>("script.status");
        Assert.Equal("completed", status.State);
        Assert.Null(status.Error);
        Assert.Equal("100", await fixture.CommandAsync("read"));
    }

    [Fact]
    public async Task RealScriptBrokerResolvesNativeIdentityAndEnforcesNativeGamePauseAndTargetChecks()
    {
        await using var fixture = await Fixture.StartAsync();
        using var process = Process.GetProcessById(fixture.Info.ProcessId);
        string executable = process.MainModule!.FileName;
        string module = Path.GetFileName(executable);
        string hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(executable)));
        await using var worker = new RpcClient(TrainerIntegrationTests.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        var session = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        await worker.InvokeAsync<OperationResult>("session.pauseWrites", new PauseWritesRequest(true));
        string script = $$"""
            var identity = Api.NativeTarget(new NativeTargetRequest("{{module}}", "{{hash}}"));
            if (identity.ProcessId != {{fixture.Info.ProcessId}} || identity.SessionId != Guid.Parse("{{session.SessionId}}") || identity.BaseAddress == 0)
                throw new Exception("Native identity was not preserved across the broker.");
            try
            {
                Api.Glacier(new GlacierRequest(GlacierOperation.SignalInput, "HITMAN3.exe", "{{GlacierNativeBuild.Sha256}}",
                    new GlacierEntitySelector(GlacierEntityKind.Player), "fixture-pin"));
                throw new Exception("A paused mutation was accepted.");
            }
            catch (Exception error) when (error.Message.Contains("writes are paused")) { }
            try
            {
                Api.Glacier(new GlacierRequest(GlacierOperation.Describe, "HITMAN3.exe", "{{GlacierNativeBuild.Sha256}}"));
                throw new Exception("A different executable was accepted.");
            }
            catch (Exception error) when (error.Message.Contains("different executable")) { }
            try
            {
                Api.Apex(new ApexRequest(ApexOperation.RestoreHealth, "{{ApexNativeBuild.Module}}", "{{ApexNativeBuild.Sha256}}"));
                throw new Exception("Paused healing was accepted.");
            }
            catch (Exception error) when (error.Message.Contains("writes are paused")) { }
            try
            {
                Api.Apex(new ApexRequest(ApexOperation.Describe, "{{ApexNativeBuild.Module}}", "{{ApexNativeBuild.Sha256}}"));
                throw new Exception("A different theHunter executable was accepted.");
            }
            catch (Exception error) when (error.Message.Contains("different executable")) { }
            try
            {
                Api.Enfusion(new EnfusionRequest(EnfusionOperation.GetPlayer, "{{EnfusionNativeBuild.Module}}", "{{EnfusionNativeBuild.Sha256}}"));
                throw new Exception("A different Enfusion executable was accepted.");
            }
            catch (Exception error) when (error.Message.Contains("different executable")) { }
            if (Read<int>({{fixture.Info.ValueAddress}}UL) != 100) throw new Exception("The fixture changed.");
            """;
        var compile = await worker.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(script));
        Assert.True(compile.Success, string.Join("\n", compile.Diagnostics.Select(item => item.Message)));
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(script, TimeoutSeconds: 15));
        for (int attempt = 0; attempt < 500 && (await worker.InvokeAsync<ScriptStatus>("script.status")).Running; attempt++)
            await Task.Delay(30);
        var status = await worker.InvokeAsync<ScriptStatus>("script.status");
        Assert.Equal("completed", status.State);
        Assert.Null(status.Error);
        Assert.Equal("100", await fixture.CommandAsync("read"));
    }
}
