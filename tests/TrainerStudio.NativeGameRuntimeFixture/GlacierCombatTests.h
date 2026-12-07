int fixtureHitCalls = 0, fixtureKickCalls = 0;
bool FixtureActorHit(uintptr_t target, uintptr_t hit)
{
    ++fixtureHitCalls;
    if (!(Read<uint8_t>(hit + 0x160) & 1u)) return true;
    const uintptr_t controller = Read<uintptr_t>(target + 0x1188);
    const uintptr_t actor = Read<uintptr_t>(controller + 0x40);
    return Read<float>(hit + 0x164) >= Read<float>(actor + 0x1028);
}
uintptr_t FixtureRecoilConfig(uintptr_t firearm) { ++fixtureKickCalls; return firearm + 0x300; }

void TestCombatCheats()
{
    MagazineFixture fixture;
    std::array<uintptr_t, 12> targetSlots{};
    std::array<unsigned char, 0x1400> actor{};
    std::array<unsigned char, 0x80> controller{};
    std::array<unsigned char, 0x210> hit{};
    uintptr_t actorTable = 1;
    actorPrimaryTable = Address(actorTable); actorHitTable = Address(targetSlots);
    const uintptr_t actorAddress = Address(actor), target = actorAddress + 0x28;
    Put(actor, 0, actorPrimaryTable); Put(actor, 0x28, actorHitTable);
    Put(actor, 0x28 + 0x1188, Address(controller)); Put(controller, 0x40, actorAddress);
    lethalShotRule.original = reinterpret_cast<uintptr_t>(&FixtureActorHit);
    lethalShotRule.hook = reinterpret_cast<uintptr_t>(&LethalShotHook);
    lethalShotRule.slot = Address(targetSlots) + 5 * 8; targetSlots[5] = lethalShotRule.original;
    weaponKickRule.original = reinterpret_cast<uintptr_t>(&FixtureRecoilConfig);
    weaponKickRule.hook = reinterpret_cast<uintptr_t>(&WeaponKickHook);
    weaponKickRule.slot = Address(fixture.gunTable) + 18 * 8; fixture.gunTable[18] = weaponKickRule.original;
    recoilConfigCaller = 0x13579;
    fixtureHitCalls = fixtureKickCalls = 0;
    const uintptr_t local = Address(fixture.scene.objects[0]) + 8, npc = Address(fixture.scene.objects[3]) + 8;
    const std::array<uint32_t,9> parameters{0x3F000000,0x3F800000,0x3E800000,0x3F400000,2,3,4,5,0x40800000};
    for (size_t i = 1; i <= 3; ++i) Put(fixture.scene.objects[i], FirearmOffset + 0x300, parameters);
    auto kick = [&](size_t i, uintptr_t caller) { return DispatchRecoilConfig(caller, fixture.Gun(i)); };
    auto toggle = [](const char* property, bool enabled) { return Invoke(PlayerCheat(property, Boolean(enabled))); };
    auto shot = [&](size_t gun, uintptr_t owner, bool projectile = true, float damage = 20.0f)
    {
        Put(actor, 0x1028, 100.0f); Put(hit, 8, Address(fixture.scene.objects[gun]) + 8);
        Put(hit, 0x10, owner); Put(hit, 0x160, static_cast<uint8_t>(projectile)); Put(hit, 0x164, damage);
        return reinterpret_cast<ActorHitMethod>(targetSlots[5])(target, Address(hit));
    };
    auto hp = [&] { return Read<float>(actorAddress + 0x1028); };
    Check(!shot(1, local) && hp() == 100.0f, "ordinary low-damage shot does not pass the fatal-health threshold");
    toggle(LethalShotsProperty, true);
    Check(shot(1, local) && hp() == 0.0f && shot(2, local) && hp() == 0.0f, "damaging local projectiles are lethal for two carried guns");
    Check(!shot(3, npc) && hp() == 100.0f && !shot(1,npc) && hp() == 100.0f,
        "NPC shots and mismatched recorded owners leave health alone");
    Check(!shot(3, local) && hp() == 100.0f && !shot(0, local) && hp() == 100.0f,
        "NPC-owned and non-firearm source references are rejected");
    Check(shot(1, local, false) && hp() == 100.0f && !shot(1,local,true,0) && hp() == 100.0f,
        "environmental hits and harmless projectiles keep their original outcome");
    Put(fixture.scene.objects[1], 0x358, uintptr_t{0});
    Check(!shot(1, local) && hp() == 100.0f, "a dropped gun cannot mutate the actor");
    Put(fixture.scene.objects[1], 0x358, local);
    Check(fixtureHitCalls == 10, "the original hit response runs once for every impact");
    toggle(NoWeaponKickProperty, true);
    for (size_t gun : {size_t{1},size_t{2}})
    {
        const auto source = fixture.Gun(gun) + 0x300;
        const auto filtered = kick(gun, recoilConfigCaller);
        const auto view = Read<std::array<uint32_t,9>>(filtered);
        Check(filtered != source && std::all_of(view.begin(),view.begin()+4,[](uint32_t v){return v==0;}) &&
            std::equal(view.begin()+4,view.end(),parameters.begin()+4), "zero kick removes four angular amplitudes and preserves recovery parameters");
        Check(Read<std::array<uint32_t,9>>(source) == parameters, "the shared weapon configuration remains intact");
    }
    Check(kick(3,recoilConfigCaller) == fixture.Gun(3)+0x300 && kick(1,0) == fixture.Gun(1)+0x300,
        "NPC recoil and other configuration consumers receive the original block");
    const auto status = Invoke(Request()); const auto& props = Field(Field(status,"entity"),"properties");
    Check(Real(Field(Field(props,lethalShotRule.counter),"data")) == 2 &&
        Real(Field(Field(props,weaponKickRule.counter),"data")) == 2, "combat counters measure matched shots and recoil queries independently");
    toggle(LethalShotsProperty, false);
    Check(!shot(1,local) && hp()==100.0f && fixture.gunTable[18] == weaponKickRule.hook,
        "turning off lethal shots restores actor hit dispatch independently");
    Put(fixture.scene.context, 0x60, uint64_t{1234});
    Check(kick(1,recoilConfigCaller) == fixture.Gun(1)+0x300, "a stale scene cannot modify recoil even before the next frame");
    Frame(nullptr);
    Check(fixture.gunTable[18] == weaponKickRule.original && !std::atomic_load(&weaponKickRule.selection), "scene transition restores the recoil getter");
    targetSlots[5] = reinterpret_cast<uintptr_t>(&FixtureMagazineGetter);
    Reject([&]{toggle(LethalShotsProperty,true);}, "Another component changed");
    Check(targetSlots[5] == reinterpret_cast<uintptr_t>(&FixtureMagazineGetter), "a foreign actor hook remains intact");
    Check(fixtureKickCalls == 5, "every kick query called the original getter once");
    weaponKickRule.slot = weaponKickRule.original = weaponKickRule.hook = 0;
    lethalShotRule.slot = lethalShotRule.original = lethalShotRule.hook = 0;
    actorPrimaryTable = actorHitTable = recoilConfigCaller = 0;
}
