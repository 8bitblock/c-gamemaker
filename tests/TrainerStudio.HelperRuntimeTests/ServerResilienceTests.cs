using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using TrainerStudio.Core;
using TrainerStudio.HelperRuntime;
using Xunit;

namespace TrainerStudio.HelperRuntimeTests;

public sealed class ServerResilienceTests
{
    private static readonly JsonSerializerSettings Json = new() { Converters = { new StringEnumConverter() } };

    [Fact]
    public async Task Empty_wire_message_closes_only_its_connection_and_keeps_serving()
    {
        using var fixture = new FixtureServer();
        Assert.Null(await fixture.ExchangeText("null"));
        var next = await fixture.Exchange(fixture.Request(nameof(Game.Add), 1));
        Assert.True(next.Result.Success, next.Result.Message);
        Assert.Equal(1, Game.Value);
        fixture.AssertHealthy();
    }

    [Fact]
    public async Task Framing_accepts_a_64_KiB_request_and_refuses_oversized_or_pipelined_payloads()
    {
        using var fixture = new FixtureServer();
        string Request() => JsonConvert.SerializeObject(fixture.Request(nameof(Game.Add), 1), Json);
        // ASCII JSON with legal trailing whitespace. The delimiter arrives in a later read.
        string exact = Request().PadRight(64 * 1024);
        var accepted = await fixture.ExchangeText(exact);
        Assert.True(JsonConvert.DeserializeObject<HelperRuntimeWireResponse>(accepted!, Json)!.Result.Success);
        Assert.Null(await fixture.ExchangeText(Request().PadRight(64 * 1024 + 1)));
        Assert.Null(await fixture.ExchangeText(Request() + "\n" + Request()));
        Assert.Equal(1, Game.Value);
        Assert.True((await fixture.Exchange(fixture.Request(nameof(Game.Add), 2))).Result.Success);
        Assert.Equal(3, Game.Value);
        fixture.AssertHealthy();
    }

    [Theory]
    [InlineData("protocol")]
    [InlineData("deadline")]
    [InlineData("member")]
    public async Task Rejected_request_returns_a_failure_without_stopping_the_server(string reason)
    {
        using var fixture = new FixtureServer();
        var rejected = fixture.Request(nameof(Game.Add), 100);
        if (reason == "protocol") rejected.Protocol = 99;
        else if (reason == "deadline") rejected.DeadlineUtcTicks = DateTime.UtcNow.AddSeconds(-1).Ticks;
        else rejected.Request.MemberId = "not-a-member-id";

        var response = await fixture.Exchange(rejected);
        Assert.False(response.Result.Success);
        Assert.NotEmpty(response.Result.Message);
        Assert.Equal(rejected.RequestId, response.RequestId);
        Assert.Equal(0, Game.Value);
        Assert.False(fixture.Server.Completion.IsCompleted);

        var next = await fixture.Exchange(fixture.Request(nameof(Game.Add), 1));
        Assert.True(next.Result.Success, next.Result.Message);
        Assert.Equal("1", next.Result.Value!.Text);
        Assert.Equal(fixture.ThreadId, Game.LastThread);
        fixture.AssertHealthy();
    }

    [Fact]
    public async Task Reused_request_id_rejects_changed_contents_and_preserves_the_cached_result()
    {
        using var fixture = new FixtureServer();
        var request = fixture.Request(nameof(Game.Add), 1);
        var first = await fixture.Exchange(request);
        Assert.True(first.Result.Success, first.Result.Message);
        request.Request.Arguments = [RuntimeValue.From(100)];
        var rejected = await fixture.Exchange(request);
        Assert.False(rejected.Result.Success);
        Assert.Contains("identity", rejected.Result.Message);
        request.Request.Arguments = [RuntimeValue.From(1)];
        var replay = await fixture.Exchange(request);
        Assert.True(replay.Result.Success, replay.Result.Message);
        Assert.Equal("1", replay.Result.Value!.Text);
        Assert.Equal(1, Game.Value);
        Assert.True((await fixture.Exchange(fixture.Request(nameof(Game.Add), 1))).Result.Success);
        Assert.Equal(2, Game.Value);
        fixture.AssertHealthy();
    }

