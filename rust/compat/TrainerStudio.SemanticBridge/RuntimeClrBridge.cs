using System.Text.Json;
using Microsoft.Diagnostics.Runtime;

namespace TrainerStudio.SemanticBridge;

/// <summary>CLRMD ABI only. Rust owns process identity, safe stop, traversal,
/// matching, budgets, numeric validation and every target memory write.</summary>
public static class RuntimeClrBridge
{
    private static DataTarget? target;
    private static ClrRuntime? runtime;
    private static readonly Dictionary<long, ClrModule> modules = [];
    private static readonly Dictionary<long, ClrType> types = [];
    private static readonly Dictionary<ClrType, long> typeIds = [];
    private static readonly Dictionary<long, ClrField> fields = [];
    private static long next;

    public static object? Dispatch(string method, JsonElement p) => method switch
    {
        "runtime.clr.ready" => new { ready = true, pointerSize = IntPtr.Size },
        "runtime.clr.attach" => Attach(p.GetProperty("processId").GetInt32()),
        "runtime.clr.runtime" => CreateRuntime(p.GetProperty("index").GetInt32(), p.GetProperty("dacPath").GetString()!),
        "runtime.clr.modules" => Modules(),
        "runtime.clr.type" => TypeInfo(modules[p.GetProperty("moduleId").GetInt64()].GetTypeByName(p.GetProperty("name").GetString()!)),
        "runtime.clr.typeInfo" => TypeInfo(types[p.GetProperty("typeId").GetInt64()]),
        "runtime.clr.staticStorage" => StaticStorage(p),
        "runtime.clr.fieldAddress" => new { address = ((ClrInstanceField)fields[p.GetProperty("fieldId").GetInt64()]).GetAddress(p.GetProperty("address").GetUInt64(), p.GetProperty("interior").GetBoolean()) },
        "runtime.clr.object" => Object(p.GetProperty("address").GetUInt64()),
        "runtime.clr.array" => Array(p.GetProperty("address").GetUInt64()),
        "runtime.clr.arrayAddress" => new { address = runtime!.Heap.GetObject(p.GetProperty("address").GetUInt64()).AsArray().Type.GetArrayElementAddress(p.GetProperty("address").GetUInt64(), p.GetProperty("index").GetInt32()) },
        "runtime.clr.string" => runtime!.Heap.GetObject(p.GetProperty("address").GetUInt64()).AsString(p.GetProperty("maximumLength").GetInt32()),
        "runtime.clr.close" => Close(),
        _ => throw new ArgumentException("Unknown raw CLR primitive.")
    };

    private static object Attach(int pid)
    {
        Close();
        target = DataTarget.AttachToProcess(pid, suspend: false);
        return new { versions = target.ClrVersions.Select((info, index) => new { index, flavor = info.Flavor.ToString(), modulePath = info.ModuleInfo.FileName }).ToArray() };
    }
    private static object CreateRuntime(int index, string dac)
    {
        runtime?.Dispose();
        runtime = target!.ClrVersions[index].CreateRuntime(dac, ignoreMismatch: false);
        return new { canWalkHeap = runtime.Heap.CanWalkHeap };
    }
    private static object[] Modules() => runtime!.EnumerateModules().Select(module =>
    {
        long id = ++next; modules.Add(id, module);
        return (object)new { id, path = module.Name, appDomain = module.AppDomain.Address };
    }).ToArray();
    private static long? TypeId(ClrType? type)
    {
        if (type is null) return null;
        if (!typeIds.TryGetValue(type, out long id)) { id = ++next; typeIds.Add(type, id); types.Add(id, type); }
        return id;
    }
    private static object? TypeInfo(ClrType? type) => type is null ? null : new
    {
        id = TypeId(type), name = type.Name, module = type.Module?.Name,
        baseTypeId = TypeId(type.BaseType), componentTypeId = TypeId(type.ComponentType),
        type.IsValueType, type.IsEnum, type.IsPrimitive, type.IsString, type.IsArray,
        type.IsObjectReference, elementType = type.ElementType.ToString(), type.ComponentSize,
        fields = type.Fields.Select(Field).ToArray(), staticFields = type.StaticFields.Select(Field).ToArray()
    };
    private static object Field(ClrField field)
    {
        long id = ++next; fields.Add(id, field);
        return new { id, name = field.Name, typeId = TypeId(field.Type), typeName = field.Type?.Name,
            declaringType = field.ContainingType.Name, declaringModule = field.ContainingType.Module?.Name,
            elementType = field.ElementType.ToString(), field.Size, field.IsObjectReference,
            attributes = (int)field.Attributes };
    }
    private static object StaticStorage(JsonElement p)
    {
        var field = (ClrStaticField)fields[p.GetProperty("fieldId").GetInt64()];
        var domain = modules[p.GetProperty("moduleId").GetInt64()].AppDomain;
        return new { initialized = field.IsInitialized(domain), address = field.GetAddress(domain) };
    }
    private static object Object(ulong address)
    {
        var value = runtime!.Heap.GetObject(address);
        return new { value.IsValid, value.IsNull, value.Address, type = TypeInfo(value.Type) };
    }
    private static object Array(ulong address)
    {
        var value = runtime!.Heap.GetObject(address).AsArray();
        return new { value.Rank, lowerBound = value.GetLowerBound(0), value.Length, type = TypeInfo(value.Type), element = TypeInfo(value.Type.ComponentType) };
    }
    private static object Close()
    {
        runtime?.Dispose(); runtime = null; target?.Dispose(); target = null;
        modules.Clear(); types.Clear(); typeIds.Clear(); fields.Clear(); next = 0;
        return new { closed = true };
    }
}
