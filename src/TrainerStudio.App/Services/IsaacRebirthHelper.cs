using System.Text;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>
/// Identity of the analyzed The Binding of Isaac: Rebirth executable (Steam app 250900, build 26836484).
/// The offsets in <see cref="IsaacRebirthHelper"/> were read from this build's code; other builds use the general route.
/// </summary>
public static class IsaacRebirthBuild
{
    public const string Module = "isaac-ng.exe";
    public const string Sha256 = "527A575957B20371BB1A03D5983F1C5417728FC554649069131B3B72F3764597";
    public const uint ImageSize = 0x2A2000;
    public const string SteamBuild = "26836484";
    private const string PlayerTypeName = ".?AVEntity_Player@@";

    /// <summary>The exact analyzed build. Matching identity does not prove that a run is loaded.</summary>
    public static bool Matches(NativeBinarySnapshot binary) =>
        binary.Architecture == NativeArchitecture.X86 && binary.ImageSize == ImageSize &&
        binary.Module.Equals(Module, StringComparison.OrdinalIgnoreCase) && binary.Sha256.Equals(Sha256, StringComparison.OrdinalIgnoreCase);

    /// <summary>An Isaac-family executable that is not the analyzed build (another update, Afterbirth or Repentance).</summary>
    public static bool LooksLikeIsaac(NativeBinarySnapshot binary) =>
        binary.Module.Equals(Module, StringComparison.OrdinalIgnoreCase) &&
        ((binary.TypeNames ?? []).Concat(binary.Strings).Any(value => value.Text == PlayerTypeName));
}

/// <summary>
/// Generates the typed Binding of Isaac: Rebirth API that general native helpers add for <see cref="IsaacRebirthBuild"/>.
/// The generated code uses only brokered reads and writes of layouts taken from the game's own code: the Game global,
/// the player manager vector, Entity_Player fields, the item config tables and the stat cache flags. No game function is called.
/// </summary>
internal static class IsaacRebirthHelper
{
    internal sealed record Extension(string Constructor, string GameMembers, string Types, IReadOnlyList<RuntimeMemberIndex> Members,
        IReadOnlyList<string> Notes, string AccessInstructions, string PlayerPath, string Readme, int PlayerValueCount, int MethodCount);

    internal const string Summary = "Binding of Isaac: Rebirth player, items and stats (memory layouts of Steam build " + IsaacRebirthBuild.SteamBuild + ")";

    private sealed record Value(string Name, string Type, string Description, bool Writable = true);

    private static readonly Value[] PlayerValues =
    [
        new("Coins", "int", "Coins (0–99)."),
        new("Bombs", "int", "Bombs (0–99)."),
        new("Keys", "int", "Keys (0–99)."),
        new("HasGoldenKey", "bool", "Whether the player holds the golden key."),
        new("MaxHearts", "int", "Red heart containers in half hearts (even, 0–24 together with soul hearts). Lowering it trims red and soul hearts the way the game does."),
        new("Hearts", "int", "Filled red hearts in half hearts (0 to MaxHearts)."),
        new("SoulHearts", "int", "Soul and black hearts in half hearts (MaxHearts + SoulHearts ≤ 24)."),
        new("BlackHeartMask", "uint", "Bit n marks the n-th full soul heart as a black heart."),
        new("EternalHearts", "int", "Eternal heart (0 or 1)."),
        new("Damage", "float", "Tear damage. The game recalculates it when items or stats change; write again or loop to keep a value."),
        new("FireDelay", "int", "Frames between shots (MaxFireDelay, 1–1000). Lower is faster. Recalculated by the game like Damage."),
        new("ShotSpeed", "float", "Shot speed (0.1–10). Recalculated by the game like Damage."),
        new("Range", "float", "Range as a positive tear height (default 23.75, minimum 7). Recalculated by the game like Damage."),
        new("Speed", "float", "Movement speed (0.1–2, the game's cap). Recalculated by the game like Damage."),
        new("Luck", "float", "Luck (−100 to 100). Recalculated by the game like Damage."),
        new("CanFly", "bool", "Flight. Recalculated by the game like Damage."),
        new("ActiveItem", "int", "Collectible ID of the active (spacebar) item, 0 for none. Only active collectibles are accepted; the HUD reloads its icon."),
        new("ActiveCharge", "int", "Charge of the active item (0 to its maximum charges)."),
        new("BatteryCharge", "int", "Extra charge stored by The Battery (0 to the active item's maximum charges)."),
        new("Trinket", "int", "Trinket ID in the first slot (0 for none)."),
        new("SecondTrinket", "int", "Trinket ID in the second slot, which the game uses with Mom's Purse (0 for none)."),
        new("InvincibilityFrames", "int", "Remaining damage-immunity frames. Damage is ignored while it is above 0; keep writing it in a loop for invincibility."),
        new("Character", "int", "Player type: 0 Isaac, 1 Magdalene, 2 Cain, 3 Judas, 4 ???, 5 Eve, 6 Samson, 7 Azazel, 8 Lazarus, 9 Eden, 10 The Lost, 11 Lazarus Risen, 12 Black Judas.", false),
        new("CharacterName", "string", "Name of the current player type.", false),
        new("PocketItem", "int", "Card ID or pill color in the pocket slot (0 when empty). PocketIsCard tells which.", false),
        new("PocketIsCard", "bool", "True when the pocket slot holds a card, false for a pill.", false),
        new("IsCoopBaby", "bool", "True for a co-op baby, which the game limits to 12 half hearts.", false),
        new("Exists", "bool", "Whether this player is currently loaded. Never throws for a missing run or player.", false),
    ];

    private sealed record Method(string Owner, string Path, string Signature, string Name, string Description);

