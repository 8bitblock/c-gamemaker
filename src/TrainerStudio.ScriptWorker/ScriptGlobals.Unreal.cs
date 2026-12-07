using TrainerStudio.Core;

namespace TrainerStudio.ScriptWorker;

public sealed partial class ScriptGlobals
{
    public UnrealResult Unreal(UnrealRequest request)
    {
        Cancellation.ThrowIfCancellationRequested();
        UnrealValidation.Validate(request);
        return Invoke(new("native.unreal", Unreal: request)).Unreal
            ?? throw new IOException("The Unreal helper response was lost. No operation was retried.");
    }
}
