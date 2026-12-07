// Exact-build firearm queries. The original getter still runs once for every
// caller. Only its return value at a qualified player shot site is adjusted.
constexpr char NoSpreadProperty[] = "trainer.NoSpread";
constexpr char RapidFireProperty[] = "trainer.RapidFire";
constexpr char FireRateProperty[] = "trainer.FireRate";
using SpreadGetter = float (*)(uintptr_t, float, unsigned char);
using IntervalGetter = float (*)(uintptr_t);

struct FirearmSelection : MagazineScope { float rate = 1.0f; };

struct FirearmRule
{
    const char* property;
    const char* counter;
    uintptr_t slot = 0;
    uintptr_t original = 0;
    uintptr_t hook = 0;
    // The magazine helper already qualifies local-player and scene ownership
    // on engine threads. Each rule keeps an independent selection and count.
    std::shared_ptr<FirearmSelection> selection{};
};
FirearmRule spreadRule{NoSpreadProperty, "trainer.SpreadAdjustments"};
FirearmRule rapidFireRule{RapidFireProperty, "trainer.CooldownAdjustments"};
uintptr_t projectileSpreadCaller = 0;
std::array<uintptr_t, 4> firingIntervalCallers{};

std::shared_ptr<FirearmSelection> ActiveFirearmOwner(FirearmRule& rule, uintptr_t firearm)
{
    auto selected = std::atomic_load(&rule.selection);
    if (!selected) return {};
    try
    {
        if (Read<uintptr_t>(firearm) == firearmVtable && MagazineOwner(firearm, selected->player.reference) &&
            MagazineScopeLive(*selected) && std::atomic_load(&rule.selection) == selected)
            return selected;
    }
    catch (const std::exception&) { } // A transition keeps the engine's result.
    return {};
}
float DispatchPlayerSpread(uintptr_t caller, uintptr_t firearm, float factor, unsigned char projectile)
{
    const float spread = reinterpret_cast<SpreadGetter>(spreadRule.original)(firearm, factor, projectile);
    if (caller == projectileSpreadCaller && projectile == 1 && std::isfinite(spread) && spread > 0)
    {
        if (auto selected = ActiveFirearmOwner(spreadRule, firearm))
        {
            selected->prevented.fetch_add(1, std::memory_order_relaxed);
            return 0.0f;
        }
    }
    return spread;
}
__declspec(noinline) float PlayerSpreadHook(uintptr_t firearm, float factor, unsigned char projectile)
{
    return DispatchPlayerSpread(reinterpret_cast<uintptr_t>(_ReturnAddress()), firearm, factor, projectile);
}
float DispatchPlayerFireInterval(uintptr_t caller, uintptr_t firearm)
{
    const float interval = reinterpret_cast<IntervalGetter>(rapidFireRule.original)(firearm);
    if (interval > 0 && std::isnormal(interval) &&
        std::find(firingIntervalCallers.begin(), firingIntervalCallers.end(), caller) != firingIntervalCallers.end())
    {
        if (auto selected = ActiveFirearmOwner(rapidFireRule, firearm))
        {
            const float adjusted = interval / selected->rate;
            if (!std::isnormal(adjusted)) return interval;
            selected->prevented.fetch_add(1, std::memory_order_relaxed);
            return adjusted;
        }
    }
    return interval;
}
__declspec(noinline) float PlayerFireIntervalHook(uintptr_t firearm)
{
    return DispatchPlayerFireInterval(reinterpret_cast<uintptr_t>(_ReturnAddress()), firearm);
}

