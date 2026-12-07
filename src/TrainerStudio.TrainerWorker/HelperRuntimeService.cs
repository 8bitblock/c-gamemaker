using System.Diagnostics;
using TrainerStudio.Core;
using TrainerStudio.Memory;

namespace TrainerStudio.TrainerWorker;

internal static class HelperRuntimeService
{
    internal static PersistentRuntimeLeaseManager PersistentLeases { get; } = new();

    internal static async Task StageAsync(MemorySession session, HelperRuntimeRunAuthorization bindings,
        Func<bool> authorized, CancellationToken cancellation)
    {
        foreach (var catalog in await bindings.PrepareAsync(cancellation))
        {
            cancellation.ThrowIfCancellationRequested();
            if (!authorized() || !session.IsAlive) throw new InvalidOperationException("The game attachment ended while staging trainer bindings.");
            // Staging all subsets before the first attach lets Mono verify each shared module only once.
            if (catalog.Runtime == HelperRuntimeKind.UnityMono) await MonoRuntimeAttach.StageAsync(session, catalog, cancellation);
            // Terraria's provider reads its catalogs only when it starts, so record every control's now.
            else if (catalog.Runtime == HelperRuntimeKind.ClrFramework) ClrRuntimeAttach.Stage(session, catalog, bindings);
        }
    }

    internal static async Task PrepareAsync(MemorySession session, HelperRuntimeRunAuthorization bindings,
        Guid leaseId, Func<bool> authorized, CancellationToken cancellation)
    {
        void Check()
        {
            cancellation.ThrowIfCancellationRequested();
            if (!authorized() || leaseId == Guid.Empty || !session.IsAlive)
                throw new InvalidOperationException("The game attachment ended while rebinding the trainer.");
        }
        Check();
        // Resolve the complete declared dependency set before executing even the first action in a script.
        var catalogs = await bindings.PrepareAsync(cancellation);
        foreach (var catalog in catalogs)
        {
            Check();
            if (!bindings.RequiresRuntimeValidation(catalog.BindingId)) continue;
            if (catalog.Runtime == HelperRuntimeKind.ClrFramework)
            {
                // Terraria's refreshed members were resolved from the attached process's own on-disk
                // assemblies, whose hashes the catalog pins and the provider re-verifies before binding.
                // Validating again would load the game-side runtime at attach instead of on first use.
                bindings.MarkRuntimeValidated(catalog.BindingId);
                continue;
            }
            if (catalog.Runtime == HelperRuntimeKind.UnityIl2Cpp)
                await Il2CppRuntimeAttach.EnsureAsync(session, catalog, authorized, cancellation);
            else if (catalog.Runtime == HelperRuntimeKind.UnityMono)
                await MonoRuntimeAttach.EnsureAsync(session, catalog, authorized, cancellation);
            else throw new NotSupportedException("This game-specific runtime needs a qualified provider for the updated build.");
            using var process = Process.GetProcessById(session.ProcessId);
            Check();
            var result = await HelperRuntimeClient.ExecuteAsync(session.ProcessId, process.StartTime.ToUniversalTime().Ticks,
                leaseId, new RuntimeMemberRequest { BindingId = catalog.BindingId, Operation = RuntimeMemberOperation.ValidateBindings }, cancellation);
            Check();
            if (!result.Success) throw new InvalidOperationException("The updated game does not match this control's required signatures: " + result.Message);
            bindings.MarkRuntimeValidated(catalog.BindingId);
        }
    }

    internal static async Task<RuntimeMemberResult> ExecuteAsync(MemorySession session, HelperRuntimeRunAuthorization bindings,
        Guid leaseId, RuntimeMemberRequest request, Func<bool> authorized, CancellationToken cancellation)
    {
        HelperRuntimeValidation.Validate(request);
        if (request.Operation is RuntimeMemberOperation.RefreshAfterMethods or RuntimeMemberOperation.ClearAfterMethods or RuntimeMemberOperation.ValidateBindings)
            throw new InvalidOperationException("Runtime preparation and lifetime requests belong to the attached trainer worker, not script code.");
        if (!authorized() || leaseId == Guid.Empty) throw new InvalidOperationException("The helper runtime lease expired.");
        await PrepareAsync(session, bindings, leaseId, authorized, cancellation);
        var catalog = await bindings.ResolveAsync(request.BindingId, cancellation);
        request = bindings.TranslateRequest(request);
        if (!authorized()) throw new InvalidOperationException("The helper runtime lease expired while verifying its binding.");
        if (AttachedManagedFieldAccess.TryTranslate(catalog, request, out string fieldType) is { } action)
        {
            var value = ManagedFieldService.Execute(session, action with { SessionId = session.Id }, cancellation, authorized,
                AttachedManagedFieldAccess.Preconditions(catalog, request, session.ExecutablePath));
            return new RuntimeMemberResult { Success = true, Message = "Field accessed through the attached process.",
                Value = new RuntimeValue { TypeName = fieldType, Text = value.Value },
                RuntimeSession = value.SessionId.ToString("N") };
        }
        if (session.PointerSize != 8 && catalog.Runtime is HelperRuntimeKind.UnityIl2Cpp or HelperRuntimeKind.Barotrauma)
            throw new NotSupportedException("This helper runtime provider requires an x64 game.");
        bool clearsRule = request.Operation == RuntimeMemberOperation.ClearAfterMethod;
        if (!clearsRule && (session.WritesPaused || request.Operation is RuntimeMemberOperation.WriteField or RuntimeMemberOperation.InvokeMethod or RuntimeMemberOperation.WriteCollectionItem or RuntimeMemberOperation.SetAfterMethod && !session.CanWrite))
            throw new InvalidOperationException("Helper runtime calls are unavailable while writes are paused or the target is read-only.");
        using var process = Process.GetProcessById(session.ProcessId);
        long started = process.StartTime.ToUniversalTime().Ticks;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var monitor = Task.Run(async () =>
        {
            try
            {
                while (!lifetime.IsCancellationRequested)
                {
                    await Task.Delay(20, lifetime.Token);
                    if (!authorized() || !session.IsAlive || !clearsRule && session.WritesPaused) { lifetime.Cancel(); return; }
                }
            }
            catch (OperationCanceledException) { }
        });
        try
        {
            if (catalog.Runtime == HelperRuntimeKind.ClrFramework)
            {
                if (!clearsRule) await ClrRuntimeAttach.EnsureAsync(session, catalog, bindings, authorized, lifetime.Token);
            }
            else if (catalog.Runtime == HelperRuntimeKind.UnityIl2Cpp)
            {
                if (!clearsRule) await Il2CppRuntimeAttach.EnsureAsync(session, catalog, authorized, lifetime.Token);
            }
            else if (catalog.Runtime == HelperRuntimeKind.UnityMono)
            {
                if (!clearsRule) await MonoRuntimeAttach.EnsureAsync(session, catalog, authorized, lifetime.Token);
            }
            bindings.MarkRuntimeUsed(catalog.BindingId);
            if (request.Operation == RuntimeMemberOperation.SetAfterMethod)
                return await PersistentLeases.SetAsync(new(session.Id, session.ProcessId, started, leaseId, request.BindingId,
                    () => session.IsAlive, () => session.WritesPaused),
                    () => HelperRuntimeClient.ExecuteAsync(session.ProcessId, started, leaseId, request, lifetime.Token), lifetime.Token);
            return await HelperRuntimeClient.ExecuteAsync(session.ProcessId, started, leaseId, request, lifetime.Token);
        }
        finally { lifetime.Cancel(); await monitor; }
    }
}
