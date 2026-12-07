using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace TrainerStudio.LauncherTests;

public sealed partial class PublicationAndLauncherTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.LauncherTests", Guid.NewGuid().ToString("N"));
    private readonly string? previousRoot = Environment.GetEnvironmentVariable("TRAINER_STUDIO_DATA_ROOT");
    public PublicationAndLauncherTests() => Environment.SetEnvironmentVariable("TRAINER_STUDIO_DATA_ROOT", root);

    [Fact]
    public async Task ArchivedProjectsHideDraftCardsButKeepExplicitPublications()
    {
        var profile = Profile(); profile.Archived = true;
        var drafts = new ProfileStore(root); await drafts.SaveAsync(new() { Profiles = [profile] });
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        Assert.Empty((await host.InvokeAsync<LauncherLibrary>("launcher.library")).Trainers);
        var openError = await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<LauncherTrainer>("launcher.open", new LauncherIdRequest(profile.Id)));
        Assert.Contains("archived", openError.Message);
        var launchError = await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<OperationResult>("launcher.launch", new LauncherIdRequest(profile.Id)));
        Assert.Contains("archived", launchError.Message);
        var publications = new PublishedTrainerStore(root); await publications.PublishAsync(profile);
        Assert.True(Assert.Single((await host.InvokeAsync<LauncherLibrary>("launcher.library")).Trainers).Published);
        Assert.True((await host.InvokeAsync<LauncherTrainer>("launcher.open", new LauncherIdRequest(profile.Id))).Published);
        await publications.UnpublishAsync(profile.Id);
        Assert.Empty((await host.InvokeAsync<LauncherLibrary>("launcher.library")).Trainers);
        profile.Archived = false; await drafts.SaveAsync(new() { Profiles = [profile] });
        Assert.False(Assert.Single((await host.InvokeAsync<LauncherLibrary>("launcher.library")).Trainers).Published);
    }

    [Fact]
    public async Task PublicationIsIndependentAndRepublishRetainsPreviousSnapshot()
    {
        var store = new PublishedTrainerStore(); var profile = Profile();
        Directory.CreateDirectory(root);
        string icon = Path.Combine(root, "source.png"); await File.WriteAllBytesAsync(icon, [1, 2, 3, 4]); profile.IconPath = icon;
        var first = await store.PublishAsync(profile);
        Assert.NotSame(profile, first.Profile); Assert.Equal(icon, profile.IconPath);
        Assert.NotEqual(icon, first.Profile.IconPath); Assert.True(File.Exists(first.Profile.IconPath));
        profile.DisplayName = "Edited later"; profile.Controls[0].Value = "22";
        Assert.Equal("Fixture trainer", (await store.LoadAsync(profile.Id)).Profile.DisplayName);
        var second = await store.PublishAsync(profile);
        Assert.Equal("Edited later", (await store.LoadAsync(profile.Id)).Profile.DisplayName);
        string path = Path.Combine(store.PublishedRoot, profile.Id.ToString(), "trainer.json");
        var backup = JsonSerializer.Deserialize<PublishedTrainerSnapshot>(await File.ReadAllTextAsync(path + ".bak"), JsonDefaults.Options)!;
        Assert.Equal(first.PublishedAt, backup.PublishedAt); Assert.True(second.PublishedAt >= first.PublishedAt);
        await store.UnpublishAsync(profile.Id);
        Assert.Empty(await store.ListAsync()); Assert.True(File.Exists(first.Profile.IconPath));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, "trainer.unpublished.*.json"));
    }

    [Fact]
    public async Task OversizedPublicationPreservesLastUsableSnapshotAndItsBackup()
    {
        var store = new PublishedTrainerStore(root);
        var profile = Profile();
        await store.PublishAsync(profile);
        profile.DisplayName = "Current version";
        await store.PublishAsync(profile);
        string directory = Path.Combine(store.PublishedRoot, profile.Id.ToString());
        string path = Path.Combine(directory, "trainer.json");
        byte[] current = await File.ReadAllBytesAsync(path), backup = await File.ReadAllBytesAsync(path + ".bak");
        // Escaped non-ASCII text exceeds the wire limit even though each script fits its character limit.
        string script = "//" + new string('α', 800_000);
        profile.Controls = [new() { Name = "Oversized toggle", Kind = ControlKind.ScriptToggle, Script = script, DisableScript = script }];
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => store.PublishAsync(profile));
        Assert.Contains("8 MB", error.Message);
        Assert.Equal(current, await File.ReadAllBytesAsync(path));
        Assert.Equal(backup, await File.ReadAllBytesAsync(path + ".bak"));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        Assert.Equal("Current version", (await store.LoadAsync(profile.Id)).Profile.DisplayName);
    }

    [Fact]
    public async Task InvalidValuesCannotPublishAndOlderInvalidSnapshotsCanBeCorrected()
    {
        var store = new PublishedTrainerStore(root); var profile = Profile();
        profile.Controls[0].Value = "invalid integer";
        await Assert.ThrowsAsync<InvalidDataException>(() => store.PublishAsync(profile));
        profile.Controls[0].Value = "100";
        var snapshot = await store.PublishAsync(profile);
        snapshot.Profile.Controls[0].Value = "invalid legacy value";
        string path = Path.Combine(store.PublishedRoot, profile.Id.ToString(), "trainer.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(snapshot, JsonDefaults.Options));
        byte[] legacy = await File.ReadAllBytesAsync(path);

        await store.PublishAsync(profile);

        Assert.Equal("100", (await store.LoadAsync(profile.Id)).Profile.Controls[0].Value);
        Assert.Equal(legacy, await File.ReadAllBytesAsync(path + ".bak"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedMakerGamesAppearWithoutExposingOrExecutingDraftControls(bool hasDraftControls)
    {
        await using var target = await Target.StartAsync();
        var profile = await target.ProfileAsync();
        Guid draftControl = profile.Controls[0].Id;
        if (!hasDraftControls) profile.Controls.Clear();
        await new ProfileStore(root).SaveAsync(new() { Profiles = [profile] });
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        var tile = Assert.Single((await host.InvokeAsync<LauncherLibrary>("launcher.library")).Trainers);
        Assert.Equal(profile.Id, tile.Id); Assert.Equal(profile.DisplayName, tile.Name);
        Assert.False(tile.Published); Assert.Null(tile.PublishedAt); Assert.Equal(0, tile.ControlCount);
        Assert.Contains(tile.Running, process => process.ProcessId == target.Entry.ProcessId);
        var opened = await host.InvokeAsync<LauncherTrainer>("launcher.open", new LauncherIdRequest(profile.Id));
        Assert.False(opened.Published); Assert.False(opened.Attached); Assert.Empty(opened.Controls);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<LauncherStatus>("launcher.attach", new LauncherAttachRequest(profile.Id, target.Entry.ProcessId, target.Entry.StartTimeUtcTicks.ToString(CultureInfo.InvariantCulture))));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<ControlState>("launcher.activate", new LauncherActivateRequest(profile.Id, draftControl)));
        Assert.Equal("100", await target.CommandAsync("read"));
    }

    [Fact]
    public async Task PublishedSnapshotOverridesDraftMetadataWithoutDuplicateTiles()
    {
        var profile = Profile(); var publications = new PublishedTrainerStore();
        var published = await publications.PublishAsync(profile);
        profile.DisplayName = "Changed only in Maker";
        profile.Controls.Add(new() { Name = "Unpublished script", Kind = ControlKind.Script });
        await new ProfileStore(root).SaveAsync(new() { Profiles = [profile] });
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        var tile = Assert.Single((await host.InvokeAsync<LauncherLibrary>("launcher.library")).Trainers);
        Assert.True(tile.Published); Assert.Equal(published.Profile.DisplayName, tile.Name); Assert.Equal(1, tile.ControlCount);
        Assert.NotNull(tile.PublishedAt);
        var opened = await host.InvokeAsync<LauncherTrainer>("launcher.open", new LauncherIdRequest(profile.Id));
        Assert.True(opened.Published); Assert.Single(opened.Controls);
    }

    [Fact]
    public async Task UnpublishingKeepsSavedGameVisibleButDetachesAndBlocksTrainerActions()
    {
        await using var target = await Target.StartAsync(); var profile = await target.ProfileAsync();
        await new ProfileStore(root).SaveAsync(new() { Profiles = [profile] });
        var publications = new PublishedTrainerStore(); await publications.PublishAsync(profile);
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        await host.InvokeAsync<LauncherStatus>("launcher.attach", new LauncherAttachRequest(profile.Id, target.Entry.ProcessId, target.Entry.StartTimeUtcTicks.ToString(CultureInfo.InvariantCulture)));
        await host.InvokeAsync<ControlState>("launcher.activate", new LauncherActivateRequest(profile.Id, profile.Controls[0].Id));
        await EventuallyAsync(async () => await target.CommandAsync("read") == "999");
        await publications.UnpublishAsync(profile.Id);
        var tile = Assert.Single((await host.InvokeAsync<LauncherLibrary>("launcher.library")).Trainers);
        Assert.Equal(profile.Id, tile.Id); Assert.False(tile.Published); Assert.Equal(0, tile.ControlCount);
        Assert.Null((await host.InvokeAsync<LauncherStatus>("launcher.status")).TrainerId);
        var opened = await host.InvokeAsync<LauncherTrainer>("launcher.open", new LauncherIdRequest(profile.Id));
        Assert.False(opened.Published); Assert.Empty(opened.Controls);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<LauncherStatus>("launcher.attach", new LauncherAttachRequest(profile.Id)));
        await target.CommandAsync("set 40"); await Task.Delay(100); Assert.Equal("40", await target.CommandAsync("read"));
    }

    [Theory]
    [InlineData("{ broken json")]
    [InlineData("{\"schemaVersion\":999,\"profiles\":[]}")]
    public async Task DamagedMakerLibraryDoesNotHidePublishedTrainersOrOverwriteOriginal(string damaged)
    {
        var profile = Profile(); await new PublishedTrainerStore().PublishAsync(profile);
        string path = Path.Combine(root, "profiles.json"); await File.WriteAllTextAsync(path, damaged);
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        var library = await host.InvokeAsync<LauncherLibrary>("launcher.library");
        Assert.True(Assert.Single(library.Trainers).Published);
        Assert.Contains(library.Warnings, warning => warning.Contains("Maker games"));
        Assert.Equal(damaged, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task UnpublishedLaunchResolvesSavedSettingsBeforeValidatingExecutable()
    {
        var profile = Profile(); profile.Controls.Clear();
        profile.LaunchExecutablePath = Path.Combine(root, "missing-saved-launcher.exe");
        await new ProfileStore(root).SaveAsync(new() { Profiles = [profile] });
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<OperationResult>("launcher.launch", new LauncherIdRequest(profile.Id)));
        Assert.Contains("saved launcher executable", error.Message);
        Assert.Contains("missing-saved-launcher.exe", error.Message);
    }

    [Fact]
    public async Task CorruptOrFuturePublicationIsPreservedOnEveryOperation()
    {
        var store = new PublishedTrainerStore(); var profile = Profile();
        await store.PublishAsync(profile);
        string path = Path.Combine(store.PublishedRoot, profile.Id.ToString(), "trainer.json");
        const string future = "{\"schemaVersion\":999,\"future\":\"preserve me\"}";
        await File.WriteAllTextAsync(path, future);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(profile.Id));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.PublishAsync(profile));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.UnpublishAsync(profile.Id));
        Assert.Empty(await store.ListAsync()); Assert.Single(store.Warnings);
        Assert.Equal(future, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task SessionAddressesAreRejectedButExplicitScriptControlsCanPublish()
    {
        var store = new PublishedTrainerStore(); var profile = Profile();
        profile.Controls[0].Recipe = new() { Kind = AddressKind.Absolute, Address = 1234, SessionId = Guid.NewGuid() };
        await Assert.ThrowsAsync<InvalidDataException>(() => store.PublishAsync(profile));
        profile.Controls[0].Kind = ControlKind.Script; profile.Controls[0].Script = "Log(\"Only run explicitly\");";
        var saved = await store.PublishAsync(profile);
        Assert.Null(saved.Profile.Controls[0].Recipe.SessionId);
        Assert.NotNull(profile.Controls[0].Recipe.SessionId);
        profile.Controls.Clear(); await Assert.ThrowsAsync<InvalidDataException>(() => store.PublishAsync(profile));
    }

    [Fact]
    public async Task TargetLeasePreventsTwoIndependentCoordinatorsAndReleasesOnDetach()
    {
        await using var target = await Target.StartAsync();
        await using var maker = new SessionCoordinator(); await using var launcher = new SessionCoordinator();
        await maker.AttachMemoryAsync(target.Entry);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => launcher.AttachMemoryAsync(target.Entry));
        Assert.Contains("already attached", exception.Message);
        await maker.DetachAsync(); await launcher.AttachMemoryAsync(target.Entry);
        Assert.True(launcher.MemoryState!.Attached);
    }

    [Fact]
    public async Task MemoryWorkersAlsoEnforceLeaseUntilTheirEffectsStop()
    {
        await using var target = await Target.StartAsync();
        await using var first = new RpcClient(FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        await using var second = new RpcClient(FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        await first.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(target.Entry.ProcessId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(target.Entry.ProcessId)));
        await first.InvokeAsync<OperationResult>("memory.detach");
        Assert.True((await second.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(target.Entry.ProcessId))).Attached);
    }

    [Fact]
    public async Task PublishedScriptIsExplicitAndUnpublishStopsTheSessionOnStatus()
    {
        await using var target = await Target.StartAsync(); var profile = await target.ProfileAsync();
        var script = new TrainerControl { Kind = ControlKind.Script, Name = "Explicit script", Script = "Log(\"published script ran\"); await Delay(200);" };
        profile.Controls.Add(script);
        var store = new PublishedTrainerStore(); await store.PublishAsync(profile);
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        var logged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.EventReceived += (name, data) => { if (name == "script.log" && data.Deserialize<ScriptLog>(JsonDefaults.Options)!.Message == "published script ran") logged.TrySetResult(); };
        await host.InvokeAsync<LauncherStatus>("launcher.attach", new LauncherAttachRequest(profile.Id, target.Entry.ProcessId, target.Entry.StartTimeUtcTicks.ToString(CultureInfo.InvariantCulture)));
        Assert.False(logged.Task.IsCompleted);
        var started = await host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(profile.Id, script.Id));
        Assert.True(started.Success); await logged.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await host.InvokeAsync<ScriptStatus>("launcher.stopScript");
        await store.UnpublishAsync(profile.Id);
        var status = await host.InvokeAsync<LauncherStatus>("launcher.status");
        Assert.Null(status.TrainerId); Assert.Null(status.Memory);
    }

    [Fact]
    public async Task HostUsesPublishedControlsAndFreezesOnlyAfterExplicitActivation()
    {
        await using var target = await Target.StartAsync();
        var profile = await target.ProfileAsync(); var store = new PublishedTrainerStore();
        await store.PublishAsync(profile);
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        var library = await host.InvokeAsync<LauncherLibrary>("launcher.library");
        var tile = Assert.Single(library.Trainers);
        Assert.Contains(tile.Running, p => p.ProcessId == target.Entry.ProcessId && p.StartTimeUtcTicks == target.Entry.StartTimeUtcTicks.ToString(CultureInfo.InvariantCulture));
        Assert.Equal("100", await target.CommandAsync("read"));
        var opened = await host.InvokeAsync<LauncherTrainer>("launcher.open", new LauncherIdRequest(profile.Id));
        Assert.True(opened.BuildMatches); Assert.False(opened.Attached);
        await host.InvokeAsync<LauncherStatus>("launcher.attach", new LauncherAttachRequest(profile.Id, target.Entry.ProcessId, target.Entry.StartTimeUtcTicks.ToString(CultureInfo.InvariantCulture)));
        Assert.Equal("100", await target.CommandAsync("read"));
        // A maker cannot write concurrently with the launcher's cross-process lease.
        await using var maker = new SessionCoordinator();
        await Assert.ThrowsAsync<InvalidOperationException>(() => maker.AttachMemoryAsync(target.Entry));
        await host.InvokeAsync<ControlState>("launcher.activate", new LauncherActivateRequest(profile.Id, profile.Controls[0].Id));
        await EventuallyAsync(async () => await target.CommandAsync("read") == "999");
        await host.InvokeAsync<ControlState>("launcher.activate", new LauncherActivateRequest(profile.Id, profile.Controls[0].Id));
        await target.CommandAsync("set 44"); await Task.Delay(100); Assert.Equal("44", await target.CommandAsync("read"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<object>("launcher.activate", new LauncherActivateRequest(profile.Id, Guid.NewGuid())));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<object>("launcher.activate", new LauncherActivateRequest(profile.Id, profile.Controls[1].Id, "1001")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<object>("launcher.activate", new LauncherActivateRequest(profile.Id, profile.Controls[1].Id, "12")));
        await host.InvokeAsync<ControlState>("launcher.activate", new LauncherActivateRequest(profile.Id, profile.Controls[1].Id, "25"));
        Assert.Equal("25", await target.CommandAsync("read"));
        await host.InvokeAsync<OperationResult>("launcher.detach");
        await maker.AttachMemoryAsync(target.Entry); Assert.True(maker.MemoryState!.Attached);
    }

    [Fact]
    public async Task HostRejectsAmbiguousInstancesStaleTicksAndChangedBuild()
    {
        await using var first = await Target.StartAsync(); await using var second = await Target.StartAsync();
        var profile = await first.ProfileAsync(); var store = new PublishedTrainerStore(); await store.PublishAsync(profile);
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<LauncherStatus>("launcher.attach", new LauncherAttachRequest(profile.Id)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<LauncherStatus>("launcher.attach", new LauncherAttachRequest(profile.Id, first.Entry.ProcessId, "1")));
        profile.ExpectedSha256 = new string('0', 64); await store.PublishAsync(profile);
        var opened = await host.InvokeAsync<LauncherTrainer>("launcher.open", new LauncherIdRequest(profile.Id)); Assert.False(opened.BuildMatches);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<LauncherStatus>("launcher.attach", new LauncherAttachRequest(profile.Id, first.Entry.ProcessId, first.Entry.StartTimeUtcTicks.ToString(CultureInfo.InvariantCulture))));
        Assert.Equal("100", await first.CommandAsync("read"));
    }

    [Fact]
    public async Task RepublishInvalidatesAnAttachedRevisionAndStopsItsEffects()
    {
        await using var target = await Target.StartAsync(); var profile = await target.ProfileAsync();
        var store = new PublishedTrainerStore(); await store.PublishAsync(profile);
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        await host.InvokeAsync<LauncherStatus>("launcher.attach", new LauncherAttachRequest(profile.Id, target.Entry.ProcessId, target.Entry.StartTimeUtcTicks.ToString(CultureInfo.InvariantCulture)));
        await host.InvokeAsync<ControlState>("launcher.activate", new LauncherActivateRequest(profile.Id, profile.Controls[0].Id));
        await EventuallyAsync(async () => await target.CommandAsync("read") == "999");
        profile.Controls[0].Value = "888"; await store.PublishAsync(profile);
        var opened = await host.InvokeAsync<LauncherTrainer>("launcher.open", new LauncherIdRequest(profile.Id)); Assert.False(opened.Attached);
        await target.CommandAsync("set 40"); await Task.Delay(100); Assert.Equal("40", await target.CommandAsync("read"));
    }

    private GameProfile Profile() => new() { DisplayName = "Fixture trainer", ExecutablePath = Path.Combine(root, "fixture.exe"), ExpectedSha256 = new string('A', 64), Controls = [new() { Name = "Value", Recipe = new() { Kind = AddressKind.ModuleOffset, Module = "fixture.exe", Offset = 128 } }] };
    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        var watch = Stopwatch.StartNew(); do { if (await condition()) return; await Task.Delay(40); } while (watch.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Fail("Expected state was not observed within ten seconds.");
    }
    internal static string FindBuilt(string category, string project, string extension)
    {
        if (category == "src" && Environment.GetEnvironmentVariable("TRAINER_STUDIO_TEST_PACKAGE") is { Length: > 0 } package)
        {
            string packageRoot = Path.GetFullPath(package);
            string relative = project switch
            {
                "TrainerStudio.LauncherHost" => project + extension,
                "TrainerStudio.TrainerWorker" => Path.Combine("workers", "memory", project + extension),
                "TrainerStudio.ScriptWorker" => Path.Combine("workers", "script", project + extension),
                _ => throw new InvalidOperationException($"No package test mapping exists for {project}.")
            };
            string packaged = Path.Combine(packageRoot, relative);
            if (!File.Exists(packaged)) throw new FileNotFoundException("The selected package is incomplete; package tests do not fall back to source builds.", packaged);
            return packaged;
        }
        string configuration = AppContext.BaseDirectory.Contains(Path.DirectorySeparatorChar + "Release" + Path.DirectorySeparatorChar) ? "Release" : "Debug";
        for (DirectoryInfo? root = new(AppContext.BaseDirectory); root is not null; root = root.Parent)
        {
            string path = Path.Combine(root.FullName, category, project, "bin", configuration, "net10.0-windows", project + extension);
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException($"Build {project} first.");
    }
    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TRAINER_STUDIO_DATA_ROOT", previousRoot);
        string parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.LauncherTests")) + Path.DirectorySeparatorChar;
        if (Path.GetFullPath(root).StartsWith(parent, StringComparison.OrdinalIgnoreCase) && Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}

internal sealed class Target(Process process, ulong address) : IAsyncDisposable
{
    public ulong ValueAddress => address;
    public ProcessEntry Entry => new(process.Id, process.ProcessName, process.MainModule!.FileName, process.StartTime.ToUniversalTime().Ticks, "x64");
    public static async Task<Target> StartAsync()
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(PublicationAndLauncherTests.FindBuilt("tests", "TrainerStudio.MemoryFixture", ".dll"));
        var process = Process.Start(start)!;
        string line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)) ?? throw new IOException("Fixture failed to start.");
        using var document = JsonDocument.Parse(line); return new(process, document.RootElement.GetProperty("valueAddress").GetUInt64());
    }
    public async Task<GameProfile> ProfileAsync()
    {
        var recipe = new AddressRecipe { Kind = AddressKind.ModuleOffset, Module = Path.GetFileName(Entry.ExecutablePath), Offset = checked((long)address - (long)process.MainModule!.BaseAddress) };
        return new() { DisplayName = "Fixture trainer", ExecutablePath = Entry.ExecutablePath, ExpectedSha256 = await BuildFingerprint.ComputeAsync(Entry.ExecutablePath), Controls =
        [
            new() { Name = "Freeze fixture", Kind = ControlKind.Toggle, Value = "999", IntervalMs = 30, Recipe = recipe },
            new() { Name = "Set fixture", Kind = ControlKind.Slider, Value = "10", Minimum = 0, Maximum = 1000, Step = 5, Recipe = recipe with { } }
        ] };
    }
    public async Task<string> CommandAsync(string command)
    {
        await process.StandardInput.WriteLineAsync(command); await process.StandardInput.FlushAsync();
        return await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) ?? throw new IOException("Fixture exited.");
    }
    public async Task ExitAsync()
    {
        if (process.HasExited) return;
        await process.StandardInput.WriteLineAsync("exit"); await process.StandardInput.FlushAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }
    public async ValueTask DisposeAsync()
    {
        try { if (!process.HasExited) { await process.StandardInput.WriteLineAsync("exit"); await process.StandardInput.FlushAsync(); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } }
        catch { if (!process.HasExited) process.Kill(); }
        process.Dispose();
    }
}
