int range = Inputs.Slider<int>("range", 75, 5, 200, 5, "Maximum distance (m)");

// One read per frame gives us NPC positions projected by the mission camera.
const string property = "trainer.NpcEsp";
var request = new GlacierRequest(GlacierOperation.GetEntity, "HITMAN3.exe", "{{TARGET_SHA256}}",
    new GlacierEntitySelector(GlacierEntityKind.Player), Property: property, Count: 32);
bool waitingForCamera = false;

try
{
    while (!Cancellation.IsCancellationRequested)
    {
        var sample = Api.Glacier(request);
        var player = sample.Entity;
        if (sample.Ready && sample.Confirmed && player == null)
        {
            if (!waitingForCamera) { Draw.Clear(); Log(sample.Message); }
            waitingForCamera = true;
            await Delay(250);
            continue;
        }
        if (player == null || !player.Properties.TryGetValue(property, out var esp) || esp.Type != "NpcEsp")
            throw new InvalidOperationException("NPC ESP needs a loaded mission and the updated HITMAN runtime.");
        if (esp.Data.TryGetProperty("waiting", out var reason))
        {
            if (!waitingForCamera) { Draw.Clear(); Log(reason.GetString()); }
            waitingForCamera = true;
            await Delay(200);
            continue;
        }
        waitingForCamera = false;

        // Convert normalized, top-left coordinates to the pixel space used by Draw.
        const double height = 720;
        double width = height * esp.Data.GetProperty("aspect").GetDouble();
        double viewLeft = 0, viewRight = width, viewTop = 0, viewBottom = height;
        if (esp.Data.TryGetProperty("viewport", out var viewport))
        {
            viewLeft = width * viewport.GetProperty("left").GetDouble();
            viewRight = width * viewport.GetProperty("right").GetDouble();
            viewTop = height * viewport.GetProperty("top").GetDouble();
            viewBottom = height * viewport.GetProperty("bottom").GetDouble();
        }
        Draw.BeginFrame(width, height);
        foreach (var npc in esp.Data.GetProperty("markers").EnumerateArray())
        {
            double distance = npc.GetProperty("distance").GetDouble();
            if (distance > range) continue;
            double feetX = npc.GetProperty("x").GetDouble() * width;
            double feetY = npc.GetProperty("y").GetDouble() * height;
            double headX = npc.GetProperty("headX").GetDouble() * width;
            double headY = npc.GetProperty("headY").GetDouble() * height;

            // The upper point estimates standing height. Clip the box to the screen edges.
            double halfWidth = Math.Max(3, Math.Abs(feetY - headY) * 0.18);
            double left = Math.Max(viewLeft, Math.Min(feetX, headX) - halfWidth);
            double right = Math.Min(viewRight, Math.Max(feetX, headX) + halfWidth);
            double top = Math.Max(viewTop, Math.Min(headY, feetY));
            double bottom = Math.Min(viewBottom, Math.Max(headY, feetY));
            if (right <= left || bottom <= top) continue;
            Draw.Box(left, top, right - left, bottom - top, "#14221F", 4);
            Draw.Box(left, top, right - left, bottom - top, "#7AF2B8", 2);
            Draw.Text(Math.Clamp(left, viewLeft, Math.Max(viewLeft, viewRight - 50)), Math.Max(viewTop, top - 18),
                $"{distance:0} m", "#FFFFFF", 15);
        }
        Draw.Present(350); // Replaces the previous frame, including when no NPCs are in range.
        await Delay(100);
    }
}
finally
{
    // The host clears a cancelled run. Clear explicitly if the read or renderer failed.
    if (!Cancellation.IsCancellationRequested) Draw.Clear();
}
