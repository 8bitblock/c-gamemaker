using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using TrainerStudio.Core;
using Xunit;
using Xunit.Abstractions;

namespace TrainerStudio.AppTests;

public sealed class UnrealReflectionTests(ITestOutputHelper output)
{
    public static TheoryData<UnrealImage.Options> Layouts => new()
    {
        // Shipping UE5: compact names, 8-byte FField owner, double vectors.
        new(UnrealImage.Names.Compact, UnrealImage.Properties.Field8, DoubleVectors: true, ItemSize: 24),
        // Shipping UE 4.25–4.27: compact names, 16-byte FField owner, float vectors.
        new(UnrealImage.Names.Compact, UnrealImage.Properties.Field16, DoubleVectors: false, ItemSize: 24),
        // UE 4.23–4.24: properties are UObjects in UStruct::Children.
        new(UnrealImage.Names.Compact, UnrealImage.Properties.UObject, DoubleVectors: false, ItemSize: 24),
        // Case-preserving builds as observed in UE 4.27 and UE 5.6 programs.
        new(UnrealImage.Names.CasePreservingUe4, UnrealImage.Properties.Field16, DoubleVectors: false, ItemSize: 24),
        new(UnrealImage.Names.CasePreservingUe5, UnrealImage.Properties.Field8, DoubleVectors: true, ItemSize: 24),
        new(UnrealImage.Names.Compact, UnrealImage.Properties.Field8, DoubleVectors: true, ItemSize: 16),
    };

    [Theory]
    [MemberData(nameof(Layouts))]
    public void DiscoveryDerivesTheLayoutAndScriptsUsePropertiesByName(UnrealImage.Options options)
    {
        var image = UnrealImage.Build(options);
        var reflection = UnrealReflection.Discover(image, UnrealImage.ModuleBase);
        Assert.Equal(options.Properties != UnrealImage.Properties.UObject, reflection.Layout.FieldProperties);
        Assert.Equal(options.DoubleVectors, reflection.Layout.DoubleVectors);
        Assert.Equal(options.Names != UnrealImage.Names.Compact, reflection.Layout.CasePreservingNames);
        Assert.Equal(image.Expected.PropertyOffset, reflection.Layout.PropertyOffset);
        Assert.Equal(image.Expected.PropertyBase, reflection.Layout.PropertyBase);
        Assert.Equal(options.ItemSize, reflection.Layout.ObjectItemSize);

        var game = image.Game(reflection);
        var player = Assert.IsType<UnrealObject>(game.Player);
        Assert.Equal("BP_Hero_C_0", player.Name);
        Assert.Equal(["BP_Hero_C", "Character", "Pawn", "Actor", "Object"], player.ClassChain);
        Assert.True(player.IsA("pawn"));
        Assert.Equal("/Game/Maps/Arena.Arena:PersistentLevel.BP_Hero_C_0", player.PathName);
        Assert.Equal(75f, player.Get<float>("Health"));
        Assert.Equal(100f, player.Set("Health", 100f));
        Assert.Equal(100f, BitConverter.ToSingle(image.Bytes(image.Hero + UnrealImage.HealthOffset, 4)));
        Assert.Equal(50, player.Add("Ammo", 20));
        Assert.Equal(120f, player.Get<float>("Stats.MaxHealth"));
        Assert.Equal(3, player.Count("Inventory"));
        Assert.Equal(20, player.Get<int>("Inventory[1]"));
        Assert.Equal("Hero", player.GetText("PlayerName"));
        Assert.Equal("Rifle", player.GetText("Tag"));
        Assert.Equal("Rifle_0", player.GetObject("Weapon")!.Name);
        Assert.Equal(30, player.Get<int>("Weapon.Rounds"));
        Assert.Equal(image.Hero + UnrealImage.HealthOffset, player.AddressOf("Health"));
        Assert.Contains(player.Properties(), property => property.Name == "Health" && property.Owner == "BP_Hero_C" && property.Type == "FloatProperty");
        Assert.Contains(player.Properties(), property => property.Name == "Controller" && property.Owner == "Pawn" && property.Target == "Controller");
        Assert.Equal(options.DoubleVectors ? "DoubleProperty" : "FloatProperty", Assert.Single(game.Properties("Vector"), property => property.Name == "Y").Type);

        // Bitfield bools touch only their mask and keep neighbouring flags.
        Assert.False(player.Get<bool>("bGodMode"));
        Assert.True(player.Set("bGodMode", true));
        Assert.Equal(0b1000_0101, image.Bytes(image.Hero + UnrealImage.FlagsOffset, 1)[0]);
        Assert.False(player.Set("bGodMode", false));
        Assert.Equal(0b1000_0001, image.Bytes(image.Hero + UnrealImage.FlagsOffset, 1)[0]);

        // Class defaults are hidden unless requested; names and exact paths select objects.
        Assert.Single(game.FindObjects("Character"));
        Assert.Equal(2, game.FindObjects("Character", includeDefaults: true).Count);
        Assert.Equal("Rifle_0", Assert.Single(game.FindObjects("Actor", "rifle")).Name);
        Assert.Equal(player.Address, game.GetObject("/Game/Maps/Arena.Arena:PersistentLevel.BP_Hero_C_0").Address);
        var summary = game.Describe();
        Assert.Contains("reflection layout", summary.Layout, StringComparison.Ordinal);
        Assert.True(summary.Objects > 64);
        Assert.Equal(UnrealImage.ModuleBase, summary.ModuleBase);
    }

