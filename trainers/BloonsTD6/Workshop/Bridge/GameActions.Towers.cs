using System.Globalization;
using System.Reflection;
using Assets.Scripts.Models;
using Assets.Scripts.Models.Towers;
using Assets.Scripts.Models.Towers.Behaviors.Attack;
using Assets.Scripts.Models.Towers.Projectiles;
using Assets.Scripts.Models.Towers.Projectiles.Behaviors;
using Assets.Scripts.Models.Towers.Weapons;
using Assets.Scripts.Simulation.Input;
using Assets.Scripts.Simulation.Towers;
using Assets.Scripts.Unity.Bridge;
using HarmonyLib;

namespace BloonsTD6.Workshop;

internal sealed partial class GameActions
{
    private const int MaximumPlacedTowers = 2048;
    private static GameActions? towerPolicyOwner;
    private readonly Dictionary<IntPtr, TowerEdit> towerEdits = new();
    private bool freeTowerCosts, freeUpgradeCosts;
    private IntPtr towerPolicyMatch, towerPolicySimulation;
    private int towerMaintenanceFrames;
    private Harmony? towerHooks;

    private sealed class TowerEdit
    {
        public TowerModel Baseline { get; init; } = null!;
        public TowerModel Applied { get; set; } = null!;
        public float Damage = 1f, Rate = 1f, Range = 1f, Pierce = 1f;
    }

    internal void InitializeTowerHooks()
    {
        if (towerHooks is not null) return;
        var hooks = new Harmony("TrainerStudio.BloonsTD6.Workshop.Costs");
        var towerPostfix = new HarmonyMethod(typeof(GameActions).GetMethod(nameof(TowerCostPostfix), BindingFlags.NonPublic | BindingFlags.Static)!);
        var upgradePostfix = new HarmonyMethod(typeof(GameActions).GetMethod(nameof(UpgradeCostPostfix), BindingFlags.NonPublic | BindingFlags.Static)!);
        try
        {
            // The final simulation prices and their UI queries both honor the
            // policy. No GameModel/prototype cost or account data is modified.
            hooks.Patch(CostMethod(typeof(TowerInventory), "GetTowerCost"), postfix: towerPostfix);
            hooks.Patch(CostMethod(typeof(TowerManager), "GetTowerCost"), postfix: towerPostfix);
            hooks.Patch(CostMethod(typeof(UnityToSimulation), "GetTowerCost"), postfix: towerPostfix);
            hooks.Patch(CostMethod(typeof(TowerManager), "GetTowerUpgradeCost"), postfix: upgradePostfix);
            hooks.Patch(CostMethod(typeof(UnityToSimulation), "GetUpgradeCost"), postfix: upgradePostfix);
            hooks.Patch(CostMethod(typeof(TowerToSimulation), "GetUpgradeCost"), postfix: upgradePostfix);
            towerHooks = hooks;
            towerPolicyOwner = this;
        }
        catch
        {
            hooks.UnpatchSelf();
            throw;
        }
    }

    private static MethodInfo CostMethod(Type type, string name)
    {
        var matches = type.GetMethods(BindingFlags.Instance | BindingFlags.Public).Where(method => method.Name == name && method.ReturnType == typeof(float)).ToArray();
        return matches.Length == 1 ? matches[0] : throw new MissingMethodException("The verified cost method changed: " + type.FullName + "." + name);
    }

    private static void TowerCostPostfix(ref float __result)
    {
        if (towerPolicyOwner?.CostPolicyAllowed(upgrade: false) == true) __result = 0f;
    }

    private static void UpgradeCostPostfix(ref float __result)
    {
        if (towerPolicyOwner?.CostPolicyAllowed(upgrade: true) == true) __result = 0f;
    }

    private bool CostPolicyAllowed(bool upgrade)
    {
        if (!(upgrade ? freeUpgradeCosts : freeTowerCosts)) return false;
        try
        {
            var game = RequireMatch();
            return game.Pointer == towerPolicyMatch && game.bridge.simulation.Pointer == towerPolicySimulation;
        }
        catch { return false; } // Never allow a trainer callback to break a game price query.
    }

