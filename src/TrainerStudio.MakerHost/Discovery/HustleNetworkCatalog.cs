using System.IO;
using System.Text.Json;

namespace TrainerStudio.MakerHost;

internal sealed record HustleNetworkMethod(string Owner, string Name, string Signature, string Evidence, string Source,
    string? RpcMode = null, int? MinArgs = null, int? MaxArgs = null);

internal static class HustleNetworkCatalog
{
    private sealed record Catalog(string ExecutableSha256, string PackSha256, HustleNetworkMethod[] Methods);

    private static readonly Lazy<Catalog> Data = new(() =>
    {
        using var resource = typeof(HustleNetworkCatalog).Assembly.GetManifestResourceStream("YomiHustle.NetworkMethods.json")
            ?? throw new InvalidDataException("The HUSTLE network catalog is missing.");
        return JsonSerializer.Deserialize<Catalog>(resource, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException("The HUSTLE network catalog is empty.");
    });

    public static string ExecutableSha256 => Data.Value.ExecutableSha256;
    public static string PackSha256 => Data.Value.PackSha256;
    public static IReadOnlyList<HustleNetworkMethod> Methods => Data.Value.Methods;
}