    [Fact]
    public void InvalidPathsValuesAndTypesExplainTheirLimits()
    {
        var image = UnrealImage.Build(new(UnrealImage.Names.Compact, UnrealImage.Properties.Field8, true, 24));
        var player = image.Game(UnrealReflection.Discover(image, UnrealImage.ModuleBase)).Player!;
        Assert.Contains("Properties()", Assert.Throws<KeyNotFoundException>(() => player.Get<float>("Helth")).Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => player.Get<int>("Inventory[3]"));
        Assert.Throws<FormatException>(() => player.Set("Ammo", 1.5));
        Assert.Throws<InvalidCastException>(() => player.Get<int>("PlayerName"));
        Assert.Contains("Only numeric", Assert.Throws<NotSupportedException>(() => player.Set("Stats", 1)).Message);
        Assert.Throws<ArgumentException>(() => player.Get<int>("Health.Value"));
        Assert.Throws<FormatException>(() => player.Set("Health", float.NaN));
        Assert.Equal(75f, player.Get<float>("health")); // Reflection names are case-insensitive, like FNames.
    }

    [Fact]
    public void DestroyedObjectsAndEarlierAttachmentsAreRefusedBeforeAnyWrite()
    {
        var image = UnrealImage.Build(new(UnrealImage.Names.Compact, UnrealImage.Properties.Field8, true, 24));
        var reflection = UnrealReflection.Discover(image, UnrealImage.ModuleBase);
        var game = image.Game(reflection);
        var player = game.Player!;
        Assert.True(player.Exists);
        image.Destroy(player.Index);
        Assert.False(player.Exists);
        Assert.Contains("no longer exists", Assert.Throws<InvalidOperationException>(() => player.Set("Health", 1f)).Message);
        Assert.Equal(75f, BitConverter.ToSingle(image.Bytes(image.Hero + UnrealImage.HealthOffset, 4)));
        Assert.Null(game.Player);

        // A handle observed in an earlier attachment is refused even when the address is still valid.
        var other = UnrealImage.Build(new(UnrealImage.Names.Compact, UnrealImage.Properties.Field8, true, 24));
        var live = other.Game(UnrealReflection.Discover(other, UnrealImage.ModuleBase)).Player!;
        var request = new UnrealRequest(UnrealOperation.Write, UnrealImage.Module, UnrealImage.Sha256) { Object = new(live.Address, live.Index, Guid.NewGuid()), Path = "Health", Value = "1" };
        Assert.Contains("earlier attachment", Assert.Throws<InvalidOperationException>(() =>
            UnrealRequestHandler.Execute(UnrealReflection.Discover(other, UnrealImage.ModuleBase), request, Guid.NewGuid(), UnrealImage.ModuleBase, other.Write)).Message);
        Assert.Equal(75f, BitConverter.ToSingle(other.Bytes(other.Hero + UnrealImage.HealthOffset, 4)));
    }

    [Fact]
    public void NonUnrealProcessesReportWhatWasMissing()
    {
        var image = UnrealImage.Build(new(UnrealImage.Names.Compact, UnrealImage.Properties.Field8, true, 24));
        image.CorruptNamePool();
        Assert.Contains("name pool", Assert.Throws<InvalidDataException>(() => UnrealReflection.Discover(image, UnrealImage.ModuleBase)).Message);
    }

