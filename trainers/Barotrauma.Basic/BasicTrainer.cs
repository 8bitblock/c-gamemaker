using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Diagnostics.Runtime;

namespace Barotrauma.Basic;

public sealed record CharacterStatus(int ProcessId, string CharacterName, bool GodMode,
    float OxygenPercentage, float StoredOxygenPercentage, bool? ConsoleCheatsEnabled,
    bool? AchievementCheatsEnabled, bool? CampaignCheatsEnabled)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{CharacterName} (PID {ProcessId}): God mode {(GodMode ? "ON" : "OFF")}; oxygen {OxygenPercentage:0.##}% " +
        $"(stored {StoredOxygenPercentage:0.##}%); cheats console={Flag(ConsoleCheatsEnabled)}, " +
        $"achievements={Flag(AchievementCheatsEnabled)}, campaign={Flag(CampaignCheatsEnabled)}.");
    private static string Flag(bool? value) => value?.ToString() ?? "unavailable";
}

// Addresses are diagnostic evidence for this completed operation, not reusable
// recipes. Each operation resolves the current character, wallet, or light manager.
public sealed record FieldChange(string Field, ulong Address, string Before, string After);
public sealed record ChangeResult(CharacterStatus Before, CharacterStatus After, IReadOnlyList<FieldChange> Changes)
{
    public bool CheatFlagsUnchanged => Before.ConsoleCheatsEnabled == After.ConsoleCheatsEnabled &&
        Before.AchievementCheatsEnabled == After.AchievementCheatsEnabled &&
        Before.CampaignCheatsEnabled == After.CampaignCheatsEnabled;
    public override string ToString() => After + $" Cheat flags unchanged: {CheatFlagsUnchanged}.";
}

public sealed record WorldStatus(int ProcessId, int? Money, int? VisibilityMode,
    bool? ConsoleCheatsEnabled, bool? AchievementCheatsEnabled, bool? CampaignCheatsEnabled)
{
    public string VisibilityName => VisibilityMode switch
    {
        0 => "None (see through walls)", 1 => "Translucent", 2 => "Opaque", _ => "unavailable"
    };
    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"Campaign (PID {ProcessId}): money {Money?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"}; " +
        $"line of sight {VisibilityName}; cheats console={Flag(ConsoleCheatsEnabled)}, " +
        $"achievements={Flag(AchievementCheatsEnabled)}, campaign={Flag(CampaignCheatsEnabled)}.");
    private static string Flag(bool? value) => value?.ToString() ?? "unavailable";
}

public sealed record WorldChangeResult(WorldStatus Before, WorldStatus After, IReadOnlyList<FieldChange> Changes)
{
    public bool CheatFlagsUnchanged => Before.ConsoleCheatsEnabled == After.ConsoleCheatsEnabled &&
        Before.AchievementCheatsEnabled == After.AchievementCheatsEnabled &&
        Before.CampaignCheatsEnabled == After.CampaignCheatsEnabled;
    public override string ToString() => After + $" Cheat flags unchanged: {CheatFlagsUnchanged}.";
}

public static class BasicTrainer
{
    public const string SupportedAssemblySha256 = "BF61BB1B1E0C4B225924AC4CBF023091457ACFB2802E1C32B9E022B5C023A756";
    public const string SupportedGameVersion = "1.13.4.0";
    public const int MaximumMoney = int.MaxValue / 2;
    public static string Diagnostics => $"Barotrauma Basic / CLRMD {typeof(ClrRuntime).Assembly.GetName().Version}";

    public static CharacterStatus Inspect(string executablePath, ulong brokerImageBase) =>
        WithGame(executablePath, brokerImageBase, inspection => inspection.ReadStatus());

    public static WorldStatus InspectWorld(string executablePath, ulong brokerImageBase) =>
        WithGame(executablePath, brokerImageBase, inspection => inspection.ReadWorldStatus());

    public static WorldChangeResult AddMoney(string executablePath, ulong brokerImageBase,
        int amount, Action<ulong, int> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        return WithGame(executablePath, brokerImageBase, inspection => inspection.AddMoney(amount, write));
    }

