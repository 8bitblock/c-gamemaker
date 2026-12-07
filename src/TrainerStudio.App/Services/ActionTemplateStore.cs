using System.IO;
using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record ActionTemplate
{
    public int SchemaVersion { get; set; } = 1;
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Action template";
    public VisualActionDefinition Definition { get; set; } = new();
    public List<TrainerParameter> Parameters { get; set; } = [];
    public int TimeoutSeconds { get; set; } = 30;
}

public sealed class ActionTemplateStore(string directory)
{
    public IReadOnlyList<ActionTemplate> Load()
    {
        if (!Directory.Exists(directory)) return [];
        var templates = new List<ActionTemplate>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.json").Take(256))
        {
            if (new FileInfo(file).Length > 4_000_000) continue;
            try { var template = JsonSerializer.Deserialize<ActionTemplate>(File.ReadAllText(file), JsonDefaults.Options)!; Validate(template); templates.Add(template); }
            catch (Exception ex) when (ex is JsonException or ArgumentException or IOException) { /* Preserve unsupported templates; they are never executed or replaced. */ }
        }
        return templates.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
    public ActionTemplate Save(TrainerControl control)
    {
        if (control.ActionDefinition is null) throw new ArgumentException("Create visual steps before saving a template.");
        var template = Copy(new ActionTemplate { Name = control.Name, Definition = control.ActionDefinition, Parameters = control.Parameters, TimeoutSeconds = control.TimeoutSeconds });
        Validate(template); Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, template.Id.ToString("N") + ".json"), temporary = path + ".tmp";
        try { File.WriteAllText(temporary, JsonSerializer.Serialize(template, JsonDefaults.Options)); File.Move(temporary, path); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return template;
    }
    public static VisualActionDefinition Bind(ActionTemplate template, IReadOnlyDictionary<Guid, TrainerHelperField> bindings,
        IReadOnlyDictionary<Guid, Guid>? adapters = null)
    {
        Validate(template); var definition = Copy(template.Definition);
        var mapped = new List<TrainerHelperField>();
        foreach (var field in definition.Fields)
        {
            if (!bindings.TryGetValue(field.Id, out var chosen) || chosen.ValueKind != field.ValueKind ||
                (chosen.Managed?.IsBoolean == true) != (field.Managed?.IsBoolean == true))
                throw new ArgumentException($"Bind '{field.Name}' to a current helper value with the same type.");
            mapped.Add(Copy(chosen));
        }
        foreach (var step in ActionComposerGenerator.Flatten(definition.OnSteps).Concat(ActionComposerGenerator.Flatten(definition.OffSteps)))
        {
            step.Id = Guid.NewGuid();
            if (step.FieldId != Guid.Empty) step.FieldId = bindings[step.FieldId].Id;
            if (step.Kind == ActionStepKind.AdapterCommand)
            {
                if (adapters is null || !adapters.TryGetValue(step.AdapterId, out var chosen)) throw new ArgumentException("Bind every game adapter command to an adapter in this project.");
                step.AdapterId = chosen;
            }
        }
        definition.Fields = mapped.DistinctBy(f => f.Id).ToList();
        definition.CustomCode = false; definition.GeneratedScriptSha256 = ""; definition.GeneratedDisableScriptSha256 = "";
        return definition;
    }
    private static void Validate(ActionTemplate template)
    {
        if (template is null || template.SchemaVersion != 1 || template.Id == Guid.Empty || string.IsNullOrWhiteSpace(template.Name) || template.Name.Length > 200 || template.Definition is null || template.TimeoutSeconds is < 1 or > 3600)
            throw new ArgumentException("The action template is invalid or uses an unsupported version.");
        VisualActionValidation.Validate(template.Definition); ScriptInputValidation.ValidateDefinitions(template.Parameters);
    }
    private static T Copy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, JsonDefaults.Options), JsonDefaults.Options)!;
}
