using System.Buffers.Binary;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using Iced.Intel;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record EnfusionRegistrationMetadata(IReadOnlyList<EnfusionNativeType> Types,
    IReadOnlyList<EnfusionNativeBinding> Bindings, int UnresolvedOwnerCount);
public sealed record EnfusionNativeCatalog(string ExecutablePath, string Module, string Sha256, uint ImageSize,
    IReadOnlyList<EnfusionNativeType> Types, IReadOnlyList<EnfusionNativeBinding> Bindings, IReadOnlyList<string> Notes);
public sealed record EnfusionDiscoveryAnchor(uint Rva, string BytesHex, string Evidence);
internal sealed record EnfusionNamedConstructor(uint Caller, uint Target, string Type);
internal sealed record EnfusionRegistrationBuild(string Version, uint ImageSize, uint RegisterBinding, uint ConstructType,
    uint GetNameWrapper, uint GetOriginWrapper, bool HasCatalogSearch, IReadOnlyList<EnfusionDiscoveryAnchor> Anchors,
    IReadOnlyList<EnfusionNamedConstructor> NamedConstructors)
{
    public bool ConstructsType(uint caller, uint? target, string name) =>
        target == ConstructType || NamedConstructors.Any(entry => entry.Caller == caller && entry.Target == target && entry.Type == name);
}

/// <summary>Reads PE registration instructions and data without loading or executing game code.</summary>
public static class EnfusionNativeDiscovery
{
    public const uint ImageSize = 0x2506000;
    public const uint UpdatedImageSize = 0x25AB000;
    private const int MaximumBindings = 20000;
    private const int MaximumFunctions = 100000;
    private const int MaximumDecodedBytes = 32 * 1024 * 1024;
    private const int MaximumBranchCandidates = 2_000_000;
    public static IReadOnlyList<EnfusionDiscoveryAnchor> CodeAnchors { get; } =
    [
        new(0x8A41A0, "0FB644242888442428E932DF0600", "Native method-binding thunk forwards the named wrapper to the script registry."),
        new(0x9120E0, "48895C240848896C2410488974241848897C242041564881EC500400004D8BF1498BE8488BFA488BF1498BD0488BCFE85CFEF8FF33DB83F8FF740C8BC8488B47", "Registration resolves the named class method before storing its wrapper."),
        new(0xC83480, "48895C24084889742418574883EC30488BFA488BF1BA09000000B9C8000000E8DC6CB9FF488BD848894424484885C07436E8AA1CC1FF488944242041B9F80000004C8D05F82ACA00488B5710488BCBE86CEEC0FF488D052DD8DE00488903816350FFFDFF", "IEntity class construction uses its actual name and descriptor."),
        new(0xC83960, "48895C2408574883EC30498BF9C644242001488BDA4C8D0DA42E0400488BD74C8D058A43C200488BCBE81208C2FF", "IEntity method-registration block carries the class descriptor and literal name/wrapper pair."),
        new(0xCC6C70, "48895C24084889742410574883EC20488BFA488BD933D2E87463BCFF488B0B488BD0488B09E81660BCFF488BC84C8B0041FF5070488B5F08488BF0488BCBE85D55BCFF84C0740E488B0F4C8BC6488BD3E81B69BCFF488B5C2430488B7424384883C4205FC3", "GetOrigin resolves native IEntity and copies its slot-14 vector result."),
        new(0x49D770, "48895C24084889742410574883EC20488BFA488BD933D2E874F83E00488B0B488BD0488B09E816F53E00488B5F08488D35DFBCCC01488B88E00000004885C9480F45F14885DB74398B431025000000F03D00000050752A8B4314C1E806A8017520488B3F488BCFE824F93E0084C075114533C94C8BC7488BD3488BCEE82FEF3E00488B5C2430488B7424384883C4205FC3", "GetName resolves native IEntity and passes its name string to the VM result."),
        new(0x309620, "40534883EC204883B9C000000000488BD97533488B81200100004885C07427488B48704885C9741EE8D3B94A0084C07515488B8320010000488B40704883C0584883C4205BC3488D83A40000004883C4205BC3", "ChimeraCharacter origin getter selects the current component or entity origin.")
    ];

