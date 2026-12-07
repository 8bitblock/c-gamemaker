using System.Globalization;
using System.Collections;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using TrainerStudio.Core;

[assembly: System.Reflection.AssemblyMetadata("YomiHustle.NetworkActions", "2")]

namespace YomiPractice.Maker;

public sealed partial class Network(ITrainerScriptApi api, string registeredLauncherPath)
{
    private const string Executable = "YourOnlyMoveIsHUSTLE.exe";
    private const string ExecutableSha256 = "9cb277ae5c9d1c89058426270cdc0c58e22a4d9b148ac3aebf1fe20b50a62bfd";

    /// <summary>Calls the stock receiver on this game client.</summary>
    public Task<YomiReply> send_action(string action, object? data, object? extra, long player_id) =>
        SendAsync(NetworkActionFrame.Local, action, data, extra, player_id);

    /// <summary>Sends the local seat's action to the opponent through the stock network transport.</summary>
    public Task<YomiReply> send_action_to_opponent(string action, object? data, object? extra, long player_id) =>
        SendAsync(NetworkActionFrame.Outbound, action, data, extra, player_id);

    /// <summary>Calls a declared stock Network RPC on this client.</summary>
    public Task<YomiReply> CallLocal(string method, params object?[] arguments) => Invoke(method, arguments, false);

    /// <summary>Dispatches a declared stock Network RPC to the opposing peer.</summary>
    public Task<YomiReply> CallOpponent(string method, params object?[] arguments) => Invoke(method, arguments, true);

    private Task<YomiReply> Invoke(string method, object?[] arguments, bool outbound)
    {
        api.Cancellation.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(arguments);
        NetworkActionFrame.ValidateMethod(method, arguments.Length);
        bool action = method == "send_action";
        string command = action ? (outbound ? NetworkActionFrame.Outbound : NetworkActionFrame.Local)
            : (outbound ? NetworkActionFrame.RpcOutbound : NetworkActionFrame.RpcLocal);
        string payload = action ? YomiActionEncoding.EncodeArray(arguments, command)
            : YomiActionEncoding.EncodeRpc(method, arguments, command);
        return Exchange(command, payload);
    }

    private Task<YomiReply> SendAsync(string command, string action, object? data, object? extra, long playerId)
    {
        api.Cancellation.ThrowIfCancellationRequested();
        string payload = YomiActionEncoding.Encode(action, data, extra, playerId);
        return Exchange(command, payload);
    }

    private Task<YomiReply> Exchange(string command, string payload)
    {
        var target = api.NativeTarget(new(Executable, ExecutableSha256));
        return new YomiClient(target.ProcessId, registeredLauncherPath).SendPayloadAsync(command, payload, api.Cancellation);
    }
}

