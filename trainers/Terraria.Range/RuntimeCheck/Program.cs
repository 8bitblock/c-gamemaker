using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;

namespace TrainerStudio.TerrariaRange.RuntimeCheck;

/// <summary>
/// Executes the real patched range method in a separate x86 Framework process.
/// Never invokes the game entry point, constructs Main, loads a world, or saves a character.
/// </summary>
internal static class Program
{
    private const BindingFlags Fields = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static Assembly game = null!;
    private static Type main = null!, playerType = null!, settingsType = null!, hook = null!;
    private static MethodInfo getRegion = null!;
    private static object player = null!;
    private static int passed;

    private static int Main(string[] args)
    {
        bool serve = args.Length == 2 && args[0] == "--serve";
        string? argument = args.Length == 1 ? args[0] : serve ? args[1] : null;
        if (argument == null || !File.Exists(argument))
        {
            Console.Error.WriteLine("Usage: TrainerStudio.TerrariaRange.RuntimeCheck.exe [--serve] <staged-patched-Terraria.exe>");
            return 2;
        }
        try
        {
            if (IntPtr.Size != 4) throw new InvalidOperationException("This check must run in an x86 .NET Framework process.");
            string path = Path.GetFullPath(argument);
            Console.WriteLine("Target: " + path);
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(path))
                Console.WriteLine("SHA256: " + BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant());

            // Mirror WindowsLaunch's embedded dependency resolution without running its entry point.
            AppDomain.CurrentDomain.AssemblyResolve += ResolveEmbedded;
            game = Assembly.LoadFrom(path);
            hook = RequireType("TrainerStudio.TerrariaRange");
            main = RequireType("Terraria.Main");
            playerType = RequireType("Terraria.Player");
            settingsType = RequireType("Terraria.DataStructures.TileReachCheckSettings");
            getRegion = settingsType.GetMethods(Fields).Single(method => method.Name == "GetTileRegion" &&
                method.ReturnType == typeof(void) && method.GetParameters().Length == 6);

            // Main's static initializer records paths, so redirect them before first touching Main.
            // No game saving/loading APIs are called. This disposable process owns all tested state.
            string isolatedSavePath = Path.Combine(Path.GetTempPath(), "TrainerStudio.TerrariaRange.RuntimeCheck", Guid.NewGuid().ToString("N"));
            Field(RequireType("Terraria.Program"), "SavePath").SetValue(null, isolatedSavePath);
            Console.WriteLine("Isolated save path (not created): " + isolatedSavePath);
            player = FormatterServices.GetUninitializedObject(playerType);
            Field(playerType, "whoAmI").SetValue(player, 7);
            Field(playerType, "width").SetValue(player, 20);
            Field(playerType, "height").SetValue(player, 42);
            Type vector = Field(playerType, "position").FieldType;
            Field(playerType, "position").SetValue(player, Activator.CreateInstance(vector, 160f, 320f));
            Field(playerType, "blockRange").SetValue(player, 2);
            SetMain("myPlayer", 7);
            SetMain("gameMenu", false);
            SetMain("netMode", 0);
            Field(playerType, "active").SetValue(player, true);
            var players = (Array?)Field(main, "player").GetValue(null) ?? Array.CreateInstance(playerType, 256);
            players.SetValue(player, 7);
            SetMain("player", players);
            SetBaseRange(5, 3);
            Equal(0, (int)Field(hook, "ExtraTiles").GetValue(null)!, "fresh process starts Off");

            object simple = Simple();
            Expect("Off uses the game's normal range", Query(simple, 0), 5, 3);
            if (serve) return Serve(simple, isolatedSavePath);
            Extra(15);
            Expect("On adds 15 on both axes", Query(simple, 0), 20, 18);
            Region first = Query(simple, 0);
            for (int i = 0; i < 100; i++)
                if (!first.Equals(Query(simple, 0))) throw new InvalidOperationException("Repeated range queries accumulated a bonus.");
            Pass("100 repeated queries do not accumulate");
            Equal(5, (int)Field(playerType, "tileRangeX").GetValue(null)!, "query leaves tileRangeX untouched");
            Equal(3, (int)Field(playerType, "tileRangeY").GetValue(null)!, "query leaves tileRangeY untouched");
            Equal(2, (int)Field(playerType, "blockRange").GetValue(player)!, "query leaves blockRange untouched");
            Extra(0);
            Expect("Off immediately restores normal range", Query(simple, 0), 5, 3);

            SetBaseRange(8, 6); // Simulates normal equipment contribution already calculated by Terraria.
            Extra(15);
            Expect("On retains equipment range and TB item bonus", Query(simple, 4), 27, 25);
            Extra(0);
            Expect("Off retains equipment range and TB item bonus", Query(simple, 4), 12, 10);
            Extra(15);
            SetBaseRange(5, 3); // Simulates a later player update recalculating the ordinary fields.
            Expect("Bonus persists after normal range recalculation", Query(simple, 0), 20, 18);

            Field(playerType, "whoAmI").SetValue(player, 8);
            Expect("Another player gets no extra range", Query(simple, 0), 5, 3);
            Field(playerType, "whoAmI").SetValue(player, 7);
            SetMain("gameMenu", true);
            Expect("Main menu gets no extra range", Query(simple, 0), 5, 3);
            SetMain("gameMenu", false);
            SetMain("netMode", 1);
            Expect("Multiplayer client gets no extra range", Query(simple, 0), 5, 3);
            SetMain("netMode", 2);
            Expect("Server gets no extra range", Query(simple, 0), 5, 3);
            SetMain("netMode", 0);

            object fixedX = Simple();
            Field(settingsType, "OverrideXReach").SetValue(fixedX, 60);
            Expect("Fixed X reach is preserved", Query(fixedX, 0), 60, 3);
            object fixedY = Simple();
            Field(settingsType, "OverrideYReach").SetValue(fixedY, 80);
            Expect("Fixed Y reach is preserved", Query(fixedY, 0), 5, 80);
            object pylons = Field(settingsType, "Pylons").GetValue(null)!;
            Expect("Pylon reach is preserved", Query(pylons, 0), 60, 60);

            SetBaseRange(50, 40);
            Expect("Normal reach limit applies before the extra bonus", Query(simple, 0), 35, 35);
            SetBaseRange(5, 3);
            Extra(-1);
            Expect("Negative bonus clamps to zero", Query(simple, 0), 5, 3);
            Extra(int.MinValue);
            Expect("Minimum integer bonus clamps to zero", Query(simple, 0), 5, 3);
            Extra(100);
            Expect("Maximum supported bonus is 100", Query(simple, 0), 105, 103);
            Extra(int.MaxValue);
            Expect("Oversized bonus clamps to 100 without overflow", Query(simple, 0), 105, 103);
            Extra(0);
            Expect("Final Off restores ordinary behavior", Query(simple, 0), 5, 3);

            if (Directory.Exists(isolatedSavePath) && Directory.EnumerateFileSystemEntries(isolatedSavePath).Any())
                throw new InvalidOperationException("The range check unexpectedly created files beneath its isolated save path.");
            Pass("No files created beneath isolated game save path");
            Console.WriteLine($"PASS: {passed} actual-method checks; game entry point, UI and world loading were not invoked.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.ToString());
            return 1;
        }
    }

