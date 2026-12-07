using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using TrainerStudio.Scripting;

namespace TrainerStudio.MakerHost;

public sealed record MakerNetworkBindingRequest(Guid ProjectId, string System, string Owner, string Name, string Signature, string Source, string Code = "", bool SendToOpponent = false, string? ReceiverPath = null, int? Position = null);
public sealed record NetworkMethodBinding(string Kind, string Message, string? ArtifactId = null, string? Reference = null,
    string? AccessPath = null, string? GameType = null, string? Signature = null, IReadOnlyList<MethodParameterDetail>? Parameters = null,
    string? ReturnType = null, string? CallTarget = null, bool Overloaded = false, IReadOnlyList<string>? ReceiverChoices = null)
{
    public bool ProjectFilesChanged { get; init; }
}

public sealed partial class MakerRuntime
{
    private static NetworkMethodBinding ReferenceOnly(string reason) => new("reference", reason);

    private async Task<NetworkMethodBinding> NetworkBindingAsync(MakerNetworkBindingRequest request)
    {
        if (request.Code == null || request.Code.Length > 1_000_000 || string.IsNullOrEmpty(request.System) ||
            string.IsNullOrEmpty(request.Name) || string.IsNullOrEmpty(request.Owner) || request.Signature == null || request.Source == null ||
            request.Name.Length > 2048 || request.Owner.Length > 2048 || request.System.Length > 128 || request.Source.Length > 4096 || request.Signature.Length > 8192 ||
            request.ReceiverPath?.Length > 2048 || request.Position < 0 || request.Position > request.Code.Length)
            throw new ArgumentException("Choose a method from the current project's Network methods list.");
        var profile = await ProjectAsync(request.ProjectId);
        var catalog = await NetworkCatalogAsync(profile, inspectIl2Cpp: request.System == "Unity IL2CPP");
        var row = catalog.Selected(request);
        if (row == null) return new("stale", "The selected method no longer matches a unique symbol in this project. Refresh the method list.");
        if (row.HasOutboundVariant) return HustleActionBinding(profile, row, request.Code, request.SendToOpponent);
        if (request.SendToOpponent) return new("stale", "This method has no outbound HUSTLE binding. Refresh the method list.");
        if (row.Module == null) return ReferenceOnly(row.System == "Godot / HUSTLE"
            ? "This Godot script method has no generated C# helper binding."
            : "This native symbol has no generated C# helper binding.");
        if (row.ManagedMethod?.IsGeneric == true) return ReferenceOnly("The project helper does not generate calls for open generic methods.");
        var prepared = await PrepareNetworkHelperAsync(profile, request.Code);
        var result = await ResolveManagedNetworkBindingAsync(prepared ?? profile, request, row);
        if (prepared == null && result.Kind == "reference" && HasNetworkHelper(profile))
        {
            prepared = await PrepareNetworkHelperAsync(profile, request.Code, upgradeLegacy: true);
            if (prepared != null) result = await ResolveManagedNetworkBindingAsync(prepared, request, row);
        }
        return result with { ProjectFilesChanged = prepared != null };
    }

