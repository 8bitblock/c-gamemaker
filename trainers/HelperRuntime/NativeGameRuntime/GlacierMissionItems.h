// Mission items: the quest items, keys and keycards that the current scene and its loaded
// bricks name in their entity templates (GlacierQuestItemCatalog.h, generated from the game
// files by scripts/generate-hitman-quest-items.py). A story's own logic checks the carried
// item's repository ID, so a requested item is the same item the mission hands out.
// Delivery uses the game's inventory factory through trainer.InventoryGrant.
#include "GlacierQuestItemCatalog.h"
constexpr char MissionItemsProperty[] = "trainer.MissionItems";

std::vector<const QuestItemDefinition*> CurrentMissionItems()
{
    const auto owners = CurrentStoryOwners();
    std::set<uint16_t> found;
    for (const auto& [factory, reference] : owners.roots)
    {
        if (!reference) continue; // configured for the scene but not loaded in this run
        const auto end = std::end(QuestItemFactories);
        const auto row = std::lower_bound(std::begin(QuestItemFactories), end, factory,
            [](const QuestItemFactory& item, uint64_t id) { return item.factory < id; });
        if (row == end || row->factory != factory) continue;
        if (static_cast<size_t>(row->first) + row->count > std::size(QuestItemMembers)) Fail("The mission item catalog is malformed.");
        for (uint16_t i = 0; i < row->count; ++i)
        {
            const auto index = QuestItemMembers[row->first + i];
            if (index >= std::size(QuestItemCatalog)) Fail("The mission item catalog is malformed.");
            found.insert(index);
        }
    }
    if (found.empty() && !owners.complete) Fail("The mission's bricks are still loading. Refresh the list once 47 is playable.");
    std::vector<const QuestItemDefinition*> items;
    for (const auto index : found) items.push_back(&QuestItemCatalog[index]);
    std::stable_sort(items.begin(), items.end(), [](const QuestItemDefinition* a, const QuestItemDefinition* b) { return _stricmp(a->name, b->name) < 0; });
    return items;
}
bool CurrentMissionItem(const std::string& id)
{
    const auto items = CurrentMissionItems();
    return std::any_of(items.begin(), items.end(), [&](const QuestItemDefinition* item) { return id == item->id; });
}
Value ListMissionItems(const Entity& local)
{
    // The carried count is informational: quest storage can hold an item outside this model.
    uintptr_t inventory = 0;
    try { inventory = CurrentGrantInventory(local); }
    catch (const std::exception&) { inventory = 0; }
    Value rows = Array();
    for (const auto* item : CurrentMissionItems())
    {
        const int carried = inventory ? MatchingStackCount(inventory, ParseRepositoryGuid(item->id)) : -1;
        rows.items.push_back(Object({{"id", String(item->id)}, {"name", String(item->name)},
            {"carried", carried >= 0 ? Numeric(carried) : Value{}}}));
    }
    return rows;
}
