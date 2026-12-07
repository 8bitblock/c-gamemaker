using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public static class ProcessCatalog
{
    public static IReadOnlyList<ProcessEntry> Read()
    {
        var entries = new List<ProcessEntry>();
        var imagePath = new char[32768];
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    if (p.Id == Environment.ProcessId || p.ProcessName is "TrainerStudio.TrainerWorker" or "TrainerStudio.ScriptWorker" or "TrainerStudio.DebugWorker" or "TrainerStudio.RecoveryWorker") continue;
                    using var handle = OpenProcess(0x1000, false, p.Id);
                    if (handle.IsInvalid) continue;
                    int length = imagePath.Length;
                    if (!QueryFullProcessImageName(handle, 0, imagePath, ref length) ||
                        !GetProcessTimes(handle, out long created, out _, out _, out _)) continue;
                    string arch = IsWow64Process2(handle, out ushort machine, out ushort native) ? machine == 0x14c ? "x86" : native == 0x8664 ? "x64" : "other" : "unknown";
                    entries.Add(new(p.Id, p.ProcessName, new string(imagePath, 0, length), DateTime.FromFileTimeUtc(created).Ticks, arch));
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
            }
        }
        return entries.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
    public static bool Matches(GameProfile profile, ProcessEntry process)
    {
        return CanonicalPath(profile.ExecutablePath) is { } path &&
            string.Equals(path, CanonicalPath(process.ExecutablePath), StringComparison.OrdinalIgnoreCase);
    }
    internal static string? CanonicalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }
    public static ImageSource? Icon(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            if (!string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
            {
                var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.UriSource = new Uri(Path.GetFullPath(path)); image.EndInit(); image.Freeze(); return image;
            }
            SHGetFileInfo(path, 0, out var info, (uint)Marshal.SizeOf<SHFILEINFO>(), 0x100);
            if (info.hIcon == IntPtr.Zero) return null;
            try
            {
                var image = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(96, 96)); image.Freeze(); return image;
            }
            finally { DestroyIcon(info.hIcon); }
        }
        catch { return null; }
    }
    public static string? FindBarotrauma()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
        if (key?.GetValue("SteamPath") is not string steam) return null;
        var libraries = new List<string> { steam };
        var config = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        if (File.Exists(config)) foreach (Match match in Regex.Matches(File.ReadAllText(config), "\"path\"\\s+\"([^\"]+)\"")) libraries.Add(match.Groups[1].Value.Replace(@"\\", @"\"));
        return libraries.Select(x => Path.Combine(x, "steamapps", "common", "Barotrauma", "Barotrauma.exe")).FirstOrDefault(File.Exists);
    }
    public static string ArchitectureForExecutable(string path)
    {
        using var stream = File.OpenRead(path); using var reader = new PEReader(stream);
        var headers = reader.PEHeaders;
        if (headers.CoffHeader.Machine == Machine.Amd64) return "x64";
        if (headers.CoffHeader.Machine != Machine.I386) throw new NotSupportedException("Only x86 and x64 Windows applications are supported.");
        if (headers.CorHeader is { } clr && clr.Flags.HasFlag(CorFlags.ILOnly) && !clr.Flags.HasFlag(CorFlags.Requires32Bit) && !clr.Flags.HasFlag(CorFlags.Prefers32Bit)) return Environment.Is64BitOperatingSystem ? "x64" : "x86";
        return "x86";
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, [Out] char[] path, ref int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool IsWow64Process2(SafeProcessHandle process, out ushort processMachine, out ushort nativeMachine);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct SHFILEINFO { public IntPtr hIcon; public int iIcon; public uint attributes; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string displayName; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string typeName; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SHGetFileInfo(string path, uint attributes, out SHFILEINFO info, uint size, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
}
