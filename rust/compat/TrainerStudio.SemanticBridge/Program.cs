using System.Text;
using System.Text.Json;
using LibCpp2IL.Logging;
using TrainerStudio.SemanticBridge;

// Direct CLR-library transport. The Rust caller owns paths, identity, policy, sessions, and deadlines.
using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
Console.SetOut(Console.Error);
LibLogger.ShowVerbose = false;
LibLogger.Writer = new BridgeLogWriter(Console.Error);
var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var outputGate = new object();
void Publish(object value) { lock (outputGate) output.WriteLine(JsonSerializer.Serialize(value, options)); }
void DebugEvent(object data) => Publish(new { @event = "debug.raw", data });
using var clr = new DebugClrBridge(DebugEvent);
using var mono = new DebugMonoBridge(DebugEvent);
bool monoSelected = false;
var reader = new BoundedLineReader(Console.In);
while (await reader.ReadAsync() is { } line)
{
    JsonElement id = default;
    try
    {
        using var request = JsonDocument.Parse(line);
        id = request.RootElement.GetProperty("id").Clone();
        string method = request.RootElement.GetProperty("method").GetString() ?? throw new ArgumentException("A semantic method is required.");
        JsonElement parameters = request.RootElement.GetProperty("parameters");
        if (method is "debug.raw.attach" or "debug.raw.launch") monoSelected = parameters.TryGetProperty("backend", out var backend) && backend.GetString() == "Mono";
        object? result = method switch
        {
            "semantic.managed.runtimeReferences" => ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries),
            "semantic.process.info" => new { architecture = Environment.Is64BitProcess ? "x64" : "x86" },
            "semantic.managed.decompile" => ManagedDecompiler.Invoke(parameters),
            "semantic.il2cpp.parse" => Il2CppLibrary.Invoke(parameters),
            _ when method.StartsWith("semantic.il2cpp.generate.", StringComparison.Ordinal) => Il2CppGeneratorLibrary.Invoke(method, parameters),
            "semantic.debug.metadata" => DebugMetadata.Invoke(parameters),
            _ when method.StartsWith("runtime.clr.", StringComparison.Ordinal) => RuntimeClrBridge.Dispatch(method, parameters),
            _ when method.StartsWith("debug.raw.", StringComparison.Ordinal) => monoSelected ? mono.Invoke(method, parameters) : clr.Invoke(method, parameters),
            _ => throw new ArgumentException("Unknown semantic library method: " + method)
        };
        Publish(new { id, result });
    }
    catch (Exception error)
    {
        string message = error.GetBaseException().Message;
        Publish(new { id = id.ValueKind == JsonValueKind.Undefined ? (object?)null : id, error = message[..Math.Min(message.Length, 4096)] });
    }
}

internal sealed class BoundedLineReader(TextReader reader)
{
    private readonly char[] buffer = new char[65536];
    private int position, available;
    public async Task<string?> ReadAsync()
    {
        var line = new StringBuilder();
        while (true)
        {
            if (position == available) { available = await reader.ReadAsync(buffer); position = 0; if (available == 0) return line.Length == 0 ? null : line.ToString(); }
            int newline = Array.IndexOf(buffer, '\n', position, available - position);
            int count = (newline < 0 ? available : newline) - position;
            if ((long)line.Length + count > 1024L * 1024 * 1024) throw new InvalidDataException("The semantic request exceeds its transport bound.");
            line.Append(buffer, position, count); position += count;
            if (newline >= 0) { position++; return line.ToString(); }
        }
    }
}
internal sealed class BridgeLogWriter(TextWriter writer) : LogWriter
{
    public override void Info(string message) => writer.Write(message);
    public override void Warn(string message) => writer.Write(message);
    public override void Error(string message) => writer.Write(message);
    public override void Verbose(string message) { }
}
