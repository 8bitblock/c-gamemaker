// Included after Scene/Invoke/ForSnapshot in GlacierTests.cpp.
struct ItemFixture
{
    Scene scene{2};
    std::array<unsigned char, 0x500> item{};
    std::array<unsigned char, 0x80> type{}, descriptor{};
    std::array<uintptr_t, 32> itemVtable{}, weaponVtable{}, configVtable{};
    std::array<unsigned char, 64> itemType{}, itemId{}, geomType{}, geomId{}, conditionType{}, conditionId{}, boolType{}, boolId{};
    std::array<uintptr_t, 4> itemInterfaces{}, geomInterfaces{};
    std::array<uintptr_t, 3> itemInterfaceArray{}, geomInterfaceArray{}, conditionInterfaceArray{}, conditionPropertyArray{};
    std::array<uintptr_t, 2> conditionInterfaces{};
    std::array<unsigned char, 64> conditionInfo{}, conditionProperty{};
    std::array<std::array<unsigned char, 0x40>, 4> conditions{};
    std::array<std::array<unsigned char, 0x80>, 4> conditionTypes{};
    std::array<uintptr_t, 3> previousVtables{};
    std::string title = "Fixture Coin";

    ItemFixture()
    {
        previousVtables = {itemBaseVtable, itemWeaponVtable, itemDescriptorVtable};
        itemBaseVtable = Address(itemVtable); itemWeaponVtable = Address(weaponVtable); itemDescriptorVtable = Address(configVtable);
        auto named = [](auto& metadata, auto& id, const char* name, uint16_t size)
        { Put(metadata, 8, size); Put(metadata, 16, reinterpret_cast<uintptr_t>(name)); Put(id, 8, Address(metadata)); };
        named(itemType, itemId, "ZHM5Item", 0x500); named(geomType, geomId, "ZGeomEntity", 0xA0);
        named(conditionType, conditionId, "ZValueBool", 0x40); named(boolType, boolId, "bool", 1);
        itemInterfaces = {Address(itemId), static_cast<uintptr_t>(-8LL), Address(itemId), static_cast<uintptr_t>(-8LL)};
        itemInterfaceArray = {Address(itemInterfaces), Address(itemInterfaces) + 16, Address(itemInterfaces) + sizeof(itemInterfaces)};
        Put(type, 0x20, Address(itemInterfaceArray)); Put(type, 0x58, uint64_t{100});
        Put(item, 0, itemBaseVtable); Put(item, 8, Address(type)); Put(item, 0x14, uint32_t{7});
        Put(scene.nodes[3], 16, Address(item) + 8); Put(scene.player, 0xA8, Address(item) + 8);
        Put(descriptor, 0, itemDescriptorVtable); Put(descriptor, 0x40, NativeString{static_cast<uint32_t>(title.size()) | 0x80000000u, 0, reinterpret_cast<uintptr_t>(title.c_str())});
        Put(item, 0x98, Address(descriptor));
        geomInterfaces = {Address(geomId), static_cast<uintptr_t>(-8LL), Address(scene.spatialId), static_cast<uintptr_t>(-8LL)};
        geomInterfaceArray = {Address(geomInterfaces), Address(geomInterfaces) + sizeof(geomInterfaces), Address(geomInterfaces) + sizeof(geomInterfaces)};
        Put(scene.types[1], 0x20, Address(geomInterfaceArray));
        Put(item, 0x118, Address(scene.objects[1]) + 8); Put(item, 0x120, Address(scene.objects[1]));
        conditionInterfaces = {Address(conditionId), static_cast<uintptr_t>(-8LL)};
        conditionInterfaceArray = {Address(conditionInterfaces), Address(conditionInterfaces) + 16, Address(conditionInterfaces) + 16};
        Put(conditionInfo, 0, reinterpret_cast<uintptr_t>("m_bValue")); Put(conditionInfo, 8, uint32_t{0x1234});
        Put(conditionInfo, 16, Address(boolId)); Put(conditionInfo, 32, uint32_t{129});
        Put(conditionProperty, 0, Address(conditionInfo) + 16); Put(conditionProperty, 8, int64_t{24}); Put(conditionProperty, 16, uint32_t{0x1234});
        conditionPropertyArray = {Address(conditionProperty), Address(conditionProperty) + 40, Address(conditionProperty) + 40};
        const size_t offsets[]{0x288, 0x2A8, 0x2B8, 0x2D8};
        for (size_t i = 0; i < conditions.size(); ++i)
        {
            Put(conditionTypes[i], 8, Address(conditionPropertyArray)); Put(conditionTypes[i], 0x20, Address(conditionInterfaceArray)); Put(conditionTypes[i], 0x58, uint64_t{200} + i);
            Put(conditions[i], 8, Address(conditionTypes[i])); Put(conditions[i], 0x20, uint8_t(i < 2 ? 1 : 0));
            Put(item, offsets[i], Address(conditions[i]) + 8); Put(item, offsets[i] + 8, Address(conditions[i]));
        }
    }
    ~ItemFixture() { itemBaseVtable = previousVtables[0]; itemWeaponVtable = previousVtables[1]; itemDescriptorVtable = previousVtables[2]; }
    Entity Get() { return ResolveReference(Address(item) + 8); }
    Value SnapshotValue() { return Field(Invoke(Request()), "entity"); }
    Value Move(float x = 10, float y = 20, float z = 30)
    {
        Value request = Request("SetProperty"); request.members.emplace_back("property", String(ItemPositionProperty)); request.members.emplace_back("value", VectorJson(x, y, z));
        return request;
    }
    void State(size_t index, uint8_t value) { Put(conditions[index], 0x20, value); }
};

