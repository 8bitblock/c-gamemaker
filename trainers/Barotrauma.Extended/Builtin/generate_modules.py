"""Build editable Maker modules against Maker's generated Barotrauma helper.

This writes source files only. It does not attach, execute, install, or publish.
"""
import json
import os
from pathlib import Path

ROOT = Path(__file__).resolve().parent
# Maker's maker.helper result for the Barotrauma project; override to use another generation.
SNAPSHOT = Path(os.environ.get("BAROTRAUMA_HELPER_SNAPSHOT",
    ROOT.parents[2] / "artifacts/game-trainer-consolidation-20261031/barotrauma-helper.json"))
helper = json.loads(SNAPSHOT.read_text(encoding="utf-8-sig"))["helper"]
HEADER = f'''#r "trainer-helper:{helper["artifactId"]}"
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
Cancellation.ThrowIfCancellationRequested();
var game = new BarotraumaExpeditionWorkshopGame(Api);
'''

DIRECT = '''// Generated scalar fields use Maker's attached process resolver.
var me = game.Player;
if (me.IsRemotePlayer || me.isDead || !me.enabled)
    throw new InvalidOperationException("Select a living local character in a single-player round first.");
'''

RUNTIME = '''// Requires Maker's compatible game-thread helper runtime. No custom bridge is used.
// Fail before writes if a runtime or single-player round is unavailable.
if (game.Types.GameMain.get_NetworkMember() != null)
    throw new InvalidOperationException("This module requires local single-player.");
var session = game.Types.GameMain.get_GameSession();
if (session == null || !session.get_IsRunning2() || session.get_RoundEnding2())
    throw new InvalidOperationException("Load an active single-player round first.");
var me = game.Types.Character.get_Controlled();
if (me == null || me.get_Removed2() || me.get_IsDead())
    throw new InvalidOperationException("Select a living character first.");
Cancellation.ThrowIfCancellationRequested();
'''

INVENTORY = '''// Only the first item in each slot is exposed by the generated GetItemAt API.
// Walk contained inventories, bound total work, validate first, then change condition.
var pending = new Stack<(BarotraumaExpeditionWorkshopItem Item, int Depth)>();
var changes = new List<(BarotraumaExpeditionWorkshopItem Item, float Maximum)>();
var visited = new HashSet<ushort>();
void AddInventory(BarotraumaExpeditionWorkshopInventory inventory, int depth)
{
    int capacity = inventory.get_Capacity();
    if (capacity < 0 || capacity > 256 || depth > 8)
        throw new InvalidOperationException("Inventory traversal limit reached; no items changed.");
    for (int slot = 0; slot < capacity; slot++)
    {
        Cancellation.ThrowIfCancellationRequested();
        var item = inventory.GetItemAt(slot);
        if (item != null) pending.Push((item, depth));
    }
}
'''

WALK = '''while (pending.Count != 0)
{
    Cancellation.ThrowIfCancellationRequested();
    var next = pending.Pop();
    if (next.Item.get_Removed2())
        throw new InvalidOperationException("An item was removed during inspection; no items changed.");
    // Two-handed items can occupy both slots. Each helper lookup returns a new wrapper.
    if (!visited.Add(next.Item.ID)) continue;
    if (visited.Count > 256 || next.Depth > 8)
        throw new InvalidOperationException("Inventory traversal limit reached; no items changed.");
    var inner = next.Item.get_OwnInventory();
    if (inner != null) AddInventory(inner, next.Depth + 1);
    if (ammoOnly)
    {
        if (inner == null) continue;
        var tags = next.Item.get_Tags().Split(',', StringSplitOptions.TrimEntries);
        if (!tags.Contains("handheldammo") && !tags.Contains("ammobox")) continue;
    }
    if (next.Item.get_Indestructible()) continue;
    float condition = next.Item.get_Condition(), maximum = next.Item.get_MaxCondition2();
    if (!float.IsFinite(condition) || !float.IsFinite(maximum) || maximum <= 0 ||
        maximum > 100000000 || condition < 0 || condition > maximum + 0.01f)
        throw new InvalidOperationException("An item has invalid condition values; no items changed.");
    if (condition < maximum) changes.Add((next.Item, maximum));
}
int changed = 0;
foreach (var change in changes)
{
    Cancellation.ThrowIfCancellationRequested();
    if (game.Types.GameMain.get_NetworkMember() != null || change.Item.get_Removed2() || !change.Item.IsOwnedBy(me))
        throw new InvalidOperationException("The target changed; earlier item repairs may already be applied.");
    float current = change.Item.get_Condition();
    if (!float.IsFinite(current) || change.Item.get_MaxCondition2() != change.Maximum)
        throw new InvalidOperationException("The item's condition or maximum changed unexpectedly; inspect before repeating.");
    if (current >= change.Maximum) continue;
    change.Item.set_Condition(change.Maximum);
    float after = change.Item.get_Condition();
    if (!float.IsFinite(after) || Math.Abs(after - change.Maximum) > 0.01f)
        throw new InvalidOperationException("The condition read-back did not match; earlier items may already be repaired.");
    changed++;
}
ReportState("barotrauma.itemsRestored", "Items restored", changed.ToString(CultureInfo.InvariantCulture));
Log(ammoOnly
    ? $"Refilled {changed} existing condition-based ammo containers. Spent loose projectiles are not created."
    : $"Repaired {changed} exposed inventory items through the game's condition setter.");
'''

