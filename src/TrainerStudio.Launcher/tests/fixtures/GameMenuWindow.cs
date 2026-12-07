// Owned Win32 foreground window for scripts/verify-game-menu.cjs.
// Compiled by the smoke with the Windows .NET Framework compiler (C# 5).
using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

internal sealed class GameMenuWindow : Form
{
    private readonly int launcherPid;
    private readonly IntPtr previousWindow;
    private readonly Point previousPointer;
    private Point testPointer;
    private bool movedPointer;
    private int deactivations;
    private readonly bool backgroundOnly;
    protected override bool ShowWithoutActivation { get { return backgroundOnly; } }
    protected override CreateParams CreateParams
    {
        get { var value = base.CreateParams; if (backgroundOnly) value.ExStyle |= 0x08000000; return value; }
    }

    private GameMenuWindow(int launcherPid, bool backgroundOnly)
    {
        this.launcherPid = launcherPid;
        this.backgroundOnly = backgroundOnly;
        previousWindow = GetForegroundWindow();
        GetCursorPos(out previousPointer);
        Text = "Trainer Studio game menu focus test";
        StartPosition = FormStartPosition.Manual;
        var area = Screen.PrimaryScreen.WorkingArea;
        Bounds = new Rectangle(area.Left + 20, area.Top + 20, Math.Min(800, area.Width - 40), Math.Min(750, area.Height - 40));
        if (backgroundOnly) Location = new Point(area.Right + 100, area.Bottom + 100);
        Deactivate += delegate { deactivations++; };
        Shown += delegate {
            Console.WriteLine("ready " + Handle.ToInt64() + " " + System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks);
            new Thread(ReadCommands) { IsBackground = true }.Start();
        };
        FormClosing += delegate {
            Point current;
            uint foregroundPid;
            IntPtr foreground = GetForegroundWindow();
            GetWindowThreadProcessId(foreground, out foregroundPid);
            if ((foreground == Handle || foregroundPid == (uint)launcherPid) &&
                movedPointer && GetCursorPos(out current) && current == testPointer)
            {
                SetCursorPos(previousPointer.X, previousPointer.Y);
                if (previousWindow != IntPtr.Zero && IsWindow(previousWindow)) SetForegroundWindow(previousWindow);
            }
        };
    }

    private void ReadCommands()
    {
        string line;
        while ((line = Console.ReadLine()) != null)
        {
            string command = line;
            Invoke((Action)delegate {
                try { Console.WriteLine(Execute(command.Split(' '))); }
                catch (Exception error) { Console.WriteLine("error " + error.Message); }
            });
            if (command == "exit") return;
        }
        BeginInvoke((Action)Close);
    }

