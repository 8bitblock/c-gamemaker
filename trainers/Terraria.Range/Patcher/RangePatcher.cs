using System.Security.Cryptography;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace TrainerStudio.TerrariaRange.Patching;

public sealed record RangePatchInspection(
    string Path, string Sha256, string AssemblyVersion, Guid Mvid,
    bool IsSupportedOriginal, bool HasRangeHook, bool IsX86, bool HasStrongName,
    uint? ExtraTilesMetadataToken);

public sealed record RangePatchResult(
    string SourcePath, string OutputPath, string SourceSha256, string PatchedSha256,
    Guid OriginalMvid, Guid PatchedMvid, uint ExtraTilesMetadataToken,
    string AssemblyVersion, int PatchVersion);

/// <summary>Builds an isolated, version-checked Terraria range hook without changing the source game.</summary>
public static class RangePatcher
{
    public const string SupportedSourceSha256 = "960a03bff6050cf7be16dfc1a7b19e10fc2c4f8f835a6a3b135a50dd9e6ba2f3";
    public const string HookTypeName = "TrainerStudio.TerrariaRange";
    public const string HookFieldName = "ExtraTiles";
    public const int Version = 1;
    public const int MaximumExtraTiles = 100;

    private const string PlayerTypeName = "Terraria.Player";
    private const string SettingsTypeName = "Terraria.DataStructures.TileReachCheckSettings";

    public static RangePatchInspection Inspect(string exePath)
    {
        string path = System.IO.Path.GetFullPath(exePath);
        byte[] bytes = File.ReadAllBytes(path);
        using var resolver = new GameAssemblyResolver(System.IO.Path.GetDirectoryName(path)!);
        using var assembly = Read(bytes, resolver);
        resolver.SetGame(assembly.MainModule);
        var module = assembly.MainModule;
        var hook = module.GetType(HookTypeName);
        var field = hook?.Fields.SingleOrDefault(f => f.Name == HookFieldName);
        bool validHook = false;
        if (hook is not null)
        {
            try { VerifyHook(module); validHook = true; }
            catch (InvalidDataException) { }
        }
        string hash = Hash(bytes);
        return new(path, hash, assembly.Name.Version.ToString(), module.Mvid,
            hash == SupportedSourceSha256, validHook,
            module.Architecture == TargetArchitecture.I386 && module.Attributes.HasFlag(ModuleAttributes.Required32Bit),
            assembly.Name.HasPublicKey || module.Attributes.HasFlag(ModuleAttributes.StrongNameSigned),
            field?.MetadataToken.ToUInt32());
    }

