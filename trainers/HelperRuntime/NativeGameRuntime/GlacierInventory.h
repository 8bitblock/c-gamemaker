// The game's character inventory creates the item and owns resource loading,
// its completion callback and pickup. Only logical receipt data crosses frames.
#include "GlacierInventoryCatalog.h"
constexpr char InventoryGrantProperty[] = "trainer.InventoryGrant";
constexpr char InventoryGrantStatusProperty[] = "trainer.InventoryGrantStatus";
struct InventoryGuid
{
    uint32_t first;
    uint16_t second, third;
    std::array<unsigned char, 8> tail;
};
static_assert(sizeof(InventoryGuid) == 16);
using InventoryCreate = uintptr_t(*)(uintptr_t, const InventoryGuid*, const NativeString*, const std::array<uint64_t,3>*, int);
using InventoryFindStack = uintptr_t(*)(uintptr_t, const InventoryGuid*);
InventoryCreate inventoryCreate = nullptr;
InventoryFindStack inventoryFindStack = nullptr;
uintptr_t characterTable = 0, controllerContainerTable = 0, inventoryControllerTable = 0;
uintptr_t grantWorldInventory = 0, grantWorldTable = 0, invalidGrantTicket = 0, grantEmptyString = 0;
std::string inventoryBindingError;
struct InventoryReceipt
{
    std::string generation, catalogId;
    uint64_t playerId = 0;
    InventoryGuid guid{};
    uint32_t ticket = 0;
    uint32_t sequence = 0;
    int before = -1;
    bool observed = false;
};
InventoryReceipt inventoryReceipt;
uint32_t inventorySequence = 0;

InventoryGuid ParseRepositoryGuid(const std::string& text)
{
    if (text.size() != 36 || text[8] != '-' || text[13] != '-' || text[18] != '-' || text[23] != '-')
        Fail("Invalid repository ID.");
    // Glacier's ZRepositoryID uses the Windows GUID field order.
    auto number = [&](size_t start, size_t length)
    {
        uint32_t value = 0;
        auto converted = std::from_chars(text.data() + start, text.data() + start + length, value, 16);
        if (converted.ec != std::errc{} || converted.ptr != text.data() + start + length) Fail("Invalid catalog repository ID.");
        return value;
    };
    InventoryGuid guid{number(0, 8), static_cast<uint16_t>(number(9, 4)), static_cast<uint16_t>(number(14, 4)), {}};
    const size_t positions[]{19, 21, 24, 26, 28, 30, 32, 34};
    for (size_t i = 0; i < guid.tail.size(); ++i) guid.tail[i] = static_cast<unsigned char>(number(positions[i], 2));
    return guid;
}
bool CurrentMissionItem(const std::string& id); // GlacierMissionItems.h
InventoryGuid CatalogGuid(const std::string& text)
{
    // Besides the curated catalog, a quest item, key or keycard named by this mission's own bricks.
    if (std::find(std::begin(InventoryCatalogIds), std::end(InventoryCatalogIds), text) == std::end(InventoryCatalogIds) &&
        !CurrentMissionItem(text))
        Fail("Choose an item from this build's inventory catalog or from this mission's items.");
    return ParseRepositoryGuid(text);
}

