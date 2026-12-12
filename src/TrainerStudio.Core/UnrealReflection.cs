using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace TrainerStudio.Core;

/// <summary>Process memory for the Unreal reflection reader. The trainer worker supplies target reads; tests supply synthetic images.</summary>
public interface IUnrealMemory
{
    /// <summary>Fills <paramref name="destination"/> completely, or returns false without a partial result.</summary>
    bool TryRead(ulong address, Span<byte> destination);
}

/// <summary>Offsets discovered for one running Unreal process. Nothing here is hard-coded per game.</summary>
public sealed record UnrealLayout
{
    public required ulong NamePool { get; init; }
    public required ulong ObjectArray { get; init; }
    public required int ObjectItemSize { get; init; }
    /// <summary>UE 4.25+ stores properties as FField; older engines store them as UObjects in UStruct::Children.</summary>
    public required bool FieldProperties { get; init; }
    public required int SuperStruct { get; init; }
    public required int Children { get; init; }
    public required int PropertyClass { get; init; }
    public required int PropertyName { get; init; }
    public required int PropertyNext { get; init; }
    public required int ArrayDim { get; init; }
    public required int ElementSize { get; init; }
    public required int PropertyOffset { get; init; }
    /// <summary>Size of the FProperty base; subclass data (struct, class, inner property, bool masks) starts here.</summary>
    public required int PropertyBase { get; init; }
    /// <summary>True for UE5 large-world coordinates (double FVector components).</summary>
    public required bool DoubleVectors { get; init; }
    /// <summary>
    /// Builds with case-preserving names (editor-style programs and some games) prefix each name entry with its
    /// comparison ID and use 12-byte FNames, which moves UObject::Outer and UField::Next by 8 bytes.
    /// </summary>
    public bool CasePreservingNames { get; init; }
    /// <summary>Case-preserving FName order: UE4 stores (comparison, display, number); UE5 stores (comparison, number, display).</summary>
    public bool DisplayIndexBeforeNumber { get; init; }

    internal int NameSize => CasePreservingNames ? 12 : 8;
    internal int ObjectOuter => CasePreservingNames ? 0x28 : 0x20;
    internal int FieldNext => ObjectOuter + 8;

    public string Describe() =>
        $"{(DoubleVectors ? "UE5" : FieldProperties ? "UE4.25+" : "UE4.23–4.24")} reflection layout: " +
        $"{(FieldProperties ? "FField" : "UProperty")} properties, {(DoubleVectors ? "double" : "float")} vectors, " +
        $"{ObjectItemSize}-byte object items{(CasePreservingNames ? ", case-preserving names" : "")}";
}

/// <summary>A reflected property of a class or struct.</summary>
public sealed record UnrealProperty(string Name, string Type, int Offset, int ElementSize, int ArrayDim, string Owner)
{
    internal ulong Address { get; init; }
    /// <summary>Struct, class, inner property or enum referenced by the property, when its type has one.</summary>
    internal ulong TypeData { get; init; }
    internal ulong TypeData2 { get; init; }
    internal byte BoolByteOffset { get; init; }
    internal byte BoolByteMask { get; init; }
    /// <summary>The referenced struct, class or element type name, e.g. Vector for a StructProperty.</summary>
    public string? Target { get; init; }
}

/// <summary>
/// Reads Unreal Engine reflection (FNamePool, GUObjectArray, UClass/UStruct and their properties) out of process.
/// UObject base offsets (flags 0x08, index 0x0C, class 0x10, name 0x18, then outer) are standard since UE 4.0 on x64
/// and are verified against the object array before use; property layouts are derived from known CoreUObject types.
/// </summary>
public sealed class UnrealReflection
{
    private const int UObjectFlags = 0x08, UObjectIndex = 0x0C, UObjectClass = 0x10, UObjectName = 0x18;
    private const int NameBlocks = 0x10, MaximumNameBlocks = 8192, NameOffsets = 65536, ElementsPerChunk = 65536;
    private const int ClassDefaultObjectFlag = 0x10, ArchetypeObjectFlag = 0x20;
    private const long MaximumScanBytes = 256L * 1024 * 1024;
    private readonly IUnrealMemory memory;
    private readonly Dictionary<ulong, string> names;
    private readonly Dictionary<(ulong Struct, ulong Name), IReadOnlyList<UnrealProperty>> properties;
    private readonly Dictionary<ulong, string> typeNames;
    private readonly Dictionary<(ulong Type, string Name), bool> derivesCache;
    private readonly Dictionary<ulong, IReadOnlyList<string>> classChains;

    public UnrealLayout Layout { get; }

    private UnrealReflection(IUnrealMemory memory, UnrealLayout layout, UnrealReflection? shared = null)
    {
        this.memory = memory; Layout = layout;
        names = shared?.names ?? []; properties = shared?.properties ?? []; typeNames = shared?.typeNames ?? [];
        derivesCache = shared?.derivesCache ?? []; classChains = shared?.classChains ?? [];
    }

    /// <summary>Drops cached pages after a write so read-back observes the new value.</summary>
    internal void Invalidate() { if (memory is UnrealPageCache cache) cache.Clear(); }

    /// <summary>The same layout and name/property caches over another memory view, such as a per-request page cache. Not thread-safe.</summary>
    public UnrealReflection WithMemory(IUnrealMemory view) => new(view ?? throw new ArgumentNullException(nameof(view)), Layout, this);

    // ------------------------------------------------------------------ Discovery