    private static readonly EnfusionRegistrationBuild Version18013 = new(EnfusionNativeBuild.Version, ImageSize,
        0x8A41A0, 0x892340, 0x49D770, 0xCC6C70, false, CodeAnchors, []);
    private static readonly EnfusionRegistrationBuild Version19037 = new(EnfusionNativeBuild.UpdatedVersion, UpdatedImageSize,
        0x8BE570, 0x8AC900, 0x4A3590, 0xCF5130, true,
        [
            new(0x8BE570, "0FB644242888442428E9C2000600", "Method-binding thunk forwards to the script registry."),
            new(0xCB24F1, "4C8D0558C9CD00488B5710488BCBE8FCA3BFFF", "The type constructor receives the IEntity name."),
            new(0xCB2533, "4C8D0516C9CD00488B5710488BCE488B5C2440488B7424504883C4305FE93B040000", "The IEntity constructor passes its name to the method-registration block."),
            new(0xCB2D60, "4C8D0DC9230400C6442420014C8D0585B8D200488BD7488BCBE8F2B7C0FF", "IEntity registers the GetOrigin name and wrapper."),
            new(0xCB2E32, "4C8D0D57077FFFC6442420014C8D05BB97C200488BD7488BCBE820B7C0FF", "IEntity registers the GetName name and wrapper."),
            new(0x1ACBA3, "4C8D056EFB7201488B5710488BCBE8BA9C7000", "ChimeraGame constructs its specialized descriptor with its own name."),
            new(0x1ACBDE, "4C8D0533FB7201488B5710488BCE488B5C2440488B7424504883C4305FE9805C0000", "ChimeraGame passes its name to the GetPlayerController registration block."),
            new(0x277917, "4C8D0552A96901488B5310488BC8E8C6050000", "PlayerController constructs its specialized descriptor with its own name."),
            new(0x1A1CA5, "4C8D058C8F7301488B5710488BCBE8B84B7100", "PlayerManager constructs its descriptor with the PlayerManager name."),
            new(0x1A1CE0, "4C8D05518F7301488B5710488BCE488B5C2440488B7424504883C4305FE94E690000", "PlayerManager passes its name to the roster method registration block."),
            new(0x277945, "4C8D0524A96901488B5310488BCF488B5C24404883C4305FE90E4E0000", "PlayerController passes its name to the GetPlayerId and GetControlledEntity registration block.")
        ],
        [new(0x1ACAD0, 0x8B6870, "ChimeraGame"), new(0x2778A0, 0x277EF0, "PlayerController"), new(0x1A1C50, 0x8B6870, "PlayerManager")]);

    internal static EnfusionRegistrationBuild GetBuild(string module, string sha256)
    {
        EnfusionNativeBuild.Validate(module, sha256);
        return string.Equals(sha256, EnfusionNativeBuild.UpdatedSha256, StringComparison.OrdinalIgnoreCase) ? Version19037 : Version18013;
    }

