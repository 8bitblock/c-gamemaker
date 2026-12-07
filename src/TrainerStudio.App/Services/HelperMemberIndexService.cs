using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record HelperMemberIndexEntry(string Type, string Member, string Signature, bool Available, string Reason,
    string Module = "", int MetadataToken = 0, string Kind = "", string? HelperSignature = null, string? HelperName = null,
    string? AccessPath = null, string? ReceiverType = null, string? HelperType = null, string[]? AlternatePaths = null)
{
    // Only the direct player receiver identifies the owning proxy as a player.
    public string? SuggestedAlias
    {
        get
        {
            const string player = "game.Player.";
            if (!Available || HelperType is null || AccessPath is not { } path || !path.StartsWith(player, StringComparison.Ordinal) ||
                path.AsSpan(player.Length).Contains('.') || AlternatePaths?.Any(alternate => alternate.StartsWith("((", StringComparison.Ordinal)) == true) return null;
            return HelperType == "Player" ? "PlayerAlias" : "Player";
        }
    }
}
public sealed record HelperMemberIndexPage(int Total, int Offset, int Limit, IReadOnlyList<HelperMemberIndexEntry> Items);

/// <summary>Reads the verified authoring index for one immutable helper; no runtime lookup or invocation occurs.</summary>
public static partial class HelperMemberIndexService
{
    private static readonly SemaphoreSlim cacheGate = new(1, 1);
    private static (string IndexHash, string Artifact, string? DllPath) cachedKey;
    private static bool cachedWithLegacyDll;
    private static IReadOnlyList<HelperMemberIndexEntry>? cachedEntries;
    private static WeakReference<IReadOnlyList<HelperMemberIndexEntry>>? largeIndex;

    public static Task<HelperMemberIndexPage> SearchAsync(GameProfile profile, GameHelperManifest helper,
        string query = "", int offset = 0, int limit = 100, CancellationToken cancellation = default,
        string kind = "", bool? available = null, string type = "") =>
        ReadPageAsync(profile, helper, query, offset, limit, cancellation, kind, available, type, null);

    internal static Task<HelperMemberIndexPage> FindMethodsAsync(GameProfile profile, GameHelperManifest helper, string type,
        Func<HelperMemberIndexEntry, bool> matches) => ReadPageAsync(profile, helper, "", 0, 2, default, "Method", null, type, matches);

