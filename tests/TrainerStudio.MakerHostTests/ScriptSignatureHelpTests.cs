using System.IO;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using TrainerStudio.MakerHost;
using Xunit;

namespace TrainerStudio.MakerHostTests;

public class ScriptSignatureHelpTests
{
    private static Task<ScriptSignatureHelp?> Help(ScriptCompletionService service, string sample, ScriptAssetContext? assets = null)
    {
        int position = sample.IndexOf("$$", StringComparison.Ordinal);
        Assert.True(position >= 0);
        return service.GetSignatureHelpAsync(sample.Remove(position, 2), position, assets: assets);
    }

    private static string ActiveParameter(ScriptSignatureHelp value)
    {
        var current = value.Signatures[value.ActiveSignature];
        var range = current.Parameters[value.ActiveParameter].Label;
        return current.Label[range[0]..range[1]];
    }

    [Fact]
    public async Task MakerDispatchReturnsTheParameterOffsetsConsumedByMonaco()
    {
        await using var runtime = new MakerRuntime((_, _) => Task.CompletedTask);
        const string code = "ReportState(\"hud\", ";
        var request = new RpcRequest(1, "maker.signatureHelp", JsonSerializer.SerializeToElement(new { code, position = code.Length }));
        var json = Assert.IsType<JsonElement>(MakerWire.Result(await runtime.DispatchAsync(request)));
        var signature = json.GetProperty("signatures")[json.GetProperty("activeSignature").GetInt32()];
        var parameter = signature.GetProperty("parameters")[json.GetProperty("activeParameter").GetInt32()];
        var offsets = parameter.GetProperty("label");
        Assert.Equal("string label", signature.GetProperty("label").GetString()![offsets[0].GetInt32()..offsets[1].GetInt32()]);
    }

    [Fact]
    public async Task TrainerGlobalsAndReferencedAssetsUseTheProjectLanguageContext()
    {
        using var service = new ScriptCompletionService();
        var open = Assert.IsType<ScriptSignatureHelp>(await Help(service, "Write<int>($$"));
        Assert.Contains("address", ActiveParameter(open));
        Assert.Contains("attached trainer", open.Signatures[open.ActiveSignature].Documentation);
        var second = Assert.IsType<ScriptSignatureHelp>(await Help(service, "Write<int>(123, $$)"));
        Assert.Contains("value", ActiveParameter(second));
        var dir = Directory.CreateTempSubdirectory("maker-signatures-");
        try
        {
            string dll = Path.Combine(dir.FullName, "fixture.dll");
            var compilation = CSharpCompilation.Create("GameSignatureFixture",
                [CSharpSyntaxTree.ParseText("namespace GameFixture; public static class Unit { public static void SetPower(int playerIndex, int power) {} }")],
                [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var built = compilation.Emit(dll);
            Assert.True(built.Success, string.Join(Environment.NewLine, built.Diagnostics));
            var fixture = await ProjectFileStore.ImportAsync(dll, dir.FullName, Guid.NewGuid(), "sig-fixture.dll");
            const string sample = "#r \"sig-fixture.dll\"\nGameFixture.Unit.SetPower(1, $$)";
            var help = Assert.IsType<ScriptSignatureHelp>(await Help(service, sample, new([fixture], Strict: true)));
            Assert.Equal("int power", ActiveParameter(help));
            Assert.Null(await Help(service, sample, new([], Strict: true)));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task NestedCallsNamedArgumentsCommentsAndOverloadsTrackTheActualSyntax()
    {
        using var service = new ScriptCompletionService();
        const string prefix = """
            static int Compute(int input, int extra = 2) => input;
            static string Compute(string text, string suffix = "") => text;
            """;
        var outer = Assert.IsType<ScriptSignatureHelp>(await Help(service, prefix + "\nCompute(Math.Max(1, 2), $$)"));
        Assert.Equal(2, outer.Signatures.Count);
        Assert.Equal("int extra = 2", ActiveParameter(outer));
        var named = Assert.IsType<ScriptSignatureHelp>(await Help(service, prefix + "\nCompute(suffix: $$\",\", text: \"a\")"));
        Assert.Contains("string suffix", ActiveParameter(named));
        var inner = Assert.IsType<ScriptSignatureHelp>(await Help(service, prefix + "\nCompute(Math.Max(1, $$), 3)"));
        Assert.Contains("Max(", inner.Signatures[inner.ActiveSignature].Label);
        Assert.Equal(1, inner.ActiveParameter);
        Assert.Null(await Help(service, prefix + "\nCompute(1, 2)$$"));
        Assert.Null(await Help(service, prefix + "\nCompute(/* comment, $$x */1, 2)"));
        Assert.Null(await Help(service, prefix + "\nCompute(\"text, $$more\")"));
        Assert.Null(await Help(service, "UnknownMethod($$"));
    }

    [Fact]
    public async Task VariadicConstructorsDelegatesAndDocumentationHaveUsableLabels()
    {
        using var service = new ScriptCompletionService();
        var ctor = Assert.IsType<ScriptSignatureHelp>(await Help(service, "new System.Text.StringBuilder(10, $$)"));
        Assert.Contains("StringBuilder", ctor.Signatures[ctor.ActiveSignature].Label);
        Assert.True(ctor.Signatures.Count > 1);
        var invoke = Assert.IsType<ScriptSignatureHelp>(await Help(service, "Func<int, string> show = n => n.ToString(); show($$)"));
        Assert.Contains("int", ActiveParameter(invoke));
        const string inputs = """
            /// <summary>Combine <paramref name="values"/> with a label.</summary>
            /// <param name="values">The remaining values.</param>
            static void Many(string label, params int[] values) {}
            Many("name", 1, 2, $$)
            """;
        var variadic = Assert.IsType<ScriptSignatureHelp>(await Help(service, inputs));
        Assert.Equal(1, variadic.ActiveParameter);
        Assert.Equal("params int[] values", ActiveParameter(variadic));
        var item = Assert.Single(variadic.Signatures);
        Assert.Equal("Combine values with a label.", item.Documentation);
        Assert.Equal("The remaining values.", item.Parameters[1].Documentation);
    }
}
