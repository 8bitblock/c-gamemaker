using System.Collections;
using System.Globalization;
using System.Reflection;

namespace Barotrauma.Extended;

internal sealed class GameActions(Assembly assembly)
{
    private const int MaximumInventoryItems = 1024;
    private const int MaximumMoney = 1073741823;
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic;
    internal Thread? MainThread => Static("Barotrauma.GameMain", "MainThread") as Thread;

    internal BridgeResponse Execute(BridgeRequest request)
    {
        GameDispatcher.CheckDeadline(request);
        Validate(request);
        if (!ReferenceEquals(MainThread, Thread.CurrentThread)) throw new InvalidOperationException("Game actions must run on the game update thread.");
        if (Static("Barotrauma.GameMain", "Instance") is not { } instance || !Equals(Get(instance, "HasLoaded"), true))
            throw new InvalidOperationException("The game is still loading. Try again after the main menu appears.");
        var before = Flags();
        BridgeResponse result;
        if (request.Action == "catalog") result = Catalog();
        else if (request.Action == "inspect") result = Inspect();
        else
        {
            if (Static("Barotrauma.GameMain", "NetworkMember") is not null) throw new InvalidOperationException("Trainer actions require local single-player.");
            if (Static("Barotrauma.GameMain", "GameSession") is null) throw new InvalidOperationException("Load a single-player session first.");
            if (!ReferenceEquals(Static("Barotrauma.Screen", "Selected"), Static("Barotrauma.GameMain", "GameScreen")))
                throw new InvalidOperationException("Enter the single-player game screen before using an action.");
            result = request.Action switch
            {
                "setGodMode" => SetCharacterFlag("GodMode", request.Enabled!.Value),
                "setUnkillable" => SetUnkillable(request.Enabled!.Value),
                "setVisibility" => Visibility(request.Enabled!.Value),
                "restoreOxygen" => RestoreOxygen(),
                "heal" => Heal(),
                "clearStun" => ClearStun(),
                "emergencyRecovery" => EmergencyRecovery(request),
                "refillHeld" => Refill(request, held: true, ammoOnly: true),
                "refillInventory" => Refill(request, held: false, ammoOnly: true),
                "repairInventory" => Refill(request, held: false, ammoOnly: false),
                "repairHeld" => Refill(request, held: true, ammoOnly: false),
                "addMoney" => AddMoney(request.Amount!.Value),
                "spawnItem" => Spawn(request),
                _ => throw new ArgumentException("Unknown bridge action.")
            };
        }
        if (before != Flags()) throw new InvalidOperationException("A game cheat flag changed unexpectedly during the action.");
        return result with { Success = true, CheatFlagsUnchanged = true };
    }

    private static void Validate(BridgeRequest request)
    {
        string[] supported = ["catalog", "inspect", "setGodMode", "setUnkillable", "setVisibility", "restoreOxygen", "heal", "clearStun", "emergencyRecovery", "refillHeld", "refillInventory", "repairInventory", "repairHeld", "addMoney", "spawnItem"];
        if (!supported.Contains(request.Action, StringComparer.Ordinal)) throw new ArgumentException("Unknown bridge action.");
        if (request.Action is "setGodMode" or "setUnkillable" or "setVisibility" && request.Enabled is null)
            throw new ArgumentException("This toggle requires an explicit enabled value.");
        if (request.Action == "addMoney" && (request.Amount is null or <= 0 or > MaximumMoney))
            throw new ArgumentOutOfRangeException(nameof(request.Amount), "Money must be between 1 and 1,073,741,823.");
        if (request.Action == "spawnItem" && (request.Count is < 1 or > 20 || string.IsNullOrWhiteSpace(request.ItemIdentifier) ||
            request.ItemIdentifier.Length > 256 || request.ItemIdentifier.Any(char.IsControl)))
            throw new ArgumentException("Choose an exact item identifier and a count from 1 to 20.");
    }

