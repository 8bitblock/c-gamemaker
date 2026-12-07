var skills = body.skillLocator ?? throw new InvalidOperationException("The survivor has no skill slots.");
var slots = skills.allSkills?.Page(0, 64) ?? throw new InvalidOperationException("The survivor's skill list is unavailable.");
bool eligible = false;
foreach (var skill in slots)
{
    if (skill == null || !skill.CanApplyAmmoPack()) continue;
    eligible = true;
    break;
}
if (eligible)
{
    Cancellation.ThrowIfCancellationRequested();
    skills.ApplyAmmoPack();
    Log("Applied one ammo pack. The game recharges each eligible skill by its own stock increment.");
}
else Log("All current skills are full or ineligible for an ammo pack.");
