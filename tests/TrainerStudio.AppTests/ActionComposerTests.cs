using System.Globalization;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ActionComposerTests
{
    [Fact]
    public async Task TypedInputsReadResultsConditionsAndRepeatedStepsExecuteInOrder()
    {
        var field = Field();
        var definition = new VisualActionDefinition { Fields = [field], OnSteps =
        [
            new() { Kind = ActionStepKind.Read, FieldId = field.Id, ResultName = "before" },
            new() { Kind = ActionStepKind.If, Value = Variable("before"), AlternateValue = ActionOperand.Literal("20"), Comparison = ActionComparison.Less,
                Steps = [new() { Kind = ActionStepKind.Set, FieldId = field.Id, Value = Parameter("amount"), ResultName = "written" },
                    new() { Kind = ActionStepKind.ReportState, Key = "after", Label = "After", Value = Variable("written") }],
                ElseSteps = [new() { Kind = ActionStepKind.Log, Value = ActionOperand.Literal("not needed") }] },
            new() { Kind = ActionStepKind.Repeat, Value = ActionOperand.Literal("3"), Steps =
                [new() { Kind = ActionStepKind.Add, FieldId = field.Id, Value = ActionOperand.Literal("2") }, new() { Kind = ActionStepKind.Delay, Value = ActionOperand.Literal("1") }] }
        ] };
        List<TrainerParameter> inputs = [new() { Key = "amount", Label = "Amount", DefaultValue = "30" }];
        var control = ActionComposerGenerator.GenerateControl("Combo", definition, inputs);
        var api = new FakeGlobals(ScriptInputValidation.Resolve(inputs)); api.Values[16] = 10;
        await Execute(control.Script, api);
        Assert.Equal(new object[] { 30, 32, 34, 36 }, api.Writes);
        Assert.Equal(3, api.Delays.Count); Assert.Contains("after=30", api.Observations);
        Assert.Equal(36, api.Values[16]);
        Assert.True(ActionComposerGenerator.MatchesGeneratedSource(control));
        Assert.Single(control.ActionDefinition!.Fields);
    }

    [Fact]
    public async Task AFailedStepStopsLaterWritesAndKeepsEarlierChanges()
    {
        var field = Field(); field.Maximum = "20";
        var action = new VisualActionDefinition { Fields = [field], OnSteps =
            [Set(field, "12"), new() { Kind = ActionStepKind.Set, FieldId = field.Id, Value = Parameter("amount") }, Set(field, "15")] };
        List<TrainerParameter> inputs = [new() { Key = "amount", Label = "Amount", DefaultValue = "999" }];
        var control = ActionComposerGenerator.GenerateControl("Fail", action, inputs);
        var globals = new FakeGlobals(ScriptInputValidation.Resolve(inputs)); globals.Values[16] = 10;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Execute(control.Script, globals));
        Assert.Equal(12, Assert.Single(globals.Writes)); Assert.Equal(12, globals.Values[16]);
    }

    [Fact]
    public async Task CancellationPreventsTheNextStep()
    {
        var field = Field();
        var action = new VisualActionDefinition { Fields = [field], OnSteps =
            [Set(field, "12"), new() { Kind = ActionStepKind.Delay, Value = ActionOperand.Literal("1") }, Set(field, "15")] };
        using var cancellation = new CancellationTokenSource();
        var globals = new FakeGlobals(cancellation: cancellation.Token) { OnDelay = cancellation.Cancel }; globals.Values[16] = 10;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Execute(ActionComposerGenerator.GenerateControl("Cancel", action).Script, globals));
        Assert.Equal(12, Assert.Single(globals.Writes));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1001")]
    public async Task RepeatRejectsCountsOutsideItsBounds(string count)
    {
        var control = ActionComposerGenerator.GenerateControl("Repeat", new() { OnSteps = [new() { Kind = ActionStepKind.Repeat, Value = ActionOperand.Literal(count), Steps = [new() { Kind = ActionStepKind.Log }] }] });
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Execute(control.Script, new FakeGlobals()));
    }

    [Fact]
    public void VariablesCannotEscapeTheirBranchOrChangeType()
    {
        var field = Field();
        var action = new VisualActionDefinition { Fields = [field], OnSteps =
        [new() { Kind = ActionStepKind.If, Steps = [new() { Kind = ActionStepKind.Read, FieldId = field.Id, ResultName = "inner" }] }, new() { Kind = ActionStepKind.Log, Value = Variable("inner") }] };
        Assert.Throws<ArgumentException>(() => ActionComposerGenerator.GenerateControl("Scope", action));
        action.OnSteps = [new() { Kind = ActionStepKind.Set, FieldId = field.Id, Value = Parameter("amount") }];
        Assert.Throws<ArgumentException>(() => ActionComposerGenerator.GenerateControl("Types", action,
            [new() { Key = "amount", Label = "Amount", Kind = TrainerParameterKind.Boolean, DefaultValue = "true" }]));
    }

    [Fact]
    public async Task UInt64InputsRemainExactAndAreNeverInsertedIntoSource()
    {
        var field = Field(); field.ValueKind = ValueKind.UInt64;
        List<TrainerParameter> inputs = [new() { Key = "amount", Label = "Amount", ValueKind = ValueKind.UInt64, DefaultValue = ulong.MaxValue.ToString(CultureInfo.InvariantCulture) }];
        var control = ActionComposerGenerator.GenerateControl("Large", new() { Fields = [field], OnSteps = [new() { Kind = ActionStepKind.Set, FieldId = field.Id, Value = Parameter("amount") }] }, inputs);
        var api = new FakeGlobals(ScriptInputValidation.Resolve(inputs)); api.Values[16] = 1UL;
        await Execute(control.Script, api);
        Assert.Equal(ulong.MaxValue, Assert.Single(api.Writes)); Assert.DoesNotContain(ulong.MaxValue.ToString(CultureInfo.InvariantCulture), control.Script);
    }

    [Fact]
    public async Task PairedActionsGenerateIndependentPortableScriptsAndSnapshots()
    {
        var field = Field();
        var action = new VisualActionDefinition { Fields = [field], IsToggle = true, OnSteps = [Set(field, "1")], OffSteps = [Set(field, "0")] };
        var control = ActionComposerGenerator.GenerateControl("Toggle", action);
        action.Fields[0].Recipe.Offset = 999; action.OnSteps[0].Value.Value = "777";
        var globals = new FakeGlobals(); globals.Values[16] = 5;
        await Execute(control.Script, globals); await Execute(control.DisableScript, globals);
        Assert.Equal(ControlKind.ScriptToggle, control.Kind); Assert.Equal(new object[] { 1, 0 }, globals.Writes);
        control.Script += "\nLog(\"custom\");"; Assert.False(ActionComposerGenerator.MatchesGeneratedSource(control));
        Assert.Equal("1", control.ActionDefinition!.OnSteps[0].Value.Value);
    }

    [Fact]
    public async Task AdapterArgumentsRemainDataAndResultsCanFeedLogs()
    {
        var action = new VisualActionDefinition { OnSteps = [new() { Kind = ActionStepKind.AdapterCommand, AdapterId = Guid.NewGuid(), CommandId = "spawn", Arguments = new() { ["item"] = Parameter("item") }, ResultName = "response" }, new() { Kind = ActionStepKind.Log, Value = Variable("response") }] };
        List<TrainerParameter> inputs = [new() { Key = "item", Label = "Item", Kind = TrainerParameterKind.Identifier, DefaultValue = "name\"; throw new Exception(); //" }];
        var control = ActionComposerGenerator.GenerateControl("Spawn", action, inputs);
        var globals = new FakeGlobals(ScriptInputValidation.Resolve(inputs));
        await Execute(control.Script, globals);
        Assert.Equal(inputs[0].DefaultValue, Assert.Single(globals.AdapterCalls).Arguments!["item"]);
        Assert.Contains("done", globals.Logs); Assert.Null(control.UpdateCompatibility);
    }

    [Fact]
    public async Task TypedAdapterResultsCanFeedFieldWritesAndConditions()
    {
        var field = Field();
        var action = new VisualActionDefinition { Fields = [field], OnSteps =
        [new() { Kind = ActionStepKind.AdapterCommand, AdapterId = Guid.NewGuid(), CommandId = "inspect", ResultName = "count", AdapterResultKey = "count", ValueType = ActionValueType.Number, ValueKind = ValueKind.Int32 },
            new() { Kind = ActionStepKind.If, Value = Variable("count"), AlternateValue = ActionOperand.Literal("40"), Comparison = ActionComparison.Greater, Steps = [new() { Kind = ActionStepKind.Set, FieldId = field.Id, Value = Variable("count") }] }] };
        var globals = new FakeGlobals(); globals.Values[16] = 10;
        await Execute(ActionComposerGenerator.GenerateControl("Adapter result", action).Script, globals);
        Assert.Equal(42, Assert.Single(globals.Writes));
    }

    [Fact]
    public void KnownOutOfBoundsConstantsAreRejectedBeforeAnyActionCanRun()
    {
        var field = Field(); field.Maximum = "20";
        Assert.Throws<ArgumentOutOfRangeException>(() => ActionComposerGenerator.GenerateControl("Bad constant", new() { Fields = [field], OnSteps = [Set(field, "12"), Set(field, "999")] }));
    }

    [Fact]
    public void EveryStarterGeneratesCompilingSourceWithoutTargetAccess()
    {
        foreach (var template in ActionComposerTemplates.Names)
        {
            var action = ActionComposerTemplates.Create(template, [Field()]);
            var control = ActionComposerGenerator.GenerateControl(template, action);
            AssertCompiles(control.Script);
            if (control.Kind == ControlKind.ScriptToggle) AssertCompiles(control.DisableScript);
        }
    }

    [Fact]
    public void BoundedManagedRepeatsCompileAndReadonlyFieldsCannotBeWritten()
    {
        var field = Field(); field.Managed = new() { Module = "game.dll", TypeName = "Game.State", StaticField = "Money", StaticFieldType = "System.Int32", ValueKind = ValueKind.Int32 };
        var action = new VisualActionDefinition { Fields = [field], OnSteps = [new() { Kind = ActionStepKind.Repeat, Value = ActionOperand.Literal("5"), Steps = [Set(field, "10")] }] };
        AssertCompiles(ActionComposerGenerator.GenerateControl("Repeat", action).Script);
        field.Managed.IsReadOnly = true; action.OnSteps = [Set(field, "10")];
        Assert.Throws<ArgumentException>(() => ActionComposerGenerator.GenerateControl("Read only", action));
    }

    private static TrainerHelperField Field() => new() { Name = "Money", Recipe = new() { Kind = AddressKind.ModuleOffset, Module = "game.dll", Offset = 16 } };
    private static ActionStep Set(TrainerHelperField field, string value) => new() { Kind = ActionStepKind.Set, FieldId = field.Id, Value = ActionOperand.Literal(value) };
    private static ActionOperand Parameter(string name) => new() { Kind = ActionOperandKind.Parameter, Value = name };
    private static ActionOperand Variable(string name) => new() { Kind = ActionOperandKind.Variable, Value = name };
    private static ScriptOptions Options => ScriptOptions.Default.AddReferences(typeof(ITrainerScriptApi).Assembly, typeof(FakeGlobals).Assembly, typeof(JsonSerializer).Assembly)
        .AddImports("System", "System.Threading", "System.Threading.Tasks", "TrainerStudio.Core");
    private static void AssertCompiles(string code)
    {
        var diagnostics = CSharpScript.Create(code, Options, typeof(FakeGlobals)).Compile().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(diagnostics.Count == 0, string.Join("\n", diagnostics));
    }
    private static async Task Execute(string code, FakeGlobals globals) { AssertCompiles(code); await CSharpScript.RunAsync(code, Options, globals, typeof(FakeGlobals)); }

    public sealed class FakeGlobals(IReadOnlyDictionary<string, string>? inputs = null, CancellationToken cancellation = default) : ITrainerScriptApi
    {
        public ITrainerScriptApi Api => this;
        public ScriptInputs Inputs { get; } = new(inputs);
        public CancellationToken Cancellation => cancellation;
        public Dictionary<ulong, object> Values { get; } = [];
        public List<object> Writes { get; } = [];
        public List<string> Logs { get; } = [];
        public List<string> Observations { get; } = [];
        public List<int> Delays { get; } = [];
        public List<AdapterCallRequest> AdapterCalls { get; } = [];
        public Action? OnDelay { get; init; }
        public ulong Resolve(AddressRecipe recipe) => (ulong)recipe.Offset;
        public T Read<T>(ulong address) where T : struct => (T)Values[address];
        public void Write<T>(ulong address, T value) where T : struct { Values[address] = value; Writes.Add(value); }
        public void Log(object? value) => Logs.Add(value?.ToString() ?? "");
        public void ReportState(string key, string label, string value, string? subject = null) => Observations.Add(key + "=" + value);
        public Task Delay(int milliseconds) { Delays.Add(milliseconds); OnDelay?.Invoke(); return Task.CompletedTask; }
        public AdapterCallResult CallGameAction(AdapterCallRequest request) { AdapterCalls.Add(request); return new(true, "done", new Dictionary<string, string> { ["count"] = "42" }); }
    }
}
