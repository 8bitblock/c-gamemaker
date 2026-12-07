#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var me = game.Player;

me.ClearAfter("ResetEffects", "wingTime");
var main = game.Types.Main;
bool HasCharacter() => !main.gameMenu && main.netMode is 0 or 1 &&
    main.myPlayer is >= 0 and < 255 && me.active;
try
{
    if (HasCharacter()) me.wingTime = Math.Max(0f, Math.Min(me.wingTime, (float)me.wingTimeMax));
}
catch (InvalidOperationException) when (!HasCharacter())
{
    // The hook is clear even if the character left during the restore.
}