    [Fact]
    public void PageCacheServesRepeatedReadsAndFallsBackAtUnreadableEdges()
    {
        var image = UnrealImage.Build(new(UnrealImage.Names.Compact, UnrealImage.Properties.Field8, true, 24));
        var counting = new CountingMemory(image);
        var cache = new UnrealPageCache(counting);
        Span<byte> value = stackalloc byte[8];
        Assert.True(cache.TryRead(image.Hero, value));
        Assert.True(cache.TryRead(image.Hero + 8, value));
        Assert.Equal(1, counting.Reads);
        Assert.False(cache.TryRead(0x10, value)); // Unmapped: one page read, one direct attempt.
        cache.Clear();
        Assert.True(cache.TryRead(image.Hero, value));
        Assert.Equal(4, counting.Reads);
    }

    [Fact]
    public void RunningUnrealProcessesExposeTheirReflection()
    {
        // Opt-in, read-only: TRAINER_STUDIO_TEST_UNREAL_PIDS="1234;5678" names running x64 Unreal processes
        // (a game, or its Engine/Binaries/Win64/CrashReportClient.exe in -MONITOR mode). Nothing is written.
        string? list = Environment.GetEnvironmentVariable("TRAINER_STUDIO_TEST_UNREAL_PIDS");
        if (string.IsNullOrWhiteSpace(list)) return;
        foreach (string text in list.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            using var process = Process.GetProcessById(int.Parse(text));
            using var memory = new ProcessMemory(process.Id);
            var timer = Stopwatch.StartNew();
            var reflection = UnrealReflection.Discover(memory, (ulong)process.MainModule!.BaseAddress);
            output.WriteLine($"== {process.MainModule.FileName} ({timer.ElapsedMilliseconds} ms): {reflection.Layout.Describe()}, {reflection.ObjectCount:N0} objects");
            var session = Guid.NewGuid();
            UnrealResult Run(UnrealRequest request) => UnrealRequestHandler.Execute(reflection.WithMemory(new UnrealPageCache(memory)), request, session,
                (ulong)process.MainModule.BaseAddress, (_, _) => throw new InvalidOperationException("This check is read-only."));
            timer.Restart();
            var classes = Run(new(UnrealOperation.FindObjects, "x.exe", new string('0', 64)) { ClassName = "Class", Count = 5 });
            output.WriteLine($"   {classes.Total:N0} classes found in {timer.ElapsedMilliseconds} ms; e.g. {string.Join(", ", classes.Objects!.Select(item => item.PathName))}");
            var vector = Run(new(UnrealOperation.Properties, "x.exe", new string('0', 64)) { ClassName = "Vector" }).Properties!;
            Assert.Equal(["X", "Y", "Z"], vector.Select(property => property.Name).Order());
            foreach (var property in Run(new(UnrealOperation.Properties, "x.exe", new string('0', 64)) { ClassName = "Transform" }).Properties!)
                output.WriteLine($"   Transform.{property.Name}: {property.Type}<{property.Target}> @0x{property.Offset:X}");
        }
    }

    private sealed class CountingMemory(IUnrealMemory inner) : IUnrealMemory
    {
        public int Reads;
        public bool TryRead(ulong address, Span<byte> destination) { Reads++; return inner.TryRead(address, destination); }
    }

    private sealed class ProcessMemory : IUnrealMemory, IDisposable
    {
        private readonly nint handle;
        public ProcessMemory(int processId) => handle = OpenProcess(0x0010 | 0x0400, false, processId);
        public bool TryRead(ulong address, Span<byte> destination)
        {
            byte[] buffer = new byte[destination.Length];
            if (!ReadProcessMemory(handle, (nint)address, buffer, buffer.Length, out nint read) || read != buffer.Length) return false;
            buffer.CopyTo(destination);
            return true;
        }
        public void Dispose() => CloseHandle(handle);
        [DllImport("kernel32.dll")] private static extern nint OpenProcess(int access, bool inherit, int processId);
        [DllImport("kernel32.dll")] private static extern bool ReadProcessMemory(nint process, nint address, byte[] buffer, nint size, out nint read);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    }
}

