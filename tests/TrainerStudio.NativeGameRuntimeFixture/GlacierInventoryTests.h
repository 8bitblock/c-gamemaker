struct GrantFixture;
GrantFixture* currentGrantFixture = nullptr;
__declspec(noinline) uintptr_t FixtureInventoryCreate(uintptr_t, const InventoryGuid*, const NativeString*, const std::array<uint64_t,3>*, int);
__declspec(noinline) uintptr_t FixtureInventoryLookup(uintptr_t, const InventoryGuid*);

struct GrantFixture
{
    Scene scene{4};
    std::array<uintptr_t,14> controllerLinks{};
    std::array<uintptr_t,2> handler{};
    std::array<uint64_t,3> slots{};
    std::array<unsigned char,40> slot{};
    std::array<unsigned char,32> stack{};
    std::array<uintptr_t,32> items{};
    std::array<unsigned char,8 * 0x60> records{};
    uintptr_t charTable{}, containerTable{}, invTable{}, worldTable{}, world{};
    uint32_t badTicket = UINT32_MAX;
    size_t queued = 0;
    int calls = 0, owned = 0;
    bool decline = false, malformed = false;
    InventoryGuid latest{};

    GrantFixture()
    {
        scene.AddPlayerCheats(); currentGrantFixture = this;
        characterTable = Address(charTable); controllerContainerTable = Address(containerTable); inventoryControllerTable = Address(invTable);
        grantWorldTable = Address(worldTable); world = grantWorldTable; grantWorldInventory = Address(world);
        grantEmptyString = reinterpret_cast<uintptr_t>(""); invalidGrantTicket = Address(badTicket);
        Put(scene.objects[1], 0, characterTable); Put(scene.objects[2], 0, controllerContainerTable); Put(scene.objects[3], 0, inventoryControllerTable);
        Put(scene.objects[0], 0xF00, Address(scene.objects[1]) + 8); Put(scene.objects[0], 0xF08, Address(scene.objects[1]));
        Put(scene.objects[1], 0x28, Address(scene.objects[2]) + 8); Put(scene.objects[1], 0x30, Address(scene.objects[2]));
        controllerLinks[12] = Address(scene.objects[3]) + 8; controllerLinks[13] = Address(scene.objects[3]);
        Put(scene.objects[2], 0x1C8, Address(controllerLinks)); Put(scene.objects[2], 0x1D0, Address(controllerLinks) + sizeof(controllerLinks));
        Put(scene.objects[2], 0x1D8, Address(controllerLinks) + sizeof(controllerLinks));
        Put(scene.objects[3], 0x58, Address(scene.objects[0]) + 8); Put(scene.objects[3], 0x40, Address(handler));
        handler = {Address(scene.objects[3]), Address(slots)};
        slots = {Address(slot), Address(slot) + 40, Address(slot) + 40};
        Put(slot, 8, Address(stack)); Put(slot, 16, Address(stack) + 32); Put(slot, 24, Address(stack) + 32);
        UpdateArrays();
        inventoryReceipt = {}; inventorySequence = 0; inventoryBindingError.clear();
        inventoryCreate = &FixtureInventoryCreate; inventoryFindStack = &FixtureInventoryLookup;
    }
    void UpdateArrays()
    {
        Put(scene.objects[3], 0x300, Address(records)); Put(scene.objects[3], 0x308, Address(records) + queued * 0x60);
        Put(scene.objects[3], 0x310, Address(records) + sizeof(records));
        Put(stack, 8, Address(items)); Put(stack, 16, Address(items) + static_cast<size_t>(owned) * 16); Put(stack, 24, Address(items) + sizeof(items));
    }
    void Finish(int carried) { queued = 0; owned = carried; UpdateArrays(); }
    Value Give(const char* guid) { return Invoke(PlayerCheat(InventoryGrantProperty, String(guid))); }
    std::string Status() { auto result = Invoke(Request()); return Text(Field(Field(Field(Field(result, "entity"), "properties"), InventoryGrantStatusProperty), "data")); }
    ~GrantFixture()
    {
        inventoryCreate = nullptr; inventoryFindStack = nullptr; inventoryReceipt = {}; currentGrantFixture = nullptr;
        characterTable = controllerContainerTable = inventoryControllerTable = grantWorldInventory = grantWorldTable = invalidGrantTicket = grantEmptyString = 0;
        authorized = true; expireOnWrite = false;
    }
};
__declspec(noinline) uintptr_t FixtureInventoryCreate(uintptr_t inventory, const InventoryGuid* guid, const NativeString* online,
    const std::array<uint64_t,3>* modifiers, int kind)
{
    auto& f = *currentGrantFixture; ++f.calls;
    if (inventory != Address(f.scene.objects[3]) || kind != 2 || online->length != 0x80000000u ||
        online->characters != grantEmptyString || (*modifiers)[0] || (*modifiers)[1] || (*modifiers)[2] != UINT64_C(1) << 62) return 0;
    if (f.decline) return 0;
    size_t slot = f.queued++ * 0x60;
    Put(f.records, slot + 0x18, *guid); Put(f.records, slot + 0x28, uint32_t{73}); Put(f.records, slot + 0x2C, kind);
    f.latest = *guid; f.UpdateArrays();
    if (expireOnWrite) authorized = false;
    return Address(f.records) + slot + (f.malformed ? 1 : 0);
}
__declspec(noinline) uintptr_t FixtureInventoryLookup(uintptr_t handler, const InventoryGuid* guid)
{
    auto& f = *currentGrantFixture;
    return handler == Address(f.handler) && f.owned && !std::memcmp(guid, &f.latest, sizeof(*guid)) ? Address(f.stack) : 0;
}
void TestInventoryGrant()
{
    {
        GrantFixture f;
        Check(f.Status() == "Ready", "inventory command is ready before a grant");
        auto accepted = f.Give(InventoryCatalogIds[0]);
        Check(Text(Field(Field(Field(Field(accepted, "entity"), "properties"), InventoryGrantProperty), "data")) ==
            std::string(InventoryCatalogIds[0]) + "|1", "Set returns a correlated submission receipt");
        Check(f.Status() == "Queued" && f.calls == 1, "the real factory ABI queues one contract inventory item");
        const auto testGuid = CatalogGuid("73875794-5a86-410e-84a4-1b5b2f7e5a54");
        Check(testGuid.first == 0x73875794 && testGuid.second == 0x5A86 && testGuid.third == 0x410E &&
            testGuid.tail.front() == 0x84 && testGuid.tail.back() == 0x54, "canonical item GUID maps to Glacier data fields");
        f.Finish(1);
        Check(f.Status() == "New carried item observed", "a newly present player inventory stack is observed");
        f.Finish(0); Check(f.Status() == "New carried item observed", "consuming an observed item preserves the receipt's result");
        f.Finish(1);
        auto second = f.Give(InventoryCatalogIds[0]); auto third = f.Give(InventoryCatalogIds[0]);
        auto receipt = [](const Value& result) { return Text(Field(Field(Field(Field(result, "entity"), "properties"), InventoryGrantProperty), "data")); };
        Check(receipt(second) != receipt(third) && inventoryReceipt.ticket == 73, "same-item submissions have separate receipts even with a shared engine loading ticket");
        Check(f.calls == 3 && f.queued == 2 && inventoryReceipt.before == 2, "repeat clicks are independent and outstanding same-item requests are counted");
        f.Finish(2);
        Check(f.Status() == "Processed; delivery unconfirmed", "the previous click cannot satisfy a later duplicate grant's threshold");
        f.Finish(3); Check(f.Status() == "New carried item observed", "a growing stack of duplicate items is observed");
        f.Give(InventoryCatalogIds[1]); f.Finish(0);
        Check(f.Status() == "Processed; delivery unconfirmed", "a removed request without an increased matching inventory stack is not reported as delivered");
        Put(f.scene.context, 0x60, uint64_t{987});
        Check(f.Status() == "Ready", "a new mission does not report an old receipt");
    }
    {
        GrantFixture f;
        Reject([&] { f.Give("not-a-repository-id"); }, "catalog");
        Reject([&] { f.Give("00000000-0000-0000-0000-000000000001"); }, "catalog");
        Put(f.scene.objects[3], 0x58, Address(f.scene.objects[1]) + 8);
        Reject([&] { f.Give(InventoryCatalogIds[0]); }, "another character");
        Put(f.scene.objects[3], 0x58, Address(f.scene.objects[0]) + 8);
        f.controllerLinks[13] = Address(f.scene.objects[2]);
        Reject([&] { f.Give(InventoryCatalogIds[0]); }, "controller is unavailable");
        f.controllerLinks[13] = Address(f.scene.objects[3]); f.world = 0;
        Reject([&] { f.Give(InventoryCatalogIds[0]); }, "not ready");
        Check(f.calls == 0, "invalid catalog entries, ownership, controller and factory availability never invoke creation");
        f.world = grantWorldTable; f.decline = true;
        Reject([&] { f.Give(InventoryCatalogIds[0]); }, "declined");
        f.decline = false; f.malformed = true;
        Reject([&] { f.Give(InventoryCatalogIds[0]); }, "could not be confirmed");
        Check(f.calls == 2 && f.queued == 1, "a rejected or uncertain grant never replays the engine call");
        f.malformed = false; expireOnWrite = true;
        Reject([&] { f.Give(InventoryCatalogIds[0]); }, "authorization expired");
        Check(f.calls == 3 && f.queued == 2, "interrupting an accepted grant submits exactly once");
    }
}