    /// <summary>Finds the name pool and object array in the module's writable data, then derives the reflection layout.</summary>
    public static UnrealReflection Discover(IUnrealMemory memory, ulong moduleBase, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        var all = DataSections(memory, moduleBase);
        if (all.Count == 0) throw new InvalidDataException("The game module has no readable writable data sections.");
        // Ordinary data sections first; packers sometimes merge data into writable executable sections.
        var sections = all.Where(section => !section.Executable).Concat(all.Where(section => section.Executable)).ToArray();
        ulong pool = 0, array = 0;
        int itemSize = 0, names = 0;
        long scanned = 0;
        foreach (var (start, size, _) in sections)
        {
            cancellation.ThrowIfCancellationRequested();
            if ((scanned += size) > MaximumScanBytes) break;
            byte[] data = ReadRange(memory, start, (int)size, cancellation);
            for (int i = 0; i + 48 <= data.Length; i += 8)
            {
                if (pool == 0 && NamePoolFormat(memory, data, i) is > 0 and var format) { pool = start + (ulong)i; names = format; }
                if (array == 0 && IsObjectArray(memory, data, i, out int candidateItem)) { array = start + (ulong)i; itemSize = candidateItem; }
                if (pool != 0 && array != 0) break;
            }
            if (pool != 0 && array != 0) break;
        }
        if (pool == 0) throw new InvalidDataException("The Unreal name pool (FNamePool) was not found. Engines before UE 4.23 use a different name table.");
        if (array == 0) throw new InvalidDataException("The Unreal object array (GUObjectArray) was not found.");
        var tables = new UnrealLayout
        {
            NamePool = pool, ObjectArray = array, ObjectItemSize = itemSize, FieldProperties = true, SuperStruct = 0, Children = 0,
            PropertyClass = 0, PropertyName = 0, PropertyNext = 0, ArrayDim = 0, ElementSize = 0, PropertyOffset = 0, PropertyBase = 0, DoubleVectors = false,
            CasePreservingNames = names == 2
        };
        // Object 0 is always the /Script/CoreUObject package; it confirms the name encoding (and its field order).
        foreach (var candidate in names == 2 ? [tables with { DisplayIndexBeforeNumber = true }, tables] : new[] { tables })
        {
            var probe = new UnrealReflection(memory, candidate);
            if (probe.TryObjectName(probe.ObjectAt(0), out string first) && first == "/Script/CoreUObject") return new(memory, probe.DeriveLayout(cancellation));
        }
        throw new InvalidDataException("The Unreal name pool and object array were found, but object 0 is not /Script/CoreUObject. " +
            new UnrealReflection(memory, tables).SampleObjects());
    }

    private static List<(ulong Start, uint Size, bool Executable)> DataSections(IUnrealMemory memory, ulong module)
    {
        Span<byte> dos = stackalloc byte[64];
        if (!memory.TryRead(module, dos) || dos[0] != 'M' || dos[1] != 'Z') throw new InvalidDataException("The game module has no PE header in memory.");
        uint pe = BinaryPrimitives.ReadUInt32LittleEndian(dos[0x3c..]);
        Span<byte> header = stackalloc byte[24];
        if (pe is < 64 or > 4096 || !memory.TryRead(module + pe, header) || BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x4550)
            throw new InvalidDataException("The game module's PE header is invalid.");
        int count = BinaryPrimitives.ReadUInt16LittleEndian(header[6..]), optional = BinaryPrimitives.ReadUInt16LittleEndian(header[20..]);
        if (count is < 1 or > 96) throw new InvalidDataException("The game module's section table is invalid.");
        byte[] table = new byte[count * 40];
        if (!memory.TryRead(module + pe + 24 + (uint)optional, table)) throw new InvalidDataException("The game module's section table is unreadable.");
        var sections = new List<(ulong, uint, bool)>();
        for (int i = 0; i < count; i++)
        {
            var section = table.AsSpan(i * 40, 40);
            uint virtualSize = BinaryPrimitives.ReadUInt32LittleEndian(section[8..]), rva = BinaryPrimitives.ReadUInt32LittleEndian(section[12..]);
            uint characteristics = BinaryPrimitives.ReadUInt32LittleEndian(section[36..]);
            bool writable = (characteristics & 0x80000000) != 0, executable = (characteristics & 0x20000000) != 0;
            if (writable && virtualSize >= 64) sections.Add((module + rva, virtualSize, executable));
        }
        return sections;
    }

    /// <summary>Reads a range in 1 MiB pieces; unreadable pieces stay zero so one guard page does not hide the rest.</summary>
    private static byte[] ReadRange(IUnrealMemory memory, ulong start, int size, CancellationToken cancellation)
    {
        byte[] data = new byte[size];
        const int piece = 1 << 20, page = 4096;
        for (int offset = 0; offset < size; offset += piece)
        {
            cancellation.ThrowIfCancellationRequested();
            int length = Math.Min(piece, size - offset);
            if (memory.TryRead(start + (ulong)offset, data.AsSpan(offset, length))) continue;
            for (int part = offset; part < offset + length; part += page)
                if (!memory.TryRead(start + (ulong)part, data.AsSpan(part, Math.Min(page, offset + length - part)))) data.AsSpan(part, Math.Min(page, offset + length - part)).Clear();
        }
        return data;
    }

    private static bool UserPointer(ulong value) => value >= 0x10000 && value < 0x8000_0000_0000 && (value & 1) == 0;