    public static Task<EnfusionNativeCatalog> DiscoverAsync(string executablePath, CancellationToken cancellation = default) => Task.Run(async () =>
    {
        if (RustDiscoveryClient.Enabled) return await RustDiscoveryClient.RunAsync<EnfusionNativeCatalog>("native.enfusion", executablePath, cancellation: cancellation);
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        string path = Path.GetFullPath(executablePath);
        if (!Path.GetFileName(path).Equals(EnfusionNativeBuild.Module, StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Select ArmaReforgerSteam.exe; launchers and diagnostic executables require separate qualification.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length is < 512 or > NativeBinaryRecovery.MaximumFileBytes) throw new InvalidDataException("The Enfusion executable exceeds the supported PE size.");
        byte[] bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes.AsMemory(), cancellation);
        string hash = Convert.ToHexString(SHA256.HashData(bytes));
        var build = GetBuild(Path.GetFileName(path), hash);
        using var image = new Image(bytes);
        if (image.Header.SizeOfImage != build.ImageSize) throw new InvalidDataException("The Enfusion image layout differs from the qualified build.");
        foreach (var anchor in build.Anchors)
        {
            cancellation.ThrowIfCancellationRequested();
            byte[] expected = Convert.FromHexString(anchor.BytesHex);
            if (!image.BytesAt(anchor.Rva, expected.Length, executable: true).SequenceEqual(expected))
                throw new InvalidDataException("The Enfusion instruction evidence differs: " + anchor.Evidence);
        }
        foreach (string marker in new[] { "EnfusionBasedGame", "Enfusion.timestamps.v1", ".?AVEnforceScriptContext@enf@@" })
            if (!image.HasDataString(marker)) throw new InvalidDataException("The executable lacks the qualified Enfusion data markers.");
        var metadata = InspectRegistrationMetadata(image, build, cancellation);
        bool HasBinding(string owner, string name, uint wrapper) => metadata.Bindings.Any(binding =>
            binding.DeclaringType == owner && binding.Name == name && binding.WrapperRva == wrapper);
        if (!HasBinding("IEntity", "GetName", build.GetNameWrapper) || !HasBinding("IEntity", "GetOrigin", build.GetOriginWrapper))
            throw new InvalidDataException("The required IEntity registration mappings were not recovered from this executable.");
        if (build == Version19037 && (!HasBinding("ChimeraGame", "GetPlayerController", 0x1B0190) ||
            !HasBinding("PlayerController", "GetControlledEntity", 0x27B870) || !HasBinding("PlayerController", "GetPlayerId", 0x27D200)))
            throw new InvalidDataException("The updated controlled-player registration mappings were not recovered from this executable.");
        if (build == Version19037 && (!HasBinding("PlayerManager", "GetPlayers", 0x1AA790) ||
            !HasBinding("PlayerManager", "GetAllPlayers", 0x1A9AF0) || !HasBinding("PlayerManager", "GetDisconnectedPlayers", 0x1A9C60)))
            throw new InvalidDataException("The updated PlayerManager roster registrations could not be recovered.");
        return new EnfusionNativeCatalog(path, Path.GetFileName(path), hash, build.ImageSize, metadata.Types, metadata.Bindings,
        [
            $"PlayerId, Name and Origin use the qualified {build.Version} controlled-player resolver and engine getters through Trainer Studio's own runtime.",
            "The registration catalog records actual name-to-wrapper instructions. It does not grant arbitrary native calls or establish unqualified method signatures and object layouts.",
            $"Recovered {metadata.Bindings.Count} native registration calls across {metadata.Types.Count} named types; {metadata.UnresolvedOwnerCount} bindings retain an unresolved declaring type.",
            "Script-only classes loaded from game packages are outside this native executable registration catalog.",
            "No game SDK, Workbench plugin or mod loader is required. Live-game acceptance remains pending. Menus or loading can have no local player; unsupported object types and layout failures remain errors."
        ]);
    }, cancellation);

    /// <summary>Evidence-only inspection, including malformed/owned PE fixtures. This never qualifies an executable or makes recovered wrappers callable.</summary>
    public static EnfusionRegistrationMetadata InspectRegistrationMetadata(byte[] file, CancellationToken cancellation = default)
    {
        if (RustDiscoveryClient.Enabled) return RustDiscoveryClient.RunBytes<EnfusionRegistrationMetadata>("native.enfusion.inspect", file, cancellation);
        ArgumentNullException.ThrowIfNull(file);
        cancellation.ThrowIfCancellationRequested();
        if (file.Length > NativeBinaryRecovery.MaximumFileBytes) throw new InvalidDataException("The registration image exceeds the supported size.");
        using var image = new Image(file);
        // Offline fixtures use the original layout. Select the updated layout only for its reviewed bytes.
        var build = Convert.ToHexString(SHA256.HashData(file)) == EnfusionNativeBuild.UpdatedSha256 ? Version19037 : Version18013;
        return InspectRegistrationMetadata(image, build, cancellation);
    }

