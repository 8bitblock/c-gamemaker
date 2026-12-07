string id = Inputs.Text("id", "SR", "Ability ID from Inspect fleet abilities").Trim().ToUpperInvariant();
int desired = Inputs.Number<int>("cost", 1, "Effective cost (0–30, or -1 to restore)");
RequireSoloBattle("Adjust an ability's energy cost");
if (string.IsNullOrEmpty(id) || id.Length > 32 || desired < -1 || desired > 30)
    throw new InvalidOperationException("Use a fleet ability ID and a cost from 0 to 30, or -1 to restore its base cost.");
var ability = human.FindAbility(id) ?? throw new InvalidOperationException("This ability is not in your fleet. Inspect fleet abilities lists available IDs.");
int baseCost = ability.get_cost();
int effective = human.GetCostForAbility(ability);
// LoadAbilities populates the player's own list only for matches with dynamic costs.
bool dynamicCosts = human.m_Abilities?.Page(0, 1).Count > 0;
var definition = ability.get_descriptor();
int adjusted = desired == -1 ? (dynamicCosts ? definition.dynamicCost : definition.cost) : checked(desired + (baseCost - effective));
if (adjusted < 0 || adjusted > 128) throw new InvalidOperationException("The game's ability cost is outside the supported range.");
RequireHumanTurn();
ability.set_cost(adjusted);
int after = human.GetCostForAbility(ability);
if (desired >= 0 && after != desired) throw new InvalidOperationException($"The active fleet now charges {after} energy. Check it before repeating.");
ReportState("battleship.abilityCost", id, after.ToString(), "Your fleet's current energy cost");
