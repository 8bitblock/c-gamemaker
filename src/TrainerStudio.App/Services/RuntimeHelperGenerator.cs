using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record RuntimeMemberIndex(string Type, string Member, string Signature, bool Available, string Reason,
    string Module = "", int MetadataToken = 0, string Kind = "",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HelperSignature = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HelperName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AccessPath = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReceiverType = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HelperType = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? AlternatePaths = null);

/// <summary>Produces typed client proxies from metadata. No target assembly is loaded or executed.</summary>
public static partial class RuntimeHelperGenerator
{
    public const int MaximumIndexEntries = 1_000_000;
    // Runtime entries of an extended catalog. The game-side engine (RuntimeReflectionEngine.Extended) uses the same names.
    internal const string IntrinsicModule = "TrainerStudio.Runtime", IntrinsicType = "TrainerStudio.Runtime.Intrinsics", FlatStructMarkerType = "TrainerStudio.Runtime.FlatStruct";
    internal static readonly string[] IntrinsicNames = ["TypeOf", "New", "Get", "GetStatic", "Set", "SetStatic", "Call", "CallStatic"];
    // Pointer-sized integers travel as 64-bit numbers; the game converts them to the declared type.
    private static readonly Dictionary<string, string> WideScalars = new(StringComparer.Ordinal)
        { ["System.Char"] = "char", ["System.IntPtr"] = "long", ["System.UIntPtr"] = "ulong" };
    private static readonly string[] SequenceTypes =
    [
        "System.Collections.Generic.IEnumerable`1<", "System.Collections.Generic.ICollection`1<", "System.Collections.Generic.IList`1<",
        "System.Collections.Generic.IReadOnlyList`1<", "System.Collections.Generic.IReadOnlyCollection`1<", "System.Collections.Generic.HashSet`1<",
        "System.Collections.Generic.ISet`1<", "System.Collections.Generic.SortedSet`1<", "System.Collections.Generic.Queue`1<",
        "System.Collections.Generic.Stack`1<", "System.Collections.Generic.LinkedList`1<", "System.Collections.ObjectModel.ReadOnlyCollection`1<",
        "System.Collections.ObjectModel.Collection`1<", "System.Collections.ObjectModel.ObservableCollection`1<"
    ];
    private static readonly string[] DictionaryTypes =
    [
        "System.Collections.Generic.Dictionary`2<", "System.Collections.Generic.IDictionary`2<", "System.Collections.Generic.IReadOnlyDictionary`2<",
        "System.Collections.Generic.SortedDictionary`2<", "System.Collections.Generic.SortedList`2<",
        "System.Collections.Concurrent.ConcurrentDictionary`2<", "System.Collections.ObjectModel.ReadOnlyDictionary`2<"
    ];
    private static readonly string[] SupportTypes =
        ["GameDictionary", "GameDynamic", "GameDynamicType", "GameDynamicObject", "GameValue", "GameTypeAttribute", "GameObjectExtensions", "IGameRetarget"];
    // Mirrors HelperRuntimeValidation's module bound, which the prebuilt game-side runtime also enforces.
    private const int MaximumModules = 128;
    private static readonly Dictionary<string, string> Scalars = new(StringComparer.Ordinal)
    {
        ["System.Void"] = "void", ["System.Boolean"] = "bool", ["System.Byte"] = "byte", ["System.SByte"] = "sbyte",
        ["System.Int16"] = "short", ["System.UInt16"] = "ushort", ["System.Int32"] = "int", ["System.UInt32"] = "uint",
        ["System.Int64"] = "long", ["System.UInt64"] = "ulong", ["System.Single"] = "float", ["System.Double"] = "double", ["System.String"] = "string"
    };
    private static readonly Dictionary<string, (string Name, string Components)> Structures = new(StringComparer.Ordinal)
    {
        ["UnityEngine.Vector2"] = ("GameVector2", "XY"), ["Microsoft.Xna.Framework.Vector2"] = ("GameXnaVector2", "XY"),
        ["UnityEngine.Vector3"] = ("GameVector3", "XYZ"), ["UnityEngine.Vector4"] = ("GameVector4", "XYZW"), ["UnityEngine.Quaternion"] = ("GameQuaternion", "XYZW")
    };
    private static readonly HashSet<string> FlatScalars = new(StringComparer.Ordinal)
        { "System.Boolean", "System.Byte", "System.SByte", "System.Int16", "System.UInt16", "System.Int32", "System.UInt32", "System.Int64", "System.UInt64", "System.Single", "System.Double" };
    // Short game type names share a namespace with the emitted support code. Keep its
    // type and namespace references unambiguous even when a game defines Convert or System.
    private static readonly string[] ReadabilityReservedTypes =
    [
        "Game", "GameTypes", "GameObject", "GameCollection", "GameRuntime", "IGameStruct",
        "GameDictionary", "GameDynamic", "GameDynamicType", "GameDynamicObject", "GameValue", "GameTypeAttribute", "GameObjectExtensions", "IGameRetarget",
        "GameVector2", "GameXnaVector2", "GameVector3", "GameVector4", "GameQuaternion",
        "System", "TrainerStudio", "ITrainerScriptApi", "RuntimeTarget", "RuntimeValue", "RuntimeMemberResult",
        "RuntimeMemberOperation", "RuntimeMemberRequest", "ArgumentException", "InvalidOperationException", "InvalidCastException", "GameType",
        "Func", "IReadOnlyList", "Lazy", "Dictionary", "Enum", "Convert", "CultureInfo", "StringComparison"
    ];
    private sealed record FlatStruct(string Name, IReadOnlyList<(string Field, string FieldType, string CSharpType, string Property)> Fields);

