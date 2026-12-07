using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record ScriptSignatureParameter(int[] Label, string? Documentation);
public sealed record ScriptSignature(string Label, string? Documentation, IReadOnlyList<ScriptSignatureParameter> Parameters, int ActiveParameter);
public sealed record ScriptSignatureHelp(IReadOnlyList<ScriptSignature> Signatures, int ActiveSignature, int ActiveParameter);

public sealed partial class ScriptCompletionService
{
    public Task<ScriptSignatureHelp?> GetSignatureHelpAsync(string code, int position, CancellationToken cancellationToken = default,
        ScriptAssetContext? assets = null) => WithDocumentAsync<ScriptSignatureHelp>(code, position, cancellationToken, assets,
            (document, root, token) => SignaturesAsync(document, root, position, token));

    private static async Task<ScriptSignatureHelp?> SignaturesAsync(Document document, SyntaxNode root, int position, CancellationToken token)
    {
        if (position == 0) return null;
        var list = root.FindToken(position - 1).Parent?.AncestorsAndSelf().OfType<ArgumentListSyntax>().FirstOrDefault(args =>
            args.OpenParenToken.Span.End <= position && (args.CloseParenToken.IsMissing || position <= args.CloseParenToken.SpanStart));
        if (list?.Parent is not (InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax or ConstructorInitializerSyntax)) return null;
        var model = await document.GetSemanticModelAsync(token).ConfigureAwait(false);
        if (model is null) return null;
        var call = list.Parent;
        var info = model.GetSymbolInfo(call, token);
        var resolved = info.Symbol as IMethodSymbol;
        IEnumerable<ISymbol> alternatives = info.CandidateSymbols;
        if (call is InvocationExpressionSyntax invocation)
        {
            alternatives = alternatives.Concat(model.GetMemberGroup(invocation.Expression, token));
            if (model.GetTypeInfo(invocation.Expression, token).Type is INamedTypeSymbol { DelegateInvokeMethod: { } invoke })
                alternatives = alternatives.Append(invoke);
        }
        else if (call is BaseObjectCreationExpressionSyntax && model.GetTypeInfo(call, token).Type is INamedTypeSymbol type)
            alternatives = alternatives.Concat(type.InstanceConstructors);
        else if (call is ConstructorInitializerSyntax)
            alternatives = alternatives.Concat(model.GetMemberGroup(call, token));

        var methods = new List<IMethodSymbol>();
        var definitions = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var method in (resolved is null ? alternatives : alternatives.Prepend(resolved)).OfType<IMethodSymbol>())
            if (model.IsAccessible(position, method) && definitions.Add(method.OriginalDefinition)) methods.Add(method);
        if (methods.Count == 0) return null;