    internal bool HandlesTowerAction(string action) => action is "free-towers" or "free-upgrades" or "give-towers" or "reset-cooldowns"
        or "tower-damage" or "tower-rate" or "tower-range" or "tower-pierce" or "restore-towers";

    internal BridgeResponse ExecuteTowerAction(BridgeRequest request)
    {
        var game = RequireMatch();
        if (request.Action is "free-towers" or "free-upgrades")
        {
            bool enabled = Flag(request);
            towerPolicyMatch = game.Pointer;
            towerPolicySimulation = game.bridge.simulation.Pointer;
            if (request.Action == "free-towers") freeTowerCosts = enabled; else freeUpgradeCosts = enabled;
            return TowerReply((request.Action == "free-towers" ? "Tower purchases" : "Tower upgrades") + (enabled ? " cost zero in this single-player match." : " use their normal game prices again."),
                (request.Action, enabled.ToString()));
        }
        if (request.Action == "give-towers") return GiveFreeTowerCharges(request);
        if (request.Action == "reset-cooldowns") return ClearAbilityCooldowns();
        if (request.Action == "restore-towers") return RestoreTowerModels();
        if (request.Action is "tower-damage" or "tower-rate" or "tower-range" or "tower-pierce") return BoostPlacedTowers(request);
        throw new ArgumentException("Unknown tower action.");
    }

    private BridgeResponse GiveFreeTowerCharges(BridgeRequest request)
    {
        var game = RequireMatch();
        string id = Text(request, "id", 100);
        int count = Integer(request, "count", 1, 100);
        var model = game.bridge.Model.GetTowerWithName(id);
        if (model is null || !model.IsBaseTower || model.isSubTower || !string.Equals(model.baseId, id, StringComparison.Ordinal))
            throw new ArgumentException("Choose an exact base tower ID from the tower catalog, for example DartMonkey. Upgrade IDs and subtowers are not free-inventory entries.");
        var simulation = game.bridge.simulation;
        var inventory = simulation.GetTowerInventory(game.PlayerOne.inputId) ?? throw new InvalidOperationException("The current player's tower inventory is unavailable.");
        int before = inventory.GetFreeTowerCount(model);
        if (before < 0 || before > 100000 - count) throw new InvalidOperationException("The current free-tower count is outside the supported range.");
        inventory.AddFreeTowers(model.baseId, count, string.Empty, 0, simulation);
        int after = inventory.GetFreeTowerCount(model);
        if (after <= before) throw new InvalidOperationException("The game did not report additional free charges. Inspect the tower shop before repeating this request.");
        return TowerReply("Added free " + model.baseId + " placement charges to this match's tower shop. Normal tower availability and placement rules still apply.",
            ("tower", model.baseId), ("freeBefore", before.ToString(CultureInfo.InvariantCulture)), ("freeAfter", after.ToString(CultureInfo.InvariantCulture)));
    }

    private BridgeResponse ClearAbilityCooldowns()
    {
        var game = RequireMatch();
        var abilities = game.bridge.GetAllAbilities(game.PlayerOne.inputId, false);
        if (abilities is null || abilities.Count == 0) throw new InvalidOperationException("Place an owned tower with an ability first.");
        if (abilities.Count > 4096) throw new InvalidOperationException("The ability list exceeds the supported bound.");
        int changed = 0;
        for (int i = 0; i < abilities.Count; i++)
        {
            var ability = abilities[i]?.ability;
            if (ability is null || ability.IsDestroyed || ability.CooldownRemaining <= 0f) continue;
            ability.CooldownRemaining = 0f;
            ability.abilityUpdated = true;
            if (ability.CooldownRemaining > 0.001f) throw new InvalidOperationException("A cooldown did not clear. Earlier cooldown changes may already have completed.");
            changed++;
        }
        return TowerReply("Cleared " + changed + " owned tower ability cooldowns. Ability restrictions other than cooldown remain in effect.", ("cooldownsCleared", changed.ToString(CultureInfo.InvariantCulture)));
    }

