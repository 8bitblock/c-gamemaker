using TrainerStudio.Core;
using TrainerStudio.TrainerWorker;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class AttachedManagedFieldAccessTests
{
    private static RuntimeMemberDescriptor Field(string owner, string name, string type, bool isStatic = false, bool readOnly = false)
    {
        var field = new RuntimeMemberDescriptor { Module = "Fixture.dll", DeclaringType = owner, Name = name,
            ValueType = type, Kind = RuntimeMemberKind.Field, IsStatic = isStatic, IsReadOnly = readOnly };
        field.Id = HelperRuntimeValidation.MemberId(field);
        return field;
    }
    private static RuntimeBindingCatalog Catalog(params RuntimeMemberDescriptor[] fields) => new()
        { Runtime = HelperRuntimeKind.ClrFramework, BindingId = new string('A', 64), Members = fields.ToList() };
    private static RuntimeMemberRequest Read(RuntimeBindingCatalog catalog, RuntimeMemberDescriptor field, params RuntimePathStep[] path) => new()
        { BindingId = catalog.BindingId, Operation = RuntimeMemberOperation.ReadField, MemberId = field.Id,
            Target = path.Length == 0 ? null : new RuntimeTarget { Path = path.ToList() } };

    [Fact]
    public void Current_player_selection_stays_inside_the_managed_recipe()
    {
        var players = Field("Game.Main", "player", "Game.Player[]", isStatic: true, readOnly: true);
        var index = Field("Game.Main", "myPlayer", "System.Int32", isStatic: true);
        var mana = Field("Game.Player", "statMana", "System.Int32");
        var catalog = Catalog(players, index, mana);
        var translated = AttachedManagedFieldAccess.Translate(catalog, Read(catalog, mana,
            new() { MemberId = players.Id }, new() { IndexMemberId = index.Id }));
        Assert.Equal(ManagedFieldOperation.Read, translated.Operation);
        Assert.Equal("player", translated.Recipe.StaticField);
        var selector = translated.Recipe.FieldPath[0].Selector!;
        Assert.Equal(ManagedElementSelection.StaticFieldIndex, selector.Kind);
        Assert.Equal(new("Fixture.dll", "Game.Main", "myPlayer"), selector.StaticIndex);
        Assert.Equal("Game.Player", translated.Recipe.FieldPath[0].ElementType);
        Assert.Equal("statMana", translated.Recipe.FieldPath[1].Name);
        Assert.False(translated.Recipe.IsReadOnly); // A readonly array reference does not make its players readonly.
    }

    [Fact]
    public void List_item_key_and_nested_fields_retain_exact_declaring_metadata()
    {
        var inventory = Field("Game.Main", "inventory", "System.Collections.Generic.List`1<Game.Item>", isStatic: true);
        var key = Field("Game.Item", "Name", "System.String");
        var count = Field("Game.Item", "Count", "System.Int32");
        var catalog = Catalog(inventory, key, count);
        var request = Read(catalog, count, new() { MemberId = inventory.Id },
            new() { KeyMemberId = key.Id, KeyValue = RuntimeValue.From("potion") });
        request.Operation = RuntimeMemberOperation.WriteField; request.Arguments.Add(RuntimeValue.From(42));
        var translated = AttachedManagedFieldAccess.Translate(catalog, request);
        Assert.Equal("42", translated.Value);
        Assert.Equal(ManagedFieldOperation.Set, translated.Operation);
        var element = translated.Recipe.FieldPath[0];
        Assert.Equal(ManagedFieldStepKind.ListElement, element.Kind);
        Assert.Equal("potion", element.Selector!.Key!.Value);
        Assert.True(element.Selector.Key.IsString);
        Assert.Equal("Fixture.dll", element.Selector.Key.Field.DeclaringModule);
        Assert.Equal("Game.Item", element.Selector.Key.Field.DeclaringType);
    }

    [Fact]
    public void Static_boolean_and_verified_enum_storage_are_typed()
    {
        var enabled = Field("Game.Main", "enabled", "System.Boolean", isStatic: true);
        var state = Field("Game.Main", "state", "Game.State", isStatic: true);
        var underlying = Field("Game.State", "value__", "System.Int16");
        var catalog = Catalog(enabled, state, underlying);
        var boolean = AttachedManagedFieldAccess.Translate(catalog, Read(catalog, enabled));
        Assert.True(boolean.Recipe.IsBoolean); Assert.Equal(ValueKind.UInt8, boolean.Recipe.ValueKind);
        var enumeration = AttachedManagedFieldAccess.Translate(catalog, Read(catalog, state));
        Assert.Equal("Game.State", enumeration.Recipe.EnumTypeName); Assert.Equal(ValueKind.Int16, enumeration.Recipe.ValueKind);
    }

    [Fact]
    public void Reads_reject_extra_arguments_and_writes_reject_wrong_types_and_readonly_fields()
    {
        var field = Field("Game.Main", "amount", "System.Int32", isStatic: true);
        var readOnly = Field("Game.Main", "fixedAmount", "System.Int32", isStatic: true, readOnly: true);
        var catalog = Catalog(field, readOnly);
        var read = Read(catalog, field); read.Arguments.Add(RuntimeValue.From(1));
        Assert.Throws<ArgumentException>(() => AttachedManagedFieldAccess.Translate(catalog, read));
        var wrongType = Read(catalog, field); wrongType.Operation = RuntimeMemberOperation.WriteField; wrongType.Arguments.Add(RuntimeValue.From(1L));
        Assert.Throws<ArgumentException>(() => AttachedManagedFieldAccess.Translate(catalog, wrongType));
        var writeReadonly = Read(catalog, readOnly); writeReadonly.Operation = RuntimeMemberOperation.WriteField; writeReadonly.Arguments.Add(RuntimeValue.From(1));
        Assert.Throws<InvalidOperationException>(() => AttachedManagedFieldAccess.Translate(catalog, writeReadonly));
    }

    [Theory]
    [InlineData("System.String")]
    [InlineData("Game.Vector")]
    [InlineData("Game.State")]
    [InlineData("Game.Player")]
    [InlineData("Game.Player[]")]
    [InlineData("System.Collections.Generic.List`1<Game.Player>")]
    public void Reference_struct_and_unmapped_enum_fields_use_the_verified_provider(string type)
    {
        var field = Field("Game.Main", "value", type, isStatic: true);
        var catalog = Catalog(field);
        Assert.Null(AttachedManagedFieldAccess.TryTranslate(catalog, Read(catalog, field), out _));
    }

    [Fact]
    public void Scalar_fields_on_returned_objects_use_their_runtime_handle()
    {
        var amount = Field("Game.Player", "amount", "System.Int32");
        var catalog = Catalog(amount);
        var handle = Read(catalog, amount); handle.Target = new() { Handle = "opaque-runtime-handle" };
        Assert.Null(AttachedManagedFieldAccess.TryTranslate(catalog, handle, out _));
        handle.Operation = RuntimeMemberOperation.WriteField; handle.Arguments.Add(RuntimeValue.From(4));
        Assert.Null(AttachedManagedFieldAccess.TryTranslate(catalog, handle, out _));
    }

    [Fact]
    public void Malformed_bridge_field_requests_are_rejected_before_runtime_attachment()
    {
        var text = Field("Game.Main", "text", "System.String", isStatic: true, readOnly: true);
        var amount = Field("Game.Player", "amount", "System.Int32");
        var catalog = Catalog(text, amount);
        Assert.Throws<ArgumentException>(() => AttachedManagedFieldAccess.TryTranslate(catalog, Read(catalog, amount), out _));
        var request = Read(catalog, text); request.Target = new() { Handle = "opaque-runtime-handle" };
        Assert.Throws<ArgumentException>(() => AttachedManagedFieldAccess.TryTranslate(catalog, request, out _));
        request.Target = null; request.Arguments.Add(RuntimeValue.From("changed"));
        Assert.Throws<ArgumentException>(() => AttachedManagedFieldAccess.TryTranslate(catalog, request, out _));
        request.Operation = RuntimeMemberOperation.WriteField;
        Assert.Throws<InvalidOperationException>(() => AttachedManagedFieldAccess.TryTranslate(catalog, request, out _));
    }

    [Fact]
    public void Invalid_dynamic_index_and_undeclared_members_are_rejected()
    {
        var players = Field("Game.Main", "player", "Game.Player[]", isStatic: true);
        var index = Field("Game.Main", "myPlayer", "System.Int64", isStatic: true);
        var amount = Field("Game.Player", "amount", "System.Int32");
        var catalog = Catalog(players, index, amount);
        Assert.Throws<ArgumentException>(() => AttachedManagedFieldAccess.Translate(catalog,
            Read(catalog, amount, new() { MemberId = players.Id }, new() { IndexMemberId = index.Id })));
        var missing = Read(catalog, amount); missing.MemberId = new string('B', 64);
        Assert.Throws<ArgumentException>(() => AttachedManagedFieldAccess.Translate(catalog, missing));
    }

    [Fact]
    public void Terraria_write_preconditions_bind_menu_network_and_current_player_in_the_same_operation()
    {
        var fields = new[] {
            Field("Terraria.Main", "gameMenu", "System.Boolean", true),
            Field("Terraria.Main", "netMode", "System.Int32", true),
            Field("Terraria.Main", "player", "Terraria.Player[]", true),
            Field("Terraria.Main", "myPlayer", "System.Int32", true),
            Field("Terraria.Player", "active", "System.Boolean"),
            Field("Terraria.Player", "statMana", "System.Int32") };
        foreach (var field in fields) { field.Module = "Terraria.exe"; field.Id = HelperRuntimeValidation.MemberId(field); }
        var catalog = Catalog(fields);
        var request = Read(catalog, fields[5], new() { MemberId = fields[2].Id }, new() { IndexMemberId = fields[3].Id });
        Assert.Empty(AttachedManagedFieldAccess.Preconditions(catalog, request, "Terraria.exe"));
        request.Operation = RuntimeMemberOperation.WriteField; request.Arguments.Add(RuntimeValue.From(20));
        Assert.Empty(AttachedManagedFieldAccess.Preconditions(catalog, request, "Fixture.exe"));
        var conditions = AttachedManagedFieldAccess.Preconditions(catalog, request, "Terraria.exe");
        Assert.Equal(new[] { "false", "0", "true" }, conditions.Select(condition => condition.Expected));
        Assert.True(conditions[1].Accepts("1"));
        Assert.False(conditions[1].Accepts("2"));
        Assert.False(conditions[1].Accepts("-1"));
        Assert.Equal("gameMenu", conditions[0].Recipe.StaticField);
        Assert.Equal("netMode", conditions[1].Recipe.StaticField);
        Assert.Equal("active", conditions[2].Recipe.FieldPath[1].Name);
        Assert.Equal("myPlayer", conditions[2].Recipe.FieldPath[0].Selector!.StaticIndex!.Field);
        request.Target!.Path[1] = new() { Index = 3 };
        Assert.False(AttachedManagedFieldAccess.Preconditions(catalog, request, "Terraria.exe")[1].Accepts("1"));
        request.Target = null;
        request.MemberId = fields[1].Id;
        Assert.False(AttachedManagedFieldAccess.Preconditions(catalog, request, "Terraria.exe")[1].Accepts("1"));
        catalog.Members.Remove(fields[0]);
        Assert.Throws<InvalidOperationException>(() => AttachedManagedFieldAccess.Preconditions(catalog, request, "Terraria.exe"));
    }

    [Theory]
    [InlineData(HelperRuntimeKind.ClrFramework, true)]
    [InlineData(HelperRuntimeKind.Barotrauma, true)]
    [InlineData(HelperRuntimeKind.UnityMono, false)]
    [InlineData(HelperRuntimeKind.UnityIl2Cpp, false)]
    public void External_fields_route_only_to_supported_managed_runtimes(HelperRuntimeKind runtime, bool expected)
    {
        var field = Field("Game.Main", "amount", "System.Int32", isStatic: true);
        var catalog = Catalog(field); catalog.Runtime = runtime;
        var request = Read(catalog, field);
        Assert.Equal(expected, AttachedManagedFieldAccess.TryTranslate(catalog, request, out _) is not null);
        request.Operation = RuntimeMemberOperation.InvokeMethod;
        Assert.Null(AttachedManagedFieldAccess.TryTranslate(catalog, request, out _));
    }
}
