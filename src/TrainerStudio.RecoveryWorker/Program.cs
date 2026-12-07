using System.Text;
using System.Text.Json;
using LibCpp2IL.Logging;
using TrainerStudio.Core;
using TrainerStudio.RecoveryWorker;

// This process handles one bounded offline request. It never loads target DLLs,
// attaches to a process, discovers plugins, or reads an address in a live game.
using var output = Console.OpenStandardOutput();
using var diagnostic = new BoundedDiagnosticWriter(Console.Error, 64 * 1024);
Console.SetOut(diagnostic);
Console.SetError(diagnostic);
LibLogger.ShowVerbose = false;
LibLogger.Writer = new RecoveryLogWriter(diagnostic);
Il2CppRecoveryResponse response;
try
{
    string requestText = await RequestReader.ReadAsync(Console.OpenStandardInput());
    var options = new JsonSerializerOptions(JsonDefaults.Options) { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };
    var request = JsonSerializer.Deserialize<Il2CppRecoveryRequest>(requestText, options) ?? throw new ArgumentException("An IL2CPP recovery request is required.");
    response = RecoveryEngine.Recover(request);
}
catch (Exception error)
{
    diagnostic.WriteLine(error.GetBaseException().Message);
    response = new(false, RecoveryEngine.Bounded(error.GetBaseException().Message, 4096));
}
byte[] serialized;
try
{
    serialized = JsonSerializer.SerializeToUtf8Bytes(response, JsonDefaults.Options);
    if (serialized.Length > 64 * 1024 * 1024)
    {
        response = new(false, "The recovered catalog exceeded the 64 MiB response limit.");
        serialized = JsonSerializer.SerializeToUtf8Bytes(response, JsonDefaults.Options);
    }
}
catch (Exception error)
{
    response = new(false, RecoveryEngine.Bounded(error.Message, 4096));
    serialized = JsonSerializer.SerializeToUtf8Bytes(response, JsonDefaults.Options);
}
await output.WriteAsync(serialized);
await output.WriteAsync("\n"u8.ToArray());
await output.FlushAsync();
return response.Success ? 0 : 1;

internal static class RequestReader
{
    internal const int MaximumBytes = 64 * 1024;
    internal static async Task<string> ReadAsync(Stream input)
    {
        using var bytes = new MemoryStream();
        var buffer = new byte[1024];
        while (true)
        {
            int read = await input.ReadAsync(buffer);
            if (read == 0) break;
            int newline = Array.IndexOf(buffer, (byte)'\n', 0, read);
            int count = newline < 0 ? read : newline;
            if (bytes.Length + count > MaximumBytes) throw new ArgumentException("The recovery request exceeds 64 KiB.");
            bytes.Write(buffer, 0, count);
            if (newline >= 0) break;
        }
        if (bytes.Length == 0) throw new ArgumentException("An IL2CPP recovery request is required.");
        return new UTF8Encoding(false, true).GetString(bytes.ToArray());
    }
}

internal sealed class BoundedDiagnosticWriter(TextWriter destination, int maximumCharacters) : TextWriter
{
    private readonly object gate = new();
    private int written;
    public override Encoding Encoding => Encoding.UTF8;
    public override void Write(char value)
    {
        lock (gate)
        {
            if (written >= maximumCharacters) return;
            destination.Write(value); written++;
        }
    }
    public override void Write(string? value)
    {
        if (value is null) return;
        lock (gate)
        {
            int count = Math.Min(value.Length, Math.Max(0, maximumCharacters - written));
            if (count == 0) return;
            destination.Write(value.AsSpan(0, count)); written += count;
        }
    }
    public override void Flush() => destination.Flush();
}

internal sealed class RecoveryLogWriter(TextWriter writer) : LogWriter
{
    public override void Info(string message) => writer.Write(message);
    public override void Warn(string message) => writer.Write(message);
    public override void Error(string message) => writer.Write(message);
    public override void Verbose(string message) { }
}
