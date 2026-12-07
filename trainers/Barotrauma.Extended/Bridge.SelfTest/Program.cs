using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Barotrauma;
using Barotrauma.Extended;

using var game = new SyntheticGame();
using var process = Process.GetCurrentProcess();
var dispatcher = new GameDispatcher(() => typeof(GameMain).Assembly);
var server = new BridgeServer(dispatcher);
int checks = 0;
BridgeRequest Request(string action, bool? enabled = null, int? amount = null, string? item = null, int count = 1) => new()
{
    ProcessId = process.Id, ProcessStartTimeUtcTicks = process.StartTime.ToUniversalTime().Ticks,
    DeadlineUtcTicks = DateTime.UtcNow.AddSeconds(5).Ticks, Action = action, Enabled = enabled, Amount = amount, ItemIdentifier = item, Count = count
};
async Task<BridgeResponse> Action(string action, bool? enabled = null, int? amount = null, string? item = null, int count = 1)
{
    var response = await server.HandleAsync(Request(action, enabled, amount, item, count));
    Check(response.Success && response.CheatFlagsUnchanged, action + " succeeds without changing cheat flags: " + response.Message);
    return response;
}
void Check(bool condition, string message) { if (!condition) throw new Exception("FAIL: " + message); checks++; Console.WriteLine("PASS: " + message); }
async Task Reject(BridgeRequest request, string reason)
{
    var response = await server.HandleAsync(request); Check(!response.Success, reason + ": " + response.Message);
}

var inspection = await Action("inspect"); Check(inspection.Values["character"] == "Synthetic Diver" && inspection.Values["godMode"] == "False", "inspect reports standardized values");
var catalog = await Action("catalog"); Check(catalog.Items.Count == 2 && catalog.Items[0].Identifier.Length > 0, "catalog includes exact IDs and readable names");
GameMain.Instance.HasLoaded = false; await Reject(Request("catalog"), "catalog does not initialize game item types while content is loading"); GameMain.Instance.HasLoaded = true;
await Action("setGodMode", true); Check(Character.controlled!.GodMode, "God mode ON reaches the current character");
await Action("setGodMode", false); Check(!Character.controlled.GodMode, "God mode OFF reaches the current character");
await Action("setUnkillable", true); Check(Character.controlled.CharacterHealth.Unkillable, "Unkillable toggle is independent");
await Action("setUnkillable", false);
await Action("setVisibility", true); Check(GameMain.LightManager.LosMode == LosMode.None, "visibility ON uses no occlusion");
var normalVisibility = await Action("setVisibility", false);
Check(GameMain.LightManager.LosMode == LosMode.Transparent && normalVisibility.Values["visibility"] == "Transparent", "visibility OFF restores the game's named Transparent mode");
await Action("restoreOxygen"); Check(Character.controlled.CharacterHealth.OxygenAmount == 100, "oxygen uses the affliction setter");
Character.controlled.CharacterHealth.oxygenLowAffliction.Strength = 65;
await Action("setGodMode", true); await Action("restoreOxygen");
Check(Character.controlled.GodMode && Character.controlled.CharacterHealth.oxygenLowAffliction.Strength == 0, "oxygen restore changes the stored value while preserving God mode");
await Action("setGodMode", false); Check(Character.controlled.CharacterHealth.OxygenAmount == 100, "restored oxygen persists when God mode is turned off");
Character.controlled.CharacterHealth.oxygenLowAffliction.Strength = 65;
await Action("setUnkillable", true); await Action("restoreOxygen");
Check(Character.controlled.CharacterHealth.Unkillable && Character.controlled.CharacterHealth.oxygenLowAffliction.Strength == 0, "oxygen restore changes the stored value while preserving Unkillable");
await Action("setUnkillable", false); Check(Character.controlled.CharacterHealth.OxygenAmount == 100, "restored oxygen persists when Unkillable is turned off");
await Action("clearStun"); Check(Character.controlled.CharacterHealth.Stun == 0, "stun cleared through affliction setter");
await Action("heal"); Check(Character.controlled.CharacterHealth.HealCalls == 1 && Character.controlled.CharacterHealth.Vitality == 100, "heal calls the game healing method");
Character.controlled.CharacterHealth.oxygenLowAffliction.Strength = 70;
Character.controlled.CharacterHealth.stunAffliction.Strength = 20;
await Action("setGodMode", true);
var recovered = await Action("emergencyRecovery");
Check(Character.controlled.CharacterHealth.HealCalls == 2 && Character.controlled.CharacterHealth.oxygenLowAffliction.Strength == 0 &&
    Character.controlled.CharacterHealth.Stun == 0 && recovered.Values["vitality"] == "100" && recovered.Values["oxygen"] == "100" && recovered.Values["stun"] == "0",
    "emergency recovery invokes healing and resets stored oxygen and stun in one dispatch");
