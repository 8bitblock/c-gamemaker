// Included inside Glacier.cpp's private namespace after the spatial/property helpers.
// Exact-image observations: artifacts/hitman-cheats-20261105/item-probe.json,
// item-live-state.json and item-live-setter.json. This is first-party code;
// no SDK implementation or item factory is linked.
constexpr char ItemNameProperty[] = "trainer.ItemName";
constexpr char ItemAvailableProperty[] = "trainer.ItemAvailable";
constexpr char ItemPositionProperty[] = "trainer.ItemPosition";
constexpr char ItemStatusProperty[] = "trainer.ItemStatus";
uintptr_t itemBaseVtable = 0;
uintptr_t itemWeaponVtable = 0;
uintptr_t itemDescriptorVtable = 0;

uintptr_t ItemInterface(const std::vector<Interface>& interfaces, const char* name)
{
    uintptr_t found = 0;
    for (const auto& value : interfaces) if (value.name == name)
    {
        if (found && found != value.address) Fail(std::string("The item has ambiguous ") + name + " interfaces.");
        found = value.address;
    }
    return found;
}

Entity ItemLinkedEntity(uintptr_t pair, const char* expected)
{
    const auto value = Read<std::array<uintptr_t, 2>>(pair);
    if (!value[0] || !value[1]) Fail("The item's linked state or geometry is unavailable.");
    Entity linked = ResolveReference(value[0]);
    if (ItemInterface(Interfaces(linked), expected) != value[1])
        Fail("The item's linked entity interface does not match its reference.");
    return linked;
}

bool ItemCondition(uintptr_t pair)
{
    Entity condition = ItemLinkedEntity(pair, "ZValueBool");
    const auto properties = Properties(condition);
    const auto property = std::find_if(properties.begin(), properties.end(), [](const Property& value) { return value.name == "m_bValue"; });
    if (property == properties.end() || property->ambiguous || !property->unavailable.empty() ||
        property->type.name != "bool" || property->type.size != 1 || (property->flags & 16u))
        Fail("The item's availability condition is not a qualified direct bool.");
    uint8_t value = Read<uint8_t>(property->address);
    if (value > 1) Fail("The item's availability condition contains an invalid bool.");
    return value != 0;
}

struct ItemState
{
    Matrix matrix{};
    uintptr_t instance = 0;
    Entity geometry;
    uintptr_t spatial = 0;
    bool available = false;
    bool hasPosition = false;
    std::string name;
    std::string status;
};

ItemState ReadItemState(const Entity& entity)
{
    ItemState state;
    state.instance = ItemInterface(Interfaces(entity), "ZHM5Item");
    if (!state.instance) Fail("Select a current HITMAN pickup item.");
    uintptr_t vtable = Read<uintptr_t>(state.instance);
    if (!itemBaseVtable || !itemWeaponVtable || (vtable != itemBaseVtable && vtable != itemWeaponVtable))
        Fail("This item class is outside the qualified pickup layouts.");
    uintptr_t descriptor = Read<uintptr_t>(Offset(state.instance, 0x98));
    if (!descriptor || !itemDescriptorVtable || Read<uintptr_t>(descriptor) != itemDescriptorVtable)
        Fail("The item description has an unqualified layout.");
    NativeString title = Read<NativeString>(Offset(descriptor, 0x40));
    if ((title.length & 0x3FFFFFFFu) > 512) Fail("The item name exceeds the supported bound.");
    state.name = StringData(title);
    if (state.name.empty()) state.name = "Item [" + Hex(entity.id) + "]";

    // An item can be part of a compound entity whose root transform is unrelated
    // to the pickup geometry. Follow only the exact item's named geometry field.
    state.geometry = ItemLinkedEntity(Offset(state.instance, 0x118), "ZGeomEntity");
    state.spatial = Spatial(Interfaces(state.geometry));
    if (!state.spatial) Fail("This item has no qualified spatial geometry.");
    state.matrix = WorldMatrix(state.spatial);
    state.hasPosition = true;
    if (Read<uintptr_t>(Offset(state.instance, 0x358)))
    {
        state.status = "Carried or owned by a character";
        return state;
    }
    if (!ItemCondition(Offset(state.instance, 0x288))) { state.status = "Pickup is disabled"; return state; }
    if (!ItemCondition(Offset(state.instance, 0x2A8))) { state.status = "Item is outside the physics world"; return state; }
    if (ItemCondition(Offset(state.instance, 0x2B8))) { state.status = "Item is destroyed"; return state; }
    // Some weapons have no redundant owned condition; the direct owner above is
    // mandatory for every item. If the optional condition exists it must agree.
    auto owned = Read<std::array<uintptr_t, 2>>(Offset(state.instance, 0x2D8));
    if ((owned[0] || owned[1]) && ItemCondition(Offset(state.instance, 0x2D8)))
    {
        state.status = "Item is marked as owned";
        return state;
    }
    if (!RigidMatrix(state.matrix)) { state.status = "Item geometry has an unsupported transform"; return state; }
    uintptr_t setter = Read<uintptr_t>(Offset(Read<uintptr_t>(state.spatial), 31 * 8));
    if (setter != spatialSetterThunk && setter != spatialSetterImplementation)
    {
        state.status = "Item geometry overrides the supported movement function";
        return state;
    }
    state.available = true;
    state.status = "Loose pickup item";
    return state;
}