    internal static Extension Create(string prefix, string module)
    {
        string P = prefix;
        var members = new List<RuntimeMemberIndex>();
        void Add(string owner, string path, string name, string signature, string reason, string kind, string? helperType = null) =>
            members.Add(new(owner, name, signature, true, reason, module, Kind: kind,
                HelperSignature: InsertPath(signature, name, path), HelperName: path + "." + name, HelperType: helperType));

        Add(P + "Game", "game", "Player", P + "Player Player { get; }", "Player 1 in the current run. Every access finds the player again and checks its type before reading or writing.", "Object", P + "Player");
        Add(P + "Game", "game", "Items", P + "Items Items { get; }", "Collectible, trinket and card names read from the running game's item config.", "Object", P + "Items");
        Add(P + "Game", "game", "Floor", "int Floor { get; }", "Current floor number (1–2 Basement, 3–4 Caves, 5–6 Depths, 7–8 Womb, 9 Sheol/Cathedral, 10 Dark Room/Chest). Read-only.", "Field");
        Add(P + "Game", "game", "IsRunActive", "bool IsRunActive { get; }", "Whether a run with a loaded player is in memory. Never throws for a missing run.", "Field");
        Add(P + "Game", "game", "PlayerCount", "int PlayerCount { get; }", "Number of loaded players, including co-op babies.", "Field");
        Add(P + "Game", "game", "GetPlayer", P + "Player GetPlayer(int index)", "A player by index (0 is player 1, up to 3 for co-op babies).", "Method", P + "Player");
        Add(P + "Game", "game", "ReadPlayer", P + "PlayerSnapshot ReadPlayer(int index = 0)", "Reads every player value in one pass from a single resolved player.", "Method", P + "PlayerSnapshot");
        Add(P + "Game", "game", "TryReadPlayer", "bool TryReadPlayer(out " + P + "PlayerSnapshot? player, out string? reason, int index = 0)",
            "Reads a snapshot, or explains that no run or player is loaded. Broker and build failures still throw.", "Method");
        foreach (var value in PlayerValues)
            Add(P + "Player", "game.Player", value.Name, value.Type + " " + value.Name + (value.Writable ? " { get; set; }" : " { get; }"),
                value.Description + (value.Writable ? " Values outside the allowed range are refused before writing." : " Read-only."), "Field");
        var methods = new Method[]
        {
            new(P + "Player", "game.Player", "int AddCoins(int amount)", "AddCoins", "Adds coins and clamps to 0–99 like the game. Returns the new count."),
            new(P + "Player", "game.Player", "int AddBombs(int amount)", "AddBombs", "Adds bombs and clamps to 0–99. Returns the new count."),
            new(P + "Player", "game.Player", "int AddKeys(int amount)", "AddKeys", "Adds keys and clamps to 0–99. Returns the new count."),
            new(P + "Player", "game.Player", "int FullHeal()", "FullHeal", "Fills every red heart container. Returns Hearts."),
            new(P + "Player", "game.Player", "void GiveActiveItem(int collectibleId, bool fullCharge = true)", "GiveActiveItem", "Replaces the active item with an active collectible and optionally fills its charge."),
            new(P + "Player", "game.Player", "int ChargeActiveItem()", "ChargeActiveItem", "Fills the active item's charge. Returns the charge."),
            new(P + "Player", "game.Player", "void GiveCard(int cardId)", "GiveCard", "Puts a card in the pocket slot, replacing what is there (use game.Items.FindCardId)."),
            new(P + "Player", "game.Player", "void GivePill(int pillColor)", "GivePill", "Puts a pill of color 1–9 in the pocket slot. Each run maps colors to different effects."),
            new(P + "Player", "game.Player", "void ClearPocket()", "ClearPocket", "Empties the pocket slot."),
            new(P + "Player", "game.Player", "int GetCollectibleCount(int collectibleId)", "GetCollectibleCount", "How many copies of a collectible the player owns (as the game counts them for item effects)."),
            new(P + "Player", "game.Player", "int SetCollectibleCount(int collectibleId, int count)", "SetCollectibleCount", "Sets an owned-collectible count (0–99) and asks the game to recalculate stats. Effects that depend on the count apply; pickup bonuses (such as health ups), costumes and the active slot do not. Returns the count."),
            new(P + "Player", "game.Player", "IReadOnlyList<" + P + "OwnedItem> OwnedCollectibles()", "OwnedCollectibles", "Collectibles with a count above zero."),
            new(P + "Player", "game.Player", "void RequestStatsRefresh()", "RequestStatsRefresh", "Asks the game to recalculate every stat on the player's next update, exactly as it does after an item pickup."),
            new(P + "Player", "game.Player", "Task<bool> RefreshStatsAsync(int timeoutMs = 1000)", "RefreshStatsAsync", "Requests a stat recalculation and waits until the game has done it. Returns false while the game is paused."),
            new(P + "Player", "game.Player", P + "PlayerSnapshot Read()", "Read", "Reads every value of this player in one pass."),
            new(P + "Items", "game.Items", P + "ItemInfo? Collectible(int id)", "Collectible", "Name, description, kind and maximum charges of a collectible (1–346), or null for an unused ID."),
            new(P + "Items", "game.Items", P + "ItemInfo? Trinket(int id)", "Trinket", "Name and description of a trinket (1–61), or null."),
            new(P + "Items", "game.Items", P + "ItemInfo? Card(int id)", "Card", "Name and description of a card or rune (1–40), or null."),
            new(P + "Items", "game.Items", "IReadOnlyList<" + P + "ItemInfo> FindCollectibles(string query = \"\", int count = 20)", "FindCollectibles", "Collectibles whose name contains every word of the query, ignoring case."),
            new(P + "Items", "game.Items", "IReadOnlyList<" + P + "ItemInfo> FindTrinkets(string query = \"\", int count = 20)", "FindTrinkets", "Trinkets whose name contains every word of the query."),
            new(P + "Items", "game.Items", "IReadOnlyList<" + P + "ItemInfo> FindCards(string query = \"\", int count = 20)", "FindCards", "Cards and runes whose name contains every word of the query."),
            new(P + "Items", "game.Items", "int FindCollectibleId(string name)", "FindCollectibleId", "The ID of the collectible with this exact name (ignoring case) or the only partial match. Throws when the name is missing or ambiguous."),
            new(P + "Items", "game.Items", "int FindTrinketId(string name)", "FindTrinketId", "Trinket ID by exact or unique partial name."),
            new(P + "Items", "game.Items", "int FindCardId(string name)", "FindCardId", "Card ID by exact or unique partial name, such as \"The Fool\" or \"Joker\"."),
        };
        foreach (var method in methods) Add(method.Owner, method.Path, method.Name, method.Signature, method.Description, "Method");

        var notes = new List<string>
        {
            "Binding of Isaac: Rebirth (Steam build " + IsaacRebirthBuild.SteamBuild + ", isaac-ng.exe SHA-256 " + IsaacRebirthBuild.Sha256[..12] + "…): game.Player, game.Items and game.Floor read and change the live run. Type game.Player. in a script to see every value.",
            "Values come from layouts read out of this build's own code: the Game global, the player manager, Entity_Player fields and the item config. Each access finds the player again and checks its type, so menus and loading screens report \"no run\" instead of touching another object.",
            "Nothing is injected and no game function is called. Writes change memory directly: pickup and heart values follow the game's limits, while Damage, FireDelay, ShotSpeed, Range, Speed, Luck and CanFly are recalculated by the game when items or stats change, so write them again or in a loop to keep them.",
            "Other Isaac builds (a game update, Afterbirth, Afterbirth+ or Repentance) have different layouts and get the general memory helper instead.",
        };
        string access = "Attach Maker to isaac-ng.exe while a run is in progress. game.Player reads and writes the running game's memory through Maker's broker; no mod, loader or game-folder change is used. Enable writes before changing values.";
        string playerPath = "game.Player → Game [isaac-ng.exe+0x21A1F4] → player manager → Entity_Player #1 (type-checked on every access)";
        string readme = "Binding of Isaac: Rebirth quick start:\n" +
            "var game = new " + P + "Game(Api);\n" +
            "game.Player.Coins = 99;                 // pickups: Coins, Bombs, Keys (0–99), HasGoldenKey\n" +
            "game.Player.Hearts = game.Player.MaxHearts; // hearts are half hearts: MaxHearts, Hearts, SoulHearts, EternalHearts, BlackHeartMask\n" +
            "game.Player.Damage = 10f;               // Damage, FireDelay, ShotSpeed, Range, Speed, Luck, CanFly (recalculated by the game later)\n" +
            "game.Player.GiveActiveItem(game.Items.FindCollectibleId(\"The Book of Belial\"));\n" +
            "game.Player.GiveCard(game.Items.FindCardId(\"Joker\")); game.Player.Trinket = game.Items.FindTrinketId(\"Swallowed Penny\");\n" +
            "while (true) { game.Player.InvincibilityFrames = 60; await Delay(100); } // invincibility until the control stops\n" +
            "game.ReadPlayer() reads every value at once; game.TryReadPlayer(out var player, out var reason) reports a missing run without throwing.\n" +
            "Hearts follow the game's rules: MaxHearts is even, MaxHearts + SoulHearts ≤ 24 (12 for a co-op baby), Hearts ≤ MaxHearts, The Lost has no hearts, and a change that would leave the player with no health is refused.\n" +
            "SetCollectibleCount(id, count) changes the count the game uses for item effects and recalculates stats; it does not give pickup bonuses, costumes or the active slot.\n\n";
        int playerValues = PlayerValues.Length, methodCount = members.Count(member => member.Kind == "Method");
        return new(Constructor(P), GameMembers(P), Types(P), members, notes, access, playerPath, readme, playerValues, methodCount);
    }