    public static GameHelperPlan Plan(ManagedGameCatalog metadata, string gameName, string executable,
        HelperRuntimeKind runtime, IReadOnlyList<RuntimeModuleIdentity> modules, ManagedGameCatalog? interopMetadata = null,
        CancellationToken cancellation = default, bool readableNames = false)
    {
        if (readableNames && RustPlannerClient.Enabled) throw new NotSupportedException("Readable SDK names require the C# helper generator.");
        if (RustPlannerClient.Enabled) return RustPlannerClient.Game(new { Operation = "runtime", Catalog = metadata, GameName = gameName, Executable = executable, Runtime = runtime, Modules = modules, InteropMetadata = interopMetadata }, cancellation);
        var types = metadata.Types.Where(type => !type.IsGeneric && !type.FullName.Contains('<'))
            .GroupBy(type => (type.Module, type.FullName)).Where(group => group.Count() == 1).Select(group => group.Single())
            .OrderBy(type => type.Module, StringComparer.Ordinal).ThenBy(type => type.FullName, StringComparer.Ordinal).ToArray();
        var byName = types.GroupBy(type => type.FullName).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        // The runtime verifies a bounded set of game files per catalog. When more modules could bind members,
        // the game's own code is kept ahead of engine libraries, then larger modules ahead of smaller ones.
        var catalogModules = metadata.Assemblies.Select(assembly => assembly.Module).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var omittedModules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (modules.Count > MaximumModules)
        {
            int anchors = modules.Count(module => !catalogModules.Contains(System.IO.Path.GetFileName(module.RelativePath)));
            omittedModules.UnionWith(types.Where(type => !type.IsValueType && !type.IsEnum && (type.Fields.Count != 0 || type.MethodSignatures.Count != 0))
                .GroupBy(type => type.Module, StringComparer.OrdinalIgnoreCase)
                .OrderBy(group => ManagedGameDiscovery.EngineAssembly(System.IO.Path.GetFileNameWithoutExtension(group.Key)) ? 1 : 0)
                .ThenByDescending(group => group.Sum(type => type.Fields.Count + type.MethodSignatures.Count)).ThenBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => group.Key).Skip(Math.Max(0, MaximumModules - anchors)));
        }
        var interopFields = interopMetadata?.Types.SelectMany(type => type.Fields.Select(field => (type.Module, type.FullName, field.Name))).ToHashSet();
        var interopMethods = interopMetadata?.Types.SelectMany(type => type.MethodSignatures.Select(method =>
            (type.Module, type.FullName, method.Name, method.IsStatic, Signature(CanonicalInteropType(method.ReturnType), method.ParameterTypes.Select(CanonicalInteropType))))).ToHashSet();
        string prefix = GameHelperGenerator.Identifier(gameName, "Game");
        // The attached native IL2CPP runtime binds the original catalog shape. The managed runtimes also lease
        // struct values, construct objects, return ref/out values and resolve members by name.
        bool extended = runtime != HelperRuntimeKind.UnityIl2Cpp;
        var generatedNames = new Dictionary<(string, string), string>();
        var usedTypes = new HashSet<string>(StringComparer.Ordinal) { prefix + "Game", prefix + "Types", "GameVector2", "GameXnaVector2", "GameVector3", "GameVector4", "GameQuaternion", "GameRuntime", "GameObject", "GameCollection", "IGameStruct" };
        usedTypes.UnionWith(SupportTypes);
        foreach (var type in types)
        {
            string stem = prefix + GameHelperGenerator.Identifier(type.FullName.Split('.', '+').Last(), "Type"), name = stem;
            for (int suffix = 2; !usedTypes.Add(name); suffix++) name = stem + suffix;
            generatedNames[(type.Module, type.FullName)] = name;
        }
        // Small value structs whose instance fields are all numeric or Boolean scalars, such as an
        // object identifier or a game's own Vector2, cross the runtime boundary by value, keyed by field name.
        var flatStructs = new Dictionary<(string, string), FlatStruct>();
        foreach (var type in types.Where(type => type.IsValueType && !type.IsEnum && !Structures.ContainsKey(type.FullName) && ModuleLimitation(type.Module) is null))
        {
            var fields = type.Fields.Where(field => !field.IsStatic && !field.IsLiteral).ToArray();
            if (fields.Length is < 1 or > 4 || fields.Any(field => !FlatScalars.Contains(field.FieldType) || field.Name.Length > 32 || string.IsNullOrWhiteSpace(field.Name) || field.Name.Any(char.IsControl))) continue;
            // The game is told which structs travel by value through a catalog entry named after the struct.
            if (type.FullName.Length > 512 || type.FullName.Any(char.IsControl)) continue;
            string name = generatedNames[(type.Module, type.FullName)];
            var reserved = new HashSet<string>(StringComparer.Ordinal) { name, "EqualityContract", "Equals", "GetHashCode", "ToString", "Deconstruct", "PrintMembers", "FromRuntime", "ToRuntimeValue" };
            // A field named like a member of the record itself keeps its game name on the wire and gets a distinct property.
            flatStructs[(type.Module, type.FullName)] = new(name, fields.Select(field => (field.Name, field.FieldType, Scalars[field.FieldType],
                GameHelperGenerator.UniqueMemberName(reserved, Identifier(field.Name), property: true))).ToArray());
        }
        var catalog = new RuntimeBindingCatalog { Runtime = runtime, Modules = modules.ToList() };
        var methodParameterNames = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var index = new List<RuntimeMemberIndex>();
        var indexRows = new List<int>(); // Parallel to the callable catalog; unsupported metadata has its own index row.
        var constants = new Dictionary<(string Module, string Type), List<(ManagedCatalogField Field, int Row)>>();
        var componentRows = new List<(int Row, ManagedCatalogType Type, ManagedCatalogField Field)>();
        var candidates = new List<Candidate>();
        foreach (var type in types.Where(Declares))
        {
            cancellation.ThrowIfCancellationRequested();
            // A struct passed by value has no object in the game to read from: only its static members are bound.
            bool byValue = type.IsValueType && !Boxed(type);
            foreach (var field in type.Fields)
            {
                if (byValue && !field.IsStatic) { candidates.Add(new(new(type.FullName, field.Name, field.FieldType, false, "", type.Module, field.MetadataToken, "Field")) { Component = (type, field) }); continue; }
                string kind = (extended ? SequenceElement(field.FieldType) : Element(field.FieldType)) is null ? "Field" : "Collection";
                string? reason = ModuleLimitation(type.Module) ?? (field.IsThreadStatic ? "Thread-local fields need an explicit thread" : null);
                if (reason is null && field.IsLiteral)
                {
                    if (ConstantLiteral(field, type.Module) is not null)
                    {
                        candidates.Add(new(new(type.FullName, field.Name, field.FieldType + " = " + field.ConstantValue, true, "Compile-time constant", type.Module, field.MetadataToken, kind))
                            { Constant = field, Owner = (type.Module, type.FullName) });
                        continue;
                    }
                    reason = "Literal fields on reference types are not generated";
                }
                bool extendedOnly = false;
                if (reason is null)
                {
                    if (field.FieldType == "System.Void" || MapType(field.FieldType, type.Module, extended) is null) reason = "Unsupported field type";
                    else extendedOnly = type.IsValueType || MapType(field.FieldType, type.Module, false) is null;
                }
                if (reason is null && interopFields is not null && !interopFields.Contains((type.Module, type.FullName, "NativeFieldInfoPtr_" + field.Name)))
                    reason = "Field is unavailable in the generated IL2CPP runtime bindings";
                var row = new RuntimeMemberIndex(type.FullName, field.Name, field.FieldType, reason is null, reason ?? "", type.Module, field.MetadataToken, kind);
                candidates.Add(reason is not null ? new(row) : new(row)
                {
                    ExtendedOnly = extendedOnly,
                    Member = new() { Module = type.Module, DeclaringType = type.FullName, Name = field.Name, Kind = RuntimeMemberKind.Field,
                        IsStatic = field.IsStatic, IsReadOnly = field.IsReadOnly, ValueType = field.FieldType,
                        MetadataToken = runtime == HelperRuntimeKind.UnityIl2Cpp ? 0 : field.MetadataToken }
                });
            }
            foreach (var method in type.MethodSignatures)
            {
                bool constructor = method.Name == ".ctor";
                string? reason = ModuleLimitation(type.Module) ?? MethodLimitation(type, method, byValue, constructor);
                bool extendedOnly = false;
                if (reason is null)
                {
                    if (!Callable(method, type.Module, extended, constructor)) reason = "Unsupported argument or result type";
                    else extendedOnly = type.IsValueType || constructor || !Callable(method, type.Module, false, false);
                }
                if (reason is null && interopMethods is not null && !interopMethods.Contains((type.Module, type.FullName, method.Name, method.IsStatic,
                    Signature(method.ReturnType, method.ParameterTypes))))
                    reason = "Method signature is unavailable in the generated IL2CPP runtime bindings";
                var row = new RuntimeMemberIndex(type.FullName, method.Name, method.DisplaySignature(), reason is null, reason ?? "", type.Module, method.MetadataToken, "Method");
                candidates.Add(reason is not null ? new(row) : new(row)
                {
                    ExtendedOnly = extendedOnly, ParameterNames = method.ParameterNames,
                    // A constructor is bound like a static method that returns its own type.
                    Member = new() { Module = type.Module, DeclaringType = type.FullName, Name = method.Name, Kind = RuntimeMemberKind.Method,
                        IsStatic = constructor || method.IsStatic, ValueType = constructor ? type.FullName : method.ReturnType, ParameterTypes = method.ParameterTypes.ToList(),
                        MetadataToken = runtime == HelperRuntimeKind.UnityIl2Cpp ? 0 : method.MetadataToken }
                });
            }
        }
        // Members the original catalog shape already described always fit first. What the extended shape adds is
        // granted per module, the game's own code ahead of engine libraries, within the catalog's member limit.
        int runtimeEntries = extended ? IntrinsicNames.Length + flatStructs.Count : 0;
        var limited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (extended)
        {
            int budget = HelperRuntimeValidation.MaximumMembers - runtimeEntries - candidates.Count(candidate => candidate.Member is not null && !candidate.ExtendedOnly);
            foreach (var group in candidates.Where(candidate => candidate.Member is not null && candidate.ExtendedOnly)
                .GroupBy(candidate => candidate.Member!.Module, StringComparer.OrdinalIgnoreCase)
                .OrderBy(group => ManagedGameDiscovery.EngineAssembly(System.IO.Path.GetFileNameWithoutExtension(group.Key)) ? 1 : 0).ThenBy(group => group.Key, StringComparer.Ordinal))
            {
                int count = group.Count();
                if (count <= budget) budget -= count; else limited.Add(group.Key);
            }
        }
        foreach (var candidate in candidates)
        {
            cancellation.ThrowIfCancellationRequested();
            bool leftOut = candidate.Member is not null && candidate.ExtendedOnly && limited.Contains(candidate.Member.Module);
            AddIndex(leftOut ? candidate.Row with { Available = false, Reason = $"Left out: a helper binds at most {HelperRuntimeValidation.MaximumMembers:N0} members" } : candidate.Row);
            if (candidate.Component is { } component) componentRows.Add((index.Count - 1, component.Type, component.Field));
            else if (candidate.Constant is { } constant)
            {
                if (!constants.TryGetValue(candidate.Owner, out var owned)) constants.Add(candidate.Owner, owned = []);
                owned.Add((constant, index.Count - 1));
            }
            else if (candidate.Member is { } member && !leftOut) Add(member, candidate.ParameterNames);
        }
        candidates.Clear();
        if (extended)
        {
            // Entries the game-side runtime reads: the operations that resolve members by name, and the structs passed by value.
            if (catalog.Members.Count + runtimeEntries > HelperRuntimeValidation.MaximumMembers)
                throw new InvalidOperationException($"The runtime member catalog exceeds {HelperRuntimeValidation.MaximumMembers:N0} supported members. Narrow the selected game assemblies.");
            foreach (string name in IntrinsicNames)
                AddRuntimeEntry(new() { Module = IntrinsicModule, DeclaringType = IntrinsicType, Name = name, Kind = RuntimeMemberKind.Method, IsStatic = true, ValueType = "System.Object" });
            foreach (var flat in flatStructs.Keys.OrderBy(key => key.Item1, StringComparer.Ordinal).ThenBy(key => key.Item2, StringComparer.Ordinal))
                AddRuntimeEntry(new() { Module = IntrinsicModule, DeclaringType = FlatStructMarkerType, Name = flat.Item2, Kind = RuntimeMemberKind.Method, IsStatic = true, ValueType = "System.Void", ParameterTypes = [flat.Item1] });
        }
        if (modules.Count > MaximumModules)
        {
            // Only modules that generated members bind to need verification; the executable and player remain anchors.
            var bound = catalog.Members.Select(member => member.Module).ToHashSet(StringComparer.OrdinalIgnoreCase);
            catalog.Modules = modules.Where(module => !catalogModules.Contains(System.IO.Path.GetFileName(module.RelativePath)) ||
                bound.Contains(System.IO.Path.GetFileName(module.RelativePath))).ToList();
        }
        if (catalog.Modules.Count > MaximumModules)
            throw new InvalidOperationException($"The helper would need to verify {catalog.Modules.Count:N0} game files at runtime, but at most {MaximumModules} are supported.");
        catalog.BindingId = HelperRuntimeValidation.BindingId(catalog);
        HelperRuntimeValidation.Validate(catalog);
        var membersByType = catalog.Members.ToLookup(member => (member.Module, member.DeclaringType));
        var memberIndexes = catalog.Members.Select((member, position) => (member.Id, position)).ToDictionary(item => item.Id, item => item.position, StringComparer.Ordinal);
        string Member(RuntimeMemberDescriptor member) => "GameRuntime.Member(" + memberIndexes[member.Id].ToString(CultureInfo.InvariantCulture) + ")";
        var notes = metadata.Warnings.ToList();
        if (metadata.Truncated) notes.Add("The member catalog is partial because metadata discovery limits were reached.");
        if (omittedModules.Count > 0)
            notes.Add($"{omittedModules.Count:N0} modules (engine libraries first, then the smallest) were left out because a helper verifies at most {MaximumModules} game files: " +
                string.Join(", ", omittedModules.Order(StringComparer.OrdinalIgnoreCase).Take(6)) + (omittedModules.Count > 6 ? ", …" : "") + ".");
        bool attachedClrFields = runtime is HelperRuntimeKind.ClrFramework or HelperRuntimeKind.Barotrauma;
        const string clrFieldAccess = "Numeric and Boolean fields on supported CLR static-root paths use the attached process directly. Strings, collections, object references, value structs and fields on returned objects use the game-thread runtime.";
        string methodAccess = runtime == HelperRuntimeKind.ClrFramework
            ? "The verified Terraria build loads its bundled runtime on first use after attachment, including for methods and hooks."
            : "For game-thread access, set up the Barotrauma runtime and launch the game through Maker or Launcher.";
        const string attachedIl2Cpp = "Start the game normally and attach. Trainer Studio loads its native IL2CPP runtime into the running game on first use; no BepInEx, loader or game-folder files are needed.";
        const string attachedMono = "Start the game normally and attach. Trainer Studio loads its own Mono runtime into the running game on first use; no BepInEx, loader or game-folder files are needed.";
        int boundMembers = catalog.Members.Count(member => member.Module != IntrinsicModule);
        notes.Add(attachedClrFields
            ? $"{boundMembers:N0} members generated. {clrFieldAccess} {methodAccess}"
            : runtime == HelperRuntimeKind.UnityIl2Cpp ? $"{boundMembers:N0} runtime members generated. {attachedIl2Cpp}"
            : $"{boundMembers:N0} runtime members generated. {attachedMono}");
        if (flatStructs.Count > 0) notes.Add($"{flatStructs.Count:N0} small game value structs are passed by value, such as object identifiers and the game's own vectors.");
        notes.Add("Every game object has Exists(), RuntimeTypeName(), Is<T>(), As<T>() and Pin(); collections have Count and work with foreach and LINQ; constants are on game.Types.");
        if (extended)
            notes.Add("Other structs are copies with their own fields and methods: change one, then assign it back to the field it came from. " +
                "game.Types.<Type>.New(...) constructs objects, ref and out parameters are C# ref parameters, and Dynamic reaches any other member by name (game.Dynamic.Type(\"Name\"), value.Dynamic()).");
        else
            notes.Add("The attached IL2CPP runtime does not yet construct objects, lease struct values, return ref/out values or resolve members by name; those members are listed with their limitation in members.json.");
        if (limited.Count > 0)
            notes.Add($"Structs, constructors and by-name-only signatures of {limited.Count:N0} modules were left out to stay within {HelperRuntimeValidation.MaximumMembers:N0} bound members: " +
                string.Join(", ", limited.Order(StringComparer.OrdinalIgnoreCase).Take(6)) + (limited.Count > 6 ? ", …" : "") + ". Reach them by name with Dynamic.");
        var playerNotes = new List<string>();
        GameHelperPlayerRoot? player = FindRuntimePlayerRoot(catalog, Resolve, playerNotes);
        var playerType = player is null ? null : Resolve(player.PlayerType, player.PlayerModule);
        var rootMember = player is null ? null : catalog.Members.SingleOrDefault(member => member.Module == player.Module && member.DeclaringType == player.DeclaringType && member.Name == player.Field && member.Kind == RuntimeMemberKind.Field && member.IsStatic);
        var indexMember = player?.IndexField is null ? null : catalog.Members.SingleOrDefault(member => member.Module == player.Module && member.DeclaringType == player.DeclaringType && member.Name == player.IndexField && member.Kind == RuntimeMemberKind.Field && member.IsStatic);
        var hopMember = player?.Hop is not { } hop ? null : catalog.Members.SingleOrDefault(member => member.Module == hop.Module && member.DeclaringType == hop.DeclaringType && member.Name == hop.Field && member.Kind == RuntimeMemberKind.Field && !member.IsStatic);
        if (playerType is null || rootMember is null || player!.IndexField is not null && indexMember is null || player.Hop is not null && hopMember is null) player = null;
        string gameClass = readableNames ? "Game" : prefix + "Game";
        string typesClass = readableNames ? "GameTypes" : prefix + "Types";
        string sdkNamespace = SdkNaming.Namespace(prefix);
        if (readableNames)
        {
            // Bind against the same raw catalog first. Renaming a struct or proxy must
            // never change which game fields or overloads a runtime accepts.
            usedTypes = new(ReadabilityReservedTypes, StringComparer.Ordinal);
            var verified = player is null ? ((string, string)?)null : (player.PlayerModule, player.PlayerType);
            generatedNames = SdkNaming.TypeNames(types.Select(type => (type.Module, type.FullName)), usedTypes, verified);
            foreach (var (identity, shape) in flatStructs.ToArray())
            {
                string name = generatedNames[identity];
                var properties = new HashSet<string>(StringComparer.Ordinal)
                    { name, "EqualityContract", "Equals", "GetHashCode", "ToString", "Deconstruct", "PrintMembers", "FromRuntime", "ToRuntimeValue", "GameRuntime" };
                flatStructs[identity] = new(name, shape.Fields.Select(part => (part.Field, part.FieldType, part.CSharpType,
                    GameHelperGenerator.UniqueMemberName(properties, SdkNaming.Member(part.Field), property: true))).ToArray());
            }
        }
        var enumNames = new Dictionary<(string Module, string Type), Dictionary<ManagedCatalogField, string>>();
        foreach (var type in types.Where(type => type.IsEnum))
        {
            var taken = new HashSet<string>(StringComparer.Ordinal) { "value__" };
            var literals = new Dictionary<ManagedCatalogField, string>(ReferenceEqualityComparer.Instance);
            foreach (var field in type.Fields.Where(field => field.IsLiteral && !string.IsNullOrEmpty(field.ConstantValue)))
                literals[field] = GameHelperGenerator.UniqueMemberName(taken,
                    readableNames ? SdkNaming.Member(field.Name) : Identifier(field.Name), property: false);
            enumNames.Add((type.Module, type.FullName), literals);
        }
        const string valueTypeMembers = "Members on value-type declaring types are not supported";
        // The instance fields of a struct passed by value were listed with its static members; they are described under their final names.
        foreach (var (row, owner, field) in componentRows) index[row] = ValueFieldRow(owner, field, true, valueTypeMembers);
        var generatedIdentities = types.Select(type => (type.Module, type.FullName)).ToHashSet();
        foreach (var type in metadata.Types)
        {
            cancellation.ThrowIfCancellationRequested();
            bool included = generatedIdentities.Contains((type.Module, type.FullName));
            if (included && Declares(type)) continue;
            string reason = type.IsGeneric ? "Generic declaring types are not supported" : type.FullName.Contains('<') ? "Compiler-generated declaring type" :
                !included ? "Declaring type identity is ambiguous within its module" : type.IsEnum ? "Enum backing storage is not exposed" : valueTypeMembers;
            if (extended && (type.IsGeneric || !included) && !type.FullName.Contains('<')) reason += "; reach them by name with Dynamic";
            foreach (var field in type.Fields) AddIndex(ValueFieldRow(type, field, included, reason));
            foreach (var method in type.MethodSignatures)
                AddIndex(new(type.FullName, method.Name, method.DisplaySignature(), false,
                    type.IsEnum && included ? "Enum methods are not generated" : reason, type.Module, method.MetadataToken, "Method"));
        }
        int omitted = index.Count(item => !item.Available);
        if (omitted > 0) notes.Add($"{omitted:N0} members are listed with limitations in members.json.");
        notes.AddRange(playerNotes);
        int playerValues = 0;
        var playerHierarchy = new HashSet<(string, string)>();
        for (var current = playerType; player is not null && current is not null && playerHierarchy.Add((current.Module, current.FullName)); current = ProxyBase(current))
            playerValues += membersByType[(current.Module, current.FullName)].Count(member => member.Kind == RuntimeMemberKind.Field && !member.IsStatic);

