#pragma once
#include "GlacierMissionStoryCatalog.h"

constexpr char MissionStoriesProperty[] = "trainer.MissionStories";
constexpr uint64_t StoryUnlockedChild = 0x25848D6C2CD1A7CDULL;
constexpr uint64_t IntelHelperBlueprint = 0x0084532A99933BC6ULL;
constexpr uint32_t StoryAvailabilityProperty = 0x1F173489; // CRC32("m_rAvailableCondition")
constexpr uint32_t StoryRelockProperty = 0x6D55DB28; // CRC32("m_bRelock")
struct StoryBinding
{
    uintptr_t intelTable{}, reveal{}, withdraw{}, manager{};
    uintptr_t boolTable{}, conditionTable{}, setBool{}, recalculate{};
};
StoryBinding storyBinding;
void RequireIntelProperty(uint32_t rva, const char* name, uint32_t id, uint32_t typeRva, uint64_t offset)
{
    const auto descriptor = imageBase + rva;
    if (CString(Read<uintptr_t>(descriptor), 64) != name || Read<uint32_t>(descriptor + 8) != id ||
        Read<uintptr_t>(descriptor + 16) != imageBase + typeRva || Read<uint64_t>(descriptor + 24) != offset)
        Fail("The mission story layout differs from the supported game build.");
}
constexpr int64_t StoryImageOffset = 0x1C8; // m_pImageRID: the notebook tile's GFXI resource
void QualifyStoryBinding()
{
    if (storyBinding.reveal) return;
    RequireIntelProperty(0x1EFBBF0, "m_pImageRID", 0x4FB87BA8, 0x4628C10, StoryImageOffset);
    QualifyDiscoveryEntities();
    Anchor(0x21AAB0, "0FB6410CC3"); // ZValueBoolBasic's condition getter
    Anchor(0xE30B20, "488B41184883C11841B001410FB6D048FF6038");
    Anchor(0xE30B80, "38510C741188510C4584C0741D4883C1E8E94A000000");
    Anchor(0xE0F8FC, "488D0575AF0E01488BF9488901"); // ZIntelEntity primary vtable
    Anchor(0xE122C7, "0FB681FC020000"); // the engine's intel-state reconciliation
    Anchor(0xE12600, "488B8F900000004885C974"); // current unlock condition interface
    Anchor(0xE12874, "E837B9FFFF808FFC02000001"); // publish in the intel manager, mark available
    Anchor(0xE12945, "E826BAFFFF80A7FC020000FE"); // withdraw from the manager, clear availability
    Anchor(0xE0E9B0, "48895C240848896C2410488974241857415641574883EC60");
    Anchor(0xE0EAD1, "488D4E28488BD7E843B829FF"); // publish in the discovered notebook list
    Anchor(0xE0EBEE, "488B4F08E8091E0000"); // normal discover notification
    Anchor(0xE10A52, "C6839902000001"); // discovered latch, distinct from available bit +2FC
    Anchor(0xE0E408, "0F84B8000000"); // removal also handles an inactive notebook entry
    Anchor(0xE0E4CA, "4038B198020000");
    Anchor(0xE0E4D7, "4088B199020000");
    if (Read<uintptr_t>(imageBase + 0x315F180) != imageBase + 0x1EFA708)
        Fail("The mission notebook manager differs from the supported game build.");
    const auto condition = imageBase + 0x1EFF300;
    if (Read<uintptr_t>(condition + 5 * 8) != imageBase + 0x21AAB0 ||
        Read<uintptr_t>(condition + 7 * 8) != imageBase + 0xE30B80)
        Fail("The mission story condition differs from the supported game build.");
    const auto available = imageBase + 0x1EFB4B8;
    if (CString(Read<uintptr_t>(available), 64) != "m_rAvailableCondition" ||
        Read<uint32_t>(available + 8) != StoryAvailabilityProperty ||
        Read<uintptr_t>(available + 16) != imageBase + 0x46287C0 ||
        Read<uint64_t>(available + 24) != 0x88)
        Fail("The mission story notebook condition registration differs from the supported game build.");
    const auto relock = imageBase + 0x1EFBF70;
    if (CString(Read<uintptr_t>(relock), 64) != "m_bRelock" || Read<uint32_t>(relock + 8) != StoryRelockProperty ||
        Read<uintptr_t>(relock + 16) != imageBase + 0x2379AA0 || Read<uint64_t>(relock + 24) != 0x298)
        Fail("The mission notebook relock registration differs from the supported game build.");
    storyBinding = {imageBase + 0x1EFA878, imageBase + 0xE0E9B0, imageBase + 0xE0E370, imageBase + 0x315F180,
        imageBase + 0x1F006E0, condition, imageBase + 0xE30B80, imageBase + 0xE122B0};
}