Check(Character.controlled.GodMode && !Character.controlled.CharacterHealth.Unkillable, "emergency recovery preserves protection toggles");
await Action("setGodMode", false);
await Action("addMoney", amount: 50); Check(GameMain.GameSession!.Campaign.Bank.Balance == 150 && GameMain.GameSession.Campaign.Bank.Notifications == 1, "money uses wallet notification method");

var inventory = Character.controlled.Inventory;
var gun = inventory.Items[0]; var magazine = gun.OwnInventories[0].Items[0]; var loose = gun.OwnInventories[0].Items[1]; var box = inventory.Items[1]; var tool = inventory.Items[2];
var held = await Action("refillHeld");
Check(held.AffectedCount == 1 && magazine.Condition == 100 && magazine.IsFullCondition && magazine.ConditionPercentage == 100 && magazine.SetterCalls == 1, "held ammo uses real condition setter and cached values");
Check(loose.Condition == 25 && loose.SetterCalls == 0 && box.Condition == 40 && tool.Condition == 50, "held refill does not mutate loose rounds, other ammo or tools");
Check(loose.Tags.Contains("handheldammo") && loose.OwnInventories.Length == 0 && magazine.OwnInventories.Single().Items.Count == 0,
    "real loose-round tags are excluded while an empty magazine inventory remains refillable");
var ammo = await Action("refillInventory"); Check(ammo.AffectedCount == 1 && box.Condition == 100 && tool.Condition == 50, "inventory ammo refill excludes other equipment");
var repair = await Action("repairInventory"); Check(repair.AffectedCount == 3 && gun.Condition == 100 && loose.Condition == 100 && tool.Condition == 100, "repair uses setters for existing inventory equipment");
gun.Condition = 50; magazine.Condition = 20; loose.Condition = 25; box.Condition = 40; tool.Condition = 50;
var repairHeld = await Action("repairHeld");
Check(repairHeld.AffectedCount == 3 && gun.Condition == 100 && magazine.Condition == 100 && loose.Condition == 100,
    "held repair restores the held item and its nested contents");
Check(box.Condition == 40 && tool.Condition == 50, "held repair leaves unheld inventory items unchanged");
await Action("spawnItem", item: "revolverround", count: 3);
Check(Entity.Spawner.Queue.Count == 3 && Entity.Spawner.Queue.All(item => ReferenceEquals(item.Inventory, inventory) && !item.AllowFull), "spawn uses bounded real queue and refuses overflow placement");
var spawnedRadio = new Item("radio", "Radio", "radio", 100); inventory.Add(spawnedRadio);
var wifi = new Barotrauma.Items.Components.WifiComponent(); spawnedRadio.Components.Add(wifi);
await Task.Run(() => CrossThread.RequestExecutionOnMainThread(() => Entity.Spawner.Queue[0].Callback!(spawnedRadio)));
Check(wifi.TeamID == Character.controlled.TeamID, "spawn completion assigns the owning character's radio team on the game thread");

