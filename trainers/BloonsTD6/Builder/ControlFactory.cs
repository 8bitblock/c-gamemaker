using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace BloonsTD6.Builder;

internal sealed record TrainerSpecification
{
    public string ExecutablePath { get; init; } = "";
    public string Name { get; init; } = "";
    public bool InspectOnly { get; init; }
    public List<TrainerHelperField> Fields { get; init; } = [];
    public AdapterDefinition? Adapter { get; init; }
}

internal static partial class ControlFactory
{
    internal const string InspectionName = "Inspect current values (read-only)";
    internal static GameProfile Create(TrainerSpecification specification, string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(specification.Name) || specification.Name.Length > 100 || specification.Name.Any(char.IsControl) ||
            !Path.IsPathFullyQualified(specification.ExecutablePath) || !File.Exists(specification.ExecutablePath) || specification.Fields is null)
            throw new ArgumentException("Supply a name, an existing absolute executable path, and a verified field or adapter specification.");
        if (specification.Adapter is not null)
        {
            if (specification.Fields.Count != 0) throw new ArgumentException("Choose either raw-memory Fields or one Adapter; do not mix them in this builder specification.");
            return CreateAdapterProfile(specification, fingerprint);
        }
        if (specification.Fields.Count is < 1 or > 32) throw new ArgumentException("Supply 1–32 verified raw-memory fields or one game adapter.");
        if (specification.Fields.Select(field => field?.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != specification.Fields.Count ||
            specification.Fields.Select(field => field?.Id).Distinct().Count() != specification.Fields.Count)
            throw new ArgumentException("Verified fields need distinct names and identities.");
        foreach (var field in specification.Fields)
        {
            TrainerCompatibility.ValidateField(field);
            if (field.Managed is not null || field.Recipe.SessionId is not null || field.Recipe.Address != 0 ||
                field.Recipe.Module.IndexOfAny(['/', '\\', ':']) >= 0 || field.Recipe.Module is "." or "..")
                throw new ArgumentException("Use verified raw-memory recipes with a module basename and no session-only address or identity.");
        }
        string executable = Path.GetFullPath(specification.ExecutablePath);
        var profile = new GameProfile
        {
            Id = Identity("profile/" + executable.ToUpperInvariant() + "/" + specification.Name), DisplayName = specification.Name,
            ExecutablePath = executable, LaunchExecutablePath = executable, WorkingDirectory = Path.GetDirectoryName(executable)!, ExpectedSha256 = fingerprint,
            Helpers = [new() { ClassName = "BloonsMatchValues", Fields = Copy(specification.Fields) }]
        };
        var fields = profile.Helpers[0].Fields;
        profile.Controls.Add(Generate(profile.Id, "inspect", InspectionName, fields, fields.SelectMany((field, i) => new[]
        {
            new ActionStep { Kind = ActionStepKind.Read, FieldId = field.Id, ResultName = "value" + i },
            Report(field, "value" + i)
        }).ToList()));
        if (!specification.InspectOnly && fields.SingleOrDefault(field => field.Name.Equals("Cash", StringComparison.OrdinalIgnoreCase)) is { } cash)
        {
            var amount = NumericInput(cash, "amount", "Cash to add", amount: true);
            profile.Controls.Add(Generate(profile.Id, "add-cash", "Add match cash", [cash],
                [new() { Kind = ActionStepKind.Add, FieldId = cash.Id, Value = Parameter("amount"), ResultName = "afterCash" }, Report(cash, "afterCash")], [amount]));
            profile.Controls.Add(Generate(profile.Id, "conditional-cash", "Add cash if below limit", [cash],
            [
                new() { Kind = ActionStepKind.Read, FieldId = cash.Id, ResultName = "beforeCash" },
                new() { Kind = ActionStepKind.If, Value = Variable("beforeCash"), AlternateValue = Parameter("limit"), ValueKind = cash.ValueKind,
                    Comparison = ActionComparison.Less, Steps = [new() { Kind = ActionStepKind.Add, FieldId = cash.Id, Value = Parameter("amount") }],
                    ElseSteps = [new() { Kind = ActionStepKind.Log, Value = ActionOperand.Literal("Cash already meets the chosen limit; no cash was added.") }] },
                new() { Kind = ActionStepKind.Read, FieldId = cash.Id, ResultName = "afterCash" }, Report(cash, "afterCash")
            ], [amount, NumericInput(cash, "limit", "Add only when cash is below")]));
        }
        if (!specification.InspectOnly && fields.SingleOrDefault(field => field.Name.Equals("Lives", StringComparison.OrdinalIgnoreCase)) is { } lives)
            profile.Controls.Add(Generate(profile.Id, "set-lives", "Set match lives", [lives],
                [new() { Kind = ActionStepKind.Set, FieldId = lives.Id, Value = Parameter("lives"), ResultName = "afterLives" }, Report(lives, "afterLives")],
                [NumericInput(lives, "lives", "Match lives")]));
        ProfileStore.Validate(new() { SchemaVersion = 2, Profiles = [profile] });
        return profile;
    }
    private static TrainerControl Generate(Guid profileId, string key, string name, List<TrainerHelperField> fields, List<ActionStep> steps, List<TrainerParameter>? parameters = null) =>
        ActionComposerGenerator.GenerateControl(name, new() { Fields = fields, OnSteps = steps }, parameters, timeoutSeconds: 15,
            original: new TrainerControl { Id = Identity(profileId.ToString("N") + "/" + key) });
    private static TrainerParameter NumericInput(TrainerHelperField field, string key, string label, bool amount = false)
    {
        var input = new TrainerParameter { Key = key, Label = label, Kind = TrainerParameterKind.Number, ValueKind = field.ValueKind,
            Minimum = amount ? "0" : field.Minimum, Maximum = field.Maximum };
        foreach (string candidate in new[] { "100", "1", input.Minimum, input.Maximum, "0" }.Where(value => value.Length != 0))
        {
            try { input.DefaultValue = ScriptInputValidation.Normalize(input, candidate); return input; }
            catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException) { }
        }
        throw new ArgumentException("No valid input default exists inside the bounds of " + field.Name + ".");
    }
    private static ActionStep Report(TrainerHelperField field, string result) => new()
    {
        Kind = ActionStepKind.ReportState, Key = "verified." + field.Id.ToString("N"), Label = field.Name,
        Subject = "Verified current match field", Value = Variable(result)
    };
    private static ActionOperand Parameter(string name) => new() { Kind = ActionOperandKind.Parameter, Value = name };
    private static ActionOperand Variable(string name) => new() { Kind = ActionOperandKind.Variable, Value = name };
    internal static Guid Identity(string value) => new(SHA256.HashData(Encoding.UTF8.GetBytes("TrainerStudio.BloonsTD6.Builder/" + value)).AsSpan(0, 16));
    internal static T Copy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, JsonDefaults.Options), JsonDefaults.Options)!;
    internal static bool IsUnchangedInspection(TrainerControl control)
    {
        if (control.Name != InspectionName || control.Kind != ControlKind.Script || control.Parameters.Count != 0 || control.DisableScript.Length != 0 ||
            control.ActionDefinition is not { CustomCode: false, IsToggle: false } definition || definition.Fields.Count == 0 || definition.OffSteps.Count != 0 ||
            definition.OnSteps.Any(step => step.Kind is not (ActionStepKind.Read or ActionStepKind.ReportState) || step.Steps.Count != 0 || step.ElseSteps.Count != 0) ||
            !ActionComposerGenerator.MatchesGeneratedSource(control)) return false;
        var regenerated = ActionComposerGenerator.GenerateControl(control.Name, definition, control.Parameters, control.TimeoutSeconds, control);
        return regenerated.Script == control.Script;
    }
}
