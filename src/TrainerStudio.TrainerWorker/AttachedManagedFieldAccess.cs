using System.Runtime.CompilerServices;
using TrainerStudio.Core;
using TrainerStudio.HelperRuntime.ClrFramework;

namespace TrainerStudio.TrainerWorker;

/// <summary>Adapts generated field facades to named, external CLR inspection. No game-side code is loaded.</summary>
internal static class AttachedManagedFieldAccess
{
    private static readonly ConditionalWeakTable<RuntimeBindingCatalog, FieldIndex> Fields = new();
    private static readonly ConditionalWeakTable<RuntimeBindingCatalog, TerrariaClientAccess> TerrariaAccess = new();

    internal static IReadOnlyList<ManagedFieldPrecondition> Preconditions(RuntimeBindingCatalog catalog, RuntimeMemberRequest request, string executablePath)
    {
        if (catalog.Runtime != HelperRuntimeKind.ClrFramework || request.Operation != RuntimeMemberOperation.WriteField ||
            !Path.GetFileName(executablePath).Equals("Terraria.exe", StringComparison.OrdinalIgnoreCase)) return [];
        var menu = GameField("Terraria.Main", "gameMenu", "System.Boolean", true);
        var network = GameField("Terraria.Main", "netMode", "System.Int32", true);
        var players = GameField("Terraria.Main", "player", "Terraria.Player[]", true);
        var index = GameField("Terraria.Main", "myPlayer", "System.Int32", true);
        var active = GameField("Terraria.Player", "active", "System.Boolean", false);
        bool joined = TerrariaAccess.GetValue(catalog, value => new TerrariaClientAccess(value)).AllowsField(request);
        const string worldRequired = "Terraria writes require a loaded world.";
        return [new(Read(menu), "false", worldRequired), new(Read(network), "0",
                joined ? "This control requires a single-player or joined-client world." : "This Terraria write is single-player only.", joined ? "1" : null),
            new(Read(active, new() { MemberId = players.Id }, new() { IndexMemberId = index.Id }), "true", "Terraria's local player is not active.")];

        RuntimeMemberDescriptor GameField(string owner, string name, string type, bool isStatic)
        {
            var matches = catalog.Members.Where(member => member.Module.Equals("Terraria.exe", StringComparison.OrdinalIgnoreCase) &&
                member.Kind == RuntimeMemberKind.Field && member.DeclaringType == owner && member.Name == name && member.ValueType == type && member.IsStatic == isStatic).ToArray();
            if (matches.Length != 1) throw new InvalidOperationException("The generated helper is missing Terraria's exact world/player context fields. Regenerate the helper.");
            return matches[0];
        }
        ManagedFieldRecipe Read(RuntimeMemberDescriptor field, params RuntimePathStep[] path) => Translate(catalog, new()
        {
            BindingId = catalog.BindingId, Operation = RuntimeMemberOperation.ReadField, MemberId = field.Id,
            Target = path.Length == 0 ? null : new RuntimeTarget { Path = path.ToList() }
        }).Recipe;
    }

    internal static ManagedFieldRequest Translate(RuntimeBindingCatalog catalog, RuntimeMemberRequest request) =>
        TryTranslate(catalog, request, out _) ?? throw Unsupported("This field needs the game's helper runtime");

