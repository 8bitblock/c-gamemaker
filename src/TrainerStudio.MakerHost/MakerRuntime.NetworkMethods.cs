using System.IO;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.MakerHost;

public sealed partial class MakerRuntime
{
    // Maker normally browses one project at a time. Keep only its last bounded index.
    private readonly SemaphoreSlim networkCatalogGate = new(1, 1);
    private string? networkStamp;
    private NetworkMethodCatalog? networkCatalog;
    private bool networkInspectedIl2Cpp;

    private async Task<NetworkMethodPage> NetworkMethodsAsync(MakerNetworkMethodsRequest request)
    {
        if (request.Query is null || request.Query.Length > 256 || request.Offset < 0 || request.Limit is < 1 or > 100)
            throw new ArgumentException("Search with up to 256 characters and request 1–100 methods per page.");
        var catalog = await NetworkCatalogAsync(await ProjectAsync(request.ProjectId), request.Refresh, inspectIl2Cpp: !string.IsNullOrWhiteSpace(request.Query));
        return catalog.Page(request.Query, request.Offset, request.Limit);
    }

    private async Task<NetworkMethodCatalog> NetworkCatalogAsync(GameProfile profile, bool refresh = false, bool inspectIl2Cpp = false)
    {
        string exe = profile.ExecutablePath;
        if (!File.Exists(exe)) return new("Unavailable") { Scope = "The project's game executable could not be found." };
        await networkCatalogGate.WaitAsync();
        try
        {
            if (refresh) Interlocked.Increment(ref networkRefreshId);
            bool hustle = Path.GetFileName(exe).Equals("YourOnlyMoveIsHUSTLE.exe", StringComparison.OrdinalIgnoreCase);
            string gameAssembly = Path.Combine(Path.GetDirectoryName(exe)!, "GameAssembly.dll");
            string unityPlayer = Path.Combine(Path.GetDirectoryName(exe)!, "UnityPlayer.dll");
            string metadata = Path.Combine(Path.GetDirectoryName(exe)!, Path.GetFileNameWithoutExtension(exe) + "_Data", "il2cpp_data", "Metadata", "global-metadata.dat");
            bool il2Cpp = !hustle && File.Exists(gameAssembly);
            ProjectFile? helper = il2Cpp ? Il2CppIndex(profile) : null;
            if (helper != null && await OneClickHelperService.GetCurrentAsync(profile.Id, store.Root) is { } manifest &&
                ProjectFileStore.Normalize(helper.RelativePath).Equals($"helpers/{manifest.ArtifactId}/members.json", StringComparison.OrdinalIgnoreCase) &&
                await GameInputsChangedAsync(profile, manifest))
                helper = null;
            var inputs = hustle ? new[] { exe, Path.ChangeExtension(exe, ".pck") } :
                il2Cpp ? new[] { exe, gameAssembly, unityPlayer, metadata } : ManagedGameDiscovery.InputFiles(exe);
            string stamp = string.Join("\n", inputs.Select(FileStamp).Prepend(profile.Id.ToString()).Prepend(exe));
            if (helper != null) stamp += "\n" + FileStamp(helper.StoredPath) + "\n" + helper.Sha256;
            bool inspect = il2Cpp && helper == null && File.Exists(metadata) && File.Exists(unityPlayer) &&
                (inspectIl2Cpp || networkStamp == stamp && networkInspectedIl2Cpp);
            if (refresh || networkCatalog == null || networkStamp != stamp || inspect && !networkInspectedIl2Cpp)
            {
                var catalog = hustle ? await ReadHustleMethodsAsync(exe)
                    : il2Cpp && helper != null ? await ReadIl2CppMethodsAsync(helper)
                    : inspect ? await InspectIl2CppMethodsAsync(profile, gameAssembly)
                    : il2Cpp ? await ReadNativeMethodsAsync([exe, gameAssembly], "Search for a method or type name to index the installed IL2CPP metadata. ")
                    : await ReadManagedOrNativeAsync(exe);
                catalog.Sort();
                networkCatalog = catalog;
                networkStamp = stamp;
                networkInspectedIl2Cpp = inspect;
            }
            return networkCatalog;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or BadImageFormatException or UnauthorizedAccessException or JsonException)
        {
            return new("Unavailable") { Scope = error.Message };
        }
        finally { networkCatalogGate.Release(); }
    }