    public static WorldChangeResult SetVisibility(string executablePath, ulong brokerImageBase,
        int mode, Action<ulong, int> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        return WithGame(executablePath, brokerImageBase, inspection => inspection.SetVisibility(mode, write));
    }

    public static ChangeResult SetGodMode(string executablePath, ulong brokerImageBase, bool enabled, Action<ulong, byte> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        return WithGame(executablePath, brokerImageBase, inspection => inspection.SetGodMode(enabled, write));
    }

    public static ChangeResult RestoreOxygen(string executablePath, ulong brokerImageBase,
        Action<ulong, float> writeFloat, Action<ulong, byte> writeByte)
    {
        ArgumentNullException.ThrowIfNull(writeFloat);
        ArgumentNullException.ThrowIfNull(writeByte);
        return WithGame(executablePath, brokerImageBase, inspection => inspection.RestoreOxygen(writeFloat, writeByte));
    }

    private static T WithGame<T>(string executablePath, ulong brokerImageBase, Func<Inspection, T> operation)
    {
        string path = Path.GetFullPath(executablePath);
        if (!string.Equals(Path.GetFileName(path), "Barotrauma.exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new InvalidOperationException("Select the installed Barotrauma.exe first.");
        if (!string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "TrainerStudio.ScriptWorker", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Run this helper only inside TrainerStudio's disposable script worker.");
        string assemblyPath = Path.Combine(Path.GetDirectoryName(path)!, "Barotrauma.dll");
        using (var assembly = File.OpenRead(assemblyPath))
            if (!Convert.ToHexString(SHA256.HashData(assembly)).Equals(SupportedAssemblySha256, StringComparison.Ordinal))
                throw new InvalidOperationException($"This helper supports the verified Barotrauma {SupportedGameVersion} build. Update the helper for this game build.");
        using Process process = FindUniqueProcess(path);
        _ = process.Handle; // Retaining the handle also prevents PID reuse during inspection.
        long started = process.StartTime.ToUniversalTime().Ticks;
        if (brokerImageBase == 0 || (ulong)process.MainModule!.BaseAddress != brokerImageBase)
            throw new InvalidOperationException("The Maker/Launcher attachment does not match the Barotrauma process.");
        string dac = Path.Combine(Path.GetDirectoryName(path)!, "mscordaccore.dll");
        if (!File.Exists(dac)) throw new FileNotFoundException("The matching game CLR diagnostic library is missing.", dac);
        return NativeStoppedProcess.Run(process.Id, () =>
        {
            process.Refresh();
            if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != started ||
                !string.Equals(process.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Barotrauma exited or changed during inspection.");
            using var data = DataTarget.AttachToProcess(process.Id, suspend: false);
            if (data.ClrVersions.Length != 1) throw new InvalidOperationException("Expected exactly one CLR runtime.");
            using var runtime = data.ClrVersions[0].CreateRuntime(dac);
            var module = runtime.EnumerateModules().SingleOrDefault(m =>
                string.Equals(m.Name, assemblyPath, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("The verified Barotrauma assembly is not loaded.");
            return operation(new Inspection(runtime, module, process.Id));
        });
    }

    private static Process FindUniqueProcess(string executablePath)
    {
        var matches = new List<Process>();
        try
        {
            foreach (Process process in Process.GetProcessesByName("Barotrauma"))
            {
                bool keep = false;
                try
                {
                    keep = !process.HasExited && string.Equals(process.MainModule?.FileName, executablePath, StringComparison.OrdinalIgnoreCase);
                    if (keep) matches.Add(process);
                }
                finally { if (!keep) process.Dispose(); }
            }
            if (matches.Count != 1) throw new InvalidOperationException($"Expected one running Barotrauma at the selected path; found {matches.Count}.");
            var found = matches[0];
            matches.Clear();
            return found;
        }
        finally { foreach (Process process in matches) process.Dispose(); }
    }

    // Synthetic tests use exactly the same CLR field resolution and write checks.
    // No public bypass exists for the real game identity or single-player guard.
    internal sealed class Inspection
    {
        private readonly ClrRuntime runtime;
        private readonly ClrModule module;
        private readonly ClrType mainType;
        private readonly ClrObject campaign;
        private readonly int processId;
        private readonly ulong consoleCheats, achievementCheats, campaignCheats;
        private CharacterFields? character;
        private WorldFields? world;
        private sealed record CharacterFields(string Name, ulong GodMode, ulong Strength, ulong EffectDirty, ulong Unkillable);
        private sealed record WorldFields(ulong Money, ulong Visibility);

        internal Inspection(ClrRuntime runtime, ClrModule module, int processId)
        {
            this.runtime = runtime;
            this.module = module;
            this.processId = processId;
            if (!runtime.Heap.CanWalkHeap) throw new InvalidOperationException("The CLR was in a garbage collection; try the control again.");
            mainType = Type(module, "Barotrauma.GameMain");
            var domain = module.AppDomain;
            var client = Static(mainType, "Client", domain).ReadObject(domain);
            if (!client.IsNull) throw new InvalidOperationException("This trainer is only enabled for a local single-player session.");
            consoleCheats = OptionalStaticBoolean(module, "Barotrauma.DebugConsole", "CheatsEnabled");
            achievementCheats = OptionalStaticBoolean(module, "Barotrauma.AchievementManager", "CheatsEnabled");
            var session = Static(mainType, "gameSession", domain).ReadObject(domain);
            if (!session.IsNull)
            {
                RequireObject(session, "Barotrauma.GameSession", "The active game session is invalid.");
                var mode = ObjectField(session, "GameMode");
                if (!mode.IsNull && DerivesFrom(mode.Type, "Barotrauma.CampaignMode"))
                {
                    RequireObject(mode, "Barotrauma.CampaignMode", "The active campaign is invalid.");
                    campaign = mode;
                    campaignCheats = Address(mode, "CheatsEnabled", ClrElementType.Boolean);
                }
            }
            // Character and world fields are resolved independently so one
            // feature never requires the unrelated target object to be present.
            _ = OptionalBoolean(consoleCheats);
            _ = OptionalBoolean(achievementCheats);
            _ = OptionalBoolean(campaignCheats);
        }

        internal CharacterStatus ReadStatus()
        {
            var fields = Character();
            bool god = Boolean(fields.GodMode);
            float stored = 100f - Read<float>(fields.Strength);
            if (!float.IsFinite(stored) || stored is < -100.01f or > 100.01f)
                throw new InvalidOperationException("The oxygen field does not contain a valid value.");
            return new(processId, fields.Name, god, god || Boolean(fields.Unkillable) ? 100f : stored, stored,
                OptionalBoolean(consoleCheats), OptionalBoolean(achievementCheats), OptionalBoolean(campaignCheats));
        }

        internal WorldStatus ReadWorldStatus()
        {
            var fields = World();
            int? money = fields.Money == 0 ? null : Read<int>(fields.Money);
            int? visibility = fields.Visibility == 0 ? null : Read<int>(fields.Visibility);
            if (money is < 0 or > MaximumMoney) throw new InvalidOperationException("The campaign money field does not contain a valid balance.");
            if (visibility is < 0 or > 2) throw new InvalidOperationException("The line-of-sight field does not contain a supported mode.");
            return new(processId, money, visibility,
                OptionalBoolean(consoleCheats), OptionalBoolean(achievementCheats), OptionalBoolean(campaignCheats));
        }

        internal WorldChangeResult AddMoney(int amount, Action<ulong, int> write)
        {
            ArgumentNullException.ThrowIfNull(write);
            if (amount is <= 0 or > MaximumMoney)
                throw new ArgumentOutOfRangeException(nameof(amount), $"The amount must be between 1 and {MaximumMoney}.");
            WorldStatus before = ReadWorldStatus();
            if (before.Money is not { } money) throw new InvalidOperationException("No campaign wallet is available. Load a single-player campaign first.");
            if (amount > MaximumMoney - money)
                throw new InvalidOperationException($"Adding {amount} would exceed the maximum campaign balance of {MaximumMoney}.");
            int desired = checked(money + amount);
            ulong address = World().Money;
            write(address, desired);
            if (Read<int>(address) != desired) throw new IOException("The broker write did not change campaign money to the requested value.");
            return Result(before, [new("Wallet.balance", address,
                money.ToString(CultureInfo.InvariantCulture), desired.ToString(CultureInfo.InvariantCulture))]);
        }

        internal WorldChangeResult SetVisibility(int mode, Action<ulong, int> write)
        {
            ArgumentNullException.ThrowIfNull(write);
            if (mode is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(mode), "Line-of-sight mode must be 0 (None), 1 (Translucent), or 2 (Opaque).");
            WorldStatus before = ReadWorldStatus();
            if (before.VisibilityMode is not { } previous) throw new InvalidOperationException("The game's light manager is unavailable. Load a single-player session first.");
            ulong address = World().Visibility;
            write(address, mode);
            if (Read<int>(address) != mode) throw new IOException("The broker write did not change line of sight to the requested mode.");
            return Result(before, [new("LightManager.LosMode", address,
                previous.ToString(CultureInfo.InvariantCulture), mode.ToString(CultureInfo.InvariantCulture))]);
        }

        internal ChangeResult SetGodMode(bool enabled, Action<ulong, byte> write)
        {
            CharacterStatus before = ReadStatus();
            ulong godMode = Character().GodMode;
            write(godMode, enabled ? (byte)1 : (byte)0);
            if (Boolean(godMode) != enabled) throw new IOException("The broker write did not change GodMode to the requested value.");
            return Result(before, [new("Character.GodMode", godMode, before.GodMode.ToString(), enabled.ToString())]);
        }

        internal ChangeResult RestoreOxygen(Action<ulong, float> writeFloat, Action<ulong, byte> writeByte)
        {
            CharacterStatus before = ReadStatus();
            var fields = Character();
            ulong effectDirty = fields.EffectDirty, strength = fields.Strength;
            bool dirtyBefore = Boolean(effectDirty);
            // Match the oxygen Strength setter's effect-cache invalidation. No
            // affliction collection, save data, or cheat flag is modified.
            writeByte(effectDirty, 1);
            writeFloat(strength, 0f);
            if (Read<float>(strength) != 0f || !Boolean(effectDirty))
                throw new IOException("The broker did not restore the oxygen fields.");
            return Result(before,
            [
                new("Affliction.activeEffectDirty", effectDirty, dirtyBefore.ToString(), "True"),
                new("oxygenLowAffliction._strength", strength, (100f - before.StoredOxygenPercentage).ToString(CultureInfo.InvariantCulture), "0")
            ]);
        }

        private ChangeResult Result(CharacterStatus before, IReadOnlyList<FieldChange> changes)
        {
            var result = new ChangeResult(before, ReadStatus(), changes);
            if (!result.CheatFlagsUnchanged) throw new InvalidOperationException("A cheat flag changed unexpectedly while the process was stopped.");
            return result;
        }

        private WorldChangeResult Result(WorldStatus before, IReadOnlyList<FieldChange> changes)
        {
            var result = new WorldChangeResult(before, ReadWorldStatus(), changes);
            if (!result.CheatFlagsUnchanged) throw new InvalidOperationException("A cheat flag changed unexpectedly while the process was stopped.");
            return result;
        }

        private CharacterFields Character()
        {
            if (character is not null) return character;
            var controlled = Static(Type(module, "Barotrauma.Character"), "controlled", module.AppDomain).ReadObject(module.AppDomain);
            RequireObject(controlled, "Barotrauma.Character", "No character is controlled. Load a single-player session first.");
            var info = ObjectField(controlled, "info");
            RequireObject(info, "Barotrauma.CharacterInfo", "The controlled character has no character information.");
            var health = ObjectField(controlled, "<CharacterHealth>k__BackingField");
            RequireObject(health, "Barotrauma.CharacterHealth", "The controlled character has no health component.");
            var oxygen = ObjectField(health, "oxygenLowAffliction");
            RequireObject(oxygen, "Barotrauma.Affliction", "The controlled character has no oxygen affliction.");
            return character = new(info.ReadStringField("Name", 256) ?? "Unnamed character",
                Address(controlled, "GodMode", ClrElementType.Boolean),
                Address(oxygen, "_strength", ClrElementType.Float),
                Address(oxygen, "activeEffectDirty", ClrElementType.Boolean),
                Address(health, "Unkillable", ClrElementType.Boolean));
        }

        private WorldFields World()
        {
            if (world is not null) return world;
            ulong money = 0, visibility = 0;
            if (!campaign.IsNull)
            {
                var bank = ObjectField(campaign, "Bank");
                if (!bank.IsNull)
                {
                    RequireObject(bank, "Barotrauma.Wallet", "The campaign wallet is invalid.");
                    money = Address(bank, "balance", ClrElementType.Int32);
                }
            }
            var light = Static(mainType, "LightManager", module.AppDomain).ReadObject(module.AppDomain);
            if (!light.IsNull)
            {
                RequireObject(light, "Barotrauma.Lights.LightManager", "The game's light manager is invalid.");
                var field = Field(light.Type, "LosMode");
                if (field.Type is not { IsEnum: true, Name: "Barotrauma.LosMode" } enumType ||
                    Field(enumType, "value__").ElementType != ClrElementType.Int32)
                    throw new InvalidOperationException("The line-of-sight mode field has changed type.");
                visibility = field.GetAddress(light.Address, false);
                if (visibility == 0) throw new InvalidOperationException("The line-of-sight mode field has no address.");
            }
            return world = new(money, visibility);
        }

        private T Read<T>(ulong address) where T : unmanaged =>
            runtime.DataTarget.DataReader.Read(address, out T value) ? value : throw new IOException($"Cannot read field 0x{address:X}.");
        private bool Boolean(ulong address) => Read<byte>(address) switch
        {
            0 => false, 1 => true, _ => throw new InvalidOperationException("A boolean field has an unexpected value.")
        };
        private bool? OptionalBoolean(ulong address) => address == 0 ? null : Boolean(address);
        private static ClrType Type(ClrModule module, string name) => module.GetTypeByName(name) ??
            throw new InvalidOperationException($"The loaded game type {name} is unavailable.");
        private static ClrStaticField Static(ClrType type, string name, ClrAppDomain domain)
        {
            var field = type.GetStaticFieldByName(name) ?? throw new InvalidOperationException($"Static field {type.Name}.{name} is missing.");
            if (!field.IsInitialized(domain)) throw new InvalidOperationException($"{type.Name}.{name} is not initialized; load a session first.");
            return field;
        }
        private static ulong OptionalStaticBoolean(ClrModule module, string typeName, string fieldName)
        {
            var field = module.GetTypeByName(typeName)?.GetStaticFieldByName(fieldName);
            if (field is null || !field.IsInitialized(module.AppDomain)) return 0;
            if (field.ElementType != ClrElementType.Boolean) throw new InvalidOperationException("Unexpected cheat flag field type.");
            return field.GetAddress(module.AppDomain);
        }
        private static ClrInstanceField Field(ClrType? type, string name)
        {
            for (; type is not null; type = type.BaseType)
            {
                var found = type.GetFieldByName(name);
                if (found is not null) return found;
            }
            throw new InvalidOperationException($"Field {name} is unavailable in the current build.");
        }
        private static ClrObject ObjectField(ClrObject value, string name) => Field(value.Type, name).ReadObject(value.Address, false);
        private static ulong Address(ClrObject value, string name, ClrElementType expected)
        {
            var field = Field(value.Type, name);
            if (field.ElementType != expected) throw new InvalidOperationException($"Field {name} has changed type.");
            ulong address = field.GetAddress(value.Address, false);
            if (address == 0) throw new InvalidOperationException($"Field {name} has no address.");
            return address;
        }
        private static void RequireObject(ClrObject value, string typeName, string message)
        {
            if (value.IsNull || !value.IsValid || !DerivesFrom(value.Type, typeName)) throw new InvalidOperationException(message);
        }
        private static bool DerivesFrom(ClrType? type, string expected)
        {
            for (; type is not null; type = type.BaseType)
                if (type.Name == expected) return true;
            return false;
        }
    }
}
