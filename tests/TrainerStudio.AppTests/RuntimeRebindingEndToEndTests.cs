extern alias RuntimeEngine;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.Core;
using Xunit;
using Xunit.Abstractions;
using Engine = RuntimeEngine::TrainerStudio.HelperRuntime.RuntimeReflectionEngine;
using RuntimeCatalog = RuntimeEngine::TrainerStudio.Core.RuntimeBindingCatalog;
using RuntimeRequest = RuntimeEngine::TrainerStudio.Core.RuntimeMemberRequest;
using RuntimeOperation = RuntimeEngine::TrainerStudio.Core.RuntimeMemberOperation;

namespace TrainerStudio.AppTests;

public sealed class RuntimeRebindingEndToEndTests(ITestOutputHelper output) : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.RebindingEndToEnd", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task An_unchanged_compiled_helper_reads_and_writes_a_real_updated_game_after_token_rebinding()
    {
        Directory.CreateDirectory(root);
        string game = Path.Combine(root, "Game.dll"), executable = Path.Combine(root, "Game.exe"), helperPath = Path.Combine(root, "FixedHelper.dll");
        await File.WriteAllTextAsync(executable, "owned fixture executable");
        Compile("Game", "namespace Game; public static class Player { public static int Health = 10; }", game);
        var original = new RuntimeBindingCatalog { Runtime = HelperRuntimeKind.UnityMono,
            Modules = [new RuntimeModuleIdentity { RelativePath = "Game.dll", Sha256 = Hash(game) }] };
        var health = new RuntimeMemberDescriptor { Module = "Game.dll", DeclaringType = "Game.Player", Name = "Health",
            Kind = RuntimeMemberKind.Field, IsStatic = true, ValueType = "System.Int32", MetadataToken = FieldToken(game, "Player", "Health") };
        health.Id = HelperRuntimeValidation.MemberId(health); original.Members.Add(health); original.BindingId = HelperRuntimeValidation.BindingId(original);
        Compile("FixedHelper", $$"""
            using System;
            using TrainerStudio.Core;
            public static class FixedHelper
            {
                public static int Read(Func<RuntimeMemberRequest, RuntimeMemberResult> execute) => execute(new RuntimeMemberRequest
                { BindingId = "{{original.BindingId}}", MemberId = "{{health.Id}}", Operation = RuntimeMemberOperation.ReadField }).Value.Get<int>();
                public static void Write(Func<RuntimeMemberRequest, RuntimeMemberResult> execute, int value) => execute(new RuntimeMemberRequest
                { BindingId = "{{original.BindingId}}", MemberId = "{{health.Id}}", Operation = RuntimeMemberOperation.WriteField,
                  Arguments = new System.Collections.Generic.List<RuntimeValue> { RuntimeValue.From(value) } });
            }
            """, helperPath);
        string originalHelperHash = Hash(helperPath);
        var helper = Assembly.Load(await File.ReadAllBytesAsync(helperPath)).GetType("FixedHelper")!;

        // A new assembly genuinely shifts the field token while preserving its declared contract.
        Compile("Game", "namespace Game; public class Padding { public long Earlier; } public static class Player { public static long Inserted; public static int Health = 20; }", game);
        Assert.NotEqual(health.MetadataToken, FieldToken(game, "Player", "Health"));
        var timer = Stopwatch.StartNew();
        var refreshed = await RuntimeBindingRebinder.RefreshAsync(original, executable, [health.Id]);
        var currentGame = Assembly.Load(await File.ReadAllBytesAsync(game));
        var runtimeCatalog = JsonSerializer.Deserialize<RuntimeCatalog>(JsonSerializer.Serialize(refreshed.Catalog, JsonDefaults.Options), JsonDefaults.Options)!;
        var engine = new Engine([runtimeCatalog], () => [currentGame]); engine.BindCurrentThread();
        Guid lease = Guid.NewGuid();
        Assert.True(engine.Execute(lease, new RuntimeRequest { BindingId = runtimeCatalog.BindingId, Operation = RuntimeOperation.ValidateBindings }, () => { }).Success);
        timer.Stop();
        RuntimeMemberResult Execute(RuntimeMemberRequest request)
        {
            var mapped = refreshed.RemapRequest(request);
            var runtimeRequest = JsonSerializer.Deserialize<RuntimeRequest>(JsonSerializer.Serialize(mapped, JsonDefaults.Options), JsonDefaults.Options)!;
            return JsonSerializer.Deserialize<RuntimeMemberResult>(JsonSerializer.Serialize(engine.Execute(lease, runtimeRequest, () => { }), JsonDefaults.Options), JsonDefaults.Options)!;
        }
        Func<RuntimeMemberRequest, RuntimeMemberResult> execute = Execute;
        var read = helper.GetMethod("Read")!.CreateDelegate<Func<Func<RuntimeMemberRequest, RuntimeMemberResult>, int>>();
        var write = helper.GetMethod("Write")!.CreateDelegate<Action<Func<RuntimeMemberRequest, RuntimeMemberResult>, int>>();
        Assert.Equal(20, read(execute));
        write(execute, 75);
        Assert.Equal(75, read(execute));
        Assert.Equal(75, currentGame.GetType("Game.Player")!.GetField("Health")!.GetValue(null));
        Assert.Equal(originalHelperHash, Hash(helperPath));
        output.WriteLine($"Actual v1→v2 token refresh and loaded-runtime preflight: {timer.Elapsed.TotalMilliseconds:F1} ms. Compiled helper SHA-256 unchanged.");
    }

    private static int FieldToken(string path, string owner, string name)
    {
        using var input = File.OpenRead(path); using var pe = new PEReader(input); var metadata = pe.GetMetadataReader();
        var type = metadata.GetTypeDefinition(metadata.TypeDefinitions.Single(handle => metadata.GetString(metadata.GetTypeDefinition(handle).Name) == owner));
        return MetadataTokens.GetToken(type.GetFields().Single(handle => metadata.GetString(metadata.GetFieldDefinition(handle).Name) == name));
    }
    private static void Compile(string name, string source, string path)
    {
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => !Path.GetFileName(path).Equals("TrainerStudio.HelperRuntime.dll", StringComparison.OrdinalIgnoreCase))
            .Append(typeof(RuntimeMemberRequest).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase);
        var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], paths.Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true));
        var result = compilation.Emit(path); Assert.True(result.Success, string.Join("\n", result.Diagnostics));
    }
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    public void Dispose()
    {
        string actual = Path.GetFullPath(root), parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.RebindingEndToEnd"));
        if (Path.GetDirectoryName(actual) == parent && Directory.Exists(actual)) Directory.Delete(actual, true);
    }
}
