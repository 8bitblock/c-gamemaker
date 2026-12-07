using System.Reflection;
using TrainerStudio.Core;
using TrainerStudio.HelperRuntime;
using Xunit;

namespace TrainerStudio.HelperRuntimeTests;

public sealed class PersistentFieldTests
{
    [Fact]
    public void Rule_survives_script_end_and_repeated_resets_without_accumulating()
    {
        var f = new Fixture(); Guid lease = Guid.NewGuid();
        f.Set("Range", 15, lease);
        f.Engine.Execute(lease, new() { BindingId = f.Catalog.BindingId, Operation = RuntimeMemberOperation.ReleaseHandles }, () => { });
        for (int i = 0; i < 5; i++)
        {
            f.Reset(Game.Players[0]); Game.Players[0].Range += 3;
            Assert.Equal(18, Game.Players[0].Range);
            f.Reset(Game.Players[1]); Assert.Equal(0, Game.Players[1].Range);
        }
        f.Set("Range", 20, Guid.NewGuid());
        Assert.Single(f.Hooks.Rules);
        f.Reset(Game.Players[0]); Assert.Equal(20, Game.Players[0].Range);
        f.Clear("Range"); f.Reset(Game.Players[0]);
        Assert.Equal(0, Game.Players[0].Range); Assert.Empty(f.Hooks.Rules);
    }

    [Fact]
    public void Rule_resolves_current_player_again_and_off_only_removes_selected_field()
    {
        var f = new Fixture();
        f.Set("Range", 15, Guid.NewGuid()); f.Set("Other", 42, Guid.NewGuid());
        Game.Current = 1; f.Reset(Game.Players[0]); Assert.Equal(0, Game.Players[0].Range);
        f.Reset(Game.Players[1]); Assert.Equal(15, Game.Players[1].Range); Assert.Equal(42, Game.Players[1].Other);
        Game.Players[1] = new(); f.Reset(Game.Players[1]); Assert.Equal(15, Game.Players[1].Range);
        f.Clear("Range"); f.Reset(Game.Players[1]);
        Assert.Equal(0, Game.Players[1].Range); Assert.Equal(42, Game.Players[1].Other);
        // Leaving a world must not strand the Off operation behind player lookup.
        Game.Players = []; f.InWorld = false; f.Clear("Other"); Assert.Empty(f.Hooks.Rules);
    }

    [Fact]
    public void Callback_skips_wrong_thread_and_unavailable_game_context()
    {
        var f = new Fixture(); f.Set("Range", 15, Guid.NewGuid());
        f.InWorld = false; f.Reset(Game.Players[0]); Assert.Equal(0, Game.Players[0].Range);
        f.InWorld = true;
        var thread = new Thread(() => f.Reset(Game.Players[0])); thread.Start(); Assert.True(thread.Join(3000));
        Assert.Equal(0, Game.Players[0].Range);
        f.Reset(Game.Players[0]); Assert.Equal(15, Game.Players[0].Range);
    }

    [Fact]
    public void Cancelled_registration_restores_previous_rule_and_abandoned_lease_is_removed()
    {
        var f = new Fixture(); Guid accepted = Guid.NewGuid(), abandoned = Guid.NewGuid();
        f.Set("Range", 15, accepted);
        bool cancelled = false; f.Hooks.OnRegister = () => cancelled = true;
        Assert.Throws<OperationCanceledException>(() => f.Set("Range", 99, Guid.NewGuid(), () => { if (cancelled) throw new OperationCanceledException(); }));
        f.Hooks.OnRegister = null; f.Reset(Game.Players[0]); Assert.Equal(15, Game.Players[0].Range);
        f.Set("Other", 8, abandoned); f.Engine.AbandonLease(abandoned);
        f.Reset(Game.Players[0]); Assert.Equal(15, Game.Players[0].Range); Assert.Equal(0, Game.Players[0].Other);
        f.Engine.ClearPersistentRules(); f.Reset(Game.Players[0]); Assert.Equal(0, Game.Players[0].Range);
    }

    [Fact]
    public void Worker_heartbeat_pauses_resumes_and_detaches_only_its_own_rules()
    {
        var f = new Fixture(); Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        f.Set("Range", 15, first); f.Set("Other", 9, second);
        var pulse = new RuntimeMemberRequest { BindingId = f.Catalog.BindingId, Operation = RuntimeMemberOperation.RefreshAfterMethods, Arguments = [RuntimeValue.From(false)] };
        Assert.Equal(1, f.Engine.Execute(first, pulse, () => { }).Total);
        f.Reset(Game.Players[0]); Assert.Equal(0, Game.Players[0].Range); Assert.Equal(9, Game.Players[0].Other);
        pulse.Arguments = [RuntimeValue.From(true)]; f.Engine.Execute(first, pulse, () => { });
        f.Reset(Game.Players[0]); Assert.Equal(15, Game.Players[0].Range);
        f.Engine.Execute(first, new() { BindingId = f.Catalog.BindingId, Operation = RuntimeMemberOperation.ClearAfterMethods }, () => { });
        f.Reset(Game.Players[0]); Assert.Equal(0, Game.Players[0].Range); Assert.Equal(9, Game.Players[0].Other);
    }

