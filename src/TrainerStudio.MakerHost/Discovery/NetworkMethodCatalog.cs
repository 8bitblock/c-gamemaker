using System.Globalization;
using System.Text.Json.Serialization;
using TrainerStudio.App.Services;

namespace TrainerStudio.MakerHost;

public sealed record MakerNetworkMethodsRequest(Guid ProjectId, string Query = "", int Offset = 0, int Limit = 50, bool Refresh = false);
public sealed record NetworkMethodRow(string System, string Owner, string Name, string Signature, string EvidenceKind, string Evidence, string Source)
{
    public IReadOnlyList<MethodParameterDetail>? Parameters { get; init; }
    public string? ReturnType { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasOutboundVariant { get; init; }
    internal ManagedCatalogMethod? ManagedMethod { get; init; }
    internal string? Module { get; init; }
    internal int MetadataToken { get; init; }
}
public sealed record NetworkMethodPage(string Provider, IReadOnlyList<NetworkMethodRow> Methods, int Total, int Offset, int Limit, string Message);

internal sealed class NetworkMethodCatalog(string provider, bool curated = false, Func<string, string, MethodSignatureDetails>? parseSignature = null)
{
    // Leave room for networking symbols even when ordinary engine methods fill the manual search index.
    private const int MaximumOther = 120_000, MaximumSignals = 25_000;
    private readonly List<NetworkMethodRow> rows = [];
    private int signals, others;
    private bool truncated;
    public string Scope { get; set; } = "";
    public string Provider { get; set; } = provider;

    private static readonly HashSet<string> RpcAttributes = new(StringComparer.Ordinal)
    {
        "Unity.Netcode.RpcAttribute", "Unity.Netcode.ServerRpcAttribute", "Unity.Netcode.ClientRpcAttribute",
        "UnityEngine.Networking.CommandAttribute", "UnityEngine.Networking.ClientRpcAttribute", "UnityEngine.Networking.TargetRpcAttribute",
        "UnityEngine.RPC", "Mirror.CommandAttribute", "Mirror.ClientRpcAttribute", "Mirror.TargetRpcAttribute",
        "FishNet.Object.ServerRpcAttribute", "FishNet.Object.ObserversRpcAttribute", "FishNet.Object.TargetRpcAttribute",
        "Photon.Pun.PunRPC", "Photon.PunRPC", "Fusion.RpcAttribute", "Godot.RpcAttribute",
        "Godot.RemoteAttribute", "Godot.RemoteSyncAttribute", "Godot.MasterAttribute", "Godot.MasterSyncAttribute",
        "Godot.PuppetAttribute", "Godot.PuppetSyncAttribute"
    };

    private static readonly string[] MethodIndicators = ["Rpc", "SendPacket", "ReceivePacket", "ReadPacket", "WritePacket",
        "SendP2P", "ReadP2P", "ReceiveP2P", "SendMessagesTo", "SendNetwork", "ReceiveNetwork", "NetworkSend", "NetworkReceive"];
    private static readonly string[] NetworkScopes = ["Network", "Networking", "NetMessage", "NetPacket", "SteamNet", "Multiplayer",
        "Transport", "Socket", "Netcode", "Photon", "LiteNetLib", "Mirror.", "FishNet.", "P2P", "ENet", "ws2_32", "wsock32"];
    private static readonly string[] OperationIndicators = ["Send", "Recv", "Receive", "Transmit", "Broadcast", "Packet",
        "Message", "Dispatch", "Connect", "Disconnect", "Serialize", "Deserialize"];

    public void AddSymbol(string system, string owner, string name, string signature, string source, ManagedCatalogMethod? managed = null,
        string? module = null, int metadataToken = 0)
    {
        string? declaration = managed?.AttributeTypes?.FirstOrDefault(RpcAttributes.Contains);
        string kind, evidence;
        if (declaration != null) (kind, evidence) = ("declared", "RPC attribute in method metadata: " + declaration);
        else if (MethodIndicators.Any(term => Contains(name, term)) || (NetworkScopes.Any(term => Contains(owner, term)) && OperationIndicators.Any(term => Contains(name, term))))
            (kind, evidence) = ("indicator", "Networking terms in the symbol name or declaring type. Call direction and use are unverified.");
        else (kind, evidence) = ("metadata", "Named symbol. No networking declaration was identified.");
        Add(new NetworkMethodRow(system, owner, name, signature, kind, evidence, source) { ManagedMethod = managed, Module = module, MetadataToken = metadataToken });
    }

    public void Add(NetworkMethodRow row)
    {
        if (row.EvidenceKind == "metadata" ? ++others > MaximumOther : ++signals > MaximumSignals) { truncated = true; return; }
        rows.Add(row);
    }

    public NetworkMethodRow? Selected(MakerNetworkBindingRequest selected)
    {
        var matches = rows.Where(r => r.System == selected.System && r.Owner == selected.Owner && r.Name == selected.Name &&
            r.Signature == selected.Signature && r.Source == selected.Source).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public void Sort() => rows.Sort((left, right) =>
    {
        static int Rank(string kind) => kind == "declared" ? 0 : kind == "indicator" ? 1 : 2;
        int comparison = Rank(left.EvidenceKind).CompareTo(Rank(right.EvidenceKind));
        if (comparison != 0) return comparison;
        comparison = StringComparer.Ordinal.Compare(left.Owner, right.Owner);
        if (comparison != 0) return comparison;
        comparison = StringComparer.Ordinal.Compare(left.Name, right.Name);
        if (comparison != 0) return comparison;
        comparison = StringComparer.Ordinal.Compare(left.Signature, right.Signature);
        return comparison != 0 ? comparison : StringComparer.Ordinal.Compare(left.Source, right.Source);
    });

    public NetworkMethodPage Page(string query, int offset, int limit)
    {
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        int total = 0;
        List<NetworkMethodRow> page = [];
        foreach (var row in rows)
        {
            if (terms.Length == 0 ? !curated && row.EvidenceKind == "metadata" : !terms.All(term => MatchesTerm(row, term))) continue;
            if (total++ >= offset && page.Count < limit)
            {
                var detail = row.ManagedMethod != null ? MethodSignatureDetails.FromManaged(row.ManagedMethod) : parseSignature?.Invoke(row.Signature, row.Name);
                page.Add(detail == null ? row : row with { Parameters = detail.Parameters, ReturnType = detail.ReturnType });
            }
        }
        string message = Scope;
        if (truncated) message += " The bounded symbol index is partial.";
        if (total == 0 && rows.Count > 0) message += terms.Length == 0
            ? " No recognized networking names or declarations. Search by method or type name." : " No matching symbols.";
        return new(Provider, page, total, offset, limit, message.Trim());
    }

    private static bool MatchesTerm(NetworkMethodRow row, string term) => Contains(row.Owner, term) || Contains(row.Name, term) ||
        Contains(row.Signature, term) || Contains(row.System, term) || Contains(row.Source, term) ||
        (row.EvidenceKind is "verified" or "declared" && Contains(row.Evidence, term));
    private static bool Contains(string value, string part) => value.Contains(part, StringComparison.OrdinalIgnoreCase);
    public static string Token(int token) => "0x" + token.ToString("X8", CultureInfo.InvariantCulture);
}
