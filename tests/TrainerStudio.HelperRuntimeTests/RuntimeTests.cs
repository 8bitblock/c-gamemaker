extern alias ClientCore;
using System.Diagnostics;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using TrainerStudio.Core;
using TrainerStudio.HelperRuntime;
using Xunit;
using Client = ClientCore::TrainerStudio.Core;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace TrainerStudio.HelperRuntimeTests;

public sealed class RuntimeTests
{
    private static readonly ManualResetEventSlim SlowStarted = new(false), SlowContinue = new(false);
    private static readonly JsonSerializerSettings Json = new() { Converters = { new StringEnumConverter() } };
    private static RuntimeBindingCatalog Catalog()
    {
        var catalog = new RuntimeBindingCatalog { Runtime = HelperRuntimeKind.UnityMono, Modules = [new() { RelativePath = "Fixture.exe", Sha256 = new string('A', 64) }] };
        foreach (var type in new[] { typeof(Game), typeof(Player) })
        {
            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                catalog.Members.Add(new() { Module = type.Assembly.GetName().Name + ".dll", DeclaringType = type.FullName!, Name = field.Name, Kind = RuntimeMemberKind.Field,
                    IsStatic = field.IsStatic, IsReadOnly = field.IsInitOnly, ValueType = RuntimeReflectionEngine.TypeName(field.FieldType), MetadataToken = field.MetadataToken });
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                catalog.Members.Add(new() { Module = type.Assembly.GetName().Name + ".dll", DeclaringType = type.FullName!, Name = method.Name, Kind = RuntimeMemberKind.Method,
                    IsStatic = method.IsStatic, ValueType = RuntimeReflectionEngine.TypeName(method.ReturnType), MetadataToken = method.MetadataToken,
                    ParameterTypes = method.GetParameters().Select(parameter => RuntimeReflectionEngine.TypeName(parameter.ParameterType)).ToList() });
        }
        foreach (var member in catalog.Members) member.Id = HelperRuntimeValidation.MemberId(member);
        catalog.BindingId = HelperRuntimeValidation.BindingId(catalog); return catalog;
    }
    private static string Member(RuntimeBindingCatalog catalog, string name, params string[] arguments) => catalog.Members.Single(member => member.Name == name && member.ParameterTypes.SequenceEqual(arguments)).Id;
    private static RuntimeTarget PlayerPath(RuntimeBindingCatalog catalog) => new() { Path = [new() { MemberId = Member(catalog, "Players") }, new() { IndexMemberId = Member(catalog, "Current") }] };
    private static RuntimeMemberRequest Request(RuntimeBindingCatalog catalog, RuntimeMemberOperation operation, string member = "", RuntimeTarget? target = null, params RuntimeValue[] values) =>
        new() { BindingId = catalog.BindingId, Operation = operation, MemberId = member, Target = target, Arguments = values.ToList() };

    [Fact]
    public void Binding_preflight_checks_all_used_signatures_without_running_game_code()
    {
        Game.Reset();
        var catalog = Catalog();
        catalog.Members = catalog.Members.Where(member => member.Name is "Score" or "Add" or "ReadonlyValue").ToList();
        catalog.BindingId = HelperRuntimeValidation.BindingId(catalog);
        var engine = new RuntimeReflectionEngine([catalog], validateGameContext: _ => throw new Exception("Gameplay context must not run during metadata validation."));
        engine.BindCurrentThread();
        Assert.True(engine.Execute(Guid.NewGuid(), Request(catalog, RuntimeMemberOperation.ValidateBindings), () => { }).Success);
        Assert.Equal(10, Game.Players[0].Score);
        Assert.Equal(0, Game.Players[0].LastThread);

        var invalid = Request(catalog, RuntimeMemberOperation.ValidateBindings, target: new() { Handle = "unexpected" });
        Assert.Throws<ArgumentException>(() => engine.Execute(Guid.NewGuid(), invalid, () => { }));
        Assert.Throws<OperationCanceledException>(() => engine.Execute(Guid.NewGuid(), Request(catalog, RuntimeMemberOperation.ValidateBindings), () => throw new OperationCanceledException()));
    }

