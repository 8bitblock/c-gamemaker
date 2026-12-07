using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record ManagedDiscoveryOptions
{
    public int MaximumAssemblies { get; init; } = 128;
    public int MaximumTypes { get; init; } = 50_000;
    public int MaximumFields { get; init; } = 250_000;
    public int MaximumCandidates { get; init; } = 5_000;
    public int MaximumDepth { get; init; } = 6;
    public string? RootTypeFilter { get; init; }
    public string? RootModuleFilter { get; init; }
    public string? TargetTypeFilter { get; init; }
    public string? TargetModuleFilter { get; init; }
    public long MaximumAssemblyBytes { get; init; } = 256L * 1024 * 1024;
    public long MaximumTotalBytes { get; init; } = 1024L * 1024 * 1024;
    public IReadOnlyList<string>? IncludedModules { get; init; }
    public bool PlanFieldPaths { get; init; } = true;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeMethodAttributes { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeParameterDetails { get; init; }
}

public sealed record ManagedCatalogAssembly(string Name, string Module, string Path, int TypeCount);
public sealed record ManagedCatalogField(string Name, string DisplayName, string FieldType, bool IsStatic,
    bool IsReadOnly, bool IsLiteral, bool IsThreadStatic, string Limitation)
{
    public int MetadataToken { get; init; }
    public string? ConstantValue { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? FieldTypeAssembly { get; init; }
}
public sealed record ManagedCatalogMethod(string Name, string ReturnType, IReadOnlyList<string> ParameterTypes,
    bool IsStatic, bool IsGeneric, int MetadataToken, string Limitation)
{
    public const int MaximumDetailedParameters = 128;
    public IReadOnlyList<string> ParameterNames { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? AttributeTypes { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ManagedParameterMetadata?>? ParameterMetadata { get; init; }

    public string DisplaySignature() => (IsStatic ? "static " : "") + ReturnType + " " + Name + "(" +
        string.Join(", ", ParameterTypes.Select((type, i) => i < ParameterNames.Count && !string.IsNullOrEmpty(ParameterNames[i])
            ? type + " " + ParameterNames[i] : type)) + ")";
}
public sealed record ManagedParameterMetadata(string? Modifier, string? DefaultValue, bool Optional);
public sealed record ManagedCatalogType(string Assembly, string Module, string FullName, string BaseType,
    bool IsValueType, bool IsEnum, bool IsGeneric, IReadOnlyList<ManagedCatalogField> Fields,
    IReadOnlyList<string> Properties, IReadOnlyList<string> Methods)
{
    public IReadOnlyList<ManagedCatalogMethod> MethodSignatures { get; init; } = [];
    /// <summary>Abstract classes, static classes and interfaces: types no constructor can instantiate.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsAbstract { get; init; }
}
public sealed record ManagedFieldCandidate(Guid Id, string Name, string DisplayPath, ValueKind ValueKind,
    bool IsBoolean, bool IsEnum, bool CanWrite, ManagedFieldRecipe Recipe, string Note);
public interface IManagedCollectionPath
{
    Guid Id { get; }
    string DisplayPath { get; }
    ManagedFieldRecipe Recipe { get; }
    IReadOnlyList<ManagedCollectionKey> Keys { get; }
}
public sealed record ManagedCollectionCandidate(ManagedFieldCandidate Template, IReadOnlyList<ManagedCollectionKey> Keys) : IManagedCollectionPath
{
    public string DisplayPath => Template.DisplayPath;
    Guid IManagedCollectionPath.Id => Template.Id;
    ManagedFieldRecipe IManagedCollectionPath.Recipe => Template.Recipe;
}
public sealed record ManagedObjectCollection(Guid Id, ManagedFieldRecipe Recipe, IReadOnlyList<ManagedCollectionKey> Keys) : IManagedCollectionPath
{
    public string DisplayPath => ManagedCollectionValidation.PathName(Recipe);
    internal static Guid PathId(ManagedFieldRecipe recipe)
    {
        int selector = recipe.FieldPath.FindIndex(step => step.Kind != ManagedFieldStepKind.Field);
        var route = new { recipe.Module, recipe.TypeName, recipe.StaticField, recipe.StaticFieldType, Steps = recipe.FieldPath.Take(selector + 1) };
        return new Guid(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(route, JsonDefaults.Options)).AsSpan(0, 16));
    }
}
public sealed record ManagedGameCatalog(IReadOnlyList<ManagedCatalogAssembly> Assemblies,
    IReadOnlyList<ManagedCatalogType> Types, IReadOnlyList<ManagedFieldCandidate> Candidates,
    IReadOnlyList<string> Warnings, bool Truncated)
{
    public IReadOnlyList<ManagedCollectionCandidate> Collections { get; init; } = [];
    public IReadOnlyList<ManagedObjectCollection> ObjectCollections { get; init; } = [];
    public IEnumerable<IManagedCollectionPath> BrowseCollections() => Collections.Concat<IManagedCollectionPath>(ObjectCollections);
}

/// <summary>Reads managed metadata directly from PE files. Never loads or executes a game assembly or property getter.</summary>
public static class ManagedGameDiscovery
{
    /// <summary>The same bounded inventory used for discovery, for cache invalidation before parsing.</summary>
    public static IReadOnlyList<string> InputFiles(string executablePath, CancellationToken cancellation = default)
    {
        if (RustDiscoveryClient.Enabled) return RustDiscoveryClient.Run<IReadOnlyList<string>>("managed.inputs", executablePath, cancellation: cancellation);
        string selected = Path.GetFullPath(executablePath);
        return CandidateFiles(Path.GetDirectoryName(selected)!, selected, Path.GetFileNameWithoutExtension(selected), [], cancellation).Files;
    }
    public static Task<ManagedGameCatalog> DiscoverAsync(string executablePath, CancellationToken cancellation = default,
        ManagedDiscoveryOptions? options = null) => RustDiscoveryClient.Enabled
        ? RustDiscoveryClient.RunAsync<ManagedGameCatalog>("managed.discover", executablePath, options ?? new(), cancellation)
        : Task.Run(() => Discover(executablePath, cancellation, options ?? new()), cancellation);

    private static ManagedGameCatalog Discover(string executablePath, CancellationToken cancellation, ManagedDiscoveryOptions options)
    {
        ValidateOptions(options);
        string selected = Path.GetFullPath(executablePath);
        if (!File.Exists(selected)) throw new FileNotFoundException("Choose an existing game executable or managed assembly.", selected);
        string directory = Path.GetDirectoryName(selected)!;
        string stem = Path.GetFileNameWithoutExtension(selected);
        var warnings = new List<string>();
        var assemblies = new List<ManagedCatalogAssembly>();
        var types = new List<TypeInfo>();
        int fieldCount = 0, examined = 0, nativeCount = 0, frameworkCount = 0;
        long bytes = 0;
        var (files, inventoryTruncated) = CandidateFiles(directory, selected, stem, warnings, cancellation);
        bool truncated = inventoryTruncated;
        var includedModules = options.IncludedModules?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Loaders probe an assembly identity by its file name. A renamed copy (backup, patched or decompiled
        // variant) beside the canonically named file is never loaded and would duplicate every type.
        var canonicalNames = files.Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string path in files)
        {
            cancellation.ThrowIfCancellationRequested();
            if (includedModules is not null && !includedModules.Contains(Path.GetFileName(path))) continue;
            if (FrameworkAssembly(Path.GetFileNameWithoutExtension(path)) && !path.Equals(selected, StringComparison.OrdinalIgnoreCase))
            { frameworkCount++; continue; }
            if (examined >= options.MaximumAssemblies || types.Count >= options.MaximumTypes || fieldCount >= options.MaximumFields)
            { truncated = true; warnings.Add("The assembly/type/field discovery limit was reached. The catalog is partial."); break; }
            try
            {
                var info = new FileInfo(path);
                if (info.Length > options.MaximumAssemblyBytes)
                { truncated = true; warnings.Add($"{info.Name}: skipped because the file exceeds the assembly size limit."); continue; }
                if (bytes + info.Length > options.MaximumTotalBytes)
                { truncated = true; warnings.Add("The total assembly-byte limit was reached. The catalog is partial."); break; }
                bytes += info.Length;
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var pe = new PEReader(stream, PEStreamOptions.PrefetchMetadata);
                if (!pe.HasMetadata) { nativeCount++; continue; }
                var reader = pe.GetMetadataReader();
                if (!reader.IsAssembly) { warnings.Add(info.Name + ": managed netmodules are catalogued only through their containing assembly; skipped."); continue; }
                string assembly = reader.GetString(reader.GetAssemblyDefinition().Name);
                if (FrameworkAssembly(assembly) && !path.Equals(selected, StringComparison.OrdinalIgnoreCase))
                { frameworkCount++; continue; }
                if (!path.Equals(selected, StringComparison.OrdinalIgnoreCase) && canonicalNames.Contains(assembly) &&
                    !Path.GetFileNameWithoutExtension(path).Equals(assembly, StringComparison.OrdinalIgnoreCase))
                { warnings.Add($"{info.Name}: skipped because it is a renamed copy of {assembly}; the game loads that assembly from its own file."); continue; }
                // Native files and skipped duplicates are cheap to identify; the assembly limit bounds catalogued metadata.
                examined++;
                string module = Path.GetFileName(path);
                var provider = new TypeProvider(reader, assembly);
                int before = types.Count;
                foreach (var handle in reader.TypeDefinitions)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var definition = reader.GetTypeDefinition(handle);
                    string name = provider.Definition(handle).Name;
                    if (name == "<Module>") continue;
                    if (types.Count >= options.MaximumTypes || fieldCount >= options.MaximumFields)
                    { truncated = true; break; }
                    var baseType = provider.Handle(definition.BaseType);
                    bool isEnum = baseType.Name == "System.Enum", valueType = isEnum || baseType.Name == "System.ValueType";
                    bool generic = definition.GetGenericParameters().Count != 0 || name.Contains('`');
                    var fields = new List<FieldInfo>();
                    foreach (var fieldHandle in definition.GetFields())
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (fieldCount >= options.MaximumFields) { truncated = true; break; }
                        var field = reader.GetFieldDefinition(fieldHandle);
                        string fieldName = reader.GetString(field.Name);
                        TypeIdentity fieldType;
                        try { fieldType = field.DecodeSignature(provider, (object?)null); }
                        catch (BadImageFormatException) { fieldType = new("", "<invalid signature>", "invalid metadata"); }
                        bool isStatic = (field.Attributes & FieldAttributes.Static) != 0;
                        bool isReadOnly = (field.Attributes & FieldAttributes.InitOnly) != 0;
                        bool literal = (field.Attributes & FieldAttributes.Literal) != 0;
                        bool threadStatic = HasAttribute(reader, field.GetCustomAttributes(), provider, "System.ThreadStaticAttribute");
                        if (HasAttribute(reader, field.GetCustomAttributes(), provider, "System.Runtime.CompilerServices.FixedBufferAttribute"))
                            fieldType = fieldType with { Limitation = "Fixed buffers require an element selector" };
                        string limitation = literal ? "Constant: no writable runtime field" : threadStatic ? "Thread-local field: choose a thread explicitly" : fieldType.Limitation;
                        fields.Add(new(assembly, module, name, fieldName, Friendly(fieldName), fieldType, isStatic, isReadOnly, literal, threadStatic, limitation)
                            { MetadataToken = MetadataTokens.GetToken(fieldHandle), ConstantValue = FieldConstantText(reader, field.GetDefaultValue()) });
                        fieldCount++;
                    }
                    var properties = definition.GetProperties().Select(h => reader.GetString(reader.GetPropertyDefinition(h).Name)).Distinct(StringComparer.Ordinal).Take(4096).ToArray();
                    var methods = definition.GetMethods();
                    if (methods.Count > 4096) { truncated = true; warnings.Add(name + ": the first 4,096 declared methods were catalogued."); }
                    var signatures = new List<ManagedCatalogMethod>();
                    foreach (var methodHandle in methods.Take(4096))
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var method = reader.GetMethodDefinition(methodHandle);
                        try
                        {
                            var signature = method.DecodeSignature(provider, (object?)null);
                            bool stateMachine = new[] { "AsyncStateMachineAttribute", "AsyncIteratorStateMachineAttribute", "IteratorStateMachineAttribute" }
                                .Any(attribute => HasAttribute(reader, method.GetCustomAttributes(), provider, "System.Runtime.CompilerServices." + attribute));
                            string methodLimitation = stateMachine || signature.ReturnType.Name is "UnityEngine.Coroutine" or "System.Collections.IEnumerator" ||
                                signature.ReturnType.Name.StartsWith("System.Threading.Tasks.Task", StringComparison.Ordinal) ||
                                signature.ReturnType.Name.StartsWith("System.Threading.Tasks.ValueTask", StringComparison.Ordinal)
                                ? "Asynchronous and coroutine methods are not supported" : signature.Header.CallingConvention == SignatureCallingConvention.VarArgs ? "Variable argument methods are unsupported" : "";
                            var parameterNames = new string[signature.ParameterTypes.Length];
                            ManagedParameterMetadata?[]? parameterMetadata = null;
                            foreach (var parameterHandle in method.GetParameters())
                            {
                                var parameter = reader.GetParameter(parameterHandle);
                                int i = parameter.SequenceNumber - 1; // Sequence zero describes the return value.
                                if (i < 0 || i >= parameterNames.Length) continue;
                                parameterNames[i] = reader.GetString(parameter.Name);
                                if (options.IncludeParameterDetails && parameterNames.Length <= ManagedCatalogMethod.MaximumDetailedParameters &&
                                    ReadParameterMetadata(reader, provider, parameter, signature.ParameterTypes[i].Name) is { } detail)
                                {
                                    parameterMetadata ??= new ManagedParameterMetadata?[parameterNames.Length];
                                    parameterMetadata[i] = detail;
                                }
                            }
                            signatures.Add(new(reader.GetString(method.Name), signature.ReturnType.Name, signature.ParameterTypes.Select(type => type.Name).ToArray(),
                                (method.Attributes & MethodAttributes.Static) != 0, method.GetGenericParameters().Count != 0,
                                MetadataTokens.GetToken(methodHandle), methodLimitation)
                            {
                                ParameterNames = parameterNames,
                                ParameterMetadata = parameterMetadata,
                                AttributeTypes = options.IncludeMethodAttributes
                                    ? method.GetCustomAttributes().Select(handle => AttributeName(reader, handle, provider)).ToArray() : null
                            });
                        }
                        catch (BadImageFormatException) { warnings.Add(name + ": a method signature could not be read."); }
                    }
                    types.Add(new(assembly, module, name, baseType, valueType, isEnum, generic, fields, properties,
                        signatures.Select(method => method.Name).Distinct(StringComparer.Ordinal).ToArray())
                        { MethodSignatures = signatures, IsAbstract = (definition.Attributes & (TypeAttributes.Abstract | TypeAttributes.Interface)) != 0 });
                }
                assemblies.Add(new(assembly, module, path, types.Count - before));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException or ArgumentException)
            { warnings.Add(Path.GetFileName(path) + ": metadata could not be read: " + ex.Message); }
        }
        if (nativeCount > 0) warnings.Add($"Skipped {nativeCount} native executable/DLL file(s); managed field metadata is unavailable in those files.");
        if (truncated && (types.Count >= options.MaximumTypes || fieldCount >= options.MaximumFields)) warnings.Add("The metadata type/field limit was reached. The searchable type catalog is partial.");
        if (frameworkCount > 0) warnings.Add($"Skipped {frameworkCount} framework/runtime assemblies; this catalog focuses on game and game-library metadata.");
        if (File.Exists(Path.Combine(directory, "GameAssembly.dll")))
            warnings.Add("GameAssembly.dll was found. Unity IL2CPP/native game code is not supported by the managed field resolver; any managed catalog entries are metadata only.");
        if (assemblies.Count == 0) warnings.Add("No supported managed game assemblies were found beside this executable or in its Unity Managed folders. Native/IL2CPP games need a different resolver.");
        var collections = new List<ManagedCollectionCandidate>();
        var objects = new List<ManagedObjectCollection>();
        IReadOnlyList<ManagedFieldCandidate> candidates = options.PlanFieldPaths ? Plan(types, options, cancellation, warnings, collections, objects, ref truncated) : [];
        var enumNames = types.Where(type => type.IsEnum).Select(type => type.Name).ToHashSet(StringComparer.Ordinal);
        return new(assemblies, types.Select(type => new ManagedCatalogType(type.Assembly, type.Module, type.Name, type.Base.Name,
            type.IsValueType, type.IsEnum, type.IsGeneric, type.Fields.Select(field => field.Public(enumNames)).ToArray(), type.Properties, type.Methods)
            { MethodSignatures = type.MethodSignatures, IsAbstract = type.IsAbstract }).ToArray(),
            candidates, warnings.Distinct(StringComparer.Ordinal).Take(256).ToArray(), truncated) { Collections = collections, ObjectCollections = objects };
    }

    private static (IReadOnlyList<string> Files, bool Truncated) CandidateFiles(string directory, string selected, string stem, List<string> warnings, CancellationToken cancellation)
    {
        bool truncated = false;
        var directories = new List<string> { directory };
        string unityManaged = Path.Combine(directory, stem + "_Data", "Managed");
        if (Directory.Exists(unityManaged)) directories.Add(unityManaged);
        try
        {
            var folders = Directory.EnumerateDirectories(directory, "*_Data", SearchOption.TopDirectoryOnly).Take(33).ToArray();
            if (folders.Length > 32) { truncated = true; warnings.Add("The Unity data-folder inventory limit was reached; some Managed folders were omitted."); }
            foreach (string data in folders.Take(32))
            {
                cancellation.ThrowIfCancellationRequested();
                string managed = Path.Combine(data, "Managed"); if (Directory.Exists(managed)) directories.Add(managed);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { warnings.Add("Some game folders could not be enumerated: " + ex.Message); }
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { selected };
        foreach (string folder in directories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var entries = Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly).Take(8193).ToArray();
                if (entries.Length > 8192) { truncated = true; warnings.Add("The file-inventory limit was reached in " + folder + "; some assemblies may be omitted."); }
                var loaded = folder.Equals(directory, StringComparison.OrdinalIgnoreCase) ? null : UnityScriptingAssemblies(folder);
                var unloaded = new List<string>();
                foreach (string file in entries.Take(8192))
                {
                    cancellation.ThrowIfCancellationRequested();
                    // Runtime setup adds this one app-owned bootstrap beside the game.
                    // It is a helper input through the provider snapshot, never game metadata.
                    // The private provider directory is outside this non-recursive inventory.
                    if (!file.Equals(selected, StringComparison.OrdinalIgnoreCase) &&
                        file.Equals(Path.Combine(directory, HelperRuntimeLaunch.ClrFrameworkBootstrap), StringComparison.OrdinalIgnoreCase)) continue;
                    if (!Path.GetExtension(file).Equals(".dll", StringComparison.OrdinalIgnoreCase) && !Path.GetExtension(file).Equals(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                    if (loaded is not null && !loaded.Contains(Path.GetFileName(file)) && !FrameworkAssembly(Path.GetFileNameWithoutExtension(file))) { unloaded.Add(Path.GetFileName(file)); continue; }
                    files.Add(file);
                }
                if (unloaded.Count > 0)
                    warnings.Add($"Skipped {unloaded.Count} file(s) in {Path.GetFileName(Path.GetDirectoryName(folder))}/Managed that are not among the game assemblies listed in ScriptingAssemblies.json: " +
                        string.Join(", ", unloaded.Order(StringComparer.OrdinalIgnoreCase).Take(8)) + (unloaded.Count > 8 ? ", …" : "") + ".");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { warnings.Add("Could not enumerate " + folder + ": " + ex.Message); }
        }
        // When discovery limits are reached, the game's own code is kept ahead of engine libraries.
        return (files.OrderBy(path => path.Equals(selected, StringComparison.OrdinalIgnoreCase) ? 0 : Path.GetFileNameWithoutExtension(path).Equals(stem, StringComparison.OrdinalIgnoreCase) ? 1 : Path.GetFileName(path).StartsWith("Assembly-CSharp", StringComparison.OrdinalIgnoreCase) ? 2 : EngineAssembly(Path.GetFileNameWithoutExtension(path)) ? 4 : 3)
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray(), truncated);
    }

    /// <summary>Unity 2020.2+ players load exactly the managed assemblies named in ScriptingAssemblies.json beside their Managed folder.</summary>
    private static HashSet<string>? UnityScriptingAssemblies(string managed)
    {
        string path = Path.Combine(Path.GetDirectoryName(managed)!, "ScriptingAssemblies.json");
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 4 * 1024 * 1024) return null;
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("names", out var names) || names.ValueKind != JsonValueKind.Array) return null;
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in names.EnumerateArray())
                if (name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 } value && Path.GetFileName(value) == value) listed.Add(value);
            return listed.Count == 0 ? null : listed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static IReadOnlyList<ManagedFieldCandidate> Plan(List<TypeInfo> types, ManagedDiscoveryOptions options, CancellationToken cancellation, List<string> warnings,
        List<ManagedCollectionCandidate> collections, List<ManagedObjectCollection> objects, ref bool truncated)
    {
        var groups = types.GroupBy(type => Key(type.Assembly, type.Name), StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var ambiguousModules = types.GroupBy(type => type.Module, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Select(type => type.Assembly).Distinct(StringComparer.Ordinal).Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var duplicateTypes = groups.Where(pair => pair.Value.Length != 1).Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        if (duplicateTypes.Count > 0) warnings.Add($"{duplicateTypes.Count} duplicate assembly/type identities were found. Their paths are omitted because module selection would be ambiguous.");
        var candidates = new List<ManagedFieldCandidate>();
        var candidateIds = new HashSet<Guid>();
        var objectPaths = new Dictionary<ManagedFieldStep, (ManagedFieldRecipe Recipe, TypeInfo Type)>(ReferenceEqualityComparer.Instance);
        var keyCache = new Dictionary<(string Module, string Name), IReadOnlyList<ManagedCollectionKey>>();
        var rootQueues = new Queue<Queue<PathNode>>();
        var focusedQueue = new PriorityQueue<PathNode, long>();
        long insertionOrder = 0;
        Queue<PathNode>? activeQueue = null;
        int pendingCount = 0;
        var derived = new Dictionary<string, List<TypeInfo>>(StringComparer.Ordinal);
        foreach (var type in types.Where(type => !type.IsGeneric && !type.IsValueType))
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var parent = Find(type.Base); parent is not null && seen.Add(Key(parent.Assembly, parent.Name)); parent = Find(parent.Base))
            {
                string key = Key(parent.Assembly, parent.Name);
                if (!derived.TryGetValue(key, out var children)) derived[key] = children = [];
                children.Add(type);
            }
        }
        HashSet<string>? focusedTypes = null;
        Dictionary<string, int>? focusDistance = null;
        if (!string.IsNullOrEmpty(options.TargetTypeFilter))
        {
            focusedTypes = types.Where(type => type.Name.Equals(options.TargetTypeFilter, StringComparison.Ordinal) &&
                (string.IsNullOrEmpty(options.TargetModuleFilter) || type.Module.Equals(options.TargetModuleFilter, StringComparison.OrdinalIgnoreCase)))
                .Select(type => Key(type.Assembly, type.Name)).ToHashSet(StringComparer.Ordinal);
            var reverse = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
            foreach (var type in types.Where(type => !type.IsGeneric))
            {
                cancellation.ThrowIfCancellationRequested();
                string source = Key(type.Assembly, type.Name);
                if (Find(type.Base) is { } parent) Edge(source, Key(parent.Assembly, parent.Name), 0);
                foreach (var field in type.Fields.Where(field => !field.IsStatic && !field.Literal && !field.ThreadStatic && (field.Type.Limitation.Length == 0 || field.Type.Element is not null)))
                    if (Find(field.Type.Element ?? field.Type) is { IsGeneric: false } target) Edge(source, Key(target.Assembly, target.Name), 1);
            }
            foreach (var pair in derived)
                foreach (var variant in pair.Value.OrderBy(type => type.Name, StringComparer.Ordinal).Take(16)) Edge(pair.Key, Key(variant.Assembly, variant.Name), 0);
            focusDistance = focusedTypes.ToDictionary(identity => identity, _ => 0, StringComparer.Ordinal);
            var frontier = new PriorityQueue<string, int>();
            foreach (string identity in focusedTypes) frontier.Enqueue(identity, 0);
            while (frontier.TryDequeue(out string? identity, out int distance))
            {
                cancellation.ThrowIfCancellationRequested();
                if (focusDistance[identity] != distance) continue;
                if (reverse.TryGetValue(identity, out var parents))
                    foreach (var parent in parents)
                    {
                        int proposed = distance + parent.Value;
                        if (!focusDistance.TryGetValue(parent.Key, out int existing) || existing > proposed)
                        { focusDistance[parent.Key] = proposed; frontier.Enqueue(parent.Key, proposed); }
                    }
            }
            void Edge(string source, string target, int cost)
            {
                if (!reverse.TryGetValue(target, out var parents)) reverse[target] = parents = new(StringComparer.Ordinal);
                if (!parents.TryGetValue(source, out int existing) || existing > cost) parents[source] = cost;
            }
        }
        bool capped = false, depthLimited = false, variantsLimited = false, traversalLimited = false;
        int invalidRecipes = 0;
        int traversed = 0;
        var moduleOrder = types.Select(type => type.Module).Distinct(StringComparer.OrdinalIgnoreCase).Select((module, index) => (module, index))
            .ToDictionary(item => item.module, item => item.index, StringComparer.OrdinalIgnoreCase);
        foreach (var type in types.OrderBy(type => moduleOrder[type.Module]).ThenBy(type => type.Name, StringComparer.Ordinal))
        {
            cancellation.ThrowIfCancellationRequested();
            if (type.IsGeneric || type.IsEnum || duplicateTypes.Contains(Key(type.Assembly, type.Name)) || ambiguousModules.Contains(type.Module)) continue;
            if (!string.IsNullOrEmpty(options.RootTypeFilter) && !type.Name.Equals(options.RootTypeFilter, StringComparison.Ordinal)) continue;
            if (!string.IsNullOrEmpty(options.RootModuleFilter) && !type.Module.Equals(options.RootModuleFilter, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var root in type.Fields.Where(field => field.IsStatic && !field.Literal && !field.ThreadStatic))
            {
                if (!AcceptPath(root)) continue;
                if (pendingCount >= Math.Max(10_000, options.MaximumCandidates * 20)) { traversalLimited = true; break; }
                var node = new PathNode(root, root, [], new HashSet<string>(StringComparer.Ordinal), [], 0, false);
                if (focusedTypes is not null) focusedQueue.Enqueue(node, Rank(node));
                else { var queue = new Queue<PathNode>(); queue.Enqueue(node); rootQueues.Enqueue(queue); }
                pendingCount++;
            }
        }
        while (TryNext(out var node))
        {
            cancellation.ThrowIfCancellationRequested();
            if (candidates.Count + collections.Count >= options.MaximumCandidates) { capped = true; break; }
            if (++traversed > Math.Max(10_000, options.MaximumCandidates * 20)) { traversalLimited = true; break; }
            pendingCount--;
            Walk(node.Root, node.Current, node.Path, node.Ancestry, node.Requirements, node.Depth, node.ReadonlyStruct);
            if (focusedTypes is null && activeQueue!.Count != 0) rootQueues.Enqueue(activeQueue);
        }
        // Scalar templates retain priority. Keep an object path only when no emitted value already browses its items.
        foreach (var (recipe, element) in objectPaths.Values)
        {
            cancellation.ThrowIfCancellationRequested();
            if (candidates.Count + collections.Count + objects.Count >= options.MaximumCandidates) { capped = true; break; }
            try { ManagedFieldValidation.Validate(recipe, allowUnboundCollection: true); }
            catch (ArgumentException) { invalidRecipes++; continue; }
            var id = ManagedObjectCollection.PathId(recipe);
            if (candidateIds.Add(id)) objects.Add(new(id, recipe, Keys(recipe.FieldPath[^1], element)));
        }
        if (capped) { truncated = true; warnings.Add($"The {options.MaximumCandidates} reachable-field limit was reached. Search the complete type catalog for additional fields; automatic paths are partial."); }
        if (depthLimited) warnings.Add($"Some reference paths exceeded the depth-{options.MaximumDepth} limit or contained cycles; they are shown in the type catalog without an automatic path.");
        if (variantsLimited) { truncated = true; warnings.Add("Some polymorphic references have more than 16 derived-type variants. Automatic paths include only the first 16; all discovered types remain searchable."); }
        if (traversalLimited) { truncated = true; warnings.Add("The reference-graph traversal limit was reached. The metadata catalog remains available; automatic paths are partial."); }
        if (invalidRecipes > 0) warnings.Add($"{invalidRecipes} field paths contained unsupported metadata names and were omitted from automatic actions.");
        if (!string.IsNullOrEmpty(options.RootTypeFilter)) warnings.Add("Automatic paths are scoped to static roots on " + options.RootTypeFilter + ". The full type catalog is still available.");
        if (!string.IsNullOrEmpty(options.TargetTypeFilter)) warnings.Add("Automatic paths target fields declared on " + options.TargetTypeFilter + ". Other fields remain in the searchable type catalog.");
        var nameGroups = candidates.GroupBy(candidate => candidate.Name, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return candidates.Select(candidate => nameGroups.Contains(candidate.Name) ? candidate with { Name = CandidateName(candidate.Name, candidate.Id.ToString("N")[..8]) } : candidate)
            .OrderBy(candidate => candidate.DisplayPath, StringComparer.OrdinalIgnoreCase).ToArray();

        TypeInfo? Find(TypeIdentity identity) => groups.TryGetValue(Key(identity.Assembly, identity.Name), out var found) && found.Length == 1 ? found[0] : null;
        IReadOnlyList<ManagedCollectionKey> Keys(ManagedFieldStep selector, TypeInfo? elementType = null)
        {
            if (selector.ElementModule is not { } module || selector.ElementType is not { } name) return [];
            var identity = (module, name);
            if (keyCache.TryGetValue(identity, out var cached)) return cached;
            elementType ??= types.SingleOrDefault(type => type.Name == name && type.Module == module);
            if (elementType is null || elementType.IsEnum) return keyCache[identity] = [];
            var keys = new List<ManagedCollectionKey>();
            foreach (var field in InstanceFields(elementType, new HashSet<string>(StringComparer.Ordinal)))
            {
                var scalar = Scalar(field.Type, Find(field.Type));
                bool isString = field.Type.IsPrimitive && field.Type.Name == "System.String";
                if (!isString && (scalar is null || scalar.Value.Boolean || scalar.Value.Kind is ValueKind.Float32 or ValueKind.Float64)) continue;
                keys.Add(new() { Field = new() { DeclaringModule = field.Module, DeclaringType = field.DeclaringType, Name = field.Name, FieldType = field.Type.Name },
                    ValueKind = scalar?.Kind ?? ValueKind.Int32, EnumTypeName = scalar?.EnumName ?? "", IsString = isString });
            }
            return keyCache[identity] = keys.OrderBy(key => key.Field.Name.Contains("id", StringComparison.OrdinalIgnoreCase) || key.Field.Name.Contains("key", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(key => key.Field.Name, StringComparer.Ordinal).Take(64).ToArray();
        }
        void Walk(FieldInfo root, FieldInfo current, List<ManagedFieldStep> path, HashSet<string> ancestry, List<string> requirements, int depth, bool readonlyStruct)
        {
            cancellation.ThrowIfCancellationRequested();
            if (candidates.Count + collections.Count >= options.MaximumCandidates) { capped = true; return; }
            if (current.Literal || current.ThreadStatic) return;
            if (current.Type.Element is { } element)
            {
                if (path.Any(step => step.Kind != ManagedFieldStepKind.Field)) return;
                if (depth >= options.MaximumDepth) { depthLimited = true; return; }
                var elementType = Find(element);
                if (elementType is { IsGeneric: true } || element.Element is not null) return;
                var step = new ManagedFieldStep { Kind = current.Type.CollectionKind, ElementType = element.Name, ElementModule = elementType?.Module };
                Enqueue(root, current with { Type = element, IsReadOnly = false }, [.. path, step], ancestry, requirements, depth + 1, false);
                return;
            }
            if (current.Type.Limitation.Length != 0) return;
            var target = Find(current.Type);
            var scalar = Scalar(current.Type, target);
            if (scalar is { } value)
            {
                if (focusedTypes is not null && !focusedTypes.Contains(Key(current.Assembly, current.DeclaringType)) && !focusedTypes.Contains(Key(current.Type.Assembly, current.Type.Name))) return;
                var recipe = new ManagedFieldRecipe
                {
                    Module = root.Module, TypeName = root.DeclaringType, StaticField = root.Name, StaticFieldType = root.Type.Name,
                    FieldPath = [.. path], ValueKind = value.Kind, IsBoolean = value.Boolean,
                    EnumTypeName = value.EnumName, IsReadOnly = current.IsReadOnly || readonlyStruct
                };
                bool collection = path.Any(step => step.Kind != ManagedFieldStepKind.Field);
                try { ManagedFieldValidation.Validate(recipe, allowUnboundCollection: collection); }
                catch (ArgumentException) { invalidRecipes++; return; }
                string display = root.DeclaringType + "." + root.DisplayName + string.Concat(path.Select(step => step.Kind == ManagedFieldStepKind.Field ? "." + Friendly(step.Name) : "[choose item]"));
                byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(recipe, JsonDefaults.Options)));
                var id = new Guid(hash.AsSpan(0, 16));
                var selection = collection ? path.Single(step => step.Kind != ManagedFieldStepKind.Field) : null;
                if (selection is not null) objectPaths.Remove(selection);
                if (!candidateIds.Add(id)) return;
                string name = CandidateName(ShortName(root.DeclaringType) + "_" + root.DisplayName + (path.Count == 0 ? "" : "_" + string.Join("_", path.Select(step => Friendly(step.Name)))), id.ToString("N")[..8], shortenOnly: true);
                string note = recipe.IsReadOnly ? "Read only: the field or a containing value type is readonly." : "Discovered from compiled field names. Verify its meaning and current value before writing.";
                if (value.EnumName.Length != 0) note += " Enum: " + value.EnumName + ".";
                if (requirements.Count != 0) note += " Requires live object type: " + string.Join(", ", requirements.Distinct(StringComparer.Ordinal)) + ".";
                var candidate = new ManagedFieldCandidate(id, name, display, value.Kind, value.Boolean, value.EnumName.Length != 0, !recipe.IsReadOnly, recipe, note);
                if (selection is not null) collections.Add(new(candidate, Keys(selection)));
                else candidates.Add(candidate);
                return;
            }
            if (target is null || target.IsGeneric || target.IsEnum || ambiguousModules.Contains(target.Module)) return;
            string identity = Key(target.Assembly, target.Name);
            if (focusDistance is not null && !focusDistance.ContainsKey(identity)) return;
            if (path.LastOrDefault() is { Kind: not ManagedFieldStepKind.Field } selector && (focusedTypes is null || focusedTypes.Contains(identity)))
            {
                if (objectPaths.Count < options.MaximumCandidates)
                    objectPaths[selector] = (new() { Module = root.Module, TypeName = root.DeclaringType, StaticField = root.Name,
                        StaticFieldType = root.Type.Name, FieldPath = [.. path], IsReadOnly = true, InspectObjectsOnly = true }, target);
                else traversalLimited = true;
            }
            if (depth >= options.MaximumDepth || !ancestry.Add(identity)) { depthLimited = true; return; }
            foreach (var field in InstanceFields(target, new HashSet<string>(StringComparer.Ordinal)))
            {
                if (capped) break;
                var next = new ManagedFieldStep { DeclaringModule = field.Module, DeclaringType = field.DeclaringType, Name = field.Name, FieldType = field.Type.Name };
                Enqueue(root, field, [.. path, next], ancestry, requirements, depth + 1, target.IsValueType && (readonlyStruct || current.IsReadOnly));
            }
            if (!target.IsValueType && derived.TryGetValue(identity, out var variants))
            {
                if (variants.Count > 16) variantsLimited = true;
                foreach (var variant in variants.OrderBy(type => type.Name, StringComparer.Ordinal).Take(16))
                {
                    if (capped) break;
                    if (duplicateTypes.Contains(Key(variant.Assembly, variant.Name)) || ambiguousModules.Contains(variant.Module)) continue;
                    foreach (var field in variant.Fields.Where(field => !field.IsStatic && !field.Literal && !field.ThreadStatic))
                    {
                        if (capped) break;
                        var next = new ManagedFieldStep { DeclaringModule = field.Module, DeclaringType = field.DeclaringType, Name = field.Name, FieldType = field.Type.Name };
                        Enqueue(root, field, [.. path, next], ancestry, [.. requirements, variant.Name], depth + 1, false);
                    }
                }
            }
            ancestry.Remove(identity);
        }
        void Enqueue(FieldInfo root, FieldInfo current, List<ManagedFieldStep> path, HashSet<string> ancestry, List<string> requirements, int depth, bool readonlyStruct)
        {
            if (!AcceptPath(current)) return;
            if (pendingCount >= Math.Max(10_000, options.MaximumCandidates * 20)) { traversalLimited = true; return; }
            var node = new PathNode(root, current, path, new HashSet<string>(ancestry, StringComparer.Ordinal), [.. requirements], depth, readonlyStruct);
            if (focusedTypes is not null) focusedQueue.Enqueue(node, Rank(node)); else activeQueue!.Enqueue(node);
            pendingCount++;
        }
        bool AcceptPath(FieldInfo field) => focusedTypes is null || focusedTypes.Contains(Key(field.Assembly, field.DeclaringType)) ||
            focusDistance!.ContainsKey(Key((field.Type.Element ?? field.Type).Assembly, (field.Type.Element ?? field.Type).Name));
        long Rank(PathNode node) => (node.Depth + (focusDistance!.TryGetValue(Key((node.Current.Type.Element ?? node.Current.Type).Assembly, (node.Current.Type.Element ?? node.Current.Type).Name), out int distance) ? distance : 0)) * 1_000_000L + insertionOrder++;
        bool TryNext(out PathNode node)
        {
            if (focusedTypes is not null) return focusedQueue.TryDequeue(out node!, out _);
            if (!rootQueues.TryDequeue(out activeQueue)) { node = null!; return false; }
            node = activeQueue.Dequeue(); return true;
        }
        IEnumerable<FieldInfo> InstanceFields(TypeInfo type, HashSet<string> seen)
        {
            if (!seen.Add(Key(type.Assembly, type.Name))) yield break;
            foreach (var field in type.Fields.Where(field => !field.IsStatic && !field.Literal && !field.ThreadStatic)) yield return field;
            if (Find(type.Base) is { IsGeneric: false } parent)
                foreach (var field in InstanceFields(parent, seen)) yield return field;
        }
    }

    private static (ValueKind Kind, bool Boolean, string EnumName)? Scalar(TypeIdentity identity, TypeInfo? type)
    {
        if (type?.IsEnum == true)
        {
            var underlying = type.Fields.SingleOrDefault(field => !field.IsStatic && field.Name == "value__");
            var scalar = underlying is null ? null : Scalar(underlying.Type, null);
            return scalar is { Boolean: false } value && value.Kind is not (ValueKind.Float32 or ValueKind.Float64) ? (value.Kind, false, type.Name) : null;
        }
        if (!identity.IsPrimitive) return null;
        return identity.Name switch
        {
            "System.Boolean" => (ValueKind.UInt8, true, ""), "System.SByte" => (ValueKind.Int8, false, ""), "System.Byte" => (ValueKind.UInt8, false, ""),
            "System.Int16" => (ValueKind.Int16, false, ""), "System.UInt16" => (ValueKind.UInt16, false, ""),
            "System.Int32" => (ValueKind.Int32, false, ""), "System.UInt32" => (ValueKind.UInt32, false, ""),
            "System.Int64" => (ValueKind.Int64, false, ""), "System.UInt64" => (ValueKind.UInt64, false, ""),
            "System.Single" => (ValueKind.Float32, false, ""), "System.Double" => (ValueKind.Float64, false, ""), _ => null
        };
    }

    private static bool HasAttribute(MetadataReader reader, CustomAttributeHandleCollection attributes, TypeProvider provider, string name)
    {
        foreach (var handle in attributes)
            if (AttributeName(reader, handle, provider) == name) return true;
        return false;
    }
    private static string AttributeName(MetadataReader reader, CustomAttributeHandle handle, TypeProvider provider)
    {
        var attribute = reader.GetCustomAttribute(handle);
        EntityHandle owner = attribute.Constructor.Kind switch
        {
            HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent,
            HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType(), _ => default
        };
        return provider.Handle(owner).Name;
    }
    private static void ValidateOptions(ManagedDiscoveryOptions options)
    {
        if (options.MaximumAssemblies is < 1 or > 1024 || options.MaximumTypes is < 1 or > 200_000 || options.MaximumFields is < 1 or > 1_000_000 ||
            options.MaximumCandidates is < 1 or > 50_000 || options.MaximumDepth is < 1 or > 12 || options.MaximumAssemblyBytes < 1 || options.MaximumTotalBytes < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "Use bounded positive metadata discovery limits.");
        if (options.RootTypeFilter?.Length > 1024 || options.RootTypeFilter?.Any(char.IsControl) == true)
            throw new ArgumentException("Use an exact metadata type name of up to 1024 characters.", nameof(options));
        if (options.TargetTypeFilter?.Length > 1024 || options.TargetTypeFilter?.Any(char.IsControl) == true)
            throw new ArgumentException("Use an exact target type name of up to 1024 characters.", nameof(options));
        if (options.RootModuleFilter?.Length > 1024 || options.RootModuleFilter?.Any(char.IsControl) == true || options.RootModuleFilter?.IndexOfAny(['/', '\\', ':']) >= 0)
            throw new ArgumentException("Use a module basename when filtering the root assembly.", nameof(options));
        if (options.TargetModuleFilter?.Length > 1024 || options.TargetModuleFilter?.Any(char.IsControl) == true || options.TargetModuleFilter?.IndexOfAny(['/', '\\', ':']) >= 0)
            throw new ArgumentException("Use a module basename when filtering the target assembly.", nameof(options));
        if (options.IncludedModules is { } modules && (modules.Count is < 1 or > 1024 || modules.Any(module =>
            !ProjectFileStore.SafeRelativePath(module) || module.IndexOfAny(['/', '\\']) >= 0)))
            throw new ArgumentException("Use at most 1024 exact module basenames when filtering the assembly inventory.", nameof(options));
    }
    private static bool FrameworkAssembly(string name) => name is "mscorlib" or "netstandard" or "WindowsBase" or "PresentationCore" or "PresentationFramework" ||
        name == "System" || name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Microsoft.NET", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Microsoft.Win32", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Microsoft.CSharp", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Microsoft.VisualBasic", StringComparison.OrdinalIgnoreCase);
    internal static bool EngineAssembly(string name) => name.Equals("UnityEngine", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("UnityEngine.", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Unity.", StringComparison.OrdinalIgnoreCase);
    private static string Key(string assembly, string name) => assembly + "\0" + name;
    private static string ShortName(string name) => name[(Math.Max(name.LastIndexOf('.'), name.LastIndexOf('+')) + 1)..];
    private static string Friendly(string name) => name.StartsWith('<') && name.EndsWith(">k__BackingField", StringComparison.Ordinal) ? name[1..name.IndexOf('>')] : name;
    private static string CandidateName(string text, string suffix, bool shortenOnly = false)
    {
        var result = new StringBuilder();
        foreach (char character in text.Normalize(NormalizationForm.FormD))
        {
            if (char.IsAsciiLetterOrDigit(character) || character == '_') result.Append(character);
            else if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark && (result.Length == 0 || result[^1] != '_')) result.Append('_');
        }
        if (result.Length == 0 || !char.IsAsciiLetter(result[0]) && result[0] != '_') result.Insert(0, "Field_");
        string name = result.ToString();
        return shortenOnly && name.Length <= 60 ? name : name[..Math.Min(name.Length, 51)] + "_" + suffix;
    }

    private sealed record FieldInfo(string Assembly, string Module, string DeclaringType, string Name, string DisplayName,
        TypeIdentity Type, bool IsStatic, bool IsReadOnly, bool Literal, bool ThreadStatic, string Limitation)
    {
        public int MetadataToken { get; init; }
        public string? ConstantValue { get; init; }
        public ManagedCatalogField Public(HashSet<string> enumNames) => new(Name, DisplayName, Type.Name, IsStatic, IsReadOnly, Literal, ThreadStatic, Limitation)
            { MetadataToken = MetadataToken, ConstantValue = ConstantValue, FieldTypeAssembly = !Literal && enumNames.Contains(Type.Name) ? Type.Assembly : null };
    }
    private sealed record TypeInfo(string Assembly, string Module, string Name, TypeIdentity Base, bool IsValueType, bool IsEnum,
        bool IsGeneric, List<FieldInfo> Fields, string[] Properties, string[] Methods)
    {
        public IReadOnlyList<ManagedCatalogMethod> MethodSignatures { get; init; } = [];
        public bool IsAbstract { get; init; }
    }
    private static ManagedParameterMetadata? ReadParameterMetadata(MetadataReader reader, TypeProvider provider, Parameter parameter, string type)
    {
        var flags = parameter.Attributes;
        bool optional = flags.HasFlag(ParameterAttributes.Optional);
        string? modifier = type.EndsWith('&') ? (flags & (ParameterAttributes.In | ParameterAttributes.Out)) switch
        {
            ParameterAttributes.In => "in", ParameterAttributes.Out => "out", _ => "ref"
        } : null;
        string? value = ParameterDefaultText(reader, parameter.GetDefaultValue());
        foreach (var handle in parameter.GetCustomAttributes())
        {
            string attribute = AttributeName(reader, handle, provider);
            if (attribute is "System.ParamArrayAttribute" or "System.Runtime.CompilerServices.ParamCollectionAttribute") modifier = "params";
            if (attribute == "System.Runtime.CompilerServices.RequiresLocationAttribute" && type.EndsWith('&')) modifier = "ref readonly";
            if (value == null && attribute is "System.Runtime.CompilerServices.DecimalConstantAttribute" or "System.Runtime.CompilerServices.DateTimeConstantAttribute")
            {
                var blob = reader.GetBlobReader(reader.GetCustomAttribute(handle).Value);
                if (blob.RemainingBytes < 2 || blob.ReadUInt16() != 1) continue;
                if (attribute.EndsWith("DecimalConstantAttribute", StringComparison.Ordinal) && blob.RemainingBytes >= 14)
                {
                    byte scale = blob.ReadByte(), sign = blob.ReadByte();
                    int high = blob.ReadInt32(), middle = blob.ReadInt32(), low = blob.ReadInt32();
                    if (scale <= 28) value = new decimal(low, middle, high, sign != 0, scale).ToString(CultureInfo.InvariantCulture) + "m";
                }
                if (attribute.EndsWith("DateTimeConstantAttribute", StringComparison.Ordinal) && blob.RemainingBytes >= 8)
                {
                    long ticks = blob.ReadInt64();
                    if (ticks >= 0 && ticks <= DateTime.MaxValue.Ticks) value = $"new DateTime({ticks.ToString(CultureInfo.InvariantCulture)})";
                }
            }
        }
        return modifier == null && value == null && !optional ? null : new(modifier, value, optional);
    }

    private static string? ParameterDefaultText(MetadataReader reader, ConstantHandle handle)
    {
        if (handle.IsNil) return null;
        var constant = reader.GetConstant(handle);
        var blob = reader.GetBlobReader(constant.Value);
        if (blob.Length > 8192) return null;
        return constant.TypeCode switch
        {
            ConstantTypeCode.NullReference => "null",
            ConstantTypeCode.String => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(blob.ReadUTF16(blob.Length), true),
            ConstantTypeCode.Char => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(blob.ReadChar(), true),
            ConstantTypeCode.Boolean => blob.ReadBoolean() ? "true" : "false",
            _ => ConstantText(reader, handle)
        };
    }

    // Text and character constants are kept as C# literals; numeric and Boolean ones as invariant text.
    private static string? FieldConstantText(MetadataReader reader, ConstantHandle handle)
    {
        if (handle.IsNil) return null;
        var constant = reader.GetConstant(handle);
        if (constant.TypeCode is not (ConstantTypeCode.String or ConstantTypeCode.Char)) return ConstantText(reader, handle);
        var blob = reader.GetBlobReader(constant.Value);
        if (blob.Length > 8192) return null;
        return constant.TypeCode == ConstantTypeCode.String
            ? Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(blob.ReadUTF16(blob.Length), true)
            : Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(blob.ReadChar(), true);
    }

    private static string? ConstantText(MetadataReader reader, ConstantHandle handle)
    {
        if (handle.IsNil) return null;
        var constant = reader.GetConstant(handle);
        var blob = reader.GetBlobReader(constant.Value);
        object? value = constant.TypeCode switch
        {
            ConstantTypeCode.Boolean => blob.ReadBoolean(), ConstantTypeCode.Byte => blob.ReadByte(), ConstantTypeCode.SByte => blob.ReadSByte(),
            ConstantTypeCode.Int16 => blob.ReadInt16(), ConstantTypeCode.UInt16 => blob.ReadUInt16(), ConstantTypeCode.Int32 => blob.ReadInt32(),
            ConstantTypeCode.UInt32 => blob.ReadUInt32(), ConstantTypeCode.Int64 => blob.ReadInt64(), ConstantTypeCode.UInt64 => blob.ReadUInt64(),
            ConstantTypeCode.Single => blob.ReadSingle(), ConstantTypeCode.Double => blob.ReadDouble(), _ => null
        };
        return Convert.ToString(value, CultureInfo.InvariantCulture);
    }
    private sealed record PathNode(FieldInfo Root, FieldInfo Current, List<ManagedFieldStep> Path, HashSet<string> Ancestry,
        List<string> Requirements, int Depth, bool ReadonlyStruct);
    private sealed record TypeIdentity(string Assembly, string Name, string Limitation = "", bool IsPrimitive = false,
        TypeIdentity? Element = null, ManagedFieldStepKind CollectionKind = ManagedFieldStepKind.Field);

    private sealed class TypeProvider(MetadataReader reader, string assembly) : ISignatureTypeProvider<TypeIdentity, object?>
    {
        public TypeIdentity Definition(TypeDefinitionHandle handle)
        {
            var type = reader.GetTypeDefinition(handle);
            string name = reader.GetString(type.Name);
            if (!type.GetDeclaringType().IsNil) name = Definition(type.GetDeclaringType()).Name + "+" + name;
            else if (!type.Namespace.IsNil && reader.GetString(type.Namespace) is { Length: > 0 } ns) name = ns + "." + name;
            return new(assembly, name);
        }
        private TypeIdentity Reference(TypeReferenceHandle handle)
        {
            var type = reader.GetTypeReference(handle);
            string name = reader.GetString(type.Name), owner = assembly;
            if (type.ResolutionScope.Kind == HandleKind.TypeReference)
            {
                var parent = Reference((TypeReferenceHandle)type.ResolutionScope); owner = parent.Assembly; name = parent.Name + "+" + name;
            }
            else
            {
                string ns = reader.GetString(type.Namespace); if (ns.Length != 0) name = ns + "." + name;
                if (type.ResolutionScope.Kind == HandleKind.AssemblyReference) owner = reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name);
            }
            return new(owner, name);
        }
        public TypeIdentity Handle(EntityHandle handle) => handle.IsNil ? new("", "") : handle.Kind switch
        {
            HandleKind.TypeDefinition => Definition((TypeDefinitionHandle)handle), HandleKind.TypeReference => Reference((TypeReferenceHandle)handle),
            HandleKind.TypeSpecification => reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(this, (object?)null), _ => new("", "", "Unsupported type metadata")
        };
        public TypeIdentity GetArrayType(TypeIdentity elementType, ArrayShape shape) => new(elementType.Assembly, elementType.Name + "[" + new string(',', Math.Max(0, shape.Rank - 1)) + "]", "Arrays require an element selector");
        public TypeIdentity GetByReferenceType(TypeIdentity elementType) => new(elementType.Assembly, elementType.Name + "&", "By-reference fields are unsupported");
        public TypeIdentity GetFunctionPointerType(MethodSignature<TypeIdentity> signature) => new("", "delegate*", "Function pointers are unsupported");
        public TypeIdentity GetGenericInstantiation(TypeIdentity genericType, ImmutableArray<TypeIdentity> typeArguments) => new(genericType.Assembly,
            genericType.Name + "<" + string.Join(",", typeArguments.Select(type => type.Name)) + ">", "Generic fields and collections require an explicit resolver",
            Element: genericType.Name == "System.Collections.Generic.List`1" && typeArguments.Length == 1 ? typeArguments[0] : null,
            CollectionKind: ManagedFieldStepKind.ListElement);
        public TypeIdentity GetGenericMethodParameter(object? genericContext, int index) => new("", "!!" + index, "Open generic parameter");
        public TypeIdentity GetGenericTypeParameter(object? genericContext, int index) => new("", "!" + index, "Open generic parameter");
        public TypeIdentity GetModifiedType(TypeIdentity modifier, TypeIdentity unmodifiedType, bool isRequired) => unmodifiedType;
        public TypeIdentity GetPinnedType(TypeIdentity elementType) => elementType;
        public TypeIdentity GetPointerType(TypeIdentity elementType) => new(elementType.Assembly, elementType.Name + "*", "Native pointer fields require a pointer recipe");
        public TypeIdentity GetPrimitiveType(PrimitiveTypeCode typeCode) => new("System.Private.CoreLib", typeCode switch
        {
            PrimitiveTypeCode.Boolean => "System.Boolean", PrimitiveTypeCode.Byte => "System.Byte", PrimitiveTypeCode.SByte => "System.SByte", PrimitiveTypeCode.Int16 => "System.Int16",
            PrimitiveTypeCode.UInt16 => "System.UInt16", PrimitiveTypeCode.Int32 => "System.Int32", PrimitiveTypeCode.UInt32 => "System.UInt32", PrimitiveTypeCode.Int64 => "System.Int64",
            PrimitiveTypeCode.UInt64 => "System.UInt64", PrimitiveTypeCode.Single => "System.Single", PrimitiveTypeCode.Double => "System.Double", PrimitiveTypeCode.Char => "System.Char",
            PrimitiveTypeCode.String => "System.String", PrimitiveTypeCode.Object => "System.Object", PrimitiveTypeCode.IntPtr => "System.IntPtr", PrimitiveTypeCode.UIntPtr => "System.UIntPtr",
            PrimitiveTypeCode.Void => "System.Void", PrimitiveTypeCode.TypedReference => "System.TypedReference", _ => "<unknown primitive>"
        }, IsPrimitive: true);
        public TypeIdentity GetSZArrayType(TypeIdentity elementType) => new(elementType.Assembly, elementType.Name + "[]", "Arrays require an element selector",
            Element: elementType, CollectionKind: ManagedFieldStepKind.ArrayElement);
        public TypeIdentity GetTypeFromDefinition(MetadataReader unused, TypeDefinitionHandle handle, byte rawTypeKind) => Definition(handle);
        public TypeIdentity GetTypeFromReference(MetadataReader unused, TypeReferenceHandle handle, byte rawTypeKind) => Reference(handle);
        public TypeIdentity GetTypeFromSpecification(MetadataReader unused, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) => reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
    }
}
