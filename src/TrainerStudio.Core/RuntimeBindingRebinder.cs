using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TrainerStudio.Core;

/// <summary>A new, independently validated catalog plus the translation from an unchanged helper's IDs.</summary>
public sealed class RuntimeBindingRefresh
{
    public required RuntimeBindingCatalog Catalog { get; init; }
    public required IReadOnlyDictionary<string, string> MemberIds { get; init; }
    public required string SourceBindingId { get; init; }
    public required string InputIdentity { get; init; }
    public required string ExecutableSha256 { get; init; }
    public required string TargetFingerprint { get; init; }
    public bool CacheHit { get; init; }
    // IL2CPP metadata is supplied by the running engine. The worker must complete
    // read-only validation of the whole catalog before authorizing any operation.
    public bool RequiresRuntimeValidation { get; init; }

    public RuntimeMemberRequest RemapRequest(RuntimeMemberRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        HelperRuntimeValidation.Validate(request);
        if (!request.BindingId.Equals(SourceBindingId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The request does not belong to this helper's refresh manifest.");
        var copy = JsonSerializer.Deserialize<RuntimeMemberRequest>(JsonSerializer.Serialize(request, JsonDefaults.Options), JsonDefaults.Options)!;
        copy.BindingId = Catalog.BindingId;
        copy.MemberId = Map(copy.MemberId);
        copy.HookMemberId = Map(copy.HookMemberId);
        foreach (var step in copy.Target?.Path ?? [])
        {
            step.MemberId = Map(step.MemberId);
            step.IndexMemberId = Map(step.IndexMemberId);
            step.KeyMemberId = Map(step.KeyMemberId);
        }
        return copy;
    }

    private string Map(string id) => id.Length == 0 ? "" : MemberIds.TryGetValue(id, out var current) ? current :
        throw new InvalidOperationException("This helper request uses a member outside the trainer's verified dependency manifest.");
}

/// <summary>
/// Reuses content hashes during one batch while keeping the exact files open
/// without write/delete sharing. Dispose at the end of preflight or activation.
/// </summary>
public sealed class RuntimeBindingRefreshScope : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, RuntimeBindingRefreshInput> inputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> fingerprints = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(ProjectFile File, string BindingId, RuntimeBindingCatalog Catalog)> sources = [];
    private readonly Dictionary<RuntimeBindingCatalog, SourceSnapshot> sourceSnapshots = new(ReferenceEqualityComparer.Instance);
    private bool disposed;

    internal async Task EnterAsync(CancellationToken cancellation)
    {
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        if (disposed) { gate.Release(); throw new ObjectDisposedException(nameof(RuntimeBindingRefreshScope)); }
    }
    internal void Exit() => gate.Release();

    /// <summary>Parses a verified source catalog once for a batch and pins its source file until disposal.</summary>
    public async Task<RuntimeBindingCatalog> LoadBindingAsync(ScriptAssetContext? assets, string bindingId, CancellationToken cancellation = default)
    {
        if (!HelperRuntimeValidation.IsHash(bindingId)) throw new ArgumentException("Choose a valid runtime binding.");
        await EnterAsync(cancellation).ConfigureAwait(false);
        try
        {
            foreach (var known in sources)
                if (known.BindingId.Equals(bindingId, StringComparison.OrdinalIgnoreCase) &&
                    (assets?.Files.Any(file => SameAsset(file, known.File)) ?? false)) return known.Catalog;
            Exception? failure = null;
            foreach (var file in assets?.Files.Where(file => file.RelativePath.EndsWith(".runtime.json", StringComparison.OrdinalIgnoreCase)) ?? [])
            {
                bool selected = false;
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    using var preview = new FileStream(file.StoredPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    var prefix = new byte[16384]; int length = await preview.ReadAsync(prefix, cancellation).ConfigureAwait(false);
                    selected = PrefixBinding(prefix.AsSpan(0, length), length < prefix.Length).Equals(bindingId, StringComparison.OrdinalIgnoreCase);
                    if (!selected) continue;
                    ProjectFileStore.Validate([file]);
                    if (!Path.IsPathFullyQualified(file.StoredPath)) throw new InvalidDataException("A helper catalog needs an owned local path.");
                    var pinned = await OpenAsync(Path.GetFullPath(file.StoredPath), cancellation).ConfigureAwait(false);
                    if (pinned.Stream.Length != file.Size || !pinned.Hash.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The helper catalog changed after publication.");
                    pinned.Stream.Position = 0;
                    var catalog = await JsonSerializer.DeserializeAsync<RuntimeBindingCatalog>(pinned.Stream, JsonDefaults.Options, cancellation).ConfigureAwait(false)
                        ?? throw new InvalidDataException("A helper runtime catalog is empty.");
                    HelperRuntimeValidation.Validate(catalog);
                    if (!catalog.BindingId.Equals(bindingId, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The helper catalog identity changed.");
                    sources.Add((file with { ReferenceAliases = [.. file.ReferenceAliases] }, catalog.BindingId, catalog));
                    sourceSnapshots.Add(catalog, new(catalog.Protocol, catalog.BindingId, catalog.Runtime,
                        catalog.Modules.Select(CopyModule).ToArray(), catalog.Members.ToDictionary(member => member.Id, CopyMember, StringComparer.Ordinal)));
                    return catalog;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
                { if (selected) failure = error; }
            }
            throw new InvalidOperationException(failure is null ? "The script does not include this helper runtime's verified catalog." :
                "The selected helper runtime catalog changed or is unreadable: " + failure.Message);
        }
        finally { Exit(); }
    }

    // The public DTO is not trusted after it leaves LoadBindingAsync. This private
    // snapshot has no shared mutable descriptors, lists or modules with its caller.
    internal bool TryGetSource(RuntimeBindingCatalog source, IEnumerable<string> ids, out RuntimeBindingCatalog snapshot)
    {
        if (!sourceSnapshots.TryGetValue(source, out var known)) { snapshot = null!; return false; }
        snapshot = new() { Protocol = known.Protocol, BindingId = known.BindingId, Runtime = known.Runtime,
            Modules = known.Modules.Select(CopyModule).ToList(),
            Members = ids.Where(known.Members.ContainsKey).Select(id => CopyMember(known.Members[id])).ToList() };
        return true;
    }
    private sealed record SourceSnapshot(int Protocol, string BindingId, HelperRuntimeKind Runtime,
        RuntimeModuleIdentity[] Modules, Dictionary<string, RuntimeMemberDescriptor> Members);
    private static RuntimeModuleIdentity CopyModule(RuntimeModuleIdentity module) => new() { RelativePath = module.RelativePath, Sha256 = module.Sha256 };
    private static RuntimeMemberDescriptor CopyMember(RuntimeMemberDescriptor member) => new() { Id = member.Id, Module = member.Module,
        DeclaringType = member.DeclaringType, Name = member.Name, Kind = member.Kind, IsStatic = member.IsStatic, IsReadOnly = member.IsReadOnly,
        ValueType = member.ValueType, ParameterTypes = [.. member.ParameterTypes], MetadataToken = member.MetadataToken };
    private static bool SameAsset(ProjectFile left, ProjectFile right) => left.StoredPath.Equals(right.StoredPath, StringComparison.OrdinalIgnoreCase) &&
        left.RelativePath.Equals(right.RelativePath, StringComparison.OrdinalIgnoreCase) && left.Sha256.Equals(right.Sha256, StringComparison.OrdinalIgnoreCase) && left.Size == right.Size;
    private static string PrefixBinding(ReadOnlySpan<byte> bytes, bool final)
    {
        var reader = new Utf8JsonReader(bytes, final, default);
        while (reader.Read())
            if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1 && reader.ValueTextEquals("bindingId") && reader.Read()) return reader.GetString() ?? "";
        return "";
    }

    internal async Task<string> FingerprintAsync(string executable, CancellationToken cancellation)
    {
        string root = Path.GetDirectoryName(executable)!;
        var paths = new List<string> { executable };
        string companion = Path.ChangeExtension(executable, ".dll");
        if (File.Exists(companion)) paths.Add(AdapterAssetStore.AssetPath(root, Path.GetFileName(companion)));
        if (File.Exists(Path.Combine(root, "UnityPlayer.dll")) && File.Exists(Path.Combine(root, "GameAssembly.dll")))
        {
            paths.Add(AdapterAssetStore.AssetPath(root, "UnityPlayer.dll"));
            paths.Add(AdapterAssetStore.AssetPath(root, "GameAssembly.dll"));
        }
        paths = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string key = string.Join("\n", paths);
        if (fingerprints.TryGetValue(key, out var known)) return known;
        // Match BuildFingerprint exactly: hash the concatenated file bytes in its
        // legacy order, not a concatenation of their individual digest strings.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        foreach (string path in paths)
        {
            var input = await OpenAsync(path, cancellation).ConfigureAwait(false); input.Stream.Position = 0;
            int count;
            while ((count = await input.Stream.ReadAsync(buffer, cancellation).ConfigureAwait(false)) != 0) hash.AppendData(buffer, 0, count);
        }
        string result = Convert.ToHexString(hash.GetHashAndReset()); fingerprints.Add(key, result); return result;
    }
    internal async Task<RuntimeBindingRefreshInput> OpenAsync(string path, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (inputs.TryGetValue(path, out var existing)) return existing;
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            string hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation).ConfigureAwait(false));
            stream.Position = 0;
            var entry = new RuntimeBindingRefreshInput(stream, hash); inputs.Add(path, entry); return entry;
        }
        catch { await stream.DisposeAsync().ConfigureAwait(false); throw; }
    }
    public void Dispose()
    {
        gate.Wait();
        try
        {
            if (disposed) return;
            disposed = true;
            foreach (var input in inputs.Values) input.Stream.Dispose();
            inputs.Clear(); sources.Clear(); sourceSnapshots.Clear(); fingerprints.Clear();
        }
        finally { gate.Release(); }
    }
}

internal sealed record RuntimeBindingRefreshInput(FileStream Stream, string Hash);

/// <summary>
/// Refreshes only a published trainer's declared dependencies. This never changes
/// its helper DLL, accepts a guessed signature, or relaxes a game-specific provider.
/// </summary>
public static class RuntimeBindingRebinder
{
    public const int MaximumMembers = 4096;
    private const int MaximumCacheEntries = 64;
    private const int MaximumMetadataBytes = 128 * 1024 * 1024;
    private static readonly object CacheGate = new();
    // Serialized immutable snapshots prevent a caller from poisoning later runs.
    private static readonly Dictionary<string, byte[]> Cache = new(StringComparer.Ordinal);
    private static readonly Queue<string> CacheOrder = new();

