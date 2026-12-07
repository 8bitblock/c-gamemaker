using System.Diagnostics;
using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.LauncherTests;

public sealed class HustleSessionLaunchTests
{
    [Fact]
    public async Task RestartRequiresTheConfirmedProcessAndWaitsForItsReplacementCommandPipe()
    {
        string root = Directory.CreateTempSubdirectory("TrainerStudio-HustleSession-").FullName;
        string game = Path.Combine(root, "YourOnlyMoveIsHUSTLE.exe"), launcher = Path.Combine(root, "YomiSession.exe");
        Process? original = null, replacement = null;
        try
        {
            // The two private fixtures use a hidden, off-screen form and a real Windows command pipe.
            // Only paths under this test's unique temporary directory are ever started or closed.
            CompileFixture(game);
            File.Copy(game, launcher);
            var profile = new GameProfile { ExecutablePath = game, ExpectedSha256 = await BuildFingerprint.ComputeAsync(game),
                LaunchExecutablePath = "project-file:YomiSession.exe", Files = [await ProjectFileStore.ImportAsync(launcher, root, Guid.NewGuid())] };
            Assert.Null(HustleSessionLaunch.Read(new GameProfile { ExecutablePath = game }));
            Assert.Equal("stopped", HustleSessionLaunch.Read(profile)?.State);
            original = Process.Start(new ProcessStartInfo(game) { UseShellExecute = false })!;
            for (int i = 0; i < 100 && original.MainWindowHandle == IntPtr.Zero; i++) { await Task.Delay(40); original.Refresh(); }
            Assert.NotEqual(IntPtr.Zero, original.MainWindowHandle);
            var stock = HustleSessionLaunch.Read(profile)!;
            Assert.Equal("unmanaged", stock.State);
            Assert.Equal(original.Id, stock.ProcessId);
            var target = new ProcessEntry(original.Id, "HUSTLE fixture", game, original.StartTime.ToUniversalTime().Ticks, "x64");
            Assert.Throws<InvalidOperationException>(() => HustleSessionLaunch.RequireReady(profile, target));
            await Assert.ThrowsAsync<InvalidOperationException>(() => HustleSessionLaunch.StartAsync(profile, new()));
            await Assert.ThrowsAsync<InvalidOperationException>(() => HustleSessionLaunch.StartAsync(profile, new(ProcessId: original.Id, StartTimeUtcTicks: "1", CloseExisting: true)));
            Assert.False(original.HasExited);

            var ready = await HustleSessionLaunch.StartAsync(profile, new(ProcessId: stock.ProcessId, StartTimeUtcTicks: stock.StartTimeUtcTicks, CloseExisting: true));
            Assert.True(original.HasExited);
            Assert.Equal("ready", ready.State);
            replacement = Process.GetProcessById(ready.ProcessId!.Value);
            Assert.Equal(game, replacement.MainModule!.FileName, StringComparer.OrdinalIgnoreCase);
            HustleSessionLaunch.RequireReady(profile, target with { ProcessId = replacement.Id, StartTimeUtcTicks = replacement.StartTime.ToUniversalTime().Ticks });
            Assert.Equal(ready, await HustleSessionLaunch.StartAsync(profile, new()));
            Assert.Throws<InvalidOperationException>(() => HustleSessionLaunch.RequireReady(profile, target));
            using var owner = Process.GetProcessesByName("YomiSession").Single(p => p.MainModule?.FileName == profile.Files.Single().StoredPath);
            replacement.Kill();
            await replacement.WaitForExitAsync();
            await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var afterExit = HustleSessionLaunch.Read(profile);
            for (int i = 0; i < 150 && afterExit?.State != "stopped"; i++)
            {
                await Task.Delay(40);
                afterExit = HustleSessionLaunch.Read(profile);
            }
            Assert.Equal("stopped", afterExit?.State);

            await File.WriteAllTextAsync(game + ".fail", "");
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => HustleSessionLaunch.StartAsync(profile, new()));
            Assert.Contains("fixture startup failed", error.Message);
        }
        finally
        {
            foreach (string name in new[] { "YomiSession", "YourOnlyMoveIsHUSTLE" })
                foreach (var process in Process.GetProcessesByName(name))
                    using (process)
                    {
                        try
                        {
                            if (process.MainModule?.FileName is { } file && file.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                            { process.Kill(); await process.WaitForExitAsync(); }
                        }
                        catch (InvalidOperationException) { }
                    }
            replacement?.Dispose();
            original?.Dispose();
            for (int attempt = 0; ; attempt++)
            {
                try { Directory.Delete(root, true); break; }
                catch (Exception ex) when (attempt < 10 && ex is (IOException or UnauthorizedAccessException)) { await Task.Delay(100); }
            }
        }
    }

    private static void CompileFixture(string exe)
    {
        const string source = """
            using System;
            using System.Diagnostics;
            using System.IO;
            using System.IO.Pipes;
            using System.Windows.Forms;
            using System.Drawing;
            class Fixture {
                class FixtureWindow : Form {
                    protected override bool ShowWithoutActivation { get { return true; } }
                    protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= 0x08000080; return p; } }
                }
                [STAThread] static int Main(string[] args) {
                    if (args.Length == 0) {
                        var form = new FixtureWindow { Text = "Trainer Studio fixture", StartPosition = FormStartPosition.Manual,
                            Location = new Point(-32000, -32000), Size = new Size(10, 10), Opacity = 0 };
                        Application.Run(form);
                        return 0;
                    }
                    if (File.Exists(args[0] + ".fail")) { Console.Error.WriteLine("fixture startup failed"); return 2; }
                    using (var game = Process.Start(new ProcessStartInfo(args[0]) { UseShellExecute = false }))
                    using (var pipe = new NamedPipeServerStream("TrainerStudio.Yomi." + game.Id + "." + game.StartTime.ToUniversalTime().Ticks,
                            PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous)) {
                        pipe.BeginWaitForConnection(null, null);
                        game.WaitForExit();
                    }
                    return 0;
                }
            }
            """;
        string framework = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET", "Framework64", "v4.0.30319");
        var references = new[] { "mscorlib.dll", "System.dll", "System.Core.dll", "System.Drawing.dll", "System.Windows.Forms.dll" }
            .Select(file => MetadataReference.CreateFromFile(Path.Combine(framework, file)));
        var compilation = CSharpCompilation.Create("HustleSessionFixture", [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.WindowsApplication));
        using var stream = File.Create(exe);
        var result = compilation.Emit(stream);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
    }
}
