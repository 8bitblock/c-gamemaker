using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace TrainerStudio.App.Services;

public sealed class HotkeyService : IDisposable
{
    private readonly IntPtr handle;
    private readonly HwndSource source;
    private readonly Action<Guid> callback;
    private readonly Dictionary<int, Guid> registrations = [];
    public HotkeyService(Window window, Action<Guid> callback)
    {
        handle = new WindowInteropHelper(window).Handle; source = HwndSource.FromHwnd(handle); this.callback = callback; source.AddHook(Hook);
    }
    public void Register(Guid id, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var gesture = (KeyGesture?)new KeyGestureConverter().ConvertFromInvariantString(text) ?? throw new ArgumentException("Invalid hotkey: " + text);
        uint modifiers = 0x4000;
        if (gesture.Modifiers.HasFlag(ModifierKeys.Alt)) modifiers |= 1;
        if (gesture.Modifiers.HasFlag(ModifierKeys.Control)) modifiers |= 2;
        if (gesture.Modifiers.HasFlag(ModifierKeys.Shift)) modifiers |= 4;
        if (gesture.Modifiers.HasFlag(ModifierKeys.Windows)) modifiers |= 8;
        int index = registrations.Count + 0x3100;
        if (!RegisterHotKey(handle, index, modifiers, (uint)KeyInterop.VirtualKeyFromKey(gesture.Key))) throw new InvalidOperationException("Hotkey is unavailable: " + text);
        registrations[index] = id;
    }
    private IntPtr Hook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0312 && registrations.TryGetValue(wParam.ToInt32(), out var id)) { callback(id); handled = true; }
        return IntPtr.Zero;
    }
    public void Clear() { foreach (int id in registrations.Keys) UnregisterHotKey(handle, id); registrations.Clear(); }
    public void Dispose() { Clear(); source.RemoveHook(Hook); }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
}
