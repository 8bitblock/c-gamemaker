#pragma once
// Real rows from the ICA hangar brick, including a masked helper and an instance
// with a tagged/shared type slot. Everything the backend inspects here is owned.
void TestDiscoveryEntities()
{
    Scene scene;
    constexpr uint64_t factory = 0x008392A1CE81FEAFULL;
    std::vector<const DiscoveryAreaDefinition*> rows;
    for (const auto& row : DiscoveryAreaCatalog) if (row.factory == factory) rows.push_back(&row);
    Check(rows.size() == 9 && rows.back()->index < 102, "qualified hangar catalog entries");
    const size_t count = 102;
    std::array<unsigned char, 0x200> owner{}, helper{}, wrongBlueprint{};
    std::array<unsigned char, 0x800> allocation{};
    std::array<unsigned char, 0x70> rootType{}, subType{};
    std::array<std::array<unsigned char, 0x70>, 9> instanceTypes{};
    std::array<unsigned char, 80> brickRecords{};
    std::array<unsigned char, 16> activeStorage{};
    uintptr_t table = 0;
    discoveryTemplateVtable = Address(table);
    auto rid = [](auto& memory, size_t at, uint64_t value)
    {
        Put(memory, at, static_cast<uint32_t>(value >> 32)); Put(memory, at + 4, static_cast<uint32_t>(value));
    };
    auto array = [](auto& memory, size_t at, uintptr_t data, size_t bytes)
    {
        Put(memory, at, std::array<uintptr_t, 3>{data, data + bytes, 0});
    };
    std::array<uintptr_t, 2> rootInterface{voidTypeId, 0x40};
    std::array<uintptr_t, 3> interfaces{Address(rootInterface), Address(rootInterface) + sizeof(rootInterface), 0};
    Put(rootType, 0, uint16_t{0x200}); Put(rootType, 0x20, Address(interfaces)); Put(rootType, 0x58, uint64_t{1});
    Put(subType, 0x58, uint64_t{3});
    const auto root = Address(allocation);
    Put(allocation, 0, Address(rootType)); Put(allocation, 0x38, Address(owner));
    Put(owner, 0, discoveryTemplateVtable); rid(owner, 8, rows.front()->blueprint);
    Put(helper, 0, discoveryTemplateVtable); rid(helper, 8, AreaDiscoveryHelperBlueprint);
    Put(brickRecords, 0, root); rid(brickRecords, 8, factory);
    array(scene.context, 0xC0, Address(brickRecords), 40);

    std::array<uint64_t, count> ids{}, offsets{}, blueprints{};
    std::array<unsigned char, count> active{};
    array(owner, 0x30, Address(blueprints), sizeof(blueprints)); array(owner, 0x48, Address(offsets), sizeof(offsets));
    array(owner, 0xD8, Address(ids), sizeof(ids)); Put(owner, 0x198, Address(activeStorage)); Put(activeStorage, 0, Address(active));
    for (size_t i = 0; i < rows.size(); ++i)
    {
        const auto index = rows[i]->index;
        const size_t at = 0x80 + i * 0x80;
        ids[index] = rows[i]->entity; offsets[index] = at; blueprints[index] = Address(helper);
        Put(instanceTypes[i], 0x58, rows[i]->entity);
        Put(allocation, at, Address(instanceTypes[i])); Put(allocation, at + 0x38, Address(subType));
    }
    const auto first = rows.front()->index;
    const auto last = rows.back()->index;
    active[first] = active[last] = 1;
    Put(allocation, 0x80, intptr_t{0x41}); // GetID resolves this alias to the canonical type slot +0x20
    Put(allocation, 0xA0, Address(instanceTypes[0]));
    auto loaded = LoadedDiscoveryAreas();
    Check(loaded.size() == 2 && loaded[0].definition == rows.front() && loaded[1].definition == rows.back(),
        "resolves only active authored indices from the actual matching TEMP and TBLU");
    Check(loaded[0].entity.reference == root + 0xA0 && loaded[0].entity.type == Address(instanceTypes[0]) &&
        loaded[0].helperBlueprint == Address(helper) && loaded[0].helperInstance == root + 0x80,
        "tagged helper keeps separate canonical pin reference and nested factory instance base");
    std::array<uint64_t, 9> childIds{}, childOffsets{}, childBlueprints{};
    constexpr uint64_t childId = 0xFA43ULL;
    childIds[8] = childId; childOffsets[8] = 0x38;
    array(helper, 0x30, Address(childBlueprints), sizeof(childBlueprints)); array(helper, 0x48, Address(childOffsets), sizeof(childOffsets));
    array(helper, 0xD8, Address(childIds), sizeof(childIds));
    auto nested = DiscoverySubentity(loaded[0], 8, childId);
    Check(nested.reference == root + 0xB8 && nested.type == Address(subType),
        "a persistent-state child resolves relative to its selected discovery instance");
    Reject([&] { DiscoverySubentity(loaded[0], 8, childId + 1); }, "authored ID");
    Reject([&] { DiscoverySubentity(loaded[0], 9, childId); }, "index exceeds");
    Put(allocation, 0xAC, uint32_t{8});
    Check(LoadedDiscoveryAreas().size() == 1, "an instance being deleted disappears from the discovery choices");
    Put(allocation, 0xAC, uint32_t{0});
    Put(instanceTypes[0], 0x58, uint64_t{1});
    Reject([&] { LoadedDiscoveryAreas(); }, "live discovery instance");
    Put(instanceTypes[0], 0x58, rows.front()->entity);
    rid(brickRecords, 8, rows.front()->blueprint);
    Check(LoadedDiscoveryAreas().empty(), "an unrelated loaded brick is skipped");
    rid(brickRecords, 8, factory); rid(owner, 8, factory);
    Reject([&] { LoadedDiscoveryAreas(); }, "differs from its installed catalog");
    rid(owner, 8, rows.front()->blueprint);
    blueprints[first] = Address(wrongBlueprint);
    Reject([&] { LoadedDiscoveryAreas(); }, "different helper");
    blueprints[first] = Address(helper);
    ids[first] ^= 1;
    Reject([&] { LoadedDiscoveryAreas(); }, "authored ID");
    ids[first] ^= 1;
    Put(brickRecords, 40, root); rid(brickRecords, 48, factory);
    array(scene.context, 0xC0, Address(brickRecords), sizeof(brickRecords));
    Reject([&] { LoadedDiscoveryAreas(); }, "ambiguous");
    discoveryTemplateVtable = 0;
}
