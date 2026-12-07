int storyTestReveals, storyTestWithdrawals, storyTestRelockWrites, storyTestConditionWrites, storyTestAvailabilityWrites;
bool storyTestIgnoreReveal, storyTestIgnoreWithdrawal, storyTestIgnoreRelock;
uintptr_t storyTestManager;
std::vector<std::array<uintptr_t, 2>> storyTestNotebook, storyTestAvailable;
std::vector<bool> storyTestRelockValues;
void FixtureStoryPublishLists()
{
    auto publish = [](uintptr_t at, const auto& rows) {
        auto first = reinterpret_cast<uintptr_t>(rows.data());
        std::array<uintptr_t, 3> range{first, first + rows.size() * sizeof(rows[0]), 0};
        std::memcpy(reinterpret_cast<void*>(at), range.data(), sizeof(range));
    };
    publish(storyTestManager + 0x28, storyTestNotebook);
    publish(storyTestManager + 0x60, storyTestAvailable);
}
bool FixtureStoryProperty(uintptr_t intelRef, uint32_t id, const NativeValue* value, bool invoke)
{
    Check(invoke && value && value->data, "story properties use qualified native notification");
    if (id == 0x1F173489)
    {
        std::memcpy(reinterpret_cast<void*>(intelRef - 8 + 0x88), value->data, 16);
        ++storyTestAvailabilityWrites;
        return true;
    }
    Check(id == 0x6D55DB28, "only availability and relock inputs are writable by story controls");
    const auto desired = *static_cast<const uint8_t*>(value->data);
    Check(desired <= 1, "native relock accepts a one-byte bool");
    ++storyTestRelockWrites;
    storyTestRelockValues.push_back(desired != 0);
    if (!storyTestIgnoreRelock) *reinterpret_cast<uint8_t*>(intelRef - 8 + 0x298) = desired;
    return true;
}
void FixtureStoryCondition(uintptr_t condition, bool desired, bool notify)
{
    Check(notify, "the owned condition setter notifies native listeners");
    ++storyTestConditionWrites;
    *reinterpret_cast<uint8_t*>(condition + 12) = desired;
}
void FixtureStoryReveal(uintptr_t manager, uintptr_t* pair)
{
    Check(manager == storyTestManager && pair && pair[0] && pair[1], "reveal uses the native manager and a complete mutable entity pair");
    ++storyTestReveals;
    if (!storyTestIgnoreReveal)
    {
        Check(std::none_of(storyTestNotebook.begin(), storyTestNotebook.end(), [&](const auto& row) { return row[0] == pair[0]; }),
            "native reveal is guarded against duplicate notebook entries");
        storyTestNotebook.push_back({pair[0], pair[1]});
        *reinterpret_cast<uint8_t*>(pair[1] + 0x299) = 1;
        FixtureStoryPublishLists();
    }
    pair[0] = 0; // The shipped native function consumes this temporary reference.
}
void FixtureStoryWithdraw(uintptr_t manager, uintptr_t* pair)
{
    Check(manager == storyTestManager && pair && pair[0] && pair[1], "withdrawal uses a fresh mutable entity pair");
    ++storyTestWithdrawals;
    if (!storyTestIgnoreWithdrawal)
    {
        auto erase = [&](auto& rows) { rows.erase(std::remove_if(rows.begin(), rows.end(), [&](const auto& row) { return row[0] == pair[0]; }), rows.end()); };
        erase(storyTestAvailable);
        // The real withdrawal has this branch even when the available list did not contain the intel.
        if (Read<uint8_t>(pair[1] + 0x298))
        {
            *reinterpret_cast<uint8_t*>(pair[1] + 0x299) = 0;
            erase(storyTestNotebook);
        }
        FixtureStoryPublishLists();
    }
    pair[0] = 0;
}
bool storyTestSelectStages, storyTestIgnoreFinished, storyTestOperationValue;
int storyTestStageCommits;
uintptr_t storyTestCompletionLatch;
bool FixtureStoryConditionValue(uintptr_t condition) { return Read<uint8_t>(condition + 12) != 0; }
bool FixtureStoryOperationValue(uintptr_t) { return storyTestOperationValue; }
// Models the engine's stage choice: failed, disabled, finished, then ordinary stages,
// each array from its end; a missing condition is available. A committed finished stage
// raises Finished, which the story template latches.
void FixtureStorySelectStage(uintptr_t intel)
{
    auto available = [](uintptr_t stage) {
        const auto condition = Read<uintptr_t>(stage + 0x90);
        return !condition || reinterpret_cast<bool(*)(uintptr_t)>(Read<uintptr_t>(Read<uintptr_t>(condition) + 5 * 8))(condition);
    };
    const auto current = Read<uintptr_t>(intel + 0x2B8);
    if (current && (Read<uint8_t>(current + 0xA0) || Read<uint8_t>(current + 0xA1) || Read<uint8_t>(current + 0xA2))) return;
    for (const int64_t offset : {0x100, 0xE8, 0xD0, 0xB8})
    {
        const auto range = Read<std::array<uintptr_t, 3>>(intel + offset);
        for (auto at = range[1]; at > range[0]; at -= 16)
        {
            const auto row = Read<std::array<uintptr_t, 2>>(at - 16);
            if (!available(row[1])) continue;
            if (Read<uintptr_t>(intel + 0x2B0) == row[0]) return;
            std::memcpy(reinterpret_cast<void*>(intel + 0x2B0), row.data(), sizeof(row));
            ++storyTestStageCommits;
            if (Read<uint8_t>(row[1] + 0xA0) && !storyTestIgnoreFinished && storyTestCompletionLatch)
                *reinterpret_cast<uint8_t*>(storyTestCompletionLatch + 12) = 1;
            return;
        }
    }
}
void FixtureStoryRefresh(uintptr_t intel)
{
    const auto condition = Read<uintptr_t>(intel + 0x90);
    if (condition && !Read<uint8_t>(condition + 12) && (Read<uint8_t>(intel + 0x2FC) & 1))
    {
        std::array<uintptr_t, 2> pair{intel + 8, intel};
        FixtureStoryWithdraw(storyTestManager, pair.data());
        *reinterpret_cast<uint8_t*>(intel + 0x2FC) &= static_cast<uint8_t>(~1);
    }
    if (storyTestSelectStages) FixtureStorySelectStage(intel);
}
void FixtureStoryDiscoveryTick()
{
    const auto available = storyTestAvailable;
    for (const auto& row : available)
        if (std::none_of(storyTestNotebook.begin(), storyTestNotebook.end(), [&](const auto& member) { return member[0] == row[0]; }))
        {
            auto pair = row;
            FixtureStoryReveal(storyTestManager, pair.data());
        }
}

