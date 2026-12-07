using System.Runtime.InteropServices;
namespace TrainerStudio.HelperRuntime.ClrFramework;

// Dependency-free ABI entry: validate before installing any managed resolver.
internal static class BootstrapLocation
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Validate([MarshalAs(UnmanagedType.LPWStr)] string executable, UIntPtr executableLength, [MarshalAs(UnmanagedType.LPWStr)] string configured, UIntPtr configuredLength, [MarshalAs(UnmanagedType.LPWStr)] string bootstrap, UIntPtr bootstrapLength);
    internal static bool Check(string executable, string configured, string bootstrap)
    {
        string runtime = Path.Combine(Path.GetDirectoryName(executable)!, "TrainerStudio.HelperRuntime", "ClrFramework", "studio_managed_target.dll");
        IntPtr library = LoadLibraryEx(runtime, IntPtr.Zero, 8); if (library == IntPtr.Zero) return false;
        IntPtr function = GetProcAddress(library, "studio_managed_target_bootstrap"); if (function == IntPtr.Zero) return false;
        var validate = (Validate)Marshal.GetDelegateForFunctionPointer(function, typeof(Validate));
        return validate(executable, (UIntPtr)executable.Length, configured, (UIntPtr)configured.Length, bootstrap, (UIntPtr)bootstrap.Length) == 1;
    }
    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr module, string name);
}