    private BridgeResponse Inspect()
    {
        var values = new Dictionary<string, string> { ["ready"] = "true", ["singleplayer"] = (Static("Barotrauma.GameMain", "NetworkMember") is null).ToString() };
        object? character = Static("Barotrauma.Character", "controlled");
        if (character is not null)
        {
            values["character"] = Text(Get(character, "Name"));
            values["godMode"] = Text(Get(character, "GodMode"));
            var health = Get(character, "CharacterHealth");
            if (health is not null)
                foreach (var pair in new[] { ("unkillable", "Unkillable"), ("oxygen", "OxygenAmount"), ("vitality", "Vitality"), ("maxVitality", "MaxVitality"), ("stun", "Stun"), ("bloodloss", "BloodlossAmount") }) values[pair.Item1] = Text(Get(health, pair.Item2));
        }
        object? lights = Static("Barotrauma.GameMain", "LightManager");
        if (lights is not null) values["visibility"] = Text(Get(lights, "LosMode"));
        object? campaign = Campaign();
        if (campaign is not null && Get(campaign, "Bank") is { } wallet) values["money"] = Text(Get(wallet, "Balance"));
        return new() { Message = character is null ? "Bridge ready. No controlled character is available." : "Current character and campaign values read.", Values = values };
    }

    private BridgeResponse Catalog()
    {
        var prefabs = Prefabs().ToArray();
        if (prefabs.Length > 30000) throw new InvalidOperationException("The item catalog exceeds the 30,000-item limit.");
        var items = prefabs.Select(prefab => new BridgeItem(Text(Get(prefab, "Identifier")), Text(Get(prefab, "Name")),
            Text(Get(prefab, "Category")) + " · " + string.Join(", ", Enumerate(Get(prefab, "Tags")).Select(Text))))
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Identifier, StringComparer.Ordinal).ToArray();
        return new() { Message = $"{items.Length} loaded item definitions are available.", Items = items };
    }

    private BridgeResponse SetCharacterFlag(string name, bool enabled)
    {
        var character = Character(); Set(character, name, enabled);
        if (!Equals(Get(character, name), enabled)) throw new InvalidOperationException("The character flag did not match the requested value.");
        return Changed($"God mode {(enabled ? "enabled" : "disabled")} for the current character.", 1, "godMode", enabled.ToString());
    }
    private BridgeResponse SetUnkillable(bool enabled)
    {
        var health = Health(); Set(health, "Unkillable", enabled);
        if (!Equals(Get(health, "Unkillable"), enabled)) throw new InvalidOperationException("The unkillable flag did not match the requested value.");
        return Changed($"Unkillable {(enabled ? "enabled" : "disabled")} for the current character.", 1, "unkillable", enabled.ToString());
    }
    private BridgeResponse Visibility(bool enabled)
    {
        var lights = Static("Barotrauma.GameMain", "LightManager") ?? throw new InvalidOperationException("The light manager is unavailable.");
        object value = Enum.Parse(Type("Barotrauma.LosMode"), enabled ? "None" : "Transparent"); Set(lights, "LosMode", value);
        if (!Equals(Get(lights, "LosMode"), value)) throw new InvalidOperationException("The visibility mode did not match the requested value.");
        return Changed(enabled ? "See-through-walls visibility enabled." : "Normal visibility restored.", 1, "visibility", Text(value));
    }
    private BridgeResponse RestoreOxygen()
    {
        var health = Health();
        var oxygen = Get(health, "oxygenLowAffliction") ?? throw new InvalidOperationException("The oxygen affliction is unavailable.");
        // OxygenAmount's setter skips the stored value while GodMode/Unkillable is on.
        // The real Affliction.Strength setter also invalidates its active-effect cache.
        Set(oxygen, "Strength", 0f);
        if (Number(Get(oxygen, "Strength")) != 0f || Math.Abs(Number(Get(health, "OxygenAmount")) - 100f) > 0.01f)
            throw new InvalidOperationException("The game did not restore stored oxygen to 100%.");
        return Changed("Oxygen restored for the current character.", 1, "oxygen", Text(Get(health, "OxygenAmount")));
    }
    private BridgeResponse Heal()
    {
        var health = Health(); Call(health, "RemoveNegativeAfflictions");
        return Changed("Negative afflictions cleared. Genetic effects and existing buffs are preserved; this does not revive a dead character.", 1, "vitality", Text(Get(health, "Vitality")));
    }
    private BridgeResponse ClearStun()
    {
        var health = Health(); var stun = Get(health, "stunAffliction") ?? throw new InvalidOperationException("The stun affliction is unavailable.");
        Set(stun, "Strength", 0f);
        if (Number(Get(health, "Stun")) != 0f) throw new InvalidOperationException("Stun did not clear.");
        return Changed("Current stun cleared; new stun effects can still occur.", 1, "stun", "0");
    }
    private BridgeResponse EmergencyRecovery(BridgeRequest request)
    {
        var character = Character();
        var health = Health();
        // Validate both targeted afflictions before healing; every operation stays on
        // this dispatcher's game-thread callback and uses the existing game setters.
        _ = Get(health, "oxygenLowAffliction") ?? throw new InvalidOperationException("The oxygen affliction is unavailable.");
        _ = Get(health, "stunAffliction") ?? throw new InvalidOperationException("The stun affliction is unavailable.");
        Heal();
        GameDispatcher.CheckDeadline(request);
        if (!ReferenceEquals(character, Character()) || !ReferenceEquals(health, Health()))
            throw new InvalidOperationException("The controlled character changed during healing; earlier healing may already be applied.");
        RestoreOxygen();
        GameDispatcher.CheckDeadline(request);
        ClearStun();
        return new()
        {
            Message = "Emergency recovery complete: negative afflictions cleared, oxygen restored and current stun removed. Existing protection toggles are unchanged.",
            AffectedCount = 1,
            Values = new Dictionary<string, string> { ["vitality"] = Text(Get(health, "Vitality")), ["oxygen"] = Text(Get(health, "OxygenAmount")), ["stun"] = Text(Get(health, "Stun")) }
        };
    }
    private BridgeResponse AddMoney(int amount)
    {
        var campaign = Campaign();
        if (campaign is null || !Type("Barotrauma.SinglePlayerCampaign").IsInstanceOfType(campaign)) throw new InvalidOperationException("Load a single-player campaign first.");
        var bank = Get(campaign, "Bank") ?? throw new InvalidOperationException("The campaign bank is unavailable.");
        int before = Convert.ToInt32(Get(bank, "Balance"), CultureInfo.InvariantCulture);
        if (before < 0 || before > MaximumMoney - amount) throw new InvalidOperationException("The addition would exceed the campaign balance limit.");
        Call(bank, "Give", amount);
        int after = Convert.ToInt32(Get(bank, "Balance"), CultureInfo.InvariantCulture);
        if (after != before + amount) throw new InvalidOperationException("The wallet did not report the requested balance.");
        return Changed($"Added {amount:N0} marks to the campaign bank.", 1, "money", after.ToString(CultureInfo.InvariantCulture));
    }

    private BridgeResponse Refill(BridgeRequest request, bool held, bool ammoOnly)
    {
        var character = Character();
        var inventory = Get(character, "Inventory") ?? throw new InvalidOperationException("The controlled character has no inventory.");
        if (!ReferenceEquals(Get(inventory, "Owner"), character)) throw new InvalidOperationException("The inventory owner does not match the controlled character.");
        var roots = (held ? Enumerate(Get(character, "HeldItems")) : Enumerate(Get(inventory, "AllItems"))).ToArray();
        if (roots.Any(item => !ReferenceEquals(Get(item, "ParentInventory"), inventory))) throw new InvalidOperationException("A carried item belongs to another inventory; try again.");
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<(object Item, int Depth)>(roots.Select(item => (item, 0)));
        var changes = new List<(object Item, float Maximum)>();
        while (pending.TryPop(out var next))
        {
            GameDispatcher.CheckDeadline(request);
            if (!seen.Add(next.Item)) continue;
            if (seen.Count > MaximumInventoryItems || next.Depth > 8) throw new InvalidOperationException("The inventory traversal limit was reached; no items were changed.");
            Require(next.Item, "Barotrauma.Item");
            if (Equals(Get(next.Item, "Removed"), true)) throw new InvalidOperationException("An inventory item was removed; try again.");
            var ownedInventories = Enumerate(Get(next.Item, "OwnInventories")).ToArray();
            foreach (var inner in ownedInventories)
            {
                if (!ReferenceEquals(Get(inner, "Owner"), next.Item)) throw new InvalidOperationException("A contained inventory has an unexpected owner.");
                foreach (var item in Enumerate(Get(inner, "AllItems")))
                {
                    if (!ReferenceEquals(Get(item, "ParentInventory"), inner)) throw new InvalidOperationException("A contained item belongs to another inventory; try again.");
                    pending.Push((item, next.Depth + 1));
                }
            }
            var tags = Text(Get(next.Item, "Tags")).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            // Loose projectiles also carry handheldammo. Refillable magazines/boxes
            // have an ItemContainer inventory even when no projectile is left inside.
            if (ammoOnly && (ownedInventories.Length == 0 || !tags.Any(tag => tag is "handheldammo" or "ammobox"))) continue;
            if (Equals(Get(next.Item, "Indestructible"), true)) continue;
            float condition = Number(Get(next.Item, "Condition")), maximum = Number(Get(next.Item, "MaxCondition"));
            if (condition < 0 || maximum <= 0 || maximum > 100_000_000 || condition > maximum + 0.01f)
                throw new InvalidOperationException("An item has invalid condition values; no items were changed.");
            if (condition < maximum) changes.Add((next.Item, maximum));
        }
        foreach (var change in changes)
        {
            GameDispatcher.CheckDeadline(request);
            Set(change.Item, "Condition", change.Maximum);
            if (Math.Abs(Number(Get(change.Item, "Condition")) - change.Maximum) > 0.01f)
                throw new InvalidOperationException("An item refused its condition update; earlier items may already be restored.");
        }
        string message = ammoOnly
            ? $"Refilled {changes.Count} existing condition-based ammo containers{(held ? " in held equipment" : " in your inventory")}. Fired loose rounds are separate items; use Spawn item to replace them."
            : $"Restored condition on {changes.Count} {(held ? "items in held equipment" : "carried items")}, including contained items, through the game's item setter.";
        return Changed(message, changes.Count, "itemsRestored", changes.Count.ToString(CultureInfo.InvariantCulture));
    }

    private BridgeResponse Spawn(BridgeRequest request)
    {
        var character = Character();
        var inventory = Get(character, "Inventory") ?? throw new InvalidOperationException("The controlled character has no inventory.");
        if (!ReferenceEquals(Get(inventory, "Owner"), character)) throw new InvalidOperationException("The inventory owner does not match the controlled character.");
        var matches = Prefabs().Where(prefab => Text(Get(prefab, "Identifier")).Equals(request.ItemIdentifier, StringComparison.Ordinal)).Take(2).ToArray();
        if (matches.Length != 1) throw new InvalidOperationException("The item identifier is missing or ambiguous. Refresh the item catalog.");
        var spawner = Static("Barotrauma.Entity", "Spawner") ?? throw new InvalidOperationException("The game's item spawner is unavailable.");
        var method = spawner.GetType().GetMethods(Any | BindingFlags.Instance).SingleOrDefault(method => method.Name == "AddItemToSpawnQueue" &&
            method.GetParameters() is { Length: 8 } parameters && parameters[1].ParameterType == Type("Barotrauma.Inventory"))
            ?? throw new MissingMethodException("The game's inventory spawn operation changed.");
        object slot = Enum.Parse(Type("Barotrauma.InvSlotType"), "None");
        if (!Equals(Call(inventory, "CanProbablyBePut", matches[0], null, null), true)) throw new InvalidOperationException("The item cannot currently fit in your inventory.");
        Action<object> spawned = item =>
        {
            try
            {
                if (!ReferenceEquals(MainThread, Thread.CurrentThread) || Static("Barotrauma.GameMain", "NetworkMember") is not null) return;
                // Match the game's inventory-spawn callback for radio/headset ownership.
                var owner = Get(item, "ParentInventory") is { } parent ? Get(parent, "Owner") : null;
                if (owner is not null && Type("Barotrauma.Character").IsInstanceOfType(owner))
                    foreach (var component in Enumerate(Get(item, "Components")))
                        if (Type("Barotrauma.Items.Components.WifiComponent").IsInstanceOfType(component)) Set(component, "TeamID", Get(owner, "TeamID")!);
            }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine("Trainer spawn completion: " + ex.GetBaseException().Message); }
        };
        var callbackType = typeof(Action<>).MakeGenericType(Type("Barotrauma.Item"));
        var callback = Delegate.CreateDelegate(callbackType, spawned.Target, spawned.Method);
        GameDispatcher.CheckDeadline(request);
        for (int index = 0; index < request.Count; index++) method.Invoke(spawner, [matches[0], inventory, null, null, callback, false, false, slot]);
        return Changed($"Queued {request.Count} × {Text(Get(matches[0], "Name"))} for the current character's inventory. The game may skip items if it fills before the queue is processed.", request.Count, "spawnStatus", "queued");
    }

    private object Character()
    {
        var character = Static("Barotrauma.Character", "controlled") ?? throw new InvalidOperationException("Control a living character first.");
        Require(character, "Barotrauma.Character");
        if (Equals(Get(character, "Removed"), true) || Equals(Get(character, "IsDead"), true)) throw new InvalidOperationException("Control a living character first.");
        return character;
    }
    private object Health() => Get(Character(), "CharacterHealth") ?? throw new InvalidOperationException("The controlled character has no health component.");
    private object? Campaign() => Static("Barotrauma.GameMain", "GameSession") is { } session ? Get(session, "Campaign") : null;
    private (bool Console, bool Achievement, bool? Campaign) Flags() =>
        ((bool)Static("Barotrauma.DebugConsole", "CheatsEnabled")!, (bool)Static("Barotrauma.AchievementManager", "CheatsEnabled")!, Campaign() is { } campaign ? (bool)Get(campaign, "CheatsEnabled")! : null);
    private IEnumerable<object> Prefabs() => Enumerate(Static("Barotrauma.ItemPrefab", "Prefabs"));
    private Type Type(string name) => assembly.GetType(name, throwOnError: true)!;
    private void Require(object value, string name) { if (!Type(name).IsInstanceOfType(value)) throw new InvalidOperationException("The game object type does not match the verified API."); }
    private object? Static(string type, string member) => Get(null, member, Type(type));
    private static object? Get(object? instance, string name, Type? type = null)
    {
        for (type ??= instance!.GetType(); type is not null; type = type.BaseType)
        {
            var flags = Any | BindingFlags.DeclaredOnly | (instance is null ? BindingFlags.Static : BindingFlags.Instance);
            if (type.GetField(name, flags) is { } field) return field.GetValue(instance);
            if (type.GetProperty(name, flags) is { } property) return property.GetValue(instance);
        }
        throw new MissingMemberException("Verified game member is unavailable: " + name);
    }
    private static void Set(object instance, string name, object value)
    {
        for (Type? type = instance.GetType(); type is not null; type = type.BaseType)
        {
            var flags = Any | BindingFlags.DeclaredOnly | BindingFlags.Instance;
            if (type.GetProperty(name, flags) is { } property) { property.SetValue(instance, value); return; }
            if (type.GetField(name, flags) is { IsInitOnly: false } field) { field.SetValue(instance, value); return; }
        }
        throw new MissingMemberException("Verified writable game member is unavailable: " + name);
    }
    private static object? Call(object instance, string name, params object?[] args)
    {
        var methods = instance.GetType().GetMethods(Any | BindingFlags.Instance).Where(method => method.Name == name && method.GetParameters().Length == args.Length &&
            method.GetParameters().Select((parameter, index) => args[index] is null ? !parameter.ParameterType.IsValueType || Nullable.GetUnderlyingType(parameter.ParameterType) is not null : parameter.ParameterType.IsInstanceOfType(args[index])).All(matches => matches)).ToArray();
        if (methods.Length != 1) throw new MissingMethodException("Verified game method is unavailable or ambiguous: " + name);
        return methods[0].Invoke(instance, args);
    }
    private static IEnumerable<object> Enumerate(object? value) => value is IEnumerable enumerable ? enumerable.Cast<object>().Where(item => item is not null) : [];
    private static string Text(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    private static float Number(object? value) { float result = Convert.ToSingle(value, CultureInfo.InvariantCulture); return float.IsFinite(result) ? result : throw new InvalidOperationException("A game value is not finite."); }
    private static BridgeResponse Changed(string message, int count, string key, string value) => new() { Message = message, AffectedCount = count, Values = new Dictionary<string, string> { [key] = value } };
}
