using System.Text.Json;
using Microsoft.Diagnostics.Runtime;
using TrainerStudio.Core;
using TrainerStudio.Memory;

namespace TrainerStudio.TrainerWorker;

internal static partial class ManagedFieldService
{
    private static ManagedObjectFields InspectInstanceFields(IManagedTargetReader memory, ClrRuntime runtime, ClrType type,
        ulong address, bool interior, int offset, Action checkBudget)
    {
        if (type.IsPrimitive || type.IsEnum || type.IsString || type.IsArray) return new(0, 0, []);
        var fields = type.Fields;
        const int pageSize = ManagedCollectionValidation.FieldsPerPage;
        if (offset >= fields.Length) offset = Math.Max(0, fields.Length - 1) / pageSize * pageSize;
        int count = Math.Min(fields.Length - offset, pageSize);
        var values = new List<ManagedObjectField>(count);
        for (int index = offset; index < offset + count; index++)
        {
            checkBudget();
            var field = fields[index];
            var step = new ManagedFieldStep { DeclaringModule = Path.GetFileName(field.ContainingType.Module?.Name) ?? "",
                DeclaringType = field.ContainingType.Name ?? "", Name = field.Name ?? "", FieldType = FieldTypeName(field) };
            try
            {
                ulong storage = field.GetAddress(address, interior);
                if (storage == 0) throw new InvalidOperationException("Field storage is unavailable.");
                values.Add(new(step, PreviewField(memory, runtime, field, storage))
                {
                    EnumModule = field.Type is { IsEnum: true } enumType ? Path.GetFileName(enumType.Module?.Name) ?? "" : null
                });
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or IOException or ArgumentException or System.ComponentModel.Win32Exception)
            {
                values.Add(new(step, null, ex.Message));
            }
        }
        return new(fields.Length, offset, values);
    }

    private static string PreviewField(IManagedTargetReader memory, ClrRuntime runtime, ClrInstanceField field, ulong address)
    {
        if (field.IsObjectReference)
        {
            ulong pointer = ReadPointer(memory, address);
            if (pointer == 0) return "null";
            var instance = runtime.Heap.GetObject(pointer);
            if (!instance.IsValid || instance.Type is not { } type) throw new InvalidOperationException("Object is unavailable.");
            if (type.IsArray) return $"{type.Name} ({instance.AsArray().Length} elements)";
            if (!type.IsString) return type.Name ?? "Object";
            const int stringLimit = 256;
            string str = instance.AsString(stringLimit + 1) ?? throw new IOException("String is unreadable.");
            return str.Length > stringLimit ? JsonSerializer.Serialize(str[..stringLimit]) + "…" : JsonSerializer.Serialize(str);
        }

        var element = field.Type?.IsEnum == true
            ? field.Type.Fields.Single(member => member.Name == "value__").ElementType : field.ElementType;
        if (element == ClrElementType.Char) return JsonSerializer.Serialize((char)BitConverter.ToUInt16(memory.Read(address, 2)));
        ValueKind? kind = element switch
        {
            ClrElementType.Boolean or ClrElementType.UInt8 => ValueKind.UInt8, ClrElementType.Int8 => ValueKind.Int8,
            ClrElementType.Int16 => ValueKind.Int16, ClrElementType.UInt16 => ValueKind.UInt16,
            ClrElementType.Int32 => ValueKind.Int32, ClrElementType.UInt32 => ValueKind.UInt32,
            ClrElementType.Int64 => ValueKind.Int64, ClrElementType.UInt64 => ValueKind.UInt64,
            ClrElementType.Float => ValueKind.Float32, ClrElementType.Double => ValueKind.Float64, _ => null
        };
        if (kind is null) return field.Type?.IsValueType == true ? $"Inline {field.Type.Name}" : throw new NotSupportedException("Unsupported field storage.");
        if (field.Size != kind.Value.SizeInBytes()) throw new InvalidOperationException("Field storage width is unavailable.");
        byte[] bytes = memory.Read(address, field.Size);
        if (element == ClrElementType.Boolean) return bytes[0] switch { 0 => "false", 1 => "true", _ => throw new InvalidOperationException("Invalid boolean value.") };
        return TypedValues.Format(bytes, kind.Value);
    }
}