    private static EnfusionRegistrationMetadata InspectRegistrationMetadata(Image image, EnfusionRegistrationBuild build, CancellationToken cancellation)
    {
        var functions = image.Functions();
        var branches = new List<(uint Site, uint Target)>();
        var candidates = new HashSet<uint>();
        foreach (var section in image.Sections.Where(section => (section.SectionCharacteristics & SectionCharacteristics.MemExecute) != 0))
        {
            ReadOnlySpan<byte> code = image.BytesAt((uint)section.VirtualAddress, section.SizeOfRawData, executable: true);
            for (int i = 0; i <= code.Length - 5; ++i)
            {
                if ((i & 0xFFFF) == 0) cancellation.ThrowIfCancellationRequested();
                if (code[i] is not (0xE8 or 0xE9)) continue;
                uint site = checked((uint)section.VirtualAddress + (uint)i);
                long target = (long)site + 5 + BinaryPrimitives.ReadInt32LittleEndian(code.Slice(i + 1, 4));
                if (target < 0 || target >= image.Header.SizeOfImage) continue;
                if (branches.Count >= MaximumBranchCandidates) throw new InvalidDataException("The PE exceeds the bounded registration branch-candidate capacity.");
                branches.Add((site, (uint)target));
                if ((uint)target == build.RegisterBinding && Containing(functions, site) is { } function) candidates.Add(function.Begin);
            }
        }
        var toDecode = new HashSet<uint>(candidates);
        foreach (var branch in branches)
            if (candidates.Contains(branch.Target) && Containing(functions, branch.Site) is { } caller) toDecode.Add(caller.Begin);
        var decoded = new List<RegistrationFunction>(); int decodedBytes = 0;
        foreach (var function in functions.Where(function => toDecode.Contains(function.Begin)))
        {
            cancellation.ThrowIfCancellationRequested();
            int length = checked((int)(function.End - function.Begin));
            if (length > 65536 || (decodedBytes += length) > MaximumDecodedBytes) throw new InvalidDataException("Native registration decoding exceeded its bounded budget.");
            decoded.Add(Decode(image, function, candidates, build, cancellation));
        }
        var owners = new Dictionary<uint, HashSet<string>>();
        void AddOwner(uint function, string name)
        {
            if (!owners.TryGetValue(function, out var names)) owners[function] = names = new(StringComparer.Ordinal);
            names.Add(name);
        }
        foreach (var function in decoded)
        {
            if (function.Types.Select(type => type.Name).Distinct(StringComparer.Ordinal).ToArray() is [var single]) AddOwner(function.Begin, single);
            foreach (var edge in function.Edges)
                if (function.Types.Any(type => type.Name == edge.Name)) AddOwner(edge.Target, edge.Name);
        }
        var types = decoded.SelectMany(function => function.Types).DistinctBy(type => (type.Name, type.RegistrationFunctionRva))
            .OrderBy(type => type.Name, StringComparer.Ordinal).ToArray();
        var bindings = new List<EnfusionNativeBinding>();
        foreach (var function in decoded)
        {
            string? owner = owners.TryGetValue(function.Begin, out var names) && names.Count == 1 ? names.Single() : null;
            foreach (var binding in function.Bindings)
            {
                string? signature = (owner, binding.Name, binding.WrapperRva) switch
                {
                    ("IEntity", "GetName", var rva) when rva == build.GetNameWrapper => "string GetName()",
                    ("IEntity", "GetOrigin", var rva) when rva == build.GetOriginWrapper => "vector GetOrigin()",
                    ("PlayerManager", "GetPlayers", 0x1AA790) or
                    ("PlayerManager", "GetAllPlayers", 0x1A9AF0) or
                    ("PlayerManager", "GetDisconnectedPlayers", 0x1A9C60) when build == Version19037 =>
                        $"int {binding.Name}(out notnull array<int> outPlayers)",
                    _ => null
                };
                bindings.Add(binding with { DeclaringType = owner, ScriptSignature = signature });
                if (bindings.Count > MaximumBindings) throw new InvalidDataException("The native binding catalog exceeds its bounded capacity.");
            }
        }
        return new(types, bindings.OrderBy(binding => binding.DeclaringType, StringComparer.Ordinal).ThenBy(binding => binding.Name, StringComparer.Ordinal)
            .ThenBy(binding => binding.RegistrationRva).ToArray(), bindings.Count(binding => binding.DeclaringType is null));
    }

