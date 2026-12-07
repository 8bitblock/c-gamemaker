using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TrainerStudio.Core;

namespace Barotrauma.Extended.Setup;

internal sealed record ControlSpec(string Key, string Name, string Action, bool Toggle = false, int? Amount = null, string? Item = null, int Count = 1);
internal sealed record Generation(GameProfile Profile, IReadOnlyList<TrainerControl> Replaced, IReadOnlyList<TrainerControl> Preserved);

internal static class ControlGenerator
{
    internal static readonly Guid TrainerId = Guid.Parse("d50b1ada-ef20-4edc-afcc-d9a737b09014");
    internal static readonly Guid SeparateTrainerId = Guid.Parse("63ea5119-e5ec-4d0c-bd15-bb27a14219c1");
    internal static Guid ProfileId(bool separate) => separate ? SeparateTrainerId : TrainerId;
    internal const string Marker = "// TrainerStudio.Barotrauma.Extended:";
    internal static readonly ControlSpec[] Specs =
    [
        new("inspect", "Inspect character and campaign", "inspect"),
        new("god-mode", "God mode — current character", "setGodMode", true),
        new("unkillable", "Unkillable — current character", "setUnkillable", true),
        new("visibility", "See through walls", "setVisibility", true),
        new("heal", "Heal current character", "heal"),
        new("emergency-recovery", "Emergency recovery — heal, oxygen and stun", "emergencyRecovery"),
        new("oxygen", "Restore oxygen", "restoreOxygen"),
        new("stun", "Clear current stun", "clearStun"),
        new("refill-held", "Refill held magazines and ammo boxes", "refillHeld"),
        new("refill-inventory", "Refill inventory magazines and ammo boxes", "refillInventory"),
        new("repair-inventory", "Repair inventory items", "repairInventory"),
        new("repair-held", "Repair held equipment and its contents", "repairHeld"),
        new("money-custom", "Add campaign marks — choose amount", "addMoney"),
        new("money-1000", "Add 1,000 marks — campaign bank", "addMoney", Amount: 1000),
        new("money-10000", "Add 10,000 marks — campaign bank", "addMoney", Amount: 10000),
        new("money-100000", "Add 100,000 marks — campaign bank", "addMoney", Amount: 100000),
        new("item-picker", "Browse and spawn items…", "openItemSpawner"),
        new("spawn-custom", "Spawn item by exact identifier", "spawnItem"),
        new("spawn-smg", "Spawn SMG magazines", "spawnItem", Item: "smgmagazine", Count: 2),
        new("spawn-assault", "Spawn assault rifle magazines", "spawnItem", Item: "assaultriflemagazine", Count: 2),
        new("spawn-revolver", "Spawn revolver rounds", "spawnItem", Item: "revolverround", Count: 12),
        new("spawn-shotgun", "Spawn shotgun shells", "spawnItem", Item: "shotgunshell", Count: 8),
        new("spawn-rifle", "Spawn rifle bullets", "spawnItem", Item: "riflebullet", Count: 8),
        new("spawn-coilgun", "Spawn coilgun ammunition boxes", "spawnItem", Item: "coilgunammobox"),
        new("spawn-railgun", "Spawn railgun shells", "spawnItem", Item: "railgunshell"),
        new("spawn-oxygen", "Spawn oxygen tanks", "spawnItem", Item: "oxygentank", Count: 2),
        new("spawn-welding", "Spawn welding fuel tanks", "spawnItem", Item: "weldingfueltank", Count: 2),
        new("spawn-fuelrod", "Spawn reactor fuel rods", "spawnItem", Item: "fuelrod", Count: 2)
    ];
    private static readonly HashSet<string> Legacy = Assembly.GetExecutingAssembly().GetManifestResourceNames()
        .Where(name => name.StartsWith("Legacy.", StringComparison.Ordinal)).Select(name =>
        {
            using var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream(name)!);
            return NormalizeLegacy(reader.ReadToEnd());
        }).ToHashSet(StringComparer.Ordinal);

    internal static Guid ControlId(string key, bool separate = false) => new(SHA256.HashData(Encoding.UTF8.GetBytes(
        "TrainerStudio.Barotrauma.Extended/" + (separate ? SeparateTrainerId.ToString("D") + "/" : "") + key)).AsSpan(0, 16));
    internal static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, JsonDefaults.Options), JsonDefaults.Options)!;

    internal static Generation Build(GameProfile source, string game, string helper, string fingerprint, bool separate = false)
    {
        if (separate && source.Id != SeparateTrainerId)
            throw new InvalidDataException("A separate trainer must use its own profile identity. The original profile was preserved.");
        var profile = Clone(source);
        var replaced = profile.Controls.Where(control => IsManagedControl(control, separate)).ToArray();
        var preserved = profile.Controls.Where(control => !IsManagedControl(control, separate)).ToArray();
        foreach (var control in preserved)
        {
            control.DisableScript ??= "";
            if (Specs.Any(spec => ControlId(spec.Key, separate) == control.Id))
                throw new InvalidDataException("A custom control has an ID reserved for an Extended control. Its content was preserved; choose another ID before upgrading.");
        }
        profile.Id = ProfileId(separate); profile.DisplayName = separate ? "Barotrauma Expedition Workshop" : "Barotrauma Extended"; profile.Archived = false;
        profile.ExecutablePath = game; profile.ExpectedSha256 = fingerprint;
        profile.LaunchExecutablePath = Path.Combine(helper, "Barotrauma.Extended.Tools.exe");
        profile.LaunchArguments = "--launch " + QuoteArgument(game);
        profile.WorkingDirectory = helper;
        profile.Controls = Specs.Select(spec => new TrainerControl
        {
            Id = ControlId(spec.Key, separate), Name = spec.Name, Kind = spec.Toggle ? ControlKind.ScriptToggle : ControlKind.Script,
            Recipe = new() { Kind = AddressKind.ModuleOffset, Module = "Barotrauma.exe" },
            Hotkey = replaced.FirstOrDefault(control => control.Id == ControlId(spec.Key, separate))?.Hotkey ?? "",
            Parameters = Parameters(spec), ScriptDefinesInputs = Parameters(spec).Count != 0,
            Script = Script(spec, game, helper, true), DisableScript = spec.Toggle ? Script(spec, game, helper, false) : ""
        }).Concat(preserved).ToList();
        return new(profile, replaced, preserved);
    }

    internal static bool IsManagedControl(TrainerControl control) => IsManagedControl(control, false);

    internal static bool IsManagedControl(TrainerControl control, bool separate)
    {
        if (control.Kind is not (ControlKind.Script or ControlKind.ScriptToggle)) return false;
        foreach (var spec in Specs)
            if (control.Id == ControlId(spec.Key, separate) && (control.Script ?? "").Split('\n').Any(line => line.Trim() == Marker + spec.Key)) return true;
        return !separate && control.Kind == ControlKind.Script && string.IsNullOrEmpty(control.DisableScript) &&
            (control.Script ?? "").Contains("using Barotrauma.Basic;", StringComparison.Ordinal) &&
            Legacy.Contains(NormalizeLegacy(control.Script ?? ""));
    }

    internal static string NormalizeLegacy(string text)
    {
        text = Regex.Replace(text, "@\"(?:\"\"|[^\"])*Barotrauma\\.exe\"", "@\"<game>\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return string.Join("\n", text.Replace("\r\n", "\n").Split('\n').Select(line => line.Trim())
            .Where(line => line.Length != 0 && !line.StartsWith("#r ", StringComparison.Ordinal) && !line.StartsWith("//", StringComparison.Ordinal)));
    }

    private static string Script(ControlSpec spec, string game, string helper, bool enabled)
    {
        var text = new StringBuilder();
        text.AppendLine("#r " + Literal(Path.Combine(helper, "Barotrauma.Extended.Client.dll").Replace('\\', '/')));
        text.AppendLine("using Barotrauma.Extended;");
        text.AppendLine(Marker + spec.Key);
        if (spec.Action == "addMoney" && spec.Amount is null)
            text.AppendLine("var amount = Inputs.Slider(\"amount\", 10000, 1, 1000000, 1, label: \"Marks to add\");");
        if (spec.Action == "spawnItem")
        {
            if (spec.Item is null)
                text.AppendLine("var item = Inputs.Text(\"item\", \"oxygentank\", label: \"Exact item identifier\");");
            text.AppendLine("var count = Inputs.Slider(\"count\", " + spec.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + ", 1, 20, 1, label: \"Quantity\");");
        }
        text.AppendLine("Cancellation.ThrowIfCancellationRequested();");
        text.AppendLine("var imageBase = Resolve(new AddressRecipe { Kind = AddressKind.ModuleOffset, Module = \"Barotrauma.exe\", Offset = 0 });");
        if (spec.Action == "openItemSpawner")
        {
            text.AppendLine("GameBridge.OpenItemSpawner(" + Literal(game) + ", imageBase);");
            text.AppendLine("Log(\"Opened the item picker.\");");
            return text.ToString();
        }
        string fields = "Action = " + Literal(spec.Action);
        if (spec.Toggle) fields += ", Enabled = " + (enabled ? "true" : "false");
        if (spec.Amount is { } amount) fields += ", Amount = " + amount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        else if (spec.Action == "addMoney") fields += ", Amount = amount";
        if (spec.Action == "spawnItem") fields += ", ItemIdentifier = " + (spec.Item is { } item ? Literal(item) : "item") + ", Count = count";
        text.AppendLine("var response = GameBridge.Run(" + Literal(game) + ", imageBase, new BridgeRequest { " + fields + " }, Cancellation);");
        text.AppendLine("Log(response.Message);");
        text.AppendLine("""
foreach (var pair in response.Values)
{
    string label = pair.Key switch
    {
        "godMode" => "God mode", "unkillable" => "Unkillable", "oxygen" => "Oxygen",
        "vitality" => "Vitality", "maxVitality" => "Maximum vitality", "stun" => "Stun",
        "bloodloss" => "Blood loss", "money" => "Campaign bank", "visibility" => "Visibility",
        "character" => "Character", "ready" => "Helper ready", "singleplayer" => "Single-player",
        "spawnStatus" => "Item request", "itemsChanged" => "Items changed", "itemsRestored" => "Items restored", _ => pair.Key
    };
    ReportState("barotrauma." + pair.Key, label, pair.Value, "Current character/campaign");
}
""");
        return text.ToString();
    }

    private static List<TrainerParameter> Parameters(ControlSpec spec)
    {
        var parameters = new List<TrainerParameter>();
        if (spec.Action == "addMoney" && spec.Amount is null)
            parameters.Add(new() { Key = "amount", Label = "Marks to add", Kind = TrainerParameterKind.Number,
                DefaultValue = "10000", Minimum = "1", Maximum = "1000000", Step = "1", UseSlider = true });
        if (spec.Action == "spawnItem")
        {
            if (spec.Item is null)
                parameters.Add(new() { Key = "item", Label = "Exact item identifier", Kind = TrainerParameterKind.Identifier, DefaultValue = "oxygentank" });
            parameters.Add(new() { Key = "count", Label = "Quantity", Kind = TrainerParameterKind.Number,
                DefaultValue = spec.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), Minimum = "1", Maximum = "20", Step = "1", UseSlider = true });
        }
        return parameters;
    }
    private static string Literal(string value) => JsonSerializer.Serialize(value);
    internal static string QuoteArgument(string value) => "\"" + Regex.Replace(value, "(\\\\*)\"", "$1$1\\\"").TrimEnd('\\') +
        new string('\\', value.Length - value.TrimEnd('\\').Length) + new string('\\', value.Length - value.TrimEnd('\\').Length) + "\"";
}
