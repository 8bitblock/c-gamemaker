using System.Text;
using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>Generates an executable native helper client, using only independently mapped local-player fields.</summary>
public static class ApexNativeHelperGenerator
{
    public static async Task<GameHelperPlan> PlanAsync(string executablePath, string gameName, CancellationToken cancellation = default) =>
        Plan(await ApexNativeDiscovery.DiscoverAsync(executablePath, cancellation), gameName);

    public static GameHelperPlan Plan(ApexNativeCatalog catalog, string gameName)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (RustPlannerClient.Enabled) return RustPlannerClient.Game(new { Operation = "qualifiedNative", Provider = "Apex", Catalog = catalog, GameName = gameName });
        if (!string.Equals(catalog.Sha256, ApexNativeBuild.Sha256, StringComparison.OrdinalIgnoreCase) || catalog.ImageSize != ApexNativeBuild.ImageSize ||
            !string.Equals(catalog.Module, ApexNativeBuild.Module, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A qualified theHunter native catalog is required.", nameof(catalog));
        string prefix = Identifier(gameName);
        var members = new List<RuntimeMemberIndex>
        {
            Property("Game", "game", "Player", prefix + "Player", "Local hunter values and healing operations.", "Object"),
            Property("Player", "game.Player", "Character", prefix + "Character", "Local character health, position and healing operations.", "Object"),
            new RuntimeMemberIndex(prefix + "Game", "ReadPlayer", "ApexNativePlayerSnapshot ReadPlayer()", true,
                "Reads nine values in one identity-checked sample. Read-only; requires a loaded local player.", catalog.Module,
                Kind: "Method", HelperSignature: "ApexNativePlayerSnapshot game.ReadPlayer()", HelperName: "game.ReadPlayer"),
            new RuntimeMemberIndex(prefix + "Game", "TryReadPlayer", "bool TryReadPlayer(out ApexNativePlayerSnapshot? player, out string? reason)", true,
                "Reads one sample or reports a missing/identity-invalid local player. Read-only; broker read, build and session failures still throw.", catalog.Module,
                Kind: "Method", HelperSignature: "bool game.TryReadPlayer(out ApexNativePlayerSnapshot? player, out string? reason)", HelperName: "game.TryReadPlayer"),
            HealMember("Player", "game.Player", "HealTo", "short health"),
            HealMember("Player", "game.Player", "RestoreHealth", ""),
            HealMember("Character", "game.Player.Character", "HealTo", "short health"),
            HealMember("Character", "game.Player.Character", "RestoreHealth", "")
        };
        AddField("Health", "short", "Signed current health from the character getter used by the HUD.", character: true);
        AddField("MaxHealth", "short", "Signed maximum health used by the HUD.", character: true);
        AddField("HealthRatio", "float", "Current health divided by maximum health, with a lower bound of zero.", character: true);
        AddField("Visibility", "float", "Local hunter visibility supplied to the HUD.");
        AddField("PlayerNoise", "float", "Noise produced by the local hunter.");
        AddField("BackgroundNoise", "float", "Ambient noise supplied to the HUD.");
        AddField("PositionX", "float", "X coordinate used by the HUD's positional wind query.", character: true);
        AddField("PositionY", "float", "Y coordinate used by the HUD's positional wind query.", character: true);
        AddField("PositionZ", "float", "Z coordinate used by the HUD's positional wind query.", character: true);
        foreach (var type in catalog.TypeNames)
            members.Add(new("Apex RTTI", type.Name, "Native type name", false,
                $"Game RTTI diagnostic string at RVA 0x{type.DiagnosticStringRva:X8}. This identifies a type name only.", catalog.Module, Kind: "NativeType"));
        var evidence = new
        {
            Provider = "TheHunterApex", SteamBuild = ApexNativeBuild.SteamBuild, catalog.Module, catalog.Sha256,
            catalog.ImageSize, Access = "ReadOnlyFieldsAndLivingPlayerHealing", Qualification = "Static mappings and owned fixtures; live game acceptance pending",
            TypeNames = catalog.TypeNames, CodeAnchors = ApexNativeBuild.CodeAnchors, WriteCodeAnchors = ApexNativeBuild.WriteCodeAnchors,
            Fields = members.Where(member => member.Kind == "Field" && member.Type == prefix + "Player").Select(member => new { member.Member, member.Signature, member.Reason })
        };
        return new GameHelperPlan(gameName, prefix, catalog.Module, "NativeLocalPlayer", null, [], [], catalog.Notes)
        {
            PlayerValueCount = 9, RootValueCount = 0, MethodCount = 6, CollectionCount = 0,
            PlayerPathOverride = "Native local CPlayer → CCharacter (resolved afresh with exact-build and type checks)",
            AccessInstructions = ApexValidation.AccessInstructions,
            SourceOverride = Source(prefix), StarterOverride = Starter(prefix),
            RustProvider = "Apex",
            MemberIndexJson = JsonSerializer.Serialize(members, JsonDefaults.Options),
            EmbeddedResources = new Dictionary<string, byte[]> { ["TrainerStudio.ApexNativeEvidence.json"] = JsonSerializer.SerializeToUtf8Bytes(evidence, JsonDefaults.Options) },
            ReadmeOverride = $"Native helper for {gameName}.\n\n" +
                $"Use new {prefix}Game(Api), then game.ReadPlayer() for one identity-checked sample or game.Player.Health and the other typed properties.\n" +
                "Health, maximum health, health ratio, visibility, player noise, background noise and world position X/Y/Z are read-only.\n" +
                "Search the helper inspector for a script path such as game.Player.Character.Health, or filter by NativeType to browse the game's RTTI diagnostic names.\n" +
                "Use game.Player.HealTo(short health) or game.Player.RestoreHealth() to heal a living player through the game's setter. Both return a confirmed player sample; the same methods are available on game.Player.Character.\n" +
                "HealTo only increases health within the character's current signed minimum and maximum. Equal health is a no-op that preserves previous-health bookkeeping. Damage, death, revival and maximum-health changes are unsupported.\n" +
                "Position is the character location used by the HUD's positional wind query; coordinate units and origin have not been qualified.\n" +
                "The helper checks the attached executable's exact SHA-256, loaded instruction anchors and CPlayer/CCharacter vtables. It resolves the current local player on every read.\n" +
                "Prefer ReadPlayer or TryReadPlayer when reading several values: each typed property obtains a fresh complete sample and the broker currently verifies the executable hash per sample.\n" +
                "The main menu and scene transitions can have no local player. TryReadPlayer reports a missing or identity-invalid player without selecting an arbitrary object; broker memory-read failures still throw. A read is not an atomic simulation tick.\n" +
                "Reads need no injected runtime. Healing loads Trainer Studio's bundled native runtime with enabled writes and changes one qualified shared vtable slot for the process lifetime. The original character update is preserved; each queued request is checked and executed once in the local character's qualified engine update. No external SDK, mod loader or game-file changes are needed.\n" +
                "Cancellation or a lost response after the setter starts can leave an uncertain result; inspect health before retrying. Requests are never replayed automatically.\n" +
                "Regenerate only after a new game build has been qualified; accepting a new executable hash does not override the native layout restriction. Live-game acceptance is pending.\n\n" +
                string.Join("\n", catalog.Notes) + "\n"
        };

        void AddField(string name, string type, string reason, bool character = false)
        {
            reason += " Read-only. Requires a loaded local hunter.";
            members.Add(Property("Player", "game.Player", name, type, reason, "Field"));
            if (character) members.Add(Property("Character", "game.Player.Character", name, type, reason, "Field"));
        }
        RuntimeMemberIndex Property(string owner, string path, string name, string type, string reason, string kind) => new(prefix + owner, name, type, true,
            reason, catalog.Module, Kind: kind, HelperSignature: type + " " + path + "." + name + " { get; }", HelperName: path + "." + name);
        RuntimeMemberIndex HealMember(string owner, string path, string name, string parameters) => new(prefix + owner, name,
            "ApexNativePlayerSnapshot " + name + "(" + parameters + ")", true,
            "Heals a living local player within its current health bounds through the qualified engine setter; returns a confirmed sample. Requires enabled writes and the owned native runtime. Damage and revival are unsupported; live-game acceptance is pending.", catalog.Module,
            Kind: "Method", HelperSignature: "ApexNativePlayerSnapshot " + path + "." + name + "(" + parameters + ")", HelperName: path + "." + name);
    }

    private static string Source(string prefix) => $$"""
        // <auto-generated> Native theHunter helper. Qualified static mappings; live-game acceptance pending.
        #nullable enable
        using TrainerStudio.Core;

        /// <summary>Typed local-player reads and explicit living-player healing for the qualified native theHunter executable.</summary>
        public sealed class {{prefix}}Game
        {
            private readonly ApexNativeClient _client;
            public {{prefix}}Game(ITrainerScriptApi api) { _client = new ApexNativeClient(api); Player = new {{prefix}}Player(_client); }
            public {{prefix}}Player Player { get; }
            /// <summary>Reads one sample after checking the current player and character identities.</summary>
            public ApexNativePlayerSnapshot ReadPlayer() => _client.ReadPlayer();
            public bool TryReadPlayer(out ApexNativePlayerSnapshot? player, out string? reason) => _client.TryReadPlayer(out player, out reason);
        }

        /// <summary>Each property resolves the local player again. Use ReadPlayer for one grouped sample.</summary>
        public sealed class {{prefix}}Player
        {
            private readonly ApexNativeClient _client;
            internal {{prefix}}Player(ApexNativeClient client) { _client = client; Character = new {{prefix}}Character(client); }
            public {{prefix}}Character Character { get; }
            public short Health => _client.ReadPlayer().Health;
            public short MaxHealth => _client.ReadPlayer().MaxHealth;
            public float HealthRatio => _client.ReadPlayer().HealthRatio;
            public float Visibility => _client.ReadPlayer().Visibility;
            public float PlayerNoise => _client.ReadPlayer().PlayerNoise;
            public float BackgroundNoise => _client.ReadPlayer().BackgroundNoise;
            public float PositionX => _client.ReadPlayer().PositionX;
            public float PositionY => _client.ReadPlayer().PositionY;
            public float PositionZ => _client.ReadPlayer().PositionZ;
            /// <summary>Heals to a positive value within current engine bounds; never damages or revives.</summary>
            public ApexNativePlayerSnapshot HealTo(short health) => _client.HealTo(health);
            public ApexNativePlayerSnapshot RestoreHealth() => _client.RestoreHealth();
        }

        public sealed class {{prefix}}Character
        {
            private readonly ApexNativeClient _client;
            internal {{prefix}}Character(ApexNativeClient client) { _client = client; }
            public short Health => _client.ReadPlayer().Health;
            public short MaxHealth => _client.ReadPlayer().MaxHealth;
            public float HealthRatio => _client.ReadPlayer().HealthRatio;
            public float PositionX => _client.ReadPlayer().PositionX;
            public float PositionY => _client.ReadPlayer().PositionY;
            public float PositionZ => _client.ReadPlayer().PositionZ;
            public ApexNativePlayerSnapshot HealTo(short health) => _client.HealTo(health);
            public ApexNativePlayerSnapshot RestoreHealth() => _client.RestoreHealth();
        }
        """;

    private static string Starter(string prefix) => $$"""
        // Attach to the qualified theHunter build and enter a reserve before running.
        // Read-only native fields; no injected runtime is needed. Live-game acceptance is pending.
        Cancellation.ThrowIfCancellationRequested();
        var game = new {{prefix}}Game(Api);
        if (game.TryReadPlayer(out var player, out var reason))
        {
            Log($"Health: {player!.Health}/{player.MaxHealth} ({player.HealthRatio:P0})");
            Log($"Visibility: {player.Visibility}; player noise: {player.PlayerNoise}; background noise: {player.BackgroundNoise}");
            Log($"Position: {player.PositionX}, {player.PositionY}, {player.PositionZ}");
        }
        else Log(reason);
        // Type game.Player. to explore the nine named read-only values.
        // Explicit living-player healing needs enabled writes and the bundled native runtime:
        // var healed = game.Player.RestoreHealth();
        // var healed = game.Player.HealTo((short)90); // Must be >= current health and <= current maximum.

        """;

    private static string Identifier(string name)
    {
        var result = new StringBuilder(); bool upper = true;
        foreach (char value in name ?? "")
        {
            if (!char.IsAsciiLetterOrDigit(value)) { upper = true; continue; }
            if (result.Length == 0 && char.IsAsciiDigit(value)) result.Append("Game");
            result.Append(upper ? char.ToUpperInvariant(value) : value); upper = false;
            if (result.Length >= 80) break;
        }
        return result.Length == 0 ? "TheHunterCotw" : result.ToString();
    }
}
