using System.Collections.Concurrent;
using TrainerStudio.Core;

namespace TrainerStudio.Memory;

public sealed class ControlEngine(MemorySession session) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<Guid, (CancellationTokenSource Cancellation, Task Work)> active = new();
    private readonly SemaphoreSlim operations = new(1, 1);
    private long stateRevision;
    public event Action<ControlState>? StateChanged;
    private ControlState Publish(ControlState state)
    {
        state = state with { Revision = Interlocked.Increment(ref stateRevision) };
        StateChanged?.Invoke(state);
        return state;
    }
    public async Task<ControlState> EnableAsync(TrainerControl control)
    {
        await operations.WaitAsync();
        try
        {
            await DisableCoreAsync(control.Id);
            if (control.Kind is ControlKind.Script or ControlKind.ScriptToggle) throw new InvalidOperationException("Execute script controls with script.run.");
            if (control.IntervalMs is < 30 or > 60_000) throw new ArgumentException("Control intervals must be between 30 and 60,000 milliseconds.");
            ulong address = session.Resolve(control.Recipe);
            var bytes = control.Kind == ControlKind.Watch ? null : TypedValues.Parse(control.Value, control.ValueKind);
            if (control.Kind is ControlKind.Button or ControlKind.Slider)
            {
                session.Write(address, bytes!, session.Id);
                return Publish(new(control.Id, false, control.Value));
            }
            string initialValue = control.Kind == ControlKind.Watch
                ? TypedValues.Format(session.Read(address, TypedValues.Size(control.ValueKind), session.Id), control.ValueKind) : control.Value;
            var enabled = Publish(new(control.Id, true, initialValue));
            var cancel = new CancellationTokenSource();
            var work = Task.Run(async () =>
            {
                string? previousValue = initialValue;
                try
                {
                    while (true)
                    {
                        cancel.Token.ThrowIfCancellationRequested();
                        if (control.Recipe.Kind is AddressKind.PointerChain or AddressKind.PatternPointerChain)
                            address = session.Resolve(control.Recipe, cancel.Token);
                        if (control.Kind == ControlKind.Watch)
                        {
                            string value = TypedValues.Format(session.Read(address, TypedValues.Size(control.ValueKind), session.Id), control.ValueKind);
                            // Read at the requested rate, but avoid sending identical values
                            // through the worker, launcher, and every open overlay each tick.
                            if (!string.Equals(previousValue, value, StringComparison.Ordinal))
                            {
                                previousValue = value;
                                Publish(new(control.Id, true, value));
                            }
                        }
                        else session.Write(address, bytes!, session.Id, skipWhenPaused: true);
                        await Task.Delay(control.IntervalMs, cancel.Token);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Publish(new(control.Id, false, Error: ex.Message)); }
            });
            active[control.Id] = (cancel, work);
            return enabled;
        }
        finally { operations.Release(); }
    }
    public async Task<ControlState> DisableAsync(Guid id)
    {
        await operations.WaitAsync();
        try { await DisableCoreAsync(id); return Publish(new(id, false)); }
        finally { operations.Release(); }
    }
    private async Task DisableCoreAsync(Guid id)
    {
        if (!active.TryRemove(id, out var item)) return;
        item.Cancellation.Cancel(); await item.Work; item.Cancellation.Dispose();
    }
    public async ValueTask DisposeAsync()
    {
        await operations.WaitAsync();
        try { foreach (var id in active.Keys) await DisableCoreAsync(id); }
        finally { operations.Release(); }
    }
}
