using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace BloonsTD6.Builder;

internal static partial class ControlFactory
{
    internal const string AdapterInspectionName = "Inspect match via adapter (separate reads)";

    private static GameProfile CreateAdapterProfile(TrainerSpecification specification, string fingerprint)
    {
        var adapter = Copy(specification.Adapter!);
        AdapterValidation.Validate(adapter);
        if (!string.Equals(adapter.ExpectedTargetSha256, fingerprint, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The adapter must already be bound to this exact executable/runtime fingerprint.");
        var inspect = adapter.Commands.SingleOrDefault(command => command.Id == "inspect")
            ?? throw new ArgumentException("The game adapter must declare its inspect command.");
        if (inspect.Mutates || inspect.Arguments.Count != 0)
            throw new ArgumentException("The adapter inspect command must declare no arguments and must not mutate the game.");
        var inspectedValues = new[] { "cash", "lives", "shield" }.Select(key => NumericResult(inspect, key)).ToArray();
        string executable = Path.GetFullPath(specification.ExecutablePath);
        var profile = new GameProfile
        {
            Id = Identity("profile/" + executable.ToUpperInvariant() + "/" + specification.Name), DisplayName = specification.Name,
            ExecutablePath = executable, LaunchExecutablePath = executable, WorkingDirectory = Path.GetDirectoryName(executable)!,
            ExpectedSha256 = fingerprint, Adapters = [adapter]
        };
        var inspection = new List<ActionStep>();
        foreach (var result in inspectedValues)
        {
            string variable = "read_" + result.Key;
            inspection.Add(Call(adapter, inspect, result, variable));
            inspection.Add(AdapterReport(adapter, result, variable, "Adapter inspection: separate read"));
        }
        profile.Controls.Add(Generate(profile.Id, "adapter-inspect", AdapterInspectionName, [], inspection));
        if (!specification.InspectOnly)
        {
            if (adapter.Commands.SingleOrDefault(command => command.Id == "add-cash") is { } add)
            {
                var argument = NumericArgument(add, "amount"); var result = NumericResult(add, "cash");
                var amount = AdapterInput(argument, "Cash to add");
                profile.Controls.Add(Generate(profile.Id, "adapter-add-cash", "Add match cash", [],
                    [Call(adapter, add, result, "afterCash", "amount"), AdapterReport(adapter, result, "afterCash", "Adapter command: add-cash")], [amount]));
                var limit = new TrainerParameter
                {
                    Key = "limit", Label = "Add only when cash is below", Kind = TrainerParameterKind.Number,
                    ValueKind = ValueKind.Float64, Minimum = "0", Maximum = "1000000", DefaultValue = "1000"
                };
                profile.Controls.Add(Generate(profile.Id, "adapter-conditional-cash", "Add cash if below limit", [],
                [
                    Call(adapter, inspect, inspectedValues[0], "beforeCash"),
                    new()
                    {
                        Kind = ActionStepKind.If, Value = Variable("beforeCash"), AlternateValue = Parameter("limit"),
                        ValueKind = ValueKind.Float64, Comparison = ActionComparison.Less,
                        Steps = [Call(adapter, add, result, "afterCash", "amount"), AdapterReport(adapter, result, "afterCash", "Adapter command: add-cash")],
                        ElseSteps =
                        [
                            new() { Kind = ActionStepKind.Log, Value = ActionOperand.Literal("Cash already meets the chosen limit; no cash was added.") },
                            AdapterReport(adapter, inspectedValues[0], "beforeCash", "Adapter inspection: no addition")
                        ]
                    }
                ], [amount, limit]));
            }
            AddSetter("set-lives", "lives", "Set match lives", "Match lives");
            AddSetter("set-cash", "cash", "Set match cash", "Match cash");
        }
        ProfileStore.Validate(new() { SchemaVersion = 2, Profiles = [profile] });
        return profile;

        void AddSetter(string commandId, string key, string name, string label)
        {
            if (adapter.Commands.SingleOrDefault(command => command.Id == commandId) is not { } command) return;
            var argument = NumericArgument(command, key); var result = NumericResult(command, key);
            profile.Controls.Add(Generate(profile.Id, "adapter-" + commandId, name, [],
                [Call(adapter, command, result, "afterValue", key), AdapterReport(adapter, result, "afterValue", "Adapter command: " + commandId)],
                [AdapterInput(argument, label)]));
        }
    }

    private static AdapterArgumentDefinition NumericResult(AdapterCommandDefinition command, string key)
    {
        var result = command.Results.SingleOrDefault(result => result.Key == key);
        if (result is not { Kind: AdapterArgumentKind.Number, NumericType: ValueKind.Float64 })
            throw new ArgumentException($"Adapter command '{command.Id}' must declare the Float64 result '{key}'.");
        return result;
    }

    private static AdapterArgumentDefinition NumericArgument(AdapterCommandDefinition command, string key)
    {
        if (!command.Mutates || command.Arguments.Count != 1 || command.Arguments[0] is not { Kind: AdapterArgumentKind.Number, NumericType: ValueKind.Float64 } argument || argument.Key != key)
            throw new ArgumentException($"Adapter command '{command.Id}' must declare one Float64 '{key}' argument and mark its mutation.");
        if (argument.Minimum.Length == 0 || argument.Maximum.Length == 0)
            throw new ArgumentException($"Adapter command '{command.Id}' needs explicit numeric argument bounds.");
        return argument;
    }

    private static TrainerParameter AdapterInput(AdapterArgumentDefinition argument, string label)
    {
        var input = new TrainerParameter
        {
            Key = argument.Key, Label = label, Kind = TrainerParameterKind.Number, ValueKind = argument.NumericType!.Value,
            Minimum = argument.Minimum, Maximum = argument.Maximum
        };
        foreach (string candidate in new[] { argument.DefaultValue, "100", "1", input.Minimum, input.Maximum, "0" }.Where(value => value.Length != 0))
        {
            try { input.DefaultValue = ScriptInputValidation.Normalize(input, candidate); return input; }
            catch (Exception error) when (error is ArgumentException or FormatException or OverflowException) { }
        }
        throw new ArgumentException("No valid input default exists inside the bounds of " + argument.Key + ".");
    }

    private static ActionStep Call(AdapterDefinition adapter, AdapterCommandDefinition command, AdapterArgumentDefinition result, string variable, string? input = null) => new()
    {
        Kind = ActionStepKind.AdapterCommand, AdapterId = adapter.Id, CommandId = command.Id, AdapterResultKey = result.Key,
        ResultName = variable, ValueType = ActionValueType.Number, ValueKind = result.NumericType!.Value,
        Arguments = input is null ? [] : new(StringComparer.Ordinal) { [input] = Parameter(input) }
    };

    private static ActionStep AdapterReport(AdapterDefinition adapter, AdapterArgumentDefinition result, string variable, string subject) => new()
    {
        Kind = ActionStepKind.ReportState, Key = "adapter." + adapter.Id.ToString("N") + "." + result.Key,
        Label = result.Label, Subject = subject, Value = Variable(variable)
    };
}