// WOA's scene configuration identifies the mission and its additional brick factories even
// when an individual instance has not been allocated. Names do not require engine entities.
struct StoryOwners { std::map<uint64_t, uintptr_t> roots; bool complete = true; };
StoryOwners CurrentStoryOwners()
{
    RequireScene();
    StoryOwners owners;
    const auto sceneFactory = DiscoveryResourceId(Offset(sceneContext, 0x60));
    owners.roots.emplace(sceneFactory, sceneReference);
    try
    {
        const auto configured = ArrayView(Offset(sceneContext, 0x68), 8, 4096);
        for (size_t i = 0; i < configured.count; ++i)
            owners.roots.try_emplace(DiscoveryResourceId(Offset(configured.data, static_cast<int64_t>(8 * i))), 0);
    }
    catch (const std::exception&) { owners.complete = false; }
    try
    {
        const auto allocated = ArrayView(Offset(sceneContext, 0xC0), 0x28, 4096);
        for (size_t i = 0; i < allocated.count; ++i)
        {
            const auto brick = Offset(allocated.data, static_cast<int64_t>(0x28 * i));
            const auto rid = DiscoveryResourceId(Offset(brick, 8)), ref = Read<uintptr_t>(brick);
            auto& existing = owners.roots[rid];
            if (ref && existing && existing != ref) existing = UINTPTR_MAX;
            else if (ref && !existing) existing = ref;
        }
    }
    catch (const std::exception&) { owners.complete = false; }
    return owners;
}

