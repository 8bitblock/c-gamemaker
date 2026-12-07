using TrainerStudio.Core;
namespace TrainerStudio.CompilerBridge;

// ABI forwarding only. Selection, validation, authorizations and run lifetime
// live in Rust; this object makes the existing C# language surface available.
public interface ICompilerScriptApi : ITrainerScriptApi
{
    ScriptInputs Inputs { get; }
    string AssetPath(string path);
}
public sealed class CompilerGlobals(ICompilerScriptApi api) : ITrainerScriptApi
{
    public CancellationToken Cancellation => api.Cancellation;
    public ITrainerScriptApi Api => api;
    public ScriptInputs Inputs => api.Inputs;
    public ScriptDrawing Draw => api.Draw;
    public string AssetPath(string path) => api.AssetPath(path);
    public AdapterCallResult CallGameAction(AdapterCallRequest request) => api.CallGameAction(request);
    public void Log(object? value) => api.Log(value);
    public void ReportState(string key, string label, string value, string? subject = null) => api.ReportState(key, label, value, subject);
    public Task Delay(int milliseconds) => api.Delay(milliseconds);
    public T Read<T>(ulong address) where T : struct => api.Read<T>(address);
    public void Write<T>(ulong address, T value) where T : struct => api.Write(address, value);
    public byte[] ReadBytes(ulong address, int count) => api.ReadBytes(address, count);
    public MemoryCompareWriteResult CompareWrite(MemoryCompareWriteRequest request) => api.CompareWrite(request);
    public ulong Resolve(AddressRecipe recipe) => api.Resolve(recipe);
    public ManagedFieldValue Managed(ManagedFieldRequest request) => api.Managed(request);
    public ManagedCollectionResult ManagedCollection(ManagedCollectionRequest request) => api.ManagedCollection(request);
    public RuntimeMemberResult RuntimeMember(RuntimeMemberRequest request) => api.RuntimeMember(request);
    public NativeTargetInfo NativeTarget(NativeTargetRequest request) => api.NativeTarget(request);
    public GlacierResult Glacier(GlacierRequest request) => api.Glacier(request);
    public ApexResult Apex(ApexRequest request) => api.Apex(request);
    public EnfusionResult Enfusion(EnfusionRequest request) => api.Enfusion(request);
}
