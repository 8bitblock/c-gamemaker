#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
// Kills every hostile NPC in the world with normal, loot-dropping hits. Town NPCs, critters and
// invulnerable NPCs are left alone. On a server each hit is a regular weapon hit packet, which carries at
// most 32,767 damage, so tough enemies and bosses take several. Checks every NPC slot, so it takes a few seconds.
bool bosses = Inputs.Toggle("bosses", true, "Include bosses");

Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var main = game.Types.Main;
int mode = main.netMode;
if (main.gameMenu || mode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
if (mode == 1 && !game.Player.active)
    throw new InvalidOperationException("Wait until your character is in the world.");

int slots = main.maxNPCs, killed = 0, skippedBosses = 0, survived = 0;
var npcs = main.npc;
for (int offset = 0; offset < slots; offset += 64)
{
    Cancellation.ThrowIfCancellationRequested();
    foreach (var npc in npcs.Page(offset, Math.Min(64, slots - offset)))
    {
        Cancellation.ThrowIfCancellationRequested();
        if (npc is null || !npc.active || npc.friendly || npc.townNPC || npc.dontTakeDamage) continue;
        int lifeMax = npc.lifeMax;
        if (lifeMax <= 5) continue; // critters
        if (npc.boss && !bosses) { skippedBosses++; continue; }
        if (mode == 0)
        {
            // Enough damage to get through any defense, capped so it cannot overflow.
            npc.StrikeNPCNoInteraction((int)Math.Min(int.MaxValue / 4, (long)lifeMax * 4 + 10000), 0f, 0);
            killed++;
            continue;
        }
        // Your own hit, sent to the server like a weapon hit. Repeat until this client sees it die.
        int hits = 0;
        while (hits < 40 && npc.active && npc.life > 0)
        {
            Cancellation.ThrowIfCancellationRequested();
            npc.StrikeNPC(32767, 0f, 0, false, false, -1);
            hits++;
        }
        if (npc.active && npc.life > 0) survived++; else killed++;
    }
}
string result = killed == 0 && survived == 0 ? "No hostile NPCs were found." : $"Struck down {killed} hostile NPC(s)." +
    (survived > 0 ? $" {survived} survived 40 hits; run it again." : "") + (skippedBosses > 0 ? $" Left {skippedBosses} boss part(s) alone." : "");
Log(result);
ReportState("terraria.killAll", "Last enemy clear", killed + " killed", mode == 1 ? "Server" : "World");