        int argument = list.Arguments.GetSeparators().Count(comma => comma.Span.End <= position);
        var entries = methods.Select(method => (Method: method, Signature: FormatSignature(method, list, argument, token)))
            .OrderBy(item => item.Method.Parameters.Length).ThenBy(item => item.Signature.Label, StringComparer.Ordinal).ToList();
        int selected = entries.FindIndex(item => SymbolEqualityComparer.Default.Equals(item.Method, resolved));
        if (selected < 0)
            selected = Enumerable.Range(0, entries.Count).MinBy(i => OverloadPenalty(entries[i].Method, list, argument, model));
        return new(entries.Select(entry => entry.Signature).ToArray(), selected, entries[selected].Signature.ActiveParameter);
    }

    private static int ParameterIndex(IMethodSymbol method, SeparatedSyntaxList<ArgumentSyntax> arguments, int index)
    {
        var name = index < arguments.Count ? arguments[index].NameColon?.Name.Identifier.ValueText : null;
        if (name is not null)
            for (int i = 0; i < method.Parameters.Length; i++)
                if (method.Parameters[i].Name == name) return i;
        return index;
    }

    // Roslyn supplies the resolved overload whenever the invocation already binds.
    // While typing, rank the remaining candidates using names, slots and conversions.
    private static int OverloadPenalty(IMethodSymbol method, ArgumentListSyntax list, int argument, SemanticModel model)
    {
        var parameters = method.Parameters;
        bool variadic = parameters.LastOrDefault()?.IsParams == true;
        int score = argument >= parameters.Length && !variadic && (argument > 0 || list.Arguments.Count != 0) ? 1000 : 0;
        for (int i = 0; i < list.Arguments.Count; i++)
        {
            var input = list.Arguments[i];
            int slot = ParameterIndex(method, list.Arguments, i);
            if (input.NameColon is { } named && !parameters.Any(p => p.Name == named.Name.Identifier.ValueText)) { score += 1000; continue; }
            if (slot >= parameters.Length && !variadic) { score += 1000; continue; }
            if (input.Expression.IsMissing) continue;
            var parameter = parameters[Math.Min(slot, parameters.Length - 1)];
            var conversion = model.ClassifyConversion(input.Expression, parameter.Type);
            if (!conversion.IsImplicit && parameter.IsParams && parameter.Type is IArrayTypeSymbol array)
                conversion = model.ClassifyConversion(input.Expression, array.ElementType);
            score += conversion.IsIdentity ? 0 : conversion.IsImplicit ? 1 : 100;
        }
        return score;
    }

    private static readonly SymbolDisplayFormat ParameterFormat = SymbolDisplayFormat.MinimallyQualifiedFormat.WithParameterOptions(
        SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeDefaultValue |
        SymbolDisplayParameterOptions.IncludeParamsRefOut);

    private static ScriptSignature FormatSignature(IMethodSymbol method, ArgumentListSyntax list, int argument, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool global = method.ContainingType?.ToDisplayString() == typeof(ScriptCompletionGlobals).FullName &&
            method.ContainingAssembly?.Identity.Name == typeof(ScriptCompletionGlobals).Assembly.GetName().Name;
        var format = SymbolDisplayFormat.MinimallyQualifiedFormat.WithMemberOptions(SymbolDisplayMemberOptions.IncludeType |
            (global || method.MethodKind == MethodKind.LocalFunction ? SymbolDisplayMemberOptions.None : SymbolDisplayMemberOptions.IncludeContainingType));
        var label = new StringBuilder(method.ToDisplayString(format)).Append('(');
        XElement? doc = null;
        var xml = method.GetDocumentationCommentXml(cancellationToken: token);
        if (!string.IsNullOrWhiteSpace(xml))
            try { doc = XElement.Parse(xml); } catch (XmlException) { /* Incomplete XML comments can occur mid-edit. */ }
        var parameters = new List<ScriptSignatureParameter>();
        foreach (var parameter in method.Parameters)
        {
            if (parameters.Count > 0) label.Append(", ");
            int start = label.Length;
            label.Append(parameter.ToDisplayString(ParameterFormat));
            parameters.Add(new([start, label.Length], DocText(doc?.Elements("param").FirstOrDefault(p => (string?)p.Attribute("name") == parameter.Name))));
        }
        string? documentation = DocText(doc?.Element("summary"));
        if (documentation is null && global && ApiHelp.TryGetValue(method.Name, out var help)) documentation = help;
        int active = Math.Clamp(ParameterIndex(method, list.Arguments, argument), 0, Math.Max(0, parameters.Count - 1));
        return new(label.Append(')').ToString(), documentation, parameters, active);
    }

    private static string? DocText(XElement? element)
    {
        if (element is null) return null;
        var text = string.Concat(element.DescendantNodes().Select(node => node switch
        {
            XText part => part.Value,
            XElement e when e.Name.LocalName is "paramref" or "typeparamref" => (string?)e.Attribute("name"),
            XElement e when e.Name.LocalName == "see" && e.IsEmpty => (string?)e.Attribute("langword") ?? ((string?)e.Attribute("cref"))?.Split(':').Last(),
            _ => null
        }));
        return string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
