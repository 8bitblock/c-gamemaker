struct FixtureChallengeTree
{
    std::deque<std::vector<JournalMember>> objects;
    std::deque<std::vector<JournalValue>> arrays;
    std::deque<std::array<uintptr_t, 3>> headers;
    std::deque<NativeString> strings;
    std::deque<double> numbers;
    std::deque<unsigned char> booleans;

    NativeString TextValue(const char* value)
    {
        return {0x80000000u | static_cast<uint32_t>(std::strlen(value)), 0, reinterpret_cast<uintptr_t>(value)};
    }
    JournalValue Text(const char* value)
    {
        strings.push_back(TextValue(value));
        return {imageBase + 0x2379880, Address(strings.back())};
    }
    JournalValue Number(double value)
    {
        numbers.push_back(value);
        return {imageBase + 0x2379AB8, Address(numbers.back())};
    }
    JournalValue Bool(bool value)
    {
        booleans.push_back(value ? 1 : 0);
        return {imageBase + 0x2379AA0, Address(booleans.back())};
    }
    template<class T> uintptr_t Header(const std::vector<T>& entries)
    {
        auto begin = reinterpret_cast<uintptr_t>(entries.data());
        auto end = begin + entries.size() * sizeof(T);
        headers.push_back({begin, end, end});
        return Address(headers.back());
    }
    JournalValue Object(std::initializer_list<std::pair<const char*, JournalValue>> entries)
    {
        auto& object = objects.emplace_back();
        for (const auto& [key, value] : entries) object.push_back({TextValue(key), value});
        return {imageBase + 0x4627408, Header(object)};
    }
    JournalValue Array(std::initializer_list<JournalValue> entries)
    {
        auto& array = arrays.emplace_back(entries);
        return {imageBase + 0x4627420, Header(array)};
    }
    JournalValue Group(JournalValue challenges)
    {
        return Object({{"SwitchData", Object({{"Data", Object({{"Challenges", challenges}})}})}});
    }
};

enum class FixtureJournalChange { None, ClearPending, ReplacePending, ClearActive, ReplaceActive, ReplaceActiveData, ChangeContract, ChangeScene };
FixtureJournalChange fixtureJournalChange = FixtureJournalChange::None;
uintptr_t fixtureJournalReplacement = 0;

__declspec(noinline) bool FixtureChallengeText(uintptr_t manager, uint32_t key, NativeString* out, uint32_t* flags)
{
    *flags = 0;
    if (key != PinId("UI_CHALLENGES_FIXTURE_NAME")) return false;
    // A native localization callback is the controlled reentrancy point. Model
    // the engine publishing/invalidating documents while a page is being read.
    const auto change = fixtureJournalChange;
    fixtureJournalChange = FixtureJournalChange::None;
    switch (change)
    {
    case FixtureJournalChange::ClearPending:
        *reinterpret_cast<uint8_t*>(manager + 0xD1) = 0;
        *reinterpret_cast<uintptr_t*>(manager + 0x1E0) = 0;
        break;
    case FixtureJournalChange::ReplacePending:
        *reinterpret_cast<uint8_t*>(manager + 0xD1) = 1;
        *reinterpret_cast<uintptr_t*>(manager + 0x1E0) = fixtureJournalReplacement;
        break;
    case FixtureJournalChange::ClearActive:
        *reinterpret_cast<uint8_t*>(manager + 0xD0) = 0;
        break;
    case FixtureJournalChange::ReplaceActive:
        *reinterpret_cast<uintptr_t*>(manager + 0x1D8) = fixtureJournalReplacement;
        break;
    case FixtureJournalChange::ReplaceActiveData:
        *reinterpret_cast<JournalValue*>(Read<uintptr_t>(manager + 0x1D8)) = Read<JournalValue>(fixtureJournalReplacement);
        break;
    case FixtureJournalChange::ChangeContract:
    {
        static constexpr char contract[] = "e2b8c0a4-52d9-45fd-8d49-997cf0cd0836";
        *reinterpret_cast<NativeString*>(challengeJournalContracts + 0x8C0) =
            {0x80000000u | (sizeof(contract) - 1), 0, reinterpret_cast<uintptr_t>(contract)};
        break;
    }
    case FixtureJournalChange::ChangeScene:
        *reinterpret_cast<int*>(fixtureSceneContext + 0x178) = 7;
        break;
    case FixtureJournalChange::None: break;
    }
    static constexpr char title[] = "A Real Challenge";
    *out = {0x80000000u | (sizeof(title) - 1), 0, reinterpret_cast<uintptr_t>(title)};
    return true;
}

