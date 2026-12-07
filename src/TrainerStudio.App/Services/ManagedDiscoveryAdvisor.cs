using System.Text.RegularExpressions;

namespace TrainerStudio.App.Services;

public sealed record ManagedDiscoveryGoal(string Id, string Label, string Description, string[] Terms);
public sealed record ManagedCandidateAdvice(ManagedFieldCandidate Candidate, int Score, string Label, string Reason, string Caution);

/// <summary>Ranks metadata names for inspection. It does not establish gameplay meaning or execute a target.</summary>
public static class ManagedDiscoveryAdvisor
{
    public static IReadOnlyList<ManagedDiscoveryGoal> Goals { get; } = Array.AsReadOnly(new ManagedDiscoveryGoal[]
    {
        new("health", "Health", "Look for health amounts and related protection flags, then compare their live values with the game.",
            ["health", "hp", "hit points", "hitpoints", "vitality", "life points", "lifepoints", "life", "god mode", "godmode", "invulnerable", "invulnerability", "invincible", "invincibility", "immortal", "immortality", "unkillable"]),
        new("money", "Money", "Look for currency amounts, balances, and wallet fields.",
            ["money", "cash", "currency", "credits", "credit", "coins", "coin", "gold", "wallet", "balance", "funds", "bank"]),
        new("stamina", "Stamina", "Look for stamina, energy, endurance, or fatigue fields; names alone do not establish their direction.",
            ["stamina", "energy", "endurance", "fatigue", "exhaustion"]),
        new("ammo", "Ammo", "Look for ammunition counts and magazine fields; capacities and current counts may be separate.",
            ["ammo", "ammunition", "bullets", "bullet", "rounds", "magazine", "clip", "cartridges", "cartridge"]),
        new("movement", "Movement", "Look for speed, velocity, movement, and jump fields; compare units and effects in game.",
            ["movement", "move speed", "movespeed", "speed", "velocity", "acceleration", "walk", "walking", "run", "running", "sprint", "jump", "position"]),
        new("oxygen", "Oxygen", "Look for oxygen, air, and breathing fields; verify whether a value is a supply, rate, or timer.",
            ["oxygen", "o2", "air", "breath", "breathing", "asphyxia", "suffocation"]),
        new("visibility", "Visibility", "Look for visibility, stealth, and detection names; verify which object and effect they control.",
            ["visibility", "visible", "invisible", "invisibility", "stealth", "detected", "detection", "cloaked", "cloaking"]),
        new("experience", "Experience", "Look for experience, skill points, and level fields; a displayed level may be derived from other values.",
            ["experience", "xp", "exp", "skill points", "skillpoints", "level", "levels"])
    });