struct StoryNode { uintptr_t physical{}, blueprint{}; };
StoryNode StoryChild(const StoryNode& parent, uint64_t blueprintId, uint32_t slot, uint64_t id)
{
    const auto layout = ReadDiscoveryTemplate(parent.blueprint, blueprintId);
    const auto physical = DiscoveryIndexedReference(parent.physical, layout, slot, id);
    if (!physical) Fail("The story entity has not loaded.");
    return {physical, Read<uintptr_t>(Offset(layout.blueprints.data, static_cast<int64_t>(8 * slot)))};
}
// Each story template latches its own Finished output: story child 124 "Completed" in the
// current generation, and intel helper child 3 "Finished" in the legacy generation.
constexpr uint64_t StoryCompletedChild = 0xD4545477EECB4FF4ULL;
constexpr uint64_t LegacyStoryFinishedChild = 0xE9CBA43FCB3859C4ULL;
struct StoryState
{
    Entity flagEntity{}, intelEntity{}; uintptr_t condition{}, intel{}; bool unlocked{};
    uintptr_t completion{}; // optional latch condition; zero when this run does not expose it
    std::optional<bool> completed() const
    {
        if (!completion) return std::nullopt;
        const auto value = Read<uint8_t>(Offset(completion, 12));
        return value <= 1 ? std::optional<bool>(value != 0) : std::nullopt;
    }
};
uintptr_t StoryObject(const Entity& entity, uintptr_t table)
{
    // ZEntityImpl holds its canonical ZEntityRef at primary + 8. Compounds can also
    // expose the class at a separate reflected interface offset.
    const auto primary = Offset(entity.reference, -8);
    if (Read<uintptr_t>(primary) == table) return primary;
    for (const auto& item : Interfaces(entity))
        if (item.address && Read<uintptr_t>(item.address) == table) return item.address;
    Fail("The live story object differs from the supported game layout.");
}
uintptr_t StoryBoolCondition(const Entity& entity)
{
    const auto condition = Offset(StoryObject(entity, storyBinding.boolTable), 0x18);
    if (Read<uintptr_t>(condition) != storyBinding.conditionTable || Read<uint8_t>(Offset(condition, 12)) > 1)
        Fail("The mission story condition is unavailable.");
    return condition;
}
uintptr_t StoryCompletionLatch(const StoryNode& parent, uint64_t blueprint, uint32_t slot, uint64_t id)
{
    // Completion is reported only when the latch is present; listing and unlocking never depend on it.
    try
    {
        const auto entity = DiscoveryInstance(StoryChild(parent, blueprint, slot, id).physical);
        return entity.reference ? StoryBoolCondition(entity) : 0;
    }
    catch (const std::exception&) { return 0; }
}
StoryState ReadStory(const StoryOwners& owners, const MissionStoryDefinition& story)
{
    auto found = owners.roots.find(story.factory);
    if (found == owners.roots.end() || !found->second || found->second == UINTPTR_MAX) Fail("The selected story brick is unavailable.");
    QualifyStoryBinding();
    auto root = DiscoveryInstance(found->second);
    if (!root.reference) Fail("The story brick is still loading.");
    // The engine calls GetSubEntity on the original allocation base, including when
    // its type pointer is a relative alias to the canonical logical entity.
    const StoryNode owner{found->second, DiscoveryRootBlueprint(root)};
    auto instance = StoryChild(owner, story.blueprint, story.index, story.entity);
    StoryNode intel, flag;
    uintptr_t completion = 0;
    if (story.storyBlueprint == LegacyMissionStoryBlueprint)
    {
        auto main = StoryChild(instance, LegacyMissionStoryBlueprint, 57, 0x2A71CFA6AC26BF6EULL);
        flag = StoryChild(main, IntelHelperBlueprint, 1, 0xE0F918E9DFB7AC81ULL);
        intel = StoryChild(main, IntelHelperBlueprint, 2, 0x7C08798649F78A78ULL);
        completion = StoryCompletionLatch(main, IntelHelperBlueprint, 3, LegacyStoryFinishedChild);
    }
    else
    {
        flag = StoryChild(instance, MissionStoryBlueprint, 100, StoryUnlockedChild);
        intel = StoryChild(instance, MissionStoryBlueprint, 29, 0xD6041ACF16FF9604ULL);
        completion = StoryCompletionLatch(instance, MissionStoryBlueprint, 124, StoryCompletedChild);
    }
    const auto flagEntity = DiscoveryInstance(flag.physical), intelEntity = DiscoveryInstance(intel.physical);
    if (!flagEntity.reference || !intelEntity.reference) Fail("The mission story condition or notebook entry is unavailable.");
    const auto condition = StoryBoolCondition(flagEntity);
    const auto notebook = StoryObject(intelEntity, storyBinding.intelTable);
    const auto discovered = Read<uint8_t>(Offset(notebook, 0x299));
    if (discovered > 1) Fail("The mission notebook discovery state is unavailable.");
    return {flagEntity, intelEntity, condition, notebook, discovered != 0, completion};
}

size_t StoryNotebookEntries(const StoryState& state)
{
    const auto entries = ArrayView(Offset(storyBinding.manager, 0x28), 16, 16384);
    size_t matches = 0;
    for (size_t i = 0; i < entries.count; ++i)
    {
        const auto entry = Read<std::array<uintptr_t, 2>>(Offset(entries.data, static_cast<int64_t>(16 * i)));
        if (entry[0] == state.intelEntity.reference && entry[1] == state.intel) ++matches;
    }
    if (matches > 1) Fail("The mission notebook contains duplicate story entries. Reload the mission before changing it.");
    return matches;
}

