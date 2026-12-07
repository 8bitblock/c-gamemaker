using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using TrainerStudio.MakerHost;
using Xunit;

namespace TrainerStudio.MakerHostTests
{
    public sealed class NetworkMethodsTests : IDisposable
    {
        private readonly string root = Directory.CreateTempSubdirectory("maker-network-test-").FullName;

        [Mirror.Command]
        private void OrderedRemoteAction(int value) => throw new InvalidOperationException("Metadata must never invoke the method.");
        private void SendProbePacket() { }
        private void LocalCatalogProbe() { }
        private bool DetailedRpc(in double gain, ref long count, out bool allowed, string label = "a,b", string? target = null,
            char marker = '\n', bool enabled = false, decimal scale = 1.50m) => throw new InvalidOperationException();
        private void BatchRpc(params int[] values) { }
        private void OptionalRpc([System.Runtime.InteropServices.Optional] object value) { }

        [Fact]
        public async Task ManagedEvidenceManualSearchAndPaginationAreDistinct()
        {
            string path = Copy(typeof(NetworkMethodsTests).Assembly.Location, "Fixture.dll");
            var profile = new GameProfile { ExecutablePath = path };
            await using var runtime = Runtime(profile);
            var discovered = await Page(runtime, profile);
            Assert.Contains(discovered.Methods, r => r.Name == nameof(OrderedRemoteAction) && r.EvidenceKind == "declared" &&
                r.Evidence.Contains(nameof(Mirror.CommandAttribute)) && r.Signature.Contains("Int32") && r.Source.Contains("0x06"));
            Assert.DoesNotContain(discovered.Methods, r => r.Name == nameof(LocalCatalogProbe));
            Assert.Contains(discovered.Methods, r => r.Name == nameof(SendProbePacket) && r.EvidenceKind == "indicator");
            var manual = await Page(runtime, profile, nameof(LocalCatalogProbe));
            Assert.Single(manual.Methods);
            Assert.Equal("metadata", manual.Methods[0].EvidenceKind);
            var named = await Page(runtime, profile, "OrderedRemoteAction", limit: 1);
            Assert.Equal(1, named.Total);
            var next = await Page(runtime, profile, "OrderedRemoteAction", offset: 1, limit: 1);
            Assert.Empty(next.Methods);
            Assert.Equal(1, next.Total);
        }

        [Fact]
        public async Task ManagedArgumentsComeFromTheMetadataAndKeepLegacySignatureText()
        {
            string path = Copy(typeof(NetworkMethodsTests).Assembly.Location, "Fixture.dll");
            var profile = new GameProfile { ExecutablePath = path };
            await using var runtime = Runtime(profile);
            var detail = Assert.Single((await Page(runtime, profile, nameof(DetailedRpc))).Methods);
            Assert.Equal("System.Boolean", detail.ReturnType);
            Assert.Collection(detail.Parameters!,
                p => Assert.Equal(new MethodParameterDetail("gain", "System.Double", "in", null, false), p),
                p => Assert.Equal(new("count", "System.Int64", "ref", null, false), p),
                p => Assert.Equal(new("allowed", "System.Boolean", "out", null, false), p),
                p => Assert.Equal(new("label", "System.String", null, "\"a,b\"", true), p),
                p => Assert.Equal(new("target", "System.String", null, "null", true), p),
                p => Assert.Equal(new("marker", "System.Char", null, "'\\n'", true), p),
                p => Assert.Equal(new("enabled", "System.Boolean", null, "false", true), p),
                p => Assert.Equal(new("scale", "System.Decimal", null, "1.50m", true), p));
            var plainCatalog = await ManagedGameDiscovery.DiscoverAsync(path, options: new() { PlanFieldPaths = false });
            var plain = plainCatalog.Types.SelectMany(t => t.MethodSignatures).Single(m => m.Name == nameof(DetailedRpc));
            Assert.Null(plain.ParameterMetadata);
            Assert.Equal(plain.DisplaySignature(), detail.Signature);

            var batch = Assert.Single((await Page(runtime, profile, nameof(BatchRpc))).Methods);
            Assert.Equal(new("values", "System.Int32[]", "params", null, false), Assert.Single(batch.Parameters!));
            var optional = Assert.Single((await Page(runtime, profile, nameof(OptionalRpc))).Methods);
            Assert.Equal(new("value", "System.Object", null, null, true), Assert.Single(optional.Parameters!));
            var zero = Assert.Single((await Page(runtime, profile, nameof(LocalCatalogProbe))).Methods);
            Assert.Empty(zero.Parameters!);
            Assert.Equal("System.Void", zero.ReturnType);
        }

