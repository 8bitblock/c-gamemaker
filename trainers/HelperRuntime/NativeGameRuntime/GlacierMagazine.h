// Included after the qualified Glacier item/scene helpers. The installed
// IFirearm firing paths read slot 21, subtract one, then call slot 20.
constexpr char NoReloadProperty[] = "trainer.NoReload";
constexpr char MagazineCountProperty[] = "trainer.MagazineSaves";
constexpr char LoadedRoundsProperty[] = "trainer.LoadedRounds";
constexpr char MagazineCapacityProperty[] = "trainer.MagazineCapacity";
constexpr size_t FirearmOffset = 0x508;
constexpr size_t MagazineSetSlot = 20;
using MagazineSetter = void(__fastcall*)(uintptr_t, int32_t);
uintptr_t firearmVtable = 0;
uintptr_t magazineGetter = 0;
uintptr_t capacityGetter = 0;
MagazineSetter originalMagazineSetter = nullptr;

struct MagazineScope
{
    Entity player;
    uintptr_t context;
    uintptr_t scene;
    uint64_t resource;
    uint64_t serial;
    std::atomic<uint32_t> prevented{0};
};
// Shot dispatch can run on engine threads. Publish an immutable target identity;
// in-flight calls retain their scope while a later frame turns the option off.
std::shared_ptr<MagazineScope> magazineScope;

