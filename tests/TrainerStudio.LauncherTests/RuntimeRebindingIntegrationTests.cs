using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.LauncherTests;

public sealed partial class PublicationAndLauncherTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedRuntimeBindingBlocksOnlyItsControlBeforeScriptExecution(bool executableChanged)
    {
        await using var target = await Target.StartAsync();
        var profile = await target.ProfileAsync();
        // A complete manifest whose required member no longer exists. Using the
        // owned fixture's native host ensures failure before runtime injection.
        var member = new RuntimeMemberDescriptor { Module = Path.GetFileName(target.Entry.ExecutablePath),
            DeclaringType = "Removed.Player", Name = "Health", Kind = RuntimeMemberKind.Field,
            IsStatic = true, ValueType = "System.Int32", MetadataToken = 0x04000001 };
        member.Id = HelperRuntimeValidation.MemberId(member);
        using var executable = File.OpenRead(target.Entry.ExecutablePath);
        var catalog = new RuntimeBindingCatalog { Runtime = HelperRuntimeKind.UnityMono,
            Modules = [new() { RelativePath = member.Module, Sha256 = Convert.ToHexString(SHA256.HashData(executable)) }], Members = [member] };
        catalog.BindingId = HelperRuntimeValidation.BindingId(catalog);
        Directory.CreateDirectory(root);
        string catalogPath = Path.Combine(root, "fixture.runtime.json");
        await File.WriteAllTextAsync(catalogPath, JsonSerializer.Serialize(catalog, JsonDefaults.Options));
        profile.Files = [await ProjectFileStore.ImportAsync(catalogPath, root, profile.Id)];
        var blocked = new TrainerControl { Name = "Removed member", Kind = ControlKind.Script,
            Script = $"Write<int>({target.ValueAddress}UL, 777);" };
        blocked.RuntimeRebinding = RuntimeRebindingCompatibility.Create(blocked,
            [new() { BindingId = catalog.BindingId, MemberIds = [member.Id] }], ProjectFileStore.CreateContext(profile, selectedOnly: true, strict: true));
        var field = HeaderField(target);
        var watch = new TrainerControl { Name = "Independent signature", Kind = ControlKind.Watch, Recipe = field.Recipe, IntervalMs = 30 };
        watch.UpdateCompatibility = TrainerCompatibility.Create(watch, [field]);
        profile.Controls = [blocked, watch];
        if (executableChanged) profile.ExpectedSha256 = new string('0', 64);
        await new PublishedTrainerStore(root).PublishAsync(profile);
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        var opened = await host.InvokeAsync<LauncherTrainer>("launcher.open", new LauncherIdRequest(profile.Id));
        Assert.Contains(blocked.Id, opened.CompatibleControlIds!);
        var attached = await host.InvokeAsync<LauncherStatus>("launcher.attach", new LauncherAttachRequest(profile.Id,
            target.Entry.ProcessId, target.Entry.StartTimeUtcTicks.ToString(CultureInfo.InvariantCulture)));
        var binding = Assert.Single(attached.Bindings);
        Assert.Equal(blocked.Id, binding.ControlId);
        Assert.False(binding.Success);
        Assert.NotEmpty(binding.Message);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<object>("launcher.activate", new LauncherActivateRequest(profile.Id, blocked.Id)));
        Assert.Contains("No action was run", error.Message);
        Assert.Equal("100", await target.CommandAsync("read"));
        Assert.Null((await host.InvokeAsync<LauncherStatus>("launcher.status")).ScriptRun);
        Assert.True((await host.InvokeAsync<ControlState>("launcher.activate", new LauncherActivateRequest(profile.Id, watch.Id))).Enabled);
        await host.InvokeAsync<OperationResult>("launcher.detach");
        Assert.Empty((await host.InvokeAsync<LauncherStatus>("launcher.status")).Bindings);
    }
}
