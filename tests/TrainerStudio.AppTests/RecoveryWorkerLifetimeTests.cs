using System.Diagnostics;
using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class RecoveryWorkerLifetimeTests
{
    [Fact]
    public async Task CancellingAnActiveParserTerminatesItsProcessAndAllowsANewRequest()
    {
        using var fixture = new HangingWorker();
        using var cancellation = new CancellationTokenSource();
        Task<Il2CppRecoveryResponse> run = Il2CppRecovery.RunWorkerAsync(fixture.Request, cancellation.Token, fixture.Executable, TimeSpan.FromSeconds(20));
        try
        {
            int pid = await fixture.WaitForStartedAsync(run);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            AssertExited(pid);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Il2CppRecovery.RunWorkerAsync(new(fixture.Marker + "missing", fixture.Marker + "missing", "6000.3.23f1")));
        }
        finally { cancellation.Cancel(); try { await run; } catch { } }
    }

    [Fact]
    public async Task DeadlineKillsAStartedParserWithoutRetryingIt()
    {
        using var fixture = new HangingWorker();
        Task<Il2CppRecoveryResponse> run = Il2CppRecovery.RunWorkerAsync(fixture.Request, executablePath: fixture.Executable, deadline: TimeSpan.FromSeconds(3));
        int pid = await fixture.WaitForStartedAsync(run);
        await Assert.ThrowsAsync<TimeoutException>(() => run);
        AssertExited(pid);
        Assert.Single(File.ReadAllLines(fixture.Marker));
    }

    private static void AssertExited(int id)
    {
        try { using var process = Process.GetProcessById(id); Assert.True(process.HasExited, "Offline recovery left its parser running."); }
        catch (ArgumentException) { }
    }

    private sealed class HangingWorker : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "TrainerStudio-RecoveryLifetime-" + Guid.NewGuid().ToString("N"));
        public string Marker => Path.Combine(Root, "started.txt");
        public string Executable => Path.Combine(Root, "TrainerStudio.MemoryFixture.exe");
        public Il2CppRecoveryRequest Request => new(Marker, Marker, "6000.3.23f1");
        public HangingWorker()
        {
            Directory.CreateDirectory(Root);
            string appHost = TestTarget.FindBuilt("tests", "TrainerStudio.MemoryFixture", ".exe");
            File.Copy(appHost, Executable);
            File.Copy(Path.ChangeExtension(appHost, ".runtimeconfig.json"), Path.ChangeExtension(Executable, ".runtimeconfig.json"));
            const string source = """
                using System;
                using System.IO;
                using System.Text.Json;
                using System.Threading;
                class Program {
                    static void Main() {
                        using var request = JsonDocument.Parse(Console.ReadLine());
                        File.AppendAllText(request.RootElement.GetProperty("binaryPath").GetString(), Environment.ProcessId + "\n");
                        Thread.Sleep(Timeout.Infinite);
                    }
                }
                """;
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path));
            var compilation = CSharpCompilation.Create("TrainerStudio.MemoryFixture", [CSharpSyntaxTree.ParseText(source)], references,
                new CSharpCompilationOptions(OutputKind.ConsoleApplication));
            var emitted = compilation.Emit(Path.ChangeExtension(Executable, ".dll"));
            Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        }
        public async Task<int> WaitForStartedAsync(Task run)
        {
            var wait = Stopwatch.StartNew();
            while (wait.Elapsed < TimeSpan.FromSeconds(10))
            {
                if (File.Exists(Marker))
                {
                    using var stream = new FileStream(Marker, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var reader = new StreamReader(stream);
                    string value = reader.ReadToEnd();
                    if (value.EndsWith('\n') && int.TryParse(value.Trim(), out int pid)) return pid;
                }
                if (run.IsCompleted) await run;
                await Task.Delay(20);
            }
            throw new TimeoutException("The disposable fixture parser did not start.");
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
