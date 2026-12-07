using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public static class TrainerCompatibilityChecks
{
    /// <summary>Checks every declared managed route/signature and current value without executing scripts or writing memory.</summary>
    public static async Task RevalidateAsync(TrainerControl control, IMemorySession session, CancellationToken cancellation = default)
    {
        var fields = TrainerCompatibility.GetFields(control);
        if (control.Kind is ControlKind.Button or ControlKind.Toggle or ControlKind.Slider)
        {
            try { TrainerCompatibility.ValidateObservation(fields[0], control.Value); }
            catch (InvalidOperationException)
            { throw new InvalidOperationException($"{fields[0].Name}: the requested value is not a finite {control.ValueKind} within its saved bounds. No action was run."); }
        }
        Guid identity = session.MemoryState is { Attached: true, SessionId: { } id } ? id :
            throw new InvalidOperationException("Attach the game before checking update compatibility.");
        foreach (var field in fields)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireSession();
            try
            {
                if (field.Managed is { } managed)
                {
                    var managedValue = await session.ReadManagedAsync(new(managed, Minimum: field.Minimum, Maximum: field.Maximum, SessionId: identity));
                    RequireSession(); cancellation.ThrowIfCancellationRequested();
                    string expectedField = ManagedCollectionValidation.PathName(managed);
                    if (managedValue.SessionId != identity || managedValue.ValueKind != field.ValueKind || managedValue.IsBoolean != managed.IsBoolean || managedValue.Field != expectedField)
                        throw new InvalidOperationException("The managed compatibility read returned a different session, field, or value type.");
                    TrainerCompatibility.ValidateObservation(field, managedValue.Value);
                    continue;
                }
                var resolved = await session.ResolveAsync(field.Recipe);
                RequireSession();
                if (resolved.SessionId != identity) throw new InvalidOperationException("The attachment changed during the compatibility check.");
                var value = await session.ReadMemoryAsync(new(resolved.Address, field.ValueKind, identity));
                RequireSession();
                cancellation.ThrowIfCancellationRequested();
                if (value.Address != resolved.Address || value.ValueKind != field.ValueKind)
                    throw new InvalidOperationException("The compatibility read returned a different address or value type.");
                TrainerCompatibility.ValidateObservation(field, value.Value);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The RPC boundary returns GetBaseException(). Keep the field and
                // non-execution context on that exception instead of losing it.
                throw new InvalidOperationException($"{field.Name}: update compatibility could not be confirmed. No action was run. {ex.Message}");
            }
        }
        RequireSession();

        void RequireSession()
        {
            if (session.MemoryState is not { Attached: true } current || current.SessionId != identity)
                throw new InvalidOperationException("The attachment changed. Check update compatibility again.");
        }
    }
}
