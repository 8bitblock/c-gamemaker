int percent = Inputs.Slider<int>("percent", 50, 0, 100, 1, "Main throttle (%)");
if (percent < 0 || percent > 100) throw new InvalidOperationException("Choose a throttle setting from 0 to 100 percent.");
RequireShip(true);
var controls = game.Types.FlightInputHandler.state ?? throw new InvalidOperationException("Flight inputs are unavailable.");
float target = percent / 100f;
controls.mainThrottle = target;
float actual = controls.mainThrottle;
if (!float.IsFinite(actual) || Math.Abs(actual - target) > 0.005f)
    throw new InvalidOperationException("The throttle changed again before confirmation. Check the active throttle input.");
ReportState("ksp.throttle", "Main throttle", FormattableString.Invariant($"{actual:P0}"), "Flight input");