uintptr_t GrantLinkedInstance(uintptr_t field, uintptr_t expectedTable)
{
    auto pair = Read<std::array<uintptr_t,2>>(field);
    if (!pair[0] || !pair[1] || Read<uintptr_t>(pair[1]) != expectedTable)
        Fail("The player inventory controller is unavailable in this mission.");
    Entity entity = ResolveReference(pair[0]);
    if (NormalizeReference(Offset(pair[1], 8)) != entity.reference) Fail("The inventory controller reference changed.");
    return pair[1];
}
uintptr_t CurrentGrantInventory(const Entity& local)
{
    uintptr_t hero = QualifiedCurrentHitman(local, Interfaces(local));
    if (!hero) Fail("Inventory grants require the current local Agent 47.");
    uintptr_t character = GrantLinkedInstance(Offset(hero, 0xF00), characterTable);
    uintptr_t container = GrantLinkedInstance(Offset(character, 0x28), controllerContainerTable);
    NativeArray controllers = ArrayView(Offset(container, 0x1C8), 16, 128);
    if (controllers.count <= 6) Fail("The active character has no inventory controller.");
    uintptr_t inventory = GrantLinkedInstance(Offset(controllers.data, 6 * 16), inventoryControllerTable);
    uintptr_t owner = Read<uintptr_t>(Offset(inventory, 0x58));
    if (!owner || NormalizeReference(owner) != local.reference) Fail("The inventory controller belongs to another character.");
    return inventory;
}

