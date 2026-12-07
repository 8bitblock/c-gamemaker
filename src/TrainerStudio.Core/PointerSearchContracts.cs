namespace TrainerStudio.Core;

// Pointer searches are bounded, read-only candidate discovery. A candidate that
// resolves now is not proof that it identifies the intended value after a restart.
public sealed record PointerSearchRequest(ulong TargetAddress, Guid SessionId,
    int MaximumDepth = 3, int MaximumOffset = 2048, long MaximumBytes = 128L * 1024 * 1024,
    int MaximumResults = 100, int TimeoutSeconds = 20, ulong StartAddress = 0, ulong EndAddress = 0);
public sealed record PointerRescanRequest(ulong TargetAddress, Guid SessionId,
    IReadOnlyList<AddressRecipe> Recipes, int TimeoutSeconds = 10);
public sealed record PointerSearchStarted(Guid SearchId, Guid SessionId);
public sealed record PointerSearchResultsRequest(Guid? SearchId = null, int Offset = 0, int Count = 100);
public sealed record PointerSearchCancelRequest(Guid? SearchId = null, Guid? SessionId = null);
public sealed record PointerPathCandidate(AddressRecipe Recipe, ulong ResolvedAddress, int Dereferences, string Description);
public sealed record PointerSearchSnapshot(Guid? SearchId, Guid? SessionId, ulong TargetAddress,
    string State, bool Running, long BytesScanned, int IndexedPointers, int Total, bool Truncated,
    long UnreadableBytes, IReadOnlyList<PointerPathCandidate> Candidates, string? Error = null);
