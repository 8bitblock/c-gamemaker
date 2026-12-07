using TrainerStudio.Core;

namespace TrainerStudio.ScriptWorker;

public sealed partial class ScriptGlobals
{
    /// <summary>Calls one declared action on an adapter belonging to the attached game. Requests are never automatically retried.</summary>
    public AdapterCallResult CallGameAction(AdapterCallRequest request)
    {
        Cancellation.ThrowIfCancellationRequested();
        var result = Invoke(new("adapter", Adapter: request)).Adapter ?? throw new InvalidOperationException("The adapter returned no result.");
        Cancellation.ThrowIfCancellationRequested();
        if (!result.Success) throw new InvalidOperationException(result.Message);
        return result;
    }
}
