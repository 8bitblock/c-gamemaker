#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
using System.Globalization;
using System.Linq;

// Type an NPC or enemy name ("guide", "mimic", "gold bunny", "eye of cthulhu") or an NPC ID.
// Names and IDs are Terraria 1.4.6.1's own English NPC table. On a server a client can only
// release critters (bunnies, butterflies, fireflies...) and summon bosses that have a summoning item.
string query = Inputs.Text("npc", "Bunny", "NPC name or ID").Trim();
int amount = Inputs.Slider<int>("amount", 1, 1, 50, 1, "How many");
int place = Inputs.Choice<int>("where", 0, new[] { 0, 1 }, new[] { "At the mouse cursor", "Next to you" }, "Where");

Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var main = game.Types.Main;
var me = game.Player;
int mode = main.netMode;
if (main.gameMenu || mode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
if (!me.active || me.dead)
    throw new InvalidOperationException("Wait until your character is alive.");

const string Npcs = "1=Blue Slime|2=Demon Eye|3=Zombie|4=Eye of Cthulhu|5=Servant of Cthulhu|6=Eater of Souls|7=Devourer|8=Devourer|9=Devourer|10=Giant Worm|11=Giant Worm|12=Giant Worm|13=Eater of Worlds|14=Eater of Worlds|15=Eater of Worlds|16=Mother Slime|17=Merchant|18=Nurse|19=Arms Dealer|20=Dryad|21=Skeleton|22=Guide|23=Meteor Head|24=Fire Imp|25=Burning Sphere|26=Goblin Peon|27=Goblin Thief|28=Goblin Warrior|29=Goblin Sorcerer|30=Chaos Ball|31=Angry Bones|32=Dark Caster|33=Water Sphere|34=Cursed Skull|35=Skeletron|36=Skeletron|37=Old Man|38=Demolitionist|39=Bone Serpent|40=Bone Serpent|41=Bone Serpent|42=Hornet|43=Man Eater|44=Undead Miner|45=Tim|46=Bunny|47=Corrupt Bunny|48=Harpy|49=Cave Bat|50=King Slime|51=Jungle Bat|52=Doctor Bones|53=The Groom|54=Clothier|55=Goldfish|56=Snatcher|57=Corrupt Goldfish|58=Piranha|59=Lava Slime|60=Hellbat|61=Vulture|62=Demon|63=Blue Jellyfish|64=Pink Jellyfish|65=Shark|66=Voodoo Demon|67=Crab|68=Dungeon Guardian|69=Antlion|70=Spike Ball|71=Dungeon Slime|72=Blazing Wheel|73=Goblin Scout|74=Bird|75=Pixie|77=Armored Skeleton|78=Mummy|79=Dark Mummy|80=Light Mummy|81=Corrupt Slime|82=Wraith|83=Cursed Hammer|84=Enchanted Sword|85=Mimic|86=Unicorn|87=Wyvern|88=Wyvern|89=Wyvern|90=Wyvern|91=Wyvern|92=Wyvern|93=Giant Bat|94=Corruptor|95=Digger|96=Digger|97=Digger|98=World Feeder|99=World Feeder|100=World Feeder|101=Clinger|102=Angler Fish|103=Green Jellyfish|104=Werewolf|105=Bound Goblin|106=Bound Wizard|107=Goblin Tinkerer|108=Wizard|109=Clown|110=Skeleton Archer|111=Goblin Archer|112=Vile Spit|113=Wall of Flesh|114=Wall of Flesh|115=The Hungry|116=The Hungry|117=Leech|118=Leech|119=Leech|120=Chaos Elemental|121=Slimer|122=Gastropod|123=Bound Mechanic|124=Mechanic|125=Retinazer|126=Spazmatism|127=Skeletron Prime|128=Prime Cannon|129=Prime Saw|130=Prime Vice|131=Prime Laser|132=Zombie|133=Wandering Eye|134=The Destroyer|135=The Destroyer|136=The Destroyer|137=Illuminant Bat|138=Illuminant Slime|139=Probe|140=Possessed Armor|141=Toxic Sludge|142=Santa Claus|143=Snowman Gangsta|144=Mister Stabby|145=Snow Balla|147=Ice Slime|148=Penguin|149=Penguin|150=Ice Bat|151=Lava Bat|152=Giant Flying Fox|153=Giant Tortoise|154=Ice Tortoise|155=Wolf|156=Red Devil|157=Arapaima|158=Vampire|159=Vampire|160=Truffle|161=Frozen Zombie|162=Frankenstein|163=Black Recluse|164=Wall Creeper|165=Wall Creeper|166=Swamp Thing|167=Undead Viking|168=Corrupt Penguin|169=Ice Elemental|170=Pigron|171=Pigron|172=Rune Wizard|173=Crimera|174=Herpling|175=Angry Trapper|176=Moss Hornet|177=Derpling|178=Steampunker|179=Crimson Axe|180=Pigron|181=Face Monster|182=Floaty Gross|183=Crimslime|184=Spiked Ice Slime|185=Snow Flinx|186=Zombie|187=Zombie|188=Zombie|189=Zombie|190=Demon Eye|191=Demon Eye|192=Demon Eye|193=Demon Eye|194=Demon Eye|195=Lost Girl|196=Nymph|197=Armored Viking|198=Lihzahrd|199=Lihzahrd|200=Zombie|201=Skeleton|202=Skeleton|203=Skeleton|204=Spiked Jungle Slime|205=Moth|206=Icy Merman|207=Dye Trader|208=Party Girl|209=Cyborg|210=Bee|211=Bee|212=Pirate Deckhand|213=Pirate Corsair|214=Pirate Deadeye|215=Pirate Crossbower|216=Pirate Captain|217=Cochineal Beetle|218=Cyan Beetle|219=Lac Beetle|220=Sea Snail|221=Squid|222=Queen Bee|223=Raincoat Zombie|224=Flying Fish|225=Umbrella Slime|226=Flying Snake|227=Painter|228=Witch Doctor|229=Pirate|230=Goldfish|231=Hornet|232=Hornet|233=Hornet|234=Hornet|235=Hornet|236=Jungle Creeper|237=Jungle Creeper|238=Black Recluse|239=Blood Crawler|240=Blood Crawler|241=Blood Feeder|242=Blood Jelly|243=Ice Golem|244=Rainbow Slime|245=Golem|246=Golem Head|247=Golem Fist|248=Golem Fist|249=Golem Head|250=Angry Nimbus|251=Eyezor|252=Parrot|253=Reaper|254=Spore Zombie|255=Spore Zombie|256=Fungo Fish|257=Anomura Fungus|258=Mushi Ladybug|259=Fungi Bulb|260=Giant Fungi Bulb|261=Fungi Spore|262=Plantera|263=Plantera's Hook|264=Plantera's Tentacle|265=Spore|266=Brain of Cthulhu|267=Creeper|268=Ichor Sticker|269=Rusty Armored Bones|270=Rusty Armored Bones|271=Rusty Armored Bones|272=Rusty Armored Bones|273=Blue Armored Bones|274=Blue Armored Bones|275=Blue Armored Bones|276=Blue Armored Bones|277=Hell Armored Bones|278=Hell Armored Bones|279=Hell Armored Bones|280=Hell Armored Bones|281=Ragged Caster|282=Ragged Caster|283=Necromancer|284=Necromancer|285=Diabolist|286=Diabolist|287=Bone Lee|288=Dungeon Spirit|289=Giant Cursed Skull|290=Paladin|291=Skeleton Sniper|292=Tactical Skeleton|293=Skeleton Commando|294=Angry Bones|295=Angry Bones|296=Angry Bones|297=Blue Jay|298=Cardinal|299=Squirrel|300=Mouse|301=Raven|302=Slime|303=Bunny|304=Hoppin' Jack|305=Scarecrow|306=Scarecrow|307=Scarecrow|308=Scarecrow|309=Scarecrow|310=Scarecrow|311=Scarecrow|312=Scarecrow|313=Scarecrow|314=Scarecrow|315=Headless Horseman|316=Ghost|317=Demon Eye|318=Demon Eye|319=Zombie|320=Zombie|321=Zombie|322=Skeleton|323=Skeleton|324=Skeleton|325=Mourning Wood|326=Splinterling|327=Pumpking|328=Pumpking|329=Hellhound|330=Poltergeist|331=Zombie|332=Zombie|333=Slime|334=Slime|335=Slime|336=Slime|337=Bunny|338=Zombie Elf|339=Zombie Elf|340=Zombie Elf|341=Present Mimic|342=Gingerbread Man|343=Yeti|344=Everscream|345=Ice Queen|346=Santa-NK1|347=Elf Copter|348=Nutcracker|349=Nutcracker|350=Elf Archer|351=Krampus|352=Flocko|353=Stylist|354=Webbed Stylist|355=Firefly|356=Butterfly|357=Worm|358=Lightning Bug|359=Snail|360=Glowing Snail|361=Frog|362=Duck|363=Duck|364=Duck|365=Duck|366=Scorpion|367=Scorpion|368=Traveling Merchant|369=Angler|370=Duke Fishron|371=Detonating Bubble|372=Sharkron|373=Sharkron|374=Truffle Worm|375=Truffle Worm|376=Sleeping Angler|377=Grasshopper|378=Chattering Teeth Bomb|379=Cultist Archer|380=Cultist Archer|381=Brain Scrambler|382=Ray Gunner|383=Martian Officer|384=Bubble Shield|385=Gray Grunt|386=Martian Engineer|387=Tesla Turret|388=Martian Drone|389=Gigazapper|390=Scutlix Gunner|391=Scutlix|392=Martian Saucer|393=Martian Saucer Turret|394=Martian Saucer Cannon|395=Martian Saucer|396=Moon Lord|397=Moon Lord's Hand|398=Moon Lord's Core|399=Martian Probe|400=True Eye of Cthulhu|401=Moon Leech Clot|402=Milkyway Weaver|405=Star Cell|406=Mini Star Cell|407=Flow Invader|409=Twinkle Popper|410=Twinkle|411=Stargazer|412=Crawltipede|413=Crawltipede|414=Crawltipede|415=Drakomire|416=Drakomire Rider|417=Sroller|418=Corite|419=Selenian|420=Nebula Floater|421=Brain Suckler|422=Vortex Pillar|423=Evolution Beast|424=Predictor|425=Storm Diver|426=Alien Queen|427=Alien Hornet|428=Alien Larva|429=Vortexian|430=Zombie|431=Frozen Zombie|432=Zombie|433=Zombie|434=Zombie|435=Zombie|436=Zombie|437=Mysterious Tablet|438=Lunatic Devotee|439=Lunatic Cultist|440=Lunatic Cultist|441=Tax Collector|442=Gold Bird|443=Gold Bunny|444=Gold Butterfly|445=Gold Frog|446=Gold Grasshopper|447=Gold Mouse|448=Gold Worm|449=Skeleton|450=Skeleton|451=Skeleton|452=Skeleton|453=Skeleton Merchant|454=Phantasm Dragon|455=Phantasm Dragon|456=Phantasm Dragon|457=Phantasm Dragon|458=Phantasm Dragon|459=Phantasm Dragon|460=Butcher|461=Creature from the Deep|462=Fritz|463=Nailhead|464=Vicious Bunny|465=Vicious Goldfish|466=Psycho|467=Deadly Sphere|468=Dr. Man Fly|469=The Possessed|470=Vicious Penguin|471=Goblin Warlock|472=Shadowflame Apparition|473=Corrupt Mimic|474=Crimson Mimic|475=Hallowed Mimic|476=Jungle Mimic|477=Mothron|478=Mothron Egg|479=Baby Mothron|480=Medusa|481=Hoplite|482=Granite Golem|483=Granite Elemental|484=Enchanted Nightcrawler|485=Grubby|486=Sluggy|487=Buggy|488=Target Dummy|489=Blood Zombie|490=Drippler|491=Flying Dutchman|492=Dutchman Cannon|493=Stardust Pillar|494=Crawdad|495=Crawdad|496=Giant Shelly|497=Giant Shelly|498=Salamander|499=Salamander|500=Salamander|501=Salamander|502=Salamander|503=Salamander|504=Salamander|505=Salamander|506=Salamander|507=Nebula Pillar|508=Giant Antlion Charger|509=Giant Antlion Swarmer|510=Dune Splicer|511=Dune Splicer|512=Dune Splicer|513=Tomb Crawler|514=Tomb Crawler|515=Tomb Crawler|516=Solar Flare|517=Solar Pillar|518=Drakanian|519=Solar Fragment|520=Martian Walker|521=Ancient Vision|522=Ancient Light|523=Ancient Doom|524=Ghoul|525=Vile Ghoul|526=Tainted Ghoul|527=Dreamer Ghoul|528=Lamia|529=Lamia|530=Sand Poacher|531=Sand Poacher|532=Basilisk|533=Desert Spirit|534=Tortured Soul|535=Spiked Slime|536=The Bride|537=Sand Slime|538=Red Squirrel|539=Gold Squirrel|540=Bunny|541=Sand Elemental|542=Sand Shark|543=Bone Biter|544=Flesh Reaver|545=Crystal Thresher|546=Angry Tumbler|547=???|548=Eternia Crystal|549=Mysterious Portal|550=Tavernkeep|551=Betsy|552=Etherian Goblin|553={$NPCName.DD2GoblinT1}|554={$NPCName.DD2GoblinT1}|555=Etherian Goblin Bomber|556={$NPCName.DD2GoblinBomberT1}|557={$NPCName.DD2GoblinBomberT1}|558=Etherian Wyvern|559={$NPCName.DD2WyvernT1}|560={$NPCName.DD2WyvernT1}|561=Etherian Javelin Thrower|562={$NPCName.DD2JavelinstT1}|563={$NPCName.DD2JavelinstT1}|564=Dark Mage|565={$NPCName.DD2DarkMageT1}|566=Old One's Skeleton|567={$NPCName.DD2SkeletonT1}|568=Wither Beast|569={$NPCName.DD2WitherBeastT2}|570=Drakin|571={$NPCName.DD2DrakinT2}|572=Kobold|573={$NPCName.DD2KoboldWalkerT2}|574=Kobold Glider|575={$NPCName.DD2KoboldFlyerT2}|576=Ogre|577={$NPCName.DD2OgreT2}|578=Etherian Lightning Bug|579=Unconscious Man|580=Antlion Charger|581=Antlion Swarmer|582=Antlion Larva|583=Pink Fairy|584=Green Fairy|585=Blue Fairy|586=Zombie Merman|587=Wandering Eye Fish|588=Golfer|589=Golfer|590=Zombie|591=Zombie|592=Gold Goldfish|593=Gold Goldfish|594=Windy Balloon|595=Dragonfly|596=Dragonfly|597=Dragonfly|598=Dragonfly|599=Dragonfly|600=Dragonfly|601=Gold Dragonfly|602=Seagull|603=Seagull|604=Ladybug|605=Gold Ladybug|606=Maggot|607=Pupfish|608=Grebe|609=Grebe|610=Rat|611=Owl|612=Water Strider|613=Gold Water Strider|614=Explosive Bunny|615=Dolphin|616=Turtle|617=Jungle Turtle|618=Dreadnautilus|619=Blood Squid|620=Hemogoblin Shark|621=Blood Eel|622=Blood Eel|623=Blood Eel|624=Gnome|625=Sea Turtle|626=Seahorse|627=Gold Seahorse|628=Angry Dandelion|629=Ice Mimic|630=Blood Mummy|631=Rock Golem|632=Maggot Zombie|633=Zoologist|634=Spore Bat|635=Spore Skeleton|636=Empress of Light|637=Cat|638=Dog|639=Amethyst Squirrel|640=Topaz Squirrel|641=Sapphire Squirrel|642=Emerald Squirrel|643=Ruby Squirrel|644=Diamond Squirrel|645=Amber Squirrel|646=Amethyst Bunny|647=Topaz Bunny|648=Sapphire Bunny|649=Emerald Bunny|650=Ruby Bunny|651=Diamond Bunny|652=Amber Bunny|653=Hell Butterfly|654=Lavafly|655=Magma Snail|656=Bunny|657=Queen Slime|658=Crystal Slime|659=Bouncy Slime|660=Heavenly Slime|661=Prismatic Lacewing|662=Pirate's Curse|663=Princess|664=The Torch God|665={$NPCName.ChaosBall}|666={$NPCName.VileSpit}|667=Golden Slime|668=Deerclops|669=Stinkbug|670=Nerdy Slime|671=Scarlet Macaw|672=Blue Macaw|673=Toucan|674=Yellow Cockatiel|675=Gray Cockatiel|676=Shimmer Slime|677=Faeling|678=Cool Slime|679=Elder Slime|680=Clumsy Slime|681=Diva Slime|682=Surly Slime|683=Mystic Slime|684=Squire Slime|685=Old Shaking Chest|686=Clumsy Balloon Slime|687=Mystic Frog|688=Pufferfish|689=Owl|690=Statue|691=Moss Zombie|692=Orca|693=Librarian Skeleton|694=Water Bolt Mimic|695={$ItemName.PalworldMinionCattiva}|696={$ItemName.PalworldMinionFoxsparks}";
string Key(string text) => new string(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
var table = Npcs.Split('|').Select(entry =>
{
    int split = entry.IndexOf('=');
    return (Id: int.Parse(entry.Substring(0, split), CultureInfo.InvariantCulture), Name: entry.Substring(split + 1));
}).ToArray();

int type;
if (int.TryParse(query, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number)) type = number;
else
{
    string wanted = Key(query);
    if (wanted.Length == 0)
        throw new InvalidOperationException("Type an NPC name, such as Guide or Mimic, or an NPC ID.");
    var exact = table.Where(item => Key(item.Name) == wanted).ToArray();
    var matches = exact.Length > 0 ? exact : table.Where(item => Key(item.Name).Contains(wanted)).ToArray();
    if (matches.Length == 0)
        throw new InvalidOperationException($"No NPC is called \"{query}\". Try part of its name, or its NPC ID.");
    if (matches.Select(item => item.Name).Distinct().Count() > 1)
        throw new InvalidOperationException($"\"{query}\" matches {matches.Length} NPCs: " +
            string.Join(", ", matches.Take(10).Select(item => $"{item.Name} ({item.Id})")) + (matches.Length > 10 ? ", ..." : "") +
            ". Type more of the name, or use one of these IDs.");
    type = matches[0].Id;
}
int npcCount = game.Types.NPCID.Count;
if (type <= 0 || type >= npcCount)
    throw new InvalidOperationException($"NPC IDs run from 1 to {npcCount - 1}.");

// NewNPC stands the NPC on the given point: X is its centre, Y its feet.
float x, y;
if (place == 0)
{
    var mouse = main.get_MouseWorld();
    x = mouse.X; y = mouse.Y;
}
else
{
    var position = me.position;
    x = position.X + me.width / 2f + 48f * me.direction;
    y = position.Y + me.height;
}
if (x < 32f || y < 32f || x > main.maxTilesX * 16f - 32f || y > main.maxTilesY * 16f - 32f)
    throw new InvalidOperationException("That spot is outside the world.");

var npc = game.Types.NPC;
string name = game.Types.Lang.GetNPCNameValue(type);
int spawned = 0;
if (mode == 1)
{
    // The server's own list of bosses a client may summon (NPCID.Sets.MPAllowedEnemies).
    int[] summonable = { 4, 13, 50, 125, 126, 127, 134, 222, 245, 266, 370, 657, 668 };
    var catchable = main.npcCatchable.Page(type, 1);
    if (catchable.Count == 1 && catchable[0])
    {
        // Releasing a caught critter: the server spawns it where you let it go.
        for (int i = 0; i < amount; i++)
        {
            Cancellation.ThrowIfCancellationRequested();
            npc.ReleaseNPC((int)x + (i % 5 - 2) * 12, (int)y, type, 0, me.whoAmI);
            spawned++;
        }
        Log($"Asked the server to release {spawned} x {name}.");
    }
    else if (summonable.Contains(type))
    {
        if (npc.AnyNPCs(type))
            throw new InvalidOperationException(name + " is already alive. The server only allows one at a time.");
        game.Types.NetMessage.SendData(61, -1, -1, null, me.whoAmI, type, 0, 0, 0, 0, 0);
        spawned = 1;
        Log($"Asked the server to summon {name} near you.");
    }
    else
        throw new InvalidOperationException($"Servers don't let a client spawn {name}. On a server you can release critters and summon bosses; spawn anything in single-player.");
}
else
{
    var source = npc.GetSpawnSourceForNaturalSpawn();
    for (int i = 0; i < amount; i++)
    {
        Cancellation.ThrowIfCancellationRequested();
        // Spread a group a little so they do not stack on one pixel.
        int slot = npc.NewNPC(source, (int)x + (i % 5 - 2) * 12, (int)y, type, 0, 0f, 0f, 0f, 0f, 255);
        if (slot >= 0 && slot < main.maxNPCs) spawned++;
    }
    if (spawned == 0)
        throw new InvalidOperationException($"Terraria did not spawn {name}: every NPC slot may be in use.");
    Log($"Spawned {spawned} x {name} (NPC {type}).");
}
ReportState("terraria.npc", "Last NPC spawned", $"{spawned} x {name}", "NPC " + type);
