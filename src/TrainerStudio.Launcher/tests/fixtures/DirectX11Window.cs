// Owned, software-rendered game surface for the real Launcher attach smoke.
using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal sealed class DirectX11Window : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] private struct SwapDescription
    {
        public uint Width, Height, Numerator, Denominator, Format, Scanline, Scaling;
        public uint Samples, Quality, Usage, Count;
        public IntPtr OutputWindow;
        public uint Windowed, Effect, Flags;
    }
    [DllImport("d3d11.dll")] private static extern int D3D11CreateDeviceAndSwapChain(
        IntPtr adapter, uint driverType, IntPtr software, uint flags, IntPtr levels, uint levelCount, uint sdk,
        ref SwapDescription desc, out IntPtr chain, out IntPtr device, out uint level, out IntPtr context);

    private delegate int GetBuffer(IntPtr chain, uint index, ref Guid iid, out IntPtr buffer);
    private delegate int CreateView(IntPtr device, IntPtr buffer, IntPtr desc, out IntPtr view);
    private delegate void Clear(IntPtr context, IntPtr view, [In] float[] rgba);
    private delegate int Present(IntPtr chain, uint interval, uint flags);
    private readonly Timer timer = new Timer { Interval = 40 };
    private readonly IntPtr chain, device, context, view;

    private static Delegate Method(IntPtr instance, int slot, Type type)
    {
        return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size), type);
    }
    public DirectX11Window(Form window)
    {
        var desc = new SwapDescription { Width = (uint)window.ClientSize.Width, Height = (uint)window.ClientSize.Height,
            Format = 87, Samples = 1, Usage = 32, Count = 1, OutputWindow = window.Handle, Windowed = 1, Effect = 1 };
        uint level;
        Marshal.ThrowExceptionForHR(D3D11CreateDeviceAndSwapChain(IntPtr.Zero, 5, IntPtr.Zero, 0, IntPtr.Zero, 0, 7,
            ref desc, out chain, out device, out level, out context));
        var textureId = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
        IntPtr buffer;
        Marshal.ThrowExceptionForHR(((GetBuffer)Method(chain, 9, typeof(GetBuffer)))(chain, 0, ref textureId, out buffer));
        try { Marshal.ThrowExceptionForHR(((CreateView)Method(device, 9, typeof(CreateView)))(device, buffer, IntPtr.Zero, out view)); }
        finally { Marshal.Release(buffer); }
        var clear = (Clear)Method(context, 50, typeof(Clear));
        var background = new float[] { 0, 0, 1, 1 };
        timer.Tick += delegate {
            clear(context, view, background);
            // Resolve the COM method on each call as a normal C++ game would.
            ((Present)Method(chain, 8, typeof(Present)))(chain, 0, 0);
        };
        timer.Start();
    }
    public void Dispose()
    {
        timer.Dispose();
        Marshal.Release(view); Marshal.Release(context); Marshal.Release(device); Marshal.Release(chain);
    }
}
