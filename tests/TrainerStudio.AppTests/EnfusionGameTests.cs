using System.IO;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class EnfusionGameTests
{
    private static readonly EnfusionPlayerSnapshot Sample = new(7, "Owned player", new(10.25, -2.5, 300));
    private static EnfusionGame Game(FixtureApi api) => new(api, EnfusionNativeBuild.Module, EnfusionNativeBuild.Sha256);

    [Theory]
    [InlineData(EnfusionNativeBuild.Sha256, false)]
    [InlineData(EnfusionNativeBuild.Sha256, true)]
    [InlineData(EnfusionNativeBuild.UpdatedSha256, true)]
    public void GroupedSampleUsesOneLogicalRequestBoundToTheQualifiedBuild(string hash, bool lowercase)
    {
        var api = new FixtureApi();
        var game = new EnfusionGame(api, lowercase ? EnfusionNativeBuild.Module.ToLowerInvariant() : EnfusionNativeBuild.Module,
            lowercase ? hash.ToLowerInvariant() : hash);
        Assert.Equal(Sample, game.ReadPlayer());
        Assert.Equal(new EnfusionRequest(EnfusionOperation.GetPlayer, EnfusionNativeBuild.Module, hash), Assert.Single(api.Requests));
    }

    [Fact]
    public void IndividualPropertiesRequestFreshSamples()
    {
        var api = new FixtureApi();
        api.Reply = _ => new() { Ready = true, Confirmed = true,
            Player = new(api.Requests.Count, "Player " + api.Requests.Count, new(api.Requests.Count, 0, 0)) };
        var game = Game(api);
        Assert.Equal(1, game.Player.PlayerId);
        Assert.Equal("Player 2", game.Player.Name);
        Assert.Equal(3, game.Player.Origin.X);
        Assert.Equal(3, api.Requests.Count);
        Assert.All(api.Requests, request => Assert.Equal(EnfusionOperation.GetPlayer, request.Operation));
    }

    [Fact]
    public void AbsentPlayerIsReportedWithoutInventingAnEntity()
    {
        var api = new FixtureApi { Reply = _ => new() { Ready = true, Confirmed = true, Message = "No controlled entity in the menu." } };
        var game = Game(api);
        Assert.False(game.TryReadPlayer(out var player, out string? reason));
        Assert.Null(player);
        Assert.Equal("No controlled entity in the menu.", reason);
        Assert.Equal(reason, Assert.Throws<InvalidOperationException>(() => game.ReadPlayer()).Message);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void UnreadyOrIncompleteReadsRemainErrorsInsteadOfMissingPlayer(bool ready, bool confirmed)
    {
        var api = new FixtureApi { Reply = _ => new() { Ready = ready, Confirmed = confirmed, Message = "Owned read was incomplete." } };
        var error = Assert.Throws<InvalidOperationException>(() => Game(api).TryReadPlayer(out _, out _));
        Assert.Equal("Owned read was incomplete.", error.Message);
        Assert.Single(api.Requests);
    }

    [Theory]
    [InlineData("missing-name")]
    [InlineData("long-name")]
    [InlineData("missing-origin")]
    [InlineData("nan")]
    [InlineData("infinity")]
    [InlineData("outside-float32")]
    public void MalformedPlayerSamplesAreNotPublished(string invalid)
    {
        var sample = invalid switch
        {
            "missing-name" => Sample with { Name = null! },
            "long-name" => Sample with { Name = new string('x', 4097) },
            "missing-origin" => Sample with { Origin = null! },
            "nan" => Sample with { Origin = new(double.NaN, 0, 0) },
            "infinity" => Sample with { Origin = new(0, double.PositiveInfinity, 0) },
            _ => Sample with { Origin = new(0, 0, 1e100) }
        };
        var api = new FixtureApi { Reply = _ => new() { Ready = true, Confirmed = true, Player = sample } };
        Assert.Throws<InvalidDataException>(() => Game(api).TryReadPlayer(out _, out _));
        Assert.Single(api.Requests);
    }

    [Fact]
    public void TransportErrorsPropagateWithoutBeingRetriedOrReportedAsNoPlayer()
    {
        var expected = new IOException("Owned pipe disconnected.");
        var api = new FixtureApi { Reply = _ => throw expected };
        var game = Game(api);
        Assert.Same(expected, Assert.Throws<IOException>(() => game.TryReadPlayer(out _, out _)));
        Assert.Single(api.Requests);
        Assert.Same(expected, Assert.Throws<IOException>(() => game.ReadPlayer()));
        Assert.Equal(2, api.Requests.Count);
    }

    [Fact]
    public void CancellationAndUnknownBuildFailBeforeCallingTheBroker()
    {
        var api = new FixtureApi { Token = new CancellationToken(canceled: true) };
        Assert.ThrowsAny<OperationCanceledException>(() => Game(api).ReadPlayer());
        Assert.Throws<NotSupportedException>(() => new EnfusionGame(api, EnfusionNativeBuild.Module, new string('A', 64)));
        Assert.Empty(api.Requests);
    }

    private sealed class FixtureApi : ITrainerScriptApi
    {
        internal readonly List<EnfusionRequest> Requests = [];
        internal CancellationToken Token;
        internal Func<EnfusionRequest, EnfusionResult> Reply = _ => new() { Ready = true, Confirmed = true, Player = Sample };
        public EnfusionResult Enfusion(EnfusionRequest request) { Requests.Add(request); return Reply(request); }
        public CancellationToken Cancellation => Token;
        public ulong Resolve(AddressRecipe recipe) => throw new NotSupportedException();
        public T Read<T>(ulong address) where T : struct => throw new NotSupportedException();
        public void Write<T>(ulong address, T value) where T : struct => throw new NotSupportedException();
        public void Log(object? value) { }
        public void ReportState(string key, string label, string value, string? subject = null) { }
        public Task Delay(int milliseconds) => Task.Delay(milliseconds);
    }
}
