using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

// Completion inspects these signatures only. The worker owns the executable API.
// ScriptCompletionTests checks this surface against ScriptWorker.ScriptGlobals.
public sealed class ScriptCompletionGlobals : ITrainerScriptApi
{
    public CancellationToken Cancellation => throw Unavailable();
    public ITrainerScriptApi Api => throw Unavailable();
    public ScriptInputs Inputs => throw Unavailable();
    public ScriptDrawing Draw => throw Unavailable();
    public string AssetPath(string relativePath) => throw Unavailable();
    public AdapterCallResult CallGameAction(AdapterCallRequest request) => throw Unavailable();
    public void Log(object? value) => throw Unavailable();
    public void ReportState(string key, string label, string value, string? subject = null) => throw Unavailable();
    public Task Delay(int milliseconds) => throw Unavailable();
    public Task Repeat(int count, int intervalMilliseconds, Action action) => throw Unavailable();
    public Task Repeat(int count, int intervalMilliseconds, Func<Task> action) => throw Unavailable();
    public Task<bool> WaitUntil(Func<bool> condition, int timeoutMilliseconds = 10_000, int pollMilliseconds = 100) => throw Unavailable();
    public IReadOnlyList<T> IteratePages<T>(Func<int, int, IReadOnlyList<T>> fetchPage, int pageSize = 64, int maxItems = 50_000) => throw Unavailable();
    public IterationResult<T> ForEach<T>(IEnumerable<T> source, Action<T, int> action, bool continueOnError = false) => throw Unavailable();
    public Task<IterationResult<T>> ForEachAsync<T>(IEnumerable<T> source, Func<T, int, Task> action, int delayMilliseconds = 0, bool continueOnError = false) => throw Unavailable();
    public IterationResult<TResult> Collect<T, TResult>(IEnumerable<T> source, Func<T, TResult> selector, Func<T, bool>? where = null, bool continueOnError = false) => throw Unavailable();
    public T Read<T>(ulong address) where T : struct => throw Unavailable();
    public void Write<T>(ulong address, T value) where T : struct => throw Unavailable();
    public byte[] ReadBytes(ulong address, int count) => throw Unavailable();
    public MemoryCompareWriteResult CompareWrite(MemoryCompareWriteRequest request) => throw Unavailable();
    public ulong Resolve(AddressRecipe recipe) => throw Unavailable();
    public ManagedFieldValue Managed(ManagedFieldRequest request) => throw Unavailable();
    public ManagedCollectionResult ManagedCollection(ManagedCollectionRequest request) => throw Unavailable();
    public RuntimeMemberResult RuntimeMember(RuntimeMemberRequest request) => throw Unavailable();
    public NativeTargetInfo NativeTarget(NativeTargetRequest request) => throw Unavailable();
    public GlacierResult Glacier(GlacierRequest request) => throw Unavailable();
    public ApexResult Apex(ApexRequest request) => throw Unavailable();
    public EnfusionResult Enfusion(EnfusionRequest request) => throw Unavailable();
    public UnrealResult Unreal(UnrealRequest request) => throw Unavailable();
    private static InvalidOperationException Unavailable() => new("The editor API describes scripts; it cannot execute them.");
}