bool IsAimProperty(const std::string& name)
{
    return name == NoSpreadProperty || name == RapidFireProperty || name == FireRateProperty;
}
void ReleaseFirearmRule(FirearmRule& rule)
{
    std::atomic_store(&rule.selection, std::shared_ptr<FirearmSelection>{});
    if (rule.slot && Read<uintptr_t>(rule.slot) == rule.hook)
        ExchangeHookSlot(rule.slot, rule.hook, rule.original);
}
void RefreshFirearmRule(FirearmRule& rule, bool sceneFailed) noexcept
{
    auto selected = std::atomic_load(&rule.selection);
    if (selected && (sceneFailed || selected->serial != sceneSerial || sceneStage != 8))
    {
        try { ReleaseFirearmRule(rule); }
        catch (const std::exception&) { } // The owner was cleared before restoring the slot.
    }
}
void AimFrame(bool sceneFailed) noexcept
{
    RefreshFirearmRule(spreadRule, sceneFailed);
    RefreshFirearmRule(rapidFireRule, sceneFailed);
}
std::shared_ptr<FirearmSelection> AddFirearmRuleStatus(Value& values, const Entity& entity, FirearmRule& rule)
{
    if (!rule.slot) return {};
    if (values.Find(rule.property) || values.Find(rule.counter)) Fail("A firearm trainer property is already present.");
    auto selected = std::atomic_load(&rule.selection);
    bool active = selected && selected->serial == sceneSerial && selected->player.reference == entity.reference &&
        selected->player.type == entity.type && selected->player.id == entity.id && Read<uintptr_t>(rule.slot) == rule.hook;
    values.members.emplace_back(rule.property, Object({{"type", String("bool")}, {"data", Boolean(active)}}));
    values.members.emplace_back(rule.counter, Object({{"type", String("uint32")}, {"data", Numeric(active ? selected->prevented.load() : 0u)}}));
    return active ? selected : nullptr;
}
void AddAimProperties(Value& values, const Entity& entity, const std::vector<Interface>& interfaces)
{
    if ((!spreadRule.slot && !rapidFireRule.slot) || !QualifiedCurrentHitman(entity, interfaces)) return;
    AddFirearmRuleStatus(values, entity, spreadRule);
    auto rate = AddFirearmRuleStatus(values, entity, rapidFireRule);
    if (rapidFireRule.slot)
    {
        if (values.Find(FireRateProperty)) Fail("A reflected property conflicts with the fire rate setting.");
        values.members.emplace_back(FireRateProperty, Object({{"type", String("float32")}, {"data", Numeric(rate ? rate->rate : 1.0f)}}));
    }
}
void SetFirearmRule(FirearmRule& rule, Job& job, const Entity& entity, const std::string& generation, const Value& value, float rate = 1.0f)
{
    if (value.kind != Kind::Bool) Fail("Choose a firearm option with an on/off value.");
    if (!rule.slot || !rule.original || !QualifiedCurrentHitman(entity, Interfaces(entity)))
        Fail("This firearm option requires its qualified engine method and current local player.");
    auto next = std::make_shared<FirearmSelection>();
    next->rate = rate;
    next->player = entity; next->context = sceneContext; next->scene = sceneReference;
    next->resource = sceneResource; next->serial = sceneSerial;
    BeforeMutation(job, entity, generation);
    if (!MagazineScopeLive(*next)) Fail("The local player or mission changed during the firearm request.");
    if (value.boolean)
    {
        ExchangeHookSlot(rule.slot, rule.original, rule.hook);
        auto previous = std::atomic_load(&rule.selection);
        if (!previous || previous->serial != sceneSerial || previous->player.reference != entity.reference ||
            previous->player.type != entity.type || previous->player.id != entity.id || previous->rate != next->rate)
            std::atomic_store(&rule.selection, next);
    }
    else ReleaseFirearmRule(rule);
    CheckJob(job);
}
void SetAim(Job& job, const Entity& entity, const std::string& generation, const std::string& name, const Value& value)
{
    if (!IsAimProperty(name)) Fail("Unknown firearm option.");
    if (name == FireRateProperty)
    {
        const double rate = Real(value);
        if (!std::isfinite(rate) || rate < 0.25 || rate > 5.0) Fail("Choose a fire rate between 25% and 500%.");
        const float desired = static_cast<float>(rate);
        SetFirearmRule(rapidFireRule, job, entity, generation, Boolean(desired != 1.0f), desired);
        return;
    }
    // Older editable controls set the boolean to select the original 2x rate.
    SetFirearmRule(name == NoSpreadProperty ? spreadRule : rapidFireRule, job, entity, generation, value,
        name == RapidFireProperty ? 2.0f : 1.0f);
}
void InitializeAim()
{
    // The projectile direction routine calls IFirearm slot 78 and scales
    // its random angular displacement by the float result. This selector
    // leaves other spread queries (such as interface/UI inspection) intact.
    Anchor(0x71250B, "4C8D8F20090000F30F117C24204C8D45A0488BCF488D55B0E8E8E5FFFF");
    Anchor(0x710B1B, "F30F108C24D00000004881C108050000");
    Anchor(0x710B40, "488B0141B001FF9070020000803DB9A7A702000F28F0");
    Anchor(0x710CBE, "F30F109C24B0000000F30F5C1DC9868A01");
    Anchor(0x710CDE, "410F59ECF30F59DE");
    Anchor(0x70F2EF, "488BD9410FB6F0488B8950FEFFFF4885C90F848F000000488D15437FF103E8BE3A8000");
    // The cooldown predicate and automatic/burst timing both request slot
    // 60. A positive interval is required by the burst division.
    Anchor(0x711C80, "F30F108150040000C3");
    Anchor(0x70E48C, "FF90E0010000F30F590552B58A01F3480F2CC848038B48040000");
    Anchor(0x71186F, "488B06488BCEFF90E0010000F30F590569818A01F3480F2CC848038B5009000048390DBA9AA702");
    Anchor(0x7118B6, "488B06488BCEFF90E00100000F2FF0763F488B06488BCEFF90E0010000F30F5EF0");
    Anchor(0x711910, "B201488BCBE89603000084C07408FFC73BFD7CEC");
    projectileSpreadCaller = imageBase + 0x710B4C;
    firingIntervalCallers = {imageBase + 0x70E492, imageBase + 0x71187B, imageBase + 0x7118C2, imageBase + 0x7118D3};
    spreadRule.slot = Offset(firearmVtable, 78 * 8);
    spreadRule.original = imageBase + 0x70F2E0;
    spreadRule.hook = reinterpret_cast<uintptr_t>(&PlayerSpreadHook);
    rapidFireRule.slot = Offset(firearmVtable, 60 * 8);
    rapidFireRule.original = imageBase + 0x711C80;
    rapidFireRule.hook = reinterpret_cast<uintptr_t>(&PlayerFireIntervalHook);
}