SPECS = []

def add(key, name, description, body, *, runtime=True, disable=None, inputs="", timeout=60, hotkey=None):
    prefix = HEADER + inputs + (RUNTIME if runtime else DIRECT)
    script = f"modules/{key}.csx"
    (ROOT / script).write_text(prefix + body.strip() + "\n", encoding="utf-8")
    spec = dict(key=key, name=name, description=description, script=script,
                kind="ScriptToggle" if disable else "Script", requiresRuntime=runtime,
                timeoutSeconds=timeout)
    if hotkey:
        spec["hotkey"] = hotkey
    if disable:
        off = f"modules/{key}.off.csx"
        (ROOT / off).write_text(prefix + disable.strip() + "\n", encoding="utf-8")
        spec["disableScript"] = off
    SPECS.append(spec)


(ROOT / "modules").mkdir(parents=True, exist_ok=True)
add("inspect", "Inspect current character", "Read the current character's protection, oxygen and pressure, and whether the game's console cheats are enabled, using the attached generated helper.", '''
ReportState("barotrauma.godMode", "God mode", me.GodMode.ToString());
ReportState("barotrauma.oxygenAvailable", "Oxygen available", me.oxygenAvailable.ToString("0.#", CultureInfo.InvariantCulture));
ReportState("barotrauma.pressureTimer", "Pressure timer", me.PressureTimer.ToString(CultureInfo.InvariantCulture));
ReportState("barotrauma.attackCooldown", "Attack cooldown", me.attackCoolDown.ToString(CultureInfo.InvariantCulture));
ReportState("barotrauma.cheats", "Console cheats", game.Types.DebugConsole.CheatsEnabled ? "Enabled" : "Off");
Log("Read the attached character's generated scalar fields.");
''', runtime=False)
add("god-mode", "God mode — current character", "Set the current character's generated GodMode field. A living local character is required.", '''
me.GodMode = true;
ReportState("barotrauma.godMode", "God mode", me.GodMode.ToString());
''', runtime=False, disable='''
me.GodMode = false;
ReportState("barotrauma.godMode", "God mode", me.GodMode.ToString());
''')
add("unkillable", "Unkillable — current character", "Keep the current character alive using the game's Unkillable setter.", '''
me.set_Unkillable(true);
ReportState("barotrauma.unkillable", "Unkillable", me.get_Unkillable().ToString());
''', disable='''
me.set_Unkillable(false);
ReportState("barotrauma.unkillable", "Unkillable", me.get_Unkillable().ToString());
''')
add("heal", "Heal negative afflictions", "Clear negative afflictions while preserving beneficial and genetic effects; does not revive a corpse.", '''
var health = me.get_CharacterHealth2() ?? throw new InvalidOperationException("Character health is unavailable.");
health.RemoveNegativeAfflictions();
ReportState("barotrauma.vitality", "Vitality", health.get_Vitality().ToString(CultureInfo.InvariantCulture));
Log("Negative afflictions cleared for the captured character.");
''')
add("oxygen", "Restore character oxygen", "Clear the oxygen-low affliction through its Strength setter, including while God mode or Unkillable is active.", '''
var health = me.get_CharacterHealth2() ?? throw new InvalidOperationException("Character health is unavailable.");
var oxygen = health.GetAffliction("oxygenlow", false)
    ?? throw new InvalidOperationException("The oxygen-low affliction is unavailable; select a character with the standard oxygen system.");
// OxygenAmount's setter skips storage while protected, and its getter reports 100.
// Verify the actual affliction instead so protection cannot hide an unsuccessful refill.
oxygen.set_Strength(0f);
float remaining = oxygen.get_Strength();
if (!float.IsFinite(remaining) || remaining < 0f || remaining > 0.1f)
    throw new InvalidOperationException("Oxygen loss did not stay cleared. Check the character's air supply before repeating; the clear request may already have applied.");
ReportState("barotrauma.oxygen", "Stored oxygen", (100f - remaining).ToString(CultureInfo.InvariantCulture));
''')
add("stun", "Clear current stun", "Remove the character's current stun. Future attacks can stun again.", '''
me.SetStun(0f, true, false);
ReportState("barotrauma.stun", "Stun", me.get_Stun().ToString(CultureInfo.InvariantCulture));
''')
add("bloodloss", "Restore lost blood", "Reset the blood-loss affliction through its real Strength setter.", '''
var health = me.get_CharacterHealth2() ?? throw new InvalidOperationException("Character health is unavailable.");
var bloodloss = health.get_BloodlossAffliction() ?? throw new InvalidOperationException("Blood-loss affliction is unavailable.");
bloodloss.set_Strength(0f);
float remaining = bloodloss.get_Strength();
if (!float.IsFinite(remaining) || remaining < 0f || remaining > 0.1f)
    throw new InvalidOperationException("Blood loss did not stay cleared. Treat ongoing bleeding before repeating; the clear request may already have applied.");
ReportState("barotrauma.bloodloss", "Blood loss", remaining.ToString(CultureInfo.InvariantCulture));
''')
add("revive-crew", "Revive selected crewmate", "Revive the selected friendly corpse and remove its afflictions. Select a crewmate's body first.", '''
var target = me.get_SelectedCharacter() ?? throw new InvalidOperationException("Select a crewmate's body first.");
if (target.get_Removed2() || !target.get_IsOnPlayerTeam() || !target.get_IsDead())
    throw new InvalidOperationException("The selected target must be a dead member of your crew.");
string name = target.get_Name();
target.Revive(true, false);
if (target.get_IsDead()) throw new InvalidOperationException("The character is still dead after the revive request.");
Log($"Revived {name} through the game's revive operation.");
''')
add("repair-inventory", "Repair carried equipment", "Repair exposed items in carried inventory slots and nested containers. Hidden items beneath stacks are not exposed by this helper API.", INVENTORY + '''
bool ammoOnly = false;
var inventory = me.get_Inventory2() ?? throw new InvalidOperationException("Character inventory is unavailable.");
AddInventory(inventory, 0);
''' + WALK, timeout=180)
add("refill-ammo", "Refill carried magazines and ammo boxes", "Refill existing condition-based ammunition containers in exposed inventory slots; does not create spent loose rounds. Ctrl+Shift+F5 tops them up during a fight.", INVENTORY + '''
bool ammoOnly = true;
var inventory = me.get_Inventory2() ?? throw new InvalidOperationException("Character inventory is unavailable.");
AddInventory(inventory, 0);
''' + WALK, timeout=180, hotkey="Ctrl+Shift+F5")
add("repair-held", "Repair held equipment and contents", "Repair equipment in both hand slots and the items inside it.", INVENTORY + '''
bool ammoOnly = false;
var inventory = me.get_Inventory2() ?? throw new InvalidOperationException("Character inventory is unavailable.");
var first = inventory.GetItemInLimbSlot(BarotraumaExpeditionWorkshopInvSlotType.RightHand);
var second = inventory.GetItemInLimbSlot(BarotraumaExpeditionWorkshopInvSlotType.LeftHand);
if (first == null && second == null) throw new InvalidOperationException("Hold an item first.");
if (first != null) pending.Push((first, 0));
if (second != null) pending.Push((second, 0));
''' + WALK, timeout=120)
add("marks", "Add campaign marks", "Give a chosen amount to the single-player campaign bank through Wallet.Give.", '''
var campaign = session.get_Campaign() ?? throw new InvalidOperationException("Load a single-player campaign first.");
if (!campaign.get_IsSinglePlayer()) throw new InvalidOperationException("A single-player campaign is required.");
var wallet = campaign.GetWallet(null) ?? throw new InvalidOperationException("Campaign bank is unavailable.");
int before = wallet.get_Balance();
if (before < 0 || before > 1073741823 - amount) throw new InvalidOperationException("The bank addition exceeds its supported balance limit.");
wallet.Give(amount);
int after = wallet.get_Balance();
if (after != before + amount) throw new InvalidOperationException("The bank did not report the requested balance; inspect before repeating.");
ReportState("barotrauma.marks", "Campaign marks", after.ToString(CultureInfo.InvariantCulture));
''', inputs='var amount = Inputs.Slider("amount", 10000, 1, 1000000, 1, label: "Marks to add");\n')
add("experience", "Grant character experience", "Add experience using the game's GiveExperience method so level-up effects run.", '''
var info = me.get_Info() ?? throw new InvalidOperationException("Character information is unavailable.");
int before = info.get_ExperiencePoints2();
if (before < 0 || before > int.MaxValue - amount) throw new InvalidOperationException("Experience would overflow.");
info.GiveExperience(amount);
ReportState("barotrauma.experience", "Experience", info.get_ExperiencePoints2().ToString(CultureInfo.InvariantCulture));
''', inputs='var amount = Inputs.Slider("amount", 1000, 1, 100000, 1, label: "Experience to add");\n')
add("talent-points", "Grant bonus talent points", "Add bonus talent points without discarding existing talents.", '''
var info = me.get_Info() ?? throw new InvalidOperationException("Character information is unavailable.");
int before = info.get_AdditionalTalentPoints();
if (before < 0 || before > 1000 - amount) throw new InvalidOperationException("The bonus talent-point total would exceed 1,000.");
info.set_AdditionalTalentPoints(before + amount);
ReportState("barotrauma.talentPoints", "Available talent points", info.GetAvailableTalentPoints().ToString(CultureInfo.InvariantCulture));
''', inputs='var amount = Inputs.Slider("amount", 1, 1, 20, 1, label: "Bonus talent points");\n')
add("respec", "Grant talent respec token", "Give one talent refund token through the game's AddRefundPoints method. Use the game's talent screen to choose when to respec.", '''
var info = me.get_Info() ?? throw new InvalidOperationException("Character information is unavailable.");
int before = info.get_TalentRefundPoints();
if (before < 0 || before >= 1000) throw new InvalidOperationException("The respec-token balance is outside its supported range.");
info.AddRefundPoints(1);
ReportState("barotrauma.respecTokens", "Talent respec tokens", info.get_TalentRefundPoints().ToString(CultureInfo.InvariantCulture));
Log("Granted a talent respec token. The talent screen applies the game's normal respec rules.");
''')
add("submarine-protection", "Protect main submarine", "Enable the game's main-submarine GodMode flag; disable returns the current main submarine to normal damage handling.", '''
var submarine = game.Types.Submarine.get_MainSub() ?? throw new InvalidOperationException("The main submarine is unavailable.");
submarine.set_GodMode2(true);
ReportState("barotrauma.submarineProtection", "Submarine protection", submarine.get_GodMode2().ToString());
''', disable='''
var submarine = game.Types.Submarine.get_MainSub() ?? throw new InvalidOperationException("The main submarine is unavailable.");
submarine.set_GodMode2(false);
ReportState("barotrauma.submarineProtection", "Submarine protection", submarine.get_GodMode2().ToString());
''')
add("drain-room", "Drain current room", "Set water volume to zero using the room's setter. Unrepaired breaches can flood the room again.", '''
var hull = game.Types.Hull.FindHull(me.get_WorldPosition(), null, true, true)
    ?? throw new InvalidOperationException("Enter a submarine room first.");
hull.set_WaterVolume(0f);
ReportState("barotrauma.roomWater", "Room water %", hull.get_WaterPercentage().ToString(CultureInfo.InvariantCulture));
''')
add("room-oxygen", "Refill current room oxygen", "Restore the room's oxygen to 100% through the game's percentage setter.", '''
var hull = game.Types.Hull.FindHull(me.get_WorldPosition(), null, true, true)
    ?? throw new InvalidOperationException("Enter a submarine room first.");
hull.set_OxygenPercentage(100f);
ReportState("barotrauma.roomOxygen", "Room oxygen %", hull.get_OxygenPercentage().ToString(CultureInfo.InvariantCulture));
''')
HAND_INPUT = 'var hand = Inputs.Slider("hand", 1, 1, 2, 1, label: "Hand (1 right, 2 left)");\n'
HELD_ITEM = '''var slot = hand == 1 ? BarotraumaExpeditionWorkshopInvSlotType.RightHand : BarotraumaExpeditionWorkshopInvSlotType.LeftHand;
var inventory = me.get_Inventory2() ?? throw new InvalidOperationException("Character inventory is unavailable.");
var item = inventory.GetItemInLimbSlot(slot) ?? throw new InvalidOperationException("Equip an item in the chosen hand first.");
'''
CHECK_HAND = '''if (item.get_Removed2() || !item.IsOwnedBy(me) || inventory.GetItemInLimbSlot(slot)?.ID != item.ID || session.get_RoundEnding2())
    throw new InvalidOperationException("The selected equipment or round changed. Check the hand before trying again.");
'''
add("item-protection", "Set held item damage protection", "Choose a hand and apply or remove damage protection on its equipped item.", HELD_ITEM + CHECK_HAND + '''
item.set_InvulnerableToDamage2(enabled);
bool actual = item.get_InvulnerableToDamage2();
if (actual != enabled) throw new InvalidOperationException("The equipped item did not accept the damage protection setting.");
ReportState("barotrauma.itemProtection", "Item damage protection", actual.ToString(), item.get_Name());
''', inputs=HAND_INPUT + 'var protection = Inputs.Slider("protection", 1, 0, 1, 1, label: "Damage protection: 1 on, 0 off");\nvar enabled = protection == 1;\n')
add("item-fireproof", "Set held item fire protection", "Choose a hand and apply or remove fire protection on its equipped item.", HELD_ITEM + CHECK_HAND + '''
item.set_FireProof2(enabled);
bool actual = item.get_FireProof2();
if (actual != enabled) throw new InvalidOperationException("The equipped item did not accept the fire protection setting.");
ReportState("barotrauma.itemFireproof", "Item fire protection", actual.ToString(), item.get_Name());
''', inputs=HAND_INPUT + 'var protection = Inputs.Slider("protection", 1, 0, 1, 1, label: "Fire protection: 1 on, 0 off");\nvar enabled = protection == 1;\n')

