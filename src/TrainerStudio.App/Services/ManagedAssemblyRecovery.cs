using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.OutputVisitor;
using ICSharpCode.Decompiler.Disassembler;
using ICSharpCode.Decompiler.Metadata;

namespace TrainerStudio.App.Services;

public enum RecoveryLanguage { CSharp, IL }

public sealed record RecoveryAssembly(string Path, string Module, string AssemblyName, string Sha256, Guid Mvid,
    IReadOnlyList<RecoveryType> Types, IReadOnlyList<string> Warnings);
public sealed record RecoveryType(int MetadataToken, string FullName, IReadOnlyList<RecoveryMethod> Methods);
public sealed record RecoveryMethod(int MetadataToken, string Name, string DisplayName, bool HasBody);
public sealed record RecoveryDocument(string Text, RecoveryLanguage Language, string AssemblyPath, string Sha256,
    string TypeFullName, string MemberName, IReadOnlyList<string> Warnings);

/// <summary>Reads managed PE files without loading the target into the CLR or consulting symbols.</summary>
public static class ManagedAssemblyRecovery
{
    public const long MaximumFileBytes = 256L * 1024 * 1024;
    public const int MaximumTypes = 50_000;
    public const int MaximumMethods = 250_000;
    public const int MaximumOutputCharacters = 2_000_000;
    public static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(30);
    private static readonly SemaphoreSlim RecoveryGate = new(1);
    private const string ReconstructionNotice = "Recovered C# is a reconstruction of compiled code, not verified original source. Comments, original local names, and source breakpoint mappings may be unavailable.";

    public static Task<RecoveryAssembly> LoadAsync(string path, CancellationToken cancellation = default) =>
        RunBoundedAsync(token =>
        {
            if (RustDiscoveryClient.Enabled) return RustDiscoveryClient.Run<RecoveryAssembly>("managed.recovery.load", path, cancellation: token);
            string fullPath = NormalizePath(path);
            byte[] bytes = ReadSnapshot(fullPath, token);
            using var stream = new MemoryStream(bytes, writable: false);
            using var pe = OpenManagedPe(stream);
            var metadata = pe.GetMetadataReader();
            ValidateMetadataSize(metadata);
            var types = new List<RecoveryType>();
            var names = new SignatureNames();
            foreach (var handle in metadata.TypeDefinitions)
            {
                token.ThrowIfCancellationRequested();
                var type = metadata.GetTypeDefinition(handle);
                string fullName = TypeName(metadata, handle);
                if (fullName == "<Module>") continue;
                var methods = new List<RecoveryMethod>();
                foreach (var methodHandle in type.GetMethods())
                {
                    token.ThrowIfCancellationRequested();
                    var method = metadata.GetMethodDefinition(methodHandle);
                    string name = BoundedName(metadata.GetString(method.Name));
                    ValidateMethodSignature(metadata.GetBlobReader(method.Signature));
                    var signature = method.DecodeSignature(names, genericContext: (object?)null);
                    string generic = signature.GenericParameterCount == 0 ? "" : "<" + string.Join(", ", Enumerable.Range(0, signature.GenericParameterCount).Select(i => "!!" + i)) + ">";
                    string display = BoundedName($"{name}{generic}({string.Join(", ", signature.ParameterTypes)}) : {signature.ReturnType}");
                    methods.Add(new(MetadataTokens.GetToken(methodHandle), name, display, method.RelativeVirtualAddress != 0));
                }
                types.Add(new(MetadataTokens.GetToken(handle), fullName, methods.AsReadOnly()));
            }
            return new RecoveryAssembly(fullPath, Path.GetFileName(fullPath), AssemblyName(metadata),
                Convert.ToHexString(SHA256.HashData(bytes)), metadata.GetGuid(metadata.GetModuleDefinition().Mvid),
                types.OrderBy(type => type.FullName, StringComparer.Ordinal).ToArray(),
                [ReconstructionNotice]);
        }, cancellation);

