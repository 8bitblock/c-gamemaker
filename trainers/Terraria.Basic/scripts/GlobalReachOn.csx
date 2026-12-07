#r "trainer-helper:88101183084363ae48fe011e158d54e3cc530716858b83d44e70f62f3af9589b"
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaBasicGame(Api);
var amount = Inputs.Slider<int>("amount", 5, 5, 100, 1);
var reach = game.Player.After("ResetEffects");
reach.tileRangeX = 5 + amount;
reach.tileRangeY = 3 + amount;