    private static int Serve(object settings, string isolatedSavePath)
    {
        using (var process = Process.GetCurrentProcess())
        {
            string ownExecutable = process.MainModule!.FileName;
            Console.WriteLine("READY\t" + process.Id.ToString(CultureInfo.InvariantCulture) + "\t" +
                process.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture) + "\t" +
                Convert.ToBase64String(Encoding.UTF8.GetBytes(ownExecutable)));
            Console.Out.Flush();
        }
        string? command;
        while ((command = Console.ReadLine()) != null)
        {
            if (command == "RANGE")
            {
                Region region = Query(settings, 0);
                int extra = (int)Field(hook, "ExtraTiles").GetValue(null)!;
                Console.WriteLine("RANGE\t" + region.Protocol + "\t" + extra.ToString(CultureInfo.InvariantCulture));
            }
            else if (command == "EXIT")
            {
                if (Directory.Exists(isolatedSavePath) && Directory.EnumerateFileSystemEntries(isolatedSavePath).Any())
                    throw new InvalidOperationException("The served range check unexpectedly created files beneath its isolated save path.");
                Console.WriteLine("BYE");
                Console.Out.Flush();
                return 0;
            }
            else Console.WriteLine("ERROR\tUse RANGE or EXIT.");
            Console.Out.Flush();
        }
        return 0;
    }

    private static Assembly? ResolveEmbedded(object? sender, ResolveEventArgs args)
    {
        if (game == null) return null;
        string name = new AssemblyName(args.Name).Name + ".dll";
        string? resource = game.GetManifestResourceNames().SingleOrDefault(value => value.EndsWith("." + name, StringComparison.OrdinalIgnoreCase));
        if (resource == null) return null;
        using (var stream = game.GetManifestResourceStream(resource)!)
        using (var buffer = new MemoryStream())
        {
            stream.CopyTo(buffer);
            return Assembly.Load(buffer.ToArray());
        }
    }

    private static Type RequireType(string name) => game.GetType(name, throwOnError: true)!;
    private static FieldInfo Field(Type type, string name) => type.GetField(name, Fields) ?? throw new MissingFieldException(type.FullName, name);
    private static void SetMain(string name, object value) => Field(main, name).SetValue(null, value);
    private static void Extra(int value) => Field(hook, "ExtraTiles").SetValue(null, value);
    private static object Simple() => Field(settingsType, "Simple").GetValue(null)!;
    private static void SetBaseRange(int x, int y)
    {
        Field(playerType, "tileRangeX").SetValue(null, x);
        Field(playerType, "tileRangeY").SetValue(null, y);
    }
    private static Region Query(object settings, int itemBonus)
    {
        object[] args = { player, 0, 0, 0, 0, itemBonus };
        getRegion.Invoke(settings, args);
        return new Region((int)args[1], (int)args[2], (int)args[3], (int)args[4]);
    }
    private static void Expect(string label, Region actual, int rangeX, int rangeY)
    {
        // Position(160,320), size(20,42), 16-pixel tiles: left10/top20/right11/bottom22.
        var expected = new Region(10 - rangeX, 20 - rangeY, 11 + rangeX, 22 + rangeY);
        if (!expected.Equals(actual)) throw new InvalidOperationException(label + $": expected {expected}, observed {actual}.");
        Pass(label + ": " + actual);
    }
    private static void Equal(int expected, int actual, string label)
    {
        if (expected != actual) throw new InvalidOperationException(label + $": expected {expected}, observed {actual}.");
        Pass(label);
    }
    private static void Pass(string label) { passed++; Console.WriteLine("PASS " + label); }
    private readonly struct Region : IEquatable<Region>
    {
        internal Region(int left, int top, int right, int bottom) { Left = left; Top = top; Right = right; Bottom = bottom; }
        private int Left { get; }
        private int Top { get; }
        private int Right { get; }
        private int Bottom { get; }
        internal string Protocol => string.Join("\t", new[] { Left, Top, Right, Bottom }.Select(value => value.ToString(CultureInfo.InvariantCulture)));
        public bool Equals(Region other) => Left == other.Left && Top == other.Top && Right == other.Right && Bottom == other.Bottom;
        public override string ToString() => $"({Left},{Top})–({Right},{Bottom})";
    }
}
