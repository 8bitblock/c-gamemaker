namespace TrainerStudio.Core;

/// <summary>The brokered script operations available to generated trainer helpers.</summary>
public interface ITrainerScriptApi
{
    CancellationToken Cancellation { get; }
    ScriptDrawing Draw => throw new NotSupportedException("This script API does not support custom drawing.");
    ulong Resolve(AddressRecipe recipe);
    T Read<T>(ulong address) where T : struct;
    void Write<T>(ulong address, T value) where T : struct;
    byte[] ReadBytes(ulong address, int count) => throw new NotSupportedException("This script API does not support bounded byte reads.");
    MemoryCompareWriteResult CompareWrite(MemoryCompareWriteRequest request) => throw new NotSupportedException("This script API does not support compare-write transactions.");
    void Log(object? value);
    void ReportState(string key, string label, string value, string? subject = null);
    Task Delay(int milliseconds);
    /// <summary>Resolves and operates on a named CLR field in one bounded transaction, without exposing its address.</summary>
    ManagedFieldValue Managed(ManagedFieldRequest request) => throw new NotSupportedException("This script API does not support managed fields.");
    ManagedCollectionResult ManagedCollection(ManagedCollectionRequest request) => throw new NotSupportedException("This script API does not support managed collections.");
    RuntimeMemberResult RuntimeMember(RuntimeMemberRequest request) => throw new NotSupportedException("This script API does not support helper runtime members.");
    NativeTargetInfo NativeTarget(NativeTargetRequest request) => throw new NotSupportedException("This script API does not support native game helpers.");
    GlacierResult Glacier(GlacierRequest request) => throw new NotSupportedException("This script API does not support HITMAN helpers.");
    ApexResult Apex(ApexRequest request) => throw new NotSupportedException("This script API does not support theHunter native runtime operations.");
    EnfusionResult Enfusion(EnfusionRequest request) => throw new NotSupportedException("This script API does not support Arma Reforger native runtime operations.");
    /// <summary>Unreal Engine reflection: find objects and read or write their properties by name in the attached game.</summary>
    UnrealResult Unreal(UnrealRequest request) => throw new NotSupportedException("This script API does not support Unreal Engine reflection.");
    AdapterCallResult CallGameAction(AdapterCallRequest request) => throw new NotSupportedException("This script API does not support game adapters.");
}

public sealed record TrainerHelperDefinition
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ClassName { get; set; } = "GameHelper";
    public List<TrainerHelperField> Fields { get; set; } = [];
}

public sealed record TrainerHelperField
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Ammo";
    public ValueKind ValueKind { get; set; } = ValueKind.Int32;
    public AddressRecipe Recipe { get; set; } = new();
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ManagedFieldRecipe? Managed { get; set; }
    public string Minimum { get; set; } = "";
    public string Maximum { get; set; } = "";
}

public enum TrainerHelperAction { InspectAll, Read, Set, Add, Toggle, Freeze }

