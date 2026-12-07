using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.Core;
using Xunit;
using YomiPractice.Maker;

namespace TrainerStudio.YomiNetworkTests;

public sealed class GuardReportingTests
{
    private static readonly string Guard = ReadGuard();
    private static readonly ScriptOptions Options = ScriptOptions.Default.AddReferences(typeof(YomiClient).Assembly, typeof(ITrainerScriptApi).Assembly)
        .AddImports("System", "System.Threading", "System.Threading.Tasks", "TrainerStudio.Core");

    private static string ReadGuard()
    {
        using var source = typeof(GuardReportingTests).Assembly.GetManifestResourceStream("YomiHustle.Guard.csx");
        using var reader = new StreamReader(source!);
        Assert.Equal("#r \"YomiMakerClient.dll\"", reader.ReadLine());
        return reader.ReadToEnd(); // The corresponding assembly is referenced directly in this isolated script fixture.
    }

    private static Task Run(GuardReportingGlobals globals, string code) => CSharpScript.Create(Guard + "\n" + code, Options,
        typeof(GuardReportingGlobals)).RunAsync(globals);

    [Theory]
    [InlineData("health", 1, "yomi-health-1")]
    [InlineData("turn", 1, "yomi-turn-1")]
    [InlineData("mp-read", 0, "yomi-mp-move")]
    public async Task FailuresAppearInStateAndScriptResultsAndStillFailTheRun(string action, int side, string key)
    {
        var globals = new GuardReportingGlobals();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(globals, $"await YomiCommand(\"{action}\", \"Fixture\", {side});"));
        Assert.Equal(GuardReportingGlobals.Failure, failure.Message);
        Assert.Contains(GuardReportingGlobals.Failure, globals.Logs);
        Assert.Equal(GuardReportingGlobals.Failure, globals.States[key].Value);
        if (side == 0) Assert.Equal("Unavailable", globals.States["yomi-mp-position"].Value);
        else Assert.Equal("Unavailable", globals.States[key].Subject);
    }

    [Fact]
    public async Task HostCardsDistinguishOneStartingSeatFromSettingsSharedByBothFighters()
    {
        var globals = new GuardReportingGlobals();
        await Run(globals, """
            ShowYomiResult("health", "Health", 2, "Host setup · P2 starts at 80%");
            ShowYomiResult("di", "DI", 1, "Host setup · DI disabled");
            ShowYomiResult("di", "DI", 2, "Host setup · DI enabled");
            """);
        Assert.Equal("Host setup · P2", globals.States["yomi-health-2"].Subject);
        Assert.Equal(("Host setup · DI enabled", "Host setup · Both fighters"), globals.States["yomi-di-host"]);
        Assert.Equal(2, globals.States.Count);
    }

    [Fact]
    public async Task ReadingWithoutAMoveClearsThePreviousLockDetails()
    {
        var globals = new GuardReportingGlobals();
        await Run(globals, """
            ShowYomiResult("mp-read", "Opponent move", 0, "P2 locked Jump · tick 12\nStage (4, 8)\nPrediction · Using the locked Jump\nAim (0, -50)\nOptions · reverse");
            ShowYomiResult("mp-read", "Opponent move", 0, "No committed move has arrived.");
            """);
        Assert.Equal("No committed move has arrived.", globals.States["yomi-mp-move"].Value);
        foreach (string key in new[] { "yomi-mp-position", "yomi-mp-prediction", "yomi-mp-aim", "yomi-mp-di", "yomi-mp-target", "yomi-mp-inputs", "yomi-mp-options" })
            Assert.Equal("No committed move", globals.States[key].Value);
    }

    [Fact]
    public async Task GamePredictionUsesTheSessionStatusLineAndPreservesCustomInputs()
    {
        var globals = new GuardReportingGlobals();
        await Run(globals, """
            ShowYomiResult("mp-ready", "Opponent move", 0, "P2 locked Jump · tick 12\nStage X 0, Y 0\nPrediction · Previewing the opponent’s locked Jump\nMove direction · up\nPrediction · custom selector\nOptions · Flip off");
            """);
        Assert.Equal(("Previewing the opponent’s locked Jump", "Multiplayer"), globals.States["yomi-mp-prediction"]);
        Assert.Equal("Prediction · custom selector", globals.States["yomi-mp-inputs"].Value);
        Assert.Equal("up", globals.States["yomi-mp-aim"].Value);
        Assert.Contains("Prediction · Previewing the opponent’s locked Jump", globals.Logs);
        await Run(globals, """
            ShowYomiResult("mp-read", "Opponent move", 0, "P2 locked Jump · tick 12\nStage X 0, Y 0\nMove direction · up");
            """);
        Assert.Equal("No prediction status reported", globals.States["yomi-mp-prediction"].Value);
        await Run(globals, """
            ShowYomiResult("mp-read", "Opponent move", 0, "Waiting for P2’s move.", "Waiting for lock");
            """);
        Assert.Equal("Waiting for lock", globals.States["yomi-mp-prediction"].Value);
        Assert.Equal("Waiting for lock", globals.States["yomi-mp-aim"].Value);
    }

    [Fact]
    public async Task LockCardsKeepAimDiCoordinatesAndTargetSeparateAndLogTheFullPacket()
    {
        var globals = new GuardReportingGlobals();
        await Run(globals, """
            ShowYomiResult("mp-read", "Opponent move", 0,
                "P2 locked Jump · tick 12\nStage (24, -10) · 12 right\nMove direction · Aim up-right (30, -40)\nDirectional influence · left (-90, 0)\nTarget at lock (self) · 24, 0\nStrength · 5\nOptions · Flip off\nSubmitted data · {\"x\":30,\"y\":-40}\nSubmitted extra · {\"reverse\":false}");
            """);
        Assert.Equal("Stage (24, -10) · 12 right", globals.States["yomi-mp-position"].Value);
        Assert.Equal("Aim up-right (30, -40)", globals.States["yomi-mp-aim"].Value);
        Assert.Equal("left (-90, 0)", globals.States["yomi-mp-di"].Value);
        Assert.Contains("24, 0", globals.States["yomi-mp-target"].Value);
        Assert.Equal("Strength · 5", globals.States["yomi-mp-inputs"].Value);
        Assert.Contains("Flip off", globals.States["yomi-mp-options"].Value);
        Assert.Contains("Submitted data · {\"x\":30,\"y\":-40}", globals.Logs);
        Assert.Contains("Submitted extra · {\"reverse\":false}", globals.Logs);
    }
}

public sealed class GuardReportingGlobals
{
    public const string Failure = "This fixture is outside the supported match stage.";
    public List<string> Logs { get; } = [];
    public Dictionary<string, (string Value, string Subject)> States { get; } = [];
    public CancellationToken Cancellation => CancellationToken.None;
    public void Log(object value) => Logs.Add(value.ToString());
    public void ReportState(string key, string label, string value, string subject) => States[key] = (value, subject);
    public NativeTargetInfo NativeTarget(NativeTargetRequest request) => throw new InvalidOperationException(Failure);
    public string AssetPath(string name) => throw new InvalidOperationException("This fixture does not need a launcher.");
    public Task Delay(int milliseconds) => throw new InvalidOperationException("This fixture does not start a watch.");
}
