using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using TrainerStudio.Core;
using Xunit;
using YomiMaker;
using YomiPractice;
using YomiPractice.Maker;

namespace TrainerStudio.YomiNetworkTests;

public sealed class NetworkActionTests
{
    [Fact]
    public async Task CombatClientExchangesOneBoundedJsonObjectThroughTheAuthenticatedSession()
    {
        using var process = Process.GetCurrentProcess();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string name = FormattableString.Invariant($"TrainerStudio.Yomi.{process.Id}.{process.StartTime.ToUniversalTime().Ticks}");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var client = new YomiClient(process.Id, Environment.ProcessPath!);
        var read = client.CombatAsync(new { op = "inspect", seat = 2, move = "Kick | 雪" }, timeout.Token);
        await server.WaitForConnectionAsync(timeout.Token);
        using var reader = new StreamReader(server, Encoding.ASCII, false, 1024, leaveOpen: true);
        var command = Command.Parse((await reader.ReadLineAsync(timeout.Token))!);
        Assert.Equal("combat", command.Action);
        using var body = JsonDocument.Parse(Convert.FromBase64String(command.Payload));
        Assert.Equal("Kick | 雪", body.RootElement.GetProperty("move").GetString());
        Assert.Equal(2, body.RootElement.GetProperty("seat").GetInt32());
        string large = new('p', 160000);
        await server.WriteAsync(Command.Reply("ok", JsonSerializer.Serialize(new { gameId = 9876, detail = large }), combatReport: true), timeout.Token);
        JsonElement result = await read;
        Assert.Equal(9876, result.GetProperty("gameId").GetInt32());
        Assert.Equal(large, result.GetProperty("detail").GetString());
    }

    [Fact]
    public void CombatRequestAndEditorSeatAreCheckedBeforeDispatch()
    {
        Assert.Equal(1, Command.Parse("TSY2 combat-open 1 0").Side);
        Assert.Equal(2, Command.Parse("TSY2 combat-open 2 0").Side);
        Assert.Throws<InvalidDataException>(() => Command.Parse("TSY2 combat-open 3 0"));
        Assert.Throws<InvalidDataException>(() => Command.Parse("TSY2 combat " + Convert.ToBase64String("[]"u8)));
        Assert.Throws<InvalidDataException>(() => Command.Parse("TSY2 combat " + Convert.ToBase64String(new byte[4097])));
        Assert.Throws<DecoderFallbackException>(() => Command.Parse("TSY2 combat " + Convert.ToBase64String(new byte[] { 0x7b, 0xff, 0x7d })));
        Assert.Throws<InvalidDataException>(() => Command.Parse("TSY2 combat 1 0"));
    }

    [Theory]
    [InlineData(12000, false)]
    [InlineData(28000, true)]
    public async Task LongLockReportKeepsItsSummaryAndWholeUnicodeCharacters(int count, bool partial)
    {
        using var process = Process.GetCurrentProcess();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string name = FormattableString.Invariant($"TrainerStudio.Yomi.{process.Id}.{process.StartTime.ToUniversalTime().Ticks}");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var client = new YomiClient(process.Id, Environment.ProcessPath!);
        var read = client.SendAsync("mp-read", 0, 0, timeout.Token);
        await server.WaitForConnectionAsync(timeout.Token);
        using var reader = new StreamReader(server, Encoding.ASCII, false, 1024, leaveOpen: true);
        Assert.Equal("mp-read", Command.Parse((await reader.ReadLineAsync(timeout.Token))!).Action);
        string header = "P2 locked Jump · tick 7\nStage (-12, 0)\nMove direction · up\nSubmitted extra · ";
        string message = header + string.Concat(Enumerable.Repeat("🡩", count));
        await server.WriteAsync(Command.Reply("ok", message, lockReport: true), timeout.Token);
        var reply = await read;
        Assert.False(reply.Waiting);
        Assert.StartsWith(header, reply.Message);
        Assert.DoesNotContain("\uFFFD", reply.Message);
        if (partial)
        {
            Assert.Contains("64 KiB lock report limit", reply.Message);
            Assert.True(Encoding.UTF8.GetByteCount(reply.Message) <= NetworkActionFrame.MaxLockReplyBytes);
        }
        else Assert.Equal(message, reply.Message);
    }

    [Fact]
    public void AllActiveDeclarationsHaveBothNamedBindingsAtEveryAcceptedArity()
    {
        using var resource = typeof(Network).Assembly.GetManifestResourceStream("HustleNetworkMethods.json")!;
        using var catalog = JsonDocument.Parse(resource);
        var methods = typeof(Network).GetMethods();
        int declarations = 0;
        foreach (var entry in catalog.RootElement.GetProperty("methods").EnumerateArray())
        {
            if (entry.GetProperty("owner").GetString() != "Network" || !entry.TryGetProperty("rpcMode", out var mode) ||
                mode.GetString() is not ("remote" or "remotesync")) continue;
            declarations++;
            string name = entry.GetProperty("name").GetString()!;
            for (int count = entry.GetProperty("minArgs").GetInt32(); count <= entry.GetProperty("maxArgs").GetInt32(); count++)
                foreach (var variant in new[] { name, name + "_to_opponent" })
                {
                    var method = Assert.Single(methods, m => m.Name == variant && m.GetParameters().Length == count);
                    Assert.Equal(typeof(Task<YomiReply>), method.ReturnType);
                }
        }
        Assert.Equal(45, declarations);
        Assert.DoesNotContain(methods, m => m.Name == "send_account_update");
    }

