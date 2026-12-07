using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using TrainerStudio.Core;

try
{
    string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrainerStudio", "portable");
    var build = await PortableBundle.ExtractAsync(Environment.ProcessPath ?? throw new IOException("The portable executable path is unavailable."), Path.Combine(root, "cache"));
    if (args.Contains("--verify-bundle", StringComparer.Ordinal)) { Console.WriteLine(JsonSerializer.Serialize(build, JsonDefaults.Options)); return 0; }
    string state = Path.Combine(root, "state", build.BundleId.ToString("D"));
    Directory.CreateDirectory(state);
    var start = new ProcessStartInfo(build.ExecutablePath) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = build.RuntimeDirectory };
    start.Environment["TRAINER_STUDIO_PORTABLE"] = "1";
    start.Environment["TRAINER_STUDIO_BUNDLE_ID"] = build.BundleId.ToString("D");
    start.Environment["TRAINER_STUDIO_BUILD_ID"] = build.BuildId;
    start.Environment["TRAINER_STUDIO_DATA_ROOT"] = build.DataDirectory;
    start.Environment["TRAINER_STUDIO_STATE_ROOT"] = state;
    start.Environment["TRAINER_STUDIO_PORTABLE_DIRECTORY"] = Path.GetDirectoryName(Environment.ProcessPath)!;
    using var player = Process.Start(start) ?? throw new IOException("The portable Trainer Launcher could not start.");
    return 0;
}
catch (Exception error)
{
    string message = "Trainer Launcher could not open this build.\n\n" + error.GetBaseException().Message;
    if (args.Contains("--verify-bundle", StringComparer.Ordinal)) Console.Error.WriteLine(message);
    else Native.MessageBox(IntPtr.Zero, message, "Trainer Launcher", 0x10);
    return 1;
}

internal static class Native
{
    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)]
    internal static extern int MessageBox(IntPtr window, string message, string title, uint style);
}