bool SubmitInventoryCreate(InventoryCreate create, uintptr_t inventory, const InventoryGuid* guid, const NativeString* onlineId,
    const std::array<uint64_t,3>* modifiers, uintptr_t* record)
{
    __try { *record = create(inventory, guid, onlineId, modifiers, 2); return true; } // ECIT_ContractItem
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool QueryInventoryStack(uintptr_t handler, const InventoryGuid* guid, uintptr_t* group)
{
    __try { *group = inventoryFindStack(handler, guid); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool ArrayContainsRecord(const NativeArray& array, uintptr_t record, size_t stride)
{
    return record >= array.data && (record - array.data) % stride == 0 && (record - array.data) / stride < array.count;
}
int MatchingStackCount(uintptr_t inventory, const InventoryGuid& guid) noexcept
{
    // The native lookup returns a group in the hero inventory model (or null).
    // Validate the bounded model before asking it to traverse the item refs.
    try
    {
        if (!inventoryFindStack) return -1;
        uintptr_t handler = Read<uintptr_t>(Offset(inventory, 0x40));
        if (!handler || Read<uintptr_t>(handler) != inventory) return -1;
        uintptr_t model = Read<uintptr_t>(Offset(handler, 8));
        if (!model) return -1;
        NativeArray slots = ArrayView(model, 40, 128);
        std::vector<std::pair<uintptr_t,int>> groups;
        size_t itemCount = 0;
        for (size_t i = 0; i < slots.count; ++i)
        {
            NativeArray stacks = ArrayView(Offset(slots.data, static_cast<int64_t>(i * 40 + 8)), 32, 512);
            if (groups.size() + stacks.count > 512) return -1;
            for (size_t j = 0; j < stacks.count; ++j)
            {
                uintptr_t address = Offset(stacks.data, static_cast<int64_t>(j * 32));
                auto items = ArrayView(Offset(address, 8), 16, 1024);
                itemCount += items.count;
                if (itemCount > 1024) return -1;
                groups.emplace_back(address, static_cast<int>(items.count));
            }
        }
        uintptr_t group = 0;
        if (!QueryInventoryStack(handler, &guid, &group)) return -1;
        if (!group) return 0;
        for (const auto& candidate : groups) if (candidate.first == group) return candidate.second;
    }
    catch (const std::exception&) { }
    return -1;
}
bool MatchesInventoryRecord(uintptr_t record, const InventoryGuid& guid)
{
    const auto actual = Read<InventoryGuid>(Offset(record, 0x18));
    return std::memcmp(&actual, &guid, sizeof(guid)) == 0 && Read<int>(Offset(record, 0x2C)) == 2;
}
bool GrantStillQueued(uintptr_t inventory, const InventoryReceipt& receipt)
{
    auto requests = ArrayView(Offset(inventory, 0x300), 0x60, 1024);
    for (size_t i = 0; i < requests.count; ++i)
    {
        uintptr_t record = Offset(requests.data, static_cast<int64_t>(i * 0x60));
        if (Read<uint32_t>(Offset(record, 0x28)) == receipt.ticket && MatchesInventoryRecord(record, receipt.guid)) return true;
    }
    return false;
}
void AddInventoryProperties(Value& properties, const Entity& local)
{
    if ((!inventoryCreate && inventoryBindingError.empty()) || !properties.Find(InfiniteAmmoProperty)) return;
    if (properties.Find(InventoryGrantProperty) || properties.Find(InventoryGrantStatusProperty))
        Fail("An engine property conflicts with the trainer inventory command.");
    const bool current = !inventoryReceipt.catalogId.empty() && inventoryReceipt.generation == sceneGeneration && inventoryReceipt.playerId == local.id;
    std::string status = inventoryBindingError.empty() ? "Ready" : inventoryBindingError;
    if (current && inventoryReceipt.observed) status = "New carried item observed";
    else if (current)
    {
        try
        {
            uintptr_t inventory = CurrentGrantInventory(local);
            if (GrantStillQueued(inventory, inventoryReceipt)) status = "Queued";
            else if (inventoryReceipt.before >= 0 && MatchingStackCount(inventory, inventoryReceipt.guid) > inventoryReceipt.before)
            {
                inventoryReceipt.observed = true;
                status = "New carried item observed";
            }
            else status = "Processed; delivery unconfirmed";
        }
        catch (const std::exception&) { status = "Accepted; delivery unconfirmed"; }
    }
    const std::string receipt = current ? inventoryReceipt.catalogId + "|" + std::to_string(inventoryReceipt.sequence) : "";
    properties.members.emplace_back(InventoryGrantProperty, Object({{"type", String("ZString")}, {"data", String(receipt)}}));
    properties.members.emplace_back(InventoryGrantStatusProperty, Object({{"type", String("ZString")}, {"data", String(status)}}));
}
void GrantInventoryItem(Job& job, const Entity& local, const std::string& generation, const Value& value)
{
    if (!inventoryCreate) Fail(inventoryBindingError.empty() ? "The inventory factory is unavailable." : inventoryBindingError);
    const std::string selected = Text(value);
    const InventoryGuid guid = CatalogGuid(selected);
    if (inventorySequence == UINT32_MAX) Fail("This game session exhausted its inventory receipts.");
    const uintptr_t inventory = CurrentGrantInventory(local);
    if (Read<uintptr_t>(grantWorldInventory) != grantWorldTable) Fail("The game's world item factory is not ready.");
    RequireCode(reinterpret_cast<uintptr_t>(inventoryCreate));
    auto queue = ArrayView(Offset(inventory, 0x300), 0x60, 1024);
    if (queue.count >= 128) Fail("The player's inventory already has too many pending item requests.");
    int baseline = MatchingStackCount(inventory, guid);
    // A second identical click is a second request. Do not credit an earlier
    // outstanding grant as the observed delivery of this one.
    if (baseline >= 0)
        for (size_t i = 0; i < queue.count; ++i)
            if (MatchesInventoryRecord(Offset(queue.data, static_cast<int64_t>(i * 0x60)), guid)) ++baseline;
    const NativeString onlineId{0x80000000u, 0, grantEmptyString};
    const std::array<uint64_t,3> modifiers{0, 0, UINT64_C(1) << 62};
    BeforeMutation(job, local, generation);
    if (CurrentGrantInventory(local) != inventory || Read<uintptr_t>(grantWorldInventory) != grantWorldTable)
        Fail("The inventory or item factory changed before the grant.");
    CheckJob(job);
    uintptr_t record = 0;
    if (!SubmitInventoryCreate(inventoryCreate, inventory, &guid, &onlineId, &modifiers, &record))
        Fail("The inventory factory faulted. The request may have started.");
    if (!record) Fail("The game declined to create this item in the current mission.");
    CheckJob(job); RequireScene();
    if (sceneGeneration != generation || CurrentGrantInventory(local) != inventory)
        Fail("The mission or inventory changed after submission.");
    queue = ArrayView(Offset(inventory, 0x300), 0x60, 1024);
    if (!ArrayContainsRecord(queue, record, 0x60) || !MatchesInventoryRecord(record, guid))
        Fail("The game's inventory request could not be confirmed after submission.");
    uint32_t ticket = Read<uint32_t>(Offset(record, 0x28));
    if (ticket == Read<uint32_t>(invalidGrantTicket)) Fail("The game's inventory request returned an invalid ticket.");
    // The engine uses a 32-bit loading ticket. Independent user clicks need
    // an independent receipt even when the engine reuses a resource ticket.
    inventoryReceipt = {generation, selected, local.id, guid, ticket, ++inventorySequence, baseline};
}
void InitializeInventory()
{
    try
    {
        // An installed caller supplies the same empty string, empty TArray,
        // repository ID and ContractItem type as the primary SDK Assets mod.
        Anchor(0x748A6D, "488D0578B65F01C74424400000008048894424484C8D4C245048B80000000000000040C7442420020000000F57C048894424604C8D442440498BCE488D542430F30F7F442450E838500000");
        Anchor(0x74DAF0, "48895C241048897424185557415441564157488D6C24D14881ECE0000000488BF14532F6");
        Anchor(0x74DB45, "488B4E584885C97464488D159BB2ED03");
        Anchor(0x74DBE0, "488D0D5901000048894D0F4C8D4D0F488B4E584C8BC3");
        Anchor(0x74DC0C, "488D0DCD11A102488955174889551F488955A7498BD7488975274889442420E800A869003B059E089802");
        Anchor(0x74DC79, "410F1007488945B7488D8E000300008B457F488D55AF0F1145C78945DB");
        Anchor(0x74DCC5, "E8F6EB0000488BF8");
        Anchor(0x74DD90, "44395028741AFFC34883C060");
        Anchor(0x74DE1C, "48894730498B084885C9750433C0EB0C488D15B5A5ED03E8984F7C0048894738");
        Anchor(0x74E0B2, "83E901742C");
        Anchor(0x74E105, "488D55A7488945AF488BCBE8EB431700488D5507488BCBE84FC31700");
        Anchor(0x8C0A9A, "4C8B41084C8BFA498B4810");
        Anchor(0x8C0B00, "488B5618488D4E08488BC248C1E83E");
        Anchor(0x8C0B80, "488B4B08488D542440488B01FF5038488B4808488B01FF5040");
        Anchor(0x8C0BC3, "74564883C3104C896C2440483BDD75AD4883C720493BFE");
        Anchor(0x8C0C1B, "488BC7EBCF");
        struct Link { uint32_t rva; const char* name; uint64_t offset; };
        const Link links[]{{0x1D51940, "m_pCharacter", 0xF00}, {0x1E4AF38, "m_rSubcontrollerContainer", 0x28},
            {0x1D910C0, "m_aReferencedControllers", 0x1C8}};
        for (const auto& link : links)
        {
            uintptr_t entry = imageBase + link.rva;
            if (CString(Read<uintptr_t>(entry), 64) != link.name || Read<uint64_t>(entry + 24) != link.offset)
                Fail("The character inventory reference registration changed.");
        }
        characterTable = imageBase + 0x1E4AE58; controllerContainerTable = imageBase + 0x1E4B370;
        inventoryControllerTable = imageBase + 0x1E471B0; grantWorldTable = imageBase + 0x1EEF0D0;
        grantWorldInventory = imageBase + 0x315EDE0; invalidGrantTicket = imageBase + 0x30CE4D4;
        grantEmptyString = imageBase + 0x1D440EC;
        if (Read<char>(grantEmptyString) != '\0') Fail("The inventory factory's empty string differs from the qualified image.");
        inventoryFindStack = reinterpret_cast<InventoryFindStack>(imageBase + 0x8C0A90);
        inventoryCreate = reinterpret_cast<InventoryCreate>(imageBase + 0x74DAF0);
    }
    catch (const std::exception& error) { inventoryCreate = nullptr; inventoryBindingError = error.what(); }
}
