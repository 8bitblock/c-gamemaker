using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using AssetRipper.Primitives;
using LibCpp2IL;
using LibCpp2IL.Metadata;
using TrainerStudio.Core;

namespace TrainerStudio.RecoveryWorker;

internal static class RecoveryEngine
{
    internal const int MaximumFileBytes = 256 * 1024 * 1024;
    internal const int MaximumTypes = 50_000;
    internal const int MaximumMembers = 1_000_000;
    internal const int MaximumTypeMembers = 4096;
    private static readonly string[] Limitations =
    [
        "Offline IL2CPP metadata and native-file analysis. No target code was executed and no running process was accessed.",
        "Recovered declarations are not original C# source or managed IL. Native method bodies require separate native disassembly or decompilation.",
        "Field offsets are relative to an object, value payload, or static storage block; they are not module-relative addresses or reusable live-object paths.",
        "Method RVAs are static file mappings. Generic sharing, stripped methods, or missing registrations can leave addresses unavailable; no method can be invoked by this reader.",
        "Numeric storage does not establish a safe writable game value. Protected or encoded wrappers and game invariants still require separate evidence."
    ];

    internal static Il2CppRecoveryResponse Recover(Il2CppRecoveryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.TypeIndex is < 0) throw new ArgumentException("The selected type index must be nonnegative.");
        if (string.IsNullOrWhiteSpace(request.UnityVersion) || request.UnityVersion.Length > 64 || !UnityVersion.TryParse(request.UnityVersion, out var unityVersion, out _))
            throw new ArgumentException("Supply a complete Unity version such as 6000.3.23f1.");
        byte[] metadataBytes = Snapshot(request.MetadataPath);
        string metadataHash = Hash(metadataBytes);
        RequireHash(request.ExpectedMetadataSha256, metadataHash, "metadata");
        int metadataVersion = ValidateMetadataHeader(metadataBytes);
        byte[] binaryBytes = Snapshot(request.BinaryPath);
        string binaryHash = Hash(binaryBytes);
        RequireHash(request.ExpectedBinarySha256, binaryHash, "native assembly");
        using var peStream = new MemoryStream(binaryBytes, writable: false);
        using var pe = new PEReader(peStream);
        if (pe.PEHeaders.PEHeader is null || pe.HasMetadata || pe.PEHeaders.CoffHeader.Machine is not (Machine.Amd64 or Machine.I386))
            throw new NotSupportedException("IL2CPP recovery currently requires a native Windows x86/x64 PE GameAssembly.dll and matching global-metadata.dat.");

