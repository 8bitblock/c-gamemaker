string slot = Inputs.Text("slot", "special", "Skill slot (primary, secondary, utility, special)").Trim().ToLowerInvariant();
var skills = body.skillLocator ?? throw new InvalidOperationException("The survivor has no skill slots.");
var skill = slot switch
{
    "primary" => skills.primary,
    "secondary" => skills.secondary,
    "utility" => skills.utility,
    "special" => skills.special,
    _ => throw new InvalidOperationException("Choose primary, secondary, utility or special.")
};
if (skill == null || skill.get_skillDef2() == null)
    throw new InvalidOperationException($"The survivor has no assigned {slot} skill.");
int maximum = skill.get_maxStock2();
int before = skill.get_stock();
if (maximum <= 0 || before < 0) throw new InvalidOperationException("This skill does not currently accept stock.");
Cancellation.ThrowIfCancellationRequested();
if (before < maximum) skill.set_stock(maximum);
int after = skill.get_stock();
ReportState("ror2.skillStock", $"{slot} stock", $"{after}/{maximum}", "Current skill");
Log($"{slot} skill stock: {before} → {after} (current maximum {maximum}).");
