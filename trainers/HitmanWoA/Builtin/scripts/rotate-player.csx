#load "../support/require-transform.csx"
double degrees = Inputs.Number<double>("degrees", 0, "Facing change around world Z (-180 to 180 degrees)");
if (!double.IsFinite(degrees) || Math.Abs(degrees) > 180 || degrees == 0)
    throw new InvalidOperationException("Choose a nonzero facing change from -180 to 180 degrees.");
var player = game.Player.Inspect();
var transform = RequireTransform(player);
var entity = game.Entities.Get(player);
// HITMAN uses Z as vertical. The native transform codec exposes its Z rotation as
// Roll; its Yaw component rotates about world Y and would tilt the player instead.
double facing = Math.IEEERemainder(transform.Rotation.Roll + degrees * Math.PI / 180.0, Math.PI * 2);
entity.Transform = transform with { Rotation = transform.Rotation with { Roll = facing } };
var actual = entity.Transform.Rotation;
ReportState("hitman.facing", "Player facing (world Z)", FormattableString.Invariant($"{actual.Roll * 180 / Math.PI:0.##} degrees"), "Current mission");
Log("The engine accepted the facing change around world Z. Player input can change facing immediately.");