void TestMissionStoryFamily(uint64_t storyBlueprint)
{
    Scene scene;
    listedStories.clear(); listedStoryGeneration.clear();
    storyTestReveals = storyTestWithdrawals = storyTestRelockWrites = 0;
    storyTestConditionWrites = storyTestAvailabilityWrites = 0;
    storyTestIgnoreReveal = storyTestIgnoreWithdrawal = storyTestIgnoreRelock = false;
    storyTestNotebook.clear(); storyTestAvailable.clear(); storyTestRelockValues.clear();
    std::array<uintptr_t, 8> boolTable{}, conditionTable{}, intelTable{}, managerTable{}, operationTable{};
    conditionTable[5] = reinterpret_cast<uintptr_t>(&FixtureStoryConditionValue);
    operationTable[5] = reinterpret_cast<uintptr_t>(&FixtureStoryOperationValue);
    storyTestSelectStages = storyTestIgnoreFinished = storyTestOperationValue = false;
    storyTestStageCommits = 0; storyTestCompletionLatch = 0;
    std::array<unsigned char, 0x100> notebookManager{};
    Put(notebookManager, 0, Address(managerTable));
    storyTestManager = Address(notebookManager); FixtureStoryPublishLists();
    storyBinding = {Address(intelTable), reinterpret_cast<uintptr_t>(&FixtureStoryReveal), reinterpret_cast<uintptr_t>(&FixtureStoryWithdraw), storyTestManager,
        Address(boolTable), Address(conditionTable), reinterpret_cast<uintptr_t>(&FixtureStoryCondition), reinterpret_cast<uintptr_t>(&FixtureStoryRefresh)};
    setPropertyFunction = reinterpret_cast<uintptr_t>(&FixtureStoryProperty);
    uintptr_t table{};
    discoveryTemplateVtable = Address(table);
    const auto& story = *std::find_if(std::begin(MissionStoryCatalog), std::end(MissionStoryCatalog),
        [&](const auto& s) { return s.storyBlueprint == storyBlueprint; });
    std::array<unsigned char, 0x200> owner{}, helper{}, main{};
    std::array<unsigned char, 0x700> allocation{};
    std::array<unsigned char, 0x80> rootType{}, flagType{}, intelType{}, refType{}, refId{}, propInfo{}, propData{};
    std::array<unsigned char, 0x80> conditionRefType{}, conditionRefId{};
    std::array<unsigned char, 40> brick{};
    auto rid = [](auto& memory, size_t at, uint64_t id) { Put(memory, at, std::array<uint32_t, 2>{static_cast<uint32_t>(id >> 32), static_cast<uint32_t>(id)}); };
    auto array = [](auto& memory, size_t at, const auto& list) {
        auto p = reinterpret_cast<uintptr_t>(list.data());
        Put(memory, at, std::array<uintptr_t, 3>{p, p + list.size() * sizeof(list[0]), 0});
    };
    std::vector<uint64_t> ids(story.index + 1), offsets(ids.size()), children(ids.size());
    std::vector<unsigned char> active(ids.size());
    uintptr_t mask = reinterpret_cast<uintptr_t>(active.data());
    active[story.index] = 1; ids[story.index] = story.entity; offsets[story.index] = 0x100; children[story.index] = Address(helper);
    Put(owner, 0, discoveryTemplateVtable); rid(owner, 8, story.blueprint); Put(owner, 0x198, Address(mask));
    array(owner, 0x30, children); array(owner, 0x48, offsets); array(owner, 0xD8, ids);
    std::array<uintptr_t, 2> rootInterface{voidTypeId, 0x40}; std::array<uintptr_t, 3> rootInterfaces{Address(rootInterface), Address(rootInterface) + sizeof(rootInterface), 0};
    Put(rootType, 0, uint16_t{0x200}); Put(rootType, 0x20, Address(rootInterfaces)); Put(rootType, 0x58, uint64_t{1});
    Put(allocation, 0, Address(rootType)); Put(allocation, 0x38, Address(owner));
    std::array<uint64_t, 125> helperIds{}, helperOffsets{}, helperChildren{}, mainIds{}, mainOffsets{}, mainChildren{};
    Put(helper, 0, discoveryTemplateVtable); rid(helper, 8, storyBlueprint);
    Put(main, 0, discoveryTemplateVtable); rid(main, 8, IntelHelperBlueprint);
    helperIds[57] = 0x2A71CFA6AC26BF6EULL; helperOffsets[57] = 0x20; helperChildren[57] = Address(main);
    helperIds[100] = 0x25848D6C2CD1A7CDULL; helperOffsets[100] = 0x60;
    helperIds[29] = 0xD6041ACF16FF9604ULL; helperOffsets[29] = 0x108;
    // Each generation's Finished latch resolves to the same owned allocation+0x5A0 slot.
    helperIds[124] = StoryCompletedChild; helperOffsets[124] = 0x4A0;
    mainIds[1] = 0xE0F918E9DFB7AC81ULL; mainOffsets[1] = 0x40;
    mainIds[2] = 0x7C08798649F78A78ULL; mainOffsets[2] = 0xE8;
    mainIds[3] = LegacyStoryFinishedChild; mainOffsets[3] = 0x480;
    array(helper, 0x30, helperChildren); array(helper, 0x48, helperOffsets); array(helper, 0xD8, helperIds);
    array(main, 0x30, mainChildren); array(main, 0x48, mainOffsets); array(main, 0xD8, mainIds);
    // Authored helper identity is verified in its owner's table. A nested root may
    // have a different resolved ID, and does not own its parent's allocation.
    Put(allocation, 0x100, Address(rootType)); Put(allocation, 0x120, Address(rootType));
    Put(allocation, 0x158, Address(boolTable)); Put(allocation, 0x160, Address(flagType)); Put(allocation, 0x170, Address(conditionTable));
    Put(allocation, 0x200, Address(intelTable)); Put(allocation, 0x208, Address(intelType)); Put(intelType, 0x58, uint64_t{0x123});
    std::array<unsigned char, 0x80> completionType{};
    Put(allocation, 0x598, Address(boolTable)); Put(allocation, 0x5A0, Address(completionType)); Put(allocation, 0x5B0, Address(conditionTable));
    Put(refType, 8, uint16_t{1}); Put(refType, 16, reinterpret_cast<uintptr_t>("bool")); Put(refId, 8, Address(refType));
    Put(propInfo, 0, reinterpret_cast<uintptr_t>("m_bRelock")); Put(propInfo, 8, uint32_t{0x6D55DB28});
    Put(propData, 0, Address(propInfo) + 16); Put(propData, 8, int64_t{0x290});
    Put(propData, 16, uint32_t{0x6D55DB28}); Put(propInfo, 16, Address(refId));
    Put(conditionRefType, 8, uint16_t{16}); Put(conditionRefType, 12, uint16_t{5});
    Put(conditionRefType, 16, reinterpret_cast<uintptr_t>("TEntityRef<IBoolCondition>")); Put(conditionRefId, 8, Address(conditionRefType));
    Put(propInfo, 56, reinterpret_cast<uintptr_t>("m_rAvailableCondition")); Put(propInfo, 64, uint32_t{0x1F173489}); Put(propInfo, 72, Address(conditionRefId));
    Put(propData, 40, Address(propInfo) + 72); Put(propData, 48, int64_t{0x80}); Put(propData, 56, uint32_t{0x1F173489});
    std::array<uintptr_t, 3> propArray{Address(propData), Address(propData) + 80, 0}; Put(intelType, 8, Address(propArray));
    Put(brick, 0, Address(allocation)); rid(brick, 8, story.factory); array(scene.context, 0xC0, brick);
    std::array<unsigned char, 8> configured{}; rid(configured, 0, story.factory); array(scene.context, 0x68, configured);
    Put(scene.registry, 0x390, std::array<uintptr_t, 3>{}); // Mission listing does not require a registered 47.
    auto list = [&] { return Invoke(Signal("GetEntity", MissionStoriesProperty)); };
    auto data = [](const Value& result) {return Field(Field(Field(Field(result, "entity"), "properties"), MissionStoriesProperty), "data");};
    auto change = [&](int number, bool desired) {return Invoke(PlayerCheat(MissionStoriesProperty, Object({{"slot", Numeric(number)}, {"unlocked", Boolean(desired)}})));};
    Value rows = data(list()); size_t slot = 0;
    for (size_t i = 0; i < rows.items.size(); ++i) if (Text(Field(rows.items[i], "name")) == story.name) slot = i+1;
    Check(slot && Field(rows.items[slot-1], "unlocked").kind == Kind::Bool, "catalogue lists the title and notebook flag for this template family");
    Check(Field(rows.items[slot-1], "completed").kind == Kind::Bool && !Field(rows.items[slot-1], "completed").boolean,
        "listing reads this generation's own completion latch");
    Check(Field(rows.items[slot-1], "image").kind == Kind::Null && Field(rows.items[slot-1], "outcome").kind == Kind::Null,
        "an absent tile resource and an unqualified result stage are reported as unknown");
    Put(allocation, 0x3C8, std::array<uint32_t, 2>{0x00471174u, 0x872626F8u}); // m_pImageRID, high DWORD first
    Check(Text(Field(data(list()).items[slot-1], "image")) == "00471174872626f8", "listing reports the notebook tile's resource ID");
    const uintptr_t intel = Address(allocation) + 0x200, intelRef = intel + 8;
    allocation[0x4FC] = 1;
    storyTestAvailable.push_back({intelRef, intel}); FixtureStoryPublishLists();
    Check(!Field(data(list()).items[slot-1], "unlocked").boolean,
        "availability bit and available-manager membership alone do not mean notebook discovery");
    allocation[0x4FC] = 0; storyTestAvailable.clear(); FixtureStoryPublishLists();
    // Unavailable authored regular stages must remain unchanged by notebook revelation.
    std::array<unsigned char, 0x310> stage{};
    Put(stage, 0, Address(intelTable));
    std::array<uintptr_t, 2> stageRef{Address(stage) + 8, Address(stage)};
    Put(allocation, 0x2B8, std::array<uintptr_t, 3>{Address(stageRef), Address(stageRef) + sizeof(stageRef), 0});
    const auto originalStage = stage;
    Check(Field(data(change(static_cast<int>(slot), true)), "unlocked").boolean && storyTestReveals == 1 && !storyTestRelockWrites,
        "native reveal discovers an inactive story with unavailable children without rewiring their conditions");
    Check(allocation[0x499] == 1 && !allocation[0x4FC] && storyTestNotebook.size() == 1 && storyTestAvailable.empty() && stage == originalStage,
        "discovery is independently confirmed in latch and notebook, while availability and stages are preserved");
    Check(Field(data(list()).items[slot-1], "unlocked").boolean, "listing reports actual notebook discovery");
    change(static_cast<int>(slot), true); Check(storyTestReveals == 1, "reapplying a confirmed unlock is idempotent");
    change(static_cast<int>(slot), false);
    Check(!allocation[0x499] && storyTestNotebook.empty() && !allocation[0x498] && storyTestWithdrawals == 1 && storyTestRelockValues == std::vector<bool>({true, false}),
        "withdrawal relocks an unavailable story and restores an originally false relock property");
    const int writesAfterOff = storyTestRelockWrites;
    change(static_cast<int>(slot), false);
    Check(storyTestWithdrawals == 1 && storyTestRelockWrites == writesAfterOff, "reapplying a confirmed lock is idempotent");
    allocation[0x498] = 1;
    change(static_cast<int>(slot), true); change(static_cast<int>(slot), false);
    Check(allocation[0x498] == 1 && !allocation[0x499] && storyTestNotebook.empty(), "an originally true relock property remains true");
    allocation[0x498] = 0;
    storyTestIgnoreReveal = true;
    Reject([&] { change(static_cast<int>(slot), true); }, "notebook did not confirm");
    Check(!allocation[0x499] && storyTestNotebook.empty(), "native return alone cannot confirm an unlock");
    storyTestIgnoreReveal = false;
    change(static_cast<int>(slot), true);
    storyTestIgnoreWithdrawal = true;
    Reject([&] { change(static_cast<int>(slot), false); }, "notebook did not confirm");
    Check(!allocation[0x498] && allocation[0x499] && storyTestNotebook.size() == 1,
        "failed withdrawal restores the original relock policy and reports unchanged notebook state");
    storyTestIgnoreWithdrawal = false;
    change(static_cast<int>(slot), false);
    Check(stage == originalStage, "notebook transitions leave all authored child-stage conditions and progression intact");
    change(static_cast<int>(slot), true);
    allocation[0x4FC] = 1;
    storyTestAvailable.push_back({intelRef, intel}); FixtureStoryPublishLists();
    change(static_cast<int>(slot), false);
    Check(!allocation[0x499] && !(allocation[0x4FC] & 1) && storyTestNotebook.empty() && storyTestAvailable.empty() && !allocation[0x498],
        "locking an active story removes availability and notebook membership and restores relock policy");
    Check(Read<uintptr_t>(intel + 0x88) == Address(allocation) + 0x160 && Read<uintptr_t>(intel + 0x90) == Address(allocation) + 0x170 && !allocation[0x17C],
        "the root availability override uses the existing scene-owned condition, now false");
    const int revealsBeforeTick = storyTestReveals;
    FixtureStoryRefresh(intel); FixtureStoryDiscoveryTick();
    Check(storyTestReveals == revealsBeforeTick && !allocation[0x499] && storyTestNotebook.empty(),
        "a later native discovery tick cannot rediscover the explicitly locked story");
    change(static_cast<int>(slot), true);
    Check(allocation[0x17C] && allocation[0x499] && stage == originalStage,
        "unlock restores the owned root condition and reveals without replacing stage availability");
    change(static_cast<int>(slot), false);

    // Completion drives the story's own finished stage. Each family exercises one qualified template.
    const auto& pattern = FinishedStagePatterns[storyBlueprint == MissionStoryBlueprint ? 0 : 1];
    auto complete = [&](int number) { return Invoke(PlayerCheat(MissionStoriesProperty, Object({{"slot", Numeric(number)}, {"action", String("complete")}}))); };
    std::array<unsigned char, 0x310> finishedStage{}, disabledStage{}, failedStage{};
    std::array<unsigned char, 0x80> finishedType{}, otherStageType{}, latchMemory{}, latchType{}, disabledBool{}, regularBool{}, failedOperation{};
    Put(finishedType, 0x58, pattern.stage); Put(otherStageType, 0x58, uint64_t{0x456});
    Put(latchMemory, 0, Address(boolTable)); Put(latchMemory, 8, Address(latchType)); Put(latchMemory, 0x18, Address(conditionTable));
    Put(latchType, 0x58, pattern.latch);
    Put(disabledBool, 0, Address(conditionTable)); Put(regularBool, 0, Address(conditionTable)); Put(failedOperation, 0, Address(operationTable));
    Put(finishedStage, 0, Address(intelTable)); Put(finishedStage, 8, Address(finishedType));
    Put(finishedStage, 0x88, Address(latchMemory) + 8); Put(finishedStage, 0x90, Address(latchMemory) + 0x18); finishedStage[0xA0] = 1;
    Put(disabledStage, 0, Address(intelTable)); Put(disabledStage, 8, Address(otherStageType));
    Put(disabledStage, 0x90, Address(disabledBool)); disabledStage[0xA1] = 1;
    Put(failedStage, 0, Address(intelTable)); Put(failedStage, 8, Address(otherStageType));
    Put(failedStage, 0x90, Address(failedOperation)); failedStage[0xA2] = 1;
    Put(stage, 8, Address(otherStageType)); Put(stage, 0x90, Address(regularBool));
    // Each array reference names the stage template's root, authored in the mission brick, while
    // its interface pointer is that template's intel child (as observed in live Paris stories).
    std::array<unsigned char, 0x20> finishedRoot{}, disabledRoot{}, failedRoot{};
    std::array<unsigned char, 0x80> finishedRootType{}, otherRootType{};
    Put(finishedRootType, 0x58, uint64_t{0x64047A22AFBF0547ULL}); Put(otherRootType, 0x58, uint64_t{0x73294EB0F82E8808ULL});
    Put(finishedRoot, 0, Address(finishedRootType)); Put(disabledRoot, 0, Address(otherRootType)); Put(failedRoot, 0, Address(otherRootType));
    // As in Lights Out, a disabled-flagged stage can follow the real completion stage.
    std::array<std::array<uintptr_t, 2>, 2> finishedRows{{{Address(finishedRoot), Address(finishedStage)}, {Address(disabledRoot), Address(disabledStage)}}};
    std::array<std::array<uintptr_t, 2>, 1> failedRows{{{Address(failedRoot), Address(failedStage)}}};
    array(allocation, 0x2D0, finishedRows); array(allocation, 0x300, failedRows);
    storyTestSelectStages = true; storyTestCompletionLatch = Address(allocation) + 0x5B0; storyCompletionQualified = true;
    auto resetCompletion = [&] {
        Put(allocation, 0x4B0, std::array<uintptr_t, 2>{}); latchMemory[0x24] = 0; allocation[0x5BC] = 0;
        disabledBool[12] = 0; storyTestOperationValue = false; storyTestIgnoreFinished = false;
    };
    rows = data(list());
    Reject([&] { Invoke(PlayerCheat(MissionStoriesProperty, Object({{"slot", Numeric(static_cast<int>(slot))}, {"action", String("finish")}}))); }, "supported mission story action");
    const int writesBeforeCompletion = storyTestConditionWrites;
    Put(finishedType, 0x58, uint64_t{0x789});
    Reject([&] { complete(static_cast<int>(slot)); }, "no completion stage that the trainer supports");
    Put(finishedType, 0x58, pattern.stage); Put(latchType, 0x58, uint64_t{0x789});
    Reject([&] { complete(static_cast<int>(slot)); }, "no completion stage that the trainer supports");
    Put(latchType, 0x58, pattern.latch);
    finishedRoot[12] = 8; // the authored stage root is being deleted
    Reject([&] { complete(static_cast<int>(slot)); }, "no completion stage that the trainer supports");
    finishedRoot[12] = 0;
    Check(storyTestConditionWrites == writesBeforeCompletion && !latchMemory[0x24] && !storyTestStageCommits,
        "an unrecognised stage or shared latch is refused before any write");
    storyTestOperationValue = true;
    Reject([&] { complete(static_cast<int>(slot)); }, "already ended this mission story");
    storyTestOperationValue = false; disabledBool[12] = 1;
    Reject([&] { complete(static_cast<int>(slot)); }, "already ended this mission story");
    disabledBool[12] = 0;
    Check(storyTestConditionWrites == writesBeforeCompletion && !latchMemory[0x24],
        "an available failed or disabled result blocks completion without writes");
    storyTestIgnoreFinished = true;
    Reject([&] { complete(static_cast<int>(slot)); }, "completion signal was not observed");
    Check(latchMemory[0x24] == 1 && Read<uintptr_t>(intel + 0x2B8) == Address(finishedStage),
        "a committed stage without the template's Finished latch is reported, not claimed");
    resetCompletion();
    latchMemory[0x24] = 1; // The stage's own unlock logic has already fired; only selection is pending.
    const int writesBeforePending = storyTestConditionWrites;
    Value pending = data(complete(static_cast<int>(slot)));
    Check(!Field(pending, "alreadyCompleted").boolean && storyTestConditionWrites == writesBeforePending && allocation[0x5BC] == 1,
        "a pending completion stage is committed without a second latch write");
    resetCompletion();
    const int commitsBefore = storyTestStageCommits, writesBefore = storyTestConditionWrites;
    Value completed = data(complete(static_cast<int>(slot)));
    Check(Field(completed, "completed").boolean && !Field(completed, "alreadyCompleted").boolean && Field(completed, "signalObserved").boolean &&
        Text(Field(completed, "name")) == story.name, "completion reports the story and its observed Finished latch");
    Check(latchMemory[0x24] == 1 && storyTestConditionWrites == writesBefore + 1 && storyTestStageCommits == commitsBefore + 1 &&
        Read<uintptr_t>(intel + 0x2B0) == Address(finishedRoot) && Read<uintptr_t>(intel + 0x2B8) == Address(finishedStage) && allocation[0x5BC] == 1,
        "one private latch write lets the engine commit the finished stage and raise Finished");
    Check(!allocation[0x499] && storyTestNotebook.empty() && !disabledBool[12] && !failedStage[0xA0] && stage[0xA0] == 0,
        "completion leaves notebook discovery, other result stages and ordinary stages unchanged");
    Check(Field(data(list()).items[slot-1], "completed").boolean && Text(Field(data(list()).items[slot-1], "outcome")) == "completed",
        "listing reports the completed story and its committed result stage");
    const int writesAfterComplete = storyTestConditionWrites;
    Check(Field(data(complete(static_cast<int>(slot))), "alreadyCompleted").boolean && storyTestConditionWrites == writesAfterComplete,
        "completing an already finished story is idempotent");
    Put(disabledStage, 0x90, uintptr_t{0}); // A stage without a condition is available to the engine.
    resetCompletion();
    Reject([&] { complete(static_cast<int>(slot)); }, "already ended this mission story");
    Put(disabledStage, 0x90, Address(disabledBool));
    resetCompletion();
    Put(allocation, 0x2D0, std::array<uintptr_t, 3>{}); Put(allocation, 0x300, std::array<uintptr_t, 3>{});
    Reject([&] { complete(static_cast<int>(slot)); }, "no completion stage that the trainer supports");
    Put(stage, 8, uintptr_t{0}); Put(stage, 0x90, uintptr_t{0});
    storyTestSelectStages = false; storyTestCompletionLatch = 0; storyCompletionQualified = false;
    Put(owner, 0, uintptr_t{0});
    rows = data(list()); Check(rows.items.size() > 0 && Field(rows.items[slot-1], "unlocked").kind == Kind::Null, "incompatible live row doesn't erase the mission's titles");
    Put(scene.context, 0xC0, std::array<uintptr_t, 3>{});
    Check(data(list()).items.size() == rows.items.size(), "configured but not allocated bricks retain their list");
    Put(scene.context, 0xC0, std::array<uintptr_t, 3>{0x10000, 0x10001, 0});
    Check(data(list()).items.size() == rows.items.size(), "transitional allocated table preserves names from the configured mission bricks");
    Reject([&] { change(static_cast<int>(slot), true); }, "still loading");
    Put(scene.context, 0x68, std::array<uintptr_t, 3>{});
    Reject([&] { list(); }, "still loading");
    array(scene.context, 0xC0, brick); array(scene.context, 0x68, configured);
    Put(scene.context, 0x60, uint64_t{12345});
    Reject([&] { change(static_cast<int>(slot), true); }, "List this run");
    storyBinding = {}; discoveryTemplateVtable = 0; storyTestManager = 0;
    storyTestNotebook.clear(); storyTestAvailable.clear(); storyTestRelockValues.clear();
}
void TestMissionStoryUnlocks()
{
    TestMissionStoryFamily(MissionStoryBlueprint);
    TestMissionStoryFamily(LegacyMissionStoryBlueprint);
}
