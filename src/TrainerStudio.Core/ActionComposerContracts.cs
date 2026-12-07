namespace TrainerStudio.Core;

public enum ActionStepKind { Read, Set, Add, Toggle, If, Delay, Repeat, Log, ReportState, AdapterCommand }
public enum ActionOperandKind { Literal, Parameter, Variable }
public enum ActionComparison { Equal, NotEqual, Less, LessOrEqual, Greater, GreaterOrEqual }
public enum ActionValueType { Number, Boolean, Text }

/// <summary>Authoring data; execution uses the explicitly generated script snapshot.</summary>
public sealed record VisualActionDefinition
{
    public int SchemaVersion { get; set; } = 1;
    public bool IsToggle { get; set; }
    public bool CustomCode { get; set; }
    public string GeneratedScriptSha256 { get; set; } = "";
    public string GeneratedDisableScriptSha256 { get; set; } = "";
    public List<TrainerHelperField> Fields { get; set; } = [];
    public List<ActionStep> OnSteps { get; set; } = [];
    public List<ActionStep> OffSteps { get; set; } = [];
}

public sealed record ActionOperand
{
    public ActionOperandKind Kind { get; set; }
    public string Value { get; set; } = "";
    public static ActionOperand Literal(string value) => new() { Value = value };
}

public sealed record ActionStep
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public ActionStepKind Kind { get; set; } = ActionStepKind.Set;
    public Guid FieldId { get; set; }
    public ActionOperand Value { get; set; } = ActionOperand.Literal("0");
    public ActionOperand AlternateValue { get; set; } = ActionOperand.Literal("1");
    public string ResultName { get; set; } = "";
    public ActionValueType ValueType { get; set; }
    public ValueKind ValueKind { get; set; } = ValueKind.Int32;
    public ActionComparison Comparison { get; set; }
    public List<ActionStep> Steps { get; set; } = [];
    public List<ActionStep> ElseSteps { get; set; } = [];
    public string Key { get; set; } = "value";
    public string Label { get; set; } = "Value";
    public string Subject { get; set; } = "";
    public Guid AdapterId { get; set; }
    public string CommandId { get; set; } = "";
    public Dictionary<string, ActionOperand> Arguments { get; set; } = [];
    public string AdapterResultKey { get; set; } = "";
}

public static class VisualActionValidation
{
    public const int MaximumSteps = 256;
    public const int MaximumDepth = 8;
    public const int MaximumRepeat = 1000;

    public static void Validate(VisualActionDefinition? definition)
    {
        if (definition is null) return;
        if (definition.SchemaVersion != 1 || definition.Fields is null || definition.Fields.Count > 32 ||
            definition.OnSteps is null || definition.OffSteps is null || !Hash(definition.GeneratedScriptSha256) || !Hash(definition.GeneratedDisableScriptSha256))
            throw new ArgumentException("The visual action definition is malformed or uses an unsupported version.");
        var fields = new HashSet<Guid>();
        foreach (var field in definition.Fields)
        {
            TrainerCompatibility.ValidateField(field);
            if (!fields.Add(field.Id)) throw new ArgumentException("Visual action fields need distinct identities.");
        }
        int count = 0;
        var steps = new HashSet<Guid>();
        Visit(definition.OnSteps, 1); Visit(definition.OffSteps, 1);
        void Visit(List<ActionStep> items, int depth)
        {
            if (depth > MaximumDepth && items.Count != 0) throw new ArgumentException("Visual actions support up to eight nested levels.");
            foreach (var step in items)
            {
                if (++count > MaximumSteps) throw new ArgumentException("Visual actions support up to 256 steps across both actions.");
                if (step is null || step.Id == Guid.Empty || !steps.Add(step.Id) || !Enum.IsDefined(step.Kind) || !Enum.IsDefined(step.ValueType) ||
                    !Enum.IsDefined(step.ValueKind) || !Enum.IsDefined(step.Comparison) || step.Steps is null || step.ElseSteps is null ||
                    step.Arguments is null || step.Arguments.Count > 32 || !Text(step.ResultName, 64) || !Text(step.Key, 128) ||
                    !Text(step.Label, 160) || !Text(step.Subject, 200) || !Text(step.CommandId, 128) || !Text(step.AdapterResultKey, 128))
                    throw new ArgumentException("A visual action step is malformed.");
                Operand(step.Value); Operand(step.AlternateValue);
                foreach (var pair in step.Arguments) { if (!Text(pair.Key, 128)) throw new ArgumentException("An action argument name is invalid."); Operand(pair.Value); }
                if (step.Kind is ActionStepKind.Read or ActionStepKind.Set or ActionStepKind.Add or ActionStepKind.Toggle && !fields.Contains(step.FieldId))
                    throw new ArgumentException("Choose a saved helper value for each field action.");
                if (step.Kind is not (ActionStepKind.If or ActionStepKind.Repeat) && step.Steps.Count != 0 || step.Kind != ActionStepKind.If && step.ElseSteps.Count != 0)
                    throw new ArgumentException("Only If and Repeat steps can contain child steps; only If supports Else.");
                Visit(step.Steps, depth + 1); Visit(step.ElseSteps, depth + 1);
            }
        }
    }
    private static bool Hash(string? value) => value is not null && (value.Length == 0 || value.Length == 64 && value.All(Uri.IsHexDigit));
    private static bool Text(string? value, int maximum) => value is not null && value.Length <= maximum && !value.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'));
    private static void Operand(ActionOperand? value)
    {
        if (value is null || !Enum.IsDefined(value.Kind) || !Text(value.Value, 4096)) throw new ArgumentException("A step value is invalid or too long.");
    }
}
