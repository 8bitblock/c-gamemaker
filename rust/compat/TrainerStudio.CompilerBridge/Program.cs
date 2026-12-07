using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TrainerStudio.CompilerBridge;

Console.InputEncoding = Encoding.UTF8; Console.OutputEncoding = new UTF8Encoding(false);
var gate = new object();
TextWriter protocolOutput = Console.Out;
void Emit(object value) { lock (gate) { protocolOutput.WriteLine(JsonSerializer.Serialize(value, TrainerStudio.Core.JsonDefaults.Options)); protocolOutput.Flush(); } }
async Task<object?> Invoke(JsonObject request)
{
    string method = request["method"]!.GetValue<string>();
    var parameters = request["parameters"]?.AsObject() ?? new JsonObject();
    if (method is "script.execute" or "script.cancel" or "script.callback")
    {
        var type = typeof(CompilerPrimitives).Assembly.GetType("TrainerStudio.CompilerBridge.RuntimeExecution") ?? throw new NotSupportedException("The CLR execution primitive is missing.");
        var task = (Task<object?>)type.GetMethod("InvokeAsync")!.Invoke(null, [method, parameters, (Action<object>)Emit, CancellationToken.None])!;
        return await task;
    }
    return await CompilerPrimitives.InvokeAsync(method, parameters, CancellationToken.None);
}
if (args.SequenceEqual(["--stdio"]))
{
    var tasks = new List<Task>();
    while (await Console.In.ReadLineAsync() is { } line)
    {
        if (line.Length > 32 * 1024 * 1024) { Emit(new { error = "Compiler primitive input exceeds 32 MiB." }); return 1; }
        var request = JsonNode.Parse(line)!.AsObject();
        var task = Task.Run(async () => { try { Emit(new { id = request["id"], result = await Invoke(request) }); } catch (Exception error) { Emit(new { id = request["id"], error = error.GetBaseException().Message }); } });
        tasks.Add(task); tasks.RemoveAll(t => t.IsCompleted);
    }
    await Task.WhenAll(tasks); return 0;
}
try
{
    if (args.Length != 4 || args[0] != "--input" || args[2] != "--output") throw new ArgumentException("Use --input request.json --output response.json, or --stdio.");
    if (new FileInfo(args[1]).Length > 32 * 1024 * 1024) throw new ArgumentException("Compiler primitive input exceeds 32 MiB.");
    var request = JsonNode.Parse(await File.ReadAllBytesAsync(args[1]))!.AsObject();
    var response = new { success = true, result = await Invoke(request) };
    await using var output = new FileStream(args[3], FileMode.CreateNew, FileAccess.Write);
    await JsonSerializer.SerializeAsync(output, response, TrainerStudio.Core.JsonDefaults.Options);
    return 0;
}
catch (Exception error) { Console.Error.WriteLine(JsonSerializer.Serialize(new { success = false, error = error.GetBaseException().Message })); return 1; }
