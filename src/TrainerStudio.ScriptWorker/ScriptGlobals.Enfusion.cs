using TrainerStudio.Core;

namespace TrainerStudio.ScriptWorker;

public sealed partial class ScriptGlobals
{
    public EnfusionResult Enfusion(EnfusionRequest request)
    {
        Cancellation.ThrowIfCancellationRequested();
        EnfusionValidation.Validate(request);
        return Invoke(new("native.enfusion", Enfusion: request)).Enfusion
            ?? throw new IOException("The Arma Reforger helper response was lost. No operation was retried.");
    }
}
