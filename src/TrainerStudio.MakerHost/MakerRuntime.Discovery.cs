using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.MakerHost;

public sealed record MakerDiscoveryRequest(Guid ProjectId, Guid? SnapshotId = null, string Query = "", string Category = "values",
    int Offset = 0, Guid? CandidateId = null, int Index = 0, int? KeyIndex = null, int? ItemIndex = null,
    string ClassName = "GameValues", IReadOnlyList<Guid>? CandidateIds = null, TrainerHelperDefinition? Definition = null,
    string Path = "", string MetadataPath = "", string UnityVersion = "", int MetadataToken = 0,
    RecoveryLanguage Language = RecoveryLanguage.CSharp, string Rva = "0", int ByteCount = 512,
    string Name = "Recovered value", ValueKind ValueKind = ValueKind.Int32, bool Writable = false, string Value = "0",
    Guid? ExpectedSessionId = null, string? ExpectedKey = null, Guid? DocumentId = null)
{
    public int? FieldOffset { get; init; }
}

public sealed partial class MakerRuntime
{
    private sealed class InspectionWorkspace(Guid projectId)
    {
        public Guid ProjectId { get; } = projectId;
        public Guid Id { get; set; } = Guid.NewGuid();
        public ManagedGameCatalog? Catalog;
        public EnfusionDataSearch? ArmaData;
        public Guid ArmaDataId;
        private ManagedGameCatalog? lookupCatalog;
        private ManagedValueLookup? valueLookup;
        public ManagedValueLookup ValueLookup
        {
            get
            {
                var catalog = Catalog ?? throw new InvalidOperationException("Discover game API first.");
                if (!ReferenceEquals(lookupCatalog, catalog)) { valueLookup = new(catalog); lookupCatalog = catalog; }
                return valueLookup!;
            }
        }
        public RecoveryAssembly? Assembly;
        public NativeBinarySnapshot? Native;
        public Il2CppRecoverySnapshot? Il2Cpp;
        public string? Document;
        public Guid? DocumentId;
        public string TargetPath = "";
        public readonly Dictionary<Guid, ManagedFieldCandidate> BoundValues = [];
        public CancellationTokenSource? Operation;
    }
    private readonly object inspectionGate = new();
    private readonly Dictionary<Guid, InspectionWorkspace> inspections = [];

    private InspectionWorkspace Inspection(MakerDiscoveryRequest request, bool create = false)
    {
        lock (inspectionGate)
        {
            if (!inspections.TryGetValue(request.ProjectId, out var workspace))
            {
                if (request.SnapshotId.HasValue) throw new InvalidOperationException("The inspection catalog changed. Refresh this view before using its selection.");
                if (!create) throw new InvalidOperationException("Open this project's discovery or recovery catalog first.");
                // Catalogs can contain tens of thousands of types. Keep a bounded working set.
                if (inspections.Count >= 4)
                {
                    var oldest = inspections.First(); oldest.Value.Operation?.Cancel(); inspections.Remove(oldest.Key);
                }
                workspace = new(request.ProjectId); inspections.Add(request.ProjectId, workspace);
            }
            if (request.SnapshotId is Guid id && workspace.Id != id)
                throw new InvalidOperationException("The inspection catalog changed. Refresh this view before using its selection.");
            return workspace;
        }
    }

    private async Task<object?> InspectionOperationAsync(MakerDiscoveryRequest request,
        Func<InspectionWorkspace, CancellationToken, Task<object?>> operation)
    {
        var profile = await ProjectAsync(request.ProjectId);
        InspectionWorkspace workspace;
        using var cancellation = new CancellationTokenSource();
        lock (inspectionGate)
        {
            workspace = Inspection(request, create: true);
            workspace.TargetPath = profile.ExecutablePath;
            workspace.Operation?.Cancel();
            workspace.Operation = cancellation;
        }
        try { return await operation(workspace, cancellation.Token); }
        finally
        {
            lock (inspectionGate) { if (ReferenceEquals(workspace.Operation, cancellation)) workspace.Operation = null; }
        }
    }

    private (Guid Id, T Selection) InspectionSnapshot<T>(MakerDiscoveryRequest request, Func<InspectionWorkspace, T> select)
    {
        lock (inspectionGate)
        {
            var workspace = Inspection(request);
            return (workspace.Id, select(workspace));
        }
    }

    private void CancelDiscoveryOperations()
    {
        lock (inspectionGate) foreach (var workspace in inspections.Values) workspace.Operation?.Cancel();
    }

