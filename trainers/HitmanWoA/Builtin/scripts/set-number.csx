string name = Inputs.Text("property", "", "Exact player property name from Inspect player").Trim();
string expectedType = Inputs.Text("type", "", "Exact reflected type (e.g. float32 or int32)").Trim();
double value = Inputs.Number<double>("value", 0, "New numeric value");
if (string.IsNullOrWhiteSpace(name) || !double.IsFinite(value)) throw new InvalidOperationException("Choose an observed player property and a finite number.");
var player = game.Player.Inspect();
if (!player.Properties.TryGetValue(name, out var property) || property.Type != expectedType || property.Data.ValueKind != JsonValueKind.Number)
    throw new InvalidOperationException("Inspect player first and copy this property's exact name and numeric type.");
var entity = game.Entities.Get(player);
if (expectedType != "float32" && expectedType != "float64" && value != Math.Truncate(value))
    throw new InvalidOperationException("An integer property needs a whole number.");
string actual;
switch (expectedType)
{
    case "float32":
        if (!float.IsFinite((float)value)) throw new InvalidOperationException("The value does not fit float32.");
        actual = entity.Set(name, (float)value).ToString("R", CultureInfo.InvariantCulture); break;
    case "float64": actual = entity.Set(name, value).ToString("R", CultureInfo.InvariantCulture); break;
    case "int8": actual = entity.Set(name, checked((sbyte)value)).ToString(CultureInfo.InvariantCulture); break;
    case "uint8": actual = entity.Set(name, checked((byte)value)).ToString(CultureInfo.InvariantCulture); break;
    case "int16": actual = entity.Set(name, checked((short)value)).ToString(CultureInfo.InvariantCulture); break;
    case "uint16": actual = entity.Set(name, checked((ushort)value)).ToString(CultureInfo.InvariantCulture); break;
    case "int32": actual = entity.Set(name, checked((int)value)).ToString(CultureInfo.InvariantCulture); break;
    case "uint32": actual = entity.Set(name, checked((uint)value)).ToString(CultureInfo.InvariantCulture); break;
    default: throw new InvalidOperationException("Supported numeric types: int8/16/32, uint8/16/32, float32 and float64. Other types are left unchanged.");
}
ReportState("hitman.property", "Last player property", name + " = " + actual, expectedType);
Log(name + ": " + property.Data.GetRawText() + " -> " + actual + ". This confirms property read-back; gameplay meaning depends on the property.");
