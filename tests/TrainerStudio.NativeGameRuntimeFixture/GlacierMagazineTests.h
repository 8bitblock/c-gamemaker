// Include after Scene, Invoke, PlayerCheat and ForSnapshot in GlacierTests.cpp.
int fixtureMagazineWrites = 0;
int32_t FixtureMagazineGetter(uintptr_t firearm)
{
    uint32_t mode = Read<uint32_t>(Offset(firearm, 0x398));
    auto magazines = ArrayView(Offset(firearm, 0x3A0), 4, 64);
    return Read<int32_t>(Offset(magazines.data, mode * 4));
}
int32_t FixtureMagazineCapacity(uintptr_t firearm)
{
    uint32_t mode = Read<uint32_t>(Offset(firearm, 0x398));
    auto configs = ArrayView(Offset(firearm, 0x2D0), 0x90, 64);
    return Read<int32_t>(Offset(configs.data, mode * 0x90 + 0x70));
}
void __fastcall FixtureMagazineSetter(uintptr_t firearm, int32_t count)
{
    uint32_t mode = Read<uint32_t>(Offset(firearm, 0x398));
    auto magazines = ArrayView(Offset(firearm, 0x3A0), 4, 64);
    auto target = reinterpret_cast<void*>(Offset(magazines.data, mode * 4));
    std::memcpy(target, &count, sizeof(count));
    ++fixtureMagazineWrites;
    if (expireOnWrite) authorized = false;
}
struct MagazineFixture
{
    Scene scene{4}; // local player, two carried guns, NPC gun
    std::array<uintptr_t, 32> gunTable{}, itemTable{};
    std::array<unsigned char, 64> gunType{}, gunId{}, itemType{}, itemId{};
    std::array<uintptr_t, 4> entries{};
    std::array<uintptr_t, 3> interfaces{};
    std::array<std::array<unsigned char, 0x120>, 3> configs{};
    uintptr_t previousWeaponVtable;

    MagazineFixture() : previousWeaponVtable(itemWeaponVtable)
    {
        scene.AddPlayerCheats();
        fixtureMagazineWrites = 0;
        originalMagazineSetter = &FixtureMagazineSetter;
        magazineGetter = reinterpret_cast<uintptr_t>(&FixtureMagazineGetter);
        capacityGetter = reinterpret_cast<uintptr_t>(&FixtureMagazineCapacity);
        gunTable[20] = reinterpret_cast<uintptr_t>(originalMagazineSetter);
        gunTable[21] = magazineGetter; gunTable[29] = capacityGetter;
        firearmVtable = Address(gunTable); itemWeaponVtable = Address(itemTable);
        Put(gunType, 8, uint16_t{8}); Put(gunType, 16, reinterpret_cast<uintptr_t>("IFirearm"));
        Put(itemType, 8, uint16_t{0xA00}); Put(itemType, 16, reinterpret_cast<uintptr_t>("ZHM5ItemWeapon"));
        Put(gunId, 8, Address(gunType)); Put(itemId, 8, Address(itemType));
        entries = {Address(gunId), FirearmOffset - 8, Address(itemId), static_cast<uintptr_t>(-8LL)};
        interfaces = {Address(entries), Address(entries) + sizeof(entries), Address(entries) + sizeof(entries)};
        for (size_t gun = 1; gun < scene.objects.size(); ++gun)
        {
            auto& object = scene.objects[gun];
            Put(scene.types[gun], 0x20, Address(interfaces));
            Put(object, 0, itemWeaponVtable); Put(object, FirearmOffset, firearmVtable);
            Put(object, 0x358, gun == 3 ? Address(scene.objects[3]) + 8 : Address(scene.objects[0]) + 8);
            uint32_t mode = gun == 2 ? 1u : 0u;
            Put(object, FirearmOffset + 0x398, mode);
            Put(object, FirearmOffset + 0x3A0, int32_t{3});
            Put(object, FirearmOffset + 0x3A4, int32_t{9});
            Put(object, FirearmOffset + 0x3B0, (UINT64_C(1) << 62) | 2u);
            auto& config = configs[gun - 1];
            Put(config, 0x70, int32_t{7}); Put(config, 0x100, int32_t{30});
            Put(object, FirearmOffset + 0x2D0, Address(config));
            Put(object, FirearmOffset + 0x2D8, Address(config) + config.size());
            Put(object, FirearmOffset + 0x2E0, Address(config) + config.size());
        }
    }
    ~MagazineFixture()
    {
        std::atomic_store(&magazineScope, std::shared_ptr<MagazineScope>{});
        originalMagazineSetter = nullptr; magazineGetter = capacityGetter = firearmVtable = 0;
        itemWeaponVtable = previousWeaponVtable;
    }
    uintptr_t Gun(size_t i) { return Address(scene.objects.at(i)) + FirearmOffset; }
    Value GunSnapshot(size_t i) { return Snapshot(ResolveReference(Address(scene.objects.at(i)) + 8), true); }
    Value Refill(size_t i, int capacity)
    { return ForSnapshot(PlayerCheat(LoadedRoundsProperty, Numeric(capacity)), GunSnapshot(i)); }
    int Loaded(size_t i) { return FixtureMagazineGetter(Gun(i)); }
    void Shoot(size_t i)
    {
        uintptr_t firearm = Gun(i);
        auto setter = reinterpret_cast<MagazineSetter>(Read<uintptr_t>(Offset(Read<uintptr_t>(firearm), 20 * 8)));
        setter(firearm, Loaded(i) - 1); // current executable's three measured firing call sites
    }
};

