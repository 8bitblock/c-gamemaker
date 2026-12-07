namespace TrainerStudio.Core;

/// <summary>Requests bounded, read-only signature discovery for one known value.</summary>
public sealed record CreateSignatureRequest(AddressRecipe Recipe, ValueKind ValueKind, Guid SessionId, ulong? ExpectedAddress = null);

/// <summary>A verified candidate, or a reason the existing recipe must be retained.</summary>
public sealed record CreatedSignature(AddressRecipe? Recipe, string Message, Guid SessionId, string? Value = null);
