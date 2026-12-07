namespace Barotrauma.Extended;

public sealed record BridgeRequest
{
    public int Protocol { get; init; } = 1;
    public Guid RequestId { get; init; } = Guid.NewGuid();
    public int ProcessId { get; init; }
    public long ProcessStartTimeUtcTicks { get; init; }
    public long DeadlineUtcTicks { get; init; }
    public string Action { get; init; } = "inspect";
    public bool? Enabled { get; init; }
    public int? Amount { get; init; }
    public string? ItemIdentifier { get; init; }
    public int Count { get; init; } = 1;
}

public sealed record BridgeItem(string Identifier, string Name, string Category);

public sealed record BridgeResponse
{
    public int Protocol { get; init; } = 1;
    public Guid RequestId { get; init; }
    public int ProcessId { get; init; }
    public long ProcessStartTimeUtcTicks { get; init; }
    public bool Success { get; init; }
    public string Action { get; init; } = "";
    public string Message { get; init; } = "";
    public int AffectedCount { get; init; }
    public bool CheatFlagsUnchanged { get; init; }
    public IReadOnlyDictionary<string, string> Values { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<BridgeItem> Items { get; init; } = [];
}