    [Theory]
    [InlineData(false, "send_chat_message")]
    [InlineData(true, "send_chat_message")]
    [InlineData(false, "opponent_tick")]
    [InlineData(true, "sync_character_selection")]
    [InlineData(false, "sync_ids")]
    [InlineData(true, "send_action")]
    public async Task GenericFacadeUsesDeclaredArityAndPreservesReservedRoutes(bool outbound, string name)
    {
        object[] arguments = name switch
        {
            "send_chat_message" => [1L, "Hi |雪"],
            "sync_character_selection" => [1L, "Ninja"], // omit the optional style
            "sync_ids" => [new Dictionary<int, long> { [1] = 1L, [2] = 9007199254740993L }],
            "send_action" => ["Jump", new { x = 0, y = -50 }, null, 1L],
            _ => []
        };
        using var process = Process.GetCurrentProcess();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var network = new Network(new TestApi(timeout.Token), Environment.ProcessPath);
        string pipeName = FormattableString.Invariant($"TrainerStudio.Yomi.{process.Id}.{process.StartTime.ToUniversalTime().Ticks}");
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var completed = outbound ? network.CallOpponent(name, arguments) : network.CallLocal(name, arguments);
        await server.WaitForConnectionAsync(timeout.Token);
        using var reader = new StreamReader(server, Encoding.ASCII, false, 1024, leaveOpen: true);
        var command = Command.Parse(await reader.ReadLineAsync(timeout.Token));
        Assert.Equal(name == "send_action" ? (outbound ? NetworkActionFrame.Outbound : NetworkActionFrame.Local)
            : (outbound ? NetworkActionFrame.RpcOutbound : NetworkActionFrame.RpcLocal), command.Action);
        using var payload = new BinaryReader(new MemoryStream(Convert.FromBase64String(command.Payload)), Encoding.UTF8);
        Assert.Equal(19, payload.ReadInt32());
        Assert.Equal(name == "send_action" ? 4 : arguments.Length + 1, payload.ReadInt32());
        Assert.Equal(4, payload.ReadInt32());
        var label = payload.ReadBytes(payload.ReadInt32());
        Assert.Equal(name == "send_action" ? "Jump" : name, Encoding.UTF8.GetString(label));
        if (name == "sync_ids")
        {
            Assert.Equal(18, payload.ReadInt32());
            Assert.Equal(2, payload.ReadInt32());
            foreach (long id in new long[] { 1, 2 })
            {
                Assert.Equal(2 | 0x10000, payload.ReadInt32()); Assert.Equal(id, payload.ReadInt64());
                Assert.Equal(2 | 0x10000, payload.ReadInt32()); Assert.Equal(id == 1 ? 1L : 9007199254740993L, payload.ReadInt64());
            }
        }
        await server.WriteAsync(Command.Reply("ok", "Invoked fixture RPC"), timeout.Token);
        await server.FlushAsync(timeout.Token);
        Assert.Equal(new(false, "Invoked fixture RPC"), await completed);
    }

