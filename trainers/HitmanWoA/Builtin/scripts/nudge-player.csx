#load "../support/require-transform.csx"
#load "../support/move-player.csx"
double x = Inputs.Number<double>("x", 0, "World X offset (-20 to 20)");
double y = Inputs.Number<double>("y", 0, "World Y offset (-20 to 20)");
double z = Inputs.Number<double>("z", 0, "World Z offset (-20 to 20)");
if (!new[] { x, y, z }.All(value => double.IsFinite(value) && Math.Abs(value) <= 20))
    throw new InvalidOperationException("Choose offsets from -20 to 20 game units on each world axis.");
if (x == 0 && y == 0 && z == 0) throw new InvalidOperationException("Enter at least one nonzero offset.");
var player = game.Player.Inspect();
var position = RequireTransform(player).Position;
MovePlayer(player, new GlacierVector3(position.X + x, position.Y + y, position.Z + z));