    [Fact]
    public async Task Oversized_game_exception_returns_a_bounded_cached_failure_and_keeps_serving()
    {
        using var fixture = new FixtureServer();
        var request = fixture.Request(nameof(Game.Fail));
        var failed = await fixture.Exchange(request);
        Assert.False(failed.Result.Success);
        Assert.InRange(failed.Result.Message.Length, 1, 16000);
        Assert.StartsWith("Fixture failure:", failed.Result.Message);
        Assert.Equal(1, Game.Failures);
        var replay = await fixture.Exchange(request);
        Assert.False(replay.Result.Success);
        Assert.Equal(failed.Result.Message, replay.Result.Message);
        Assert.Equal(1, Game.Failures);
        Assert.True((await fixture.Exchange(fixture.Request(nameof(Game.Add), 1))).Result.Success);
        Assert.Equal(1, Game.Value);
        fixture.AssertHealthy();
    }

    private sealed class FixtureServer : IDisposable
    {
        private readonly RuntimeBindingCatalog catalog;
        private readonly CancellationTokenSource stop = new();
        private readonly Thread thread;
        private Exception? pumpError;
        public HelperRuntimeServer Server { get; }
        public int ThreadId => thread.ManagedThreadId;

        public FixtureServer()
        {
            Game.Value = Game.Failures = Game.LastThread = 0;
            catalog = new() { Runtime = HelperRuntimeKind.UnityMono, Modules = [new() { RelativePath = "Fixture.exe", Sha256 = new string('A', 64) }] };
            foreach (var method in typeof(Game).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                var member = new RuntimeMemberDescriptor { Module = typeof(Game).Assembly.GetName().Name + ".dll", DeclaringType = typeof(Game).FullName!, Name = method.Name,
                    Kind = RuntimeMemberKind.Method, IsStatic = true, MetadataToken = method.MetadataToken, ValueType = RuntimeReflectionEngine.TypeName(method.ReturnType),
                    ParameterTypes = method.GetParameters().Select(p => RuntimeReflectionEngine.TypeName(p.ParameterType)).ToList() };
                member.Id = HelperRuntimeValidation.MemberId(member); catalog.Members.Add(member);
            }
            catalog.BindingId = HelperRuntimeValidation.BindingId(catalog);
            Server = new([catalog]);
            thread = new Thread(() => { try { while (!stop.IsCancellationRequested) { Server.Pump(); Thread.Sleep(2); } } catch (Exception error) { pumpError = error; } }) { IsBackground = true };
            thread.Start();
        }

        public HelperRuntimeWireRequest Request(string method, params int[] arguments)
        {
            using var process = Process.GetCurrentProcess();
            return new() { RequestId = Guid.NewGuid(), LeaseId = Guid.NewGuid(), ProcessId = process.Id,
                ProcessStartTimeUtcTicks = process.StartTime.ToUniversalTime().Ticks, DeadlineUtcTicks = DateTime.UtcNow.AddSeconds(10).Ticks,
                Request = new() { BindingId = catalog.BindingId, Operation = RuntimeMemberOperation.InvokeMethod,
                    MemberId = catalog.Members.Single(m => m.Name == method).Id, Arguments = arguments.Select(RuntimeValue.From).ToList() } };
        }

        public async Task<HelperRuntimeWireResponse> Exchange(HelperRuntimeWireRequest request)
        {
            string? response = await ExchangeText(JsonConvert.SerializeObject(request, Json));
            Assert.NotNull(response);
            return JsonConvert.DeserializeObject<HelperRuntimeWireResponse>(response, Json)!;
        }

        public async Task<string?> ExchangeText(string payload)
        {
            using var pipe = new NamedPipeClientStream(".", Server.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(2000);
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(payload + "\n"));
            await pipe.FlushAsync();
            using var reader = new StreamReader(pipe);
            return await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }

        public void AssertHealthy() { Assert.Null(pumpError); Assert.False(Server.Completion.IsCompleted); }
        public void Dispose() { stop.Cancel(); thread.Join(3000); Server.Dispose(); stop.Dispose(); }
    }

    public static class Game
    {
        public static int Value, Failures, LastThread;
        public static int Add(int amount) { LastThread = Thread.CurrentThread.ManagedThreadId; return Value += amount; }
        public static int Fail() { Failures++; throw new InvalidOperationException("Fixture failure:" + new string('x', 1100000)); }
    }
}