/// <summary>
/// A synthetic Unreal process: a PE header with a writable .data section holding FNamePool and GUObjectArray, CoreUObject
/// reflection types, and a small gameplay hierarchy (LocalPlayer -> PlayerController -> BP_Hero_C) with typed properties.
/// </summary>
public sealed class UnrealImage : IUnrealMemory
{
    public enum Names { Compact, CasePreservingUe4, CasePreservingUe5 }
    public enum Properties { Field16, Field8, UObject }
    public sealed record Options(Names Names, Properties Properties, bool DoubleVectors, int ItemSize)
    {
        public override string ToString() => $"{Names}/{Properties}/{(DoubleVectors ? "double" : "float")}/{ItemSize}";
    }
    public sealed record Offsets(int PropertyOffset, int PropertyBase);

    public const ulong ModuleBase = 0x140000000;
    public const string Module = "Example-Win64-Shipping.exe";
    public static readonly string Sha256 = new('A', 64);
    public const int HealthOffset = 0x300, FlagsOffset = 0x304;
    private const ulong DataRva = 0x1000, PoolRva = DataRva + 0x100, ArrayRva = DataRva + 0x18000;
    private const int ClassFlag = 0x10;

    private readonly SortedDictionary<ulong, byte[]> blocks = [];
    private readonly Options options;
    private readonly int nameSize, outer, fieldNext, super, children;
    private readonly int fieldClass, fieldName, fieldNextOffset, arrayDim, propertyOffset, propertyBase;
    private readonly List<ulong> objects = [];
    private readonly Dictionary<string, uint> nameIndex = [];
    private ulong heap = 0x2000_0000_0000, namesBlock, chunk;
    private int nameCursor;
    public Offsets Expected { get; }
    public ulong Hero { get; private set; }

    private UnrealImage(Options options)
    {
        this.options = options;
        bool preserving = options.Names != Names.Compact;
        nameSize = preserving ? 12 : 8;
        outer = preserving ? 0x28 : 0x20;
        fieldNext = outer + 8;
        super = fieldNext + 8 + 0x10; // UField::Next, then FStructBaseChain.
        children = super + (options.Properties == Properties.UObject ? 8 : 16); // Children, or ChildProperties after it.
        if (options.Properties == Properties.UObject) { fieldClass = 0x10; fieldName = 0x18; fieldNextOffset = fieldNext; arrayDim = fieldNext + 8; }
        else
        {
            fieldClass = 0x08;
            fieldNextOffset = options.Properties == Properties.Field16 ? 0x20 : 0x18;
            fieldName = fieldNextOffset + 8;
            arrayDim = Align(Align(fieldName + nameSize, 4) + 4, 8) + (options.Properties == Properties.Field8 ? 8 : 0);
        }
        propertyOffset = arrayDim + 20;
        propertyBase = Align(propertyOffset + 4 + nameSize, 8) + 32;
        Expected = new(propertyOffset, propertyBase);
    }

    private static int Align(int value, int alignment) => (value + alignment - 1) & ~(alignment - 1);

    public static UnrealImage Build(Options options)
    {
        var image = new UnrealImage(options);
        image.Populate();
        return image;
    }

    // ---- memory

    public bool TryRead(ulong address, Span<byte> destination)
    {
        foreach (var (start, bytes) in blocks)
        {
            if (address < start) break;
            if (address + (ulong)destination.Length <= start + (ulong)bytes.Length)
            { bytes.AsSpan((int)(address - start), destination.Length).CopyTo(destination); return true; }
        }
        return false;
    }

    public byte[] Bytes(ulong address, int count) { byte[] value = new byte[count]; Assert.True(TryRead(address, value)); return value; }

    public void Write(ulong address, byte[] value)
    {
        foreach (var (start, bytes) in blocks)
            if (address >= start && address + (ulong)value.Length <= start + (ulong)bytes.Length) { value.CopyTo(bytes, (int)(address - start)); return; }
        throw new InvalidOperationException($"0x{address:X} is not mapped.");
    }

    /// <summary>Page-sized allocations with a gap after each, like committed heap pages.</summary>
    private ulong Allocate(int size)
    {
        ulong address = heap;
        int pages = Align(size, 0x1000);
        blocks[address] = new byte[pages];
        heap += (ulong)pages + 0x1000;
        return address;
    }

    private void U16(ulong address, int value) => Write(address, BitConverter.GetBytes((ushort)value));
    private void U32(ulong address, uint value) => Write(address, BitConverter.GetBytes(value));
    private void I32(ulong address, int value) => Write(address, BitConverter.GetBytes(value));
    private void U64(ulong address, ulong value) => Write(address, BitConverter.GetBytes(value));

