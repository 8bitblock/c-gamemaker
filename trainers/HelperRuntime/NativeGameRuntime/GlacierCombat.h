// Exact-build combat callbacks. The hit record carries the weapon and its owner
// at impact. The recoil controller independently requests four kick amplitudes.
constexpr char LethalShotsProperty[] = "trainer.LethalShots";
constexpr char NoWeaponKickProperty[] = "trainer.NoWeaponKick";
FirearmRule lethalShotRule{LethalShotsProperty, "trainer.LethalShotHits"};
FirearmRule weaponKickRule{NoWeaponKickProperty, "trainer.WeaponKicksSuppressed"};
uintptr_t actorPrimaryTable = 0, actorHitTable = 0, recoilConfigCaller = 0;
using ActorHitMethod = bool(*)(uintptr_t, uintptr_t);
using RecoilConfigGetter = uintptr_t(*)(uintptr_t);

uintptr_t DispatchRecoilConfig(uintptr_t caller, uintptr_t firearm)
{
    const uintptr_t config = reinterpret_cast<RecoilConfigGetter>(weaponKickRule.original)(firearm);
    if (caller != recoilConfigCaller || config != firearm + 0x300) return config;
    if (auto selected = ActiveFirearmOwner(weaponKickRule, firearm))
    {
        try
        {
            // The qualified recoil routine makes no further call while using
            // this block. Preserve its five timing/limit fields and shared
            // weapon definition. Concurrent game threads get separate views.
            thread_local std::array<uint32_t, 9> shotConfig{};
            ReadMemory(config, shotConfig.data(), sizeof(shotConfig));
            if (std::atomic_load(&weaponKickRule.selection) != selected || Read<uintptr_t>(weaponKickRule.slot) != weaponKickRule.hook)
                return config;
            std::fill_n(shotConfig.begin(), 4, 0u);
            selected->prevented.fetch_add(1, std::memory_order_relaxed);
            return reinterpret_cast<uintptr_t>(shotConfig.data());
        }
        catch (const std::exception&) { }
    }
    return config;
}
__declspec(noinline) uintptr_t WeaponKickHook(uintptr_t firearm)
{
    return DispatchRecoilConfig(reinterpret_cast<uintptr_t>(_ReturnAddress()), firearm);
}