    private static readonly Regex LowerToUpper = new("([a-z0-9])([A-Z])", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex AcronymToWord = new("([A-Z]+)([A-Z][a-z])", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex WordPattern = new("[\\p{L}\\p{N}]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> IntentWords = new(["a", "an", "the", "i", "me", "my", "we", "want", "need", "find", "look", "for", "to", "of", "and", "or", "with", "in", "at", "is", "it", "how", "can", "do", "make", "give", "get", "keep", "set", "change", "add", "more", "infinite", "unlimited", "never", "always", "import", "game", "please"], StringComparer.Ordinal);
    private static readonly string[] Protection = ["god mode", "godmode", "invulnerable", "invulnerability", "invincible", "invincibility", "immortal", "immortality", "unkillable"];
    private static readonly string[] Template = ["prefab", "template", "default", "prototype", "definition", "preset", "params", "parameters", "config", "configuration", "settings", "starting", "initial", "invalid", "dummy", "test", "sentinel"];
    private static readonly string[] Presentation = ["ui", "hud", "gui", "panel", "widget", "display", "displayed", "label", "text", "bar", "overlay", "window", "shadow", "pulsate", "pulse", "color", "colour", "opacity", "alpha"];
    private static readonly string[] Timing = ["timer", "delay", "interval", "cooldown", "tick", "update", "phase", "previous", "prev", "prior", "last", "was", "history", "cache", "cached", "death"];
    private static readonly string[] Modifiers = ["multiplier", "multipliers", "modifier", "modifiers", "factor", "scale", "rate", "regen", "regeneration", "distribution", "percentage", "percent", "ratio"];
    private static readonly string[] Effects = ["ability", "abilities", "effect", "effects", "perk", "talent", "reward", "mission"];
    private static readonly string[] Tooling = ["editor", "debug", "diagnostic", "diagnostics", "log", "logging", "telemetry", "analytics", "tracking", "tracked", "record", "event", "options", "callback", "callbacks", "request", "response", "packet", "message"];
    private static readonly string[] Limits = ["max", "maximum", "min", "minimum", "capacity", "cap", "limit"];
    private static readonly string[] OtherObjects = ["enemy", "enemies", "npc", "opponent", "target", "spectator", "source", "owner"];
    private static readonly string[] ProtectionWords = Protection.Select(term => " " + Normalize(term) + " ").Distinct(StringComparer.Ordinal).ToArray();
    private static readonly HashSet<string> ScalarTypes = new(["System.Boolean", "System.Byte", "System.SByte", "System.Int16", "System.UInt16", "System.Int32", "System.UInt32", "System.Int64", "System.UInt64", "System.Single", "System.Double"], StringComparer.Ordinal);
    private const string NamesOnly = "Metadata names only: gameplay meaning and runtime availability are unverified. Read the value and compare it with the game before using an action.";

    public static ManagedDiscoveryGoal? GetGoal(string? query)
    {
        var context = Context(query);
        return context.Goals.Length == 1 ? context.Goals[0] : null;
    }

    public static IReadOnlyList<ManagedCandidateAdvice> Suggest(ManagedGameCatalog catalog, string? query, int limit = 200)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (limit <= 0) return [];
        var context = Context(query);
        return catalog.Candidates.Select(candidate => Advice(candidate, context))
            .Where(advice => context.Empty || advice.Score > 0)
            .OrderByDescending(advice => advice.Score)
            .ThenBy(advice => advice.Candidate.DisplayPath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(advice => advice.Candidate.Recipe.Module, StringComparer.OrdinalIgnoreCase)
            .ThenBy(advice => advice.Candidate.Id).Take(limit).ToArray();
    }

    public static IReadOnlyList<ManagedCatalogType> SuggestTypes(ManagedGameCatalog catalog, string? query, int limit = 5)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (limit <= 0) return [];
        var context = Context(query);
        if (context.Empty) return [];
        return catalog.Types.Select(type => new { Type = type, Score = TypeScore(type, context), Server = ServerPenalty(type.Module, context) })
            .Where(item => item.Score > 0)
            // Identical client/server type names should not consume several exploration slots.
            .GroupBy(item => item.Type.FullName, StringComparer.Ordinal)
            .Select(group => group.OrderBy(item => item.Server).ThenByDescending(item => item.Score)
                .ThenBy(item => item.Type.Module, StringComparer.OrdinalIgnoreCase).First())
            .OrderByDescending(item => item.Score).ThenBy(item => item.Type.FullName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Type.Module, StringComparer.OrdinalIgnoreCase).Take(limit).Select(item => item.Type).ToArray();
    }

    public static string Explain(ManagedFieldCandidate candidate, string? query)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var advice = Advice(candidate, Context(query));
        return advice.Label + ". " + advice.Reason + "\n" + advice.Caution;
    }

    private static ManagedCandidateAdvice Advice(ManagedFieldCandidate candidate, SearchContext context)
    {
        var recipe = candidate.Recipe;
        string leaf = Friendly(recipe.FieldPath.Count == 0 ? recipe.StaticField : recipe.FieldPath[^1].Name);
        string[] route = recipe.FieldPath.Count == 0 ? [] : new[] { Friendly(recipe.StaticField) }.Concat(recipe.FieldPath.SkipLast(1).Select(step => Friendly(step.Name))).ToArray();
        string[] types = new[] { recipe.TypeName, recipe.StaticFieldType }.Concat(recipe.FieldPath.Select(step => step.DeclaringType)).Distinct(StringComparer.Ordinal).ToArray();
        string[] all = [leaf, .. route, .. types];
        bool readOnly = !candidate.CanWrite || recipe.IsReadOnly;
        string caution = (readOnly ? "Read only: mutation actions are unavailable for this path. " : "") + NamesOnly;
        if (context.Empty) return new(candidate, 0, "Catalog field", $"'{leaf}' is a reachable metadata field. Choose a goal or enter a name to rank candidates.", caution);

        var leafMatch = Match([leaf], context);
        var routeMatch = Match(route, context);
        var typeMatch = Match(types, context);
        bool literal = LiteralMatch(candidate.DisplayPath, context) || LiteralMatch(candidate.Name, context);
        int score = leafMatch is not null ? (leafMatch.Exact ? 180 : 145) : routeMatch is not null ? (routeMatch.Exact ? 70 : 50) : typeMatch is not null ? (typeMatch.Exact ? 45 : 30) : 0;
        if (literal) score += context.Literal ? 300 : 20;
        if (leafMatch is not null && Normalize(leaf) == Normalize(leafMatch.Term)) score += 25;
        if (score == 0) return new(candidate, 0, "No name match", $"The field '{leaf}' and its route have no matching name evidence for this search.", caution);

        string reason = leafMatch is not null ? Evidence("Field", leafMatch) : routeMatch is not null ? Evidence("Ancestor field", routeMatch) + $" The final field '{leaf}' has no matching name." :
            typeMatch is not null ? Evidence("Type", typeMatch) + $" The final field '{leaf}' has no matching name." : "The displayed path or generated name contains the search text.";
        var words = Tokens(string.Join(" ", all));
        int local = LocalBonus(words);
        if (local > 0) reason += " Player, controlled, local, or current names provide additional route context.";
        var assessment = Assess(words, context);
        score += local - assessment.Penalty - ServerPenalty(recipe.Module, context) - Math.Min(60, recipe.FieldPath.Count * 6) - (readOnly ? 8 : 0);
        if (assessment.Reason.Length != 0) reason += " " + assessment.Reason;
        bool protection = ProtectionMatch(leaf);
        string goal = context.Goals.Length == 1 ? context.Goals[0].Label + " " : "";
        string label = assessment.Label.Length != 0 ? goal + assessment.Label.Replace(" name", "", StringComparison.Ordinal).ToLowerInvariant() + " candidate" :
            protection ? (candidate.IsBoolean ? "Protection flag candidate" : "Protection setting candidate") :
            leafMatch is not null ? goal + (candidate.IsBoolean ? "flag candidate" : "value candidate") : goal + "route or type candidate";
        if (protection)
        {
            score -= 10;
            reason += " This name suggests a protection setting; its effect needs checking separately from a health amount.";
        }
        if (ServerPenalty(recipe.Module, context) != 0) reason += " The module name suggests a server variant; check which module is loaded in this game.";
        return new(candidate, Math.Max(1, score), label, reason, caution);
    }

    private static int TypeScore(ManagedCatalogType type, SearchContext context)
    {
        if (type.IsEnum || type.IsGeneric) return 0;
        var nameMatch = Match([type.FullName], context);
        int best = nameMatch is null ? 0 : nameMatch.Exact ? 45 : 25;
        foreach (var field in type.Fields)
        {
            if (field.IsLiteral || field.IsThreadStatic || field.Limitation.Length != 0) continue;
            var match = Match([Friendly(field.Name)], context);
            if (match is null) continue;
            int score = (ScalarTypes.Contains(field.FieldType) ? match.Exact ? 180 : 135 : match.Exact ? 90 : 65) -
                Assess(Tokens(type.FullName + " " + Friendly(field.Name)), context).Penalty;
            if (ProtectionMatch(field.Name)) score -= 10;
            best = Math.Max(best, score + (nameMatch is null ? 0 : 35));
        }
        if (Match(type.Properties, context) is not null) best = Math.Max(best, 65 + (nameMatch is null ? 0 : 20));
        if (Match(type.Methods, context) is not null) best = Math.Max(best, 40 + (nameMatch is null ? 0 : 15));
        if (LiteralMatch(type.FullName, context) || LiteralMatch(type.Module, context)) best += context.Literal ? 300 : 20;
        if (best == 0) return 0;
        var words = Tokens(type.FullName);
        string shortName = type.FullName.Split('.', '+').Last();
        var shortWords = Tokens(shortName);
        int actor = shortWords.Overlaps(["player", "character", "avatar"]) ? 50 : LocalBonus(shortWords);
        // A type named Wallet is stronger concept evidence than an enum or
        // ability whose composite name merely contains Money.
        string shortNormalized = Normalize(shortName);
        int concept = context.Terms.Any(term => term.Normalized == shortNormalized) ? 70 : 0;
        int root = type.Fields.Any(field => field.IsStatic && !field.IsLiteral && !field.IsThreadStatic && field.FieldType == type.FullName &&
            Tokens(Friendly(field.Name)).Overlaps(["controlled", "current", "local", "instance"])) ? 30 : 0;
        return Math.Max(1, best + actor + concept + root - Assess(words, context).Penalty - ServerPenalty(type.Module, context));
    }

    private static Assessment Assess(HashSet<string> words, SearchContext context)
    {
        int penalty = 0;
        string label = "";
        var reasons = new List<string>();
        Add(Template, 75, "Template or default name", "template, prefab, configuration, or placeholder names may describe shared definitions");
        Add(Tooling, 70, "Tooling or event name", "editor, tracking, logging, or event/options names may describe tooling or recorded state");
        Add(Presentation, 75, "Display-related name", "display/UI names may describe presentation");
        Add(Timing, 50, "Timing or history name", "timer, update, cache, or history names may describe bookkeeping");
        Add(Modifiers, 40, "Multiplier or rate name", "multiplier/rate names may affect calculations");
        Add(Effects, 35, "Rule or effect name", "ability, reward, or effect names may describe a rule or event");
        Add(Limits, 40, "Limit or capacity name", "limit/capacity names may describe a bound");
        Add(OtherObjects, 45, "Other-object name", "enemy, target, source, owner, or spectator names may refer to another object");
        return new(penalty, label, reasons.Count == 0 ? "" : "Name cautions: " + string.Join("; ", reasons) + ".");

        void Add(string[] terms, int cost, string category, string reason)
        {
            var matches = terms.Where(words.Contains).ToArray();
            if (matches.Length == 0) return;
            if (label.Length == 0) label = category;
            reasons.Add(reason);
            if (!matches.Any(context.Words.Contains)) penalty += cost;
        }
    }

    private static int LocalBonus(HashSet<string> words) => Math.Min(40,
        (words.Contains("controlled") ? 24 : 0) + (words.Contains("local") ? 20 : 0) +
        (words.Contains("player") ? 12 : 0) + (words.Contains("avatar") ? 8 : 0) +
        (words.Contains("character") ? 6 : 0) + (words.Contains("current") ? 8 : 0));
    private static int ServerPenalty(string module, SearchContext context) => Tokens(module).Overlaps(["server", "dedicated"]) && !context.Words.Overlaps(["server", "dedicated"]) ? 60 : 0;
    private static bool ProtectionMatch(string name)
    {
        string normalized = " " + Normalize(name) + " ";
        return ProtectionWords.Any(term => normalized.Contains(term, StringComparison.Ordinal));
    }
    private static string Evidence(string kind, NameMatch match) => $"{kind} '{match.Name}' {(match.Exact ? "matches the name term" : "contains the name fragment")} '{match.Term}'.";

    private static NameMatch? Match(IEnumerable<string> names, SearchContext context)
    {
        if (context.Empty || context.Literal) return null;
        NameMatch? partial = null;
        foreach (string name in names)
        {
            string[] words = TokensInOrder(name);
            string normalized = " " + string.Join(" ", words) + " ";
            string compact = string.Concat(words);
            foreach (var term in context.Terms)
            {
                if (normalized.Contains(term.Padded, StringComparison.Ordinal)) return new(name, term.Text, true);
                // Short aliases such as HP/XP/O2 only match complete tokens.
                if (term.Compact.Length >= 4 && compact.Contains(term.Compact, StringComparison.Ordinal)) partial ??= new(name, term.Text, false);
            }
        }
        return partial;
    }

    private static bool LiteralMatch(string value, SearchContext context) => context.Text.Length >= 4 && value.Contains(context.Text, StringComparison.OrdinalIgnoreCase);
    private static SearchContext Context(string? query)
    {
        string text = query?.Trim() ?? "";
        var words = Tokens(text);
        bool literal = text.IndexOfAny(['.', '+', '<', '>']) >= 0;
        var goals = literal ? [] : Goals.Where(goal => goal.Terms.Any(term => HasWords(text, term))).ToArray();
        string[] terms = goals.Length != 0 ? goals.SelectMany(goal => goal.Terms).Distinct(StringComparer.Ordinal).ToArray() :
            TokensInOrder(text).Where(word => !IntentWords.Contains(word)).Distinct(StringComparer.Ordinal).ToArray();
        return new(text, text.Length == 0, literal, goals, words, terms.Select(term =>
        {
            string normalized = Normalize(term);
            return new SearchTerm(term, normalized, " " + normalized + " ", normalized.Replace(" ", "", StringComparison.Ordinal));
        }).ToArray());
    }
    private static bool HasWords(string text, string term) => (" " + Normalize(text) + " ").Contains(" " + Normalize(term) + " ", StringComparison.Ordinal);
    private static string Normalize(string value) => string.Join(" ", TokensInOrder(value));
    private static HashSet<string> Tokens(string value) => new(TokensInOrder(value), StringComparer.Ordinal);
    private static string[] TokensInOrder(string value) => WordPattern.Matches(AcronymToWord.Replace(LowerToUpper.Replace(Friendly(value), "$1 $2"), "$1 $2"))
        .Select(match => match.Value.ToLowerInvariant()).ToArray();
    private static string Friendly(string name) => name.StartsWith('<') && name.EndsWith(">k__BackingField", StringComparison.Ordinal) ? name[1..name.IndexOf('>')] : name;
    private sealed record SearchContext(string Text, bool Empty, bool Literal, ManagedDiscoveryGoal[] Goals, HashSet<string> Words, SearchTerm[] Terms);
    private sealed record SearchTerm(string Text, string Normalized, string Padded, string Compact);
    private sealed record NameMatch(string Name, string Term, bool Exact);
    private sealed record Assessment(int Penalty, string Label, string Reason);
}
