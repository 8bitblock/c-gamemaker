using TrainerStudio.Core;

namespace TrainerStudio.ScriptWorker;

public sealed partial class ScriptGlobals
{
    public ApexResult Apex(ApexRequest request)
    {
        Cancellation.ThrowIfCancellationRequested();
        ApexValidation.Validate(request);
        return Invoke(new("native.apex", Apex: request)).Apex
            ?? throw new IOException("The theHunter helper response was lost. A submitted change may have started; no retry was made.");
    }
}
