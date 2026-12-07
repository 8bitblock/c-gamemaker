using TrainerStudio.Core;
using TrainerStudio.HelperRuntime.ClrFramework;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class TerrariaClientMethodTests
{
    [Theory]
    [InlineData(65, 7, 320f, 240f, 1, true)]
    [InlineData(65, 8, 320f, 240f, 1, false)]
    [InlineData(65, 7, float.NaN, 240f, 1, false)]
    [InlineData(65, 7, 320f, 35000f, 1, false)]
    [InlineData(65, 7, 320f, 240f, 0, false)]
    [InlineData(73, 0, 0f, 0f, 0, true)]
    [InlineData(73, 7, 0f, 0f, 0, false)]
    [InlineData(7, 0, 0f, 0f, 0, false)]
    public void Joined_client_only_sends_its_own_cursor_teleport_or_a_vanilla_potion_request(
        int packet, int slot, float x, float y, int style, bool permitted)
    {
        var send = new RuntimeMemberDescriptor
        {
            Module = "Terraria.exe", DeclaringType = "Terraria.NetMessage", Kind = RuntimeMemberKind.Method,
            IsStatic = true, Name = "SendData", MetadataToken = 0x060002aa, ValueType = "System.Void",
            ParameterTypes = ["System.Int32", "System.Int32", "System.Int32", "Terraria.Localization.NetworkText", "System.Int32",
                "System.Single", "System.Single", "System.Single", "System.Int32", "System.Int32", "System.Int32"]
        };
        send.Id = HelperRuntimeValidation.MemberId(send);
        var access = new TerrariaClientAccess(new RuntimeBindingCatalog { Members = [send] });
        var request = new RuntimeMemberRequest
        {
            Operation = RuntimeMemberOperation.InvokeMethod, MemberId = send.Id,
            Arguments = [RuntimeValue.From(packet), RuntimeValue.From(-1), RuntimeValue.From(-1), new() { IsNull = true },
                RuntimeValue.From(0), RuntimeValue.From((float)slot), RuntimeValue.From(x), RuntimeValue.From(y),
                RuntimeValue.From(style), RuntimeValue.From(0), RuntimeValue.From(0)]
        };
        Assert.Equal(permitted, access.AllowsMethod(request, 7, 4200, 1200, 0, 0));
        request.Arguments[2] = RuntimeValue.From(5);
        Assert.False(access.AllowsMethod(request, 7, 4200, 1200, 0, 0));
    }

    private static RuntimeMemberDescriptor Method(string owner, string name, bool isStatic, string returns, params string[] parameters)
    {
        var member = new RuntimeMemberDescriptor { Module = "Terraria.exe", DeclaringType = owner, Kind = RuntimeMemberKind.Method,
            IsStatic = isStatic, Name = name, ValueType = returns, ParameterTypes = [.. parameters] };
        member.Id = HelperRuntimeValidation.MemberId(member); return member;
    }
    private static readonly RuntimeMemberDescriptor Send = Method("Terraria.NetMessage", "SendData", true, "System.Void", "System.Int32", "System.Int32",
        "System.Int32", "Terraria.Localization.NetworkText", "System.Int32", "System.Single", "System.Single", "System.Single", "System.Int32", "System.Int32", "System.Int32");

    [Theory]
    [InlineData(61, 7, 4f, true)]      // Suspicious Looking Eye
    [InlineData(61, 7, 126f, true)]    // Mechanical Eye's second twin
    [InlineData(61, 7, -10f, true)]    // Bloody Tear
    [InlineData(61, 7, -16f, true)]    // Mechdusa
    [InlineData(61, 7, 262f, false)]   // Plantera is not summonable by clients
    [InlineData(61, 7, -9f, false)]    // not an event item code
    [InlineData(61, 8, 4f, false)]     // another player's slot
    [InlineData(51, 7, 1f, true)]      // the Old Man's curse
    [InlineData(51, 7, 3f, false)]     // sundial goes through Main.Sundialing
    [InlineData(28, 7, 100f, false)]   // raw hit packets are not accepted; hits go through StrikeNPC
    [InlineData(66, 3, 120f, true)]    // Spectre-style heal of another player
    [InlineData(66, 7, 2000f, true)]
    [InlineData(66, 3, 0f, false)]
    [InlineData(66, 3, 2001f, false)]
    [InlineData(66, 3, 12.5f, false)]
    [InlineData(66, 255, 120f, false)] // not a player slot
    [InlineData(66, 3, float.NaN, false)]
    public void Joined_client_sends_only_vanilla_summon_and_event_item_requests(int packet, int number, float value, bool permitted)
    {
        var access = new TerrariaClientAccess(new RuntimeBindingCatalog { Members = [Send] });
        var request = new RuntimeMemberRequest { Operation = RuntimeMemberOperation.InvokeMethod, MemberId = Send.Id,
            Arguments = [RuntimeValue.From(packet), RuntimeValue.From(-1), RuntimeValue.From(-1), new() { IsNull = true },
                RuntimeValue.From(number), RuntimeValue.From(value), RuntimeValue.From(0f), RuntimeValue.From(0f),
                RuntimeValue.From(0), RuntimeValue.From(0), RuntimeValue.From(0)] };
        Assert.Equal(permitted, access.AllowsMethod(request, 7, 4200, 1200, 5000, 300, 700));
        request.Arguments[6] = RuntimeValue.From(1f);
        Assert.False(access.AllowsMethod(request, 7, 4200, 1200, 5000, 300, 700));
    }

    [Theory]
    [InlineData(32767, 0f, 0, -1, true)]
    [InlineData(500, 4f, 1, 7, true)]
    [InlineData(32768, 0f, 0, -1, false)]  // would wrap in the 16-bit hit packet
    [InlineData(0, 0f, 0, -1, false)]
    [InlineData(500, 0f, 0, 255, false)]   // a simulated strike, not this player's hit
    [InlineData(500, float.NaN, 0, -1, false)]
    public void Joined_client_hits_npcs_only_as_its_own_bounded_weapon_hits(int damage, float knockBack, int direction, int owner, bool permitted)
    {
        var strike = Method("Terraria.NPC", "StrikeNPC", false, "System.Int32", "System.Int32", "System.Single", "System.Int32", "System.Boolean", "System.Boolean", "System.Int32");
        var access = new TerrariaClientAccess(new RuntimeBindingCatalog { Members = [strike] });
        var request = new RuntimeMemberRequest { Operation = RuntimeMemberOperation.InvokeMethod, MemberId = strike.Id,
            Target = new() { Handle = "npc-handle" },
            Arguments = [RuntimeValue.From(damage), RuntimeValue.From(knockBack), RuntimeValue.From(direction), RuntimeValue.From(false), RuntimeValue.From(false), RuntimeValue.From(owner)] };
        Assert.Equal(permitted, access.AllowsMethod(request, 7, 4200, 1200, 5000, 300, 700));
        request.Target = null;
        Assert.False(access.AllowsMethod(request, 7, 4200, 1200, 5000, 300, 700));
    }

    [Fact]
    public void Joined_client_can_keep_its_own_combat_stats_after_reset_but_not_another_players()
    {
        var players = new RuntimeMemberDescriptor { Module = "Terraria.exe", DeclaringType = "Terraria.Main", Name = "player", Kind = RuntimeMemberKind.Field, IsStatic = true, ValueType = "Terraria.Player[]" };
        var index = new RuntimeMemberDescriptor { Module = "Terraria.exe", DeclaringType = "Terraria.Main", Name = "myPlayer", Kind = RuntimeMemberKind.Field, IsStatic = true, ValueType = "System.Int32" };
        var reset = Method("Terraria.Player", "ResetEffects", false, "System.Void");
        var damage = new RuntimeMemberDescriptor { Module = "Terraria.exe", DeclaringType = "Terraria.Player", Name = "meleeDamage", Kind = RuntimeMemberKind.Field, ValueType = "System.Single" };
        var defense = new RuntimeMemberDescriptor { Module = "Terraria.exe", DeclaringType = "Terraria.Player", Name = "statDefense", Kind = RuntimeMemberKind.Field, ValueType = "System.Int32" };
        foreach (var member in new[] { players, index, damage, defense }) member.Id = HelperRuntimeValidation.MemberId(member);
        var access = new TerrariaClientAccess(new RuntimeBindingCatalog { Members = [players, index, reset, damage, defense] });
        RuntimeMemberRequest Rule(RuntimeMemberDescriptor field, string indexId) => new() { Operation = RuntimeMemberOperation.SetAfterMethod, MemberId = field.Id,
            HookMemberId = reset.Id, Target = new() { Path = [new() { MemberId = players.Id }, new() { IndexMemberId = indexId }] } };
        Assert.True(access.AllowsField(Rule(damage, index.Id)));
        Assert.False(access.AllowsField(Rule(defense, index.Id)));
        Assert.False(access.AllowsField(Rule(damage, new string('C', 64))));
    }

    private static RuntimeMemberDescriptor Field(string owner, string name, string type, bool isStatic = false)
    {
        var member = new RuntimeMemberDescriptor { Module = "Terraria.exe", DeclaringType = owner, Name = name, Kind = RuntimeMemberKind.Field, IsStatic = isStatic, ValueType = type };
        member.Id = HelperRuntimeValidation.MemberId(member); return member;
    }
    private static readonly RuntimeMemberDescriptor Players = Field("Terraria.Main", "player", "Terraria.Player[]", true);
    private static readonly RuntimeMemberDescriptor MyPlayer = Field("Terraria.Main", "myPlayer", "System.Int32", true);
    private static RuntimeTarget LocalPlayer() => new() { Path = [new() { MemberId = Players.Id }, new() { IndexMemberId = MyPlayer.Id }] };

    [Fact]
    public void Joined_client_may_flip_only_its_own_map_switches_and_item_used_up_marks()
    {
        var refresh = Field("Terraria.Main", "refreshMap", "System.Boolean", true);
        var unlock = Field("Terraria.Testing.DebugOptions", "unlockMap", "System.Int32", true);
        var light = Field("Terraria.Testing.DebugOptions", "devLightTilesCheat", "System.Boolean", true);
        var day = Field("Terraria.Main", "dayTime", "System.Boolean", true);
        var consumable = Field("Terraria.Item", "consumable", "System.Boolean");
        var stack = Field("Terraria.Item", "stack", "System.Int32");
        var access = new TerrariaClientAccess(new RuntimeBindingCatalog { Members = [refresh, unlock, light, day, consumable, stack] });
        RuntimeMemberRequest Write(RuntimeMemberDescriptor field, RuntimeTarget? target) => new() { Operation = RuntimeMemberOperation.WriteField,
            MemberId = field.Id, Target = target, Arguments = [RuntimeValue.From(1)] };
        var item = new RuntimeTarget { Handle = "item-handle" };
        Assert.True(access.AllowsField(Write(refresh, null)));
        Assert.True(access.AllowsField(Write(unlock, null)));
        Assert.False(access.AllowsField(Write(light, null)));   // no control needs it
        Assert.False(access.AllowsField(Write(day, null)));     // world time belongs to the server
        Assert.True(access.AllowsField(Write(consumable, item)));
        Assert.False(access.AllowsField(Write(consumable, null)));
        Assert.False(access.AllowsField(Write(stack, item)));   // item counts are synced to the server
        Assert.False(access.AllowsField(new() { Operation = RuntimeMemberOperation.SetAfterMethod, MemberId = consumable.Id, HookMemberId = new string('A', 64), Target = item }));
    }

    [Theory]
    [InlineData("maxMinions", "System.Int32", true)]
    [InlineData("maxTurrets", "System.Int32", true)]
    [InlineData("findTreasure", "System.Boolean", true)]
    [InlineData("detectCreature", "System.Boolean", true)]
    [InlineData("nightVision", "System.Boolean", true)]
    [InlineData("statDefense", "System.Int32", false)]
    [InlineData("hostile", "System.Boolean", false)]       // PvP state is the server's business
    public void Joined_client_keeps_minion_slots_and_vision_effects_after_reset(string name, string type, bool permitted)
    {
        var reset = Method("Terraria.Player", "ResetEffects", false, "System.Void");
        var field = Field("Terraria.Player", name, type);
        var access = new TerrariaClientAccess(new RuntimeBindingCatalog { Members = [Players, MyPlayer, reset, field] });
        Assert.Equal(permitted, access.AllowsField(new() { Operation = RuntimeMemberOperation.SetAfterMethod, MemberId = field.Id, HookMemberId = reset.Id, Target = LocalPlayer() }));
        Assert.False(access.AllowsField(new() { Operation = RuntimeMemberOperation.SetAfterMethod, MemberId = field.Id, HookMemberId = reset.Id, Target = new() { Handle = "other-player" } }));
    }

    [Theory]
    [InlineData(20, true)]    // Poisoned
    [InlineData(0, false)]
    [InlineData(300, false)]  // past BuffID.Count
    public void Joined_client_removes_only_its_own_buffs(int buff, bool permitted)
    {
        var clear = Method("Terraria.Player", "ClearBuff", false, "System.Void", "System.Int32");
        var access = new TerrariaClientAccess(new RuntimeBindingCatalog { Members = [Players, MyPlayer, clear] });
        var request = new RuntimeMemberRequest { Operation = RuntimeMemberOperation.InvokeMethod, MemberId = clear.Id, Target = LocalPlayer(), Arguments = [RuntimeValue.From(buff)] };
        Assert.Equal(permitted, access.AllowsMethod(request, 7, 4200, 1200, 5000, 300, 700));
        request.Target = new() { Handle = "other-player" };
        Assert.False(access.AllowsMethod(request, 7, 4200, 1200, 5000, 300, 700));
    }

    [Fact]
    public void Joined_client_may_zero_only_its_own_respawn_timer_after_UpdateDead()
    {
        var players = new RuntimeMemberDescriptor { Module = "Terraria.exe", DeclaringType = "Terraria.Main", Name = "player", Kind = RuntimeMemberKind.Field, IsStatic = true, ValueType = "Terraria.Player[]" };
        var index = new RuntimeMemberDescriptor { Module = "Terraria.exe", DeclaringType = "Terraria.Main", Name = "myPlayer", Kind = RuntimeMemberKind.Field, IsStatic = true, ValueType = "System.Int32" };
        var dead = Method("Terraria.Player", "UpdateDead", false, "System.Void");
        var reset = Method("Terraria.Player", "ResetEffects", false, "System.Void");
        var timer = new RuntimeMemberDescriptor { Module = "Terraria.exe", DeclaringType = "Terraria.Player", Name = "respawnTimer", Kind = RuntimeMemberKind.Field, ValueType = "System.Int32" };
        var speed = new RuntimeMemberDescriptor { Module = "Terraria.exe", DeclaringType = "Terraria.Player", Name = "meleeSpeed", Kind = RuntimeMemberKind.Field, ValueType = "System.Single" };
        foreach (var member in new[] { players, index, timer, speed }) member.Id = HelperRuntimeValidation.MemberId(member);
        var access = new TerrariaClientAccess(new RuntimeBindingCatalog { Members = [players, index, dead, reset, timer, speed] });
        RuntimeMemberRequest Rule(RuntimeMemberDescriptor field, RuntimeMemberDescriptor hook) => new() { Operation = RuntimeMemberOperation.SetAfterMethod, MemberId = field.Id,
            HookMemberId = hook.Id, Target = new() { Path = [new() { MemberId = players.Id }, new() { IndexMemberId = index.Id }] } };
        Assert.True(access.AllowsField(Rule(timer, dead)));
        Assert.True(access.AllowsField(Rule(speed, reset)));
        Assert.False(access.AllowsField(Rule(speed, dead)));
        Assert.False(access.AllowsField(Rule(timer, reset)));
    }

    [Theory]
    [InlineData("Position", true, true)]
    [InlineData("Ticks", true, true)]
    [InlineData("statLife", true, false)]   // only the ping value names
    [InlineData("Position", false, false)]  // only on an object the client already holds
    public void Joined_client_reads_map_pings_by_name_but_nothing_else(string name, bool handle, bool permitted)
    {
        var get = new RuntimeMemberDescriptor { Module = "TrainerStudio.Runtime", DeclaringType = "TrainerStudio.Runtime.Intrinsics", Name = "Get",
            Kind = RuntimeMemberKind.Method, IsStatic = true, ValueType = "System.Object" };
        get.Id = HelperRuntimeValidation.MemberId(get);
        var access = new TerrariaClientAccess(new RuntimeBindingCatalog { Members = [get] });
        var request = new RuntimeMemberRequest { Operation = RuntimeMemberOperation.InvokeMethod, MemberId = get.Id,
            Target = handle ? new() { Handle = "ping-handle" } : null, Arguments = [RuntimeValue.From(name)] };
        Assert.Equal(permitted, access.AllowsMethod(request, 7, 4200, 1200, 5000, 300, 700));
    }

    [Fact]
    public void Joined_client_dials_time_and_releases_critters_only_as_itself()
    {
        var sundial = Method("Terraria.Main", "Sundialing", true, "System.Void");
        var release = Method("Terraria.NPC", "ReleaseNPC", true, "System.Int32", "System.Int32", "System.Int32", "System.Int32", "System.Int32", "System.Int32");
        var access = new TerrariaClientAccess(new RuntimeBindingCatalog { Members = [sundial, release] });
        Assert.True(access.AllowsMethod(new() { Operation = RuntimeMemberOperation.InvokeMethod, MemberId = sundial.Id }, 7, 4200, 1200, 5000, 300, 700));
        RuntimeMemberRequest Release(int x, int who) => new() { Operation = RuntimeMemberOperation.InvokeMethod, MemberId = release.Id,
            Arguments = [RuntimeValue.From(x), RuntimeValue.From(320), RuntimeValue.From(46), RuntimeValue.From(0), RuntimeValue.From(who)] };
        Assert.True(access.AllowsMethod(Release(640, 7), 7, 4200, 1200, 5000, 300, 700));
        Assert.False(access.AllowsMethod(Release(640, 8), 7, 4200, 1200, 5000, 300, 700));
        Assert.False(access.AllowsMethod(Release(-50, 7), 7, 4200, 1200, 5000, 300, 700));
    }
}
