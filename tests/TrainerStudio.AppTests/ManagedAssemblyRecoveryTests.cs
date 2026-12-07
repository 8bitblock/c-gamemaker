using System.IO;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.App.Services;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ManagedAssemblyRecoveryTests
{
    [Fact]
    public async Task InventoryKeepsOverloadsNestedTypesAndFileIdentityWithoutRunningInitializers()
    {
        using var fixture = new RecoveryFixture();
        string path = fixture.Compile("RecoveryGame", fixture.Source);
        var assembly = await ManagedAssemblyRecovery.LoadAsync(Path.GetRelativePath(Environment.CurrentDirectory, path));
        Assert.Equal(Path.GetFullPath(path), assembly.Path);
        Assert.Equal("RecoveryGame.dll", assembly.Module);
        Assert.Equal("RecoveryGame", assembly.AssemblyName);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path))), assembly.Sha256);
        Assert.NotEqual(Guid.Empty, assembly.Mvid);
        var nested = Assert.Single(assembly.Types, type => type.FullName == "RecoveryExample.Player+Inventory");
        Assert.StartsWith("Get", Assert.Single(nested.Methods, method => method.Name == "Get").DisplayName);
        var player = Assert.Single(assembly.Types, type => type.FullName == "RecoveryExample.Player");
        var overloads = player.Methods.Where(method => method.Name == "Add").ToArray();
        Assert.Equal(2, overloads.Length);
        Assert.Equal(2, overloads.Select(method => method.MetadataToken).Distinct().Count());
        Assert.Contains(overloads, method => method.DisplayName == "Add(int) : int");
        Assert.Contains(overloads, method => method.DisplayName == "Add(int, int) : int");
        Assert.All(overloads, method => Assert.True(method.HasBody));
        Assert.False(Assert.Single(Assert.Single(assembly.Types, type => type.FullName == "RecoveryExample.IPlayer").Methods).HasBody);
        Assert.False(File.Exists(fixture.Marker));
        Assert.False(File.Exists(Path.ChangeExtension(path, ".pdb")));
    }

    [Theory]
    [InlineData(RecoveryLanguage.CSharp, false)]
    [InlineData(RecoveryLanguage.CSharp, true)]
    [InlineData(RecoveryLanguage.IL, false)]
    [InlineData(RecoveryLanguage.IL, true)]
    public async Task RecoversActualTypeOrMethodWithEvidenceAndNeverExecutesTarget(RecoveryLanguage language, bool singleMethod)
    {
        using var fixture = new RecoveryFixture();
        string path = fixture.Compile("RecoveryGame", fixture.Source);
        var assembly = await ManagedAssemblyRecovery.LoadAsync(path);
        var player = assembly.Types.Single(type => type.FullName == "RecoveryExample.Player");
        var method = player.Methods.Single(method => method.DisplayName == "Add(int) : int");
        var document = await ManagedAssemblyRecovery.RecoverAsync(assembly, singleMethod ? method.MetadataToken : player.MetadataToken, language);
        Assert.Equal(language, document.Language);
        Assert.Equal(assembly.Path, document.AssemblyPath);
        Assert.Equal(assembly.Sha256, document.Sha256);
        Assert.Equal(player.FullName, document.TypeFullName);
        Assert.Equal(singleMethod ? "Add" : "", document.MemberName);
        Assert.Contains("Add", document.Text);
        Assert.Contains("Amount", document.Text);
        Assert.Contains(assembly.Sha256, document.Text);
        if (language == RecoveryLanguage.CSharp)
        {
            Assert.Contains("return", document.Text);
            Assert.Contains(document.Warnings, warning => warning.Contains("not verified original source", StringComparison.Ordinal));
        }
        else
        {
            Assert.Contains(".method", document.Text);
            Assert.Contains("ldfld", document.Text);
            Assert.Contains("add", document.Text);
            Assert.Contains("ret", document.Text);
        }
        Assert.False(File.Exists(fixture.Marker));
    }

    [Theory]
    [InlineData(RecoveryLanguage.CSharp)]
    [InlineData(RecoveryLanguage.IL)]
    public async Task RecoversNestedTypeAndBodylessMethod(RecoveryLanguage language)
    {
        using var fixture = new RecoveryFixture();
        var assembly = await ManagedAssemblyRecovery.LoadAsync(fixture.Compile("RecoveryGame", fixture.Source));
        var nested = assembly.Types.Single(type => type.FullName == "RecoveryExample.Player+Inventory");
        var document = await ManagedAssemblyRecovery.RecoverAsync(assembly, nested.MetadataToken, language);
        Assert.Equal(nested.FullName, document.TypeFullName);
        Assert.Contains("Inventory", document.Text);
        Assert.Contains("Get", document.Text);
        var contract = assembly.Types.Single(type => type.FullName == "RecoveryExample.IPlayer");
        var bodyless = await ManagedAssemblyRecovery.RecoverAsync(assembly, contract.Methods.Single().MetadataToken, language);
        Assert.Contains("Refresh", bodyless.Text);
        Assert.Equal(contract.FullName, bodyless.TypeFullName);
    }

    [Fact]
    public async Task ChangedBytesAndForgedIdentityCannotReuseSelectedTokens()
    {
        using var fixture = new RecoveryFixture();
        string path = fixture.Compile("RecoveryGame", fixture.Source);
        var assembly = await ManagedAssemblyRecovery.LoadAsync(path);
        int token = assembly.Types.Single(type => type.FullName == "RecoveryExample.Player").MetadataToken;
        await Assert.ThrowsAsync<InvalidOperationException>(() => ManagedAssemblyRecovery.RecoverAsync(assembly with { Mvid = Guid.NewGuid() }, token, RecoveryLanguage.CSharp));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ManagedAssemblyRecovery.RecoverAsync(assembly with { AssemblyName = "AnotherAssembly" }, token, RecoveryLanguage.IL));
        await using (var changed = new FileStream(path, FileMode.Append, FileAccess.Write)) await changed.WriteAsync(new byte[] { 0x42 });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ManagedAssemblyRecovery.RecoverAsync(assembly, token, RecoveryLanguage.CSharp));
        Assert.Contains("changed", error.Message);
        var reopened = await ManagedAssemblyRecovery.LoadAsync(path);
        Assert.NotEqual(assembly.Sha256, reopened.Sha256);
        Assert.NotEmpty((await ManagedAssemblyRecovery.RecoverAsync(reopened, token, RecoveryLanguage.IL)).Text);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0x01000001)]
    [InlineData(0x04000001)]
    [InlineData(0x0600FFFF)]
    [InlineData(0x0200FFFF)]
    [InlineData(-1)]
    public async Task RejectsMissingOrWrongKindTokens(int token)
    {
        using var fixture = new RecoveryFixture();
        var assembly = await ManagedAssemblyRecovery.LoadAsync(fixture.Compile("RecoveryGame", fixture.Source));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => ManagedAssemblyRecovery.RecoverAsync(assembly, token, RecoveryLanguage.CSharp));
    }

    [Fact]
    public async Task EmptyMalformedNativeAndOversizedFilesAreRejectedClearly()
    {
        using var fixture = new RecoveryFixture();
        string empty = Path.Combine(fixture.Directory, "empty.dll");
        await File.WriteAllBytesAsync(empty, []);
        Assert.Contains("empty", (await Assert.ThrowsAsync<InvalidDataException>(() => ManagedAssemblyRecovery.LoadAsync(empty))).Message);
        string malformed = Path.Combine(fixture.Directory, "malformed.dll");
        await File.WriteAllBytesAsync(malformed, "not a PE"u8.ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => ManagedAssemblyRecovery.LoadAsync(malformed));
        string native = Path.Combine(fixture.Directory, "native.exe");
        // A small existing native system module is copied for a genuine native PE, never loaded or executed.
        File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "kernel32.dll"), native);
        Assert.Contains("native", (await Assert.ThrowsAsync<NotSupportedException>(() => ManagedAssemblyRecovery.LoadAsync(native))).Message, StringComparison.OrdinalIgnoreCase);
        string oversized = Path.Combine(fixture.Directory, "too-large.dll");
        using (var file = File.Create(oversized)) file.SetLength(ManagedAssemblyRecovery.MaximumFileBytes + 1);
        Assert.Contains("256 MB", (await Assert.ThrowsAsync<InvalidDataException>(() => ManagedAssemblyRecovery.LoadAsync(oversized))).Message);
    }

    [Fact]
    public async Task CanceledRequestsDoNotReadOrRecoverAndDoNotBlockLaterRequests()
    {
        using var fixture = new RecoveryFixture();
        string path = fixture.Compile("RecoveryGame", fixture.Source);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ManagedAssemblyRecovery.LoadAsync(path, canceled.Token));
        var assembly = await ManagedAssemblyRecovery.LoadAsync(path);
        int token = assembly.Types.Single(type => type.FullName == "RecoveryExample.Player").MetadataToken;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ManagedAssemblyRecovery.RecoverAsync(assembly, token, RecoveryLanguage.CSharp, canceled.Token));
        Assert.NotEmpty((await ManagedAssemblyRecovery.RecoverAsync(assembly, token, RecoveryLanguage.IL)).Text);
    }

    [Theory]
    [InlineData(RecoveryLanguage.CSharp)]
    [InlineData(RecoveryLanguage.IL)]
    public async Task OutputIsBoundedAndExplicitlyMarkedIncomplete(RecoveryLanguage language)
    {
        using var fixture = new RecoveryFixture();
        string path = fixture.Compile("LargeOutput", "public static class LargeOutput { public static string Value() => \"" + new string('a', ManagedAssemblyRecovery.MaximumOutputCharacters + 1000) + "\"; }");
        var assembly = await ManagedAssemblyRecovery.LoadAsync(path);
        var method = assembly.Types.Single().Methods.Single(method => method.Name == "Value");
        var document = await ManagedAssemblyRecovery.RecoverAsync(assembly, method.MetadataToken, language);
        Assert.Equal(ManagedAssemblyRecovery.MaximumOutputCharacters, document.Text.Length);
        Assert.Contains(document.Warnings, warning => warning.Contains("truncated", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingDependencyStillAllowsCSharpAndExactILWithWarning()
    {
        using var fixture = new RecoveryFixture();
        string dependency = fixture.Compile("MissingDependency", "public class ExternalBase { public int Number; }");
        string path = fixture.Compile("Game", "public class Player : ExternalBase { public int Read() => Number + 9; }", dependency);
        File.Delete(dependency);
        var assembly = await ManagedAssemblyRecovery.LoadAsync(path);
        var player = assembly.Types.Single();
        var recovered = await ManagedAssemblyRecovery.RecoverAsync(assembly, player.MetadataToken, RecoveryLanguage.CSharp);
        Assert.Contains("Read", recovered.Text);
        Assert.Contains(recovered.Warnings, warning => warning.Contains("MissingDependency", StringComparison.Ordinal));
        Assert.Contains("ldfld", (await ManagedAssemblyRecovery.RecoverAsync(assembly, player.Methods.Single(method => method.Name == "Read").MetadataToken, RecoveryLanguage.IL)).Text);
    }

    [Fact]
    public async Task DifferentLocalDependencyVersionIsExplicitInRecoveryWarnings()
    {
        using var fixture = new RecoveryFixture();
        string dependency = fixture.Compile("Dependency", "[assembly: System.Reflection.AssemblyVersion(\"1.0.0.0\")] public class ExternalBase { public int Number; }");
        string path = fixture.Compile("Game", "public class Player : ExternalBase { public int Read() => Number; }", dependency);
        fixture.Compile("Dependency", "[assembly: System.Reflection.AssemblyVersion(\"2.0.0.0\")] public class ExternalBase { public int Number; }");
        var assembly = await ManagedAssemblyRecovery.LoadAsync(path);
        var document = await ManagedAssemblyRecovery.RecoverAsync(assembly, assembly.Types.Single().MetadataToken, RecoveryLanguage.CSharp);
        Assert.Contains(document.Warnings, warning => warning.Contains("Dependency", StringComparison.Ordinal) &&
            warning.Contains("version 2.0.0.0", StringComparison.Ordinal) && warning.Contains("expected 1.0.0.0", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExcessiveSignatureCountsAreRejectedBeforeDecoding(bool generics)
    {
        using var fixture = new RecoveryFixture();
        string method = generics
            ? "public void Huge<" + string.Join(",", Enumerable.Range(0, 257).Select(index => "T" + index)) + ">() {}"
            : "public void Huge(" + string.Join(",", Enumerable.Range(0, 4097).Select(index => "int p" + index)) + ") {}";
        string path = fixture.Compile("HugeSignature", "public class HugeSignature { " + method + " }");
        Assert.Contains("signature exceeds", (await Assert.ThrowsAsync<InvalidDataException>(() => ManagedAssemblyRecovery.LoadAsync(path))).Message);
    }

    private sealed class RecoveryFixture : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "TrainerStudio.RecoveryTests." + Guid.NewGuid().ToString("N"));
        public string Marker => Path.Combine(Directory, "must-not-execute.txt");
        public string Source => $$"""
            using System;
            using System.Runtime.CompilerServices;
            namespace RecoveryExample;
            public static class Bootstrap {
                [ModuleInitializer] public static void Initialize() { System.IO.File.WriteAllText({{SymbolDisplay.FormatLiteral(Marker, true)}}, "executed"); throw new Exception("do not execute"); }
            }
            public interface IPlayer { void Refresh(); }
            public class Player {
                static Player() { System.IO.File.WriteAllText({{SymbolDisplay.FormatLiteral(Marker, true)}}, "executed"); throw new Exception("do not execute"); }
                public int Amount;
                public int Add(int delta) => Amount + delta;
                public int Add(int first, int second) => Amount + first + second;
                public int Computed => throw new Exception("do not invoke getters");
                public class Inventory { public int Get(int slot) => slot * 3; }
            }
            """;
        public RecoveryFixture() => System.IO.Directory.CreateDirectory(Directory);
        public string Compile(string name, string source, string? reference = null)
        {
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(path => MetadataReference.CreateFromFile(path)).ToList();
            if (reference is not null) references.Add(MetadataReference.CreateFromFile(reference));
            var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
            string path = Path.Combine(Directory, name + ".dll");
            using var output = File.Create(path);
            var result = compilation.Emit(output);
            Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
            return path;
        }
        public void Dispose()
        {
            string fullPath = Path.GetFullPath(Directory);
            if (!fullPath.StartsWith(Path.Combine(Path.GetTempPath(), "TrainerStudio.RecoveryTests."), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unexpected recovery fixture cleanup path.");
            System.IO.Directory.Delete(fullPath, recursive: true);
        }
    }
}