struct MagazineData
{
    uint32_t index;
    int32_t rounds;
    int32_t capacity;
};
MagazineData MagazineValues(uintptr_t firearm)
{
    if (!firearmVtable || Read<uintptr_t>(firearm) != firearmVtable ||
        Read<uintptr_t>(Offset(firearm, -static_cast<int64_t>(FirearmOffset))) != itemWeaponVtable ||
        Read<uintptr_t>(Offset(firearmVtable, 21 * 8)) != magazineGetter ||
        Read<uintptr_t>(Offset(firearmVtable, 29 * 8)) != capacityGetter)
        Fail("This firearm does not expose the qualified magazine accessors.");
    // These are the layouts used by the installed getters and setter. Bound
    // both arrays before permitting a game call with the active configuration.
    uint32_t index = Read<uint32_t>(Offset(firearm, 0x398));
    NativeArray magazines = ArrayView(Offset(firearm, 0x3A0), 4, 64);
    NativeArray configurations = ArrayView(Offset(firearm, 0x2D0), 0x90, 64);
    if (index >= magazines.count || index >= configurations.count)
        Fail("The active firearm magazine is unavailable.");
    int32_t capacity = Read<int32_t>(Offset(configurations.data, static_cast<int64_t>(index) * 0x90 + 0x70));
    int32_t rounds = Read<int32_t>(Offset(magazines.data, static_cast<int64_t>(index) * 4));
    if (capacity <= 0 || capacity > 8192 || rounds < 0 || rounds > capacity)
        Fail("The firearm returned an unsupported magazine size or load.");
    return {index, rounds, capacity};
}
bool MagazineOwner(uintptr_t firearm, uintptr_t player)
{
    uintptr_t weapon = Offset(firearm, -static_cast<int64_t>(FirearmOffset));
    if (!itemWeaponVtable || Read<uintptr_t>(weapon) != itemWeaponVtable) return false;
    uintptr_t owner = Read<uintptr_t>(Offset(weapon, 0x358));
    return owner && NormalizeReference(owner) == player;
}
bool MagazineScopeLive(const MagazineScope& scope)
{
    uintptr_t context = Read<uintptr_t>(Offset(entityManager, 8));
    if (!context || context != scope.context || Read<int>(Offset(context, 0x178)) != 8 ||
        Read<uintptr_t>(Offset(context, 0xD8)) != scope.scene || Read<uint64_t>(Offset(context, 0x60)) != scope.resource)
        return false;
    uintptr_t local = CurrentPlayerReference();
    if (!local || NormalizeReference(local) != scope.player.reference) return false;
    Entity current = ResolveReference(local);
    return current.type == scope.player.type && current.id == scope.player.id;
}
void __fastcall MagazineHook(uintptr_t firearm, int32_t requested)
{
    auto scope = std::atomic_load(&magazineScope);
    int32_t chosen = requested;
    if (scope && requested >= 0) try
    {
        if (MagazineOwner(firearm, scope->player.reference) && MagazineScopeLive(*scope))
        {
            MagazineData magazine = MagazineValues(firearm);
            if (requested < magazine.rounds && std::atomic_load(&magazineScope) == scope)
                chosen = magazine.capacity;
        }
    }
    catch (...) { chosen = requested; } // A changing firearm receives the game's original request.
    originalMagazineSetter(firearm, chosen);
    if (chosen != requested) scope->prevented.fetch_add(1, std::memory_order_relaxed);
}
void SetMagazineSlot(uintptr_t expected, uintptr_t replacement)
{
    ExchangeHookSlot(Offset(firearmVtable, MagazineSetSlot * 8), expected, replacement);
}
void MagazineFrame(bool sceneFailed)
{
    auto scope = std::atomic_load(&magazineScope);
    if (scope && (sceneFailed || scope->serial != sceneSerial))
    {
        std::atomic_store(&magazineScope, std::shared_ptr<MagazineScope>{});
        // A changed scene has no active owner. A third-party replacement or a
        // failure to restore the slot leaves our callback in pass-through mode.
        try { SetMagazineSlot(reinterpret_cast<uintptr_t>(&MagazineHook), reinterpret_cast<uintptr_t>(originalMagazineSetter)); }
        catch (const std::exception&) { }
    }
}
void SetNoReload(Job& job, const Entity& entity, const std::string& generation, const Value& value)
{
    if (!originalMagazineSetter || value.kind != Kind::Bool) Fail("No reload needs a qualified firearm setter and a bool value.");
    if (!QualifiedCurrentHitman(entity, Interfaces(entity))) Fail("No reload applies only to the current local player.");
    auto old = std::atomic_load(&magazineScope);
    auto next = std::make_shared<MagazineScope>();
    next->player = entity; next->context = sceneContext; next->scene = sceneReference;
    next->resource = sceneResource; next->serial = sceneSerial;
    BeforeMutation(job, entity, generation);
    if (!MagazineScopeLive(*next)) Fail("The local player or mission changed before setting no reload.");
    uintptr_t gameSetter = reinterpret_cast<uintptr_t>(originalMagazineSetter);
    uintptr_t hook = reinterpret_cast<uintptr_t>(&MagazineHook);
    if (value.boolean)
    {
        SetMagazineSlot(gameSetter, hook);
        if (!old || old->serial != next->serial || old->player.reference != entity.reference ||
            old->player.type != entity.type || old->player.id != entity.id)
            std::atomic_store(&magazineScope, next);
    }
    else
    {
        std::atomic_store(&magazineScope, std::shared_ptr<MagazineScope>{});
        SetMagazineSlot(hook, gameSetter);
    }
    CheckJob(job);
}
uintptr_t OwnedMagazine(const std::vector<Interface>& interfaces)
{
    uintptr_t firearm = ItemInterface(interfaces, "IFirearm");
    if (!firearm || !firearmVtable || Read<uintptr_t>(firearm) != firearmVtable) return 0;
    uintptr_t weapon = ItemInterface(interfaces, "ZHM5ItemWeapon");
    if (!weapon || Offset(weapon, FirearmOffset) != firearm || Read<uintptr_t>(weapon) != itemWeaponVtable) return 0;
    uintptr_t local = CurrentPlayerReference();
    return local && MagazineOwner(firearm, ResolveReference(local).reference) ? firearm : 0;
}
void AddMagazineProperties(Value& properties, const Entity& entity, const std::vector<Interface>& interfaces)
{
    if (!originalMagazineSetter) return;
    auto append = [&](const char* name, const char* type, Value data)
    {
        if (properties.Find(name)) Fail("An engine property conflicts with a reserved magazine property.");
        properties.members.emplace_back(name, Object({{"type", String(type)}, {"data", std::move(data)}}));
    };
    if (QualifiedCurrentHitman(entity, interfaces))
    {
        auto scope = std::atomic_load(&magazineScope);
        bool active = scope && scope->serial == sceneSerial && scope->player.reference == entity.reference &&
            scope->player.type == entity.type && scope->player.id == entity.id &&
            Read<uintptr_t>(Offset(firearmVtable, MagazineSetSlot * 8)) == reinterpret_cast<uintptr_t>(&MagazineHook);
        append(NoReloadProperty, "bool", Boolean(active));
        append(MagazineCountProperty, "uint32", Numeric(active ? scope->prevented.load(std::memory_order_relaxed) : 0u));
    }
    uintptr_t firearm = OwnedMagazine(interfaces);
    if (firearm)
    {
        MagazineData magazine{};
        try { magazine = MagazineValues(firearm); }
        catch (const std::exception&) { return; } // Other item inspection remains available.
        append(LoadedRoundsProperty, "int32", Numeric(magazine.rounds));
        append(MagazineCapacityProperty, "int32", Numeric(magazine.capacity));
    }
}
bool CallRefill(MagazineSetter function, uintptr_t firearm, int32_t capacity)
{
    __try { function(firearm, capacity); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
void RefillMagazine(Job& job, const Entity& entity, const std::string& generation, const Value& value)
{
    uintptr_t firearm = OwnedMagazine(Interfaces(entity));
    if (!firearm) Fail("Choose a firearm carried by the current local player.");
    MagazineData before = MagazineValues(firearm);
    if (Real(value) != before.capacity) Fail("A refill accepts the weapon's current full magazine capacity.");
    if (before.rounds == before.capacity) return;
    BeforeMutation(job, entity, generation);
    if (OwnedMagazine(Interfaces(entity)) != firearm) Fail("The firearm changed ownership before refill.");
    auto fresh = MagazineValues(firearm);
    if (fresh.index != before.index || fresh.capacity != before.capacity || fresh.rounds != before.rounds)
        Fail("The firearm changed before refill.");
    uintptr_t setter = Read<uintptr_t>(Offset(firearmVtable, MagazineSetSlot * 8));
    if (setter != reinterpret_cast<uintptr_t>(originalMagazineSetter) && setter != reinterpret_cast<uintptr_t>(&MagazineHook))
        Fail("The qualified firearm setter changed before refill.");
    CheckJob(job);
    // Submit the same engine setter as firing and reloading. No repeat on error.
    if (!CallRefill(originalMagazineSetter, firearm, before.capacity)) Fail("The firearm refill faulted.");
    CheckJob(job); RequireScene();
    if (sceneGeneration != generation || OwnedMagazine(Interfaces(entity)) != firearm)
        Fail("The mission or firearm changed after refill.");
    auto after = MagazineValues(firearm);
    if (after.index != before.index || after.capacity != before.capacity || after.rounds != before.capacity)
        Fail("The loaded magazine did not read back as full.");
}
void InitializeMagazines()
{
    Anchor(0x70EFD0, "488BC1448BC24881C1F8FAFFFF8B9098030000E908000000");
    Anchor(0x70F106, "488D8DA8080000488B411048C1E83EA8017503488B0946893CA1");
    Anchor(0x70F1C0, "488D81A00300008B8998030000488B501048C1EA3EF6C2017503488B008B0488C3");
    Anchor(0x70F1F0, "488D91D0020000488B421048C1E83EA8017503488B128B8998030000488D04C94803C08B44C270C3");
    Anchor(0x3F01F2, "488BCEFF90A8000000488BCE8D50FF488B06FF90A0000000");
    Anchor(0x70E5D6, "488BCF488B1FFF93A8000000488BCF8D50FFFF93A0000000");
    Anchor(0x71237B, "4D8B45008D50FF498BCD41FF90A0000000");
    firearmVtable = imageBase + 0x1E3E3D8;
    originalMagazineSetter = reinterpret_cast<MagazineSetter>(imageBase + 0x70EFD0);
    magazineGetter = imageBase + 0x70F1C0;
    capacityGetter = imageBase + 0x70F1F0;
    if (Read<uintptr_t>(Offset(firearmVtable, MagazineSetSlot * 8)) != reinterpret_cast<uintptr_t>(originalMagazineSetter) ||
        Read<uintptr_t>(Offset(firearmVtable, 21 * 8)) != magazineGetter ||
        Read<uintptr_t>(Offset(firearmVtable, 29 * 8)) != capacityGetter)
        Fail("The qualified HITMAN firearm vtable differs from the installed build.");
}
