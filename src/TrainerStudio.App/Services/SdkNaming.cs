using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis.CSharp;

namespace TrainerStudio.App.Services;

internal static class SdkNaming
{
    internal static string Namespace(string prefix) => "TrainerStudio.Generated." + Type(prefix);

    internal static string Type(string raw) => Pascal(Leaf(raw), "Type");

    internal static string Member(string raw)
    {
        const string backing = ">k__BackingField";
        if (raw.StartsWith('<') && raw.EndsWith(backing, StringComparison.Ordinal))
            raw = raw[1..^backing.Length];
        if (raw.StartsWith("m_", StringComparison.Ordinal) || raw.StartsWith("s_", StringComparison.Ordinal))
            raw = raw[2..];
        return Pascal(raw, "Member");
    }

    // This test only names an independently verified local-player type. A role such
    // as AIPlayer, NetworkPlayer or CharacterBody keeps its actual name.
    internal static bool IsPlayerNameCandidate(string raw)
    {
        string name = Leaf(raw);
        if (name.Equals("Player", StringComparison.OrdinalIgnoreCase)) return true;
        if (!name.EndsWith("Player", StringComparison.Ordinal)) return false;
        string prefix = name[..^"Player".Length];
        return prefix.Length is >= 2 and <= 4 && char.IsAsciiLetterUpper(prefix[^1])
            && prefix[..^1].All(char.IsAsciiLetterLower);
    }

    internal static Dictionary<(string Module, string FullName), string> TypeNames(
        IEnumerable<(string Module, string FullName)> types, ISet<string> reserved,
        (string Module, string FullName)? player = null)
    {
        var ordered = types.Distinct().OrderBy(type => type.Module, StringComparer.Ordinal)
            .ThenBy(type => type.FullName, StringComparer.Ordinal).ToArray();
        var result = new Dictionary<(string Module, string FullName), string>();
        if (player is { } selected && ordered.Contains(selected) && IsPlayerNameCandidate(selected.FullName) && reserved.Add("Player"))
            result.Add(selected, "Player");

        // Claim unique leaf names first. Qualified names for collisions cannot take a
        // genuine, already-unique type name from another part of the same SDK.
        var collisions = new List<IGrouping<string, (string Module, string FullName)>>();
        foreach (var group in ordered.Where(type => !result.ContainsKey(type)).GroupBy(type => Type(type.FullName), StringComparer.Ordinal))
        {
            if (group.Count() == 1 && reserved.Add(group.Key)) result.Add(group.First(), group.Key);
            else collisions.Add(group);
        }
        foreach (var group in collisions)
        {
            var choices = group.ToDictionary(type => type, type => Qualifiers(type.Module, type.FullName, group.Key).Distinct(StringComparer.Ordinal).ToArray());
            var frequency = choices.Values.SelectMany(names => names).CountBy(name => name, StringComparer.Ordinal).ToDictionary(StringComparer.Ordinal);
            foreach (var (type, candidates) in choices)
            {
                string? name = candidates.FirstOrDefault(candidate => frequency[candidate] == 1 && reserved.Add(candidate));
                result.Add(type, name ?? Unique(reserved, candidates[^1]));
            }
        }
        return result;
    }

    internal static string Unique(ISet<string> reserved, string stem)
    {
        string name = stem;
        for (int suffix = 2; !reserved.Add(name); suffix++) name = stem + suffix;
        return name;
    }

    private static IEnumerable<string> Qualifiers(string module, string fullName, string stem)
    {
        var parts = fullName.Split('.', '+');
        string name = stem;
        for (int i = parts.Length - 2; i >= 0; i--)
        {
            name = Pascal(parts[i], "") + name;
            yield return Bound(name);
        }
        yield return Bound(Pascal(Path.GetFileNameWithoutExtension(module), "Game") + name);
    }

    private static string Leaf(string value) => value[(Math.Max(value.LastIndexOf('.'), value.LastIndexOf('+')) + 1)..];

    private static string Pascal(string value, string fallback)
    {
        var text = new StringBuilder(value.Length);
        bool upper = true;
        foreach (char ch in value)
        {
            if (ch == '_' || !char.IsLetterOrDigit(ch)) { upper = true; continue; }
            if (text.Length == 0 && !SyntaxFacts.IsIdentifierStartCharacter(ch)) text.Append(fallback.Length == 0 ? "N" : fallback);
            text.Append(upper ? char.ToUpperInvariant(ch) : ch);
            upper = false;
        }
        return text.Length == 0 ? fallback : Bound(text.ToString());
    }

    // The CLR limits metadata names in bytes. A short digest keeps long, similar
    // generated symbols distinct even when several qualified names share a prefix.
    internal static string Bound(string name) => name.Length <= 160 ? name :
        name[..148] + "_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..10];
}