var once = Request("addMoney", amount: 7); var first = await server.HandleAsync(once); var replay = await server.HandleAsync(once);
Check(first == replay && GameMain.GameSession.Campaign.Bank.Balance == 157, "repeated request ID returns cached result without duplicate mutation");
await Reject(once with { Amount = 99 }, "a request ID cannot change contents");
await Reject(Request("spawnItem", item: "missing"), "unknown spawn identifier rejected");
await Reject(Request("spawnItem", item: "revolverround", count: 21), "spawn count bounded");
inventory.Fits = false; await Reject(Request("spawnItem", item: "revolverround"), "full inventory rejected before enqueue"); inventory.Fits = true;
Check(Entity.Spawner.Queue.Count == 3, "invalid spawn requests never enqueue");
await Reject(Request("setGodMode"), "toggle requires explicit state");
await Reject(Request("runArbitraryCode"), "unrecognized actions rejected");
await Reject(Request("addMoney", amount: int.MaxValue), "oversized money rejected");
await Reject(Request("setGodMode", true) with { ProcessId = process.Id + 1 }, "wrong target PID rejected");
await Reject(Request("setGodMode", true) with { ProcessStartTimeUtcTicks = 1 }, "reused PID with different start time rejected");
await Reject(Request("setGodMode", true) with { DeadlineUtcTicks = DateTime.UtcNow.AddSeconds(-1).Ticks }, "expired request rejected before dispatch");
Check(!Character.controlled.GodMode, "invalid requests preserve target state");
magazine.Condition = 20; tool.Condition = float.NaN;
int previousCalls = magazine.SetterCalls;
await Reject(Request("repairInventory"), "invalid condition is rejected during preflight");
Check(magazine.SetterCalls == previousCalls && magazine.Condition == 20, "inventory validation finishes before any item is changed");
tool.Condition = 50;
var oldParent = magazine.ParentInventory; magazine.ParentInventory = inventory;
await Reject(Request("refillHeld"), "a contained item with a mismatched parent is rejected"); magazine.ParentInventory = oldParent;

GameMain.NetworkMember = new object();
await Reject(Request("setGodMode", true), "multiplayer mutation rejected");
await Reject(Request("emergencyRecovery"), "multiplayer emergency recovery rejected");
await Reject(Request("repairHeld"), "multiplayer held-equipment repair rejected");
await Action("catalog"); GameMain.NetworkMember = null;
Screen.Selected = new object(); await Reject(Request("repairInventory"), "menu writes rejected"); await Action("catalog"); Screen.Selected = GameMain.GameScreen;
Character.controlled.IsDead = true;
await Reject(Request("heal"), "dead character is not accidentally revived");
await Reject(Request("emergencyRecovery"), "emergency recovery cannot revive a dead character");
Character.controlled.IsDead = false;
DebugConsole.CheatsEnabled = AchievementManager.CheatsEnabled = GameMain.GameSession.Campaign.CheatsEnabled = true;
await Action("setGodMode", true); Check(DebugConsole.CheatsEnabled && AchievementManager.CheatsEnabled && GameMain.GameSession.Campaign.CheatsEnabled, "pre-existing true cheat flags remain unchanged");
await Action("setGodMode", false);

game.Processing.Reset(); await Task.Delay(30);
var delayed = await server.HandleAsync(Request("setGodMode", true) with { DeadlineUtcTicks = DateTime.UtcNow.AddMilliseconds(150).Ticks });
Check(!delayed.Success && !Character.controlled.GodMode, "queued request times out without a mutation");
game.Processing.Set(); await Task.Delay(100);
Check(!Character.controlled.GodMode, "expired main-thread callback cannot mutate later");
await Action("inspect");

using var cancellation = new CancellationTokenSource();
var run = server.RunAsync(cancellation.Token);
try
{
    using var pipe = new NamedPipeClientStream(".", server.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    await pipe.ConnectAsync(2000);
    using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
    using var reader = new StreamReader(pipe, leaveOpen: true);
    await writer.WriteLineAsync(JsonSerializer.Serialize(Request("catalog"), BridgeServer.Json));
    var response = JsonSerializer.Deserialize<BridgeResponse>((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)))!, BridgeServer.Json)!;
    Check(response.Success && response.ProcessId == process.Id && response.Items.Count == 2, "same-user named pipe protocol round trip");
}
finally { cancellation.Cancel(); try { await run; } catch (OperationCanceledException) { } }
Console.WriteLine($"PASS: {checks} checks; only synthetic game objects and an owned pipe were used.");
