#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
using System.Linq;

// Applies a whole set of potion buffs at once. Buff IDs are Terraria 1.4.6.1's own.
// Works on a server too, like drinking the potions.
int preset = Inputs.Choice<int>("preset", 0, new[] { 0, 1, 2, 3, 4, 5 },
    new[] { "Exploring (Spelunker, Shine, Night Owl, Hunter, Dangersense...)", "Boss fight (Ironskin, Regeneration, Endurance, Rage, Wrath...)",
        "Mining and building", "Fishing (Fishing, Sonar, Crate, Calm)", "Movement (Swiftness, Featherfall, Gills, Water Walking...)", "Everything" }, "Preset");
int minutes = Inputs.Choice<int>("minutes", 30, new[] { 5, 15, 30, 60 }, new[] { "5 minutes", "15 minutes", "30 minutes", "60 minutes" }, "Duration");

Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var main = game.Types.Main;
var me = game.Player;
if (main.gameMenu || main.netMode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
if (!me.active || me.dead)
    throw new InvalidOperationException("Wait until your character is alive.");

int[] exploring = { 9 /* Spelunker */, 11 /* Shine */, 12 /* Night Owl */, 17 /* Hunter */, 111 /* Dangersense */, 105 /* Heartreach */, 257 /* Lucky */ };
int[] boss = { 5 /* Ironskin */, 2 /* Regeneration */, 3 /* Swiftness */, 114 /* Endurance */, 115 /* Rage */, 117 /* Wrath */, 113 /* Lifeforce */, 116 /* Inferno */, 14 /* Thorns */, 207 /* Exquisitely Stuffed */, 16 /* Archery */, 7 /* Magic Power */, 6 /* Mana Regeneration */, 108 /* Titan */, 110 /* Summoning */, 105 /* Heartreach */ };
int[] building = { 104 /* Mining */, 107 /* Builder */, 11 /* Shine */, 12 /* Night Owl */, 9 /* Spelunker */ };
int[] fishing = { 121 /* Fishing */, 122 /* Sonar */, 123 /* Crate */, 106 /* Calm */ };
int[] movement = { 3 /* Swiftness */, 8 /* Featherfall */, 15 /* Water Walking */, 4 /* Gills */, 109 /* Flipper */, 1 /* Obsidian Skin */, 124 /* Warmth */ };
int[] chosen = preset switch
{
    0 => exploring, 1 => boss, 2 => building, 3 => fishing, 4 => movement,
    _ => exploring.Concat(boss).Concat(building).Concat(fishing).Concat(movement).Distinct().ToArray()
};
int ticks = minutes * 60 * 60;
foreach (int buff in chosen)
{
    Cancellation.ThrowIfCancellationRequested();
    me.AddBuff(buff, ticks, false);
}
Log($"Applied {chosen.Length} buffs for {minutes} minutes.");
