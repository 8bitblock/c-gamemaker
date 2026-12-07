using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.Memory;
using TrainerStudio.TrainerWorker;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class NativeTargetServiceTests
{
    [Fact]
    public void ExistingRequestsKeepTheirX64DefaultAcrossJsonDeserialization()
    {
        var request = JsonSerializer.Deserialize<NativeTargetRequest>(
            "{\"expectedModule\":\"game.exe\",\"expectedSha256\":\"" + new string('A', 64) + "\"}", JsonDefaults.Options)!;
        Assert.Equal(8, request.ExpectedPointerSize);
        NativeTargetValidation.Validate(request);
        var x86 = request with { ExpectedPointerSize = 4 };
        Assert.Equal(x86, JsonSerializer.Deserialize<NativeTargetRequest>(JsonSerializer.Serialize(x86, JsonDefaults.Options), JsonDefaults.Options));
        NativeTargetValidation.Validate(x86);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(16)]
    public void InvalidPointerWidthIsRejectedBeforeTargetAccess(int pointerSize)
    {
        var request = new NativeTargetRequest("game.exe", new string('A', 64)) { ExpectedPointerSize = pointerSize };
        Assert.Throws<ArgumentException>(() => NativeTargetValidation.Validate(request));
    }

    [Fact]
    public async Task ExactNativeAppHostIdentityReturnsTheCurrentModuleAndSessionWithoutWriting()
    {
        await using var fixture = await OwnedFixture.StartAppHostAsync();
        using var session = new MemorySession(new(fixture.ProcessId));
        using (var pe = new PEReader(File.OpenRead(session.ExecutablePath))) Assert.False(pe.HasMetadata);
        var module = Assert.Single(session.Modules(), item => item.Path.Equals(session.ExecutablePath, StringComparison.OrdinalIgnoreCase));
        byte[] before = session.Read(module.Address, 64, session.Id);
        session.PauseWrites(true);
        var request = RequestFor(session) with { ExpectedModule = Path.GetFileName(session.ExecutablePath).ToLowerInvariant() };

        var result = await NativeTargetService.ExecuteAsync(session, request, () => true, CancellationToken.None);

        Assert.Equal(module.Address, result.BaseAddress);
        Assert.Equal(module.Size, result.ImageSize);
        Assert.Equal(session.Id, result.SessionId);
        Assert.Equal(fixture.ProcessId, result.ProcessId);
        Assert.Equal(8, result.PointerSize);
        Assert.True(session.WritesPaused);
        Assert.Equal(before, session.Read(module.Address, 64, session.Id));
    }

    [Fact]
    public async Task DifferentExecutableNameOrBuildFingerprintCannotResolveTheCurrentTarget()
    {
        await using var fixture = await OwnedFixture.StartAppHostAsync();
        using var session = new MemorySession(new(fixture.ProcessId));
        var request = RequestFor(session);
        var nameError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeTargetService.ExecuteAsync(session, request with { ExpectedModule = "another-game.exe" }, () => true, CancellationToken.None));
        Assert.Contains("different executable", nameError.Message);
        var hashError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeTargetService.ExecuteAsync(session, request with { ExpectedSha256 = new string('0', 64) }, () => true, CancellationToken.None));
        Assert.Contains("build changed", hashError.Message);
    }

    [Fact]
    public async Task ExpiredAuthorizationIsCheckedBeforeInspectionAndAgainBeforeReturningAddresses()
    {
        await using var fixture = await OwnedFixture.StartAppHostAsync();
        using var session = new MemorySession(new(fixture.ProcessId));
        var request = RequestFor(session);
        var initial = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeTargetService.ExecuteAsync(session, request, () => false, CancellationToken.None));
        Assert.Contains("expired attachment", initial.Message);
        int authorizationChecks = 0;
        var expired = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeTargetService.ExecuteAsync(session, request, () => Interlocked.Increment(ref authorizationChecks) == 1, CancellationToken.None));
        Assert.Contains("expired attachment", expired.Message);
        Assert.True(authorizationChecks >= 2);
    }

    [Fact]
    public async Task CancellationExitedProcessAndDisposedAttachmentDoNotReturnAddresses()
    {
        await using var fixture = await OwnedFixture.StartAppHostAsync();
        using var session = new MemorySession(new(fixture.ProcessId));
        var request = RequestFor(session);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NativeTargetService.ExecuteAsync(session, request, () => true, new CancellationToken(canceled: true)));
        await fixture.ExitAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeTargetService.ExecuteAsync(session, request, () => true, CancellationToken.None));
        session.Dispose();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeTargetService.ExecuteAsync(session, request, () => true, CancellationToken.None));
    }

    [Fact]
    public async Task ManagedExecutableWithMatchingNameAndHashStillCannotUseNativeTargetAccess()
    {
        await using var fixture = await OwnedFixture.StartManagedAsync();
        using var session = new MemorySession(new(fixture.ProcessId));
        using (var pe = new PEReader(File.OpenRead(session.ExecutablePath))) Assert.True(pe.HasMetadata);
        Assert.Equal(8, session.PointerSize);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeTargetService.ExecuteAsync(session, RequestFor(session), () => true, CancellationToken.None));
        Assert.Contains("x64 native", error.Message);
    }

    [Fact]
    public async Task X86FixtureCannotResolveAnX64NativeHelper()
    {
        await using var fixture = await Fixture.StartAsync(x86: true);
        using var session = new MemorySession(new(fixture.Info.ProcessId));
        Assert.Equal(4, session.PointerSize);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            NativeTargetService.ExecuteAsync(session, RequestFor(session), () => true, CancellationToken.None));
    }

    [Fact]
    public async Task X86NativeHelperResolvesItsOwnBuildWithoutChangingTheTarget()
    {
        await using var fixture = await Fixture.StartAsync(x86: true);
        using var session = new MemorySession(new(fixture.Info.ProcessId));
        var module = Assert.Single(session.Modules(), item => item.Path.Equals(session.ExecutablePath, StringComparison.OrdinalIgnoreCase));
        byte[] before = session.Read(module.Address, 64, session.Id);
        session.PauseWrites(true);
        var request = RequestFor(session) with { ExpectedPointerSize = 4 };

        var result = await NativeTargetService.ExecuteAsync(session, request, () => true, CancellationToken.None);

        Assert.Equal(4, result.PointerSize);
        Assert.Equal(module.Address, result.BaseAddress);
        Assert.Equal(module.Size, result.ImageSize);
        Assert.Equal(session.Id, result.SessionId);
        Assert.Equal(fixture.Info.ProcessId, result.ProcessId);
        Assert.True(session.WritesPaused);
        Assert.Equal(before, session.Read(module.Address, 64, session.Id));
        Assert.Equal("100", await fixture.CommandAsync("read"));
    }

    [Fact]
    public async Task X64FixtureCannotResolveAnX86NativeHelper()
    {
        await using var fixture = await OwnedFixture.StartAppHostAsync();
        using var session = new MemorySession(new(fixture.ProcessId));
        await Assert.ThrowsAsync<NotSupportedException>(() => NativeTargetService.ExecuteAsync(session,
            RequestFor(session) with { ExpectedPointerSize = 4 }, () => true, CancellationToken.None));
    }

    private static NativeTargetRequest RequestFor(MemorySession session) => new(Path.GetFileName(session.ExecutablePath),
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(session.ExecutablePath))));

    private sealed class OwnedFixture(Process process, string? temporaryDirectory = null) : IAsyncDisposable
    {
        public int ProcessId => process.Id;
        public static Task<OwnedFixture> StartAppHostAsync() => StartAsync(
            TrainerIntegrationTests.FindBuilt("tests", "TrainerStudio.MemoryFixture", ".exe"));

        public static async Task<OwnedFixture> StartManagedAsync()
        {
            string directory = Path.Combine(Path.GetTempPath(), "TrainerStudio.NativeTargetTests." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string source = Path.Combine(directory, "ManagedFixture.cs"), executable = Path.Combine(directory, "ManagedFixture.exe");
                await File.WriteAllTextAsync(source, "using System; public static class Program { public static void Main() { Console.WriteLine(\"ready\"); Console.Out.Flush(); Console.ReadLine(); } }");
                string compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET", "Framework64", "v4.0.30319", "csc.exe");
                var start = HiddenProcess(compiler);
                foreach (string argument in new[] { "/nologo", "/target:exe", "/platform:x64", "/out:" + executable, source }) start.ArgumentList.Add(argument);
                using var compilation = Process.Start(start) ?? throw new InvalidOperationException("Could not start the fixture compiler.");
                Task<string> output = compilation.StandardOutput.ReadToEndAsync(), errors = compilation.StandardError.ReadToEndAsync();
                try { await compilation.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
                catch { if (!compilation.HasExited) compilation.Kill(entireProcessTree: true); throw; }
                Assert.True(compilation.ExitCode == 0, await output + await errors);
                return await StartAsync(executable, directory);
            }
            catch { await RemoveTemporaryDirectoryAsync(directory); throw; }
        }

        private static ProcessStartInfo HiddenProcess(string executable) => new(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };

        private static async Task<OwnedFixture> StartAsync(string executable, string? directory = null)
        {
            var process = Process.Start(HiddenProcess(executable)) ?? throw new InvalidOperationException("Could not start the owned fixture.");
            try
            {
                string? ready = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
                if (string.IsNullOrEmpty(ready)) throw new InvalidOperationException("Fixture did not become ready: " + await process.StandardError.ReadToEndAsync());
                return new(process, directory);
            }
            catch
            {
                if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
                process.Dispose();
                throw;
            }
        }

        public async Task ExitAsync()
        {
            if (process.HasExited) return;
            await process.StandardInput.WriteLineAsync("exit");
            await process.StandardInput.FlushAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        public async ValueTask DisposeAsync()
        {
            try { await ExitAsync(); }
            catch { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } }
            finally
            {
                process.Dispose();
                if (temporaryDirectory is not null) await RemoveTemporaryDirectoryAsync(temporaryDirectory);
            }
        }

        private static async Task RemoveTemporaryDirectoryAsync(string directory)
        {
            string target = Path.GetFullPath(directory);
            string prefix = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "TrainerStudio.NativeTargetTests.");
            if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unexpected fixture cleanup path.");
            for (int attempt = 0; ; attempt++)
            {
                try { if (Directory.Exists(target)) Directory.Delete(target, recursive: true); return; }
                catch (Exception error) when (attempt < 20 && error is IOException or UnauthorizedAccessException)
                { await Task.Delay(50); }
            }
        }
    }
}
