#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var me = game.Player;

var speed = Inputs.Slider<float>("speed", 2f, 1f, 5f, 0.1f);
var jump = Inputs.Slider<float>("jump_boost", 5f, 0f, 20f, 0.5f, "Jump boost");
var movement = me.After("ResetEffects");
movement.moveSpeed = speed;
movement.jumpSpeedBoost = jump;
movement.noFallDmg = true;