internal static class YomiActionEncoding
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Json = new() { MaxDepth = NetworkActionFrame.MaxDepth + 1, TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        Converters = { new DoubleConverter(), new SingleConverter() } };

    internal static string Encode(string action, object? data, object? extra, long playerId)
    {
        if (string.IsNullOrWhiteSpace(action) || action.Length > NetworkActionFrame.MaxBytes)
            throw new ArgumentException("Enter a move name for the HUSTLE action.", nameof(action));
        if (playerId is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(playerId), "The player_id must be seat 1 or 2.");
        return EncodeArray([action, data, extra, playerId], NetworkActionFrame.Local);
    }

    internal static string EncodeArray(object?[] values, string command)
    {
        using var json = new BoundedJsonStream();
        JsonSerializer.Serialize(json, values, Json);
        json.Position = 0;
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = Json.MaxDepth });
        using var buffer = new MemoryStream();
        using var output = new BinaryWriter(buffer, Utf8, leaveOpen: true);
        int count = 0;
        Write(document.RootElement, output, 0, ref count);
        string encoded = Convert.ToBase64String(buffer.ToArray());
        NetworkActionFrame.Validate(encoded, command);
        return encoded;
    }

    internal static string EncodeRpc(string method, object?[] values, string command)
    {
        NetworkActionFrame.ValidateMethod(method, values.Length);
        using var buffer = new MemoryStream();
        using var output = new BinaryWriter(buffer, Utf8, leaveOpen: true);
        output.Write(19);
        output.Write(1 + values.Length);
        WriteText(output, method);
        int nodes = 2;
        foreach (var value in values) WriteRpcValue(output, value, 1, ref nodes);
        string encoded = Convert.ToBase64String(buffer.ToArray());
        NetworkActionFrame.Validate(encoded, command);
        return encoded;
    }

    private static void WriteRpcValue(BinaryWriter output, object? value, int depth, ref int nodes)
    {
        if (depth > NetworkActionFrame.MaxDepth || nodes >= NetworkActionFrame.MaxNodes || output.BaseStream.Length >= NetworkActionFrame.MaxBytes)
            throw new InvalidDataException("The HUSTLE RPC exceeds its size or nesting limit.");
        if (value is IDictionary map)
        {
            nodes++;
            output.Write(18); output.Write(map.Count);
            foreach (DictionaryEntry pair in map)
            {
                if (++nodes > NetworkActionFrame.MaxNodes) throw new InvalidDataException("The HUSTLE RPC has too many entries.");
                if (pair.Key is string key) WriteText(output, key);
                else if (pair.Key is sbyte or byte or short or ushort or int or uint or long || pair.Key is ulong u && u <= long.MaxValue)
                {
                    output.Write(2 | 0x10000);
                    output.Write(Convert.ToInt64(pair.Key, CultureInfo.InvariantCulture));
                }
                else throw new InvalidDataException("Use string or signed 64-bit integer keys in HUSTLE RPC dictionaries.");
                WriteRpcValue(output, pair.Value, depth + 1, ref nodes);
            }
            return;
        }
        if (value is IList list)
        {
            nodes++;
            output.Write(19); output.Write(list.Count);
            foreach (var item in list) WriteRpcValue(output, item, depth + 1, ref nodes);
            return;
        }
        if (value != null && value is not JsonElement && Json.GetTypeInfo(value.GetType()) is { Kind: JsonTypeInfoKind.Object } shape)
        {
            nodes++;
            var properties = shape.Properties.Where(p => p.Get != null).ToArray();
            output.Write(18); output.Write(properties.Length);
            foreach (var property in properties)
            {
                if (++nodes > NetworkActionFrame.MaxNodes) throw new InvalidDataException("The HUSTLE RPC has too many entries.");
                WriteText(output, property.Name);
                WriteRpcValue(output, property.Get!(value), depth + 1, ref nodes);
            }
            return;
        }
        using var json = new BoundedJsonStream();
        JsonSerializer.Serialize(json, value, Json);
        json.Position = 0;
        using var scalar = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = Json.MaxDepth });
        Write(scalar.RootElement, output, depth, ref nodes);
    }

    private static void Write(JsonElement element, BinaryWriter writer, int depth, ref int nodes)
    {
        if (depth > NetworkActionFrame.MaxDepth || ++nodes > NetworkActionFrame.MaxNodes || writer.BaseStream.Length >= NetworkActionFrame.MaxBytes)
            throw new InvalidDataException("The HUSTLE action exceeds its size or nesting limit.");
        switch (element.ValueKind)
        {
            case JsonValueKind.Null: writer.Write(0); break;
            case JsonValueKind.False: case JsonValueKind.True: writer.Write(1); writer.Write(element.GetBoolean() ? 1 : 0); break;
            case JsonValueKind.String: WriteText(writer, element.GetString()!); break;
            case JsonValueKind.Number:
                string raw = element.GetRawText();
                if (raw.IndexOfAny(['.', 'e', 'E']) < 0)
                {
                    if (!element.TryGetInt64(out long integer)) throw new InvalidDataException("HUSTLE integer values must fit a signed 64-bit Variant.");
                    writer.Write(2 | 0x10000);
                    writer.Write(integer);
                }
                else
                {
                    double value = element.GetDouble();
                    if (!double.IsFinite(value)) throw new InvalidDataException("HUSTLE real values must be finite.");
                    writer.Write(3 | 0x10000);
                    writer.Write(value);
                }
                break;
            case JsonValueKind.Array:
                writer.Write(19);
                writer.Write(element.GetArrayLength());
                foreach (var item in element.EnumerateArray()) Write(item, writer, depth + 1, ref nodes);
                break;
            case JsonValueKind.Object:
                writer.Write(18);
                writer.Write(element.EnumerateObject().Count());
                foreach (var property in element.EnumerateObject())
                {
                    if (++nodes > NetworkActionFrame.MaxNodes) throw new InvalidDataException("The HUSTLE action contains too many dictionary entries.");
                    WriteText(writer, property.Name);
                    Write(property.Value, writer, depth + 1, ref nodes);
                }
                break;
            default: throw new InvalidDataException("Use plain JSON-compatible arguments for HUSTLE.");
        }
        if (writer.BaseStream.Length > NetworkActionFrame.MaxBytes) throw new InvalidDataException("The HUSTLE action is too large.");
    }

    private static void WriteText(BinaryWriter writer, string text)
    {
        int length = Utf8.GetByteCount(text);
        if (length > NetworkActionFrame.MaxBytes - writer.BaseStream.Length - 8) throw new InvalidDataException("The HUSTLE action text is too large.");
        writer.Write(4);
        writer.Write(length);
        writer.Write(Utf8.GetBytes(text));
        for (int i = 0; i < ((-length) & 3); i++) writer.Write((byte)0);
    }

    // Keep explicitly floating CLR inputs floating, even when their value is a whole number.
    private static void Real(Utf8JsonWriter writer, string number)
    {
        if (number.IndexOfAny(['.', 'E', 'e']) < 0) number += ".0";
        writer.WriteRawValue(number);
    }
    private sealed class DoubleConverter : JsonConverter<double>
    {
        public override double Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.GetDouble();
        public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options) =>
            Real(writer, double.IsFinite(value) ? value.ToString("R", CultureInfo.InvariantCulture) : throw new InvalidDataException("Use finite HUSTLE real values."));
    }
    private sealed class SingleConverter : JsonConverter<float>
    {
        public override float Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.GetSingle();
        public override void Write(Utf8JsonWriter writer, float value, JsonSerializerOptions options) =>
            Real(writer, float.IsFinite(value) ? value.ToString("R", CultureInfo.InvariantCulture) : throw new InvalidDataException("Use finite HUSTLE real values."));
    }
    private sealed class BoundedJsonStream : MemoryStream
    {
        private void Check(int bytes)
        {
            // Escaped Unicode in the temporary JSON representation can be longer than the final UTF-8 Variant.
            if (bytes > 128 * 1024 - Length) throw new InvalidDataException("The HUSTLE action exceeds the input size limit.");
        }
        public override void Write(byte[] buffer, int offset, int count) { Check(count); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Check(buffer.Length); base.Write(buffer); }
    }
}