    private List<Tower> OwnedPlacedTowers()
    {
        var game = RequireMatch();
        int owner = game.PlayerOne.inputId;
        var result = new List<Tower>();
        var seen = new HashSet<IntPtr>();
        var enumerable = game.bridge.GetAllTowers();
        if (enumerable is null) return result;
        var iterator = enumerable.GetEnumerator();
        var cursor = iterator.Cast<Il2CppSystem.Collections.IEnumerator>();
        try
        {
            while (cursor.MoveNext())
            {
                if (seen.Count >= MaximumPlacedTowers) throw new InvalidOperationException("The tower list exceeds the supported bound.");
                var tower = iterator.Current?.GetSimTower();
                if (tower is null || !seen.Add(tower.Pointer) || tower.IsDestroyed || tower.owner != owner || tower.towerModel is null || tower.towerModel.isSubTower) continue;
                result.Add(tower);
            }
        }
        finally { iterator.TryCast<Il2CppSystem.IDisposable>()?.Dispose(); }
        return result;
    }

    private BridgeResponse BoostPlacedTowers(BridgeRequest request)
    {
        float maximum = request.Action == "tower-range" ? 5f : request.Action == "tower-rate" ? 10f : 20f;
        float multiplier = Number(request, "multiplier", 1f, maximum);
        var towers = OwnedPlacedTowers();
        if (towers.Count == 0) throw new InvalidOperationException("Place a tower first. These controls affect currently placed, owned towers.");
        int changed = 0;
        foreach (var tower in towers)
        {
            var current = tower.towerModel;
            if (!towerEdits.TryGetValue(tower.Pointer, out var edit) || edit.Applied.Pointer != current.Pointer)
            {
                // An upgrade, transformation, or another mod replaced the model.
                // Start from that current state instead of restoring an old tier.
                edit = new TowerEdit { Baseline = CloneTower(current), Applied = current };
            }
            float damage = edit.Damage, rate = edit.Rate, range = edit.Range, pierce = edit.Pierce;
            switch (request.Action)
            {
                case "tower-damage": damage = multiplier; break;
                case "tower-rate": rate = multiplier; break;
                case "tower-range": range = multiplier; break;
                case "tower-pierce": pierce = multiplier; break;
            }
            var updated = CloneTower(edit.Baseline);
            int affected = ApplyTowerScales(updated, edit.Baseline, damage, rate, range, pierce, request.Action);
            if (affected == 0) continue;
            if (tower.IsDestroyed || tower.towerModel.Pointer != current.Pointer) throw new InvalidOperationException("A tower changed while preparing its model. Earlier tower edits may already have completed.");
            tower.UpdateRootModel(updated);
            if (tower.towerModel.Pointer != updated.Pointer) throw new InvalidOperationException("The game replaced a tower model during the update. Inspect the tower before repeating the action.");
            edit.Applied = updated; edit.Damage = damage; edit.Rate = rate; edit.Range = range; edit.Pierce = pierce;
            towerEdits[tower.Pointer] = edit;
            changed++;
        }
        return TowerReply("Updated " + changed + " placed towers from their saved baselines. Reapplying a multiplier does not stack it. Upgrading or transforming a tower may replace its modified model.",
            ("towersChanged", changed.ToString(CultureInfo.InvariantCulture)), ("multiplier", multiplier.ToString("G", CultureInfo.InvariantCulture)));
    }

    private static TowerModel CloneTower(TowerModel original)
    {
        var clone = original.Clone().Cast<TowerModel>();
        if (clone.Pointer == original.Pointer) throw new InvalidOperationException("The game returned a shared tower model instead of a clone.");
        return clone;
    }

    private static List<T> Descendants<T>(Model model) where T : Model
    {
        var result = new List<T>();
        var seen = new HashSet<IntPtr>();
        var iterator = model.GetDescendants<T>().GetEnumerator();
        var cursor = iterator.Cast<Il2CppSystem.Collections.IEnumerator>();
        try
        {
            int scanned = 0;
            while (cursor.MoveNext())
            {
                if (++scanned > 8192) throw new InvalidOperationException("A tower model exceeds the supported behavior graph bound.");
                var child = iterator.Current;
                if (child is not null && seen.Add(child.Pointer)) result.Add(child);
            }
        }
        finally { iterator.TryCast<Il2CppSystem.IDisposable>()?.Dispose(); }
        return result;
    }