    internal static string Starter(string prefix, string? recipeExample) => $$"""
        // Binding of Isaac: Rebirth helper. Attach to isaac-ng.exe during a run, then choose Run.
        Cancellation.ThrowIfCancellationRequested();
        var game = new {{prefix}}Game(Api);
        if (game.TryReadPlayer(out var player, out var reason))
        {
            Log($"{player!.CharacterName} on floor {player.Floor}: {player.Coins} coins, {player.Bombs} bombs, {player.Keys} keys");
            Log($"Hearts {player.Hearts}/{player.MaxHearts}, soul {player.SoulHearts}, eternal {player.EternalHearts} (half hearts)");
            Log($"Damage {player.Damage:0.##}, tears {player.TearsPerSecond:0.##}/s, speed {player.Speed:0.##}, range {player.Range:0.##}, shot speed {player.ShotSpeed:0.##}, luck {player.Luck:0.##}");
            if (player.ActiveItem > 0) Log("Active item: " + game.Items.Collectible(player.ActiveItem)?.Name);
        }
        else Log(reason);

        // Type game.Player. to change values, for example:
        // game.Player.Coins = 99;
        // game.Player.Hearts = game.Player.MaxHearts;
        // game.Player.GiveActiveItem(game.Items.FindCollectibleId("The Book of Belial"));
        // game.Player.GiveCard(game.Items.FindCardId("Joker"));
        {{(recipeExample is null ? "" : recipeExample + "\n")}}
        """;

    private static string InsertPath(string signature, string name, string path)
    {
        int position = signature.IndexOf(" " + name + "(", StringComparison.Ordinal);
        if (position < 0) position = signature.IndexOf(" " + name + " ", StringComparison.Ordinal);
        return position < 0 ? signature : signature.Insert(position + 1, path + ".");
    }

    private static string Constructor(string P) => $$"""
                _isaac = new {{P}}__Isaac(api);
                Player = new {{P}}Player(_isaac, 0);
                Items = new {{P}}Items(_isaac);

        """;

    private static string GameMembers(string P) => $$"""
            private readonly {{P}}__Isaac _isaac;
            /// <summary>Player 1 in the current run. Each access finds the player again and checks its type.</summary>
            public {{P}}Player Player { get; }
            /// <summary>Collectible, trinket and card names read from the running game.</summary>
            public {{P}}Items Items { get; }
            /// <summary>Current floor number (1–2 Basement, 3–4 Caves, 5–6 Depths, 7–8 Womb, 9 Sheol/Cathedral, 10 Dark Room/Chest).</summary>
            public int Floor => _isaac.Floor();
            /// <summary>Whether a run with a loaded player is in memory. Never throws for a missing run.</summary>
            public bool IsRunActive => _isaac.TryPlayer(0, out _, out _);
            /// <summary>Number of loaded players, including co-op babies.</summary>
            public int PlayerCount => _isaac.PlayerCount();
            /// <summary>A player by index: 0 is player 1, 1–3 are co-op babies.</summary>
            public {{P}}Player GetPlayer(int index) => new(_isaac, {{P}}__Isaac.CheckIndex(index));
            /// <summary>Reads every value of a player in one pass.</summary>
            public {{P}}PlayerSnapshot ReadPlayer(int index = 0) => _isaac.ReadPlayer({{P}}__Isaac.CheckIndex(index));
            /// <summary>Reads a player, or reports why no run or player is available. Broker and build failures still throw.</summary>
            public bool TryReadPlayer(out {{P}}PlayerSnapshot? player, out string? reason, int index = 0)
            {
                if (!_isaac.TryPlayer({{P}}__Isaac.CheckIndex(index), out ulong address, out string missing)) { player = null; reason = missing; return false; }
                player = _isaac.Snapshot(index, address); reason = null; return true;
            }

        """;

