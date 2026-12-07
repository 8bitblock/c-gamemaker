using System.Text.Json;

namespace Barotrauma
{

internal static class Program
{
    internal static long Heartbeat;
    private static void Main()
    {
        Character.controlled = new Character("Fixture Diver");
        GameMain.gameSession = new GameSession { GameMode = new SinglePlayerCampaign() };
        GameMain.LightManager = new Lights.LightManager();
        var heartbeat = new Thread(() => { while (true) { Interlocked.Increment(ref Heartbeat); Thread.Sleep(10); } }) { IsBackground = true };
        heartbeat.Start();
        Console.WriteLine("READY");
        while (Console.ReadLine() is { } command)
        {
            switch (command)
            {
                case "exit": return;
                case "multiplayer": GameMain.Client = new object(); break;
                case "singleplayer": GameMain.Client = null; break;
                case "clear": Character.controlled = null; break;
                case "replace":
                    Character.controlled = new Character("Replacement Diver");
                    GC.Collect(2, GCCollectionMode.Forced, true, true);
                    break;
                case "replaceworld":
                    ((CampaignMode)GameMain.gameSession.GameMode).Bank = new Wallet(4321);
                    GameMain.LightManager = new Lights.LightManager { LosMode = LosMode.Opaque, LightingEnabled = false };
                    GC.Collect(2, GCCollectionMode.Forced, true, true);
                    break;
                case "nocampaign": GameMain.gameSession.GameMode = new GameMode(); break;
                case "campaign": GameMain.gameSession.GameMode = new SinglePlayerCampaign(); break;
                case "nobank": ((CampaignMode)GameMain.gameSession.GameMode).Bank = null; break;
                case "bank": ((CampaignMode)GameMain.gameSession.GameMode).Bank = new Wallet(); break;
                case "capmoney": ((CampaignMode)GameMain.gameSession.GameMode).Bank = new Wallet(int.MaxValue / 2 - 5); break;
                case "invalidmoney": ((CampaignMode)GameMain.gameSession.GameMode).Bank = new Wallet(-1); break;
                case "nolights": GameMain.LightManager = null; break;
                case "lights": GameMain.LightManager = new Lights.LightManager(); break;
                case "invalidvisibility": GameMain.LightManager!.LosMode = (LosMode)99; break;
                case "flags":
                    DebugConsole.CheatsEnabled = true;
                    AchievementManager.CheatsEnabled = true;
                    ((CampaignMode)GameMain.gameSession.GameMode).CheatsEnabled = true;
                    break;
            }
            var character = Character.controlled;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                command, heartbeat = Interlocked.Read(ref Heartbeat), name = character?.info.Name,
                godMode = character?.GodMode, oxygenStrength = character?.CharacterHealth.oxygenLowAffliction._strength,
                dirty = character?.CharacterHealth.oxygenLowAffliction.activeEffectDirty,
                console = DebugConsole.CheatsEnabled, achievement = AchievementManager.CheatsEnabled,
                campaign = (GameMain.gameSession.GameMode as CampaignMode)?.CheatsEnabled,
                money = (GameMain.gameSession.GameMode as CampaignMode)?.Bank?.Balance,
                visibility = (int?)GameMain.LightManager?.LosMode,
                lighting = GameMain.LightManager?.LightingEnabled
            }));
        }
    }
}

internal sealed class Character(string name)
{
    internal static Character? controlled;
    internal CharacterInfo info = new() { Name = name };
    public CharacterHealth CharacterHealth { get; private set; } = new();
    public bool GodMode = false;
}
internal sealed class CharacterInfo { public string Name = ""; }
internal sealed class CharacterHealth
{
    public bool Unkillable = false;
    internal Affliction oxygenLowAffliction = new DerivedAffliction();
}
internal class Affliction
{
    internal float _strength = 37.5f;
    internal bool activeEffectDirty = false;
}
internal sealed class DerivedAffliction : Affliction;
internal static class GameMain
{
    public static object? Client;
    internal static GameSession gameSession = null!;
    public static Lights.LightManager? LightManager;
}
internal sealed class GameSession { public GameMode GameMode = null!; }
internal class GameMode;
internal class CampaignMode : GameMode
{
    public bool CheatsEnabled = false;
    public Wallet? Bank = new();
}
internal class Wallet(int initial = 8500)
{
    private int balance = initial;
    internal int Balance => balance;
}
internal sealed class SinglePlayerCampaign : CampaignMode;
internal static class DebugConsole { public static bool CheatsEnabled; }
internal static class AchievementManager { public static bool CheatsEnabled; }
internal enum LosMode { None, Transparent, Opaque }
}

namespace Barotrauma.Lights
{
internal sealed class LightManager
{
    public LosMode LosMode = LosMode.Transparent;
    public bool LightingEnabled = true;
}
}
