#r "YomiMakerClient.dll"
using System.Diagnostics;
using System.Linq;
using YomiPractice.Maker;

// ReportState accepts 256 characters, and the portable player displays the first 200.
// Keep the complete result in Script results, including move-specific data.
string YomiCard(string value)
{
    if (value.Length <= 200) return value;
    int end = char.IsHighSurrogate(value[198]) ? 198 : 199;
    return value.Substring(0, end) + "…";
}

void ShowYomiResult(string action, string label, int side, string message, string unavailable = "")
{
    string[] lines = message.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
    foreach (string line in lines)
        for (int start = 0; start < line.Length;)
        {
            int length = Math.Min(4000, line.Length - start);
            if (start + length < line.Length && char.IsHighSurrogate(line[start + length - 1])) length--;
            Log(line.Substring(start, length));
            start += length;
        }

    if (side != 0)
    {
        bool hostSetup = message.StartsWith("Host setup ·", StringComparison.Ordinal);
        bool matchWide = hostSetup && action is "di" or "parry" or "resources";
        string subject = unavailable.Length > 0 ? unavailable : matchWide ? "Host setup · Both fighters" :
            hostSetup ? "Host setup · P" + side : action == "turn" ? "Both fighters" : "P" + side;
        ReportState("yomi-" + action + "-" + (matchWide ? "host" : side.ToString()), label, YomiCard(string.Join(" · ", lines)), subject);
        return;
    }

    // Send ready and Read opponent move describe the same turn. Overwrite the
    // same set of cards, including when the next opponent is still choosing.
    string first = lines.FirstOrDefault() ?? "No result";
    if (unavailable.Length == 0 && lines.Length < 2) unavailable = "No committed move";
    bool Starts(string line, string prefix) => line.StartsWith(prefix, StringComparison.Ordinal);
    const string Prediction = "Prediction · ";
    bool hasPrediction = lines.Length > 2 && Starts(lines[2], Prediction);
    string prediction = hasPrediction ? lines[2].Substring(Prediction.Length) : "";
    // The session places its own status directly after the position. Later lines can include a custom move selector named Prediction.
    string[] details = lines.Skip(hasPrediction ? 3 : 2).ToArray();
    bool IsTarget(string line) => Starts(line, "Target at lock") || Starts(line, "Target orb position");
    bool IsOption(string line) => Starts(line, "Options · ") || Starts(line, "Modifiers · ");
    bool IsRaw(string line) => Starts(line, "Submitted data · ") || Starts(line, "Submitted extra · ");
    const string Aim = "Move direction · ", DI = "Directional influence · ";
    string Values(string prefix) => string.Join(" · ", details.Where(line => Starts(line, prefix)).Select(line => line.Substring(prefix.Length)));
    string Detail(string value, string absent) => YomiCard(unavailable.Length > 0 ? unavailable : value.Length > 0 ? value : absent);
    ReportState("yomi-mp-move", "Opponent move", YomiCard(first), "Multiplayer");
    ReportState("yomi-mp-position", "Lock position", Detail(lines.ElementAtOrDefault(1) ?? "", "Unavailable"), "Multiplayer");
    ReportState("yomi-mp-prediction", "Game prediction", Detail(prediction, "No prediction status reported"), "Multiplayer");
    ReportState("yomi-mp-aim", "Move direction", Detail(Values(Aim), "No direction submitted"), "Multiplayer");
    ReportState("yomi-mp-di", "Directional influence", Detail(Values(DI), "No DI submitted"), "Multiplayer");
    ReportState("yomi-mp-target", "Target at lock", Detail(string.Join(" · ", details.Where(IsTarget)), "No known target"), "Multiplayer");
    var inputs = details.Where(line => !IsOption(line) && !IsRaw(line) && !IsTarget(line) && !Starts(line, Aim) && !Starts(line, DI));
    ReportState("yomi-mp-inputs", "Move inputs", Detail(string.Join(" · ", inputs), "None submitted"), "Multiplayer");
    ReportState("yomi-mp-options", "Committed options", Detail(string.Join(" · ", details.Where(IsOption)), "None submitted"), "Multiplayer");
}

async Task YomiCommand(string action, string label, int side, int amount = 0, bool watch = false)
{
    try
    {
        var target = NativeTarget(new NativeTargetRequest("YourOnlyMoveIsHUSTLE.exe",
            "9cb277ae5c9d1c89058426270cdc0c58e22a4d9b148ac3aebf1fe20b50a62bfd"));
        var session = new YomiClient(target.ProcessId, AssetPath("YomiSession.exe"));
        var clock = Stopwatch.StartNew();
        string request = action;
        string previous = "";
        while (true)
        {
            var reply = await session.SendAsync(request, side, amount, Cancellation);
            if (reply.Message != previous)
            {
                ShowYomiResult(action, label, side, reply.Message, reply.Waiting ? "Waiting for lock" : "");
                previous = reply.Message;
            }
            if (!watch || !reply.Waiting) return;
            if (clock.Elapsed >= TimeSpan.FromMinutes(1))
            {
                ShowYomiResult(action, label, side, "No locked move received within one minute. Use Read opponent move to check this decision again.", "Waiting for lock");
                return;
            }
            await Delay(1000);
            request = "mp-read";
        }
    }
    catch (Exception error) when (!Cancellation.IsCancellationRequested)
    {
        ShowYomiResult(action, label, side, error.Message, "Unavailable");
        throw;
    }
}
