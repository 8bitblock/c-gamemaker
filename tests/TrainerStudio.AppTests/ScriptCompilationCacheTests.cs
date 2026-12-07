using System.IO;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.Core;
using TrainerStudio.ScriptWorker;
using Xunit;
using Xunit.Abstractions;

namespace TrainerStudio.AppTests;

public sealed class ScriptCompilationCacheTests(ITestOutputHelper output)
{
    private static ScriptOptions Options => ScriptOptions.Default.AddReferences(typeof(CacheGlobals).Assembly);

    [Fact]
    public async Task TwentyIdenticalRequestsCompileOnceAndEveryExecutionGetsFreshGlobals()
    {
        using var cache = new ScriptCompilationCache(Options, typeof(CacheGlobals));
        const string source = "int local = Input; ++local";
        var compiled = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => cache.GetOrCompile(source))));
        try
        {
            Assert.Equal(1, cache.CompilationCount);
            Assert.All(compiled, item => { Assert.Same(compiled[0].Script, item.Script); Assert.True(item.Result.Success); });
            Assert.Equal(2, (await compiled[0].Script.RunAsync(new CacheGlobals { Input = 1 })).ReturnValue);
            Assert.Equal(8, (await compiled[0].Script.RunAsync(new CacheGlobals { Input = 7 })).ReturnValue);
            output.WriteLine("Repeated compilation operation count: 20 requests, 1 compilation (previous path compiled all 20).");
        }
        finally { foreach (var lease in compiled) lease.Dispose(); }
    }

    [Fact]
    public void SourceChangesAndLeastRecentlyUsedEvictionCompileAgain()
    {
        using var cache = new ScriptCompilationCache(Options, typeof(CacheGlobals), maximumEntries: 2);
        using var first = cache.GetOrCompile("1");
        Compile(cache, "2");
        using var reused = cache.GetOrCompile("1");
        Assert.Same(first.Script, reused.Script);
        Compile(cache, "3");
        Assert.Equal(2, cache.Count);
        Compile(cache, "2");
        Assert.Equal(4, cache.CompilationCount);
    }

    [Fact]
    public void SourceByteBudgetDoesNotRetainOversizedEntries()
    {
        using var cache = new ScriptCompilationCache(Options, typeof(CacheGlobals), maximumSourceBytes: 4);
        Compile(cache, "12345"); Compile(cache, "12345");
        Assert.Equal(0, cache.Count); Assert.Equal(0, cache.SourceBytes); Assert.Equal(2, cache.CompilationCount);
    }

    [Theory]
    [InlineData("#r \"missing-helper.dll\"\n1")]
    [InlineData("#load \"missing-helper.csx\"\n1")]
    public void UntrackedReferenceDirectivesAreNeverCached(string code)
    {
        using var cache = new ScriptCompilationCache(Options, typeof(CacheGlobals));
        Assert.False(Compile(cache, code));
        Assert.False(Compile(cache, code));
        Assert.Equal(0, cache.Count); Assert.Equal(2, cache.CompilationCount);
    }

    [Fact]
    public async Task TrackedLoadsVerifyContentOnEveryHitAndRecompileForAChangedDependency()
    {
        string directory = Path.Combine(Path.GetTempPath(), "TrainerStudio.CacheTests." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string source = Path.Combine(directory, "values.csx");
            await File.WriteAllTextAsync(source, "int Value = 11;");
            var file = await ProjectFileStore.ImportAsync(source, directory, Guid.NewGuid());
            var context = new ScriptAssetContext([file], Strict: true);
            using var cache = new ScriptCompilationCache(Options, typeof(CacheGlobals));
            using var first = cache.GetOrCompile("#load \"values.csx\"\nValue + Input", context);
            Assert.True(first.Result.Success, string.Join("; ", first.Result.Diagnostics));
            Assert.Equal(12, (await first.Script.RunAsync(new CacheGlobals { Input = 1 })).ReturnValue);
            using var same = cache.GetOrCompile("#load \"values.csx\"\nValue + Input", context);
            Assert.Same(first.Script, same.Script); Assert.Equal(1, cache.CompilationCount);
            var modified = File.GetLastWriteTimeUtc(file.StoredPath);
            await File.WriteAllTextAsync(file.StoredPath, "int Value = 22;");
            File.SetLastWriteTimeUtc(file.StoredPath, modified);
            Assert.Throws<InvalidDataException>(() => cache.GetOrCompile("#load \"values.csx\"\nValue + Input", context));
            var updated = file with { Sha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(file.StoredPath))) };
            using var next = cache.GetOrCompile("#load \"values.csx\"\nValue + Input", new([updated], Strict: true));
            Assert.Equal(23, (await next.Script.RunAsync(new CacheGlobals { Input = 1 })).ReturnValue);
            Assert.Equal(2, cache.CompilationCount);
        }
        finally { DeleteTestDirectory(directory); }
    }

    [Fact]
    public async Task AnEvictedCompilationKeepsItsTransitiveAssemblyLoaderUntilItsLeaseEnds()
    {
        string directory = Path.Combine(Path.GetTempPath(), "TrainerStudio.CacheTests." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string dependency = Path.Combine(directory, "CacheDependency.dll"), helper = Path.Combine(directory, "CacheHelper.dll");
            Emit(dependency, "public static class CacheDependency { public static int Value => 18; }");
            Emit(helper, "public static class CacheHelper { public static int Value => CacheDependency.Value; }", dependency);
            Guid id = Guid.NewGuid();
            var ownedHelper = await ProjectFileStore.ImportAsync(helper, directory, id);
            var ownedDependency = await ProjectFileStore.ImportAsync(dependency, directory, id);
            using var cache = new ScriptCompilationCache(Options, typeof(CacheGlobals), maximumEntries: 1);
            using var pinned = cache.GetOrCompile("#r \"CacheHelper.dll\"\nCacheHelper.Value", new([ownedHelper, ownedDependency], Strict: true));
            Assert.True(pinned.Result.Success, string.Join("; ", pinned.Result.Diagnostics));
            Compile(cache, "1"); Assert.Equal(1, cache.Count);
            Assert.Equal(18, (await pinned.Script.RunAsync(new CacheGlobals())).ReturnValue);
        }
        finally { DeleteTestDirectory(directory); }
    }

    [Fact]
    public void InvalidSourcesRetainTheirCompilerDiagnosticsWithoutRunning()
    {
        using var cache = new ScriptCompilationCache(Options, typeof(CacheGlobals));
        using var invalid = cache.GetOrCompile("invalid C#;");
        Assert.False(invalid.Result.Success);
        Assert.Contains(invalid.Result.Diagnostics, diagnostic => diagnostic.Severity == "Error" && diagnostic.Line == 1);
        using var repeated = cache.GetOrCompile("invalid C#;");
        Assert.Same(invalid.Script, repeated.Script);
        Assert.True(Compile(cache, "Input + 1"));
    }

    private static bool Compile(ScriptCompilationCache cache, string source) { using var compiled = cache.GetOrCompile(source); return compiled.Result.Success; }

    private static void DeleteTestDirectory(string directory)
    {
        Assert.StartsWith(Path.Combine(Path.GetTempPath(), "TrainerStudio.CacheTests."), Path.GetFullPath(directory));
        try { Directory.Delete(directory, recursive: true); }
        // CLR-loaded dependency images can remain mapped until this test process exits.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void Emit(string path, string source, params string[] dependencies)
    {
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Concat(dependencies).Distinct(StringComparer.OrdinalIgnoreCase).Select(file => MetadataReference.CreateFromFile(file));
        var compilation = CSharpCompilation.Create(Path.GetFileNameWithoutExtension(path), [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var result = compilation.Emit(path);
        Assert.True(result.Success, string.Join("; ", result.Diagnostics));
    }

    public sealed class CacheGlobals { public int Input; }
}
