// The retail Challenges screen reads the committed tree on the engine thread.
// +0x1D8/+0xD0 are the active tree/readiness pair. +0x1E0/+0xD1 belong
// to the pending download buffer, which normal consumption swaps and clears.
// Qualification: artifacts/hitman-mastery-20261105/official-progression-qualification.json
// and artifacts/trainer-live-20261114/hitman-online-challenges.json.
constexpr char ChallengeJournalProperty[] = "trainer.ChallengeJournal";
uintptr_t challengeJournalManager = 0;
uintptr_t challengeJournalContracts = 0;
uintptr_t challengeLocalizationManager = 0;
uintptr_t challengeLocalizationFunction = 0;

struct JournalValue { uintptr_t type = 0; uintptr_t data = 0; };
struct JournalMember { NativeString name; JournalValue value; };
static_assert(sizeof(JournalValue) == 16 && sizeof(JournalMember) == 32);

JournalValue JournalField(JournalValue object, const char* name)
{
    if (object.type != imageBase + 0x4627408 || !object.data) return {};
    auto members = ArrayView(object.data, sizeof(JournalMember), 256);
    std::vector<JournalMember> entries(members.count);
    if (!entries.empty()) ReadMemory(members.data, entries.data(), entries.size() * sizeof(JournalMember));
    size_t length = std::strlen(name);
    for (const auto& entry : entries)
        if ((entry.name.length & 0x3FFFFFFFu) == length && StringData(entry.name) == name) return entry.value;
    return {};
}

NativeArray JournalArray(JournalValue value, size_t maximum)
{
    return value.type == imageBase + 0x4627420 && value.data ? ArrayView(value.data, sizeof(JournalValue), maximum) : NativeArray{};
}

std::string JournalString(JournalValue value)
{
    if (value.type != imageBase + 0x2379880 || !value.data) return {};
    auto text = Read<NativeString>(value.data);
    if ((text.length & 0x3FFFFFFFu) > 1024) Fail("A challenge menu string exceeded its inspection limit.");
    return StringData(text);
}

Value JournalBool(JournalValue value)
{
    if (value.type != imageBase + 0x2379AA0 || !value.data) return {};
    auto state = Read<unsigned char>(value.data);
    return state <= 1 ? Boolean(state != 0) : Value{};
}

Value JournalCounter(JournalValue value)
{
    if (!value.data) return {};
    double number;
    if (value.type == imageBase + 0x2379AB8) number = Read<double>(value.data);
    else if (value.type == imageBase + 0x2379860) number = Read<int32_t>(value.data);
    else return {};
    return std::isfinite(number) && number >= 0 && number <= INT32_MAX && std::floor(number) == number ? Numeric(static_cast<int>(number)) : Value{};
}

