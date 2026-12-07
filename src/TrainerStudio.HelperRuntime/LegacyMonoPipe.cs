#if NET48
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace TrainerStudio.HelperRuntime;

// Some Unity Mono builds stub WaitForConnectionAsync. PIPE_NOWAIT keeps cancellation,
// disconnect detection and writes independent without blocking the game's frame thread.
internal sealed class LegacyMonoPipe(SafePipeHandle handle) : Stream
{
    private const int PipeConnected = 535, PipeListening = 536;
    private int disposed;

    internal async Task ConnectAsync(CancellationToken token)
    {
        int delay = 2;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (ConnectNamedPipe(handle, IntPtr.Zero)) return;
            int error = Marshal.GetLastWin32Error();
            if (error == PipeConnected) return;
            if (error != PipeListening) throw PipeError(error);
            await Task.Delay(delay, token).ConfigureAwait(false);
            delay = Math.Min(delay * 2, 50);
        }
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
    {
        if (count == 0) return 0;
        var destination = offset == 0 ? buffer : new byte[count];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!PeekNamedPipe(handle, IntPtr.Zero, 0, IntPtr.Zero, out int available, IntPtr.Zero))
                throw PipeError(Marshal.GetLastWin32Error());
            if (available > 0)
            {
                if (!ReadFile(handle, destination, Math.Min(count, available), out int read, IntPtr.Zero))
                    throw PipeError(Marshal.GetLastWin32Error());
                if (offset != 0) Buffer.BlockCopy(destination, 0, buffer, offset, read);
                return read;
            }
            await Task.Delay(2, token).ConfigureAwait(false);
        }
    }

    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token)
    {
        var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            while (count > 0)
            {
                token.ThrowIfCancellationRequested();
                if (!WriteFile(handle, IntPtr.Add(pin.AddrOfPinnedObject(), offset), Math.Min(4096, count), out int written, IntPtr.Zero))
                    throw PipeError(Marshal.GetLastWin32Error());
                offset += written;
                count -= written;
                if (written == 0) await Task.Delay(2, token).ConfigureAwait(false);
            }
        }
        finally { pin.Free(); }
    }

    private static IOException PipeError(int error) => new IOException("The helper pipe connection ended.", new Win32Exception(error));
    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref disposed, 1) == 0) handle.Dispose();
        base.Dispose(disposing);
    }
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken token) => Task.CompletedTask;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ConnectNamedPipe(SafePipeHandle pipe, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool PeekNamedPipe(SafePipeHandle pipe, IntPtr buffer, int length, IntPtr read, out int available, IntPtr remaining);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadFile(SafePipeHandle pipe, [Out] byte[] buffer, int count, out int read, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool WriteFile(SafePipeHandle pipe, IntPtr buffer, int count, out int written, IntPtr overlapped);
}
#endif
