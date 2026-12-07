using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using TrainerStudio.Scripting;

namespace TrainerStudio.MakerHost;

internal static class ManagedReceiverPaths
{
    internal sealed record Result(IReadOnlyList<string> Paths, bool Partial);
    private sealed record Edge(string Name, INamedTypeSymbol Type);
    private const int MaximumDepth = 7, MaximumTypes = 16_000, MaximumProperties = 200_000, MaximumPaths = 24;

    // Only ordinary, readable object properties on the generated DLL can participate. An array or collection
    // needs an identity chosen by the script, and a method is never called to discover a receiver.
    internal static Result Find(INamedTypeSymbol game, INamedTypeSymbol target)
    {
        var comparer = SymbolEqualityComparer.Default;
        var graph = new Dictionary<INamedTypeSymbol, List<Edge>>(comparer);
        var parents = new Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>>(comparer);
        var discovered = new HashSet<INamedTypeSymbol>(comparer) { game };
        var targets = new HashSet<INamedTypeSymbol>(comparer);
        var queue = new Queue<(INamedTypeSymbol Type, int Depth)>();
        queue.Enqueue((game, 0));
        bool partial = false;
        int propertyCount = 0;
        while (queue.TryDequeue(out var next))
        {
            if (IsReceiver(next.Type, target)) { targets.Add(next.Type); continue; }
            if (next.Depth == MaximumDepth) continue;
            var edges = new List<Edge>();
            graph.Add(next.Type, edges);
            foreach (var property in Properties(next.Type, game))
            {
                if (++propertyCount > MaximumProperties) { partial = true; break; }
                var type = (INamedTypeSymbol)property.Type;
                if (discovered.Add(type))
                {
                    if (discovered.Count > MaximumTypes) { partial = true; break; }
                    queue.Enqueue((type, next.Depth + 1));
                }
                edges.Add(new(Escaped(property.Name), type));
                if (!parents.TryGetValue(type, out var owners)) parents.Add(type, owners = []);
                owners.Add(next.Type);
            }
            if (partial) break;
            edges.Sort((left, right) => StringComparer.Ordinal.Compare(left.Name, right.Name));
        }
        // Discard unrelated branches before enumerating paths. The SDK may contain thousands of static type groups.
        var useful = new HashSet<INamedTypeSymbol>(targets, comparer);
        var reverse = new Queue<INamedTypeSymbol>(targets);
        while (reverse.TryDequeue(out var type))
            if (parents.TryGetValue(type, out var owners))
                foreach (var owner in owners)
                    if (useful.Add(owner)) reverse.Enqueue(owner);
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        var ancestry = new HashSet<INamedTypeSymbol>(comparer);
        int visits = 0;
        Visit(game, "game", 0);
        return new(paths.ToArray(), partial);

        void Visit(INamedTypeSymbol current, string path, int depth)
        {
            if (!useful.Contains(current) || !ancestry.Add(current)) return;
            if (targets.Contains(current))
            {
                paths.Add(comparer.Equals(current, target) ? path : "((" + target.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ")" + path + ")");
            }
            else if (depth < MaximumDepth && graph.TryGetValue(current, out var children))
                foreach (var child in children)
                {
                    if (!useful.Contains(child.Type)) continue;
                    if (paths.Count == MaximumPaths || ++visits > MaximumProperties || path.Length + child.Name.Length > 1980) { partial = true; break; }
                    Visit(child.Type, path + "." + child.Name, depth + 1);
                }
            ancestry.Remove(current);
        }
    }

    private static bool IsReceiver(INamedTypeSymbol type, INamedTypeSymbol target)
    {
        for (var current = type; current != null; current = current.BaseType)
            if (SymbolEqualityComparer.Default.Equals(current, target)) return true;
        return false;
    }

