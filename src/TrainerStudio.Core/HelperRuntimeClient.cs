using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace TrainerStudio.Core;

public static class HelperRuntimeClient
{
    public static string PipeName(int processId, long started) => $"TrainerStudio.HelperRuntime.v1.{processId}.{started}";

    public static async Task<bool> IsAvailableAsync(int processId, long started, int timeoutMilliseconds = 100,
        CancellationToken cancellation = default)
    {
        using var process = Process.GetProcessById(processId);
        if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != started) return false;
        using var pipe = new NamedPipeClientStream(".", PipeName(processId, started), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await pipe.ConnectAsync(timeoutMilliseconds, cancellation); }
        catch (TimeoutException) { return false; }
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint serverId) || serverId != processId)
            throw new IOException("The helper runtime pipe does not belong to the attached game.");
        process.Refresh();
        return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == started;
    }

    public static async Task<RuntimeMemberResult> ExecuteAsync(int processId, long started, Guid leaseId, RuntimeMemberRequest request,
        CancellationToken cancellation = default)
    {
        HelperRuntimeValidation.Validate(request);
        if (leaseId == Guid.Empty) throw new ArgumentException("A helper runtime call needs an active script lease.");
        using var process = Process.GetProcessById(processId);
        if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != started) throw new InvalidOperationException("The helper runtime process changed.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var pipe = new NamedPipeClientStream(".", PipeName(processId, started), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        bool sent = false;
        try
        {
            try { await pipe.ConnectAsync(2000, timeout.Token); }
            catch (TimeoutException error) { throw new InvalidOperationException("The helper runtime did not accept a connection in time. Check that the attached game is responsive and review Runtime details for this helper's loading requirements.", error); }
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint serverId) || serverId != processId)
                throw new IOException("The helper runtime pipe does not belong to the attached game.");
            var wire = new HelperRuntimeWireRequest { RequestId = Guid.NewGuid(), LeaseId = leaseId, ProcessId = processId,
                ProcessStartTimeUtcTicks = started, DeadlineUtcTicks = DateTime.UtcNow.AddSeconds(8).Ticks, Request = request };
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(wire, JsonDefaults.Options);
            if (payload.Length > 65536) throw new ArgumentException("The helper runtime request exceeds 64 KiB.");
            sent = true;
            await pipe.WriteAsync(payload, timeout.Token);
            await pipe.WriteAsync("\n"u8.ToArray(), timeout.Token);
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true);
            var response = JsonSerializer.Deserialize<HelperRuntimeWireResponse>(await ReadLineAsync(reader, timeout.Token), JsonDefaults.Options)
                ?? throw new IOException("The helper runtime returned no response.");
            if (response.Protocol != 1 || response.RequestId != wire.RequestId || response.LeaseId != leaseId || response.ProcessId != processId || response.ProcessStartTimeUtcTicks != started || response.Result is null)
                throw new IOException("The helper runtime response belongs to a different request or process.");
            var result = response.Result;
            if (result.Message is null || result.Message.Length > 16000 || result.Items is null || result.Items.Count > HelperRuntimeValidation.MaximumPage || result.Total < 0 ||
                result.RuntimeSession is null || result.RuntimeSession.Length > 64) throw new IOException("The helper runtime returned an invalid result.");
            if (result.Value is { } value) HelperRuntimeValidation.Validate(value);
            foreach (var item in result.Items) HelperRuntimeValidation.Validate(item);
            process.Refresh();
            if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != started) throw new IOException("The game exited before its result could be confirmed.");
            return result;
        }
        catch (OperationCanceledException)
        {
            string detail = sent ? "The action may have started. Inspect the game before repeating it; no retry was made." : "The request was not sent.";
            if (cancellation.IsCancellationRequested) throw new OperationCanceledException("Helper runtime request cancelled. " + detail, cancellation);
            throw new TimeoutException("Helper runtime request timed out. " + detail);
        }
        catch (Exception error) when (sent && error is IOException or JsonException or ArgumentException)
        { throw new IOException(error.Message + " The action may have started; no retry was made."); }
    }

    private static async Task<string> ReadLineAsync(StreamReader reader, CancellationToken cancellation)
    {
        var text = new StringBuilder(); var buffer = new char[4096];
        while (true)
        {
            int count = await reader.ReadAsync(buffer.AsMemory(), cancellation);
            if (count == 0) throw new IOException("The helper runtime disconnected before replying.");
            int newline = Array.IndexOf(buffer, '\n', 0, count), length = newline < 0 ? count : newline;
            if (text.Length + length > 1024 * 1024) throw new IOException("The helper runtime response exceeds 1 MiB.");
            text.Append(buffer, 0, length);
            if (newline >= 0) return text.ToString();
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
}

public static class HelperRuntimeCatalogStore
{
    public static RuntimeBindingCatalog LoadBinding(ScriptAssetContext? assets, string bindingId)
    {
        if (!HelperRuntimeValidation.IsHash(bindingId)) throw new ArgumentException("Choose a valid runtime binding.");
        Exception? matchingFailure = null;
        foreach (var file in assets?.Files.Where(file => file.RelativePath.EndsWith(".runtime.json", StringComparison.OrdinalIgnoreCase)) ?? [])
        {
            bool selected = false;
            try
            {
                // Generated catalogs put their identity before their member table.
                // Unrelated historical artifacts need neither a full parse nor a
                // current game match to authorize this script's actual binding.
                using (var input = File.OpenRead(file.StoredPath))
                {
                    var prefix = new byte[16384]; int length = input.Read(prefix, 0, prefix.Length);
                    var reader = new Utf8JsonReader(prefix.AsSpan(0, length), isFinalBlock: length < prefix.Length, state: default);
                    while (reader.Read())
                        if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1 && reader.ValueTextEquals("bindingId") && reader.Read())
                        { selected = string.Equals(reader.GetString(), bindingId, StringComparison.OrdinalIgnoreCase); break; }
                }
                if (!selected) continue;
                ProjectFileStore.Verify(file);
                using var catalogFile = File.OpenRead(file.StoredPath);
                var catalog = JsonSerializer.Deserialize<RuntimeBindingCatalog>(catalogFile, JsonDefaults.Options) ?? throw new InvalidDataException("A helper runtime catalog is empty.");
                HelperRuntimeValidation.Validate(catalog);
                if (catalog.BindingId.Equals(bindingId, StringComparison.OrdinalIgnoreCase)) return catalog;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            { if (selected) matchingFailure = error; }
        }
        throw new InvalidOperationException(matchingFailure is null ? "The script does not include this helper runtime's verified catalog." : "The selected helper runtime catalog changed or is unreadable: " + matchingFailure.Message);
    }

    public static IReadOnlyDictionary<string, RuntimeBindingCatalog> Load(ScriptAssetContext? assets)
    {
        var found = new Dictionary<string, RuntimeBindingCatalog>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in assets?.Files.Where(file => file.RelativePath.EndsWith(".runtime.json", StringComparison.OrdinalIgnoreCase)) ?? [])
        {
            if (found.Count >= 32) throw new InvalidDataException("A script can reference up to 32 helper runtime catalogs.");
            ProjectFileStore.Verify(file);
            var catalog = JsonSerializer.Deserialize<RuntimeBindingCatalog>(File.ReadAllText(file.StoredPath), JsonDefaults.Options)
                ?? throw new InvalidDataException("A helper runtime catalog is empty.");
            HelperRuntimeValidation.Validate(catalog);
            found[catalog.BindingId] = catalog;
        }
        return found;
    }

    public static void VerifyTarget(RuntimeBindingCatalog catalog, string executablePath)
    {
        HelperRuntimeValidation.Validate(catalog);
        string root = Path.GetDirectoryName(Path.GetFullPath(executablePath))!;
        foreach (var module in catalog.Modules)
        {
            string path = AdapterAssetStore.AssetPath(root, module.RelativePath);
            using var input = File.OpenRead(path);
            if (!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input)).Equals(module.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("A helper runtime input changed: " + module.RelativePath + ". Regenerate the helper and review Runtime setup.");
        }
    }
}

