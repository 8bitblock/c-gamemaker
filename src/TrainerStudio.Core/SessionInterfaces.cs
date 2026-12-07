namespace TrainerStudio.Core;

public interface IMemorySession
{
    MemoryStatus? MemoryState { get; }
    Task AttachMemoryAsync(ProcessEntry target);
    Task<MemoryValue> ReadMemoryAsync(MemoryReadRequest request);
    Task<OperationResult> WriteMemoryAsync(MemoryWriteRequest request);
    Task<ResolvedAddress> ResolveAsync(AddressRecipe recipe);
    Task<ManagedFieldValue> ReadManagedAsync(ManagedFieldRequest request) =>
        Task.FromException<ManagedFieldValue>(new NotSupportedException("This session does not support named managed-field inspection."));
}

public interface IDebugSession
{
    DebugState DebugState { get; }
    Task AttachDebuggerAsync(ProcessEntry target, GameProfile profile);
    Task ContinueAsync();
    Task PauseAsync();
    Task DetachDebuggerAsync();
}
