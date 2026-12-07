using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using dnlib.DotNet;
using dnlib.DotNet.Pdb;

namespace TrainerStudio.DebugWorker;

internal sealed record SymbolDocument(string Path, Guid HashAlgorithm, byte[] Hash);
internal sealed record SourcePoint(int Token, int Offset, SymbolDocument Document, int Line, int EndLine);

/// <summary>Reads symbols without executing target code or invoking source-server scripts.</summary>
internal sealed class ModuleSymbols : IDisposable
{
    private readonly ModuleDefMD metadata;
    private readonly string sourceRoot;
    private readonly Dictionary<int, List<SourcePoint>> points = [];
    private sealed record LocalScopeName(int Index, string Name, int Start, int End);
    private readonly Dictionary<int, List<LocalScopeName>> locals = [];
    private ILookup<string, IGrouping<SymbolDocument, SourcePoint>>? documentsByFileName;
    private bool indexed;
    public string Status { get; private set; } = "No symbols";
    public string Path { get; }
    public int MethodCount => (int)metadata.Metadata.TablesStream.MethodTable.Rows;
    internal IEnumerable<SourcePoint> SequencePoints { get { Index(); return points.Values.SelectMany(p => p); } }
    public ModuleSymbols(string path, string sourceRoot)
    {
        Path = path;
        this.sourceRoot = sourceRoot;
        metadata = ModuleDefMD.Load(path, new ModuleCreationOptions { TryToLoadPdbFromDisk = true, PdbOptions = PdbReaderOptions.None });
        if (metadata.PdbState is not null) Status = metadata.PdbState.PdbFileKind.ToString();
    }
    public MethodDef? Method(int token) => metadata.ResolveToken((uint)token) as MethodDef;
    public TypeDef? Type(int token) => metadata.ResolveToken((uint)token) as TypeDef;
    public string MethodName(int token) => Method(token)?.FullName ?? $"method 0x{token:X8}";
    public IEnumerable<MethodDef> Methods => metadata.GetTypes().SelectMany(t => t.Methods);
    public IReadOnlyDictionary<int, string> LocalNames(int token, int offset)
    {
        Index();
        var result = new Dictionary<int, string>();
        if (locals.TryGetValue(token, out var list))
            foreach (var item in list.Where(l => l.Start <= offset && offset < l.End).OrderBy(l => l.Start)) result[item.Index] = item.Name;
        return result;
    }
    public SourcePoint? At(int token, int offset)
    {
        Index();
        if (!points.TryGetValue(token, out var list)) return null;
        int index = PointAtOrBefore(list, offset);
        return index < 0 ? null : list[index];
    }
    public (int Start, int End)? StepRange(int token, int offset)
    {
        Index();
        if (!points.TryGetValue(token, out var list)) return null;
        int index = PointAtOrBefore(list, offset);
        if (index < 0) return null;
        int start = list[index].Offset;
        if (index + 1 < list.Count) return (start, list[index + 1].Offset);
        var last = Method(token)?.Body?.Instructions.LastOrDefault();
        return (start, last is null ? start + 1 : checked((int)last.Offset + last.GetSize()));
    }
    // Both symbol readers append sequence points in IL order. Equal offsets use the last entry.
    private static int PointAtOrBefore(List<SourcePoint> list, int offset)
    {
        int lo = 0, hi = list.Count;
        while (lo < hi)
        {
            int middle = lo + (hi - lo) / 2;
            if (list[middle].Offset <= offset) lo = middle + 1;
            else hi = middle;
        }
        return lo - 1;
    }
    public IEnumerable<SourcePoint> Find(string sourcePath, int line)
    {
        Index();
        var requested = System.IO.Path.GetFullPath(sourcePath);
        documentsByFileName ??= points.Values.SelectMany(list => list).GroupBy(p => p.Document)
            .ToLookup(group => System.IO.Path.GetFileName(group.Key.Path), StringComparer.OrdinalIgnoreCase);
        foreach (var group in documentsByFileName[System.IO.Path.GetFileName(requested)])
        {
            var locations = group.Where(p => p.Line <= line && p.EndLine >= line).ToArray();
            if (locations.Length > 0 && CandidatePaths(group.Key.Path).Any(candidate => File.Exists(candidate)
                    && string.Equals(System.IO.Path.GetFullPath(candidate), requested, StringComparison.OrdinalIgnoreCase))
                && MatchesChecksum(requested, group.Key))
                foreach (var point in locations) yield return point;
        }
    }
    public (string Path, bool Verified) Resolve(SymbolDocument document)
    {
        foreach (var candidate in CandidatePaths(document.Path).Distinct(StringComparer.OrdinalIgnoreCase))
            if (MatchesChecksum(candidate, document)) return (System.IO.Path.GetFullPath(candidate), true);
        return (document.Path, false);
    }
    private IEnumerable<string> CandidatePaths(string documentPath)
    {
        yield return documentPath;
        if (!string.IsNullOrWhiteSpace(sourceRoot))
        {
            var parts = documentPath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < parts.Length; i++)
                yield return System.IO.Path.Combine(sourceRoot, System.IO.Path.Combine(parts.Skip(i).ToArray()));
        }
    }
    private static bool MatchesChecksum(string path, SymbolDocument document)
    {
        if (document.Hash is not { Length: > 0 } || !File.Exists(path)) return false;
        try
        {
            using var input = File.OpenRead(path);
            byte[]? actual = document.HashAlgorithm == new Guid("8829d00f-11b8-4213-878b-770e8597ac16") ? SHA256.HashData(input)
                : document.HashAlgorithm == new Guid("ff1816ec-aa5e-4d10-87f7-6f4963833460") ? SHA1.HashData(input)
                : document.HashAlgorithm == new Guid("406ea660-64cf-4c82-b6f0-42d48172a799") ? MD5.HashData(input) : null;
            return actual is not null && actual.AsSpan().SequenceEqual(document.Hash);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
    private void Index()
    {
        if (indexed) return;
        indexed = true;
        if (metadata.PdbState is null) return;
        // The platform metadata reader verifies Portable PDB identity against the PE debug directory.
        try
        {
            using var pe = new PEReader(File.OpenRead(Path));
            if (pe.TryOpenAssociatedPortablePdb(Path, p => File.Exists(p) ? File.OpenRead(p) : null, out var provider, out _))
            {
                using (provider)
                {
                    var reader = provider!.GetMetadataReader();
                    var documents = new Dictionary<DocumentHandle, SymbolDocument>();
                    foreach (var handle in reader.MethodDebugInformation)
                    {
                        int token = MetadataTokens.GetToken(handle.ToDefinitionHandle());
                        var info = reader.GetMethodDebugInformation(handle);
                        foreach (var point in info.GetSequencePoints())
                        {
                            if (point.IsHidden) continue;
                            var documentHandle = point.Document.IsNil ? info.Document : point.Document;
                            if (!documents.TryGetValue(documentHandle, out var document))
                            {
                                var doc = reader.GetDocument(documentHandle);
                                documents[documentHandle] = document = new(reader.GetString(doc.Name),
                                    doc.HashAlgorithm.IsNil ? Guid.Empty : reader.GetGuid(doc.HashAlgorithm), reader.GetBlobBytes(doc.Hash));
                            }
                            Add(new(token, point.Offset, document, point.StartLine, point.EndLine));
                        }
                    }
                    foreach (var scopeHandle in reader.LocalScopes)
                    {
                        var scope = reader.GetLocalScope(scopeHandle);
                        var names = locals.GetValueOrDefault(MetadataTokens.GetToken(scope.Method)) ?? [];
                        locals[MetadataTokens.GetToken(scope.Method)] = names;
                        foreach (var localHandle in scope.GetLocalVariables())
                        {
                            var local = reader.GetLocalVariable(localHandle);
                            names.Add(new(local.Index, reader.GetString(local.Name), scope.StartOffset, scope.EndOffset));
                        }
                    }
                }
                return;
            }
        }
        catch (BadImageFormatException)
        {
            // The fallback indexes every method from the beginning. Drop any partial portable-PDB index.
            points.Clear();
            locals.Clear();
        }
        // dnlib's managed Windows PDB reader checks the PDB GUID/age when loading the module.
        var windowsDocuments = new Dictionary<PdbDocument, SymbolDocument>(ReferenceEqualityComparer.Instance);
        foreach (var type in metadata.GetTypes())
        foreach (var method in type.Methods)
        {
            if (!method.HasBody) continue;
            int token = (int)method.MDToken.Raw;
            foreach (var instruction in method.Body.Instructions)
            {
                var p = instruction.SequencePoint;
                if (p is null || p.StartLine == 0xFEEFEE) continue;
                if (!windowsDocuments.TryGetValue(p.Document, out var document))
                    windowsDocuments[p.Document] = document = new(p.Document.Url, p.Document.CheckSumAlgorithmId, p.Document.CheckSum);
                Add(new(token, (int)instruction.Offset, document, p.StartLine, p.EndLine));
            }
            var names = new List<LocalScopeName>();
            void Visit(PdbScope? scope)
            {
                if (scope is null) return;
                foreach (var local in scope.Variables) names.Add(new(local.Index, local.Name, (int)(scope.Start?.Offset ?? 0), (int?)scope.End?.Offset ?? int.MaxValue));
                foreach (var child in scope.Scopes) Visit(child);
            }
            Visit(method.Body.PdbMethod?.Scope);
            locals[token] = names;
        }
    }
    private void Add(SourcePoint point)
    {
        if (!points.TryGetValue(point.Token, out var list)) points[point.Token] = list = [];
        list.Add(point);
    }
    public void Dispose() => metadata.Dispose();
}

