using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Microsoft.CodeAnalysis.Scripting.Hosting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ApexNativeHelperTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "TrainerStudio.ApexTests." + Guid.NewGuid().ToString("N"));
    public ApexNativeHelperTests() => Directory.CreateDirectory(directory);
    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Fact]
    public void ReadsTheRelocatedLocalPlayerWithTheCharacterBaseAndHudSignedness()
    {
        var api = new MemoryApi();
        var client = new ApexNativeClient(api);
        var player = client.ReadPlayer();

        Assert.Equal((short)75, player.Health);
        Assert.Equal((short)100, player.MaxHealth);
        Assert.Equal(0.75f, player.HealthRatio);
        Assert.Equal((12.5f, 23.75f, 7.25f), (player.Visibility, player.PlayerNoise, player.BackgroundNoise));
        Assert.Equal((100.25f, -9.5f, 200.75f), (player.PositionX, player.PositionY, player.PositionZ));
        // An earlier base-subobject mapping would read these poison values instead of +0x220/+0x1B8.
        Assert.Equal((short)666, api.Read<short>(MemoryApi.Character + 0x218));
        Assert.Equal((short)777, api.Read<short>(MemoryApi.Character + 0x1B0));
        api.Put(MemoryApi.Character + 0x220, (short)-1);
        player = client.ReadPlayer();
        Assert.Equal((short)-1, player.Health);
        Assert.Equal(0f, player.HealthRatio); // HUD MOVSX AX, followed by max(0, current / maximum).
        Assert.Equal(0, api.Writes);
        Assert.All(api.Requests, request => Assert.Equal(new(ApexNativeBuild.Module, ApexNativeBuild.Sha256), request));
    }

    [Fact]
    public void RejectsAnUnqualifiedTargetBeforeReadingAnyMemory()
    {
        var api = new MemoryApi { TargetError = new InvalidOperationException("The executable hash does not match.") };
        Assert.Throws<InvalidOperationException>(() => new ApexNativeClient(api));
        Assert.Equal(0, api.Reads);
    }

    [Fact]
    public void RejectsModifiedLoadedInstructionsEvenWhenTheDiskIdentityMatches()
    {
        var api = new MemoryApi();
        api.PutBytes(api.Target.BaseAddress + ApexNativeBuild.CodeAnchors[0].Rva, [0xCC]);
        Assert.Contains("loaded theHunter code differs", Assert.Throws<InvalidOperationException>(() => new ApexNativeClient(api)).Message);
    }

    [Theory]
    [InlineData("menu")]
    [InlineData("player")]
    [InlineData("interface")]
    [InlineData("character")]
    [InlineData("health-getter")]
    [InlineData("health-uninitialized")]
    [InlineData("position-uninitialized")]
    public void MissingOrUnverifiedObjectsAreUnavailableInsteadOfArbitraryMemory(string state)
    {
        var api = new MemoryApi();
        var client = new ApexNativeClient(api);
        switch (state)
        {
            case "menu": api.Put(api.Target.BaseAddress + ApexNativeBuild.LocalPlayerRootRva, 0UL); break;
            case "player": api.Put(MemoryApi.Player, api.Target.BaseAddress + 0x1230); break;
            case "interface": api.Put(MemoryApi.Player + 0x10, api.Target.BaseAddress + 0x1230); break;
            case "character": api.Put(MemoryApi.Character, api.Target.BaseAddress + 0x1230); break;
            case "health-getter": api.Put(api.Target.BaseAddress + ApexNativeBuild.CharacterVtableRva + 0x98, api.Target.BaseAddress + 0x1230); break;
            case "health-uninitialized": api.Put(MemoryApi.Character + 0x1B8, (short)0); break;
            case "position-uninitialized": api.Put(MemoryApi.Character + 0x2294, float.NaN); break;
        }
        Assert.False(client.TryReadPlayer(out var player, out var reason));
        Assert.Null(player);
        Assert.False(string.IsNullOrWhiteSpace(reason));
        Assert.Equal(0, api.Writes);
    }

    [Fact]
    public void ASceneChangeDuringASampleFailsAndTheNextReadResolvesTheNewPlayer()
    {
        var api = new MemoryApi();
        var client = new ApexNativeClient(api);
        const ulong nextPlayer = MemoryApi.Player + 0x100000, nextCharacter = MemoryApi.Character + 0x100000;
        api.AddPlayer(nextPlayer, nextCharacter, 42);
        api.BeforeRead = (address, _) =>
        {
            if (address != MemoryApi.Player + 0x24D0) return;
            api.BeforeRead = null;
            api.Put(MemoryApi.Owner + 0x160, nextPlayer + 0x10);
        };

        Assert.False(client.TryReadPlayer(out _, out var reason));
        Assert.Contains("changed", reason);
        Assert.Equal((short)42, client.ReadPlayer().Health);
    }

    [Fact]
    public void SessionChangesAndCancellationAreNotHiddenAsAnUnloadedPlayer()
    {
        var api = new MemoryApi();
        var client = new ApexNativeClient(api);
        api.Target = api.Target with { SessionId = Guid.NewGuid() };
        Assert.Contains("earlier game attachment", Assert.Throws<InvalidOperationException>(() => client.TryReadPlayer(out _, out _)).Message);

        using var cancellation = new CancellationTokenSource();
        api = new MemoryApi { Cancellation = cancellation.Token };
        client = new ApexNativeClient(api);
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => client.TryReadPlayer(out _, out _));
    }

    [Fact]
    public async Task GeneratedDllReadsTypedPropertiesAndContainsAnHonestMemberIndex()
    {
        var catalog = new ApexNativeCatalog("fixture", ApexNativeBuild.Module, ApexNativeBuild.Sha256,
            ApexNativeBuild.ImageSize, [new("CPlayer", 0x19323D0), new("CCharacter", 0)], ["Owned memory fixture; no game process."]);
        var plan = ApexNativeHelperGenerator.Plan(catalog, "theHunter Call of the Wild");
        Assert.Equal(9, plan.PlayerValueCount);
        Assert.Equal(6, plan.MethodCount);
        Assert.Equal(0, plan.CollectionCount);
        Assert.Empty(plan.PlayerMembers);
        var index = JsonSerializer.Deserialize<RuntimeMemberIndex[]>(plan.MemberIndexJson!, JsonDefaults.Options)!;
        Assert.Equal(23, index.Count(member => member.Available));
        Assert.Equal(9, index.Count(member => member.Kind == "Field" && member.Type == plan.Prefix + "Player"));
        Assert.Equal(6, index.Count(member => member.Kind == "Field" && member.Type == plan.Prefix + "Character"));
        Assert.Equal(2, index.Count(member => member.Kind == "Object"));
        Assert.Equal(6, index.Count(member => member.Kind == "Method"));
        var discovered = index.Where(member => !member.Available).ToArray();
        Assert.Equal(new[] { "CPlayer", "CCharacter" }, discovered.Select(member => member.Member));
        Assert.All(discovered, member => { Assert.Equal("NativeType", member.Kind); Assert.Null(member.HelperName); });
        Assert.Contains("0x019323D0", discovered[0].Reason);
        Assert.All(index.Where(member => member.Available), member => Assert.Contains(member.HelperName!, member.HelperSignature!));
        Assert.All(index.Where(member => member.Kind == "Field"), member => Assert.Contains("Read-only", member.Reason));
        Assert.All(index.Where(member => member.Member is "HealTo" or "RestoreHealth"), member => Assert.Contains("living", member.Reason));

        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(directory, "out"));
        var assembly = Assembly.Load(File.ReadAllBytes(build.DllPath));
        var api = new MemoryApi();
        object game = Activator.CreateInstance(assembly.GetType(plan.Prefix + "Game")!, api)!;
        object player = game.GetType().GetProperty("Player")!.GetValue(game)!;
        object character = player.GetType().GetProperty("Character")!.GetValue(player)!;
        Assert.Equal((short)75, player.GetType().GetProperty("Health")!.GetValue(player));
        Assert.Equal((short)75, character.GetType().GetProperty("Health")!.GetValue(character));
        Assert.All(index.Where(member => member.Available), member =>
        {
            string[] path = member.HelperName!.Split('.');
            Type owner = game.GetType();
            Assert.Equal("game", path[0]);
            foreach (string segment in path[1..^1]) owner = owner.GetProperty(segment)!.PropertyType;
            Assert.Equal(owner.Name, member.Type);
            Assert.Equal(member.Member, path[^1]);
            if (member.Kind == "Method") Assert.NotNull(owner.GetMethod(member.Member));
            else Assert.Null(owner.GetProperty(member.Member)!.SetMethod);
        });
        api.Put(MemoryApi.Character + 0x220, (short)61);
        Assert.Equal((short)61, player.GetType().GetProperty("Health")!.GetValue(player));
        var healed = (ApexNativePlayerSnapshot)player.GetType().GetMethod("HealTo")!.Invoke(player, [(short)90])!;
        Assert.Equal((short)90, healed.Health);
        var restored = (ApexNativePlayerSnapshot)character.GetType().GetMethod("RestoreHealth")!.Invoke(character, null)!;
        Assert.Equal((short)100, restored.Health);
        Assert.Equal(new[] { ApexOperation.SetHealth, ApexOperation.RestoreHealth }, api.ApexRequests.Select(request => request.Operation));
        Assert.Contains("TryReadPlayer", File.ReadAllText(build.ExamplePath));
        Assert.Contains("TrainerStudio.ApexNativeEvidence.json", assembly.GetManifestResourceNames());
        Assert.Equal(0, api.Writes);
    }

    [Fact]
    public async Task ReserveControlsReadTheSameHunterAndVerifyTheRequestedHeal()
    {
        var catalog = new ApexNativeCatalog("fixture", ApexNativeBuild.Module, ApexNativeBuild.Sha256,
            ApexNativeBuild.ImageSize, [], []);
        var plan = ApexNativeHelperGenerator.Plan(catalog, "Reserve test");
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(directory, "scripts"));
        var api = new MemoryApi();
        var globals = new ReserveGlobals(api);
        var helper = await File.ReadAllBytesAsync(build.DllPath);
        using var loader = new InteractiveAssemblyLoader();
        loader.RegisterDependency(Assembly.Load(helper));
        var options = ScriptOptions.Default.AddReferences(typeof(ITrainerScriptApi).Assembly)
            .AddReferences(Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(helper))
            .AddImports("System", "TrainerStudio.Core");
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "TrainerStudio.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string sources = Path.Combine(root.FullName, "trainers", "TheHunterCotW", "Builtin");
        string guard = string.Join("\n", File.ReadLines(Path.Combine(sources, "guard.csx")).Skip(1))
            .Replace("{{GAME_CLASS}}", plan.Prefix + "Game");
        async Task Run(string name)
        {
            string body = await File.ReadAllTextAsync(Path.Combine(sources, "scripts", name + ".csx"));
            await CSharpScript.Create(guard + "\n" + body, options, typeof(ReserveGlobals), loader).RunAsync(globals);
        }

        await Run("health");
        Assert.StartsWith("75 / 100", globals.States["hunter.health"]);
        await Run("concealment");
        Assert.Equal("12.5", globals.States["hunter.visibility"]);
        Assert.Equal("23.75", globals.States["hunter.playerNoise"]);
        Assert.Equal("7.25", globals.States["hunter.backgroundNoise"]);
        await Run("position");
        Assert.Equal("100.25, -9.5, 200.75", globals.States["hunter.position"]);
        globals.Inputs = new(new Dictionary<string, string> { ["waypoint"] = "103.25, -5.5, 200.75" });
        await Run("waypoint-distance");
        Assert.Equal("5 game units", globals.States["hunter.waypointDistance"]);
        globals.Inputs = new(new Dictionary<string, string> { ["healthPercent"] = "90" });
        await Run("heal");
        await Run("heal");
        Assert.StartsWith("90 / 100", globals.States["hunter.health"]);
        Assert.Equal((short)90, Assert.Single(api.ApexRequests).Health);
    }

    public sealed class ReserveGlobals(ITrainerScriptApi api)
    {
        public ITrainerScriptApi Api => api;
        public CancellationToken Cancellation => api.Cancellation;
        public ScriptInputs Inputs { get; set; } = new();
        public Dictionary<string, string> States { get; } = [];
        public void ReportState(string key, string label, string value, string subject) => States[key] = value;
        public void Log(object? value) => api.Log(value);
    }

    [Fact]
    public void HealingUsesTheOwnedRuntimeContractAndNeverRawMemoryWrites()
    {
        var api = new MemoryApi();
        var client = new ApexNativeClient(api);
        Assert.Equal((short)90, client.HealTo(90).Health);
        Assert.Equal((short)100, client.RestoreHealth().Health);
        Assert.Equal(new(ApexOperation.SetHealth, ApexNativeBuild.Module, ApexNativeBuild.Sha256, 90), api.ApexRequests[0]);
        Assert.Equal(new(ApexOperation.RestoreHealth, ApexNativeBuild.Module, ApexNativeBuild.Sha256), api.ApexRequests[1]);
        Assert.Equal(0, api.Writes);
    }

    [Theory]
    [InlineData((short)0)]
    [InlineData((short)-1)]
    public void HealingRejectsNonpositiveValuesBeforeDispatch(short health)
    {
        var api = new MemoryApi(); var client = new ApexNativeClient(api);
        Assert.Throws<ArgumentOutOfRangeException>(() => client.HealTo(health));
        Assert.Empty(api.ApexRequests);
    }

    [Theory]
    [InlineData("not-ready")]
    [InlineData("not-confirmed")]
    [InlineData("missing-player")]
    [InlineData("wrong-health")]
    [InlineData("dead")]
    public void UnconfirmedOrInconsistentHealingNeverRetries(string failure)
    {
        var api = new MemoryApi(); var client = new ApexNativeClient(api);
        var response = new ApexResult { Ready = true, Confirmed = true, Player = client.ReadPlayer() with { Health = 90 } };
        api.ApexHandler = _ => failure switch
        {
            "not-ready" => response with { Ready = false },
            "not-confirmed" => response with { Confirmed = false },
            "missing-player" => response with { Player = null },
            "wrong-health" => response with { Player = response.Player! with { Health = 89 } },
            _ => response with { Player = response.Player! with { Health = 0 } }
        };
        Assert.Contains("no mutation was replayed", Assert.Throws<InvalidOperationException>(() => client.HealTo(90)).Message);
        Assert.Single(api.ApexRequests);
        Assert.Equal(0, api.Writes);
    }

    [Fact]
    public void HealingPropagatesRuntimeUncertaintyAndChecksAttachmentAndCancellation()
    {
        var api = new MemoryApi { ApexHandler = _ => throw new IOException("The response was lost after mutation may have started; no mutation was replayed.") };
        var client = new ApexNativeClient(api);
        Assert.Contains("may have started", Assert.Throws<IOException>(() => client.RestoreHealth()).Message);
        Assert.Single(api.ApexRequests);
        api.Target = api.Target with { SessionId = Guid.NewGuid() };
        Assert.Throws<InvalidOperationException>(() => client.HealTo(90));
        Assert.Single(api.ApexRequests);

        using var cancellation = new CancellationTokenSource();
        api = new MemoryApi { Cancellation = cancellation.Token }; client = new ApexNativeClient(api); cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => client.RestoreHealth());
        Assert.Empty(api.ApexRequests);
    }

    [Fact]
    public async Task ANewExecutableHashCannotReuseTheQualifiedNativeOffsets()
    {
        string target = Path.Combine(directory, ApexNativeBuild.Module);
        await File.WriteAllBytesAsync(target, new byte[1024]);
        var error = await Assert.ThrowsAsync<NotSupportedException>(() => ApexNativeHelperGenerator.PlanAsync(target, "theHunter"));
        Assert.Contains("cannot reuse old offsets", error.Message);
    }

    private sealed class MemoryApi : ITrainerScriptApi
    {
        public const ulong Context = 0x200000000, Owner = 0x200010000, Player = 0x200020000, Character = 0x200030000;
        private readonly Dictionary<ulong, byte> bytes = [];
        public NativeTargetInfo Target { get; set; } = new(0x180000000, ApexNativeBuild.ImageSize, Guid.NewGuid(), 1234, 8);
        public Exception? TargetError { get; init; }
        public CancellationToken Cancellation { get; init; }
        public List<NativeTargetRequest> Requests { get; } = [];
        public List<ApexRequest> ApexRequests { get; } = [];
        public Func<ApexRequest, ApexResult>? ApexHandler { get; set; }
        public Action<ulong, int>? BeforeRead { get; set; }
        public int Reads { get; private set; }
        public int Writes { get; private set; }

        public MemoryApi()
        {
            foreach (var anchor in ApexNativeBuild.CodeAnchors) PutBytes(Target.BaseAddress + anchor.Rva, Convert.FromHexString(anchor.BytesHex));
            Put(Target.BaseAddress + ApexNativeBuild.CharacterVtableRva + 0x98, Target.BaseAddress + ApexNativeBuild.CharacterHealthGetterRva);
            Put(Target.BaseAddress + ApexNativeBuild.LocalPlayerRootRva, Context);
            Put(Context + 0x60, Owner);
            Put(Owner + 0x160, Player + 0x10);
            AddPlayer(Player, Character, 75);
        }

        public void AddPlayer(ulong player, ulong character, short health)
        {
            Put(player, Target.BaseAddress + ApexNativeBuild.PlayerVtableRva);
            Put(player + 0x10, Target.BaseAddress + ApexNativeBuild.PlayerInterfaceVtableRva);
            Put(player + 0x18, Target.BaseAddress + ApexNativeBuild.PlayerVirtualBaseTableRva);
            Put(player + 0x2708, Target.BaseAddress + ApexNativeBuild.PlayerRttiVtableRva);
            Put(player + 0x68, character);
            Put(character, Target.BaseAddress + ApexNativeBuild.CharacterVtableRva);
            Put(character + 0x220, health); Put(character + 0x1B8, (short)100);
            Put(character + 0x218, (short)666); Put(character + 0x1B0, (short)777);
            Put(character + 0x2294, 100.25f); Put(character + 0x2298, -9.5f); Put(character + 0x229C, 200.75f);
            Put(player + 0x24C0, 12.5f); Put(player + 0x24D0, 23.75f); Put(player + 0x24E0, 7.25f);
        }

        public void Put<T>(ulong address, T value) where T : struct => PutBytes(address, MemoryMarshal.AsBytes(new[] { value }.AsSpan()).ToArray());
        public void PutBytes(ulong address, byte[] value) { for (int i = 0; i < value.Length; i++) bytes[address + (uint)i] = value[i]; }
        public NativeTargetInfo NativeTarget(NativeTargetRequest request) { Requests.Add(request); if (TargetError is not null) throw TargetError; return Target; }
        public ApexResult Apex(ApexRequest request)
        {
            ApexRequests.Add(request);
            if (ApexHandler is not null) return ApexHandler(request);
            // An owned protocol fixture, not a model of the engine setter. Native fixtures exercise
            // the actual backend's bounds, cancellation, call ABI, bookkeeping and readback checks.
            short desired = request.Health ?? Read<short>(Character + 0x1B8);
            Put(Character + 0x220, desired);
            return new() { Ready = true, Confirmed = true, Player = new ApexNativeClient(this).ReadPlayer() };
        }
        public T Read<T>(ulong address) where T : struct => MemoryMarshal.Read<T>(ReadBytes(address, Unsafe.SizeOf<T>()));
        public byte[] ReadBytes(ulong address, int count)
        {
            Reads++; BeforeRead?.Invoke(address, count);
            return Enumerable.Range(0, count).Select(index => bytes.TryGetValue(address + (uint)index, out byte value)
                ? value : throw new InvalidOperationException($"Unmapped fixture address 0x{address + (uint)index:X}.")).ToArray();
        }
        public ulong Resolve(AddressRecipe recipe) => throw new NotSupportedException();
        public void Write<T>(ulong address, T value) where T : struct { Writes++; throw new InvalidOperationException("A read-only helper must not write."); }
        public void Log(object? value) { }
        public void ReportState(string key, string label, string value, string? subject = null) { }
        public Task Delay(int milliseconds) => Task.CompletedTask;
    }
}
