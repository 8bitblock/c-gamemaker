#r "trainer-helper:88101183084363ae48fe011e158d54e3cc530716858b83d44e70f62f3af9589b"
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaBasicGame(Api);
game.Player.ClearAfter("ResetEffects", "tileRangeX");
game.Player.ClearAfter("ResetEffects", "tileRangeY");