    public static async Task<RuntimeBindingRefresh> RefreshAsync(RuntimeBindingCatalog source, string executablePath,
        IReadOnlyCollection<string> requiredMemberIds, CancellationToken cancellation = default, TimeSpan? budget = null,
        RuntimeBindingRefreshScope? scope = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(requiredMemberIds);
        // A short refresh is the performance target. Slow storage must not turn
        // that target into an automatic incompatibility decision.
        TimeSpan limit = budget ?? TimeSpan.FromSeconds(30);
        if (limit <= TimeSpan.Zero || limit > TimeSpan.FromSeconds(30)) throw new ArgumentOutOfRangeException(nameof(budget));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(limit);
        var check = deadline.Token;
        using var ownedScope = scope is null ? new RuntimeBindingRefreshScope() : null;
        scope ??= ownedScope!;
        bool entered = false;
        try
        {
            await scope.EnterAsync(check).ConfigureAwait(false); entered = true;
            check.ThrowIfCancellationRequested();
            if (requiredMemberIds.Count is < 1 or > MaximumMembers || requiredMemberIds.Any(id => !HelperRuntimeValidation.IsHash(id)))
                throw new ArgumentException($"A refresh needs 1–{MaximumMembers} exact helper member identities.", nameof(requiredMemberIds));
            var selected = requiredMemberIds.ToHashSet(StringComparer.Ordinal);
            if (selected.Count != requiredMemberIds.Count) throw new ArgumentException("Refresh member identities must be distinct.", nameof(requiredMemberIds));
            // Terraria's world/player safety checks read these fields from the same catalog as the
            // request, so a refreshed subset must carry them even when the script never names them.
            if (source.Runtime == HelperRuntimeKind.ClrFramework) selected.UnionWith(TerrariaContextIds(source));
            RuntimeMemberDescriptor[] members;
            if (scope.TryGetSource(source, selected, out var snapshot)) { source = snapshot; members = snapshot.Members.ToArray(); }
            else
            {
                HelperRuntimeValidation.Validate(source);
                members = source.Members.Where(member => selected.Contains(member.Id)).Select(Clone).ToArray();
            }
            if (members.Length != selected.Count) throw new InvalidOperationException("The trainer's dependency manifest references a missing helper member.");
            if (members.Any(member => member.Module == "TrainerStudio.Runtime"))
                throw new NotSupportedException("Dynamic helper operations and custom value layouts require review after a game update.");
            // Terraria's .NET Framework assemblies carry ordinary ECMA-335 metadata, so its members are
            // found again exactly like Unity Mono's. Barotrauma's provider remains build-specific.
            if (source.Runtime is not (HelperRuntimeKind.UnityMono or HelperRuntimeKind.UnityIl2Cpp or HelperRuntimeKind.ClrFramework))
                throw new NotSupportedException("This helper uses a game-specific runtime provider. Its new game build must be reviewed before use.");

            string executable = Path.GetFullPath(executablePath);
            string root = Path.GetDirectoryName(executable)!;
            // AssetPath also rejects traversal and filesystem links. Keep all input
            // handles open without write/delete sharing through hashing and parsing.
            executable = AdapterAssetStore.AssetPath(root, Path.GetFileName(executable));
            var executableInput = await scope.OpenAsync(executable, check).ConfigureAwait(false);
            string targetFingerprint = await scope.FingerprintAsync(executable, check).ConfigureAwait(false);
            var modules = new List<RuntimeModuleIdentity>();
            var moduleInputs = new Dictionary<string, RuntimeBindingRefreshInput>(StringComparer.OrdinalIgnoreCase);
            foreach (var module in source.Modules.OrderBy(module => module.RelativePath, StringComparer.Ordinal))
            {
                var input = await scope.OpenAsync(AdapterAssetStore.AssetPath(root, module.RelativePath), check).ConfigureAwait(false);
                modules.Add(new() { RelativePath = module.RelativePath, Sha256 = input.Hash });
                moduleInputs.Add(module.RelativePath, input);
            }
            string identity = Hash("RuntimeBindingRefresh.v2\n" + source.BindingId + "\n" + targetFingerprint + "\n" + executableInput.Hash + "\n" +
                string.Join("\n", modules.Select(module => module.RelativePath + "|" + module.Sha256)) + "\n" +
                string.Join("\n", selected.Order(StringComparer.Ordinal)));
            check.ThrowIfCancellationRequested();
            byte[]? cached;
            lock (CacheGate) Cache.TryGetValue(identity, out cached);
            if (cached is not null) return Restore(cached, cacheHit: true);

            var current = new RuntimeBindingCatalog { Runtime = source.Runtime, Modules = modules };
            var translation = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var group in members.GroupBy(member => member.Module, StringComparer.OrdinalIgnoreCase))
            {
                check.ThrowIfCancellationRequested();
                if (source.Runtime == HelperRuntimeKind.UnityIl2Cpp)
                {
                    // These are semantic descriptions, not accepted native addresses.
                    // No IL2CPP operation may use them before live ValidateBindings.
                    foreach (var member in group) { current.Members.Add(member); translation.Add(member.Id, member.Id); }
                    continue;
                }
                var paths = moduleInputs.Keys.Where(path => Path.GetFileName(path).Equals(group.Key, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (paths.Length != 1) throw new InvalidOperationException("A required member's module is missing or ambiguous: " + group.Key);
                var input = moduleInputs[paths[0]];
                input.Stream.Position = 0;
                using var pe = new PEReader(input.Stream, PEStreamOptions.LeaveOpen);
                if (!pe.HasMetadata || pe.PEHeaders.CorHeader is not { } header || header.MetadataDirectory.Size is <= 0 or > MaximumMetadataBytes)
                    throw new InvalidDataException("A required module has no supported managed metadata: " + group.Key);
                var metadata = pe.GetMetadataReader();
                if (metadata.TypeDefinitions.Count > 500_000) throw new InvalidDataException("A required module exceeds the metadata type limit.");
                var names = new SignatureNames(check);
                var requestedTypes = group.Select(member => member.DeclaringType).ToHashSet(StringComparer.Ordinal);
                var types = new Dictionary<string, TypeDefinitionHandle>(StringComparer.Ordinal);
                foreach (var handle in metadata.TypeDefinitions)
                {
                    check.ThrowIfCancellationRequested();
                    string name = names.Definition(metadata, handle);
                    if (requestedTypes.Contains(name) && !types.TryAdd(name, handle))
                        throw new InvalidOperationException("A required declaring type is ambiguous: " + name);
                }
                foreach (var member in group)
                {
                    check.ThrowIfCancellationRequested();
                    if (!types.TryGetValue(member.DeclaringType, out var owner)) throw Missing(member);
                    var refreshed = Resolve(metadata, names, owner, member, check);
                    refreshed.Id = HelperRuntimeValidation.MemberId(refreshed);
                    current.Members.Add(refreshed);
                    translation.Add(member.Id, refreshed.Id);
                }
            }
            current.Members = current.Members.OrderBy(member => member.Id, StringComparer.Ordinal).ToList();
            current.BindingId = HelperRuntimeValidation.BindingId(current);
            HelperRuntimeValidation.Validate(current);
            check.ThrowIfCancellationRequested();
            var result = new RuntimeBindingRefresh { Catalog = current, MemberIds = translation, SourceBindingId = source.BindingId,
                InputIdentity = identity, ExecutableSha256 = executableInput.Hash, TargetFingerprint = targetFingerprint, RequiresRuntimeValidation = source.Runtime == HelperRuntimeKind.UnityIl2Cpp };
            byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(result, JsonDefaults.Options);
            lock (CacheGate)
            {
                if (!Cache.ContainsKey(identity))
                {
                    while (Cache.Count >= MaximumCacheEntries) Cache.Remove(CacheOrder.Dequeue());
                    Cache.Add(identity, serialized); CacheOrder.Enqueue(identity);
                }
            }
            return result;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { throw new TimeoutException("Automatic helper refresh reached its time limit. No changed-build helper was accepted; try again or review this trainer in Maker."); }
        finally { if (entered) scope.Exit(); }
    }

    private static RuntimeBindingRefresh Restore(byte[] bytes, bool cacheHit)
    {
        var value = JsonSerializer.Deserialize<RuntimeBindingRefresh>(bytes, JsonDefaults.Options)!;
        HelperRuntimeValidation.Validate(value.Catalog);
        return new RuntimeBindingRefresh { Catalog = value.Catalog, MemberIds = value.MemberIds, SourceBindingId = value.SourceBindingId,
            InputIdentity = value.InputIdentity, ExecutableSha256 = value.ExecutableSha256, TargetFingerprint = value.TargetFingerprint,
            RequiresRuntimeValidation = value.RequiresRuntimeValidation, CacheHit = cacheHit };
    }

    private static RuntimeMemberDescriptor Resolve(MetadataReader reader, SignatureNames names, TypeDefinitionHandle owner,
        RuntimeMemberDescriptor original, CancellationToken cancellation)
    {
        var type = reader.GetTypeDefinition(owner);
        if (type.GetGenericParameters().Count != 0) throw Missing(original);
        var matches = new List<int>();
        if (original.Kind == RuntimeMemberKind.Field)
        {
            foreach (var handle in type.GetFields())
            {
                cancellation.ThrowIfCancellationRequested();
                var field = reader.GetFieldDefinition(handle);
                if (reader.GetString(field.Name) != original.Name) continue;
                if ((field.Attributes & FieldAttributes.Literal) != 0 || HasAttribute(reader, names, field.GetCustomAttributes(), "System.ThreadStaticAttribute")) continue;
                if (((field.Attributes & FieldAttributes.Static) != 0) != original.IsStatic ||
                    ((field.Attributes & FieldAttributes.InitOnly) != 0) != original.IsReadOnly || field.DecodeSignature(names, (object?)null) != original.ValueType) continue;
                matches.Add(MetadataTokens.GetToken(handle));
            }
        }
        else
        {
            foreach (var handle in type.GetMethods())
            {
                cancellation.ThrowIfCancellationRequested();
                var method = reader.GetMethodDefinition(handle);
                if (reader.GetString(method.Name) != original.Name || method.GetGenericParameters().Count != 0 ||
                    HasAttribute(reader, names, method.GetCustomAttributes(), "System.Runtime.CompilerServices.AsyncStateMachineAttribute") ||
                    HasAttribute(reader, names, method.GetCustomAttributes(), "System.Runtime.CompilerServices.IteratorStateMachineAttribute")) continue;
                MethodSignature<string> signature;
                try { signature = method.DecodeSignature(names, (object?)null); }
                catch (NotSupportedException)
                {
                    // An update can add an unrelated pointer/open-generic overload.
                    // It cannot match an existing representable descriptor, and must
                    // not hide a separate exact match that remains available.
                    continue;
                }
                bool constructor = original.Name == ".ctor" && original.IsStatic && original.ValueType == original.DeclaringType;
                bool isStatic = (method.Attributes & MethodAttributes.Static) != 0;
                if (constructor ? isStatic || signature.ReturnType != "System.Void" : isStatic != original.IsStatic || signature.ReturnType != original.ValueType) continue;
                if (signature.ParameterTypes.Length > HelperRuntimeValidation.MaximumArguments || signature.RequiredParameterCount != signature.ParameterTypes.Length ||
                    !signature.ParameterTypes.SequenceEqual(original.ParameterTypes, StringComparer.Ordinal)) continue;
                matches.Add(MetadataTokens.GetToken(handle));
            }
        }
        if (matches.Count != 1) throw Missing(original);
        var result = Clone(original); result.MetadataToken = matches[0]; return result;
    }

    private static bool HasAttribute(MetadataReader reader, SignatureNames names, CustomAttributeHandleCollection attributes, string expected)
    {
        foreach (var handle in attributes)
        {
            var attribute = reader.GetCustomAttribute(handle);
            EntityHandle type = attribute.Constructor.Kind switch
            {
                HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent,
                HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType(),
                _ => default
            };
            string name = type.Kind switch
            {
                HandleKind.TypeReference => names.GetTypeFromReference(reader, (TypeReferenceHandle)type, 0),
                HandleKind.TypeDefinition => names.Definition(reader, (TypeDefinitionHandle)type),
                _ => ""
            };
            if (name == expected) return true;
        }
        return false;
    }

    // Main.gameMenu/netMode/player/myPlayer and Player.active gate every Terraria write and hook.
    // Runs before catalog validation, so it tolerates a malformed member list (validated next).
    private static IEnumerable<string> TerrariaContextIds(RuntimeBindingCatalog catalog) =>
        (catalog.Members ?? []).Where(TerrariaContextMember).Select(member => member.Id).Where(HelperRuntimeValidation.IsHash).ToArray();
    private static bool TerrariaContextMember(RuntimeMemberDescriptor member) =>
        member is { Kind: RuntimeMemberKind.Field } && string.Equals(member.Module, TerrariaExecutable.FileName, StringComparison.OrdinalIgnoreCase) &&
        (member.DeclaringType, member.Name, member.ValueType, member.IsStatic) is
            ("Terraria.Main", "gameMenu", "System.Boolean", true) or ("Terraria.Main", "netMode", "System.Int32", true) or
            ("Terraria.Main", "player", "Terraria.Player[]", true) or ("Terraria.Main", "myPlayer", "System.Int32", true) or
            ("Terraria.Player", "active", "System.Boolean", false);

    private static InvalidOperationException Missing(RuntimeMemberDescriptor member) => new(
        $"Automatic refresh could not confirm one unchanged signature for {member.DeclaringType}.{member.Name}. This control needs review in Maker.");
    private static RuntimeMemberDescriptor Clone(RuntimeMemberDescriptor member) => new() { Id = member.Id, Module = member.Module,
        DeclaringType = member.DeclaringType, Name = member.Name, Kind = member.Kind, IsStatic = member.IsStatic, IsReadOnly = member.IsReadOnly,
        ValueType = member.ValueType, ParameterTypes = [.. member.ParameterTypes], MetadataToken = member.MetadataToken };
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private sealed class SignatureNames(CancellationToken cancellation) : ISignatureTypeProvider<string, object?>
    {
        private int nesting;
        private static string Bound(string name) => name.Length <= 4096 ? name : throw new InvalidDataException("A required type name exceeds its supported length.");
        public string Definition(MetadataReader reader, TypeDefinitionHandle handle)
        {
            var parts = new Stack<string>(); string ns = "";
            while (!handle.IsNil)
            {
                cancellation.ThrowIfCancellationRequested();
                if (parts.Count >= 64) throw new InvalidDataException("Managed type nesting exceeds the refresh limit.");
                var type = reader.GetTypeDefinition(handle); parts.Push(Bound(reader.GetString(type.Name)));
                ns = reader.GetString(type.Namespace); handle = type.GetDeclaringType();
            }
            return Bound((ns.Length == 0 ? "" : ns + ".") + string.Join("+", parts));
        }
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => Definition(reader, handle);
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var parts = new Stack<string>(); string ns;
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                if (parts.Count >= 64) throw new InvalidDataException("Referenced type nesting exceeds the refresh limit.");
                var type = reader.GetTypeReference(handle); parts.Push(Bound(reader.GetString(type.Name))); ns = reader.GetString(type.Namespace);
                if (type.ResolutionScope.Kind != HandleKind.TypeReference) break;
                handle = (TypeReferenceHandle)type.ResolutionScope;
            }
            return Bound((ns.Length == 0 ? "" : ns + ".") + string.Join("+", parts));
        }
        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
        {
            cancellation.ThrowIfCancellationRequested();
            if (++nesting > 32) throw new InvalidDataException("A signature exceeds the refresh nesting limit.");
            try { return reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext); }
            finally { nesting--; }
        }
        public string GetArrayType(string elementType, ArrayShape shape) => shape.Rank is >= 1 and <= 32 ? Bound(elementType + "[" + new string(',', shape.Rank - 1) + "]") : throw new InvalidDataException("Unsupported array rank.");
        public string GetByReferenceType(string elementType) => Bound(elementType + "&");
        public string GetFunctionPointerType(MethodSignature<string> signature) => throw new NotSupportedException("Function pointer signatures cannot be refreshed automatically.");
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => Bound(genericType + "<" + string.Join(",", typeArguments) + ">");
        public string GetGenericMethodParameter(object? genericContext, int index) => throw new NotSupportedException("Open generic signatures cannot be refreshed automatically.");
        public string GetGenericTypeParameter(object? genericContext, int index) => throw new NotSupportedException("Open generic signatures cannot be refreshed automatically.");
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
        public string GetPinnedType(string elementType) => elementType;
        public string GetPointerType(string elementType) => Bound(elementType + "*");
        public string GetSZArrayType(string elementType) => Bound(elementType + "[]");
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode switch
        {
            PrimitiveTypeCode.Boolean => "System.Boolean", PrimitiveTypeCode.Byte => "System.Byte", PrimitiveTypeCode.SByte => "System.SByte",
            PrimitiveTypeCode.Char => "System.Char", PrimitiveTypeCode.Int16 => "System.Int16", PrimitiveTypeCode.UInt16 => "System.UInt16",
            PrimitiveTypeCode.Int32 => "System.Int32", PrimitiveTypeCode.UInt32 => "System.UInt32", PrimitiveTypeCode.Int64 => "System.Int64",
            PrimitiveTypeCode.UInt64 => "System.UInt64", PrimitiveTypeCode.Single => "System.Single", PrimitiveTypeCode.Double => "System.Double",
            PrimitiveTypeCode.String => "System.String", PrimitiveTypeCode.Object => "System.Object", PrimitiveTypeCode.Void => "System.Void",
            PrimitiveTypeCode.IntPtr => "System.IntPtr", PrimitiveTypeCode.UIntPtr => "System.UIntPtr", PrimitiveTypeCode.TypedReference => "System.TypedReference",
            _ => throw new InvalidDataException("Unsupported primitive in a required signature.")
        };
    }
}