    private static string Types(string P) => $$"""

        /// <summary>One read of a Binding of Isaac player. Hearts are in half hearts.</summary>
        public sealed record {{P}}PlayerSnapshot(int Index, int Character, string CharacterName, bool IsCoopBaby, int Floor,
            int Coins, int Bombs, int Keys, bool HasGoldenKey,
            int MaxHearts, int Hearts, int SoulHearts, uint BlackHeartMask, int EternalHearts,
            float Damage, int FireDelay, float ShotSpeed, float Range, float Speed, float Luck, bool CanFly,
            int ActiveItem, int ActiveCharge, int BatteryCharge, int Trinket, int SecondTrinket,
            int PocketItem, bool PocketIsCard, int InvincibilityFrames)
        {
            /// <summary>Shots per second at 30 game updates per second.</summary>
            public double TearsPerSecond => 30.0 / (FireDelay + 1);
        }

        /// <summary>A collectible, trinket or card from the running game's item config.</summary>
        public sealed record {{P}}ItemInfo(int Id, string Name, string Description, string Kind, int MaxCharges);

        /// <summary>A collectible the player owns, with the count the game uses for its effects.</summary>
        public sealed record {{P}}OwnedItem(int Id, int Count);

        /// <summary>A live Binding of Isaac player. Every member finds the player again and checks its type first.</summary>
        public sealed class {{P}}Player
        {
            private readonly {{P}}__Isaac _isaac;
            private readonly int _index;
            internal {{P}}Player({{P}}__Isaac isaac, int index) { _isaac = isaac; _index = index; }
            /// <summary>0 for player 1; 1–3 for co-op babies.</summary>
            public int Index => _index;
            public bool Exists => _isaac.TryPlayer(_index, out _, out _);
            public {{P}}PlayerSnapshot Read() => _isaac.ReadPlayer(_index);

            public int Coins { get => _isaac.Get<int>(_index, {{P}}__Isaac.Coins); set => _isaac.SetCounter(_index, {{P}}__Isaac.Coins, value); }
            public int Bombs { get => _isaac.Get<int>(_index, {{P}}__Isaac.Bombs); set => _isaac.SetCounter(_index, {{P}}__Isaac.Bombs, value); }
            public int Keys { get => _isaac.Get<int>(_index, {{P}}__Isaac.Keys); set => _isaac.SetCounter(_index, {{P}}__Isaac.Keys, value); }
            public bool HasGoldenKey { get => _isaac.Get<byte>(_index, {{P}}__Isaac.GoldenKey) != 0; set => _isaac.Put(_index, {{P}}__Isaac.GoldenKey, (byte)(value ? 1 : 0)); }
            public int AddCoins(int amount) => _isaac.AddCounter(_index, {{P}}__Isaac.Coins, amount);
            public int AddBombs(int amount) => _isaac.AddCounter(_index, {{P}}__Isaac.Bombs, amount);
            public int AddKeys(int amount) => _isaac.AddCounter(_index, {{P}}__Isaac.Keys, amount);

            public int MaxHearts { get => _isaac.Get<int>(_index, {{P}}__Isaac.MaxHearts); set => _isaac.SetMaxHearts(_index, value); }
            public int Hearts { get => _isaac.Get<int>(_index, {{P}}__Isaac.Hearts); set => _isaac.SetHearts(_index, value); }
            public int SoulHearts { get => _isaac.Get<int>(_index, {{P}}__Isaac.SoulHearts); set => _isaac.SetSoulHearts(_index, value); }
            public uint BlackHeartMask { get => _isaac.Get<uint>(_index, {{P}}__Isaac.BlackHearts); set => _isaac.Put(_index, {{P}}__Isaac.BlackHearts, value); }
            public int EternalHearts { get => _isaac.Get<int>(_index, {{P}}__Isaac.EternalHearts); set => _isaac.SetEternalHearts(_index, value); }
            public int FullHeal() => _isaac.FullHeal(_index);

            public float Damage { get => _isaac.Get<float>(_index, {{P}}__Isaac.Damage); set => _isaac.PutFloat(_index, {{P}}__Isaac.Damage, value, 0f, 10000f, nameof(Damage)); }
            public int FireDelay { get => _isaac.Get<int>(_index, {{P}}__Isaac.FireDelay); set => _isaac.PutInt(_index, {{P}}__Isaac.FireDelay, value, 1, 1000, nameof(FireDelay)); }
            public float ShotSpeed { get => _isaac.Get<float>(_index, {{P}}__Isaac.ShotSpeed); set => _isaac.PutFloat(_index, {{P}}__Isaac.ShotSpeed, value, 0.1f, 10f, nameof(ShotSpeed)); }
            public float Range { get => -_isaac.Get<float>(_index, {{P}}__Isaac.TearHeight); set => _isaac.PutFloat(_index, {{P}}__Isaac.TearHeight, -value, -1000f, -7f, nameof(Range)); }
            public float Speed { get => _isaac.Get<float>(_index, {{P}}__Isaac.Speed); set => _isaac.PutFloat(_index, {{P}}__Isaac.Speed, value, 0.1f, 2f, nameof(Speed)); }
            public float Luck { get => _isaac.Get<float>(_index, {{P}}__Isaac.Luck); set => _isaac.PutFloat(_index, {{P}}__Isaac.Luck, value, -100f, 100f, nameof(Luck)); }
            public bool CanFly { get => _isaac.Get<byte>(_index, {{P}}__Isaac.CanFly) != 0; set => _isaac.Put(_index, {{P}}__Isaac.CanFly, (byte)(value ? 1 : 0)); }

            public int ActiveItem { get => _isaac.Get<int>(_index, {{P}}__Isaac.ActiveItem); set => _isaac.SetActiveItem(_index, value, false); }
            public int ActiveCharge { get => _isaac.Get<int>(_index, {{P}}__Isaac.ActiveCharge); set => _isaac.SetCharge(_index, {{P}}__Isaac.ActiveCharge, value); }
            public int BatteryCharge { get => _isaac.Get<int>(_index, {{P}}__Isaac.BatteryCharge); set => _isaac.SetCharge(_index, {{P}}__Isaac.BatteryCharge, value); }
            public void GiveActiveItem(int collectibleId, bool fullCharge = true) => _isaac.SetActiveItem(_index, collectibleId, fullCharge);
            public int ChargeActiveItem() => _isaac.ChargeActiveItem(_index);

            public int Trinket { get => _isaac.Get<int>(_index, {{P}}__Isaac.Trinket); set => _isaac.SetTrinket(_index, {{P}}__Isaac.Trinket, value); }
            public int SecondTrinket { get => _isaac.Get<int>(_index, {{P}}__Isaac.SecondTrinket); set => _isaac.SetTrinket(_index, {{P}}__Isaac.SecondTrinket, value); }

            public int PocketItem => _isaac.Get<int>(_index, {{P}}__Isaac.PocketId);
            public bool PocketIsCard => _isaac.Get<byte>(_index, {{P}}__Isaac.PocketIsCard) != 0;
            public void GiveCard(int cardId) => _isaac.SetPocket(_index, cardId, true);
            public void GivePill(int pillColor) => _isaac.SetPocket(_index, pillColor, false);
            public void ClearPocket() => _isaac.SetPocket(_index, 0, false);

            public int InvincibilityFrames { get => _isaac.Get<int>(_index, {{P}}__Isaac.DamageCooldown); set => _isaac.PutInt(_index, {{P}}__Isaac.DamageCooldown, value, 0, 100000, nameof(InvincibilityFrames)); }
            public int Character => _isaac.Get<int>(_index, {{P}}__Isaac.PlayerType);
            public string CharacterName => {{P}}__Isaac.CharacterName(Character);
            public bool IsCoopBaby => _isaac.Get<int>(_index, {{P}}__Isaac.Variant) == 1;

            public int GetCollectibleCount(int collectibleId) => _isaac.Get<int>(_index, {{P}}__Isaac.CollectibleSlot(collectibleId));
            public int SetCollectibleCount(int collectibleId, int count) => _isaac.SetCollectibleCount(_index, collectibleId, count);
            public global::System.Collections.Generic.IReadOnlyList<{{P}}OwnedItem> OwnedCollectibles() => _isaac.OwnedCollectibles(_index);
            public void RequestStatsRefresh() => _isaac.RequestStatsRefresh(_index);
            public global::System.Threading.Tasks.Task<bool> RefreshStatsAsync(int timeoutMs = 1000) => _isaac.RefreshStatsAsync(_index, timeoutMs);
            public override string ToString() => "Binding of Isaac player " + (_index + 1);
        }

        /// <summary>Item names and descriptions read from the running game's item config, cached for this helper instance.</summary>
        public sealed class {{P}}Items
        {
            private readonly {{P}}__Isaac _isaac;
            internal {{P}}Items({{P}}__Isaac isaac) => _isaac = isaac;
            public {{P}}ItemInfo? Collectible(int id) => _isaac.Item(0, id);
            public {{P}}ItemInfo? Trinket(int id) => _isaac.Item(1, id);
            public {{P}}ItemInfo? Card(int id) => _isaac.Item(2, id);
            public global::System.Collections.Generic.IReadOnlyList<{{P}}ItemInfo> FindCollectibles(string query = "", int count = 20) => _isaac.Find(0, query, count);
            public global::System.Collections.Generic.IReadOnlyList<{{P}}ItemInfo> FindTrinkets(string query = "", int count = 20) => _isaac.Find(1, query, count);
            public global::System.Collections.Generic.IReadOnlyList<{{P}}ItemInfo> FindCards(string query = "", int count = 20) => _isaac.Find(2, query, count);
            public int FindCollectibleId(string name) => _isaac.FindId(0, name);
            public int FindTrinketId(string name) => _isaac.FindId(1, name);
            public int FindCardId(string name) => _isaac.FindId(2, name);
        }

        /// <summary>Layouts of The Binding of Isaac: Rebirth Steam build {{IsaacRebirthBuild.SteamBuild}}, read from that build's code.</summary>
        internal sealed class {{P}}__Isaac
        {
            internal const string Module = "{{IsaacRebirthBuild.Module}}";
            internal const string Sha256 = "{{IsaacRebirthBuild.Sha256}}";
            internal const uint ImageSize = 0x{{IsaacRebirthBuild.ImageSize:X}}U;
            // Static RVAs: Game*, item config manager, Entity_Player vtable.
            internal const uint GameGlobal = 0x21A1F4U, ItemConfigGlobal = 0x21BCFCU, PlayerVtable = 0x1C5914U;
            // Game: floor number and the player manager's std::vector<Entity_Player*>.
            internal const uint FloorOffset = 0x0U, PlayersBegin = 0x8A2CU, PlayersEnd = 0x8A30U;
            // Item config manager: pointer tables indexed by ID.
            internal const uint CollectibleTable = 0x2F4C0U, TrinketTable = 0x2FA2CU, CardTable = 0x2FB78U;
            internal const int MaxCollectible = 346, MaxTrinket = 61, MaxCard = 40, MaxPillColor = 9, MaxPlayers = 4;
            // Entity / Entity_Player fields.
            internal const uint EntityType = 0xCU, Variant = 0x10U;
            internal const uint MaxHearts = 0xB50U, Hearts = 0xB54U, EternalHearts = 0xB58U, SoulHearts = 0xB5CU, BlackHearts = 0xB60U;
            internal const uint Keys = 0xB68U, GoldenKey = 0xB6CU, Bombs = 0xB70U, Coins = 0xB74U, DamageCooldown = 0xB94U, PlayerType = 0xB98U;
            internal const uint FireDelay = 0xBE0U, ShotSpeed = 0xBE4U, Damage = 0xBF0U, TearHeight = 0xBF4U;
            internal const uint StatsDirty = 0xC74U, Speed = 0xCB4U, Luck = 0xCB8U, CanFly = 0xCBCU, CacheFlags = 0xCC0U;
            internal const uint ActiveItem = 0xCC8U, ActiveCharge = 0xCCCU, ActiveVarData = 0xCD0U, ActiveEffect = 0xCD4U, ActiveEffectTimer = 0xCD8U, BatteryCharge = 0xCE0U;
            internal const uint ActiveUsedFlag = 0x2FC2U;
            internal const uint Trinket = 0xD64U, SecondTrinket = 0xD68U, Collectibles = 0xD6CU, PocketId = 0x2F94U, PocketIsCard = 0x2F98U;
            private const uint ItemKindOffset = 0x0U, ItemNameOffset = 0x8U, ItemDescriptionOffset = 0x24U, ItemMaxChargesOffset = 0x80U;
            private const uint CardNameOffset = 0x8U, CardDescriptionOffset = 0x24U;

            private readonly ITrainerScriptApi _api;
            private NativeTargetInfo? _target;
            private readonly global::System.Collections.Generic.Dictionary<int, {{P}}ItemInfo?> _items = new();
            internal {{P}}__Isaac(ITrainerScriptApi api) => _api = api ?? throw new global::System.ArgumentNullException(nameof(api));

            internal static int CheckIndex(int index) => index is >= 0 and < MaxPlayers ? index
                : throw new global::System.ArgumentOutOfRangeException(nameof(index), "Choose player index 0 (player 1) to 3.");

            /// <summary>Verifies the attached executable for this operation and returns its load address.</summary>
            internal ulong Base()
            {
                _api.Cancellation.ThrowIfCancellationRequested();
                var target = _api.NativeTarget(new NativeTargetRequest(Module, Sha256) { ExpectedPointerSize = 4 });
                _api.Cancellation.ThrowIfCancellationRequested();
                if (target.PointerSize != 4 || target.ImageSize != ImageSize || target.BaseAddress == 0 || target.BaseAddress > 0x7FFF0000UL ||
                    target.SessionId == global::System.Guid.Empty || target.ProcessId <= 0)
                    throw new global::System.InvalidOperationException("The broker returned a different Binding of Isaac target identity.");
                if (_target is not null && _target != target)
                    throw new global::System.InvalidOperationException("This helper belongs to an earlier game attachment. Start the script again.");
                _target = target;
                return target.BaseAddress;
            }

            private static bool Plausible(uint pointer) => pointer >= 0x10000U && pointer < 0x7FFF0000U && (pointer & 3U) == 0;

            private bool TryGame(ulong module, out ulong game)
            {
                uint value = _api.Read<uint>(module + GameGlobal);
                game = value;
                return Plausible(value);
            }

            internal bool TryPlayer(int index, out ulong player, out string reason)
            {
                CheckIndex(index);
                player = 0;
                ulong module = Base();
                if (!TryGame(module, out ulong game)) { reason = "No Binding of Isaac run is loaded. Start or continue a run."; return false; }
                uint begin = _api.Read<uint>(game + PlayersBegin), end = _api.Read<uint>(game + PlayersEnd);
                if (!Plausible(begin) || end < begin || ((end - begin) & 3U) != 0 || end - begin > 4U * MaxPlayers)
                { reason = "No player is loaded. Start or continue a run."; return false; }
                uint count = (end - begin) / 4U;
                if (count == 0) { reason = "No player is loaded. Start or continue a run."; return false; }
                if (index >= count) { reason = $"Player {index + 1} is not in this run ({count} loaded)."; return false; }
                uint candidate = _api.Read<uint>(begin + 4UL * (uint)index);
                if (!Plausible(candidate) || _api.Read<uint>(candidate) != module + PlayerVtable || _api.Read<int>(candidate + EntityType) != 1)
                { reason = "The player is not ready yet. Try again once the run has loaded."; return false; }
                player = candidate; reason = "";
                return true;
            }

            internal ulong Player(int index) => TryPlayer(index, out ulong player, out string reason) ? player
                : throw new global::System.InvalidOperationException(reason);

            internal int PlayerCount()
            {
                ulong module = Base();
                if (!TryGame(module, out ulong game)) return 0;
                uint begin = _api.Read<uint>(game + PlayersBegin), end = _api.Read<uint>(game + PlayersEnd);
                return Plausible(begin) && end >= begin && ((end - begin) & 3U) == 0 && end - begin <= 4U * MaxPlayers ? (int)((end - begin) / 4U) : 0;
            }

            internal int Floor()
            {
                ulong module = Base();
                return TryGame(module, out ulong game) ? _api.Read<int>(game + FloorOffset)
                    : throw new global::System.InvalidOperationException("No Binding of Isaac run is loaded. Start or continue a run.");
            }

            internal T Get<T>(int index, uint offset) where T : struct => _api.Read<T>(Player(index) + offset);

            internal T Put<T>(int index, uint offset, T value) where T : struct
            {
                ulong address = Player(index) + offset;
                _api.Write(address, value);
                return _api.Read<T>(address);
            }

            internal int PutInt(int index, uint offset, int value, int minimum, int maximum, string name)
            {
                if (value < minimum || value > maximum)
                    throw new global::System.ArgumentOutOfRangeException(name, $"{name} must be between {minimum} and {maximum}.");
                return Put(index, offset, value);
            }

            internal float PutFloat(int index, uint offset, float value, float minimum, float maximum, string name)
            {
                if (!float.IsFinite(value) || value < minimum || value > maximum)
                    throw new global::System.ArgumentOutOfRangeException(name, $"{name} must be a number between {(name == "Range" ? -maximum : minimum)} and {(name == "Range" ? -minimum : maximum)}.");
                return Put(index, offset, value);
            }

            internal int SetCounter(int index, uint offset, int value) => PutInt(index, offset, value, 0, 99, offset == Coins ? "Coins" : offset == Bombs ? "Bombs" : "Keys");

            internal int AddCounter(int index, uint offset, int amount)
            {
                ulong address = Player(index) + offset;
                long next = (long)_api.Read<int>(address) + amount;
                int value = (int)global::System.Math.Clamp(next, 0L, 99L);
                _api.Write(address, value);
                return _api.Read<int>(address);
            }

            private (int Type, int Max, int Hearts, int Soul, int Limit) Health(ulong player)
            {
                int type = _api.Read<int>(player + PlayerType);
                if (type == 10) throw new global::System.InvalidOperationException("The Lost has no hearts to change.");
                int limit = _api.Read<int>(player + Variant) == 1 ? 12 : 24;
                return (type, _api.Read<int>(player + MaxHearts), _api.Read<int>(player + Hearts), _api.Read<int>(player + SoulHearts), limit);
            }

            internal void SetMaxHearts(int index, int value)
            {
                ulong player = Player(index);
                var health = Health(player);
                if (value < 0 || value > health.Limit || (value & 1) != 0)
                    throw new global::System.ArgumentOutOfRangeException(nameof(value), $"MaxHearts is in half hearts: an even number from 0 to {health.Limit}.");
                int hearts = global::System.Math.Min(health.Hearts, value), soul = global::System.Math.Min(health.Soul, health.Limit - value);
                if (hearts + soul <= 0)
                    throw new global::System.InvalidOperationException("That change would leave the player with no health. Add soul hearts first.");
                _api.Write(player + MaxHearts, value);
                if (hearts != health.Hearts) _api.Write(player + Hearts, hearts);
                if (soul != health.Soul) _api.Write(player + SoulHearts, soul);
            }

            internal void SetHearts(int index, int value)
            {
                ulong player = Player(index);
                var health = Health(player);
                if (value < 0 || value > health.Max)
                    throw new global::System.ArgumentOutOfRangeException(nameof(value), $"Hearts is in half hearts: 0 to MaxHearts ({health.Max}).");
                if (value + health.Soul <= 0)
                    throw new global::System.InvalidOperationException("That change would leave the player with no health.");
                _api.Write(player + Hearts, value);
            }

            internal void SetSoulHearts(int index, int value)
            {
                ulong player = Player(index);
                var health = Health(player);
                int maximum = health.Limit - health.Max;
                if (value < 0 || value > maximum)
                    throw new global::System.ArgumentOutOfRangeException(nameof(value), $"SoulHearts is in half hearts: 0 to {maximum} with {health.Max} in heart containers.");
                if (value + health.Hearts <= 0)
                    throw new global::System.InvalidOperationException("That change would leave the player with no health.");
                _api.Write(player + SoulHearts, value);
            }

            internal void SetEternalHearts(int index, int value)
            {
                if (value is < 0 or > 1) throw new global::System.ArgumentOutOfRangeException(nameof(value), "EternalHearts is 0 or 1.");
                ulong player = Player(index);
                Health(player);
                _api.Write(player + EternalHearts, value);
            }

            internal int FullHeal(int index)
            {
                ulong player = Player(index);
                var health = Health(player);
                if (health.Max > 0 && health.Hearts != health.Max) _api.Write(player + Hearts, health.Max);
                return _api.Read<int>(player + Hearts);
            }

            private ulong ItemTable(int kind, out int maximum)
            {
                maximum = kind switch { 0 => MaxCollectible, 1 => MaxTrinket, _ => MaxCard };
                ulong module = Base();
                uint manager = _api.Read<uint>(module + ItemConfigGlobal);
                if (!Plausible(manager)) throw new global::System.InvalidOperationException("The game's item config is not loaded yet.");
                return manager + (kind switch { 0 => CollectibleTable, 1 => TrinketTable, _ => CardTable });
            }

            internal {{P}}ItemInfo? Item(int kind, int id) => ItemFrom(ItemTable(kind, out int maximum), kind, id, maximum);

            private {{P}}ItemInfo? ItemFrom(ulong table, int kind, int id, int maximum)
            {
                if (id < 1 || id > maximum)
                    throw new global::System.ArgumentOutOfRangeException(nameof(id), $"{KindName(kind)} IDs are 1 to {maximum}.");
                int key = kind << 16 | id;
                if (_items.TryGetValue(key, out var cached)) return cached;
                uint entry = _api.Read<uint>(table + 4UL * (uint)id);
                {{P}}ItemInfo? info = null;
                if (Plausible(entry))
                {
                    if (kind == 2)
                        info = new(id, ReadString(entry + CardNameOffset), ReadString(entry + CardDescriptionOffset), "Card", 0);
                    else
                    {
                        int type = _api.Read<int>(entry + ItemKindOffset);
                        string label = kind == 1 ? "Trinket" : type switch { 1 => "Passive", 3 => "Active", 4 => "Familiar", _ => "Collectible" };
                        info = new(id, ReadString(entry + ItemNameOffset), ReadString(entry + ItemDescriptionOffset), label,
                            kind == 0 && type == 3 ? _api.Read<int>(entry + ItemMaxChargesOffset) : 0);
                    }
                    if (info.Name.Length == 0) info = null;
                }
                _items[key] = info;
                return info;
            }

            internal global::System.Collections.Generic.IReadOnlyList<{{P}}ItemInfo> Find(int kind, string query, int count)
            {
                global::System.ArgumentNullException.ThrowIfNull(query);
                if (count is < 1 or > 400) throw new global::System.ArgumentOutOfRangeException(nameof(count), "Choose a count from 1 to 400.");
                string[] words = query.Split(' ', global::System.StringSplitOptions.RemoveEmptyEntries | global::System.StringSplitOptions.TrimEntries);
                ulong table = ItemTable(kind, out int maximum);
                var result = new global::System.Collections.Generic.List<{{P}}ItemInfo>();
                for (int id = 1; id <= maximum && result.Count < count; id++)
                {
                    _api.Cancellation.ThrowIfCancellationRequested();
                    if (ItemFrom(table, kind, id, maximum) is { } item &&
                        global::System.Linq.Enumerable.All(words, word => item.Name.Contains(word, global::System.StringComparison.OrdinalIgnoreCase)))
                        result.Add(item);
                }
                return result;
            }

            internal int FindId(int kind, string name)
            {
                global::System.ArgumentException.ThrowIfNullOrWhiteSpace(name);
                var matches = Find(kind, name.Trim(), 400);
                foreach (var item in matches)
                    if (item.Name.Equals(name.Trim(), global::System.StringComparison.OrdinalIgnoreCase)) return item.Id;
                if (matches.Count == 1) return matches[0].Id;
                throw new global::System.ArgumentException(matches.Count == 0
                    ? $"No {KindName(kind).ToLowerInvariant()} is named \"{name}\"."
                    : $"\"{name}\" matches {matches.Count} {KindName(kind).ToLowerInvariant()}s, such as {string.Join(", ", global::System.Linq.Enumerable.Take(global::System.Linq.Enumerable.Select(matches, item => item.Name), 5))}. Use the full name.", nameof(name));
            }

            private static string KindName(int kind) => kind switch { 0 => "Collectible", 1 => "Trinket", _ => "Card" };

            private string ReadString(ulong address)
            {
                // MSVC 2010 std::string: 16-byte inline buffer or pointer, then size and capacity.
                uint size = _api.Read<uint>(address + 16), capacity = _api.Read<uint>(address + 20);
                if (size == 0 || size > 1024 || capacity < size) return "";
                ulong data = capacity < 16 ? address : _api.Read<uint>(address);
                if (data < 0x10000UL) return "";
                byte[] bytes;
                try { bytes = _api.ReadBytes(data, (int)size); }
                catch (global::System.NotSupportedException)
                {
                    bytes = new byte[size];
                    for (int offset = 0; offset < bytes.Length; offset++) bytes[offset] = _api.Read<byte>(data + (uint)offset);
                }
                return global::System.Text.Encoding.Latin1.GetString(bytes);
            }

            internal void SetActiveItem(int index, int id, bool fullCharge)
            {
                ulong table = ItemTable(0, out int maximum);
                int charges = 0;
                if (id != 0)
                {
                    var item = ItemFrom(table, 0, id, maximum) ?? throw new global::System.ArgumentException($"Collectible {id} does not exist.", nameof(id));
                    if (item.Kind != "Active") throw new global::System.ArgumentException($"{item.Name} is a {item.Kind.ToLowerInvariant()} item, not an active item. Use SetCollectibleCount for passive items.", nameof(id));
                    charges = item.MaxCharges;
                }
                ulong player = Player(index);
                int previous = _api.Read<int>(player + ActiveItem);
                if (previous != id)
                {
                    // Mirrors the game's pickup: the new item is counted, the replaced active item's count is cleared
                    // and the per-item active state starts empty. The HUD reloads the icon when the ID changes.
                    if (id != 0)
                    {
                        int count = _api.Read<int>(player + CollectibleSlot(id));
                        if (count < 99) _api.Write(player + CollectibleSlot(id), count + 1);
                    }
                    if (previous is >= 1 and <= MaxCollectible) _api.Write(player + CollectibleSlot(previous), 0);
                    _api.Write(player + ActiveCharge, 0);
                    _api.Write(player + BatteryCharge, 0);
                    _api.Write(player + ActiveVarData, 0);
                    _api.Write(player + ActiveEffect, 0);
                    _api.Write(player + ActiveEffectTimer, 0);
                    _api.Write(player + ActiveUsedFlag, (byte)0);
                    _api.Write(player + ActiveItem, id);
                }
                if (fullCharge && charges > 0) _api.Write(player + ActiveCharge, charges);
            }

            private int MaximumCharge(ulong player)
            {
                int id = _api.Read<int>(player + ActiveItem);
                if (id < 1 || id > MaxCollectible) return 0;
                return Item(0, id)?.MaxCharges ?? 0;
            }

            internal int SetCharge(int index, uint offset, int value)
            {
                ulong player = Player(index);
                int maximum = MaximumCharge(player);
                if (value < 0 || value > maximum)
                    throw new global::System.ArgumentOutOfRangeException(nameof(value), $"The active item's charge is 0 to {maximum}.");
                _api.Write(player + offset, value);
                return _api.Read<int>(player + offset);
            }

            internal int ChargeActiveItem(int index)
            {
                ulong player = Player(index);
                int maximum = MaximumCharge(player);
                if (maximum <= 0) return _api.Read<int>(player + ActiveCharge);
                _api.Write(player + ActiveCharge, maximum);
                return _api.Read<int>(player + ActiveCharge);
            }

            internal int SetTrinket(int index, uint offset, int id)
            {
                if (id != 0 && Item(1, id) is null) throw new global::System.ArgumentException($"Trinket {id} does not exist.", nameof(id));
                return Put(index, offset, id);
            }

            internal void SetPocket(int index, int id, bool card)
            {
                if (card && Item(2, id) is null) throw new global::System.ArgumentException($"Card {id} does not exist.", nameof(id));
                if (!card && id is < 0 or > MaxPillColor) throw new global::System.ArgumentOutOfRangeException(nameof(id), $"Pill colors are 1 to {MaxPillColor}.");
                ulong player = Player(index);
                _api.Write(player + PocketIsCard, (byte)(card ? 1 : 0));
                _api.Write(player + PocketId, id);
            }

            internal static uint CollectibleSlot(int id) => id is >= 1 and <= MaxCollectible ? Collectibles + 4U * (uint)id
                : throw new global::System.ArgumentOutOfRangeException(nameof(id), $"Collectible IDs are 1 to {MaxCollectible}.");

            internal int SetCollectibleCount(int index, int id, int count)
            {
                uint slot = CollectibleSlot(id);
                if (count is < 0 or > 99) throw new global::System.ArgumentOutOfRangeException(nameof(count), "Choose a count from 0 to 99.");
                if (count > 0 && Item(0, id) is null) throw new global::System.ArgumentException($"Collectible {id} does not exist.", nameof(id));
                ulong player = Player(index);
                _api.Write(player + slot, count);
                RequestStatsRefresh(player);
                return _api.Read<int>(player + slot);
            }

            internal global::System.Collections.Generic.IReadOnlyList<{{P}}OwnedItem> OwnedCollectibles(int index)
            {
                ulong player = Player(index);
                var owned = new global::System.Collections.Generic.List<{{P}}OwnedItem>();
                byte[]? counts = null;
                try { counts = _api.ReadBytes(player + Collectibles + 4U, 4 * MaxCollectible); }
                catch (global::System.NotSupportedException) { }
                for (int id = 1; id <= MaxCollectible; id++)
                {
                    int count = counts is null ? _api.Read<int>(player + CollectibleSlot(id))
                        : global::System.BitConverter.ToInt32(counts, 4 * (id - 1));
                    if (count > 0) owned.Add(new(id, count));
                }
                return owned;
            }

            internal void RequestStatsRefresh(int index) => RequestStatsRefresh(Player(index));

            private void RequestStatsRefresh(ulong player)
            {
                // The game's own refresh path: the player update re-evaluates every cache flag once the dirty byte is set.
                _api.Write(player + CacheFlags, 0xFFFFFFFFU);
                _api.Write(player + StatsDirty, (byte)1);
            }

            internal async global::System.Threading.Tasks.Task<bool> RefreshStatsAsync(int index, int timeoutMs)
            {
                if (timeoutMs is < 0 or > 60000) throw new global::System.ArgumentOutOfRangeException(nameof(timeoutMs), "Choose a timeout from 0 to 60000 ms.");
                ulong player = Player(index);
                RequestStatsRefresh(player);
                var clock = global::System.Diagnostics.Stopwatch.StartNew();
                while (true)
                {
                    if (_api.Read<uint>(player + CacheFlags) == 0) return true;
                    if (clock.ElapsedMilliseconds >= timeoutMs) return false;
                    if (_api.Read<byte>(player + StatsDirty) == 0) _api.Write(player + StatsDirty, (byte)1);
                    await _api.Delay(30);
                    if (Player(index) != player) return false;
                }
            }

            internal {{P}}PlayerSnapshot ReadPlayer(int index) => Snapshot(index, Player(index));

            internal {{P}}PlayerSnapshot Snapshot(int index, ulong p)
            {
                int R(uint offset) => _api.Read<int>(p + offset);
                float F(uint offset) => _api.Read<float>(p + offset);
                bool B(uint offset) => _api.Read<byte>(p + offset) != 0;
                int character = R(PlayerType);
                ulong module = Base();
                int floor = TryGame(module, out ulong game) ? _api.Read<int>(game + FloorOffset) : 0;
                return new(index, character, CharacterName(character), R(Variant) == 1, floor,
                    R(Coins), R(Bombs), R(Keys), B(GoldenKey),
                    R(MaxHearts), R(Hearts), R(SoulHearts), _api.Read<uint>(p + BlackHearts), R(EternalHearts),
                    F(Damage), R(FireDelay), F(ShotSpeed), -F(TearHeight), F(Speed), F(Luck), B(CanFly),
                    R(ActiveItem), R(ActiveCharge), R(BatteryCharge), R(Trinket), R(SecondTrinket),
                    R(PocketId), B(PocketIsCard), R(DamageCooldown));
            }

            internal static string CharacterName(int type) => type switch
            {
                0 => "Isaac", 1 => "Magdalene", 2 => "Cain", 3 => "Judas", 4 => "???", 5 => "Eve", 6 => "Samson",
                7 => "Azazel", 8 => "Lazarus", 9 => "Eden", 10 => "The Lost", 11 => "Lazarus Risen", 12 => "Black Judas",
                _ => "Character " + type
            };
        }

        """;
}