    private static int ApplyTowerScales(TowerModel target, TowerModel baseline, float damage, float rate, float range, float pierce, string selectedAction)
    {
        int selectedTargets = 0;
        if (target.range > 0f) { target.range = Scaled(target.range, range, 10000f); if (selectedAction == "tower-range") selectedTargets++; }
        foreach (var attack in Independent<AttackModel>(target, baseline))
            if (attack.range > 0f) { attack.range = Scaled(attack.range, range, 10000f); if (selectedAction == "tower-range") selectedTargets++; }
        foreach (var weapon in Independent<WeaponModel>(target, baseline))
            if (weapon.Rate > 0f) { weapon.Rate = Math.Max(0.005f, weapon.Rate / rate); if (selectedAction == "tower-rate") selectedTargets++; }
        foreach (var projectile in Independent<ProjectileModel>(target, baseline))
        {
            if (projectile.pierce <= 0f) continue;
            projectile.pierce = Scaled(projectile.pierce, pierce, 100000f);
            if (projectile.maxPierce > 0f) projectile.maxPierce = Scaled(projectile.maxPierce, pierce, 100000f);
            if (selectedAction == "tower-pierce") selectedTargets++;
        }
        foreach (var hit in Independent<DamageModel>(target, baseline))
        {
            if (hit.damage <= 0f) continue;
            hit.damage = Scaled(hit.damage, damage, 100000f);
            if (hit.maxDamage > 0f) hit.maxDamage = Scaled(hit.maxDamage, damage, 100000f);
            if (selectedAction == "tower-damage") selectedTargets++;
        }
        return selectedTargets;
    }

    private static List<T> Independent<T>(TowerModel target, TowerModel baseline) where T : Model
    {
        var originals = Descendants<T>(baseline).Select(model => model.Pointer).ToHashSet();
        var clones = Descendants<T>(target);
        if (clones.Any(model => originals.Contains(model.Pointer)))
            throw new InvalidOperationException("The game shared a mutable tower behavior between its original and cloned model. No model will be applied to this tower.");
        return clones;
    }

    private static float Scaled(float value, float multiplier, float maximum)
    {
        float result = value * multiplier;
        if (!float.IsFinite(value) || !float.IsFinite(result) || value < 0f) throw new InvalidOperationException("A tower stat is not a supported finite positive value.");
        return Math.Min(maximum, result);
    }

    private BridgeResponse RestoreTowerModels()
    {
        int changed = 0, skipped = 0;
        foreach (var tower in OwnedPlacedTowers())
        {
            if (!towerEdits.TryGetValue(tower.Pointer, out var edit)) continue;
            if (tower.towerModel.Pointer != edit.Applied.Pointer) { skipped++; towerEdits.Remove(tower.Pointer); continue; }
            tower.UpdateRootModel(CloneTower(edit.Baseline));
            towerEdits.Remove(tower.Pointer); changed++;
        }
        return TowerReply("Restored " + changed + " tower models. Skipped " + skipped + " towers whose models were replaced by an upgrade, transformation, or other change.",
            ("towersRestored", changed.ToString(CultureInfo.InvariantCulture)), ("towersSkipped", skipped.ToString(CultureInfo.InvariantCulture)));
    }

    internal void TickTowers()
    {
        if (towerEdits.Count == 0 || ++towerMaintenanceFrames < 120) return;
        towerMaintenanceFrames = 0;
        var live = OwnedPlacedTowers().Select(tower => tower.Pointer).ToHashSet();
        foreach (var pointer in towerEdits.Keys.Where(pointer => !live.Contains(pointer)).ToArray()) towerEdits.Remove(pointer);
    }

    internal void ResetTowers()
    {
        freeTowerCosts = false; freeUpgradeCosts = false;
        towerPolicyMatch = IntPtr.Zero; towerPolicySimulation = IntPtr.Zero;
        towerEdits.Clear(); towerMaintenanceFrames = 0;
    }

    private static BridgeResponse TowerReply(string message, params (string Key, string Value)[] values) => new()
    {
        Success = true, Message = message,
        Values = values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
    };
}
