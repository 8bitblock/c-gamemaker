// Trainer Maker.exe: starts the Electron package beside it in Maker mode ("Trainer Launcher.exe --maker").
// Compiled by scripts/publish.ps1 with the .NET Framework compiler that ships with Windows, so the
// portable folder does not carry a second copy of the ~250 MB Electron executable. C# 5 syntax only.
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Forms;

internal static class TrainerMakerStarter
{
    [STAThread]
    private static int Main(string[] args)
    {
        string directory = AppDomain.CurrentDomain.BaseDirectory;
        string electron = Path.Combine(directory, "Trainer Launcher.exe");
        if (!File.Exists(electron)) electron = Path.Combine(directory, "launcher", "Trainer Launcher.exe");
        if (!File.Exists(electron))
        {
            MessageBox.Show("Trainer Launcher.exe was not found next to Trainer Maker.exe. Keep the launcher folder together.",
                "Trainer Maker", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        var arguments = new StringBuilder("--maker");
        foreach (string argument in args) arguments.Append(' ').Append(Quote(argument));
        Process.Start(new ProcessStartInfo(electron, arguments.ToString()) { UseShellExecute = false, WorkingDirectory = directory });
        return 0;
    }

    // Windows command-line quoting (CommandLineToArgvW rules) for pass-through arguments such as --profile <id>.
    private static string Quote(string value)
    {
        if (value.Length > 0 && value.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return value;
        var text = new StringBuilder("\"");
        int backslashes = 0;
        foreach (char character in value)
        {
            if (character == '\\') { backslashes++; continue; }
            if (character == '"') text.Append('\\', backslashes * 2 + 1);
            else text.Append('\\', backslashes);
            backslashes = 0;
            text.Append(character);
        }
        return text.Append('\\', backslashes * 2).Append('"').ToString();
    }
}
