// Keep your generated helper's #r line and `var game = new ...Game(Api);`
// above this block. Requires Camera.get_main, WorldToScreenPoint and pixel
// dimensions in Helper inspector. It does not discover a camera for other engines.
// This sample assumes one camera covering the whole game client, with Unity's
// bottom-left screen origin and positive Z in front of the camera.
for (int frame = 0; frame < 200; frame++)
{
    Cancellation.ThrowIfCancellationRequested();
    var camera = game.Types.Camera.get_main();
    if (camera == null) { Draw.Clear(); await Delay(100); continue; }
    int width = camera.get_pixelWidth(), height = camera.get_pixelHeight();
    if (width <= 0 || height <= 0) { Draw.Clear(); await Delay(100); continue; }

    Draw.BeginFrame(width, height);
    // Replace the world origin with a verified world position from your helper.
    var projected = camera.WorldToScreenPoint(new GameVector3(0, 0, 0));
    var point = Draw.FromWorldToScreen(projected.X, projected.Y, projected.Z, height);
    if (point is { } p && p.X >= 0 && p.X <= width && p.Y >= 0 && p.Y <= height)
    {
        Draw.Circle(p.X, p.Y, 8, "#46E6A0", 2);
        Draw.Text(p.X + 12, p.Y - 8, "World origin", "#FFFFFF", 16);
    }
    Draw.Present();
    await Delay(100); // Helper calls can be slower than rendering; sample conservatively.
}
