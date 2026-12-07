using System.Text.Json;
using AssetRipper.Primitives;
using LibCpp2IL;
using LibCpp2IL.Metadata;

namespace TrainerStudio.SemanticBridge;

/// <summary>Raw library values only: Rust computes identities, owners, signatures, limits and usable RVA decisions.</summary>
internal static class Il2CppLibrary
{
    public static object Invoke(JsonElement parameters)
    {
        byte[] binaryBytes = parameters.GetProperty("binaryBase64").GetBytesFromBase64();
        byte[] metadataBytes = parameters.GetProperty("metadataBase64").GetBytesFromBase64();
        if (!UnityVersion.TryParse(parameters.GetProperty("unityVersion").GetString(), out var version, out _)) throw new ArgumentException("Invalid Unity version.");
        LibCpp2IlMain.Settings.AllowManualMetadataAndCodeRegInput = false;
        LibCpp2IlMain.Settings.DisableGlobalResolving = true;
        LibCpp2IlMain.Settings.DisableMethodPointerMapping = true;
        if (!LibCpp2IlMain.Initialize(binaryBytes, metadataBytes, version)) throw new InvalidDataException("The IL2CPP library could not initialize the supplied snapshots.");
        var metadata = LibCpp2IlMain.TheMetadata!;
        var binary = LibCpp2IlMain.Binary!;
        var images = metadata.imageDefinitions.Select(image => new { name = image.Name, firstTypeIndex = image.firstTypeIndex.Value, typeCount = image.typeCount }).ToArray();
        var types = metadata.typeDefs.Select((type, index) => new { index, @namespace = type.Namespace, name = type.Name, declaringTypeIndex = type.DeclaringType is { } parent ? (int?)parent.TypeIndex.Value : null }).ToArray();
        object? selectedType = null;
        if (parameters.TryGetProperty("typeIndex", out var typeIndex) && typeIndex.ValueKind == JsonValueKind.Number)
        {
            int index = typeIndex.GetInt32();
            var selected = metadata.typeDefs[index];
            int maximum = parameters.GetProperty("maximumTypeMembers").GetInt32();
            var fields = new List<object>();
            for (int i = 0; i < Math.Min((int)selected.FieldCount, maximum); i++)
            {
                int fieldIndex = checked(selected.FirstFieldIdx.Value + i);
                var field = metadata.GetFieldDefinitionFromIndex(Il2CppVariableWidthIndex<Il2CppFieldDefinition>.MakeTemporaryForFixedWidthUsage(fieldIndex));
                string? typeName = null, error = null; int attributes = 0; int? offset = null;
                try
                {
                    attributes = checked((int)field.RawFieldType!.Attrs);
                    typeName = field.FieldType?.ToString();
                    if ((attributes & 0x40) == 0) offset = binary.GetFieldOffsetFromIndex(selected.TypeIndex, i, field.FieldIndex, selected.IsValueType, (attributes & 0x10) != 0);
                }
                catch (Exception failure) { error = failure.GetBaseException().Message; }
                fields.Add(new { index = fieldIndex, name = field.Name, typeName, attributes, offset, error });
            }
            var methods = new List<object>();
            for (int i = 0; i < Math.Min((int)selected.MethodCount, maximum); i++)
            {
                int methodIndex = checked(selected.FirstMethodIdx.Value + i);
                var method = metadata.methodDefs[methodIndex];
                string? returnType = null, error = null; object[] arguments = []; ulong? rva = null;
                try
                {
                    returnType = method.ReturnType?.ToString();
                    arguments = (method.InternalParameterData ?? []).Select(parameter => (object)new { typeName = LibCpp2ILUtils.GetTypeReflectionData(binary.GetType(parameter.typeIndex))?.ToString(), name = metadata.GetStringFromIndex(parameter.nameIndex) }).ToArray();
                }
                catch (Exception failure) { error = failure.GetBaseException().Message; }
                try { ulong pointer = method.MethodPointer; if (pointer != 0 && binary.TryMapVirtualAddressToRaw(pointer, out long raw) && raw >= 0 && raw < binary.RawLength) rva = binary.GetRva(pointer); }
                catch (Exception) { }
                methods.Add(new { index = methodIndex, name = method.Name, method.IsStatic, returnType, parameters = arguments, token = method.token, rva, error });
            }
            selectedType = new { index, fields, methods, fieldCount = selected.FieldCount, methodCount = selected.MethodCount };
        }
        return new { metadataVersion = BitConverter.ToInt32(metadataBytes, 4), images, types, methodCount = metadata.methodDefs.Length, fieldCount = metadata.typeDefs.Sum(type => (long)type.FieldCount), selectedType };
    }
}