bool CallJournalText(uintptr_t function, uintptr_t manager, uint32_t key, NativeString* output, bool* found)
{
    __try
    {
        uint32_t flags = 0;
        *found = reinterpret_cast<bool(*)(uintptr_t, uint32_t, NativeString*, uint32_t*)>(function)(manager, key, output, &flags);
        return true;
    }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

std::string LocalizedGameText(const std::string& label)
{
    if (!challengeLocalizationFunction || label.empty() || label.size() > 256) return label;
    TemporaryString localized;
    bool found = false;
    if (!CallJournalText(challengeLocalizationFunction, challengeLocalizationManager, PinId(Upper(label)), &localized.value, &found))
    {
        localized.AbandonAfterFault();
        Fail("The game's challenge title lookup was interrupted. Reopen its Challenges screen and try again.");
    }
    auto text = found ? StringData(localized.value) : std::string{};
    localized.Release();
    return text.empty() ? label : text;
}
std::string JournalTitle(const std::string& label)
{
    return Upper(label).rfind("UI_", 0) == 0 ? LocalizedGameText(label) : label;
}

bool JournalGuid(const std::string& id)
{
    if (id.size() != 36) return false;
    for (size_t i = 0; i < id.size(); ++i)
    {
        bool hyphen = i == 8 || i == 13 || i == 18 || i == 23;
        if (hyphen ? id[i] != '-' : !std::isxdigit(static_cast<unsigned char>(id[i]))) return false;
    }
    return true;
}

// Defined in GlacierChallengeEvents.h: which challenges this mission can earn through its own events.
struct ChallengeEarnAvailability;
std::shared_ptr<const ChallengeEarnAvailability> LoadChallengeEarnAvailability() noexcept;
const char* ChallengeEarnRoute(const ChallengeEarnAvailability* availability, const std::string& challenge);

// The menu's own image path for a tile, such as images/challenges/paris/<name>.jpg.
Value JournalImage(JournalValue value)
{
    auto path = JournalString(value);
    if (path.empty() || path.size() > 200 || path.rfind("images/", 0) != 0) return {};
    for (unsigned char c : path) if (!std::isalnum(c) && c != '/' && c != '_' && c != '-' && c != '.') return {};
    return String(path);
}
Value JournalRow(JournalValue record, const std::string& category, const ChallengeEarnAvailability* earn)
{
    auto id = JournalString(JournalField(record, "Id"));
    auto title = JournalString(JournalField(record, "Name"));
    if (!JournalGuid(id) || title.empty()) Fail("The game's challenge entry has no usable title or ID. Reopen the Challenges screen.");
    auto progress = JournalField(record, "ChallengeProgress");
    return Object({{"id", String(id)}, {"name", String(JournalTitle(title))}, {"completed", JournalBool(JournalField(record, "Completed"))},
        {"count", JournalCounter(JournalField(progress, "count"))}, {"total", JournalCounter(JournalField(progress, "total"))},
        {"image", JournalImage(JournalField(record, "ImageName"))}, {"category", category.empty() ? Value{} : String(category)},
        {"earn", [&] { const char* route = ChallengeEarnRoute(earn, id); return route ? String(route) : Value{}; }()}});
}

Value ReadChallengeJournal(int offset, int count)
{
    if (!challengeJournalManager || !challengeJournalContracts ||
        Read<uintptr_t>(challengeJournalManager) != imageBase + 0x1E7BF08 ||
        Read<uintptr_t>(challengeJournalContracts) != imageBase + 0x1E7C480)
        Fail("The current game has no qualified mission challenge manager.");
    auto contract = StringData(Read<NativeString>(challengeJournalContracts + 0x8C0));
    if (!JournalGuid(contract) || Read<unsigned char>(challengeJournalManager + 0xD0) != 1)
        Fail("Load an online mission and open its Challenges screen so HITMAN can load the list.");
    auto treeAddress = Read<uintptr_t>(challengeJournalManager + 0x1D8);
    if (!treeAddress) Fail("HITMAN has not loaded the mission's challenge list.");
    auto tree = Read<JournalValue>(treeAddress);
    auto groups = JournalArray(JournalField(tree, "Children"), 128);
    if (!groups.count) Fail("HITMAN has no challenge groups in its cache. Open the in-game Challenges screen and try again.");
    int total = 0;
    Value rows = Array(), categories = Array();
    const auto earn = LoadChallengeEarnAvailability(); // null when this mission's routes cannot be read
    for (size_t group = 0; group < groups.count; ++group)
    {
        auto entry = Read<JournalValue>(groups.data + group * sizeof(JournalValue));
        auto switched = JournalField(JournalField(entry, "SwitchData"), "Data");
        auto challenges = JournalArray(JournalField(switched, "Challenges"), 1024);
        if (total + challenges.count > 4096) Fail("The challenge menu exceeded its inspection limit.");
        // The Challenges screen groups by category, such as assassination or discovery.
        auto category = JournalString(JournalField(entry, "CategoryId"));
        if (category.size() > 64 || std::any_of(category.begin(), category.end(), [](unsigned char c) { return !std::isalnum(c) && c != '_' && c != '-'; }))
            category.clear();
        int completed = 0;
        for (size_t i = 0; i < challenges.count; ++i)
        {
            const auto flag = JournalBool(JournalField(Read<JournalValue>(challenges.data + i * sizeof(JournalValue)), "Completed"));
            completed += flag.kind == Kind::Bool && flag.boolean;
        }
        if (!category.empty())
            categories.items.push_back(Object({{"id", String(category)}, {"name", String(JournalTitle(JournalString(JournalField(entry, "Name"))))},
                {"total", Numeric(static_cast<int>(challenges.count))}, {"completed", Numeric(completed)}}));
        int end = total + static_cast<int>(challenges.count);
        for (int i = std::max(offset, total); i < std::min(offset + count, end); ++i)
            rows.items.push_back(JournalRow(Read<JournalValue>(challenges.data + (i - total) * sizeof(JournalValue)), category, earn.get()));
        total = end;
    }
    if (!total) Fail("The current mission's cached Challenges screen has no challenge entries.");
    if (offset >= total) Fail("This page is beyond the current challenge list. Choose an earlier page.");
    if (contract != StringData(Read<NativeString>(challengeJournalContracts + 0x8C0)) ||
        treeAddress != Read<uintptr_t>(challengeJournalManager + 0x1D8) || Read<JournalValue>(treeAddress).data != tree.data ||
        Read<unsigned char>(challengeJournalManager + 0xD0) != 1)
        Fail("The game changed the current mission's challenge list. Read the page again.");
    return Object({{"contract", String(contract)}, {"total", Numeric(total)}, {"rows", std::move(rows)}, {"categories", std::move(categories)}});
}

void InitializeChallengeJournal()
{
    Anchor(0x96E779, "488D3DA0BE7E02488BCFE86819FDFF");
    Anchor(0x945516, "488B83D8010000488D558F");
    Anchor(0x94099D, "80B9D000000000");
    Anchor(0x9443ED, "41C685D000000001");
    Anchor(0x94387E, "488D0DDB515201");
    Anchor(0x1477502, "4C8D8D400100008BD74C8D442470488D0DA9F34F02E84496FCFF");
    Anchor(0x1440C3C, "4D8BCE4D8BC7418BD4E8B633B5FF");
    challengeJournalManager = imageBase + 0x315A620;
    challengeJournalContracts = imageBase + 0x3159900;
    challengeLocalizationManager = imageBase + 0x39768C0;
    challengeLocalizationFunction = imageBase + 0x1440B60;
    RequireCode(challengeLocalizationFunction);
}
