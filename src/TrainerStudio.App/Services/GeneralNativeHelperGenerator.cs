using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>
/// Builds an engine-independent native helper from static PE evidence and the project's explicit memory recipes.
/// A symbol name is catalog evidence, never permission to invent a field layout or call a native function.
/// </summary>
public static class GeneralNativeHelperGenerator
{
    public const int MaximumRecipeGroups = 64;
    public const int MaximumCatalogEntries = 100_000;
    public const string CatalogResourceName = NativeCatalogGame.CatalogResourceName;
    private const string RecipeLimit = "User-defined memory recipe; verify its meaning and behavior in the selected game. Raw memory writes do not run engine setters.";
    private sealed record RecipeGroup(string Property, TrainerHelperDefinition Definition);

    public static Task<GameHelperPlan> PlanAsync(GameProfile profile, CancellationToken cancellation = default) =>
        PlanAsync(profile, cancellation, null);

    internal static async Task<GameHelperPlan> PlanAsync(GameProfile profile, CancellationToken cancellation, string? expectedHash)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var project = await Task.Run(() => EngineProjectDiscovery.Read(profile, cancellation), cancellation);
        return await PlanAsync(profile, cancellation, expectedHash, project);
    }

    internal static async Task<GameHelperPlan> PlanAsync(GameProfile profile, CancellationToken cancellation, string? expectedHash, EngineProjectCatalog? project)
    {
        ArgumentNullException.ThrowIfNull(profile);
        cancellation.ThrowIfCancellationRequested();
        // Snapshot editable recipes before inspecting a potentially large executable.
        var copy = JsonSerializer.Deserialize<GameProfile>(JsonSerializer.Serialize(profile, JsonDefaults.Options), JsonDefaults.Options)!;
        if (!Path.GetExtension(copy.ExecutablePath).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose the native game's Windows executable to generate its general helper.");
        if (expectedHash is null)
        {
            var identity = NativeGameDetection.Detect(copy.ExecutablePath, cancellation);
            if (identity.Kind == NativeGameKind.Managed)
                throw new ArgumentException("Managed executables use managed helper discovery.");
            expectedHash = identity.Sha256;
        }
        var binary = await NativeBinaryRecovery.LoadForHelperAsync(copy.ExecutablePath, expectedHash, cancellation);
        NativeGameHelperPreparation.CheckBuild(expectedHash, binary.Sha256);
        return Plan(binary, copy, project, cancellation);
    }

    internal static GameHelperPlan Plan(NativeBinarySnapshot binary, GameProfile profile, EngineProjectCatalog? project, CancellationToken cancellation)
    {
        if (RustPlannerClient.Enabled) return RustPlannerClient.Game(new { Operation = "native", Binary = binary, Profile = profile, ProjectCatalog = project }, cancellation);
        string prefix = GameHelperGenerator.Identifier(profile.DisplayName, "Native");
        // The experimental Rust emitter compiles only the general API, so the Isaac layer is C#-emitter only.
        var isaac = !RustHelperEmitter.Enabled && IsaacRebirthBuild.Matches(binary) ? IsaacRebirthHelper.Create(prefix, binary.Module) : null;
        var notes = isaac is null ? new List<string>(binary.Warnings)
        {
            "General native helper: executable identity, a static discovery catalog, and typed memory recipes work without an engine-specific provider.",
            "Discovered exports, imports, function boundaries, strings and possible RTTI names are evidence only. Native calling conventions, field layouts, player roots and game-thread scheduling are not inferred.",
            "Memory reads and writes require a persistent recipe that you have verified. Writes use the existing broker and verify read-back; they do not invoke engine setters or preserve unknown engine invariants.",
            "Build checks bind the selected executable only. Recipes rooted in other DLLs need separate revalidation when those files or their layouts change.",
            "No external game SDK, mod loader, injected runtime or game-folder installation is required for the general memory route."
        } : new List<string>(isaac.Notes)
        {
            "The general native API stays available for anything else: game.Read<T>/game.Set<T> with verified memory recipes, saved Custom helper recipes under game.Recipes, and the static catalog in the helper inspector."
        };
        if (isaac is null && IsaacRebirthBuild.LooksLikeIsaac(binary))
            notes.Insert(0, "This looks like The Binding of Isaac, but not the analyzed Rebirth build (Steam build " + IsaacRebirthBuild.SteamBuild +
                ", SHA-256 " + IsaacRebirthBuild.Sha256[..12] + "…). Its memory layout differs, so game.Player is not generated; use verified memory recipes.");
        var groups = RecipeGroups(profile.Helpers, prefix, notes);
        // Live reflection is an x64, C#-emitter feature; other engines keep byte-identical generated source.
        bool unreal = project?.Engine == "Unreal Engine" && isaac is null && !RustHelperEmitter.Enabled && binary.Architecture == NativeArchitecture.X64;
        // The experimental Rust emitter does not emit these generated resource classes yet.
        // Its starter and index use the shared catalog's exact lookups instead.
        var namedResources = project is null || RustHelperEmitter.Enabled ? null : EngineProjectResourceGenerator.Create(prefix, project,
            groups.Select(group => group.Definition.ClassName).Concat([prefix + "Game", prefix + "__BuildBoundApi", prefix + "__Memory", prefix + "__Recipes"]), cancellation);
        int values = groups.Sum(group => group.Definition.Fields.Count);
        var index = new List<RuntimeMemberIndex>();
        void AddApi(string name, string signature, string reason, string? owner = null, string? receiver = null)
        {
            string path = receiver ?? "game";
            int position = signature.IndexOf(name + "(", StringComparison.Ordinal);
            if (position < 0) position = signature.IndexOf(name + "<", StringComparison.Ordinal);
            index.Add(new(owner ?? prefix + "Game", name, signature, true, reason, binary.Module, Kind: "Method",
                HelperSignature: position < 0 ? signature : signature.Insert(position, path + "."), HelperName: path + "." + name));
        }
        AddApi("Describe", "string Describe()", "Offline summary of static evidence and available recipe access.");
        AddApi("GetCatalogJson", "string GetCatalogJson()", "Reads this helper's embedded static discovery catalog without attaching to a process.");
        AddApi("CheckTarget", "NativeTargetInfo CheckTarget()", "Verifies this executable build and the current attachment before any memory operation.");
        AddApi("Read", "T Read<T>(AddressRecipe recipe) where T : struct", "Reads a verified persistent numeric recipe through the current broker. " + RecipeLimit);
        AddApi("Set", "T Set<T>(AddressRecipe recipe, T value) where T : struct", "Writes a verified persistent numeric recipe and checks read-back. " + RecipeLimit);
        AddApi("FindDataExports", "IReadOnlyList<NativeDataExport> FindDataExports(string query = \"\", int offset = 0, int count = 50)", "Searches this executable's readable data exports offline. Each result includes its section and write permission.");
        AddApi("AllDataExports", "IReadOnlyList<NativeDataExport> AllDataExports(string query = \"\")", "Returns every readable data export matching query without manual pagination.");
        AddApi("ForEachDataExport", "IterationResult<NativeDataExport> ForEachDataExport(Action<NativeDataExport> action, string query = \"\", bool continueOnError = false)", "Iterates every matching data export and returns a composable result.");
        AddApi("ReadDataExport", "T ReadDataExport<T>(string name) where T : struct", "Reads a named data export from the matching executable. Supply its confirmed numeric type.");
        AddApi("SetDataExport", "T SetDataExport<T>(string name, T value) where T : struct", "Writes a named data export in a writable section and checks read-back. Confirm the exported variable's type and size first.");
        foreach (var group in groups)
        {
            cancellation.ThrowIfCancellationRequested();
            string receiver = "game.Recipes." + group.Property;
            AddApi("InspectAll", "void InspectAll()", RecipeLimit, group.Definition.ClassName, receiver);
            foreach (var field in group.Definition.Fields)
            {
                string type = TypeName(field.ValueKind);
                AddApi("Read" + field.Name, $"{type} Read{field.Name}()", RecipeLimit, group.Definition.ClassName, receiver);
                AddApi("Set" + field.Name, $"{type} Set{field.Name}({type} value)", RecipeLimit, group.Definition.ClassName, receiver);
                AddApi("Add" + field.Name, $"{type} Add{field.Name}({type} amount)", RecipeLimit, group.Definition.ClassName, receiver);
                AddApi("Toggle" + field.Name, $"{type} Toggle{field.Name}({type} offValue, {type} onValue)", RecipeLimit, group.Definition.ClassName, receiver);
                AddApi("Freeze" + field.Name, $"Task Freeze{field.Name}({type} value, int intervalMs = 100)", RecipeLimit, group.Definition.ClassName, receiver);
            }
        }
        if (isaac is not null) index.AddRange(isaac.Members);
        int callableMethods = index.Count(entry => entry.Kind == "Method");
        int discoveries = 0;
        bool truncated = false;
        if (project is not null)
        {
            notes.Add($"{project.Engine} project contains {project.Entries.Count:N0} indexed resources. " +
                (namedResources is null ? "Browse them with game.Project.Find()." : "Type game.Resources. for named shortcuts or search with game.Project.Find()."));
            notes.AddRange(project.Notes);
            AddApi("Find", "IReadOnlyList<EngineProjectEntry> Find(string query = \"\", string? kind = null, int offset = 0, int count = 50)",
                "Search the embedded project by name, path, kind and ID. Space-separated terms must all match; id:12 matches an exact asset ID.", nameof(EngineProjectCatalog), "game.Project");
            AddApi("GetByName", "EngineProjectEntry GetByName(string kind, string name)",
                "Get a resource by kind and exact name. Use GetByLocation when names repeat in different folders.", nameof(EngineProjectCatalog), "game.Project");
            AddApi("GetById", "EngineProjectEntry GetById(string kind, int id)",
                "Get an exact asset ID within its resource kind. Asset IDs do not identify live instances.", nameof(EngineProjectCatalog), "game.Project");
            AddApi("GetByLocation", "EngineProjectEntry GetByLocation(string location)",
                "Get the exact packaged resource location, including container provenance and import/remap suffixes.", nameof(EngineProjectCatalog), "game.Project");
            AddApi("GetByResourcePath", "EngineProjectEntry GetByResourcePath(string resourcePath)",
                "Get a resource by its exact engine path. Duplicate paths in different archives require GetByLocation; mount precedence is not guessed.", nameof(EngineProjectCatalog), "game.Project");
            AddApi("All", "IReadOnlyList<EngineProjectEntry> All(string? kind = null, string query = \"\")",
                "Returns every indexed resource matching optional kind and query without manual pagination.", nameof(EngineProjectCatalog), "game.Project");
            AddApi("ForEach", "IReadOnlyList<EngineProjectEntry> ForEach(Action<EngineProjectEntry, int> action, string? kind = null, string query = \"\")",
                "Iterates every matching resource in the catalog and returns all visited entries.", nameof(EngineProjectCatalog), "game.Project");
            AddApi("SelectEntries", "IReadOnlyList<TResult> SelectEntries<TResult>(Func<EngineProjectEntry, TResult> selector, string? kind = null, string query = \"\")",
                "Projects every matching catalog resource into a custom result list.", nameof(EngineProjectCatalog), "game.Project");
            AddApi("WhereEntries", "IReadOnlyList<EngineProjectEntry> WhereEntries(Func<EngineProjectEntry, bool> predicate, string? kind = null)",
                "Filters catalog resources with any custom predicate.", nameof(EngineProjectCatalog), "game.Project");
            callableMethods += 9;
            index.Add(new(nameof(EngineProjectCatalog), "Kinds", "IReadOnlyList<EngineProjectKind> Kinds", true,
                "Lists resource categories and counts for use with Find's kind filter.", binary.Module, Kind: "Property",
                HelperSignature: "game.Project.Kinds", HelperName: "game.Project.Kinds"));
            var resourceBindings = namedResources?.Bindings.ToDictionary(binding => binding.Index);
            for (int resourceIndex = 0; resourceIndex < project.Entries.Count; resourceIndex++)
            {
                cancellation.ThrowIfCancellationRequested();
                var entry = project.Entries[resourceIndex];
                string expression = resourceBindings is null ? $"game.Project.GetByLocation({Literal(entry.Location)})" : resourceBindings[resourceIndex].Expression;
                index.Add(new(project.Engine + " " + entry.Kind, entry.Name, entry.Location, true,
                    "Offline project resource" + (entry.Id is int id ? $" with {entry.Kind} ID {id}. Use .RequireId() to get its numeric asset ID; this is not a live instance ID." : ". Use .ResourcePath for the engine path, or .Location for the packaged record.") +
                    (entry.EnginePath is { } enginePath ? " Engine path: " + enginePath + "." : ""),
                    binary.Module, Kind: "ProjectResource", HelperSignature: expression, HelperName: expression,
                    HelperType: typeof(EngineProjectEntry).FullName));
                discoveries++;
            }
        }
        if (unreal)
        {
            notes.Add("game.Unreal reads the running game's own reflection data after attaching: find objects by class, then read and write properties by name " +
                "(game.Unreal.Player.Get<float>(\"Health\")). It adapts to UE 4.23–5.x layouts; nothing is injected. Writes change memory only and do not run engine setters or replication.");
            const string unrealOwner = nameof(UnrealGame), objectOwner = nameof(UnrealObject);
            AddApi("Describe", "UnrealSummary Describe()", "Discovers the engine layout (name pool, object array, property format) and reports the live object count.", unrealOwner, "game.Unreal");
            AddApi("FindObjects", "IReadOnlyList<UnrealObject> FindObjects(string className, string? nameContains = null, int offset = 0, int count = 50, bool includeDefaults = false)",
                "Live objects whose class is or derives from className, e.g. \"PlayerController\" or a Blueprint class such as \"BP_Enemy_C\". Class defaults are skipped.", unrealOwner, "game.Unreal");
            AddApi("AllObjects", "IReadOnlyList<UnrealObject> AllObjects(string className, string? nameContains = null, bool includeDefaults = false, int maxCount = 50000)",
                "Auto-paginates every live object matching className and optional nameContains.", unrealOwner, "game.Unreal");
            AddApi("ForEachObject", "IterationResult<UnrealObject> ForEachObject(string className, Action<UnrealObject, int> action, string? nameContains = null, bool includeDefaults = false, bool continueOnError = false, int maxCount = 50000)",
                "Iterates every live object of className and runs your action, returning a composable IterationResult.", unrealOwner, "game.Unreal");
            AddApi("SelectObjects", "IterationResult<TResult> SelectObjects<TResult>(string className, Func<UnrealObject, TResult> selector, string? nameContains = null, bool includeDefaults = false, Func<UnrealObject, bool>? where = null, bool continueOnError = false, int maxCount = 50000)",
                "Collects and transforms every live object of className into a composable result.", unrealOwner, "game.Unreal");
            AddApi("FindObject", "UnrealObject? FindObject(string className, string? nameContains = null)", "The first live object of a class, or null.", unrealOwner, "game.Unreal");
            AddApi("GetObject", "UnrealObject GetObject(string nameOrPath, string? className = null)", "One object by exact name or full path name.", unrealOwner, "game.Unreal");
            AddApi("Properties", "IReadOnlyList<UnrealPropertyInfo> Properties(string className)", "Reflected properties of a loaded class or struct, including inherited ones.", unrealOwner, "game.Unreal");
            foreach (var (member, type) in new[] { ("Player", "UnrealObject? Player"), ("PlayerController", "UnrealObject? PlayerController") })
                index.Add(new(unrealOwner, member, type, true, member == "Player" ? "The pawn or character the local player controls (PlayerController.AcknowledgedPawn), or null before a world loads."
                    : "The local player's controller (LocalPlayer.PlayerController), or null before a world loads.", binary.Module, Kind: "Property",
                    HelperSignature: $"{type.Split(' ')[0]} game.Unreal.{member} {{ get; }}", HelperName: "game.Unreal." + member, HelperType: typeof(UnrealObject).FullName));
            AddApi("Get", "T Get<T>(string path) where T : struct", "Reads a numeric, enum or bool property by name: Health, Stats.Health or Inventory[2].", objectOwner, "game.Unreal.Player");
            AddApi("Set", "T Set<T>(string path, T value) where T : struct", "Writes a numeric, enum or bool property and returns the value read back.", objectOwner, "game.Unreal.Player");
            AddApi("Add", "T Add<T>(string path, T amount) where T : struct", "Adds to a numeric property and returns the new value.", objectOwner, "game.Unreal.Player");
            AddApi("Freeze", "Task Freeze<T>(string path, T value, int intervalMs = 100) where T : struct", "Keeps writing a value until the script stops.", objectOwner, "game.Unreal.Player");
            AddApi("GetText", "string GetText(string path)", "Reads any supported property as text, including names, strings, object paths and array counts.", objectOwner, "game.Unreal.Player");
            AddApi("GetObject", "UnrealObject? GetObject(string path)", "Follows an object reference property, e.g. Controller or Weapon.", objectOwner, "game.Unreal.Player");
            AddApi("Count", "int Count(string path)", "The element count of a TArray property.", objectOwner, "game.Unreal.Player");
            AddApi("ReadArray", "IReadOnlyList<T> ReadArray<T>(string arrayPath, int maxElements = 4096) where T : struct", "Reads all scalar/enum/bool elements of a TArray property.", objectOwner, "game.Unreal.Player");
            AddApi("ReadObjectArray", "IReadOnlyList<UnrealObject> ReadObjectArray(string arrayPath, int maxElements = 4096, bool includeNulls = false)", "Reads all object references in a TArray property.", objectOwner, "game.Unreal.Player");
            AddApi("ForEachElement", "IterationResult<UnrealValue> ForEachElement(string arrayPath, Action<int, UnrealValue> action, int maxElements = 4096, bool continueOnError = false)", "Iterates every element of a TArray property by index.", objectOwner, "game.Unreal.Player");
            AddApi("Properties", "IReadOnlyList<UnrealPropertyInfo> Properties()", "This object's reflected properties with types and offsets.", objectOwner, "game.Unreal.Player");
            AddApi("IsA", "bool IsA(string className)", "True when the object's class is, or derives from, className.", objectOwner, "game.Unreal.Player");
            AddApi("AddressOf", "ulong AddressOf(string path)", "The property's current address, e.g. for a memory control. It changes when the object is recreated.", objectOwner, "game.Unreal.Player");
            callableMethods += 21;
        }
        var exportTable = new NativeExportTable(binary.Module, binary.ImageSize,
            binary.Sections.Select(s => new NativeExportTable.Section(s.Name, s.Rva, s.VirtualSize, s.RawSize, s.Readable, s.Writable, s.Executable)).ToArray(),
            binary.Exports.Select(e => new NativeExportTable.Symbol(e.Name, e.Rva, e.Forwarder)).ToArray());
        foreach (var data in exportTable.DataExports())
        {
            cancellation.ThrowIfCancellationRequested();
            if (discoveries >= MaximumCatalogEntries) { truncated = true; break; }
            string name = Literal(data.Name);
            string permissions = data.Writable ? "read/write" : "read-only";
            string reason = $"Use the confirmed scalar type for T. The section and next export allow an access of at most {data.MaxScalarBytes} bytes.";
            if (data.Writable) reason += $" Write with game.SetDataExport<T>({name}, value).";
            index.Add(new("Native data exports", data.Name, $"{data.Section} {permissions}, RVA 0x{data.Rva:X8}", true, reason,
                binary.Module, Kind: "DataExport", HelperSignature: $"game.ReadDataExport<T>({name})", HelperType: typeof(NativeDataExport).FullName));
            discoveries++;
        }
        void Evidence(string type, string name, string signature, string kind, string reason, uint rva)
        {
            cancellation.ThrowIfCancellationRequested();
            if (discoveries >= MaximumCatalogEntries) { truncated = true; return; }
            discoveries++;
            index.Add(new(type, name, signature, false, reason + $" RVA 0x{rva:X8}.", binary.Module, Kind: kind));
        }
        foreach (var section in binary.Sections)
            Evidence(binary.Module, section.Name, $"RVA 0x{section.Rva:X8}; {section.VirtualSize:N0} virtual bytes; read={section.Readable}, write={section.Writable}, execute={section.Executable}",
                "NativeSection", "PE section description; not a value mapping", section.Rva);
        foreach (var export in binary.Exports)
            Evidence(binary.Module, export.Name, $"Export ordinal {export.Ordinal}" + (export.Forwarder is null ? "" : "; forwarded to " + export.Forwarder),
                "NativeExport", "Export identity only; data type or function ABI has not been qualified", export.Rva);
        foreach (var import in binary.Imports)
            Evidence(import.Module, import.Name, "Imported symbol; IAT entry", "NativeImport", "Import dependency only; not a game method or field", import.IatRva);
        // Named type evidence and strings are usually more useful than thousands of anonymous unwind entries.
        var indexedNames = (binary.TypeNames ?? []).Select(value => value.Text).ToHashSet(StringComparer.Ordinal);
        bool IsTypeLiteral(NativeString value) => indexedNames.Contains(value.Text) || LooksLikeTypeName(value.Text, binary.TypeNames is null);
        foreach (var value in (binary.TypeNames ?? []).Concat(binary.Strings.Where(IsTypeLiteral)).DistinctBy(value => value.Text))
            Evidence("Possible native RTTI", value.Text, value.Encoding + " string", "NativeType", "Possible compiler RTTI name; no object layout or instance path is established", value.Rva);
        foreach (var value in binary.Strings.Where(value => !IsTypeLiteral(value)))
            Evidence("Native strings", value.Text, value.Encoding + " string", "NativeString", "Literal text only; it does not identify a live game value", value.Rva);
        foreach (var function in binary.Functions)
            Evidence(binary.Module, function.Name, $"{function.Source}; {function.Size:N0} bytes", "NativeFunction", "Static function boundary only; arguments, return type and game-thread requirements are unqualified", function.Rva);
        if (truncated) notes.Add($"The helper inspector includes the first {MaximumCatalogEntries:N0} discovered entries. The embedded catalog retains the bounded PE recovery result; recovery warnings describe any earlier limits.");
        if (values == 0 && isaac is null) notes.Add("No named native recipes are saved yet. Create them under Advanced → Custom helper recipes, then create the helper DLL again; or pass a verified AddressRecipe to game.Read<T>/Set<T>.");
        string summary = (isaac is null ? $"General native helper for {profile.DisplayName}: " : $"{IsaacRebirthHelper.Summary} with the general native helper for {profile.DisplayName}: ") +
            $"{binary.Architecture}, {binary.Sections.Count} sections, " +
            $"{binary.Exports.Count} exports, {binary.Imports.Count} imports, {binary.Functions.Count} function boundaries, {binary.Strings.Count} strings, " +
            $"{values} named memory recipes." + (isaac is null ? " No automatic player mapping or native function calls are available." :
            " game.Player, game.Items and game.Floor use the analyzed layouts; no native function calls are made.");
        if (project is not null) summary += $" {project.Engine}: {project.Entries.Count:N0} indexed project resources.";
        if (unreal) summary += " game.Unreal provides live objects and properties by name after attaching.";
        var catalog = new
        {
            SchemaVersion = 1, Provider = "GeneralNative", binary.Module, binary.Sha256, binary.Architecture, binary.ImageBase, binary.ImageSize,
            binary.EntryPointRva, binary.Sections, binary.Imports, binary.Exports, binary.Functions, binary.Strings, binary.TypeNames,
            Project = project is null ? null : new { project.Engine, Count = project.Entries.Count, Resource = EngineProjectCatalog.ResourceName },
            Recipes = groups.Select(group => new { group.Property, group.Definition.Fields }), Notes = notes
        };
        var resources = new Dictionary<string, byte[]> { [CatalogResourceName] = JsonSerializer.SerializeToUtf8Bytes(catalog, JsonDefaults.Options) };
        if (project is not null) resources.Add(EngineProjectCatalog.ResourceName, JsonSerializer.SerializeToUtf8Bytes(project, JsonDefaults.Options));
        return new(profile.DisplayName, prefix, binary.Module, "NativeCatalog", null, [], [], notes)
        {
            PlayerValueCount = isaac?.PlayerValueCount ?? 0, RootValueCount = values, MethodCount = callableMethods, CollectionCount = 0,
            PlayerPathOverride = isaac?.PlayerPath ?? "No automatic player mapping; use verified memory recipes.",
            AccessInstructions = isaac?.AccessInstructions ?? "Attach to the executable build used for generation. Use verified module, pointer or signature recipes through the existing memory broker; no game SDK, mod loader or installation is needed. Native symbols in the catalog are not callable game APIs.",
            SourceOverride = Source(prefix, binary, groups, summary, namedResources, isaac, unreal),
            StarterOverride = isaac is null ? Starter(prefix, groups, project, namedResources, unreal) : IsaacRebirthHelper.Starter(prefix, RecipeExample(groups)),
            RustProvider = "Native", RustProviderData = new RustNativePlanData(new(binary.Module, binary.Sha256, binary.Architecture == NativeArchitecture.X64 ? 8 : 4, binary.ImageSize, summary), groups.Select(group => new RustNativeRecipeData(group.Property, group.Definition)).ToArray()),
            MemberIndexJson = JsonSerializer.Serialize(index, JsonDefaults.Options),
            EmbeddedResources = resources,
            ReadmeOverride = summary + "\n\n" + (isaac?.Readme ?? "") +
                $"Use var game = new {prefix}Game(Api). Describe() and GetCatalogJson() read the generated artifact without touching the game.\n" +
                "CheckTarget() verifies the exact executable hash, architecture and loaded image identity. Every recipe resolve/read/write verifies this binding and rejects a changed attachment.\n" +
                "Use game.Read<int>(verifiedRecipe) or game.Set<int>(verifiedRecipe, value). Supported numeric types are signed/unsigned 8/16/32/64-bit integers, float and double.\n" +
                "Recipes must use a module offset, pointer chain, signature or relative signature pointer chain. Absolute session addresses and invalid numeric values are rejected.\n" +
                string.Join("\n", groups.Select(group => $"Saved recipe group: game.Recipes.{group.Property} ({group.Definition.Fields.Count} values).")) + "\n" +
                "Saved groups provide typed Read/Set/Add/Toggle/Freeze methods and InspectAll(). Freeze stops on cancellation and leaves the last value in place. Change saved recipes under Custom helper recipes and regenerate to update the DLL.\n" +
                "A matching executable does not validate your chosen memory address, value semantics or dependent DLL builds. No atomic snapshot, engine setter or game-thread callback is implied.\n" +
                "The embedded catalog includes PE sections, imports, exports, available function boundaries and bounded string discovery. The helper inspector marks all such discoveries unavailable for invocation.\n" +
                ProjectReadme(project, namedResources) + (unreal ? UnrealReadme : "") +
                "Generation requires no running game. Source, symbols, member index and the embedded catalog travel with the portable helper artifact.\n\n" + string.Join("\n", notes) + "\n"
        };
    }

    private static IReadOnlyList<RecipeGroup> RecipeGroups(IReadOnlyList<TrainerHelperDefinition>? helpers, string prefix, List<string> notes)
    {
        if (helpers is null || helpers.Count > MaximumRecipeGroups)
            throw new ArgumentException($"A general native helper supports up to {MaximumRecipeGroups} saved recipe groups.");
        var groups = new List<RecipeGroup>();
        var names = new HashSet<string>(StringComparer.Ordinal) { prefix + "__Recipes" };
        var ids = new HashSet<Guid>();
        foreach (var helper in helpers)
        {
            if (helper is null || helper.Fields is null) throw new ArgumentException("A saved helper recipe group is invalid.");
            if (!ids.Add(helper.Id)) throw new ArgumentException("Saved helper recipe groups need distinct identities.");
            // Do not route old CLR definitions into the native broker after changing a project's target.
            int managed = helper.Fields.Count(field => field?.Managed is not null);
            if (managed > 0) notes.Add($"Skipped {managed} managed field recipes from {helper.ClassName}; this is a native executable.");
            var native = helper with { Fields = helper.Fields.Where(field => field?.Managed is null).ToList() };
            TrainerHelperGenerator.Validate(native);
            if (native.Fields.Count == 0) continue;
            string property = native.ClassName;
            for (int suffix = 2; !names.Add(property); suffix++) property = native.ClassName + suffix;
            string className = prefix + "__Recipe" + groups.Count;
            var generated = native with { ClassName = className };
            TrainerHelperGenerator.Validate(generated);
            groups.Add(new(property, generated));
        }
        return groups;
    }

    private static string Source(string prefix, NativeBinarySnapshot binary, IReadOnlyList<RecipeGroup> groups, string summary,
        EngineProjectResourceGenerator.Plan? resources, IsaacRebirthHelper.Extension? isaac, bool unreal)
    {
        string source = Source(prefix, binary, groups, summary, resources, unreal);
        if (isaac is null) return source;
        // Insert the Isaac members into the generated game class; other games keep byte-identical source.
        string recipes = prefix + "__Recipes";
        source = InsertAfterLine(source, $"Recipes = new {recipes}(_api);", isaac.Constructor);
        source = InsertAfterLine(source, $"public {recipes} Recipes {{ get; }}", isaac.GameMembers);
        return source + isaac.Types;

        static string InsertAfterLine(string text, string anchor, string insertion)
        {
            int position = text.IndexOf(anchor, StringComparison.Ordinal);
            if (position < 0 || text.IndexOf(anchor, position + anchor.Length, StringComparison.Ordinal) >= 0)
                throw new InvalidOperationException("The general native game class changed; update the Isaac helper integration.");
            int end = text.IndexOf('\n', position);
            return text.Insert(end + 1, insertion);
        }
    }

    private static string? RecipeExample(IReadOnlyList<RecipeGroup> groups) =>
        groups.FirstOrDefault() is { } group && group.Definition.Fields.FirstOrDefault() is { } field
            ? $"// Log(game.Recipes.{group.Property}.Read{field.Name}()); // A saved memory recipe; verify it before use."
            : null;

    private static string Source(string prefix, NativeBinarySnapshot binary, IReadOnlyList<RecipeGroup> groups, string summary, EngineProjectResourceGenerator.Plan? resources, bool unreal)
    {
        string unrealMember = unreal ? $$"""
                private global::TrainerStudio.Core.UnrealGame? _unreal;
                /// <summary>Live Unreal objects and properties by reflection name after attaching, e.g. game.Unreal.Player.Get&lt;float&gt;("Health").</summary>
                public global::TrainerStudio.Core.UnrealGame Unreal => _unreal ??= new global::TrainerStudio.Core.UnrealGame(_api, {{Literal(binary.Module)}}, {{Literal(binary.Sha256)}});

            """ : "";
        // The live layer verifies the build itself (once per attachment) and re-validates every object.
        string unrealForward = unreal ? """
                public global::TrainerStudio.Core.UnrealResult Unreal(global::TrainerStudio.Core.UnrealRequest request) { Cancellation.ThrowIfCancellationRequested(); return _inner.Unreal(request); }

            """ : "";
        string guard = prefix + "__BuildBoundApi", memory = prefix + "__Memory", recipes = prefix + "__Recipes";
        var code = new StringBuilder($$"""
            // <auto-generated> General native helper. Static symbols are evidence, not callable native APIs.
            #nullable enable
            using TrainerStudio.Core;

            /// <summary>Engine-independent catalog and explicit numeric memory recipe access.</summary>
            public sealed class {{prefix}}Game : global::TrainerStudio.Core.NativeCatalogGame
            {
                private readonly {{guard}} _api;
                private readonly {{memory}} _memory;
                public {{prefix}}Game(ITrainerScriptApi api) : base(typeof({{prefix}}Game))
                {
                    _api = {{guard}}.Bind(api);
                    _memory = new {{memory}}(_api);
                    Recipes = new {{recipes}}(_api);
                }
                public {{recipes}} Recipes { get; }
            {{(resources is null ? "" : $"    private {resources.TypeName}? _resources;\n    /// <summary>Named resources grouped by kind, available offline. Resource IDs are not live instance handles.</summary>\n    public {resources.TypeName} Resources => _resources ??= new {resources.TypeName}(Project);\n")}}{{unrealMember}}
                /// <summary>Offline description of this generated helper.</summary>
                public string Describe() => {{Literal(summary)}};
                /// <summary>Reads the embedded static discovery catalog; no target access occurs.</summary>
                public string GetCatalogJson()
                {
                    using var stream = typeof({{prefix}}Game).Assembly.GetManifestResourceStream({{Literal(CatalogResourceName)}})
                        ?? throw new global::System.IO.InvalidDataException("The helper's static catalog is missing.");
                    using var reader = new global::System.IO.StreamReader(stream, global::System.Text.Encoding.UTF8);
                    return reader.ReadToEnd();
                }
                /// <summary>Verifies this executable build and binds this helper instance to its attachment.</summary>
                public NativeTargetInfo CheckTarget() => _api.Verify();
                /// <summary>Reads a verified persistent numeric recipe. Does not discover its meaning.</summary>
                public override T Read<T>(AddressRecipe recipe) => _memory.Read<T>(recipe);
                /// <summary>Writes a verified numeric recipe and verifies read-back; no engine setter is invoked.</summary>
                public override T Set<T>(AddressRecipe recipe, T value) => _memory.Set(recipe, value);
            }

            /// <summary>Saved native recipe groups, regenerated from this project's Custom helper recipes.</summary>
            public sealed class {{recipes}}
            {
                internal {{recipes}}(ITrainerScriptApi api)
                {
            """);
        foreach (var group in groups) code.AppendLine($"        {group.Property} = new {group.Definition.ClassName}(api);");
        code.AppendLine("    }");
        foreach (var group in groups) code.AppendLine($"    public {group.Definition.ClassName} {group.Property} {{ get; }}");
        code.AppendLine("}");
        code.AppendLine($$"""
            internal sealed class {{guard}} : ITrainerScriptApi
            {
                private readonly ITrainerScriptApi _inner;
                private NativeTargetInfo? _target;
                private {{guard}}(ITrainerScriptApi api) => _inner = api ?? throw new global::System.ArgumentNullException(nameof(api));
                internal static {{guard}} Bind(ITrainerScriptApi api) => api as {{guard}} ?? new {{guard}}(api);
                public global::System.Threading.CancellationToken Cancellation => _inner.Cancellation;
                internal NativeTargetInfo Verify()
                {
                    Cancellation.ThrowIfCancellationRequested();
                    var target = _inner.NativeTarget(new NativeTargetRequest({{Literal(binary.Module)}}, {{Literal(binary.Sha256)}}) { ExpectedPointerSize = {{(binary.Architecture == NativeArchitecture.X64 ? 8 : 4)}} });
                    Cancellation.ThrowIfCancellationRequested();
                    if (target.PointerSize != {{(binary.Architecture == NativeArchitecture.X64 ? 8 : 4)}} || target.ImageSize != {{binary.ImageSize}}U ||
                        target.BaseAddress == 0 || target.SessionId == global::System.Guid.Empty || target.ProcessId <= 0)
                        throw new global::System.InvalidOperationException("The broker returned a different native target identity.");
                    if (_target is not null && _target != target)
                        throw new global::System.InvalidOperationException("This helper belongs to an earlier game attachment. Start the script again.");
                    _target = target;
                    return target;
                }
                public ulong Resolve(AddressRecipe recipe) { Verify(); return _inner.Resolve(recipe); }
                public T Read<T>(ulong address) where T : struct { Verify(); return _inner.Read<T>(address); }
                public void Write<T>(ulong address, T value) where T : struct { Verify(); _inner.Write(address, value); }
                public void Log(object? value) => _inner.Log(value);
                public void ReportState(string key, string label, string value, string? subject = null) => _inner.ReportState(key, label, value, subject);
                public global::System.Threading.Tasks.Task Delay(int milliseconds) { Cancellation.ThrowIfCancellationRequested(); return _inner.Delay(milliseconds); }
            {{unrealForward}}}
            """);
        var memoryDefinition = new TrainerHelperDefinition { Id = new Guid("a0491db6-795e-4c26-8e94-f6d398ce10c8"), ClassName = memory };
        code.AppendLine(GuardedSource(memoryDefinition, guard, generic: true));
        foreach (var group in groups) code.AppendLine(GuardedSource(group.Definition, guard, generic: false));
        if (resources is not null) code.AppendLine(resources.Source);
        return code.ToString();
    }

    private static string GuardedSource(TrainerHelperDefinition definition, string guard, bool generic)
    {
        string source = TrainerHelperGenerator.GenerateSource(definition, generic);
        // The generated public recipe type must retain its build guard even when constructed directly.
        const string constructor = "_api = api ?? throw new global::System.ArgumentNullException(nameof(api));";
        if (!source.Contains(constructor, StringComparison.Ordinal))
            throw new InvalidOperationException("The numeric helper constructor changed; update the native build guard integration.");
        return source.Replace(constructor, $"_api = {guard}.Bind(api);", StringComparison.Ordinal);
    }

    private static string Starter(string prefix, IReadOnlyList<RecipeGroup> groups, EngineProjectCatalog? project, EngineProjectResourceGenerator.Plan? resources, bool unreal = false)
    {
        if (project is not null) return ProjectStarter(prefix, groups, project, resources) + (unreal ? UnrealStarter : "");
        var script = new StringBuilder($$"""
            // General native helper. This starter only describes the generated catalog.
            // Attach to the matching game before reading or writing verified recipes.
            Cancellation.ThrowIfCancellationRequested();
            var game = new {{prefix}}Game(Api);
            Log(game.Describe());
            // foreach (var data in game.FindDataExports()) Log(data.Name); // Search exported data before attaching.
            // game.ReadDataExport<int>("exact export name") reads a variable whose numeric type you have confirmed.
            // Log(game.CheckTarget()); // Checks the attached executable build.
            // Type game. to explore the generic API and game.Recipes. for saved named values.
            // game.Read<int>(verifiedRecipe) reads a numeric module/pointer/signature recipe.
            // game.Set<int>(verifiedRecipe, value) writes it and verifies read-back.
            // Create named mappings under Advanced → Custom helper recipes, then regenerate.
            """);
        if (groups.FirstOrDefault() is { } group && group.Definition.Fields.FirstOrDefault() is { } field)
            script.AppendLine().AppendLine($"// Log(game.Recipes.{group.Property}.Read{field.Name}()); // Verify this mapping before use.");
        return script.AppendLine().ToString();
    }

    private static string ProjectStarter(string prefix, IReadOnlyList<RecipeGroup> groups, EngineProjectCatalog project, EngineProjectResourceGenerator.Plan? resources)
    {
        var script = new StringBuilder($$"""
            // {{project.Engine}} helper: this starter reads the generated project catalog only.
            // Choose Run offline to explore this catalog with the game closed; Run is for live game operations.
            Cancellation.ThrowIfCancellationRequested();
            var game = new {{prefix}}Game(Api);
            Log(game.Describe());
            foreach (var kind in game.Project.Kinds) Log(kind.Kind + ": " + kind.Count);

            // Search by name, path or kind. Change the query and page offset to explore.
            """);
        var sample = project.Entries.OrderBy(entry => project.Engine == "GameMaker" ? entry.Kind == "Object" ? 0 : entry.Kind == "Room" ? 1 : 2 : entry.Kind == "Scene" ? 0 : entry.Kind == "Script" ? 1 : 2)
            .ThenBy(entry => entry.Location, StringComparer.Ordinal).FirstOrDefault();
        script.AppendLine().AppendLine($"foreach (var entry in game.Project.Find(kind: {(sample is null ? "null" : Literal(sample.Kind))}, count: 10))")
            .AppendLine("    Log(entry.Kind + \"  \" + entry.Name + \"  \" + entry.ResourcePath + (entry.Id is int id ? \"  ID \" + id : \"\"));");
        if (sample is not null)
        {
            string expression = resources?.Bindings.First(binding => ReferenceEquals(binding.Entry, sample)).Expression
                ?? $"game.Project.GetByLocation({Literal(sample.Location)})";
            script.AppendLine().AppendLine(resources is null ? "// Retrieve one exact resource." : "// Type game.Resources. to choose a category, then a named resource.")
                .AppendLine($"var selected = {expression};");
            if (project.Engine == "Godot")
                script.AppendLine("string resourcePath = selected.ResourcePath; // res:// path, without an import/remap suffix.")
                    .AppendLine("Log(resourcePath);")
                    .AppendLine("// The path identifies a packaged resource. Loading scenes or changing nodes needs a game-specific runtime.");
            else if (sample.Id.HasValue)
                script.AppendLine("int resourceId = selected.RequireId(); // ID within this resource kind.")
                    .AppendLine("Log(selected.Kind + \" asset ID: \" + resourceId);")
                    .AppendLine("// Use this ID only in a mapping or game API that expects this asset kind; it is not a live instance ID.");
            else script.AppendLine("Log(selected.ResourcePath); // Engine path when known; otherwise the captured location.")
                .AppendLine("Log(selected.Location);     // Preserves the source archive or loose-file location.");
        }
        else script.AppendLine().AppendLine("// No readable project resources were indexed. Check the helper notes for encrypted or unsupported data.");
        script.AppendLine().AppendLine("// To change live values: use Memory scanner, save a verified mapping under")
            .AppendLine("// Advanced → Custom helper recipes, then choose Create helper DLL again.")
            .AppendLine("// Attach to the matching game and type game.Recipes. for named Read/Set/Add/Toggle/Freeze methods.");
        if (groups.FirstOrDefault() is { } group && group.Definition.Fields.FirstOrDefault() is { } field)
            script.AppendLine($"// Log(game.Recipes.{group.Property}.Read{field.Name}()); // Read this saved mapping after attaching.");
        return script.ToString();
    }

    private const string UnrealStarter = """

        // ---- Live Unreal objects: attach to the running game, then choose Run (not Run offline) ----
        // var player = game.Unreal.Player;                  // the pawn or character you control (null in menus)
        // Log(player);                                      // class and full path
        // foreach (var property in player!.Properties()) Log($"{property.Owner}.{property.Name}: {property.Type}");
        // float health = player.Get<float>("Health");       // use a name from Properties(); paths like Stats.Health work
        // player.Set("Health", 100f);                       // writes memory and reads the value back
        // await player.Freeze("Health", 100f);              // keeps it there until you press Stop
        // foreach (var enemy in game.Unreal.FindObjects("Character")) Log(enemy.PathName);
        // var weapon = player.GetObject("CurrentWeapon");   // follow object references by name
        """;

    private const string UnrealReadme = "Unreal live objects (after attaching):\n" +
        "game.Unreal.Player is the pawn the local player controls; game.Unreal.PlayerController is its controller. game.Unreal.FindObjects(\"ClassName\") lists live objects of a class or any subclass, including Blueprint classes (names end in _C).\n" +
        "On an object, Properties() lists reflected fields with types and offsets. Get<T>(path), Set(path, value), Add, Freeze, GetText, GetObject and Count use those names; paths can step into structs and object references (Stats.Health, Controller.Pawn) and index arrays (Inventory[2]).\n" +
        "The first call discovers the engine's name pool, object array and property layout from the running process (UE 4.23–5.x). Each call re-checks that the object still exists. Writes change memory directly; they do not call setters, replication or Blueprint events, so a server-authoritative value in multiplayer is not changed.\n";

    private static string ProjectReadme(EngineProjectCatalog? project, EngineProjectResourceGenerator.Plan? resources)
    {
        if (project is null) return "";
        return $"{project.Engine} project quick start:\n" +
            "1. Choose Run offline to list resource kinds, counts and sample entries with the game closed. Compile and Helper inspector are also available before attachment.\n" +
            (resources is null ? "" : "2. Type game.Resources. to choose a category and a named resource. Helper inspector → Game project resources provides the same exact expressions.\n") +
            "Use game.Project.Find(\"player\", kind: \"Script\", offset: 0, count: 50) to search. All space-separated words must match; id:12 searches an exact asset ID. game.Project.Kinds lists the available kind filters.\n" +
            "GetByName(kind, name), GetById(kind, id), GetByLocation(location) and GetByResourcePath(path) select one exact entry and report missing or ambiguous matches. Names and paths are case-sensitive.\n" +
            "ResourcePath preserves an identified engine-relative or virtual path while Location retains archive provenance. Multiple archives can contain the same engine path; GetByResourcePath refuses to guess their mount precedence.\n" +
            (project.Engine == "Godot" ? "Godot: entry.ResourcePath is the res:// engine path with import/remap suffixes removed. entry.Location preserves the packaged record. Named paths do not load scenes or edit running nodes.\n" :
                "Use entry.RequireId() for an integer asset ID when available. IDs belong to a resource kind; an Object ID and a Room ID can have the same number, and neither is a live instance ID.\n") +
            "To change live values, find and verify a value in Memory scanner, save its mapping under Advanced → Custom helper recipes, then regenerate. game.Recipes exposes the saved Read/Set/Add/Toggle/Freeze methods after attaching.\n" +
            "The generated helper embeds this project snapshot; regenerate after project data changes.\n";
    }

    private static bool LooksLikeTypeName(string value, bool legacyMsvc) =>
        (legacyMsvc && value.Length >= 7 && value.EndsWith("@@", StringComparison.Ordinal) &&
         (value.StartsWith(".?AV", StringComparison.Ordinal) || value.StartsWith(".?AU", StringComparison.Ordinal) || value.StartsWith(".?AW4", StringComparison.Ordinal))) ||
        value.StartsWith("_ZTS", StringComparison.Ordinal) ||
        value.StartsWith("_ZTI", StringComparison.Ordinal) || value.Contains("Rtti_GetTypeId<", StringComparison.Ordinal) ||
        value.StartsWith("typeinfo for ", StringComparison.Ordinal);
    private static string Literal(string value) => SymbolDisplay.FormatLiteral(value, true);
    private static string TypeName(ValueKind kind) => kind switch
    {
        ValueKind.Int8 => "sbyte", ValueKind.UInt8 => "byte", ValueKind.Int16 => "short", ValueKind.UInt16 => "ushort",
        ValueKind.Int32 => "int", ValueKind.UInt32 => "uint", ValueKind.Int64 => "long", ValueKind.UInt64 => "ulong",
        ValueKind.Float32 => "float", ValueKind.Float64 => "double", _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
