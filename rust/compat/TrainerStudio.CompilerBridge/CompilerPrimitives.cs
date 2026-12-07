using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Completion;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Scripting;
using Microsoft.CodeAnalysis.Text;
using TrainerStudio.Core;

namespace TrainerStudio.CompilerBridge;

/// <summary>Third-party Roslyn primitives only. Rust supplies approved asset maps
/// and expressions; this layer does not plan helpers or enforce app policy.</summary>
public static class CompilerPrimitives
{
    static readonly CSharpParseOptions Parse = new(LanguageVersion.Latest, kind: SourceCodeKind.Script);
    static readonly string[] Imports = ["System", "System.Threading", "System.Threading.Tasks", "TrainerStudio.Core"];
    static readonly Lazy<MefHostServices> Mef = new(() => MefHostServices.Create(MefHostServices.DefaultAssemblies.Concat([typeof(CompletionService).Assembly, Assembly.Load("Microsoft.CodeAnalysis.CSharp.Features")]).Distinct()));
    public static Script<object> CreateScript(string code, JsonObject request, Type? globalsType = null)
    {
        var options = ScriptOptions.Default.AddReferences(typeof(CompilerGlobals).Assembly, typeof(ITrainerScriptApi).Assembly).AddImports(Imports)
            .WithMetadataResolver(new ApprovedMetadata(request, ScriptOptions.Default.MetadataResolver)).WithSourceResolver(new ApprovedSources(request));
        return CSharpScript.Create(code, options, globalsType ?? typeof(CompilerGlobals));
    }
    public static async Task<object?> InvokeAsync(string method, JsonObject request, CancellationToken cancellation)
    {
        string code = request["code"]?.GetValue<string>() ?? "";
        return method switch
        {
            "syntax" => Syntax(code),
            "frameworks" => new { names = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Append(typeof(ScriptInputs).Assembly.Location).SelectMany(p => new[] { p, Path.GetFileNameWithoutExtension(p), Path.GetFileName(p) }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() },
            "bindExpressions" => Bind(request),
            "compile" => Compile(code, request, cancellation),
            "emitLibrary" => EmitLibrary(request, cancellation),
            "complete" => await Complete(code, request, cancellation),
            _ => throw new ArgumentException("Unknown compiler primitive: " + method)
        };
    }
    static object DiagnosticValue(Diagnostic d)
    {
        var span = d.Location.GetLineSpan().StartLinePosition;
        return new { severity = d.Severity.ToString(), message = d.GetMessage(CultureInfo.InvariantCulture), line = span.Line + 1, column = span.Character + 1, code = d.Id };
    }
    static object Compile(string code, JsonObject request, CancellationToken cancellation)
    {
        var diagnostics = CreateScript(code, request).Compile(cancellation);
        return new { success = !diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error), diagnostics = diagnostics.Select(DiagnosticValue).ToArray() };
    }
    static object EmitLibrary(JsonObject request, CancellationToken cancellation)
    {
        var trees = request["sources"]!.AsArray().Select(source => CSharpSyntaxTree.ParseText(source!["content"]!.GetValue<string>(),
            new CSharpParseOptions(LanguageVersion.CSharp12), source["name"]!.GetValue<string>(), System.Text.Encoding.UTF8, cancellation));
        var references = request["references"]!.AsArray().Select(path => MetadataReference.CreateFromFile(path!.GetValue<string>()));
        var compilation = CSharpCompilation.Create(request["assemblyName"]!.GetValue<string>(), trees, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release, platform: Platform.X64,
                nullableContextOptions: NullableContextOptions.Enable, deterministic: true));
        using var image = new MemoryStream(); using var symbols = new MemoryStream();
        var result = compilation.Emit(image, symbols, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(debugInformationFormat: Microsoft.CodeAnalysis.Emit.DebugInformationFormat.PortablePdb), cancellationToken: cancellation);
        return new { success = result.Success, diagnostics = result.Diagnostics.Select(DiagnosticValue).ToArray(),
            image = result.Success ? Convert.ToBase64String(image.ToArray()) : null, symbols = result.Success ? Convert.ToBase64String(symbols.ToArray()) : null };
    }
    static object Syntax(string code)
    {
        var root = CSharpSyntaxTree.ParseText(code, Parse).GetRoot();
        return new
        {
            directives = root.DescendantTrivia(descendIntoTrivia: true).Select(t => t.GetStructure()).Where(n => n is ReferenceDirectiveTriviaSyntax or LoadDirectiveTriviaSyntax).Select(n => new { load = n is LoadDirectiveTriviaSyntax, path = n is ReferenceDirectiveTriviaSyntax r ? r.File.ValueText : ((LoadDirectiveTriviaSyntax)n!).File.ValueText, start = n!.SpanStart, length = n.Span.Length, active = ((DirectiveTriviaSyntax)n).IsActive }).ToArray(),
            bindings = root.DescendantNodes().Select(n => n switch { VariableDeclaratorSyntax v => v.Identifier.ValueText, ParameterSyntax p => p.Identifier.ValueText, PropertyDeclarationSyntax p => p.Identifier.ValueText, UsingDirectiveSyntax u => u.Alias?.Name.Identifier.ValueText, _ => null }).Where(n => n is not null).ToArray(),
            calls = root.DescendantNodes().OfType<InvocationExpressionSyntax>().Select(call => new { receiver = call.Expression is MemberAccessExpressionSyntax m ? m.Expression.WithoutTrivia().ToString() : "", name = call.Expression is MemberAccessExpressionSyntax member ? member.Name.Identifier.ValueText : call.Expression is IdentifierNameSyntax identifier ? identifier.Identifier.ValueText : "", nameSyntax = call.Expression is MemberAccessExpressionSyntax member2 ? member2.Name.WithoutTrivia().ToString() : call.Expression.WithoutTrivia().ToString(), typeArguments = call.Expression is MemberAccessExpressionSyntax { Name: GenericNameSyntax g } ? g.TypeArgumentList.Arguments.Select(t => t.WithoutTrivia().ToString()).ToArray() : [], arguments = call.ArgumentList.Arguments.Select(a => new { name = a.NameColon?.Name.Identifier.ValueText, modifier = a.RefKindKeyword.ValueText, expression = Expression(a.Expression), syntax = a.ToString() }).ToArray(), syntax = call.ArgumentList.WithoutTrivia().ToString(), diagnostics = call.ContainsDiagnostics, line = call.GetLocation().GetLineSpan().StartLinePosition.Line + 1, column = call.GetLocation().GetLineSpan().StartLinePosition.Character + 1 }).ToArray(),
            creations = root.DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Select(creation => new { type = creation.Type.WithoutTrivia().ToString(), arguments = creation.ArgumentList?.Arguments.Select(a => Expression(a.Expression)).ToArray() ?? [], assignments = creation.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>().Select(a => new { name = a.Left.WithoutTrivia().ToString(), expression = Expression(a.Right) }).ToArray() }).ToArray(),
            diagnostics = root.GetDiagnostics().Select(DiagnosticValue).ToArray()
        };
    }
    static object Expression(ExpressionSyntax expression) => expression switch
    {
        LiteralExpressionSyntax literal => new { kind = "literal", value = literal.Token.Value, type = literal.Token.Value?.GetType().FullName },
        PrefixUnaryExpressionSyntax unary => (object)new { kind = "unary", operation = unary.OperatorToken.ValueText, operand = Expression(unary.Operand) },
        ParenthesizedExpressionSyntax parentheses => new { kind = "parentheses", operand = Expression(parentheses.Expression) },
        CastExpressionSyntax cast => new { kind = "cast", type = cast.Type.WithoutTrivia().ToString(), operand = Expression(cast.Expression) },
        _ => new { kind = expression.Kind().ToString() }
    };
    static object Bind(JsonObject request)
    {
        string expressions = string.Join("\n", request["expressions"]!.AsArray().Select(e => e!.GetValue<string>() + ";"));
        var tree = CSharpSyntaxTree.ParseText("class PrimitiveBindings { void Bind() {\n" + expressions + "\n} }", new CSharpParseOptions(LanguageVersion.Latest));
        var paths = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Append(typeof(ScriptInputs).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase);
        var compilation = CSharpCompilation.Create("PrimitiveBindings", [tree], paths.Select(p => MetadataReference.CreateFromFile(p)), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var model = compilation.GetSemanticModel(tree);
        return new { calls = tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().Select(call =>
        {
            var operation = model.GetOperation(call) as IInvocationOperation;
            return new { diagnostics = model.GetDiagnostics(call.Span).Select(DiagnosticValue).ToArray(), owner = operation?.TargetMethod.ContainingType.ToDisplayString(), name = operation?.TargetMethod.Name, typeArguments = operation?.TargetMethod.TypeArguments.Select(t => t.SpecialType.ToString()).ToArray(), arguments = operation?.Arguments.Select(a => new { name = a.Parameter!.Name, constant = a.Value.ConstantValue.HasValue, isNull = a.Value.ConstantValue.HasValue && a.Value.ConstantValue.Value is null, type = a.Value.Type?.SpecialType.ToString(), value = a.Value.ConstantValue.HasValue ? Format(a.Value.ConstantValue.Value) : null }).ToArray() };
        }).ToArray() };
    }
    static string Format(object? value) => value is float f ? f.ToString("R", CultureInfo.InvariantCulture) : value is double d ? d.ToString("R", CultureInfo.InvariantCulture) : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    static async Task<object?> Complete(string code, JsonObject request, CancellationToken cancellation)
    {
        int position = request["position"]!.GetValue<int>();
        using var workspace = new AdhocWorkspace(Mef.Value);
        var script = CreateScript("", request); var compilation = script.GetCompilation();
        var id = ProjectId.CreateNewId();
        var project = ProjectInfo.Create(id, VersionStamp.Create(), "Script", "Script", LanguageNames.CSharp, compilationOptions: compilation.Options, parseOptions: Parse, metadataReferences: compilation.References, isSubmission: true, hostObjectType: typeof(CompilerGlobals));
        workspace.AddProject(project);
        var documentId = DocumentId.CreateNewId(id);
        var document = workspace.AddDocument(DocumentInfo.Create(documentId, "Control.csx", sourceCodeKind: SourceCodeKind.Script,
            loader: TextLoader.From(TextAndVersion.Create(SourceText.From(code), VersionStamp.Create()))));
        var root = await document.GetSyntaxRootAsync(cancellation); if (root is null) return null;
        string trivia = position > 0 ? root.FindTrivia(position - 1, findInsideTrivia: true).Kind().ToString() : "";
        string token = position > 0 ? root.FindToken(position - 1, findInsideTrivia: true).Kind().ToString() : "";
        var service = CompletionService.GetService(document)!;
        var list = await service.GetCompletionsAsync(document, position, CompletionTrigger.Invoke, cancellationToken: cancellation);
        if (list is null) return new { trivia, token, items = Array.Empty<object>() };
        var rows = new List<object>(); int limit = request["limit"]?.GetValue<int>() ?? 1000;
        foreach (var item in list.ItemsList.Take(limit))
        {
            var change = await service.GetChangeAsync(document, item, cancellationToken: cancellation);
            string description = (await service.GetDescriptionAsync(document, item, cancellation))?.Text ?? item.DisplayText;
            rows.Add(new { text = item.DisplayText, displayText = item.DisplayTextPrefix + item.DisplayText + item.DisplayTextSuffix, filterText = item.FilterText, sortText = item.SortText, description, insertionText = change.TextChange.NewText, start = change.TextChange.Span.Start, length = change.TextChange.Span.Length });
        }
        return new { trivia, token, items = rows, total = list.ItemsList.Count };
    }
    sealed class ApprovedMetadata(JsonObject request, MetadataReferenceResolver framework) : MetadataReferenceResolver
    {
        readonly Dictionary<string, string> paths = request["referenceMap"]?.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValue<string>(), StringComparer.OrdinalIgnoreCase) ?? new(StringComparer.OrdinalIgnoreCase);
        public override bool ResolveMissingAssemblies => true;
        public override PortableExecutableReference? ResolveMissingAssembly(MetadataReference definition, AssemblyIdentity identity) => paths.TryGetValue(identity.Name, out var path) ? MetadataReference.CreateFromFile(path, documentation: Documentation(path)) : framework.ResolveMissingAssembly(definition, identity);
        public override ImmutableArray<PortableExecutableReference> ResolveReference(string reference, string? baseFilePath, MetadataReferenceProperties properties)
        {
            if (paths.TryGetValue(reference, out var path)) return [MetadataReference.CreateFromFile(path, properties, Documentation(path))];
            // Rust explicitly lists approved framework identities; arbitrary path resolution is disabled.
            if (request["frameworkReferences"]?.AsArray().Any(v => v?.GetValue<string>().Equals(reference, StringComparison.OrdinalIgnoreCase) == true) == true)
                return framework.ResolveReference(reference, baseFilePath, properties);
            return [];
        }
        static DocumentationProvider Documentation(string path) => File.Exists(Path.ChangeExtension(path, ".xml")) ? XmlDocumentationProvider.CreateFromFile(Path.ChangeExtension(path, ".xml")) : DocumentationProvider.Default;
        public override bool Equals(object? other) => ReferenceEquals(this, other);
        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
    }
    sealed class ApprovedSources(JsonObject request) : SourceReferenceResolver
    {
        readonly Dictionary<string, string> paths = request["sourceMap"]?.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValue<string>(), StringComparer.OrdinalIgnoreCase) ?? new(StringComparer.OrdinalIgnoreCase);
        public override string? NormalizePath(string path, string? baseFilePath) => ResolveReference(path, baseFilePath);
        public override string? ResolveReference(string path, string? baseFilePath) => paths.GetValueOrDefault((baseFilePath ?? "") + "|" + path) ?? paths.GetValueOrDefault(path);
        public override Stream OpenRead(string resolvedPath) => paths.Values.Contains(resolvedPath, StringComparer.OrdinalIgnoreCase) ? File.OpenRead(resolvedPath) : throw new IOException("The source was not approved by the Rust service.");
        public override bool Equals(object? other) => ReferenceEquals(this, other);
        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
    }
}