void TestChallengeJournal()
{
    Scene scene;
    FixtureChallengeTree data;
    std::array<unsigned char, 0x2A8> manager{};
    std::array<unsigned char, 0x900> contracts{};
    challengeJournalManager = Address(manager);
    challengeJournalContracts = Address(contracts);
    challengeLocalizationFunction = reinterpret_cast<uintptr_t>(&FixtureChallengeText);
    challengeLocalizationManager = Address(manager);
    Put(manager, 0, imageBase + 0x1E7BF08);
    Put(contracts, 0, imageBase + 0x1E7C480);
    Put(contracts, 0x8C0, data.TextValue("1e25ed3b-5318-4c6d-b089-793e99111e47"));
    // Retail 943EE0 publishes the committed document at 1D8 and sets D0.
    // 944410 clears the staging document/flag; native UI 9454E0 reads 1D8.
    Put(manager, 0xD0, uint8_t{1});
    Put(manager, 0xD1, uint8_t{0});
    auto first = data.Object({{"Id", data.Text("b188983c-0ec8-42d0-b514-f32774f5034a")},
        {"Name", data.Text("UI_CHALLENGES_FIXTURE_NAME")}, {"Completed", data.Bool(false)},
        {"ChallengeProgress", data.Object({{"count", data.Number(3)}, {"total", data.Number(9)}})},
        {"ImageName", data.Text("images/challenges/paris/peacock_fixture_tile.jpg")}});
    auto second = data.Object({{"Id", data.Text("2b5976dd-1adb-49f0-9b2c-d8375f1f3904")},
        {"Name", data.Text("A second challenge")}, {"Completed", data.Bool(true)}, {"ImageName", data.Text("images/../x y.jpg")}});
    auto third = data.Object({{"Id", data.Text("97a63202-1936-400c-8075-36d6f48a83b6")},
        {"Name", data.Text("UI_CHALLENGES_MISSING_NAME")}});
    auto firstGroup = data.Object({{"CategoryId", data.Text("assassination")}, {"Name", data.Text("Signature kills")},
        {"SwitchData", data.Object({{"Data", data.Object({{"Challenges", data.Array({first})}})}})}});
    auto tree = data.Object({{"Children", data.Array({firstGroup, data.Group(data.Array({second, third}))})}});
    Put(manager, 0x188, tree);
    Put(manager, 0x1D8, Address(manager) + 0x188);
    const auto pendingRow = data.Object({{"Id", data.Text("f7187fd9-06e0-466d-b778-9af06e59716b")},
        {"Name", data.Text("Uncommitted challenge")}, {"Completed", data.Bool(true)}});
    const auto pendingTree = data.Object({{"Children", data.Array({data.Group(data.Array({pendingRow}))})}});
    Put(manager, 0x198, pendingTree);
    fixtureJournalReplacement = Address(manager) + 0x198;
    fixtureJournalChange = FixtureJournalChange::None;
    auto make = [&](int offset, int count) {
        Value request = Request();
        request.members.emplace_back("property", String(ChallengeJournalProperty));
        request.members.emplace_back("offset", Numeric(offset));
        request.members.emplace_back("count", Numeric(count));
        return request;
    };
    auto read = [&](int offset, int count) {
        auto result = Invoke(make(offset, count));
        return Field(Field(Field(Field(result, "entity"), "properties"), ChallengeJournalProperty), "data");
    };
    const auto stableManager = manager;
    const auto stableContracts = contracts;
    auto page = read(0, 2);
    const auto& rows = Field(page, "rows").items;
    Check(Real(Field(page, "total")) == 3 && rows.size() == 2, "challenge pagination spans cached groups");
    Check(Text(Field(rows[0], "name")) == "A Real Challenge" && Text(Field(rows[0], "id")) == "b188983c-0ec8-42d0-b514-f32774f5034a", "game title and challenge ID");
    Check(Field(rows[0], "completed").kind == Kind::Bool && !Field(rows[0], "completed").boolean && Real(Field(rows[0], "count")) == 3 && Real(Field(rows[0], "total")) == 9, "real incomplete flag and partial counter");
    Check(Field(rows[1], "completed").boolean && Field(rows[1], "count").kind == Kind::Null, "completed challenge with no counter");
    Check(Text(Field(rows[0], "image")) == "images/challenges/paris/peacock_fixture_tile.jpg" && Text(Field(rows[0], "category")) == "assassination",
        "a challenge reports its menu tile path and Challenges screen category");
    Check(Field(rows[1], "image").kind == Kind::Null && Field(rows[1], "category").kind == Kind::Null,
        "an unsafe tile path and an uncategorised group are reported as unknown");
    const auto& summary = Field(page, "categories").items;
    Check(summary.size() == 1 && Text(Field(summary[0], "id")) == "assassination" && Text(Field(summary[0], "name")) == "Signature kills" &&
        Real(Field(summary[0], "total")) == 1 && Real(Field(summary[0], "completed")) == 0, "categories summarize every group, not just the page");
    auto last = read(2, 2);
    const auto& missing = Field(last, "rows").items.front();
    Check(Text(Field(missing, "name")) == "UI_CHALLENGES_MISSING_NAME" && Field(missing, "completed").kind == Kind::Null, "missing localization and unavailable completion remain distinguishable");
    Check(scalarWrites == 0 && transformWrites == 0, "challenge view only reads the cached tree");
    Check(manager == stableManager && contracts == stableContracts, "committed journal reads preserve native manager and contract bytes");
    Check(Read<uint8_t>(Address(manager) + 0xD0) == 1 && Read<uint8_t>(Address(manager) + 0xD1) == 0,
        "a committed journal remains readable after the native pending flag is cleared");

    Put(manager, 0x1E0, fixtureJournalReplacement); Put(manager, 0xD1, uint8_t{1});
    auto duringRefresh = read(0, 2);
    Check(Real(Field(duringRefresh, "total")) == 3 &&
        Text(Field(Field(duringRefresh, "rows").items.front(), "id")) == "b188983c-0ec8-42d0-b514-f32774f5034a",
        "a different staging document never replaces the committed UI challenge rows");
    fixtureJournalChange = FixtureJournalChange::ClearPending;
    auto pendingCleared = read(0, 2);
    Check(Real(Field(pendingCleared, "total")) == 3 && Read<uint8_t>(Address(manager) + 0xD1) == 0 &&
        !Read<uintptr_t>(Address(manager) + 0x1E0), "clearing the staging document during localization cannot invalidate an active page");
    fixtureJournalChange = FixtureJournalChange::ReplacePending;
    auto pendingReplaced = read(0, 2);
    Check(Real(Field(pendingReplaced, "total")) == 3 && Read<uint8_t>(Address(manager) + 0xD1) == 1 &&
        Read<uintptr_t>(Address(manager) + 0x1E0) == fixtureJournalReplacement,
        "loading a new staging document during localization cannot leak its rows into the active page");

    Reject([&] { read(3, 1); }, "earlier page");
    Reject([&] { read(0, 0); }, "1 to 20");
    Put(manager, 0xD0, uint8_t{0}); Reject([&] { read(0, 2); }, "online mission"); Put(manager, 0xD0, uint8_t{1});
    Put(manager, 0x1D8, uintptr_t{}); Reject([&] { read(0, 2); }, "not loaded"); Put(manager, 0x1D8, Address(manager) + 0x188);
    Put(manager, 0, uintptr_t{}); Reject([&] { read(0, 2); }, "qualified mission challenge manager"); Put(manager, 0, imageBase + 0x1E7BF08);
    Put(contracts, 0, uintptr_t{}); Reject([&] { read(0, 2); }, "qualified mission challenge manager"); Put(contracts, 0, imageBase + 0x1E7C480);

    fixtureJournalChange = FixtureJournalChange::ClearActive;
    Reject([&] { read(0, 2); }, "changed the current mission"); Put(manager, 0xD0, uint8_t{1});
    fixtureJournalChange = FixtureJournalChange::ReplaceActive;
    Reject([&] { read(0, 2); }, "changed the current mission"); Put(manager, 0x1D8, Address(manager) + 0x188);
    fixtureJournalChange = FixtureJournalChange::ReplaceActiveData;
    Reject([&] { read(0, 2); }, "changed the current mission"); Put(manager, 0x188, tree);
    fixtureJournalChange = FixtureJournalChange::ChangeContract;
    Reject([&] { read(0, 2); }, "changed the current mission"); Put(contracts, 0x8C0, data.TextValue("1e25ed3b-5318-4c6d-b089-793e99111e47"));
    fixtureJournalChange = FixtureJournalChange::ChangeScene;
    Reject([&] { read(0, 2); }, "transitioning"); Put(scene.context, 0x178, int{8});
    Check(Real(Field(read(0, 2), "total")) == 3, "a fresh read recovers after a scene transition with the committed journal intact");
    Put(contracts, 0x8C0, data.TextValue("")); Reject([&] { read(0, 2); }, "online mission");
    fixtureJournalChange = FixtureJournalChange::None; fixtureJournalReplacement = 0;
    challengeJournalManager = challengeJournalContracts = challengeLocalizationFunction = challengeLocalizationManager = 0;
}
