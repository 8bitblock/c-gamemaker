using System.Globalization;
using TrainerStudio.Core;

namespace TrainerStudio.HelperRuntime.ClrFramework;

// The attached field worker and the in-game provider use the same policy. Member IDs
// come from the verified catalog, so regenerated helpers do not need a hard-coded binding ID.
internal sealed class TerrariaClientAccess
{
    private readonly string? players, currentIndex, resetEffects, updateDead, respawnTimer, runtimeGet, itemConsumable;
    // Members a joined client may read by name on an object it already holds: a map ping's position and time.
    private static readonly HashSet<string> NamedReads = new(StringComparer.Ordinal) { "Value", "Position", "Time", "Ticks" };
    private readonly HashSet<string> fields = new(StringComparer.Ordinal);
    private readonly HashSet<string> effects = new(StringComparer.Ordinal);
    // This client's own map switches: the ones Terraria's developer "/map" command sets.
    private readonly HashSet<string> localSwitches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ClientMethod> methods = new(StringComparer.Ordinal);

    private enum ClientMethod
    {
        SendData, SolidCollision, CanHavePrefixes, CreateItem, AddBuff, TrySwitchingLoadout,
        QuickSpawnItem, GetItemSourceMisc, Teleport, PotionOfReturn, MouseWorld,
        StrikeNPC, Sundialing, Moondialing, AnyNPCs, ReleaseNPC, ItemName, NpcName, SelectedItem, ClearBuff
    }

    // A joined client may only send the requests the game's own items and weapons send; the server
    // then applies its own rules. Boss IDs are the server's NPCID.Sets.MPAllowedEnemies (1.4.6.1).
    private static readonly HashSet<float> SummonableBosses = new() { 4, 13, 50, 125, 126, 127, 134, 222, 245, 266, 370, 657, 668 };
    // MessageBuffer case 61 event codes: invasions (-1 goblins, -2 frost legion, -3 pirates, -7 martians),
    // -4 pumpkin moon, -5 frost moon, -6 eclipse, -8 celestial sigil, -10 blood moon, -16 Mechdusa, -19 slime rain.
    private static readonly HashSet<float> EventCodes = new() { -1, -2, -3, -4, -5, -6, -7, -8, -10, -16, -19 };

    // A full signature (owner, name, static-ness, return and parameter types) names exactly one
    // overload, like the MethodDef tokens first verified on 1.4.5.8 did, but survives a game update
    // that renumbers those tokens. A changed signature simply stops being allowed online.
    private static readonly (ClientMethod Method, string Owner, string Name, bool IsStatic, string Returns, string[] Parameters)[] Signatures =
    {
        (ClientMethod.SendData, "Terraria.NetMessage", "SendData", true, "System.Void", new[] { "System.Int32", "System.Int32", "System.Int32",
            "Terraria.Localization.NetworkText", "System.Int32", "System.Single", "System.Single", "System.Single", "System.Int32", "System.Int32", "System.Int32" }),
        (ClientMethod.SolidCollision, "Terraria.Collision", "SolidCollision", true, "System.Boolean", new[] { "Microsoft.Xna.Framework.Vector2", "System.Int32", "System.Int32" }),
        (ClientMethod.CanHavePrefixes, "Terraria.Item", "CanHavePrefixes", false, "System.Boolean", new string[0]),
        (ClientMethod.CreateItem, "Terraria.Item", ".ctor", true, "Terraria.Item", new[] { "System.Int32", "Terraria.GameContent.Items.ItemVariant" }),
        (ClientMethod.AddBuff, "Terraria.Player", "AddBuff", false, "System.Void", new[] { "System.Int32", "System.Int32", "System.Boolean" }),
        (ClientMethod.TrySwitchingLoadout, "Terraria.Player", "TrySwitchingLoadout", false, "System.Void", new[] { "System.Int32" }),
        (ClientMethod.QuickSpawnItem, "Terraria.Player", "QuickSpawnItem", false, "System.Void", new[] { "Terraria.DataStructures.IEntitySource", "System.Int32", "System.Int32" }),
        (ClientMethod.GetItemSourceMisc, "Terraria.Player", "GetItemSource_Misc", false, "Terraria.DataStructures.IEntitySource", new[] { "System.Int32" }),
        (ClientMethod.Teleport, "Terraria.Player", "Teleport", false, "System.Void", new[] { "Microsoft.Xna.Framework.Vector2", "System.Int32", "System.Int32" }),
        (ClientMethod.PotionOfReturn, "Terraria.Player", "DoPotionOfReturnTeleportationAndSetTheComebackPoint", false, "System.Void", new string[0]),
        (ClientMethod.MouseWorld, "Terraria.Main", "get_MouseWorld", true, "Microsoft.Xna.Framework.Vector2", new string[0]),
        // A weapon hit: NPC.StrikeNPC with the local player as owner sends the vanilla hit packet (28).
        (ClientMethod.StrikeNPC, "Terraria.NPC", "StrikeNPC", false, "System.Int32", new[] { "System.Int32", "System.Single", "System.Int32", "System.Boolean", "System.Boolean", "System.Int32" }),
        // The Enchanted Sundial/Moondial requests (packet 51 codes 3 and 6); the server keeps its own cooldown.
        (ClientMethod.Sundialing, "Terraria.Main", "Sundialing", true, "System.Void", new string[0]),
        (ClientMethod.Moondialing, "Terraria.Main", "Moondialing", true, "System.Void", new string[0]),
        (ClientMethod.AnyNPCs, "Terraria.NPC", "AnyNPCs", true, "System.Boolean", new[] { "System.Int32" }),
        // Releasing a caught critter (packet 71); the server only accepts catchable NPCs.
        (ClientMethod.ReleaseNPC, "Terraria.NPC", "ReleaseNPC", true, "System.Int32", new[] { "System.Int32", "System.Int32", "System.Int32", "System.Int32", "System.Int32" }),
        // Read-only localized names.
        (ClientMethod.ItemName, "Terraria.Lang", "GetItemNameValue", true, "System.String", new[] { "System.Int32" }),
        (ClientMethod.NpcName, "Terraria.Lang", "GetNPCNameValue", true, "System.String", new[] { "System.Int32" }),
        // The local player's selected hotbar slot (read-only property).
        (ClientMethod.SelectedItem, "Terraria.Player", "get_selectedItem", false, "System.Int32", new string[0]),
        // Removing one of the local player's own buffs, like right-clicking it; buffs are synced by this client.
        (ClientMethod.ClearBuff, "Terraria.Player", "ClearBuff", false, "System.Void", new[] { "System.Int32" })
    };

