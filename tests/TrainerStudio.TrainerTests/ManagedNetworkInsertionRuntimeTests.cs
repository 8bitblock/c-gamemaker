using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using TrainerStudio.MakerHost;
using TrainerStudio.Scripting;
using TrainerStudio.TrainerWorker;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed partial class MonoRuntimeAttachTests
{
    // Exercise the complete selected-call path on our own player. The borrowed Mono runtime is read-only.
    [UnityMonoRuntimeFact]
    public async Task Fresh_network_selection_generates_and_calls_the_instance_overload_in_the_owned_player()
    {
        var (process, game, exe, _, cache, components) = await StartHostAsync();
        try
        {
            string data = Path.Combine(root, "authoring");
            var store = new ProfileStore(data);
            var library = await store.LoadAsync();
            var profile = new GameProfile { DisplayName = "Fixture Network", ExecutablePath = exe, WorkingDirectory = game, ExpectedSha256 = Hash(File.ReadAllBytes(exe)) };
            library.Profiles.Add(profile);
            await store.SaveAsync(library);
            await using var maker = new MakerRuntime((_, _) => Task.CompletedTask);
            typeof(MakerRuntime).GetField("store", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(maker, store);
            async Task<T> Rpc<T>(string method, object request) => Assert.IsType<T>(await maker.DispatchAsync(
                new(1, method, JsonSerializer.SerializeToElement(request, JsonDefaults.Options))));
            var page = await Rpc<NetworkMethodPage>("maker.discovery.networkMethods", new MakerNetworkMethodsRequest(profile.Id, "send_account_update"));
            var method = Assert.Single(page.Methods, m => m.Parameters is [{ Type: "System.Int32" }]);
            Assert.Empty(profile.Files);
            var binding = await Rpc<NetworkMethodBinding>("maker.discovery.networkBinding",
                new MakerNetworkBindingRequest(profile.Id, method.System, method.Owner, method.Name, method.Signature, method.Source, Position: 0));
            Assert.True(binding.Kind == "helper", binding.Message);
            Assert.Contains(".Session.Current.", binding.CallTarget);
            Assert.True(binding.Overloaded);

            var prepared = (await store.LoadAsync()).Profiles.Single(p => p.Id == profile.Id);
            var catalogFile = prepared.Files.Single(f => f.RelativePath.StartsWith("helpers/" + binding.ArtifactId + "/", StringComparison.OrdinalIgnoreCase) &&
                f.RelativePath.EndsWith(".runtime.json", StringComparison.OrdinalIgnoreCase));
            ProjectFileStore.Verify(catalogFile);
            var catalog = JsonSerializer.Deserialize<RuntimeBindingCatalog>(await File.ReadAllTextAsync(catalogFile.StoredPath), JsonDefaults.Options)!;
            HelperRuntimeValidation.Validate(catalog);
            Assert.Equal(HelperRuntimeKind.UnityMono, catalog.Runtime);
            long started = process.StartTime.ToUniversalTime().Ticks;
            var attachment = await MonoRuntimeAttach.PrepareAsync(catalog, exe, process.Id, started, components, cache);
            bool OwnedLoader(string path) => Path.GetFileName(path).Equals(MonoRuntimeAttach.LoaderName, StringComparison.OrdinalIgnoreCase) &&
                path.StartsWith(cache + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            await Task.Run(() => AttachedRuntimeInjection.Inject(process.Id, started, exe, attachment.LoaderPath, attachment.ConfigPath,
                attachment.LogPath, OwnedLoader, "Mono runtime", TimeSpan.FromSeconds(120)));
            var ready = Stopwatch.StartNew();
            while (!await HelperRuntimeClient.IsAvailableAsync(process.Id, started, 150))
            {
                Assert.True(ready.Elapsed < TimeSpan.FromSeconds(10), "The fixture runtime channel did not open.");
                await Task.Delay(50);
            }

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            Guid lease = Guid.NewGuid();
            var api = new NetworkProbeApi(process.Id, started, lease, catalog.BindingId, deadline.Token);
            var context = ProjectFileStore.CreateContext(prepared, selectedOnly: true, strict: true);
            var options = ScriptAssetResolvers.Apply(ScriptOptions.Default.AddReferences(typeof(ITrainerScriptApi).Assembly), context);
            using var loader = ScriptAssetResolvers.CreateLoader(context);
            // Keep the long-lived test host from mapping the temporary fixture DLL into its process on Windows.
            var sdk = ProjectFileStore.Find(context, HelperArtifactStore.ReferencePrefix + binding.ArtifactId)!;
            loader!.RegisterDependency(Assembly.Load(File.ReadAllBytes(sdk.StoredPath)));
            string script = binding.Reference + "\n" + binding.CallTarget + "((int)812);";
            await CSharpScript.Create(script, options, typeof(NetworkProbeGlobals), loader).RunAsync(new NetworkProbeGlobals(api), cancellationToken: deadline.Token);
            Assert.Equal(1, api.Invocations);
            var account = new RuntimeTarget { Path = new[] { "Session", "Current" }.Select(n => new RuntimePathStep
                { MemberId = catalog.Members.Single(m => m.Kind == RuntimeMemberKind.Field && m.Name == n).Id }).ToList() };
            var value = api.RuntimeMember(new RuntimeMemberRequest { BindingId = catalog.BindingId, Operation = RuntimeMemberOperation.ReadField,
                Target = account, MemberId = catalog.Members.Single(m => m.DeclaringType == "Fixture.Account" && m.Name == "Revision").Id });
            Assert.Equal("812", value.Value!.Text);
            output.WriteLine($"{binding.CallTarget} ran once on the stand-in's game thread. Fixture.Account.Revision = {value.Value.Text}.");
        }
        finally { StopHost(process); }
    }
}

public sealed class NetworkProbeGlobals(ITrainerScriptApi api)
{
    public ITrainerScriptApi Api { get; } = api;
}

internal sealed class NetworkProbeApi(int pid, long started, Guid lease, string bindingId, CancellationToken token) : ITrainerScriptApi
{
    public CancellationToken Cancellation => token;
    public int Invocations { get; private set; }
    public RuntimeMemberResult RuntimeMember(RuntimeMemberRequest request)
    {
        Assert.Equal(bindingId, request.BindingId);
        if (request.Operation == RuntimeMemberOperation.InvokeMethod) Invocations++;
        var result = HelperRuntimeClient.ExecuteAsync(pid, started, lease, request, token).GetAwaiter().GetResult();
        Assert.True(result.Success, result.Message);
        return result;
    }
    public ulong Resolve(AddressRecipe recipe) => throw new NotSupportedException();
    public T Read<T>(ulong address) where T : struct => throw new NotSupportedException();
    public void Write<T>(ulong address, T value) where T : struct => throw new NotSupportedException();
    public void Log(object? value) => throw new NotSupportedException();
    public void ReportState(string key, string label, string value, string? subject = null) => throw new NotSupportedException();
    public Task Delay(int milliseconds) => throw new NotSupportedException();
}