    private string Execute(string[] args)
    {
        var client = RectangleToScreen(ClientRectangle);
        switch (args[0])
        {
            case "exit":
                BeginInvoke((Action)Close);
                return "bye";
            case "window":
                return String.Join(" ", client.X, client.Y, client.Width, client.Height, IsForeground ? 1 : 0, deactivations);
            case "renderer-loaded":
                foreach (System.Diagnostics.ProcessModule module in System.Diagnostics.Process.GetCurrentProcess().Modules)
                    if (module.ModuleName.Equals("TrainerStudio.InternalMenu.dll", StringComparison.OrdinalIgnoreCase)) return "yes";
                return "no";
            case "foreground":
                uint pid;
                GetWindowThreadProcessId(GetForegroundWindow(), out pid);
                return pid == 0 ? "none" : System.Diagnostics.Process.GetProcessById((int)pid).ProcessName;
            case "colors":
                RequireForeground();
                var colors = new System.Collections.Generic.HashSet<int>();
                using (var sample = new Bitmap(Math.Min(380, client.Width), Math.Min(240, client.Height)))
                {
                    using (var graphics = Graphics.FromImage(sample))
                        graphics.CopyFromScreen(client.Location, Point.Empty, sample.Size);
                    for (int y = 8; y < sample.Height; y += 3)
                        for (int x = 8; x < sample.Width; x += 3) colors.Add(sample.GetPixel(x, y).ToArgb());
                }
                return colors.Count.ToString();
            case "focus":
                Show();
                TopMost = true;
                try
                {
                    BringToFront();
                    SetForegroundWindow(Handle);
                    Activate();
                    if (!IsForeground)
                    {
                        var point = new Point(client.Left + 12, client.Top + 12);
                        for (int i = 0; i < 30 && GetAncestor(WindowFromPoint(point), 2) != Handle; i++)
                        { Application.DoEvents(); Thread.Sleep(10); }
                        ClickOwnedWindow(Handle, point);
                        for (int i = 0; i < 30 && !IsForeground; i++) { Application.DoEvents(); Thread.Sleep(10); }
                    }
                }
                finally { TopMost = false; }
                return "ok";
            case "click":
                RequireForeground();
                var menu = new IntPtr(Int64.Parse(args[1]));
                uint owner;
                GetWindowThreadProcessId(menu, out owner);
                if (owner != (uint)launcherPid || (GetWindowLongPtrW(menu, -20) & 0x08000000L) == 0)
                    throw new InvalidOperationException("Expected the test Launcher's WS_EX_NOACTIVATE menu.");
                ClickOwnedWindow(menu, new Point(Int32.Parse(args[2]), Int32.Parse(args[3])));
                return "ok";
            case "key":
                RequireForeground();
                ushort key = UInt16.Parse(args[1]);
                if ((GetAsyncKeyState(0x11) & 0x8000) != 0 || (GetAsyncKeyState(0x10) & 0x8000) != 0)
                    throw new InvalidOperationException("Release Ctrl and Shift before running the test.");
                Send(Key(0xA2, false), Key(0xA0, false)); // left Ctrl + left Shift
                try { Thread.Sleep(16); RequireForeground(); Send(Key(key, false), Key(key, true)); }
                finally { Send(Key(0xA0, true), Key(0xA2, true)); }
                return "ok";
            default: throw new ArgumentException("Unknown fixture command.");
        }
    }

    private bool IsForeground { get { return GetForegroundWindow() == Handle; } }
    private void RequireForeground()
    {
        if (!IsForeground) throw new InvalidOperationException("The owned game lost foreground focus.");
    }
    private void ClickOwnedWindow(IntPtr expected, Point point)
    {
        if (GetAncestor(WindowFromPoint(point), 2) != expected || !SetCursorPos(point.X, point.Y))
            throw new InvalidOperationException("Cannot direct the mouse to the owned test window.");
        testPointer = point;
        movedPointer = true;
        Point actual;
        if ((expected != Handle && !IsForeground) || !GetCursorPos(out actual) ||
            actual != point || GetAncestor(WindowFromPoint(point), 2) != expected)
            throw new InvalidOperationException("The click target changed.");
        Send(new Input { Data = new InputData { Mouse = new MouseInput { Flags = 2 } } },
             new Input { Data = new InputData { Mouse = new MouseInput { Flags = 4 } } });
    }
    private static Input Key(ushort key, bool up)
    {
        uint extended = key >= 0x21 && key <= 0x2E ? 1u : 0u;
        return new Input { Type = 1, Data = new InputData { Keyboard = new KeyInput {
            VirtualKey = key, Scan = (ushort)MapVirtualKey(key, 0), Flags = extended | (up ? 2u : 0u) } } };
    }
    private static void Send(params Input[] events)
    {
        if (SendInput((uint)events.Length, events, Marshal.SizeOf(typeof(Input))) != (uint)events.Length)
            throw new InvalidOperationException("Win32 did not accept the test input.");
    }
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public InputData Data; }
    [StructLayout(LayoutKind.Explicit)] private struct InputData {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyInput Keyboard;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyInput { public ushort VirtualKey, Scan; public uint Flags, Time; public UIntPtr Extra; }
    [DllImport("user32")] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32")] private static extern uint MapVirtualKey(uint key, uint mode);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32")] private static extern IntPtr GetAncestor(IntPtr window, uint flag);
    [DllImport("user32")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32")] private static extern long GetWindowLongPtrW(IntPtr window, int index);
    [DllImport("user32")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    [STAThread] private static void Main(string[] args)
    {
        SetThreadDpiAwarenessContext(new IntPtr(-4));
        using (var window = new GameMenuWindow(Int32.Parse(args[0]), Array.IndexOf(args, "background") >= 0))
        using (var graphics = args.Length > 1 && args[1] == "dx11" ? new DirectX11Window(window) : null)
            Application.Run(window);
    }
}
