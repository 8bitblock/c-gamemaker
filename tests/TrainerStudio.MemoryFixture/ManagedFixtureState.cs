namespace TrainerStudio.MemoryFixture;

public static class ManagedFixtureState
{
    public static int Money = 100;
    public static Player? Current = new();
    public static BasePlayer Polymorphic = new Player { Health = 300 };
    public static BasePlayer BaseOnly = new();
    public static BasePlayer[] Party = [new Player()];
    public static readonly Player ReadonlyReference = new();
    public static readonly PlayerStats ReadonlyStats = new() { Oxygen = 75 };
    public static VisibilityMode Visibility = VisibilityMode.Opaque;
    public static ulong Wide = ulong.MaxValue - 2;
    public static int[] Numbers = [10, 20, 30];
    public static bool[] Switches = [false, true];
    public static VisibilityMode[] Modes = [VisibilityMode.Opaque, VisibilityMode.None];
    public static PlayerStats[] StatsArray = [new() { Oxygen = 65 }];
    public static List<PlayerStats> StatsList = [new() { Oxygen = 55 }];
    public static List<int> NumberList = [40, 50, 60];
    public static InventoryItem?[] Items = [new(1, "alpha", 10), null, new(2, "beta", 20)];
    public static List<InventoryItem> Inventory = [new(1, "alpha", 10), new(2, "beta", 20)];
    public static List<JournalEntry?> Journal = [new("intro", "Read the map"), null];
    public static JournalEntry[] Notices = [new("notice", "Find the key")];
    public static void ReorderInventory()
    {
        Inventory = [new(2, "beta", 22), new(1, "alpha", 11)];
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }
    public static void Initialize() { _ = Current!.Health; _ = ReadonlyReference.Health; _ = ReadonlyStats.Oxygen; _ = Visibility; }
    public static void Replace()
    {
        Current = new Player { Health = 250, GodMode = false, Stats = new() { Oxygen = 45, Position = new() { X = 12.5 } } };
        var garbage = new object[10000]; for (int i = 0; i < garbage.Length; i++) garbage[i] = new byte[32];
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.KeepAlive(garbage);
    }
}
public class BasePlayer { public int Health = 80; }
public sealed class Player : BasePlayer
{
    public new int Health = 100;
    public bool GodMode;
    public VisibilityMode Mode = VisibilityMode.Opaque;
    public DayOfWeek Day = DayOfWeek.Wednesday;
    public PlayerStats Stats = new() { Oxygen = 90, Position = new() { X = 1.5 } };
    public readonly int ReadonlyCount = 7;
}
public struct PlayerStats { public float Oxygen; public Position Position; }
public struct Position { public double X; }
public enum VisibilityMode : short { None, Translucent, Opaque }
public sealed class JournalEntry(string key, string description)
{
    public readonly string Key = key;
    public readonly string Description = description;
}
public sealed class InventoryItem(int id, string key, int amount)
{
    public readonly int Id = id;
    public readonly string Key = key;
    public int Amount = amount;
    public readonly int ReadOnlyAmount = amount;
}