// The notebook tile's resource ID, stored high DWORD first like other runtime resource IDs.
Value StoryImage(const StoryState& state)
{
    const auto id = DiscoveryResourceId(Offset(state.intel, StoryImageOffset));
    return id && id != UINT64_MAX ? String(Hex(id)) : Value{};
}
Value StoryOutcome(uintptr_t intel); // completed, failed or closed once the engine commits a result stage
std::string listedStoryGeneration;
std::vector<const MissionStoryDefinition*> listedStories;
Value ListMissionStories(const std::string& generation)
{
    const auto owners = CurrentStoryOwners();
    std::vector<const MissionStoryDefinition*> displayed;
    for (const auto& story : MissionStoryCatalog) if (owners.roots.count(story.factory)) displayed.push_back(&story);
    if (displayed.empty() && !owners.complete) Fail("The mission's story bricks are still loading. Refresh the list once 47 is playable.");
    std::stable_sort(displayed.begin(), displayed.end(), [](const auto* a, const auto* b) { return std::strcmp(a->name, b->name) < 0; });
    Value rows = Array();
    for (const auto* story : displayed)
    {
        Value state, completed, outcome, image;
        try
        {
            const auto current = ReadStory(owners, *story);
            state = Boolean(current.unlocked);
            if (const auto finished = current.completed()) completed = Boolean(*finished);
            outcome = StoryOutcome(current.intel);
            image = StoryImage(current);
        }
        catch (const std::exception&) { } // The name stays visible when only that entry is unavailable.
        rows.items.push_back(Object({{"name", String(story->name)}, {"unlocked", std::move(state)}, {"completed", std::move(completed)},
            {"outcome", std::move(outcome)}, {"image", std::move(image)}}));
    }
    RequireScene();
    if (sceneGeneration != generation) Fail("The mission changed while listing its stories.");
    listedStories = std::move(displayed); listedStoryGeneration = generation;
    return rows;
}