    internal static IReadOnlyList<string> InScope(string code, int position, GameProfile profile, ScriptOptions options,
        PortableExecutableReference metadata, string receiverType)
    {
        var compilation = CSharpScript.Create(code, ScriptAssetResolvers.Apply(options, ProjectFileStore.CreateContext(profile)),
            typeof(ScriptCompletionGlobals)).GetCompilation();
        var target = (compilation.GetAssemblyOrModuleSymbol(metadata) as IAssemblySymbol)?.GetTypeByMetadataName(receiverType);
        var tree = compilation.SyntaxTrees.FirstOrDefault(t => t.FilePath.Length == 0 && t.Length == code.Length);
        if (target == null || tree == null) return [];
        var model = compilation.GetSemanticModel(tree);
        var variables = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var symbol in model.LookupSymbols(position))
        {
            ITypeSymbol? type = symbol switch
            {
                ILocalSymbol local => local.Type,
                IFieldSymbol field when field.ContainingType.IsScriptClass => field.Type,
                IParameterSymbol p when p.RefKind != RefKind.Out => p.Type,
                _ => null
            };
            if (!SymbolEqualityComparer.Default.Equals(target, type)) continue;
            var syntax = symbol.DeclaringSyntaxReferences.FirstOrDefault(r => r.SyntaxTree == tree && r.Span.End <= position)?.GetSyntax();
            if (syntax == null || model.GetDiagnostics(syntax.Span).Any(d => d.Severity == DiagnosticSeverity.Error)) continue;
            if (syntax is not ParameterSyntax && (syntax is not VariableDeclaratorSyntax { Initializer.Value: { } value } || EmptyReceiver(value))) continue;
            string name = Escaped(symbol.Name);
            // LookupSymbols can include a later declaration or inaccessible members of an enclosing type.
            var bound = model.GetSpeculativeSymbolInfo(position, SyntaxFactory.IdentifierName(name), SpeculativeBindingOption.BindAsExpression).Symbol;
            if (SymbolEqualityComparer.Default.Equals(bound, symbol)) variables.Add(name);
            if (variables.Count == MaximumPaths) break;
        }
        return variables.ToArray();
    }

    private static bool EmptyReceiver(ExpressionSyntax value) => value switch
    {
        ParenthesizedExpressionSyntax group => EmptyReceiver(group.Expression),
        CastExpressionSyntax cast => EmptyReceiver(cast.Expression),
        PostfixUnaryExpressionSyntax suppression when suppression.IsKind(SyntaxKind.SuppressNullableWarningExpression) => EmptyReceiver(suppression.Operand),
        _ => value.IsKind(SyntaxKind.NullLiteralExpression) || value.IsKind(SyntaxKind.DefaultLiteralExpression) || value.IsKind(SyntaxKind.DefaultExpression)
    };

    private static IEnumerable<IPropertySymbol> Properties(INamedTypeSymbol owner, INamedTypeSymbol game)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var typesAlias = SymbolEqualityComparer.Default.Equals(owner, game) ? game.GetMembers("Types").OfType<IPropertySymbol>().FirstOrDefault() : null;
        for (var current = owner; current != null && SymbolEqualityComparer.Default.Equals(current.ContainingAssembly, game.ContainingAssembly); current = current.BaseType)
            foreach (var p in current.GetMembers().OfType<IPropertySymbol>())
            {
                if (!names.Add(p.Name) || !p.CanBeReferencedByName || p.IsStatic || p.IsIndexer || p.GetMethod?.DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.Public ||
                    p.Type is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsGenericType: false } next ||
                    !SymbolEqualityComparer.Default.Equals(next.ContainingAssembly, game.ContainingAssembly)) continue;
                // The generated Game.Statics property is the compatibility alias for the same Game.Types object.
                if (p.Name == "Statics" && typesAlias != null && SymbolEqualityComparer.Default.Equals(typesAlias.Type, next)) continue;
                yield return p;
            }
    }

    private static string Escaped(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ||
        SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
}
