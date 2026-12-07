using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;
using Xunit.Abstractions;

namespace TrainerStudio.AppTests;

/// <summary>Opt-in live qualification. Enter a local tutorial after the owned game starts.</summary>
public sealed class BarotraumaHelperRuntimeLiveTests(ITestOutputHelper output)
{
    [BarotraumaRuntimeFact]
    public async Task LocalTutorialSupportsActualFieldsCollectionsMethodsAndRestoredWrites()
    {
        string executable = Path.GetFullPath(Environment.GetEnvironmentVariable("TRAINER_STUDIO_TEST_BAROTRAUMA_RUNTIME")!);
        Assert.Equal("Barotrauma.exe", Path.GetFileName(executable), ignoreCase: true);
        Assert.DoesNotContain(ProcessCatalog.Read(), process => process.ExecutablePath.Equals(executable, StringComparison.OrdinalIgnoreCase));
        string repository = Repository();
        string data = Path.Combine(repository, "artifacts/helper-runtime-validation/barotrauma-live-results", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(data); string? oldDataRoot = Environment.GetEnvironmentVariable("TRAINER_STUDIO_DATA_ROOT");
        Environment.SetEnvironmentVariable("TRAINER_STUDIO_DATA_ROOT", data);
        Process? game = null; bool installed = false; GameProfile? profile = null; var evidence = new List<object>();
        void Record(string text) { output.WriteLine(text); File.AppendAllText(Path.Combine(data, "progress.txt"), DateTimeOffset.UtcNow.ToString("O") + " " + text + Environment.NewLine); }
        try
        {
            string? existing = Environment.GetEnvironmentVariable("TRAINER_STUDIO_TEST_BAROTRAUMA_PROFILE");
            if (!string.IsNullOrWhiteSpace(existing)) profile = JsonSerializer.Deserialize<GameProfile>(await File.ReadAllTextAsync(existing), JsonDefaults.Options)!;
            else
            {
                profile = new() { DisplayName = "Barotrauma live helper qualification", ExecutablePath = executable, ExpectedSha256 = await BuildFingerprint.ComputeAsync(executable) };
                var prepared = await OneClickHelperService.PrepareAsync(profile, data, progress => Record(progress.Message));
                await OneClickHelperService.CommitAsync(prepared, data); profile = prepared.Profile;
                Assert.True(prepared.Compilation.Success);
            }
            Assert.Equal(executable, Path.GetFullPath(profile.ExecutablePath), ignoreCase: true);
            var catalogs = HelperRuntimeCatalogStore.Load(ProjectFileStore.CreateContext(profile));
            var catalog = Assert.Single(catalogs.Values, candidate => candidate.Runtime == HelperRuntimeKind.Barotrauma && candidate.Modules.Any(module =>
                module.RelativePath == "Barotrauma.dll" && HelperRuntimeValidation.IsSupportedBarotraumaAssembly(module.Sha256)));
            HelperRuntimeCatalogStore.VerifyTarget(catalog, executable);
            var setup = await HelperRuntimeSetup.InstallAsync(profile, catalog.BindingId); Assert.True(setup.Installed, setup.Message); installed = true;
            var start = new ProcessStartInfo(executable) { WorkingDirectory = Path.GetDirectoryName(executable)!, UseShellExecute = false };
            HelperRuntimeLaunch.Apply(start, executable);
            game = Process.Start(start) ?? throw new IOException("The qualification game did not start.");
            long started = game.StartTime.ToUniversalTime().Ticks; Guid lease = Guid.NewGuid();
            Record("Started owned Barotrauma PID " + game.Id + ". Enter a local tutorial; no campaign save is needed.");
            async Task<RuntimeMemberResult> Call(RuntimeMemberRequest request, bool requireSuccess = true)
            {
                request.BindingId = catalog.BindingId;
                var result = await HelperRuntimeClient.ExecuteAsync(game.Id, started, lease, request);
                evidence.Add(new { request.Operation, request.MemberId, Result = result });
                if (requireSuccess) Assert.True(result.Success, result.Message); return result;
            }
            RuntimeMemberDescriptor Field(string type, string name) => Assert.Single(catalog.Members, member => member.Module == "Barotrauma.dll" && member.DeclaringType == type && member.Kind == RuntimeMemberKind.Field && member.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            string controlled = Field("Barotrauma.Character", "controlled").Id;
            var getter = Assert.Single(catalog.Members, member => member.Module == "Barotrauma.dll" && member.DeclaringType == "Barotrauma.Character" && member.Name == "get_LogName" && member.Kind == RuntimeMemberKind.Method && member.ParameterTypes.Count == 0);
            RuntimeTarget? player = null; var wait = Stopwatch.StartNew(); Exception? last = null;
            while (wait.Elapsed < TimeSpan.FromMinutes(5))
            {
                Assert.False(game.HasExited, "The qualification game exited before entering a tutorial.");
                try
                {
                    var resolved = await Call(new() { Operation = RuntimeMemberOperation.ResolveObject, Target = new() { Path = [new() { MemberId = controlled }] } });
                    if (resolved.Value is { IsNull: false, Handle.Length: > 0 } value)
                    {
                        var candidate = new RuntimeTarget { Handle = value.Handle };
                        var name = await Call(new() { Operation = RuntimeMemberOperation.InvokeMethod, MemberId = getter.Id, Target = candidate }, requireSuccess: false);
                        if (name.Success) { player = candidate; Record("Local game-screen dispatcher and actual controlled character are ready."); break; }
                    }
                }
                catch (Exception error) { last = error; }
                await Task.Delay(1000);
            }
            Assert.True(player is not null, "Enter a local tutorial within five minutes. Last runtime error: " + last?.Message);
            var characters = await Call(new() { Operation = RuntimeMemberOperation.BrowseCollection, Target = new() { Path = [new() { MemberId = Field("Barotrauma.Character", "characterList").Id }] }, Count = 3 });
            Assert.True(characters.Total > 0); Assert.All(characters.Items, item => Assert.NotEmpty(item.Handle));
            var items = await Call(new() { Operation = RuntimeMemberOperation.BrowseCollection, Target = new() { Path = [new() { MemberId = Field("Barotrauma.Item", "ItemList").Id }] }, Count = 3 });
            Assert.True(items.Total > 0); Assert.All(items.Items, item => Assert.NotEmpty(item.Handle));
            Record($"Browsed {characters.Total} real characters and {items.Total} real items through typed object handles.");
            var volume = Field("Barotrauma.Character", "textChatVolume");
            var original = (await Call(new() { Operation = RuntimeMemberOperation.ReadField, MemberId = volume.Id, Target = player })).Value!;
            float before = original.Get<float>(), changed = before < 0.5f ? 0.75f : 0.25f;
            try
            {
                var written = await Call(new() { Operation = RuntimeMemberOperation.WriteField, MemberId = volume.Id, Target = player, Arguments = [RuntimeValue.From(changed)] });
                Assert.Equal(changed, written.Value!.Get<float>());
                Assert.Equal(changed, (await Call(new() { Operation = RuntimeMemberOperation.ReadField, MemberId = volume.Id, Target = player })).Value!.Get<float>());
            }
            finally
            {
                var restored = await Call(new() { Operation = RuntimeMemberOperation.WriteField, MemberId = volume.Id, Target = player, Arguments = [original] });
                Assert.Equal(before, restored.Value!.Get<float>());
                Record($"Actual controlled-character text-chat volume {before} -> {changed} -> {before}; original value restored without sending chat.");
            }
            // Resolve a reference from a collection separately from the current player path.
            var other = new RuntimeTarget { Handle = characters.Items[0].Handle };
            Assert.False((await Call(new() { Operation = RuntimeMemberOperation.InvokeMethod, MemberId = getter.Id, Target = other })).Value!.IsNull);
            await Call(new() { Operation = RuntimeMemberOperation.ReleaseHandles });
            var expired = await Call(new() { Operation = RuntimeMemberOperation.ReadField, MemberId = volume.Id, Target = player }, requireSuccess: false);
            Assert.False(expired.Success);
            await File.WriteAllTextAsync(Path.Combine(data, "live-evidence.json"), JsonSerializer.Serialize(new { Time = DateTimeOffset.UtcNow, Game = executable, catalog.BindingId, CatalogModules = catalog.Modules,
                Before = before, Written = changed, Restored = before, CharacterCount = characters.Total, ItemCount = items.Total, Calls = evidence }, new JsonSerializerOptions(JsonDefaults.Options) { WriteIndented = true }));
            Record("PASS: actual fields, restored write, nonempty collections, object handles, instance methods and lease invalidation.");
        }
        finally
        {
            if (game is not null)
            {
                if (!game.HasExited) { game.CloseMainWindow(); if (!game.WaitForExit(5000)) game.Kill(entireProcessTree: false); await game.WaitForExitAsync(); }
                game.Dispose();
            }
            if (installed && profile is not null) Record((await HelperRuntimeSetup.RemoveAsync(profile)).Message);
            Environment.SetEnvironmentVariable("TRAINER_STUDIO_DATA_ROOT", oldDataRoot);
        }
    }
    private static string Repository()
    {
        for (string? path = AppContext.BaseDirectory; path is not null; path = Path.GetDirectoryName(path)) if (File.Exists(Path.Combine(path, "TrainerStudio.sln"))) return path;
        throw new DirectoryNotFoundException("The source checkout is required for opt-in live qualification.");
    }
}

public sealed class BarotraumaRuntimeFactAttribute : FactAttribute
{
    public BarotraumaRuntimeFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TRAINER_STUDIO_TEST_BAROTRAUMA_RUNTIME")))
            Skip = "Set TRAINER_STUDIO_TEST_BAROTRAUMA_RUNTIME to the verified Barotrauma.exe and enter a local tutorial for optional runtime qualification.";
    }
}
