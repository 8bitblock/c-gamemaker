// Run from Electron Trainer Maker or Trainer Launcher after attaching a game.
// The 1280 x 720 drawing viewport scales to the game's current client area.
// This example refreshes for about ten seconds, then clears automatically.
try
{
    for (int frame = 0; frame < 200; frame++)
    {
        Cancellation.ThrowIfCancellationRequested();
        Draw.BeginFrame(1280, 720);
        Draw.Line(600, 360, 680, 360, "#FFFFFF", 2);
        Draw.Line(640, 320, 640, 400, "#FFFFFF", 2);
        Draw.Box(460, 200, 360, 320, "#46E6A0", 2);
        Draw.Circle(640, 360, 90, "#FFCE56", 2);
        Draw.Box(24, 24, 360, 48, "#142036CC", filled: true);
        Draw.Text(40, 38, "Trainer Studio drawing demo", "#FFFFFF", 20);
        Draw.Present();
        await Delay(50);
    }
}
finally
{
    // Stop/cancellation also clears the overlay in the host.
    if (!Cancellation.IsCancellationRequested) Draw.Clear();
}
