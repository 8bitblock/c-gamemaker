using System.Collections.Concurrent;

namespace Barotrauma;

internal sealed class SyntheticGame : IDisposable
{
    internal readonly ManualResetEventSlim Processing = new(true);
    private readonly CancellationTokenSource stopped = new();
    internal SyntheticGame()
    {
        var ready = new ManualResetEventSlim();
        GameMain.MainThread = new Thread(() =>
        {
            ready.Set();
            while (!stopped.IsCancellationRequested)
            {
                Processing.Wait();
                CrossThread.ProcessTasks();
                Thread.Sleep(5);
            }
        }) { IsBackground = true };
        GameMain.MainThread.Start(); ready.Wait();
    }
    public void Dispose() { stopped.Cancel(); Processing.Set(); GameMain.MainThread.Join(2000); stopped.Dispose(); Processing.Dispose(); }
}

public static class CrossThread
{
    public delegate void TaskDelegate();
    private static readonly ConcurrentQueue<(TaskDelegate Callback, ManualResetEventSlim Done)> pending = new();
    public static void RequestExecutionOnMainThread(TaskDelegate callback)
    {
        if (Thread.CurrentThread == GameMain.MainThread) { callback(); return; }
        using var done = new ManualResetEventSlim(); pending.Enqueue((callback, done)); done.Wait();
    }
    public static void ProcessTasks() { while (pending.TryDequeue(out var item)) { item.Callback(); item.Done.Set(); } }
}
internal static class GameMain
{
    public static GameInstance Instance { get; } = new();
    public static Thread MainThread { get; set; } = null!;
    public static object? NetworkMember { get; set; }
    public static GameSession? GameSession { get; set; } = new();
    public static object GameScreen { get; } = new();
    public static LightManager LightManager = new();
}
internal sealed class GameInstance { public bool HasLoaded { get; set; } = true; }
internal static class Screen { public static object Selected = GameMain.GameScreen; }
internal sealed class GameSession { public SinglePlayerCampaign Campaign { get; set; } = new(); }
internal sealed class SinglePlayerCampaign { public Wallet Bank = new(); public bool CheatsEnabled; }
internal sealed class Wallet
{
    public int Balance { get; private set; } = 100;
    public int Notifications;
    public void Give(int amount) { Balance += amount; Notifications++; }
}
internal static class DebugConsole { public static bool CheatsEnabled; }
internal static class AchievementManager { public static bool CheatsEnabled; }
internal enum LosMode { None, Transparent, Opaque }
internal sealed class LightManager { public LosMode LosMode = LosMode.Transparent; }
internal class Entity { public static EntitySpawner Spawner = new(); public bool Removed { get; set; } }
internal sealed class Character : Entity
{
    public static Character? controlled = new();
    public string Name => "Synthetic Diver";
    public bool IsDead { get; set; }
    public bool GodMode = false;
    public int TeamID => 1;
    public CharacterHealth CharacterHealth { get; }
    public Inventory Inventory { get; }
    public IEnumerable<Item> HeldItems => Inventory.AllItems.Take(1);
    public Character()
    {
        CharacterHealth = new(this);
        Inventory = new(this);
        var gun = new Item("weapon", "Weapon", "weapon", 50); gun.OwnInventories = [new(gun)];
        var magazine = new Item("smgmagazine", "SMG magazine", "handheldammo", 20); magazine.OwnInventories = [new(magazine)];
        gun.OwnInventories[0].Add(magazine);
        gun.OwnInventories[0].Add(new("revolverround", "Revolver round", "revolverammo,handheldammo,pistolammoitem", 25));
        var box = new Item("coilgunammobox", "Coilgun ammo box", "ammobox", 40); box.OwnInventories = [new(box)];
        Inventory.Add(gun); Inventory.Add(box);
        Inventory.Add(new("tool", "Tool", "tool", 50));
    }
}
internal sealed class CharacterHealth(Character character)
{
    public bool Unkillable = false;
    public Affliction oxygenLowAffliction = new() { Strength = 70 };
    public float OxygenAmount
    {
        get => character.GodMode || Unkillable ? 100 : 100 - oxygenLowAffliction.Strength;
        set { if (!character.GodMode && !Unkillable) oxygenLowAffliction.Strength = Math.Clamp(100 - value, 0, 200); }
    }
    public float Vitality { get; private set; } = 45;
    public float MaxVitality => 100;
    public Affliction stunAffliction = new() { Strength = 10 };
    public float Stun => stunAffliction.Strength;
    public float BloodlossAmount => 15;
    public int HealCalls;
    public void RemoveNegativeAfflictions() { Vitality = 100; HealCalls++; }
}
internal sealed class Affliction { public float Strength { get; set; } }
internal sealed class ItemPrefab(string identifier, string name, string tags)
{
    public static readonly List<ItemPrefab> Prefabs = [new("smgmagazine", "SMG magazine", "handheldammo"), new("revolverround", "Revolver round", "pistolammo")];
    public string Identifier => identifier;
    public string Name => name;
    public string Category => "Equipment";
    public string[] Tags => tags.Split(',');
}
internal sealed class Item(string identifier, string name, string tags, float initial) : Entity
{
    public string Identifier => identifier;
    public string Name => name;
    public string Tags => tags;
    public bool Indestructible { get; set; }
    public Inventory[] OwnInventories = [];
    public Inventory? ParentInventory;
    public readonly List<object> Components = [];
    public int SetterCalls;
    public float ConditionPercentage { get; private set; } = initial;
    public bool IsFullCondition { get; private set; }
    public float MaxCondition => 100;
    private float condition = initial;
    public float Condition { get => condition; set { condition = Math.Clamp(value, 0, MaxCondition); ConditionPercentage = condition; IsFullCondition = condition == MaxCondition; SetterCalls++; } }
}
internal sealed class Inventory(object owner)
{
    public object Owner => owner;
    public readonly List<Item> Items = [];
    public IEnumerable<Item> AllItems => Items;
    public bool Fits = true;
    public bool CanProbablyBePut(ItemPrefab itemPrefab, float? condition = null, int? quality = null) => Fits;
    public void Add(Item item) { Items.Add(item); item.ParentInventory = this; }
}
internal enum InvSlotType { None }
internal sealed class EntitySpawner
{
    public readonly List<(ItemPrefab Prefab, Inventory Inventory, bool AllowFull, Action<Item>? Callback)> Queue = [];
    public void AddItemToSpawnQueue(ItemPrefab prefab, Inventory inventory, float? condition = null, int? quality = null, Action<Item>? onSpawned = null, bool spawnIfInventoryFull = true, bool ignoreLimbSlots = false, InvSlotType slot = InvSlotType.None)
        => Queue.Add((prefab, inventory, spawnIfInventoryFull, onSpawned));
}
