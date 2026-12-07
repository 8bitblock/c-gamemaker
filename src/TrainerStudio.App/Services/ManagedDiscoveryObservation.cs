using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>Compares explicit read results without reading or changing the target process.</summary>
public sealed class ManagedDiscoveryObservation
{
    private const string Meaning = "These are observed values, not confirmation of what the field controls. " +
        "The same path may refer to a different runtime object after changing character, level, or game state.";
    private const string Instructions = "Read a candidate, change something in the game, then read it again to compare. ";
    private Guid candidateId;
    private Guid sessionId;
    private string? recipeSnapshot;
    private string? previousValue;

    public string Display { get; private set; } = "Not read";
    public string Detail { get; private set; } = Instructions + Meaning;

    public void Record(ManagedFieldCandidate candidate, ManagedFieldValue value)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(candidate);
            ArgumentNullException.ThrowIfNull(value);
            ManagedFieldValidation.Validate(candidate.Recipe);
            var recipe = candidate.Recipe;
            string expectedField = ManagedCollectionValidation.PathName(recipe);
            if (value.SessionId == Guid.Empty || value.ValueKind != recipe.ValueKind || value.IsBoolean != recipe.IsBoolean ||
                candidate.ValueKind != recipe.ValueKind || candidate.IsBoolean != recipe.IsBoolean ||
                !string.Equals(value.Field, expectedField, StringComparison.Ordinal))
                throw new InvalidOperationException("The read result does not match this field, value type, or an active attachment.");

            string normalized = ManagedFieldValidation.NormalizeValue(recipe, value.Value);
            // Recipes are mutable; retaining their reference would let edits reuse an unrelated baseline.
            string snapshot = JsonSerializer.Serialize(recipe);
            bool comparable = previousValue is not null && candidateId == candidate.Id && sessionId == value.SessionId &&
                string.Equals(recipeSnapshot, snapshot, StringComparison.Ordinal);
            if (!comparable)
            {
                Display = normalized + " (first read)";
                Detail = "First successful read for this field and attachment. " + Instructions + Meaning;
            }
            else
            {
                Display = ManagedFieldValidation.Compare(recipe, previousValue!, normalized) == 0
                    ? normalized + " (unchanged)"
                    : previousValue + " → " + normalized;
                Detail = "Compared with the previous successful read for this field and attachment. " + Meaning;
            }
            candidateId = candidate.Id;
            sessionId = value.SessionId;
            recipeSnapshot = snapshot;
            previousValue = normalized;
        }
        catch
        {
            Clear();
            throw;
        }
    }

    public void Clear()
    {
        candidateId = Guid.Empty;
        sessionId = Guid.Empty;
        recipeSnapshot = null;
        previousValue = null;
        Display = "Not read";
        Detail = Instructions + Meaning;
    }
}
