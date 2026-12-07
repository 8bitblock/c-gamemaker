using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.Memory;

namespace TrainerStudio.TrainerWorker;

internal sealed record PreparedNativeGameRuntime(string Directory, string RuntimePath, string ConfigPath, string LogPath, string Token);

internal static class NativeGameRuntimeAttach
{
    private sealed class Attachment
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal PreparedNativeGameRuntime? Prepared;
        internal bool Attempted;
        internal bool Ready;
    }
    private static readonly ConcurrentDictionary<(int Pid, long Started), Attachment> Attachments = new();
    private static string CacheRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrainerStudio", "helper-runtime", "native-game-attached");

    internal static Task<PreparedNativeGameRuntime> EnsureAsync(MemorySession session, long started,
        GlacierRequest request, Action authorized, CancellationToken cancellation)
    {
        GlacierNativeBuild.Validate(request.ExpectedModule, request.ExpectedSha256);
        var describe = new GlacierRequest(GlacierOperation.Describe, request.ExpectedModule, request.ExpectedSha256);
        return EnsureCoreAsync(session, started, request.ExpectedModule, request.ExpectedSha256, async (prepared, check, token) =>
        {
            var ready = await NativeGameRuntimeClient.ExecuteAsync(session.ProcessId, started, prepared.Token, describe, check, token);
            if (!ready.Ready) throw new InvalidOperationException(ready.Message);
        }, authorized, cancellation);
    }

    internal static Task<PreparedNativeGameRuntime> EnsureAsync(MemorySession session, long started,
        ApexRequest request, Action authorized, CancellationToken cancellation)
    {
        ApexValidation.Validate(request);
        var describe = new ApexRequest(ApexOperation.Describe, request.ExpectedModule, request.ExpectedSha256);
        return EnsureCoreAsync(session, started, request.ExpectedModule, request.ExpectedSha256, async (prepared, check, token) =>
        {
            var ready = await NativeGameRuntimeClient.ExecuteAsync(session.ProcessId, started, prepared.Token, describe, check, token);
            if (!ready.Ready) throw new InvalidOperationException(ready.Message);
        }, authorized, cancellation);
    }

    internal static Task<PreparedNativeGameRuntime> EnsureAsync(MemorySession session, long started,
        EnfusionRequest request, Action authorized, CancellationToken cancellation)
    {
        EnfusionValidation.Validate(request);
        EnfusionNativeBuild.Validate(request.ExpectedModule, request.ExpectedSha256);
        var describe = new EnfusionRequest(EnfusionOperation.Describe, request.ExpectedModule, request.ExpectedSha256);
        return EnsureCoreAsync(session, started, request.ExpectedModule, request.ExpectedSha256, async (prepared, check, token) =>
        {
            var ready = await NativeGameRuntimeClient.ExecuteAsync(session.ProcessId, started, prepared.Token, describe, check, token);
            if (!ready.Ready || !ready.Confirmed) throw new InvalidOperationException(ready.Message);
        }, authorized, cancellation);
    }

    private static async Task<PreparedNativeGameRuntime> EnsureCoreAsync(MemorySession session, long started,
        string module, string sha256, Func<PreparedNativeGameRuntime, Action, CancellationToken, Task> probe,
        Action authorized, CancellationToken cancellation)
    {
        NativeGameRuntimeBuild.Validate(module, sha256);
        void Check()
        {
            cancellation.ThrowIfCancellationRequested();
            authorized();
            if (!session.IsAlive || session.PointerSize != 8) throw new InvalidOperationException("The attached native game session ended or is not x64.");
        }
        Check();
        if (!Path.GetFileName(session.ExecutablePath).Equals(module, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The native runtime request belongs to a different executable than the attached process.");
        // Keep the cache bounded without sharing authorization between script runs.
        foreach (var entry in Attachments)
        {
            if (entry.Key == (session.ProcessId, started)) continue;
            try
            {
                using var other = Process.GetProcessById(entry.Key.Pid);
                if (!other.HasExited && other.StartTime.ToUniversalTime().Ticks == entry.Key.Started) continue;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            Attachments.TryRemove(entry.Key, out _);
        }
        var attachment = Attachments.GetOrAdd((session.ProcessId, started), _ => new());
        await attachment.Gate.WaitAsync(cancellation);
        try
        {
            Check();
            if (attachment.Ready) return attachment.Prepared!;
            if (attachment.Attempted)
            {
                // A previous Start may have completed after its caller stopped waiting. Probe only; never replay attachment.
                if (attachment.Prepared is not null)
                {
                    await probe(attachment.Prepared, Check, cancellation);
                    attachment.Ready = true; return attachment.Prepared;
                }
                throw new InvalidOperationException("A native runtime attachment was already attempted for this process. Restart the game before another initialization attempt.");
            }
            await NativeTargetService.ExecuteAsync(session, new(module, sha256), () => { Check(); return true; }, cancellation);
            if (!session.CanWrite || session.WritesPaused)
                throw new InvalidOperationException("The first native helper call loads Trainer Studio's runtime. Enable writes before initial attachment; later read-only calls can run while writes are paused.");
            string components = NativeGameRuntimeAssets.FindComponents();
            var prepared = await PrepareAsync(session.ExecutablePath, session.ProcessId, started, sha256, components, CacheRoot, cancellation);
            attachment.Prepared = prepared;
            Check();
            if (!session.CanWrite || session.WritesPaused) throw new InvalidOperationException("Native runtime attachment stopped because writes were paused.");
            string physicalRuntime = ClrRuntimeAttach.PhysicalPath(prepared.RuntimePath);
            string physicalConfig = ClrRuntimeAttach.PhysicalPath(prepared.ConfigPath);
            string physicalCache = Path.GetDirectoryName(Path.GetDirectoryName(physicalRuntime))!;
            bool Own(string path) => Path.GetFileName(path).Equals(NativeGameRuntimeAssets.RuntimeName, StringComparison.OrdinalIgnoreCase) &&
                Path.GetFullPath(path).StartsWith(physicalCache + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            // The already loaded DLL must be the exact component prepared for this process, never an older build.
            foreach (var loadedModule in session.Modules().Where(candidate => Path.GetFileName(candidate.Path).Equals(NativeGameRuntimeAssets.RuntimeName, StringComparison.OrdinalIgnoreCase)))
                if (!Path.GetFullPath(loadedModule.Path).Equals(Path.GetFullPath(physicalRuntime), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("This game still has a different Trainer Studio native runtime loaded. Restart the game to use the updated build.");
            attachment.Attempted = true;
            void AuthorizeInjection()
            {
                Check();
                if (!session.CanWrite || session.WritesPaused)
                    throw new InvalidOperationException("Native runtime initialization stopped because writes were paused. An earlier loading step may already have completed.");
            }
            await Task.Run(() => AttachedRuntimeInjection.Inject(session.ProcessId, started, session.ExecutablePath,
                physicalRuntime, physicalConfig, prepared.LogPath, Own, "native game runtime", TimeSpan.FromSeconds(20), AuthorizeInjection), CancellationToken.None);
            Check();
            await probe(prepared, Check, cancellation);
            attachment.Ready = true;
            return prepared;
        }
        finally { attachment.Gate.Release(); }
    }

    internal static async Task<PreparedNativeGameRuntime> PrepareAsync(string executable, int pid, long started, string sha256,
        string components, string cacheRoot, CancellationToken cancellation = default)
    {
        if (!Path.IsPathFullyQualified(executable) || pid <= 0 || started <= 0) throw new ArgumentException("Native runtime preparation requires an absolute executable path and current process identity.");
        NativeGameRuntimeBuild.Validate(Path.GetFileName(executable), sha256);
        var component = NativeGameRuntimeAssets.ReadComponent(components);
        string folder = Path.Combine(Path.GetFullPath(cacheRoot), pid + "-" + started, component.Sha256[..16]);
        NativeGameRuntimeAssets.RefuseLinks(folder);
        Directory.CreateDirectory(folder);
        NativeGameRuntimeAssets.RefuseLinks(folder);
        string runtime = Path.Combine(folder, NativeGameRuntimeAssets.RuntimeName);
        if (!File.Exists(runtime))
        {
            string staging = runtime + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.Copy(Path.Combine(components, NativeGameRuntimeAssets.RuntimeName), staging);
            NativeGameRuntimeAssets.Verify(staging, component);
            try { File.Move(staging, runtime); }
            catch (IOException) when (File.Exists(runtime)) { File.Delete(staging); }
        }
        NativeGameRuntimeAssets.Verify(runtime, component);
        string log = Path.Combine(Path.GetDirectoryName(ClrRuntimeAttach.PhysicalPath(runtime))!, "runtime.log");
        string config = Path.Combine(folder, "runtime.json");
        NativeGameRuntimeAssets.RefuseLinks(config);
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var configuration = new NativeGameRuntimeConfiguration(NativeGameRuntimeClient.ProtocolVersion, pid, started,
            ClrRuntimeAttach.PhysicalPath(executable), sha256.ToUpperInvariant(), token, log);
        if (!File.Exists(config))
        {
            string temporary = config + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(temporary, JsonSerializer.SerializeToUtf8Bytes(configuration, JsonDefaults.Options), cancellation);
            try { File.Move(temporary, config); }
            catch (IOException) when (File.Exists(config)) { File.Delete(temporary); }
        }
        // Reconnecting a new worker to this same loaded DLL must use its original session token.
        await using var input = new FileStream(config, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is < 1 or > 65536) throw new InvalidDataException("The native runtime configuration exceeds its limit.");
        var existing = await JsonSerializer.DeserializeAsync<NativeGameRuntimeConfiguration>(input, JsonDefaults.Options, cancellation)
            ?? throw new InvalidDataException("The native runtime configuration is empty.");
        if (existing.ProtocolVersion != configuration.ProtocolVersion || existing.ProcessId != pid || existing.ProcessStartTimeUtcTicks != started ||
            !string.Equals(existing.ExecutablePath, configuration.ExecutablePath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(existing.ExecutableSha256, sha256, StringComparison.OrdinalIgnoreCase) ||
            existing.RuntimeToken is not { Length: 64 } || !existing.RuntimeToken.All(Uri.IsHexDigit) ||
            !string.Equals(existing.LogPath, configuration.LogPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The cached native runtime configuration belongs to a different session or was changed. Restart the game before attaching.");
        return new(folder, runtime, config, log, existing.RuntimeToken);
    }
}
