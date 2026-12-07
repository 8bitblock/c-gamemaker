using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TrainerStudio.Core;

/// <summary>Exercises the shipped broker only against a newly spawned, owned, headless range probe.</summary>
internal static class BrokerIntegration
{
    internal static async Task RunAsync(string probePath, string stagedGame, string workerPath, string resultsPath)
    {
        probePath = Path.GetFullPath(probePath); stagedGame = Path.GetFullPath(stagedGame);
        workerPath = Path.GetFullPath(workerPath); resultsPath = Path.GetFullPath(resultsPath);
        foreach (string file in new[] { probePath, stagedGame, workerPath })
            if (!File.Exists(file)) throw new FileNotFoundException("Required integration input is missing.", file);
        Directory.CreateDirectory(resultsPath);
        var transcript = new List<string>();
        var events = new ConcurrentQueue<ScriptObservation>();
        var logs = new ConcurrentQueue<ScriptLog>();
        var errors = new ConcurrentQueue<string>();
        var results = new List<object>();
        var start = new ProcessStartInfo(probePath)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(probePath)!
        };
        start.ArgumentList.Add("--serve"); start.ArgumentList.Add(stagedGame);
        using var probe = Process.Start(start) ?? throw new IOException("Could not start the owned range probe.");
        Task<string> probeErrors = probe.StandardError.ReadToEndAsync();
        RpcClient? worker = null;
        bool attached = false;
        bool success = false;
        try
        {
            string ready;
            using (var readyDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            {
                while (true)
                {
                    ready = await probe.StandardOutput.ReadLineAsync(readyDeadline.Token) ?? throw new IOException("Probe exited before READY: " + await probeErrors);
                    transcript.Add(ready);
                    if (ready.StartsWith("READY\t", StringComparison.Ordinal)) break;
                    if (transcript.Count > 100) throw new IOException("Probe did not produce a bounded readiness response.");
                }
            }
            string[] identity = ready.Split('\t');
            Require(identity.Length == 4, "Invalid probe identity response.");
            int pid = int.Parse(identity[1]); long started = long.Parse(identity[2]);
            string reportedPath = Encoding.UTF8.GetString(Convert.FromBase64String(identity[3]));
            Require(pid == probe.Id && !probe.HasExited && probe.StartTime.ToUniversalTime().Ticks == started &&
                Path.GetFullPath(reportedPath).Equals(probePath, StringComparison.OrdinalIgnoreCase), "READY did not identify the exact process owned by this test.");
            Console.WriteLine($"Owned headless probe: PID {pid}, started {started}");
            // The worker inherits a test-only data root, including its process lease files.
            string? previousRoot = Environment.GetEnvironmentVariable("TRAINER_STUDIO_DATA_ROOT");
            try
            {
                Environment.SetEnvironmentVariable("TRAINER_STUDIO_DATA_ROOT", Path.Combine(resultsPath, "worker-data"));
                worker = new RpcClient(workerPath, killEntireProcessTree: true);
            }
            finally { Environment.SetEnvironmentVariable("TRAINER_STUDIO_DATA_ROOT", previousRoot); }
            worker.DiagnosticReceived += errors.Enqueue;
            worker.EventReceived += (name, payload) =>
            {
                if (name == "script.observation") events.Enqueue(payload.Deserialize<ScriptObservation>(JsonDefaults.Options)!);
                if (name == "script.log") logs.Enqueue(payload.Deserialize<ScriptLog>(JsonDefaults.Options)!);
            };
            Require(!(await worker.InvokeAsync<MemoryStatus>("memory.status").WaitAsync(TimeSpan.FromSeconds(15))).Attached,
                "New worker unexpectedly already has a process attached.");
            // This is the only attach request in this test; the PID comes directly from Process.Start above.
            var memory = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(pid, started)).WaitAsync(TimeSpan.FromSeconds(15));
            attached = true;
            Require(memory.Attached && memory.CanWrite && memory.ProcessId == probe.Id &&
                Path.GetFullPath(memory.ExecutablePath).Equals(probePath, StringComparison.OrdinalIgnoreCase),
                "Broker attachment does not match the owned probe.");
            Require(memory.Architecture.Contains("86", StringComparison.OrdinalIgnoreCase), "Probe attachment is not x86.");
            results.Add(new { Check = "Owned probe attached", memory.ProcessId, memory.Architecture, memory.ExecutablePath, memory.SessionId });

            string helperPath = typeof(TerrariaPlayerRange).Assembly.Location;
            string helperHash = Hash(helperPath);
            var assets = new ScriptAssetContext([new ProjectFile
            {
                RelativePath = "helpers/" + helperHash.ToLowerInvariant() + "/Terraria.Range.Client.dll",
                StoredPath = helperPath, Sha256 = helperHash, Size = new FileInfo(helperPath).Length
            }], Strict: true);
            string reference = "#r \"trainer-helper:" + helperHash.ToLowerInvariant() + "\"\n";
            string Script(int? value) => reference + "Cancellation.ThrowIfCancellationRequested();\nvar range = new TerrariaPlayerRange(Api);\n" +
                (value.HasValue ? "range.ExtraTiles = " + value.Value + ";\n" : "") +
                "Log($\"Extra player reach: {range.ExtraTiles} tiles\");\nReportState(\"terraria.playerRange\", \"Extra player reach\", range.ExtraTiles.ToString());\n";
            string inspect = Script(null), on = Script(15), off = Script(0);
            foreach (var script in new[] { ("Inspect", inspect), ("On", on), ("Off", off) })
            {
                var compiled = await worker.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(script.Item2, assets)).WaitAsync(TimeSpan.FromSeconds(30));
                Require(compiled.Success, script.Item1 + " failed to compile: " + string.Join("; ", compiled.Diagnostics.Select(item => item.Message)));
                results.Add(new { Check = script.Item1 + " compiled", compiled.Success, compiled.Diagnostics });
            }
            await ExpectRange("Default Off", [5, 17, 16, 25, 0]);
            await RunScript("Inspect initialized static field", inspect, "completed", "0");
            await RunScript("On uses the actual checked helper", on, "completed", "15");
            await ExpectRange("On expands actual game method", [-10, 2, 31, 40, 15]);
            await ExpectRange("On persists after script completion", [-10, 2, 31, 40, 15]);
            await RunScript("Off uses the actual checked helper", off, "completed", "0");
            await ExpectRange("Off restores actual game method", [5, 17, 16, 25, 0]);
            await worker.InvokeAsync<OperationResult>("session.pauseWrites", new PauseWritesRequest(true));
            await RunScript("Paused write is refused by the broker", on, "failed", null);
            await ExpectRange("Refused write leaves the actual range unchanged", [5, 17, 16, 25, 0]);
            await worker.InvokeAsync<OperationResult>("session.pauseWrites", new PauseWritesRequest(false));
            await worker.InvokeAsync<OperationResult>("memory.detach").WaitAsync(TimeSpan.FromSeconds(15));
            attached = false;
            success = true;
            Console.WriteLine("PASS actual shipped broker, x86 managed resolver, hash-reference helper, and real game range method.");