        [Fact]
        public async Task NativeExecutableAndAdjacentManagedAssemblyAreBothSearchable()
        {
            string exe = Copy(Environment.ProcessPath!, "Game.exe");
            Copy(typeof(NetworkMethodsTests).Assembly.Location, "Plugin.dll");
            var symbols = await NativeBinaryRecovery.ReadSymbolTablesAsync(exe);
            var named = symbols.Imports.First(x => !x.Name.StartsWith('#'));
            var profile = new GameProfile { ExecutablePath = exe };
            await using var runtime = Runtime(profile);
            var import = (await Page(runtime, profile, named.Name)).Methods.First(m => m.System == "PE import" && m.Name == named.Name);
            Assert.Null(import.Parameters);
            Assert.Null(import.ReturnType);
            Assert.Equal("reference", (await Bind(runtime, profile, import)).Kind);
            Assert.Contains((await Page(runtime, profile, nameof(OrderedRemoteAction))).Methods, m => m.EvidenceKind == "declared");
        }

        [Fact]
        public async Task Il2CppSavedIndexIsVerifiedAndDoesNotUpgradeNameMatchesToDeclarations()
        {
            string exe = Copy(Environment.ProcessPath!, "Game.exe");
            Copy(Environment.ProcessPath!, "GameAssembly.dll");
            string index = Path.Combine(root, "members.json");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new[]
            {
                new HelperMemberIndexEntry("Game.Network", "SendRpc", "SendRpc(int id)", false, "", "Game.dll", 0x06000001, "Method"),
                new HelperMemberIndexEntry("Game.Physics", "Step", "Step()", true, "", "Game.dll", 0x06000002, "Method"),
                new HelperMemberIndexEntry("Game.Network", "LocalValue", "int", true, "", "Game.dll", 0x04000001, "Field")
            }, JsonDefaults.Options);
            File.WriteAllBytes(index, bytes);
            var profile = new GameProfile { ExecutablePath = exe, Files = [new ProjectFile
            {
                RelativePath = "helpers/" + new string('1', 64) + "/members.json", StoredPath = index,
                Size = bytes.Length, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)), BuilderOnly = true, IncludeInNextBuild = false
            }] };
            await using var runtime = Runtime(profile);
            var page = await Page(runtime, profile);
            Assert.Equal("IL2CPP helper index", page.Provider);
            var send = Assert.Single(page.Methods);
            Assert.Equal("indicator", send.EvidenceKind);
            Assert.Equal(new("id", "int", null, null, false), Assert.Single(send.Parameters!));
            Assert.Null(send.ReturnType);
            Assert.Empty(Assert.Single((await Page(runtime, profile, "Step")).Methods).Parameters!);
            Assert.DoesNotContain((await Page(runtime, profile, "network")).Methods, row => row.Name == "Step");
            File.AppendAllText(index, " ");
            var invalid = await Page(runtime, profile, refresh: true);
            Assert.Equal("Unavailable", invalid.Provider);
            Assert.Empty(invalid.Methods);
        }

        [Fact]
        public async Task UnqualifiedHustleDoesNotReceiveTheStockCatalog()
        {
            var profile = new GameProfile { ExecutablePath = Copy(Environment.ProcessPath!, "YourOnlyMoveIsHUSTLE.exe") };
            await using var runtime = Runtime(profile);
            var page = await Page(runtime, profile, "send_action");
            Assert.Empty(page.Methods);
            Assert.Equal("Unavailable", page.Provider);
            Assert.Contains("23959498", page.Message);
        }

        [Fact]
        public async Task BindingUsesTheExactProjectOverloadAndCompilesAgainstItsRegisteredDll()
        {
            var (profile, runtime, row, artifact, _) = await BindingFixture();
            await using (runtime)
            {
                string directive = $"#r \"trainer-helper:{artifact}\"";
                var result = await Bind(runtime, profile, row, "// " + directive);
                Assert.True(result.Kind == "helper", result.Message);
                Assert.Equal("game.Commands.GeneratedSend", result.AccessPath);
                Assert.Equal("new global::TrainerStudio.MakerHostTests.BindingFixtureGame(Api).Commands.GeneratedSend", result.CallTarget);
                Assert.Equal("TrainerStudio.MakerHostTests.BindingFixtureGame", result.GameType);
                Assert.Equal(directive, result.Reference);
                Assert.Equal("int", result.ReturnType);
                Assert.True(result.Overloaded);
                Assert.Equal(new("amount", "int", null, null, false), Assert.Single(result.Parameters!));
                var pinned = await Bind(runtime, profile, row, directive);
                Assert.Equal("helper", pinned.Kind);
                Assert.Null(pinned.Reference);
                Assert.Equal("reference", (await Bind(runtime, profile, row, $"#r \"trainer-helper:{new string('a', 64)}\"")).Kind);
                Assert.Equal("reference", (await Bind(runtime, profile, row, directive + $"\n#r \"trainer-helper:{new string('b', 64)}\"")).Kind);
                Assert.Equal("stale", (await Bind(runtime, profile, row with { Source = "Another.dll · 0x06000001" })).Kind);
            }
        }

        [Fact]
        public async Task UnrootedProxyMethodsFindSingletonsAndRequireAChoiceForSeparateInstances()
        {
            var (profile, runtime, row, _, match) = await BindingFixture();
            await using (runtime)
            {
                var index = profile.Files.Single(f => f.RelativePath.EndsWith("members.json"));
                var single = match with { AccessPath = null, ReceiverType = typeof(BindingFixtureAccount).FullName,
                    HelperName = "send_account_update", HelperSignature = "int BindingFixtureAccount.send_account_update(int revision)" };
                SetIndex(index, [single]);
                var found = await Bind(runtime, profile, row);
                Assert.True(found.Kind == "helper", found.Message);
                Assert.Equal("game.Types.Network.Session.Account.send_account_update", found.AccessPath);
                Assert.Equal(new("revision", "int", null, null, false), Assert.Single(found.Parameters!));
                var multiplayer = single with { ReceiverType = typeof(BindingFixturePeer).FullName,
                    HelperSignature = "int BindingFixturePeer.send_account_update(int revision)" };
                SetIndex(index, [multiplayer]);
                var ambiguous = await Bind(runtime, profile, row);
                Assert.Equal("receiver", ambiguous.Kind);
                Assert.Equal(["game.Types.Network.Session.Local", "game.Types.Network.Session.Remote"], ambiguous.ReceiverChoices);
                var chosen = await Bind(runtime, profile, row, receiver: ambiguous.ReceiverChoices![1]);
                Assert.True(chosen.Kind == "helper", chosen.Message);
                Assert.EndsWith(".Session.Remote.send_account_update", chosen.CallTarget);
                Assert.Equal("receiver", (await Bind(runtime, profile, row, receiver: "game.Types.Network.Session.Missing")).Kind);
            }
        }

        [Fact]
        public async Task ExistingScriptReceiverMustBeInitializedInScopeAtTheInsertionPoint()
        {
            var (profile, runtime, row, _, match) = await BindingFixture();
            await using (runtime)
            {
                var index = profile.Files.Single(f => f.RelativePath.EndsWith("members.json"));
                SetIndex(index, [match with { AccessPath = null, ReceiverType = typeof(BindingFixtureUnrootedAccount).FullName,
                    HelperName = "send_account_update", HelperSignature = "int BindingFixtureUnrootedAccount.send_account_update(int revision)" }]);
                const string prelude = "using TrainerStudio.MakerHostTests;\n";
                string script = prelude + "{\nvar chosen = new BindingFixtureGame(Api).FindAccount(7);\n\n}\n";
                int position = script.IndexOf("\n\n", StringComparison.Ordinal) + 1;
                var found = await Bind(runtime, profile, row, script, position: position);
                Assert.True(found.Kind == "helper", found.Message);
                Assert.Equal("chosen.send_account_update", found.CallTarget);
                Assert.Equal("reference", (await Bind(runtime, profile, row, script, position: script.Length)).Kind);
                Assert.Equal("reference", (await Bind(runtime, profile, row, script, position: prelude.Length)).Kind);
                const string empty = "BindingFixtureUnrootedAccount chosen = null!;\n";
                Assert.Equal("reference", (await Bind(runtime, profile, row, prelude + empty, position: prelude.Length + empty.Length)).Kind);
                string topLevel = prelude + "var chosen = new BindingFixtureGame(Api).FindAccount(7);\n";
                Assert.Equal("chosen.send_account_update", (await Bind(runtime, profile, row, topLevel, position: topLevel.Length)).CallTarget);
                string pin = "#r \"trainer-helper:" + profile.Files.Single(f => f.RelativePath.EndsWith(".dll")).Sha256.ToLowerInvariant() + "\"\n";
                var pinned = await Bind(runtime, profile, row, pin + topLevel, position: pin.Length + topLevel.Length);
                Assert.Equal("chosen.send_account_update", pinned.CallTarget);
                Assert.Null(pinned.Reference);
            }
        }

        [Fact]
        public async Task AmbiguousStaleUnavailableOrUncompilableBindingsBecomeReferences()
        {
            var (profile, runtime, row, _, match) = await BindingFixture();
            await using (runtime)
            {
                var index = profile.Files.Single(f => f.RelativePath.EndsWith("members.json"));
                SetIndex(index, [match, match]);
                Assert.Contains("multiple matches", (await Bind(runtime, profile, row)).Message);
                SetIndex(index, [match with { MetadataToken = match.MetadataToken + 1 }]);
                Assert.Contains("no matching", (await Bind(runtime, profile, row)).Message);
                SetIndex(index, [match with { Available = false, Reason = "No runtime binding" }]);
                Assert.Equal("No runtime binding", (await Bind(runtime, profile, row)).Message);
                SetIndex(index, [match with { AccessPath = "game.Missing.GeneratedSend" }]);
                Assert.Contains("does not compile", (await Bind(runtime, profile, row)).Message);
                SetIndex(index, [match with { HelperSignature = "int game.Commands.GeneratedSend(short amount)" }]);
                Assert.Contains("parameter types", (await Bind(runtime, profile, row)).Message);
                SetIndex(index, [match with { AccessPath = "game.Commands.OptionalSend", HelperSignature = "int game.Commands.OptionalSend()" }]);
                Assert.Contains("parameter types", (await Bind(runtime, profile, row)).Message);
                SetIndex(index, [match with { AccessPath = "game.Commands.OptionalSend", HelperSignature = "int game.Commands.OptionalSend(int amount = 999)" }]);
                var optional = await Bind(runtime, profile, row);
                Assert.True(optional.Kind == "helper", optional.Message);
                Assert.False(optional.Overloaded);
                Assert.Equal(new("amount", "int", null, "41", true), Assert.Single(optional.Parameters!));
                SetIndex(index, [match with { HelperSignature = "string game.Commands.GeneratedSend(int amount)" }]);
                Assert.Contains("return type", (await Bind(runtime, profile, row)).Message);
                SetIndex(index, [match with { AccessPath = null, ReceiverType = "UnrootedReceiver" }]);
                Assert.Contains("rooted", (await Bind(runtime, profile, row)).Message);
                SetIndex(index, [match with { AccessPath = "((BindingFixtureCommands)game.Commands).GeneratedSend",
                    HelperSignature = "int ((BindingFixtureCommands)game.Commands).GeneratedSend(int amount)" }]);
                var cast = await Bind(runtime, profile, row);
                Assert.True(cast.Kind == "helper", cast.Message);
                Assert.Equal("((global::TrainerStudio.MakerHostTests.BindingFixtureCommands)new global::TrainerStudio.MakerHostTests.BindingFixtureGame(Api).Commands).GeneratedSend", cast.CallTarget);
                File.AppendAllText(index.StoredPath, " ");
                Assert.Contains("index changed", (await Bind(runtime, profile, row)).Message);
            }
        }

        private async Task<(GameProfile, MakerRuntime, NetworkMethodRow, string, HelperMemberIndexEntry)> BindingFixture()
        {
            string game = Copy(typeof(NetworkMethodsTests).Assembly.Location, "Fixture.dll");
            var profile = new GameProfile { ExecutablePath = game };
            var runtime = Runtime(profile);
            var row = Assert.Single((await Page(runtime, profile, nameof(OrderedRemoteAction))).Methods);
            string artifact = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(game))).ToLowerInvariant();
            string folder = "helpers/" + artifact + "/";
            var dll = Asset(game, folder + "Fixture.dll", selected: true);
            string example = Path.Combine(root, "Example.csx");
            File.WriteAllText(example, "using TrainerStudio.MakerHostTests;\nvar game = new BindingFixtureGame(Api);");
            var starter = Asset(example, folder + "Example.csx");
            string file = Path.Combine(root, "members.json");
            File.WriteAllText(file, "[]");
            var index = Asset(file, folder + "members.json");
            var source = row.Source.Split(" · ");
            int token = Convert.ToInt32(source[1], 16);
            var match = new HelperMemberIndexEntry(row.Owner, row.Name, row.Signature, true, "", source[0], token, "Method",
                "int game.Commands.GeneratedSend(int amount)", "GeneratedSend", "game.Commands.GeneratedSend", HelperType: typeof(BindingFixtureCommands).FullName);
            // A name-only search would also find the string overload. Both are present on the real helper proxy.
            SetIndex(index, [match, match with { Signature = "System.Void OrderedRemoteAction(System.String value)", MetadataToken = token + 1,
                HelperSignature = "string game.Commands.GeneratedSend(string value)" }]);
            profile.Files = [dll, starter, index];
            return (profile, runtime, row, artifact, match);
        }

        private static ProjectFile Asset(string path, string relative, bool selected = false) => new()
        {
            StoredPath = path, RelativePath = relative, IncludeInNextBuild = selected, BuilderOnly = !selected,
            Size = new FileInfo(path).Length, Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))
        };

        private static void SetIndex(ProjectFile file, HelperMemberIndexEntry[] members)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(members, JsonDefaults.Options);
            File.WriteAllBytes(file.StoredPath, bytes);
            file.Size = bytes.Length;
            file.Sha256 = Convert.ToHexString(SHA256.HashData(bytes));
        }

        private static async Task<NetworkMethodBinding> Bind(MakerRuntime runtime, GameProfile profile, NetworkMethodRow row, string code = "", string? receiver = null, int? position = null)
        {
            var request = new MakerNetworkBindingRequest(profile.Id, row.System, row.Owner, row.Name, row.Signature, row.Source, code, ReceiverPath: receiver, Position: position);
            return Assert.IsType<NetworkMethodBinding>(await runtime.DispatchAsync(new(1, "maker.discovery.networkBinding",
                JsonSerializer.SerializeToElement(request, JsonDefaults.Options))));
        }

        private static MakerRuntime Runtime(GameProfile profile)
        {
            var runtime = new MakerRuntime((_, _) => Task.CompletedTask);
            typeof(MakerRuntime).GetField("library", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(runtime, new ProfileDocument { Profiles = [profile] });
            return runtime;
        }

        private static async Task<NetworkMethodPage> Page(MakerRuntime runtime, GameProfile profile, string query = "", int offset = 0, int limit = 50, bool refresh = false)
        {
            var request = new MakerNetworkMethodsRequest(profile.Id, query, offset, limit, refresh);
            return Assert.IsType<NetworkMethodPage>(await runtime.DispatchAsync(new(1, "maker.discovery.networkMethods",
                JsonSerializer.SerializeToElement(request, JsonDefaults.Options))));
        }

        private string Copy(string path, string name)
        {
            string copy = Path.Combine(root, name);
            File.Copy(path, copy);
            return copy;
        }
        public void Dispose() => Directory.Delete(root, recursive: true);
    }

    public sealed class BindingFixtureGame(object api)
    {
        public BindingFixtureCommands Commands => throw new InvalidOperationException(api.ToString());
        public BindingFixtureTypes Types => throw new InvalidOperationException();
        public BindingFixtureTypes Statics => Types;
        public BindingFixtureUnrootedAccount FindAccount(int id) => throw new InvalidOperationException();
    }
    public sealed class BindingFixtureTypes { public BindingFixtureWorld Network => throw new InvalidOperationException(); }
    public sealed class BindingFixtureWorld { public BindingFixtureSession Session => throw new InvalidOperationException(); }
    public sealed class BindingFixtureSession
    {
        public BindingFixtureAccount Account => throw new InvalidOperationException();
        public BindingFixturePeer Local => throw new InvalidOperationException();
        public BindingFixturePeer Remote => throw new InvalidOperationException();
    }
    public sealed class BindingFixtureAccount { public int send_account_update(int revision) => throw new InvalidOperationException(); }
    public sealed class BindingFixturePeer { public int send_account_update(int revision) => throw new InvalidOperationException(); }
    public sealed class BindingFixtureUnrootedAccount { public int send_account_update(int revision) => throw new InvalidOperationException(); }
    public class BindingFixtureBaseCommands
    {
        public string GeneratedSend(string value) => throw new InvalidOperationException();
    }
    public sealed class BindingFixtureCommands : BindingFixtureBaseCommands
    {
        public int GeneratedSend(int amount) => throw new InvalidOperationException();
        public int OptionalSend(int amount = 41) => throw new InvalidOperationException();
    }
}

namespace Mirror
{
    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class CommandAttribute : Attribute;
}