bool ClearActorHitPoints(uintptr_t address, float expected)
{
    long bits = 0;
    static_assert(sizeof(bits) == sizeof(expected));
    std::memcpy(&bits, &expected, sizeof(bits));
    __try { return InterlockedCompareExchange(reinterpret_cast<volatile long*>(address), 0, bits) == bits; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
void ApplyLethalShot(uintptr_t target, uintptr_t hit, const std::shared_ptr<MagazineScope>& selected)
{
    // ZActor::YouGotHit itself tests this projectile flag and obtains the
    // explicit damage. Environmental hits and zero-damage projectiles pass.
    if (!(Read<uint8_t>(Offset(hit, 0x160)) & 1u)) return;
    float damage = Read<float>(Offset(hit, 0x164));
    if (!std::isfinite(damage) || damage <= 0) return;
    const uintptr_t firingOwner = Read<uintptr_t>(Offset(hit, 0x10));
    if (!firingOwner || NormalizeReference(firingOwner) != selected->player.reference || !MagazineScopeLive(*selected)) return;

    Entity weapon = ResolveReference(Read<uintptr_t>(Offset(hit, 8)));
    uintptr_t gun = OwnedMagazine(Interfaces(weapon));
    if (!gun || !MagazineOwner(gun, selected->player.reference)) return;
    const uintptr_t actor = Offset(target, -0x28);
    if (Read<uintptr_t>(target) != actorHitTable || Read<uintptr_t>(actor) != actorPrimaryTable ||
        NormalizeReference(Offset(actor, 8)) == selected->player.reference) return;
    // This is the original method's controller back-reference and exact
    // current-health operand. Reject a changing actor or non-canonical value.
    uintptr_t controller = Read<uintptr_t>(Offset(target, 0x1188));
    if (!controller || Read<uintptr_t>(Offset(controller, 0x40)) != actor) return;
    const uintptr_t health = Offset(actor, 0x1028);
    const float current = Read<float>(health);
    if (!std::isfinite(current) || current <= 0 || (health % alignof(float)) != 0) return;
    if (Read<uintptr_t>(lethalShotRule.slot) != lethalShotRule.hook || std::atomic_load(&lethalShotRule.selection) != selected) return;
    if (ClearActorHitPoints(health, current)) selected->prevented.fetch_add(1, std::memory_order_relaxed);
}
bool LethalShotHook(uintptr_t target, uintptr_t hit)
{
    if (auto selected = std::atomic_load(&lethalShotRule.selection))
    {
        try { ApplyLethalShot(target, hit, selected); }
        catch (const std::exception&) { } // Unqualified hits follow the original path.
    }
    return reinterpret_cast<ActorHitMethod>(lethalShotRule.original)(target, hit);
}

bool IsCombatProperty(const std::string& name) { return name == LethalShotsProperty || name == NoWeaponKickProperty; }
void AddCombatProperties(Value& values, const Entity& entity, const std::vector<Interface>& interfaces)
{
    if ((!lethalShotRule.slot && !weaponKickRule.slot) || !QualifiedCurrentHitman(entity, interfaces)) return;
    AddFirearmRuleStatus(values, entity, lethalShotRule);
    AddFirearmRuleStatus(values, entity, weaponKickRule);
}
void SetCombat(Job& job, const Entity& entity, const std::string& generation, const std::string& name, const Value& value)
{
    if (!IsCombatProperty(name)) Fail("Unknown combat option.");
    SetFirearmRule(name == LethalShotsProperty ? lethalShotRule : weaponKickRule, job, entity, generation, value);
}
void CombatFrame(bool sceneFailed) noexcept
{
    RefreshFirearmRule(lethalShotRule, sceneFailed);
    RefreshFirearmRule(weaponKickRule, sceneFailed);
}
void InitializeCombat()
{
    Anchor(0x6F628E, "488B4A084881C1080500000F297C2440440F29442430440F294C2420488B01FF9090000000");
    Anchor(0x70D460, "488D8100030000C3");
    Anchor(0x6F6321, "F3410F594804");
    Anchor(0x6F6341, "F3410F5900");
    Anchor(0x6F6355, "488943488BC2F3450F59400C2500007F000BC1F3450F594808");
    recoilConfigCaller = imageBase + 0x6F62B3;
    weaponKickRule.slot = Offset(firearmVtable, 18 * 8);
    weaponKickRule.original = imageBase + 0x70D460;
    weaponKickRule.hook = reinterpret_cast<uintptr_t>(&WeaponKickHook);

    Anchor(0x154EDA, "488B9988110000488BFA488D4B58E8C37FF8FFF68760010000017425");
    Anchor(0x154EF6, "488BD7488BCBE86FD0F6FF488B43400F2F8028100000730D");
    Anchor(0xC1F84, "488B7140488BFA0F29742450488BCA0F297C2440440F29442430E88D89FC00");
    Anchor(0x108A930, "F68160010000017409F30F108164010000C3");
    const uintptr_t hitTable = imageBase + 0x1D68340;
    const uintptr_t locator = imageBase + 0x200B4B0;
    struct HitField { uint32_t record, type, offset; const char* name; };
    for (const HitField& field : std::array<HitField, 3>{{
        {0x1F46308,0x4627E90,0x08,"m_rWeapon"}, {0x1F46340,0x4627E90,0x10,"m_rWeaponOwner"},
        {0x1F465E0,0x4653680,0x160,"m_Projectile"}}})
    {
        const uintptr_t record = imageBase + field.record;
        if (CString(Read<uintptr_t>(record), 64) != field.name || Read<uintptr_t>(record + 16) != imageBase + field.type ||
            Read<uint64_t>(record + 24) != field.offset) return;
    }
    if (Read<uintptr_t>(hitTable - 8) != locator || Read<uint32_t>(locator + 4) != 0x28 ||
        Read<uint32_t>(locator + 12) != 0x2547050 || CString(imageBase + 0x2547050 + 16, 64) != ".?AVZActor@@") return;
    actorHitTable = hitTable; actorPrimaryTable = imageBase + 0x1D680C8;
    lethalShotRule.slot = hitTable + 5 * 8;
    lethalShotRule.original = imageBase + 0x154ED0;
    lethalShotRule.hook = reinterpret_cast<uintptr_t>(&LethalShotHook);
}
