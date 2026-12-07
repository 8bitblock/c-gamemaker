using System.Text.Json;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class ManagedCollectionTests
{
    private const string Module = "TrainerStudio.MemoryFixture.dll";
    private const string Root = "TrainerStudio.MemoryFixture.ManagedFixtureState";
    private const string Item = "TrainerStudio.MemoryFixture.InventoryItem";
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DynamicPlayerIndexIsResolvedWithinEachFieldOperation(bool x86)
    {
        await using var fixture = await Fixture.StartAsync(x86); await using var worker = Worker();
        var attached = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        var recipe = Recipe("Numbers", "System.Int32", ManagedFieldStepKind.ArrayElement, 0);
        recipe.FieldPath[0].Selector = new() { Kind = ManagedElementSelection.StaticFieldIndex, StaticIndex = new(Module, Root, "Money") };
        var index = new ManagedFieldRecipe { Module = Module, TypeName = Root, StaticField = "Money", StaticFieldType = "System.Int32", ValueKind = ValueKind.Int32 };
        // The fixture starts at 100: a stale or cached default index must never be used.
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(worker, recipe, attached.SessionId));
        await worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(index, ManagedFieldOperation.Set, "0", SessionId: attached.SessionId));
        Assert.Equal("10", (await Read(worker, recipe, attached.SessionId)).Value);
        await worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(index, ManagedFieldOperation.Set, "1", SessionId: attached.SessionId));
        Assert.Equal("20", (await Read(worker, recipe, attached.SessionId)).Value);
        await worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(recipe, ManagedFieldOperation.Set, "77", SessionId: attached.SessionId));
        Assert.Equal("77", (await Read(worker, Recipe("Numbers", "System.Int32", ManagedFieldStepKind.ArrayElement, 1), attached.SessionId)).Value);
        Assert.Equal("10", (await Read(worker, Recipe("Numbers", "System.Int32", ManagedFieldStepKind.ArrayElement, 0), attached.SessionId)).Value);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // x86 targets resolve through the x86 worker build
    public async Task ScalarArraysListsAndStructElementsUseRuntimeElementAddresses(bool x86)
    {
        await using var fixture = await Fixture.StartAsync(x86); await using var worker = Worker();
        var attached = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        foreach (var (field, type, kind, initial) in new[] { ("Numbers", "System.Int32", ManagedFieldStepKind.ArrayElement, "20"), ("NumberList", "System.Int32", ManagedFieldStepKind.ListElement, "50") })
        {
            var recipe = Recipe(field, type, kind, 1);
            Assert.Equal(initial, (await Read(worker, recipe, attached.SessionId)).Value);
            Assert.Equal("77", (await worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(recipe, ManagedFieldOperation.Set, "77", SessionId: attached.SessionId))).Value);
            Assert.Equal("77", (await Read(worker, recipe, attached.SessionId)).Value);
        }
        var boolean = Recipe("Switches", "System.Boolean", ManagedFieldStepKind.ArrayElement, 0) with { ValueKind = ValueKind.UInt8, IsBoolean = true };
        Assert.Equal("true", (await worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(boolean, ManagedFieldOperation.Set, "true", SessionId: attached.SessionId))).Value);
        var enumRecipe = Recipe("Modes", "TrainerStudio.MemoryFixture.VisibilityMode", ManagedFieldStepKind.ArrayElement, 0) with { ValueKind = ValueKind.Int16, EnumTypeName = "TrainerStudio.MemoryFixture.VisibilityMode" };
        Assert.Equal("2", (await Read(worker, enumRecipe, attached.SessionId)).Value);
        foreach (var (field, kind, expected) in new[] { ("StatsArray", ManagedFieldStepKind.ArrayElement, "65"), ("StatsList", ManagedFieldStepKind.ListElement, "55") })
        {
            var recipe = Recipe(field, "TrainerStudio.MemoryFixture.PlayerStats", kind, 0) with { ValueKind = ValueKind.Float32 };
            recipe.FieldPath.Add(Field("TrainerStudio.MemoryFixture.PlayerStats", "Oxygen", "System.Single"));
            Assert.Equal(expected, (await Read(worker, recipe, attached.SessionId)).Value);
            Assert.Equal("88", (await worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(recipe, ManagedFieldOperation.Set, "88", SessionId: attached.SessionId))).Value);
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrowseIsReadOnlyAndKeyBindingFollowsReorderingAndCompactingGc(bool x86)
    {
        await using var fixture = await Fixture.StartAsync(x86); await using var worker = Worker();
        var attached = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        var template = Amount("Inventory", ManagedFieldStepKind.ListElement);
        template.FieldPath[0].Selector = null;
        var key = new ManagedCollectionKey { Field = Field(Item, "Key", "System.String"), IsString = true };
        var page = await worker.InvokeAsync<ManagedCollectionResult>("managed.collection", new ManagedCollectionRequest(template, Key: key, SessionId: attached.SessionId));
        Assert.Equal(2, page.Count); Assert.Equal(new[] { "alpha", "beta" }, page.Items.Select(item => item.KeyValue));
        Assert.Equal("10,20", await fixture.CommandAsync("collection-amounts"));
        var recipe = ManagedCollectionValidation.Bind(template, new() { Kind = ManagedElementSelection.Key, Key = key with { Value = "alpha" } });
        Assert.Equal("10", (await Read(worker, recipe, attached.SessionId)).Value);
        await fixture.CommandAsync("collection-reorder");
        Assert.Equal("11", (await Read(worker, recipe, attached.SessionId)).Value);
        Assert.Equal("42", (await worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(recipe, ManagedFieldOperation.Set, "42", SessionId: attached.SessionId))).Value);
        Assert.Equal("22,42", await fixture.CommandAsync("collection-amounts"));
        await fixture.CommandAsync("collection-duplicate");
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(recipe, ManagedFieldOperation.Set, "7", SessionId: attached.SessionId)));
        Assert.Equal("22,42,99", await fixture.CommandAsync("collection-amounts"));
        await fixture.CommandAsync("collection-clear");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(worker, recipe, attached.SessionId));
        Assert.Equal("100", await fixture.CommandAsync("managed-money"));
    }
    [Fact]
    public async Task FailuresRejectCapsTypesReadonlyAndStaleSessionsWithoutWriting()
    {
        await using var fixture = await Fixture.StartAsync(); await using var worker = Worker();
        var attached = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        var recipe = Amount("Inventory", ManagedFieldStepKind.ListElement);
        recipe.FieldPath[0].Selector = new() { Kind = ManagedElementSelection.Key, Key = new() { Field = Field(Item, "Id", "System.Int32"), Value = "1" } };
        Assert.Equal("10", (await Read(worker, recipe, attached.SessionId)).Value);
        var wrong = JsonSerializer.Deserialize<ManagedFieldRecipe>(JsonSerializer.Serialize(recipe))!;
        wrong.FieldPath[^1].FieldType = "System.Single";
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(worker, wrong, attached.SessionId));
        wrong.FieldPath[^1] = Field(Item, "ReadOnlyAmount", "System.Int32");
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(wrong, ManagedFieldOperation.Set, "9", SessionId: attached.SessionId)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(worker, recipe, Guid.NewGuid()));
        await fixture.CommandAsync("collection-large");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(worker, recipe, attached.SessionId));
        var page = await worker.InvokeAsync<ManagedCollectionResult>("managed.collection", new ManagedCollectionRequest(recipe, SessionId: attached.SessionId));
        Assert.Equal(64, page.Items.Count); Assert.Equal(1025, page.Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeAsync<ManagedCollectionResult>("managed.collection", new ManagedCollectionRequest(recipe, Count: 65, SessionId: attached.SessionId)));
        await fixture.CommandAsync("collection-long-key");
        recipe.FieldPath[0].Selector!.Key = new() { Field = Field(Item, "Key", "System.String"), IsString = true, Value = "x" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(worker, recipe, attached.SessionId));
        var array = Amount("Items", ManagedFieldStepKind.ArrayElement);
        var arrayPage = await worker.InvokeAsync<ManagedCollectionResult>("managed.collection", new ManagedCollectionRequest(array, SessionId: attached.SessionId));
        Assert.True(arrayPage.Items[1].IsNull);
        array.FieldPath[0].Selector = new() { Index = 3 };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(worker, array, attached.SessionId));
        Assert.Equal("100", await fixture.CommandAsync("managed-money"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InspectsRuntimeFieldsOfOneCurrentObjectOrStruct(bool x86)
    {
        await using var fixture = await Fixture.StartAsync(x86);
        await using var worker = Worker();
        var attached = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        var amount = Amount("Inventory", ManagedFieldStepKind.ListElement);
        var key = new ManagedCollectionKey { Field = Field(Item, "Key", "System.String"), IsString = true };
        var inspect = new ManagedCollectionRequest(amount, Count: 1, Key: key, SessionId: attached.SessionId) { FieldOffset = 0, ExpectedKey = "alpha" };
        Task<ManagedCollectionResult> Browse(ManagedCollectionRequest request) => worker.InvokeAsync<ManagedCollectionResult>("managed.collection", request);
        var inventory = (await Browse(inspect)).RequireFields(0, attached.SessionId);
        Assert.Equal(4, inventory.Count);
        Assert.Contains(inventory.Items, field => field.Field.Name == "Key" && field.Value == "\"alpha\"");
        Assert.Contains(inventory.Items, field => field.Field.Name == "ReadOnlyAmount" && field.Value == "10");
        Assert.All(inventory.Items, field => { Assert.Equal(Item, field.Field.DeclaringType); Assert.Equal(Module, field.Field.DeclaringModule); });
        await fixture.CommandAsync("collection-reorder");
        var moved = await Browse(inspect);
        Assert.Null(Assert.Single(moved.Items).Fields);
        Assert.Contains("changed", Assert.Throws<InvalidOperationException>(() => moved.RequireFields(0, attached.SessionId)).Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Browse(inspect with { SessionId = Guid.NewGuid() }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Browse(inspect with { Count = 2 }));

        var party = Recipe("Party", "TrainerStudio.MemoryFixture.BasePlayer", ManagedFieldStepKind.ArrayElement, 0);
        party.FieldPath.Add(Field("TrainerStudio.MemoryFixture.BasePlayer", "Health", "System.Int32"));
        var fields = (await Browse(new(party, Count: 1, SessionId: attached.SessionId) { FieldOffset = 0 })).RequireFields(0, attached.SessionId);
        Assert.Contains(fields.Items, field => field.Field.Name == "Health" && field.Field.DeclaringType.EndsWith(".Player") && field.Value == "100");
        Assert.Contains(fields.Items, field => field.Field.Name == "Health" && field.Field.DeclaringType.EndsWith(".BasePlayer") && field.Value == "80");
        Assert.Contains(fields.Items, field => field.Field.Name == "GodMode" && field.Value == "false");
        Assert.Contains(fields.Items, field => field.Field.Name == "Mode" && field.Field.FieldType.EndsWith(".VisibilityMode") && field.Value == "2" && field.EnumModule == Module);
        Assert.Contains(fields.Items, field => field.Field.Name == "Day" && field.Field.DeclaringModule == Module &&
            field.Field.FieldType == "System.DayOfWeek" && field.Value == "3" && field.EnumModule == "System.Private.CoreLib.dll");
        var stats = Recipe("StatsArray", "TrainerStudio.MemoryFixture.PlayerStats", ManagedFieldStepKind.ArrayElement, 0);
        var structure = (await Browse(new(stats, Count: 1, SessionId: attached.SessionId) { FieldOffset = 0 })).RequireFields(0, attached.SessionId);
        Assert.Contains(structure.Items, field => field.Field.Name == "Oxygen" && field.Value == "65");
        Assert.Equal("22,11", await fixture.CommandAsync("collection-amounts"));
        await fixture.CommandAsync("collection-long-key");
        var preview = (await Browse(inspect with { Key = null, ExpectedKey = null, FieldOffset = int.MaxValue })).RequireFields(0, attached.SessionId);
        Assert.Equal(0, preview.Offset);
        Assert.Equal("\"" + new string('x', 256) + "\"…", Assert.Single(preview.Items, field => field.Field.Name == "Key").Value);
    }
    [Theory]
    [InlineData(false, ManagedFieldStepKind.ListElement, "Journal", "intro", "Read the map")]
    [InlineData(true, ManagedFieldStepKind.ArrayElement, "Notices", "notice", "Find the key")]
    public async Task ObjectOnlyCollectionsBrowseAndInspectStringsWithoutAScalarLeaf(bool x86, ManagedFieldStepKind kind, string root, string expectedKey, string description)
    {
        await using var fixture = await Fixture.StartAsync(x86);
        await using var worker = Worker();
        var attached = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        const string element = "TrainerStudio.MemoryFixture.JournalEntry";
        var recipe = Recipe(root, element, kind, 0) with { InspectObjectsOnly = true, IsReadOnly = true };
        recipe.FieldPath[0].Selector = null;
        var key = new ManagedCollectionKey { Field = Field(element, "Key", "System.String"), IsString = true };
        var request = new ManagedCollectionRequest(recipe, Key: key, SessionId: attached.SessionId);
        var page = await worker.InvokeAsync<ManagedCollectionResult>("managed.collection", request);
        Assert.Equal(expectedKey, page.Items[0].KeyValue);
        Assert.Null(page.Items[0].Value); Assert.Null(page.Items[0].Error);
        if (kind == ManagedFieldStepKind.ListElement) Assert.True(page.Items[1].IsNull);
        var inspected = await worker.InvokeAsync<ManagedCollectionResult>("managed.collection",
            request with { Count = 1, FieldOffset = 0, ExpectedKey = expectedKey });
        var fields = inspected.RequireFields(0, attached.SessionId);
        Assert.Equal(2, fields.Count);
        Assert.Contains(fields.Items, f => f.Field.Name == "Description" && f.Value == "\"" + description + "\"");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(worker, recipe, attached.SessionId));
    }

    private static ManagedFieldRecipe Amount(string field, ManagedFieldStepKind kind)
    {
        var recipe = Recipe(field, Item, kind, 0); recipe.FieldPath.Add(Field(Item, "Amount", "System.Int32")); return recipe;
    }
    private static ManagedFieldRecipe Recipe(string field, string element, ManagedFieldStepKind kind, int index) => new()
    {
        Module = Module, TypeName = Root, StaticField = field, ValueKind = ValueKind.Int32,
        StaticFieldType = kind == ManagedFieldStepKind.ArrayElement ? element + "[]" : "System.Collections.Generic.List`1<" + element + ">",
        FieldPath = [new() { Kind = kind, ElementType = element, ElementModule = element.StartsWith("TrainerStudio.", StringComparison.Ordinal) ? Module : null, Selector = new() { Index = index } }]
    };
    private static ManagedFieldStep Field(string type, string field, string valueType) => new() { DeclaringModule = Module, DeclaringType = type, Name = field, FieldType = valueType };
    private static Task<ManagedFieldValue> Read(RpcClient worker, ManagedFieldRecipe recipe, Guid? session) => worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(recipe, SessionId: session));
    private static RpcClient Worker() => new(TrainerIntegrationTests.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
}