    private static ClientMethod? Identify(RuntimeMemberDescriptor member)
    {
        foreach (var signature in Signatures)
            if (member.DeclaringType == signature.Owner && member.Name == signature.Name && member.IsStatic == signature.IsStatic &&
                member.ValueType == signature.Returns && member.ParameterTypes.SequenceEqual(signature.Parameters, StringComparer.Ordinal))
                return signature.Method;
        return null;
    }

    internal TerrariaClientAccess(RuntimeBindingCatalog catalog)
    {
        foreach (var member in catalog.Members)
        {
            if (member.Module == "TrainerStudio.Runtime" && member.DeclaringType == "TrainerStudio.Runtime.Intrinsics" && member.Name == "Get") runtimeGet = member.Id;
            if (!member.Module.Equals("Terraria.exe", StringComparison.OrdinalIgnoreCase)) continue;
            if (member.Kind == RuntimeMemberKind.Method && Identify(member) is { } method)
                methods[member.Id] = method;
            if (member.DeclaringType == "Terraria.Main" && member.Kind == RuntimeMemberKind.Field && member.IsStatic)
            {
                if (member.Name == "player" && member.ValueType == "Terraria.Player[]") players = member.Id;
                if (member.Name == "myPlayer" && member.ValueType == "System.Int32") currentIndex = member.Id;
                if (member.Name == "refreshMap" && member.ValueType == "System.Boolean" && !member.IsReadOnly) localSwitches.Add(member.Id);
            }
            if (member.DeclaringType == "Terraria.Testing.DebugOptions" && member.Kind == RuntimeMemberKind.Field && member.IsStatic && !member.IsReadOnly &&
                member.Name == "unlockMap" && member.ValueType == "System.Int32") localSwitches.Add(member.Id);
            // An item's "used up when used" mark (Player.PickAmmo, ItemCheck). The server never sees it.
            if (member.DeclaringType == "Terraria.Item" && member.Kind == RuntimeMemberKind.Field && !member.IsStatic && !member.IsReadOnly &&
                member.Name == "consumable" && member.ValueType == "System.Boolean") itemConsumable = member.Id;
            if (member.DeclaringType != "Terraria.Player") continue;
            if (member.Kind == RuntimeMemberKind.Method && !member.IsStatic)
            {
                if (member.Name == "ResetEffects" && member.ValueType == "System.Void" && member.ParameterTypes.Count == 0) resetEffects = member.Id;
                if (member.Name == "UpdateDead" && member.ValueType == "System.Void" && member.ParameterTypes.Count == 0) updateDead = member.Id;
            }
            else if (member.Kind == RuntimeMemberKind.Field && !member.IsReadOnly)
            {
                if (!member.IsStatic && member.Name is "statLife" or "statMana" or "statLifeMax" or "statManaMax" or
                    "creativeGodMode" or "gravDir" or "wingTime") fields.Add(member.Id);
                if (member.IsStatic ? member.Name is "tileRangeX" or "tileRangeY" :
                    member.Name is "hasJumpOption_Cloud" or "canJumpAgain_Cloud" or "moveSpeed" or "jumpSpeedBoost" or
                        "noFallDmg" or "pickSpeed" or "dashType" or "waterWalk" or "gills" or "lavaImmune" or
                        "fireWalk" or "wingTime" or "gravControl" or "treasureMagnet" or "goldRing" or
                        "lifeMagnet" or "manaMagnet" or "creativeGodMode" or
                        // The local player's own combat stats, computed by this client as in vanilla.
                        "manaCost" or "noKnockback" or "meleeDamage" or "rangedDamage" or "magicDamage" or
                        "minionDamage" or "meleeCrit" or "rangedCrit" or "magicCrit" or "armorPenetration" or
                        "meleeSpeed" or "autoReuseGlove" or
                        "fishingSkill" or "sonarPotion" or "cratePotion" or "accFishingLine" or "accTackleBox" or
                        // Minion and sentry slots (minions are this client's own projectiles) and the vision
                        // effects of the Spelunker, Hunter, Dangersense, Night Owl and Biome Sight potions.
                        "maxMinions" or "maxTurrets" or "findTreasure" or "detectCreature" or "dangerSense" or
                        "nightVision" or "biomeSight") effects.Add(member.Id);
                // The respawn countdown is this client's own (Player.UpdateDead calls Spawn at zero).
                if (!member.IsStatic && member.Name == "respawnTimer" && member.ValueType == "System.Int32") respawnTimer = member.Id;
            }
        }
    }

