using System.Runtime.CompilerServices;
using TrainerStudio.Core;
using TrainerStudio.Memory;

namespace TrainerStudio.TrainerWorker;

/// <summary>
/// Serves game.Unreal requests from the attached process's memory. The executable identity is verified once per
/// attachment, discovery is cached per attachment, and every request re-validates the objects it touches.
/// </summary>
internal static class UnrealService
{
    private sealed class State
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal NativeTargetInfo? Target;
        internal (string Module, string Sha256)? Verified;
        internal SessionMemory? Memory;
        internal UnrealReflection? Reflection;
        internal string? LastFailure;
        internal DateTime RetryAfter;
    }

    /// <summary>Reads through the attachment; failed reads return false instead of throwing.</summary>
    private sealed class SessionMemory(MemorySession session) : IUnrealMemory
    {
        public bool TryRead(ulong address, Span<byte> destination)
        {
            if (!session.TryRead(address, destination.Length, out byte[] data)) return false;
            data.CopyTo(destination);
            return true;
        }
    }

    private static readonly ConditionalWeakTable<MemorySession, State> States = new();

    internal static async Task<UnrealResult> ExecuteAsync(MemorySession session, UnrealRequest request,
        Func<bool> stillAuthorized, CancellationToken cancellation)
    {
        UnrealValidation.Validate(request);
        bool mutates = UnrealValidation.IsMutation(request.Operation);
        void Check()
        {
            cancellation.ThrowIfCancellationRequested();
            if (!stillAuthorized() || !session.IsAlive)
                throw new InvalidOperationException("This Unreal operation belongs to an expired attachment or script run.");
            if (session.PointerSize != 8) throw new NotSupportedException("Unreal helpers require an x64 game.");
            if (mutates && (!session.CanWrite || session.WritesPaused))
                throw new InvalidOperationException("Unreal property writes are unavailable while writes are paused or the target is read-only.");
        }
        Check();
        var state = States.GetValue(session, _ => new());
        await state.Gate.WaitAsync(cancellation);
        try
        {
            // Hashing a large shipping executable is slow; verify once per attachment and requested build.
            var identity = (request.ExpectedModule.ToUpperInvariant(), request.ExpectedSha256.ToUpperInvariant());
            if (state.Target is null || state.Verified != identity)
            {
                state.Target = null;
                state.Target = await NativeTargetService.ExecuteAsync(session, new(request.ExpectedModule, request.ExpectedSha256), stillAuthorized, cancellation);
                state.Verified = identity;
            }
            state.Memory ??= new SessionMemory(session);
            var cache = new UnrealPageCache(state.Memory);
            if (state.Reflection is null)
            {
                // The engine publishes its tables during startup; retry soon rather than caching an early failure.
                if (DateTime.UtcNow < state.RetryAfter) throw new InvalidOperationException(state.LastFailure);
                try { state.Reflection = (await Task.Run(() => UnrealReflection.Discover(cache, state.Target.BaseAddress, cancellation), cancellation)).WithMemory(state.Memory); }
                catch (InvalidDataException error)
                {
                    state.LastFailure = "Unreal reflection is not available yet: " + error.Message;
                    state.RetryAfter = DateTime.UtcNow.AddSeconds(2);
                    // Scripts see GetBaseException().Message, so keep the explanation on the outermost exception.
                    throw new InvalidOperationException(state.LastFailure);
                }
            }
            Check();
            var reflection = state.Reflection.WithMemory(cache);
            return await Task.Run(() => UnrealRequestHandler.Execute(reflection, request, session.Id, state.Target.BaseAddress, (address, bytes) =>
            {
                Check();
                session.Write(address, bytes, session.Id);
                cache.Clear();
            }, cancellation), cancellation);
        }
        finally { state.Gate.Release(); }
    }
}
