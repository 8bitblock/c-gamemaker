#r "trainer-helper:17137b155871a229c279fa368dcc739ede479b05f9f94fe12e5908fc6cc4cb36"
using System;
using System.Globalization;

Cancellation.ThrowIfCancellationRequested();
var game = new BloonsTD6TowerAndPowerWorkshopGame(Api);
var match = game.Types.InGame.instance;
if (match == null || match.bridge == null)
    throw new InvalidOperationException("Start a single player match first.");
var bridge = match.bridge;
if (match.get_IsCoop() || match.coopGame != null || bridge.get_IsSpectatorMode() || bridge.GetPlayerCount() != 1)
    throw new InvalidOperationException("This control requires one local player.");
if (match.get_IsActiveRace())
    throw new InvalidOperationException("This control is unavailable during a race.");
var simulation = bridge.get_Simulation();
var player = match.get_PlayerOne();
if (simulation == null || simulation.model == null || simulation.get_IsDestroyed() || simulation.get_GameOver() || player == null)
    throw new InvalidOperationException("An active match is required.");
int inputId = player.get_inputId();

float amount = Inputs.Slider<float>("amount", 5000f, 100f, 1000000f, 100f, "Hero XP");
if (float.IsNaN(amount) || float.IsInfinity(amount) || amount < 100f || amount > 1000000f)
    throw new InvalidOperationException("Choose between 100 and 1,000,000 hero XP.");
var menu = player.get_towerSelectionMenu();
var selected = menu == null ? null : menu.get_SelectedTower();
var tower = selected == null ? null : selected.tower;
var heroLink = selected == null ? null : selected.hero;
var hero = heroLink == null ? null : heroLink.hero;
if (tower == null || tower.get_owner() != inputId || hero == null || hero.get_IsDestroyed() || !tower.towerModel.IsHero())
    throw new InvalidOperationException("Select your placed hero in the game first.");
int beforeLevel = hero.GetHeroLevel();
float beforeXp = hero.totalXp;
if (beforeLevel >= hero.maxLevel || hero.upgrade == null)
    throw new InvalidOperationException("This hero has reached its available level limit.");
if (!float.IsFinite(beforeXp) || beforeXp < 0f)
    throw new InvalidOperationException("The selected hero's current XP could not be verified.");
Cancellation.ThrowIfCancellationRequested();
if (simulation.sandbox)
{
    // Stock Hero.AddXp skips Sandbox. Its normal path scales the amount and credits
    // the relative and cumulative XP fields before calling the native level checker.
    float relative = hero.xp;
    float earned = amount * hero.heroModel.xpScale * hero.xpBonus;
    float nextRelative = relative + earned, nextTotal = beforeXp + earned;
    if (!float.IsFinite(relative) || relative < 0f || !float.IsFinite(nextRelative) ||
        !float.IsFinite(nextTotal) || nextRelative <= relative || nextTotal <= beforeXp)
        throw new InvalidOperationException("This hero cannot earn the requested XP in this match.");
    hero.xp = nextRelative;
    try
    {
        hero.totalXp = nextTotal;
    }
    catch
    {
        if (hero.totalXp == beforeXp && hero.xp == nextRelative) hero.xp = relative;
        throw;
    }
    hero.CheckForLevelUp();
}
else
{
    hero.AddXp(amount);
}
int afterLevel = hero.GetHeroLevel();
float afterXp = hero.totalXp;
if (!float.IsFinite(afterXp) || afterLevel < beforeLevel || (afterXp <= beforeXp && afterLevel == beforeLevel))
    throw new InvalidOperationException("The game did not confirm any XP or level gain for the selected hero.");
ReportState("btd6.heroLevel", "Hero level", afterLevel.ToString(CultureInfo.InvariantCulture), tower.towerModel.get_BaseId());
ReportState("btd6.heroXp", "Hero total XP", afterXp.ToString("0.##", CultureInfo.InvariantCulture));
Log(FormattableString.Invariant($"Granted {amount:0.##} base XP. Hero level {beforeLevel} -> {afterLevel}, cumulative XP {beforeXp:0.##} -> {afterXp:0.##}."));
if (afterLevel > beforeLevel)
    Log("The game's cumulative XP also includes the thresholds crossed while leveling up.");

