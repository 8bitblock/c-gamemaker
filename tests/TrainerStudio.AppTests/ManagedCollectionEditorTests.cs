using System.Reflection;
using System.Windows.Controls;
using TrainerStudio.App;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed partial class EditorWorkflowTests
{
    [Fact]
    public Task CollectionBrowserBindsOnlyAfterAFreshReadAndInvalidatesChangedAttachments() => UiThread.Run(async () =>
    {
        var key = new ManagedCollectionKey { Field = new() { DeclaringModule = "Game.dll", DeclaringType = "Item", Name = "Id", FieldType = "System.Int32" } };
        var recipe = new ManagedFieldRecipe { Module = "Game.dll", TypeName = "Globals", StaticField = "Inventory", StaticFieldType = "Item[]", ValueKind = ValueKind.Int32,
            FieldPath = [new() { Kind = ManagedFieldStepKind.ArrayElement, ElementType = "Item", ElementModule = "Game.dll" },
                new() { DeclaringModule = "Game.dll", DeclaringType = "Item", Name = "Amount", FieldType = "System.Int32" }] };
        var template = new ManagedFieldCandidate(Guid.NewGuid(), "Amount", "Globals.Inventory[choose item].Amount", ValueKind.Int32, false, false, true, recipe, "fixture");
        var collection = new ManagedCollectionCandidate(template, [key]);
        var objectRoute = recipe with { StaticField = "Journal", FieldPath = [recipe.FieldPath[0]], IsReadOnly = true, InspectObjectsOnly = true };
        var catalog = new ManagedGameCatalog([], [], [], [], false) { Collections = [collection], ObjectCollections = [new(Guid.NewGuid(), objectRoute, [key])] };
        int reads = 0, browses = 0; Guid current = Guid.NewGuid(); bool changeAttachment = false;
        var window = new ManagedGameDiscoveryWindow(catalog, "Fixture", candidate =>
        {
            reads++; Assert.Equal(ManagedElementSelection.Key, candidate.Recipe.FieldPath[0].Selector!.Kind);
            Assert.Equal("7", candidate.Recipe.FieldPath[0].Selector!.Key!.Value);
            return Task.FromResult(new ManagedFieldValue("15", null, ValueKind.Int32, false, ManagedCollectionValidation.PathName(candidate.Recipe), changeAttachment ? Guid.NewGuid() : current));
        }, _ => throw new Exception("Browsing cannot compile"), _ => throw new Exception("Browsing cannot rediscover"),
        browse: request =>
        {
            browses++; Assert.NotNull(request.Key);
            if (request.FieldOffset is not null)
            {
                Assert.Equal(1, request.Count); Assert.Equal(current, request.SessionId); Assert.Equal("7", request.ExpectedKey);
                var field = request.Recipe.InspectObjectsOnly ? new ManagedObjectField(recipe.FieldPath[1] with { Name = "Description", FieldType = "System.String" }, "\"Map\"") : new(recipe.FieldPath[1], "10");
                var item = new ManagedCollectionItem(0, "Item", null, "7") { Fields = new(1, 0, [field]) };
                return Task.FromResult(new ManagedCollectionResult(1, 0, [item], current, ManagedCollectionValidation.PathName(request.Recipe)));
            }
            Assert.Equal(64, request.Count);
            return Task.FromResult(new ManagedCollectionResult(1, 0, [new(0, "Item", request.Recipe.InspectObjectsOnly ? null : "10", "7")], current, ManagedCollectionValidation.PathName(request.Recipe)));
        });
        try
        {
            GetBrowser<ListBox>("collectionPaths").SelectedIndex = 0;
            Assert.Equal(0, reads); Assert.Equal(0, browses);
            await CallBrowser("BrowseCollectionAsync", 0);
            Assert.Equal(1, browses); Assert.Equal(0, reads);
            GetBrowser<DataGrid>("collectionItems").SelectedIndex = 0;
            await CallBrowser("InspectFieldsAsync", 0);
            Assert.Contains("Item.Amount (System.Int32) = 10", GetBrowser<TextBox>("details").Text);
            Assert.Equal(0, reads);
            await CallBrowser("BindCollectionAsync");
            Assert.Equal(1, reads);
            var candidates = GetBrowser<DataGrid>("candidates");
            object row = Assert.Single(candidates.Items.Cast<object>());
            var bound = (ManagedFieldCandidate)row.GetType().GetProperty("Candidate")!.GetValue(row)!;
            Assert.Equal("7", bound.Recipe.FieldPath[0].Selector!.Key!.Value);
            Assert.Null(recipe.FieldPath[0].Selector);
            GetBrowser<ListBox>("collectionPaths").SelectedIndex = 0;
            await CallBrowser("BrowseCollectionAsync", 0);
            GetBrowser<DataGrid>("collectionItems").SelectedIndex = 0;
            changeAttachment = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => CallBrowser("BindCollectionAsync"));
            Assert.Empty(GetBrowser<DataGrid>("collectionItems").Items.Cast<object>());
            Assert.Single(candidates.Items.Cast<object>());
            GetBrowser<ListBox>("collectionPaths").SelectedIndex = 1;
            await CallBrowser("BrowseCollectionAsync", 0);
            GetBrowser<DataGrid>("collectionItems").SelectedIndex = 0;
            await CallBrowser("InspectFieldsAsync", 0);
            Assert.Contains("Item.Description (System.String) = \"Map\"", GetBrowser<TextBox>("details").Text);
            await Assert.ThrowsAsync<ArgumentException>(() => CallBrowser("BindCollectionAsync"));
            Assert.Single(candidates.Items.Cast<object>());
        }
        finally { window.Close(); }
        T GetBrowser<T>(string field) => (T)typeof(ManagedGameDiscoveryWindow).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        async Task CallBrowser(string method, params object?[] arguments) => await (Task)typeof(ManagedGameDiscoveryWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, arguments)!;
    });
}
