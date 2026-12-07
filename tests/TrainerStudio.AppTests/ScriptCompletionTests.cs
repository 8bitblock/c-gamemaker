using System.IO;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.App.Services;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ScriptCompletionTests
{
    [Theory]
    [InlineData("Rea$$", "Read", "attached process")]
    [InlineData("Wri$$", "Write", "attached trainer session")]
    [InlineData("ReadBy$$", "ReadBytes", "4096 bytes")]
    [InlineData("CompareW$$", "CompareWrite", "compare-checked")]
    [InlineData("Res$$", "Resolve", "Resolve again")]
    [InlineData("Lo$$", "Log", "script results")]
    [InlineData("Repo$$", "ReportState", "read back from the target")]
    [InlineData("await Del$$", "Delay", "script cancellation")]
    [InlineData("await Rep$$", "Repeat", "calls never overlap")]
    [InlineData("await WaitU$$", "WaitUntil", "false on timeout")]
    [InlineData("Can$$", "Cancellation", "script stop token")]
    public async Task TrainerApiIsAvailableWithoutAttachingOrExecuting(string code, string name, string help)
    {
        using var service = new ScriptCompletionService();
        var (_, result) = await CompleteAsync(service, code);
        var item = Assert.Single(result.Items, x => x.Text == name);
        Assert.Equal(name, item.InsertionText);
        Assert.Contains(help, item.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ApiDescriptionsExplainParametersAndTypes()
    {
        using var service = new ScriptCompletionService();
        var (_, result) = await CompleteAsync(service, "Rea$$");
        string description = Assert.Single(result.Items, x => x.Text == "Read").Description;
        Assert.Contains("address", description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ulong", description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("T", description);
    }

    [Theory]
    [InlineData("Math.Lo$$")]
    [InlineData("Action<string> Log = message => { }; Lo$$")]
    [InlineData("void Log(string message) { } Lo$$")]
    [InlineData("class Recorder { public void Log(string message) { } } var recorder = new Recorder(); recorder.Lo$$")]
    public async Task UnrelatedMethodsAndShadowingDoNotReceiveTrainerDocumentation(string code)
    {
        using var service = new ScriptCompletionService();
        var (_, result) = await CompleteAsync(service, code);
        var item = Assert.Single(result.Items, x => x.Text == "Log");
        Assert.DoesNotContain("Maker's script output", item.Description, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Launcher's script results", item.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("var credits = 100; cre$$", "credits")]
    [InlineData("var message = \"Hello\"; message.Sub$$", "Substring")]
    [InlineData("Cancellation.Thr$$", "ThrowIfCancellationRequested")]
    [InlineData("AddressKind.Mod$$", "ModuleOffset")]
    [InlineData("new AddressRecipe { Mod$$ }", "Module")]
    [InlineData("var recipe = new AddressRecipe(); recipe.Poi$$", "PointerOffsets")]
    [InlineData("DateTime.Ut$$", "UtcNow")]
    [InlineData("Inputs.Tog$$", "Toggle")]
    [InlineData("Inputs.Choi$$", "Choice")]
    [InlineData("var text = $\"{DateTime.Ut$$}\";", "UtcNow")]
    public async Task CompletionUsesCSharpScopeAndReceiverTypes(string code, string name)
    {
        using var service = new ScriptCompletionService();
        var (_, result) = await CompleteAsync(service, code);
        Assert.Contains(result.Items, x => x.Text == name);
    }

    [Fact]
    public async Task MemberCompletionDoesNotSuggestUnrelatedTrainerGlobals()
    {
        using var service = new ScriptCompletionService();
        var (_, result) = await CompleteAsync(service, "var text = \"hello\"; text.$$");
        Assert.Contains(result.Items, x => x.Text == "Length");
        Assert.DoesNotContain(result.Items, x => x.Text is "ReportState" or "Cancellation");
    }

    [Theory]
    [InlineData("// Log$$")]
    [InlineData("/* Log$$ */")]
    [InlineData("var text = \"Log$$\";")]
    [InlineData("var text = @\"Log$$\";")]
    [InlineData("var text = $\"Log$$\";")]
    [InlineData("var text = \"\"\"Log$$\"\"\";")]
    [InlineData("var letter = 'a$$';")]
    public async Task CommentsAndLiteralTextDoNotOfferCodeCompletions(string code)
    {
        using var service = new ScriptCompletionService();
        int position = code.IndexOf("$$", StringComparison.Ordinal);
        var result = await service.GetCompletionsAsync(code.Replace("$$", ""), position);
        Assert.True(result is null || result.Items.Count == 0);
    }

    [Theory]
    [InlineData("Log(Canc$$ellation);", "Cancellation", "Log(Cancellation);")]
    [InlineData("var text = \"a\"; text.Sub$$;", "Substring", "var text = \"a\"; text.Substring;")]
    [InlineData("AddressKind.Mod$$", "ModuleOffset", "AddressKind.ModuleOffset")]
    public async Task AcceptingCompletionReplacesOnlyTheRelevantIdentifier(string markedCode, string name, string expected)
    {
        using var service = new ScriptCompletionService();
        var (code, result) = await CompleteAsync(service, markedCode);
        var item = Assert.Single(result.Items, x => x.Text == name);
        string completed = code.Remove(result.Start, result.Length).Insert(result.Start, item.InsertionText);
        Assert.Equal(expected, completed);
    }

    [Fact]
    public async Task ReferencedHelperApiIsReadAsMetadataWithoutRunningAnyCode()
    {
        string folder = Path.Combine(Path.GetTempPath(), "TrainerStudio.Completion." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string moduleMarker = Path.Combine(folder, "module-executed.txt");
            string scriptMarker = Path.Combine(folder, "script-executed.txt");
            string helperPath = Path.Combine(folder, "CompletionHelper.dll");
            string source = $$"""
                using System.IO;
                using System.Runtime.CompilerServices;
                namespace CompletionFixture;
                public static class MoneyHelper
                {
                    [ModuleInitializer]
                    public static void Initialize() => File.WriteAllText(@"{{moduleMarker}}", "executed");
                    public static int AddMoney(int amount) => amount;
                    public static string InspectVisibility() => "Normal";
                    private static void HiddenImplementation() { }
                }
                """;
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(path => MetadataReference.CreateFromFile(path));
            var compilation = CSharpCompilation.Create("CompletionFixture." + Guid.NewGuid().ToString("N"),
                [CSharpSyntaxTree.ParseText(source)], references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var emitted = compilation.Emit(helperPath);
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));

            using var service = new ScriptCompletionService();
            string script = $"#r \"{helperPath.Replace('\\', '/')}\"\nusing CompletionFixture;\n" +
                $"System.IO.File.WriteAllText(@\"{scriptMarker}\", \"executed\");\nMoneyHelper.$$";
            var (_, result) = await CompleteAsync(service, script);
            Assert.Contains(result.Items, x => x.Text == "AddMoney");
            Assert.Contains(result.Items, x => x.Text == "InspectVisibility");
            Assert.DoesNotContain(result.Items, x => x.Text == "HiddenImplementation");
            Assert.False(File.Exists(moduleMarker), "Completion must not execute a referenced module initializer.");
            Assert.False(File.Exists(scriptMarker), "Completion must not execute script statements.");
        }
        finally
        {
            foreach (var file in Directory.GetFiles(folder)) File.Delete(file);
            Directory.Delete(folder);
        }
    }

    [Fact]
    public async Task BrokenReferenceDoesNotHideTheBuiltInApi()
    {
        using var service = new ScriptCompletionService();
        var (_, result) = await CompleteAsync(service, "#r \"does-not-exist-483F.dll\"\nRepo$$");
        Assert.Contains(result.Items, x => x.Text == "ReportState");
    }

    [Fact]
    public async Task CancelledRequestDoesNotLeaveTheServiceUnusable()
    {
        using var service = new ScriptCompletionService();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetCompletionsAsync("Log", 3, cancellation.Token));
        var (_, result) = await CompleteAsync(service, "Can$$");
        Assert.Contains(result.Items, x => x.Text == "Cancellation");
    }

    [Fact]
    public async Task LaterRequestsUseTheUpdatedLocalType()
    {
        using var service = new ScriptCompletionService();
        var (_, first) = await CompleteAsync(service, "var value = 10; value.$$");
        Assert.DoesNotContain(first.Items, x => x.Text == "Substring");
        var (_, updated) = await CompleteAsync(service, "var value = \"ten\"; value.$$");
        Assert.Contains(updated.Items, x => x.Text == "Substring");
    }

    [Fact]
    public async Task FastCompletionDefersDocumentationUntilTheItemIsSelected()
    {
        using var service = new ScriptCompletionService();
        var (_, result) = await CompleteAsync(service, "Rea$$", includeDescriptions: false);
        var item = Assert.Single(result.Items, x => x.Text == "Read");
        Assert.Equal("", item.Description);
        Assert.False(string.IsNullOrEmpty(item.DetailId));
        Assert.False(result.IsIncomplete);
        string? description = await service.GetDescriptionAsync(item.DetailId!);
        Assert.NotNull(description);
        Assert.Contains("ulong", description);
        Assert.Contains("attached process", description);
        Assert.Equal(description, await service.GetDescriptionAsync(item.DetailId!));
    }

    [Fact]
    public async Task DeferredDocumentationKeepsItsOriginalScriptScope()
    {
        using var service = new ScriptCompletionService();
        var (_, first) = await CompleteAsync(service, "Lo$$", includeDescriptions: false);
        var original = Assert.Single(first.Items, x => x.Text == "Log");
        var (_, second) = await CompleteAsync(service, "void Log(int customAmount) { } Lo$$", includeDescriptions: false);
        var shadowed = Assert.Single(second.Items, x => x.Text == "Log");
        Assert.Contains("Maker's script output", await service.GetDescriptionAsync(original.DetailId!));
        string? description = await service.GetDescriptionAsync(shadowed.DetailId!);
        Assert.NotNull(description);
        Assert.Contains("customAmount", description);
        Assert.DoesNotContain("Maker's script output", description);
    }

    [Fact]
    public async Task DeferredDocumentationRetainsOnlyABoundedSetOfRecentLists()
    {
        using var service = new ScriptCompletionService();
        var (_, first) = await CompleteAsync(service, "Lo$$", includeDescriptions: false);
        string detailId = Assert.Single(first.Items, x => x.Text == "Log").DetailId!;
        ScriptCompletionItem? latest = null;
        for (int index = 0; index < 4; index++)
        {
            var (_, result) = await CompleteAsync(service, "Can$$", includeDescriptions: false);
            latest = Assert.Single(result.Items, x => x.Text == "Cancellation");
        }
        Assert.Null(await service.GetDescriptionAsync(detailId));
        Assert.Null(await service.GetDescriptionAsync("unknown-detail"));
        Assert.Contains("script stop token", await service.GetDescriptionAsync(latest!.DetailId!));
    }

    [Fact]
    public async Task LargeMemberListsSignalTruncationAndNarrowingFindsMembersPastTheCap()
    {
        using var service = new ScriptCompletionService();
        string source = "class LargeHelper { " + string.Join(" ", Enumerable.Range(0, 300).Select(index => $"public int Value{index:000} {{ get; set; }}")) +
            " } var helper = new LargeHelper(); helper.";
        var (_, all) = await CompleteAsync(service, source + "$$", includeDescriptions: false);
        Assert.True(all.IsIncomplete);
        Assert.Equal(250, all.Items.Count);
        var (_, narrowed) = await CompleteAsync(service, source + "Value29$$", includeDescriptions: false);
        Assert.False(narrowed.IsIncomplete);
        Assert.Contains(narrowed.Items, item => item.Text == "Value299");
        Assert.Equal(10, narrowed.Items.Count);
    }

    [Fact]
    public async Task CancelledDescriptionRequestDoesNotDiscardItsSnapshot()
    {
        using var service = new ScriptCompletionService();
        var (_, result) = await CompleteAsync(service, "Lo$$", includeDescriptions: false);
        string detailId = Assert.Single(result.Items, x => x.Text == "Log").DetailId!;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetDescriptionAsync(detailId, cancellation.Token));
        Assert.Contains("script results", await service.GetDescriptionAsync(detailId));
    }

    [Fact]
    public void EditorGlobalsMatchTheActualWorkerApi()
    {
        var worker = Assembly.LoadFrom(TestTarget.FindBuilt("src", "TrainerStudio.ScriptWorker", ".dll"));
        var actual = worker.GetType("TrainerStudio.ScriptWorker.ScriptGlobals", throwOnError: true)!;
        Assert.Equal(Api(actual), Api(typeof(ScriptCompletionGlobals)));
    }

    private static string[] Api(Type type)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        return type.GetProperties(flags).Select(p => $"property {TypeName(p.PropertyType)} {p.Name} get={p.CanRead} set={p.CanWrite}")
            .Concat(type.GetMethods(flags).Where(m => !m.IsSpecialName).Select(m =>
                $"method {TypeName(m.ReturnType)} {m.Name}<{string.Join(",", m.GetGenericArguments().Select(t => t.Name + ":" + t.GenericParameterAttributes))}>" +
                $"({string.Join(",", m.GetParameters().Select(p => TypeName(p.ParameterType) + " " + p.Name + " optional=" + p.IsOptional + " default=" + p.DefaultValue))})"))
            .Order(StringComparer.Ordinal).ToArray();
    }

    private static string TypeName(Type type) => type.IsGenericParameter ? type.Name : type.FullName ?? type.Name;

    private static async Task<(string Code, ScriptCompletionResult Result)> CompleteAsync(ScriptCompletionService service, string markedCode, bool includeDescriptions = true)
    {
        int position = markedCode.IndexOf("$$", StringComparison.Ordinal);
        Assert.True(position >= 0, "The test source needs a caret marker.");
        string code = markedCode.Remove(position, 2);
        var result = await service.GetCompletionsAsync(code, position, includeDescriptions: includeDescriptions);
        Assert.NotNull(result);
        Assert.NotEmpty(result.Items);
        return (code, result);
    }
}
