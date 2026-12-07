using System.IO;
using System.Text.Json;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class RuntimeRebindingAuthorizationTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.RebindingAuthorization", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Updated_helper_requests_remap_tokens_only_after_live_signature_validation()
    {
        var fixture = await CreateAsync();
        var auth = new HelperRuntimeRunAuthorization(fixture.Executable, null, fixture.Assets, fixture.Manifest, fixture.CurrentHash);
        var current = await auth.ResolveAsync(fixture.Source.BindingId);
        Assert.NotEqual(fixture.Source.BindingId, current.BindingId);
        Assert.Single(current.Members);
        Assert.Equal(typeof(Target).GetField(nameof(Target.Score))!.MetadataToken, current.Members[0].MetadataToken);
        Assert.True(auth.RequiresRuntimeValidation(current.BindingId));
        Assert.Throws<InvalidOperationException>(() => auth.TranslateRequest(fixture.Request));
        Assert.Throws<InvalidOperationException>(() => auth.MarkRuntimeUsed(current.BindingId));

        auth.MarkRuntimeValidated(current.BindingId);
        var translated = auth.TranslateRequest(fixture.Request);
        Assert.Equal(current.BindingId, translated.BindingId);
        Assert.Equal(current.Members[0].Id, translated.MemberId);
        Assert.NotEqual(fixture.Request.MemberId, translated.MemberId);
        Assert.Equal(fixture.Source.BindingId, fixture.Request.BindingId);
        auth.MarkRuntimeUsed(current.BindingId);
        Assert.Equal(current.BindingId, auth.RuntimeBinding);

        var undeclared = new RuntimeMemberRequest { BindingId = fixture.Source.BindingId,
            Operation = RuntimeMemberOperation.ReadField, MemberId = fixture.Source.Members[1].Id };
        Assert.Throws<InvalidOperationException>(() => auth.TranslateRequest(undeclared));
        Assert.Same(current, Assert.Single(await auth.PrepareAsync()));
    }

    [Fact]
    public async Task Missing_dependency_and_changed_attachment_identity_never_authorize_a_request()
    {
        var fixture = await CreateAsync();
        var wrongTarget = new HelperRuntimeRunAuthorization(fixture.Executable, null, fixture.Assets,
            fixture.Manifest, new string('B', 64));
        await Assert.ThrowsAsync<InvalidOperationException>(() => wrongTarget.ResolveAsync(fixture.Source.BindingId));
        Assert.Null(wrongTarget.VerifiedBinding);
        Assert.Throws<InvalidOperationException>(() => wrongTarget.TranslateRequest(fixture.Request));

        var stale = new HelperRuntimeRunAuthorization(fixture.Executable, null, fixture.Assets);
        await Assert.ThrowsAsync<InvalidOperationException>(() => stale.ResolveAsync(fixture.Source.BindingId));
        Assert.Null(stale.VerifiedBinding);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Terraria_controls_share_the_helper_catalog_on_its_exact_build_and_refresh_after_an_update(bool exactBuild)
    {
        // Terraria's provider loads catalogs once at start; on the generated build every control must
        // use the helper's one catalog rather than its own refreshed subset.
        var fixture = await CreateAsync(HelperRuntimeKind.ClrFramework, "Terraria.exe", exactBuild);
        var auth = new HelperRuntimeRunAuthorization(fixture.Executable, null, fixture.Assets, fixture.Manifest, fixture.CurrentHash);
        var current = await auth.ResolveAsync(fixture.Source.BindingId);
        if (exactBuild)
        {
            Assert.Equal(fixture.Source.BindingId, current.BindingId);
            Assert.False(auth.RequiresRuntimeValidation(current.BindingId));
            Assert.Equal(fixture.Request.MemberId, auth.TranslateRequest(fixture.Request).MemberId);
        }
        else
        {
            Assert.NotEqual(fixture.Source.BindingId, current.BindingId);
            Assert.Contains(current.Members, member => member.Name == nameof(Target.Score));
            Assert.True(auth.RequiresRuntimeValidation(current.BindingId));
        }
    }

    private async Task<Fixture> CreateAsync(HelperRuntimeKind runtime = HelperRuntimeKind.UnityMono, string module = "Game.exe", bool exactBuild = false)
    {
        Directory.CreateDirectory(root);
        string executable = Path.Combine(root, module);
        File.Copy(typeof(Target).Assembly.Location, executable);
        string hash = await BuildFingerprint.ComputeAsync(executable);
        var source = new RuntimeBindingCatalog { Runtime = runtime,
            Modules = [new() { RelativePath = module, Sha256 = exactBuild ? hash : new string('A', 64) }] };
        foreach (string name in new[] { nameof(Target.Score), nameof(Target.Unused) })
        {
            var field = typeof(Target).GetField(name)!;
            var descriptor = new RuntimeMemberDescriptor { Module = module, DeclaringType = typeof(Target).FullName!, Name = name,
                Kind = RuntimeMemberKind.Field, IsStatic = true, ValueType = "System.Int32", MetadataToken = field.MetadataToken + (exactBuild ? 0 : 10) };
            descriptor.Id = HelperRuntimeValidation.MemberId(descriptor); source.Members.Add(descriptor);
        }
        source.BindingId = HelperRuntimeValidation.BindingId(source);
        string path = Path.Combine(root, "fixture.runtime.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(source, JsonDefaults.Options));
        var profile = new GameProfile { ExecutablePath = executable };
        profile.Files = [await ProjectFileStore.ImportAsync(path, root, profile.Id)];
        var assets = ProjectFileStore.CreateContext(profile);
        var control = new TrainerControl { Kind = ControlKind.Script, Script = "Log(\"fixture\");" };
        var manifest = RuntimeRebindingCompatibility.Create(control,
            [new RuntimeBindingDependency { BindingId = source.BindingId, MemberIds = [source.Members[0].Id] }], assets);
        return new(executable, hash, source, assets, manifest, new RuntimeMemberRequest
        { BindingId = source.BindingId, Operation = RuntimeMemberOperation.ReadField, MemberId = source.Members[0].Id });
    }

    public static class Target { public static int Score = 3; public static int Unused = 4; }
    private sealed record Fixture(string Executable, string CurrentHash, RuntimeBindingCatalog Source,
        ScriptAssetContext Assets, RuntimeRebindingManifest Manifest, RuntimeMemberRequest Request);

    public void Dispose()
    {
        string expected = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.RebindingAuthorization"));
        string actual = Path.GetFullPath(root);
        if (Path.GetDirectoryName(actual) == expected && Directory.Exists(actual)) Directory.Delete(actual, true);
    }
}