    private Guid CommitInspection(InspectionWorkspace workspace, CancellationToken token, Action update)
    {
        lock (inspectionGate) { token.ThrowIfCancellationRequested(); update(); return workspace.Id; }
    }

    private static object InspectionPage<T>(Guid id, IEnumerable<T> items, int offset) =>
        InspectionPage(id, items, offset, static item => item);

    private static object InspectionPage<T, TResult>(Guid id, IEnumerable<T> items, int offset, Func<T, TResult> project)
    {
        offset = Math.Max(0, offset);
        var page = new List<TResult>(100);
        T? last = default;
        int total = 0;
        foreach (var item in items)
        {
            if (total >= offset && page.Count < 100) page.Add(project(item));
            last = item; total++;
        }
        if (offset >= total)
        {
            offset = Math.Max(0, total - 1);
            if (total > 0) page.Add(project(last!));
        }
        return new { snapshotId = id, offset, total, items = page };
    }

    private ManagedFieldCandidate InspectionCandidate(InspectionWorkspace workspace, Guid? candidateId) =>
        workspace.BoundValues.GetValueOrDefault(candidateId ?? Guid.Empty)
        ?? workspace.Catalog?.Candidates.FirstOrDefault(candidate => candidate.Id == candidateId)
        ?? throw new ArgumentException("Select a reachable value from this catalog.");

