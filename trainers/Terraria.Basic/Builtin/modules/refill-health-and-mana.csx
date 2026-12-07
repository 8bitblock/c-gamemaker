#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
if (game.Types.Main.gameMenu || game.Types.Main.netMode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
var me = game.Player;
if (me.dead)
    throw new InvalidOperationException("Wait until your character is alive.");

int maxLife = me.statLifeMax2, maxMana = me.statManaMax2;
if (maxLife < 1 || maxMana < 0)
    throw new InvalidOperationException("The character's life or mana maximum is unavailable.");
me.statLife = maxLife;
me.statMana = maxMana;
ReportState("terraria.life", "Life", FormattableString.Invariant($"{me.statLife} / {maxLife}"), "Local player");
ReportState("terraria.mana", "Mana", FormattableString.Invariant($"{me.statMana} / {maxMana}"), "Local player");