    private bool IsLocalPlayer(RuntimeTarget? target)
    {
        // The dynamic selector is resolved within this operation. A saved object handle
        // or a literal slot can become a different player after reconnecting.
        return target is { Handle.Length: 0, Path.Count: 2 } local &&
            local.Path[0].MemberId == players && local.Path[1].IndexMemberId == currentIndex;
    }

    internal bool AllowsField(RuntimeMemberRequest request)
    {
        if (request.Operation == RuntimeMemberOperation.WriteField)
        {
            if (request.Target is null or { Handle.Length: 0, Path.Count: 0 } && localSwitches.Contains(request.MemberId)) return true;
            if (itemConsumable is not null && request.MemberId == itemConsumable && request.Target is { Handle.Length: > 0, Path.Count: 0 }) return true;
        }
        if (!IsLocalPlayer(request.Target)) return false;
        return request.Operation switch
        {
            RuntimeMemberOperation.WriteField => fields.Contains(request.MemberId),
            RuntimeMemberOperation.SetAfterMethod => request.HookMemberId == resetEffects && effects.Contains(request.MemberId) ||
                updateDead is not null && request.HookMemberId == updateDead && request.MemberId == respawnTimer,
            _ => false
        };
    }

    internal bool AllowsMethod(RuntimeMemberRequest request, int localSlot, int worldTilesX, int worldTilesY, int itemCount, int buffCount, int npcCount = 0)
    {
        if (request.Operation != RuntimeMemberOperation.InvokeMethod) return false;
        var args = request.Arguments;
        // A read by name, limited to a handful of value names on an object handle (map pings).
        if (runtimeGet is not null && request.MemberId == runtimeGet)
            return request.Target is { Handle.Length: > 0, Path.Count: 0 } && args.Count == 1 && !args[0].IsNull && NamedReads.Contains(args[0].Text);
        if (!methods.TryGetValue(request.MemberId, out var method)) return false;
        bool local = IsLocalPlayer(request.Target);
        bool global = request.Target is null;
        bool ItemId(int index) => args[index].Get<int>() is > 0 and var id && id < itemCount;
        bool InWorld(float x, float y) => x >= 16 && x < worldTilesX * 16f - 16 && y >= 16 && y < worldTilesY * 16f - 16;
        bool Destination(RuntimeValue vector) => vector.Handle.Length == 0 && vector.Components.TryGetValue("X", out var x) &&
            vector.Components.TryGetValue("Y", out var y) && InWorld(float.Parse(x, CultureInfo.InvariantCulture), float.Parse(y, CultureInfo.InvariantCulture));
        switch (method)
        {
            case ClientMethod.MouseWorld: return global && args.Count == 0;
            case ClientMethod.SolidCollision: return global && args.Count == 3 && Destination(args[0]) &&
                args[1].Get<int>() is > 0 and <= 256 && args[2].Get<int>() is > 0 and <= 256;
            case ClientMethod.CanHavePrefixes: return request.Target is { Handle.Length: > 0, Path.Count: 0 } && args.Count == 0;
            case ClientMethod.CreateItem: return global && args.Count == 2 && ItemId(0) && args[1].IsNull;
            case ClientMethod.AddBuff: return local && args.Count == 3 && args[0].Get<int>() > 0 && args[0].Get<int>() < buffCount &&
                args[1].Get<int>() is > 0 and <= 216000 && !args[2].Get<bool>();
            case ClientMethod.TrySwitchingLoadout: return local && args.Count == 1 && args[0].Get<int>() is >= 0 and <= 2;
            case ClientMethod.PotionOfReturn: return local && args.Count == 0;
            case ClientMethod.GetItemSourceMisc: return local && args.Count == 1 && args[0].Get<int>() == 0;
            case ClientMethod.QuickSpawnItem: return local && args.Count == 3 && args[0].Handle.Length > 0 &&
                ItemId(1) && args[2].Get<int>() is > 0 and <= 500;
            case ClientMethod.Teleport: return local && args.Count == 3 && Destination(args[0]) &&
                args[1].Get<int>() == 1 && args[2].Get<int>() == 0;
            case ClientMethod.StrikeNPC:
            {
                if (request.Target is not { Handle.Length: > 0, Path.Count: 0 } || args.Count != 6) return false;
                float knockBack = args[1].Get<float>();
                // The hit packet carries a 16-bit damage value, so larger hits would wrap on the server.
                return args[0].Get<int>() is >= 1 and <= 32767 && knockBack >= 0 && knockBack <= 20 &&
                    args[2].Get<int>() is >= -1 and <= 1 && !args[4].Get<bool>() && args[5].Get<int>() is var owner && (owner == -1 || owner == localSlot);
            }
            case ClientMethod.Sundialing:
            case ClientMethod.Moondialing: return global && args.Count == 0;
            case ClientMethod.AnyNPCs: return global && args.Count == 1 && args[0].Get<int>() is >= 0 and var type && type < npcCount;
            case ClientMethod.ItemName: return global && args.Count == 1 && ItemId(0);
            case ClientMethod.SelectedItem: return local && args.Count == 0;
            case ClientMethod.ClearBuff: return local && args.Count == 1 && args[0].Get<int>() is > 0 and var buff && buff < buffCount;
            case ClientMethod.NpcName: return global && args.Count == 1 && args[0].Get<int>() is > 0 and var named && named < npcCount;
            case ClientMethod.ReleaseNPC:
                return global && args.Count == 5 && InWorld(args[0].Get<int>(), args[1].Get<int>()) &&
                    args[2].Get<int>() is > 0 and var critter && critter < npcCount && args[3].Get<int>() is >= 0 and <= 10 && args[4].Get<int>() == localSlot;
            case ClientMethod.SendData:
            {
                if (!global || args.Count != 11 || args[1].Get<int>() != -1 || args[2].Get<int>() != -1 || !args[3].IsNull ||
                    args[9].Get<int>() != 0 || args[10].Get<int>() != 0) return false;
                int number = args[4].Get<int>(), number5 = args[8].Get<int>();
                float number2 = args[5].Get<float>(), number3 = args[6].Get<float>(), number4 = args[7].Get<float>();
                return args[0].Get<int>() switch
                {
                    // Vanilla's two teleport messages. The server chooses the potion destination.
                    65 => number == 0 && number2 == localSlot && InWorld(number3, number4) && number5 == 1,
                    73 => number == 0 && number2 == 0 && number3 == 0 && number4 == 0 && number5 == 0,
                    // A boss-summon or event item used by this player (MessageBuffer case 61).
                    61 => number == localSlot && (SummonableBosses.Contains(number2) || EventCodes.Contains(number2)) && number3 == 0 && number4 == 0 && number5 == 0,
                    // The Old Man's curse that starts Skeletron (MessageBuffer case 51, code 1).
                    51 => number == localSlot && number2 == 1 && number3 == 0 && number4 == 0 && number5 == 0,
                    // Spectre armor's healing of another player (packet 66; both sides cap it at that player's max life).
                    66 => number is >= 0 and < 255 && number2 >= 1 && number2 <= 2000 && number2 == Math.Floor(number2) && number3 == 0 && number4 == 0 && number5 == 0,
                    _ => false
                };
            }
            default: return false;
        }
    }
}
