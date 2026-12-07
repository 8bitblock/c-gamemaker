// Included after GlacierDiscoveryCatalog.h in the private Glacier backend namespace.
// The catalog's owners are mission bricks. Read only their indexed helpers on the game frame.
constexpr uint64_t AreaDiscoveryHelperBlueprint = 0x00B076E1F3CCFC59ULL;
uintptr_t discoveryTemplateVtable = 0;
struct LoadedMissionHelper
{
    const MissionHelperDefinition* definition;
    Entity entity;
    uintptr_t helperBlueprint;
    uintptr_t helperInstance;
};
using LoadedDiscoveryArea = LoadedMissionHelper;

void QualifyDiscoveryEntities()
{
    if (discoveryTemplateVtable) return;
    Anchor(0xB0D80, "488D81C0000000C3");
    Anchor(0xF1A7D3, "488918488B4D6848894808"); // new loaded brick: instance ref followed by its TEMP RID
    Anchor(0xB390D, "4C8D25FC5F2C02"); // type ID of void
    Anchor(0xB39D0, "4C8B0B498B090FBF01C1E809A8017505488BCDEB61");
    Anchor(0xB3AAC, "498B74C008B101E980FFFFFF");
    Anchor(0xB3A38, "84C94A8D040E480F44C5488B48F8488B01498BD1");
    Anchor(0xB3A56, "4883C328483BDF0F856DFFFFFF");
    Anchor(0x8E4A00, "488B5140488BC248C1E83EA80174040FB6C2C3488B4138482B413048C1F803C3");
    Anchor(0xF12610, "488D4130488B494048C1E93EF6C1014863CA7503488B00488B04C8C3");
    Anchor(0xF2CD2C, "498D8FD8000000488B411048C1E83EA8017503488B09488B4610488D143948C1E83E488BCEA8017503488B0E488B024D8D4748488B0C394863D348C1E20348894158"); // blueprint ID -> live type + 0x58
    Anchor(0xF3A250, "4883C108F601017410488B0148D1F84803C1488902488BC2C348890A488BC2C3");
    Anchor(0xF2ED40, "488B81980100004885C07413488B004533C94C63C245380C00410F95C1EB0641B9010000004584C9741E4881C1D8000000488B411048C1E83EA8017503488B094863C2488B04C1C348C7C0FFFFFFFFC3");
    Anchor(0xF2EBB0, "488B81980100004885C07413488B004533D24D63C845381401410F95C2EB0641BA010000004584D2741E488B41584883C14848C1E83EA8017503488B094963C0488B04C14803C2C333C0C3");
    const auto table = imageBase + 0x1F1C470;
    if (Read<uintptr_t>(table + 21 * 8) != imageBase + 0x8E4A00 || Read<uintptr_t>(table + 25 * 8) != imageBase + 0xF12610 ||
        Read<uintptr_t>(table + 26 * 8) != imageBase + 0xF2ED40 || Read<uintptr_t>(table + 28 * 8) != imageBase + 0xF2EBB0)
        Fail("The installed template blueprint accessors differ from the qualified game.");
    discoveryTemplateVtable = table;
}
uint64_t DiscoveryResourceId(uintptr_t address)
{
    // ZRuntimeResourceID stores the high DWORD first in memory.
    const auto parts = Read<std::array<uint32_t, 2>>(address);
    return (static_cast<uint64_t>(parts[0]) << 32) | parts[1];
}
Entity DiscoveryInstance(uintptr_t reference)
{
    // ZEntityImpl::GetID produces this canonical reference. The input pin
    // dispatcher dereferences its type and applies pin offsets at that base.
    reference = NormalizeReference(reference);
    if (!Read<uintptr_t>(reference) || (Read<uint32_t>(Offset(reference, 12)) & 8u)) return {};
    return ResolveReference(reference);
}
uintptr_t DiscoveryRootBlueprint(const Entity& root)
{
    if (!(Read<uint16_t>(root.type) & 0x200)) Fail("The loaded discovery brick has no root blueprint.");
    const auto interfaces = ArrayView(Read<uintptr_t>(Offset(root.type, 0x20)), 16, 256);
    for (size_t i = 0; i < interfaces.count; ++i)
    {
        const auto entry = Offset(interfaces.data, static_cast<int64_t>(i * 16));
        if (Read<uintptr_t>(entry) == voidTypeId)
        {
            const auto instance = Offset(root.reference, Read<int64_t>(entry + 8));
            return Read<uintptr_t>(Offset(instance, -8));
        }
    }
    Fail("The loaded discovery brick has no root interface.");
}
struct DiscoveryTemplate
{
    NativeArray blueprints, offsets, ids;
    uintptr_t activeMask;
};
DiscoveryTemplate ReadDiscoveryTemplate(uintptr_t blueprint, uint64_t expectedResource)
{
    if (!blueprint || Read<uintptr_t>(blueprint) != discoveryTemplateVtable ||
        DiscoveryResourceId(Offset(blueprint, 8)) != expectedResource)
        Fail("The loaded discovery blueprint differs from its installed catalog entry.");
    DiscoveryTemplate result{
        ArrayView(Offset(blueprint, 0x30), 8, MaxEntities),
        ArrayView(Offset(blueprint, 0x48), 8, MaxEntities),
        ArrayView(Offset(blueprint, 0xD8), 8, MaxEntities), 0 };
    if (result.blueprints.count != result.offsets.count || result.ids.count != result.offsets.count)
        Fail("The loaded discovery blueprint has inconsistent child tables.");
    const auto mask = Read<uintptr_t>(Offset(blueprint, 0x198));
    if (mask)
    {
        result.activeMask = Read<uintptr_t>(mask);
        if (!result.activeMask && result.ids.count) Fail("The loaded discovery blueprint has no active mask storage.");
    }
    return result;
}
uintptr_t DiscoveryIndexedReference(uintptr_t root, const DiscoveryTemplate& layout, uint32_t index, uint64_t expectedId)
{
    if (index >= layout.ids.count) Fail("The selected discovery entity index exceeds the loaded blueprint.");
    if (layout.activeMask && !Read<unsigned char>(Offset(layout.activeMask, index))) return {};
    const auto slot = static_cast<int64_t>(index) * 8;
    if (Read<uint64_t>(Offset(layout.ids.data, slot)) != expectedId)
        Fail("The selected discovery entity's authored ID differs from the loaded blueprint.");
    return Offset(root, Read<int64_t>(Offset(layout.offsets.data, slot)));
}
Entity MissionHelperChild(const LoadedMissionHelper& helper, uint64_t expectedBlueprint, uint32_t index, uint64_t expectedId)
{
    const auto reference = DiscoveryIndexedReference(helper.helperInstance, ReadDiscoveryTemplate(helper.helperBlueprint, expectedBlueprint), index, expectedId);
    return reference ? DiscoveryInstance(reference) : Entity{};
}
Entity DiscoverySubentity(const LoadedDiscoveryArea& area, uint32_t index, uint64_t expectedId)
{
    return MissionHelperChild(area, AreaDiscoveryHelperBlueprint, index, expectedId);
}
template<size_t N>
std::vector<LoadedMissionHelper> LoadedMissionHelpers(const MissionHelperDefinition (&catalog)[N], uint64_t expectedBlueprint, const char* label)
{
    RequireScene();
    QualifyDiscoveryEntities();
    const auto generation = sceneGeneration;
    const auto collection = Offset(sceneContext, 0xC0);
    const auto snapshot = Read<std::array<uint64_t, 3>>(collection);
    const auto bricks = ArrayView(collection, 0x28, 4096);
    std::vector<LoadedMissionHelper> result;
    std::set<const MissionHelperDefinition*> seen;
    std::set<uintptr_t> references;
    const auto visit = [&](uint64_t factory, uintptr_t reference)
    {
        const auto end = std::end(catalog);
        auto row = std::lower_bound(std::begin(catalog), end, factory,
            [](const MissionHelperDefinition& helper, uint64_t id) { return helper.factory < id; });
        if (row == end || row->factory != factory || !reference) return;
        const auto root = DiscoveryInstance(reference);
        if (!root.reference) return;
        const auto blueprint = DiscoveryRootBlueprint(root);
        const auto layout = ReadDiscoveryTemplate(blueprint, row->blueprint);
        for (; row != end && row->factory == factory; ++row)
        {
            const auto physical = DiscoveryIndexedReference(root.reference, layout, row->index, row->entity);
            if (!physical) continue;
            const auto instance = DiscoveryInstance(physical);
            if (!instance.reference) continue;
            if (instance.id != row->entity) Fail(std::string("The live ") + label + " instance does not match its authored logical ID.");
            const auto child = Read<uintptr_t>(Offset(layout.blueprints.data, static_cast<int64_t>(row->index) * 8));
            if (!child || Read<uintptr_t>(child) != discoveryTemplateVtable || DiscoveryResourceId(Offset(child, 8)) != expectedBlueprint)
                Fail(std::string("A catalogued ") + label + " entity is backed by a different helper in this mission.");
            if (!seen.emplace(row).second || !references.emplace(instance.reference).second)
                Fail(std::string("The loaded ") + label + " is ambiguous in this mission.");
            result.push_back({row, instance, child, physical});
        }
    };
    const auto sceneFactory = DiscoveryResourceId(Offset(sceneContext, 0x60));
    bool visitedScene = false;
    for (size_t i = 0; i < bricks.count; ++i)
    {
        const auto brick = Offset(bricks.data, static_cast<int64_t>(i * 0x28));
        const auto factory = DiscoveryResourceId(brick + 8);
        const auto reference = Read<uintptr_t>(brick);
        visit(factory, reference);
        visitedScene |= factory == sceneFactory && reference == sceneReference;
    }
    if (!visitedScene) visit(sceneFactory, sceneReference);
    RequireScene();
    if (generation != sceneGeneration || snapshot != Read<std::array<uint64_t, 3>>(collection))
        Fail(std::string("The loaded ") + label + " list changed during inspection.");
    return result;
}
std::vector<LoadedDiscoveryArea> LoadedDiscoveryAreas()
{
    return LoadedMissionHelpers(DiscoveryAreaCatalog, AreaDiscoveryHelperBlueprint, "discovery");
}
