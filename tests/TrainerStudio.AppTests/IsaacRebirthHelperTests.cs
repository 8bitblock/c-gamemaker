using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class IsaacRebirthHelperTests : IDisposable
{
    private const ulong ModuleBase = 0x7A0000, GameAddress = 0x10000000, Players = 0x11000000, PlayerAddress = 0x12000000, ItemManager = 0x13000000;
    private readonly string directory = Path.Combine(Path.GetTempPath(), "isaac-helper-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { if (Directory.Exists(directory)) Directory.Delete(directory, true); }

    [Fact]
    public async Task AnalyzedBuildGetsTypedPlayerItemsAndFloorAlongsideTheGeneralApi()
    {
        var (plan, game, memory) = await CreateAsync();
        Assert.Contains("game.Player", plan.PlayerPathOverride);
        Assert.Contains("isaac-ng.exe", plan.AccessInstructions);
        Assert.True(plan.PlayerValueCount > 20);
        Assert.Contains(plan.Notes, note => note.Contains("Binding of Isaac: Rebirth", StringComparison.Ordinal));
        Assert.DoesNotContain(plan.Notes, note => note.Contains("No named native recipes", StringComparison.Ordinal));
        Assert.Contains("game.TryReadPlayer", plan.StarterOverride);
        Assert.Contains("game.Player.Coins = 99", plan.ReadmeOverride);
        var index = JsonSerializer.Deserialize<RuntimeMemberIndex[]>(plan.MemberIndexJson!, JsonDefaults.Options)!;
        Assert.Contains(index, entry => entry.HelperSignature == "int game.Player.Coins { get; set; }" && entry.Available);
        Assert.Contains(index, entry => entry.HelperSignature == "int game.Items.FindCollectibleId(string name)");
        Assert.Contains(index, entry => entry.HelperName == "game.Describe");

        // The general native API remains on the same class.
        Assert.Contains("Binding of Isaac: Rebirth", (string)Call(game, "Describe")!);
        Assert.NotNull(game.GetType().GetProperty("Recipes"));
        Assert.Empty(memory.Requests);

        Assert.Equal(2, Get(game, "Floor"));
        Assert.Equal(true, Get(game, "IsRunActive"));
        Assert.Equal(1, Get(game, "PlayerCount"));
        object snapshot = Call(game, "ReadPlayer", 0)!;
        Assert.Equal(1, Get(snapshot, "Coins"));
        Assert.Equal(10, Get(snapshot, "MaxHearts"));
        Assert.Equal(3.5f, Get(snapshot, "Damage"));
        Assert.Equal(23.75f, Get(snapshot, "Range"));
        Assert.Equal("Isaac", Get(snapshot, "CharacterName"));
        Assert.Equal(30.0 / 11, (double)Get(snapshot, "TearsPerSecond")!, 6);
        Assert.All(memory.Requests, request =>
        {
            Assert.Equal("isaac-ng.exe", request.ExpectedModule);
            Assert.Equal(IsaacRebirthBuild.Sha256, request.ExpectedSha256);
            Assert.Equal(4, request.ExpectedPointerSize);
        });
    }

    [Fact]
    public async Task PickupsHeartsAndStatsFollowTheGamesLimits()
    {
        var (_, game, memory) = await CreateAsync();
        object player = Get(game, "Player")!;
        Set(player, "Coins", 99);
        Assert.Equal(99, memory.I32(PlayerAddress + 0xB74));
        int writes = memory.Writes;
        Assert.IsType<ArgumentOutOfRangeException>(Failure(() => Set(player, "Bombs", 100)));
        Assert.Equal(writes, memory.Writes);
        Assert.Equal(99, Call(player, "AddKeys", 500));
        Assert.Equal(0, Call(player, "AddCoins", -1000));

        Set(player, "SoulHearts", 6);
        Set(player, "MaxHearts", 20); // 20 + 6 > 24: soul hearts are trimmed like the game's AddMaxHearts.
        Assert.Equal(4, memory.I32(PlayerAddress + 0xB5C));
        Assert.Equal(20, Call(player, "FullHeal"));
        Set(player, "MaxHearts", 4);
        Assert.Equal(4, memory.I32(PlayerAddress + 0xB54));
        Assert.IsType<ArgumentOutOfRangeException>(Failure(() => Set(player, "MaxHearts", 5)));
        Assert.IsType<ArgumentOutOfRangeException>(Failure(() => Set(player, "Hearts", 6)));
        Set(player, "SoulHearts", 0);
        Assert.IsType<InvalidOperationException>(Failure(() => Set(player, "Hearts", 0)));
        Assert.IsType<ArgumentOutOfRangeException>(Failure(() => Set(player, "EternalHearts", 2)));

        Set(player, "Damage", 12.5f);
        Assert.Equal(12.5f, memory.F32(PlayerAddress + 0xBF0));
        Set(player, "Range", 40f);
        Assert.Equal(-40f, memory.F32(PlayerAddress + 0xBF4));
        Assert.IsType<ArgumentOutOfRangeException>(Failure(() => Set(player, "Speed", float.NaN)));
        Assert.IsType<ArgumentOutOfRangeException>(Failure(() => Set(player, "FireDelay", 0)));
        Set(player, "CanFly", true);
        Assert.Equal(1, memory.U8(PlayerAddress + 0xCBC));
        Set(player, "InvincibilityFrames", 60);
        Assert.Equal(60, memory.I32(PlayerAddress + 0xB94));

        memory.WriteI32(PlayerAddress + 0xB98, 10); // The Lost
        Assert.Contains("The Lost", Failure(() => Set(player, "SoulHearts", 2)).Message);
    }

    [Fact]
    public async Task ItemsAreLookedUpByNameAndOnlyValidIdsAreWritten()
    {
        var (_, game, memory) = await CreateAsync();
        object items = Get(game, "Items")!;
        object player = Get(game, "Player")!;
        Assert.Equal("The Sad Onion", Get(Call(items, "Collectible", 1)!, "Name"));
        Assert.Null(Call(items, "Collectible", 2));
        Assert.IsType<ArgumentOutOfRangeException>(Failure(() => Call(items, "Collectible", 347)));
        int belial = (int)Call(items, "FindCollectibleId", "book of belial")!;
        Assert.Equal(34, belial);
        Assert.Contains("matches 2", Failure(() => Call(items, "FindCollectibleId", "the")).Message);

        Call(player, "GiveActiveItem", belial, true);
        Assert.Equal(34, memory.I32(PlayerAddress + 0xCC8));
        Assert.Equal(3, memory.I32(PlayerAddress + 0xCCC));
        Assert.Equal(1, memory.I32(PlayerAddress + 0xD6C + 4 * 34));
        Assert.Equal(0, memory.I32(PlayerAddress + 0xD6C + 4 * 39)); // the replaced Mom's Bra
        Assert.Contains("not an active item", Failure(() => Call(player, "GiveActiveItem", 1, true)).Message);
        Assert.IsType<ArgumentOutOfRangeException>(Failure(() => Set(player, "ActiveCharge", 4)));

        Call(player, "GiveCard", (int)Call(items, "FindCardId", "joker")!);
        Assert.Equal(31, memory.I32(PlayerAddress + 0x2F94));
        Assert.Equal(1, memory.U8(PlayerAddress + 0x2F98));
        Assert.IsType<ArgumentOutOfRangeException>(Failure(() => Call(player, "GivePill", 10)));
        Call(player, "GivePill", 4);
        Assert.Equal(0, memory.U8(PlayerAddress + 0x2F98));
        Set(player, "Trinket", (int)Call(items, "FindTrinketId", "Swallowed Penny")!);
        Assert.Equal(1, memory.I32(PlayerAddress + 0xD64));
        Assert.IsType<ArgumentException>(Failure(() => Set(player, "SecondTrinket", 7)));

        Assert.Equal(2, Call(player, "SetCollectibleCount", 1, 2));
        Assert.Equal(0xFFFFFFFFU, memory.U32(PlayerAddress + 0xCC0));
        Assert.Equal(1, memory.U8(PlayerAddress + 0xC74));
        var owned = Assert.IsAssignableFrom<System.Collections.IEnumerable>(Call(player, "OwnedCollectibles")).Cast<object>().ToArray();
        Assert.Equal([1, 34], owned.Select(item => (int)Get(item, "Id")!));
        memory.OnDelay = () => { if (memory.U8(PlayerAddress + 0xC74) == 1) memory.WriteU32(PlayerAddress + 0xCC0, 0); };
        Assert.True(await (Task<bool>)Call(player, "RefreshStatsAsync", 1000)!);
    }

    [Fact]
    public async Task MissingRunsAndForeignObjectsAreReportedWithoutTouchingThem()
    {
        var (_, game, memory) = await CreateAsync();
        memory.WriteU32(PlayerAddress, 0xDEADBEEF);
        object?[] arguments = [null, null, 0];
        Assert.False((bool)game.GetType().GetMethod("TryReadPlayer")!.Invoke(game, arguments)!);
        Assert.Contains("not ready", (string)arguments[1]!);
        Assert.Equal(false, Get(game, "IsRunActive"));
        int writes = memory.Writes;
        Assert.IsType<InvalidOperationException>(Failure(() => Set(Get(game, "Player")!, "Coins", 5)));
        Assert.Equal(writes, memory.Writes);

        memory.WriteU32(ModuleBase + 0x21A1F4, 0);
        Assert.Contains("No Binding of Isaac run", Failure(() => Get(game, "Floor")).Message);
        Assert.Equal(0, Get(game, "PlayerCount"));
        Assert.IsType<ArgumentOutOfRangeException>(Failure(() => Call(game, "GetPlayer", 4)));

        memory.TargetFailure = new InvalidOperationException("The native game build changed.");
        Assert.Contains("build changed", Failure(() => Get(game, "IsRunActive")).Message);
    }

    [Fact]
    public async Task OtherIsaacBuildsKeepTheGeneralHelperWithAnExplanation()
    {
        var binary = Binary() with { Sha256 = new string('A', 64), Strings = [new NativeString(0x1000, ".?AVEntity_Player@@", "ASCII")] };
        var plan = GeneralNativeHelperGenerator.Plan(binary, Profile(), null, default);
        Assert.Contains(plan.Notes, note => note.Contains("not the analyzed Rebirth build", StringComparison.Ordinal));
        Assert.Equal(0, plan.PlayerValueCount);
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(directory, "other"));
        var type = Assembly.Load(File.ReadAllBytes(build.DllPath)).GetType(plan.Prefix + "Game")!;
        Assert.Null(type.GetProperty("Player"));
        Assert.DoesNotContain("game.Player", plan.StarterOverride);
    }

    private async Task<(GameHelperPlan Plan, object Game, IsaacMemory Memory)> CreateAsync()
    {
        var plan = GeneralNativeHelperGenerator.Plan(Binary(), Profile(), null, default);
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(directory, Guid.NewGuid().ToString("N")));
        var memory = new IsaacMemory();
        var game = Activator.CreateInstance(Assembly.Load(File.ReadAllBytes(build.DllPath)).GetType(plan.Prefix + "Game")!, memory)!;
        return (plan, game, memory);
    }

    private NativeBinarySnapshot Binary() => new(Path.Combine(directory, "isaac-ng.exe"), "isaac-ng.exe", IsaacRebirthBuild.Sha256,
        NativeArchitecture.X86, 0x400000, IsaacRebirthBuild.ImageSize, 0x1AB24D, [], [], [], [], [], []);

    private GameProfile Profile() => new() { DisplayName = "Binding of Isaac", ExecutablePath = Path.Combine(directory, "isaac-ng.exe") };

    private static object? Call(object receiver, string name, params object?[] arguments) =>
        receiver.GetType().GetMethods().Single(method => method.Name == name && method.GetParameters().Length == arguments.Length).Invoke(receiver, arguments);
    private static object? Get(object receiver, string name) => receiver.GetType().GetProperty(name)!.GetValue(receiver);
    private static void Set(object receiver, string name, object value) => receiver.GetType().GetProperty(name)!.SetValue(receiver, value);
    private static Exception Failure(Action action) => Assert.IsType<TargetInvocationException>(Record.Exception(action)).InnerException!;
    private static Exception Failure(Func<object?> action) => Failure(() => { action(); });

    /// <summary>A sparse 32-bit address space laid out like the analyzed Rebirth build.</summary>
    private sealed class IsaacMemory : ITrainerScriptApi
    {
        private readonly Dictionary<ulong, byte> bytes = [];
        private ulong heap = 0x20000000;
        public List<NativeTargetRequest> Requests { get; } = [];
        public Exception? TargetFailure { get; set; }
        public Action? OnDelay { get; set; }
        public int Writes { get; private set; }
        public CancellationToken Cancellation => CancellationToken.None;

        public IsaacMemory()
        {
            WriteU32(ModuleBase + 0x21A1F4, (uint)GameAddress);
            WriteI32(GameAddress, 2);
            WriteU32(GameAddress + 0x8A2C, (uint)Players);
            WriteU32(GameAddress + 0x8A30, (uint)Players + 4);
            WriteU32(Players, (uint)PlayerAddress);
            WriteU32(PlayerAddress, (uint)(ModuleBase + 0x1C5914));
            WriteI32(PlayerAddress + 0xC, 1);
            WriteI32(PlayerAddress + 0xB74, 1);
            WriteI32(PlayerAddress + 0xB50, 10);
            WriteI32(PlayerAddress + 0xB54, 6);
            WriteI32(PlayerAddress + 0xBE0, 10);
            WriteF32(PlayerAddress + 0xBE4, 1f);
            WriteF32(PlayerAddress + 0xBF0, 3.5f);
            WriteF32(PlayerAddress + 0xBF4, -23.75f);
            WriteF32(PlayerAddress + 0xCB4, 1f);
            WriteI32(PlayerAddress + 0xCC8, 39);
            WriteI32(PlayerAddress + 0xD6C + 4 * 39, 1);
            WriteU32(ModuleBase + 0x21BCFC, (uint)ItemManager);
            Item(ItemManager + 0x2F4C0, 1, 1, "The Sad Onion", "Tears up", 0);
            Item(ItemManager + 0x2F4C0, 34, 3, "The Book of Belial", "Temporary DMG up", 3);
            Item(ItemManager + 0x2F4C0, 39, 3, "Mom's Bra", "Mass fear", 3);
            Item(ItemManager + 0x2FA2C, 1, 2, "Swallowed Penny", "Gulp!", 0);
            Item(ItemManager + 0x2FB78, 1, 1, "0 - The Fool", "Where journey begins", 0);
            Item(ItemManager + 0x2FB78, 31, 31, "Joker", "???", 0);
        }

        private void Item(ulong table, int id, int type, string name, string description, int charges)
        {
            ulong entry = heap; heap += 0x100;
            WriteU32(table + 4 * (ulong)id, (uint)entry);
            WriteI32(entry, type);
            WriteI32(entry + 4, id);
            String(entry + 8, name);
            String(entry + 0x24, description);
            WriteI32(entry + 0x80, charges);
        }

        private void String(ulong address, string value)
        {
            byte[] text = Encoding.Latin1.GetBytes(value);
            ulong data = address;
            if (text.Length >= 16) { data = heap; heap += 0x100; WriteU32(address, (uint)data); }
            for (int i = 0; i < text.Length; i++) bytes[data + (ulong)i] = text[i];
            WriteU32(address + 16, (uint)text.Length);
            WriteU32(address + 20, text.Length >= 16 ? 31u : 15u);
        }

        public NativeTargetInfo NativeTarget(NativeTargetRequest request)
        {
            Requests.Add(request);
            if (TargetFailure is not null) throw TargetFailure;
            return new(ModuleBase, IsaacRebirthBuild.ImageSize, SessionId, 4242, 4);
        }
        private static readonly Guid SessionId = Guid.NewGuid();
        public ulong Resolve(AddressRecipe recipe) => throw new NotSupportedException();
        public T Read<T>(ulong address) where T : struct
        {
            Span<byte> buffer = stackalloc byte[Marshal.SizeOf<T>()];
            for (int i = 0; i < buffer.Length; i++) buffer[i] = bytes.GetValueOrDefault(address + (ulong)i);
            return MemoryMarshal.Read<T>(buffer);
        }
        public byte[] ReadBytes(ulong address, int count) => Enumerable.Range(0, count).Select(i => bytes.GetValueOrDefault(address + (ulong)i)).ToArray();
        public void Write<T>(ulong address, T value) where T : struct { Writes++; Store(address, value); }
        private void Store<T>(ulong address, T value) where T : struct
        {
            Span<byte> buffer = stackalloc byte[Marshal.SizeOf<T>()];
            MemoryMarshal.Write(buffer, in value);
            for (int i = 0; i < buffer.Length; i++) bytes[address + (ulong)i] = buffer[i];
        }
        public void WriteU32(ulong address, uint value) => Store(address, value);
        public void WriteI32(ulong address, int value) => Store(address, value);
        public void WriteF32(ulong address, float value) => Store(address, value);
        public uint U32(ulong address) => Read<uint>(address);
        public int I32(ulong address) => Read<int>(address);
        public float F32(ulong address) => Read<float>(address);
        public byte U8(ulong address) => Read<byte>(address);
        public void Log(object? value) { }
        public void ReportState(string key, string label, string value, string? subject = null) { }
        public Task Delay(int milliseconds) { OnDelay?.Invoke(); return Task.CompletedTask; }
    }
}
