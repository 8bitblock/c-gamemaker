using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.TrainerWorker;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class GlacierAbilityPersistenceTests
{
    private sealed class Game : IAsyncDisposable
    {
        public readonly GlacierAbilityPersistence Abilities;
        public readonly Dictionary<string, JsonElement> Values = new()
        {
            ["m_bIsInvincible"] = JsonSerializer.SerializeToElement(false), ["m_bVisible"] = JsonSerializer.SerializeToElement(true),
            ["trainer.FireRate"] = JsonSerializer.SerializeToElement(1), ["trainer.PlayerSpeed"] = JsonSerializer.SerializeToElement(1)
        };
        public string Scene = "0000000000000001", Player = "0000000000000047";
        public bool Loaded = true, Writable = true, LoseWriteReply;
        public readonly List<(string Scene, string Player, string Property)> Writes = [];
        public Game() => Abilities = new(Guid.NewGuid(), () => Writable, SendAsync, Timeout.InfiniteTimeSpan);
        public Task<GlacierResult> Set<T>(string property, T value) => Abilities.SetAsync(
            new(GlacierOperation.SetProperty, "HITMAN3.exe", new string('A', 64), new(GlacierEntityKind.Player),
                GlacierAbilityPersistence.Command, JsonSerializer.SerializeToElement(new { property, value })), SendAsync, () => { }, CancellationToken.None);
        public Task<GlacierResult> SendAsync(GlacierRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.True(Writable);
            if (!Loaded) throw new InvalidOperationException("Mission loading.");
            if (request.Operation == GlacierOperation.GetEntity)
            {
                Assert.Equal(GlacierAbilityPersistence.Observation, request.Property);
                Assert.Equal(GlacierEntityKind.Player, request.Entity!.Kind);
            }
            else
            {
                Assert.Equal(GlacierOperation.SetProperty, request.Operation);
                Assert.Equal(GlacierEntityKind.Player, request.Entity!.Kind);
                Assert.Equal(GlacierAbilityPersistence.Command, request.Entity.Source);
                Assert.Equal(Scene, request.Entity.SceneGeneration);
                Assert.Equal(Player, request.Entity.Id);
                Values[request.Property] = request.Value!.Value;
                Writes.Add((Scene, Player, request.Property));
                if (LoseWriteReply) throw new IOException("Reply lost after the write.");
            }
            var props = Values.ToDictionary(p => p.Key, p => new GlacierPropertyValue(p.Value.ValueKind == JsonValueKind.Number ? "float32" : "bool", p.Value));
            props.Add(GlacierAbilityPersistence.Observation, new("bool", JsonSerializer.SerializeToElement(true)));
            return Task.FromResult(new GlacierResult { Entity = new() { Source = "native", Id = Player, SceneGeneration = Scene, Properties = props } });
        }
        public ValueTask DisposeAsync() => Abilities.DisposeAsync();
    }

    [Fact]
    public async Task RestartsUseFreshPlayerAndSettingsWithoutRerunningActions()
    {
        await using var game = new Game();
        await game.Set("m_bIsInvincible", true); await game.Set("m_bVisible", false); await game.Set("trainer.FireRate", 2.25);
        await game.Abilities.RefreshAsync();
        Assert.Equal(3, game.Writes.Count);
        game.Scene = "0000000000000002"; game.Player = "0000000000000084";
        game.Values["m_bIsInvincible"] = JsonSerializer.SerializeToElement(false);
        game.Values["m_bVisible"] = JsonSerializer.SerializeToElement(true);
        game.Values["trainer.FireRate"] = JsonSerializer.SerializeToElement(1);
        game.Writable = false;
        await game.Abilities.RefreshAsync();
        Assert.Equal(3, game.Writes.Count);
        game.Writable = true;
        await game.Abilities.RefreshAsync(); await game.Abilities.RefreshAsync();
        Assert.Equal(6, game.Writes.Count);
        Assert.All(game.Writes.Skip(3), write => { Assert.Equal(game.Scene, write.Scene); Assert.Equal(game.Player, write.Player); });
        Assert.True(game.Values["m_bIsInvincible"].GetBoolean()); Assert.False(game.Values["m_bVisible"].GetBoolean());
        Assert.Equal(2.25, game.Values["trainer.FireRate"].GetDouble());
        Assert.Contains("God mode", game.Abilities.Status);
        await game.Set("trainer.FireRate", 1);
        Assert.DoesNotContain("Fire rate", game.Abilities.Status);
    }

    [Fact]
    public async Task OffDuringLoadingAndDetachRevokeFutureWrites()
    {
        await using var game = new Game();
        await game.Set("m_bIsInvincible", true);
        game.Loaded = false;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => game.Set("m_bIsInvincible", false));
        Assert.Contains("Auto reapply stopped", error.Message);
        game.Loaded = true; game.Values["m_bIsInvincible"] = JsonSerializer.SerializeToElement(false);
        await game.Abilities.RefreshAsync();
        Assert.Single(game.Writes);
        Assert.Equal("No abilities selected.", game.Abilities.Status);
        await game.Set("m_bVisible", false);
        await game.Abilities.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => game.Abilities.RefreshAsync());
        Assert.Equal(2, game.Writes.Count);
    }

    [Fact]
    public async Task LostReplyIsObservedBeforeAnotherWriteAndOneShotsNeverEnterTheList()
    {
        await using var game = new Game();
        await game.Set("trainer.PlayerSpeed", 1.5);
        game.Scene = "0000000000000002"; game.LoseWriteReply = true;
        game.Values["trainer.PlayerSpeed"] = JsonSerializer.SerializeToElement(1);
        await game.Abilities.RefreshAsync();
        Assert.Equal(2, game.Writes.Count);
        await game.Abilities.RefreshAsync();
        Assert.Equal(2, game.Writes.Count);
        await Assert.ThrowsAsync<ArgumentException>(() => game.Set("trainer.InventoryGrant", true));
        await Assert.ThrowsAsync<ArgumentException>(() => game.Set("trainer.MissionStories", true));
        await Assert.ThrowsAsync<ArgumentException>(() => game.Set("trainer.PlayerSpeed", 90));
        Assert.Equal(2, game.Writes.Count);
    }

    [Fact]
    public async Task FailedRateChangeKeepsThePreviouslyConfirmedRate()
    {
        await using var game = new Game();
        await game.Set("trainer.PlayerSpeed", 1.5);
        game.Loaded = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => game.Set("trainer.PlayerSpeed", 2.5));
        game.Loaded = true; game.Values["trainer.PlayerSpeed"] = JsonSerializer.SerializeToElement(1);
        await game.Abilities.RefreshAsync();
        Assert.Equal(1.5, game.Values["trainer.PlayerSpeed"].GetDouble());
    }
    [Fact]
    public async Task ExpiredScriptCannotClearSelectionsAndDetachDrainsAnOutstandingProbe()
    {
        await using var game = new Game();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<GlacierResult> Probe(GlacierRequest _, CancellationToken token)
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException();
        }
        await using var manager = new GlacierAbilityPersistence(Guid.NewGuid(), () => true, Probe, Timeout.InfiniteTimeSpan);
        GlacierRequest Command(bool enabled) => new(GlacierOperation.SetProperty, "HITMAN3.exe", new string('A', 64),
            new(GlacierEntityKind.Player), GlacierAbilityPersistence.Command, JsonSerializer.SerializeToElement(new { property = "m_bIsInvincible", value = enabled }));
        await manager.SetAsync(Command(true), game.SendAsync, () => { }, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.SetAsync(Command(false), game.SendAsync,
            () => throw new InvalidOperationException("Expired script."), CancellationToken.None));
        Assert.Contains("God mode", manager.Status);
        var refreshing = manager.RefreshAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await manager.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refreshing);
        Assert.Single(game.Writes);
        Assert.Equal("No abilities selected.", manager.Status);
    }
}