    private async Task<NetworkMethodBinding> ResolveManagedNetworkBindingAsync(GameProfile profile, MakerNetworkBindingRequest request, NetworkMethodRow row)
    {
        try
        {
            var pins = ScriptAssetResolvers.ActiveHelperReferences(request.Code);
            if (pins.Length > 1) return ReferenceOnly("The active script references more than one generated helper.");
            string? artifact;
            if (pins.Length == 1)
            {
                if (!HelperArtifactStore.TryParseReference(pins[0], out var pinned)) return ReferenceOnly("The active script's helper reference is invalid.");
                artifact = pinned;
            }
            else
            {
                artifact = (await OneClickHelperService.GetCurrentAsync(profile.Id, store.Root))?.ArtifactId;
                if (artifact == null)
                {
                    var selected = profile.Files.Where(f => f.IncludeInNextBuild && !f.BuilderOnly &&
                        f.RelativePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && profile.Files.Any(index =>
                            ProjectFileStore.Normalize(index.RelativePath).Equals($"helpers/{f.Sha256}/members.json", StringComparison.OrdinalIgnoreCase)))
                        .Select(f => f.Sha256.ToLowerInvariant()).Distinct().Take(2).ToArray();
                    if (selected.Length != 1) return ReferenceOnly(selected.Length == 0
                        ? "Maker found the method, but there is no selected callable helper or supported automatic runtime for this project."
                        : "The project has several helpers. Pin one in the active script to identify its callable methods.");
                    artifact = selected[0];
                }
            }
            string reference = HelperArtifactStore.ReferencePrefix + artifact;
            var dll = ProjectFileStore.Find(ProjectFileStore.CreateContext(profile, selectedOnly: true), reference);
            if (dll == null) return ReferenceOnly("The chosen helper DLL is missing from this project's build selection.");
            if (row.System == "Unity IL2CPP" && Il2CppIndex(profile) is { } sourceIndex &&
                !ProjectFileStore.Normalize(sourceIndex.RelativePath).Equals($"helpers/{artifact}/members.json", StringComparison.OrdinalIgnoreCase))
                return ReferenceOnly("The IL2CPP symbol comes from a different helper index than the active script.");

            var helper = new GameHelperManifest { ProjectId = profile.Id, ArtifactId = artifact };
            var matches = await HelperMemberIndexService.FindMethodsAsync(profile, helper, row.Owner, item =>
                item.Type == row.Owner && item.Member == row.Name && item.Module.Equals(row.Module, StringComparison.OrdinalIgnoreCase) &&
                (item.MetadataToken == 0 || row.MetadataToken == 0 || item.MetadataToken == row.MetadataToken) && SameMethodSignature(row, item.Signature));
            if (matches.Total != 1) return ReferenceOnly(matches.Total == 0
                ? "The chosen helper has no matching method and overload." : "The chosen helper index contains multiple matches for this overload.");
            var member = matches.Items[0];
            if (!member.Available) return ReferenceOnly(string.IsNullOrWhiteSpace(member.Reason) ? "This method is unavailable in the chosen helper." : member.Reason);
            if (string.IsNullOrEmpty(member.HelperSignature) || string.IsNullOrEmpty(member.AccessPath) && string.IsNullOrEmpty(member.ReceiverType))
                return ReferenceOnly("The helper has no callable method path rooted at its game entry point for this symbol.");
            var starter = profile.Files.SingleOrDefault(f => ProjectFileStore.Normalize(f.RelativePath)
                .Equals($"helpers/{artifact}/Example.csx", StringComparison.OrdinalIgnoreCase));
            if (starter == null) return ReferenceOnly("The chosen helper has no registered starter identifying its game entry point.");
            return await Task.Run(() => VerifyHelperCall(member, dll, starter, artifact, pins.Length == 0 ? $"#r \"{reference}\"" : null, profile, request));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or BadImageFormatException or JsonException or ArgumentException)
        {
            return ReferenceOnly("The project helper binding could not be verified. " + error.Message);
        }
    }

    private static bool SameMethodSignature(NetworkMethodRow row, string indexed)
    {
        if (row.Signature == indexed) return true;
        if (row.Signature.StartsWith("static ", StringComparison.Ordinal) != indexed.StartsWith("static ", StringComparison.Ordinal)) return false;
        var found = MethodSignatureDetails.FromCSharpSignature(row.Signature, row.Name);
        var saved = MethodSignatureDetails.FromCSharpSignature(indexed, row.Name);
        return found.ReturnType != null && found.ReturnType == saved.ReturnType && found.Parameters != null && saved.Parameters != null &&
            found.Parameters.Count == saved.Parameters.Count && found.Parameters.Zip(saved.Parameters)
                .All(pair => pair.First.Type != null && pair.First.Type == pair.Second.Type && pair.First.Modifier == pair.Second.Modifier);
    }

