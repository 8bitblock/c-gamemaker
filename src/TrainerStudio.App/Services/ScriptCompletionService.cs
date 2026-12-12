using System.IO;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Completion;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Scripting;
using Microsoft.CodeAnalysis.Text;
using TrainerStudio.Core;
using TrainerStudio.Scripting;

namespace TrainerStudio.App.Services;

public sealed record ScriptCompletionItem(string Text, string DisplayText, string Description, string InsertionText, string? DetailId = null);
public sealed record ScriptCompletionResult(int Start, int Length, IReadOnlyList<ScriptCompletionItem> Items, bool IsIncomplete = false);

/// <summary>Metadata-only C# script analysis. No script is emitted or executed.</summary>
public sealed partial class ScriptCompletionService : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly object lifetimeGate = new();
    private AdhocWorkspace? workspace;
    private DocumentId? documentId;
    private string? workspaceAssets;
    private bool disposed;
    private const int MaximumSuggestions = 250;
    private const int MaximumDetailBatches = 4;
    private readonly Queue<Dictionary<string, CompletionDetail>> detailBatches = new();
    private static readonly Lazy<MefHostServices> Host = new(() => MefHostServices.Create(MefHostServices.DefaultAssemblies.Concat(new[]
    {
        typeof(CompletionService).Assembly,
        Assembly.Load("Microsoft.CodeAnalysis.CSharp.Features")
    }).Distinct()));
    private static readonly string[] Imports = ["System", "System.Threading", "System.Threading.Tasks", "TrainerStudio.Core"];
    private static readonly IReadOnlyDictionary<string, string> ApiHelp = new Dictionary<string, string>
    {
        ["Api"] = "The brokered trainer API for generated helpers. Example: var trainer = new GameHelper(Api). Helper builder creates the class and example script locally.",
        ["Read"] = "Read an integer or floating-point value from the attached process. Example: Read<int>(address).",
        ["Write"] = "Write an integer or floating-point value through the attached trainer session. Example: Write<int>(address, 100).",
        ["ReadBytes"] = "Read 1–4096 bytes through the attached trainer session. Use expected bytes as guards for CompareWrite.",
        ["CompareWrite"] = "Apply a bounded compare-checked byte transaction while the target is stopped. Check Applied/NotApplied/RolledBack/Uncertain; never retry automatically after a write failure.",
        ["Resolve"] = "Resolve an AddressRecipe for the current process session. Resolve again after restarting or reattaching.",
        ["Log"] = "Print a value in Maker's script output and Launcher's script results.",
        ["AssetPath"] = "Find an included project file by its relative name. Example: File.ReadAllText(AssetPath(\"settings.json\")).",
        ["ReportState"] = "Display a value read back from the target in Launcher, separately from script execution state.",
        ["Draw"] = "Draw lines, boxes, corner boxes, circles, health/progress bars, crosshairs, polygons, tracers, ESP overlays and text over the attached game. Call BeginFrame(width, height), add primitives (Line, Box, CornerBox, Circle, HealthBar, ProgressBar, Crosshair, Polygon, Text, Label, EspBox, Radar), then Present(). Coordinates use the viewport's top-left origin. FromWorldToScreen and Project3D project world points.",
        ["Delay"] = "Wait without blocking, with script cancellation. Example: await Delay(100).",
        ["Repeat"] = "Run an action a fixed number of times, waiting between calls. Example: await Repeat(10, 100, () => Log(\"Tick\")). Async actions are awaited; calls never overlap. Stop and the script deadline cancel the wait; an error stops the sequence.",
        ["WaitUntil"] = "Wait for a read-only condition, with cancellation. Example: if (!await WaitUntil(() => game.Player.Exists(), 10000)) { Log(\"Enter a match first.\"); return; }. Returns false on timeout; checks every 100 ms by default.",
        ["IteratePages"] = "Auto-paginate any offset/limit API until exhausted or maxItems is reached. Example: var all = IteratePages((offset, limit) => game.Project.Find(offset: offset, count: limit), pageSize: 200).",
        ["ForEach"] = "Iterate through every item in a collection or catalog, execute an action with index, and return a composable IterationResult. Pass continueOnError: true to collect errors without aborting.",
        ["ForEachAsync"] = "Asynchronously iterate through every item with an optional delay between items. Example: await ForEachAsync(items, async (item, i) => { Log(item); await Delay(20); }, continueOnError: true).",
        ["Collect"] = "Filter and transform any sequence into a composable IterationResult you can chain with .Filter(), .Map(), .Apply(), .GroupByKey(), or .ToSummary(). Example: Collect(game.Project.All(), e => e.Name, e => e.Kind == \"Item\").",
        ["Cancellation"] = "The script stop token. Check Cancellation.ThrowIfCancellationRequested() in long-running loops.",
        ["Inputs"] = "Create inputs in one script line, then use the returned value in your logic. Examples: Inputs.Text(\"name\", \"\"); Inputs.Toggle(\"enabled\", true); Inputs.Choice(\"mode\", \"Normal\", new[] { \"Normal\", \"Fast\" }); Inputs.Number<int>(\"amount\", 100); Inputs.Slider(\"amount\", 100, 0, 1000, 1). Use literal settings; an optional label names the displayed input."
    };

    public Task<ScriptCompletionResult?> GetCompletionsAsync(string code, int position, CancellationToken cancellationToken = default,
        ScriptAssetContext? assets = null, bool includeDescriptions = true) =>
        WithDocumentAsync<ScriptCompletionResult>(code, position, cancellationToken, assets,
            (document, _, token) => CompleteAsync(document, code, position, includeDescriptions, token));

    private async Task<ScriptCompletionResult?> CompleteAsync(Document document, string code, int position, bool includeDescriptions, CancellationToken token)
    {
        var service = CompletionService.GetService(document);
        if (service is null) return null;
        var list = await service.GetCompletionsAsync(document, position, CompletionTrigger.Invoke, cancellationToken: token).ConfigureAwait(false);
        if (list is null) return null;

        int start = position, end = position;
        while (start > 0 && IsIdentifierPart(code[start - 1])) start--;
        if (start > 0 && code[start - 1] == '@') start--;
        while (end < code.Length && IsIdentifierPart(code[end])) end++;
        string prefix = code[start..position].TrimStart('@');
        var span = TextSpan.FromBounds(start, end);
        var suggestions = new List<ScriptCompletionItem>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var details = new Dictionary<string, CompletionDetail>(StringComparer.Ordinal);
        string batchId = Guid.NewGuid().ToString("N");
        bool incomplete = false;
        var candidates = list.ItemsList
            .Where(item => item.FilterText.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(item => ApiHelp.ContainsKey(item.DisplayText))
            .ThenBy(item => item.SortText, StringComparer.OrdinalIgnoreCase);
        foreach (var item in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (!names.Add(item.DisplayText)) continue;
            var change = await service.GetChangeAsync(document, item, cancellationToken: token).ConfigureAwait(false);
            // Complex edits (for example adding a using directive) need a separate UI.
            // This popup only replaces the identifier that the user is editing.
            if (change.TextChange.Span != span || string.IsNullOrEmpty(change.TextChange.NewText)) continue;
            if (suggestions.Count == MaximumSuggestions) { incomplete = true; break; }
            var detail = new CompletionDetail(document, service, item, span, change.TextChange.NewText);
            string? detailId = includeDescriptions ? null : batchId + ":" + suggestions.Count;
            string description = includeDescriptions ? await DescribeAsync(detail, token).ConfigureAwait(false) : "";
            if (detailId is not null) details.Add(detailId, detail);
            suggestions.Add(new(item.DisplayText, item.DisplayTextPrefix + item.DisplayText + item.DisplayTextSuffix,
                description, change.TextChange.NewText, detailId));
        }
        if (details.Count > 0)
        {
            detailBatches.Enqueue(details);
            while (detailBatches.Count > MaximumDetailBatches) detailBatches.Dequeue();
        }
        return suggestions.Count == 0 ? null : new(start, end - start, suggestions, incomplete);
    }

    private async Task<T?> WithDocumentAsync<T>(string code, int position, CancellationToken cancellationToken,
        ScriptAssetContext? assets, Func<Document, SyntaxNode, CancellationToken, Task<T?>> analyze) where T : class
    {
        ArgumentNullException.ThrowIfNull(code);
        CancellationTokenSource linked;
        lock (lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        }
        using (linked)
        {
            var token = linked.Token;
            token.ThrowIfCancellationRequested();
            if (position < 0 || position > code.Length || code.Length > 1_000_000) return null;
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                InitializeWorkspace(assets);
                var document = workspace!.CurrentSolution.GetDocument(documentId!)!;
                var previousText = await document.GetTextAsync(token).ConfigureAwait(false);
                // Preserve SourceText ancestry so Roslyn can reuse the unchanged syntax and
                // metadata when a keystroke changes a small part of a large helper script.
                document = document.WithText(UpdateText(previousText, code));
                workspace.TryApplyChanges(document.Project.Solution);
                document = workspace.CurrentSolution.GetDocument(documentId!)!;
                var root = await document.GetSyntaxRootAsync(token).ConfigureAwait(false);
                if (root is null || IsLiteralOrComment(root, position)) return null;
                return await analyze(document, root, token).ConfigureAwait(false);
            }
            finally
            {
                lock (lifetimeGate)
                {
                    if (disposed) { workspace?.Dispose(); workspace = null; detailBatches.Clear(); }
                    gate.Release();
                }
            }
        }
    }

    /// <summary>Resolves only the highlighted item's signature and documentation against its original script snapshot.</summary>
    public async Task<string?> GetDescriptionAsync(string? detailId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(detailId)) return null;
        CancellationTokenSource linked;
        lock (lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        }
        using (linked)
        {
            var token = linked.Token;
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                foreach (var batch in detailBatches)
                    if (batch.TryGetValue(detailId, out var detail)) return await DescribeAsync(detail, token).ConfigureAwait(false);
                return null;
            }
            finally
            {
                lock (lifetimeGate)
                {
                    if (disposed) { workspace?.Dispose(); workspace = null; detailBatches.Clear(); }
                    gate.Release();
                }
            }
        }
    }

    private static async Task<string> DescribeAsync(CompletionDetail detail, CancellationToken token)
    {
        if (detail.Description is { } cached) return cached;
        var description = await detail.Service.GetDescriptionAsync(detail.Document, detail.Item, token).ConfigureAwait(false);
        string text = description?.Text ?? detail.Item.DisplayText;
        if (ApiHelp.TryGetValue(detail.Item.DisplayText, out var help) &&
            await IsTrainerGlobalAsync(detail.Document, detail.Span, detail.InsertionText, token).ConfigureAwait(false))
        {
            text = text.Replace(nameof(ScriptCompletionGlobals) + ".", "", StringComparison.Ordinal);
            text += "\n\n" + help;
        }
        token.ThrowIfCancellationRequested();
        return detail.Description = text;
    }

    private sealed class CompletionDetail(Document document, CompletionService service, CompletionItem item, TextSpan span, string insertionText)
    {
        public Document Document { get; } = document;
        public CompletionService Service { get; } = service;
        public CompletionItem Item { get; } = item;
        public TextSpan Span { get; } = span;
        public string InsertionText { get; } = insertionText;
        public string? Description { get; set; }
    }

    private static SourceText UpdateText(SourceText previous, string code)
    {
        int start = 0, sharedLength = Math.Min(previous.Length, code.Length);
        while (start < sharedLength && previous[start] == code[start]) start++;
        if (start == previous.Length && start == code.Length) return previous;
        int previousEnd = previous.Length, nextEnd = code.Length;
        while (previousEnd > start && nextEnd > start && previous[previousEnd - 1] == code[nextEnd - 1]) { previousEnd--; nextEnd--; }
        return previous.WithChanges(new TextChange(TextSpan.FromBounds(start, previousEnd), code[start..nextEnd]));
    }

    private static async Task<bool> IsTrainerGlobalAsync(Document document, TextSpan span, string identifier, CancellationToken token)
    {
        // Roslyn omits the host type from global-method descriptions. Bind the proposed
        // identifier in its real context instead: Math.Log and a local Log must not get
        // trainer API documentation merely because their names happen to match.
        var source = await document.GetTextAsync(token).ConfigureAwait(false);
        var completed = document.WithText(source.WithChanges(new TextChange(span, identifier)));
        var root = await completed.GetSyntaxRootAsync(token).ConfigureAwait(false);
        var model = await completed.GetSemanticModelAsync(token).ConfigureAwait(false);
        if (root is null || model is null) return false;
        var node = root.FindNode(new TextSpan(span.Start, identifier.Length), getInnermostNodeForTie: true);
        var info = model.GetSymbolInfo(node, token);
        IEnumerable<ISymbol> symbols = info.Symbol is { } symbol ? [symbol] : info.CandidateSymbols;
        return symbols.Any(candidate => candidate.ContainingType?.ToDisplayString() == typeof(ScriptCompletionGlobals).FullName &&
            candidate.ContainingAssembly?.Identity.Name == typeof(ScriptCompletionGlobals).Assembly.GetName().Name);
    }

    private void InitializeWorkspace(ScriptAssetContext? assets)
    {
        string identity = System.Text.Json.JsonSerializer.Serialize(assets, JsonDefaults.Options);
        if (workspace is not null && workspaceAssets == identity) return;
        workspace?.Dispose(); workspace = null; workspaceAssets = identity;
        detailBatches.Clear();
        // These are the trusted language-service assemblies shipped with Maker.
        // User #r assemblies are read only by Roslyn's metadata resolver.
        var resolver = ScriptMetadataResolver.Default.WithBaseDirectory(ScriptDirectory());
        var options = ScriptAssetResolvers.Apply(ScriptOptions.Default.WithMetadataResolver(resolver)
            .AddReferences(typeof(ScriptCompletionGlobals).Assembly, typeof(AddressRecipe).Assembly).AddImports(Imports), assets);
        var compilation = CSharpScript.Create("", options, typeof(ScriptCompletionGlobals)).GetCompilation();
        workspace = new AdhocWorkspace(Host.Value);
        var projectId = ProjectId.CreateNewId();
        var project = ProjectInfo.Create(projectId, VersionStamp.Create(), "Trainer script", "TrainerScriptEditor", LanguageNames.CSharp,
            compilationOptions: ((CSharpCompilationOptions)compilation.Options).WithMetadataReferenceResolver(options.MetadataResolver).WithSourceReferenceResolver(options.SourceResolver),
            parseOptions: new CSharpParseOptions(LanguageVersion.Latest, kind: SourceCodeKind.Script),
            metadataReferences: compilation.References, isSubmission: true, hostObjectType: typeof(ScriptCompletionGlobals));
        workspace.AddProject(project);
        documentId = DocumentId.CreateNewId(projectId);
        workspace.AddDocument(DocumentInfo.Create(documentId, "Control.csx", sourceCodeKind: SourceCodeKind.Script,
            loader: TextLoader.From(TextAndVersion.Create(SourceText.From(""), VersionStamp.Create())),
            filePath: Path.Combine(ScriptDirectory(), "Control.csx")));
    }

    private static string ScriptDirectory()
    {
        string? configured = Environment.GetEnvironmentVariable("TRAINERSTUDIO_SCRIPT_WORKER");
        if (!string.IsNullOrEmpty(configured) && File.Exists(configured)) return Path.GetDirectoryName(Path.GetFullPath(configured))!;
        try { return Path.GetDirectoryName(WorkerLocator.ResolvePath("script", "TrainerStudio.ScriptWorker"))!; }
        catch (FileNotFoundException) { return AppContext.BaseDirectory; }
    }

    private static bool IsIdentifierPart(char value) => SyntaxFacts.IsIdentifierPartCharacter(value);

    private static bool IsLiteralOrComment(SyntaxNode root, int position)
    {
        if (position == 0) return false;
        var trivia = root.FindTrivia(position - 1, findInsideTrivia: true);
        if (trivia.Kind() is SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia
            or SyntaxKind.SingleLineDocumentationCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia
            or SyntaxKind.DocumentationCommentExteriorTrivia or SyntaxKind.DisabledTextTrivia) return true;
        var kind = root.FindToken(position - 1, findInsideTrivia: true).Kind();
        return kind is SyntaxKind.StringLiteralToken or SyntaxKind.CharacterLiteralToken or SyntaxKind.Utf8StringLiteralToken
            or SyntaxKind.SingleLineRawStringLiteralToken or SyntaxKind.MultiLineRawStringLiteralToken
            or SyntaxKind.Utf8SingleLineRawStringLiteralToken or SyntaxKind.Utf8MultiLineRawStringLiteralToken
            or SyntaxKind.InterpolatedStringTextToken or SyntaxKind.InterpolatedStringStartToken
            or SyntaxKind.InterpolatedVerbatimStringStartToken or SyntaxKind.InterpolatedSingleLineRawStringStartToken
            or SyntaxKind.InterpolatedMultiLineRawStringStartToken or SyntaxKind.InterpolatedStringEndToken;
    }

    public void Dispose()
    {
        lock (lifetimeGate)
        {
            if (disposed) return;
            disposed = true;
            lifetime.Cancel();
            if (gate.Wait(0))
            {
                workspace?.Dispose(); workspace = null; detailBatches.Clear();
                gate.Release();
            }
            lifetime.Dispose();
        }
    }
}
