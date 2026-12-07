using System.Diagnostics;
using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record PreparedTrainerHelper(TrainerHelperDefinition Definition, IReadOnlyList<string> Details);

/// <summary>Read-only preparation; never substitutes an unverified signature or changes the user's controls.</summary>
public static class AutomaticHelperPreparation
{
    public static async Task<PreparedTrainerHelper> PrepareAsync(TrainerHelperDefinition definition, Guid? sessionId,
        bool acceptedBuild, Func<CreateSignatureRequest, Task<CreatedSignature>> capture,
        Action<string>? progress = null, TimeSpan? budget = null)
    {
        var prepared = JsonSerializer.Deserialize<TrainerHelperDefinition>(JsonSerializer.Serialize(definition, JsonDefaults.Options), JsonDefaults.Options)!;
        var details = new List<string>();
        var elapsed = Stopwatch.StartNew();
        foreach (var field in prepared.Fields)
        {
            if (field.Managed is not null)
            {
                details.Add($"{field.Name}: managed fields are resolved by their names and types inside each operation; no address signature is needed.");
                continue;
            }
            bool pattern = field.Recipe.Kind is AddressKind.Pattern or AddressKind.PatternPointerChain;
            if (sessionId is null || sessionId == Guid.Empty)
            {
                details.Add($"{field.Name}: {(pattern ? "saved signature; checked when activated" : "fixed layout; attach the accepted game build and create again to look for a signature")}.");
                continue;
            }
            if (!acceptedBuild && !pattern)
            {
                details.Add($"{field.Name}: kept its fixed layout. Verify and accept this game build before capturing a new signature.");
                continue;
            }
            if (elapsed.Elapsed >= (budget ?? TimeSpan.FromSeconds(20)))
            {
                details.Add($"{field.Name}: preparation time limit reached; its existing recipe was kept.");
                continue;
            }
            progress?.Invoke($"Finding a reusable signature for {field.Name}…");
            var result = await capture(new(field.Recipe, field.ValueKind, sessionId.Value));
            if (result.SessionId != sessionId) throw new InvalidOperationException("The game attachment changed during helper preparation. Create the helper again.");
            if (result.Recipe is { } recipe) field.Recipe = recipe;
            details.Add(field.Name + ": " + result.Message);
        }
        TrainerHelperGenerator.Validate(prepared);
        return new(prepared, details);
    }
}
