using System.Globalization;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Data;
using TrainerStudio.App;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed partial class EditorWorkflowTests
{
    [Fact]
    public Task IdLookupAndInventoryLabelsKeepTheNumericBindingValue() => UiThread.Run(async () =>
    {
        var ids = new ManagedCatalogType("Terraria", "Terraria.exe", "Terraria.ID.ItemID", "System.Object", false, false, false,
            [new("CopperCoin", "CopperCoin", "System.Int32", true, false, true, false, "") { ConstantValue = "71" },
             new("OtherItem", "OtherItem", "System.Int32", true, false, true, false, "") { ConstantValue = "710" }], [], []);
        var field = new ManagedFieldStep { DeclaringModule = "Terraria.exe", DeclaringType = "Terraria.Item", Name = "type", FieldType = "System.Int32" };
        var key = new ManagedCollectionKey { Field = field };
        var recipe = new ManagedFieldRecipe { Module = "Terraria.exe", TypeName = "Terraria.Main", StaticField = "inventory", StaticFieldType = "Terraria.Item[]", ValueKind = ValueKind.Int32,
            FieldPath = [new() { Kind = ManagedFieldStepKind.ArrayElement, ElementType = "Terraria.Item", ElementModule = "Terraria.exe" }, field] };
        var candidate = new ManagedFieldCandidate(Guid.NewGuid(), "ItemType", "Terraria.Main.inventory[choose item].type", ValueKind.Int32, false, false, true, recipe, "fixture");
        var collection = new ManagedCollectionCandidate(candidate, [key]);
        var catalog = new ManagedGameCatalog([], [ids], [], [], false) { Collections = [collection] };
        var sessionId = Guid.NewGuid();
        int reads = 0;
        var window = new ManagedGameDiscoveryWindow(catalog, "Fixture", selected =>
        {
            reads++;
            Assert.Equal("71", selected.Recipe.FieldPath[0].Selector!.Key!.Value);
            return Task.FromResult(new ManagedFieldValue("71", null, ValueKind.Int32, false, ManagedCollectionValidation.PathName(selected.Recipe), sessionId));
        }, _ => throw new Exception("Lookup must not compile"), _ => throw new Exception("Lookup must not rediscover"),
        browse: _ => Task.FromResult(new ManagedCollectionResult(1, 0, [new(0, "Terraria.Item", "71", "71")], sessionId, ManagedCollectionValidation.PathName(recipe))));
        try
        {
            Get<TextBox>("idSearch").Text = "71";
            var entry = Assert.IsType<ManagedValueName>(Assert.Single(Get<DataGrid>("idResults").Items.Cast<object>()));
            Assert.Equal("Copper Coin", entry.DisplayName);
            Assert.Equal(0, reads);
            Get<ListBox>("collectionPaths").SelectedIndex = 0;
            await Call("BrowseCollectionAsync", 0);
            var grid = Get<DataGrid>("collectionItems");
            var item = Assert.IsType<ManagedCollectionItem>(Assert.Single(grid.Items.Cast<object>()));
            Assert.Equal("71", item.KeyValue);
            Assert.Equal("71", item.Value);
            foreach (var column in grid.Columns.OfType<DataGridTextColumn>().Where(column => column.Header.ToString()!.Contains("known name")))
            {
                var binding = Assert.IsType<Binding>(column.Binding);
                Assert.Equal("71 · Copper Coin", binding.Converter.Convert(item, typeof(string), null!, CultureInfo.InvariantCulture));
            }
            grid.SelectedItem = item;
            await Call("BindCollectionAsync");
            Assert.Equal(1, reads);
            var row = Assert.Single(Get<DataGrid>("candidates").Items.Cast<object>());
            Assert.Equal("71 (first read) · Copper Coin", row.GetType().GetProperty("Observed")!.GetValue(row));
        }
        finally { window.Close(); }
        T Get<T>(string name) => (T)typeof(ManagedGameDiscoveryWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        async Task Call(string name, params object?[] arguments) => await (Task)typeof(ManagedGameDiscoveryWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, arguments)!;
    });
}