# The game's own console commands. Barotrauma refuses its cheat commands until enablecheats
# has run, so these modules check that flag first instead of changing it themselves.
CHEATS = '''if (!game.Types.DebugConsole.CheatsEnabled)
    throw new InvalidOperationException("Run \\"Enable console cheats (this session)\\" first. This module uses the game's own console command.");
'''
add("enable-cheats", "Enable console cheats (this session)", "Run the game's own enablecheats command, which Spawn item and See through walls need. The game turns off achievements for this play session and marks the current campaign save as cheated.", '''
var debug = game.Types.DebugConsole;
if (debug.CheatsEnabled)
    Log("The game's cheat commands were already enabled.");
else
{
    debug.ExecuteCommand("enablecheats");
    if (!debug.CheatsEnabled)
        throw new InvalidOperationException("The game did not enable its cheat commands; check its console (F3).");
    Log("Enabled the game's cheat commands. Achievements stay off for this session and for this campaign save.");
}
ReportState("barotrauma.cheats", "Console cheats", "Enabled");
''')
add("see-through-walls", "See through walls", "Turn off line-of-sight shadows with the game's los console command; Off turns them back on. Needs Enable console cheats first. Camera transitions such as starting a new round restore line of sight, so switch it Off and On again.", CHEATS + '''
game.Types.DebugConsole.ExecuteCommand("los false");
ReportState("barotrauma.visibility", "Line of sight", "Off (see through walls)");
Log("Line of sight disabled through the game's los command.");
''', disable=CHEATS + '''
game.Types.DebugConsole.ExecuteCommand("los true");
ReportState("barotrauma.visibility", "Line of sight", "Normal");
Log("Line of sight restored through the game's los command.");
''')
add("spawn-item", "Spawn item", "Put up to 32 items into your inventory with the game's spawnitem console command. Enter an identifier such as smgmagazine, assaultriflemagazine, revolverround, shotgunshell, riflebullet, coilgunammobox, railgunshell, oxygentank, weldingfueltank or fuelrod. Needs Enable console cheats first.", CHEATS + '''
string identifier = item.Trim().ToLowerInvariant();
if (identifier.Length == 0 || identifier.Length > 64 || !identifier.All(c => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-' || c == '.'))
    throw new InvalidOperationException("Enter one item identifier without spaces, such as smgmagazine.");
if (count < 1 || count > 32)
    throw new InvalidOperationException("Choose 1 to 32 items.");
if (game.Types.MapEntityPrefab.Find("", identifier, false) == null)
    throw new InvalidOperationException($"The game has no prefab with the identifier \\"{identifier}\\".");
Cancellation.ThrowIfCancellationRequested();
game.Types.DebugConsole.ExecuteCommand($"spawnitem {identifier} inventory {count}");
ReportState("barotrauma.spawned", "Last item request", $"{count} x {identifier}");
Log($"Requested {count} x {identifier} in your inventory through the game's spawnitem command. The game reports problems in its console (F3).");
''', inputs='var item = Inputs.Text("item", "smgmagazine", "Item identifier");\nvar count = Inputs.Slider("count", 2, 1, 32, 1, label: "How many");\n')