    private sealed record Function(uint Begin, uint End);
    private sealed class RegistrationFunction(uint begin)
    {
        public uint Begin { get; } = begin;
        public List<EnfusionNativeType> Types { get; } = [];
        public List<EnfusionNativeBinding> Bindings { get; } = [];
        public List<(uint Target, string Name)> Edges { get; } = [];
    }
    private static Function? Containing(IReadOnlyList<Function> functions, uint rva)
    {
        int low = 0, high = functions.Count - 1, match = -1;
        while (low <= high) { int middle = low + (high - low) / 2; if (functions[middle].Begin <= rva) { match = middle; low = middle + 1; } else high = middle - 1; }
        return match >= 0 && rva < functions[match].End ? functions[match] : null;
    }
    private static RegistrationFunction Decode(Image image, Function function, HashSet<uint> bindingFunctions, EnfusionRegistrationBuild build, CancellationToken cancellation)
    {
        byte[] bytes = image.BytesAt(function.Begin, checked((int)(function.End - function.Begin)), executable: true).ToArray();
        var reader = new ByteArrayCodeReader(bytes); var decoder = Iced.Intel.Decoder.Create(64, reader, image.Header.ImageBase + function.Begin);
        var instructions = new List<Instruction>(); var incomingBranches = new HashSet<ulong>();
        while (reader.CanReadByte)
        {
            cancellation.ThrowIfCancellationRequested(); decoder.Decode(out var instruction);
            if (instruction.Code == Code.INVALID || instruction.Length == 0) break;
            instructions.Add(instruction);
            if (instruction.FlowControl is FlowControl.ConditionalBranch or FlowControl.UnconditionalBranch &&
                instruction.Op0Kind is OpKind.NearBranch64 or OpKind.NearBranch32) incomingBranches.Add(instruction.NearBranchTarget);
        }
        var result = new RegistrationFunction(function.Begin); uint? nameRva = null, wrapperRva = null;
        var access = new InstructionInfoFactory();
        foreach (var instruction in instructions)
        {
            cancellation.ThrowIfCancellationRequested();
            if (incomingBranches.Contains(instruction.IP)) nameRva = wrapperRva = null;
            foreach (var register in access.GetInfo(in instruction).GetUsedRegisters())
            {
                if (register.Access is not (OpAccess.Write or OpAccess.CondWrite or OpAccess.ReadWrite or OpAccess.ReadCondWrite)) continue;
                if (register.Register is Register.R8 or Register.R8D or Register.R8W or Register.R8L) nameRva = null;
                if (register.Register is Register.R9 or Register.R9D or Register.R9W or Register.R9L) wrapperRva = null;
            }
            if (instruction.Mnemonic == Mnemonic.Lea && instruction.IsIPRelativeMemoryOperand && image.ToRva(instruction.IPRelativeMemoryAddress) is { } address)
            {
                if (instruction.Op0Register == Register.R8) nameRva = address;
                if (instruction.Op0Register == Register.R9) wrapperRva = address;
            }
            if (instruction.FlowControl is not (FlowControl.Call or FlowControl.UnconditionalBranch))
            {
                if (instruction.FlowControl != FlowControl.Next) nameRva = wrapperRva = null;
                continue;
            }
            uint? target = instruction.Op0Kind is OpKind.NearBranch64 or OpKind.NearBranch32 ? image.ToRva(instruction.NearBranchTarget) : null;
            string? name = nameRva is { } nameAddress ? image.Identifier(nameAddress) : null;
            if (name is not null && nameRva is { } literal)
            {
                if (build.ConstructsType(function.Begin, target, name)) result.Types.Add(new(name, literal, function.Begin));
                if (target == build.RegisterBinding && wrapperRva is { } wrapper && image.IsExecutable(wrapper))
                    result.Bindings.Add(new(null, name, literal, wrapper, checked((uint)(instruction.IP - image.Header.ImageBase)), function.Begin, null));
                if (target is { } destination && bindingFunctions.Contains(destination)) result.Edges.Add((destination, name));
            }
            nameRva = wrapperRva = null;
        }
        return result;
    }