    private async Task RequireInspectionAttachmentAsync(Guid projectId)
    {
        var profile = await ProjectAsync(projectId);
        if (attachedProject != projectId || session.MemoryState?.Attached != true || session.Target is null ||
            !string.Equals(session.Target.ExecutablePath, profile.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Attach this project's game before reading live fields.");
        if (!string.Equals(await BuildFingerprint.ComputeAsync(profile.ExecutablePath), attachedFingerprint, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The attached game's files changed. Detach and review the current build first.");
    }

    private async Task<object?> DispatchDiscoveryAsync(RpcRequest rpc)
    {
        var request = rpc.Read<MakerDiscoveryRequest>();
        var words = (request.Query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        bool Matches(string value) => words.All(word => value.Contains(word, StringComparison.OrdinalIgnoreCase));
        (IManagedCollectionPath, ManagedCollectionKey?, ManagedValueLookup) SelectCollection(InspectionWorkspace workspace)
        {
            var collection = workspace.Catalog?.BrowseCollections().ElementAtOrDefault(request.Index) ?? throw new ArgumentException("Select a collection.");
            var key = request.KeyIndex is int index ? collection.Keys.ElementAtOrDefault(index) ?? throw new ArgumentException("Select an available key.") : null;
            return (collection, key, workspace.ValueLookup);
        }
        if (rpc.Method is "maker.discovery.cancel" or "maker.recovery.cancel")
        {
            lock (inspectionGate) if (inspections.TryGetValue(request.ProjectId, out var active)) active.Operation?.Cancel();
            return new OperationResult(true, "Inspection cancellation requested.");
        }
        var currentProfile = await ProjectAsync(request.ProjectId);
        lock (inspectionGate)
        {
            if (inspections.TryGetValue(request.ProjectId, out var previous) && previous.TargetPath.Length != 0 &&
                !string.Equals(previous.TargetPath, currentProfile.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            {
                previous.Operation?.Cancel(); inspections.Remove(request.ProjectId);
                if (request.SnapshotId is not null) throw new InvalidOperationException("The project's executable changed. Open the inspection catalog again.");
            }
        }
        switch (rpc.Method)
        {
            case "maker.discovery.gameData":
            {
                Guid snapshotId;
                EnfusionDataSearch data;
                if (request.SnapshotId is Guid requestedId)
                {
                    lock (inspectionGate)
                    {
                        var workspace = Inspection(request with { SnapshotId = null });
                        if (workspace.ArmaDataId != requestedId || workspace.ArmaData is null)
                            throw new InvalidOperationException("The Arma data snapshot has changed. Open Find Arma data again.");
                        (snapshotId, data) = (requestedId, workspace.ArmaData);
                    }
                }
                else
                    return await InspectionOperationAsync(request, async (workspace, token) =>
                    {
                        var index = await EnfusionDataSearch.LoadAsync(workspace.TargetPath, token);
                        var id = Guid.NewGuid();
                        CommitInspection(workspace, token, () => { workspace.ArmaData = index; workspace.ArmaDataId = id; });
                        return Page(id, index);
                    });
                return Page(snapshotId, data);

                object Page(Guid id, EnfusionDataSearch index)
                {
                    var page = index.Search(request.Query ?? "", request.Category == "values" ? "all" : request.Category, request.Offset);
                    return new { snapshotId = id, page.Offset, page.Total, page.Items, page.Counts, page.Warnings };
                }
            }
            case "maker.discovery.scan":
                return await InspectionOperationAsync(request, async (workspace, token) =>
                {
                    var profile = await ProjectAsync(request.ProjectId);
                    var options = new ManagedDiscoveryOptions { IncludeParameterDetails = true };
                    if (request.Index >= 0 && request.Category == "target")
                    {
                        var (_, selected) = InspectionSnapshot(request, w => w.Catalog?.Types.ElementAtOrDefault(request.Index) ?? throw new ArgumentException("Select a type first."));
                        options = options with { TargetTypeFilter = selected.FullName, TargetModuleFilter = selected.Module };
                    }
                    var catalog = await ManagedGameDiscovery.DiscoverAsync(profile.ExecutablePath, token, options);
                    var snapshotId = CommitInspection(workspace, token, () => { workspace.Catalog = catalog; workspace.Id = Guid.NewGuid(); workspace.BoundValues.Clear(); });
                    return DiscoverySummary(snapshotId, catalog);
                });
            case "maker.discovery.search":
            {
                if (request.Category == "ids") return ValueLookupPage(request);
                var (snapshotId, (catalog, bound)) = InspectionSnapshot(request, w => (w.Catalog ?? throw new InvalidOperationException("Discover game API first."),
                    request.Category is "types" or "methods" or "collections" ? [] : w.BoundValues.Values.ToArray()));
                return request.Category switch
                {
                    "types" => InspectionPage(snapshotId, catalog.Types.Select((type, index) => new { index, type.FullName, type.Module, fields = type.Fields.Count, methods = type.MethodSignatures.Count })
                        .Where(type => Matches(type.FullName + " " + type.Module)), request.Offset),
                    "methods" => InspectionPage(snapshotId, catalog.Types.SelectMany((type, index) => type.MethodSignatures.Select(method =>
                        new { index, type.FullName, type.Module, method, signature = method.DisplaySignature() }))
                        .Where(hit => Matches(hit.FullName + " " + hit.Module + " " + hit.signature + " " + hit.method.Limitation)), request.Offset,
                        hit => new { hit.index, hit.FullName, hit.Module, hit.method.Name, hit.signature, hit.method.Limitation,
                            details = MethodSignatureDetails.FromManaged(hit.method) }),
                    "collections" => InspectionPage(snapshotId, catalog.BrowseCollections().Select((collection, index) => new { index, collection.DisplayPath, collection.Keys,
                        valueKind = (collection as ManagedCollectionCandidate)?.Template.ValueKind, objectsOnly = collection is ManagedObjectCollection })
                        .Where(collection => Matches(collection.DisplayPath)), request.Offset),
                    _ => InspectionPage(snapshotId, catalog.Candidates.Concat(bound)
                        .Where(value => Matches(value.DisplayPath + " " + value.Name)), request.Offset)
                };
            }
            case "maker.discovery.ids":
            {
                bool needsCatalog;
                lock (inspectionGate)
                {
                    var workspace = Inspection(request, create: true);
                    request = request with { SnapshotId = workspace.Id };
                    needsCatalog = workspace.Catalog is null;
                }
                if (needsCatalog)
                    return await InspectionOperationAsync(request, async (active, token) =>
                    {
                        var catalog = await ManagedGameDiscovery.DiscoverAsync(currentProfile.ExecutablePath, token,
                            new() { PlanFieldPaths = false, IncludeParameterDetails = true });
                        var snapshotId = CommitInspection(active, token, () => { active.Catalog = catalog; active.Id = Guid.NewGuid(); active.BoundValues.Clear(); });
                        return ValueLookupPage(request with { SnapshotId = snapshotId });
                    });
                return ValueLookupPage(request);
            }
            case "maker.discovery.type":
            {
                var (_, type) = InspectionSnapshot(request, w => w.Catalog?.Types.ElementAtOrDefault(request.Index) ?? throw new ArgumentException("Select a discovered type."));
                return new { type.FullName, type.Module, type.BaseType, fields = type.Fields.Count, methods = type.MethodSignatures.Count, properties = type.Properties.Count };
            }
            case "maker.discovery.members":
            {
                var (snapshotId, type) = InspectionSnapshot(request, w => w.Catalog?.Types.ElementAtOrDefault(request.Index) ?? throw new ArgumentException("Select a discovered type."));
                return request.Category switch
                {
                    "methodDetails" => InspectionPage(snapshotId, type.MethodSignatures
                        .Where(method => Matches(method.DisplaySignature() + " " + method.Limitation)), request.Offset,
                        method => new { method.Name, signature = method.DisplaySignature(), method.Limitation, details = MethodSignatureDetails.FromManaged(method) }),
                    "methods" => InspectionPage(snapshotId, type.MethodSignatures
                        .Select(method => method.DisplaySignature() + (method.Limitation.Length == 0 ? "" : " — " + method.Limitation))
                        .Where(Matches), request.Offset),
                    "properties" => InspectionPage(snapshotId, type.Properties.Where(Matches), request.Offset),
                    _ => InspectionPage(snapshotId, type.Fields.Where(field => Matches(field.Name + " " + field.FieldType)), request.Offset)
                };
            }
            case "maker.discovery.read":
            {
                var (snapshotId, (candidate, lookup)) = InspectionSnapshot(request, w => (InspectionCandidate(w, request.CandidateId), w.ValueLookup));
                await sessionGate.WaitAsync();
                try
                {
                    await RequireInspectionAttachmentAsync(request.ProjectId);
                    var read = await session.ReadManagedAsync(new(candidate.Recipe));
                    Inspection(request with { SnapshotId = snapshotId });
                    return NamedFieldValue(lookup, candidate.Recipe, read);
                }
                finally { sessionGate.Release(); }
            }
            case "maker.discovery.collection":
            {
                var (snapshotId, (collection, key, lookup)) = InspectionSnapshot(request, SelectCollection);
                await sessionGate.WaitAsync();
                try
                {
                    await RequireInspectionAttachmentAsync(request.ProjectId);
                    var browse = new ManagedCollectionRequest(collection.Recipe, request.Offset,
                        request.FieldOffset.HasValue ? 1 : ManagedCollectionValidation.MaximumPageSize, key, request.ExpectedSessionId)
                        { FieldOffset = request.FieldOffset, ExpectedKey = request.ExpectedKey };
                    var page = await session.RequireTrainer().InvokeAsync<ManagedCollectionResult>("managed.collection", browse);
                    Inspection(request with { SnapshotId = snapshotId });
                    if (request.FieldOffset.HasValue)
                    {
                        var fields = page.RequireFields(request.Offset, request.ExpectedSessionId);
                        return new { fields.Count, fields.Offset, page.Items[0].RuntimeType, items = fields.Items.Select(field => new { field.Field.Name,
                            field.Field.DeclaringType, field.Field.FieldType, field.EnumModule, field.Value, field.Error,
                            meaning = ValueMeaning(lookup.Resolve(field)) }).ToArray() };
                    }
                    return new { page.Count, page.Offset, page.SessionId, page.Field,
                        items = page.Items.Select(item => new { item.Index, item.RuntimeType, item.Value, item.KeyValue, item.IsNull, item.Error,
                            valueMeaning = item.IsNull || item.Error is not null || item.Value is null ? null : ValueMeaning(lookup.Resolve(collection.Recipe, item.Value)),
                            keyMeaning = item.IsNull || item.Error is not null || key is null || key.IsString || item.KeyValue is null ? null : ValueMeaning(lookup.Resolve(key.Field, item.KeyValue)) }).ToArray() };
                }
                finally { sessionGate.Release(); }
            }
            case "maker.discovery.bindCollection":
            {
                var (snapshotId, (path, key, lookup)) = InspectionSnapshot(request, SelectCollection);
                if (path is not ManagedCollectionCandidate collection) throw new InvalidOperationException("This collection is for object inspection. Select a scalar field to bind a value.");
                int index = request.ItemIndex ?? throw new ArgumentException("Select a current collection item.");
                await sessionGate.WaitAsync();
                try
                {
                    await RequireInspectionAttachmentAsync(request.ProjectId);
                    if (request.ExpectedSessionId is not Guid expectedSession || expectedSession == Guid.Empty)
                        throw new ArgumentException("Browse this collection before binding an item.");
                    // Re-read the slot and require its displayed key and attachment to remain the same.
                    var page = await session.RequireTrainer().InvokeAsync<ManagedCollectionResult>("managed.collection", new ManagedCollectionRequest(collection.Template.Recipe, Offset: index, Count: 1, Key: key, SessionId: expectedSession));
                    if (page.SessionId != expectedSession) throw new InvalidOperationException("The attachment changed. Browse again.");
                    var item = page.Items.SingleOrDefault(item => item.Index == index) ?? throw new InvalidOperationException("That item is no longer available.");
                    if (item.IsNull || item.Error is not null) throw new InvalidOperationException(item.Error ?? "The selected item is null.");
                    if (key is not null && !string.Equals(request.ExpectedKey, item.KeyValue, StringComparison.Ordinal))
                        throw new InvalidOperationException("The item at this slot changed. Browse again before binding it.");
                    var selector = key is null ? new ManagedElementSelector { Index = index } : new ManagedElementSelector
                        { Kind = ManagedElementSelection.Key, Key = key with { Value = item.KeyValue ?? throw new InvalidOperationException("The item key is null.") } };
                    var recipe = ManagedCollectionValidation.Bind(collection.Template.Recipe, selector);
                    var candidate = collection.Template with { Id = Guid.NewGuid(), Recipe = recipe,
                        DisplayPath = ManagedCollectionValidation.PathName(recipe), Name = collection.Template.Name[..Math.Min(48, collection.Template.Name.Length)] + "_" + index };
                    var read = await session.ReadManagedAsync(new(recipe));
                    if (read.SessionId != page.SessionId) throw new InvalidOperationException("The attachment changed. Browse again.");
                    lock (inspectionGate) Inspection(request with { SnapshotId = snapshotId }).BoundValues[candidate.Id] = candidate;
                    return new { candidate, value = NamedFieldValue(lookup, recipe, read) };
                }
                finally { sessionGate.Release(); }
            }
            case "maker.discovery.helper":
                return await InspectionOperationAsync(request, async (workspace, token) =>
                {
                    var ids = request.CandidateIds ?? [];
                    if (ids.Count is < 1 or > 32 || ids.Distinct().Count() != ids.Count) throw new ArgumentException("Choose 1–32 distinct reachable values.");
                    var (_, selected) = InspectionSnapshot(request, w => ids.Select(id => InspectionCandidate(w, id)).ToArray());
                    var definition = ManagedHelperLibraryGenerator.Definition(selected, request.ClassName);
                    return await BuildInspectionHelperAsync(request.ProjectId, definition, token);
                });
            case "maker.discovery.saveHelper":
                return await InspectionOperationAsync(request, async (_, token) =>
                {
                    var definition = request.Definition ?? throw new ArgumentException("Provide a helper definition.");
                    TrainerHelperGenerator.Validate(definition);
                    if (definition.Fields.Count == 0) throw new ArgumentException("Add at least one helper value.");
                    return await BuildInspectionHelperAsync(request.ProjectId, definition, token);
                });
            case "maker.discovery.library":
                return await InspectionOperationAsync(request, async (workspace, token) =>
                {
                    var catalog = workspace.Catalog ?? throw new InvalidOperationException("Discover game API first.");
                    var build = await ManagedHelperLibraryGenerator.BuildAsync(catalog, (await ProjectAsync(request.ProjectId)).DisplayName,
                        Path.Combine(TrainerDataPaths.Root, "helpers"), token);
                    await RegisterGeneratedFilesAsync(request.ProjectId, build.Directory);
                    return build;
                });
            case "maker.recovery.openManaged":
                return await InspectionOperationAsync(request, async (workspace, token) =>
                {
                    var assembly = await ManagedAssemblyRecovery.LoadAsync(request.Path, token); token.ThrowIfCancellationRequested();
                    var snapshotId = CommitInspection(workspace, token, () => { workspace.Assembly = assembly; workspace.Document = null; workspace.DocumentId = null; workspace.Id = Guid.NewGuid(); });
                    return new { snapshotId, assembly.Module, assembly.AssemblyName, assembly.Sha256, types = assembly.Types.Count, assembly.Warnings };
                });
            case "maker.recovery.managedTypes":
            {
                var (snapshotId, assembly) = InspectionSnapshot(request, w => w.Assembly ?? throw new InvalidOperationException("Open a managed assembly first."));
                return InspectionPage(snapshotId, assembly.Types.Where(type => Matches(type.FullName)), request.Offset,
                    type => new { type.MetadataToken, type.FullName, methodCount = type.Methods.Count });
            }
            case "maker.recovery.managedMethods":
            {
                var (snapshotId, assembly) = InspectionSnapshot(request, w => w.Assembly ?? throw new InvalidOperationException("Open a managed assembly first."));
                if (request.Category == "allMethods")
                {
                    return InspectionPage(snapshotId, FindRecoveryMethods(assembly, words), request.Offset, row => new
                    {
                        row.owner.FullName, row.method.MetadataToken, row.method.DisplayName, row.method.HasBody
                    });
                }
                var type = assembly.Types.FirstOrDefault(type => type.MetadataToken == request.MetadataToken) ?? throw new ArgumentException("Select a recovered type.");
                return InspectionPage(snapshotId, type.Methods.Where(method => Matches(method.DisplayName)), request.Offset);
            }
            case "maker.recovery.document":
                return await InspectionOperationAsync(request, async (workspace, token) =>
                {
                    var assembly = workspace.Assembly ?? throw new InvalidOperationException("Open a managed assembly first.");
                    var document = await ManagedAssemblyRecovery.RecoverAsync(assembly, request.MetadataToken, request.Language, token);
                    var documentId = Guid.NewGuid();
                    CommitInspection(workspace, token, () => { workspace.Document = document.Text; workspace.DocumentId = documentId; });
                    return new { document.Text, document.Language, document.TypeFullName, document.MemberName, document.AssemblyPath, document.Sha256, document.Warnings, documentId };
                });
            case "maker.recovery.exploreType":
                return await InspectionOperationAsync(request, async (workspace, token) =>
                {
                    var assembly = workspace.Assembly ?? throw new InvalidOperationException("Open a managed assembly first.");
                    var selected = assembly.Types.FirstOrDefault(type => type.MetadataToken == request.MetadataToken) ?? throw new ArgumentException("Select a recovered type.");
                    var profile = await ProjectAsync(request.ProjectId);
                    var catalog = await ManagedGameDiscovery.DiscoverAsync(profile.ExecutablePath, token);
                    var module = await RecoveryHelperBinding.ResolveAsync(assembly, selected, catalog, token);
                    catalog = await ManagedGameDiscovery.DiscoverAsync(profile.ExecutablePath, token, new() { TargetTypeFilter = selected.FullName, TargetModuleFilter = module.Module, IncludeParameterDetails = true });
                    var snapshotId = CommitInspection(workspace, token, () => { workspace.Catalog = catalog; workspace.Id = Guid.NewGuid(); workspace.BoundValues.Clear(); });
                    return DiscoverySummary(snapshotId, catalog);
                });
            case "maker.recovery.openNative":
                return await InspectionOperationAsync(request, async (workspace, token) =>
                {
                    var binary = await NativeBinaryRecovery.LoadAsync(request.Path, token); token.ThrowIfCancellationRequested();
                    var snapshotId = CommitInspection(workspace, token, () => { workspace.Native = binary; workspace.Document = null; workspace.DocumentId = null; workspace.Id = Guid.NewGuid(); });
                    return new { snapshotId, binary.Module, binary.Sha256, binary.Architecture, imageBase = $"0x{binary.ImageBase:X}", binary.EntryPointRva,
                        sections = binary.Sections.Count, functions = binary.Functions.Count, imports = binary.Imports.Count, exports = binary.Exports.Count, strings = binary.Strings.Count,
                        binary.Warnings, unityVersion = Il2CppRecovery.DetectUnityVersion(binary.Path) };
                });
            case "maker.recovery.nativeItems":
            {
                var (snapshotId, binary) = InspectionSnapshot(request, w => w.Native ?? throw new InvalidOperationException("Open a native binary first."));
                return request.Category switch
                {
                    "sections" => Page(binary.Sections, s => s.Rva, s => $"{s.Name} {s.VirtualSize} {s.RawOffset} {s.RawSize} readable:{s.Readable} writable:{s.Writable} executable:{s.Executable}"),
                    "imports" => Page(binary.Imports, i => i.IatRva, i => $"{i.Module} {i.Name}"),
                    "exports" => Page(binary.Exports, e => e.Rva, e => $"{e.Name} #{e.Ordinal} {e.Forwarder}"),
                    "strings" => Page(binary.Strings, s => s.Rva, s => $"{s.Encoding} {s.Text}"),
                    _ => Page(binary.Functions, f => f.Rva, f => $"{f.Name} {f.Source} {f.Size}")
                };

                object Page<T>(IReadOnlyList<T> rows, Func<T, uint> address, Func<T, string> description)
                {
                    if (words.Length == 0)
                    {
                        int offset = Math.Clamp(request.Offset, 0, Math.Max(0, rows.Count - 1));
                        return new { snapshotId, offset, total = rows.Count, items = rows.Skip(offset).Take(100).ToArray() };
                    }
                    // Users copy the hex RVA shown in the table or in a disassembly annotation.
                    var terms = words.Select(word => (word, rva: word.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                        uint.TryParse(word.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint hex) ? (uint?)hex : null)).ToArray();
                    bool MatchRow(T row)
                    {
                        uint rva = address(row);
                        string? display = null;
                        foreach (var term in terms)
                        {
                            if (term.rva is uint exactAddress)
                            {
                                if (exactAddress == rva) continue;
                                if (row is not NativeString) return false;
                            }
                            display ??= rva.ToString(CultureInfo.InvariantCulture) + " " + description(row);
                            if (!display.Contains(term.word, StringComparison.OrdinalIgnoreCase)) return false;
                        }
                        return true;
                    }
                    return InspectionPage(snapshotId, rows.Where(MatchRow), request.Offset);
                }
            }
            case "maker.recovery.disassemble":
                return await InspectionOperationAsync(request, async (workspace, token) =>
                {
                    var document = await NativeBinaryRecovery.DisassembleAsync(workspace.Native ?? throw new InvalidOperationException("Open a native binary first."), InspectionRva(request.Rva), request.ByteCount, token);
                    var documentId = Guid.NewGuid();
                    CommitInspection(workspace, token, () => { workspace.Document = document.Text; workspace.DocumentId = documentId; });
                    return new { document.Text, document.Module, document.Sha256, document.BinaryPath, document.StartRva, document.Warnings, documentId };
                });
            case "maker.recovery.nativeDraft":
                return await InspectionOperationAsync(request, async (workspace, token) =>
                {
                    var binary = workspace.Native ?? throw new InvalidOperationException("Open a native binary first.");
                    await NativeRecoveryBinding.ResolveAsync((await ProjectAsync(request.ProjectId)).ExecutablePath, binary, token);
                    var control = new TrainerControl { Name = request.Name, Kind = request.Writable ? ControlKind.Button : ControlKind.Watch,
                        ValueKind = request.ValueKind, Value = request.Value, Recipe = new() { Kind = AddressKind.ModuleOffset, Module = binary.Module, Offset = InspectionRva(request.Rva) } };
                    await NativeRecoveryBinding.ValidateRecipeAsync(binary, control, cancellation: token);
                    return control;
                });
            case "maker.recovery.openIl2Cpp":
                return await InspectionOperationAsync(request, async (workspace, token) =>
                {
                    var snapshot = await Il2CppRecovery.LoadAsync(request.Path, request.MetadataPath, request.UnityVersion, token); token.ThrowIfCancellationRequested();
                    var snapshotId = CommitInspection(workspace, token, () => { workspace.Il2Cpp = snapshot; workspace.Document = null; workspace.DocumentId = null; workspace.Id = Guid.NewGuid(); });
                    return new { snapshotId, snapshot.Catalog.UnityVersion, snapshot.Catalog.MetadataVersion, types = snapshot.Catalog.Types.Count, snapshot.Catalog.Warnings };
                });
            case "maker.recovery.il2CppTypes":
            {
                var (snapshotId, snapshot) = InspectionSnapshot(request, w => w.Il2Cpp ?? throw new InvalidOperationException("Open IL2CPP metadata first."));
                var images = snapshot.Catalog.Images.ToDictionary(image => image.Index, image => image.Name);
                return InspectionPage(snapshotId, snapshot.Catalog.Types.Where(type => Matches(type.FullName)), request.Offset,
                    type => new { type.Index, type.FullName, imageName = images.GetValueOrDefault(type.ImageIndex, "") });
            }
            case "maker.recovery.il2CppType":
                return await InspectionOperationAsync(request, async (workspace, token) =>
                {
                    var snapshot = workspace.Il2Cpp ?? throw new InvalidOperationException("Open IL2CPP metadata first.");
                    var type = await Il2CppRecovery.RecoverTypeAsync(snapshot, request.Index, token); token.ThrowIfCancellationRequested();
                    string text = Il2CppRecovery.FormatType(snapshot, type); var documentId = Guid.NewGuid();
                    CommitInspection(workspace, token, () => { workspace.Document = text; workspace.DocumentId = documentId; });
                    return new { text, type, documentId };
                });
            case "maker.recovery.export":
            {
                string text;
                lock (inspectionGate)
                {
                    var workspace = Inspection(request);
                    if (request.DocumentId is null || request.DocumentId != workspace.DocumentId)
                        throw new InvalidOperationException("The recovered document changed. Recover and review it again before exporting.");
                    text = workspace.Document ?? throw new InvalidOperationException("Recover a document before exporting.");
                }
                string path = Path.GetFullPath(request.Path), extension = Path.GetExtension(path).ToLowerInvariant();
                if (extension is not (".cs" or ".il" or ".txt" or ".asm")) throw new ArgumentException("Export recovered documents as .cs, .il, .asm or .txt.");
                await File.WriteAllTextAsync(path, text, new UTF8Encoding(false));
                return new OperationResult(true, "Exported the selected recovered document to " + path);
            }
            default: throw new ArgumentException("Unknown discovery/recovery action: " + rpc.Method);
        }
    }

    private static uint InspectionRva(string value)
    {
        value = value.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && uint.TryParse(value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint hex)) return hex;
        if (uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out uint number)) return number;
        throw new ArgumentException("Enter an RVA in decimal or 0x hexadecimal.");
    }

    private static IEnumerable<(RecoveryType owner, RecoveryMethod method)> FindRecoveryMethods(RecoveryAssembly assembly, string[] words)
    {
        foreach (var owner in assembly.Types)
        {
            var signatureTerms = words.Where(word => !owner.FullName.Contains(word, StringComparison.OrdinalIgnoreCase))
                .Select(word => (word, prefixes: MemberPrefixes(owner.FullName, word))).ToArray();
            foreach (var method in owner.Methods)
            {
                if (ContainsTerms(method.DisplayName, signatureTerms))
                    yield return (owner, method);
            }
        }

        // A qualified overload may contain more dots in its method or parameter type names.
        static string[] MemberPrefixes(string owner, string word)
        {
            List<string>? prefixes = null;
            for (int dot = word.IndexOf('.'); dot >= 0; dot = word.IndexOf('.', dot + 1))
                if (dot > 0 && owner.AsSpan().EndsWith(word.AsSpan(0, dot), StringComparison.OrdinalIgnoreCase))
                    (prefixes ??= []).Add(word[(dot + 1)..]);
            return prefixes?.ToArray() ?? [];
        }

        static bool ContainsTerms(string signature, (string Word, string[] Prefixes)[] terms)
        {
            foreach (var (word, prefixes) in terms)
            {
                if (signature.Contains(word, StringComparison.OrdinalIgnoreCase)) continue;
                bool matches = false;
                foreach (var prefix in prefixes)
                    if (signature.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { matches = true; break; }
                if (!matches) return false;
            }
            return true;
        }
    }

    private static object DiscoverySummary(Guid snapshotId, ManagedGameCatalog catalog)
    {
        return new { snapshotId, assemblies = catalog.Assemblies, types = catalog.Types.Count, values = catalog.Candidates.Count,
            collections = catalog.Collections.Count + catalog.ObjectCollections.Count, catalog.Warnings, catalog.Truncated };
    }

    private object ValueLookupPage(MakerDiscoveryRequest request)
    {
        var (snapshotId, (lookup, catalog)) = InspectionSnapshot(request, w => (w.ValueLookup, w.Catalog!));
        var page = lookup.SearchPage(request.Query, request.Offset);
        return new { snapshotId, page.Offset, page.Total, page.Items, catalog.Warnings, catalog.Truncated };
    }

    private static string? ValueMeaning(IReadOnlyList<ManagedValueName> matches) => matches.Count == 0 ? null :
        string.Join(" / ", matches.Select(match => match.DisplayName).Distinct(StringComparer.Ordinal));

    private static object NamedFieldValue(ManagedValueLookup lookup, ManagedFieldRecipe recipe, ManagedFieldValue read) =>
        new { read.Value, read.PreviousValue, read.ValueKind, read.IsBoolean, read.Field, read.SessionId,
            meaning = ValueMeaning(lookup.Resolve(recipe, read.Value)) };

    private async Task<object> BuildInspectionHelperAsync(Guid projectId, TrainerHelperDefinition definition, CancellationToken token)
    {
        var build = await TrainerHelperGenerator.BuildDllAsync(definition, Path.Combine(TrainerDataPaths.Root, "helpers"), token);
        token.ThrowIfCancellationRequested();
        await RegisterGeneratedFilesAsync(projectId, build.Directory);
        var control = TrainerHelperGenerator.GenerateControl(definition);
        await EditProjectAsync(projectId, profile =>
        {
            int index = profile.Helpers.FindIndex(helper => helper.Id == definition.Id);
            if (index < 0) profile.Helpers.Add(definition); else profile.Helpers[index] = definition;
        });
        return new { build.Directory, build.DllPath, build.PdbPath, definition, control, example = await File.ReadAllTextAsync(build.ExamplePath, token) };
    }
}
