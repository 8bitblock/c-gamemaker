using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading.Channels;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>One Maker for each user/data folder, with queued project activation requests.</summary>
public sealed class MakerInstanceCoordinator : IDisposable, IAsyncDisposable
{
    private readonly string root;
    private readonly string pipeName;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Channel<Guid?> requests = Channel.CreateBounded<Guid?>(new BoundedChannelOptions(32) { SingleReader = true, SingleWriter = true });
    private FileStream? ownership;
    private Task? listener, processor;
    private int disposed;
    public event Action<Exception>? RequestFailed;

    public MakerInstanceCoordinator(string? dataRoot = null)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot ?? TrainerDataPaths.Root));
        string user = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user + "|" + root.ToUpperInvariant())));
        pipeName = "TrainerStudio.Maker." + key;
    }

    public bool TryAcquirePrimary(Func<Guid?, CancellationToken, Task> handleRequest)
    {
        ObjectDisposedException.ThrowIf(disposed != 0, this);
        if (ownership is not null) throw new InvalidOperationException("This Maker instance already owns its data folder.");
        Directory.CreateDirectory(root);
        try { ownership = new FileStream(Path.Combine(root, "maker.instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { return false; }
        listener = ListenAsync(lifetime.Token);
        processor = ProcessRequestsAsync(handleRequest, lifetime.Token);
        return true;
    }

    public async Task ForwardAsync(Guid? profileId, CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed != 0, this);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await using var connection = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await connection.ConnectAsync(timeout.Token);
            using var reader = new StreamReader(connection, leaveOpen: true);
            await using var writer = new StreamWriter(connection, leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync((profileId?.ToString("D") ?? "activate").AsMemory(), timeout.Token);
            string? response = await reader.ReadLineAsync(timeout.Token);
            if (response != "ok") throw new IOException("The existing Trainer Maker could not accept the project request. Try again after its current operation finishes.");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { throw new IOException("The existing Trainer Maker window did not respond. Close that window before starting another instance."); }
    }

    private async Task ListenAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                await using var connection = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await connection.WaitForConnectionAsync(cancellation);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                using var reader = new StreamReader(connection, leaveOpen: true);
                await using var writer = new StreamWriter(connection, leaveOpen: true) { AutoFlush = true };
                string? request = await reader.ReadLineAsync(timeout.Token);
                bool valid = request == "activate" || Guid.TryParseExact(request, "D", out _);
                Guid? profileId = request == "activate" ? null : valid ? Guid.Parse(request!) : null;
                bool accepted = valid && profileId != Guid.Empty && requests.Writer.TryWrite(profileId);
                await writer.WriteLineAsync((accepted ? "ok" : "rejected").AsMemory(), timeout.Token);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { }
            catch (IOException) { if (!cancellation.IsCancellationRequested) await Task.Delay(50, cancellation); }
        }
    }

    private async Task ProcessRequestsAsync(Func<Guid?, CancellationToken, Task> handleRequest, CancellationToken cancellation)
    {
        try
        {
            await foreach (Guid? profileId in requests.Reader.ReadAllAsync(cancellation))
            {
                try { await handleRequest(profileId, cancellation); }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { break; }
                catch (Exception ex) { RequestFailed?.Invoke(ex); }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel(); requests.Writer.TryComplete();
        ownership?.Dispose(); ownership = null;
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        try { await Task.WhenAll(listener ?? Task.CompletedTask, processor ?? Task.CompletedTask); }
        catch (OperationCanceledException) { }
    }
}