    public static Task<RecoveryDocument> RecoverAsync(RecoveryAssembly assembly, int metadataToken,
        RecoveryLanguage language, CancellationToken cancellation = default) => RunBoundedAsync(token =>
    {
        if (RustDiscoveryClient.Enabled) return RustDiscoveryClient.Run<RecoveryDocument>("managed.recovery.recover", assembly.Path, new { assembly, metadataToken, language }, token);
        ArgumentNullException.ThrowIfNull(assembly);
        if (!Enum.IsDefined(language)) throw new ArgumentOutOfRangeException(nameof(language));
        if (assembly.Sha256 is null || assembly.Sha256.Length != 64 || !assembly.Sha256.All(Uri.IsHexDigit))
            throw new ArgumentException("The selected assembly has no valid SHA-256 identity.", nameof(assembly));
        string fullPath = NormalizePath(assembly.Path);
        byte[] bytes = ReadSnapshot(fullPath, token);
        string sha = Convert.ToHexString(SHA256.HashData(bytes));
        if (!string.Equals(sha, assembly.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The assembly changed after it was opened. Open it again before recovering code.");
        using var stream = new MemoryStream(bytes, writable: false);
        using var pe = OpenManagedPe(stream);
        var metadata = pe.GetMetadataReader();
        ValidateMetadataSize(metadata);
        if (metadata.GetGuid(metadata.GetModuleDefinition().Mvid) != assembly.Mvid ||
            !string.Equals(AssemblyName(metadata), assembly.AssemblyName, StringComparison.Ordinal))
            throw new InvalidOperationException("The selected assembly identity does not match its metadata. Open it again.");
        EntityHandle selected;
        try { selected = MetadataTokens.EntityHandle(metadataToken); }
        catch (ArgumentException ex) { throw new ArgumentException("Select a type or method from this assembly.", nameof(metadataToken), ex); }
        TypeDefinitionHandle typeHandle;
        string memberName;
        if (selected.Kind == HandleKind.TypeDefinition && MetadataTokens.GetRowNumber(selected) is > 0 and var typeRow && typeRow <= metadata.TypeDefinitions.Count)
        {
            typeHandle = (TypeDefinitionHandle)selected;
            memberName = "";
        }
        else if (selected.Kind == HandleKind.MethodDefinition && MetadataTokens.GetRowNumber(selected) is > 0 and var methodRow && methodRow <= metadata.MethodDefinitions.Count)
        {
            var method = metadata.GetMethodDefinition((MethodDefinitionHandle)selected);
            typeHandle = method.GetDeclaringType();
            memberName = BoundedName(metadata.GetString(method.Name));
        }
        else throw new ArgumentException("Select an existing type or method from this assembly.", nameof(metadataToken));
        string typeName = TypeName(metadata, typeHandle);
        if (typeName == "<Module>") throw new ArgumentException("Select a declared type or one of its methods.", nameof(metadataToken));

        // PEFile receives the exact hash-verified bytes, never a filename it could reopen after validation.
        using var module = new PEFile(fullPath, new MemoryStream(bytes, writable: false), PEStreamOptions.PrefetchEntireImage);
        using var writer = new LimitedWriter(MaximumOutputCharacters, token);
        var warnings = new List<string>();
        writer.WriteLine("// " + (language == RecoveryLanguage.CSharp ? ReconstructionNotice : "IL disassembly of the selected compiled member; no target code was executed."));
        writer.WriteLine($"// Module: {SafeComment(Path.GetFileName(fullPath))}; SHA-256: {sha}; MVID: {assembly.Mvid:D}; token: 0x{metadataToken:X8}");
        writer.WriteLine();
        try
        {
            if (language == RecoveryLanguage.CSharp)
            {
                warnings.Add(ReconstructionNotice);
                using var resolver = new LocalMetadataResolver(fullPath, token, warnings);
                var settings = new DecompilerSettings { UseDebugSymbols = false, ThrowOnAssemblyResolveErrors = false, LoadInMemory = true };
                var decompiler = new CSharpDecompiler(module, resolver, settings) { CancellationToken = token };
                var tree = selected.Kind == HandleKind.TypeDefinition
                    ? decompiler.DecompileTypes([(TypeDefinitionHandle)selected]) : decompiler.Decompile(selected);
                tree.AcceptVisitor(new CSharpOutputVisitor(writer, settings.CSharpFormattingOptions));
            }
            else
            {
                using var output = new PlainTextOutput(writer);
                var disassembler = new ReflectionDisassembler(output, token) { ShowMetadataTokens = true };
                if (selected.Kind == HandleKind.TypeDefinition) disassembler.DisassembleType(module, (TypeDefinitionHandle)selected);
                else disassembler.DisassembleMethod(module, (MethodDefinitionHandle)selected);
            }
        }
        catch (OutputLimitException)
        {
            warnings.Add($"Output was truncated at {MaximumOutputCharacters:N0} characters. Select an individual method to recover a smaller document.");
        }
        token.ThrowIfCancellationRequested();
        return new RecoveryDocument(writer.ToString(), language, fullPath, sha, typeName, memberName, warnings.Distinct().ToArray());
    }, cancellation);

    private static async Task<T> RunBoundedAsync<T>(Func<CancellationToken, T> work, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(OperationTimeout);
        var operation = Task.Run(async () =>
        {
            await RecoveryGate.WaitAsync(timeout.Token).ConfigureAwait(false);
            try { return work(timeout.Token); }
            finally { RecoveryGate.Release(); }
        }, CancellationToken.None);
        try { return await operation.WaitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { throw new TimeoutException("Managed recovery exceeded its 30 second limit. Select a smaller assembly or an individual method."); }
        catch (BadImageFormatException ex)
        { throw new InvalidDataException("The file does not contain readable .NET metadata or IL.", ex); }
        finally
        {
            if (operation.IsCompleted) timeout.Dispose();
            else _ = operation.ContinueWith(task => { _ = task.Exception; timeout.Dispose(); }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private static string NormalizePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string full = Path.GetFullPath(path);
        string extension = Path.GetExtension(full);
        if (!extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a .NET .dll or .exe file.", nameof(path));
        return full;
    }

    private static byte[] ReadSnapshot(string path, CancellationToken cancellation, long maximum = MaximumFileBytes)
    {
        cancellation.ThrowIfCancellationRequested();
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        if (file.Length == 0) throw new InvalidDataException("The selected assembly is empty.");
        if (file.Length > maximum) throw new InvalidDataException($"The selected assembly exceeds the {maximum / (1024 * 1024)} MB recovery limit.");
        var bytes = new byte[checked((int)file.Length)];
        int read = 0;
        while (read < bytes.Length)
        {
            cancellation.ThrowIfCancellationRequested();
            int count = file.Read(bytes, read, Math.Min(65536, bytes.Length - read));
            if (count == 0) throw new IOException("The assembly changed while it was being read. Open it again.");
            read += count;
        }
        if (file.ReadByte() != -1) throw new IOException("The assembly changed while it was being read. Open it again.");
        cancellation.ThrowIfCancellationRequested();
        return bytes;
    }

    private static PEReader OpenManagedPe(Stream stream)
    {
        var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        if (pe.HasMetadata && pe.PEHeaders.CorHeader is not null) return pe;
        pe.Dispose();
        throw new NotSupportedException("This is a native executable, not a managed .NET assembly. Open Native / IL2CPP recovery to inspect native disassembly and IL2CPP type schemas; this .NET reader requires managed IL.");
    }

    private static void ValidateMetadataSize(MetadataReader metadata)
    {
        if (metadata.TypeDefinitions.Count > MaximumTypes || metadata.MethodDefinitions.Count > MaximumMethods)
            throw new InvalidDataException($"The assembly exceeds recovery limits ({MaximumTypes:N0} types or {MaximumMethods:N0} methods).");
    }

    private static void ValidateMethodSignature(BlobReader signature)
    {
        if (signature.Length > 16_384) throw new InvalidDataException("A method signature exceeds the recovery limit.");
        var header = signature.ReadSignatureHeader();
        if (header.Kind != SignatureKind.Method) throw new InvalidDataException("A method has an invalid signature header.");
        int genericCount = header.IsGeneric ? signature.ReadCompressedInteger() : 0;
        int parameterCount = signature.ReadCompressedInteger();
        if (genericCount is < 0 or > 256 || parameterCount is < 0 or > 4096 || parameterCount >= signature.RemainingBytes)
            throw new InvalidDataException("A method signature exceeds the recovery limit of 256 generic parameters or 4,096 parameters, or its declared counts do not fit its data.");
    }

    private static string AssemblyName(MetadataReader metadata) => BoundedName(metadata.IsAssembly
        ? metadata.GetString(metadata.GetAssemblyDefinition().Name) : metadata.GetString(metadata.GetModuleDefinition().Name));
    private static string BoundedName(string name) => name.Length <= 16_384 ? name : throw new InvalidDataException("A metadata name exceeds the recovery limit.");
    private static string SafeComment(string value) => value.Replace('\r', ' ').Replace('\n', ' ');

    private static string TypeName(MetadataReader metadata, TypeDefinitionHandle handle)
    {
        var parts = new Stack<string>();
        string ns = "";
        while (!handle.IsNil)
        {
            if (parts.Count == 64) throw new InvalidDataException("Type nesting exceeds the recovery limit.");
            var type = metadata.GetTypeDefinition(handle);
            parts.Push(BoundedName(metadata.GetString(type.Name)));
            ns = metadata.GetString(type.Namespace);
            handle = type.GetDeclaringType();
        }
        return BoundedName((ns.Length == 0 ? "" : ns + ".") + string.Join("+", parts));
    }

    private sealed class SignatureNames : ISignatureTypeProvider<string, object?>
    {
        public string GetArrayType(string elementType, ArrayShape shape) => BoundedName(elementType + "[" + new string(',', Math.Clamp(shape.Rank - 1, 0, 32)) + "]");
        public string GetByReferenceType(string elementType) => BoundedName(elementType + "&");
        public string GetFunctionPointerType(MethodSignature<string> signature) => "methodptr";
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => BoundedName(genericType + "<" + string.Join(", ", typeArguments) + ">");
        public string GetGenericMethodParameter(object? genericContext, int index) => "!!" + index;
        public string GetGenericTypeParameter(object? genericContext, int index) => "!" + index;
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
        public string GetPinnedType(string elementType) => elementType;
        public string GetPointerType(string elementType) => BoundedName(elementType + "*");
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode switch
        {
            PrimitiveTypeCode.Void => "void", PrimitiveTypeCode.Boolean => "bool", PrimitiveTypeCode.Byte => "byte",
            PrimitiveTypeCode.SByte => "sbyte", PrimitiveTypeCode.Char => "char", PrimitiveTypeCode.Int16 => "short",
            PrimitiveTypeCode.UInt16 => "ushort", PrimitiveTypeCode.Int32 => "int", PrimitiveTypeCode.UInt32 => "uint",
            PrimitiveTypeCode.Int64 => "long", PrimitiveTypeCode.UInt64 => "ulong", PrimitiveTypeCode.Single => "float",
            PrimitiveTypeCode.Double => "double", PrimitiveTypeCode.String => "string", PrimitiveTypeCode.Object => "object",
            PrimitiveTypeCode.IntPtr => "nint", PrimitiveTypeCode.UIntPtr => "nuint", _ => typeCode.ToString()
        };
        public string GetSZArrayType(string elementType) => BoundedName(elementType + "[]");
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => TypeName(reader, handle);
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var parts = new Stack<string>();
            string ns;
            while (true)
            {
                if (parts.Count == 64) throw new InvalidDataException("Referenced type nesting exceeds the recovery limit.");
                var type = reader.GetTypeReference(handle);
                parts.Push(BoundedName(reader.GetString(type.Name)));
                ns = reader.GetString(type.Namespace);
                if (type.ResolutionScope.Kind != HandleKind.TypeReference) break;
                handle = (TypeReferenceHandle)type.ResolutionScope;
            }
            return BoundedName((ns.Length == 0 ? "" : ns + ".") + string.Join("+", parts));
        }
        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            "TypeSpec(0x" + MetadataTokens.GetToken(handle).ToString("X8", CultureInfo.InvariantCulture) + ")";
    }

    private sealed class OutputLimitException : Exception;
    private sealed class LimitedWriter(int maximum, CancellationToken cancellation) : TextWriter
    {
        private readonly StringBuilder text = new();
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value)
        {
            cancellation.ThrowIfCancellationRequested();
            if (text.Length >= maximum) throw new OutputLimitException();
            text.Append(value);
        }
        public override void Write(string? value)
        {
            if (value is null) return;
            cancellation.ThrowIfCancellationRequested();
            int remaining = maximum - text.Length;
            text.Append(value.AsSpan(0, Math.Min(remaining, value.Length)));
            if (value.Length > remaining) throw new OutputLimitException();
        }
        public override void Write(char[] buffer, int index, int count) => Write(new string(buffer, index, count));
        public override string ToString() => text.ToString();
    }

    // Only adjacent files and the already installed runtime are candidates. No target CLR load,
    // symbol server, package restore, process inspection, property invocation, or executable plugin.
    private sealed class LocalMetadataResolver(string assemblyPath, CancellationToken cancellation, List<string> warnings) : IAssemblyResolver, IDisposable
    {
        private readonly Dictionary<string, MetadataFile?> cache = new(StringComparer.OrdinalIgnoreCase);
        private readonly string directory = Path.GetDirectoryName(assemblyPath)!;
        private readonly Dictionary<string, string> runtimeFiles = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .GroupBy(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key!, group => group.First(), StringComparer.OrdinalIgnoreCase);
        private long totalBytes;

        public MetadataFile? Resolve(IAssemblyReference reference)
        {
            cancellation.ThrowIfCancellationRequested();
            string name = reference.Name;
            if (!IsFileName(name)) return null;
            lock (cache)
            {
                if (cache.TryGetValue(name, out var found)) return found;
                if (cache.Count >= 128) { Warn("The local dependency limit was reached. C# reconstruction may be incomplete; IL remains available."); return null; }
                var candidates = new List<string> { Path.Combine(directory, name + ".dll"), Path.Combine(directory, name + ".exe") };
                if (runtimeFiles.TryGetValue(name, out string? runtime)) candidates.Add(runtime);
                foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!File.Exists(candidate)) continue;
                    var module = ReadReference(candidate);
                    if (module is not null && string.Equals(AssemblyName(module.Metadata), name, StringComparison.OrdinalIgnoreCase))
                    {
                        if (reference.Version is { } expected && module.Metadata.IsAssembly && module.Metadata.GetAssemblyDefinition().Version is { } resolved && expected != resolved)
                            Warn($"Local reference '{name}' uses version {resolved}; the selected assembly expected {expected}. C# reconstruction may be incomplete; IL remains available.");
                        return cache[name] = module;
                    }
                    module?.Dispose();
                }
                Warn($"Local reference '{BoundedName(name)}' was unavailable. C# reconstruction may be incomplete; IL remains available.");
                cache[name] = null;
                return null;
            }
        }

        public MetadataFile? ResolveModule(MetadataFile mainModule, string moduleName)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!IsFileName(moduleName)) return null;
            lock (cache)
            {
                string key = "module:" + moduleName;
                if (cache.TryGetValue(key, out var found)) return found;
                if (cache.Count >= 128) return null;
                string path = Path.Combine(directory, moduleName);
                return cache[key] = File.Exists(path) ? ReadReference(path) : null;
            }
        }
        public Task<MetadataFile?> ResolveAsync(IAssemblyReference reference) => Task.FromResult(Resolve(reference));
        public Task<MetadataFile?> ResolveModuleAsync(MetadataFile mainModule, string moduleName) => Task.FromResult(ResolveModule(mainModule, moduleName));
        public IDisposable? BeginSnapshot() => null;
        private static bool IsFileName(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 256 && name != "." && name != ".." &&
            name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && name == Path.GetFileName(name);
        private MetadataFile? ReadReference(string path)
        {
            try
            {
                long remaining = Math.Min(MaximumFileBytes, 512L * 1024 * 1024 - totalBytes);
                if (remaining <= 0) { Warn("The local dependency byte limit was reached. C# reconstruction may be incomplete."); return null; }
                byte[] bytes = ReadSnapshot(path, cancellation, remaining);
                totalBytes += bytes.Length;
                var module = new PEFile(path, new MemoryStream(bytes, writable: false), PEStreamOptions.PrefetchEntireImage);
                try { ValidateMetadataSize(module.Metadata); return module; }
                catch { module.Dispose(); throw; }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
            { Warn($"Local reference '{Path.GetFileName(path)}' could not be read: {ex.Message}"); return null; }
        }
        private void Warn(string message) { if (warnings.Count < 32 && !warnings.Contains(message)) warnings.Add(message); }
        public void Dispose() { foreach (var module in cache.Values.Distinct()) module?.Dispose(); }
    }
}
