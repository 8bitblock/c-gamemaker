namespace TrainerStudio.Core;

public enum ValueKind { Int8, UInt8, Int16, UInt16, Int32, UInt32, Int64, UInt64, Float32, Float64 }
public static class ValueKindExtensions
{
    public static int SizeInBytes(this ValueKind kind) => kind switch
    {
        ValueKind.Int8 or ValueKind.UInt8 => 1,
        ValueKind.Int16 or ValueKind.UInt16 => 2,
        ValueKind.Int32 or ValueKind.UInt32 or ValueKind.Float32 => 4,
        ValueKind.Int64 or ValueKind.UInt64 or ValueKind.Float64 => 8,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}

public enum AddressKind { Absolute, ModuleOffset, PointerChain, Pattern, PatternPointerChain }
public enum ControlKind { Button, Toggle, Slider, Watch, Script, ScriptToggle }
public enum DebuggerBackend { Auto, Clr, Mono }

public sealed record AddressRecipe
{
    public AddressKind Kind { get; set; }
    public ulong Address { get; set; }
    public string Module { get; set; } = "";
    public long Offset { get; set; }
    public List<long> PointerOffsets { get; set; } = [];
    public string Pattern { get; set; } = "";
    public long PatternOffset { get; set; }
    public bool PatternRelative32 { get; set; }
    public Guid? SessionId { get; set; }
}

public sealed record TrainerControl
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "New control";
    public ControlKind Kind { get; set; } = ControlKind.Button;
    public ValueKind ValueKind { get; set; } = ValueKind.Int32;
    public AddressRecipe Recipe { get; set; } = new();
    public string Value { get; set; } = "100";
    public double Minimum { get; set; } = 0;
    public double Maximum { get; set; } = 100;
    public double Step { get; set; } = 1;
    public int IntervalMs { get; set; } = 100;
    public string Hotkey { get; set; } = "";
    public string Script { get; set; } = "Log(\"Hello from Trainer Studio\");";
    public string DisableScript { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 30;
    public List<TrainerParameter> Parameters { get; set; } = [];
    // Once declarations own the inputs, deleting the last declaration removes its UI too.
    public bool ScriptDefinesInputs { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public VisualActionDefinition? ActionDefinition { get; set; }
    public TrainerUpdateCompatibility? UpdateCompatibility { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RuntimeRebindingManifest? RuntimeRebinding { get; set; }
}

public sealed record GameProfile
{
    public bool Archived { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public string DisplayName { get; set; } = "New game";
    public string ExecutablePath { get; set; } = "";
    public string LaunchExecutablePath { get; set; } = "";
    public string LaunchArguments { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";
    public GameDiscoveryIdentity? GameDiscovery { get; set; }
    public string IconPath { get; set; } = "";
    public string? ExpectedSha256 { get; set; }
    public string SourceRoot { get; set; } = "";
    public DebuggerBackend Backend { get; set; }
    public string MonoEndpoint { get; set; } = "127.0.0.1:10000";
    public List<TrainerControl> Controls { get; set; } = [];
    public List<TrainerHelperDefinition> Helpers { get; set; } = [];
    public List<AdapterDefinition> Adapters { get; set; } = [];
    public List<ProjectFile> Files { get; set; } = [];
    public Guid? AutomaticHelperId { get; set; }
    public List<AddressRecipe> PointerCandidates { get; set; } = [];
}

public sealed record ProfileDocument
{
    public int SchemaVersion { get; set; } = 1;
    public List<GameProfile> Profiles { get; set; } = [];
}

public sealed record ProcessEntry(int ProcessId, string Name, string ExecutablePath, long StartTimeUtcTicks, string Architecture);
public sealed record AttachRequest(int ProcessId, long? StartTimeUtcTicks = null);
public sealed record LaunchRequest(string ExecutablePath, string Arguments = "", string WorkingDirectory = "", string SourceRoot = "");
public sealed record PauseWritesRequest(bool Paused);
public sealed record OperationResult(bool Success, string Message = "");