void TestQualifiedMagazines()
{
    {
        MagazineFixture fixture;
        auto status = Invoke(PlayerCheat(NoReloadProperty, Boolean(true)));
        Check(Field(Field(Field(Field(status, "entity"), "properties"), NoReloadProperty), "data").boolean,
            "no reload enables via the current player");
        for (int i = 0; i < 10; ++i) { fixture.Shoot(1); fixture.Shoot(2); }
        Check(fixture.Loaded(1) == 7 && fixture.Loaded(2) == 30,
            "firing two different owned weapons preserves each actual magazine capacity");
        Check(std::atomic_load(&magazineScope)->prevented.load() == 20 && fixtureMagazineWrites == 20,
            "each protected decrease calls the original setter once and increments its evidence count");
        Check(Real(Field(Field(Field(fixture.GunSnapshot(2), "properties"), LoadedRoundsProperty), "data")) == 30,
            "owned weapon inspection reads the switched weapon's selected magazine");
        fixture.Shoot(3);
        Check(fixture.Loaded(3) == 2, "NPC shots keep the engine's submitted count");
        Check(!Field(fixture.GunSnapshot(3), "properties").Find(LoadedRoundsProperty),
            "the refill property is absent from NPC weapons");
        Put(fixture.scene.objects[1], 0x358, uintptr_t{0});
        fixture.Shoot(1);
        Check(fixture.Loaded(1) == 6, "dropped weapons immediately lose the player's filter");
        Put(fixture.scene.objects[3], 0x358, Address(fixture.scene.objects[0]) + 8);
        fixture.Shoot(3);
        Check(fixture.Loaded(3) == 7, "a newly acquired weapon is protected by the same enabled option");
        Invoke(PlayerCheat(NoReloadProperty, Boolean(false)));
        fixture.Shoot(2);
        Check(fixture.Loaded(2) == 29 && fixture.gunTable[20] == reinterpret_cast<uintptr_t>(&FixtureMagazineSetter),
            "Off restores original setter dispatch and normal ammunition use");
    }
    {
        MagazineFixture fixture;
        Put(fixture.scene.objects[1], FirearmOffset + 0x3A0, int32_t{0});
        Invoke(fixture.Refill(1, 7)); Invoke(fixture.Refill(1, 7));
        Check(fixture.Loaded(1) == 7 && fixtureMagazineWrites == 1,
            "an initially empty magazine fills through one engine setter and a repeated full refill is idempotent");
        Reject([&] { Invoke(fixture.Refill(3, 7)); }, "carried by the current local player");
        Reject([&] { Invoke(fixture.Refill(1, 99)); }, "full magazine capacity");
        Check(fixtureMagazineWrites == 1, "invalid targets and oversize magazine requests do not write");
        Put(fixture.scene.objects[2], FirearmOffset + 0x398, uint32_t{2});
        Check(!Field(fixture.GunSnapshot(2), "properties").Find(LoadedRoundsProperty),
            "an out-of-range active configuration cannot expose a writable magazine");
        authorized = false;
        Reject([] { Invoke(PlayerCheat(NoReloadProperty, Boolean(true))); }, "authorization expired");
        Check(fixture.gunTable[20] == reinterpret_cast<uintptr_t>(&FixtureMagazineSetter), "expired authorization cannot install a filter");
        authorized = true;
        expireOnWrite = true;
        Put(fixture.scene.objects[1], FirearmOffset + 0x3A0, int32_t{0});
        Reject([&] { Invoke(fixture.Refill(1, 7)); }, "authorization expired");
        Check(fixture.Loaded(1) == 7 && fixtureMagazineWrites == 2, "a refill interrupted after submission is not replayed");
    }
    {
        MagazineFixture fixture;
        Invoke(PlayerCheat(NoReloadProperty, Boolean(true)));
        Put(fixture.scene.context, 0x60, uint64_t{1337});
        fixture.Shoot(1);
        Check(fixture.Loaded(1) == 2, "a changed scene fails open even before the next engine frame");
        Frame(nullptr);
        Check(!std::atomic_load(&magazineScope) && fixture.gunTable[20] == reinterpret_cast<uintptr_t>(&FixtureMagazineSetter),
            "the next frame clears the old scene's no-reload target and restores the original setter");
        fixture.gunTable[20] = reinterpret_cast<uintptr_t>(&FixtureScalarSetter);
        Reject([] { Invoke(PlayerCheat(NoReloadProperty, Boolean(true))); }, "Another component changed");
        Check(fixture.gunTable[20] == reinterpret_cast<uintptr_t>(&FixtureScalarSetter),
            "an unrelated firearm hook is preserved");
    }
}