    /// <summary>Choose the external scalar resolver before executing a request. Handles and non-scalar values belong to the game thread.</summary>
    internal static ManagedFieldRequest? TryTranslate(RuntimeBindingCatalog catalog, RuntimeMemberRequest request, out string valueType)
    {
        valueType = "";
        if (catalog.Runtime is not (HelperRuntimeKind.ClrFramework or HelperRuntimeKind.Barotrauma) ||
            request.Operation is not (RuntimeMemberOperation.ReadField or RuntimeMemberOperation.WriteField)) return null;
        HelperRuntimeValidation.Validate(request);
        var fields = Fields.GetValue(catalog, value => new FieldIndex(value));
        var member = fields.Require(request.MemberId);
        valueType = member.ValueType;
        bool write = request.Operation == RuntimeMemberOperation.WriteField;
        if (request.Arguments.Count != (write ? 1 : 0))
            throw new ArgumentException("Reading a field takes no arguments; writing a field needs exactly one value.");
        if (write && member.IsReadOnly) throw new InvalidOperationException("The generated field is read-only.");
        bool hasHandle = request.Target?.Handle.Length > 0;
        bool hasTarget = hasHandle || request.Target?.Path.Count > 0;
        if (member.IsStatic && hasTarget) throw new ArgumentException("A static field does not accept an object target.");
        if (!member.IsStatic && !hasTarget) throw new ArgumentException("An instance field requires a game object target.");
        if (hasHandle || fields.Scalar(member) is not { } scalar) return null;

        ManagedFieldRecipe recipe;
        if (member.IsStatic)
        {
            recipe = Root(member);
        }
        else
        {
            var path = request.Target!.Path;
            if (path[0].MemberId.Length == 0) throw Unsupported("A generated field path must start with a named static field");
            var root = fields.Require(path[0].MemberId);
            if (!root.IsStatic) throw Unsupported("A generated field path must start with a static field");
            recipe = Root(root);
            string currentType = root.ValueType;
            foreach (var step in path.Skip(1))
            {
                if (step.MemberId.Length != 0)
                {
                    var field = fields.Require(step.MemberId);
                    if (field.IsStatic) throw new ArgumentException("Only the first target path field may be static.");
                    recipe.FieldPath.Add(Step(field));
                    currentType = field.ValueType;
                    continue;
                }
                var (kind, elementType) = Collection(currentType);
                ManagedElementSelector selector;
                if (step.Index is { } index) selector = new() { Kind = ManagedElementSelection.Index, Index = index };
                else if (step.IndexMemberId.Length != 0)
                {
                    var indexField = fields.Require(step.IndexMemberId);
                    if (!indexField.IsStatic || indexField.ValueType != "System.Int32")
                        throw new ArgumentException("The current collection index must be an exact static Int32 field.");
                    selector = new() { Kind = ManagedElementSelection.StaticFieldIndex,
                        StaticIndex = new(indexField.Module, indexField.DeclaringType, indexField.Name) };
                }
                else
                {
                    var keyField = fields.Require(step.KeyMemberId);
                    if (keyField.IsStatic) throw new ArgumentException("A collection key must be an instance field.");
                    bool text = keyField.ValueType == "System.String";
                    var keyScalar = text ? (ValueKind.Int32, false, "") : fields.Scalar(keyField);
                    if (keyScalar is null) return null;
                    var key = new ManagedCollectionKey { Field = Step(keyField), IsString = text,
                        ValueKind = keyScalar.Value.Item1, EnumTypeName = keyScalar.Value.Item3,
                        Value = Value(step.KeyValue!, keyField.ValueType) };
                    ManagedCollectionValidation.ValidateKey(key, requireValue: true);
                    selector = new() { Kind = ManagedElementSelection.Key, Key = key };
                }
                recipe.FieldPath.Add(new() { Kind = kind, ElementType = elementType, Selector = selector });
                currentType = elementType;
            }
            recipe.FieldPath.Add(Step(member));
        }
        recipe.ValueKind = scalar.Kind;
        recipe.IsBoolean = scalar.Boolean;
        recipe.EnumTypeName = scalar.Enum;
        // Readonly reference roots can still expose mutable object fields. The existing
        // resolver independently checks each actual field and nested value-struct owner.
        recipe.IsReadOnly = member.IsReadOnly;
        var result = new ManagedFieldRequest(recipe,
            request.Operation == RuntimeMemberOperation.ReadField ? ManagedFieldOperation.Read : ManagedFieldOperation.Set,
            request.Arguments.Count == 0 ? "" : Value(request.Arguments[0], member.ValueType));
        ManagedFieldValidation.Validate(result);
        return result;
    }

