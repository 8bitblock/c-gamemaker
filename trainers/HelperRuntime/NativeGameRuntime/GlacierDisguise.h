// Copy the nearest compatible NPC's outfit through 47's normal SetOutfit
// operation. All entity references are resolved and consumed on one game frame.
constexpr char DisguiseProperty[] = "trainer.Disguise";
using OutfitRef = std::array<uintptr_t, 2>;
uintptr_t disguiseSetter = 0, disguiseSpatialType = 0, disguiseActorTable = 0;
std::array<uintptr_t, 4> disguiseKitTables{};

bool ValidOutfitRef(const OutfitRef& ref, uintptr_t table, Entity* resolved = nullptr)
{
    if (!ref[0] || !ref[1] || Read<uintptr_t>(ref[1]) != table) return false;
    Entity entity = ResolveReference(ref[0]);
    if (entity.reference != NormalizeReference(Offset(ref[1], 8))) return false;
    if (resolved) *resolved = entity;
    return true;
}
OutfitRef OutfitArrayEntry(uintptr_t array, int index, uintptr_t table)
{
    NativeArray view = ArrayView(array, sizeof(OutfitRef), 512);
    if (index < 0 || static_cast<size_t>(index) >= view.count) return {};
    auto entry = Read<OutfitRef>(Offset(view.data, static_cast<int64_t>(index) * sizeof(OutfitRef)));
    return ValidOutfitRef(entry, table) ? entry : OutfitRef{};
}
struct DisguiseCandidate
{
    Entity actor{};
    OutfitRef source{}, kit{};
    int charset = 0, variation = 0;
    double distanceSquared = 0;
};
bool WearableDisguise(DisguiseCandidate& candidate)
{
    const uintptr_t actor = candidate.source[1];
    if (Read<uint8_t>(Offset(actor, 0x428)) != 0) return false;
    candidate.kit = Read<OutfitRef>(Offset(actor, 0xFF8));
    if (!ValidOutfitRef(candidate.kit, disguiseKitTables[0]) || Read<uint8_t>(Offset(candidate.kit[1], 0xA9)) != 1) return false;
    candidate.charset = Read<int32_t>(Offset(actor, 0x440)); candidate.variation = Read<int32_t>(Offset(actor, 0x444));
    auto collection = OutfitArrayEntry(Offset(candidate.kit[1], 0x90), candidate.charset, disguiseKitTables[1]);
    if (!collection[1]) return false;
    auto hero = OutfitArrayEntry(Offset(collection[1], 0x18), 2, disguiseKitTables[2]); // SetOutfit requests HeroA.
    if (!hero[1]) return false;
    auto variation = OutfitArrayEntry(Offset(hero[1], 0x18), candidate.variation, disguiseKitTables[3]);
    if (!variation[1]) return false;
    uint64_t resource = Read<uint64_t>(Offset(variation[1], 0x18));
    return resource != 0 && resource != UINT64_MAX;
}
uintptr_t QualifiedSpatialAddress(const Entity& entity)
{
    auto entries = ArrayView(Read<uintptr_t>(Offset(entity.type, 0x20)), 16, 256);
    if (!entries.count) return 0;
    std::array<OutfitRef, 256> interfaces;
    ReadMemory(entries.data, interfaces.data(), entries.count * sizeof(OutfitRef));
    uintptr_t spatial = 0;
    for (size_t i = 0; i < entries.count; ++i) if (interfaces[i][0] == disguiseSpatialType)
    {
        auto address = Offset(entity.reference, static_cast<int64_t>(interfaces[i][1]));
        if (spatial && spatial != address) return 0;
        spatial = address;
    }
    return spatial;
}
std::vector<OutfitRef> ActiveNpcActors() { return NpcActorRefs(); }
double OutfitDistanceSquared(const Matrix& first, const Matrix& second)
{
    double squared = 0;
    for (size_t axis = 12; axis <= 14; ++axis)
    {
        double delta = static_cast<double>(first.values[axis]) - second.values[axis];
        squared += delta * delta;
    }
    return squared;
}
DisguiseCandidate NearestDisguise(Job& job, const Entity& player)
{
    auto origin = WorldMatrix(QualifiedSpatialAddress(player));
    DisguiseCandidate nearest{};
    size_t scanned = 0;
    for (const auto& ref : ActiveNpcActors())
    {
        if ((scanned++ % 16) == 0) CheckJob(job);
        try
        {
            DisguiseCandidate candidate{};
            if (!ValidOutfitRef(ref, disguiseActorTable, &candidate.actor)) continue;
            candidate.source = ref;
            auto spatial = QualifiedSpatialAddress(candidate.actor);
            if (!spatial) continue;
            candidate.distanceSquared = OutfitDistanceSquared(origin, WorldMatrix(spatial));
            if (candidate.distanceSquared > 100 || (nearest.source[1] && candidate.distanceSquared >= nearest.distanceSquared)) continue;
            if (WearableDisguise(candidate)) nearest = candidate;
        }
        catch (const std::exception&) { /* Inactive or unsupported actor content cannot supply a disguise. */ }
    }
    if (!nearest.source[1]) Fail("Move within 10 game units of an NPC whose disguise 47 can wear.");
    return nearest;
}
bool CallOutfitSetter(uintptr_t function, uintptr_t player, OutfitRef kit, int charset, int variation)
{
    // On Win64 this 16-byte by-value reference is passed by pointer. The
    // callee consumes its temporary, so never pass the actor's own storage.
    __try { reinterpret_cast<void(*)(uintptr_t, OutfitRef*, int, int, bool, bool)>(function)(player, &kit, charset, variation, false, false); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
void AddDisguiseProperty(Value& values, const Entity& entity, const std::vector<Interface>& interfaces)
{
    if (!disguiseSetter || !values.Find(InfiniteAmmoProperty)) return;
    uintptr_t player = QualifiedCurrentHitman(entity, interfaces);
    if (!player) return;
    std::string name;
    try
    {
        auto kit = Read<OutfitRef>(Offset(player, 0x1010));
        if (!ValidOutfitRef(kit, disguiseKitTables[0])) return;
        auto title = Read<NativeString>(Offset(kit[1], 0x50));
        if ((title.length & 0x3FFFFFFFu) > 512) return;
        name = StringData(title);
    }
    catch (const std::exception&) { return; }
    if (values.Find(DisguiseProperty)) Fail("A reflected property conflicts with the disguise control.");
    values.members.emplace_back(DisguiseProperty, Object({{"type", String("ZString")}, {"data", String(name.empty() ? "Current outfit" : name)}}));
}
void CopyNearbyDisguise(Job& job, const Entity& entity, const std::string& generation, const Value& value)
{
    if (!disguiseSetter || Text(value) != "nearest") Fail("Choose a nearby disguise in the current mission.");
    uintptr_t player = QualifiedCurrentHitman(entity, Interfaces(entity));
    if (!player) Fail("Only the current local Agent 47 can copy a disguise.");
    if (!ValidOutfitRef(Read<OutfitRef>(Offset(player, 0x1010)), disguiseKitTables[0])) Fail("47's current outfit is unavailable.");
    auto target = NearestDisguise(job, entity);
    auto matches = [&] { return Read<OutfitRef>(Offset(player, 0x1010)) == target.kit &&
        Read<int>(Offset(player, 0x1020)) == target.charset && Read<int>(Offset(player, 0x1024)) == target.variation; };
    if (matches()) return;
    BeforeMutation(job, entity, generation); BeforeMutation(job, target.actor, generation);
    auto actors = ActiveNpcActors(); DisguiseCandidate fresh = target;
    if (std::find(actors.begin(), actors.end(), target.source) == actors.end() || !WearableDisguise(fresh) ||
        fresh.kit != target.kit || fresh.charset != target.charset || fresh.variation != target.variation ||
        QualifiedCurrentHitman(entity, Interfaces(entity)) != player) Fail("The player, NPC or outfit changed during selection.");
    if (OutfitDistanceSquared(WorldMatrix(QualifiedSpatialAddress(entity)), WorldMatrix(QualifiedSpatialAddress(target.actor))) > 100)
        Fail("The selected NPC moved out of range.");
    RequireCode(disguiseSetter); CheckJob(job);
    if (!CallOutfitSetter(disguiseSetter, player, target.kit, target.charset, target.variation)) Fail("The game outfit operation faulted.");
    CheckJob(job); RequireScene();
    if (sceneGeneration != generation || QualifiedCurrentHitman(entity, Interfaces(entity)) != player || !matches())
        Fail("The requested player outfit was not confirmed after the change.");
}
void InitializeDisguises()
{
    Anchor(0x2F2D20, "4C8BDC55564154415641574883EC504533E4418BE9458BF84C8BF2488BF1");
    Anchor(0x2F2EF1, "458BCF896C242041B802000000488D942480000000E8D5AE1000");
    Anchor(0x2F2F35, "498B0648898610100000498B460848898618100000");
    Anchor(0x2F2F58, "89AE241000004489BE20100000");
    Anchor(0x15B00F, "488986F80F0000498B470848898600100000");
    Anchor(0x473F81, "488D1D80CEC5028B2DBAEDC502");
    disguiseSetter = imageBase + 0x2F2D20; disguiseSpatialType = imageBase + 0x46271A0;
    disguiseActorTable = imageBase + 0x1D680C8; disguiseKitTables = { imageBase + 0x1DEA7C0, imageBase + 0x1DE91A8, imageBase + 0x1DEA9F8, imageBase + 0x1DE9EC8 };
}