    // ---- names

    private uint Name(string text)
    {
        if (nameIndex.TryGetValue(text, out uint known)) return known;
        bool preserving = options.Names != Names.Compact;
        int stride = preserving ? 4 : 2;
        uint index = (uint)(nameCursor / stride);
        byte[] chars = Encoding.ASCII.GetBytes(text);
        ulong entry = namesBlock + (ulong)nameCursor;
        if (preserving) { U32(entry, index); U16(entry + 4, chars.Length << 1); Write(entry + 6, chars); }
        else { U16(entry, chars.Length << 6 | (text.Length & 31) << 1); Write(entry + 2, chars); }
        nameCursor = Align(nameCursor + (preserving ? 6 : 2) + chars.Length, stride);
        nameIndex[text] = index;
        return index;
    }

    private void WriteName(ulong address, string text)
    {
        int number = 0;
        int underscore = text.LastIndexOf('_');
        if (underscore > 0 && int.TryParse(text.AsSpan(underscore + 1), out int suffix) && text[(underscore + 1)..] == suffix.ToString()) { number = suffix + 1; text = text[..underscore]; }
        uint index = Name(text);
        U32(address, index);
        switch (options.Names)
        {
            case Names.Compact: U32(address + 4, (uint)number); break;
            case Names.CasePreservingUe4: U32(address + 4, index); U32(address + 8, (uint)number); break;
            case Names.CasePreservingUe5: U32(address + 4, (uint)number); U32(address + 8, index); break;
        }
    }

    // ---- objects

    private ulong Object(string name, ulong type, ulong outerObject, int size = 0x400, int flags = 0)
    {
        ulong obj = Allocate(size);
        int index = objects.Count;
        objects.Add(obj);
        U64(obj, ModuleBase + 0x2000); // vtable
        I32(obj + 0x08, flags);
        I32(obj + 0x0C, index);
        U64(obj + 0x10, type);
        WriteName(obj + 0x18, name);
        U64(obj + (ulong)outer, outerObject);
        U64(chunk + (ulong)(index * options.ItemSize), obj);
        I32(ModuleBase + ArrayRva + 0x10 + 20, objects.Count);
        return obj;
    }

    public void Destroy(int index)
    {
        U64(chunk + (ulong)(index * options.ItemSize), 0);
        Write(objects[index] + 0x0C, BitConverter.GetBytes(-1));
    }

    public void CorruptNamePool() => Write(namesBlock + 2, "Nope"u8.ToArray());

    private readonly Dictionary<string, ulong> fieldClasses = [];
    private ulong classClass, structClass, propertyOwner;

    private ulong PropertyType(string type)
    {
        if (fieldClasses.TryGetValue(type, out ulong known)) return known;
        ulong address;
        if (options.Properties == Properties.UObject) address = Object(type, classClass, objects[0]);
        else { address = Allocate(0x40); WriteName(address, type); }
        return fieldClasses[type] = address;
    }

    private sealed record Field(string Name, string Type, int Offset, int Size, ulong Data = 0, byte Mask = 0, byte ByteOffset = 0);

    private ulong Property(Field field, ulong owner)
    {
        ulong property = options.Properties == Properties.UObject
            ? Object(field.Name, PropertyType(field.Type), owner, 0x100)
            : Allocate(0x100);
        if (options.Properties != Properties.UObject) { U64(property + (ulong)fieldClass, PropertyType(field.Type)); U64(property + 0x10, owner); WriteName(property + (ulong)fieldName, field.Name); }
        I32(property + (ulong)arrayDim, 1);
        I32(property + (ulong)arrayDim + 4, field.Size);
        I32(property + (ulong)propertyOffset, field.Offset);
        U64(property + (ulong)propertyBase, field.Data);
        if (field.Type == "BoolProperty") Write(property + (ulong)propertyBase, [1, field.ByteOffset, field.Mask, field.Mask]);
        return property;
    }

    private ulong Type(string name, ulong typeClass, ulong package, ulong superType, params Field[] fields)
    {
        ulong type = Object(name, typeClass, package);
        U64(type + (ulong)super, superType);
        ulong next = 0;
        foreach (var field in fields.Reverse())
        {
            ulong property = Property(field, type);
            U64(property + (ulong)fieldNextOffset, next);
            next = property;
        }
        U64(type + (ulong)children, next);
        return type;
    }

