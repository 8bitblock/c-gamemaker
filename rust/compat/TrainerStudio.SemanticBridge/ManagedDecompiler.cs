using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.OutputVisitor;
using ICSharpCode.Decompiler.Disassembler;
using ICSharpCode.Decompiler.Metadata;

namespace TrainerStudio.SemanticBridge;

internal static class ManagedDecompiler
{
    public static object Invoke(JsonElement parameters)
    {
        byte[] bytes = parameters.GetProperty("imageBase64").GetBytesFromBase64();
        string path = parameters.GetProperty("path").GetString()!;
        var selected = MetadataTokens.EntityHandle(parameters.GetProperty("metadataToken").GetInt32());
        int maximum = parameters.GetProperty("maximumCharacters").GetInt32();
        using var module = new PEFile(path, new MemoryStream(bytes, writable: false), PEStreamOptions.PrefetchEntireImage);
        using var resolver = new SuppliedResolver(parameters.GetProperty("references"));
        using var writer = new LimitedWriter(maximum);
        bool truncated = false;
        try
        {
            if (parameters.GetProperty("language").GetString() == "CSharp")
            {
                var settings = new DecompilerSettings { UseDebugSymbols = false, ThrowOnAssemblyResolveErrors = false, LoadInMemory = true };
                var decompiler = new CSharpDecompiler(module, resolver, settings);
                var tree = selected.Kind == HandleKind.TypeDefinition ? decompiler.DecompileTypes([(TypeDefinitionHandle)selected]) : decompiler.Decompile(selected);
                tree.AcceptVisitor(new CSharpOutputVisitor(writer, settings.CSharpFormattingOptions));
            }
            else
            {
                using var output = new PlainTextOutput(writer);
                var disassembler = new ReflectionDisassembler(output, CancellationToken.None) { ShowMetadataTokens = true };
                if (selected.Kind == HandleKind.TypeDefinition) disassembler.DisassembleType(module, (TypeDefinitionHandle)selected);
                else disassembler.DisassembleMethod(module, (MethodDefinitionHandle)selected);
            }
        }
        catch (OutputLimitException) { truncated = true; }
        return new { text = writer.ToString(), truncated };
    }
    private sealed class SuppliedResolver : IAssemblyResolver, IDisposable
    {
        private readonly Dictionary<string, MetadataFile> files = new(StringComparer.OrdinalIgnoreCase);
        public SuppliedResolver(JsonElement references)
        {
            foreach (var reference in references.EnumerateArray())
            {
                string name = reference.GetProperty("name").GetString()!;
                files.Add(name, new PEFile(reference.GetProperty("path").GetString()!, new MemoryStream(reference.GetProperty("imageBase64").GetBytesFromBase64(), false), PEStreamOptions.PrefetchEntireImage));
            }
        }
        public MetadataFile? Resolve(IAssemblyReference reference) => files.GetValueOrDefault(reference.Name);
        public MetadataFile? ResolveModule(MetadataFile mainModule, string moduleName) => files.GetValueOrDefault(Path.GetFileNameWithoutExtension(moduleName));
        public Task<MetadataFile?> ResolveAsync(IAssemblyReference reference) => Task.FromResult(Resolve(reference));
        public Task<MetadataFile?> ResolveModuleAsync(MetadataFile mainModule, string moduleName) => Task.FromResult(ResolveModule(mainModule, moduleName));
        public IDisposable? BeginSnapshot() => null;
        public void Dispose() { foreach (var file in files.Values) file.Dispose(); }
    }
    private sealed class OutputLimitException : Exception;
    private sealed class LimitedWriter(int maximum) : TextWriter
    {
        private readonly StringBuilder text = new();
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value) { if (text.Length >= maximum) throw new OutputLimitException(); text.Append(value); }
        public override void Write(string? value) { if (value is null) return; int count = Math.Min(value.Length, Math.Max(0, maximum - text.Length)); text.Append(value.AsSpan(0, count)); if (count < value.Length) throw new OutputLimitException(); }
        public override void Write(char[] buffer, int index, int count) => Write(new string(buffer, index, count));
        public override string ToString() => text.ToString();
    }
}