    [Theory]
    [InlineData("token")]
    [InlineData("type")]
    [InlineData("readonly")]
    [InlineData("missing")]
    public void Binding_preflight_refuses_changed_dependencies_before_any_game_action(string change)
    {
        Game.Reset();
        var catalog = Catalog();
        var field = catalog.Members.Single(member => member.Name == "Score");
        catalog.Members = [field];
        if (change == "token") field.MetadataToken++;
        if (change == "type") field.ValueType = "System.Int64";
        if (change == "readonly") field.IsReadOnly = true;
        if (change == "missing") field.Name = "RemovedScore";
        field.Id = HelperRuntimeValidation.MemberId(field); catalog.BindingId = HelperRuntimeValidation.BindingId(catalog);
        var engine = new RuntimeReflectionEngine([catalog]); engine.BindCurrentThread();
        Assert.ThrowsAny<Exception>(() => engine.Execute(Guid.NewGuid(), Request(catalog, RuntimeMemberOperation.ValidateBindings), () => { }));
        Assert.Equal(10, Game.Players[0].Score);
        Assert.Equal(0, Game.Players[0].LastThread);
    }

    [Fact]
    public async Task Incremental_catalog_registration_keeps_handles_and_accepts_more_than_32_subsets_atomically()
    {
        Game.Reset(); var original = Catalog(); using var server = new HelperRuntimeServer([original]);
        string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.RuntimeRegistration", Guid.NewGuid().ToString("N"));
        string bindings = Path.Combine(root, "bindings"); Directory.CreateDirectory(bindings);
        using var cancellation = new CancellationTokenSource();
        Exception? pumpError = null;
        var pump = new Thread(() => { try { while (!cancellation.IsCancellationRequested) { server.Pump(); Thread.Sleep(2); } } catch (Exception error) { pumpError = error; } }) { IsBackground = true };
        pump.Start();
        try
        {
            using var process = Process.GetCurrentProcess(); Guid lease = Guid.NewGuid();
            Task<Client.RuntimeMemberResult> Call(RuntimeMemberRequest request) => Client.HelperRuntimeClient.ExecuteAsync(process.Id,
                process.StartTime.ToUniversalTime().Ticks, lease,
                System.Text.Json.JsonSerializer.Deserialize<Client.RuntimeMemberRequest>(JsonConvert.SerializeObject(request, Json), Client.JsonDefaults.Options)!);
            var reference = await Call(Request(original, RuntimeMemberOperation.ResolveObject, target: PlayerPath(original)));
            Assert.True(reference.Success, reference.Message); Assert.NotEmpty(reference.Value!.Handle);
            var handle = new RuntimeTarget { Handle = reference.Value.Handle };
            var completion = server.Completion;

            RuntimeBindingCatalog WriteSubset(int index, bool malformed = false)
            {
                string module = "subset-" + index + ".dat"; byte[] bytes = BitConverter.GetBytes(index); File.WriteAllBytes(Path.Combine(root, module), bytes);
                var catalog = new RuntimeBindingCatalog { Runtime = HelperRuntimeKind.UnityMono,
                    Modules = [new RuntimeModuleIdentity { RelativePath = module, Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) }],
                    Members = [JsonConvert.DeserializeObject<RuntimeMemberDescriptor>(JsonConvert.SerializeObject(original.Members.Single(member => member.Name == "Score")))!] };
                catalog.BindingId = HelperRuntimeValidation.BindingId(catalog);
                if (malformed) catalog.Members[0].Name = "Tampered";
                File.WriteAllText(Path.Combine(bindings, catalog.BindingId + ".runtime.json"), JsonConvert.SerializeObject(catalog, Json));
                return catalog;
            }
            for (int i = 0; i < 40; i++) WriteSubset(i);
            server.AddBindingsFromDirectory(bindings, root, HelperRuntimeKind.UnityMono);
            Assert.Equal(41, server.BindingIds.Count); Assert.Same(completion, server.Completion);
            var read = await Call(Request(original, RuntimeMemberOperation.ReadField, Member(original, "Score"), handle));
            Assert.True(read.Success, read.Message); Assert.Equal("10", read.Value!.Text); Assert.Equal(reference.RuntimeSession, read.RuntimeSession);
            server.AddBindingsFromDirectory(bindings, root, HelperRuntimeKind.UnityMono);
            Assert.Equal(41, server.BindingIds.Count);

            var validNew = WriteSubset(40); WriteSubset(41, malformed: true);
            Assert.ThrowsAny<Exception>(() => server.AddBindingsFromDirectory(bindings, root, HelperRuntimeKind.UnityMono));
            Assert.Equal(41, server.BindingIds.Count);
            Assert.False((await Call(Request(validNew, RuntimeMemberOperation.Describe))).Success);
            Assert.True((await Call(Request(original, RuntimeMemberOperation.ReadField, Member(original, "Score"), handle))).Success);
            Assert.False(server.Completion.IsCompleted);
        }
        finally
        {
            cancellation.Cancel(); pump.Join(3000);
            string actual = Path.GetFullPath(root), parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.RuntimeRegistration"));
            if (Path.GetDirectoryName(actual) == parent && Directory.Exists(actual)) Directory.Delete(actual, true);
        }
        Assert.Null(pumpError);
    }

    [Fact]
    public void Exact_fields_methods_dynamic_player_and_key_paths_run_on_dispatcher()
    {
        Game.Reset(); var catalog = Catalog(); var engine = new RuntimeReflectionEngine([catalog]); Guid lease = Guid.NewGuid();
        var read = Request(catalog, RuntimeMemberOperation.ReadField, Member(catalog, "Score"), PlayerPath(catalog));
        Assert.Throws<InvalidOperationException>(() => engine.Execute(lease, read, () => { }));
        engine.BindCurrentThread();
        Assert.Equal(10, engine.Execute(lease, read, () => { }).Value!.Get<int>());
        Game.Current = 1;
        Assert.Equal(20, engine.Execute(lease, read, () => { }).Value!.Get<int>());
        var set = Request(catalog, RuntimeMemberOperation.WriteField, Member(catalog, "Score"), PlayerPath(catalog), RuntimeValue.From(45));
        Assert.Equal(45, engine.Execute(lease, set, () => { }).Value!.Get<int>()); Assert.Equal(45, Game.Players[1].Score);
        var key = new RuntimeTarget { Path = [new() { MemberId = Member(catalog, "Players") }, new() { KeyMemberId = Member(catalog, "Key"), KeyValue = RuntimeValue.From("first") }] };
        var invoke = Request(catalog, RuntimeMemberOperation.InvokeMethod, Member(catalog, "Add", "System.Int32"), key, RuntimeValue.From(7));
        Assert.Equal(17, engine.Execute(lease, invoke, () => { }).Value!.Get<int>());
        Assert.Equal(Thread.CurrentThread.ManagedThreadId, Game.Players[0].LastThread);
        var wrong = Request(catalog, RuntimeMemberOperation.InvokeMethod, Member(catalog, "Add", "System.Int32"), key, RuntimeValue.From("7"));
        Assert.Throws<ArgumentException>(() => engine.Execute(lease, wrong, () => { }));
        var readonlyField = Request(catalog, RuntimeMemberOperation.WriteField, Member(catalog, "ReadonlyValue"), key, RuntimeValue.From(9));
        Assert.Throws<InvalidOperationException>(() => engine.Execute(lease, readonlyField, () => { }));
        Game.Players[1].Key = "first";
        Assert.Throws<InvalidOperationException>(() => engine.Execute(lease, invoke, () => { }));
    }

    [Fact]
    public void References_are_typed_leased_composable_and_explicitly_released()
    {
        Game.Reset(); var catalog = Catalog(); var engine = new RuntimeReflectionEngine([catalog]); engine.BindCurrentThread(); Guid lease = Guid.NewGuid();
        var reference = engine.Execute(lease, Request(catalog, RuntimeMemberOperation.ResolveObject, target: PlayerPath(catalog)), () => { }).Value!;
        Assert.NotEmpty(reference.Handle);
        var target = new RuntimeTarget { Handle = reference.Handle };
        Assert.Equal(10, engine.Execute(lease, Request(catalog, RuntimeMemberOperation.ReadField, Member(catalog, "Score"), target), () => { }).Value!.Get<int>());
        Assert.Throws<InvalidOperationException>(() => engine.Execute(Guid.NewGuid(), Request(catalog, RuntimeMemberOperation.ReadField, Member(catalog, "Score"), target), () => { }));
        var owned = Request(catalog, RuntimeMemberOperation.InvokeMethod, Member(catalog, "CopyScore", typeof(Player).FullName!), target, reference);
        Assert.Equal(10, engine.Execute(lease, owned, () => { }).Value!.Get<int>());
        engine.Execute(lease, Request(catalog, RuntimeMemberOperation.ReleaseHandles), () => { });
        Assert.Throws<InvalidOperationException>(() => engine.Execute(lease, Request(catalog, RuntimeMemberOperation.ReadField, Member(catalog, "Score"), target), () => { }));
        var page = engine.Execute(lease, Request(catalog, RuntimeMemberOperation.BrowseCollection, target: new() { Path = [new() { MemberId = Member(catalog, "Players") }] }), () => { });
        Assert.Equal(2, page.Total); Assert.Equal(2, page.Items.Count);
        var composed = new RuntimeTarget { Handle = page.Items[0].Handle, Path = [new() { MemberId = Member(catalog, "Values") }, new() { Index = 1 }] };
        Assert.Equal(2, engine.Execute(lease, Request(catalog, RuntimeMemberOperation.ResolveObject, target: composed), () => { }).Value!.Get<int>());
    }

    [Fact]
    public void An_object_typed_slot_keeps_its_box_identity_when_passed_as_a_reference()
    {
        var catalog = Catalog(); var engine = new RuntimeReflectionEngine([catalog]); engine.BindCurrentThread();
        Guid lease = Guid.NewGuid();
        var box = engine.Execute(lease, Request(catalog, RuntimeMemberOperation.ReadField, Member(catalog, "Box")), () => { }).Value!;
        Assert.NotEmpty(box.Handle);
        var payload = engine.Execute(lease, Request(catalog, RuntimeMemberOperation.ResolveObject, target: new() { Handle = box.Handle }), () => { }).Value!;
        Assert.Empty(payload.Handle); Assert.Equal(42, payload.Get<int>());
        var use = Request(catalog, RuntimeMemberOperation.InvokeMethod, Member(catalog, "SameBox", "System.Object"), values: [box]);
        Assert.True(engine.Execute(lease, use, () => { }).Value!.Get<bool>());
        Assert.Throws<InvalidOperationException>(() => engine.Execute(Guid.NewGuid(), use, () => { }));
    }

    [Fact]
    public void A_null_reference_cannot_restart_the_path_at_a_different_static_root()
    {
        Game.Reset(); var catalog = Catalog(); var engine = new RuntimeReflectionEngine([catalog]); engine.BindCurrentThread();
        var path = new RuntimeTarget { Path = [new() { MemberId = Member(catalog, "MissingPlayer") },
            new() { MemberId = Member(catalog, "Players") }, new() { Index = 1 }] };
        var write = Request(catalog, RuntimeMemberOperation.WriteField, Member(catalog, "Score"), path, RuntimeValue.From(42));
        Assert.Throws<ArgumentException>(() => engine.Execute(Guid.NewGuid(), write, () => { }));
        Assert.Equal(20, Game.Players[1].Score);
    }

    [Fact]
    public void Changed_signature_and_catalog_tampering_are_refused()
    {
        Game.Reset(); var catalog = Catalog(); catalog.Members[0].Name = "Different";
        Assert.Throws<ArgumentException>(() => new RuntimeReflectionEngine([catalog]));
        catalog = Catalog(); var method = catalog.Members.Single(item => item.Name == "Add" && item.ParameterTypes[0] == "System.Int32");
        method.MetadataToken++; method.Id = HelperRuntimeValidation.MemberId(method); catalog.BindingId = HelperRuntimeValidation.BindingId(catalog);
        var engine = new RuntimeReflectionEngine([catalog]); engine.BindCurrentThread();
        Assert.Throws<MissingMethodException>(() => engine.Execute(Guid.NewGuid(), Request(catalog, RuntimeMemberOperation.InvokeMethod, method.Id, PlayerPath(catalog), RuntimeValue.From(1)), () => { }));
        var invalid = new RuntimePathStep { MemberId = new string('A', 64), Index = 0 };
        Assert.Throws<ArgumentException>(() => HelperRuntimeValidation.Validate(Request(catalog, RuntimeMemberOperation.ResolveObject, target: new() { Path = [invalid] })));
    }

    [Fact]
    public void Scalar_collection_writes_are_bounded_typed_and_read_back()
    {
        Game.Reset(); var catalog = Catalog(); var engine = new RuntimeReflectionEngine([catalog]); engine.BindCurrentThread(); Guid lease = Guid.NewGuid();
        var target = PlayerPath(catalog); target.Path.Add(new() { MemberId = Member(catalog, "Values") });
        var write = Request(catalog, RuntimeMemberOperation.WriteCollectionItem, target: target, values: [RuntimeValue.From(42)]); write.Offset = 1;
        Assert.Equal(42, engine.Execute(lease, write, () => { }).Value!.Get<int>()); Assert.Equal(42, Game.Players[0].Values[1]);
        write.Offset = 3; Assert.Throws<IndexOutOfRangeException>(() => engine.Execute(lease, write, () => { }));
        write.Offset = 1; write.Arguments = [RuntimeValue.From("wrong")]; Assert.Throws<ArgumentException>(() => engine.Execute(lease, write, () => { }));
        Assert.Equal(42, Game.Players[0].Values[1]);
        write.Target = new() { Path = [new() { MemberId = Member(catalog, "Numbers") }] }; write.Arguments = [RuntimeValue.From(17)];
        Assert.Equal(17, engine.Execute(lease, write, () => { }).Value!.Get<int>()); Assert.Equal(17, Game.Numbers[1]);
    }

    [Fact]
    public void Async_void_is_rejected_before_any_body_executes()
    {
        Game.Reset(); var catalog = Catalog(); var engine = new RuntimeReflectionEngine([catalog]); engine.BindCurrentThread();
        Assert.Throws<NotSupportedException>(() => engine.Execute(Guid.NewGuid(),
            Request(catalog, RuntimeMemberOperation.InvokeMethod, Member(catalog, "AsyncVoid"), PlayerPath(catalog)), () => { }));
        Assert.Equal(10, Game.Players[0].Score);
    }

    [Theory]
    [InlineData("Vector2", "x,y")]
    [InlineData("Vector3", "x,y,z")]
    [InlineData("Vector4", "x,y,z,w")]
    [InlineData("Rotation", "x,y,z,w")]
    [InlineData("XnaVector", "X,Y")]
    public void Vector_serializers_require_exact_finite_components_and_roundtrip(string fieldName, string keys)
    {
        var catalog = Catalog(); var engine = new RuntimeReflectionEngine([catalog]); engine.BindCurrentThread(); Guid lease = Guid.NewGuid();
        var field = catalog.Members.Single(member => member.Name == fieldName);
        var value = new RuntimeValue { TypeName = field.ValueType, Components = keys.Split(',').ToDictionary(key => key, _ => "2.5") };
        var write = Request(catalog, RuntimeMemberOperation.WriteField, field.Id, values: [value]);
        var result = engine.Execute(lease, write, () => { }).Value!;
        Assert.Equal(value.TypeName, result.TypeName); Assert.Equal(value.Components, result.Components);
        var read = Request(catalog, RuntimeMemberOperation.ReadField, field.Id);
        Assert.Equal(value.Components, engine.Execute(lease, read, () => { }).Value!.Components);
        string first = keys.Split(',')[0]; value.Components[first] = "NaN";
        Assert.Throws<ArgumentException>(() => engine.Execute(lease, write, () => { }));
        Assert.All(engine.Execute(lease, read, () => { }).Value!.Components.Values, item => Assert.Equal("2.5", item));
        value.Components.Remove(first); Assert.Throws<ArgumentException>(() => engine.Execute(lease, write, () => { }));
        value.Components["unknown"] = "1"; Assert.Throws<ArgumentException>(() => engine.Execute(lease, write, () => { }));
    }

    [Fact]
    public void Small_value_structs_roundtrip_by_field_name()
    {
        var catalog = Catalog(); var engine = new RuntimeReflectionEngine([catalog]); engine.BindCurrentThread(); Guid lease = Guid.NewGuid();
        var id = catalog.Members.Single(member => member.Name == "Id");
        var write = Request(catalog, RuntimeMemberOperation.WriteField, id.Id, values: [new RuntimeValue { TypeName = id.ValueType, Components = new() { ["data"] = "4294967295" } }]);
        Assert.Equal("4294967295", engine.Execute(lease, write, () => { }).Value!.Components["data"]);
        Assert.Equal(uint.MaxValue, Game.Id.data);
        var spot = catalog.Members.Single(member => member.Name == "Spot");
        var value = new RuntimeValue { TypeName = spot.ValueType, Components = new() { ["x"] = "1.5", ["y"] = "-2", ["valid"] = "true" } };
        var set = Request(catalog, RuntimeMemberOperation.WriteField, spot.Id, values: [value]);
        Assert.Equal(value.Components, engine.Execute(lease, set, () => { }).Value!.Components);
        Assert.Equal(1.5f, Game.Spot.x); Assert.True(Game.Spot.valid);
        value.Components["x"] = "NaN"; Assert.Throws<ArgumentException>(() => engine.Execute(lease, set, () => { }));
        value.Components.Remove("x"); Assert.Throws<ArgumentException>(() => engine.Execute(lease, set, () => { }));
        Assert.Equal(1.5f, Game.Spot.x);
    }

    [Fact]
    public async Task Real_pipe_client_handles_types_and_disconnect_cancels_queued_method()
    {
        Game.Reset(); var catalog = Catalog(); using var server = new HelperRuntimeServer([catalog]);
        using var cancellation = new CancellationTokenSource(); using var pumping = new ManualResetEventSlim(true);
        Exception? pumpError = null;
        var thread = new Thread(() => { try { while (!cancellation.IsCancellationRequested) { if (pumping.IsSet) server.Pump(); Thread.Sleep(2); } } catch (Exception error) { pumpError = error; } }) { IsBackground = true };
        thread.Start();
        try
        {
            using var process = Process.GetCurrentProcess(); long started = process.StartTime.ToUniversalTime().Ticks; Guid lease = Guid.NewGuid();
            Task<Client.RuntimeMemberResult> Call(RuntimeMemberRequest request, CancellationToken token = default) => Client.HelperRuntimeClient.ExecuteAsync(process.Id, started, lease,
                System.Text.Json.JsonSerializer.Deserialize<Client.RuntimeMemberRequest>(JsonConvert.SerializeObject(request, Json), Client.JsonDefaults.Options)!, token);
            var result = await Call(Request(catalog, RuntimeMemberOperation.InvokeMethod, Member(catalog, "Add", "System.Int32"), PlayerPath(catalog), RuntimeValue.From(5)));
            Assert.True(result.Success, result.Message); Assert.Equal("15", result.Value!.Text); Assert.Equal(thread.ManagedThreadId, Game.Players[0].LastThread);
            var vector = new RuntimeValue { TypeName = "Microsoft.Xna.Framework.Vector2", Components = new() { ["X"] = "3.5", ["Y"] = "7" } };
            result = await Call(Request(catalog, RuntimeMemberOperation.WriteField, Member(catalog, "XnaVector"), values: [vector]));
            Assert.True(result.Success, result.Message); Assert.Equal("3.5", result.Value!.Components["X"]); Assert.Equal("7", result.Value.Components["Y"]);
            pumping.Reset(); await Task.Delay(50);
            using (var stop = new CancellationTokenSource(150))
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call(Request(catalog, RuntimeMemberOperation.InvokeMethod, Member(catalog, "Add", "System.Int32"), PlayerPath(catalog), RuntimeValue.From(100)), stop.Token));
            pumping.Set(); await Task.Delay(100);
            result = await Call(Request(catalog, RuntimeMemberOperation.ReadField, Member(catalog, "Score"), PlayerPath(catalog)));
            Assert.Equal("15", result.Value!.Text);
        }
        finally { cancellation.Cancel(); thread.Join(2000); }
        Assert.Null(pumpError);
    }

    [Fact]
    public async Task Lost_response_after_method_started_never_replays_and_releases_lease_handles()
    {
        Game.Reset(); SlowStarted.Reset(); SlowContinue.Reset();
        var catalog = Catalog(); using var server = new HelperRuntimeServer([catalog]);
        using var cancellation = new CancellationTokenSource();
        Exception? pumpError = null;
        var thread = new Thread(() => { try { while (!cancellation.IsCancellationRequested) { server.Pump(); Thread.Sleep(2); } } catch (Exception error) { pumpError = error; } }) { IsBackground = true };
        thread.Start();
        try
        {
            using var process = Process.GetCurrentProcess(); long started = process.StartTime.ToUniversalTime().Ticks; Guid lease = Guid.NewGuid();
            Task<Client.RuntimeMemberResult> Call(RuntimeMemberRequest request, CancellationToken token = default) => Client.HelperRuntimeClient.ExecuteAsync(process.Id, started, lease,
                System.Text.Json.JsonSerializer.Deserialize<Client.RuntimeMemberRequest>(JsonConvert.SerializeObject(request, Json), Client.JsonDefaults.Options)!, token);
            var reference = await Call(Request(catalog, RuntimeMemberOperation.ResolveObject, target: PlayerPath(catalog)));
            Assert.True(reference.Success, reference.Message); Assert.NotEmpty(reference.Value!.Handle);
            // Successful RPC connection closure must preserve handles for the rest of the script.
            var handle = new RuntimeTarget { Handle = reference.Value.Handle };
            Assert.True((await Call(Request(catalog, RuntimeMemberOperation.ReadField, Member(catalog, "Score"), handle))).Success);
            using var stop = new CancellationTokenSource();
            var call = Call(Request(catalog, RuntimeMemberOperation.InvokeMethod, Member(catalog, "SlowAdd", "System.Int32"), handle, RuntimeValue.From(5)), stop.Token);
            Assert.True(await Task.Run(() => SlowStarted.Wait(3000)), "The fixture method did not start.");
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            SlowContinue.Set();
            var read = await Call(Request(catalog, RuntimeMemberOperation.ReadField, Member(catalog, "Score"), PlayerPath(catalog)));
            Assert.True(read.Success, read.Message); Assert.Equal("15", read.Value!.Text);
            var stale = await Call(Request(catalog, RuntimeMemberOperation.ReadField, Member(catalog, "Score"), handle));
            Assert.False(stale.Success); Assert.Contains("expired", stale.Message);
            Assert.Equal(15, Game.Players[0].Score);
        }
        finally { SlowContinue.Set(); cancellation.Cancel(); thread.Join(3000); }
        Assert.Null(pumpError);
    }

    [Fact]
    public async Task Queued_request_cannot_execute_after_its_deadline()
    {
        Game.Reset(); var catalog = Catalog(); using var server = new HelperRuntimeServer([catalog]);
        using var process = Process.GetCurrentProcess();
        using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", server.PipeName, System.IO.Pipes.PipeDirection.InOut,
            System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(2000);
        var wire = new HelperRuntimeWireRequest { RequestId = Guid.NewGuid(), LeaseId = Guid.NewGuid(), ProcessId = process.Id,
            ProcessStartTimeUtcTicks = process.StartTime.ToUniversalTime().Ticks, DeadlineUtcTicks = DateTime.UtcNow.AddMilliseconds(250).Ticks,
            Request = Request(catalog, RuntimeMemberOperation.InvokeMethod, Member(catalog, "Add", "System.Int32"), PlayerPath(catalog), RuntimeValue.From(100)) };
        byte[] payload = System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(wire, Json) + "\n");
        await pipe.WriteAsync(payload); await pipe.FlushAsync();
        using var reader = new StreamReader(pipe);
        string? responseText = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.NotNull(responseText);
        var response = JsonConvert.DeserializeObject<HelperRuntimeWireResponse>(responseText!, Json)!;
        Assert.False(response.Result!.Success); Assert.Contains("deadline", response.Result.Message);
        server.Pump();
        Assert.Equal(10, Game.Players[0].Score);
    }

    public static class Game
    {
        public static Player[] Players = [];
        public static readonly object Box = 42;
        public static bool SameBox(object value) => ReferenceEquals(Box, value);
        public static readonly Player? MissingPlayer = null;
        public static int Current;
        public static int[] Numbers = [1, 2, 3];
        public static UnityEngine.Vector2 Vector2;
        public static UnityEngine.Vector3 Vector3;
        public static UnityEngine.Vector4 Vector4;
        public static UnityEngine.Quaternion Rotation;
        public static Microsoft.Xna.Framework.Vector2 XnaVector;
        public static ObjectId Id;
        public static Placement Spot;
        public static void Reset() { Players = [new() { Key = "first", Score = 10 }, new() { Key = "second", Score = 20 }]; Current = 0; }
    }
    public struct ObjectId { public uint data; }
    public struct Placement { public float x, y; public bool valid; }
    public sealed class Player
    {
        public int Score;
        public string Key = "";
        public readonly int ReadonlyValue = 5;
        public int LastThread;
        public List<int> Values = [1, 2, 3];
        public int Add(int value) { LastThread = Thread.CurrentThread.ManagedThreadId; return Score += value; }
        public int SlowAdd(int value) { SlowStarted.Set(); if (!SlowContinue.Wait(3000)) throw new TimeoutException("Fixture wait expired."); return Score += value; }
        public async void AsyncVoid() { Score = 1000; await Task.Yield(); }
        public string Add(string value) => value;
        public int CopyScore(Player other) => other.Score;
    }
}