    public static RangePatchResult Patch(string sourceExePath, string outputExePath)
    {
        string source = System.IO.Path.GetFullPath(sourceExePath);
        string output = System.IO.Path.GetFullPath(outputExePath);
        if (string.Equals(source, output, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The output must be a separate file; in-place game patching is not allowed.");
        if (!System.IO.Path.GetExtension(output).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The output must be a new .exe file.");
        RequireAbsent(output);

        // Hash the exact byte snapshot we parse, preventing a source-file replacement between validation and patching.
        byte[] sourceBytes = File.ReadAllBytes(source);
        string sourceHash = Hash(sourceBytes);
        if (sourceHash != SupportedSourceSha256)
            throw new InvalidDataException($"Unsupported Terraria build ({sourceHash}). Only the verified 1.4.5.8 executable can be patched.");
        using var resolver = new GameAssemblyResolver(System.IO.Path.GetDirectoryName(source)!);
        using var assembly = Read(sourceBytes, resolver);
        resolver.SetGame(assembly.MainModule);
        var module = assembly.MainModule;
        if (assembly.Name.Name != "Terraria" || assembly.Name.Version.ToString() != "1.4.5.8" ||
            module.Architecture != TargetArchitecture.I386 || !module.Attributes.HasFlag(ModuleAttributes.Required32Bit) ||
            assembly.Name.HasPublicKey || module.Attributes.HasFlag(ModuleAttributes.StrongNameSigned) || module.EntryPoint is null)
            throw new InvalidDataException("The supported Terraria assembly identity or entry point does not match.");
        if (module.GetType(HookTypeName) is not null)
            throw new InvalidDataException("This assembly already contains the range hook.");

        Guid originalMvid = module.Mvid;
        string entryPoint = module.EntryPoint.FullName;
        string assemblyName = assembly.Name.FullName;
        var originalAttributes = module.Attributes;
        string[] resources = ResourceFingerprints(module);
        AddHook(module);
        module.Mvid = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{sourceHash}:{HookTypeName}:{Version}"))[..16]);

        string directory = System.IO.Path.GetDirectoryName(output)!;
        Directory.CreateDirectory(directory);
        string temporary = System.IO.Path.Combine(directory, ".terraria-range-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                assembly.Write(stream);
                stream.Flush(flushToDisk: true);
            }
            byte[] patchedBytes = File.ReadAllBytes(temporary);
            using var verified = Read(patchedBytes, resolver);
            var checkedModule = verified.MainModule;
            if (verified.Name.FullName != assemblyName || checkedModule.EntryPoint?.FullName != entryPoint ||
                checkedModule.Architecture != TargetArchitecture.I386 || checkedModule.Attributes != originalAttributes ||
                checkedModule.Mvid != module.Mvid || verified.Name.HasPublicKey ||
                !ResourceFingerprints(checkedModule).SequenceEqual(resources, StringComparer.Ordinal))
                throw new InvalidDataException("The rewritten executable did not preserve the game's identity, architecture, entry point, or resources.");
            FieldDefinition field = VerifyHook(checkedModule);
            var result = new RangePatchResult(source, output, sourceHash, Hash(patchedBytes), originalMvid,
                checkedModule.Mvid, field.MetadataToken.ToUInt32(), verified.Name.Version.ToString(), Version);
            // Atomic move fails if another process created the requested output during the build.
            File.Move(temporary, output, overwrite: false);
            return result;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static void AddHook(ModuleDefinition module)
    {
        TypeDefinition player = RequiredType(module, PlayerTypeName);
        TypeDefinition main = RequiredType(module, "Terraria.Main");
        TypeDefinition entity = RequiredType(module, "Terraria.Entity");
        TypeDefinition settings = RequiredType(module, SettingsTypeName);
        MethodDefinition region = RegionMethod(module);

        // Verified 1.4.5.8: 0x06003a1a, IL_000a..0013 add the supplied TB to range locals 0/1.
        // IL_0014 begins output-coordinate calculation with an empty evaluation stack.
        Instruction insertionPoint = region.Body.Instructions.SingleOrDefault(i => i.Offset == 0x14)
            ?? throw new InvalidDataException("The expected range calculation boundary is missing.");
        if (region.MetadataToken.ToUInt32() != 0x06003a1a || region.Body.Variables.Count != 2 ||
            region.Body.Variables.Any(v => v.VariableType.MetadataType != MetadataType.Int32) ||
            insertionPoint.OpCode != OpCodes.Ldarg_2 || insertionPoint.Previous.OpCode != OpCodes.Stloc_1 ||
            region.Body.ExceptionHandlers.Count != 0)
            throw new InvalidDataException("The supported range calculation has an unexpected CIL layout.");

        var type = new TypeDefinition("TrainerStudio", "TerrariaRange",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            module.TypeSystem.Object);
        var extra = new FieldDefinition(HookFieldName, FieldAttributes.Public | FieldAttributes.Static, module.TypeSystem.Int32);
        type.Fields.Add(extra);
        module.Types.Add(type);
        MethodDefinition getBonus = CreateBonusMethod(module, type, extra, player, main, entity, settings);

        var bonus = new VariableDefinition(module.TypeSystem.Int32);
        region.Body.Variables.Add(bonus);
        region.Body.InitLocals = true;
        Instruction[] added =
        [
            Instruction.Create(OpCodes.Ldarg_1),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Call, getBonus),
            Instruction.Create(OpCodes.Stloc, bonus),
            Instruction.Create(OpCodes.Ldloc_0),
            Instruction.Create(OpCodes.Ldloc, bonus),
            Instruction.Create(OpCodes.Add),
            Instruction.Create(OpCodes.Stloc_0),
            Instruction.Create(OpCodes.Ldloc_1),
            Instruction.Create(OpCodes.Ldloc, bonus),
            Instruction.Create(OpCodes.Add),
            Instruction.Create(OpCodes.Stloc_1)
        ];
        var il = region.Body.GetILProcessor();
        foreach (Instruction instruction in added) il.InsertBefore(insertionPoint, instruction);
        region.Body.MaxStackSize = Math.Max(region.Body.MaxStackSize, 2);
    }

    private static MethodDefinition CreateBonusMethod(ModuleDefinition module, TypeDefinition type, FieldDefinition extra,
        TypeDefinition player, TypeDefinition main, TypeDefinition entity, TypeDefinition settings)
    {
        var method = new MethodDefinition("GetExtraTiles", MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
            module.TypeSystem.Int32);
        method.Parameters.Add(new ParameterDefinition("player", ParameterAttributes.None, player));
        method.Parameters.Add(new ParameterDefinition("settings", ParameterAttributes.None, new ByReferenceType(settings)));
        method.Body.InitLocals = true;
        method.Body.Variables.Add(new VariableDefinition(module.TypeSystem.Int32));
        type.Methods.Add(method);

        // Reuse the game's existing closed Nullable<int>.HasValue reference; importing reflection types
        // from this .NET 10 patcher would otherwise introduce incompatible runtime references into net48.
        var hasValue = settings.Methods.Single(m => m.Name == "GetRanges").Body.Instructions
            .Select(i => i.Operand).OfType<MethodReference>()
            .First(m => m.Name == "get_HasValue" && m.DeclaringType.FullName == "System.Nullable`1<System.Int32>");
        Instruction zero = Instruction.Create(OpCodes.Ldc_I4_0);
        Instruction returnValue = Instruction.Create(OpCodes.Ldloc_0);
        var il = method.Body.GetILProcessor();
        Instruction[] body =
        [
            Instruction.Create(OpCodes.Ldsfld, Field(main, "gameMenu")),
            Instruction.Create(OpCodes.Brtrue, zero),
            Instruction.Create(OpCodes.Ldsfld, Field(main, "netMode")),
            Instruction.Create(OpCodes.Brtrue, zero),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Brfalse, zero),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, Field(entity, "whoAmI")),
            Instruction.Create(OpCodes.Ldsfld, Field(main, "myPlayer")),
            Instruction.Create(OpCodes.Bne_Un, zero),
            Instruction.Create(OpCodes.Ldarg_1),
            Instruction.Create(OpCodes.Ldflda, Field(settings, "OverrideXReach")),
            Instruction.Create(OpCodes.Call, hasValue),
            Instruction.Create(OpCodes.Brtrue, zero),
            Instruction.Create(OpCodes.Ldarg_1),
            Instruction.Create(OpCodes.Ldflda, Field(settings, "OverrideYReach")),
            Instruction.Create(OpCodes.Call, hasValue),
            Instruction.Create(OpCodes.Brtrue, zero),
            Instruction.Create(OpCodes.Ldsfld, extra),
            Instruction.Create(OpCodes.Stloc_0),
            Instruction.Create(OpCodes.Ldloc_0),
            Instruction.Create(OpCodes.Ldc_I4_0),
            Instruction.Create(OpCodes.Ble, zero),
            Instruction.Create(OpCodes.Ldloc_0),
            Instruction.Create(OpCodes.Ldc_I4, MaximumExtraTiles),
            Instruction.Create(OpCodes.Ble, returnValue),
            Instruction.Create(OpCodes.Ldc_I4, MaximumExtraTiles),
            Instruction.Create(OpCodes.Ret),
            returnValue,
            Instruction.Create(OpCodes.Ret),
            zero,
            Instruction.Create(OpCodes.Ret)
        ];
        foreach (Instruction instruction in body) il.Append(instruction);
        method.Body.MaxStackSize = 2;
        return method;
    }

    private static FieldDefinition VerifyHook(ModuleDefinition module)
    {
        var hook = RequiredType(module, HookTypeName);
        var field = Field(hook, HookFieldName);
        if (!field.IsPublic || !field.IsStatic || field.IsInitOnly || field.FieldType.MetadataType != MetadataType.Int32)
            throw new InvalidDataException("The injected range setting is not a public writable static Int32.");
        var bonus = hook.Methods.SingleOrDefault(m => m.Name == "GetExtraTiles")
            ?? throw new InvalidDataException("The injected range calculation is missing.");
        if (!bonus.IsStatic || !bonus.IsAssembly || !bonus.HasBody || bonus.Parameters.Count != 2 ||
            bonus.Parameters[0].ParameterType.FullName != PlayerTypeName ||
            bonus.Parameters[1].ParameterType.FullName != SettingsTypeName + "&" ||
            bonus.Body.Instructions.Count(i => i.OpCode == OpCodes.Ldsfld &&
                i.Operand is FieldReference f && f.FullName == field.FullName) != 1)
            throw new InvalidDataException("The injected range calculation signature or setting read is invalid.");
        string[] requiredFields = ["gameMenu", "netMode", "myPlayer", "whoAmI", "OverrideXReach", "OverrideYReach"];
        foreach (string name in requiredFields)
            if (!bonus.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == name))
                throw new InvalidDataException($"The range hook is missing its {name} guard.");
        if (bonus.Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld || i.OpCode == OpCodes.Stsfld) ||
            !bonus.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldc_I4 && (int)i.Operand == MaximumExtraTiles))
            throw new InvalidDataException("The range hook is not a bounded read-only calculation.");

        MethodDefinition region = RegionMethod(module);
        var calls = region.Body.Instructions.Where(i => i.OpCode == OpCodes.Call &&
            i.Operand is MethodReference m && m.FullName == bonus.FullName).ToArray();
        if (calls.Length != 1 || region.Body.Variables.Count != 3)
            throw new InvalidDataException("The range calculation must contain exactly one hook call and one added local.");
        int at = region.Body.Instructions.IndexOf(calls[0]);
        Code[] expected = [Code.Ldarg_1, Code.Ldarg_0, Code.Call, Code.Stloc, Code.Ldloc_0, Code.Ldloc,
            Code.Add, Code.Stloc_0, Code.Ldloc_1, Code.Ldloc, Code.Add, Code.Stloc_1];
        if (at < 2 || !region.Body.Instructions.Skip(at - 2).Take(expected.Length).Select(i => i.OpCode.Code).SequenceEqual(expected) ||
            region.Body.Instructions[at - 3].OpCode != OpCodes.Stloc_1 ||
            region.Body.Instructions[at + 10].OpCode != OpCodes.Ldarg_2)
            throw new InvalidDataException("The range hook is not at the verified post-bonus coordinate boundary.");
        return field;
    }

    private static MethodDefinition RegionMethod(ModuleDefinition module) =>
        RequiredType(module, SettingsTypeName).Methods.SingleOrDefault(m => m.Name == "GetTileRegion" &&
            m.ReturnType.MetadataType == MetadataType.Void && m.Parameters.Count == 6 &&
            m.Parameters[0].ParameterType.FullName == PlayerTypeName &&
            m.Parameters.Skip(1).Take(4).All(p => p.ParameterType.FullName == "System.Int32&") &&
            m.Parameters[5].ParameterType.MetadataType == MetadataType.Int32)
        ?? throw new InvalidDataException("The supported tile-range method is missing.");

    private static TypeDefinition RequiredType(ModuleDefinition module, string name) => module.GetType(name)
        ?? throw new InvalidDataException($"Required game type {name} was not found.");

    private static FieldDefinition Field(TypeDefinition type, string name) => type.Fields.SingleOrDefault(f => f.Name == name)
        ?? throw new InvalidDataException($"Required field {type.FullName}.{name} was not found.");

    private static AssemblyDefinition Read(byte[] bytes, IAssemblyResolver resolver) => AssemblyDefinition.ReadAssembly(new MemoryStream(bytes, writable: false),
        new ReaderParameters { ReadingMode = ReadingMode.Deferred, InMemory = true, ReadSymbols = false, AssemblyResolver = resolver });

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string[] ResourceFingerprints(ModuleDefinition module) => module.Resources.Select(resource => resource switch
    {
        EmbeddedResource embedded => $"{resource.Name}|{resource.Attributes}|{Hash(embedded.GetResourceData())}",
        _ => throw new InvalidDataException("The supported game unexpectedly contains an external resource.")
    }).Order(StringComparer.Ordinal).ToArray();

    private static void RequireAbsent(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
            throw new IOException("The requested output already exists; choose a new output path.");
    }

    /// <summary>Resolves only existing metadata dependencies; it never executes or installs game assemblies.</summary>
    private sealed class GameAssemblyResolver : DefaultAssemblyResolver
    {
        private ModuleDefinition? game;
        public GameAssemblyResolver(string sourceDirectory)
        {
            AddSearchDirectory(sourceDirectory);
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            foreach (string framework in new[] { "Framework", "Framework64" })
            {
                string path = System.IO.Path.Combine(windows, "Microsoft.NET", framework, "v4.0.30319");
                if (Directory.Exists(path)) AddSearchDirectory(path);
            }
        }

        public void SetGame(ModuleDefinition module)
        {
            game = module;
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            foreach (var reference in module.AssemblyReferences)
            foreach (string root in new[] { System.IO.Path.Combine(windows, "Microsoft.NET", "assembly"), System.IO.Path.Combine(windows, "assembly") })
            foreach (string architecture in new[] { "GAC_32", "GAC_MSIL", "GAC_64" })
            {
                string directory = System.IO.Path.Combine(root, architecture, reference.Name);
                if (!Directory.Exists(directory)) continue;
                string token = Convert.ToHexString(reference.PublicKeyToken).ToLowerInvariant();
                foreach (string version in Directory.EnumerateDirectories(directory))
                    if (System.IO.Path.GetFileName(version).EndsWith($"{reference.Version}__{token}", StringComparison.OrdinalIgnoreCase))
                        AddSearchDirectory(version);
            }
        }

        public override AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            var resource = game?.Resources.OfType<EmbeddedResource>()
                .SingleOrDefault(r => r.Name.EndsWith("." + name.Name + ".dll", StringComparison.OrdinalIgnoreCase));
            if (resource is null) return base.Resolve(name, parameters);
            if (embedded.TryGetValue(name.FullName, out AssemblyDefinition? cached)) return cached;
            var resolved = Read(resource.GetResourceData(), this);
            if (resolved.Name.FullName != name.FullName)
            {
                resolved.Dispose();
                throw new InvalidDataException($"Embedded dependency identity mismatch for {name.FullName}.");
            }
            embedded.Add(name.FullName, resolved);
            return resolved;
        }

        private readonly Dictionary<string, AssemblyDefinition> embedded = new(StringComparer.Ordinal);

        protected override void Dispose(bool disposing)
        {
            foreach (AssemblyDefinition assembly in embedded.Values) assembly.Dispose();
            embedded.Clear();
            base.Dispose(disposing);
        }
    }
}