void AddItemProperties(Value& properties, const Entity& entity)
{
    if (!ItemInterface(Interfaces(entity), "ZHM5Item")) return;
    // Optional gameplay metadata must not break general reflection of unusual
    // mission items. Every unavailable layout remains unavailable for movement.
    ItemState state;
    try { state = ReadItemState(entity); }
    catch (const std::exception& error) { state.name = "Item [" + Hex(entity.id) + "]"; state.status = error.what(); }
    auto append = [&](const char* name, const char* type, Value value)
    {
        if (properties.Find(name)) Fail("An engine property conflicts with a reserved trainer item property.");
        properties.members.emplace_back(name, Object({{"type", String(type)}, {"data", std::move(value)}}));
    };
    append(ItemNameProperty, "ZString", String(state.name));
    append(ItemAvailableProperty, "bool", Boolean(state.available));
    append(ItemStatusProperty, "ZString", String(state.status));
    if (state.hasPosition) append(ItemPositionProperty, "SVector3", VectorJson(state.matrix.values[12], state.matrix.values[13], state.matrix.values[14]));
}

bool SameItemGeometry(const ItemState& a, const ItemState& b)
{
    return a.instance == b.instance && a.geometry.reference == b.geometry.reference &&
        a.geometry.type == b.geometry.type && a.geometry.id == b.geometry.id && a.spatial == b.spatial;
}

void SetItemPosition(Job& job, const Entity& entity, const std::string& generation, const Value& value)
{
    ItemState state = ReadItemState(entity);
    if (!state.available) Fail("This item cannot be brought to the player: " + state.status + ".");
    Matrix desired = state.matrix;
    desired.values[12] = Coordinate(value, "x"); desired.values[13] = Coordinate(value, "y"); desired.values[14] = Coordinate(value, "z");
    for (size_t axis = 12; axis <= 14; ++axis)
        if (std::abs(desired.values[axis]) > 1000000.0f) Fail("Item coordinates must be within +/-1,000,000 game units.");
    if (ExactMatrix(state.matrix, desired)) return;
    uintptr_t function = Read<uintptr_t>(Offset(Read<uintptr_t>(state.spatial), 31 * 8));
    RequireCode(function);
    BeforeMutation(job, entity, generation);
    BeforeMutation(job, state.geometry, generation);
    ItemState fresh = ReadItemState(entity);
    if (!fresh.available || !SameItemGeometry(state, fresh) || !ExactMatrix(state.matrix, fresh.matrix))
        Fail("The item's ownership, geometry or position changed before movement. Select it again.");
    if (Read<uintptr_t>(Offset(Read<uintptr_t>(fresh.spatial), 31 * 8)) != function)
        Fail("The item's movement function changed before dispatch.");
    if (!CallMatrixSetter(function, state.spatial, &desired)) Fail("The item movement function faulted. No mutation was replayed.");
    CheckJob(job); RequireScene();
    if (sceneGeneration != generation || EntityType(entity.reference) != entity.type ||
        Read<uint64_t>(Offset(entity.type, 0x58)) != entity.id || (Read<uint32_t>(Offset(entity.reference, 12)) & 8u) ||
        EntityType(state.geometry.reference) != state.geometry.type ||
        Read<uint64_t>(Offset(state.geometry.type, 0x58)) != state.geometry.id || (Read<uint32_t>(Offset(state.geometry.reference, 12)) & 8u))
        Fail("The scene or item changed after movement. No mutation was replayed.");
    ItemState actual = ReadItemState(entity);
    if (!SameItemGeometry(state, actual) || !actual.available || !SameMatrix(actual.matrix, desired))
        Fail("The item movement did not read back as requested. No mutation was replayed.");
}

void InitializeItems()
{
    Anchor(0x6FE880, "488D8138030000C3"); // IItem owner-reference getter (+0x20 interface adjustment).
    itemBaseVtable = imageBase + 0x1E3FBA0;
    itemWeaponVtable = imageBase + 0x1E3E6F8;
    itemDescriptorVtable = imageBase + 0x1EEF6F0;
    if (Read<uintptr_t>(imageBase + 0x1E3FCD8 + 11 * 8) != imageBase + 0x6FE880 ||
        Read<uintptr_t>(imageBase + 0x1E3E850 + 11 * 8) != imageBase + 0x6FE880)
        Fail("The qualified item ownership interfaces changed.");
    struct Record { uint32_t rva; const char* name; uint64_t offset; };
    const Record records[]{{0x1D883F0, "m_rGeomentity", 0x118}, {0x1D888F8, "m_rItemPickupEnabled", 0x288},
        {0x1D88968, "m_rItemInPhysicsWorld", 0x2A8}, {0x1D889A0, "m_rItemDestroyed", 0x2B8}, {0x1D88A10, "m_rItemOwned", 0x2D8}};
    for (const auto& record : records)
    {
        uintptr_t address = imageBase + record.rva;
        if (CString(Read<uintptr_t>(address), 64) != record.name || Read<uint64_t>(address + 24) != record.offset || Read<uint32_t>(address + 32) != 0)
            Fail("The qualified item reference layout changed.");
    }
}