            async Task RunScript(string label, string code, string expectedState, string? expectedValue)
            {
                Guid runId = Guid.NewGuid();
                var run = await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(code, 20, runId, Assets: assets)).WaitAsync(TimeSpan.FromSeconds(30));
                Require(run.Success, "Script did not start: " + run.Message);
                var deadline = Stopwatch.StartNew(); ScriptStatus status;
                do
                {
                    await Task.Delay(40);
                    status = await worker.InvokeAsync<ScriptStatus>("script.status").WaitAsync(TimeSpan.FromSeconds(5));
                    if (deadline.Elapsed > TimeSpan.FromSeconds(25)) throw new TimeoutException("Script did not reach a terminal state.");
                } while (status.RunId != runId || status.Running);
                Require(status.State == expectedState, label + ": " + status.State + ": " + status.Error);
                if (expectedValue is not null)
                    Require(events.Any(item => item.RunId == runId && item.Key == "terraria.playerRange" && item.Value == expectedValue),
                        label + " did not report the expected readback.");
                else Require(status.Error?.Contains("paused", StringComparison.OrdinalIgnoreCase) == true, "Write refusal was not the broker pause guard: " + status.Error);
                results.Add(new { Check = label, State = status.State, status.Error, RunId = runId, ExpectedValue = expectedValue });
                Console.WriteLine("PASS " + label);
            }
            async Task ExpectRange(string label, int[] expected)
            {
                Require(!probe.HasExited && probe.Id == pid && probe.StartTime.ToUniversalTime().Ticks == started, "Owned probe identity changed.");
                await probe.StandardInput.WriteLineAsync("RANGE"); await probe.StandardInput.FlushAsync();
                string response = await probe.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) ?? throw new IOException("Probe returned no range.");
                transcript.Add(response);
                string[] parts = response.Split('\t');
                Require(parts.Length == 6 && parts[0] == "RANGE", "Invalid range response: " + response);
                int[] actual = parts.Skip(1).Select(int.Parse).ToArray();
                Require(actual.SequenceEqual(expected), label + ": unexpected range " + string.Join(",", actual));
                results.Add(new { Check = label, Actual = actual });
                Console.WriteLine("PASS " + label + ": " + string.Join(",", actual));
            }
        }
        finally
        {
            if (worker is not null)
            {
                if (attached) try { await worker.InvokeAsync<OperationResult>("memory.detach").WaitAsync(TimeSpan.FromSeconds(15)); } catch (Exception error) { errors.Enqueue(error.Message); }
                await worker.DisposeAsync();
            }
            if (!probe.HasExited)
            {
                try
                {
                    await probe.StandardInput.WriteLineAsync("EXIT"); await probe.StandardInput.FlushAsync();
                    await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch { if (!probe.HasExited) probe.Kill(entireProcessTree: true); }
            }
            await File.WriteAllLinesAsync(Path.Combine(resultsPath, "probe-transcript.txt"), transcript);
            string stderr = await probeErrors;
            await File.WriteAllTextAsync(Path.Combine(resultsPath, "probe-stderr.txt"), stderr);
            await File.WriteAllTextAsync(Path.Combine(resultsPath, "broker-results.json"), JsonSerializer.Serialize(new
            {
                Success = success, ProbeExecutable = probePath, ProbeProcessId = probe.Id, StagedGame = stagedGame,
                Worker = workerPath, Checks = results, Observations = events.ToArray(), Logs = logs.ToArray(), WorkerErrors = errors.ToArray(),
                Isolation = "Only the newly spawned headless RuntimeCheck process was attached. Existing Terraria processes were not accessed."
            }, new JsonSerializerOptions(JsonDefaults.Options) { WriteIndented = true }));
        }
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static string Hash(string path) { using var file = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(file)); }
}
