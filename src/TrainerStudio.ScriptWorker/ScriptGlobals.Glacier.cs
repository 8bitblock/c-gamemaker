using TrainerStudio.Core;

namespace TrainerStudio.ScriptWorker;

public sealed partial class ScriptGlobals
{
    public GlacierResult Glacier(GlacierRequest request)
    {
        Cancellation.ThrowIfCancellationRequested();
        GlacierValidation.Validate(request);
        return Invoke(new("native.glacier", Glacier: request)).Glacier
            ?? throw new IOException("The HITMAN helper response was lost. A submitted change may have started; no retry was made.");
    }
}
