namespace BloonsTD6.Workshop;

public sealed record BridgeRequest
{
    public int Protocol { get; init; } = 1;
    public Guid RequestId { get; init; } = Guid.NewGuid();
    public int ProcessId { get; init; }
    public long ProcessStartTimeUtcTicks { get; init; }
    public long DeadlineUtcTicks { get; init; }
    public string Action { get; init; } = "inspect";
    public Dictionary<string, string> Arguments { get; init; } = new(StringComparer.Ordinal);
}

public sealed record BridgeItem(string Identifier, string Name, string Category);

public sealed record BridgeResponse
{
    public int Protocol { get; init; } = 1;
    public Guid RequestId { get; init; }
    public int ProcessId { get; init; }
    public long ProcessStartTimeUtcTicks { get; init; }
    public string Action { get; init; } = "";
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public Dictionary<string, string> Values { get; init; } = new(StringComparer.Ordinal);
    public List<BridgeItem> Items { get; init; } = new();
}