    private sealed class FieldIndex(RuntimeBindingCatalog catalog)
    {
        private readonly Dictionary<string, RuntimeMemberDescriptor> fields = catalog.Members
            .Where(member => member.Kind == RuntimeMemberKind.Field).ToDictionary(member => member.Id, StringComparer.Ordinal);
        private readonly ILookup<(string Module, string Type), RuntimeMemberDescriptor> enumStorage = catalog.Members
            .Where(member => member.Kind == RuntimeMemberKind.Field && !member.IsStatic && member.Name == "value__")
            .ToLookup(member => (member.Module, member.DeclaringType));

        public RuntimeMemberDescriptor Require(string id)
        {
            if (!fields.TryGetValue(id, out var found))
                throw new ArgumentException("The generated helper field is not declared by its verified binding catalog.");
            return found;
        }

        public (ValueKind Kind, bool Boolean, string Enum)? Scalar(RuntimeMemberDescriptor field)
        {
            if (Primitive(field.ValueType) is { } primitive) return (primitive, field.ValueType == "System.Boolean", "");
            var underlying = enumStorage[(field.Module, field.ValueType)];
            if (underlying.Count() == 1 && underlying.First().ValueType is { } storage && storage != "System.Boolean" &&
                Primitive(storage) is { } kind && kind is not (ValueKind.Float32 or ValueKind.Float64)) return (kind, false, field.ValueType);
            return null;
        }
    }

    private static ManagedFieldRecipe Root(RuntimeMemberDescriptor field) => new()
    {
        Module = field.Module, TypeName = field.DeclaringType, StaticField = field.Name, StaticFieldType = field.ValueType
    };

    private static ManagedFieldStep Step(RuntimeMemberDescriptor field) => new()
    {
        DeclaringModule = field.Module, DeclaringType = field.DeclaringType, Name = field.Name, FieldType = field.ValueType
    };

    private static (ManagedFieldStepKind Kind, string ElementType) Collection(string type)
    {
        if (type.EndsWith("[]", StringComparison.Ordinal)) return (ManagedFieldStepKind.ArrayElement, type[..^2]);
        foreach (string prefix in new[] { "System.Collections.Generic.List`1<", "System.Collections.Generic.List<" })
            if (type.StartsWith(prefix, StringComparison.Ordinal) && type.EndsWith('>'))
                return (ManagedFieldStepKind.ListElement, type[prefix.Length..^1]);
        throw Unsupported("This collection path is not a one-dimensional array or a BCL List<T>");
    }

    private static string Value(RuntimeValue value, string type)
    {
        if (value.IsNull || value.Handle.Length != 0 || value.Components.Count != 0 || value.TypeName.Length != 0 && value.TypeName != type)
            throw new ArgumentException("The generated helper value does not match the field's exact scalar type.");
        return value.Text;
    }

    private static ValueKind? Primitive(string type) => type switch
    {
        "System.Boolean" or "System.Byte" => ValueKind.UInt8, "System.SByte" => ValueKind.Int8,
        "System.Int16" => ValueKind.Int16, "System.UInt16" => ValueKind.UInt16,
        "System.Int32" => ValueKind.Int32, "System.UInt32" => ValueKind.UInt32,
        "System.Int64" => ValueKind.Int64, "System.UInt64" => ValueKind.UInt64,
        "System.Single" => ValueKind.Float32, "System.Double" => ValueKind.Float64,
        _ => null
    };

    private static NotSupportedException Unsupported(string detail) => new(detail + ". No game DLL was loaded and no value was written.");
}

internal sealed record ManagedFieldPrecondition(ManagedFieldRecipe Recipe, string Expected, string Message, string? Alternative = null)
{
    internal bool Accepts(string actual) => ManagedFieldValidation.Compare(Recipe, actual, Expected) == 0 ||
        Alternative is not null && ManagedFieldValidation.Compare(Recipe, actual, Alternative) == 0;
}