    private static Task<HelperMemberIndexPage> ReadPageAsync(GameProfile profile, GameHelperManifest helper, string query, int offset,
        int limit, CancellationToken cancellation, string kind, bool? available, string type, Func<HelperMemberIndexEntry, bool>? exactMatch) => Task.Run(async () =>
    {
        if (helper.ProjectId != profile.Id || helper.ArtifactId.Length != 64 || !helper.ArtifactId.All(Uri.IsHexDigit))
            throw new ArgumentException("The member index belongs to another helper or project.");
        if (query is null || query.Length > 256 || offset < 0 || limit is < 1 or > 200)
            throw new ArgumentException("Search with up to 256 characters and request 1–200 members at a time.");
        if (kind is null || kind.Length > 64 || type is null || type.Length > 2048)
            throw new ArgumentException("Use a member kind of up to 64 characters and a type name of up to 2048 characters.");
        string relative = "helpers/" + helper.ArtifactId + "/members.json";
        var file = profile.Files.SingleOrDefault(item => item.RelativePath.Replace('\\', '/').Equals(relative, StringComparison.OrdinalIgnoreCase));
        if (file is null) throw new FileNotFoundException("This helper has no saved member index. Create the helper again.");
        ProjectFileStore.Validate([file]);
        if (!Path.IsPathFullyQualified(file.StoredPath)) throw new InvalidDataException("The helper index must be a registered local project file.");
        await using var stream = new FileStream(file.StoredPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        if (stream.Length != file.Size || stream.Length > ProjectFileStore.FileSizeLimit(file.RelativePath) ||
            !Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The helper member index changed. Create the helper again before browsing it.");
        var dll = ProjectFileStore.Find(ProjectFileStore.CreateContext(profile), HelperArtifactStore.ReferencePrefix + helper.ArtifactId);
        var key = (file.Sha256, helper.ArtifactId, dll?.StoredPath);
        // Reuse parsed metadata across searches, but verify the saved bytes above on
        // every request so a modified file never inherits a previous validation.
        IReadOnlyList<HelperMemberIndexEntry>? entries = null;
        bool verifyCachedDll = false;
        await cacheGate.WaitAsync(cancellation);
        try
        {
            if (cachedKey == key)
            {
                entries = cachedEntries;
                if (entries is null) largeIndex?.TryGetTarget(out entries);
                verifyCachedDll = entries is not null && cachedWithLegacyDll;
            }
            if (entries is null)
            {
                stream.Position = 0;
                var rows = await JsonSerializer.DeserializeAsync<List<HelperMemberIndexEntry>>(stream, JsonDefaults.Options, cancellation)
                    ?? throw new InvalidDataException("The helper member index is empty or invalid.");
                if (rows.Count > RuntimeHelperGenerator.MaximumIndexEntries || rows.Any(item => item is null || item.Type is null || item.Member is null || item.Signature is null || item.Reason is null || item.Module is null || item.Kind is null || item.AlternatePaths?.Any(path => path is null) == true))
                    throw new InvalidDataException($"The helper member index is malformed or exceeds {RuntimeHelperGenerator.MaximumIndexEntries:N0} entries.");
                bool hasLegacyMembers = rows.Any(IsLegacyMember);
                if (hasLegacyMembers) await DescribeLegacyMembersAsync(rows, dll, cancellation);
                entries = rows;
                // Coalesce concurrent loads. Very large indexes can serve subsequent searches without pinning them in memory.
                cachedEntries = entries.Count <= 250_000 && stream.Length <= 64 * 1024 * 1024 ? entries : null;
                largeIndex = cachedEntries is null ? new(entries) : null;
                cachedKey = key;
                cachedWithLegacyDll = hasLegacyMembers && dll is not null;
            }
        }
        finally { cacheGate.Release(); }
        if (verifyCachedDll) ProjectFileStore.Verify(dll!);
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(term => (term, token: term.Length <= 10 && term.All(c => Uri.IsHexDigit(c) || c is 'x' or 'X'))).ToArray();
        kind = kind.Trim(); type = type.Trim();
        var matches = new List<HelperMemberIndexEntry>();
        int total = 0;
        foreach (var item in entries)
        {
            cancellation.ThrowIfCancellationRequested();
            if (available.HasValue && item.Available != available.Value ||
                kind.Length > 0 && !item.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase) ||
                type.Length > 0 && !item.Type.Equals(type, StringComparison.OrdinalIgnoreCase)) continue;
            if (exactMatch != null && !exactMatch(item) || !Matches(item, terms)) continue;
            if (total >= offset && matches.Count < limit) matches.Add(item);
            total++;
        }
        return new HelperMemberIndexPage(total, offset, limit, matches);
    }, cancellation);

    private static bool Matches(HelperMemberIndexEntry item, (string Text, bool Token)[] terms)
    {
        foreach (var (term, token) in terms)
            if (!Contains(item.Type, term) && !Contains(item.Member, term) && !Contains(item.Signature, term) &&
                !Contains(item.HelperSignature, term) && !Contains(item.HelperName, term) &&
                !Contains(item.AccessPath, term) && !Contains(item.ReceiverType, term) && !Contains(item.HelperType, term) &&
                !(item.AlternatePaths?.Any(path => Contains(path, term)) ?? false) &&
                !Contains(item.Reason, term) && !Contains(item.Module, term) && !Contains(item.Kind, term) &&
                !(token && Contains("0x" + item.MetadataToken.ToString("X8"), term))) return false;
        return true;
    }

    private static bool Contains(string? value, string term) => value?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsLegacyMember(HelperMemberIndexEntry row) => row.Available && row.HelperType is null &&
        row.AccessPath is null && row.ReceiverType is null && row.HelperSignature is not null;

    // Older generators recorded signatures, but did not record the proxy that owns a rooted path.
    // Resolve that path against public metadata from the exact registered helper, without loading its code.
    private static async Task DescribeLegacyMembersAsync(List<HelperMemberIndexEntry> rows, ProjectFile? dll, CancellationToken token)
    {
        IAssemblySymbol? assembly = null;
        if (dll is not null)
        {
            ProjectFileStore.Validate([dll]);
            if (!Path.IsPathFullyQualified(dll.StoredPath)) throw new InvalidDataException("The helper DLL must be a registered local project file.");
            await using var image = new FileStream(dll.StoredPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            if (image.Length != dll.Size || image.Length > ProjectFileStore.FileSizeLimit(dll.RelativePath) ||
                !Convert.ToHexString(await SHA256.HashDataAsync(image, token)).Equals(dll.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The helper DLL changed. Create the helper again before browsing its types.");
            image.Position = 0;
            var reference = MetadataReference.CreateFromStream(image);
            var compilation = CSharpCompilation.Create("HelperInspector", references: [reference]);
            assembly = compilation.GetAssemblyOrModuleSymbol(reference) as IAssemblySymbol;
        }

        // One entry per distinct receiver, shared by every field and method on it.
        var owners = new Dictionary<string, string?>(StringComparer.Ordinal);
        INamedTypeSymbol? entryPoint = assembly?.Name.EndsWith("GameHelper", StringComparison.Ordinal) == true
            ? assembly.GetTypeByMetadataName(assembly.Name[..^"Helper".Length]) : null;
        for (int i = 0; i < rows.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = rows[i];
            if (!IsLegacyMember(row)) continue;
            Match match = LegacyAccess().Match(row.HelperSignature!);
            string? access = row.HelperName?.StartsWith("game.", StringComparison.Ordinal) == true ? row.HelperName : null;
            if (!match.Success && access is not null) match = LegacyAccess().Match(access);
            if (!match.Success) continue;
            string owner = match.Groups["owner"].Value;
            bool rooted = owner == "game" || owner.StartsWith("game.", StringComparison.Ordinal) || match.Groups["cast"].Success;
            if (!owners.TryGetValue(owner, out string? helperType))
            {
                INamedTypeSymbol? symbol;
                if (match.Groups["cast"].Success)
                    symbol = assembly?.GetTypeByMetadataName(match.Groups["cast"].Value);
                else if (rooted)
                {
                    symbol = entryPoint;
                    foreach (string part in owner.Split('.').Skip(1))
                        symbol = symbol?.GetMembers(part.TrimStart('@')).OfType<IPropertySymbol>()
                            .FirstOrDefault(property => property.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public)?.Type as INamedTypeSymbol;
                }
                else symbol = assembly?.GetTypeByMetadataName(owner);
                helperType = symbol is { DeclaredAccessibility: Microsoft.CodeAnalysis.Accessibility.Public, Arity: 0 } &&
                    SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, assembly)
                    ? symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat) : null;
                owners[owner] = helperType;
            }
            if (rooted || row.Kind == "EnumConstant" && helperType is not null)
                access ??= owner + "." + match.Groups["member"].Value;
            if (access is not null || helperType is not null)
                rows[i] = row with { AccessPath = access, ReceiverType = access is null ? helperType : null, HelperType = helperType };
        }
    }

    // Match only the generated C# signature field. Raw game signatures and native evidence are never interpreted as SDK paths.
    [GeneratedRegex(@"(?<owner>\(\((?<cast>[\w.]+)\)game\.Player\)|@?\w+(?:\.@?\w+)*)\.(?<member>@?\w+(?:<T>)?)\s*(?:[({=]|$)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex LegacyAccess();
}
