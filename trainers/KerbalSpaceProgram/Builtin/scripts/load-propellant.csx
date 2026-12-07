string selected = Inputs.Text("resource", "LiquidFuel", "Propellant (LiquidFuel, Oxidizer or XenonGas)").Trim();
int units = Inputs.Number<int>("units", 500, "Units to add (1–100,000)");
string resource = selected.ToUpperInvariant() switch {
    "LIQUIDFUEL" => "LiquidFuel", "OXIDIZER" => "Oxidizer", "XENONGAS" => "XenonGas",
    _ => throw new InvalidOperationException("Choose LiquidFuel, Oxidizer or XenonGas.")
};
LoadResource(resource, units);
