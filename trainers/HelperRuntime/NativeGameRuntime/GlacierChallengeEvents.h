// Challenge earning through the game's own events. HITMAN's service completes a challenge from
// the events the game sends during the mission. For the challenges in GlacierChallengeEventCatalog.h
// that event is one the mission raises itself: a story's Completed opportunity event (raised by
// completing the story) or a Level_Setup_Events metric from the mission's level-event helper,
// whose Send input forwards to it exactly as the story's own gameplay logic does.
#include "GlacierChallengeEventCatalog.h"
constexpr char ChallengeEarnProperty[] = "trainer.ChallengeEarn";
constexpr char LevelEventInput[] = "Send";

std::vector<LoadedMissionHelper> LoadedLevelEvents()
{
    return LoadedMissionHelpers(LevelEventHelperCatalog, LevelEventHelperBlueprint, "challenge event");
}
const ChallengeEarnDefinition* ChallengeEarnFor(const std::string& challenge)
{
    const auto end = std::end(ChallengeEarnCatalog);
    const auto row = std::lower_bound(std::begin(ChallengeEarnCatalog), end, challenge,
        [](const ChallengeEarnDefinition& item, const std::string& id) { return id.compare(item.challenge) > 0; });
    return row != end && challenge == row->challenge ? &*row : nullptr;
}

struct ChallengeEarnAvailability
{
    std::set<std::string> events;
    std::vector<InventoryGuid> stories;
};
std::shared_ptr<const ChallengeEarnAvailability> LoadChallengeEarnAvailability() noexcept
{
    try
    {
        auto result = std::make_shared<ChallengeEarnAvailability>();
        try { for (const auto& helper : LoadedLevelEvents()) result->events.insert(helper.definition->name); }
        catch (const std::exception&) { result->events.clear(); }
        const auto owners = CurrentStoryOwners();
        for (const auto& story : MissionStoryCatalog)
        {
            if (!owners.roots.count(story.factory)) continue;
            try { result->stories.push_back(Read<InventoryGuid>(Offset(ReadStory(owners, story).intel, StoryRepositoryIdOffset))); }
            catch (const std::exception&) { }
        }
        return result;
    }
    catch (const std::exception&) { return nullptr; }
}
const char* ChallengeEarnRoute(const ChallengeEarnAvailability* availability, const std::string& challenge)
{
    const auto* earn = availability ? ChallengeEarnFor(challenge) : nullptr;
    if (!earn) return nullptr;
    if (earn->kind == ChallengeEarnKind::LevelEvent) return availability->events.count(earn->value) ? "event" : nullptr;
    const auto id = ParseRepositoryGuid(earn->value);
    for (const auto& story : availability->stories) if (!std::memcmp(&story, &id, sizeof(id))) return "story";
    return nullptr;
}

Value SendLevelEvent(Job& job, const ChallengeEarnDefinition& earn, const std::string& generation,
    const std::vector<LoadedMissionHelper>& helpers)
{
    const LoadedMissionHelper* selected = nullptr;
    for (const auto& helper : helpers) if (std::strcmp(helper.definition->name, earn.value) == 0) { selected = &helper; break; }
    if (!selected) Fail("This challenge's mission event is not loaded in this mission. No event was sent.");
    const uint32_t pin = PinId(LevelEventInput);
    if (Read<uintptr_t>(selected->entity.reference) != selected->entity.type)
        Fail("The mission event helper has an unsupported shared dispatch slot. No event was sent.");
    if (!Pins(selected->entity, false).count(pin))
        Fail("The loaded mission event helper does not expose its Send input. No event was sent.");
    NativeValue empty{voidTypeId, nullptr};
    RequireCode(signalInputFunction);
    BeforeMutation(job, selected->entity, generation);
    if (!CallPin(signalInputFunction, selected->entity.reference, pin, &empty))
        Fail("HITMAN interrupted the mission event. Check the Challenges screen before trying again.");
    CheckJob(job);
    return Object({{"route", String("event")}, {"event", String(earn.value)}, {"dispatched", Boolean(true)}});
}

Value EarnChallenge(Job& job, const Value& input, const std::string& generation)
{
    const std::string challenge = Lower(Text(Field(input, "challenge")));
    if (!JournalGuid(challenge)) Fail("Choose a challenge by its ID.");
    const auto* earn = ChallengeEarnFor(challenge);
    if (!earn) Fail("HITMAN's server completes this challenge from what you do in the mission. The trainer can't raise its event.");
    Value result;
    if (earn->kind == ChallengeEarnKind::LevelEvent) result = SendLevelEvent(job, *earn, generation, LoadedLevelEvents());
    else
    {
        const auto* story = LoadedStoryByRepositoryId(ParseRepositoryGuid(earn->value));
        if (!story) Fail("This challenge's mission story is not loaded in this mission. No change was made.");
        result = CompleteStory(job, *story, generation);
        result.members.emplace_back("route", String("story"));
    }
    result.members.emplace_back("challenge", String(challenge));
    return result;
}
