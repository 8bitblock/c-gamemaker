using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Scripting;
using Microsoft.CodeAnalysis.Scripting.Hosting;
using TrainerStudio.Core;

namespace TrainerStudio.Scripting;

/// <summary>One reference policy for the editor, compiler and packaged player. Source text stays unchanged.</summary>
public static class ScriptAssetResolvers
{
    private static readonly HashSet<string> TrustedPaths = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Append(typeof(AddressRecipe).Assembly.Location).ToHashSet(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> TrustedNames = TrustedPaths.Select(Path.GetFileNameWithoutExtension).Where(name => name is not null).Cast<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static ScriptOptions Apply(ScriptOptions options, ScriptAssetContext? context)
    {
        if (context is null) return options;
        ProjectFileStore.Validate(context.Files);
        return options.WithMetadataResolver(new Metadata(context, options.MetadataResolver)).WithSourceResolver(new Sources(context, options.SourceResolver));
    }

    // Inspector selection must follow active C# directives, including conditional compilation.
    // A script may contain commented examples or string literals with another helper's hash.
    internal static string? PinnedHelperIndex(GameProfile profile, string? code)
    {
        if (string.IsNullOrEmpty(code) || code.Length > 1_000_000 ||
            !code.Contains(HelperArtifactStore.ReferencePrefix, StringComparison.OrdinalIgnoreCase)) return null;
        string? selected = null;
        foreach (var directive in Directives(code))
        {
            if (directive.Load || !HelperArtifactStore.TryParseReference(directive.Path, out string id)) continue;
            string index = "helpers/" + id + "/members.json";
            if (!profile.Files.Any(file => ProjectFileStore.Normalize(file.RelativePath).Equals(index, StringComparison.OrdinalIgnoreCase))) continue;
            if (selected is not null && selected != id) return null;
            selected = id;
        }
        return selected;
    }

    internal static string[] ActiveHelperReferences(string code) => code.Contains(HelperArtifactStore.ReferencePrefix, StringComparison.OrdinalIgnoreCase)
        ? Directives(code).Where(d => !d.Load && HelperArtifactStore.IsReference(d.Path)).Select(d => d.Path)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : [];

    internal static bool HasActiveFileReference(string code, ScriptAssetContext context, ProjectFile file) =>
        Directives(code).Any(d => !d.Load && ProjectFileStore.Find(context, d.Path)?.Id == file.Id);

    public static InteractiveAssemblyLoader? CreateLoader(ScriptAssetContext? context, string? code = null)
    {
        if (context is null || context.Files.Count == 0) return null;
        var loader = new InteractiveAssemblyLoader();
        try
        {
            foreach (var file in ReferencedAssemblies(context, code))
            {
                ProjectFileStore.Verify(file);
                try
                {
                    var name = System.Reflection.AssemblyName.GetAssemblyName(file.StoredPath);
                    if (AssemblyIdentity.TryParseDisplayName(name.FullName, out var identity)) loader.RegisterDependency(identity, file.StoredPath);
                }
                catch (BadImageFormatException) { /* Native libraries are copied runtime assets. */ }
            }
            return loader;
        }
        catch { loader.Dispose(); throw; }
    }

    private static IReadOnlyList<ProjectFile> ReferencedAssemblies(ScriptAssetContext context, string? code)
    {
        var result = new Dictionary<Guid, ProjectFile>(); var loadedSources = new HashSet<Guid>();
        if (code is null)
            foreach (var file in context.Files.Where(file => !HelperRuntimeProviderStore.IsProviderAsset(file) && Path.GetExtension(file.RelativePath).Equals(".dll", StringComparison.OrdinalIgnoreCase))) result[file.Id] = file;
        else ReadSource(code, null);
        var pending = new Queue<ProjectFile>(result.Values);
        while (pending.TryDequeue(out var file))
        {
            ProjectFileStore.Verify(file);
            try
            {
                using var stream = File.OpenRead(file.StoredPath); using var pe = new PEReader(stream);
                if (!pe.HasMetadata) continue;
                var reader = pe.GetMetadataReader();
                foreach (var handle in reader.AssemblyReferences)
                {
                    string name = reader.GetString(reader.GetAssemblyReference(handle).Name);
                    if (TrustedNames.Contains(name)) continue;
                    var dependency = FindAssembly(context, name, file.StoredPath);
                    if (dependency is not null && result.TryAdd(dependency.Id, dependency)) pending.Enqueue(dependency);
                }
            }
            catch (BadImageFormatException) { }
        }
        return result.Values.ToArray();
        void ReadSource(string source, string? basePath)
        {
            foreach (var directive in Directives(source))
            {
                var file = ProjectFileStore.Find(context, directive.Path, basePath);
                if (file is null && !directive.Load && SimpleReference(directive.Path)) file = FindAssembly(context, AssemblyReferenceName(directive.Path), basePath);
                if (file is null) continue;
                if (HelperRuntimeProviderStore.IsProviderAsset(file)) throw new InvalidDataException("Game-side runtime bridge files cannot be referenced or loaded by trainer scripts.");
                ProjectFileStore.Verify(file);
                if (directive.Load && loadedSources.Add(file.Id)) ReadSource(File.ReadAllText(file.StoredPath), file.StoredPath);
                else if (!directive.Load) result[file.Id] = file;
            }
        }
    }

    /// <summary>Null means a reference is outside the owned catalog and must not be reused from a compilation cache.</summary>
    public static string? CacheIdentity(string code, ScriptAssetContext? context)
    {
        if (context is not null) ProjectFileStore.Validate(context.Files);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!Tracked(code, null)) return null;
        if (context is not null) _ = ReferencedAssemblies(context, code);
        var key = new StringBuilder(code).Append('\0').Append(context?.Strict == true);
        foreach (var file in (context?.Files ?? []).OrderBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            key.Append('\0').Append(file.RelativePath).Append('\0').Append(file.StoredPath).Append('\0').Append(file.Sha256);
            foreach (var alias in file.ReferenceAliases) key.Append('\0').Append(alias);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString())));

        bool Tracked(string source, string? basePath)
        {
            foreach (var directive in Directives(source))
            {
                var file = ProjectFileStore.Find(context, directive.Path, basePath);
                if (file is null && context is not null && !directive.Load && SimpleReference(directive.Path)) file = FindAssembly(context, AssemblyReferenceName(directive.Path), basePath);
                if (file is null)
                {
                    if (!directive.Load && IsFrameworkReference(directive.Path)) continue;
                    return false;
                }
                ProjectFileStore.Verify(file);
                if (HelperRuntimeProviderStore.IsProviderAsset(file)) return false;
                if (directive.Load && visited.Add(file.StoredPath) && !Tracked(File.ReadAllText(file.StoredPath), file.StoredPath)) return false;
            }
            return true;
        }
    }

    public static IReadOnlyList<string> ValidateDependencies(GameProfile profile)
    {
        var errors = new List<string>();
        ProjectFileStore.Validate(profile.Files);
        var selected = ProjectFileStore.CreateContext(profile, selectedOnly: true, strict: true);
        var all = ProjectFileStore.CreateContext(profile);
        var selectedIds = selected.Files.Select(file => file.Id).ToHashSet();
        errors.AddRange(HelperRuntimeProviderStore.ValidateSelection(profile));
        foreach (var file in selected.Files)
        {
            try { ProjectFileStore.Verify(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { errors.Add(ex.Message); }
        }
        foreach (var control in profile.Controls.Where(control => control.Kind is ControlKind.Script or ControlKind.ScriptToggle))
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CheckSource(control.Script, null, control.Name, visited);
            if (control.Kind == ControlKind.ScriptToggle) CheckSource(control.DisableScript, null, control.Name + " (Off)", visited);
        }
        // Read metadata only: a dependency check must never load or execute a supplied assembly.
        foreach (var file in selected.Files.Where(file => !HelperRuntimeProviderStore.IsProviderAsset(file) && Path.GetExtension(file.RelativePath).Equals(".dll", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                using var stream = File.OpenRead(file.StoredPath); using var pe = new PEReader(stream);
                if (!pe.HasMetadata) continue;
                var reader = pe.GetMetadataReader();
                foreach (var handle in reader.AssemblyReferences)
                {
                    string name = reader.GetString(reader.GetAssemblyReference(handle).Name);
                    if (TrustedNames.Contains(name)) continue;
                    var dependency = FindAssembly(selected, name, file.StoredPath);
                    if (dependency is null) errors.Add($"'{file.RelativePath}' requires '{name}.dll'. Import and select that dependency for the build.");
                }
            }
            catch (BadImageFormatException) { /* Native runtime assets have no managed references. */ }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { errors.Add($"'{file.RelativePath}': {ex.Message}"); }
        }
        return errors.Distinct(StringComparer.Ordinal).ToArray();

        void CheckSource(string source, string? basePath, string label, HashSet<string> visited)
        {
            CheckExplicitPaths(source, label);
            foreach (var directive in Directives(source))
            {
                // Resolve the author's intended file before filtering the catalog. Otherwise
                // excluding a sibling can silently change a relative directive to a root file.
                // Hash references may use any selected copy of the exact same helper bytes.
                if (!HelperArtifactStore.IsReference(directive.Path))
                {
                    var intended = ProjectFileStore.Find(all, directive.Path, basePath);
                    if (intended is null && !directive.Load && SimpleReference(directive.Path))
                        intended = FindAssembly(all, AssemblyReferenceName(directive.Path), basePath);
                    if (intended is not null && !selectedIds.Contains(intended.Id))
                    {
                        errors.Add($"'{label}' requires '{intended.RelativePath}', which is not selected for this build. Import and select it before building.");
                        continue;
                    }
                }
                var file = ProjectFileStore.Find(selected, directive.Path, basePath);
                if (file is null && !directive.Load && SimpleReference(directive.Path)) file = FindAssembly(selected, AssemblyReferenceName(directive.Path), basePath);
                if (file is null)
                {
                    if (!directive.Load && IsFrameworkReference(directive.Path)) continue;
                    bool uncheckedFile = ProjectFileStore.Find(all, directive.Path, basePath) is not null;
                    errors.Add($"'{label}' requires '{directive.Path}', which is {(uncheckedFile ? "not selected for this build" : "not stored in the project's files")}. Import and select it before building.");
                    continue;
                }
                if (HelperRuntimeProviderStore.IsProviderAsset(file))
                {
                    errors.Add($"'{label}' references a game-side runtime bridge. Reference the generated helper DLL instead.");
                    continue;
                }
                if (directive.Load && visited.Add(file.StoredPath))
                {
                    if (visited.Count > ProjectFileStore.MaximumFiles) { errors.Add($"'{label}' loads too many source files."); return; }
                    try { CheckSource(File.ReadAllText(file.StoredPath), file.StoredPath, label, visited); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { errors.Add($"'{label}': {ex.Message}"); }
                }
            }
        }

        void CheckExplicitPaths(string source, string label)
        {
            var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest, kind: SourceCodeKind.Script));
            foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                string name = call.Expression switch { IdentifierNameSyntax identifier => identifier.Identifier.ValueText, MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText, _ => "" };
                if (name == "AssetPath" && call.ArgumentList.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax assetLiteral && assetLiteral.IsKind(SyntaxKind.StringLiteralExpression))
                {
                    string path = assetLiteral.Token.ValueText;
                    if (!ProjectFileStore.SafeRelativePath(path) || ProjectFileStore.Find(selected, path) is null)
                        errors.Add($"'{label}' uses AssetPath(\"{path}\"), but that file is missing or not selected for this build.");
                    continue;
                }
                if (call.Expression is not MemberAccessExpressionSyntax member) continue;
                string owner = member.Expression.ToString().Split('.').Last();
                bool fileOperation = owner is "File" or "Directory" || owner == "Assembly" && name is "LoadFrom" or "LoadFile" || owner == "NativeLibrary" && name == "Load" || owner == "Process" && name == "Start";
                if (!fileOperation) continue;
                int pathCount = owner is "File" or "Directory" && name is "Copy" or "Move" or "Replace" ? 2 : 1;
                foreach (var argument in call.ArgumentList.Arguments.Take(pathCount)) CheckLiteral(argument.Expression, label);
            }
            foreach (var creation in tree.GetRoot().DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Where(creation => creation.Type.ToString().Split('.').Last() is "ProcessStartInfo" or "FileStream" or "FileInfo" or "DirectoryInfo" or "StreamReader" or "StreamWriter"))
            {
                if (creation.ArgumentList?.Arguments.FirstOrDefault() is { } argument) CheckLiteral(argument.Expression, label);
                foreach (var assignment in creation.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>() ?? [])
                    if (assignment.Left.ToString() is "FileName" or "WorkingDirectory") CheckLiteral(assignment.Right, label);
            }
        }
        void CheckLiteral(ExpressionSyntax expression, string label)
        {
            if (expression is not LiteralExpressionSyntax literal || !literal.IsKind(SyntaxKind.StringLiteralExpression)) return;
            string path = literal.Token.ValueText;
            if (!Path.IsPathFullyQualified(path)) return;
            string gameDirectory = Path.GetDirectoryName(Path.GetFullPath(profile.ExecutablePath))!;
            string full = Path.GetFullPath(path);
            if (full.Equals(profile.ExecutablePath, StringComparison.OrdinalIgnoreCase) || full.StartsWith(gameDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
            var owned = ProjectFileStore.Find(all, path);
            string suggested = owned?.RelativePath ?? Path.GetFileName(path);
            errors.Add($"'{label}' accesses the external path '{path}'. Import and select that file, then use AssetPath(\"{suggested}\") so the trainer works without the builder's files.");
        }
    }

    private static IEnumerable<(string Path, bool Load)> Directives(string source) => CSharpSyntaxTree.ParseText(source,
        new CSharpParseOptions(LanguageVersion.Latest, kind: SourceCodeKind.Script)).GetRoot().DescendantTrivia(descendIntoTrivia: true)
        .Select(trivia => trivia.GetStructure()).Where(node => node is ReferenceDirectiveTriviaSyntax { IsActive: true } or LoadDirectiveTriviaSyntax { IsActive: true })
        .Select(node => node is LoadDirectiveTriviaSyntax load ? (load.File.ValueText, true) : (((ReferenceDirectiveTriviaSyntax)node!).File.ValueText, false));

    private static bool IsFrameworkReference(string reference)
    {
        if (HelperArtifactStore.IsReference(reference)) return false;
        if (Path.IsPathFullyQualified(reference)) return TrustedPaths.Contains(reference);
        return SimpleReference(reference) && TrustedNames.Contains(AssemblyReferenceName(reference));
    }
    private static bool SimpleReference(string reference) => !Path.IsPathRooted(reference) && !reference.Contains('/') && !reference.Contains('\\');
    private static string AssemblyReferenceName(string reference)
    {
        string name = reference.Split(',')[0].Trim();
        return name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(name) : name;
    }

    private static ProjectFile? FindAssembly(ScriptAssetContext context, string name, string? requester = null)
    {
        var matches = context.Files.Where(file => !HelperRuntimeProviderStore.IsProviderAsset(file) && Path.GetFileNameWithoutExtension(file.RelativePath).Equals(name, StringComparison.OrdinalIgnoreCase) && Path.GetExtension(file.RelativePath).Equals(".dll", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length > 1 && requester is not null && ProjectFileStore.Find(context, requester) is { } owner)
        {
            string directory = Path.GetDirectoryName(owner.RelativePath) ?? "";
            matches = matches.Where(file => string.Equals(Path.GetDirectoryName(file.RelativePath) ?? "", directory, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
        return matches.Length == 1 ? matches[0] : null;
    }

    private sealed class Metadata(ScriptAssetContext context, MetadataReferenceResolver fallback) : MetadataReferenceResolver
    {
        public override bool ResolveMissingAssemblies => true;
        public override ImmutableArray<PortableExecutableReference> ResolveReference(string reference, string? baseFilePath, MetadataReferenceProperties properties)
        {
            var file = ProjectFileStore.Find(context, reference, baseFilePath);
            if (file is null && HelperArtifactStore.IsReference(reference)) return [];
            if (file is null && SimpleReference(reference)) file = FindAssembly(context, AssemblyReferenceName(reference));
            if (file is not null && HelperRuntimeProviderStore.IsProviderAsset(file)) return [];
            if (file is not null) return [CreateReference(file, properties)];
            if (context.Strict && !IsFrameworkReference(reference)) return [];
            return fallback.ResolveReference(reference, baseFilePath, properties);
        }
        public override PortableExecutableReference? ResolveMissingAssembly(MetadataReference definition, AssemblyIdentity referenceIdentity)
        {
            var file = FindAssembly(context, referenceIdentity.Name, definition.Display);
            if (file is not null) return CreateReference(file);
            if (context.Strict && !TrustedNames.Contains(referenceIdentity.Name)) return null;
            return fallback.ResolveMissingAssembly(definition, referenceIdentity);
        }
        private PortableExecutableReference CreateReference(ProjectFile file, MetadataReferenceProperties properties = default)
        {
            ProjectFileStore.Verify(file);
            string documentationPath = Path.ChangeExtension(file.RelativePath, ".xml");
            var documentation = context.Files.SingleOrDefault(candidate =>
                candidate.RelativePath.Equals(documentationPath, StringComparison.OrdinalIgnoreCase));
            DocumentationProvider? provider = null;
            if (documentation is not null)
            {
                ProjectFileStore.Verify(documentation);
                provider = new OwnedXmlDocumentation(documentation);
            }
            return MetadataReference.CreateFromFile(file.StoredPath, properties, provider);
        }
        public override bool Equals(object? other) => ReferenceEquals(this, other);
        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
    }

    // DocumentationProvider lives in CodeAnalysis.Common; the stock XML provider
    // requires Workspaces, which the lightweight script worker does not ship.
    private sealed class OwnedXmlDocumentation(ProjectFile file) : DocumentationProvider
    {
        private readonly Lazy<IReadOnlyDictionary<string, string>> members = new(() =>
        {
            ProjectFileStore.Verify(file);
            using var stream = File.OpenRead(file.StoredPath);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                MaxCharactersInDocument = ProjectFileStore.FileSizeLimit(file.RelativePath)
            });
            return XDocument.Load(reader).Descendants("member").Where(element => element.Attribute("name") is not null)
                .GroupBy(element => (string)element.Attribute("name")!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key,
                    group => string.Concat(group.First().Nodes().Select(node => node.ToString(SaveOptions.DisableFormatting))), StringComparer.Ordinal);
        });
        protected override string GetDocumentationForSymbol(string documentationMemberID, CultureInfo preferredCulture, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return members.Value.TryGetValue(documentationMemberID, out string? value) ? value : "";
        }
        public override bool Equals(object? other) => ReferenceEquals(this, other);
        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
    }

    private sealed class Sources(ScriptAssetContext context, SourceReferenceResolver fallback) : SourceReferenceResolver
    {
        public override string? NormalizePath(string path, string? baseFilePath)
        {
            var file = ProjectFileStore.Find(context, path, baseFilePath);
            if (file is not null) return HelperRuntimeProviderStore.IsProviderAsset(file) ? null : file.StoredPath;
            return context.Strict ? null : fallback.NormalizePath(path, baseFilePath);
        }
        public override string? ResolveReference(string path, string? baseFilePath)
        {
            var file = ProjectFileStore.Find(context, path, baseFilePath);
            if (file is not null && HelperRuntimeProviderStore.IsProviderAsset(file)) return null;
            if (file is not null) { ProjectFileStore.Verify(file); return file.StoredPath; }
            return context.Strict ? null : fallback.ResolveReference(path, baseFilePath);
        }
        public override Stream OpenRead(string resolvedPath)
        {
            var file = ProjectFileStore.Find(context, resolvedPath);
            if (file is not null && HelperRuntimeProviderStore.IsProviderAsset(file)) throw new InvalidDataException("Game-side runtime bridge files cannot be loaded by trainer scripts.");
            if (file is not null) { ProjectFileStore.Verify(file); return File.OpenRead(file.StoredPath); }
            if (context.Strict) throw new FileNotFoundException("The loaded script is not in the selected project files.", resolvedPath);
            return fallback.OpenRead(resolvedPath);
        }
        public override bool Equals(object? other) => ReferenceEquals(this, other);
        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
    }
}