    private async Task<NetworkMethodCatalog> InspectIl2CppMethodsAsync(GameProfile profile, string gameAssembly)
    {
        var catalog = await ReadNativeMethodsAsync([profile.ExecutablePath, gameAssembly], "");
        try
        {
            // Discovery writes to the private metadata cache. The project gains runtime assets on insertion.
            var build = await Il2CppBindingGenerator.BuildAsync(profile, store.Root);
            foreach (var type in build.Catalog.Types)
                foreach (var method in type.MethodSignatures)
                    catalog.AddSymbol("Unity IL2CPP", type.FullName, method.Name, method.DisplaySignature(),
                        type.Module + " · " + NetworkMethodCatalog.Token(method.MetadataToken), managed: method, module: type.Module, metadataToken: method.MetadataToken);
            catalog.Scope = "Indexed installed IL2CPP method signatures and native PE symbols. " + catalog.Scope;
            catalog.Provider = "Unity IL2CPP metadata and native PE symbols";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or System.Net.Http.HttpRequestException or TimeoutException)
        {
            catalog.Scope += " IL2CPP metadata could not be indexed: " + error.Message;
        }
        return catalog;
    }

    private static string FileStamp(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}" : file.FullName + "|missing";
    }

    private static async Task<NetworkMethodCatalog> ReadHustleMethodsAsync(string exe)
    {
        static async Task<bool> Matches(string path, string expected)
        {
            if (!File.Exists(path)) return false;
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(await SHA256.HashDataAsync(stream)).Equals(expected, StringComparison.OrdinalIgnoreCase);
        }
        if (!await Matches(exe, HustleNetworkCatalog.ExecutableSha256) ||
            !await Matches(Path.ChangeExtension(exe, ".pck"), HustleNetworkCatalog.PackSha256))
            return new("Unavailable") { Scope = "The executable or game pack differs from the inspected HUSTLE build 23959498." };
        var catalog = new NetworkMethodCatalog("HUSTLE stock scripts", curated: true, parseSignature: MethodSignatureDetails.FromGodotSignature)
        {
            Scope = "Verified stock executable and PCK. Indexed RPC declarations, dispatchers and local protocol helpers in the inspected game scripts."
        };
        foreach (var row in HustleNetworkCatalog.Methods)
            catalog.Add(new("Godot / HUSTLE", row.Owner, row.Name, row.Signature,
                row.Evidence.StartsWith("Declared ", StringComparison.OrdinalIgnoreCase) ? "declared" : "verified",
                row.Evidence, row.Source) { HasOutboundVariant = row.Owner == "Network" && row.RpcMode is "remote" or "remotesync" &&
                    row.MinArgs.HasValue && row.MaxArgs.HasValue });
        return catalog;
    }

    private static async Task<NetworkMethodCatalog> ReadManagedOrNativeAsync(string exe)
    {
        var metadata = await ManagedGameDiscovery.DiscoverAsync(exe, options: new() { PlanFieldPaths = false, IncludeMethodAttributes = true, IncludeParameterDetails = true });
        if (metadata.Assemblies.Count == 0) return await ReadNativeMethodsAsync([exe], "");
        bool native;
        using (var stream = File.OpenRead(exe))
        using (var pe = new PEReader(stream)) native = !pe.HasMetadata;
        var catalog = new NetworkMethodCatalog(native ? "Managed metadata and native PE symbols" : "Managed game metadata")
        {
            Scope = $"Read signatures from {metadata.Assemblies.Count} managed game assemblies. Recognized RPC attributes are declared evidence; other networking names are indicators." +
                (metadata.Truncated ? " Managed discovery reached its scan limits." : "")
        };
        foreach (var type in metadata.Types)
            foreach (var method in type.MethodSignatures)
                catalog.AddSymbol("CLR / Unity Mono", type.FullName, method.Name, method.DisplaySignature(),
                    type.Module + " · " + NetworkMethodCatalog.Token(method.MetadataToken), method, type.Module, method.MetadataToken);
        if (native) await AddNativeMethodsAsync(catalog, exe);
        return catalog;
    }

    private static ProjectFile? Il2CppIndex(GameProfile profile)
    {
        // A library can retain older generations. Prefer an index for the helper the project actually ships.
        var selected = profile.Files.Where(f => f.IncludeInNextBuild && !f.BuilderOnly &&
            f.RelativePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).Select(f => f.Sha256).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var indexes = profile.Files.Where(f =>
        {
            var parts = ProjectFileStore.Normalize(f.RelativePath).Split('/');
            return parts.Length == 3 && parts[0] == "helpers" && parts[1].Length == 64 &&
                parts[1].All(Uri.IsHexDigit) && parts[2].Equals("members.json", StringComparison.OrdinalIgnoreCase);
        }).ToArray();
        return indexes.LastOrDefault(f => selected.Contains(ProjectFileStore.Normalize(f.RelativePath).Split('/')[1])) ??
            (indexes.Length == 1 ? indexes[0] : null);
    }

    private static async Task<NetworkMethodCatalog> ReadIl2CppMethodsAsync(ProjectFile file)
    {
        ProjectFileStore.Validate([file]);
        if (!Path.IsPathFullyQualified(file.StoredPath)) throw new InvalidDataException("The IL2CPP member index needs a registered local file.");
        using var stream = File.OpenRead(file.StoredPath);
        if (stream.Length != file.Size || stream.Length > ProjectFileStore.FileSizeLimit(file.RelativePath) ||
            !Convert.ToHexString(await SHA256.HashDataAsync(stream)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The IL2CPP member index changed. Regenerate the helper before browsing its symbols.");
        stream.Position = 0;
        var catalog = new NetworkMethodCatalog("IL2CPP helper index", parseSignature: MethodSignatureDetails.FromCSharpSignature)
        {
            Scope = $"Read named methods from the verified saved index {file.RelativePath}. This index contains signatures from the helper's generation, without RPC attribute evidence."
        };
        int count = 0;
        await foreach (var row in JsonSerializer.DeserializeAsyncEnumerable<HelperMemberIndexEntry>(stream, JsonDefaults.Options))
        {
            if (++count > RuntimeHelperGenerator.MaximumIndexEntries || row?.Kind == null || row.Type == null || row.Member == null || row.Signature == null)
                throw new InvalidDataException("The IL2CPP member index is malformed or exceeds the member limit.");
            if (row.Kind.Equals("Method", StringComparison.OrdinalIgnoreCase))
                catalog.AddSymbol("Unity IL2CPP", row.Type, row.Member, row.Signature, row.Module + " · " + NetworkMethodCatalog.Token(row.MetadataToken),
                    module: row.Module, metadataToken: row.MetadataToken);
        }
        return catalog;
    }

    private static async Task<NetworkMethodCatalog> ReadNativeMethodsAsync(string[] paths, string prefix)
    {
        var catalog = new NetworkMethodCatalog("Native PE symbols") { Scope = prefix + "PE tables do not establish call signatures, RPC declarations or usage." };
        foreach (string path in paths) await AddNativeMethodsAsync(catalog, path);
        return catalog;
    }

    private static async Task AddNativeMethodsAsync(NetworkMethodCatalog catalog, string path)
    {
        string module = Path.GetFileName(path);
        NativeSymbolTables symbols;
        try { symbols = await NativeBinaryRecovery.ReadSymbolTablesAsync(path); }
        catch (Exception error) when (error is IOException or InvalidDataException or BadImageFormatException or UnauthorizedAccessException)
        {
            catalog.Scope += $" {module}: {error.Message}";
            return;
        }
        catalog.Scope += $" {module}: {symbols.Imports.Count} imports, {symbols.Exports.Count} exports." +
            (symbols.Warnings.Count > 0 ? " " + string.Join(" ", symbols.Warnings.Take(2)) : "");
        foreach (var symbol in symbols.Imports.Where(s => !s.Name.StartsWith('#')))
            catalog.AddSymbol("PE import", symbol.Module, symbol.Name, "Signature unavailable", $"{module} · IAT RVA 0x{symbol.IatRva:X}");
        foreach (var symbol in symbols.Exports.Where(s => !s.Name.StartsWith('#')))
            catalog.AddSymbol("PE export", module, symbol.Name, "Signature unavailable", $"{module} · export RVA 0x{symbol.Rva:X}");
    }
}