bool CallStoryBool(uintptr_t condition, bool unlocked) noexcept
{
    __try { reinterpret_cast<void(*)(uintptr_t, bool, bool)>(storyBinding.setBool)(condition, unlocked, true); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool RefreshStoryIntel(uintptr_t intel) noexcept
{
    __try { reinterpret_cast<void(*)(uintptr_t)>(storyBinding.recalculate)(intel); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool CallStoryNotebook(uintptr_t function, uintptr_t reference, uintptr_t intel) noexcept
{
    // These engine operations consume the caller's reference pair.
    std::array<uintptr_t, 2> entry{reference, intel};
    __try { reinterpret_cast<void(*)(uintptr_t, void*)>(function)(storyBinding.manager, entry.data()); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool SetStoryRelock(uintptr_t reference, uintptr_t type, bool enabled) noexcept
{
    uint8_t value = enabled ? 1 : 0;
    NativeValue source{type, &value}; bool accepted = false;
    return CallScalarSetter(setPropertyFunction, reference, StoryRelockProperty, &source, &accepted) && accepted;
}
bool RelockStoryNotebook(uintptr_t reference, uintptr_t intel, uintptr_t type, bool original, bool& restored) noexcept
{
    // A stage can be inactive while its notebook entry remains discovered. Refresh
    // handles availability transitions; withdrawal also forgets an inactive entry.
    // Always restore the authored relock property, including a native-call failure.
    const bool prepared = original || SetStoryRelock(reference, type, true);
    const bool refreshed = prepared && RefreshStoryIntel(intel);
    const bool removed = refreshed && CallStoryNotebook(storyBinding.withdraw, reference, intel);
    restored = original || SetStoryRelock(reference, type, false);
    return removed && restored;
}
void BindStoryAvailability(Job& job, const StoryState& state, const std::string& generation)
{
    const std::array<uintptr_t, 2> binding{state.flagEntity.reference, state.condition};
    if (Read<std::array<uintptr_t, 2>>(Offset(state.intel, 0x88)) == binding) return;
    const auto properties = Properties(state.intelEntity);
    const auto property = std::find_if(properties.begin(), properties.end(), [](const auto& p) { return p.id == StoryAvailabilityProperty; });
    if (property == properties.end() || property->ambiguous || !property->unavailable.empty() || property->type.size != sizeof(binding) ||
        (!(property->type.flags & 1) && property->type.name.rfind("TEntityRef<", 0) != 0))
        Fail("This story's notebook availability input is unavailable.");
    BeforeMutation(job, state.intelEntity, generation); RequireCode(setPropertyFunction);
    NativeValue source{property->type.id, binding.data()}; bool accepted = false;
    if (!CallScalarSetter(setPropertyFunction, state.intelEntity.reference, StoryAvailabilityProperty, &source, &accepted) || !accepted ||
        Read<std::array<uintptr_t, 2>>(Offset(state.intel, 0x88)) != binding)
        Fail("HITMAN did not retain this story's notebook availability condition.");
}
const MissionStoryDefinition& ListedStory(const Value& input, const std::string& generation)
{
    const int slot = PageNumber(input, "slot", 0, static_cast<int>(std::size(MissionStoryCatalog)));
    if (generation != listedStoryGeneration || slot < 1 || static_cast<size_t>(slot) > listedStories.size())
        Fail("List this run's mission stories again, then choose a name.");
    return *listedStories[slot - 1];
}
StoryState ResolveListedStory(const MissionStoryDefinition& selected, const std::string& generation)
{
    auto owners = CurrentStoryOwners();
    if (sceneGeneration != generation || !owners.roots.count(selected.factory)) Fail("The selected story is no longer loaded. List this run again.");
    if (!owners.complete) Fail("The mission's story bricks are still loading. Refresh the list before applying a change.");
    return ReadStory(owners, selected);
}

// Completion uses the story's own stage selection (0xE122B0). The engine tests failed,
// disabled, finished and then ordinary stages, each array from its end, and treats a stage
// without an availability condition as available. Committing a stage whose
// m_bFinishedStage is set raises the story's Finished output. Both story template
// generations route Finished to their completion latch, sound, music and Metrics, whose
// "Completed event" sends OpportunityEvents {Event: "Completed"} with the story's ID.
struct FinishedStagePattern { uint64_t stage, latch; };
// The qualified completion stages bind m_rAvailableCondition to a private ValueBool_Basic
// that the stage's own unlock logic sets: TBLU 0x00B23001DCA82833 "OpportunityCompletion"
// (IntelEntity / ValueBool_Basic) and 0x0081FD290603749E "OpportunityFinished"
// (OpportunityStage / IsUnlocked). 133 of the 142 catalogued stories use one of them.
constexpr FinishedStagePattern FinishedStagePatterns[] =
{
    {0x126065020AA4D8A3ULL, 0x81620233EDD03C25ULL},
    {0x9F95843A0DB78A48ULL, 0x059F49314C0FD97CULL},
};
constexpr int64_t StoryStagesOffset = 0xB8, StoryFinishedStagesOffset = 0xD0, StoryDisabledStagesOffset = 0xE8, StoryFailedStagesOffset = 0x100;
constexpr int64_t StoryCurrentStageOffset = 0x2B0;
bool storyCompletionQualified = false;
void RequireStoryStageProperty(uint32_t rva, const char* name, uint32_t id, uint32_t typeRva, uint64_t offset)
{
    RequireIntelProperty(rva, name, id, typeRva, offset);
}
void QualifyStoryCompletion()
{
    if (storyCompletionQualified) return;
    QualifyStoryBinding();
    Anchor(0xE123CC, "4C8DA700010000"); // failed stages are selected first
    Anchor(0xE12465, "488D9FE8000000"); // then disabled stages
    Anchor(0xE124E0, "488D9FD0000000"); // then finished stages
    Anchor(0xE12570, "488D9FB8000000"); // then ordinary stages
    Anchor(0xE1242D, "498B8E90000000"); // each stage's availability interface
    Anchor(0xE12CC4, "4C8BB7B8020000488B442468488987B00200004C89AFB8020000"); // commit the selected stage pair
    Anchor(0xE12CDE, "488B97A8020000"); // optional delegated results, unsupported here
    Anchor(0xE12CF4, "488B8FD8020000");
    Anchor(0xE12D93, "0FB680A0000000"); // committed stage's m_bFinishedStage
    Anchor(0xE12DCB, "8B150304F300");   // raises the story's Finished output
    if (Read<uint32_t>(imageBase + 0x1D431D4) != 0x5F39C96A) // CRC32("Finished")
        Fail("The mission story completion signal differs from the supported game build.");
    RequireStoryStageProperty(0x1EFB560, "m_bFinishedStage", 0xA98543AB, 0x2379AA0, 0xA0);
    RequireStoryStageProperty(0x1EFB598, "m_bDisabledStage", 0x809D6710, 0x2379AA0, 0xA1);
    RequireStoryStageProperty(0x1EFB5D0, "m_bFailedStage", 0xF827CDF1, 0x2379AA0, 0xA2);
    RequireStoryStageProperty(0x1EFB640, "m_aStages", 0x732E1A97, 0x464CAE8, StoryStagesOffset);
    RequireStoryStageProperty(0x1EFB678, "m_aFinishedStages", 0x4BDE5A51, 0x464CAE8, StoryFinishedStagesOffset);
    RequireStoryStageProperty(0x1EFB6B0, "m_aDisabledStages", 0x17442871, 0x464CAE8, StoryDisabledStagesOffset);
    RequireStoryStageProperty(0x1EFB6E8, "m_aFailedStages", 0x6C864682, 0x464CAE8, StoryFailedStagesOffset);
    storyCompletionQualified = true;
}

Value StoryOutcome(uintptr_t intel)
{
    try
    {
        QualifyStoryCompletion();
        const auto current = Read<uintptr_t>(Offset(intel, StoryCurrentStageOffset + 8));
        if (!current || Read<uintptr_t>(current) != storyBinding.intelTable) return {};
        const auto flags = Read<std::array<uint8_t, 3>>(Offset(current, 0xA0));
        if (flags[0] > 1 || flags[1] > 1 || flags[2] > 1) return {};
        if (flags[2]) return String("failed");
        if (flags[1]) return String("closed");
        if (flags[0]) return String("completed");
        return {};
    }
    catch (const std::exception&) { return {}; } // Listing never depends on the optional result.
}
struct StoryStage { uintptr_t reference{}, intel{}; };
static_assert(sizeof(StoryStage) == 16);
std::vector<StoryStage> StoryStages(uintptr_t intel, int64_t offset)
{
    const auto rows = ArrayView(Offset(intel, offset), sizeof(StoryStage), 64);
    std::vector<StoryStage> stages(rows.count);
    if (!stages.empty()) ReadMemory(rows.data, stages.data(), stages.size() * sizeof(StoryStage));
    for (const auto& stage : stages)
        if (!stage.reference || !stage.intel || Read<uintptr_t>(stage.intel) != storyBinding.intelTable)
            Fail("A mission story stage differs from the supported game layout.");
    return stages;
}
struct StoryStageFlags { bool finished{}, disabled{}, failed{}; };
StoryStageFlags ReadStoryStageFlags(uintptr_t stage)
{
    const auto flags = Read<std::array<uint8_t, 3>>(Offset(stage, 0xA0));
    if (flags[0] > 1 || flags[1] > 1 || flags[2] > 1) Fail("A mission story stage has an unsupported result flag.");
    return {flags[0] != 0, flags[1] != 0, flags[2] != 0};
}
bool CallStoryCondition(uintptr_t function, uintptr_t condition, bool* value) noexcept
{
    __try { *value = reinterpret_cast<bool(*)(uintptr_t)>(function)(condition); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
// Mirrors the engine's own availability test, including its interface getter.
bool StoryStageAvailable(uintptr_t stage)
{
    const auto condition = Read<uintptr_t>(Offset(stage, 0x90));
    if (!condition) return true;
    const auto getter = Read<uintptr_t>(Offset(Read<uintptr_t>(condition), 5 * 8));
    RequireCode(getter);
    bool value = false;
    if (!CallStoryCondition(getter, condition, &value)) Fail("HITMAN interrupted a mission story stage check. No change was made.");
    return value;
}
struct StoryCompletionStage { Entity latch{}; uintptr_t condition{}, stage{}; };
std::optional<StoryCompletionStage> QualifiedCompletionStage(const StoryStage& row)
{
    const auto flags = ReadStoryStageFlags(row.intel);
    if (!flags.finished || flags.disabled || flags.failed) return std::nullopt;
    // The array reference names the stage template's root entity, as authored in the mission
    // brick. Its interface pointer is the template's own intel child, whose canonical
    // reference is at primary + 8 and carries the template-local ID.
    if (!DiscoveryInstance(row.reference).reference) return std::nullopt;
    const auto stage = DiscoveryInstance(Offset(row.intel, 8));
    if (!stage.reference || StoryObject(stage, storyBinding.intelTable) != row.intel) return std::nullopt;
    const auto pattern = std::find_if(std::begin(FinishedStagePatterns), std::end(FinishedStagePatterns),
        [&](const auto& candidate) { return candidate.stage == stage.id; });
    if (pattern == std::end(FinishedStagePatterns)) return std::nullopt;
    const auto latch = DiscoveryInstance(Read<uintptr_t>(Offset(row.intel, 0x88)));
    if (!latch.reference || latch.id != pattern->latch) return std::nullopt;
    const auto condition = StoryBoolCondition(latch);
    if (Read<uintptr_t>(Offset(row.intel, 0x90)) != condition) return std::nullopt;
    return StoryCompletionStage{latch, condition, row.intel};
}
[[noreturn]] void FailEndedStory()
{
    Fail("HITMAN has already ended this mission story in this run, for example because it failed or its target is gone. Restart the mission to complete it.");
}
Value StoryCompletionResult(const MissionStoryDefinition& story, const StoryState& state, bool already)
{
    const auto completed = state.completed();
    return Object({{"name", String(story.name)}, {"unlocked", Boolean(state.unlocked)}, {"completed", Boolean(true)},
        {"alreadyCompleted", Boolean(already)}, {"signalObserved", completed ? Boolean(*completed) : Value{}}});
}
Value CompleteStory(Job& job, const MissionStoryDefinition& selected, const std::string& generation)
{
    QualifyStoryCompletion();
    const auto initial = ResolveListedStory(selected, generation);
    const auto intel = initial.intel;
    if (Read<uintptr_t>(Offset(intel, 0x2A8)) || Read<uintptr_t>(Offset(intel, 0x2D8)))
        Fail("This mission story takes its result from another notebook entry. No change was made.");
    if (const auto current = Read<uintptr_t>(Offset(intel, StoryCurrentStageOffset + 8)))
    {
        const auto flags = ReadStoryStageFlags(current);
        if (flags.finished && !flags.disabled && !flags.failed) return StoryCompletionResult(selected, initial, true);
        if (flags.finished || flags.disabled || flags.failed) FailEndedStory();
    }
    // A failed or disabled stage that is already available would win over completion.
    for (const auto offset : {StoryFailedStagesOffset, StoryDisabledStagesOffset})
        for (const auto& row : StoryStages(intel, offset))
            if (StoryStageAvailable(row.intel)) FailEndedStory();
    std::optional<StoryCompletionStage> chosen;
    bool pending = false;
    for (const auto& row : StoryStages(intel, StoryFinishedStagesOffset))
    {
        const auto flags = ReadStoryStageFlags(row.intel);
        if (StoryStageAvailable(row.intel))
        {
            if (!flags.finished || flags.disabled || flags.failed) FailEndedStory();
            pending = true; // The engine has not selected this completion yet.
        }
        if (!chosen) chosen = QualifiedCompletionStage(row);
    }
    if (!pending)
    {
        if (!chosen) Fail("This mission story has no completion stage that the trainer supports. No change was made.");
        // Equivalent to the stage's own unlock logic signalling SetTrue on its private latch.
        BeforeMutation(job, chosen->latch, generation);
        if (!CallStoryBool(chosen->condition, true)) Fail("HITMAN interrupted the story's completion stage. Check the notebook before trying again.");
    }
    BeforeMutation(job, initial.intelEntity, generation);
    if (!RefreshStoryIntel(intel)) Fail("HITMAN interrupted the mission story update. Check the notebook before trying again.");
    CheckJob(job);
    const auto final = ResolveListedStory(selected, generation);
    if (final.intel != intel) Fail("The selected story changed while completing it. Check the notebook before trying again.");
    const auto current = Read<uintptr_t>(Offset(intel, StoryCurrentStageOffset + 8));
    if (!current || Read<uintptr_t>(Offset(intel, StoryCurrentStageOffset)) == 0) Fail("HITMAN did not move this story to a completion stage. Check the notebook before trying again.");
    const auto flags = ReadStoryStageFlags(current);
    if (!flags.finished || flags.disabled || flags.failed) Fail("HITMAN chose a different result for this story. Check the notebook before trying again.");
    if (const auto observed = final.completed(); observed && !*observed)
        Fail("HITMAN entered this story's completion stage, but its completion signal was not observed. Check the notebook before trying again.");
    return StoryCompletionResult(selected, final, false);
}
Value CompleteMissionStory(Job& job, const Value& input, const std::string& generation)
{
    return CompleteStory(job, ListedStory(input, generation), generation);
}
// A loaded story by the repository ID in its intel entity's m_sId (+0x78), the ID that its
// Completed opportunity event reports.
constexpr int64_t StoryRepositoryIdOffset = 0x78;
const MissionStoryDefinition* LoadedStoryByRepositoryId(const InventoryGuid& id)
{
    const auto owners = CurrentStoryOwners();
    const MissionStoryDefinition* found = nullptr;
    for (const auto& story : MissionStoryCatalog)
    {
        if (!owners.roots.count(story.factory)) continue;
        InventoryGuid actual{};
        try { actual = Read<InventoryGuid>(Offset(ReadStory(owners, story).intel, StoryRepositoryIdOffset)); }
        catch (const std::exception&) { continue; } // an unavailable entry cannot be the match
        if (std::memcmp(&actual, &id, sizeof(id))) continue;
        if (found) Fail("More than one loaded mission story has this repository ID. No change was made.");
        found = &story;
    }
    return found;
}

Value ChangeMissionStory(Job& job, const Value& input, const std::string& generation)
{
    if (const auto* action = input.Find("action"); action && action->kind != Kind::Null)
    {
        if (action->kind != Kind::String || action->text != "complete") Fail("Choose a supported mission story action.");
        return CompleteMissionStory(job, input, generation);
    }
    const auto& value = Field(input, "unlocked");
    if (value.kind != Kind::Bool) Fail("Choose whether this run's mission story should be unlocked.");
    const auto& selected = ListedStory(input, generation);
    auto resolve = [&] { return ResolveListedStory(selected, generation); };
    auto initial = resolve();
    const auto entries = StoryNotebookEntries(initial);
    if (initial.unlocked != (entries == 1))
        Fail("The mission notebook is still updating. Refresh its story list before changing it.");
    if (initial.unlocked != value.boolean)
    {
        BeforeMutation(job, initial.intelEntity, generation);
        if (value.boolean)
        {
            // A previous explicit relock may have replaced the availability input.
            // Re-enable only that owned input; retain all authored stage conditions.
            const std::array<uintptr_t, 2> binding{initial.flagEntity.reference, initial.condition};
            if (Read<std::array<uintptr_t, 2>>(Offset(initial.intel, 0x88)) == binding)
            {
                BeforeMutation(job, initial.flagEntity, generation);
                if (!CallStoryBool(initial.condition, true) || !RefreshStoryIntel(initial.intel))
                    Fail("HITMAN interrupted the story availability update.");
            }
            // The native discover operation owns the notebook list and its notifications.
            // Availability (+2FC bit0) is deliberately not used as the unlocked state.
            auto actual = resolve();
            if (actual.intel != initial.intel) Fail("The selected story changed while applying its state.");
            const auto present = StoryNotebookEntries(actual);
            if (!present && !CallStoryNotebook(storyBinding.reveal, actual.intelEntity.reference, actual.intel))
                Fail("HITMAN interrupted the mission notebook unlock.");
        }
        else
        {
            const auto properties = Properties(initial.intelEntity);
            const auto property = std::find_if(properties.begin(), properties.end(), [](const auto& p) { return p.id == StoryRelockProperty; });
            if (property == properties.end() || property->ambiguous || !property->unavailable.empty() ||
                property->type.size != 1 || property->type.name != "bool")
                Fail("This story's notebook relock input is unavailable.");
            const auto original = Read<uint8_t>(Offset(initial.intel, 0x298));
            if (original > 1) Fail("The mission notebook relock state is unavailable.");
            BeforeMutation(job, initial.flagEntity, generation);
            if (!CallStoryBool(initial.condition, false)) Fail("HITMAN interrupted the story condition update.");
            BindStoryAvailability(job, initial, generation);
            BeforeMutation(job, initial.intelEntity, generation); RequireCode(setPropertyFunction);
            bool restored = false;
            const bool changed = RelockStoryNotebook(initial.intelEntity.reference, initial.intel, property->type.id, original != 0, restored);
            if (!restored || Read<uint8_t>(Offset(initial.intel, 0x298)) != original)
                Fail("HITMAN did not restore this story's authored relock setting. Reload the mission.");
            if (!changed) Fail("HITMAN interrupted the mission notebook relock.");
        }
        CheckJob(job);
        auto final = resolve();
        if (final.intel != initial.intel || final.unlocked != value.boolean || StoryNotebookEntries(final) != (value.boolean ? 1 : 0))
            Fail("The notebook did not confirm the requested story state. Refresh the list.");
    }
    return Object({{"name", String(selected.name)}, {"unlocked", Boolean(value.boolean)}});
}
