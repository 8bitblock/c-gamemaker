using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class IterationHelpersTests
{
    private sealed record SampleItem(int Id, string Kind, string Name, int Power);

    [Fact]
    public void IteratePagesCollectsAllPagesAndRespectsMaxItems()
    {
        var source = Enumerable.Range(1, 135).Select(i => new SampleItem(i, i % 2 == 0 ? "Weapon" : "Armor", $"Item_{i}", i * 5)).ToArray();
        int calls = 0;

        var all = Iteration.IteratePages((offset, limit) =>
        {
            calls++;
            return source.Skip(offset).Take(limit).ToArray();
        }, pageSize: 50, maxItems: 500);

        Assert.Equal(135, all.Count);
        Assert.Equal(3, calls);

        var capped = Iteration.IteratePages((offset, limit) => source.Skip(offset).Take(limit).ToArray(), pageSize: 20, maxItems: 35);
        Assert.Equal(35, capped.Count);
        Assert.Equal(1, capped[0].Id);
        Assert.Equal(35, capped[^1].Id);
    }

    [Fact]
    public void CollectAndFluentTransformationsSupportResilientPipelines()
    {
        var items = new[]
        {
            new SampleItem(1, "Weapon", "Iron Sword", 20),
            new SampleItem(2, "Armor", "Wood Shield", 10),
            new SampleItem(3, "Weapon", "Broken Blade", -1),
            new SampleItem(4, "Weapon", "Dragon Greatsword", 95)
        };

        var log = new List<string>();
        var result = Iteration.Collect(items, item =>
            {
                if (item.Power < 0) throw new InvalidOperationException("Corrupt item");
                return item;
            },
            where: item => item.Kind == "Weapon",
            continueOnError: true)
            .Filter(item => item.Power >= 20)
            .Map(item => $"{item.Name} ({item.Power})")
            .Apply((text, index) => log.Add($"{index}:{text}"));

        Assert.True(result.HasErrors);
        Assert.Equal(1, result.FailedCount);
        Assert.Equal(2, result.Count);
        Assert.Equal(["0:Iron Sword (20)", "1:Dragon Greatsword (95)"], log);
        Assert.Contains("2 items (1 error)", result.ToSummary());
    }

    [Fact]
    public async Task ForEachAsyncIteratesInOrderAndSupportsGrouping()
    {
        var items = new[]
        {
            new SampleItem(1, "Weapon", "Bow", 15),
            new SampleItem(2, "Potion", "Health", 50),
            new SampleItem(3, "Weapon", "Staff", 40)
        };

        var seen = new List<int>();
        var result = await Iteration.ForEachAsync(items, async (item, _) =>
        {
            await Task.Yield();
            seen.Add(item.Id);
        }, delayMilliseconds: 0);

        Assert.Equal([1, 2, 3], seen);
        var grouped = result.GroupByKey(item => item.Kind);
        Assert.Equal(2, grouped["Weapon"].Count);
        Assert.Single(grouped["Potion"]);
    }
}
