// Challenge earning routes: the generated catalog, the loaded level-event helpers of a brick,
// the journal's per-mission routes and the single Send dispatch.
void TestChallengeEvents()
{
    Check(std::is_sorted(std::begin(ChallengeEarnCatalog), std::end(ChallengeEarnCatalog),
        [](const ChallengeEarnDefinition& a, const ChallengeEarnDefinition& b) { return std::strcmp(a.challenge, b.challenge) < 0; }),
        "challenge routes are sorted by ID for lookup");
    Check(std::is_sorted(std::begin(LevelEventHelperCatalog), std::end(LevelEventHelperCatalog),
        [](const MissionHelperDefinition& a, const MissionHelperDefinition& b) { return a.factory < b.factory; }),
        "level-event helpers are grouped by owning template");
    bool routes = true;
    for (const auto& row : ChallengeEarnCatalog)
    {
        routes &= JournalGuid(row.challenge);
        if (row.kind == ChallengeEarnKind::Story) ParseRepositoryGuid(row.value);
        else routes &= std::any_of(std::begin(LevelEventHelperCatalog), std::end(LevelEventHelperCatalog),
            [&](const MissionHelperDefinition& helper) { return std::strcmp(helper.name, row.value) == 0; });
    }
    Check(routes, "every level-event route has a helper in the game files");
    const auto* pagoda = ChallengeEarnFor("f197af1f-c2ec-4890-86ff-21c16b418f77");
    const auto* drink = ChallengeEarnFor("7bd29f63-961f-44e6-a242-501327d8ee0d");
    Check(pagoda && pagoda->kind == ChallengeEarnKind::LevelEvent && std::string(pagoda->value) == "Story_PagodaMeeting",
        "Mission Story - A Private Meeting is earned by its Story_PagodaMeeting level event");
    Check(drink && drink->kind == ChallengeEarnKind::Story && std::string(drink->value) == "728ff71e-395d-4a00-8065-305a43a92105",
        "Mission Story - A Drink to Die For is earned by completing that story");
    Check(!ChallengeEarnFor("84b1cb05-e4fc-49ce-ad12-a9abdf6f8d8c"), "Guest of Honor needs 47 in the Sheikh's outfit, so it has no route");

    // A loaded Paris brick with its three story-objective helpers.
    {
        Scene scene;
        constexpr uint64_t factory = 0x001334A637013212ULL;
        std::vector<const MissionHelperDefinition*> rows;
        for (const auto& row : LevelEventHelperCatalog) if (row.factory == factory) rows.push_back(&row);
        Check(rows.size() >= 3, "the Paris story brick's level-event helpers are catalogued");
        const size_t count = rows.back()->index + 1;
        std::array<unsigned char, 0x200> owner{}, helper{};
        std::array<unsigned char, 0x10000> allocation{};
        Check(0x80 + rows.size() * 0x80 + 0x40 <= allocation.size(), "fixture allocation holds every helper instance");
        std::array<unsigned char, 0x70> rootType{}, subType{};
        std::vector<std::array<unsigned char, 0x70>> instanceTypes(rows.size());
        std::array<unsigned char, 40> brickRecords{};
        std::array<unsigned char, 16> activeStorage{};
        uintptr_t table = 0;
        const auto previousTable = discoveryTemplateVtable;
        discoveryTemplateVtable = Address(table);
        auto rid = [](auto& memory, size_t at, uint64_t value) { Put(memory, at, static_cast<uint32_t>(value >> 32)); Put(memory, at + 4, static_cast<uint32_t>(value)); };
        auto array = [](auto& memory, size_t at, uintptr_t data, size_t bytes) { Put(memory, at, std::array<uintptr_t, 3>{data, data + bytes, 0}); };
        std::array<uintptr_t, 2> rootInterface{voidTypeId, 0x40};
        std::array<uintptr_t, 3> interfaces{Address(rootInterface), Address(rootInterface) + sizeof(rootInterface), 0};
        Put(rootType, 0, uint16_t{0x200}); Put(rootType, 0x20, Address(interfaces)); Put(rootType, 0x58, uint64_t{1});
        Put(subType, 0x58, uint64_t{3});
        const auto root = reinterpret_cast<uintptr_t>(allocation.data());
        Put(allocation, 0, Address(rootType)); Put(allocation, 0x38, Address(owner));
        Put(owner, 0, discoveryTemplateVtable); rid(owner, 8, rows.front()->blueprint);
        Put(helper, 0, discoveryTemplateVtable); rid(helper, 8, LevelEventHelperBlueprint);
        Put(brickRecords, 0, root); rid(brickRecords, 8, factory);
        array(scene.context, 0xC0, Address(brickRecords), 40);
        std::vector<uint64_t> ids(count), offsets(count), blueprints(count);
        std::vector<unsigned char> active(count);
        array(owner, 0x30, reinterpret_cast<uintptr_t>(blueprints.data()), count * 8);
        array(owner, 0x48, reinterpret_cast<uintptr_t>(offsets.data()), count * 8);
        array(owner, 0xD8, reinterpret_cast<uintptr_t>(ids.data()), count * 8);
        Put(owner, 0x198, Address(activeStorage)); Put(activeStorage, 0, reinterpret_cast<uintptr_t>(active.data()));
        for (size_t i = 0; i < rows.size(); ++i)
        {
            const auto index = rows[i]->index;
            const size_t at = 0x80 + i * 0x80;
            ids[index] = rows[i]->entity; offsets[index] = at; blueprints[index] = Address(helper); active[index] = 1;
            Put(instanceTypes[i], 0x58, rows[i]->entity);
            Put(allocation, at, Address(instanceTypes[i])); Put(allocation, at + 0x38, Address(subType));
        }
        const auto loaded = LoadedLevelEvents();
        Check(loaded.size() == rows.size(), "every active helper of the loaded brick is resolved");
        Check(std::any_of(loaded.begin(), loaded.end(), [](const LoadedMissionHelper& item) { return std::string(item.definition->name) == "Story_PagodaMeeting"; }),
            "the loaded helpers keep their event values");
        const auto availability = LoadChallengeEarnAvailability();
        Check(availability && ChallengeEarnRoute(availability.get(), "f197af1f-c2ec-4890-86ff-21c16b418f77") == std::string("event"),
            "a level-event challenge is earnable while its helper is loaded");
        Check(!ChallengeEarnRoute(availability.get(), "7bd29f63-961f-44e6-a242-501327d8ee0d"), "a story challenge needs its story loaded");
        Check(!ChallengeEarnRoute(availability.get(), "84b1cb05-e4fc-49ce-ad12-a9abdf6f8d8c"), "a server-decided challenge has no route");
        Check(!ChallengeEarnRoute(nullptr, "f197af1f-c2ec-4890-86ff-21c16b418f77"), "unreadable routes mark nothing earnable");
        active[rows.front()->index] = 0;
        Check(LoadedLevelEvents().size() == rows.size() - 1, "an inactive helper is not loaded");
        auto job = MakeJob(Signal("SetProperty", ChallengeEarnProperty));
        Reject([&] { EarnChallenge(*job, Object({{"challenge", String("7bd29f63-961f-44e6-a242-501327d8ee0d")}}), sceneGeneration); }, "story is not loaded");
        Reject([&] { EarnChallenge(*job, Object({{"challenge", String("84b1cb05-e4fc-49ce-ad12-a9abdf6f8d8c")}}), sceneGeneration); }, "from what you do");
        Reject([&] { EarnChallenge(*job, Object({{"challenge", String("not-a-challenge")}}), sceneGeneration); }, "by its ID");
        Put(scene.context, 0xC0, std::array<uintptr_t, 3>{});
        Reject([&] { EarnChallenge(*job, Object({{"challenge", String("f197af1f-c2ec-4890-86ff-21c16b418f77")}}), sceneGeneration); }, "not loaded in this mission");
        discoveryTemplateVtable = previousTable;
    }

    // One Send dispatch on the selected helper.
    {
        Scene scene;
        scene.AddPins();
        MissionHelperDefinition definition{1, 2, 3, 4, "Story_PagodaMeeting"};
        LoadedMissionHelper helper{};
        helper.definition = &definition;
        helper.entity = ResolveReference(CurrentPlayerReference());
        std::vector<LoadedMissionHelper> helpers{helper};
        auto job = MakeJob(Signal("SetProperty", ChallengeEarnProperty));
        Reject([&] { SendLevelEvent(*job, *pagoda, sceneGeneration, {}); }, "not loaded");
        Reject([&] { SendLevelEvent(*job, *pagoda, sceneGeneration, helpers); }, "Send input");
        Put(scene.inputDescriptors, 32, PinId(LevelEventInput));
        auto cancelled = MakeJob(Signal("SetProperty", ChallengeEarnProperty)); cancelled->abandoned.store(true);
        Reject([&] { SendLevelEvent(*cancelled, *pagoda, sceneGeneration, helpers); }, "cancelled");
        Check(inputDispatches == 0, "refused requests never raise a mission event");
        const auto result = SendLevelEvent(*job, *pagoda, sceneGeneration, helpers);
        Check(Field(result, "dispatched").boolean && Text(Field(result, "event")) == "Story_PagodaMeeting" && inputDispatches == 1,
            "one Send on the helper raises its level event once");
    }
}