void TestQualifiedItems()
{
    {
        ItemFixture item;
        Value snapshot = item.SnapshotValue(); const auto& properties = Field(snapshot, "properties");
        Check(Text(Field(Field(properties, ItemNameProperty), "data")) == "Fixture Coin", "item names read the exact qualified descriptor string");
        Check(Field(Field(properties, ItemAvailableProperty), "data").boolean, "unowned physical pickup is available");
        Check(Real(Field(Field(Field(properties, ItemPositionProperty), "data"), "z")) == 3, "item position follows linked geometry");
        auto result = Invoke(item.Move());
        Check(Field(result, "confirmed").boolean && transformWrites == 1, "item movement invokes exactly one geometry setter");
        Check(WorldMatrix(Address(item.scene.objects[1])).values[12] == 10, "movement targets linked geometry rather than compound root");
        Invoke(item.Move()); Check(transformWrites == 1, "same-position item request is an idempotent no-op");
        Put(item.item, 0x358, Address(item.scene.objects[0]) + 8);
        Check(!Field(Field(Field(item.SnapshotValue(), "properties"), ItemAvailableProperty), "data").boolean, "owned items are not advertised as available");
        Reject([&] { Invoke(item.Move(11, 21, 31)); }, "Carried or owned"); Check(transformWrites == 1, "owned item cannot be moved");
        Put(item.item, 0x358, uintptr_t{0});
        for (size_t i = 0; i < 4; ++i)
        {
            item.State(i, i < 2 ? 0 : 1);
            Reject([&] { Invoke(item.Move(11, 21, 31)); }, "cannot be brought");
            Check(transformWrites == 1, "pickup, physics, destroyed and owned conditions each prevent movement");
            item.State(i, i < 2 ? 1 : 0);
        }
        Put(item.item, 0x2D8, uintptr_t{0}); Put(item.item, 0x2E0, uintptr_t{0});
        Check(ReadItemState(item.Get()).available, "absent redundant owned condition still requires direct owner and other conditions");
        Put(item.item, 0x2E0, Address(item.conditions[3]));
        Reject([&] { Invoke(item.Move(11, 21, 31)); }, "linked state or geometry");
        Check(transformWrites == 1, "half-null condition reference never permits movement");
    }
    {
        ItemFixture item;
        item.State(0, 2); Reject([&] { Invoke(item.Move()); }, "invalid bool");
        item.State(0, 1); Put(item.item, 0x290, Address(item.conditions[1]));
        Reject([&] { Invoke(item.Move()); }, "does not match");
        Put(item.item, 0x290, Address(item.conditions[0]));
        Put(item.item, 0x120, Address(item.scene.objects[0])); Reject([&] { Invoke(item.Move()); }, "does not match");
        Put(item.item, 0x120, Address(item.scene.objects[1]));
        Put(item.item, 0, uintptr_t{1}); Reject([&] { Invoke(item.Move()); }, "outside the qualified");
        Put(item.item, 0, itemBaseVtable); Put(item.descriptor, 0, uintptr_t{1});
        Reject([&] { Invoke(item.Move()); }, "description has an unqualified");
        Put(item.descriptor, 0, itemDescriptorVtable); Put(item.descriptor, 0x40, uint32_t{513});
        Reject([&] { Invoke(item.Move()); }, "name exceeds");
        Check(transformWrites == 0, "invalid state, links, class, descriptor and string reject before writes");
    }
    {
        ItemFixture item;
        Reject([&] { Invoke(item.Move(1000001, 0, 0)); }, "within +/-1,000,000");
        item.scene.vtable[31] = reinterpret_cast<uintptr_t>(&FixtureGetter);
        Reject([&] { Invoke(item.Move()); }, "overrides");
        item.scene.vtable[31] = spatialSetterImplementation;
        Put(item.scene.objects[1], 0x20, float{2}); Reject([&] { Invoke(item.Move()); }, "unsupported transform");
        Put(item.scene.objects[1], 0x20, float{1});
        Value old = item.SnapshotValue(); Put(item.scene.context, 0x60, uint64_t{123});
        Reject([&] { Invoke(ForSnapshot(item.Move(), old)); }, "runtime session changed");
        Check(transformWrites == 0, "bounds, overridden setters, scale and stale scene reject before writes");
    }
    {
        ItemFixture item;
        int calls = 0; auto job = MakeJob(item.Move());
        job->check = [&] { if (++calls == 3) Put(item.item, 0x358, Address(item.scene.objects[0]) + 8); };
        Reject([&] { Run(*job); }, "changed before movement");
        Check(transformWrites == 0, "ownership changes during final validation prevent the setter");
    }
    {
        ItemFixture item;
        int calls = 0; auto job = MakeJob(item.Move());
        job->check = [&] { if (++calls == 3) Put(item.item, 0x118, Address(item.scene.objects[0]) + 8); };
        Reject([&] { Run(*job); }, "does not match");
        Check(transformWrites == 0, "geometry reference changes during final validation prevent the setter");
    }
    {
        ItemFixture item;
        authorized = false; Reject([&] { Invoke(item.Move()); }, "authorization expired");
        Check(transformWrites == 0, "expired authorization cannot move an item");
        authorized = true; expireOnWrite = true;
        Reject([&] { Invoke(item.Move()); }, "authorization expired");
        Check(transformWrites == 1, "post-write uncertainty never repeats item movement");
        authorized = true; expireOnWrite = false; Frame(nullptr);
        Check(transformWrites == 1, "later frames do not replay an uncertain item movement");
    }
}