    [Fact]
    public void Lost_worker_heartbeat_stops_writes_and_expired_hooks_are_removed()
    {
        var f = new Fixture(); f.Set("Range", 15, Guid.NewGuid());
        f.Reset(Game.Players[0]); Assert.Equal(15, Game.Players[0].Range);
        Thread.Sleep(5200);
        f.Reset(Game.Players[0]); Assert.Equal(0, Game.Players[0].Range);
        f.Engine.CleanupExpiredHandles(); Assert.Empty(f.Hooks.Rules);
    }

    [Fact]
    public void Invalid_fields_handles_and_methods_never_register()
    {
        var f = new Fixture();
        Assert.Throws<InvalidOperationException>(() => f.Set("Readonly", 15, Guid.NewGuid()));
        Assert.Throws<InvalidOperationException>(() => f.Set("Name", 15, Guid.NewGuid()));
        var request = f.Request("Range", RuntimeMemberOperation.SetAfterMethod); request.Arguments = [RuntimeValue.From(15)];
        request.Target = new() { Handle = "stale" };
        Assert.Throws<ArgumentException>(() => f.Engine.Execute(Guid.NewGuid(), request, () => { }));
        request.Target = f.Target(); request.HookMemberId = f.Member("NotVoid");
        Assert.Throws<ArgumentException>(() => f.Engine.Execute(Guid.NewGuid(), request, () => { }));
        Assert.Empty(f.Hooks.Rules);
    }

    [Fact]
    public void Invalid_persistent_target_is_rejected_without_null_reference_errors()
    {
        var f = new Fixture(); var request = f.Request("Range", RuntimeMemberOperation.ClearAfterMethod);
        request.Target!.Path = null!;
        Assert.Throws<ArgumentException>(() => HelperRuntimeValidation.Validate(request));
        request.Target = null;
        Assert.Throws<ArgumentException>(() => HelperRuntimeValidation.Validate(request));
    }

    [Fact]
    public void Static_field_rule_follows_only_the_selected_instance_and_clears_without_a_player()
    {
        var f = new Fixture(); Guid lease = Guid.NewGuid();
        f.Set("SharedRange", 25, lease);
        Assert.Equal(5, Player.SharedRange);
        f.Engine.Execute(lease, new() { BindingId = f.Catalog.BindingId, Operation = RuntimeMemberOperation.ReleaseHandles }, () => { });
        for (int i = 0; i < 100; i++) f.Reset(Game.Players[0]);
        Assert.Equal(25, Player.SharedRange);
        Player.SharedRange = 9; f.Reset(Game.Players[1]); Assert.Equal(9, Player.SharedRange);
        var previous = Game.Players[0]; Game.Players[0] = new();
        f.Reset(previous); Assert.Equal(9, Player.SharedRange);
        f.Reset(Game.Players[0]); Assert.Equal(25, Player.SharedRange);
        f.Set("SharedRange", 30, Guid.NewGuid()); f.Reset(Game.Players[0]);
        Assert.Equal(30, Player.SharedRange); Assert.Single(f.Hooks.Rules);
        f.InWorld = false; f.Reset(Game.Players[0]); Assert.Equal(5, Player.SharedRange);
        var selected = Game.Players[0]; Game.Players = []; f.Clear("SharedRange");
        Assert.Empty(f.Hooks.Rules);
        Game.Players = [selected]; f.InWorld = true; f.Reset(selected); Assert.Equal(5, Player.SharedRange);
    }

    [Fact]
    public void Static_field_rule_uses_existing_pause_and_disconnect_lifetime()
    {
        var f = new Fixture(); Guid lease = Guid.NewGuid(); f.Set("SharedRange", 25, lease);
        var pulse = new RuntimeMemberRequest { BindingId = f.Catalog.BindingId, Operation = RuntimeMemberOperation.RefreshAfterMethods, Arguments = [RuntimeValue.From(false)] };
        f.Engine.Execute(lease, pulse, () => { }); f.Reset(Game.Players[0]); Assert.Equal(5, Player.SharedRange);
        pulse.Arguments = [RuntimeValue.From(true)]; f.Engine.Execute(lease, pulse, () => { });
        f.Reset(Game.Players[0]); Assert.Equal(25, Player.SharedRange);
        f.Engine.AbandonLease(lease); f.Reset(Game.Players[0]); Assert.Equal(5, Player.SharedRange);
        Assert.Empty(f.Hooks.Rules);
    }