/// <summary>Verifies only bindings actually called during a single authorized script run.</summary>
public sealed class HelperRuntimeRunAuthorization(string executablePath, string? acceptedFingerprint, ScriptAssetContext? assets,
    RuntimeRebindingManifest? runtimeRebinding = null, string? rebindingTargetSha256 = null, RuntimeBindingRefreshScope? refreshScope = null)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, RuntimeBindingCatalog> verified = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, RuntimeBindingRefresh> refreshed = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> runtimeValidated = new(StringComparer.OrdinalIgnoreCase);
    private readonly RuntimeRebindingManifest? manifest = runtimeRebinding is null ? null :
        JsonSerializer.Deserialize<RuntimeRebindingManifest>(JsonSerializer.Serialize(runtimeRebinding, JsonDefaults.Options), JsonDefaults.Options);
    private bool fingerprintVerified;
    private string? runtimeBinding;
    public string? VerifiedBinding => verified.Keys.FirstOrDefault();
    public string? RuntimeBinding => Volatile.Read(ref runtimeBinding);
    public async Task<IReadOnlyList<RuntimeBindingCatalog>> PrepareAsync(CancellationToken cancellation = default)
    {
        if (manifest is null) return [];
        if (!RuntimeRebindingCompatibility.CanPrepare(manifest, assets))
            throw new InvalidOperationException("The trainer's rebinding dependencies or runtime files changed. Rebuild this trainer in Maker.");
        using var ownedScope = refreshScope is null ? new RuntimeBindingRefreshScope() : null;
        var scope = refreshScope ?? ownedScope;
        var catalogs = new List<RuntimeBindingCatalog>(manifest.Bindings.Count);
        foreach (var binding in manifest.Bindings) catalogs.Add(await ResolveCoreAsync(binding.BindingId, scope, cancellation));
        return catalogs;
    }

    public bool RequiresRuntimeValidation(string bindingId) => refreshed.Values.Any(item =>
        item.Catalog.BindingId.Equals(bindingId, StringComparison.OrdinalIgnoreCase)) && !runtimeValidated.ContainsKey(bindingId);

    public void MarkRuntimeValidated(string bindingId)
    {
        if (!verified.Values.Any(catalog => catalog.BindingId.Equals(bindingId, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Verify the helper catalog before validating its runtime signatures.");
        runtimeValidated[bindingId] = 0;
    }

    public RuntimeMemberRequest TranslateRequest(RuntimeMemberRequest request)
    {
        if (!verified.TryGetValue(request.BindingId, out var catalog)) throw new InvalidOperationException("Verify the helper binding before translating its request.");
        if (RequiresRuntimeValidation(catalog.BindingId)) throw new InvalidOperationException("The updated helper's runtime signatures have not been verified.");
        return refreshed.TryGetValue(request.BindingId, out var refresh) ? refresh.RemapRequest(request) : request;
    }
    public IReadOnlyList<ProjectFile> ResolveProviderFiles(string bindingId, string provider)
    {
        string? sourceId = verified.FirstOrDefault(item => item.Key.Equals(bindingId, StringComparison.OrdinalIgnoreCase) ||
            item.Value.BindingId.Equals(bindingId, StringComparison.OrdinalIgnoreCase)).Key;
        if (sourceId is null) throw new InvalidOperationException("Verify the helper binding before loading its runtime.");
        if (assets is null) throw new InvalidOperationException("This script has no verified runtime provider assets.");
        return HelperRuntimeProviderStore.Resolve(assets, sourceId, provider)
            ?? throw new InvalidOperationException("The helper has no versioned runtime provider. Regenerate its helper before using persistent hooks.");
    }
    public void MarkRuntimeUsed(string bindingId)
    {
        if (!verified.Values.Any(catalog => catalog.BindingId.Equals(bindingId, StringComparison.OrdinalIgnoreCase)) || RequiresRuntimeValidation(bindingId))
            throw new InvalidOperationException("Verify the helper binding and its required signatures before calling its game-side runtime.");
        Interlocked.CompareExchange(ref runtimeBinding, bindingId, null);
    }
    public Task<RuntimeBindingCatalog> ResolveAsync(string bindingId, CancellationToken cancellation = default) =>
        ResolveCoreAsync(bindingId, refreshScope, cancellation);

    private bool MatchesInstalledModules(RuntimeBindingCatalog catalog)
    {
        try { HelperRuntimeCatalogStore.VerifyTarget(catalog, executablePath); return true; }
        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private async Task<RuntimeBindingCatalog> ResolveCoreAsync(string bindingId, RuntimeBindingRefreshScope? preparationScope, CancellationToken cancellation)
    {
        if (verified.TryGetValue(bindingId, out var known)) return known;
        await gate.WaitAsync(cancellation);
        try
        {
            if (verified.TryGetValue(bindingId, out known)) return known;
            using var ownedScope = manifest is not null && preparationScope is null ? new RuntimeBindingRefreshScope() : null;
            var scope = preparationScope ?? ownedScope;
            var catalog = scope is not null ? await scope.LoadBindingAsync(assets, bindingId, cancellation) :
                HelperRuntimeCatalogStore.LoadBinding(assets, bindingId);
            if (manifest is not null)
            {
                if (!RuntimeRebindingCompatibility.CanPrepare(manifest, assets))
                    throw new InvalidOperationException("The trainer's rebinding dependencies or runtime files changed. Rebuild this trainer in Maker.");
                if (!HelperRuntimeValidation.IsHash(rebindingTargetSha256)) throw new InvalidOperationException("Automatic rebinding requires the attached game's current identity.");
                var dependency = manifest.Bindings.SingleOrDefault(item => item.BindingId.Equals(bindingId, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException("This helper binding is outside the trainer's verified dependency manifest.");
                // Terraria's provider loads its catalogs once, when it starts in the game. On the exact
                // build a helper was generated for, every control shares that helper's own catalog (as
                // before rebinding existed) instead of each staging a separate refreshed subset.
                if (catalog.Runtime == HelperRuntimeKind.ClrFramework && MatchesInstalledModules(catalog))
                {
                    verified[bindingId] = catalog;
                    return catalog;
                }
                var refresh = await RuntimeBindingRebinder.RefreshAsync(catalog, executablePath, dependency.MemberIds, cancellation, scope: scope);
                if (!refresh.TargetFingerprint.Equals(rebindingTargetSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The game changed during automatic rebinding. Attach again before using this control.");
                refreshed[bindingId] = refresh;
                verified[bindingId] = refresh.Catalog;
                return refresh.Catalog;
            }
            if (!fingerprintVerified)
            {
                if (acceptedFingerprint is null || !acceptedFingerprint.Equals(await BuildFingerprint.ComputeAsync(executablePath), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Helper runtime calls require the project's accepted game build.");
                fingerprintVerified = true;
            }
            cancellation.ThrowIfCancellationRequested(); HelperRuntimeCatalogStore.VerifyTarget(catalog, executablePath);
            verified[bindingId] = catalog; return catalog;
        }
        finally { gate.Release(); }
    }
}
