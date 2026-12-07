using System.Text.Json;
using System.Text.Json.Serialization;
using TrainerStudio.Core;

namespace TrainerStudio.MakerHost;

// JavaScript's numeric range is smaller than a memory address or pointer offset.
// Convert only unsafe integers on the result boundary; RPC request IDs stay numeric.
public static class MakerWire
{
    private const long MaximumSafe = 9_007_199_254_740_991;
    private static readonly JsonSerializerOptions Options = CreateOptions();
    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonDefaults.Options);
        options.Converters.Add(new SignedInteger()); options.Converters.Add(new UnsignedInteger());
        return options;
    }
    public static object? Result(object? result) => result is null ? null : JsonSerializer.SerializeToElement(result, result.GetType(), Options);
    private sealed class SignedInteger : JsonConverter<long>
    {
        public override long Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.TokenType == JsonTokenType.String ? long.Parse(reader.GetString()!, System.Globalization.CultureInfo.InvariantCulture) : reader.GetInt64();
        public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options)
        { if (value is > MaximumSafe or < -MaximumSafe) writer.WriteStringValue(value.ToString(System.Globalization.CultureInfo.InvariantCulture)); else writer.WriteNumberValue(value); }
    }
    private sealed class UnsignedInteger : JsonConverter<ulong>
    {
        public override ulong Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.TokenType == JsonTokenType.String ? ulong.Parse(reader.GetString()!, System.Globalization.CultureInfo.InvariantCulture) : reader.GetUInt64();
        public override void Write(Utf8JsonWriter writer, ulong value, JsonSerializerOptions options)
        { if (value > MaximumSafe) writer.WriteStringValue(value.ToString(System.Globalization.CultureInfo.InvariantCulture)); else writer.WriteNumberValue(value); }
    }
}
