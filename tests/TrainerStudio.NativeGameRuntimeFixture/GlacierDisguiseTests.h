int fixtureDisguiseCalls = 0;
void FixtureEquipDisguise(uintptr_t player, OutfitRef* value, int charset, int variation, bool modifiers, bool ignoreChange)
{
    ++fixtureDisguiseCalls;
    if (modifiers || ignoreChange) return;
    std::memcpy(reinterpret_cast<void*>(player + 0x1010), value, sizeof(*value));
    std::memcpy(reinterpret_cast<void*>(player + 0x1020), &charset, sizeof(charset));
    std::memcpy(reinterpret_cast<void*>(player + 0x1024), &variation, sizeof(variation));
    (*value)[0] = 0; // The game consumes the caller's temporary pair.
    if (expireOnWrite) authorized = false;
}
struct FixtureWearableKit
{
    std::array<unsigned char, 0x220> kit{};
    std::array<unsigned char, 0x40> collection{}, hero{}, variation{};
    std::array<OutfitRef, 3> characters{};
    OutfitRef entry{};
    void Init(uintptr_t type, const char* title)
    {
        for (size_t i = 0; i < 4; ++i)
        {
            auto* object = std::array<unsigned char*, 4>{kit.data(), collection.data(), hero.data(), variation.data()}[i];
            std::memcpy(object, &disguiseKitTables[i], 8); std::memcpy(object + 8, &type, 8);
        }
        entry = {Address(kit) + 8, Address(kit)};
        Put(kit, 0x50, NativeString{static_cast<uint32_t>(std::strlen(title)), 0, reinterpret_cast<uintptr_t>(title)});
        Put(kit, 0x90, OutfitRef{Address(collection) + 8, Address(collection)});
        Put(kit, 0xA0, (UINT64_C(1) << 62) | 1u); Put(kit, 0xA9, uint8_t{1});
        characters[2] = {Address(hero) + 8, Address(hero)};
        Put(collection, 0x18, Address(characters)); Put(collection, 0x20, Address(characters) + sizeof(characters));
        Put(collection, 0x28, Address(characters) + sizeof(characters));
        Put(hero, 0x18, OutfitRef{Address(variation) + 8, Address(variation)});
        Put(hero, 0x28, (UINT64_C(1) << 62) | 1u); Put(variation, 0x18, uint64_t{12345});
    }
};
void TestNearbyDisguise()
{
    Scene scene(3); scene.AddPlayerCheats(); std::array<uintptr_t, 5> tables{};
    auto oldManager = npcManager, oldManagerTable = npcManagerVtable;
    std::vector<unsigned char> manager(0x3EB0, 0);
    npcManager = reinterpret_cast<uintptr_t>(manager.data()); npcManagerVtable = Address(tables);
    std::memcpy(manager.data(), &npcManagerVtable, 8);
    disguiseActorTable = Address(scene.vtable); disguiseSpatialType = Address(scene.spatialId);
    for (size_t i = 0; i < 4; ++i) disguiseKitTables[i] = Address(tables) + (i + 1) * 8;
    disguiseSetter = reinterpret_cast<uintptr_t>(&FixtureEquipDisguise);
    FixtureWearableKit suit, nearby, farther;
    suit.Init(Address(scene.types[0]), "Suit"); nearby.Init(Address(scene.types[1]), "Staff"); farther.Init(Address(scene.types[2]), "Guard");
    Put(scene.objects[0], 0x1010, suit.entry); Put(scene.objects[1], 0xFF8, nearby.entry); Put(scene.objects[2], 0xFF8, farther.entry);
    uint32_t count = 2; std::memcpy(manager.data() + 0x3EA8, &count, 4);
    std::array<OutfitRef, 2> actors{OutfitRef{Address(scene.objects[2]) + 8, Address(scene.objects[2])},
        OutfitRef{Address(scene.objects[1]) + 8, Address(scene.objects[1])}};
    std::memcpy(manager.data() + 0x1F68, actors.data(), sizeof(actors));
    Put(scene.objects[1], 0x44, 3.0f); Put(scene.objects[2], 0x44, 8.0f);
    auto copy = [] { return Invoke(PlayerCheat(DisguiseProperty, String("nearest"))); };
    fixtureDisguiseCalls = 0; auto result = copy();
    Check(Text(Field(Field(Field(Field(result, "entity"), "properties"), DisguiseProperty), "data")) == "Staff", "closest wearable disguise is equipped and its name read back");
    copy(); Check(fixtureDisguiseCalls == 1, "wearing the closest disguise is idempotent");
    Check(Read<OutfitRef>(Address(scene.objects[1]) + 0xFF8) == nearby.entry, "the NPC keeps its original outfit reference");
    Put(nearby.kit, 0xA9, uint8_t{0}); copy();
    Check(Read<OutfitRef>(Address(scene.objects[0]) + 0x1010) == farther.entry && fixtureDisguiseCalls == 2, "NPC-only outfits are excluded");
    Put(scene.objects[2], 0x44, 40.0f); Reject(copy, "within 10 game units");
    Put(nearby.kit, 0xA9, uint8_t{1}); Put(scene.objects[1], 0x444, int32_t{-1}); Reject(copy, "within 10 game units");
    Put(scene.objects[1], 0x444, int32_t{0}); authorized = false; Reject(copy, "authorization expired"); authorized = true;
    Check(fixtureDisguiseCalls == 2, "unavailable, out-of-range or expired selections make no outfit call");
    expireOnWrite = true; Reject(copy, "authorization expired"); authorized = true; expireOnWrite = false;
    Check(fixtureDisguiseCalls == 3, "an interrupted outfit change is never replayed");
    npcManager = oldManager; npcManagerVtable = oldManagerTable;
    disguiseSetter = disguiseActorTable = disguiseSpatialType = 0; disguiseKitTables = {};
}