    [Fact]
    public void Static_rule_rejects_another_declaring_type_and_does_not_change_normal_static_access()
    {
        var f = new Fixture();
        Assert.Throws<ArgumentException>(() => f.Set("Current", 1, Guid.NewGuid()));
        Assert.Throws<ArgumentException>(() => f.Clear("Current"));
        Assert.Empty(f.Hooks.Rules); Assert.Equal(0, Game.Current);
        var request = f.Request("SharedRange", RuntimeMemberOperation.WriteField);
        request.HookMemberId = ""; request.Arguments = [RuntimeValue.From(12)];
        Assert.Throws<ArgumentException>(() => f.Engine.Execute(Guid.NewGuid(), request, () => { }));
        Assert.Equal(5, Player.SharedRange);
        request.Target = null; f.Engine.Execute(Guid.NewGuid(), request, () => { }); Assert.Equal(12, Player.SharedRange);
        request.Operation = RuntimeMemberOperation.ReadField; request.Arguments = [];
        Assert.Equal("12", f.Engine.Execute(Guid.NewGuid(), request, () => { }).Value!.Text);
    }

    private sealed class Fixture
    {
        public readonly RuntimeBindingCatalog Catalog;
        public readonly RuntimeReflectionEngine Engine;
        public readonly Hooks Hooks = new();
        public bool InWorld = true;
        public Fixture()
        {
            Game.Players = [new(), new()]; Game.Current = 0; Player.SharedRange = 5;
            Catalog = new() { Runtime = HelperRuntimeKind.ClrFramework, Modules = [new() { RelativePath = "Terraria.exe", Sha256 = HelperRuntimeValidation.TerrariaAssemblySha256 }] };
            foreach (var type in new[] { typeof(Game), typeof(Player) })
            {
                foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    Catalog.Members.Add(new() { Module = type.Assembly.GetName().Name + ".dll", DeclaringType = type.FullName!, Name = field.Name, Kind = RuntimeMemberKind.Field,
                        IsStatic = field.IsStatic, IsReadOnly = field.IsInitOnly, ValueType = RuntimeReflectionEngine.TypeName(field.FieldType), MetadataToken = field.MetadataToken });
                foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    Catalog.Members.Add(new() { Module = type.Assembly.GetName().Name + ".dll", DeclaringType = type.FullName!, Name = method.Name, Kind = RuntimeMemberKind.Method,
                        ValueType = RuntimeReflectionEngine.TypeName(method.ReturnType), MetadataToken = method.MetadataToken,
                        ParameterTypes = method.GetParameters().Select(p => RuntimeReflectionEngine.TypeName(p.ParameterType)).ToList() });
            }
            foreach (var member in Catalog.Members) member.Id = HelperRuntimeValidation.MemberId(member);
            Catalog.BindingId = HelperRuntimeValidation.BindingId(Catalog);
            Engine = new([Catalog], validateGameContext: _ => { if (!InWorld) throw new InvalidOperationException("No world"); }, methodHooks: Hooks);
            Engine.BindCurrentThread();
        }
        public string Member(string name) => Catalog.Members.Single(m => m.Name == name).Id;
        public RuntimeTarget Target() => new() { Path = [new() { MemberId = Member("Players") }, new() { IndexMemberId = Member("Current") }] };
        public RuntimeMemberRequest Request(string field, RuntimeMemberOperation operation) => new()
        { BindingId = Catalog.BindingId, Operation = operation, MemberId = Member(field), HookMemberId = Member("ResetEffects"), Target = Target() };
        public void Set(string field, int value, Guid lease, Action? check = null)
        { var request = Request(field, RuntimeMemberOperation.SetAfterMethod); request.Arguments = [RuntimeValue.From(value)]; Engine.Execute(lease, request, check ?? (() => { })); }
        public void Clear(string field) => Engine.Execute(Guid.NewGuid(), Request(field, RuntimeMemberOperation.ClearAfterMethod), () => { });
        public void Reset(Player player) { player.ResetEffects(); Hooks.Invoke(player); }
    }
    private sealed class Hooks : IRuntimeMethodHooks
    {
        public readonly Dictionary<string, Action<object?>> Rules = [];
        public Action? OnRegister;
        public void Register(string key, MethodInfo method, Action<object?> callback) { Rules[key] = callback; OnRegister?.Invoke(); }
        public void Remove(string key) => Rules.Remove(key);
        public void Invoke(object player) { foreach (var callback in Rules.Values.ToArray()) callback(player); }
    }
    public static class Game { public static Player[] Players = []; public static int Current; }
    public sealed class Player
    {
        public static int SharedRange = 5;
        public int Range, Other;
        public readonly int Readonly = 1;
        public string Name = "";
        public void ResetEffects()
        {
            Range = 0; Other = 0;
            if (Game.Current < Game.Players.Length && ReferenceEquals(this, Game.Players[Game.Current])) SharedRange = 5;
        }
        public int NotVoid() => Range;
    }
}