add("extinguish-room", "Extinguish fires in current room", "Clear up to 32 real fires in the room occupied by your character and report how many remain.", '''
var hull = game.Types.Hull.FindHull(me.get_WorldPosition(), null, true, true)
    ?? throw new InvalidOperationException("Enter a submarine room first.");
var fires = hull.get_FireSources2()?.Page(0, 32);
int cleared = 0;
if (fires != null)
{
    // Snapshot the handles before Remove changes the underlying room list.
    foreach (var fire in fires)
    {
        Cancellation.ThrowIfCancellationRequested();
        if (fire == null || fire.get_Removed()) continue;
        if (session.get_RoundEnding2() || hull.get_Removed2())
            throw new InvalidOperationException("The room or round ended while extinguishing fires.");
        fire.Remove();
        if (!fire.get_Removed()) throw new InvalidOperationException("A fire is still present. Check the room before trying again.");
        cleared++;
    }
}
int remaining = hull.get_FireCount();
ReportState("barotrauma.roomFires", "Room fires remaining", remaining.ToString(CultureInfo.InvariantCulture));
Log($"Cleared {cleared} fires in the room. {remaining} remain.");
''')
add("held-item-quality", "Set held item quality", "Choose a hand and set the quality of its equipped item through the game's quality setter.", HELD_ITEM + '''if (item.qualityComponent == null) throw new InvalidOperationException("The equipped item has no quality levels.");
string name = item.get_Name();
ushort id = item.ID;
Cancellation.ThrowIfCancellationRequested();
if (item.get_Removed2() || !item.IsOwnedBy(me) || inventory.GetItemInLimbSlot(slot)?.ID != id || session.get_RoundEnding2())
    throw new InvalidOperationException("The selected equipment or round changed. Check the hand before trying again.");
item.set_Quality(quality);
int actual = item.get_Quality();
if (actual != quality) throw new InvalidOperationException($"The game reported quality {actual} after requesting {quality}.");
ReportState("barotrauma.heldItemQuality", "Equipped item quality", actual.ToString(CultureInfo.InvariantCulture), name);
Log($"{name} is now quality {actual}.");
''', inputs=HAND_INPUT + 'var quality = Inputs.Slider("quality", 3, 0, 3, 1, label: "Quality level (0 to 3)");\n')

(ROOT / "controls.json").write_text(json.dumps(SPECS, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
(ROOT / "helper.json").write_text(json.dumps({key: helper[key] for key in
    ("artifactId", "bindingId", "dllPath", "directory", "runtime")}, indent=2) + "\n", encoding="utf-8")
print(f"Generated {len(SPECS)} controls; {sum(item['requiresRuntime'] for item in SPECS)} require the built-in game-thread runtime.")