        LibCpp2IlMain.Settings.AllowManualMetadataAndCodeRegInput = false;
        LibCpp2IlMain.Settings.DisableGlobalResolving = true;
        LibCpp2IlMain.Settings.DisableMethodPointerMapping = true;
        // The library receives only these immutable snapshots. No target module is
        // passed to Assembly.Load/LoadLibrary, and no plugins are registered.
        if (!LibCpp2IlMain.Initialize(binaryBytes, metadataBytes, unityVersion))
            throw new InvalidDataException("The IL2CPP binary and metadata could not be initialized together.");
        var metadata = LibCpp2IlMain.TheMetadata ?? throw new InvalidDataException("The parser returned no metadata.");
        var binary = LibCpp2IlMain.Binary ?? throw new InvalidDataException("The parser returned no native-file mapping.");
        if (metadata.typeDefs.Length > MaximumTypes || metadata.methodDefs.Length > MaximumMembers ||
            metadata.typeDefs.Sum(type => (long)type.FieldCount) > MaximumMembers || metadata.imageDefinitions.Length > 4096)
            throw new InvalidDataException("The IL2CPP catalog exceeds the type, field, method, or image limits.");
        var images = metadata.imageDefinitions.Select((image, index) => new Il2CppRecoveryImage(index, Text(image.Name, "image"))).ToArray();
        var owners = TypeOwners(metadata);
        var warnings = new List<string>(Limitations);
        if (metadataVersion != 39) warnings.Add($"Metadata version {metadataVersion} was parsed by LibCpp2IL 2022.1.0-pre-release.21; layout support depends on the exact Unity version and file pairing.");
        if (request.TypeIndex is { } selectedIndex)
        {
            if (selectedIndex >= metadata.typeDefs.Length) throw new ArgumentException("The selected type index is outside this metadata file.");
            var selected = metadata.typeDefs[selectedIndex];
            var detail = Detail(selectedIndex, selected, owners[selectedIndex] < 0 ? "<unassigned image>" : images[owners[selectedIndex]].Name, pe.PEHeaders, warnings);
            return new(true, null, new(binaryHash, metadataHash, unityVersion.ToString(), metadataVersion, [], [], warnings), detail);
        }
        var types = metadata.typeDefs.Select((type, index) =>
        {
            string space = Bounded(type.Namespace ?? "", 4096), name = Text(type.Name, "type");
            string fullName = type.DeclaringType is null ? QualifiedName(space, name) : TypeName(type);
            return new Il2CppRecoveryTypeSummary(index, owners[index], space, name, fullName);
        }).ToArray();
        if (owners.Contains(-1)) warnings.Add("Some type definitions have no assembly image owner; those rows keep an explicit unassigned image index.");
        return new(true, null, new(binaryHash, metadataHash, unityVersion.ToString(), metadataVersion, images, types, warnings));
    }

    private static int[] TypeOwners(Il2CppMetadata metadata)
    {
        var owners = Enumerable.Repeat(-1, metadata.typeDefs.Length).ToArray();
        for (int imageIndex = 0; imageIndex < metadata.imageDefinitions.Length; imageIndex++)
        {
            var image = metadata.imageDefinitions[imageIndex];
            if (image.typeCount == 0) continue;
            long start = image.firstTypeIndex.Value, end = start + image.typeCount;
            if (start < 0 || end > owners.Length) throw new InvalidDataException("An image's type range is outside the metadata table.");
            for (long index = start; index < end; index++)
            {
                if (owners[index] != -1) throw new InvalidDataException("Assembly images overlap the same type definition.");
                owners[index] = imageIndex;
            }
        }
        return owners;
    }

    private static Il2CppRecoveredType Detail(int selectedIndex, Il2CppTypeDefinition selected, string imageName, PEHeaders headers, List<string> generalWarnings)
    {
        var binary = LibCpp2IlMain.Binary!;
        var metadata = LibCpp2IlMain.TheMetadata!;
        var warnings = new List<string>(generalWarnings);
        var fields = new List<Il2CppRecoveredField>();
        var methods = new List<Il2CppRecoveredMethod>();
        if (selected.FieldCount > MaximumTypeMembers) warnings.Add($"Only the first {MaximumTypeMembers} of {selected.FieldCount} fields are shown.");
        if (selected.MethodCount > MaximumTypeMembers) warnings.Add($"Only the first {MaximumTypeMembers} of {selected.MethodCount} methods are shown.");
        int partialFields = 0, partialMethods = 0;
        for (int index = 0; index < Math.Min((int)selected.FieldCount, MaximumTypeMembers); index++)
        {
            int fieldIndex = checked(selected.FirstFieldIdx.Value + index);
            var field = metadata.GetFieldDefinitionFromIndex(Il2CppVariableWidthIndex<Il2CppFieldDefinition>.MakeTemporaryForFixedWidthUsage(fieldIndex));
            string name = Text(field.Name, "field"), typeName = "<unresolved type>";
            int? offset = null; FieldAttributes attributes = 0; ValueKind? numeric = null;
            try
            {
                var raw = field.RawFieldType ?? throw new InvalidDataException("Missing native field type.");
                attributes = (FieldAttributes)raw.Attrs;
                typeName = Text(field.FieldType?.ToString(), "field type"); numeric = NumericKind(typeName);
                if (!attributes.HasFlag(FieldAttributes.Literal))
                {
                    int resolved = binary.GetFieldOffsetFromIndex(selected.TypeIndex, index, field.FieldIndex, selected.IsValueType, attributes.HasFlag(FieldAttributes.Static));
                    if (resolved >= 0) offset = resolved;
                }
            }
            catch (Exception error) when (Recoverable(error)) { partialFields++; }
            fields.Add(new(fieldIndex, name, typeName, offset, attributes.HasFlag(FieldAttributes.Static),
                attributes.HasFlag(FieldAttributes.InitOnly), attributes.HasFlag(FieldAttributes.Literal), numeric));
        }
        for (int index = 0; index < Math.Min((int)selected.MethodCount, MaximumTypeMembers); index++)
        {
            int methodIndex = checked(selected.FirstMethodIdx.Value + index);
            if (methodIndex < 0 || methodIndex >= metadata.methodDefs.Length) throw new InvalidDataException("A method range is outside the metadata table.");
            var method = metadata.methodDefs[methodIndex];
            string name = Text(method.Name, "method"), signature = name + "(<unresolved signature>)"; ulong? rva = null;
            try
            {
                string returnType = Text(method.ReturnType?.ToString(), "return type");
                var parameters = method.InternalParameterData ?? [];
                if (parameters.Length > 256) throw new InvalidDataException("The method has more than 256 parameters.");
                string[] parameterNames = parameters.Select(parameter => Text(LibCpp2ILUtils.GetTypeReflectionData(binary.GetType(parameter.typeIndex))?.ToString(), "parameter type") + " " + Text(metadata.GetStringFromIndex(parameter.nameIndex), "parameter")).ToArray();
                signature = Bounded((method.IsStatic ? "static " : "") + returnType + " " + name + "(" + string.Join(", ", parameterNames) + ")", 16_384);
            }
            catch (Exception error) when (Recoverable(error)) { partialMethods++; }
            try
            {
                ulong pointer = method.MethodPointer;
                if (pointer != 0 && binary.TryMapVirtualAddressToRaw(pointer, out long raw) && raw >= 0 && raw < binary.RawLength)
                {
                    ulong candidate = binary.GetRva(pointer);
                    if (headers.SectionHeaders.Any(section => section.SectionCharacteristics.HasFlag(SectionCharacteristics.MemExecute) &&
                        candidate >= (ulong)section.VirtualAddress && candidate - (ulong)section.VirtualAddress < (ulong)Math.Max(section.VirtualSize, section.SizeOfRawData))) rva = candidate;
                }
            }
            catch (Exception error) when (Recoverable(error)) { /* A missing method address remains null. */ }
            methods.Add(new(methodIndex, name, signature, method.token, rva));
        }
        if (partialFields > 0) warnings.Add($"{partialFields} field(s) have unresolved type, attributes, or offset information; missing values are not usable address recipes.");
        if (partialMethods > 0) warnings.Add($"{partialMethods} method signature(s) could not be completely resolved from this file pair.");
        if (fields.Any(field => field.Offset is null && !field.IsLiteral)) warnings.Add("Some field offsets are unavailable (including possible thread-static, generic, or stripped storage).");
        if (methods.Any(method => method.Rva is null)) warnings.Add("Some methods have no verified executable RVA in this native file.");
        return new(selectedIndex, TypeName(selected), imageName, fields, methods, warnings);
    }

    private static string TypeName(Il2CppTypeDefinition type)
    {
        var seen = new HashSet<Il2CppTypeDefinition>(ReferenceEqualityComparer.Instance);
        var names = new Stack<string>();
        var current = type;
        while (current is not null)
        {
            if (names.Count >= 64 || !seen.Add(current)) throw new InvalidDataException("A nested type hierarchy is cyclic or exceeds 64 levels.");
            names.Push(Text(current.Name, "type"));
            var parent = current.DeclaringType;
            if (parent is null)
            {
                string space = Bounded(current.Namespace ?? "", 4096);
                return QualifiedName(space, string.Join("+", names));
            }
            current = parent;
        }
        throw new InvalidDataException("The type hierarchy is invalid.");
    }

    private static string QualifiedName(string space, string name) => Bounded(space.Length == 0 ? name : space + "." + name, 16_384);

    internal static ValueKind? NumericKind(string name) => name switch
    {
        "System.SByte" => ValueKind.Int8, "System.Byte" => ValueKind.UInt8,
        "System.Int16" => ValueKind.Int16, "System.UInt16" => ValueKind.UInt16,
        "System.Int32" => ValueKind.Int32, "System.UInt32" => ValueKind.UInt32,
        "System.Int64" => ValueKind.Int64, "System.UInt64" => ValueKind.UInt64,
        "System.Single" => ValueKind.Float32, "System.Double" => ValueKind.Float64,
        _ => null
    };
    internal static byte[] Snapshot(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32768 || !Path.IsPathFullyQualified(path)) throw new ArgumentException("Recovery requires absolute native-assembly and metadata file paths.");
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("Offline recovery requires regular native-assembly and metadata files.");
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        if (file.Length is < 8 or > MaximumFileBytes) throw new InvalidDataException("Each input must contain 8 bytes to 256 MiB.");
        var bytes = new byte[checked((int)file.Length)]; file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw new IOException("The input changed while it was being read."); return bytes;
    }
    internal static int ValidateMetadataHeader(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != 0xFAB11BAF) throw new InvalidDataException("The selected metadata has no plain IL2CPP metadata header.");
        int version = BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]);
        if (version is not (23 or 24 or 27 or 29 or 31 or 35 or 38 or 39 or 104 or 105 or 106)) throw new NotSupportedException($"Metadata version {version} is not supported by this pinned recovery engine.");
        if (version >= 38)
        {
            int sections = version >= 104 ? 32 : 31;
            int minimum = checked(8 + sections * 12);
            if (bytes.Length < minimum) throw new InvalidDataException("The IL2CPP metadata header is truncated.");
            for (int index = 0; index < sections; index++)
            {
                int at = 8 + index * 12;
                int offset = BinaryPrimitives.ReadInt32LittleEndian(bytes[at..]), size = BinaryPrimitives.ReadInt32LittleEndian(bytes[(at + 4)..]), count = BinaryPrimitives.ReadInt32LittleEndian(bytes[(at + 8)..]);
                if (offset < 0 || size < 0 || count < 0 || (long)offset + size > bytes.Length || size > 0 && offset < minimum)
                    throw new InvalidDataException("An IL2CPP metadata section is outside the input file.");
                if (index == 19 && count > MaximumTypes || (index is 5 or 10 or 11) && count > MaximumMembers)
                    throw new InvalidDataException("The metadata declares more types or members than the recovery limits permit.");
            }
        }
        return version;
    }
    internal static void RequireHash(string? expected, string actual, string label)
    {
        if (expected is null) return;
        if (expected.Length != 64 || !expected.All(Uri.IsHexDigit)) throw new ArgumentException("The expected " + label + " hash is invalid.");
        if (!expected.Equals(actual, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The " + label + " changed after selection. Open recovery again.");
    }
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static bool Recoverable(Exception error) => error is ArgumentException or InvalidOperationException or IndexOutOfRangeException or KeyNotFoundException or IOException or InvalidDataException or FormatException or NotSupportedException or OverflowException;
    private static string Text(string? value, string label) => string.IsNullOrEmpty(value) ? "<unnamed " + label + ">" : Bounded(value, 4096);
    internal static string Bounded(string value, int length) => value.Length <= length ? value : length <= 0 ? "" : value[..(length - 1)] + "…";
}
