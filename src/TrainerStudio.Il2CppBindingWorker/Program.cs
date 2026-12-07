using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AsmResolver.DotNet;
using AssetRipper.Primitives;
using Cpp2IL.Core;
using Cpp2IL.Core.Api;
using Cpp2IL.Core.InstructionSets;
using Cpp2IL.Core.OutputFormats;
using Cpp2IL.Core.ProcessingLayers;
using Il2CppInterop.Generator;
using Il2CppInterop.Generator.Runners;
using LibCpp2IL;
using TrainerStudio.Core;

// One offline generation per disposable process. Only shipped parser libraries
// execute here; game binaries and generated assemblies are read as data.
using var output = Console.OpenStandardOutput();
Console.SetOut(Console.Error);
Il2CppBindingResponse response;
try
{
    string text = await ReadRequestAsync();
    var request = JsonSerializer.Deserialize<Il2CppBindingRequest>(text, JsonDefaults.Options) ?? throw new ArgumentException("The binding request is empty.");
    response = Generate(request);
}
catch (Exception error)
{
    string message = error.GetBaseException().Message;
    Console.Error.WriteLine(error);
    response = new(false, message[..Math.Min(message.Length, 4096)]);
}
await output.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(response, JsonDefaults.Options));
await output.WriteAsync("\n"u8.ToArray());
return response.Success ? 0 : 1;

static async Task<string> ReadRequestAsync()
{
    using var input = Console.OpenStandardInput();
    using var bytes = new MemoryStream();
    byte[] buffer = new byte[1024];
    while (true)
    {
        int count = await input.ReadAsync(buffer);
        if (count == 0) break;
        int newline = Array.IndexOf(buffer, (byte)'\n', 0, count);
        int length = newline < 0 ? count : newline;
        if (bytes.Length + length > 65536) throw new ArgumentException("The IL2CPP binding request exceeds 64 KiB.");
        bytes.Write(buffer, 0, length);
        if (newline >= 0) break;
    }
    return new UTF8Encoding(false, true).GetString(bytes.ToArray());
}