    [Fact]
    public async Task GenericFacadeRejectsUndeclaredAndMalformedCallsBeforeTargetUse()
    {
        var api = new TestApi(default);
        var network = new Network(api, "unused");
        foreach (string unknown in new[] { "rpc_", "_whitelist_rpc_method", "send_account_update", "SteamLobby.rpc_", "Send_Chat_Message", "" })
            await Assert.ThrowsAsync<InvalidDataException>(() => network.CallLocal(unknown));
        await Assert.ThrowsAsync<InvalidDataException>(() => network.CallOpponent("send_chat_message", 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => network.CallLocal("sync_character_selection", 1, "Ninja", null, 0));
        await Assert.ThrowsAsync<InvalidDataException>(() => network.CallOpponent("send_action", "Jump", null, null, 3));
        await Assert.ThrowsAsync<InvalidDataException>(() => network.CallLocal("sync_ids", new Dictionary<double, string> { [1.5] = "bad" }));
        Assert.Equal(0, api.Targets);
    }
    // Little-endian Godot 3 Variant bytes packed independently of the client serializer.
    private const string Golden = "EwAAAAQAAAAEAAAABAAAAEp1bXASAAAAAgAAAAQAAAABAAAAeAAAAAIAAQAAAAAAAAAAAAQAAAABAAAAeQAAAAIAAQDO/////////xIAAAABAAAABAAAAAUAAABpdGVtcwAAABMAAAAFAAAAAQAAAAEAAAAAAAAABAAAAA0AAABsaXRlcmFsfArwn4yxAAAAAgABAAEAAAAAACAAAwABAAAAAAAAAPA/AgABAAEAAAAAAAAA";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicFacadeSendsExactlyOneVerifiedPlainVariantFrame(bool outbound)
    {
        using var process = Process.GetCurrentProcess();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var api = new TestApi(timeout.Token);
        var network = new Network(api, Environment.ProcessPath);
        string pipeName = FormattableString.Invariant($"TrainerStudio.Yomi.{process.Id}.{process.StartTime.ToUniversalTime().Ticks}");
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var accept = server.WaitForConnectionAsync(timeout.Token);
        var extra = new { items = new object[] { true, null, "literal|\n🌱", 9007199254740993L, 1.0 } };
        var send = outbound ? network.send_action_to_opponent("Jump", new { x = 0, y = -50 }, extra, 1) :
            network.send_action("Jump", new { x = 0, y = -50 }, extra, 1);
        await accept;
        using var reader = new StreamReader(server, Encoding.ASCII, leaveOpen: true);
        var frame = Command.Parse(await reader.ReadLineAsync(timeout.Token));
        Assert.Equal(outbound ? NetworkActionFrame.Outbound : NetworkActionFrame.Local, frame.Action);
        Assert.Equal(Golden, frame.Payload);
        await server.WriteAsync(Command.Reply("ok", "Confirmed fixture call"), timeout.Token);
        await server.FlushAsync(timeout.Token);
        Assert.Equal(new(false, "Confirmed fixture call"), await send);
        Assert.Equal(1, api.Targets);
        Assert.Null(await reader.ReadLineAsync(timeout.Token)); // The client closed after its single response.
    }

    [Fact]
    public async Task InvalidInputsAndCancellationStopBeforeResolvingTheTarget()
    {
        var api = new TestApi(default);
        var network = new Network(api, "unused");
        await Assert.ThrowsAsync<ArgumentException>(() => network.send_action("", null, null, 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => network.send_action("Jump", null, null, 3));
        await Assert.ThrowsAsync<InvalidDataException>(() => network.send_action("Jump", ulong.MaxValue, null, 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => network.send_action("Jump", float.NaN, null, 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => network.send_action_to_opponent("Jump", new string('x', 200_000), null, 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => network.send_action("Jump", new int[1025], null, 2));
        var duplicate = JsonDocument.Parse("{\"id\":1,\"id\":2}").RootElement;
        await Assert.ThrowsAsync<InvalidDataException>(() => network.send_action("Jump", duplicate, null, 1));
        Assert.Equal(0, api.Targets);
        var stopped = new TestApi(new CancellationToken(true));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new Network(stopped, "unused").send_action("Jump", null, null, 1));
        Assert.Equal(0, stopped.Targets);
    }

    [Fact]
    public void CompanionRejectsMalformedVariantsAndPreservesLegacyCommands()
    {
        Assert.Equal("mp-read", Command.Parse("TSY2 mp-read 0 0").Action);
        Assert.Equal(-12, Command.Parse("TSY2 health 2 -12").Amount);
        string Frame(byte[] bytes) => "TSY2 mp-send-action " + Convert.ToBase64String(bytes);
        var bytes = Convert.FromBase64String(Golden);
        Assert.Throws<InvalidDataException>(() => Command.Parse(Frame(bytes[..^2])));
        Assert.Throws<InvalidDataException>(() => Command.Parse(Frame([.. bytes, 0, 0, 0, 0])));
        var objectTag = (byte[])bytes.Clone();
        objectTag[20] = 17; // First data node, where executable/serialized objects are forbidden.
        Assert.Throws<InvalidDataException>(() => Command.Parse(Frame(objectTag)));
        Assert.Throws<InvalidDataException>(() => Command.Parse("TSY2 mp-send-action 1 0"));
        Assert.Throws<InvalidDataException>(() => Command.Parse("TSY2 mp-read " + Golden));
        Assert.Throws<InvalidDataException>(() => Command.Parse("TSY2 mp-send-action " + new string('A', NetworkActionFrame.MaxText + 4)));
    }

    private sealed class TestApi(CancellationToken cancellation) : ITrainerScriptApi
    {
        public CancellationToken Cancellation => cancellation;
        public int Targets { get; private set; }
        public NativeTargetInfo NativeTarget(NativeTargetRequest request)
        {
            Assert.Equal("YourOnlyMoveIsHUSTLE.exe", request.ExpectedModule);
            Assert.Equal("9cb277ae5c9d1c89058426270cdc0c58e22a4d9b148ac3aebf1fe20b50a62bfd", request.ExpectedSha256);
            Targets++;
            return new(0, 0, Guid.Empty, Environment.ProcessId, 8);
        }
        public ulong Resolve(AddressRecipe recipe) => throw new NotSupportedException();
        public T Read<T>(ulong address) where T : struct => throw new NotSupportedException();
        public void Write<T>(ulong address, T value) where T : struct => throw new NotSupportedException();
        public void Log(object value) => throw new NotSupportedException();
        public void ReportState(string key, string label, string value, string subject = null) => throw new NotSupportedException();
        public Task Delay(int milliseconds) => throw new NotSupportedException();
    }
}
