// Mission items come from the generated brick catalog: only the loaded scene and bricks count,
// and the inventory grant accepts exactly those quest items besides its curated catalog.
void TestMissionItems()
{
    auto rid = [](auto& memory, size_t at, uint64_t id) { Put(memory, at, std::array<uint32_t, 2>{static_cast<uint32_t>(id >> 32), static_cast<uint32_t>(id)}); };
    auto members = [](const QuestItemFactory& factory) {
        std::vector<std::string> ids;
        for (uint16_t i = 0; i < factory.count; ++i) ids.push_back(QuestItemCatalog[QuestItemMembers[factory.first + i]].id);
        return ids;
    };
    Check(std::is_sorted(std::begin(QuestItemFactories), std::end(QuestItemFactories),
        [](const QuestItemFactory& a, const QuestItemFactory& b) { return a.factory < b.factory; }), "mission item factories are sorted for lookup");
    Check(std::is_sorted(std::begin(QuestItemCatalog), std::end(QuestItemCatalog),
        [](const QuestItemDefinition& a, const QuestItemDefinition& b) { return std::strcmp(a.id, b.id) < 0; }), "mission item catalog is sorted by repository ID");
    bool bounded = true;
    for (const auto& factory : QuestItemFactories)
    {
        bounded &= factory.count > 0 && static_cast<size_t>(factory.first) + factory.count <= std::size(QuestItemMembers);
        for (uint16_t i = 0; bounded && i < factory.count; ++i) bounded &= QuestItemMembers[factory.first + i] < std::size(QuestItemCatalog);
    }
    Check(bounded, "every catalogued item set stays inside the generated tables");
    for (const auto& item : QuestItemCatalog) ParseRepositoryGuid(item.id);

    // Paris (The Showstopper): the scene template itself names its story items.
    constexpr uint64_t paris = 0x0011E323C2A9568FULL;
    const auto parisRow = std::lower_bound(std::begin(QuestItemFactories), std::end(QuestItemFactories), paris,
        [](const QuestItemFactory& item, uint64_t id) { return item.factory < id; });
    Check(parisRow != std::end(QuestItemFactories) && parisRow->factory == paris, "the Paris scene is catalogued");
    const auto parisItems = members(*parisRow);
    auto has = [](const std::vector<std::string>& ids, const char* id) { return std::find(ids.begin(), ids.end(), id) != ids.end(); };
    Check(has(parisItems, "55d34557-5b46-422f-84ce-7bb13cfcef96") && has(parisItems, "48f0f3c6-da62-4f49-a17a-f6096fd951b4"),
        "Paris lists the auction password dongle and Helmut's phone");

    // A different factory supplies a brick whose items are not in the scene template.
    const QuestItemFactory* other = nullptr;
    std::string brickOnly;
    for (const auto& factory : QuestItemFactories)
    {
        if (factory.factory == paris) continue;
        for (const auto& id : members(factory)) if (!has(parisItems, id.c_str())) { other = &factory; brickOnly = id; break; }
        if (other) break;
    }
    Check(other != nullptr, "the catalog has a brick with items outside Paris");

    GrantFixture f;
    auto list = [&] { return Field(Field(Field(Field(Invoke(Signal("GetEntity", MissionItemsProperty)), "entity"), "properties"), MissionItemsProperty), "data").items; };
    rid(f.scene.context, 0x60, paris);
    auto rows = list();
    Check(rows.size() == parisItems.size(), "the scene template's items are listed once each");
    bool sorted = true, carried = true, known = true;
    for (size_t i = 0; i < rows.size(); ++i)
    {
        if (i) sorted &= _stricmp(Text(Field(rows[i - 1], "name")).c_str(), Text(Field(rows[i], "name")).c_str()) <= 0;
        carried &= Field(rows[i], "carried").kind == Kind::Number && Field(rows[i], "carried").text == "0";
        known &= has(parisItems, Text(Field(rows[i], "id")).c_str());
    }
    Check(sorted && carried && known, "rows are sorted by name with the repository ID and the carried count");

    auto receipt = [](const Value& result) { return Text(Field(Field(Field(Field(result, "entity"), "properties"), InventoryGrantProperty), "data")); };
    const std::string dongle = "55d34557-5b46-422f-84ce-7bb13cfcef96";
    Check(receipt(f.Give(dongle.c_str())) == dongle + "|1" && f.calls == 1, "a listed mission item is requested through the inventory factory");
    const auto guid = ParseRepositoryGuid(dongle);
    Check(!std::memcmp(&f.latest, &guid, sizeof(guid)), "the factory receives the item's own repository ID");
    f.Finish(1);
    rows = list();
    const auto row = std::find_if(rows.begin(), rows.end(), [&](const Value& value) { return Text(Field(value, "id")) == dongle; });
    Check(row != rows.end() && Field(*row, "carried").text == "1", "a delivered item shows in the carried count");

    Reject([&] { f.Give(brickOnly.c_str()); }, "this mission's items");
    std::array<unsigned char, 40> brick{};
    rid(brick, 8, other->factory);
    auto bricks = reinterpret_cast<uintptr_t>(brick.data());
    Put(f.scene.context, 0xC0, std::array<uintptr_t, 3>{bricks, bricks + brick.size(), 0});
    Check(list().size() == parisItems.size(), "a configured brick that is not loaded adds no items");
    Reject([&] { f.Give(brickOnly.c_str()); }, "this mission's items");
    Check(f.calls == 1, "items outside the loaded mission never reach the factory");
    Put(brick, 0, uintptr_t{0x10000});
    rows = list();
    Check(std::any_of(rows.begin(), rows.end(), [&](const Value& value) { return Text(Field(value, "id")) == brickOnly; }), "a loaded brick adds its own items");
    f.Give(brickOnly.c_str());
    Check(f.calls == 2, "a loaded brick's item can be given");
    Put(f.scene.context, 0xC0, std::array<uintptr_t, 3>{});

    rid(f.scene.context, 0x60, 0x00ABCDEF01234567ULL);
    Check(list().empty(), "a mission without catalogued items lists none");
    Reject([&] { f.Give(dongle.c_str()); }, "this mission's items");
    Check(f.calls == 2, "another mission's quest item is refused before the factory");
    Reject([&] { Invoke(PlayerCheat(MissionItemsProperty, String(dongle))); }, "read-only");
}