    private sealed class Image : IDisposable
    {
        private readonly byte[] bytes;
        private readonly PEReader pe;
        public PEHeader Header { get; }
        public IReadOnlyList<SectionHeader> Sections { get; }
        public Image(byte[] bytes)
        {
            this.bytes = bytes; pe = new(new MemoryStream(bytes, writable: false));
            Header = pe.PEHeaders.PEHeader ?? throw new InvalidDataException("A native Enfusion PE image is required.");
            if (Header.Magic != PEMagic.PE32Plus || pe.PEHeaders.CoffHeader.Machine != Machine.Amd64 || pe.PEHeaders.CorHeader is not null)
                throw new InvalidDataException("Native Enfusion registration inspection requires an x64 PE image.");
            Sections = pe.PEHeaders.SectionHeaders.ToArray();
            foreach (var section in Sections)
                if (section.SizeOfRawData < 0 || section.PointerToRawData < 0 || (long)section.PointerToRawData + section.SizeOfRawData > bytes.Length || section.VirtualAddress < 0 || (long)section.VirtualAddress + section.SizeOfRawData > Header.SizeOfImage)
                    throw new InvalidDataException("The PE section exceeds its file or image bounds.");
        }
        public uint? ToRva(ulong address) => address >= Header.ImageBase && address - Header.ImageBase < (uint)Header.SizeOfImage ? (uint)(address - Header.ImageBase) : null;
        private SectionHeader? Section(uint rva, int count)
        {
            if (count < 0) return null;
            foreach (var section in Sections)
                if (rva >= (uint)section.VirtualAddress && (ulong)rva - (uint)section.VirtualAddress + (uint)count <= (uint)section.SizeOfRawData) return section;
            return null;
        }
        public bool IsExecutable(uint rva) => Section(rva, 1) is { } section && (section.SectionCharacteristics & SectionCharacteristics.MemExecute) != 0;
        public ReadOnlySpan<byte> BytesAt(uint rva, int count, bool executable = false)
        {
            if (Section(rva, count) is not { } section || (executable && (section.SectionCharacteristics & SectionCharacteristics.MemExecute) == 0))
                throw new InvalidDataException("The native registration address is outside its required file-backed PE section.");
            return bytes.AsSpan(checked(section.PointerToRawData + (int)(rva - (uint)section.VirtualAddress)), count);
        }
        public string? Identifier(uint rva)
        {
            if (Section(rva, 1) is not { } section || (section.SectionCharacteristics & SectionCharacteristics.MemExecute) != 0 || (section.SectionCharacteristics & SectionCharacteristics.MemRead) == 0) return null;
            int count = Math.Min(201, checked(section.SizeOfRawData - (int)(rva - (uint)section.VirtualAddress)));
            var data = BytesAt(rva, count); int length = data.IndexOf((byte)0);
            if (length is < 1 or > 200 || !((data[0] is >= (byte)'A' and <= (byte)'Z') || (data[0] is >= (byte)'a' and <= (byte)'z') || data[0] == '_')) return null;
            foreach (byte value in data[..length]) if (!(char.IsAsciiLetterOrDigit((char)value) || value is (byte)'_' or (byte)':' or (byte)'~')) return null;
            return Encoding.ASCII.GetString(data[..length]);
        }
        public bool HasDataString(string marker)
        {
            byte[] value = Encoding.ASCII.GetBytes(marker + "\0");
            return Sections.Any(section => (section.SectionCharacteristics & SectionCharacteristics.MemExecute) == 0 &&
                (section.SectionCharacteristics & SectionCharacteristics.MemRead) != 0 && bytes.AsSpan(section.PointerToRawData, section.SizeOfRawData).IndexOf(value) >= 0);
        }
        public IReadOnlyList<Function> Functions()
        {
            var directory = Header.ExceptionTableDirectory;
            if (directory.Size <= 0 || directory.Size % 12 != 0 || directory.Size / 12 > MaximumFunctions) throw new InvalidDataException("The PE lacks a bounded native function table.");
            var data = BytesAt((uint)directory.RelativeVirtualAddress, directory.Size); var result = new List<Function>();
            for (int offset = 0; offset < data.Length; offset += 12)
            {
                uint begin = BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]), end = BinaryPrimitives.ReadUInt32LittleEndian(data[(offset + 4)..]);
                if (end <= begin || end - begin > int.MaxValue || !IsExecutable(begin) || Section(begin, (int)(end - begin)) is null)
                    throw new InvalidDataException("A PE function table entry exceeds executable bounds.");
                result.Add(new(begin, end));
            }
            return result.OrderBy(function => function.Begin).DistinctBy(function => function.Begin).ToArray();
        }
        public void Dispose() => pe.Dispose();
    }
}
