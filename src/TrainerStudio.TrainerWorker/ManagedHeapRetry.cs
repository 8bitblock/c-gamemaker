namespace TrainerStudio.TrainerWorker;

internal sealed class ManagedHeapBusyException : InvalidOperationException
{
    // The x86 resolver transports exceptions as messages.
    internal const string Diagnostic = "The CLR heap is in a collection or unavailable; retry when the game is idle.";
    internal ManagedHeapBusyException() : base(Diagnostic) { }
}

internal static class ManagedHeapRetry
{
    // A null result means address resolution met a busy heap before any write. The
    // caller has already resumed the process and released its transaction at that point.
    internal static T Run<T>(Func<T?> tryStoppedOperation, Action check, CancellationToken cancellation) where T : class
    {
        for (int attempt = 0; ; attempt++)
        {
            cancellation.ThrowIfCancellationRequested();
            check();
            if (tryStoppedOperation() is { } result) return result;
            if (attempt == 5) throw new ManagedHeapBusyException();
            check();
            cancellation.WaitHandle.WaitOne(25 << attempt);
        }
    }
}
