using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using TrainerStudio.Core;

[assembly: InternalsVisibleTo("TrainerStudio.LauncherTests")]
[assembly: InternalsVisibleTo("TrainerStudio.MakerHostTests")]

namespace TrainerStudio.LauncherHost;

public sealed record GameClientRect(int X, int Y, int Width, int Height);
public sealed record LauncherGameWindow(Guid? TrainerId, Guid? SessionId, int? ProcessId, string? StartTimeUtcTicks,
    bool Available = false, string? WindowId = null, bool Visible = false, bool Minimized = false,
    bool Foreground = false, GameClientRect? ClientRect = null);
internal sealed record GameWindowIdentity(long Started, string ExecutablePath);
internal sealed record GameWindowCandidate(nint Handle, bool Visible, bool Minimized, bool Foreground, GameClientRect? Rect);
internal interface IGameWindowSource
{
    GameWindowIdentity? Identity(int processId);
    IReadOnlyList<GameWindowCandidate> Windows(int processId);
}

/// <summary>Only the attached PID/start-time/path can supply an overlay anchor. Coordinates are physical pixels.</summary>
public sealed class GameWindowTracker
{
    private readonly IGameWindowSource source;
    private readonly object sync = new();
    private Guid? sessionId;
    private nint previousWindow;
    public GameWindowTracker() : this(new NativeGameWindowSource()) { }
    internal GameWindowTracker(IGameWindowSource source) => this.source = source;
    public void Reset() { lock (sync) ResetCore(); }
    private void ResetCore() { sessionId = null; previousWindow = 0; }
    public LauncherGameWindow Read(Guid? trainerId, ProcessEntry? target, MemoryStatus? memory)
    {
        lock (sync) return ReadCore(trainerId, target, memory);
    }
    private LauncherGameWindow ReadCore(Guid? trainerId, ProcessEntry? target, MemoryStatus? memory)
    {
        var empty = new LauncherGameWindow(trainerId, memory?.SessionId, target?.ProcessId,
            target?.StartTimeUtcTicks.ToString(CultureInfo.InvariantCulture));
        if (trainerId is null || target is null || memory is not { Attached: true, SessionId: not null } || memory.ProcessId != target.ProcessId)
        { ResetCore(); return empty; }
        if (sessionId != memory.SessionId) { ResetCore(); sessionId = memory.SessionId; }
        try
        {
            if (!Matches(source.Identity(target.ProcessId))) { ResetCore(); return empty; }
            var windows = source.Windows(target.ProcessId);
            var previous = windows.FirstOrDefault(item => item.Handle == previousWindow);
            var usable = windows.Where(item => item.Visible && !item.Minimized && item.Rect is { Width: > 0, Height: > 0 })
                .OrderByDescending(item => (long)item.Rect!.Width * item.Rect.Height).ToArray();
            // A game can leave its splash/menu window alive when its actual play window opens.
            // Follow the active game window, retaining the old anchor while minimized or unfocused.
            var selected = usable.FirstOrDefault(item => item.Foreground) ??
                (previous is { Minimized: true } or { Visible: true, Rect: { Width: > 0, Height: > 0 } }
                    ? previous : usable.FirstOrDefault() ?? previous);
            if (!Matches(source.Identity(target.ProcessId))) { ResetCore(); return empty; }
            if (selected is null) { previousWindow = 0; return empty; }
            previousWindow = selected.Handle;
            return empty with { Available = true, WindowId = ((ulong)selected.Handle).ToString("X", CultureInfo.InvariantCulture),
                Visible = selected.Visible, Minimized = selected.Minimized, Foreground = selected.Foreground, ClientRect = selected.Rect };
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or ArgumentException or OverflowException)
        { ResetCore(); return empty; }

        bool Matches(GameWindowIdentity? identity) => identity is not null && identity.Started == target.StartTimeUtcTicks &&
            string.Equals(identity.ExecutablePath, target.ExecutablePath, StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed class NativeGameWindowSource : IGameWindowSource
{
    public GameWindowIdentity? Identity(int processId)
    {
        using var process = Process.GetProcessById(processId);
        return process.HasExited ? null : new(process.StartTime.ToUniversalTime().Ticks, process.MainModule?.FileName ?? "");
    }
    public IReadOnlyList<GameWindowCandidate> Windows(int processId) => Windows(processId, GetForegroundWindow());
    internal IReadOnlyList<GameWindowCandidate> Windows(int processId, nint foreground)
    {
        // Local to this synchronous thread: restore the caller's DPI context before any await/callback returns.
        nint oldDpi = SetThreadDpiAwarenessContext(-4); // PER_MONITOR_AWARE_V2: unvirtualized client/screen coordinates.
        if (oldDpi == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot establish physical window coordinates.");
        try
        {
            var windows = new List<GameWindowCandidate>();
            GetWindowThreadProcessId(foreground, out uint foregroundProcess);
            // Owned game dialogs keep their main client as the anchor. An unrelated process
            // must not make a game window appear foreground merely through an owner handle.
            nint foregroundRoot = foregroundProcess == processId ? GetAncestor(foreground, 3) : 0; // GA_ROOTOWNER
            int seen = 0;
            bool complete = EnumWindows((handle, _) =>
            {
                if (++seen > 4096) return false;
                GetWindowThreadProcessId(handle, out uint owner);
                if (owner != processId || GetWindow(handle, 4) != 0 || (GetWindowLongPtrW(handle, -20).ToInt64() & 0x80) != 0) return true;
                bool visible = IsWindowVisible(handle);
                if (DwmGetWindowAttribute(handle, 14, out int cloaked, sizeof(int)) != 0 || cloaked != 0) visible = false;
                bool minimized = IsIconic(handle);
                GameClientRect? client = null;
                if (GetClientRect(handle, out var rect))
                {
                    var origin = new Point();
                    if (ClientToScreen(handle, ref origin) && rect.Right > rect.Left && rect.Bottom > rect.Top)
                        client = new(origin.X, origin.Y, checked(rect.Right - rect.Left), checked(rect.Bottom - rect.Top));
                }
                GetWindowThreadProcessId(handle, out uint verifiedOwner);
                if (verifiedOwner == processId && IsWindow(handle)) windows.Add(new(handle, visible, minimized,
                    foreground == handle || foregroundRoot == handle, client));
                return true;
            }, 0);
            if (!complete) throw new InvalidOperationException("The complete game window list could not be inspected.");
            return windows;
        }
        finally { SetThreadDpiAwarenessContext(oldDpi); }
    }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    private delegate bool WindowCallback(nint handle, nint parameter);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumWindows(WindowCallback callback, nint parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint handle, out uint processId);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint handle, uint command);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint handle, uint flags);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtrW(nint handle, int index);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindow(nint handle);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint handle);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(nint handle);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(nint handle, out Rect rect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ClientToScreen(nint handle, ref Point point);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint handle, int attribute, out int value, int size);
}