static Il2CppBindingResponse Generate(Il2CppBindingRequest request)
{
    string executable = Path.GetFullPath(request.ExecutablePath), gameRoot = Path.GetDirectoryName(executable)!;
    string binary = Path.GetFullPath(request.BinaryPath), metadata = Path.GetFullPath(request.MetadataPath);
    string directory = Path.GetFullPath(request.OutputDirectory), unity = Path.GetFullPath(request.UnityLibrariesDirectory);
    if (!Path.IsPathFullyQualified(request.OutputDirectory) || !Directory.Exists(directory) || Directory.EnumerateFileSystemEntries(directory).Any())
        throw new ArgumentException("Generate IL2CPP bindings into a new, empty output directory.");
    if (!File.Exists(Path.Combine(unity, "UnityEngine.CoreModule.dll"))) throw new FileNotFoundException("Matching Unity base libraries are required.");
    if (string.IsNullOrWhiteSpace(request.UnityVersion) || request.UnityVersion.Length > 64 || !UnityVersion.TryParse(request.UnityVersion, out var version, out _))
        throw new ArgumentException("Supply a complete Unity version such as 6000.3.23f1.");
    if (request.Modules is null || request.Modules.Count is < 3 or > 128)
        throw new ArgumentException("The IL2CPP request needs hashed input modules.");
    var paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    var modules = new Dictionary<string, string>(paths);
    foreach (var module in request.Modules)
    {
        if (module is null || !HelperRuntimeValidation.RelativePath(module.RelativePath) || !HelperRuntimeValidation.IsHash(module.Sha256))
            throw new ArgumentException("The IL2CPP request needs hashed input modules.");
        if (!modules.TryAdd(ProjectFileStore.AssetPath(gameRoot, module.RelativePath), module.Sha256))
            throw new ArgumentException("The hashed input modules must have distinct paths.");
    }
    if (!modules.ContainsKey(executable) || !modules.TryGetValue(binary, out var binaryHash) || !modules.TryGetValue(metadata, out var metadataHash))
        throw new ArgumentException("The executable, binary and metadata must belong to the selected game's hashed inputs.");
    foreach (var (file, expected) in modules)
        if (!paths.Equals(file, binary) && !paths.Equals(file, metadata) && !MatchesFileHash(file, expected))
            throw new IOException("The game input files changed before binding generation.");
    byte[] metadataBytes = ReadVerifiedSnapshot(metadata, metadataHash), binaryBytes = ReadVerifiedSnapshot(binary, binaryHash);
    string inputDirectory = Path.Combine(directory, "inputs"); Directory.CreateDirectory(inputDirectory);
    string binarySnapshot = Path.Combine(inputDirectory, "GameAssembly.dll");
    File.WriteAllBytes(binarySnapshot, binaryBytes);
    InstructionSetRegistry.RegisterInstructionSet<X86InstructionSet>(DefaultInstructionSets.X86_32);
    InstructionSetRegistry.RegisterInstructionSet<X86InstructionSet>(DefaultInstructionSets.X86_64);
    LibCpp2IlBinaryRegistry.RegisterBuiltInBinarySupport();
    Cpp2IlApi.InitializeLibCpp2Il(binaryBytes, metadataBytes, version, false);
    var layers = new List<Cpp2IlProcessingLayer> { new AttributeInjectorProcessingLayer() };
    foreach (var layer in layers) layer.PreProcess(Cpp2IlApi.CurrentAppContext, layers);
    foreach (var layer in layers) layer.Process(Cpp2IlApi.CurrentAppContext);
    var assemblies = new AsmResolverDllOutputFormatDefault().BuildAssemblies(Cpp2IlApi.CurrentAppContext);
    string sourceDirectory = Path.Combine(directory, "source"), interopDirectory = Path.Combine(directory, "interop");
    Directory.CreateDirectory(sourceDirectory); Directory.CreateDirectory(interopDirectory);
    if (assemblies.Count > 512) throw new InvalidDataException("The IL2CPP input contains more than 512 assemblies.");
    foreach (var assembly in assemblies)
    {
        string name = assembly.Name + ".dll";
        if (!ProjectFileStore.SafeRelativePath(name)) throw new InvalidDataException("An IL2CPP assembly has an invalid output name.");
        assembly.Write(Path.Combine(sourceDirectory, name));
    }
    // Interop generation needs the reconstructed assemblies, not the much larger
    // Cpp2IL analysis graph or the input byte arrays.
    LibCpp2IlMain.Reset();
    Cpp2IlApi.CurrentAppContext = null!;
    binaryBytes = []; metadataBytes = [];
    GC.Collect();
    GC.WaitForPendingFinalizers();
    using (var generator = Il2CppInteropGenerator.Create(new GeneratorOptions
    {
        Source = assemblies, OutputDir = interopDirectory, UnityBaseLibsDir = unity,
        GameAssemblyPath = binarySnapshot, Parallel = false
    }).AddInteropAssemblyGenerator()) generator.Run();
    if (!Directory.EnumerateFiles(interopDirectory, "*.dll").Any()) throw new InvalidOperationException("The pinned IL2CPP toolchain produced no interop assemblies.");
    foreach (var (file, expected) in modules)
        if (!MatchesFileHash(file, expected)) throw new IOException("Game files changed during binding generation.");
    // The snapshot was needed only by offline xref generation, not the runtime package.
    File.Delete(binarySnapshot); Directory.Delete(inputDirectory);
    return new(true, InteropDirectory: interopDirectory, SourceDirectory: sourceDirectory,
        Notes: ["Generated using the pinned BepInEx 6 build 791 toolchain. Runtime setup and a successful bridge handshake are required before testing."]);
}

static byte[] ReadVerifiedSnapshot(string path, string expected)
{
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
    if (stream.Length is <= 0 or > 256L * 1024 * 1024) throw new InvalidDataException("Each IL2CPP input must contain 1 byte to 256 MiB.");
    byte[] bytes = new byte[checked((int)stream.Length)];
    stream.ReadExactly(bytes);
    if (stream.ReadByte() != -1 || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected, StringComparison.OrdinalIgnoreCase))
        throw new IOException("The game changed while its input snapshot was being read.");
    return bytes;
}
static bool MatchesFileHash(string path, string expected)
{
    using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
    if (input.Length > 256L * 1024 * 1024) throw new InvalidDataException("An IL2CPP input exceeds 256 MiB.");
    return Convert.ToHexString(SHA256.HashData(input)).Equals(expected, StringComparison.OrdinalIgnoreCase);
}