    /// <summary>
    /// FNameEntryAllocator: lock, CurrentBlock, CurrentByteCursor, Blocks[]. Block 0 starts with "None", then "ByteProperty".
    /// Returns 1 for compact entries (header = length &lt;&lt; 6 | probe hash &lt;&lt; 1 | wide, 2-byte aligned), 2 for case-preserving
    /// entries (4-byte comparison ID, header = length &lt;&lt; 1 | wide, 4-byte aligned) and 0 when this is not a name pool.
    /// </summary>
    private static int NamePoolFormat(IUnrealMemory memory, byte[] data, int i)
    {
        uint current = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i + 8)), cursor = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i + 12));
        if (current >= MaximumNameBlocks || cursor == 0 || cursor > 4 * NameOffsets) return 0;
        long end = i + NameBlocks + 8L * (current + 2);
        if (end > data.Length) return 0;
        for (int block = 0; block <= current; block++)
            if (!UserPointer(BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(i + NameBlocks + 8 * block)))) return 0;
        if (current + 1 < MaximumNameBlocks && BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(i + NameBlocks + 8 * ((int)current + 1))) != 0) return 0;
        Span<byte> first = stackalloc byte[32];
        if (!memory.TryRead(BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(i + NameBlocks)), first)) return 0;
        if (BinaryPrimitives.ReadUInt16LittleEndian(first) >> 6 == 4 && first[2..6].SequenceEqual("None"u8) &&
            BinaryPrimitives.ReadUInt16LittleEndian(first[6..]) >> 6 == 12 && first[8..20].SequenceEqual("ByteProperty"u8)) return 1;
        if (BinaryPrimitives.ReadUInt32LittleEndian(first) == 0 && BinaryPrimitives.ReadUInt16LittleEndian(first[4..]) == 4 << 1 && first[6..10].SequenceEqual("None"u8) &&
            BinaryPrimitives.ReadUInt16LittleEndian(first[16..]) == 12 << 1 && first[18..30].SequenceEqual("ByteProperty"u8)) return 2;
        return 0;
    }

    /// <summary>FChunkedFixedUObjectArray: Objects, PreAllocatedObjects, MaxElements, NumElements, MaxChunks, NumChunks (64K items per chunk).</summary>
    private static bool IsObjectArray(IUnrealMemory memory, byte[] data, int i, out int itemSize)
    {
        itemSize = 0;
        var span = data.AsSpan(i);
        ulong objects = BinaryPrimitives.ReadUInt64LittleEndian(span);
        int max = BinaryPrimitives.ReadInt32LittleEndian(span[16..]), count = BinaryPrimitives.ReadInt32LittleEndian(span[20..]);
        int maxChunks = BinaryPrimitives.ReadInt32LittleEndian(span[24..]), chunks = BinaryPrimitives.ReadInt32LittleEndian(span[28..]);
        if (!UserPointer(objects) || max is < ElementsPerChunk or > 1 << 28 || max % ElementsPerChunk != 0 || maxChunks != max / ElementsPerChunk ||
            count is < 64 || count > max || chunks < (count + ElementsPerChunk - 1) / ElementsPerChunk || chunks > maxChunks) return false;
        Span<byte> pointer = stackalloc byte[8], index = stackalloc byte[4];
        if (!memory.TryRead(objects, pointer)) return false;
        ulong chunk = BinaryPrimitives.ReadUInt64LittleEndian(pointer);
        if (!UserPointer(chunk)) return false;
        // The item size varies by engine build; each live object's InternalIndex must equal its slot.
        foreach (int size in new[] { 24, 16, 32 })
        {
            byte[] items = new byte[size * 64];
            if (!memory.TryRead(chunk, items)) continue;
            int matches = 0, live = 0;
            for (int slot = 0; slot < 64; slot++)
            {
                ulong value = BinaryPrimitives.ReadUInt64LittleEndian(items.AsSpan(slot * size));
                if (value == 0) continue;
                live++;
                if (UserPointer(value) && memory.TryRead(value + UObjectIndex, index) && BinaryPrimitives.ReadInt32LittleEndian(index) == slot) matches++;
            }
            if (live >= 32 && matches == live) { itemSize = size; return true; }
        }
        return false;
    }

    private UnrealLayout DeriveLayout(CancellationToken cancellation)
    {
        // CoreUObject registers its own types first; find the anchors among the earliest objects.
        var wanted = new HashSet<string>(StringComparer.Ordinal) { "Object", "Field", "Struct", "Class", "Vector", "Guid", "Transform", "Quat", "Box" };
        var found = new Dictionary<string, ulong>(StringComparer.Ordinal);
        int limit = Math.Min(ObjectCount, 200_000);
        for (int index = 0; index < limit && found.Count < wanted.Count; index++)
        {
            if ((index & 1023) == 0) cancellation.ThrowIfCancellationRequested();
            ulong obj = ObjectAt(index);
            if (obj == 0 || !TryObjectName(obj, out string name) || !wanted.Contains(name) || found.ContainsKey(name)) continue;
            ulong outer = OuterOf(obj);
            if (outer == 0 || !TryObjectName(outer, out string package) || package != "/Script/CoreUObject") continue;
            found[name] = obj;
        }
        foreach (string required in new[] { "Object", "Field", "Struct", "Class", "Vector" })
            if (!found.ContainsKey(required)) throw new InvalidDataException(
                $"The CoreUObject type '{required}' was not found; this engine build is not supported. {SampleObjects()}");

        // UStruct::SuperStruct: Class -> Struct -> Field -> Object.
        int super = -1;
        for (int offset = Layout.FieldNext + 8; offset <= 0x100; offset += 8)
            if (Pointer(found["Class"] + (uint)offset) == found["Struct"] && Pointer(found["Struct"] + (uint)offset) == found["Field"] &&
                Pointer(found["Field"] + (uint)offset) == found["Object"]) { super = offset; break; }
        if (super < 0) throw new InvalidDataException("UStruct::SuperStruct was not found.");

        ulong vector = found["Vector"];
        string[] axes = ["X", "Y", "Z"];
        // UE 4.25+: ChildProperties (FField). Earlier: Children (UField UProperty objects).
        for (int children = super + 8; children <= super + 0x40; children += 8)
        {
            ulong first = Pointer(vector + (uint)children);
            if (!UserPointer(first)) continue;
            UnrealLayout? layout = IsRegisteredObject(first) && TryObjectName(first, out string objectName) && axes.Contains(objectName)
                ? PropertyLayout(found, super, children, fieldProperties: false, nameOffset: UObjectName, nextOffset: Layout.FieldNext, classOffset: UObjectClass)
                : FieldLayout(found, super, children, first, axes);
            if (layout is not null) return layout;
        }
        throw new InvalidDataException("The property list of /Script/CoreUObject.Vector was not found.");
    }

    private UnrealLayout? FieldLayout(Dictionary<string, ulong> found, int super, int children, ulong first, string[] axes)
    {
        for (int nameOffset = 0x08; nameOffset <= 0x48; nameOffset += 4)
        {
            if (!TryNameAt(first + (uint)nameOffset, out string name) || !axes.Contains(name)) continue;
            for (int next = 0x08; next <= 0x48; next += 8)
            {
                if (next == nameOffset) continue;
                ulong second = Pointer(first + (uint)next);
                if (!UserPointer(second) || !TryNameAt(second + (uint)nameOffset, out string other) || other == name || !axes.Contains(other)) continue;
                for (int classOffset = 0x08; classOffset <= 0x18; classOffset += 8)
                {
                    ulong fieldClass = Pointer(first + (uint)classOffset);
                    if (UserPointer(fieldClass) && TryNameAt(fieldClass, out string type) && type is "FloatProperty" or "DoubleProperty" &&
                        PropertyLayout(found, super, children, true, nameOffset, next, classOffset) is { } layout) return layout;
                }
            }
        }
        return null;
    }

    private UnrealLayout? PropertyLayout(Dictionary<string, ulong> found, int super, int children, bool fieldProperties, int nameOffset, int nextOffset, int classOffset)
    {
        var draft = Layout with
        {
            FieldProperties = fieldProperties, SuperStruct = super, Children = children, PropertyClass = classOffset,
            PropertyName = nameOffset, PropertyNext = nextOffset
        };
        var probe = new UnrealReflection(memory, draft);
        var vector = probe.RawProperties(found["Vector"]);
        if (!vector.TryGetValue("X", out ulong x) || !vector.TryGetValue("Y", out ulong y) || !vector.TryGetValue("Z", out ulong z)) return null;
        int start = nameOffset + Layout.NameSize, end = nameOffset + 0x70;
        foreach (int size in new[] { 4, 8 })
            for (int offset = start; offset <= end; offset += 4)
            {
                if (probe.Int32(x + (uint)offset) != 0 || probe.Int32(y + (uint)offset) != size || probe.Int32(z + (uint)offset) != 2 * size) continue;
                if (found.TryGetValue("Guid", out ulong guid) && probe.RawProperties(guid) is { Count: 4 } parts &&
                    !(probe.Int32(parts["A"] + (uint)offset) == 0 && probe.Int32(parts["B"] + (uint)offset) == 4 &&
                      probe.Int32(parts["C"] + (uint)offset) == 8 && probe.Int32(parts["D"] + (uint)offset) == 12)) continue;
                int element = -1;
                for (int candidate = start; candidate < offset; candidate += 4)
                    if (probe.Int32(x + (uint)candidate) == size && probe.Int32(y + (uint)candidate) == size && probe.Int32(z + (uint)candidate) == size &&
                        probe.Int32(x + (uint)candidate - 4) == 1) { element = candidate; break; }
                if (element < 0) continue;
                int baseSize = probe.StructPropertyBase(found, offset);
                if (baseSize < 0) continue;
                return draft with { ArrayDim = element - 4, ElementSize = element, PropertyOffset = offset, PropertyBase = baseSize, DoubleVectors = size == 8 };
            }
        return null;
    }

    /// <summary>FStructProperty::Struct is the first subclass member, so its offset is the FProperty base size.</summary>
    private int StructPropertyBase(Dictionary<string, ulong> found, int offsetField)
    {
        ulong vector = found["Vector"];
        var checks = new List<(ulong Property, ulong Struct)>();
        if (found.TryGetValue("Transform", out ulong transform))
        {
            var parts = RawProperties(transform);
            if (parts.TryGetValue("Translation", out ulong translation)) checks.Add((translation, vector));
            if (parts.TryGetValue("Scale3D", out ulong scale)) checks.Add((scale, vector));
            if (parts.TryGetValue("Rotation", out ulong rotation) && found.TryGetValue("Quat", out ulong quat)) checks.Add((rotation, quat));
        }
        if (checks.Count < 2 && found.TryGetValue("Box", out ulong box))
        {
            var parts = RawProperties(box);
            if (parts.TryGetValue("Min", out ulong min)) checks.Add((min, vector));
            if (parts.TryGetValue("Max", out ulong max)) checks.Add((max, vector));
        }
        if (checks.Count < 2) return -1;
        for (int offset = (offsetField + 4 + 7) & ~7; offset <= offsetField + 0x80; offset += 8)
            if (checks.All(check => Pointer(check.Property + (uint)offset) == check.Struct)) return offset;
        return -1;
    }

    /// <summary>Raw facts about the first objects, for diagnosing an unsupported layout.</summary>
    private string SampleObjects()
    {
        var parts = new List<string>();
        for (int index = 0; index < 4; index++)
        {
            ulong obj = ObjectAt(index);
            byte[] raw = new byte[0x30];
            Read(obj, raw);
            parts.Add($"[{index}] name={ObjectName(obj)} class={ClassName(obj)} outer={ObjectName(OuterOf(obj))} bytes={Convert.ToHexString(raw)}");
        }
        return $"Name pool 0x{Layout.NamePool:X} ({(Layout.CasePreservingNames ? "case-preserving" : "compact")}), object array 0x{Layout.ObjectArray:X}, " +
            $"{ObjectCount:N0} objects: " + string.Join("; ", parts);
    }

    // ------------------------------------------------------------------ Primitive reads

    private bool Read(ulong address, Span<byte> destination) => address != 0 && memory.TryRead(address, destination);
    internal ulong Pointer(ulong address) { Span<byte> value = stackalloc byte[8]; return Read(address, value) ? BinaryPrimitives.ReadUInt64LittleEndian(value) : 0; }
    private int Int32(ulong address) { Span<byte> value = stackalloc byte[4]; return Read(address, value) ? BinaryPrimitives.ReadInt32LittleEndian(value) : int.MinValue; }

    // ------------------------------------------------------------------ Names and objects

    /// <summary>Decodes an FName entry index and number. Each block holds 64K entry offsets of 2 (or 4, case-preserving) bytes.</summary>
    public bool TryName(uint index, uint number, out string name)
    {
        name = "";
        ulong key = index | (ulong)number << 32;
        if (names.TryGetValue(key, out var cached)) { name = cached; return true; }
        uint stride = Layout.CasePreservingNames ? 4u : 2u, prefix = Layout.CasePreservingNames ? 4u : 0u;
        uint block = index >> 16, offset = (index & 0xffff) * stride;
        if (block >= MaximumNameBlocks) return false;
        ulong blockAddress = Pointer(Layout.NamePool + NameBlocks + 8UL * block);
        Span<byte> header = stackalloc byte[2];
        if (!UserPointer(blockAddress) || !Read(blockAddress + offset + prefix, header)) return false;
        int value = BinaryPrimitives.ReadUInt16LittleEndian(header), length = Layout.CasePreservingNames ? value >> 1 : value >> 6;
        bool wide = (value & 1) != 0;
        if (length is < 1 or > 1024 || offset + prefix + 2 + length * (wide ? 2 : 1) > stride * NameOffsets) return false;
        int byteLen = length * (wide ? 2 : 1);
        Span<byte> stackBuf = stackalloc byte[512];
        byte[]? rented = byteLen > stackBuf.Length ? ArrayPool<byte>.Shared.Rent(byteLen) : null;
        try
        {
            Span<byte> text = rented is null ? stackBuf[..byteLen] : rented.AsSpan(0, byteLen);
            if (!Read(blockAddress + offset + prefix + 2, text)) return false;
            string decoded = wide ? Encoding.Unicode.GetString(text) : Encoding.Latin1.GetString(text);
            if (decoded.Any(char.IsControl)) return false;
            name = number == 0 ? decoded : decoded + "_" + (number - 1).ToString(CultureInfo.InvariantCulture);
            if (names.Count < 1_000_000) names[key] = name;
            return true;
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Reads an FName: comparison index and number, or comparison, display index and number when names preserve case.</summary>
    private bool TryNameAt(ulong address, out string name)
    {
        Span<byte> value = stackalloc byte[12];
        name = "";
        if (!Read(address, value[..Layout.NameSize])) return false;
        if (!Layout.CasePreservingNames) return TryName(BinaryPrimitives.ReadUInt32LittleEndian(value), BinaryPrimitives.ReadUInt32LittleEndian(value[4..]), out name);
        int display = Layout.DisplayIndexBeforeNumber ? 4 : 8, number = Layout.DisplayIndexBeforeNumber ? 8 : 4;
        return TryName(BinaryPrimitives.ReadUInt32LittleEndian(value[display..]), BinaryPrimitives.ReadUInt32LittleEndian(value[number..]), out name);
    }

    public int ObjectCount
    {
        get { int count = Int32(Layout.ObjectArray + 20); return count is > 0 and <= 1 << 28 ? count : 0; }
    }

    /// <summary>Returns the object in a GUObjectArray slot, or 0 for an empty or unreadable slot.</summary>
    public ulong ObjectAt(int index)
    {
        if (index < 0 || index >= ObjectCount) return 0;
        ulong chunk = Pointer(Pointer(Layout.ObjectArray) + 8UL * (uint)(index / ElementsPerChunk));
        return chunk == 0 ? 0 : Pointer(chunk + (ulong)(index % ElementsPerChunk) * (uint)Layout.ObjectItemSize);
    }

    /// <summary>Reads the object pointers of one 64K chunk in a single read; slots beyond the live count are zero.</summary>
    public ulong[] ObjectChunk(int chunkIndex)
    {
        int count = ObjectCount, first = chunkIndex * ElementsPerChunk;
        if (chunkIndex < 0 || first >= count) return [];
        int slots = Math.Min(ElementsPerChunk, count - first), size = Layout.ObjectItemSize;
        ulong chunk = Pointer(Pointer(Layout.ObjectArray) + 8UL * (uint)chunkIndex);
        var result = new ulong[slots];
        if (chunk == 0) return result;
        int totalBytes = slots * size;
        byte[] items = ArrayPool<byte>.Shared.Rent(totalBytes);
        try
        {
            var span = items.AsSpan(0, totalBytes);
            if (!memory.TryRead(chunk, span))
            {
                for (int slot = 0; slot < slots; slot++) result[slot] = Pointer(chunk + (ulong)(slot * size));
                return result;
            }
            for (int slot = 0; slot < slots; slot++) result[slot] = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(slot * size));
            return result;
        }
        finally { ArrayPool<byte>.Shared.Return(items); }
    }

    /// <summary>True when the object is still at its own slot in GUObjectArray, i.e. a live registered UObject.</summary>
    public bool IsRegisteredObject(ulong obj, int expectedIndex = -1)
    {
        if (!UserPointer(obj)) return false;
        int index = Int32(obj + UObjectIndex);
        return index >= 0 && (expectedIndex < 0 || index == expectedIndex) && ObjectAt(index) == obj;
    }

    public int IndexOf(ulong obj) => Int32(obj + UObjectIndex);
    public ulong ClassOf(ulong obj) => Pointer(obj + UObjectClass);
    public ulong OuterOf(ulong obj) => Pointer(obj + (uint)Layout.ObjectOuter);
    public ulong SuperOf(ulong type) => Pointer(type + (uint)Layout.SuperStruct);
    public bool IsDefaultObject(ulong obj) => (Int32(obj + UObjectFlags) & (ClassDefaultObjectFlag | ArchetypeObjectFlag)) != 0;
    public bool TryObjectName(ulong obj, out string name) => TryNameAt(obj + UObjectName, out name);
    public string ObjectName(ulong obj) => TryObjectName(obj, out string name) ? name : "<unnamed>";
    public string ClassName(ulong obj) => ObjectName(ClassOf(obj));

    /// <summary>Path name in Unreal's form, e.g. /Game/Maps/Arena.Arena:PersistentLevel.BP_Player_C_0.</summary>
    public string PathName(ulong obj)
    {
        var parts = new List<string>();
        for (ulong current = obj; current != 0 && parts.Count < 32; current = OuterOf(current)) parts.Add(ObjectName(current));
        parts.Reverse();
        var path = new StringBuilder(parts[0]);
        for (int i = 1; i < parts.Count; i++) path.Append(i == 1 ? '.' : i == 2 && parts.Count > 2 ? ':' : '.').Append(parts[i]);
        return path.ToString();
    }

    /// <summary>True when <paramref name="type"/> is, or derives from, a class/struct with this name.</summary>
    public bool Derives(ulong type, string name)
    {
        if (type == 0) return false;
        var key = (type, name.ToLowerInvariant());
        if (derivesCache.TryGetValue(key, out bool cached)) return cached;
        bool matched = false;
        for (int depth = 0; type != 0 && depth < 64; depth++, type = SuperOf(type))
            if (TryObjectName(type, out string current) && current.Equals(name, StringComparison.OrdinalIgnoreCase)) { matched = true; break; }
        if (derivesCache.Count < 131_072) derivesCache[key] = matched;
        return matched;
    }

    /// <summary>Cached class inheritance chain for a UClass/UStruct pointer, nearest first.</summary>
    public IReadOnlyList<string> ClassChainOf(ulong type)
    {
        if (type == 0) return [];
        if (classChains.TryGetValue(type, out var cached)) return cached;
        var chain = new List<string>();
        for (ulong current = type; current != 0 && chain.Count < 24; current = SuperOf(current)) chain.Add(ObjectName(current));
        if (classChains.Count < 65_536) classChains[type] = chain;
        return chain;
    }

    // ------------------------------------------------------------------ Properties

    /// <summary>Own properties only, by name, without type decoding; used during layout derivation.</summary>
    private Dictionary<string, ulong> RawProperties(ulong type)
    {
        var result = new Dictionary<string, ulong>(StringComparer.Ordinal);
        ulong current = Pointer(type + (uint)Layout.Children);
        for (int guard = 0; UserPointer(current) && guard < 4096; guard++, current = Pointer(current + (uint)Layout.PropertyNext))
            if (TryNameAt(current + (uint)Layout.PropertyName, out string name)) result.TryAdd(name, current);
        return result;
    }

    /// <summary>Properties declared on this class or struct and its supers, nearest declarations first.</summary>
    public IReadOnlyList<UnrealProperty> PropertiesOf(ulong type)
    {
        var all = new List<UnrealProperty>();
        for (int depth = 0; type != 0 && depth < 64; depth++, type = SuperOf(type)) all.AddRange(OwnProperties(type));
        return all;
    }

    /// <summary>Finds a property on the type or its supers: exact spelling first, then case-insensitively like FName comparison.</summary>
    public UnrealProperty? FindProperty(ulong type, string name)
    {
        foreach (var comparison in new[] { StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase })
        {
            ulong current = type;
            for (int depth = 0; current != 0 && depth < 64; depth++, current = SuperOf(current))
                foreach (var property in OwnProperties(current))
                    if (property.Name.Equals(name, comparison)) return property;
        }
        return null;
    }

    private IReadOnlyList<UnrealProperty> OwnProperties(ulong type)
    {
        Span<byte> nameBytes = stackalloc byte[8];
        ulong nameKey = Read(type + UObjectName, nameBytes) ? BinaryPrimitives.ReadUInt64LittleEndian(nameBytes) : 0;
        if (properties.TryGetValue((type, nameKey), out var cached)) return cached;
        string owner = ObjectName(type);
        var list = new List<UnrealProperty>();
        ulong current = Pointer(type + (uint)Layout.Children);
        for (int guard = 0; UserPointer(current) && guard < 8192; guard++, current = Pointer(current + (uint)Layout.PropertyNext))
            if (Describe(current, owner) is { } property) list.Add(property);
        if (properties.Count < 65_536) properties[(type, nameKey)] = list;
        return list;
    }

    /// <summary>Decodes one FProperty/UProperty. UFunctions in pre-4.25 Children lists are skipped.</summary>
    private UnrealProperty? Describe(ulong address, string owner)
    {
        if (!TryNameAt(address + (uint)Layout.PropertyName, out string name)) return null;
        ulong typeObject = Pointer(address + (uint)Layout.PropertyClass);
        if (!typeNames.TryGetValue(typeObject, out string? type))
        {
            type = Layout.FieldProperties ? TryNameAt(typeObject, out string fieldType) ? fieldType : "" : ObjectName(typeObject);
            typeNames[typeObject] = type;
        }
        if (!type.EndsWith("Property", StringComparison.Ordinal)) return null;
        int offset = Int32(address + (uint)Layout.PropertyOffset), size = Int32(address + (uint)Layout.ElementSize), dimension = Int32(address + (uint)Layout.ArrayDim);
        if (offset is < 0 or > 1 << 24 || size is < 0 or > 1 << 20 || dimension is < 1 or > 4096) return null;
        ulong data = Pointer(address + (uint)Layout.PropertyBase), data2 = Pointer(address + (uint)Layout.PropertyBase + 8);
        Span<byte> mask = stackalloc byte[4];
        Read(address + (uint)Layout.PropertyBase, mask);
        string? target = type switch
        {
            "StructProperty" => ObjectName(data),
            "ClassProperty" or "ClassPtrProperty" => ObjectName(data2),
            "ByteProperty" when data != 0 => ObjectName(data),
            "EnumProperty" => data2 != 0 ? ObjectName(data2) : null,
            "ArrayProperty" or "SetProperty" => Layout.FieldProperties ? TryNameAt(Pointer(data + (uint)Layout.PropertyClass), out string inner) ? inner : null
                : ObjectName(ClassOf(data)),
            _ when IsObjectReference(type) => ObjectName(data),
            _ => null
        };
        return new(name, type, offset, size, dimension, owner)
        {
            Address = address, TypeData = data, TypeData2 = data2, BoolByteOffset = mask[1], BoolByteMask = mask[2], Target = target
        };
    }

    internal static bool IsObjectReference(string type) => type is "ObjectProperty" or "ObjectPtrProperty" or "ClassProperty" or "ClassPtrProperty";

    // ------------------------------------------------------------------ Values

    /// <summary>A resolved property location inside a live object.</summary>
    public sealed record Location(ulong Address, UnrealProperty Property, int Index);

    /// <summary>
    /// Resolves a property path from an object: "Health", "Stats.Health", "Inventory[2]" (static or TArray element),
    /// or "Controller.Pawn.Health" through object references. Pointers are re-read on every call.
    /// </summary>
    public Location Resolve(ulong obj, string path)
    {
        ulong container = obj, type = ClassOf(obj);
        string[] segments = path.Split('.');
        for (int i = 0; i < segments.Length; i++)
        {
            string segment = segments[i];
            int index = -1, bracket = segment.IndexOf('[');
            if (bracket >= 0)
            {
                if (!segment.EndsWith(']') || !int.TryParse(segment.AsSpan(bracket + 1, segment.Length - bracket - 2), NumberStyles.None, CultureInfo.InvariantCulture, out index))
                    throw new ArgumentException($"'{segment}' is not a property name or Name[index].");
                segment = segment[..bracket];
            }
            var property = FindProperty(type, segment) ?? throw new KeyNotFoundException(
                $"{ObjectName(type)} has no property '{segment}'. Use Properties() to list what this object exposes.");
            ulong address = container + (uint)property.Offset;
            if (index >= 0)
            {
                if (property.Type == "ArrayProperty")
                {
                    ulong data = Pointer(address);
                    int count = Int32(address + 8);
                    if (index >= count) throw new ArgumentOutOfRangeException(nameof(path), $"{segment} has {count} elements; index {index} is outside it.");
                    var inner = Describe(property.TypeData, segment);
                    if (inner is null) throw new NotSupportedException($"The element type of {segment} could not be read.");
                    property = inner with { Name = $"{segment}[{index}]", Offset = 0, ArrayDim = 1 };
                    address = data + (ulong)index * (uint)inner.ElementSize;
                }
                else if (index < property.ArrayDim) address += (ulong)index * (uint)property.ElementSize;
                else throw new ArgumentOutOfRangeException(nameof(path), $"{segment} has {property.ArrayDim} elements; index {index} is outside it.");
            }
            if (i == segments.Length - 1) return new(address, property, index);
            if (property.Type == "StructProperty") { container = address; type = property.TypeData; continue; }
            if (IsObjectReference(property.Type))
            {
                ulong next = Pointer(address);
                if (next == 0) throw new NullReferenceException($"{segment} is null, so {string.Join('.', segments[(i + 1)..])} cannot be read.");
                if (!IsRegisteredObject(next)) throw new InvalidDataException($"{segment} does not point to a live object.");
                container = next; type = ClassOf(next); continue;
            }
            throw new ArgumentException($"{segment} is a {property.Type}; only struct and object properties can be followed with '.'.");
        }
        throw new ArgumentException("Choose a property path.");
    }

    /// <summary>Formats a property value: numbers, bools, enums, names, strings, object references and array counts.</summary>
    public (string Text, ulong Object, int? Count) ReadValue(Location location)
    {
        var property = location.Property;
        ulong address = location.Address;
        switch (property.Type)
        {
            case "BoolProperty":
            {
                Span<byte> value = stackalloc byte[1];
                if (!Read(address + property.BoolByteOffset, value)) throw Unreadable(property);
                byte mask = property.BoolByteMask == 0 ? (byte)0xff : property.BoolByteMask;
                return ((value[0] & mask) != 0 ? "True" : "False", 0, null);
            }
            case "NameProperty":
                return (TryNameAt(address, out string name) ? name : throw Unreadable(property), 0, null);
            case "StrProperty":
                return (ReadString(address) ?? throw Unreadable(property), 0, null);
            case "ArrayProperty" or "SetProperty" or "MapProperty":
            {
                int count = Int32(address + 8);
                if (count is < 0 or > 1 << 26) throw Unreadable(property);
                return ($"{count} elements", 0, count);
            }
            case "WeakObjectProperty":
            {
                int index = Int32(address), serial = Int32(address + 4);
                ulong target = index >= 0 && serial != 0 ? ObjectAt(index) : 0;
                return (target == 0 ? "None" : PathName(target), target, null);
            }
        }
        if (IsObjectReference(property.Type))
        {
            ulong target = Pointer(address);
            if (target != 0 && !IsRegisteredObject(target)) return ("<invalid>", 0, null);
            return (target == 0 ? "None" : PathName(target), target, null);
        }
        if (NumericKind(property) is { } kind)
        {
            byte[] bytes = new byte[kind.SizeInBytes()];
            if (!Read(address, bytes)) throw Unreadable(property);
            return (FormatValue(bytes, kind), 0, null);
        }
        throw new NotSupportedException($"{property.Name} is a {property.Type}{(property.Target is null ? "" : " of " + property.Target)}; " +
            "read its members with a longer path, or use AddressOf with a verified type.");
    }

    /// <summary>Encodes a write for a numeric, enum or bool property. Returns the address and bytes; the caller performs the write.</summary>
    public (ulong Address, byte[] Bytes) EncodeWrite(Location location, string value)
    {
        var property = location.Property;
        if (property.Type == "BoolProperty")
        {
            bool flag = value.Trim().ToLowerInvariant() switch
            {
                "true" or "1" => true, "false" or "0" => false,
                _ => throw new FormatException($"{property.Name} is a bool; write true or false.")
            };
            Span<byte> current = stackalloc byte[1];
            ulong address = location.Address + property.BoolByteOffset;
            if (!Read(address, current)) throw Unreadable(property);
            byte mask = property.BoolByteMask == 0 ? (byte)0xff : property.BoolByteMask;
            return (address, [(byte)(flag ? current[0] | mask : current[0] & ~mask)]);
        }
        var kind = NumericKind(property) ?? throw new NotSupportedException(
            $"{property.Name} is a {property.Type}. Only numeric, enum and bool properties can be written by name.");
        return (location.Address, ParseValue(value, kind, property.Name));
    }

    internal static string FormatValue(ReadOnlySpan<byte> value, ValueKind kind) => kind switch
    {
        ValueKind.Int8 => unchecked((sbyte)value[0]).ToString(CultureInfo.InvariantCulture),
        ValueKind.UInt8 => value[0].ToString(CultureInfo.InvariantCulture),
        ValueKind.Int16 => BinaryPrimitives.ReadInt16LittleEndian(value).ToString(CultureInfo.InvariantCulture),
        ValueKind.UInt16 => BinaryPrimitives.ReadUInt16LittleEndian(value).ToString(CultureInfo.InvariantCulture),
        ValueKind.Int32 => BinaryPrimitives.ReadInt32LittleEndian(value).ToString(CultureInfo.InvariantCulture),
        ValueKind.UInt32 => BinaryPrimitives.ReadUInt32LittleEndian(value).ToString(CultureInfo.InvariantCulture),
        ValueKind.Int64 => BinaryPrimitives.ReadInt64LittleEndian(value).ToString(CultureInfo.InvariantCulture),
        ValueKind.UInt64 => BinaryPrimitives.ReadUInt64LittleEndian(value).ToString(CultureInfo.InvariantCulture),
        ValueKind.Float32 => BinaryPrimitives.ReadSingleLittleEndian(value).ToString("R", CultureInfo.InvariantCulture),
        ValueKind.Float64 => BinaryPrimitives.ReadDoubleLittleEndian(value).ToString("R", CultureInfo.InvariantCulture),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static byte[] ParseValue(string text, ValueKind kind, string name)
    {
        var culture = CultureInfo.InvariantCulture;
        byte[] bytes = new byte[kind.SizeInBytes()];
        bool parsed = kind switch
        {
            ValueKind.Int8 => Store(sbyte.TryParse(text, NumberStyles.Integer, culture, out sbyte i8), () => bytes[0] = unchecked((byte)i8)),
            ValueKind.UInt8 => Store(byte.TryParse(text, NumberStyles.Integer, culture, out byte u8), () => bytes[0] = u8),
            ValueKind.Int16 => Store(short.TryParse(text, NumberStyles.Integer, culture, out short i16), () => BinaryPrimitives.WriteInt16LittleEndian(bytes, i16)),
            ValueKind.UInt16 => Store(ushort.TryParse(text, NumberStyles.Integer, culture, out ushort u16), () => BinaryPrimitives.WriteUInt16LittleEndian(bytes, u16)),
            ValueKind.Int32 => Store(int.TryParse(text, NumberStyles.Integer, culture, out int i32), () => BinaryPrimitives.WriteInt32LittleEndian(bytes, i32)),
            ValueKind.UInt32 => Store(uint.TryParse(text, NumberStyles.Integer, culture, out uint u32), () => BinaryPrimitives.WriteUInt32LittleEndian(bytes, u32)),
            ValueKind.Int64 => Store(long.TryParse(text, NumberStyles.Integer, culture, out long i64), () => BinaryPrimitives.WriteInt64LittleEndian(bytes, i64)),
            ValueKind.UInt64 => Store(ulong.TryParse(text, NumberStyles.Integer, culture, out ulong u64), () => BinaryPrimitives.WriteUInt64LittleEndian(bytes, u64)),
            ValueKind.Float32 => Store(float.TryParse(text, NumberStyles.Float, culture, out float f32) && float.IsFinite(f32), () => BinaryPrimitives.WriteSingleLittleEndian(bytes, f32)),
            ValueKind.Float64 => Store(double.TryParse(text, NumberStyles.Float, culture, out double f64) && double.IsFinite(f64), () => BinaryPrimitives.WriteDoubleLittleEndian(bytes, f64)),
            _ => false
        };
        return parsed ? bytes : throw new FormatException($"'{text}' is not a valid {kind} value for {name}.");
        static bool Store(bool ok, Action write) { if (ok) write(); return ok; }
    }

    internal static ValueKind? NumericKind(UnrealProperty property) => property.Type switch
    {
        "Int8Property" => ValueKind.Int8, "ByteProperty" => ValueKind.UInt8, "Int16Property" => ValueKind.Int16, "UInt16Property" => ValueKind.UInt16,
        "IntProperty" => ValueKind.Int32, "UInt32Property" => ValueKind.UInt32, "Int64Property" => ValueKind.Int64, "UInt64Property" => ValueKind.UInt64,
        "FloatProperty" => ValueKind.Float32, "DoubleProperty" => ValueKind.Float64,
        "EnumProperty" => property.ElementSize switch { 1 => ValueKind.UInt8, 2 => ValueKind.UInt16, 4 => ValueKind.Int32, 8 => ValueKind.Int64, _ => null },
        _ => null
    };

    private string? ReadString(ulong address)
    {
        ulong data = Pointer(address);
        int count = Int32(address + 8);
        if (data == 0 || count <= 0) return count == 0 || data == 0 ? "" : null;
        if (count > 65_536) return null;
        byte[] text = new byte[count * 2];
        return Read(data, text) ? Encoding.Unicode.GetString(text, 0, (count - 1) * 2) : null;
    }

    private static InvalidDataException Unreadable(UnrealProperty property) => new($"{property.Name} could not be read from the game.");
}