    private void SetString(ulong address, string text)
    {
        byte[] chars = Encoding.Unicode.GetBytes(text + "\0");
        ulong data = Allocate(chars.Length);
        Write(data, chars);
        U64(address, data); I32(address + 8, text.Length + 1); I32(address + 12, text.Length + 1);
    }

    private void Populate()
    {
        // Module: DOS/PE header, one writable data section.
        byte[] header = new byte[0x400];
        header[0] = (byte)'M'; header[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x3C), 0x80);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x80), 0x4550);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x84), 0x8664);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x86), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x94), 0xF0);
        int section = 0x80 + 24 + 0xF0;
        ".data"u8.CopyTo(header.AsSpan(section));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(section + 8), 0x20000);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(section + 12), (uint)DataRva);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(section + 36), 0xC0000040);
        blocks[ModuleBase] = header;
        blocks[ModuleBase + DataRva] = new byte[0x20000];

        bool preserving = options.Names != Names.Compact;
        namesBlock = Allocate((preserving ? 4 : 2) * 65536);
        U64(ModuleBase + PoolRva + 0x10, namesBlock); // Blocks[0]; CurrentBlock = 0.
        Name("None"); Name("ByteProperty");
        chunk = Allocate(65536 * options.ItemSize);
        ulong chunkTable = Allocate(8 * 33);
        U64(chunkTable, chunk);
        ulong array = ModuleBase + ArrayRva + 0x10;
        U64(array, chunkTable); I32(array + 16, 33 * 65536); I32(array + 24, 33); I32(array + 28, 1);

        // CoreUObject. The Class class is its own class.
        ulong core = Object("/Script/CoreUObject", 0, 0);
        ulong objectType = Object("Object", 0, core);
        classClass = Object("Class", 0, core);
        foreach (ulong item in new[] { objectType, classClass }) U64(item + 0x10, classClass);
        ulong field = Object("Field", classClass, core), structType = Object("Struct", classClass, core), packageClass = Object("Package", classClass, core);
        structClass = Object("ScriptStruct", classClass, core);
        U64(core + 0x10, packageClass);
        U64(objectType + (ulong)super, 0); U64(field + (ulong)super, objectType); U64(structType + (ulong)super, field);
        U64(classClass + (ulong)super, structType); U64(structClass + (ulong)super, structType); U64(packageClass + (ulong)super, objectType);
        int scalar = options.DoubleVectors ? 8 : 4;
        string real = options.DoubleVectors ? "DoubleProperty" : "FloatProperty";
        ulong vector = Type("Vector", structClass, core, 0, new Field("X", real, 0, scalar), new Field("Y", real, scalar, scalar), new Field("Z", real, 2 * scalar, scalar));
        ulong quat = Type("Quat", structClass, core, 0, new Field("X", real, 0, scalar), new Field("Y", real, scalar, scalar), new Field("Z", real, 2 * scalar, scalar), new Field("W", real, 3 * scalar, scalar));
        Type("Guid", structClass, core, 0, new Field("A", "IntProperty", 0, 4), new Field("B", "IntProperty", 4, 4), new Field("C", "IntProperty", 8, 4), new Field("D", "IntProperty", 12, 4));
        Type("Transform", structClass, core, 0, new Field("Rotation", "StructProperty", 0, 4 * scalar, quat),
            new Field("Translation", "StructProperty", 4 * scalar, 3 * scalar, vector), new Field("Scale3D", "StructProperty", 8 * scalar, 3 * scalar, vector));

        // Engine and a Blueprint hero.
        ulong engine = Object("/Script/Engine", packageClass, 0);
        ulong actor = Type("Actor", classClass, engine, objectType);
        ulong controller = Type("Controller", classClass, engine, actor);
        ulong pawn = Type("Pawn", classClass, engine, actor, new Field("Controller", "ObjectProperty", 0x280, 8, controller));
        ulong character = Type("Character", classClass, engine, pawn);
        ulong playerController = Type("PlayerController", classClass, engine, controller, new Field("AcknowledgedPawn", "ObjectProperty", 0x2A0, 8, pawn));
        ulong localPlayer = Type("LocalPlayer", classClass, engine, objectType, new Field("PlayerController", "ObjectProperty", 0x30, 8, playerController));
        ulong weaponType = Type("Weapon", classClass, engine, actor, new Field("Rounds", "IntProperty", 0x250, 4));
        while (objects.Count < 64) Object("Filler", classClass, engine); // Discovery samples the first 64 slots.

        ulong game = Object("/Game/Blueprints/BP_Hero", packageClass, 0);
        ulong stats = Type("HeroStats", structClass, game, 0, new Field("MaxHealth", "FloatProperty", 0, 4));
        ulong inner = options.Properties == Properties.UObject ? Object("Inventory", PropertyType("IntProperty"), game, 0x100) : Allocate(0x100);
        if (options.Properties != Properties.UObject) { U64(inner + (ulong)fieldClass, PropertyType("IntProperty")); WriteName(inner + (ulong)fieldName, "Inventory"); }
        I32(inner + (ulong)arrayDim, 1); I32(inner + (ulong)arrayDim + 4, 4);
        ulong hero = Type("BP_Hero_C", classClass, game, character,
            new Field("Health", "FloatProperty", HealthOffset, 4), new Field("bGodMode", "BoolProperty", FlagsOffset, 1, Mask: 0x04),
            new Field("Ammo", "IntProperty", 0x308, 4), new Field("Stats", "StructProperty", 0x310, 4, stats),
            new Field("Inventory", "ArrayProperty", 0x318, 16, inner), new Field("PlayerName", "StrProperty", 0x328, 16),
            new Field("Tag", "NameProperty", 0x338, nameSize), new Field("Weapon", "ObjectProperty", 0x348, 8, weaponType));
        Object("Default__BP_Hero_C", hero, game, flags: ClassFlag);

        ulong map = Object("/Game/Maps/Arena", packageClass, 0);
        ulong world = Object("Arena", classClass, map);
        ulong level = Object("PersistentLevel", classClass, world);
        Hero = Object("BP_Hero_C_0", hero, level);
        Write(Hero + HealthOffset, BitConverter.GetBytes(75f));
        Write(Hero + FlagsOffset, [0b1000_0001]);
        I32(Hero + 0x308, 30);
        Write(Hero + 0x310, BitConverter.GetBytes(120f));
        ulong items = Allocate(12);
        I32(items, 10); I32(items + 4, 20); I32(items + 8, 30);
        U64(Hero + 0x318, items); I32(Hero + 0x320, 3); I32(Hero + 0x324, 3);
        SetString(Hero + 0x328, "Hero");
        WriteName(Hero + 0x338, "Rifle");
        ulong weapon = Object("Rifle_0", weaponType, level);
        I32(weapon + 0x250, 30);
        U64(Hero + 0x348, weapon);
        ulong pc = Object("PlayerController_0", playerController, level);
        U64(pc + 0x2A0, Hero);
        U64(Hero + 0x280, pc);
        ulong player = Object("LocalPlayer_0", localPlayer, objects[0]);
        U64(player + 0x30, pc);
        U32(ModuleBase + PoolRva + 0x0C, (uint)nameCursor); // CurrentByteCursor.
    }

    /// <summary>A script-facing UnrealGame whose API executes requests directly against this image.</summary>
    public UnrealGame Game(UnrealReflection reflection, Guid? session = null) => new(CreateApi(reflection, session), Module, Sha256);

    /// <summary>A script API whose Unreal requests run against this image; other operations are unsupported.</summary>
    public ITrainerScriptApi CreateApi(UnrealReflection reflection, Guid? session = null) => new Api(this, reflection, session ?? Guid.Empty);

    private sealed class Api(UnrealImage image, UnrealReflection reflection, Guid session) : ITrainerScriptApi
    {
        private readonly Guid id = session == Guid.Empty ? Guid.NewGuid() : session;
        public CancellationToken Cancellation => CancellationToken.None;
        public UnrealResult Unreal(UnrealRequest request) =>
            UnrealRequestHandler.Execute(reflection.WithMemory(new UnrealPageCache(image)), request, id, ModuleBase, image.Write);
        public ulong Resolve(AddressRecipe recipe) => throw new NotSupportedException();
        public T Read<T>(ulong address) where T : struct => throw new NotSupportedException();
        public void Write<T>(ulong address, T value) where T : struct => throw new NotSupportedException();
        public void Log(object? value) { }
        public void ReportState(string key, string label, string value, string? subject = null) { }
        public Task Delay(int milliseconds) => Task.CompletedTask;
    }
}