        var rust = new RustRuntimePlanData(prefix, catalog.BindingId, runtime == HelperRuntimeKind.ClrFramework);
        foreach (var vector in new[] { ("GameVector2", "xy"), ("GameXnaVector2", "XY"), ("GameVector3", "xyz"), ("GameVector4", "xyzw"), ("GameQuaternion", "xyzw") })
            rust.Structs.Add(new(vector.Item1, vector.Item2.Select(component => new RustRuntimeStructField(component.ToString(), "float", char.ToUpperInvariant(component).ToString())).ToArray()));
        var code = new StringBuilder("#nullable enable\n");
        if (readableNames)
        {
            code.AppendLine($"namespace {sdkNamespace};");
            code.Append("using global::System;\nusing global::System.Globalization;\nusing global::System.Collections.Generic;\nusing global::System.Linq;\nusing global::TrainerStudio.Core;\n");
        }
        else code.Append("using System;\nusing System.Globalization;\nusing System.Collections.Generic;\nusing System.Linq;\nusing TrainerStudio.Core;\n");
        code.AppendLine($"/// <summary>Typed helpers for {Xml(gameName)}. {(attachedClrFields ? clrFieldAccess + " " + methodAccess : runtime == HelperRuntimeKind.UnityIl2Cpp ? attachedIl2Cpp : attachedMono)}</summary>");
        code.AppendLine($"public sealed class {gameClass}\n{{\n    private readonly ITrainerScriptApi _api;\n    public {typesClass} Types {{ get; }}\n    public {typesClass} Statics => Types;");
        code.AppendLine($"    public {gameClass}(ITrainerScriptApi api) {{ _api = api; Types = new(api); }}");
        if (player is not null)
        {
            var targetPath = new RuntimeTarget { Path = [new() { MemberId = rootMember!.Id }] };
            if (indexMember is not null) targetPath.Path.Add(new() { IndexMemberId = indexMember.Id });
            if (hopMember is not null) { targetPath.Path.Add(new() { Index = player.Hop!.Slot }); targetPath.Path.Add(new() { MemberId = hopMember.Id }); }
            rust.PlayerType = TypeName(player.PlayerType, player.PlayerModule);
            rust.PlayerTarget = targetPath;
            string target = "new RuntimeTarget { Path = new() { new() { MemberId = " + Member(rootMember!) + " }" +
                (indexMember is null ? "" : ", new() { IndexMemberId = " + Member(indexMember) + " }") +
                (hopMember is null ? "" : ", new() { Index = " + player.Hop!.Slot.ToString(CultureInfo.InvariantCulture) + " }, new() { MemberId = " + Member(hopMember) + " }") + " } }";
            code.AppendLine($"    /// <summary>{Xml(player.Reason)}. {(attachedClrFields ? "Resolved anew for each supported numeric or Boolean scalar field operation." : "Resolved anew on the game thread for every operation.")}</summary>");
            code.AppendLine($"    public {TypeName(player.PlayerType, player.PlayerModule)} Player => new(_api, {target});");
        }
        code.AppendLine("    /// <summary>Releases every object, struct copy and collection this script run holds, so a long loop does not exhaust the game's handle table. Read a value again before using it afterwards.</summary>");
        code.AppendLine("    public void ReleaseHandles() => GameRuntime.Release(_api);");
        if (extended)
        {
            code.AppendLine("    /// <summary>Reaches game types and members by name: generic and framework types, properties, and anything the typed API lists with a limitation. The game resolves the name when the call runs.</summary>");
            code.AppendLine("    public GameDynamic Dynamic => new(_api);");
            code.AppendLine("    /// <summary>A number, text, enum or by-value struct for a parameter the game declares as Object or as a type outside the typed API.</summary>");
            code.AppendLine("    public GameObject Box(object value) => GameRuntime.Box(_api, value);");
            if (runtime == HelperRuntimeKind.UnityMono)
            {
                code.AppendLine("    /// <summary>Every loaded, active Unity object of this type, found by the engine (Object.FindObjectsOfType). Runs a scene search: call it once and keep the result.</summary>");
                code.AppendLine("    public IReadOnlyList<T> FindObjects<T>() where T : GameObject => GameRuntime.FindObjects<T>(_api);");
                code.AppendLine("    /// <summary>The first loaded, active Unity object of this type, or null when there is none.</summary>");
                code.AppendLine("    public T? FindObject<T>() where T : GameObject => GameRuntime.FindObjects<T>(_api).FirstOrDefault();");
            }
        }
        code.AppendLine("}");
        var staticNames = new Dictionary<(string, string), string>();
        var staticClasses = new Dictionary<(string, string), string>();
        var usedRoots = new HashSet<string>(StringComparer.Ordinal) { typesClass, "Equals", "ToString", "GetType", "GetHashCode" };
        // A type appears under game.Types when it has static members, constructors, constants, or is a struct that can be created empty.
        var rootTypes = types.Where(type => !type.IsEnum && (membersByType[(type.Module, type.FullName)].Any(member => member.IsStatic) ||
            constants.ContainsKey((type.Module, type.FullName)) || Boxed(type))).ToArray();
        if (readableNames)
            staticNames = SdkNaming.TypeNames(rootTypes.Select(type => (type.Module, type.FullName)), usedRoots,
                player is null ? null : (player.PlayerModule, player.PlayerType));
        foreach (var type in rootTypes)
        {
            var identity = (type.Module, type.FullName);
            if (!readableNames) staticNames[identity] = SdkNaming.Unique(usedRoots, GameHelperGenerator.Identifier(type.FullName.Split('.', '+').Last(), "Type"));
            string classStem = generatedNames[(type.Module, type.FullName)] + "Statics", className = classStem;
            for (int suffix = 2; !usedTypes.Add(className); suffix++) className = classStem + suffix;
            staticClasses[(type.Module, type.FullName)] = className;
            rust.Roots.Add(new(staticNames[identity], className));
        }
        code.AppendLine($"public sealed class {typesClass}\n{{\n    private readonly ITrainerScriptApi _api;\n    internal {typesClass}(ITrainerScriptApi api) => _api = api;");
        foreach (var entry in staticNames) code.AppendLine($"    public {staticClasses[entry.Key]} {entry.Value} => new(_api);");
        code.AppendLine("}");
        string? playerRead = null, staticRead = null, collectionRead = null;
        var classMembers = new Dictionary<(string Module, string Type), HashSet<string>>();
        var emittedTypes = new HashSet<(string Module, string Type)>();
        var playerFieldAliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            cancellation.ThrowIfCancellationRequested();
            string name = generatedNames[(type.Module, type.FullName)];
            if (type.IsEnum)
            {
                string storage = TypeName(type.Fields.FirstOrDefault(field => field.Name == "value__")?.FieldType ?? "System.Int32", type.Module) ?? "int";
                var literals = enumNames[(type.Module, type.FullName)];
                rust.Enums.Add(new(name, storage, literals.Select(entry => new RustRuntimeEnumValue(entry.Value, entry.Key.ConstantValue!)).ToArray()));
                code.AppendLine($"[GameTypeAttribute({Lit(type.Module + "|" + type.FullName)})]\npublic enum {name} : {storage}\n{{");
                foreach (var (field, literalName) in literals)
                    code.AppendLine($"    {literalName} = {field.ConstantValue}{(storage == "ulong" ? "UL" : storage == "uint" ? "U" : storage == "long" ? "L" : "")},");
                code.AppendLine("}"); continue;
            }
            if (type.IsValueType)
            {
                if (flatStructs.TryGetValue((type.Module, type.FullName), out var shape)) EmitStruct(type, shape);
                else if (Boxed(type)) EmitClass(type, name, false);
            }
            else if (readableNames) EmitHierarchy(type); else EmitClass(type, name, false);
            if (staticNames.ContainsKey((type.Module, type.FullName))) EmitClass(type, staticClasses[(type.Module, type.FullName)], true);
        }
        var keyEntries = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var keyParents = new Dictionary<string, string>(StringComparer.Ordinal);
        var afterMethods = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var afterFields = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var type in types.Where(Proxied))
        {
            cancellation.ThrowIfCancellationRequested();
            if (ProxyBase(type) is { } parent) keyParents.Add(type.Module + "|" + type.FullName, parent.Module + "|" + parent.FullName);
            var seenKeys = new HashSet<string>();
                foreach (var field in membersByType[(type.Module, type.FullName)].Where(member => member.Kind == RuntimeMemberKind.Field && !member.IsStatic))
                    if (field.ValueType is "System.String" or "System.Byte" or "System.SByte" or "System.Int16" or "System.UInt16" or "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64" || Resolve(field.ValueType, field.Module)?.IsEnum == true)
                        if (seenKeys.Add(field.Name)) keyEntries.Add(type.Module + "|" + type.FullName + "|" + field.Name, [field.Id, field.ValueType]);
            if (runtime == HelperRuntimeKind.ClrFramework && !type.IsValueType)
            {
                var instanceMembers = membersByType[(type.Module, type.FullName)].Where(member => !member.IsStatic).ToArray();
                foreach (var methods in instanceMembers.Where(member => member.Kind == RuntimeMemberKind.Method && member.ValueType == "System.Void" && member.ParameterTypes.Count == 0).GroupBy(member => member.Name, StringComparer.Ordinal))
                    afterMethods.Add(type.Module + "|" + type.FullName + "|" + methods.Key, methods.Select(member => member.Id).ToArray());
                foreach (var fields in membersByType[(type.Module, type.FullName)].Where(WritableHookField).GroupBy(member => member.Name, StringComparer.Ordinal))
                    afterFields.Add(type.Module + "|" + type.FullName + "|" + fields.Key, fields.Select(member => member.Id).ToArray());
            }
        }
        code.AppendLine(CommonSource.Replace("__BINDING__", catalog.BindingId, StringComparison.Ordinal));
        if (extended)
        {
            code.AppendLine(ExtendedSource);
            code.AppendLine("internal static partial class GameRuntime\n{\n    private static string Intrinsic(string name) => Member(name switch\n    {");
            foreach (string name in IntrinsicNames)
                code.AppendLine($"        {Lit(name)} => {memberIndexes[catalog.Members.Single(member => member.Module == IntrinsicModule && member.DeclaringType == IntrinsicType && member.Name == name).Id].ToString(CultureInfo.InvariantCulture)},");
            code.AppendLine("        _ => throw new global::System.ArgumentException(name)\n    });\n}");
        }
        if (runtime == HelperRuntimeKind.ClrFramework)
        {
            code.AppendLine(FrameworkHookSource);
            notes.Add("After keeps a writable numeric, Boolean, or enum field after a game method. Instance proxies also expose eligible static fields for these rules; ordinary static reads and writes remain static operations. ClearAfter removes an override, and ordinary assignments remain one-shot writes.");
        }
        string starter = (readableNames ? "using " + sdkNamespace + ";\n" : "") +
            "Cancellation.ThrowIfCancellationRequested();\n" + $"var game = new {gameClass}(Api);\n" +
            (player is null ? "" : "var me = game.Player;" + (player.Hop is null ? "" : " // " + player.Reason) + "\n") + "\n// Start coding here. Type game.Types. to explore the game API.\n";
        if ((playerRead ?? staticRead ?? collectionRead) is { } read) starter += "// Uncomment after attaching to inspect the value.\n// Log(" + read + ");\n";
        return new(gameName, prefix, player?.Module ?? "", player?.DeclaringType ?? "Runtime", player, [], [], notes)
        {
            SourceOverride = code.ToString(), StarterOverride = starter, RuntimeCatalog = catalog, PlayerValueCount = playerValues, ReadableNames = readableNames,
            // Runtime entries are how the catalog talks to the game, not members of the game.
            MethodCount = catalog.Members.Count(member => member.Kind == RuntimeMemberKind.Method && member.Module != IntrinsicModule),
            RustProvider = "Runtime", RustProviderData = rust,
            MemberIndexJson = JsonSerializer.Serialize(index, new JsonSerializerOptions(JsonDefaults.Options) { WriteIndented = false }),
            EmbeddedResources = new Dictionary<string, byte[]>
            {
                ["TrainerHelper.Members"] = JsonSerializer.SerializeToUtf8Bytes(catalog.Members.Select(member => member.Id).ToArray()),
                ["TrainerHelper.Keys"] = JsonSerializer.SerializeToUtf8Bytes(keyEntries),
                ["TrainerHelper.KeyParents"] = JsonSerializer.SerializeToUtf8Bytes(keyParents),
                ["TrainerHelper.AfterMethods"] = JsonSerializer.SerializeToUtf8Bytes(afterMethods),
                ["TrainerHelper.AfterFields"] = JsonSerializer.SerializeToUtf8Bytes(afterFields)
                ,["TrainerHelper.RustShapes"] = JsonSerializer.SerializeToUtf8Bytes(rust.Structs.ToDictionary(shape => shape.Name, shape => shape.Fields.ToDictionary(field => field.Property.TrimStart('@'), field => field.Name)))
            }
        };

        string Qualified(string name) => readableNames ? sdkNamespace + "." + name : name;
        void EmitHierarchy(ManagedCatalogType type)
        {
            if (!emittedTypes.Add((type.Module, type.FullName))) return;
            if (ProxyBase(type) is { } parent) EmitHierarchy(parent);
            EmitClass(type, generatedNames[(type.Module, type.FullName)], false);
        }
        void Add(RuntimeMemberDescriptor member, IReadOnlyList<string>? parameterNames = null)
        {
            if (!HelperRuntimeValidation.SupportsSignature(member))
            {
                index[^1] = index[^1] with { Available = false, Reason = "Metadata signature cannot be represented by the helper runtime" };
                return;
            }
            if (catalog.Members.Count >= HelperRuntimeValidation.MaximumMembers) throw new InvalidOperationException($"The runtime member catalog exceeds {HelperRuntimeValidation.MaximumMembers:N0} supported members. Narrow the selected game assemblies.");
            member.Id = HelperRuntimeValidation.MemberId(member); catalog.Members.Add(member);
            if (readableNames && parameterNames is not null) methodParameterNames.Add(member.Id, parameterNames);
            indexRows.Add(index.Count - 1);
        }
        void AddIndex(RuntimeMemberIndex member)
        {
            if (index.Count >= MaximumIndexEntries) throw new InvalidOperationException($"The member index exceeds {MaximumIndexEntries:N0} entries. Narrow the selected game assemblies.");
            index.Add(member);
        }
        ManagedCatalogType? Resolve(string type, string module)
        {
            if (!byName.TryGetValue(type, out var matches)) return null;
            return matches.FirstOrDefault(match => match.Module == module) ?? (matches.Length == 1 ? matches[0] : null);
        }
        string? ModuleLimitation(string module) => omittedModules.Contains(module) ? $"Module left out: a helper verifies at most {MaximumModules} game files" : runtime == HelperRuntimeKind.UnityIl2Cpp &&
            System.IO.Path.GetFileName(module).Equals("Newtonsoft.Json.dll", StringComparison.OrdinalIgnoreCase)
                ? "The IL2CPP assembly identity conflicts with the runtime bridge's managed JSON serializer" : null;
        bool WritableHookField(RuntimeMemberDescriptor member) => member.Kind == RuntimeMemberKind.Field && !member.IsReadOnly &&
            (Scalars.ContainsKey(member.ValueType) && member.ValueType is not ("System.Void" or "System.String") || Resolve(member.ValueType, member.Module)?.IsEnum == true);
        void AddRuntimeEntry(RuntimeMemberDescriptor member)
        {
            if (!HelperRuntimeValidation.SupportsSignature(member)) throw new InvalidOperationException("A runtime catalog entry cannot be represented: " + member.Name);
            member.Id = HelperRuntimeValidation.MemberId(member); catalog.Members.Add(member);
            indexRows.Add(-1);
        }
        // A struct the game leases as a copy with its own fields and methods, rather than one passed by value.
        bool Boxed(ManagedCatalogType type) => extended && type.IsValueType && !type.IsEnum && !Structures.ContainsKey(type.FullName) &&
            !flatStructs.ContainsKey((type.Module, type.FullName)) && ModuleLimitation(type.Module) is null;
        bool Proxied(ManagedCatalogType type) => !type.IsEnum && (!type.IsValueType || Boxed(type));
        bool Declares(ManagedCatalogType type) => !type.IsEnum && (!type.IsValueType || extended);
        bool UnityManaged(ManagedCatalogType type)
        {
            var seen = new HashSet<(string, string)>();
            for (var current = type; current is not null && seen.Add((current.Module, current.FullName)) && seen.Count <= 64; current = Resolve(current.BaseType, current.Module))
                if (current.FullName is "UnityEngine.Component" or "UnityEngine.ScriptableObject" ||
                    current.BaseType is "UnityEngine.Component" or "UnityEngine.Behaviour" or "UnityEngine.MonoBehaviour" or "UnityEngine.ScriptableObject") return true;
            return false;
        }
        string? MethodLimitation(ManagedCatalogType type, ManagedCatalogMethod method, bool byValue, bool constructor)
        {
            if (constructor)
            {
                if (!extended) return "Constructors are not generated";
                if (type.IsAbstract) return "Abstract types, static classes and interfaces cannot be constructed";
                if (type.BaseType is "System.MulticastDelegate" or "System.Delegate") return "Delegates cannot be constructed by a helper";
                if (UnityManaged(type)) return "Unity creates components and scriptable objects itself; use AddComponent or CreateInstance";
                if (byValue) return "Create this by-value struct in the script";
            }
            else if (method.Name.StartsWith('.')) return extended ? "Type initializers run once in the game and are not callable" : "Constructors are not generated";
            if (method.IsGeneric) return "Generic methods are not supported" + (extended ? "; call a non-generic overload or reach it by name with Dynamic" : "");
            if (method.Name.Contains('<')) return "Compiler-generated method";
            if (method.Limitation.Length != 0) return method.Limitation;
            if (method.ParameterTypes.Count > HelperRuntimeValidation.MaximumArguments) return "Too many parameters";
            if (byValue && !method.IsStatic && !constructor) return "Instance methods of a struct passed by value are not generated; work with its fields in the script";
            return null;
        }
        // In the wide shape a ref or out parameter is bound through its element type and returned with the result.
        bool Callable(ManagedCatalogMethod method, string module, bool wide, bool constructor)
        {
            if (!constructor && MapType(method.ReturnType, module, wide) is null) return false;
            foreach (string parameter in method.ParameterTypes)
            {
                string element = wide && parameter.EndsWith('&') ? parameter[..^1] : parameter;
                if (element == "System.Void" || MapType(element, module, wide) is null) return false;
            }
            return true;
        }
        // The C# expression of a compile-time constant, or null when its value was not captured or has no literal form.
        string? ConstantLiteral(ManagedCatalogField field, string module)
        {
            string? text = field.ConstantValue;
            if (string.IsNullOrEmpty(text) || text.Length > 16384) return null;
            const NumberStyles integer = NumberStyles.AllowLeadingSign;
            switch (field.FieldType)
            {
                case "System.String": return text.Length >= 2 && text[0] is '"' or '@' ? text : null;
                case "System.Char": return text.Length >= 3 && text[0] == '\'' ? text : null;
                case "System.Boolean": return text.Equals("True", StringComparison.OrdinalIgnoreCase) ? "true" : text.Equals("False", StringComparison.OrdinalIgnoreCase) ? "false" : null;
                case "System.Single":
                    if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float single)) return null;
                    return float.IsNaN(single) ? "float.NaN" : float.IsPositiveInfinity(single) ? "float.PositiveInfinity" : float.IsNegativeInfinity(single) ? "float.NegativeInfinity" : single.ToString("R", CultureInfo.InvariantCulture) + "F";
                case "System.Double":
                    if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number)) return null;
                    return double.IsNaN(number) ? "double.NaN" : double.IsPositiveInfinity(number) ? "double.PositiveInfinity" : double.IsNegativeInfinity(number) ? "double.NegativeInfinity" : number.ToString("R", CultureInfo.InvariantCulture) + "D";
                case "System.Byte": case "System.SByte": case "System.Int16": case "System.UInt16": case "System.Int32":
                    return int.TryParse(text, integer, CultureInfo.InvariantCulture, out _) ? text : null;
                case "System.UInt32": return uint.TryParse(text, integer, CultureInfo.InvariantCulture, out _) ? text + "U" : null;
                case "System.Int64": return long.TryParse(text, integer, CultureInfo.InvariantCulture, out _) ? text + "L" : null;
                case "System.UInt64": return ulong.TryParse(text, integer, CultureInfo.InvariantCulture, out _) ? text + "UL" : null;
            }
            // A constant of one of the game's enums keeps its enum type.
            if (Resolve(field.FieldType, module) is not { IsEnum: true } constantEnum || ModuleLimitation(constantEnum.Module) is not null) return null;
            string storage = constantEnum.Fields.FirstOrDefault(item => item.Name == "value__")?.FieldType ?? "System.Int32";
            bool unsigned = storage is "System.UInt64" or "System.UInt32" or "System.UInt16" or "System.Byte";
            if (unsigned ? !ulong.TryParse(text, integer, CultureInfo.InvariantCulture, out _) : !long.TryParse(text, integer, CultureInfo.InvariantCulture, out _)) return null;
            return "unchecked((" + generatedNames[(constantEnum.Module, constantEnum.FullName)] + ")(" + text + (storage == "System.UInt64" ? "UL" : storage == "System.Int64" ? "L" : storage == "System.UInt32" ? "U" : "") + "))";
        }
        RuntimeMemberIndex ValueFieldRow(ManagedCatalogType type, ManagedCatalogField field, bool included, string reason)
        {
            bool constant = included && type.IsEnum && field.IsLiteral && !string.IsNullOrEmpty(field.ConstantValue);
            string? declaringHelper = constant ? generatedNames[(type.Module, type.FullName)] : null;
            string? helperName = constant ? enumNames[(type.Module, type.FullName)][field] : null;
            string? helperSignature = constant ? generatedNames[(type.Module, type.FullName)] + "." + helperName + " = " + field.ConstantValue : null;
            bool component = false;
            if (!field.IsStatic && flatStructs.TryGetValue((type.Module, type.FullName), out var shape))
            {
                var part = shape.Fields.FirstOrDefault(part => part.Field == field.Name);
                if (part.Field is not null) { component = true; declaringHelper = shape.Name; helperName = part.Property; helperSignature = part.CSharpType + " " + shape.Name + "." + part.Property + " { get; init; }"; }
            }
            else if (included && type.IsValueType && !field.IsStatic && field.FieldType == "System.Single" && field.Name.Length == 1 &&
                Structures.TryGetValue(type.FullName, out var vector) && vector.Components.Contains(char.ToUpperInvariant(field.Name[0])))
            {
                component = true;
                declaringHelper = vector.Name;
                helperName = field.Name.ToUpperInvariant();
                helperSignature = "float " + vector.Name + "." + helperName + " { get; init; }";
            }
            return new(type.FullName, field.Name, field.FieldType + (constant ? " = " + field.ConstantValue : ""), constant || component,
                constant ? "Compile-time enum value" : component ? "Component of a struct passed by value" : reason,
                type.Module, field.MetadataToken, constant ? "EnumConstant" : "Field", helperSignature, helperName == field.Name ? null : helperName,
                AccessPath: readableNames && constant ? Qualified(declaringHelper!) + "." + helperName : null,
                ReceiverType: readableNames && component ? Qualified(declaringHelper!) : null,
                HelperType: readableNames && declaringHelper is not null ? Qualified(declaringHelper) : null);
        }
        string? TypeName(string type, string module) => MapType(type, module, extended);
        // The helper type a game type appears as. The wide shape is what the managed runtimes accept; the narrow one is the original.
        string? MapType(string type, string module, bool wide)
        {
            if (Scalars.TryGetValue(type, out var scalar)) return scalar;
            if (wide && WideScalars.TryGetValue(type, out var wideScalar)) return wideScalar;
            if (Structures.TryGetValue(type, out var structure)) return structure.Name;
            if (type == "System.Object") return "GameObject";
            if (wide && NullableValue(type, module) is { } optional) return optional + "?";
            if ((wide ? SequenceElement(type) : Element(type)) is { } element)
            {
                string? item = MapType(element, module, wide);
                return item is null || !wide && Element(element) is not null ? null : "GameCollection<" + item + ">";
            }
            if (wide && DictionaryArguments(type) is { } pair && MapType(pair.Key, module, true) is { } key && MapType(pair.Value, module, true) is { } value)
                return "GameDictionary<" + Convertible(key) + ", " + Convertible(value) + ">";
            var found = Resolve(type, module);
            if (found is null) return wide && Nameable(type) ? "GameObject" : null;
            if (ModuleLimitation(found.Module) is not null) return null;
            if (flatStructs.TryGetValue((found.Module, found.FullName), out var flat)) return flat.Name;
            if (found.IsEnum) return generatedNames[(found.Module, found.FullName)];
            // The wide shape leases other structs as copies and passes existing delegates as objects.
            if (found.IsValueType || found.BaseType is "System.MulticastDelegate" or "System.Delegate") return wide ? generatedNames[(found.Module, found.FullName)] : null;
            return generatedNames[(found.Module, found.FullName)];
        }
        // A dictionary converts its keys and values without a per-type reader, so nested collections stay plain objects there.
        static string Convertible(string mapped) => mapped.StartsWith("GameCollection<", StringComparison.Ordinal) || mapped.StartsWith("GameDictionary<", StringComparison.Ordinal) ? "GameObject" : mapped;
        // Nullable<T> of a number, Boolean, character or enum is the matching C# nullable.
        string? NullableValue(string type, string module)
        {
            const string prefix = "System.Nullable`1<";
            if (!type.StartsWith(prefix, StringComparison.Ordinal) || !type.EndsWith('>')) return null;
            string inner = type[prefix.Length..^1];
            if (inner is "System.Void" or "System.String") return null;
            if (Scalars.TryGetValue(inner, out var scalar)) return scalar;
            if (WideScalars.TryGetValue(inner, out var wideScalar)) return wideScalar;
            return Resolve(inner, module) is { IsEnum: true } optionalEnum && ModuleLimitation(optionalEnum.Module) is null ? generatedNames[(optionalEnum.Module, optionalEnum.FullName)] : null;
        }
        ManagedCatalogType? ProxyBase(ManagedCatalogType type)
        {
            var parent = Resolve(type.BaseType, type.Module);
            if (parent is null || ModuleLimitation(parent.Module) is not null || parent.IsValueType || parent.IsEnum || parent == type) return null;
            var seen = new HashSet<(string, string)> { (type.Module, type.FullName) };
            for (var current = parent; current is not null; current = Resolve(current.BaseType, current.Module))
                if (!seen.Add((current.Module, current.FullName)) || seen.Count > 64) return null;
            return parent;
        }
        string Read(string type, string module, string value, int depth = 0)
        {
            if (extended && NullableValue(type, module) is { } optional)
                return $"({value}.IsNull ? ({optional}?)null : {value}.Get<{optional}>())";
            if ((extended ? SequenceElement(type) : Element(type)) is { } element)
            {
                // A collection of collections nests one reader per level.
                string item = (readableNames ? "__helperItem" : "item") + (depth == 0 ? "" : depth.ToString(CultureInfo.InvariantCulture));
                return $"({value}.IsNull ? null! : new {TypeName(type, module)}(_api, GameRuntime.Target({value}), {item} => {Read(element, module, item, depth + 1)}, {Lit((Resolve(element, module)?.Module ?? module) + "|" + element)}))";
            }
            string mapped = TypeName(type, module)!;
            if (mapped.StartsWith("GameDictionary<", StringComparison.Ordinal))
            {
                var pair = DictionaryArguments(type)!.Value;
                return $"({value}.IsNull ? null! : new {mapped}(_api, GameRuntime.Target({value}), {Lit(pair.Key)}, {Lit(pair.Value)}))";
            }
            if (Structures.TryGetValue(type, out var shape)) return $"GameRuntime.{shape.Name}({value})";
            var found = Resolve(type, module);
            if (found is not null && flatStructs.TryGetValue((found.Module, found.FullName), out var flat))
                return $"{(readableNames ? "global::" + Qualified(flat.Name) : flat.Name)}.FromRuntime({value})";
            if (Scalars.ContainsKey(type) || extended && WideScalars.ContainsKey(type) || found?.IsEnum == true) return $"{value}.Get<{mapped}>()";
            // A value outside the typed API is an object reference, or a number or enum the game returned in place.
            if (mapped == "GameObject") return $"GameRuntime.Opaque(_api, {value})";
            return $"({value}.IsNull ? null! : new {mapped}(_api, GameRuntime.Target({value})))";
        }
        void EmitStruct(ManagedCatalogType type, FlatStruct shape)
        {
            rust.Structs.Add(new(shape.Name, shape.Fields.Select(field => new RustRuntimeStructField(field.Field, field.CSharpType, field.Property)).ToArray()));
            code.AppendLine($"/// <summary>{Xml(type.FullName)} from {Xml(type.Module)}. Passed to and returned from the game by value.</summary>");
            code.AppendLine($"[GameTypeAttribute({Lit(type.Module + "|" + type.FullName)})]");
            code.AppendLine($"public readonly record struct {shape.Name}({string.Join(", ", shape.Fields.Select(field => field.CSharpType + " " + field.Property))}) : IGameStruct\n{{");
            code.AppendLine($"    RuntimeValue IGameStruct.ToRuntimeValue(string type) => GameRuntime.Struct(type{string.Concat(shape.Fields.Select(field => ", (" + Lit(field.Field) + ", GameRuntime.Text(" + field.Property + "))"))});");
            code.AppendLine($"    internal static {shape.Name} FromRuntime(RuntimeValue value) => new({string.Join(", ", shape.Fields.Select(field => "GameRuntime.Component<" + field.CSharpType + ">(value, " + Lit(field.Field) + ")"))});");
            code.AppendLine("}");
        }
        void EmitClass(ManagedCatalogType type, string className, bool statics)
        {
            code.AppendLine(!statics && type.IsValueType
                ? $"/// <summary>A copy of the game's {Xml(type.FullName)} struct from {Xml(type.Module)}. Change its fields, then assign it back to the field or collection slot it came from.</summary>"
                : $"/// <summary>{Xml(type.FullName)} from {Xml(type.Module)}. Each access is an explicit runtime request.</summary>");
            var parent = statics ? null : ProxyBase(type);
            string baseClass = parent is null ? "GameObject" : generatedNames[(parent.Module, parent.FullName)];
            var emitted = new RustRuntimeTypeData(className, baseClass, type.Module + "|" + type.FullName, statics);
            rust.Classes.Add(emitted);
            // After-method rules follow an object in the game; a struct copy has none.
            bool hooks = runtime == HelperRuntimeKind.ClrFramework && !statics && !type.IsValueType;
            if (!statics) code.AppendLine($"[GameTypeAttribute({Lit(type.Module + "|" + type.FullName)})]");
            code.AppendLine($"public class {className} : {baseClass}\n{{");
            code.AppendLine(statics ? $"    internal {className}(ITrainerScriptApi api) : base(api, null) {{ }}" :
                hooks ? $"    internal {className}(ITrainerScriptApi api, RuntimeTarget? target, string hookMemberId = \"\") : base(api, target, hookMemberId) {{ }}" :
                $"    internal {className}(ITrainerScriptApi api, RuntimeTarget? target) : base(api, target) {{ }}");
            if (hooks)
            {
                string hide = parent is null ? "" : "new ", identity = Lit(type.Module + "|" + type.FullName);
                code.AppendLine("    /// <summary>Assign a field on this proxy to keep it after the named parameterless instance method. Requires a stable game path. On the verified Terraria build, assigning the rule loads the bundled runtime after attachment; no startup setup is needed.</summary>");
                code.AppendLine($"    public {hide}{className} After(string methodName) => new(_api, GameRuntime.RequireHookTarget(_target), GameRuntime.AfterMember({identity}, methodName, method: true));");
                code.AppendLine("    /// <summary>Remove the persistent override for this field and method. The game resumes updating its value normally.</summary>");
                code.AppendLine($"    public {hide}void ClearAfter(string methodName, string fieldName) => GameRuntime.ClearAfter(_api, _target, {identity}, methodName, fieldName);");
            }
            // C# inheritance keeps the API and assignability without duplicating every base member in every descendant.
            // Static scalar aliases keep the instance path only for an After
            // registration, where it identifies the method receiver to follow.
            var members = membersByType[(type.Module, type.FullName)].Where(member => member.IsStatic == statics ||
                hooks && member.IsStatic && WritableHookField(member)).ToArray();
            var names = new HashSet<string>(StringComparer.Ordinal) { className, "_api", "_target", "_hookMemberId", "ToRuntimeValue", "Equals", "ToString", "GetHashCode", "GetType" };
            if (readableNames)
            {
                names.UnionWith(["GameRuntime", "RuntimeMemberOperation"]);
                for (var ancestor = parent; ancestor is not null; ancestor = ProxyBase(ancestor))
                    names.UnionWith(classMembers[(ancestor.Module, ancestor.FullName)]);
            }
            if (runtime == HelperRuntimeKind.ClrFramework) names.UnionWith(["After", "ClearAfter"]);
            var fieldNames = new Dictionary<string, string>(StringComparer.Ordinal);
            var fields = members.Where(member => member.Kind == RuntimeMemberKind.Field);
            if (readableNames) fields = fields.OrderBy(field => field.Name != SdkNaming.Member(field.Name)).ThenBy(field => field.Name, StringComparer.Ordinal);
            foreach (var field in fields)
            {
                string name = GameHelperGenerator.UniqueMemberName(names, readableNames ? SdkNaming.Member(field.Name) : Identifier(field.Name), property: true);
                fieldNames.Add(field.Id, name);
            }
            string UniqueMethod(string name) => GameHelperGenerator.UniqueMemberName(names, name, property: false);
            // Constructors are the methods named New. No game method can share their key, which is not an identifier.
            string MethodKey(RuntimeMemberDescriptor member) => member.Name == ".ctor" ? ".ctor" : readableNames ? member.Name : Identifier(member.Name);
            var rawMethods = members.Where(member => member.Kind == RuntimeMemberKind.Method).Select(MethodKey).Distinct(StringComparer.Ordinal);
            if (readableNames) rawMethods = rawMethods.OrderBy(raw => raw != ".ctor" && raw != SdkNaming.Member(raw)).ThenBy(raw => raw, StringComparer.Ordinal);
            var methodNames = rawMethods.ToDictionary(raw => raw, raw => UniqueMethod(raw == ".ctor" ? "New" : readableNames ? SdkNaming.Member(raw) : raw), StringComparer.Ordinal);
            var signatures = new HashSet<string>(StringComparer.Ordinal);
            bool playerReceiver = !statics && player is not null && type == playerType;
            bool inheritedPlayer = !statics && !playerReceiver && playerHierarchy.Contains((type.Module, type.FullName));
            string receiver = statics ? "game.Types." + staticNames[(type.Module, type.FullName)] : playerReceiver || readableNames && inheritedPlayer ? "game.Player" :
                inheritedPlayer ? "((" + className + ")game.Player)" : className;
            RuntimeMemberIndex Describe(RuntimeMemberIndex row, RuntimeMemberDescriptor member, string name, string signature)
            {
                bool anchored = statics || playerReceiver || inheritedPlayer;
                string[]? alternatives = null;
                if (readableNames && statics)
                {
                    string staticAlias = "game.Statics." + staticNames[(type.Module, type.FullName)] + "." + name;
                    alternatives = playerFieldAliases.TryGetValue(member.Id, out string? instanceAlias) ? [staticAlias, instanceAlias] :
                        member == rootMember && player is { IndexField: null, Hop: null } ? [staticAlias, "game.Player"] : [staticAlias];
                }
                if (readableNames && inheritedPlayer) alternatives = ["((global::" + Qualified(className) + ")game.Player)." + name];
                return row with { HelperSignature = signature, HelperName = name == row.Member ? null : name,
                    AccessPath = readableNames && anchored ? receiver + "." + name : null,
                    ReceiverType = readableNames && !anchored ? Qualified(className) : null,
                    HelperType = readableNames ? Qualified(className) : null, AlternatePaths = alternatives };
            }
            foreach (var member in members)
            {
                string name = member.Kind == RuntimeMemberKind.Field ? fieldNames[member.Id] : methodNames[MethodKey(member)];
                string mapped = TypeName(member.ValueType, member.Module)!;
                int row = indexRows[memberIndexes[member.Id]];
                string execution = runtime switch
                {
                    HelperRuntimeKind.UnityMono => "Runs on the game's main thread through Trainer Studio's attached Mono runtime.",
                    HelperRuntimeKind.UnityIl2Cpp => "Runs on the game's main thread through Trainer Studio's attached IL2CPP runtime.",
                    _ when member.Kind == RuntimeMemberKind.Field => clrFieldAccess,
                    HelperRuntimeKind.ClrFramework => "Runs on the verified Terraria build's game thread through the bundled runtime, loaded on first use after attachment.",
                    _ => "Runs on Barotrauma's game thread after runtime setup and launch through Maker or Launcher."
                };
                code.AppendLine($"    /// <summary>{Xml(member.DeclaringType + "." + member.Name)}{(member.IsReadOnly ? " (read-only)" : "")}. {execution}</summary>");
                if (member.Kind == RuntimeMemberKind.Field)
                {
                    emitted.Properties.Add(new(name, mapped, member, !member.IsReadOnly));
                    if (readableNames && member.IsStatic && !statics && (playerReceiver || inheritedPlayer))
                        playerFieldAliases.Add(member.Id, receiver + "." + name);
                    if (member.IsStatic == statics) // Prefer the normal static path over the extra CLR hook alias.
                    {
                        string access = receiver + "." + name;
                        index[row] = Describe(index[row], member, name, mapped + " " + access + (member.IsReadOnly ? " { get; }" : " { get; set; }"));
                        if (FlatScalars.Contains(member.ValueType))
                        {
                            if (playerReceiver) playerRead ??= access;
                            if (statics) staticRead ??= access;
                        }
                        else if ((playerReceiver || statics) && mapped.StartsWith("GameCollection<", StringComparison.Ordinal)) collectionRead ??= access + "?.Page(0, 8).Count";
                    }
                    string fieldTarget = member.IsStatic ? "null" : "_target";
                    string hookTarget = member.IsStatic ? "(_hookMemberId.Length == 0 ? null : _target)" : "_target";
                    string expression = $"GameRuntime.Call(_api, RuntimeMemberOperation.ReadField, {Member(member)}, {fieldTarget}).Value!";
                    code.AppendLine($"    public {mapped} {name}\n    {{\n        get {{ var value = {expression}; return {Read(member.ValueType, member.Module, "value")}; }}");
                    if (!member.IsReadOnly) code.AppendLine(hooks ?
                        $"        set => GameRuntime.WriteAfter(_api, {Member(member)}, {hookTarget}, _hookMemberId, GameRuntime.Value(value, {Lit(member.ValueType)}));" :
                        $"        set => GameRuntime.Call(_api, RuntimeMemberOperation.WriteField, {Member(member)}, {fieldTarget}, GameRuntime.Value(value, {Lit(member.ValueType)}));");
                    code.AppendLine("    }");
                }
                else
                {
                    // A ref or out parameter is a C# ref parameter: its value after the call comes back with the result.
                    var elementTypes = member.ParameterTypes.Select(parameter => parameter.EndsWith('&') ? parameter[..^1] : parameter).ToArray();
                    var parameterTypes = member.ParameterTypes.Select((parameter, i) => (parameter.EndsWith('&') ? "ref " : "") + TypeName(elementTypes[i], member.Module)!).ToArray();
                    string[] argumentNames = readableNames ? SdkParameters(methodParameterNames[member.Id], parameterTypes.Length) :
                        Enumerable.Range(0, parameterTypes.Length).Select(i => "arg" + i).ToArray();
                    string parameters = string.Join(", ", parameterTypes.Select((parameter, i) => parameter + " " + argumentNames[i]));
                    // Arrays and List<T> both project to GameCollection<T>. Keep both underlying calls addressable.
                    if (!signatures.Add(name + "(" + string.Join(",", parameterTypes) + ")")) name = UniqueMethod(name);
                    emitted.Methods.Add(new(name, mapped, parameterTypes, member));
                    index[row] = Describe(index[row], member, name, mapped + " " + receiver + "." + name + "(" + parameters + ")");
                    string args = string.Concat(elementTypes.Select((parameter, i) => ", GameRuntime.Value(" + argumentNames[i] + ", " + Lit(parameter) + ")"));
                    string invoke = $"GameRuntime.Call(_api, RuntimeMemberOperation.InvokeMethod, {Member(member)}, _target{args})";
                    string local = readableNames ? "__helperResult" : "value";
                    if (!member.ParameterTypes.Any(parameter => parameter.EndsWith('&')))
                        code.AppendLine(mapped == "void" ? $"    public void {name}({parameters}) => {invoke};" :
                            $"    public {mapped} {name}({parameters}) {{ var {local} = {invoke}.Value!; return {Read(member.ValueType, member.Module, local)}; }}");
                    else
                    {
                        int returned = 0;
                        string assignments = string.Concat(member.ParameterTypes.Select((parameter, i) => !parameter.EndsWith('&') ? "" :
                            $" {argumentNames[i]} = {Read(elementTypes[i], member.Module, "__helperCall.Items[" + (returned++).ToString(CultureInfo.InvariantCulture) + "]")};"));
                        code.AppendLine($"    public {mapped} {name}({parameters}) {{ var __helperCall = {invoke};{assignments}" +
                            (mapped == "void" ? " }" : $" var {local} = __helperCall.Value!; return {Read(member.ValueType, member.Module, local)}; }}"));
                    }
                }
            }
            var extras = new List<string>();
            if (statics && constants.TryGetValue((type.Module, type.FullName), out var literals))
                foreach (var (field, row) in literals)
                {
                    // Named after fields and methods, so an existing member never changes its name.
                    string name = GameHelperGenerator.UniqueMemberName(names, readableNames ? SdkNaming.Member(field.Name) : Identifier(field.Name), property: true);
                    // A constant is compiled into the helper, so a character is one on every runtime.
                    string mapped = field.FieldType == "System.Char" ? "char" : TypeName(field.FieldType, type.Module)!;
                    extras.Add(name);
                    index[row] = index[row] with { HelperSignature = mapped + " " + receiver + "." + name + " { get; }", HelperName = name == field.Name ? null : name,
                        AccessPath = readableNames ? receiver + "." + name : null, HelperType = readableNames ? Qualified(className) : null };
                    code.AppendLine($"    /// <summary>{Xml(type.FullName + "." + field.Name)}, a constant of the game build this helper was generated from. Reading it does not contact the game.</summary>");
                    code.AppendLine($"    public {mapped} {name} => {ConstantLiteral(field, type.Module)};");
                }
            if (statics && Boxed(type) && !members.Any(member => member.Name == ".ctor" && member.ParameterTypes.Count == 0))
            {
                // An overload of the struct's own constructors when it has any.
                string name = methodNames.TryGetValue(".ctor", out string? constructors) ? constructors : UniqueMethod("New");
                extras.Add(name);
                code.AppendLine($"    /// <summary>A new {Xml(type.FullName)} with every field at its default. Assign it to a game field or pass it to a method to use it.</summary>");
                code.AppendLine($"    public {generatedNames[(type.Module, type.FullName)]} {name}() => GameRuntime.NewDefault<{generatedNames[(type.Module, type.FullName)]}>(_api);");
            }
            // Readable SDKs name methods GetHealth and SetHealth, which leaves Health free for the property a game author wrote.
            if (readableNames)
                foreach (var getter in members.Where(member => member.Kind == RuntimeMemberKind.Method && member.IsStatic == statics && member.Name.Length > 4 &&
                    member.Name.StartsWith("get_", StringComparison.Ordinal) && member.ParameterTypes.Count == 0 && member.ValueType != "System.Void"))
                {
                    string property = SdkNaming.Member(getter.Name[4..]);
                    if (!SyntaxFacts.IsValidIdentifier(property) || names.Contains(property) || names.Contains("get_" + property) || names.Contains("set_" + property)) continue;
                    var setters = members.Where(member => member.Kind == RuntimeMemberKind.Method && member.IsStatic == statics && member.Name == "set_" + getter.Name[4..] &&
                        member.ValueType == "System.Void" && member.ParameterTypes.Count == 1 && member.ParameterTypes[0] == getter.ValueType).ToArray();
                    names.UnionWith([property, "get_" + property, "set_" + property]);
                    extras.AddRange([property, "get_" + property, "set_" + property]);
                    string mapped = TypeName(getter.ValueType, getter.Module)!;
                    code.AppendLine($"    /// <summary>{Xml(getter.DeclaringType + "." + getter.Name[4..])}, the game's own property. Each read or write calls its accessor on the game thread.</summary>");
                    code.AppendLine($"    public {mapped} {property}\n    {{\n        get {{ var __helperResult = GameRuntime.Call(_api, RuntimeMemberOperation.InvokeMethod, {Member(getter)}, _target).Value!; return {Read(getter.ValueType, getter.Module, "__helperResult")}; }}");
                    if (setters.Length == 1)
                        code.AppendLine($"        set => GameRuntime.Call(_api, RuntimeMemberOperation.InvokeMethod, {Member(setters[0])}, _target, GameRuntime.Value(value, {Lit(getter.ValueType)}));");
                    code.AppendLine("    }");
                }
            if (readableNames && !statics)
                classMembers[(type.Module, type.FullName)] = emitted.Properties.SelectMany(property => new[] { property.Name, "get_" + property.Name, "set_" + property.Name })
                    .Concat(emitted.Methods.Select(method => method.Name)).Concat(extras).ToHashSet(StringComparer.Ordinal);
            code.AppendLine("}");
        }
    }

    private static readonly Regex PlayerIdentityWords = new("(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])|[^A-Za-z0-9]+",
        RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));
    private static readonly HashSet<string> NonGameplayPlayerContexts = new(StringComparer.OrdinalIgnoreCase)
        { "sdk", "service", "services", "api", "auth", "authentication", "account", "accounts", "profile", "profiles", "social", "platform", "lobby", "network", "networking", "server", "client", "clone", "copy", "cache", "cached", "dead", "preview", "template", "dummy", "ghost" };
    private static readonly HashSet<string> GameplayRootContexts = new(StringComparer.OrdinalIgnoreCase)
        { "game", "gameplay", "world", "player", "character", "actor", "scene", "level", "main" };
    private static readonly HashSet<string> PlayerStateWords = new(StringComparer.OrdinalIgnoreCase)
        { "health", "hp", "vitality", "life", "stamina", "mana", "ammo", "inventory", "weapon", "position", "velocity", "transform" };
    private static readonly HashSet<string> PlayerBehaviorWords = new(StringComparer.OrdinalIgnoreCase)
        { "heal", "damage", "kill", "revive", "move", "teleport", "jump", "attack", "shoot", "respawn" };

    // A name such as Player can also describe a service account or a cached UI/profile
    // object. Require independent local-root and gameplay evidence; never rank guesses.
    // Verified local-player paths for specific games whose player is not a plainly named static root.
    // Each applies only when every step exists in the catalog with exactly this module, type, name and value type.
    private sealed record KnownPlayerRoot(string Game, string Module, string DeclaringType, string Field, string FieldType,
        int Slot, string ElementType, string ElementField, string PlayerType, string Reason);
    private static readonly KnownPlayerRoot[] KnownPlayerRoots =
    [
        new("Risk of Rain 2", "RoR2.dll", "RoR2.LocalUserManager", "localUsersList", "System.Collections.Generic.List`1<RoR2.LocalUser>",
            0, "RoR2.LocalUser", "<cachedBody>k__BackingField", "RoR2.CharacterBody",
            "LocalUserManager.localUsersList[0].cachedBody, the first local player's survivor body (null outside a run)"),
    ];

    private static GameHelperPlayerRoot? FindRuntimePlayerRoot(RuntimeBindingCatalog catalog,
        Func<string, string, ManagedCatalogType?> resolve, List<string> notes)
    {
        var candidates = new List<GameHelperPlayerRoot>();
        var staticFields = catalog.Members.Where(member => member.Kind == RuntimeMemberKind.Field && member.IsStatic).ToArray();
        foreach (var known in KnownPlayerRoots)
        {
            bool root = staticFields.Any(member => member.Module == known.Module && member.DeclaringType == known.DeclaringType && member.Name == known.Field && member.ValueType == known.FieldType);
            bool hop = catalog.Members.Any(member => member.Kind == RuntimeMemberKind.Field && !member.IsStatic && member.Module == known.Module &&
                member.DeclaringType == known.ElementType && member.Name == known.ElementField && member.ValueType == known.PlayerType);
            if (!root || !hop || resolve(known.PlayerType, known.Module) is not { IsValueType: false, IsEnum: false }) continue;
            notes.Add("Player alias from the known " + known.Game + " path " + known.Reason + ".");
            return new(known.Module, known.DeclaringType, known.Field, known.FieldType, known.Module, known.PlayerType, null, known.Reason)
                { Hop = new(known.Slot, known.Module, known.ElementType, known.ElementField) };
        }
        var staticByOwner = staticFields.ToLookup(member => (member.Module, member.DeclaringType));
        bool ambiguousIndex = false;
        foreach (var root in staticFields)
        {
            bool array = root.ValueType.EndsWith("[]", StringComparison.Ordinal);
            string elementName = array ? root.ValueType[..^2] : root.ValueType;
            string shortType = Short(elementName), noun = shortType.EndsWith("Character", StringComparison.OrdinalIgnoreCase) ? "character" : "player";
            if (!shortType.EndsWith("Player", StringComparison.OrdinalIgnoreCase) && !shortType.EndsWith("Character", StringComparison.OrdinalIgnoreCase)) continue;
            if (!array && !LocalName(root.Name, noun, index: false)) continue;
            if (array && !CollectionName(root.Name, noun)) continue;
            if (Words(root.Module + "." + root.DeclaringType + "." + root.Name).Any(NonGameplayPlayerContexts.Contains) ||
                !Words(root.DeclaringType).Any(GameplayRootContexts.Contains)) continue;
            var type = resolve(elementName, root.Module);
            if (type is null || type.IsEnum || type.IsValueType || type.IsGeneric ||
                Words(type.Module + "." + type.FullName).Any(NonGameplayPlayerContexts.Contains) || !GameplayActor(type)) continue;
            string? index = null;
            if (array)
            {
                var indexes = staticByOwner[(root.Module, root.DeclaringType)].Where(member => member.ValueType == "System.Int32" && LocalName(member.Name, noun, index: true)).ToArray();
                if (indexes.Length > 1) { ambiguousIndex = true; continue; }
                if (indexes.Length != 1) continue;
                index = indexes[0].Name;
            }
            string reason = Short(root.DeclaringType) + "." + root.Name + (index is null ? "" : "[" + Short(root.DeclaringType) + "." + index + "]");
            candidates.Add(new(root.Module, root.DeclaringType, root.Name, root.ValueType, type.Module, type.FullName, index, reason));
        }
        if (ambiguousIndex || candidates.Count > 1)
        {
            notes.Add("Several local gameplay player roots or selectors are possible; no player alias was selected. Use game.Types to choose an explicit path.");
            return null;
        }
        if (candidates.Count == 0)
        {
            notes.Add("No unambiguous local gameplay player root was found. Use game.Types to explore the API without a player alias.");
            return null;
        }
        notes.Add("Player alias from an explicit local/controlled gameplay root: " + candidates[0].Reason + ".");
        return candidates[0];

        bool GameplayActor(ManagedCatalogType type)
        {
            bool state = false, behavior = false, health = false, spatial = false;
            var seen = new HashSet<(string, string)>();
            for (var current = type; current is not null && seen.Count < 32 && seen.Add((current.Module, current.FullName)); current = resolve(current.BaseType, current.Module))
            {
                if (current.BaseType is "UnityEngine.MonoBehaviour" or "UnityEngine.Behaviour" or "UnityEngine.Component") return true;
                foreach (var field in current.Fields.Where(field => !field.IsStatic && !field.IsLiteral))
                {
                    var words = Words(field.Name); state |= words.Any(PlayerStateWords.Contains);
                    health |= words.Any(word => word.Equals("health", StringComparison.OrdinalIgnoreCase) || word.Equals("hp", StringComparison.OrdinalIgnoreCase) || word.Equals("vitality", StringComparison.OrdinalIgnoreCase));
                    spatial |= field.FieldType is "UnityEngine.Vector2" or "UnityEngine.Vector3" or "Microsoft.Xna.Framework.Vector2" || words.Any(word => word.Equals("position", StringComparison.OrdinalIgnoreCase) || word.Equals("transform", StringComparison.OrdinalIgnoreCase));
                }
                behavior |= current.MethodSignatures.Any(method => !method.IsStatic && Words(method.Name).Any(PlayerBehaviorWords.Contains));
            }
            return state && behavior || health && spatial;
        }
        static bool CollectionName(string name, string noun)
        {
            string normalized = Identifier(name);
            return normalized == noun || normalized == noun + "s" || normalized.EndsWith(noun + "s", StringComparison.Ordinal) && LocalName(name, noun + "s", index: false);
        }
        static bool LocalName(string name, string noun, bool index)
        {
            string normalized = Identifier(name);
            foreach (string prefix in new[] { "my", "local", "current", "controlled", "main", "active", "own" })
                if (normalized == prefix + noun || index && (normalized == prefix + noun + "index" || normalized == prefix + noun + "slot") || !index && normalized == prefix) return true;
            return false;
        }
        static string Identifier(string name)
        {
            if (name.StartsWith('<') && name.EndsWith(">k__BackingField", StringComparison.Ordinal)) name = name[1..name.IndexOf('>')];
            if (name.StartsWith("m_", StringComparison.Ordinal)) name = name[2..];
            return string.Concat(name.Where(char.IsLetterOrDigit)).ToLowerInvariant();
        }
        static string Short(string fullName) => fullName[(Math.Max(fullName.LastIndexOf('.'), fullName.LastIndexOf('+')) + 1)..];
        static string[] Words(string value) => PlayerIdentityWords.Split(value).Where(word => word.Length > 0).ToArray();
    }

    private static string? Element(string type) => type.EndsWith("[]", StringComparison.Ordinal) ? type[..^2] :
        type.StartsWith("System.Collections.Generic.List`1<", StringComparison.Ordinal) && type.EndsWith('>') ? type[34..^1] : null;
    // Arrays, List<T> and the other generic sequences the managed runtimes can list in pages.
    private static string? SequenceElement(string type)
    {
        if (Element(type) is { } element) return element;
        if (!type.EndsWith('>')) return null;
        foreach (string prefix in SequenceTypes)
            if (type.StartsWith(prefix, StringComparison.Ordinal)) return type[prefix.Length..^1];
        return null;
    }
    private static (string Key, string Value)? DictionaryArguments(string type)
    {
        if (!type.EndsWith('>')) return null;
        foreach (string prefix in DictionaryTypes)
        {
            if (!type.StartsWith(prefix, StringComparison.Ordinal)) continue;
            // The separator of the two type arguments is the comma outside any nested argument list.
            string arguments = type[prefix.Length..^1];
            for (int i = 0, depth = 0; i < arguments.Length; i++)
            {
                if (arguments[i] == '<') depth++;
                else if (arguments[i] == '>') depth--;
                else if (arguments[i] == ',' && depth == 0) return i == 0 || i == arguments.Length - 1 ? null : (arguments[..i], arguments[(i + 1)..]);
            }
            return null;
        }
        return null;
    }
    // A type the game-side runtime names exactly as the metadata does, so a value of it can be held by reference.
    private static bool Nameable(string type) => type.Length is > 0 and <= 1024 && !string.IsNullOrWhiteSpace(type) && !type.Any(char.IsControl) &&
        type is not ("System.Void" or "System.TypedReference") && type.IndexOfAny(['!', '*', '&']) < 0 &&
        !type.Contains("[,", StringComparison.Ordinal) && !type.Contains("<unknown", StringComparison.Ordinal) && !type.Contains("<invalid", StringComparison.Ordinal);
    private sealed class Candidate(RuntimeMemberIndex row)
    {
        public RuntimeMemberIndex Row { get; } = row;
        public RuntimeMemberDescriptor? Member { get; init; }
        public IReadOnlyList<string>? ParameterNames { get; init; }
        /// <summary>Only the wide catalog shape of the managed runtimes can bind this member.</summary>
        public bool ExtendedOnly { get; init; }
        public (ManagedCatalogType Type, ManagedCatalogField Field)? Component { get; init; }
        public ManagedCatalogField? Constant { get; init; }
        public (string Module, string Type) Owner { get; init; }
    }
    private static string Signature(string result, IEnumerable<string> arguments) => result + "(" + string.Join(",", arguments) + ")";
    private static string CanonicalInteropType(string type)
    {
        type = type.Replace("Il2CppSystem.", "System.", StringComparison.Ordinal);
        foreach (string prefix in new[] { "Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray`1<", "Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray`1<" })
            if (type.StartsWith(prefix, StringComparison.Ordinal) && type.EndsWith('>')) return type[prefix.Length..^1] + "[]";
        return type == "Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStringArray" ? "System.String[]" : type;
    }
    private static string Identifier(string name)
    {
        if (name.StartsWith('<') && name.EndsWith(">k__BackingField", StringComparison.Ordinal)) name = name[1..name.IndexOf('>')];
        if (SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None) return "@" + name;
        return SyntaxFacts.IsValidIdentifier(name) ? name : GameHelperGenerator.Identifier(name, "Member");
    }

    private static string[] SdkParameters(IReadOnlyList<string> metadataNames, int count)
    {
        var result = new string[count];
        var used = new HashSet<string>(StringComparer.Ordinal)
            { "_api", "_target", "__helperItem", "__helperResult", "__helperCall", "GameRuntime", "RuntimeMemberOperation" };
        // Reserve valid metadata names before filling gaps, including a real parameter named arg0.
        for (int i = 0; i < Math.Min(count, metadataNames.Count); i++)
        {
            string raw = metadataNames[i];
            if (string.IsNullOrEmpty(raw) || raw.Length > 160 || raw.Any(ch => ch != '_' && !char.IsLetterOrDigit(ch))) continue;
            bool keyword = SyntaxFacts.GetKeywordKind(raw) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(raw) != SyntaxKind.None;
            if ((keyword || SyntaxFacts.IsValidIdentifier(raw)) && used.Add(raw)) result[i] = keyword ? "@" + raw : raw;
        }
        for (int i = 0; i < result.Length; i++)
            if (result[i] is null)
            {
                int slot = i;
                string name;
                do name = "arg" + slot++; while (!used.Add(name));
                result[i] = name;
            }
        return result;
    }
    private static string Lit(string value) => SymbolDisplay.FormatLiteral(value, true);
    private static string Xml(string value) => System.Security.SecurityElement.Escape(value.Replace('\r', ' ').Replace('\n', ' ')) ?? "";

    private const string CommonSource = """
        public readonly record struct GameVector2(float X, float Y);
        public readonly record struct GameXnaVector2(float X, float Y);
        public readonly record struct GameVector3(float X, float Y, float Z);
        public readonly record struct GameVector4(float X, float Y, float Z, float W);
        public readonly record struct GameQuaternion(float X, float Y, float Z, float W);
        /// <summary>A small game value struct passed by value; its scalar fields cross the runtime boundary by name.</summary>
        public interface IGameStruct { RuntimeValue ToRuntimeValue(string type); }
        /// <summary>The game type a generated class, struct or enum stands for, as module|full name.</summary>
        [global::System.AttributeUsage(global::System.AttributeTargets.Class | global::System.AttributeTargets.Struct | global::System.AttributeTargets.Enum)]
        internal sealed class GameTypeAttribute : global::System.Attribute
        {
            internal string Identity { get; }
            internal GameTypeAttribute(string identity) => Identity = identity;
        }
        internal interface IGameRetarget { GameObject Retarget(RuntimeTarget target); }
        public class GameObject
        {
            protected readonly ITrainerScriptApi _api;
            protected readonly RuntimeTarget? _target;
            protected readonly string _hookMemberId;
            // A number, text or enum the game returned or will receive in place of an object reference.
            private readonly RuntimeValue? _literal;
            internal GameObject(ITrainerScriptApi api, RuntimeTarget? target, string hookMemberId = "") { _api = api; _target = target; _hookMemberId = hookMemberId; }
            internal GameObject(RuntimeValue literal, ITrainerScriptApi api) { _api = api; _target = null; _hookMemberId = ""; _literal = literal; }
            internal ITrainerScriptApi HelperApi => _api;
            internal RuntimeTarget? HelperTarget => _target;
            internal RuntimeValue? HelperLiteral => _literal;
            public RuntimeValue ToRuntimeValue() => _literal is not null ? GameRuntime.Copy(_literal) :
                _target is null ? new() { IsNull = true } : GameRuntime.Call(_api, RuntimeMemberOperation.ResolveObject, "", _target).Value!;
            internal RuntimeValue ToRuntimeValue(string parameterType)
            {
                if (_literal is not null)
                {
                    // An Object parameter receives the value boxed as what it is; any other parameter declares its type.
                    var literal = GameRuntime.Copy(_literal);
                    if (parameterType.Length != 0 && parameterType != "System.Object" && literal.Components.Count == 0) literal.TypeName = parameterType;
                    return literal;
                }
                // Re-resolving a boxed value by its concrete type would lose its object identity.
                // The game validates the handle's lease and assignability when consuming the argument.
                var value = _target is { Handle.Length: > 0, Path.Count: 0 }
                    ? new RuntimeValue { Handle = _target.Handle } : ToRuntimeValue();
                value.TypeName = parameterType;
                return value;
            }
            public override string ToString() => _literal is not null ? _literal.Text : base.ToString()!;
        }
        /// <summary>Helpers every game object has. They are extension methods so that no game member is renamed to make room for them.</summary>
        public static partial class GameObjectExtensions
        {
            /// <summary>True when the object this refers to exists right now. A path such as game.Player is followed again on every use, so it can be null between sessions.</summary>
            public static bool Exists(this GameObject? value)
            {
                if (value is null) return false;
                if (value.HelperLiteral is not null) return true;
                if (value.HelperTarget is null) return false;
                try { return !value.ToRuntimeValue().IsNull; }
                catch (InvalidOperationException error) when (GameRuntime.Missing(error.Message)) { return false; }
            }
            /// <summary>The full name of the object's actual type in the game, which may derive from the type this value is declared as. Empty for null.</summary>
            public static string RuntimeTypeName(this GameObject value)
            {
                var resolved = value.ToRuntimeValue();
                return resolved.IsNull ? "" : resolved.TypeName;
            }
            /// <summary>True when the object is a T or derives from it.</summary>
            public static bool Is<T>(this GameObject? value) where T : GameObject
            {
                if (value is null || value.HelperLiteral is not null || value.HelperTarget is null) return false;
                var resolved = value.ToRuntimeValue();
                if (resolved.IsNull || resolved.Handle.Length == 0) return false;
                if (typeof(T) == typeof(GameObject)) return true;
                string identity = GameRuntime.IdentityOf(typeof(T));
                return GameRuntime.Derives(resolved.TypeName, identity) || GameRuntime.Exact(value.HelperApi, resolved, identity);
            }
            /// <summary>The same object as the more specific type T. Throws when it is not a T.</summary>
            public static T As<T>(this GameObject value) where T : GameObject => value.Is<T>() ? value.Reinterpret<T>() :
                throw new InvalidCastException("The game object is " + (value.Exists() ? value.RuntimeTypeName() : "null") + ", not " + typeof(T).Name + ".");
            /// <summary>The same object as T, or null when it is not a T.</summary>
            public static T? TryAs<T>(this GameObject? value) where T : GameObject => value.Is<T>() ? value!.Reinterpret<T>() : null;
            /// <summary>The same object as T without asking the game first. The game still refuses a member of T on an object that is not one.</summary>
            public static T Reinterpret<T>(this GameObject value) where T : GameObject => GameRuntime.Create<T>(value.HelperApi, value.HelperTarget);
            /// <summary>Holds the object this refers to right now. Later uses skip the path and keep the same object even if the path moves on; the hold ends with the script run or after two idle minutes.</summary>
            public static T Pin<T>(this T value) where T : GameObject
            {
                var resolved = value.ToRuntimeValue();
                if (resolved.IsNull) throw new InvalidOperationException("The object is null or unavailable right now.");
                if (resolved.Handle.Length == 0) throw new InvalidOperationException("A " + resolved.TypeName + " value has no object to hold.");
                var target = new RuntimeTarget { Handle = resolved.Handle };
                return value is IGameRetarget retarget ? (T)retarget.Retarget(target) : GameRuntime.Create<T>(value.HelperApi, target);
            }
            /// <summary>Lists an object the typed API only knows as an object, such as a returned array, as a collection of T.</summary>
            public static GameCollection<T> AsCollection<T>(this GameObject value)
            {
                var api = value.HelperApi;
                return new(api, value.HelperTarget, item => GameRuntime.FromValue<T>(api, item), "");
            }
        }
        public sealed partial class GameCollection<T> : GameObject, global::System.Collections.Generic.IEnumerable<T>, IGameRetarget
        {
            private readonly Func<RuntimeValue,T> _convert;
            private readonly string _elementType;
            internal GameCollection(ITrainerScriptApi api, RuntimeTarget? target, Func<RuntimeValue,T> convert, string elementType) : base(api, target) { _convert = convert; _elementType = elementType; }
            GameObject IGameRetarget.Retarget(RuntimeTarget target) => new GameCollection<T>(_api, target, _convert, _elementType);
            /// <summary>The number of elements right now.</summary>
            public int Count
            {
                get
                {
                    _api.Cancellation.ThrowIfCancellationRequested();
                    var result = _api.RuntimeMember(new() { BindingId = GameRuntime.Binding, Operation = RuntimeMemberOperation.BrowseCollection, Target = _target, Offset = 0, Count = 1 });
                    GameRuntime.Check(result); return result.Total;
                }
            }
            /// <summary>Every element, read 64 at a time while you enumerate. Works with foreach and LINQ.</summary>
            public global::System.Collections.Generic.IEnumerator<T> GetEnumerator()
            {
                for (int offset = 0; offset <= 1000000;)
                {
                    _api.Cancellation.ThrowIfCancellationRequested();
                    var result = _api.RuntimeMember(new() { BindingId = GameRuntime.Binding, Operation = RuntimeMemberOperation.BrowseCollection, Target = _target, Offset = offset, Count = 64 });
                    GameRuntime.Check(result);
                    foreach (var item in result.Items) yield return _convert(item);
                    offset += result.Items.Count;
                    if (!result.HasMore || result.Items.Count == 0) yield break;
                }
            }
            global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            public IReadOnlyList<T> Page(int offset = 0, int count = 64)
            {
                var result = _api.RuntimeMember(new() { BindingId = GameRuntime.Binding, Operation = RuntimeMemberOperation.BrowseCollection, Target = _target, Offset = offset, Count = count });
                GameRuntime.Check(result); return result.Items.Select(_convert).ToArray();
            }
            public T At(int index)
            {
                var result = _api.RuntimeMember(new() { BindingId = GameRuntime.Binding, Operation = RuntimeMemberOperation.BrowseCollection, Target = _target, Offset = index, Count = 1 });
                GameRuntime.Check(result);
                if (result.Items.Count != 1) throw new InvalidOperationException("The collection index is outside its current count.");
                return _convert(result.Items[0]);
            }
            public void SetAt(int index, T value)
            {
                _api.Cancellation.ThrowIfCancellationRequested();
                var result = _api.RuntimeMember(new() { BindingId = GameRuntime.Binding, Operation = RuntimeMemberOperation.WriteCollectionItem,
                    Target = _target, Offset = index, Arguments = new() { GameRuntime.Value(value, _elementType.Substring(_elementType.IndexOf('|') + 1)) } });
                GameRuntime.Check(result);
            }
            public T ByKey(string fieldName, object key)
            {
                var member = GameRuntime.Key(_elementType, fieldName);
                var target = new RuntimeTarget { Handle = _target?.Handle ?? "", Path = new(_target?.Path ?? new()) };
                target.Path.Add(new() { KeyMemberId = member.Id, KeyValue = GameRuntime.Value(key, member.Type) });
                return _convert(GameRuntime.Call(_api, RuntimeMemberOperation.ResolveObject, "", target).Value!);
            }
        }
        internal static partial class GameRuntime
        {
            internal const string Binding = "__BINDING__";
            private static readonly string[] Members = Resource<string[]>("TrainerHelper.Members");
            private static readonly Lazy<Dictionary<string,string[]>> Keys = new(() => Resource<Dictionary<string,string[]>>("TrainerHelper.Keys"));
            private static readonly Lazy<Dictionary<string,string>> KeyParents = new(() => Resource<Dictionary<string,string>>("TrainerHelper.KeyParents"));
            internal static string Member(int index) => Members[index];
            private static readonly Lazy<global::System.Linq.ILookup<string,string>> TypeKeys = new(() =>
                KeyParents.Value.Keys.Concat(KeyParents.Value.Values).Distinct().ToLookup(key => key.Substring(key.IndexOf('|') + 1)));
            private static readonly global::System.Collections.Concurrent.ConcurrentDictionary<global::System.Type, global::System.Reflection.ConstructorInfo?> Constructors = new();
            internal static void Release(ITrainerScriptApi api) => Call(api, RuntimeMemberOperation.ReleaseHandles, "", null);
            internal static RuntimeValue Copy(RuntimeValue value) => new()
                { TypeName = value.TypeName, Text = value.Text, Handle = value.Handle, IsNull = value.IsNull, Components = new(value.Components) };
            // The game's wording for a path that currently leads nowhere, as opposed to a failed or refused request.
            internal static bool Missing(string message) => message.Contains("null or incompatible", StringComparison.Ordinal) || message.Contains("slot is unavailable", StringComparison.Ordinal) ||
                message.Contains("collection is null", StringComparison.Ordinal) || message.Contains("key is missing or ambiguous", StringComparison.Ordinal) || message.Contains("handle expired", StringComparison.Ordinal);
            internal static GameObject Opaque(ITrainerScriptApi api, RuntimeValue value) => value.IsNull ? null! :
                value.Handle.Length != 0 ? new GameObject(api, new RuntimeTarget { Handle = value.Handle }) : new GameObject(Copy(value), api);
            internal static T Create<T>(ITrainerScriptApi api, RuntimeTarget? target) where T : GameObject => (T)Create(typeof(T), api, target);
            internal static GameObject Create(global::System.Type type, ITrainerScriptApi api, RuntimeTarget? target)
            {
                if (type == typeof(GameObject)) return new GameObject(api, target);
                var constructor = Constructors.GetOrAdd(type, static wanted => wanted.GetConstructors(global::System.Reflection.BindingFlags.Instance | global::System.Reflection.BindingFlags.NonPublic)
                    .FirstOrDefault(candidate =>
                    {
                        var parameters = candidate.GetParameters();
                        return parameters.Length is 2 or 3 && parameters[0].ParameterType == typeof(ITrainerScriptApi) && parameters[1].ParameterType == typeof(RuntimeTarget) &&
                            (parameters.Length == 2 || parameters[2].ParameterType == typeof(string));
                    })) ?? throw new ArgumentException(type.Name + " is not a game object type of this helper. For a collection use AsCollection<T>().");
                return (GameObject)constructor.Invoke(constructor.GetParameters().Length == 2 ? new object?[] { api, target } : new object?[] { api, target, "" });
            }
            internal static string IdentityOf(global::System.Type type) =>
                (global::System.Attribute.GetCustomAttribute(type, typeof(GameTypeAttribute), false) as GameTypeAttribute)?.Identity
                ?? throw new ArgumentException(type.Name + " is not a generated game type.");
            // Follows the class hierarchy recorded when the helper was generated. The game reports a type by name only.
            internal static bool Derives(string concrete, string wanted)
            {
                if (concrete == wanted.Substring(wanted.IndexOf('|') + 1)) return true;
                foreach (string start in TypeKeys.Value[concrete])
                {
                    string current = start;
                    for (int depth = 0; depth < 64 && KeyParents.Value.TryGetValue(current, out var parent); depth++)
                    {
                        if (parent == wanted) return true;
                        current = parent;
                    }
                }
                return false;
            }
            // Runtimes that resolve types by name also answer for interfaces and types outside the recorded hierarchy.
            static partial void ExactInstance(ITrainerScriptApi api, RuntimeValue resolved, string identity, ref bool? result);
            internal static bool Exact(ITrainerScriptApi api, RuntimeValue resolved, string identity)
            {
                bool? result = null;
                ExactInstance(api, resolved, identity, ref result);
                return result ?? false;
            }
            internal static T FromValue<T>(ITrainerScriptApi api, RuntimeValue value)
            {
                if (value.IsNull) return default!;
                var type = global::System.Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
                if (typeof(GameObject).IsAssignableFrom(type))
                {
                    if (value.Handle.Length != 0) return (T)(object)Create(type, api, new RuntimeTarget { Handle = value.Handle });
                    return type == typeof(GameObject) ? (T)(object)new GameObject(Copy(value), api) : throw new InvalidCastException("The game returned " + value.TypeName + ", not an object.");
                }
                if (type == typeof(GameVector2)) return (T)(object)GameVector2(value);
                if (type == typeof(GameXnaVector2)) return (T)(object)GameXnaVector2(value);
                if (type == typeof(GameVector3)) return (T)(object)GameVector3(value);
                if (type == typeof(GameVector4)) return (T)(object)GameVector4(value);
                if (type == typeof(GameQuaternion)) return (T)(object)GameQuaternion(value);
                if (typeof(IGameStruct).IsAssignableFrom(type))
                    return (T)type.GetMethod("FromRuntime", global::System.Reflection.BindingFlags.Static | global::System.Reflection.BindingFlags.NonPublic)!.Invoke(null, new object[] { value })!;
                if (value.Handle.Length != 0 || value.Components.Count != 0) throw new InvalidCastException("The game returned " + value.TypeName + ", which is not a " + type.Name + ". Read it as a GameObject.");
                if (type == typeof(string) || type == typeof(object)) return (T)(object)value.Text;
                if (type == typeof(bool)) return (T)(object)value.Text.Equals("true", StringComparison.OrdinalIgnoreCase);
                if (type == typeof(char)) return value.Text.Length == 1 ? (T)(object)value.Text[0] : throw new InvalidCastException("The game returned text, not a single character.");
                if (type.IsEnum) return (T)Enum.ToObject(type, Convert.ChangeType(value.Text, Enum.GetUnderlyingType(type), CultureInfo.InvariantCulture));
                return (T)Convert.ChangeType(value.Text, type, CultureInfo.InvariantCulture);
            }
            private static T Resource<T>(string name)
            {
                using var stream = typeof(GameRuntime).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException("The helper resource is missing.");
                return global::System.Text.Json.JsonSerializer.Deserialize<T>(stream)!;
            }
            internal static (string Id,string Type) Key(string type, string field)
            {
                for (int depth = 0; depth < 64; depth++)
                {
                    if (Keys.Value.TryGetValue(type + "|" + field, out var key)) return (key[0], key[1]);
                    if (!KeyParents.Value.TryGetValue(type, out type!)) break;
                }
                throw new ArgumentException("Choose an integral, enum, or string field from this element type.");
            }
            internal static RuntimeTarget? Target(RuntimeValue value) => value.IsNull ? null : new() { Handle = value.Handle };
            internal static void Check(RuntimeMemberResult result) { if (!result.Success) throw new InvalidOperationException(result.Message); }
            internal static RuntimeMemberResult Call(ITrainerScriptApi api, RuntimeMemberOperation operation, string member, RuntimeTarget? target, params RuntimeValue[] arguments)
            {
                api.Cancellation.ThrowIfCancellationRequested();
                var result = api.RuntimeMember(new() { BindingId = Binding, Operation = operation, MemberId = member, Target = target, Arguments = arguments.ToList() });
                Check(result); return result;
            }
            internal static RuntimeValue Value<T>(T value, string type)
            {
                if (value is GameObject instance) return instance.ToRuntimeValue(type);
                if (value is GameVector2 v2) return Vector(type, v2.X, v2.Y);
                if (value is GameXnaVector2 xna2) return Vector(type, xna2.X, xna2.Y);
                if (value is GameVector3 v3) return Vector(type, v3.X, v3.Y, v3.Z);
                if (value is GameVector4 v4) return Vector(type, v4.X, v4.Y, v4.Z, v4.W);
                if (value is GameQuaternion quaternion) return Vector(type, quaternion.X, quaternion.Y, quaternion.Z, quaternion.W);
                if (value is IGameStruct structure) return structure.ToRuntimeValue(type);
                var result = RuntimeValue.From(value); result.TypeName = type;
                if (value is Enum item) result.Text = Convert.ToString(Convert.ChangeType(item, Enum.GetUnderlyingType(item.GetType()), CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)!;
                return result;
            }
            private static RuntimeValue Vector(string type, params float[] parts)
            {
                string[] names = type.StartsWith("Microsoft.Xna.", StringComparison.Ordinal) ? new[] { "X", "Y", "Z", "W" } : new[] { "x", "y", "z", "w" };
                var result = new RuntimeValue { TypeName = type };
                for (int i=0;i<parts.Length;i++) result.Components[names[i]] = parts[i].ToString("R", CultureInfo.InvariantCulture);
                return result;
            }
            internal static RuntimeValue Struct(string type, params (string Name, string Text)[] parts)
            {
                var result = new RuntimeValue { TypeName = type };
                foreach (var part in parts) result.Components[part.Name] = part.Text;
                return result;
            }
            internal static string Text<T>(T value) => value switch
            {
                bool flag => flag ? "true" : "false", float single => single.ToString("R", CultureInfo.InvariantCulture),
                double number => number.ToString("R", CultureInfo.InvariantCulture), _ => Convert.ToString(value, CultureInfo.InvariantCulture)!
            };
            internal static T Component<T>(RuntimeValue value, string name) =>
                (T)Convert.ChangeType(value.Components.TryGetValue(name, out var part) ? part : throw new InvalidOperationException("The game value has no " + name + " component."), typeof(T), CultureInfo.InvariantCulture);
            private static float Part(RuntimeValue value, string name) => float.Parse(value.Components.TryGetValue(name, out var part) ? part : value.Components[name.ToUpperInvariant()], CultureInfo.InvariantCulture);
            internal static GameVector2 GameVector2(RuntimeValue value) => new(Part(value,"x"), Part(value,"y"));
            internal static GameXnaVector2 GameXnaVector2(RuntimeValue value) => new(Part(value,"x"), Part(value,"y"));
            internal static GameVector3 GameVector3(RuntimeValue value) => new(Part(value,"x"), Part(value,"y"), Part(value,"z"));
            internal static GameVector4 GameVector4(RuntimeValue value) => new(Part(value,"x"), Part(value,"y"), Part(value,"z"), Part(value,"w"));
            internal static GameQuaternion GameQuaternion(RuntimeValue value) => new(Part(value,"x"), Part(value,"y"), Part(value,"z"), Part(value,"w"));
        }
        """;

    private const string FrameworkHookSource = """
        internal static partial class GameRuntime
        {
            private static readonly Lazy<Dictionary<string,string[]>> AfterMethods = new(() => Resource<Dictionary<string,string[]>>("TrainerHelper.AfterMethods"));
            private static readonly Lazy<Dictionary<string,string[]>> AfterFields = new(() => Resource<Dictionary<string,string[]>>("TrainerHelper.AfterFields"));
            internal static RuntimeTarget RequireHookTarget(RuntimeTarget? target)
            {
                if (target is null || target.Handle.Length != 0 || target.Path.Count == 0)
                    throw new InvalidOperationException("Persistent overrides need a stable game path such as game.Player, not a temporary object handle.");
                return target;
            }
            internal static string AfterMember(string type, string name, bool method)
            {
                var members = method ? AfterMethods.Value : AfterFields.Value;
                for (int depth = 0; depth < 64; depth++)
                {
                    if (members.TryGetValue(type + "|" + name, out var matches))
                    {
                        if (matches.Length == 1) return matches[0];
                        throw new ArgumentException("The selected member is ambiguous on this exact game type.");
                    }
                    if (!KeyParents.Value.TryGetValue(type, out type!)) break;
                }
                throw new ArgumentException(method ? "Choose a parameterless instance method returning void on this game type." : "Choose a writable numeric, Boolean, or enum field on this game type.");
            }
            internal static void WriteAfter(ITrainerScriptApi api, string member, RuntimeTarget? target, string hookMemberId, RuntimeValue value)
            {
                if (hookMemberId.Length == 0) { Call(api, RuntimeMemberOperation.WriteField, member, target, value); return; }
                api.Cancellation.ThrowIfCancellationRequested();
                var result = api.RuntimeMember(new() { BindingId = Binding, Operation = RuntimeMemberOperation.SetAfterMethod,
                    MemberId = member, HookMemberId = hookMemberId, Target = RequireHookTarget(target), Arguments = new() { value } });
                Check(result);
            }
            internal static void ClearAfter(ITrainerScriptApi api, RuntimeTarget? target, string type, string methodName, string fieldName)
            {
                api.Cancellation.ThrowIfCancellationRequested();
                var result = api.RuntimeMember(new() { BindingId = Binding, Operation = RuntimeMemberOperation.ClearAfterMethod,
                    MemberId = AfterMember(type, fieldName, method: false), HookMemberId = AfterMember(type, methodName, method: true), Target = RequireHookTarget(target) });
                Check(result);
            }
        }
        """;
}
