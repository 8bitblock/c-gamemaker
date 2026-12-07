using System.Globalization;
using System.IO;

namespace Barotrauma.Extended.Tools;

internal enum ToolMode { Launch, Spawn }

internal sealed record ToolOptions(ToolMode Mode, string GamePath, ulong ImageBase)
{
    internal const string Usage = "Use --launch <Barotrauma.exe> to launch with the helper, or --spawn <Barotrauma.exe> [--image-base <decimal address>] to open the item picker.";

    internal static ToolOptions Parse(string[] args)
    {
        if (args.Length < 2 || args[0] is not ("--launch" or "--spawn"))
            throw new ArgumentException(Usage);
        var mode = args[0] == "--launch" ? ToolMode.Launch : ToolMode.Spawn;
        ulong imageBase = 0;
        if (args.Length != 2)
        {
            if (mode != ToolMode.Spawn || args.Length != 4 || args[2] != "--image-base" ||
                !ulong.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out imageBase))
                throw new ArgumentException(Usage);
        }
        if (string.IsNullOrWhiteSpace(args[1]) || !Path.GetFileName(args[1]).Equals("Barotrauma.exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose the installed Barotrauma.exe.");
        return new(mode, Path.GetFullPath(args[1]), imageBase);
    }
}