    // Compile a synthetic expression against the exact saved helper metadata. No script runs and no DLL is loaded for execution.
    private static NetworkMethodBinding VerifyHelperCall(HelperMemberIndexEntry entry, ProjectFile dll, ProjectFile starter, string artifact, string? reference,
        GameProfile profile, MakerNetworkBindingRequest request)
    {
        if (entry.AccessPath?.Length > 2048 || entry.ReceiverType?.Length > 2048 || entry.HelperSignature!.Length > 8192)
            return ReferenceOnly("The recorded helper path or signature exceeds the supported size.");
        if (starter.Size > 128_000) return ReferenceOnly("The helper starter exceeds the supported size.");
        using var starterStream = OpenVerified(starter);
        using var reader = new StreamReader(starterStream);
        var starterRoot = CSharpSyntaxTree.ParseText(reader.ReadToEnd(), new CSharpParseOptions(kind: SourceCodeKind.Script)).GetCompilationUnitRoot();
        var creations = starterRoot.DescendantNodes().OfType<VariableDeclaratorSyntax>().Where(v => v.Identifier.ValueText == "game")
            .Select(v => v.Initializer?.Value).OfType<ObjectCreationExpressionSyntax>()
            .Where(c => c.ArgumentList?.Arguments is [{ Expression: IdentifierNameSyntax id }] && id.Identifier.ValueText == "Api").Take(2).ToArray();
        if (creations.Length != 1) return ReferenceOnly("The helper starter does not identify a unique game constructor taking Api.");

        using var dllStream = OpenVerified(dll);
        var metadata = MetadataReference.CreateFromStream(dllStream);
        var options = ScriptOptions.Default.AddReferences(typeof(ScriptCompletionGlobals).Assembly, typeof(ITrainerScriptApi).Assembly)
            .AddReferences(metadata).AddImports("System", "System.Threading", "System.Threading.Tasks", "TrainerStudio.Core");
        var probe = new StringBuilder();
        foreach (var directive in starterRoot.Usings.Where(u => u.Alias == null && u.StaticKeyword.RawKind == 0 && u.Name != null))
            probe.Append("using ").Append(directive.Name).AppendLine(";");
        probe.Append("var game = new ").Append(creations[0].Type).AppendLine("(Api);");
        string? accessPath = entry.AccessPath;
        string? localReceiver = null;
        INamedTypeSymbol? expectedReceiver = null;
        if (string.IsNullOrEmpty(accessPath))
        {
            var prelude = CSharpScript.Create(probe.ToString(), options, typeof(ScriptCompletionGlobals)).GetCompilation();
            var preludeTree = prelude.SyntaxTrees.Single();
            var starterConstructor = preludeTree.GetRoot().DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Single();
            var entryGame = prelude.GetSemanticModel(preludeTree).GetTypeInfo(starterConstructor).Type as INamedTypeSymbol;
            var helperAssembly = prelude.GetAssemblyOrModuleSymbol(metadata) as IAssemblySymbol;
            expectedReceiver = helperAssembly?.GetTypeByMetadataName(entry.ReceiverType!);
            if (entryGame == null || expectedReceiver == null || !SymbolEqualityComparer.Default.Equals(entryGame.ContainingAssembly, helperAssembly))
                return ReferenceOnly("The generated proxy has no verified receiver type rooted at the helper's game entry point.");
            var candidates = ManagedReceiverPaths.Find(entryGame, expectedReceiver);
            var locals = request.Position is > 0 ? ManagedReceiverPaths.InScope(request.Code, request.Position.Value, profile, options, metadata, entry.ReceiverType!) : [];
            string[] choices = candidates.Paths.Concat(locals).Distinct(StringComparer.Ordinal).ToArray();
            if (choices.Length == 0)
                return ReferenceOnly(candidates.Partial ? "The bounded receiver search found no rooted path to " + entry.ReceiverType + "." :
                    "This method needs an existing " + entry.ReceiverType + " instance. No named helper path or initialized script receiver of that type is available here.");
            if (request.ReceiverPath != null && !choices.Contains(request.ReceiverPath, StringComparer.Ordinal))
                return new("receiver", "The previous receiver is unavailable. Choose a current helper object.", ReceiverChoices: choices);
            if (request.ReceiverPath == null && (choices.Length != 1 || candidates.Partial))
                return new("receiver", "Choose the game object that should receive this method call.", ReceiverChoices: choices);
            string memberName = entry.HelperName ?? entry.Member;
            if (!SyntaxFacts.IsValidIdentifier(memberName)) return ReferenceOnly("The helper does not identify a callable proxy member name.");
            string selected = request.ReceiverPath ?? choices[0];
            if (locals.Contains(selected, StringComparer.Ordinal))
            {
                localReceiver = selected;
                probe.Append(expectedReceiver.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)).AppendLine(" __selectedReceiver = default!;");
            }
            accessPath = (localReceiver == null ? selected : "__selectedReceiver") + "." + memberName;
        }
        else if (request.ReceiverPath != null)
            return new("stale", "The helper now records a different method receiver. Refresh the method list.");
        var access = SyntaxFactory.ParseExpression(accessPath);
        if (access is not MemberAccessExpressionSyntax member || access.ContainsDiagnostics || localReceiver == null && GameRoot(access) == null)
            return ReferenceOnly("The helper does not identify a callable path from its game entry point.");
        var details = MethodSignatureDetails.FromCSharpSignature(entry.HelperSignature!, member.Name.Identifier.Text);
        if (details.Parameters == null || details.Parameters.Any(p => p.Type == null))
            return ReferenceOnly("The generated helper signature does not identify the types needed to select this overload.");
        var arguments = new List<string>();
        for (int i = 0; i < details.Parameters.Count; i++)
        {
            var p = details.Parameters[i];
            probe.Append(p.Type).Append(" __argument").Append(i).AppendLine(" = default!;");
            string prefix = p.Modifier switch { "in" or "ref readonly" => "in ", "ref" => "ref ", "out" => "out ", _ => "" };
            arguments.Add(prefix + "__argument" + i);
        }
        probe.Append(access).Append('(').AppendJoin(", ", arguments).AppendLine(");");
        var compilation = CSharpScript.Create(probe.ToString(), options, typeof(ScriptCompletionGlobals)).GetCompilation();
        if (compilation.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
            return ReferenceOnly("The indexed overload does not compile against the registered helper's game entry point.");
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var root = tree.GetRoot();
        var invocation = root.DescendantNodes().OfType<InvocationExpressionSyntax>().Single();
        var constructor = root.DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Single();
        var assembly = compilation.GetAssemblyOrModuleSymbol(metadata);
        if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method || model.GetTypeInfo(constructor).Type is not { } game ||
            method.IsGenericMethod || expectedReceiver != null && method.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) != expectedReceiver.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ||
            !SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, assembly) ||
            !SymbolEqualityComparer.Default.Equals(game.ContainingAssembly, assembly))
            return ReferenceOnly("The exact overload could not be resolved on the registered helper.");
        // A successful invocation alone permits numeric conversions, optional arguments and params expansion.
        // The indexed wrapper must also have identical parameter types, modifiers and arity.
        var declared = root.DescendantNodes().OfType<VariableDeclarationSyntax>().Where(d =>
            d.Variables[0].Identifier.ValueText.StartsWith("__argument", StringComparison.Ordinal)).ToArray();
        if (method.Parameters.Length != details.Parameters.Count || method.Parameters.Where((p, i) =>
            !SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(declared[i].Type).Type, p.Type) || ParameterModifier(p) != details.Parameters[i].Modifier).Any())
            return ReferenceOnly("The compiled overload does not have the parameter types recorded in the helper index.");
        if (details.ReturnType is { } resultType && !SymbolEqualityComparer.Default.Equals(method.ReturnType,
            model.GetSpeculativeTypeInfo(invocation.SpanStart, SyntaxFactory.ParseTypeName(resultType), SpeculativeBindingOption.BindAsTypeOrNamespace).Type))
            return ReferenceOnly("The compiled overload does not have the return type recorded in the helper index.");
        // Retain rooted access through a base-class cast even in a script without the starter's using directives.
        var target = invocation.Expression;
        var casts = target.DescendantNodes().OfType<CastExpressionSyntax>().Select(c => c.Type);
        var path = target.ReplaceNodes(casts, (type, _) => SyntaxFactory.ParseTypeName(
            model.GetTypeInfo(type).Type!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
        var parameters = method.Parameters.Select(p => new MethodParameterDetail(p.Name, p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            ParameterModifier(p), CompiledDefault(p), p.IsOptional)).ToArray();
        string gameType = game.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string displayedPath, callTarget;
        if (localReceiver != null) displayedPath = callTarget = localReceiver + "." + member.Name.Identifier.Text;
        else
        {
            var receiver = GameRoot(path)!;
            displayedPath = path.ToString();
            callTarget = path.ReplaceNode(receiver, SyntaxFactory.ParseExpression($"new {gameType}(Api)").WithTriviaFrom(receiver)).ToString();
        }
        bool overloaded = model.GetMemberGroup(invocation.Expression).OfType<IMethodSymbol>().Any(candidate =>
            !SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, method.OriginalDefinition) && model.IsAccessible(invocation.SpanStart, candidate));
        return new("helper", "Verified the generated helper overload against this project's DLL.", artifact, reference, displayedPath,
            gameType.StartsWith("global::", StringComparison.Ordinal) ? gameType[8..] : gameType, entry.HelperSignature, parameters,
            method.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), callTarget, overloaded);
    }

    private static string? ParameterModifier(IParameterSymbol p) => p.RefKind switch
    {
        RefKind.Out => "out", RefKind.Ref => "ref", RefKind.In => "in", RefKind.RefReadOnlyParameter => "ref readonly",
        _ when p.IsParams => "params", _ => null
    };

    private static string? CompiledDefault(IParameterSymbol parameter)
    {
        if (!parameter.HasExplicitDefaultValue) return null;
        string display = parameter.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat.WithParameterOptions(
            SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeDefaultValue));
        int separator = display.IndexOf(" = ", StringComparison.Ordinal);
        return separator < 0 ? null : display[(separator + 3)..];
    }

    private static IdentifierNameSyntax? GameRoot(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax id when id.Identifier.ValueText == "game" => id,
        MemberAccessExpressionSyntax member when member.IsKind(SyntaxKind.SimpleMemberAccessExpression) && member.Name is IdentifierNameSyntax => GameRoot(member.Expression),
        ParenthesizedExpressionSyntax parens => GameRoot(parens.Expression),
        CastExpressionSyntax cast => GameRoot(cast.Expression),
        _ => null
    };

    private static FileStream OpenVerified(ProjectFile file)
    {
        ProjectFileStore.Validate([file]);
        if (!Path.IsPathFullyQualified(file.StoredPath)) throw new InvalidDataException("The helper file has no registered local path.");
        var stream = File.OpenRead(file.StoredPath);
        try
        {
            if (stream.Length != file.Size || !Convert.ToHexString(SHA256.HashData(stream)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"The registered helper file '{file.RelativePath}' changed.");
            stream.Position = 0;
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }
}
