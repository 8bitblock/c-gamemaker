using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;

// Test-only startup observer, built separately against the client and dedicated server.
// Commands execute between game frames. The launcher controls run through the shipped worker.
public sealed class Fixture : AppDomainManager
{
    private static Vector2 aimPoint;

    private static void Aim()
    {
        Main.mouseX = Terraria.GameInput.PlayerInput.MouseX = (int)(aimPoint.X - Main.screenPosition.X);
        Main.mouseY = Terraria.GameInput.PlayerInput.MouseY = (int)(aimPoint.Y - Main.screenPosition.Y);
    }

    private static void AimBeforeDraw(GameTime unused) { Aim(); }

    public override void InitializeNewDomain(AppDomainSetup setup)
    {
        if (AppDomain.CurrentDomain.IsDefaultAppDomain())
            new Thread(Observe) { IsBackground = true }.Start();
    }

    private static void Observe()
    {
        string folder = AppDomain.CurrentDomain.BaseDirectory;
        bool server = Path.GetFileName(Process.GetCurrentProcess().MainModule.FileName) == "TerrariaServer.exe";
        string reply = Path.Combine(folder, "reply.json");
        try
        {
            // Let the game's normal entry point select the isolated save directory before touching Main.
            Assembly game;
            using (var process = Process.GetCurrentProcess())
            {
                while (true)
                {
                    process.Refresh();
                    game = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a =>
                        a.GetName().Name == (server ? "TerrariaServer" : "Terraria"));
                    if (game != null && game.GetType("Terraria.Program").GetField("SavePath").GetValue(null) != null &&
                        (server || process.MainWindowHandle != IntPtr.Zero)) break;
                    Thread.Sleep(100);
                }
            }
            var queue = (Action<Action>)Delegate.CreateDelegate(typeof(Action<Action>),
                game.GetType("Terraria.Main").GetMethod("QueueMainThreadAction"));
            string request = Path.Combine(folder, "request.txt");
            while (true)
            {
                if (!File.Exists(request)) { Thread.Sleep(20); continue; }
                string[] command;
                try
                {
                    command = File.ReadAllText(request).Split('|');
                    File.Delete(request);
                }
                catch (IOException error)
                {
                    // Windows can briefly retain a sharing lock after the producer renames its request.
                    int code = error.HResult & 0xffff;
                    if (code != 32 && code != 33) throw;
                    Thread.Sleep(20);
                    continue;
                }
                queue(delegate
                {
                    string result;
                    try { result = new JavaScriptSerializer().Serialize(Execute(command)); }
                    catch (Exception error) { result = new JavaScriptSerializer().Serialize(new { error = error.ToString() }); }
                    File.WriteAllText(reply + ".tmp", result);
                    File.Move(reply + ".tmp", reply);
                });
            }
        }
        catch (Exception error) { File.WriteAllText(Path.Combine(folder, "observer-error.txt"), error.ToString()); }
    }

    private static object Execute(string[] command)
    {
        if (command[0] == "join" || command[0] == "single-player")
        {
            bool singlePlayer = command[0] == "single-player";
            var loaded = typeof(Main).GetField("IsEngineLoaded", BindingFlags.Static | BindingFlags.NonPublic);
            if (!(bool)loaded.GetValue(null) || (!singlePlayer && (!Main.autoJoin || !Main.menuMultiplayer)))
                return new { selected = false };
            var copy = Path.Combine(Terraria.Program.SavePath, "Players", "test.plr");
            if (!File.Exists(copy)) throw new FileNotFoundException("The client did not select the fixture save directory.", copy);
            var data = Player.GetFileData(copy, false);
            data.Player.name = "TrainerCheck";
            Main.SelectPlayer(data);
            if (singlePlayer)
            {
                Main.instance.SetWorld(Path.Combine(Terraria.Program.SavePath, "Worlds", "test.wld"), false);
                WorldGen.playWorld();
                Main.menuMode = 10;
            }
            return new { selected = true, data.Player.name };
        }

        bool server = Main.netMode == 2;
        var p = server ? Main.player.FirstOrDefault(v => v != null && v.active && v.name == "TrainerCheck") : Main.LocalPlayer;
        if (p == null || p.name != "TrainerCheck" || !p.active || Main.gameMenu)
            return new { ready = false, mode = Main.netMode, menu = Main.menuMode, status = Main.statusText };

        switch (command[0])
        {
            case "prepare":
                foreach (var item in p.armor) item.TurnToAir();
                p.armor[3].SetDefaults(4978); // Fledgling Wings.
                foreach (var item in p.inventory) item.TurnToAir();
                p.statLifeMax = 180;
                p.statManaMax = 100;
                break;
            case "drain":
                p.statLife = 55;
                p.lifeRegenTime = 0;
                p.lifeRegenCount = 0;
                p.statMana = 3;
                p.manaRegenDelay = 3000;
                p.manaRegenCount = 0;
                break;
            case "damage":
                p.immune = false;
                p.immuneTime = 0;
                int initial = p.statLife;
                double hit = p.Hurt(PlayerDeathReason.ByOther(0), 24, 0);
                return new { hit, lost = initial - p.statLife };
            case "seed":
                int x = int.Parse(command[1]), y = int.Parse(command[2]);
                var tile = Main.tile[x, y];
                tile.active(true);
                tile.type = 0; // A dirt block in the disposable world.
                tile.frameX = tile.frameY = 0;
                WorldGen.SquareTileFrame(x, y);
                NetMessage.SendTileSquare(-1, x, y, 1);
                return new { present = tile.active() };
            case "tile":
                return new { present = Main.tile[int.Parse(command[1]), int.Parse(command[2])].active() };
            case "cursor":
                var cursor = Main.MouseWorld;
                return new { x = cursor.X, y = cursor.Y,
                    blocked = Collision.SolidCollision(cursor - p.Size * 0.5f, p.width, p.height) };
            case "aim":
                aimPoint = new Vector2(int.Parse(command[1]), int.Parse(command[2]));
                Main.OnTickForInternalCodeOnly += Aim;
                Main.OnPreDraw += AimBeforeDraw;
                Aim();
                break;
            case "release-aim":
                Main.OnTickForInternalCodeOnly -= Aim;
                Main.OnPreDraw -= AimBeforeDraw;
                break;
            case "clear-space":
                int centerX = int.Parse(command[1]), centerY = int.Parse(command[2]);
                if (!WorldGen.InWorld(centerX, centerY, 8)) throw new ArgumentOutOfRangeException("cursor");
                for (int dx = -3; dx <= 3; dx++)
                    for (int dy = -4; dy <= 3; dy++)
                        Main.tile[centerX + dx, centerY + dy].active(false);
                NetMessage.SendTileSquare(-1, centerX, centerY, 10);
                break;
            case "mine":
                return TryMining(p, int.Parse(command[1]), int.Parse(command[2]));
            case "jump":
                var jumpInput = Terraria.GameInput.PlayerInput.Triggers.Current;
                bool jumpBefore = jumpInput.Jump;
                try
                {
                    p.position.Y -= 48;
                    p.velocity.Y = 2f;
                    jumpInput.Jump = p.releaseJump = true;
                    p.jump = 0;
                    // Run the normal update so Terraria applies equipment and expires spent jump charges.
                    p.Update(p.whoAmI);
                    return new { velocity = p.velocity.Y, cloud = p.hasJumpOption_Cloud };
                }
                finally { jumpInput.Jump = jumpBefore; }
            case "remove-wings":
                p.armor[3].TurnToAir();
                break;
            case "abilities":
                return new {
                    p.moveSpeed, p.jumpSpeedBoost, p.noFallDmg, p.gravControl,
                    p.gills, p.lavaImmune, p.fireWalk, p.waterWalk,
                    itemReach = p.GetItemGrabRange(new Item(1)), coinReach = p.GetItemGrabRange(new Item(73))
                };
            case "dash":
                p.dashDelay = p.dashTime = 0;
                p.velocity.X = 0;
                p.direction = 1;
                p.controlRight = p.releaseRight = p.controlDash = p.releaseDash = true;
                p.DashMovement();
                p.controlRight = p.controlDash = false;
                return new { p.dashType, speed = p.velocity.X };
            case "flight":
                var buttons = Terraria.GameInput.PlayerInput.Triggers.Current;
                bool originalJump = buttons.Jump;
                try
                {
                    p.position.Y -= 32;
                    p.velocity.Y = 0.15f;
                    p.wingTime = p.jump = 0;
                    buttons.Jump = true;
                    p.releaseJump = false;
                    p.Update(p.whoAmI);
                    return new { p.wingsLogic, p.wingTimeMax, p.wingTime, velocity = p.velocity.Y };
                }
                finally { buttons.Jump = originalJump; }
            case "sample": break;
            default: throw new ArgumentException("Unknown fixture command " + command[0]);
        }
        return new {
            ready = true, mode = Main.netMode, p.name, p.whoAmI, p.dead,
            connected = server ? Netplay.Clients[p.whoAmI].State : Main.netMode == 1 ? Netplay.Connection.State : 0,
            x = p.Center.X, y = p.Center.Y, life = p.statLife, lifeMax = p.statLifeMax2,
            mana = p.statMana, manaMax = p.statManaMax2, p.pickSpeed, day = Main.dayTime, time = Main.time,
            baseLife = p.statLifeMax, baseMana = p.statManaMax, loadout = p.CurrentLoadoutIndex + 1,
            stars = p.inventory.Where(i => i.type == 75).Sum(i => i.stack),
            copper = p.inventory.Where(i => i.type >= 71 && i.type <= 74)
                .Sum(i => (long)i.stack * (i.type == 71 ? 1 : i.type == 72 ? 100 : i.type == 73 ? 10000 : 1000000)),
            miningBuff = Array.IndexOf(p.buffType, 104) >= 0,
            returnPoint = p.PotionOfReturnOriginalUsePosition.ToString(), homePortal = p.PotionOfReturnHomePosition.ToString()
        };
    }

    private static object TryMining(Player p, int x, int y)
    {
        var pick = new Item();
        pick.SetDefaults(122); // Molten Pickaxe, zero added reach.
        int oldX = Player.tileTargetX, oldY = Player.tileTargetY, oldTool = p.toolTime, oldAnimation = p.itemAnimation;
        bool oldUse = p.controlUseItem;
        try
        {
            Player.tileTargetX = x;
            Player.tileTargetY = y;
            p.toolTime = p.itemTime = 0;
            p.itemAnimation = 12;
            p.controlUseItem = true;
            bool present = Main.tile[x, y].active(), inRange = p.IsTargetTileInItemRange(pick);
            var use = typeof(Player).GetMethod("ItemCheck_UseMiningTools", BindingFlags.Instance | BindingFlags.NonPublic);
            use.Invoke(p, new object[] { pick });
            return new { present, inRange, delay = p.itemTime, normalDelay = pick.useTime, after = Main.tile[x, y].active() };
        }
        finally
        {
            Player.tileTargetX = oldX;
            Player.tileTargetY = oldY;
            p.toolTime = oldTool;
            p.itemAnimation = oldAnimation;
            p.controlUseItem = oldUse;
        }
    }
}
